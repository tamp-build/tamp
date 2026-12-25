using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tamp.Migrate.Rewriting;

namespace Tamp.Migrate.Verify;

/// <summary>
/// Whether Tamp finds the solution of a build's <c>[Solution]</c>, read from the source and asked of Tamp itself. For a build that
/// stops before it gets there, at a tool this machine doesn't have (tamp-build/tamp#381).
/// </summary>
internal static class InjectedSolution
{
    /// <param name="buildRoot">The build project's directory (absolute): Tamp looks for the root directory from there up.</param>
    /// <param name="sources">The build's C# files.</param>
    /// <returns>Why it doesn't, in Tamp's words; null when it does, or that can't be told from the source.</returns>
    public static string? Problem(string buildRoot, IReadOnlyList<SourceFile> sources)
    {
        var roots = sources.Select(s => CSharpSyntaxTree.ParseText(s.Text).GetRoot()).ToList();
        var classes = roots.SelectMany(r => r.DescendantNodes().OfType<ClassDeclarationSyntax>()).ToList();
        if (classes.Any(c => c.Identifier.ValueText == nameof(SolutionAttribute))) return null; // not Tamp's
        // Only the members of the class that is run are filled in.
        var run = roots.SelectMany(r => r.DescendantNodes().OfType<GenericNameSyntax>())
            .Where(g => g is { Identifier.ValueText: nameof(TampBuild.Execute), TypeArgumentList.Arguments.Count: 1 })
            .Select(g => g.TypeArgumentList.Arguments[0].ToString()).ToHashSet(StringComparer.Ordinal);
        if (TampBuild.LocateRootDirectory(buildRoot) is not { } root) return null;

        foreach (var member in classes.Where(c => run.Contains(c.Identifier.ValueText)).SelectMany(c => c.Members))
        {
            var name = member switch
            {
                FieldDeclarationSyntax f => f.Declaration.Variables[0].Identifier.ValueText,
                PropertyDeclarationSyntax { AccessorList: { } accessors } p when accessors.Accessors.Any(a => a.Kind() is SyntaxKind.SetAccessorDeclaration or SyntaxKind.InitAccessorDeclaration) => p.Identifier.ValueText,
                _ => null,
            };
            if (name is null || member.Modifiers.Any(SyntaxKind.StaticKeyword)) continue;
            foreach (var attribute in member.AttributeLists.SelectMany(l => l.Attributes).Where(a => a.Name.ToString() is "Solution" or "SolutionAttribute" or "Tamp.Solution"))
            {
                if (Of(attribute) is not { } solution) continue;
                try { solution.LocateSolutionFor(AbsolutePath.Create(root)); }
                catch (InvalidOperationException ex) { return $"`{name}`: {BuildStarter.OneLine(ex.Message)}"; }
            }
        }
        return null;
    }

    // [Solution], [Solution("a.sln")] or [Solution(Path = "a.sln")]. Anything else has to be computed.
    private static SolutionAttribute? Of(AttributeSyntax attribute) => attribute.ArgumentList?.Arguments switch
    {
        null or [] => new SolutionAttribute(),
        [{ NameEquals: null or { Name.Identifier.ValueText: nameof(SolutionAttribute.Path) }, Expression: LiteralExpressionSyntax { Token.Value: string path } }]
            when !string.IsNullOrWhiteSpace(path) => new SolutionAttribute(path),
        _ => null,
    };
}
