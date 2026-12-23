using System.Collections.Generic;
using Tamp.Scaffold;

namespace Tamp.Cli.Scaffold.Templates;

/// <summary>
/// What the embedded templates have in common: the list of files, the frame of <c>Build.cs</c>, and
/// the targets that are the same in more than one template. One copy, so a wrapper call that is
/// wrong is wrong (and fixed) in one place (#236).
/// </summary>
internal static class BuildScaffold
{
    internal const string ArtifactsPath = """
            static AbsolutePath Artifacts => RootDirectory / "artifacts";
        """;

    internal const string ArtifactsAndNupkgPaths = $"""
        {ArtifactsPath}
            static AbsolutePath NupkgOut => Artifacts / "nupkg";
        """;

    /// <summary>The five files every template writes, around its own <c>Build.cs</c>.</summary>
    internal static IEnumerable<FileSpec> Files(ScaffoldContext ctx, string buildCs)
    {
        yield return new FileSpec(ctx.RepoRoot / "build" / "Build.cs", buildCs, WriteMode.Create);
        yield return new FileSpec(ctx.RepoRoot / "build" / "Build.csproj", MinimalTemplate.RenderBuildCsproj(ctx), WriteMode.Create);
        yield return new FileSpec(ctx.RepoRoot / ".config" / "dotnet-tools.json", MinimalTemplate.RenderToolsJson(ctx), WriteMode.SkipIfExists);
        yield return new FileSpec(ctx.RepoRoot / "tamp.sh", MinimalTemplate.RenderTampSh(), WriteMode.SkipIfExists) { Executable = true };
        yield return new FileSpec(ctx.RepoRoot / "tamp.cmd", MinimalTemplate.RenderTampCmd(), WriteMode.SkipIfExists);
    }

    /// <summary>
    /// <c>[Solution]</c>, with a path when auto-discovery would not find the solution <c>tamp init</c> was given (#273).
    /// </summary>
    private static string SolutionAttribute(ScaffoldContext ctx) => ctx.SolutionAttributePath is { } path
        ? $"[Solution(\"{path.Replace("\\", "\\\\").Replace("\"", "\\\"")}\")]"
        : "[Solution]";

    /// <summary>
    /// A whole <c>Build.cs</c>: parameters, solution, <paramref name="paths"/>, Clean / Restore / Compile,
    /// then the template's own <paramref name="targets"/>.
    /// </summary>
    internal static string BuildCs(ScaffoldContext ctx, SharedTargets shared, string paths, string targets) => $$"""
        using Tamp;
        using Tamp.NetCli.V10;

        sealed class Build : TampBuild
        {
            public static int Main(string[] args) => Execute<Build>(args);

            [Parameter("Build configuration")]
            Configuration Configuration = IsLocalBuild ? Configuration.Debug : Configuration.Release;

            {{SolutionAttribute(ctx)}} readonly Solution Solution = null!;

        {{paths}}

            Target Clean => _ => _.Executes(() => CleanArtifacts());

        {{shared.RestoreAndCompile}}

        {{targets}}
        }

        """;
}

/// <summary>The targets more than one template uses, in one settings style.</summary>
internal sealed record SharedTargets(string RestoreAndCompile, string TestSolution, string Pack)
{
    internal static SharedTargets For(SettingsStyle style) => style == SettingsStyle.Init ? Init : Fluent;

    private static readonly SharedTargets Fluent = new(
        RestoreAndCompile: """
                Target Restore => _ => _
                    .Internal()
                    .Executes(() => DotNet.Restore(s => s.SetProject(Solution.Path)));

                Target Compile => _ => _
                    .DependsOn(Restore)
                    .Executes(() => DotNet.Build(s => s
                        .SetProject(Solution.Path)
                        .SetConfiguration(Configuration)
                        .SetNoRestore(true)));
            """,
        TestSolution: """
                Target Test => _ => _
                    .DependsOn(Compile)
                    .Executes(() => DotNet.Test(s => s
                        .SetProject(Solution.Path)
                        .SetConfiguration(Configuration)
                        .SetNoBuild(true)));
            """,
        Pack: """
                Target Pack => _ => _
                    .DependsOn(Compile)
                    .Executes(() => DotNet.Pack(s => s
                        .SetProject(Solution.Path)
                        .SetConfiguration(Configuration)
                        .SetOutput(NupkgOut)
                        .SetNoBuild(true)));
            """);

    private static readonly SharedTargets Init = new(
        RestoreAndCompile: """
                Target Restore => _ => _
                    .Internal()
                    .Executes(() => DotNet.Restore(new DotNetRestoreSettings
                    {
                        Project = Solution.Path,
                    }));

                Target Compile => _ => _
                    .DependsOn(Restore)
                    .Executes(() => DotNet.Build(new DotNetBuildSettings
                    {
                        Project = Solution.Path,
                        Configuration = Configuration,
                        NoRestore = true,
                    }));
            """,
        TestSolution: """
                Target Test => _ => _
                    .DependsOn(Compile)
                    .Executes(() => DotNet.Test(new DotNetTestSettings
                    {
                        Project = Solution.Path,
                        Configuration = Configuration,
                        NoBuild = true,
                    }));
            """,
        Pack: """
                Target Pack => _ => _
                    .DependsOn(Compile)
                    .Executes(() => DotNet.Pack(new DotNetPackSettings
                    {
                        Project = Solution.Path,
                        Configuration = Configuration,
                        Output = NupkgOut,
                        NoBuild = true,
                    }));
            """);
}
