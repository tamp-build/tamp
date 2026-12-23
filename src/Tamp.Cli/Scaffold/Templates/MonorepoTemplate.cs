using System.Collections.Generic;
using Tamp.Scaffold;

namespace Tamp.Cli.Scaffold.Templates;

/// <summary>
/// Monorepo-shaped scaffold: per-project Compile / Test fan-out using Tamp's
/// existing topological-order facilities, plus a default <c>Ci</c> aggregate
/// target that walks every solution member.
/// Filed under TAM-122.
/// </summary>
/// <remarks>
/// Adopter signal:
/// <code>tamp init --template monorepo</code>
/// Differs from <see cref="MinimalTemplate"/> in two ways:
/// <list type="bullet">
///   <item>The Test target enumerates every <c>*.Tests</c> project in the solution
///         rather than running the whole solution at once — a single failing
///         project surfaces in the per-target output instead of being buried
///         in a 2000-line log.</item>
///   <item>A <c>Ci</c> aggregate runs Compile + Test + Pack as the entry point
///         CI runners invoke — Tamp picks the <c>Ci</c>-named target as default
///         when no <c>.Default()</c> is set.</item>
/// </list>
/// </remarks>
public sealed class MonorepoTemplate : IScaffoldTemplate
{
    public string Name => "monorepo";
    public string Description => "Monorepo scaffold: per-project Test fan-out + Ci aggregate, Pack output dir.";
    public string MinimumTampCoreVersion => "1.3.0";

    public IEnumerable<FileSpec> Render(ScaffoldContext ctx) => BuildScaffold.Files(ctx, RenderBuildCs(ctx));

    internal static string RenderBuildCs(ScaffoldContext ctx)
    {
        var shared = SharedTargets.For(ctx.SettingsStyle);
        var testProject = ctx.SettingsStyle == SettingsStyle.Init ? TestProjectInit : TestProjectFluent;
        return BuildScaffold.BuildCs(ctx, shared, BuildScaffold.ArtifactsAndNupkgPaths, $$"""
                // Fan-out: every *.Tests project in the solution gets its own
                // dotnet test invocation. A single project's failure surfaces in
                // the per-target output instead of being buried in a giant log.
                Target Test => _ => _
                    .DependsOn(Compile)
                    .Executes(() => Solution.Projects
                        .Where(project => project.Name.EndsWith(".Tests", StringComparison.Ordinal))
            {{testProject}}

            {{shared.Pack}}

                // CI entry point — no .Default() set, so `tamp` with no args picks
                // the `Ci`-named target by convention. CI runners invoke `tamp Ci`
                // explicitly; this gives both the same behavior.
                Target Ci => _ => _
                    .DependsOn(Compile, Test, Pack);
            """);
    }

    private const string TestProjectFluent = """
                    .Select(project => DotNet.Test(s => s
                        .SetProject(project.Path)
                        .SetConfiguration(Configuration)
                        .SetNoBuild(true))));
        """;

    private const string TestProjectInit = """
                    .Select(project => DotNet.Test(new DotNetTestSettings
                    {
                        Project = project.Path,
                        Configuration = Configuration,
                        NoBuild = true,
                    })));
        """;
}
