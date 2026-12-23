using System.Collections.Generic;
using Tamp.Scaffold;

namespace Tamp.Cli.Scaffold.Templates;

/// <summary>
/// Library-shaped scaffold: minimal targets (Clean / Restore / Compile / Test) plus
/// a typed <c>Pack</c> target that emits NuGet packages, and an optional <c>Publish</c>
/// target that pushes to a registry. Filed under TAM-122.
/// </summary>
/// <remarks>
/// Adopter signal:
/// <code>tamp init --template library</code>
/// Differs from <see cref="MinimalTemplate"/> by adding a typed Pack target sized for
/// the typical "we're shipping nupkgs" adopter — most common shape across the satellite
/// ecosystem and Tamp's own dogfood build.
/// </remarks>
public sealed class LibraryTemplate : IScaffoldTemplate
{
    public string Name => "library";
    public string Description => "Library scaffold: Clean / Restore / Compile / Test + typed Pack target with nupkg output dir.";
    public string MinimumTampCoreVersion => "1.3.0";

    public IEnumerable<FileSpec> Render(ScaffoldContext ctx) => BuildScaffold.Files(ctx, RenderBuildCs(ctx));

    internal static string RenderBuildCs(ScaffoldContext ctx)
    {
        var shared = SharedTargets.For(ctx.SettingsStyle);
        return BuildScaffold.BuildCs(ctx, shared, BuildScaffold.ArtifactsAndNupkgPaths, $$"""
            {{shared.TestSolution}}

            {{shared.Pack}}

                Target Default => _ => _
                    .Default()
                    .DependsOn(Pack);
            """);
    }
}
