using System.IO;
using Xunit;

namespace Tamp.Core.Tests;

/// <summary>
/// #283: when <c>Requires</c> is evaluated. A run evaluates it when it reaches the target; <c>--dry-run</c> lists
/// every unmet requirement and does not fail on one; <c>--plan</c> evaluates nothing.
/// </summary>
public sealed class RequiresTimingTests
{
    private static TargetSpec Spec(string name, Target target)
        => ((TargetDefinition)target(new TargetDefinition())).Build(name);

    private static (ExecutionResult Result, string Console) Run(ExecutionMode mode, TargetSpec[] specs, string root,
        IReadOnlySet<string>? skip = null, bool skipDeps = false, IReadOnlySet<string>? runOnly = null)
    {
        var console = new StringWriter();
        var graph = new TargetGraph(specs.ToDictionary(s => s.Name, StringComparer.Ordinal));
        var result = new Executor(graph, mode, console, skippedByUser: skip, skipDependencies: skipDeps, runOnly: runOnly).Run(root);
        return (result, console.ToString());
    }

    [Fact]
    public void A_Requirement_An_Earlier_Target_Satisfies_Is_Met()
    {
        string? version = null;
        var published = false;
        var (result, _) = Run(ExecutionMode.Run,
            [
                Spec("ReadVersion", _ => _.Executes(() => { version = "1.2.3"; })),
                Spec("Publish", _ => _.DependsOn("ReadVersion").Requires(() => version != null).Executes(() => { published = true; })),
            ], "Publish");

        Assert.Equal(0, result.ExitCode);
        Assert.True(published);
    }

    [Fact]
    public void A_Requirement_On_A_Target_Ordered_First_Stops_The_Build_Before_Anything_Runs()
    {
        // The recipe in docs/wiki/Build-Script-Authoring.md, "When requirements are checked".
        var ran = new List<string>();
        var (result, console) = Run(ExecutionMode.Run,
            [
                Spec("Restore", _ => _.Executes(() => ran.Add("Restore"))),
                Spec("Pack", _ => _.DependsOn("Restore").Executes(() => ran.Add("Pack"))),
                Spec("CheckPublishInputs", _ => _.Before("Restore").Requires(() => false)),
                Spec("Publish", _ => _.DependsOn("CheckPublishInputs", "Pack").Executes(() => ran.Add("Publish"))),
            ], "Publish");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Equal("CheckPublishInputs", result.FailedTarget);
        Assert.Empty(ran);
        Assert.Contains("REQUIRES failed", console);
    }

    [Fact]
    public void Dry_Run_Lists_Every_Unmet_Requirement_And_Succeeds()
    {
        string? apiKey = null;
        string? feed = null;
        const string set = "set";
        var (result, console) = Run(ExecutionMode.DryRun,
            [
                Spec("Pack", _ => _.Requires(() => feed != null).Executes(() => new CommandPlan { Executable = "pack-tool", Arguments = [] })),
                Spec("Publish", _ => _.DependsOn("Pack").Requires(() => apiKey != null).Requires(() => set != null)
                    .Requires(() => apiKey!.Length > 3).Executes(() => new CommandPlan { Executable = "push-tool", Arguments = [] })),
            ], "Publish");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("pack-tool", console);
        Assert.Contains("push-tool", console);
        Assert.Contains("Pack: () => feed != null", console);
        Assert.Contains("Publish: () => apiKey != null", console);
        Assert.Contains("apiKey!.Length > 3 threw NullReferenceException", console);
        Assert.DoesNotContain("set != null", console);
    }

    [Fact]
    public void Dry_Run_Does_Not_Fail_When_An_Unmet_Requirement_Keeps_The_Command_From_Being_Built()
    {
        string? apiKey = null;
        var (result, console) = Run(ExecutionMode.DryRun,
            [
                Spec("Publish", _ => _.Requires(() => apiKey != null)
                    .Executes(() => new CommandPlan { Executable = "push-tool", Arguments = [apiKey!.Trim()] })),
                Spec("Announce", _ => _.DependsOn("Publish").Executes(() => new CommandPlan { Executable = "announce-tool", Arguments = [] })),
            ], "Announce");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Publish: () => apiKey != null", console);
        Assert.Contains("announce-tool", console);
    }

    [Fact]
    public void Dry_Run_Still_Fails_When_A_Command_Cannot_Be_Built_And_Every_Requirement_Is_Met()
        => Assert.Throws<InvalidOperationException>(() => Run(ExecutionMode.DryRun,
            [Spec("Publish", _ => _.Requires(() => true).Executes(CommandPlan () => throw new InvalidOperationException("bad settings")))],
            "Publish"));

    [Theory]
    [InlineData("--skip")]
    [InlineData("--skip-deps")]
    [InlineData("--from")]
    [InlineData("OnlyWhen")]
    public void Dry_Run_Does_Not_List_A_Requirement_Of_A_Target_That_Would_Not_Run(string how)
    {
        var (result, console) = Run(ExecutionMode.DryRun,
            [
                Spec("Upstream", _ => (how == "OnlyWhen" ? _.OnlyWhen(() => false) : _).Requires(() => false).Executes(() => { })),
                Spec("Root", _ => _.DependsOn("Upstream").Executes(() => { })),
            ], "Root",
            skip: how == "--skip" ? new HashSet<string> { "Upstream" } : null,
            skipDeps: how == "--skip-deps",
            runOnly: how == "--from" ? new HashSet<string> { "Root" } : null);

        Assert.Equal(0, result.ExitCode);
        Assert.DoesNotContain("Unmet requirements", console);
    }

    [Fact]
    public void Plan_Prints_The_Requirement_Without_Evaluating_It()
    {
        var evaluated = false;
        var (result, console) = Run(ExecutionMode.Plan,
            [Spec("Publish", _ => _.Requires(() => (evaluated = true) && false))], "Publish");

        Assert.Equal(0, result.ExitCode);
        Assert.False(evaluated);
        Assert.Contains("requires:", console);
    }
}
