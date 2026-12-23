using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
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

    // The call on the chain -> the list it goes to. NUKE's Try* forms declare the same edge, conditionally.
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

        var targets = new List<Declared>();
        foreach (var property in roots.SelectMany(r => r.DescendantNodes().OfType<PropertyDeclarationSyntax>()))
        {
            if (RightmostName(property.Type) != "Target") continue;
            var name = property.Identifier.Text;
            var target = targets.FirstOrDefault(t => t.Name == name);
            if (target is null)
            {
                var span = property.GetLocation().GetLineSpan();
                targets.Add(target = new Declared(name, property.SyntaxTree.FilePath.Replace('\\', '/'), span.StartLinePosition.Line + 1));
            }
            ReadChain(property, target);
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
                Unresolved = t.Unresolved,
            }).ToList(),
            InheritedFrom = inheritedFrom,
        };
    }

    // `Target X => _ => _.A(..).B(..)`: the calls on the chain that starts at the lambda's parameter. A call
    // inside an argument (the body of Executes) is not on the chain and is not read.
    private static void ReadChain(PropertyDeclarationSyntax property, Declared target)
    {
        if (property.ExpressionBody?.Expression is not LambdaExpressionSyntax { ExpressionBody: { } body } lambda
            || Parameter(lambda) is not { } parameter)
        {
            target.Unresolved.Add("(the target is not written as a fluent chain, so its edges were not read)");
            return;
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
            return;
        }

        calls.Reverse(); // source order
        foreach (var call in calls)
        {
            var called = ((MemberAccessExpressionSyntax)call.Expression).Name;
            var method = called.Identifier.Text;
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
            foreach (var n in names.OfType<string>()) target.Add(list, n);
        }
    }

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

    private sealed class Declared(string name, string file, int line)
    {
        private readonly Dictionary<string, List<string>> _edges = new(StringComparer.Ordinal);

        public string Name => name;
        public string File => file;
        public int Line => line;
        public List<string> Unresolved { get; } = [];

        public void Add(string list, string target)
        {
            if (!_edges.TryGetValue(list, out var names)) _edges[list] = names = [];
            if (!names.Contains(target, StringComparer.Ordinal)) names.Add(target);
        }

        public IReadOnlyList<string> Of(string list) => _edges.TryGetValue(list, out var names) ? names : [];
    }
}
