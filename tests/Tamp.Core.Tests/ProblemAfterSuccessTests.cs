using Xunit;

namespace Tamp.Core.Tests;

/// <summary>#337: a tool that exits with a success code and has not done its job fails its target.</summary>
public sealed class ProblemAfterSuccessTests
{
    private sealed class CapturingSink : IBuildEventSink
    {
        public readonly List<BuildEvent> Events = [];
        public void Emit(BuildEvent e) => Events.Add(e);
    }

    private sealed class DeclarativeBuild(CommandPlan plan) : TampBuild
    {
        public Target Run => _ => _.Executes(() => plan);
    }

    private static CommandPlan Exits(int code, Func<string?> problem) => OperatingSystem.IsWindows()
        ? new CommandPlan { Executable = "cmd.exe", Arguments = ["/c", $"exit {code}"], ProblemAfterSuccess = problem }
        : new CommandPlan { Executable = "/bin/sh", Arguments = ["-c", $"exit {code}"], ProblemAfterSuccess = problem };

    [Fact]
    public void The_Runner_Throws_What_Is_Wrong()
    {
        var plan = Exits(0, () => "nothing was collected");
        Assert.Equal("nothing was collected", Assert.ThrowsAny<InvalidOperationException>(() => ProcessRunner.Execute(plan, TextWriter.Null, TextWriter.Null)).Message);
        Assert.Equal("nothing was collected", Assert.ThrowsAny<InvalidOperationException>(() => ProcessRunner.Capture(plan)).Message);
    }

    [Fact]
    public void Nothing_Wrong_Is_The_Exit_Code_As_Before()
    {
        var plan = Exits(0, () => null);
        Assert.Equal(0, ProcessRunner.Execute(plan, TextWriter.Null, TextWriter.Null));
        Assert.Equal(0, ProcessRunner.Capture(plan).ExitCode);
    }

    [Fact]
    public void A_Command_That_Failed_Is_Not_Looked_At()
    {
        var plan = Exits(3, () => "nothing was collected");
        Assert.Equal(3, ProcessRunner.Execute(plan, TextWriter.Null, TextWriter.Null));
        Assert.Equal(3, ProcessRunner.Capture(plan).ExitCode);
    }

    [Fact]
    public void The_Target_Fails_With_The_Message_And_The_Exit_Is_Recorded()
    {
        var sink = new CapturingSink();
        var output = new StringWriter();
        var targets = TampBuild.CollectTargets(new DeclarativeBuild(Exits(0, () => "nothing was collected")));

        var result = new Executor(new TargetGraph(targets), output: output, eventSink: sink).Run("Run");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("nothing was collected", output.ToString(), StringComparison.Ordinal);
        Assert.Single(sink.Events, e => e.Type == BuildEventTypes.ToolInvoked);
        var exited = Assert.Single(sink.Events, e => e.Type == BuildEventTypes.ToolExited);
        Assert.Equal(0, ((ToolExitedPayload)exited.Payload).ExitCode);
    }
}
