using System;
using Nuke.Common;
using Nuke.Common.IO;
using static Nuke.Common.Tools.DotNet.DotNetTasks;

// Migrate corpus, case "exact": every edge kind NUKE and Tamp share, written the way Tamp also accepts it.
// The migrated build compiles as it is, and its target graph is the same as this one.
class Build : NukeBuild
{
    public static int Main() => Execute<Build>(x => x.Pack);

    [Secret] [Parameter] readonly string NuGetApiKey;

    AbsolutePath ArtifactsDirectory => RootDirectory / "artifacts";

    Target Clean => _ => _
        .Before(Restore)
        .Executes(() => ArtifactsDirectory.CreateOrCleanDirectory());

    Target Restore => _ => _
        .Executes(() => DotNetRestore(s => s.SetProjectFile("Example.sln")));

    Target Compile => _ => _
        .DependsOn(Restore)
        .Executes(() => DotNetBuild(s => s
            .SetProjectFile("Example.sln")
            .EnableNoRestore()));

    Target Test => _ => _
        .DependsOn(Compile)
        .After(Clean)
        .Triggers(Report)
        .Executes(() => DotNetTest(s => s
            .SetProjectFile("Example.sln")
            .EnableNoBuild()));

    Target Report => _ => _
        .Executes(() => Console.WriteLine("report"));

    Target Pack => _ => _
        .DependsOn(Compile, Test)
        .Produces(ArtifactsDirectory / "*.nupkg")
        .Executes(() => DotNetPack(s => s
            .SetProject("Example.sln")
            .EnableNoBuild()
            .SetOutputDirectory(ArtifactsDirectory)));

    Target Announce => _ => _
        .TriggeredBy(Pack)
        .Executes(() => Console.WriteLine("packed"));
}
