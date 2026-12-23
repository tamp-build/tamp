using System;
using Tamp;
using Tamp.NetCli.V10;

// Migrate corpus, case "drifted": in the NUKE build, Sign put itself in front of Pack with DependentFor, which
// Tamp does not have. The migration marks that call and leaves it. In the migrated copy the marker has been
// "resolved" by deleting the call without restating the edge (Pack.DependsOn(Sign)): the build compiles and
// Pack no longer waits for Sign. That is the difference the graph-parity diff exists to name.
class Build : TampBuild
{
    public static int Main(string[] args) => Execute<Build>(args);

    Target Compile => _ => _
        .Executes(() => DotNet.Build(s => s.SetProject("Example.sln")));

    Target Sign => _ => _
        .DependsOn(Compile)
        .Executes(() => Console.WriteLine("signed"));

    Target Pack => _ => _
        .DependsOn(Compile)
        .Executes(() => DotNet.Pack(s => s
            .SetProject("Example.sln")
            .SetNoBuild(true)));

    Target Publish => _ => _.Default()
        .DependsOn(Pack)
        .Executes(() => Console.WriteLine("published"));
}
