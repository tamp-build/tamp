using System;
using Nuke.Common;
using static Nuke.Common.Tools.DotNet.DotNetTasks;

// Migrate corpus, case "drifted": in the NUKE build, Sign put itself in front of Pack with DependentFor, which
// Tamp does not have. The migration marks that call and leaves it. In the migrated copy the marker has been
// "resolved" by deleting the call without restating the edge (Pack.DependsOn(Sign)): the build compiles and
// Pack no longer waits for Sign. That is the difference the graph-parity diff exists to name.
class Build : NukeBuild
{
    public static int Main() => Execute<Build>(x => x.Publish);

    Target Compile => _ => _
        .Executes(() => DotNetBuild(s => s.SetProjectFile("Example.sln")));

    Target Sign => _ => _
        .DependsOn(Compile)
        .DependentFor(Pack)
        .Executes(() => Console.WriteLine("signed"));

    Target Pack => _ => _
        .DependsOn(Compile)
        .Executes(() => DotNetPack(s => s
            .SetProject("Example.sln")
            .EnableNoBuild()));

    Target Publish => _ => _
        .DependsOn(Pack)
        .Executes(() => Console.WriteLine("published"));
}
