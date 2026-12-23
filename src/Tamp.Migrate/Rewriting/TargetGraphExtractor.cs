using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Tamp.Migrate.Report;

namespace Tamp.Migrate.Rewriting;

/// <summary>
/// Reads the NUKE target graph out of the build's source (ADR 0021, design point 3): every
/// <c>Target X =&gt; _ =&gt; _…</c> and the <c>DependsOn</c> / <c>DependentFor</c> / <c>Before</c> / <c>After</c> /
/// <c>Triggers</c> / <c>TriggeredBy</c> calls on its fluent chain. Syntax only, like the rest of the rewrite: no
/// NUKE restore, no compilation. What the syntax does not name (a component's targets, <c>.DependsOn&lt;T&gt;()</c>
/// with no argument, <c>.Inherit&lt;T&gt;()</c>) is recorded as not read rather than guessed.
/// </summary>
internal static class TargetGraphExtractor
{
    private const string NukeBuild = "NukeBuild";

    // The call on the chain -> the list it goes to. NUKE's Try* forms declare the edge only when the build has the
    // component, which the syntax can't always say, so they are recorded as conditional.
    private static readonly Dictionary<string, string> EdgeCalls = new(StringComparer.Ordinal)
    {
        ["DependsOn"] = "DependsOn", ["TryDependsOn"] = "DependsOn",
        ["DependentFor"] = "DependentFor", ["TryDependentFor"] = "DependentFor",
        ["Before"] = "Before", ["TryBefore"] = "Before",
        ["After"] = "After", ["TryAfter"] = "After",
        ["Triggers"] = "Triggers", ["TryTriggers"] = "Triggers",
        ["TriggeredBy"] = "TriggeredBy", ["TryTriggeredBy"] = "TriggeredBy",
    };

    private const int UnresolvedTextLimit = 120;

    // A target, or a call that declares an edge, in the text of an #if region. Text, because a disabled region has no syntax.
    private static readonly Regex GraphCode = new(
        @"\bTarget\s+\w+\s*(=>|\{|$)|\.\s*(Try)?(DependsOn|DependentFor|Before|After|Triggers|TriggeredBy)\s*[<(]|\.\s*(Inherit|Base)\s*[<(]",
        RegexOptions.CultureInvariant | RegexOptions.Multiline, TimeSpan.FromSeconds(2));

    /// <returns>
    /// The graph, or null when no class in <paramref name="trees"/> derives from <c>NukeBuild</c>: the source is
    /// not a NUKE build (it may be one already migrated), so whatever targets it has are not NUKE's.
    /// </returns>
    public static NukeTargetGraph? Extract(IReadOnlyList<SyntaxTree> trees)
    {
        var roots = trees.Select(t => t.GetRoot()).ToList();
        var types = roots.SelectMany(r => r.DescendantNodes().OfType<BaseTypeDeclarationSyntax>()).ToList();
        var classes = types.OfType<ClassDeclarationSyntax>().ToList();

        // The build class, and any class in the build's source that derives from it or that it derives from.
        var buildClasses = classes.Where(c => Bases(c).Contains(NukeBuild, StringComparer.Ordinal))
            .Select(c => c.Identifier.Text).ToHashSet(StringComparer.Ordinal);
        if (buildClasses.Count == 0) return null;
        while (classes.Any(c => !buildClasses.Contains(c.Identifier.Text) && Bases(c).Any(buildClasses.Contains) && buildClasses.Add(c.Identifier.Text))) { }

        var declaredTypes = types.Select(t => t.Identifier.Text).ToHashSet(StringComparer.Ordinal);
        var inheritedFrom = classes.Where(c => buildClasses.Contains(c.Identifier.Text))
            .SelectMany(Bases)
            .Where(b => b != NukeBuild && !declaredTypes.Contains(b))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

        // The types a build class is made of. A target on an interface nothing implements is not in NUKE's graph.
        var hierarchy = new Hierarchy(types);
        var inBuild = buildClasses.Concat(buildClasses.SelectMany(hierarchy.Ancestors)).ToHashSet(StringComparer.Ordinal);

        var declarations = roots.SelectMany(r => r.DescendantNodes().OfType<PropertyDeclarationSyntax>())
            .Where(p => RightmostName(p.Type) == "Target")
            .Select(p => (Property: p, Type: (p.Parent as BaseTypeDeclarationSyntax)?.Identifier.Text ?? ""))
            .Where(d => inBuild.Contains(d.Type))
            .ToList();

        var targets = new List<Declared>();
        foreach (var sameName in declarations.GroupBy(d => d.Property.Identifier.Text, StringComparer.Ordinal))
        {
            // An override replaces the target it overrides, edges and all.
            var effective = sameName.Where(d => !sameName.Any(other => hierarchy.Derives(other.Type, d.Type))).ToList();
            var first = effective[0].Property;
            var target = new Declared(sameName.Key, first.SyntaxTree.FilePath.Replace('\\', '/'), first.GetLocation().GetLineSpan().StartLinePosition.Line + 1);
            targets.Add(target);
            foreach (var (property, type) in effective) ReadWithBase(property, type, sameName.ToList(), hierarchy, target);
        }

        return new NukeTargetGraph
        {
            Targets = targets.Select(t => new NukeTarget
            {
                Name = t.Name,
                File = t.File,
                Line = t.Line,
                DependsOn = t.Of("DependsOn"),
                DependentFor = t.Of("DependentFor"),
                Before = t.Of("Before"),
                After = t.Of("After"),
                Triggers = t.Of("Triggers"),
                TriggeredBy = t.Of("TriggeredBy"),
                Optional = t.Optional,
                Unresolved = t.Unresolved,
            }).ToList(),
            InheritedFrom = inheritedFrom,
            Conditional = roots.SelectMany(ConditionalRegions).ToList(),
        };
    }

    // The declaration's own chain and, where it calls `.Base()`, that of the declaration it overrides.
    private static void ReadWithBase(
        PropertyDeclarationSyntax property, string type, List<(PropertyDeclarationSyntax Property, string Type)> sameName, Hierarchy types, Declared target)
    {
        if (!ReadChain(property, target)) return;
        var above = sameName.Where(d => types.Derives(type, d.Type)).ToList();
        var nearest = above.Where(d => !above.Any(other => types.Derives(other.Type, d.Type))).ToList();
        if (nearest.Count == 0) target.Unresolved.Add(".Base()"); // a component's, declared in its package
        foreach (var (baseProperty, baseType) in nearest) ReadWithBase(baseProperty, baseType, sameName, types, target);
    }

    // Every outermost #if … #endif with a target or an edge in it: which branch NUKE compiled is not in the syntax, so
    // neither the branch that was read nor the one that was skipped can be vouched for.
    private static IEnumerable<string> ConditionalRegions(SyntaxNode root)
    {
        var text = root.SyntaxTree.GetText();
        var depth = 0;
        DirectiveTriviaSyntax? opened = null;
        for (var d = root.GetFirstDirective(); d is not null; d = d.GetNextDirective())
        {
            if (d is IfDirectiveTriviaSyntax && depth++ == 0) opened = d;
            else if (d is EndIfDirectiveTriviaSyntax && depth > 0 && --depth == 0
                && GraphCode.IsMatch(text.ToString(TextSpan.FromBounds(opened!.Span.End, d.SpanStart)).ReplaceLineEndings("\n")))
                yield return $"{root.SyntaxTree.FilePath.Replace('\\', '/')}:{opened.GetLocation().GetLineSpan().StartLinePosition.Line + 1} {opened.ToString().Trim()}";
        }
    }

    // `Target X => _ => _.A(..).B(..)`: the calls on the chain that starts at the lambda's parameter. A call
    // inside an argument (the body of Executes) is not on the chain and is not read.
    // Returns whether the chain calls `.Base()`.
    private static bool ReadChain(PropertyDeclarationSyntax property, Declared target)
    {
        if (property.ExpressionBody?.Expression is not LambdaExpressionSyntax { ExpressionBody: { } body } lambda
            || Parameter(lambda) is not { } parameter)
        {
            target.Unresolved.Add("(the target is not written as a fluent chain, so its edges were not read)");
            return false;
        }

        var calls = new List<InvocationExpressionSyntax>();
        var e = body;
        while (true)
        {
            if (e is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax called } invocation)
            {
                calls.Add(invocation);
                e = called.Expression;
            }
            else if (e is MemberAccessExpressionSyntax member) e = member.Expression;
            else break;
        }
        if (e is not IdentifierNameSyntax start || start.Identifier.Text != parameter)
        {
            target.Unresolved.Add("(the target is not written as a fluent chain, so its edges were not read)");
            return false;
        }

        calls.Reverse(); // source order
        var callsBase = false;
        foreach (var call in calls)
        {
            var called = ((MemberAccessExpressionSyntax)call.Expression).Name;
            var method = called.Identifier.Text;
            if (method == "Base" && call.ArgumentList.Arguments.Count == 0)
            {
                callsBase = true;
                continue;
            }
            if (method == "Inherit")
            {
                target.Unresolved.Add(Written(called, call));
                continue;
            }
            if (!EdgeCalls.TryGetValue(method, out var list)) continue;

            var arguments = call.ArgumentList.Arguments;
            var names = arguments.Select(a => called is GenericNameSyntax ? SelectedMember(a.Expression) : NamedTarget(a.Expression)).ToList();
            // `.DependsOn<IPack>()` is every target IPack declares, which the build's source does not say.
            if (arguments.Count == 0 || names.Any(n => n is null)) target.Unresolved.Add(Written(called, call));
            foreach (var n in names.OfType<string>())
            {
                if (method.StartsWith("Try", StringComparison.Ordinal)) target.AddOptional(EdgeName(list), n);
                else target.Add(list, n);
            }
        }
        return callsBase;
    }

    private static string EdgeName(string list) => char.ToLowerInvariant(list[0]) + list[1..];

    private static string? Parameter(LambdaExpressionSyntax lambda) => lambda switch
    {
        SimpleLambdaExpressionSyntax simple => simple.Parameter.Identifier.Text,
        ParenthesizedLambdaExpressionSyntax { ParameterList.Parameters: [var only] } => only.Identifier.Text,
        _ => null,
    };

    // An argument of `.DependsOn(..)`: `Compile`, `this.Compile`, `nameof(Compile)`, `"Compile"`.
    private static string? NamedTarget(ExpressionSyntax e) => e switch
    {
        IdentifierNameSyntax id => id.Identifier.Text,
        MemberAccessExpressionSyntax member => member.Name.Identifier.Text,
        LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.StringLiteralExpression) => literal.Token.ValueText,
        InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: "nameof" }, ArgumentList.Arguments: [var of] } => NamedTarget(of.Expression),
        _ => null,
    };

    // An argument of `.DependsOn<IPack>(..)`: `x => x.Pack`.
    private static string? SelectedMember(ExpressionSyntax e) =>
        e is LambdaExpressionSyntax { ExpressionBody: MemberAccessExpressionSyntax member } lambda
        && Parameter(lambda) is { } parameter
        && member.Expression is IdentifierNameSyntax receiver && receiver.Identifier.Text == parameter
            ? member.Name.Identifier.Text
            : null;

    private static string Written(SimpleNameSyntax called, InvocationExpressionSyntax call)
    {
        var text = string.Join(' ', ("." + called + call.ArgumentList).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return text.Length <= UnresolvedTextLimit ? text : text[..UnresolvedTextLimit] + "…";
    }

    private static IEnumerable<string> Bases(ClassDeclarationSyntax c) =>
        c.BaseList?.Types.Select(t => RightmostName(t.Type)).OfType<string>() ?? [];

    private static string? RightmostName(TypeSyntax type) => type switch
    {
        QualifiedNameSyntax q => q.Right.Identifier.Text,
        AliasQualifiedNameSyntax a => a.Name.Identifier.Text,
        SimpleNameSyntax s => s.Identifier.Text,
        _ => null,
    };

    // The types declared in the build's source, by name (a partial type is one type), and what each derives from.
    private sealed class Hierarchy(IEnumerable<BaseTypeDeclarationSyntax> types)
    {
        private readonly ILookup<string, string> _bases = types
            .SelectMany(t => (t.BaseList?.Types.Select(b => RightmostName(b.Type)).OfType<string>() ?? []).Select(b => (Type: t.Identifier.Text, Base: b)))
            .ToLookup(x => x.Type, x => x.Base, StringComparer.Ordinal);

        public bool Derives(string type, string from) => type != from && Ancestors(type).Contains(from);

        public HashSet<string> Ancestors(string type)
        {
            var found = new HashSet<string>(StringComparer.Ordinal);
            var next = new Stack<string>([type]);
            while (next.TryPop(out var at))
                foreach (var b in _bases[at])
                    if (found.Add(b)) next.Push(b);
            return found;
        }
    }

    private sealed class Declared(string name, string file, int line)
    {
        private readonly Dictionary<string, List<string>> _edges = new(StringComparer.Ordinal);

        public string Name => name;
        public string File => file;
        public int Line => line;
        public List<string> Unresolved { get; } = [];
        public List<OptionalEdge> Optional { get; } = [];

        public void AddOptional(string edge, string target)
        {
            var added = new OptionalEdge(edge, target);
            if (!Optional.Contains(added)) Optional.Add(added);
        }

        public void Add(string list, string target)
        {
            if (!_edges.TryGetValue(list, out var names)) _edges[list] = names = [];
            if (!names.Contains(target, StringComparer.Ordinal)) names.Add(target);
        }

        public IReadOnlyList<string> Of(string list) => _edges.TryGetValue(list, out var names) ? names : [];
    }
}
