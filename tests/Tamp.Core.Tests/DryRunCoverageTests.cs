using System.IO;
using Xunit;

namespace Tamp.Core.Tests;

/// <summary>#289: what <c>--dry-run</c> says about async bodies and about a <c>--from</c> slice.</summary>
public sealed class DryRunCoverageTests
{
    private static TargetSpec Spec(string name, Target target)
        => ((TargetDefinition)target(new TargetDefinition())).Build(name);

    private static CommandPlan Plan(string executable) => new() { Executable = executable, Arguments = [] };

    private static (ExecutionResult Result, string Console) DryRun(TargetSpec[] specs, string root, params string[] slice)
    {
        var console = new StringWriter();
        var graph = new TargetGraph(specs.ToDictionary(s => s.Name, StringComparer.Ordinal));
        var runOnly = slice.Length == 0 ? null : new HashSet<string>(slice);
        return (new Executor(graph, ExecutionMode.DryRun, console, runOnly: runOnly).Run(root), console.ToString());
    }

    [Fact]
    public void An_Async_Command_Body_Is_Reported_And_Not_Run()
    {
        var ran = false;
        var (result, console) = DryRun(
            [
                Spec("Push", _ => _
                    .Executes(() => Plan("first-tool"))
                    .Executes(async () => { ran = true; await Task.Yield(); return Plan("push-tool"); })),
            ], "Push");

        Assert.Equal(0, result.ExitCode);
        Assert.False(ran);   // an async body awaits real work; a dry run must not do it
        Assert.Contains("first-tool", console);
        Assert.Contains("[not shown] Push — 1 async body", console);
        Assert.Equal(1, result.CommandPlansPrinted);
    }

    [Fact]
    public void An_Async_Action_Is_Not_Reported()
    {
        // It returns no command, like a sync action, and those aren't reported either.
        var (_, console) = DryRun([Spec("Wait", _ => _.Executes(async () => { await Task.Yield(); }))], "Wait");
        Assert.DoesNotContain("[not shown]", console);
    }

    [Fact]
    public void A_Target_Outside_The_Slice_Is_Listed_As_Skipped_Without_Its_Commands()
    {
        var (result, console) = DryRun(
            [
                Spec("Compile", _ => _.Executes(() => Plan("compile-tool"))),
                Spec("Pack", _ => _.DependsOn("Compile").Executes(() => Plan("pack-tool"))),
            ], "Pack", slice: "Pack");

        Assert.Equal(0, result.ExitCode);
        Assert.DoesNotContain("compile-tool", console);
        Assert.Contains("[skipped] Compile — assumed satisfied (outside --from slice)", console);
        Assert.Contains("pack-tool", console);
        Assert.Equal(1, result.CommandPlansPrinted);
    }

    [Fact]
    public void A_Slice_That_Would_Fail_On_A_Missing_Artifact_Says_So()
    {
        var missing = $".tamp/temp/no-such-{Guid.NewGuid():N}/*.zip";
        var (result, console) = DryRun(
            [
                Spec("Zip", _ => _.Produces(missing).Executes(() => Plan("zip-tool"))),
                Spec("Upload", _ => _.DependsOn("Zip").Executes(() => Plan("upload-tool"))),
            ], "Upload", slice: "Upload");

        Assert.Equal(0, result.ExitCode);
        Assert.DoesNotContain("zip-tool", console);
        Assert.Contains("a run would fail here", console);
        Assert.Contains(missing, console);
    }
}
