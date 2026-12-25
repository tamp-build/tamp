using System.Text.Json;
using Tamp.Tests;
using Xunit;

namespace Tamp.Cli.Tests;

/// <summary>
/// The real <c>tamp mcp</c> with a real build: what its tools answer when the build fails (#322), and what becomes of a
/// running build when the client gives up on it, goes away, or the server is told to stop (#237, #317).
/// </summary>
public sealed class McpServerProcessTests : IDisposable
{
    private const int SigInt = 2, SigTerm = 15;

    // A build that is left to itself runs for ten minutes, and with this a server that waits out the build's grace period
    // takes as long. The tests wait for three (HangWatch.Guard), so an end that they see is one that was asked for.
    private static readonly (string, string) LongGrace = ("TAMP_SHUTDOWN_TIMEOUT", "600");

    private readonly McpRepository _repository = new();

    public void Dispose() => _repository.Dispose();

    // ------------------------------------------------------------------ a build that fails

    [Fact]
    public void A_Build_That_Does_Not_Start_Is_An_Error_With_Its_Exit_Code_And_Message()
    {
        using var server = _repository.Serve(("BREAK_THE_BUILD", "no commit in this repository"));

        foreach (var (answer, isError) in new[] { server.Ask("list_targets"), server.Ask("describe_target", ("name", "Hang")), server.Ask("plan", ("target", "Hang")) })
        {
            Assert.True(isError, server.Report);
            var exitCode = answer.GetProperty("exitCode").GetInt32();
            Assert.NotEqual(0, exitCode);
            Assert.Contains($"exit code {exitCode}", answer.GetProperty("error").GetString(), StringComparison.Ordinal);
            Assert.Contains("no commit in this repository", answer.GetProperty("stderr").GetString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void The_Tools_Answer_From_The_Build_And_Name_An_Unknown_Target()
    {
        using var server = _repository.Serve();

        var (catalog, listFailed) = server.Ask("list_targets");
        Assert.False(listFailed, server.Report);
        Assert.Contains(catalog.GetProperty("targets").EnumerateArray(), t => t.GetProperty("name").GetString() == "Hang");

        var (plan, planFailed) = server.Ask("plan", ("target", "Cleanup"));
        Assert.False(planFailed, server.Report);
        Assert.Equal(["Hang", "Cleanup"], plan.GetProperty("order").EnumerateArray().Select(t => t.GetProperty("name").GetString()!));

        var (unknown, unknownFailed) = server.Ask("plan", ("target", "Deploy"));
        Assert.True(unknownFailed, server.Report);
        Assert.Equal(1, unknown.GetProperty("exitCode").GetInt32());
        Assert.Contains("'Deploy' not found", unknown.GetProperty("stderr").GetString(), StringComparison.Ordinal);
    }

    /// <summary>The server's own files are in this repository, and it is started below the root of the build's (#242).</summary>
    [Fact]
    public void The_Log_Is_Found_From_A_Subdirectory()
    {
        using var server = _repository.ServeInSubdirectory();

        var (run, _) = server.Ask("run_target", ("target", "Greet"));
        Assert.True(run.GetProperty("exitCode").GetInt32() == 0, server.Report);

        var (answer, _) = server.Ask("get_log", ("target", "Greet"));
        Assert.True(answer.TryGetProperty("log", out var log), server.Report);
        Assert.False(string.IsNullOrWhiteSpace(log.GetString()), server.Report);
        Assert.Equal(_repository.Read(answer.GetProperty("logPath").GetString()!), log.GetString());
    }

    [Fact]
    public void An_Option_Given_As_The_Target_Does_Not_Run_The_Default_Target()
    {
        using var server = _repository.Serve();

        foreach (var tool in new[] { "run_target", "plan" })
        {
            var (answer, isError) = server.Ask(tool, ("target", "--allow-side-effects"));
            Assert.True(isError, server.Report);
            Assert.Contains("'--allow-side-effects'", answer.GetProperty("error").GetString(), StringComparison.Ordinal);
        }
        Assert.False(_repository.Left("published"), server.Report);
    }

    /// <summary>#336: of the variables that name an SDK, a build has those the server was started with, and not those of `dotnet run`.</summary>
    [Fact]
    public void A_Build_Gets_The_Sdk_Variables_Of_The_Servers_Environment()
    {
        var sdks = _repository.SdksOfTheBuild();
        using var server = _repository.Serve(("MSBuildSDKsPath", sdks));

        var (run, _) = server.Ask("run_target", ("target", "Variables"));

        Assert.True(run.GetProperty("exitCode").GetInt32() == 0, server.Report);
        Assert.Equal($"sdks='{sdks}' extensions=''", _repository.Read("variables"));
    }

    // ------------------------------------------------------------------ a build that has to stop

    [Fact]
    public void When_The_Client_Goes_Away_The_Build_Cleans_Up_And_The_Server_Ends()
    {
        using var server = Running();
        server.Disconnect();
        AssertStoppedWithCleanup(server);
    }

    [UnixFact]
    public void When_The_Server_Gets_SIGTERM_The_Build_Cleans_Up_And_The_Server_Ends()
    {
        using var server = Running();
        server.Signal(SigTerm);
        AssertStoppedWithCleanup(server);
    }

    [UnixFact]
    public void When_The_Server_Gets_SIGINT_The_Build_Cleans_Up_And_The_Server_Ends()
    {
        using var server = Running();
        server.Signal(SigInt);
        AssertStoppedWithCleanup(server);
    }

    /// <summary>MCP clients end a server in steps: they close its input, then send one signal after the other.</summary>
    [UnixFact]
    public void Signals_After_The_End_Of_Input_Do_Not_Cut_The_Cleanup_Short()
    {
        using var server = Running();
        server.Disconnect();
        server.WaitUntil(() => _repository.Left("cleaning-up"), "cleaning up");
        server.Signal(SigInt);
        server.Signal(SigTerm);
        AssertStoppedWithCleanup(server);
    }

    [UnixFact]
    public void SIGTERM_After_SIGINT_Does_Not_Cut_The_Cleanup_Short()
    {
        using var server = Running();
        server.Signal(SigInt);
        server.WaitUntil(() => _repository.Left("cleaning-up"), "cleaning up");
        server.Signal(SigTerm);
        AssertStoppedWithCleanup(server);
    }

    /// <summary>Every signal to the group has reached the child by itself; the end of the group's witness says that there was one.</summary>
    [UnixFact]
    public void A_Child_That_Has_Had_The_Groups_Signal_Is_Not_Interrupted_Again()
    {
        Assert.Equal(128 + SigTerm, InterruptAfter(_ => { }, "600"));
        Assert.Equal(0, InterruptAfter(witness => Assert.Equal(0, SysKill(witness, SigInt)), "3"));

        static int InterruptAfter(Action<int> signalled, string seconds)
        {
            using var signals = new ChildSignals(once: true);
            var watch = new HangWatch();
            using var child = System.Diagnostics.Process.Start("/bin/sleep", seconds);
            signals.Attach(child);
            signalled(signals.WitnessId!.Value);
            signals.Interrupt();
            if (!child.WaitForExit(HangWatch.Guard)) Assert.Fail($"It did not end.{Environment.NewLine}{watch.Report(child.Id)}");
            signals.Detach();
            return child.ExitCode;
        }
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int SysKill(int pid, int signal);

    /// <summary>Ctrl+C on the client's terminal: the build has the signal already, and the client is gone too.</summary>
    [LinuxFact("setsid")]
    public void Ctrl_C_For_The_Whole_Group_Interrupts_The_Build_Once()
    {
        using var server = _repository.ServeInOwnGroup(LongGrace);
        Run(server);
        server.SignalGroup(SigInt);
        server.Disconnect();
        AssertStoppedWithCleanup(server);
    }

    /// <summary>A target that takes no notice: the build forces its own exit when its grace period is over.</summary>
    [Fact]
    public void A_Target_That_Ignores_The_Interrupt_Does_Not_Keep_The_Build_Running()
    {
        using var server = _repository.Serve(("TAMP_SHUTDOWN_TIMEOUT", "1"));
        Run(server, "Stubborn");
        server.Disconnect();
        server.WaitForEnd();
        Assert.True(_repository.BuildIsGone(), $"The build is still running: {server.Report}");
        Assert.False(_repository.Left("ran-to-its-end"), $"The build was left to run: {server.Report}");
    }

    /// <summary>The client cancels the request, and the server is there for the next one.</summary>
    [Fact]
    public void A_Cancelled_Run_Is_Stopped_And_Its_Result_Can_Be_Read()
    {
        using var server = Running(out var run);

        server.Cancel(run);

        server.WaitUntil(() => _repository.Left("cleaned-up"), "cleaned up");
        Assert.True(_repository.BuildIsGone(), $"The build is still running: {server.Report}");
        Assert.False(_repository.Left("ran-to-its-end"));

        // The run is read when the tool is done with it, a moment after the build has ended.
        JsonElement result = default;
        server.WaitUntil(() => { (result, var none) = server.Ask("get_result", ("target", "Hang")); return !none; }, "recorded");
        Assert.Equal("cancelled", result.GetProperty("payload").GetProperty("status").GetString());
    }

    private McpServerProcess Running() => Running(out _);

    private McpServerProcess Running(out int run)
    {
        var server = _repository.Serve(LongGrace);
        run = Run(server);
        return server;
    }

    /// <summary>Start a run and wait until its target is running; the id of the call.</summary>
    private int Run(McpServerProcess server, string target = "Cleanup")
    {
        var run = server.Call("run_target", ("target", target));
        server.WaitUntil(() => _repository.Left("running"), "running", before: run);
        return run;
    }

    private void AssertStoppedWithCleanup(McpServerProcess server)
    {
        server.WaitForEnd();
        Assert.True(_repository.BuildIsGone(), $"The build is still running: {server.Report}");
        Assert.True(_repository.Left("cleaned-up"), $"The build did not clean up: {server.Report}");
        Assert.False(_repository.Left("ran-to-its-end"), $"The build was left to run: {server.Report}");
    }
}
