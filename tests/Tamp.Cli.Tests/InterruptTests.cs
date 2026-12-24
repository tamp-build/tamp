using Xunit;

namespace Tamp.Cli.Tests;

/// <summary>
/// #305: Ctrl+C, SIGTERM and Ctrl+Break while <c>tamp</c> runs a build. A real build under the real command: it has to
/// stay until the build has cleaned up, and end with the exit code the build chose.
/// </summary>
public sealed class InterruptTests(InterruptedBuild repository) : IClassFixture<InterruptedBuild>
{
    private const int SigInt = 2, SigTerm = 15;
    private const char CtrlC = '\x03';

    private static void AssertCleanedUp(InterruptedBuild.Run tamp, int expectedExitCode, string signal)
    {
        var code = tamp.WaitForEnd();
        var output = tamp.Output;
        Assert.True(code == expectedExitCode, $"Exit code {code}, not the build's own {expectedExitCode}:\n{output}");
        Assert.Contains($"tamp: {signal} received", output);
        Assert.Contains("CLEANUP DONE.", output);
        Assert.Contains("BUILD ENDS WITH", output);
        Assert.DoesNotContain("forcing exit", output);   // what a second signal does
        Assert.True(tamp.BuildIsGone(), $"The build is still running:\n{output}");
    }

    [Fact]
    public void Without_A_Signal_The_Exit_Code_Is_The_Childs()
    {
        Assert.Equal(new ForegroundProcess.Outcome(0, Interrupted: false), ForegroundProcess.Run(new("dotnet", (string[])["--version"])));
        var failed = ForegroundProcess.Run(new("dotnet", (string[])["no-such-file-to-execute.dll"]));
        Assert.True(failed is { ExitCode: not 0, Interrupted: false }, failed.ToString());
    }

    [LinuxFact("script")]
    public void Ctrl_C_On_A_Terminal_Leaves_The_Build_Time_To_Clean_Up()
    {
        using var tamp = repository.StartOnTerminal();
        tamp.WaitFor("RUNNING.");
        tamp.Type(CtrlC);
        AssertCleanedUp(tamp, InterruptedBuild.OwnCodeForSigInt, "SIGINT");
    }

    [LinuxFact("script")]
    public void A_Second_Ctrl_C_On_A_Terminal_Forces_The_Exit()
    {
        using var tamp = repository.StartOnTerminal(("LONG_CLEANUP", "1"));
        tamp.WaitFor("RUNNING.");
        tamp.Type(CtrlC);
        tamp.WaitFor("CLEANUP STARTS.");
        tamp.Type(CtrlC);

        var code = tamp.WaitForEnd();
        Assert.Contains("tamp: forcing exit: second interrupt (SIGINT)", tamp.Output);
        Assert.DoesNotContain("CLEANUP DONE.", tamp.Output);
        Assert.True(code == 130, $"Exit code {code}:\n{tamp.Output}");
        Assert.True(tamp.BuildIsGone(), tamp.Output);
    }

    [LinuxFact("setsid")]
    public void A_Signal_To_The_Whole_Group_Reaches_The_Build_Once()
    {
        using var tamp = repository.StartInOwnGroup();
        tamp.WaitFor("RUNNING.");
        tamp.SignalGroup(SigInt);
        AssertCleanedUp(tamp, InterruptedBuild.OwnCodeForSigInt, "SIGINT");
    }

    [UnixFact]
    public void SIGINT_To_Tamp_Alone_Is_Passed_On()
    {
        using var tamp = repository.Start();
        tamp.WaitFor("RUNNING.");
        tamp.Signal(SigInt);
        AssertCleanedUp(tamp, InterruptedBuild.OwnCodeForSigInt, "SIGINT");
    }

    [UnixFact]
    public void SIGTERM_To_Tamp_Alone_Is_Passed_On()
    {
        using var tamp = repository.Start();
        tamp.WaitFor("RUNNING.");
        tamp.Signal(SigTerm);
        AssertCleanedUp(tamp, InterruptedBuild.OwnCodeForSigTerm, "SIGTERM");
    }

    [UnixFact]
    public void SIGTERM_During_The_Compile_Is_Not_A_Success() => AssertStoppedBeforeTheBuild(SigTerm);

    [UnixFact]
    public void SIGINT_During_The_Compile_Does_Not_Start_The_Build() => AssertStoppedBeforeTheBuild(SigInt);

    private void AssertStoppedBeforeTheBuild(int signal)
    {
        using var tamp = repository.StartAndWaitForTheCompile();
        tamp.Signal(signal);
        var code = tamp.WaitForEnd();
        Assert.True(code == 128 + signal, $"Exit code {code}, not {128 + signal}:\n{tamp.Output}");
        Assert.DoesNotContain("BUILD PID", tamp.Output);
    }

    [WindowsFact]
    public void Ctrl_C_On_A_Windows_Console_Leaves_The_Build_Time_To_Clean_Up()
    {
        using var tamp = repository.StartOnConsoleThatGets(0); // CTRL_C_EVENT
        AssertCleanedUp(tamp, InterruptedBuild.OwnCodeForSigInt, "SIGINT");
    }

    [WindowsFact]
    public void Ctrl_Break_On_A_Windows_Console_Ends_With_The_Builds_Exit_Code()
    {
        using var tamp = repository.StartOnConsoleThatGets(1); // CTRL_BREAK_EVENT
        var code = tamp.WaitForEnd();
        Assert.True(code == InterruptedBuild.OwnCodeForCtrlBreak, $"Exit code {code}, not the build's own:\n{tamp.Output}");
        Assert.Contains("CTRL+BREAK HANDLED.", tamp.Output);
        Assert.True(tamp.BuildIsGone(), tamp.Output);
    }
}
