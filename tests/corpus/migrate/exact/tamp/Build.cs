using System;
using Tamp;
using Tamp.NetCli.V10;

// Migrate corpus, case "exact": every edge kind NUKE and Tamp share, written the way Tamp also accepts it.
// The migrated build compiles as it is, and its target graph is the same as this one.
class Build : TampBuild
{
    public static int Main(string[] args) => Execute<Build>(args);

    // TAMP-MIGRATE(injection.secret): The field is now a Secret: pass it where a Secret is accepted, or call .Reveal() where the plain value is needed (TAMP004).
    [Secret] readonly Secret NuGetApiKey;

    AbsolutePath ArtifactsDirectory => RootDirectory / "artifacts";

    Target Clean => _ => _
        .Before(Restore)
        .Executes(() => ArtifactsDirectory.DeleteDirectory().CreateDirectory());

    Target Restore => _ => _
        .Executes(() => DotNet.Restore(s => s.SetProject("Example.sln")));

    Target Compile => _ => _
        .DependsOn(Restore)
        .Executes(() => DotNet.Build(s => s
            .SetProject("Example.sln")
            .SetNoRestore(true)));

    Target Test => _ => _
        .DependsOn(Compile)
        .After(Clean)
        .Triggers(Report)
        .Executes(() => DotNet.Test(s => s
            .SetProject("Example.sln")
            .SetNoBuild(true)));

    Target Report => _ => _
        .Executes(() => Console.WriteLine("report"));

    Target Pack => _ => _.Default()
        .DependsOn(Compile, Test)
        .Produces(ArtifactsDirectory / "*.nupkg")
        .Executes(() => DotNet.Pack(s => s
            .SetProject("Example.sln")
            .SetNoBuild(true)
            .SetOutput(ArtifactsDirectory)));

    Target Announce => _ => _
        .TriggeredBy(Pack)
        .Executes(() => Console.WriteLine("packed"));
}
