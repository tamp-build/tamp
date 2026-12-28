using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Tamp.Migrate.Rewriting;

namespace Tamp.Migrate.Verify;

/// <summary>What a rule's marker is about.</summary>
/// <param name="Names">The names the rule is about.</param>
/// <param name="NamesOnly">
/// The marker is for the names it was written for, where they stand, and for nothing else of the code under it. When the
/// rule has no names of its own the marker's text starts with them: <c>EnvironmentInfo.IsWin, [Required]: ...</c>.
/// </param>
internal sealed record RuleScope(IReadOnlyCollection<string> Names, bool NamesOnly = false)
{
    public static readonly RuleScope None = new([]);

    /// <summary>For a rule about the build's own classes that extend one of NUKE's: the members they had from it. Null for any other.</summary>
    public IReadOnlyCollection<string>? Inherited { get; init; }

    /// <summary>For the rule about the build's own tool wrappers: the extension methods NUKE had for them. Null for any other.</summary>
    public IReadOnlyCollection<string>? Extensions { get; init; }

    /// <summary>The names of what a class extends for the rule to be about it.</summary>
    public IReadOnlyCollection<string> Bases { get; init; } = [];

    /// <summary>For the rule about the build's own enumerations: the type a value of one turned into by itself. Null for any other.</summary>
    public string? ConvertsTo { get; init; }

    /// <summary>For the rule about NUKE's names: the members and extension methods a T had that is <c>where T : ToolOptions</c>. Null for any other.</summary>
    public IReadOnlyCollection<string>? OnSettings { get; init; }

    /// <summary>The rule is about calls of NUKE's delegate <c>Tool</c>.</summary>
    public bool ToolCalls { get; init; }

    /// <summary>The rule is about a type of the build's whose name is ambiguous with one of Tamp's, and about that error only.</summary>
    public bool Ambiguous { get; init; }

    /// <summary>The rule is about uses of a field that became a <c>Secret</c>: also what is assigned to one, where the compiler puts the error at the value.</summary>
    public bool Secrets { get; init; }

    /// <summary>What a marker of the rule claims of the statement or member it is above. Null for an id the mapping has no rule for: the names its text starts with.</summary>
    public Claim? Claims { get; init; }

    /// <summary>It claims some errors by what the compiler says, besides those at a name.</summary>
    public bool ByMessage => Ambiguous || Secrets || Extensions is not null || ConvertsTo is not null || OnSettings is not null || ToolCalls;
}

/// <summary>
/// Ties each compiler error of a migrated build to the <c>TAMP-MIGRATE</c> marker that accounts for it, or
/// to none. Pure: it reads the sources as they stand (the markers are the ones in the files now, so it works
/// the same after a person or an agent has resolved some) and compiles nothing.
///
/// The metric this feeds is the count of errors with <em>no</em> marker behind them, so every rule below is
/// drawn to under-claim. A marker that claims too much hides a broken line; one that claims too little puts a
/// line on the list that a person then looks at.
///
/// An error is flagged in one of three ways, tried in this order. Everything else is unflagged.
/// <list type="number">
/// <item><b>In place.</b> It starts in the code a marker sits on, and it is one that the marker's rule is about
/// (<see cref="MarkerClaims"/>). The rewriter puts a marker above the nearest
/// using, statement or member around the site it is about, so a site in a statement has its marker on that
/// statement, and the claim stops where another statement would carry its own. A marker above a
/// <em>statement</em> has that statement less the statements nested in it: above <c>foreach (…) { … }</c>, the
/// header and not the body. A marker above a <em>member</em> has the member less the block bodies of the
/// lambdas in it: above a target, its fluent chain and expression lambdas, not the block of its
/// <c>Executes(() =&gt; { … })</c>. That is where it is looked for, not what it has: another error in the same
/// statement, in the arguments of the rule's own call too, is unflagged. A marker above a <em>using</em> has the
/// directive, which is one name. One above a <em>type</em> is about the attributes and base-list entries its rule
/// names, and nothing else of the type.</item>
/// <item><b>At a declaration.</b> The failing expression is, or hangs off, a field, property, method or event
/// of the same type whose declaration carries a marker that is about the declaration: <c>GitRepository.Tags</c>
/// under the marker on the <c>[GitRepository]</c> field. Only the root of the receiver chain counts, never an
/// argument, and never a member of some other class that happens to have the same name. An operator that
/// doesn't apply (<c>dir / Configuration</c>) counts for either operand; a conditional (<c>c ? A : B</c>)
/// only when both of its values are flagged.</item>
/// <item><b>At the build project.</b> It is on a <c>using</c> for a namespace that isn't NUKE's and no longer
/// resolves, and the build project carries its marker: a package NUKE brought in transitively. Or it is a name of NUKE's
/// that isn't found, in a file the project has a marker for because it is outside the build directory and was left alone.</item>
/// </list>
/// A marker about names (<see cref="RuleScope.NamesOnly"/>: <c>EnvironmentInfo.IsWin</c>, <c>[Required]</c>) claims those
/// names where they stand under it and nothing else: not the rest of the statement, and no declaration. One above a class that
/// extends one of NUKE's attributes (<see cref="RuleScope.Inherited"/>) claims what the class has from it: the base, the call of
/// its constructor, and the members it overrides or reads. One about a tool wrapper (<see cref="RuleScope.Extensions"/>) also claims,
/// by what the compiler says is missing, what a value of such a class had from NUKE, and an argument that only NUKE's types took. So do those about an own enumeration
/// (its text), a call of a <c>Tool</c>, a value assigned to a field that is a Secret now, and a method for the settings of any tool.
/// What it deliberately doesn't do: guess where a name that can't be found came from. A missing
/// <c>ForEach</c> could belong to a kept, marked <c>using Nuke.Common.Utilities.Collections</c> or to a
/// namespace the rewriter mapped and dropped; nothing in the source says which, so it stays unflagged.
/// </summary>
internal sealed class ErrorAttributor
{
    private static readonly Regex Marker = new(
        NukeMigrator.MarkerPrefix + @"\((?<id>[^)\s]+)\)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    // Markers about what happens when the build runs (what a parameter is called, the order of a target's bodies).
    // The code under one compiles as it stands, so no compiler error is ever its doing.
    private static readonly HashSet<string> AboutNoCode = new(StringComparer.Ordinal) { "injection.parameter-name", "injection.parameter-switch", "injection.parameter-unbound", "injection.parameter-type", "injection.parameters-file", "injection.solution-file", "boilerplate.root-directory", "target_dsl.executes-order", "target_dsl.produces-outside-root", "target_dsl.redeclared-target", "logging.serilog-logger" };

    private readonly Dictionary<string, FileModel> _files = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Type, string Member), FlaggedBy> _declarations = [];
    // The build's own tool wrappers, and their settings classes: those whose marker is still there.
    private readonly HashSet<string> _wrappers = new(StringComparer.Ordinal);
    // Those of the build's own enumerations.
    private readonly HashSet<string> _enumerations = new(StringComparer.Ordinal);
    // The names of methods that take what only NUKE had: `Acme(ArgumentStringHandler arguments)`, `AcmePush(Configure<AcmeSettings> c)`.
    private readonly HashSet<string> _takesArguments = new(StringComparer.Ordinal);
    private readonly HashSet<string> _takesConfigure = new(StringComparer.Ordinal);
    // The build's classes that are a Tamp build, or one of NUKE's still: `Build.IsLocalBuild` is that build's own member.
    private readonly HashSet<string> _buildClasses = new(StringComparer.Ordinal);
    private readonly FlaggedBy? _project;
    private readonly IReadOnlyCollection<string> _projectNames;

    // The files a marker in the build project speaks for, which were left as they were for NUKE, and that rule's names.
    private readonly Dictionary<string, FlaggedBy> _outside = new(StringComparer.Ordinal);
    private readonly IReadOnlyCollection<string> _nukeNames;

    /// <param name="sources">The build's C# files as they are now; paths relative to the repository root.</param>
    /// <param name="project">The build project, for the marker in it; null when there is none.</param>
    /// <param name="ruleNames">
    /// The names a rule is about, by rule id (<see cref="Verifier.RuleNames"/>): what it matches in
    /// <c>mapping.yaml</c> and what it rewrites that to. Empty for an id the mapping doesn't have.
    /// </param>
    public ErrorAttributor(IEnumerable<SourceFile> sources, SourceFile? project, Func<string, RuleScope> ruleNames)
    {
        foreach (var source in sources)
        {
            var model = FileModel.Create(source, ruleNames);
            _files[source.Path] = model;
            foreach (var (key, by) in model.Declarations) _declarations.TryAdd(key, by);
            _wrappers.UnionWith(model.Wrappers);
            _enumerations.UnionWith(model.Enumerations);
            foreach (var method in model.Root.DescendantNodes().OfType<MethodDeclarationSyntax>())
            {
                var takes = method.ParameterList.Parameters.Select(p => FileModel.SimpleName(p.Type)).ToList();
                if (takes.Contains("ArgumentStringHandler")) _takesArguments.Add(method.Identifier.Text);
                if (takes.Contains("Configure") || takes.Contains("CombinatorialConfigure")) _takesConfigure.Add(method.Identifier.Text);
            }
        }
        var classes = _files.Values.SelectMany(m => m.Root.DescendantNodes().OfType<ClassDeclarationSyntax>()).ToList();
        for (var found = -1; found != _buildClasses.Count;)
        {
            found = _buildClasses.Count;
            _buildClasses.UnionWith(classes.Where(c => c.BaseList?.Types.Any(t => FileModel.SimpleName(t.Type) is { } of && (of is "NukeBuild" or nameof(TampBuild) || _buildClasses.Contains(of))) == true)
                .Select(c => c.Identifier.Text).ToList());
        }
        _project = project is null ? null : ProjectMarker(project);
        _projectNames = _project is null ? [] : ruleNames(_project.RuleId).Names;
        _nukeNames = ruleNames(NukeMigrator.OutsideRule).Names;
        foreach (Match outside in OutsideFile.Matches(project?.Text ?? ""))
        {
            var line = project!.Text.AsSpan(0, outside.Index).Count('\n') + 1;
            foreach (var path in _files.Keys.Where(p => BuildScaffolder.InComment(p) == outside.Groups["path"].Value))
                _outside[path] = new FlaggedBy(FlaggedVia.BuildProject, NukeMigrator.OutsideRule, project.Path, line);
        }
    }

    private static readonly Regex OutsideFile = new(
        NukeMigrator.MarkerPrefix + @"\(" + Regex.Escape(NukeMigrator.OutsideRule) + @"\): `(?<path>[^`]+)`", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    public IReadOnlyList<VerifiedError> Attribute(IEnumerable<CompilerError> errors) =>
        Follow(errors.Select(e => (Error: e, By: FlaggedBy(e))).ToList())
            .Select(x => new VerifiedError(x.Error.File, x.Error.Line, x.Error.Column, x.Error.EndLine, x.Error.EndColumn, x.Error.Id, x.Error.Message, x.By)).ToList();

    // `case 1: goto case X;` where X was NUKE's: the compiler finds no such label, and so says of `case 1:` too that control falls
    // through or out (CS0163, CS8070). That is the marker's only when the section ends in this very goto, and it has the error in X.
    private List<(CompilerError Error, FlaggedBy? By)> Follow(List<(CompilerError Error, FlaggedBy? By)> all) =>
        all.Select(x => x.By is null && x.Error.Id is "CS0163" or "CS8070" ? (x.Error, x.By ?? AtItsGoto(x.Error, all)) : x).ToList();

    private FlaggedBy? AtItsGoto(CompilerError e, List<(CompilerError Error, FlaggedBy? By)> all)
    {
        if (e.File is null || File(e.File) is not { } found || found.Model.Span(e) is not { } span) return null;
        var section = found.Model.Root.FindNode(span).FirstAncestorOrSelf<SwitchLabelSyntax>()?.Parent as SwitchSectionSyntax;
        var last = section?.Statements.LastOrDefault();
        while (last is BlockSyntax block) last = block.Statements.LastOrDefault();
        if (last is not GotoStatementSyntax { RawKind: (int)SyntaxKind.GotoCaseStatement, Expression: { } target }) return null;
        return all.Where(x => x.By is { Via: FlaggedVia.Marker } && x.Error.File is { } file && File(file) is { } at && at.Model == found.Model
            && at.Model.Span(x.Error) is { } where && target.Span.Contains(where)).Select(x => x.By).FirstOrDefault();
    }

    /// <param name="e">An error whose <see cref="CompilerError.File"/> is relative to the repository root.</param>
    private FlaggedBy? FlaggedBy(CompilerError e)
    {
        if (e.File is null || File(e.File) is not { } found || found.Model.Span(e) is not { } span) return null;
        var (path, file) = found;

        // 1. In place: the innermost claim the error starts in.
        var node = file.Root.FindNode(span, getInnermostNodeForTie: true);
        var region = file.Regions.Where(r => r.Contains(span.Start) && (r.Claims?.Invoke(new ErrorSite(e, node, r.Marker, _buildClasses)) ?? (r.Only is null || IsAbout(e, node, r.Only, r.Names)))).OrderBy(r => r.Span.Length).ThenBy(r => r.Line).FirstOrDefault();
        if (region is not null) return new FlaggedBy(FlaggedVia.Marker, region.RuleId, path, region.Line);

        // 3. At the build project. (Tried before 2 only because a using directive has no expression to look at.)
        var notFound = e.Id is "CS0246" or "CS0234" or "CS0103";
        if (node.FirstAncestorOrSelf<UsingDirectiveSyntax>() is { } directive && _outside.TryGetValue(path, out var left) && notFound && IsNuke(directive)) return left;
        if (notFound && _outside.TryGetValue(path, out left) && node is SimpleNameSyntax missing && _nukeNames.Contains(missing.Identifier.Text)) return left;
        if (node.FirstAncestorOrSelf<UsingDirectiveSyntax>() is { } imported)
            return _project is not null && e.Id is "CS0246" or "CS0234" && !IsNuke(imported) ? _project : null;
        // A type of a package that came with NUKE's, where the file imports that package's namespace (the directive is an error too).
        if (_project is not null && e.Id is "CS0246" or "CS0103" && node is IdentifierNameSyntax id && _projectNames.Contains(id.Identifier.Text)
            && file.Root.DescendantNodes().OfType<UsingDirectiveSyntax>().Any(u => u.Name?.ToString().StartsWith("Microsoft.Build", StringComparison.Ordinal) == true))
            return _project;

        // 2. At a declaration: the failing expression is a flagged member of the type it is written in.
        return Subject(node) is { } subject ? Declaration(subject, TypePath(node)) : null;
    }

    private static readonly Regex Quoted = new("'(?<name>[^']+)'", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    // The errors that a marker has by what the compiler says of them. `names` are those the marker starts with.
    private bool IsAbout(CompilerError e, SyntaxNode node, RuleScope scope, IReadOnlyCollection<string> names)
    {
        if (scope.Extensions is not null) return IsAWrappers(e, node, scope);
        var quoted = Quoted.Matches(e.Message).Select(m => m.Groups["name"].Value).ToList();
        // 'Configuration' is an ambiguous reference between 'Acme.Configuration' and 'Tamp.Configuration'
        if (scope.Ambiguous) return e.Id == "CS0104" && quoted is [var name, var one, var other] && names.Contains(name) && (one == "Tamp." + name || other == "Tamp." + name);
        // `Pin = 5`: Cannot implicitly convert type 'int' to 'Tamp.Secret'
        if (scope.Secrets) return e.Id == "CS0029" && quoted is [_, "Tamp.Secret"] && node.FirstAncestorOrSelf<AssignmentExpressionSyntax>() is { } set && set.Right.Span.Contains(node.Span)
            && set.Left is IdentifierNameSyntax or MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } && names.Contains((set.Left as MemberAccessExpressionSyntax)?.Name.Identifier.Text ?? set.Left.ToString());
        if (scope.ConvertsTo is { } text)
        {
            bool IsOne(string type) => type.Split('.')[^1] is var simple && _enumerations.Contains(simple) && names.Contains(simple);
            return e.Id switch
            {
                "CS1061" or "CS0117" => quoted is [var type, var member, ..] && IsOne(type) && scope.Inherited!.Contains(member) && node.Ancestors().OfType<ClassDeclarationSyntax>().Any(c => names.Contains(c.Identifier.Text)),
                // Cannot implicitly convert type 'AcmeLevel' to 'string'. Argument 1: cannot convert from 'AcmeLevel' to 'string'.
                // Or to a type of Tamp's, where NUKE's setter took a string: SetConfiguration.
                "CS0029" or "CS0030" or "CS1503" => quoted is [var from, var to] && (to == text || to.StartsWith("Tamp.", StringComparison.Ordinal)) && IsOne(from),
                "CS0019" => quoted is ["==" or "!=", var left, var right] && ((left == text && IsOne(right)) || (right == text && IsOne(left))),
                _ => false,
            };
        }
        // 'Build.Acme' cannot be used like a method; on a local or a parameter, "Method name expected".
        if (scope.ToolCalls) return e.Id is "CS1955" or "CS0149" && node.FirstAncestorOrSelf<InvocationExpressionSyntax>() is { } call && node.Span.Start < call.ArgumentList.SpanStart
            && FileModel.Called(call) is { } called && names.Contains(called.Identifier.Text);
        // 'T' does not contain a definition for 'SetProcessWorkingDirectory'
        return e.Id == "CS1061" && quoted is [var parameter, var missing, ..] && scope.OnSettings!.Contains(missing) && Constraints(node, parameter).Any(c => FileModel.SimpleName(c) is { } constraint && names.Contains(constraint));
    }

    // What the method around a node says of its type parameter: `where T : ToolOptions`.
    private static IEnumerable<TypeSyntax> Constraints(SyntaxNode node, string parameter) =>
        node.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault(m => m.TypeParameterList?.Parameters.Any(p => p.Identifier.Text == parameter) == true) is { } method
            ? method.ConstraintClauses.Where(c => c.Name.Identifier.Text == parameter).SelectMany(c => c.Constraints).OfType<TypeConstraintSyntax>().Select(c => c.Type) : [];

    // An error that is there because a tool wrapper of the build's own has nothing from NUKE any more. The message names the types.
    // In a language that quotes them another way none is found, and the error stays unflagged.
    private bool IsAWrappers(CompilerError e, SyntaxNode node, RuleScope scope)
    {
        if (e.Id is not ("CS1061" or "CS0117" or "CS0311" or "CS1503" or "CS1660")) return false;
        var names = Quoted.Matches(e.Message).Select(m => m.Groups["name"].Value).ToList();
        return e.Id switch
        {
            // 'AcmeSettings' does not contain a definition for 'Modify'
            "CS1061" or "CS0117" => names is [var type, var member, ..] && (scope.Inherited!.Contains(member) || scope.Extensions!.Contains(member))
                && (IsWrapper(type) || IsWrapperParameter(node, type, scope.Inherited!)),
            // The type 'AcmeSettings' cannot be used as type parameter 'T' in 'OwnTool<T>'. There is no conversion from 'AcmeSettings' to 'ToolOptions'.
            "CS0311" => names is [var argument, .., var constraint] && IsWrapper(argument) && scope.Bases.Contains(constraint.Split('.')[^1]),
            // cannot convert from 'string' to 'ArgumentStringHandler'. Of the overloads the compiler can name the one with the settings.
            "CS1503" => names is [var from, var to] && (to.Split('.')[^1] == "ArgumentStringHandler" ? from == "string"
                : IsWrapper(to) && Called(node) is { } called && (from == "string" ? _takesArguments : _takesConfigure).Contains(called)),
            // Cannot convert lambda expression to type 'AcmeSettings': the overload with NUKE's Configure<AcmeSettings> is gone.
            _ => names is [var settings] && IsWrapper(settings) && Called(node) is { } called && _takesConfigure.Contains(called),
        };
    }

    // The method that this is an argument of.
    private static string? Called(SyntaxNode node) =>
        node.FirstAncestorOrSelf<ArgumentSyntax>()?.Parent?.Parent is InvocationExpressionSyntax { Expression: var called }
            ? called switch { MemberAccessExpressionSyntax m => m.Name.Identifier.Text, SimpleNameSyntax s => s.Identifier.Text, _ => null }
            : null;

    private bool IsWrapper(string type) => _wrappers.Contains(type.Split('<')[0].Split('.')[^1]);

    // The T of `static T SetFile<T>(this T o, ..) where T : AcmeSettings`, and of an override, whose constraint was in NUKE's class.
    private bool IsWrapperParameter(SyntaxNode node, string name, IReadOnlyCollection<string> inherited) =>
        node.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault(m => m.TypeParameterList?.Parameters.Any(p => p.Identifier.Text == name) == true) is { } method
        && ((method.Modifiers.Any(SyntaxKind.OverrideKeyword) && inherited.Contains(method.Identifier.Text))
            || Constraints(node, name).Any(c => IsWrapper(c.ToString())));

    private FlaggedBy? Declaration(ExpressionSyntax expression, string type)
    {
        switch (Unwrap(expression))
        {
            // An operator that doesn't apply to its operands: either one can be the flagged one.
            case BinaryExpressionSyntax binary:
                return Declaration(binary.Left, type) ?? Declaration(binary.Right, type);
            // The value is one or the other: the error is the marker's only if both are flagged.
            case ConditionalExpressionSyntax conditional:
                return Declaration(conditional.WhenFalse, type) is null ? null : Declaration(conditional.WhenTrue, type);
            case var other:
                return Root(other) is var (name, qualified) && (qualified || !Shadowed(name))
                    && _declarations.TryGetValue((type, name.Identifier.Text), out var declaration) ? declaration : null;
        }
    }

    // The compiler names a file the way the build named it. On a case-insensitive file system that can differ
    // in case from how the directory listing spelled it.
    private (string Path, FileModel Model)? File(string path)
    {
        if (_files.TryGetValue(path, out var exact)) return (path, exact);
        var others = _files.Where(f => string.Equals(f.Key, path, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
        return others.Count == 1 ? (others[0].Key, others[0].Value) : null;
    }

    /// <summary>
    /// The expression an error is about. For "X has no member Y" the compiler underlines <c>Y</c>, and what
    /// matters is <c>X</c>, the chain it hangs off. Otherwise it is the expression the compiler underlined.
    /// Arguments of calls along a chain are never looked at: <c>string.Concat("a", Configuration).Missing</c>
    /// is not about <c>Configuration</c>.
    /// </summary>
    private static ExpressionSyntax? Subject(SyntaxNode node) => node switch
    {
        { Parent: MemberAccessExpressionSyntax access } when access.Name == node => access.Expression,
        { Parent: MemberBindingExpressionSyntax binding } when binding.Name == node
            && binding.FirstAncestorOrSelf<ConditionalAccessExpressionSyntax>() is { } conditional => conditional.Expression,
        ArgumentSyntax argument => argument.Expression,
        ExpressionSyntax self => self,
        _ => null,
    };

    // Where a chain of member accesses, calls and indexers starts: `X` in `X.A(b).C[d]`, `X` in `this.X.A`.
    private static (IdentifierNameSyntax Name, bool Qualified)? Root(ExpressionSyntax expression) => Unwrap(expression) switch
    {
        IdentifierNameSyntax name => (name, false),
        MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax or BaseExpressionSyntax, Name: IdentifierNameSyntax name } => (name, true),
        MemberAccessExpressionSyntax access => Root(access.Expression),
        InvocationExpressionSyntax invocation => Root(invocation.Expression),
        ElementAccessExpressionSyntax element => Root(element.Expression),
        ConditionalAccessExpressionSyntax conditional => Root(conditional.Expression),
        _ => null,
    };

    private static ExpressionSyntax Unwrap(ExpressionSyntax expression) => expression switch
    {
        ParenthesizedExpressionSyntax parenthesized => Unwrap(parenthesized.Expression),
        CastExpressionSyntax cast => Unwrap(cast.Expression),
        PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression } suppressed => Unwrap(suppressed.Operand),
        _ => expression,
    };

    // A parameter or a local of the same name is what an unqualified name means; the member is hidden there.
    private static bool Shadowed(IdentifierNameSyntax name)
    {
        var text = name.Identifier.Text;
        foreach (var ancestor in name.Ancestors())
        {
            var parameters = ancestor switch
            {
                SimpleLambdaExpressionSyntax lambda => [lambda.Parameter],
                ParenthesizedLambdaExpressionSyntax lambda => lambda.ParameterList.Parameters,
                AnonymousMethodExpressionSyntax { ParameterList: { } list } => list.Parameters,
                LocalFunctionStatementSyntax function => function.ParameterList.Parameters,
                BaseMethodDeclarationSyntax method => method.ParameterList.Parameters,
                _ => (IEnumerable<ParameterSyntax>)[],
            };
            if (parameters.Any(p => p.Identifier.Text == text)) return true;
            if (ancestor is not MemberDeclarationSyntax member) continue;

            return member.DescendantNodes().Any(n => n switch
            {
                VariableDeclaratorSyntax { Parent.Parent: not BaseFieldDeclarationSyntax } local => local.Identifier.Text == text,
                SingleVariableDesignationSyntax designation => designation.Identifier.Text == text,
                ForEachStatementSyntax each => each.Identifier.Text == text,
                CatchDeclarationSyntax caught => caught.Identifier.Text == text,
                _ => false,
            });
        }
        return false;
    }

    // The type a node is written in, outermost first: `Build`, `Build.Nested`. Partial parts share it.
    private static string TypePath(SyntaxNode node) =>
        string.Join('.', node.AncestorsAndSelf().OfType<BaseTypeDeclarationSyntax>().Reverse().Select(t => t.Identifier.Text));

    private static bool IsNuke(UsingDirectiveSyntax directive) =>
        directive.Name?.ToString() is { } name && (name == "Nuke" || name.StartsWith("Nuke.", StringComparison.Ordinal));

    // `<!-- TAMP-MIGRATE(boilerplate.build-project): ... -->` in the build project.
    private static FlaggedBy? ProjectMarker(SourceFile project)
    {
        var match = Marker.Matches(project.Text).FirstOrDefault(m => m.Groups["id"].Value != NukeMigrator.OutsideRule);
        if (match is null) return null;
        var line = project.Text.AsSpan(0, match.Index).Count('\n') + 1;
        return new FlaggedBy(FlaggedVia.BuildProject, match.Groups["id"].Value, project.Path, line);
    }

    /// <summary>What one marker claims: a span, less the nested code another marker would be on.</summary>
    private sealed record Region(TextSpan Span, IReadOnlyList<TextSpan> Nested, string RuleId, int Line)
    {
        /// <summary>Only the errors the rule has by what the compiler says (<see cref="RuleScope.ByMessage"/>); null when it is every error there.</summary>
        public RuleScope? Only { get; init; }

        /// <summary>Only the errors that the marker's rule is about; null when it is every error there.</summary>
        public Claim? Claims { get; init; }

        /// <summary>The marker's text, from after the rule's id.</summary>
        public string Marker { get; init; } = "";

        /// <summary>The names the marker starts with.</summary>
        public IReadOnlyCollection<string> Names { get; init; } = [];

        public bool Contains(int position) => Span.Contains(position) && !Nested.Any(n => n.Contains(position));
    }

    private sealed class FileModel
    {
        public required SyntaxNode Root { get; init; }
        public required SourceText Text { get; init; }
        public List<Region> Regions { get; } = [];
        public List<((string Type, string Member) Key, FlaggedBy By)> Declarations { get; } = [];
        public List<string> Wrappers { get; } = [];
        public List<string> Enumerations { get; } = [];

        public static FileModel Create(SourceFile source, Func<string, RuleScope> ruleNames)
        {
            var tree = CSharpSyntaxTree.ParseText(source.Text, NukeMigrator.ParseOptions, source.Path);
            var model = new FileModel { Root = tree.GetRoot(), Text = tree.GetText() };

            foreach (var trivia in model.Root.DescendantTrivia())
            {
                if (!trivia.IsKind(SyntaxKind.SingleLineCommentTrivia) && !trivia.IsKind(SyntaxKind.MultiLineCommentTrivia)) continue;
                var matches = Marker.Matches(trivia.ToString());
                if (matches.Count == 0) continue;

                // A comment before a token belongs to what that token starts; after one (end of line), to what it ends.
                var token = trivia.Token;
                var leading = trivia.SpanStart < token.SpanStart;
                // Above a `}` or the end of the file: the code it was written for is gone.
                if (leading && (token.IsKind(SyntaxKind.CloseBraceToken) || token.IsKind(SyntaxKind.EndOfFileToken))) continue;
                var anchor = token.Parent?.AncestorsAndSelf().FirstOrDefault(n =>
                    n is (StatementSyntax and not BlockSyntax) or MemberDeclarationSyntax or UsingDirectiveSyntax or AttributeListSyntax { Parent: CompilationUnitSyntax });
                if (anchor is null) continue;

                var line = model.Text.Lines.GetLineFromPosition(trivia.SpanStart).LineNumber + 1;
                foreach (var match in matches.Where(m => !AboutNoCode.Contains(m.Groups["id"].Value)))
                {
                    var id = match.Groups["id"].Value;
                    var scope = ruleNames(id);
                    if (scope.NamesOnly)
                    {
                        var written = scope.Names.Count > 0 ? scope.Names : NamesIn(trivia.ToString()[(match.Index + match.Length)..]);
                        // `Rg("..")` on a tool that such an attribute injected: as under a marker for NUKE's own.
                        if (scope is { Inherited: not null, ByMessage: false } && anchor is FieldDeclarationSyntax { Declaration: { Type: var type } tools } && SimpleName(type) == "Tool")
                            model.Declarations.AddRange(tools.Variables.Select(v => ((TypePath(anchor.Parent!), v.Identifier.Text), new FlaggedBy(FlaggedVia.Declaration, id, source.Path, line))));
                        foreach (var span in scope.Ambiguous ? [] : scope.Inherited is { } inherited ? OwnAttribute(anchor, written, inherited, scope) : Named(anchor, written)) model.Regions.Add(new Region(span, [], id, line));
                        if (!scope.ByMessage) continue;
                        var marked = anchor is ClassDeclarationSyntax cls && written.Contains(cls.Identifier.Text) ? cls : null;
                        if (marked is not null && !marked.Modifiers.Any(SyntaxKind.StaticKeyword)) (scope.ConvertsTo is null ? model.Wrappers : model.Enumerations).Add(marked.Identifier.Text);
                        if (marked is not null || anchor is not BaseTypeDeclarationSyntax)
                            model.Regions.Add(new Region(anchor.Span, marked is not null ? [] : Own(anchor).Where(n => Nested(anchor, n)).Select(n => n.Span).ToList(), id, line) { Only = scope, Names = written });
                        continue;
                    }
                    var names = scope.Names;
                    var text = trivia.ToString()[(match.Index + match.Length)..].Split('\n')[0];
                    if (scope.Claims is null && anchor is not (UsingDirectiveSyntax or BaseTypeDeclarationSyntax or BaseNamespaceDeclarationSyntax))
                    {
                        // A tool with no counterpart, or a rule of somebody's own: what the marker names.
                        model.Regions.AddRange(Named(anchor, NamesIn(text)).Select(span => new Region(span, [], id, line)));
                        continue;
                    }
                    var nested = Own(anchor).Where(n => Nested(anchor, n)).Select(n => n.Span).ToList();
                    foreach (var (span, whole) in Claimed(anchor, names))
                        model.Regions.Add(new Region(span, nested, id, line) { Claims = whole ? null : scope.Claims, Marker = text });
                    foreach (var name in Declared(anchor, names))
                        model.Declarations.Add(((TypePath(anchor.Parent!), name), new FlaggedBy(FlaggedVia.Declaration, id, source.Path, line)));
                }
            }
            return model;
        }

        /// <summary>The 0-based span of an error in this file; null when its position isn't in the text (the file changed).</summary>
        public TextSpan? Span(CompilerError e)
        {
            if (Position(e.Line, e.Column) is not { } start) return null;
            var end = Position(e.EndLine, e.EndColumn) ?? start;
            return TextSpan.FromBounds(start, Math.Max(start, end));
        }

        private int? Position(int line, int column)
        {
            if (line < 1 || line > Text.Lines.Count || column < 1) return null;
            var textLine = Text.Lines[line - 1];
            var position = textLine.Start + column - 1;
            return position <= textLine.EndIncludingLineBreak ? position : null;
        }

        // A node's own code: everything in it down to, and including, the nested code its marker doesn't
        // reach, and nothing inside that.
        private static IEnumerable<SyntaxNode> Own(SyntaxNode anchor) =>
            anchor.DescendantNodes(n => n == anchor || !Nested(anchor, n));

        // Where a marker stops. Above a statement: at the statements inside it (the body of a loop, the block
        // of a lambda), each of which would carry the marker for a site of its own. Above a member: at the
        // block bodies of its lambdas, so a target's marker has its fluent chain and not what Executes runs. A
        // method's own body stays with the method.
        private static bool Nested(SyntaxNode anchor, SyntaxNode node) => anchor is MemberDeclarationSyntax
            ? node is BlockSyntax { Parent: AnonymousFunctionExpressionSyntax }
            : node is StatementSyntax;

        // `: EnvironmentInfo.IsWin, [Required]: NUKE's, ...`: the names a marker starts with.
        private static HashSet<string> NamesIn(string text)
        {
            var line = text.TrimStart(':', ' ').Split('\n')[0];
            var end = line.IndexOf(": ", StringComparison.Ordinal);
            return end < 0 ? [] : line[..end].Split(", ").ToHashSet(StringComparer.Ordinal);
        }

        // Where one of the names stands in a node's own code: `X`, `[X]`, or `X.Y` whole.
        private static IEnumerable<TextSpan> Named(SyntaxNode anchor, IReadOnlyCollection<string> names)
        {
            var own = anchor is BaseTypeDeclarationSyntax ? anchor.DescendantNodes(n => n == anchor || n is not MemberDeclarationSyntax) : Own(anchor);
            foreach (var name in own.OfType<SimpleNameSyntax>())
            {
                var text = name.Identifier.Text;
                if (name.Parent is AttributeSyntax)
                {
                    if (!names.Contains($"[{name}]")) continue;
                    yield return name.Span;
                    // `[LogLevelPattern(LogEventLevel.Warning, "^warn")]`: Serilog came with NUKE, and its levels are for the attribute.
                    foreach (var level in ((AttributeSyntax)name.Parent).ArgumentList?.Arguments.Where(a => SerilogLevel.IsMatch(a.Expression.ToString())) ?? []) yield return level.Expression.Span;
                }
                else if (name.Parent is MemberAccessExpressionSyntax access && access.Expression == name && names.Contains($"{text}.{access.Name.Identifier.Text}"))
                {
                    yield return access.Span;
                }
                else if (names.Contains(text) && name.Parent switch
                {
                    // After a dot it is a member of something else, but for the build class's own.
                    MemberAccessExpressionSyntax of when of.Name == name => of.Expression is ThisExpressionSyntax or BaseExpressionSyntax or IdentifierNameSyntax { Identifier.Text: "NukeBuild" or "INukeBuild" or nameof(TampBuild) },
                    QualifiedNameSyntax q => q.Left == name,
                    MemberBindingExpressionSyntax or NameColonSyntax or NameEqualsSyntax => false,
                    _ => true,
                })
                {
                    yield return name.Parent is QualifiedNameSyntax whole ? whole.Span : name.Span;
                }
            }
        }

        private static readonly Regex SerilogLevel = new(@"^((global::)?Serilog\.Events\.)?(LogEventLevel\.)?(Verbose|Debug|Information|Warning|Error|Fatal)$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

        // What only fails because an attribute of the build's own, or a tool wrapper, no longer extends NUKE's: in its class, and where it is used.
        private static IEnumerable<TextSpan> OwnAttribute(SyntaxNode anchor, IReadOnlyCollection<string> names, IReadOnlyCollection<string> inherited, RuleScope scope)
        {
            if (anchor is ClassDeclarationSyntax cls && names.Contains(cls.Identifier.Text))
            {
                if (cls.Modifiers.Any(SyntaxKind.StaticKeyword)) yield break; // it extends nothing: the setters of a wrapper's settings
                if (cls.BaseList is { Types: [var extended, ..] }) yield return extended.Span;
                // A wrapper's own `Run(int)` beside NUKE's: which of the two a wrong call meant can't be told, so it stays unflagged.
                var declared = scope.ByMessage ? cls.Members.Where(m => !m.Modifiers.Any(SyntaxKind.OverrideKeyword)).SelectMany(m => m switch
                {
                    MethodDeclarationSyntax method => [method.Identifier.Text],
                    PropertyDeclarationSyntax property => [property.Identifier.Text],
                    FieldDeclarationSyntax field => field.Declaration.Variables.Select(v => v.Identifier.Text),
                    _ => (IEnumerable<string>)[],
                }).ToHashSet(StringComparer.Ordinal) : [];
                foreach (var usage in cls.AttributeLists.SelectMany(l => l.Attributes).Where(a => Syntax.AttributeName(a) == "AttributeUsage")) yield return usage.Span;
                foreach (var node in cls.DescendantNodes(n => n == cls || n is not BaseTypeDeclarationSyntax))
                {
                    switch (node)
                    {
                        case ConstructorInitializerSyntax { ThisOrBaseKeyword: var keyword } toBase when keyword.IsKind(SyntaxKind.BaseKeyword):
                            yield return TextSpan.FromBounds(toBase.SpanStart, toBase.ArgumentList.OpenParenToken.Span.End);
                            break;
                        case MethodDeclarationSyntax m when Overrides(m, m.Identifier):
                            yield return m.Identifier.Span;
                            // `Run<T>(T options = null)`: that T is a class was said in NUKE's.
                            foreach (var p in m.ParameterList.Parameters.Where(p => p.Default is not null && m.TypeParameterList?.Parameters.Any(t => t.Identifier.Text == p.Type?.ToString()) == true)) yield return p.Identifier.Span;
                            break;
                        case PropertyDeclarationSyntax p when Overrides(p, p.Identifier): yield return p.Identifier.Span; break;
                        case SimpleNameSyntax name when inherited.Contains(name.Identifier.Text) && !declared.Contains(name.Identifier.Text) && !(scope.ByMessage && name.Parent is AttributeSyntax)
                            && (name.Parent is not MemberAccessExpressionSyntax access || access.Expression == name || access.Expression is ThisExpressionSyntax or BaseExpressionSyntax
                                || (access.Expression is ObjectCreationExpressionSyntax { Type: var made } && SimpleName(made) == cls.Identifier.Text)):
                            yield return name.Span;
                            break;
                    }
                }
                yield break;
            }

            if (scope.ConvertsTo is not null) yield break; // a use is an error only where it is text
            var own = anchor is BaseTypeDeclarationSyntax ? anchor.DescendantNodes(n => n == anchor || n is not MemberDeclarationSyntax) : Own(anchor);
            foreach (var node in own)
            {
                switch (node)
                {
                    case AttributeSyntax a when names.Contains($"[{a.Name}]"):
                        yield return a.Name.Span;
                        foreach (var set in a.ArgumentList?.Arguments.Select(x => x.NameEquals).OfType<NameEqualsSyntax>() ?? []) yield return set.Span;
                        break;
                    case GenericNameSyntax g when g.TypeArgumentList.Arguments.Any(IsIt): yield return g.Span; break;
                    case ObjectCreationExpressionSyntax n when IsIt(n.Type): yield return TextSpan.FromBounds(n.SpanStart, n.Type.Span.End); break;
                    case CastExpressionSyntax c when IsIt(c.Type): yield return TextSpan.FromBounds(c.SpanStart, c.CloseParenToken.Span.End); break;
                    case DeclarationPatternSyntax d when IsIt(d.Type): yield return d.Type.Span; break;
                }
            }

            bool IsIt(TypeSyntax type) => SimpleName(type) is { } name && names.Contains(name);
            bool Overrides(MemberDeclarationSyntax member, SyntaxToken name) => member.Modifiers.Any(SyntaxKind.OverrideKeyword)
                && (inherited.Contains(name.Text) || name.Text is "TypeId" or "Match" or "IsDefaultAttribute");
        }

        // Where a marker on this node claims (before the nested statements are taken out), and whether it has every error there:
        // the code is then one name, the rule's. Anywhere else it has only what its rule is about (MarkerClaims).
        private static IEnumerable<(TextSpan Span, bool Whole)> Claimed(SyntaxNode anchor, IReadOnlyCollection<string> names)
        {
            switch (anchor)
            {
                case BaseTypeDeclarationSyntax type:
                    return type.AttributeLists.SelectMany(l => l.Attributes)
                        .Where(a => names.Contains(Syntax.AttributeName(a))).Select(a => (a.Span, false))
                        .Concat((type.BaseList?.Types ?? default).Where(t => SimpleName(t.Type) is { } n && (names.Contains(n) || (n.EndsWith("Attribute", StringComparison.Ordinal) && names.Contains(n[..^"Attribute".Length])))).Select(t => (t.Span, true)))
                        // `where T : INukeBuild` left in place under a marker (a directive around it).
                        .Concat(Syntax.ConstraintClauses(type).SelectMany(c => c.Constraints).OfType<TypeConstraintSyntax>()
                            .Where(c => SimpleName(c.Type) is { } n && names.Contains(n)).Select(c => (c.Span, true)));
                case BaseNamespaceDeclarationSyntax:
                    return [];
                default:
                    return [(anchor.Span, anchor is UsingDirectiveSyntax)];
            }
        }

        public static SimpleNameSyntax? Called(InvocationExpressionSyntax invocation) => invocation.Expression switch
        {
            MemberAccessExpressionSyntax access => access.Name,
            MemberBindingExpressionSyntax binding => binding.Name,
            SimpleNameSyntax name => name,
            _ => null,
        };

        // The members a marker flags at their declaration: only when the marker is about the declaration, which
        // shows in its head (an attribute, the declared type or the member's own name is one the rule names).
        // A marker that sits on a target because of a call in its chain doesn't flag the target. Types aren't
        // here at all: every error in the build that mentions the class would otherwise ride on its marker.
        private static IEnumerable<string> Declared(SyntaxNode anchor, IReadOnlyCollection<string> names)
        {
            var (declared, type) = anchor switch
            {
                BaseFieldDeclarationSyntax field => (field.Declaration.Variables.Select(v => v.Identifier.Text).ToList(), field.Declaration.Type),
                PropertyDeclarationSyntax property => ([property.Identifier.Text], property.Type),
                MethodDeclarationSyntax method => ([method.Identifier.Text], method.ReturnType),
                _ => ((List<string>)[], (TypeSyntax?)null),
            };
            if (type is null) return [];
            var head = ((MemberDeclarationSyntax)anchor).AttributeLists.SelectMany(l => l.Attributes).Select(Syntax.AttributeName)
                .Concat(type.DescendantNodesAndSelf().OfType<SimpleNameSyntax>().Select(n => n.Identifier.Text))
                .Concat(declared);
            return head.Any(names.Contains) ? declared : [];
        }

        public static string? SimpleName(TypeSyntax? type) => type switch
        {
            QualifiedNameSyntax q => q.Right.Identifier.Text,
            AliasQualifiedNameSyntax a => a.Name.Identifier.Text,
            SimpleNameSyntax s => s.Identifier.Text,
            _ => null,
        };
    }
}
