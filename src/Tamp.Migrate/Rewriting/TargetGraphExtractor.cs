using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tamp.Migrate.Report;
using Tamp.Migrate.Verify;

namespace Tamp.Migrate.Rewriting;

/// <summary>
/// Reads the NUKE target graph out of the build's source (ADR 0021, design point 3): every
/// <c>Target X =&gt; _ =&gt; _…</c> and the <c>DependsOn</c> / <c>DependentFor</c> / <c>Before</c> / <c>After</c> /
/// <c>Triggers</c> / <c>TriggeredBy</c> calls on its fluent chain. Syntax only, like the rest of the rewrite: no
/// NUKE restore, no compilation. So it can miss something, and the parity check must not call a graph with a hole in it
/// a match. Every call on a chain is therefore either one of NUKE's own, whose effect on the graph is known, or it is
/// recorded as not read; <see cref="GraphScope"/> does the same for everything around the chains.
/// </summary>
internal static class TargetGraphExtractor
{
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

    // The rest of NUKE's ITargetDefinition (9.0.4): no edge. Base and Inherit are read separately.
    private static readonly HashSet<string> OtherCalls = new(StringComparer.Ordinal)
    {
        "AssuredAfterFailure", "Consumes", "Description", "Executes", "OnlyWhenDynamic", "OnlyWhenStatic", "Partition",
        "ProceedAfterFailure", "Produces", "Requires", "Unlisted", "WhenSkipped",
    };

    private const int UnresolvedTextLimit = 120;
    private const string NotAChain = "(the target is not written as a fluent chain, so its edges were not read)";

    /// <param name="source">The build's C# files, as a compilation without references.</param>
    /// <param name="project">The build project and the props and targets files MSBuild adds to it: path and text.</param>
    /// <param name="parameters">The files in <c>.nuke</c>: path and text.</param>
    /// <param name="evaluate">Asks MSBuild what the build project compiles. Not called for a build that isn't NUKE's.</param>
    /// <returns>
    /// The graph, or null when no class in <paramref name="source"/> derives from <c>NukeBuild</c>: the source is
    /// not a NUKE build (it may be one already migrated), so whatever targets it has are not NUKE's.
    /// </returns>
    public static NukeTargetGraph? Extract(CSharpCompilation source, IReadOnlyList<(string Path, string Text)> project, IReadOnlyList<(string Path, string Text)> parameters,
        Func<ProjectEvaluation>? evaluate)
    {
        var scope = new GraphScope(source);
        if (scope.BuildClasses.Count == 0) return null;
        var evaluated = evaluate?.Invoke();
        scope.ReadCompiled(evaluated);
        scope.ReadProject(project.Concat(evaluated?.Imports ?? []).Distinct().ToList());

        var declarations = source.SyntaxTrees.SelectMany(t => t.GetRoot().DescendantNodes().OfType<PropertyDeclarationSyntax>())
            .Where(p => GraphScope.IsTarget(p.Type))
            .Select(p => (Property: p, Type: p.Parent is BaseTypeDeclarationSyntax type ? scope.Declared(type) : null))
            .Where(d => d.Type is not null && scope.InBuild.Contains(d.Type)).Select(d => (d.Property, Type: d.Type!))
            .ToList();

        // The names that are declared for something NUKE does not run: an edge that names one could mean either.
        var notRun = declarations.Where(d => !scope.IsListed(d.Property, d.Type)).Select(d => d.Property.Identifier.ValueText).ToHashSet(StringComparer.Ordinal);
        var chosen = new List<(List<(PropertyDeclarationSyntax Property, INamedTypeSymbol Type)> Effective, List<(PropertyDeclarationSyntax Property, INamedTypeSymbol Type)> All)>();
        foreach (var sameName in declarations.Where(d => scope.IsListed(d.Property, d.Type)).GroupBy(d => d.Property.Identifier.ValueText, StringComparer.Ordinal))
        {
            // An override replaces the target it overrides, edges and all, and a class's own target the one of an interface.
            var all = sameName.ToList();
            var own = all.Where(d => d.Type.TypeKind == TypeKind.Class && d.Property.ExplicitInterfaceSpecifier is null).ToList();
            var effective = all.Where(d => !all.Any(other => scope.Derives(other.Type, d.Type)) && (own.Count == 0 || d.Type.TypeKind == TypeKind.Class)).ToList();
            chosen.Add((effective, all));
            if (all.Any(d => d.Type.TypeKind == TypeKind.Class && !effective.Contains(d)) && !effective.Any(d => d.Property.Modifiers.Any(SyntaxKind.OverrideKeyword))) notRun.Add(sameName.Key);
            if (all.Count(d => d.Type.TypeKind == TypeKind.Interface) > 1 && all.Any(d => d.Property.Modifiers.Any(SyntaxKind.NewKeyword))) notRun.Add(sameName.Key);
            if (own.Count > 0 && all.Count > own.Count && (own.Any(d => scope.AccessibilityOf(d.Property) != Accessibility.Public) || all.Any(d => d.Property.ExplicitInterfaceSpecifier is not null)))
                scope.AddGap($"{sameName.Key} is declared by a class and an interface in a way that NUKE may not start with (it wants the class's to be public), so which one it ran was not determined.");
        }

        var targets = new List<Declared>();
        foreach (var (effective, all) in chosen)
        {
            var first = effective[0].Property;
            var target = new Declared(first.Identifier.ValueText, first.SyntaxTree.FilePath.Replace('\\', '/'), first.GetLocation().GetLineSpan().StartLinePosition.Line + 1);
            targets.Add(target);
            if (effective.Count > 1) target.Unresolved.Add($"(declared {effective.Count} times, on {string.Join(", ", effective.Select(d => d.Type.Name).Distinct(StringComparer.Ordinal))})");
            foreach (var (property, type) in effective) ReadWithBase(property, type, all, scope, notRun, target);
        }
        var (defaults, defaultsFrom) = scope.ReadDefaults(parameters, targets.Select(t => t.Name).ToList());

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
            DefaultTargets = defaults,
            DefaultTargetsFrom = defaultsFrom,
            InheritedFrom = scope.External.ToList(),
            Gaps = scope.Gaps.ToList(),
        };
    }

    // The declaration's own chain and, where it calls `.Base()`, that of the declaration it overrides.
    private static void ReadWithBase(
        PropertyDeclarationSyntax property, INamedTypeSymbol type, List<(PropertyDeclarationSyntax Property, INamedTypeSymbol Type)> sameName, GraphScope scope, HashSet<string> notRun, Declared target)
    {
        if (!ReadChain(property, scope, notRun, target)) return;
        var above = sameName.Where(d => scope.Derives(type, d.Type)).ToList();
        var nearest = above.Where(d => !above.Any(other => scope.Derives(other.Type, d.Type))).ToList();
        if (nearest.Count == 0) target.Unresolved.Add(".Base()"); // a component's, declared in its package
        foreach (var (baseProperty, baseType) in nearest) ReadWithBase(baseProperty, baseType, sameName, scope, notRun, target);
    }

    // `Target X => _ => _.A(..).B(..)`: the calls on the chain that starts at the lambda's parameter. A call
    // inside an argument (the body of Executes) is not on the chain and is not read.
    // Returns whether the chain calls `.Base()`.
    private static bool ReadChain(PropertyDeclarationSyntax property, GraphScope scope, HashSet<string> notRun, Declared target)
    {
        if (property.ExpressionBody?.Expression is not LambdaExpressionSyntax { ExpressionBody: { } body } lambda
            || Parameter(lambda) is not { } parameter)
        {
            target.Unresolved.Add(NotAChain);
            return false;
        }

        // Only calls: a property or a conditional access on the chain is not something NUKE's interface has.
        var calls = new List<(InvocationExpressionSyntax Call, SimpleNameSyntax Name)>();
        var e = body;
        while (e is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax called } invocation)
        {
            calls.Add((invocation, called.Name));
            e = called.Expression;
        }
        // And the target definition itself goes nowhere else: `_.Description(Also(_))` could do anything with it.
        if (e is not IdentifierNameSyntax start || start.Identifier.ValueText != parameter || Uses(body, parameter) != 1)
        {
            target.Unresolved.Add(NotAChain);
            return false;
        }

        calls.Reverse(); // source order
        var callsBase = false;
        foreach (var (call, called) in calls)
        {
            var method = called.Identifier.ValueText;
            if (scope.DeclaresExtension(method)) target.Unresolved.Add(Written(called, call));
            else if (method == "Base" && call.ArgumentList.Arguments.Count == 0) callsBase = true;
            else if (EdgeCalls.TryGetValue(method, out var list)) ReadEdge(call, called, list, scope, notRun, target);
            else if (!OtherCalls.Contains(method)) target.Unresolved.Add(Written(called, call));
        }
        return callsBase;
    }

    private static void ReadEdge(InvocationExpressionSyntax call, SimpleNameSyntax called, string list, GraphScope scope, HashSet<string> notRun, Declared target)
    {
        var arguments = call.ArgumentList.Arguments;
        var names = arguments.Select(a => called is GenericNameSyntax ? SelectedMember(a.Expression) : NamedTarget(a.Expression))
            .Select(n => n is not null && (scope.IsOtherMember(n) || notRun.Contains(n)) ? null : n).ToList();
        // `.DependsOn<IPack>()` is every target IPack declares, which the build's source does not say.
        if (arguments.Count == 0 || names.Any(n => n is null)) target.Unresolved.Add(Written(called, call));
        foreach (var n in names.OfType<string>())
        {
            if (called.Identifier.ValueText.StartsWith("Try", StringComparison.Ordinal)) target.AddOptional(char.ToLowerInvariant(list[0]) + list[1..], n);
            else target.Add(list, n);
        }
    }

    // How often the lambda's parameter is used, not counting an inner lambda's parameter of the same name.
    private static int Uses(SyntaxNode body, string parameter) => body.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()
        .Count(id => id.Identifier.ValueText == parameter
            && id.Parent is not NameColonSyntax and not NameEqualsSyntax
            && !(id.Parent is MemberAccessExpressionSyntax member && member.Name == id)
            && !id.Ancestors().TakeWhile(a => a != body.Parent).OfType<LambdaExpressionSyntax>().Any(l => Declares(l, parameter)));

    private static bool Declares(LambdaExpressionSyntax lambda, string parameter) => lambda switch
    {
        SimpleLambdaExpressionSyntax simple => simple.Parameter.Identifier.ValueText == parameter,
        ParenthesizedLambdaExpressionSyntax several => several.ParameterList.Parameters.Any(p => p.Identifier.ValueText == parameter),
        _ => false,
    };

    private static string? Parameter(LambdaExpressionSyntax lambda) => lambda switch
    {
        SimpleLambdaExpressionSyntax simple => simple.Parameter.Identifier.ValueText,
        ParenthesizedLambdaExpressionSyntax { ParameterList.Parameters: [var only] } => only.Identifier.ValueText,
        _ => null,
    };

    // An argument of `.DependsOn(..)`: `Compile`, `this.Compile`, `nameof(Compile)`, `"Compile"`.
    private static string? NamedTarget(ExpressionSyntax e) => e switch
    {
        IdentifierNameSyntax id => id.Identifier.ValueText,
        MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } member => member.Name.Identifier.ValueText,
        LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.StringLiteralExpression) => literal.Token.ValueText,
        InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: "nameof" }, ArgumentList.Arguments: [{ Expression: var of }] } =>
            of is MemberAccessExpressionSyntax member ? member.Name.Identifier.ValueText : NamedTarget(of),
        _ => null,
    };

    // An argument of `.DependsOn<IPack>(..)`: `x => x.Pack`.
    private static string? SelectedMember(ExpressionSyntax e) =>
        e is LambdaExpressionSyntax { ExpressionBody: MemberAccessExpressionSyntax member } lambda
        && Parameter(lambda) is { } parameter
        && member.Expression is IdentifierNameSyntax receiver && receiver.Identifier.ValueText == parameter
            ? member.Name.Identifier.ValueText
            : null;

    private static string Written(SimpleNameSyntax called, InvocationExpressionSyntax call)
    {
        var text = string.Join(' ', ("." + called + call.ArgumentList).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return text.Length <= UnresolvedTextLimit ? text : text[..UnresolvedTextLimit] + "…";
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
