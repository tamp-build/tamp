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

    private static void AssertCleanedUp(InterruptedBuild.Run tamp, int expectedExitCode, string? signal)
    {
        var code = tamp.WaitForEnd();
        Assert.True(code == expectedExitCode, $"Exit code {code}, not the build's own {expectedExitCode}: {tamp.Report}");
        if (signal is not null) AssertPrinted(tamp, $"tamp: {signal} received"); // with --reporter json it is not printed
        AssertPrinted(tamp, "CLEANUP DONE.");
        AssertPrinted(tamp, "BUILD ENDS WITH");
        AssertNotPrinted(tamp, "forcing exit");   // what a second signal does
        Assert.True(tamp.BuildIsGone(), $"The build is still running: {tamp.Report}");
    }

    private static void AssertPrinted(InterruptedBuild.Run tamp, string text) =>
        Assert.True(tamp.Output.Contains(text, StringComparison.Ordinal), $"'{text}' was not printed: {tamp.Report}");

    private static void AssertNotPrinted(InterruptedBuild.Run tamp, string text) =>
        Assert.False(tamp.Output.Contains(text, StringComparison.Ordinal), $"'{text}' was printed: {tamp.Report}");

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

    /// <summary>#332: <c>tamp</c> reads what the build prints then, and passes it on to the end.</summary>
    [LinuxFact("script")]
    public void Ctrl_C_On_A_Terminal_Leaves_A_Build_That_Prints_Json_Time_To_Clean_Up()
    {
        using var tamp = repository.StartOnTerminal("--reporter json");
        tamp.WaitFor("RUNNING.");
        tamp.Type(CtrlC);
        AssertCleanedUp(tamp, InterruptedBuild.OwnCodeForSigInt, null);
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
        AssertPrinted(tamp, "tamp: forcing exit: second interrupt (SIGINT)");
        AssertNotPrinted(tamp, "CLEANUP DONE.");
        Assert.True(code == 130, $"Exit code {code}, not 130: {tamp.Report}");
        Assert.True(tamp.BuildIsGone(), $"The build is still running: {tamp.Report}");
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

    /// <summary>#332: for JSON, <c>tamp</c> reads what the build prints.</summary>
    [UnixFact]
    public void SIGTERM_During_The_Compile_For_Json_Is_Not_A_Success() => AssertStoppedBeforeTheBuild(SigTerm, "--reporter", "json");

    [UnixFact]
    public void SIGINT_During_The_Compile_For_Json_Does_Not_Start_The_Build() => AssertStoppedBeforeTheBuild(SigInt, "--reporter", "json");

    private void AssertStoppedBeforeTheBuild(int signal, params string[] options)
    {
        using var tamp = repository.StartAndWaitForTheCompile(options);
        tamp.Signal(signal);
        var code = tamp.WaitForEnd();
        Assert.True(code == 128 + signal, $"Exit code {code}, not {128 + signal}: {tamp.Report}");
        AssertNotPrinted(tamp, "BUILD PID");
    }

    [WindowsFact]
    public void Ctrl_C_On_A_Windows_Console_Leaves_The_Build_Time_To_Clean_Up()
    {
        using var tamp = repository.StartOnConsoleThatGets(0); // CTRL_C_EVENT
        AssertCleanedUp(tamp, InterruptedBuild.OwnCodeForSigInt, "SIGINT");
    }

    [WindowsFact]
    public void Ctrl_C_On_A_Windows_Console_Leaves_A_Build_That_Prints_Json_Time_To_Clean_Up()
    {
        using var tamp = repository.StartOnConsoleThatGets(0, "--reporter", "json");
        AssertCleanedUp(tamp, InterruptedBuild.OwnCodeForSigInt, null);
    }

    [WindowsFact]
    public void Ctrl_Break_On_A_Windows_Console_Ends_With_The_Builds_Exit_Code()
    {
        using var tamp = repository.StartOnConsoleThatGets(1); // CTRL_BREAK_EVENT
        var code = tamp.WaitForEnd();
        Assert.True(code == InterruptedBuild.OwnCodeForCtrlBreak, $"Exit code {code}, not the build's own: {tamp.Report}");
        AssertPrinted(tamp, "CTRL+BREAK HANDLED.");
        Assert.True(tamp.BuildIsGone(), $"The build is still running: {tamp.Report}");
    }
}
