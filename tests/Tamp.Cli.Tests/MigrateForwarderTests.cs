using System.Text.RegularExpressions;
using Tamp.Tests;
using Xunit;

namespace Tamp.Cli.Tests;

/// <summary><c>tamp migrate</c> forwards to Tamp.Migrate at the CLI's own version (ADR 0021).</summary>
public sealed class MigrateForwarderTests
{
    [Fact]
    public void Forwards_Everything_After_Migrate_To_The_Same_Version_Of_Tamp_Migrate()
    {
        var args = MigrateForwarder.Arguments("1.19.0", ["nuke", "--dry-run", "--root", "../repo"]);

        // After "--", so that `dotnet tool execute` takes none of them for its own (#239).
        Assert.Equal(["tool", "execute", "--allow-roll-forward", "Tamp.Migrate@1.19.0", "--", "nuke", "--dry-run", "--root", "../repo"], args);
        Assert.Equal(["tool", "execute", "--allow-roll-forward", "Tamp.Migrate@1.19.0", "--", "--help"], MigrateForwarder.Arguments("1.19.0", ["--", "--help"]));
    }

    /// <summary>#239: "needs the .NET 10 SDK" was printed on that SDK too, whatever had failed.</summary>
    [Theory]
    [InlineData("8.0.428", true)]
    [InlineData("9.0.300", true)]
    [InlineData("10.0.100", false)]
    [InlineData("11.0.101", false)]
    [InlineData(null, false)] // global.json names one that is not installed: dotnet has said so
    public void Only_An_Older_Sdk_Is_Blamed(string? sdk, bool older)
    {
        var why = MigrateForwarder.WhyItDidNotRun(1, sdk);
        Assert.Equal(older, why.Contains("needs the .NET 10 SDK", StringComparison.Ordinal));
        Assert.Equal(!older, why.Contains("could not be downloaded or started", StringComparison.Ordinal));
        Assert.DoesNotContain("tool install", why); // an older SDK can't install the tool either
        if (older) Assert.Contains(sdk!, why);
    }

    [Theory]
    // The tool ran and reported its own problem: 0 success, 2 usage, 3 a dirty working tree.
    [InlineData(0, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    // --verify (tamp-build/tamp#198): 4 unflagged compiler errors remain, 5 the migrated build couldn't be compiled.
    // Both are the tool's answer, and what CI or an agent loop gates on: not a dispatch failure.
    [InlineData(4, false)]
    [InlineData(5, false)]
    [InlineData(7, false)] // it compiles and does not start (#281)
    // `dotnet tool execute` itself failed (an SDK older than 10 doesn't have it), so the hint is the answer.
    [InlineData(1, true)]
    [InlineData(127, true)]
    public void The_Sdk_Hint_Is_Only_Printed_When_The_Tool_Never_Ran(int exitCode, bool expected)
    {
        Assert.Equal(expected, MigrateForwarder.DispatchFailed(exitCode));
        Assert.Equal(expected, MigrateForwarder.DispatchFailed(new ForegroundProcess.Outcome(exitCode, Interrupted: false)));
    }

    [Fact]
    public void The_Sdk_Hint_Is_Not_Printed_After_Ctrl_C() // #305
        => Assert.False(MigrateForwarder.DispatchFailed(new ForegroundProcess.Outcome(130, Interrupted: true)));

    /// <summary>
    /// The codes are Tamp.Migrate's own file, linked into the CLI (no reference to Tamp.Migrate or Roslyn):
    /// one added there is known here. This pins what that file says today.
    /// </summary>
    [Fact]
    public void The_Tools_Exit_Codes_Are_Its_Own_List()
    {
        Assert.Equal([0, 2, 3, 4, 5, 6, 7], Tamp.Migrate.MigrateExitCodes.All.Order());
        Assert.Equal(4, Tamp.Migrate.MigrateExitCodes.UnflaggedErrors);
        Assert.Equal(5, Tamp.Migrate.MigrateExitCodes.NotVerified);
        Assert.All(Tamp.Migrate.MigrateExitCodes.All, code => Assert.False(MigrateForwarder.DispatchFailed(code)));
    }

    [Fact]
    public void The_Cli_Still_Does_Not_Carry_Roslyn_Or_Tamp_Migrate()
    {
        var referenced = typeof(MigrateForwarder).Assembly.GetReferencedAssemblies().Select(a => a.Name).ToList();
        Assert.DoesNotContain("Tamp.Migrate", referenced);
        Assert.DoesNotContain(referenced, name => name!.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal));
    }

    /// <summary>
    /// #199: the VerifyReport and TargetGraph contracts are linked in for `tamp mcp`, and they are Tamp.Migrate's
    /// own types (same namespace, one source file each), not copies that could drift.
    /// </summary>
    [Fact]
    public void The_Report_Contracts_Are_Linked_In_Not_Referenced()
    {
        var cli = typeof(MigrateForwarder).Assembly;
        Assert.Same(cli, typeof(Tamp.Migrate.Verify.VerifyReport).Assembly);
        Assert.Same(cli, typeof(Tamp.Migrate.Report.NukeTargetGraph).Assembly);
        Assert.Same(cli, typeof(Tamp.Migrate.Report.GraphParity).Assembly);
    }

    // ------------------------------------------------------------------ the captured run behind `tamp mcp` (#199)

    // The host this test run is on: <dotnet root>/shared/Microsoft.NETCore.App/<version>/ is the runtime's directory.
    private static string Dotnet
    {
        get
        {
            var root = Path.GetFullPath(Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
            var host = Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            return File.Exists(host) ? host : "dotnet";
        }
    }

    [Fact]
    public void A_Captured_Run_Returns_What_The_Process_Printed_And_Its_Exit_Code()
    {
        // `dotnet --version`: no build, no network. What it prints is returned, not written to this process's output.
        var (run, report) = ProcessReport.Of(() => MigrateForwarder.CaptureProcess(Dotnet, ["--version"], TimeSpan.FromMinutes(5)));

        Assert.True(run is { ExitCode: 0, TimedOut: false, OutputIncomplete: false, StartFailure: null }, report);
        Assert.True(Regex.IsMatch(run.Stdout.Trim(), @"^\d+\.\d+\.\d+", RegexOptions.None, TimeSpan.FromSeconds(5)), report);
    }

    /// <summary>
    /// #319: the process ended with exit code 0 and nothing of its output had been read when the wait for it was over. That
    /// came back as a finished run that printed nothing. Whichever stream it is, the result has to say so.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_Captured_Run_Whose_Output_Was_Not_Read_To_The_End_Says_So(bool stdout)
    {
        using var never = new ManualResetEvent(false);
        var streams = 0;

        var (run, report) = ProcessReport.Of(() => MigrateForwarder.CaptureProcess(Dotnet, ["--version"], TimeSpan.FromMinutes(5), TimeSpan.FromMilliseconds(200),
            stream => streams++ == (stdout ? 0 : 1) ? new HeldUp(never) : stream));
        never.Set();

        Assert.True(run is { ExitCode: 0, TimedOut: false, OutputIncomplete: true, StartFailure: null }, report);
        Assert.Equal("half", stdout ? run.Stdout : run.Stderr);
    }

    /// <summary>A stream that breaks off has not been read to its end either.</summary>
    [Fact]
    public void A_Captured_Run_Whose_Output_Breaks_Off_Is_Incomplete()
    {
        var (run, report) = ProcessReport.Of(() => MigrateForwarder.CaptureProcess(Dotnet, ["--version"], TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(1), _ => new HeldUp(null)));

        Assert.True(run is { ExitCode: 0, OutputIncomplete: true, Stdout: "half" }, report);
    }

    /// <summary>
    /// #319: the pool may have no thread to spare for as long as anyone waits, and `tamp mcp` runs its tools on it. So
    /// what a process prints is read on other threads.
    /// </summary>
    [Fact]
    public void The_Output_Is_Not_Read_On_The_Thread_Pool()
    {
        var readers = new System.Collections.Concurrent.ConcurrentBag<bool>();

        var (run, report) = ProcessReport.Of(() => MigrateForwarder.CaptureProcess(Dotnet, ["--version"], TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(1),
            stream => new Observed(stream, () => readers.Add(Thread.CurrentThread.IsThreadPoolThread))));

        Assert.True(run is { ExitCode: 0, OutputIncomplete: false }, report);
        Assert.True(readers.Count >= 2, $"{readers.Count} reads; {report}");
        Assert.DoesNotContain(true, readers);
    }

    /// <summary>Gives "half", and then no more until the event; without one, it fails.</summary>
    private sealed class HeldUp(WaitHandle? until) : TextReader
    {
        private bool _given;

        public override int Read(char[] buffer, int index, int count)
        {
            if (!_given)
            {
                _given = true;
                "half".CopyTo(0, buffer, index, 4);
                return 4;
            }
            if (until is null) throw new IOException("broken off");
            until.WaitOne();
            return 0;
        }

        public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default) =>
            new(Task.Run(() =>
            {
                var chars = new char[buffer.Length];
                var n = Read(chars, 0, chars.Length);
                chars.AsSpan(0, n).CopyTo(buffer.Span);
                return n;
            }, cancellationToken));
    }

    private sealed class Observed(TextReader inner, Action onRead) : TextReader
    {
        public override int Read(char[] buffer, int index, int count)
        {
            onRead();
            return inner.Read(buffer, index, count);
        }

        public override ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default) =>
            new(Task.Run(() => { onRead(); return inner.Read(buffer.Span); }, cancellationToken));
    }

    [Fact]
    public void A_Captured_Run_That_Fails_Returns_Its_Exit_Code_And_What_It_Said()
    {
        var (run, report) = ProcessReport.Of(() => MigrateForwarder.CaptureProcess(Dotnet, ["no-such-file-to-execute.dll"], TimeSpan.FromMinutes(5)));

        Assert.True(run is { ExitCode: not 0, TimedOut: false, OutputIncomplete: false, StartFailure: null }, report);
        Assert.True(MigrateForwarder.DispatchFailed(run.ExitCode), report);
        Assert.True((run.Stdout + run.Stderr).Contains("no-such-file-to-execute.dll", StringComparison.Ordinal), report);
    }

    [Fact]
    public void A_Captured_Run_Past_Its_Time_Limit_Is_Stopped_And_Says_So()
    {
        // No time at all, for something that cannot have ended by itself when the limit is looked at (#372).
        var (run, report) = RunTenMinutes(deaf: false, TimeSpan.Zero);

        Assert.True(run is { TimedOut: true, Stopped: false }, report);
    }

    /// <summary>
    /// The .NET 10 SDK asks before it downloads a package, and the captured run has nobody to answer. An SDK option,
    /// so before the package id: after it, it would be the tool's.
    /// </summary>
    [Fact]
    public void A_Run_With_Nobody_To_Ask_Confirms_The_Download()
    {
        Assert.Equal(
            ["tool", "execute", "--yes", "--allow-roll-forward", "Tamp.Migrate@1.22.0", "--", "nuke", "--dry-run"],
            MigrateForwarder.Arguments("1.22.0", ["nuke", "--dry-run"], confirmed: true));
        Assert.DoesNotContain("--yes", MigrateForwarder.Arguments("1.22.0", ["nuke"]));

        // The host that runs the tests has no terminal, like a CI job (#239).
        Assert.True(Console.IsOutputRedirected || Console.IsInputRedirected);
        Assert.Contains("--yes", MigrateForwarder.StartInfo("dotnet", ["nuke"]).ArgumentList);

        IReadOnlyList<string>? asked = null;
        MigrateForwarder.CaptureWith((_, arguments, _) => { asked = arguments; return MigrateRun.NotStarted("test"); }, ["nuke"], TimeSpan.FromMinutes(1));
        Assert.NotNull(asked);
        Assert.Equal("--yes", asked[2]);
    }

    /// <summary>A child that reads standard input gets its end at once; it neither waits nor reads the MCP stream.</summary>
    [Fact]
    public void A_Captured_Run_Has_No_Standard_Input()
    {
        // Both copy standard input to standard output until it ends.
        var (reader, arguments) = OperatingSystem.IsWindows()
            ? (Path.Combine(Environment.SystemDirectory, "findstr.exe"), new[] { "x" })
            : ("/bin/cat", Array.Empty<string>());

        var (run, report) = ProcessReport.Of(() => MigrateForwarder.CaptureProcess(reader, arguments, TimeSpan.FromMinutes(5)));

        Assert.True(run is { TimedOut: false, OutputIncomplete: false, StartFailure: null, Stdout: "" }, report);
    }

    /// <summary>
    /// Something that prints a line and then runs for ten minutes, longer than a test waits. With <paramref name="deaf"/>
    /// (Unix) it takes no notice of SIGTERM, and has a child that does not either.
    /// </summary>
    private static (string Program, string[] Arguments) TenMinutes(bool deaf) => OperatingSystem.IsWindows()
        ? (Path.Combine(Environment.SystemDirectory, "ping.exe"), ["-n", "600", "127.0.0.1"])
        : ("/bin/sh", ["-c", deaf ? "trap '' TERM; sleep 600 & echo running; wait; sleep 600" : "echo running; exec sleep 600"]);

    /// <summary>
    /// Runs <see cref="TenMinutes"/> and asks it to stop when its first line has been read. So it is running then, and has
    /// got to where it takes no notice, however long the machine took to start it (#341). <paramref name="interrupt"/> stands in
    /// for the real one.
    /// </summary>
    private static (MigrateRun Run, string Report) StopOnceItRuns(bool deaf, TimeSpan grace, Func<System.Diagnostics.Process, TimeSpan, bool>? interrupt = null)
    {
        using var cancel = new CancellationTokenSource();
        var heard = 0;
        return RunTenMinutes(deaf, TimeSpan.FromMinutes(5), () => { if (Interlocked.Exchange(ref heard, 1) == 0) cancel.Cancel(); },
            new StopRequest(cancel.Token, grace), interrupt);
    }

    /// <summary>
    /// Runs <see cref="TenMinutes"/>. Returns when everything that had its output is gone: what the run says of a kill is no
    /// proof of one.
    /// </summary>
    private static (MigrateRun Run, string Report) RunTenMinutes(bool deaf, TimeSpan limit, Action? onText = null, StopRequest stop = default,
        Func<System.Diagnostics.Process, TimeSpan, bool>? interrupt = null)
    {
        var (program, arguments) = TenMinutes(deaf);
        var open = new CountdownEvent(2); // not disposed of: if the test fails, a stream may still end later
        var watch = new HangWatch();

        var (run, report) = ProcessReport.Of(() => MigrateForwarder.CaptureProcess(program, arguments, limit, ProcessOutput.AfterTheEnd,
            stream => new Followed(stream, onText ?? (() => { }), () => open.Signal()), stop, interrupt));

        Assert.True(run.StartFailure is null, report);
        if (!open.Wait(HangWatch.Guard)) Assert.Fail($"It is still running: {report}{Environment.NewLine}{watch.Report(Environment.ProcessId)}");
        return (run, report);
    }

    /// <summary>Tells when something has been read, and when there is no more.</summary>
    private sealed class Followed(TextReader inner, Action onText, Action onEnd) : TextReader
    {
        public override int Read(char[] buffer, int index, int count)
        {
            var read = inner.Read(buffer, index, count);
            if (read > 0) onText();
            else onEnd();
            return read;
        }
    }

    [Theory]
    [InlineData(false)] // no grace: killed at once
    [InlineData(true)]
    public void A_Process_That_Has_To_Stop_Is_Killed_When_Its_Grace_Is_Over(bool grace)
    {
        if (grace && OperatingSystem.IsWindows()) return; // nothing at hand there that ignores Ctrl+C

        var (run, report) = StopOnceItRuns(deaf: true, TimeSpan.FromSeconds(grace ? 1 : 0));

        Assert.True(run is { Stopped: true, Killed: true, TimedOut: false, ExitCode: MigrateForwarder.KilledExitCode } && run.Interrupted == grace, report);
    }

    [Fact]
    public void A_Process_With_A_Grace_Period_Is_Interrupted_And_Not_Killed()
    {
        if (OperatingSystem.IsWindows()) Assert.True(SetConsoleCtrlHandler(0, false)); // "ignore Ctrl+C" is inherited

        // On Windows with the plain `tamp`: the one beside this test may be Coverlet's (#370).
        var (run, report) = StopOnceItRuns(deaf: false, HangWatch.Guard,
            OperatingSystem.IsWindows() ? (process, limit) => ConsoleInterrupt.Send(process, limit, ForChildProcesses.File("Tamp.Cli")) : null);

        Assert.True(run is { Stopped: true, Interrupted: true, Killed: false }, report);
    }

    /// <summary>
    /// #358: on Windows it can take long to send the interrupt. Whatever it takes is not taken from the grace period, and it
    /// has a limit too.
    /// </summary>
    [Theory]
    [InlineData(15, true, true, "interrupt 15, wait 15", MigrateForwarder.Ending.Interrupted)]
    [InlineData(15, true, false, "interrupt 15, wait 15, kill", MigrateForwarder.Ending.KilledAfterItsGrace)]
    [InlineData(15, false, true, "interrupt 15, wait 0.1", MigrateForwarder.Ending.EndedFirst)] // its console was gone
    [InlineData(15, false, false, "interrupt 15, wait 0.1, kill", MigrateForwarder.Ending.Killed)]
    [InlineData(0, true, false, "kill", MigrateForwarder.Ending.Killed)]
    public void The_Grace_Period_Begins_When_The_Interrupt_Has_Been_Sent(int grace, bool sent, bool ends, string steps, object ending)
    {
        List<string> taken = [];
        string Seconds(TimeSpan time) => time.TotalSeconds.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);

        var ended = MigrateForwarder.Stop(TimeSpan.FromSeconds(grace),
            limit => { taken.Add($"interrupt {Seconds(limit)}"); return sent; },
            limit => { taken.Add($"wait {Seconds(limit)}"); return ends; },
            () => { taken.Add("kill"); return true; });

        Assert.Equal(steps, string.Join(", ", taken));
        Assert.Equal(ending, ended);
    }

    /// <summary>There was nothing left to kill: it had ended by itself, and has its own exit code.</summary>
    [Theory]
    [InlineData(0, false, MigrateForwarder.Ending.EndedFirst)]
    [InlineData(15, false, MigrateForwarder.Ending.EndedFirst)]
    [InlineData(15, true, MigrateForwarder.Ending.Interrupted)]
    public void A_Process_That_Ends_Just_Before_The_Kill_Was_Not_Killed(int grace, bool sent, object ending) =>
        Assert.Equal(ending, MigrateForwarder.Stop(TimeSpan.FromSeconds(grace), _ => sent, _ => false, () => false));

    [Fact]
    public void A_Process_That_Could_Not_Be_Interrupted_Is_Killed_And_The_Run_Says_So()
    {
        TimeSpan? limit = null;
        var (run, report) = StopOnceItRuns(deaf: false, HangWatch.Guard, (_, given) => { limit = given; return false; });

        Assert.True(run is { Stopped: true, Interrupted: false, Killed: true, ExitCode: MigrateForwarder.KilledExitCode }, report);
        Assert.Equal(HangWatch.Guard, limit);
    }

    [Fact]
    public void A_Process_That_Ends_Before_It_Is_Interrupted_Keeps_Its_Exit_Code()
    {
        int? own = null;
        var (run, report) = StopOnceItRuns(deaf: false, HangWatch.Guard, (process, _) =>
        {
            process.Kill(); // stands for an end of its own
            process.WaitForExit();
            own = process.ExitCode;
            return false;
        });

        Assert.True(run is { Stopped: true, Interrupted: false, Killed: false } && run.ExitCode == own, report);
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleCtrlHandler(nint handler, bool add);

    [Fact]
    public void Nothing_Is_Started_For_A_Request_That_Is_Cancelled_Already()
    {
        var run = MigrateForwarder.CaptureProcess(Dotnet, ["--version"], TimeSpan.FromMinutes(5), new StopRequest(new CancellationToken(canceled: true)));

        Assert.Contains("Nothing was run", run.StartFailure, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ the build project behind `tamp mcp`

    /// <summary>Only a real run has anything to clean up; the compile, a list and a plan are killed.</summary>
    [Theory]
    [InlineData("Deploy", true)]
    [InlineData("--list", false)]
    [InlineData("--plan", false)]
    public void What_The_Build_Is_Asked_For_Decides_How_It_Is_Stopped(string argument, bool interrupted)
    {
        using var build = new GuardedBuild();
        using var cancel = new CancellationTokenSource();
        List<StopRequest> stops = [];
        var invoker = Compiled(build, (_, stop) =>
        {
            stops.Add(stop);
            return new MigrateRun(130, "", "said") { Stopped = true };
        });

        var (exit, _, stderr) = invoker.Run([argument], cancel.Token);

        Assert.Equal([cancel.Token, cancel.Token], stops.Select(s => s.Token));
        Assert.Equal([TimeSpan.Zero, interrupted ? Mcp.BuildProjectInvoker.StopGrace : TimeSpan.Zero], stops.Select(s => s.Grace));
        Assert.Equal(interrupted ? 130 : Mcp.BuildProjectInvoker.NotRun, exit);
        Assert.Contains("the request was cancelled, or the server is stopping", stderr, StringComparison.Ordinal);
    }

    /// <summary>What became of the build. Only one that was interrupted is said to have been (#358).</summary>
    [Theory]
    [InlineData(true, false, 130, "so the build was interrupted. It ended by itself.")]
    [InlineData(true, true, 137, "so the build was interrupted, and killed because it had not ended when its grace period was over. Its cleanup targets may not have run.")]
    [InlineData(false, true, 137, "so the build was to be interrupted. That could not be done, and it was killed. Its cleanup targets may not have run.")]
    [InlineData(false, false, 0, "but the build ended by itself before it was interrupted.")]
    public void The_Answer_Says_How_A_Stopped_Build_Ended(bool interrupted, bool killed, int exitCode, string said)
    {
        using var build = new GuardedBuild();
        var invoker = Compiled(build, (_, _) => new MigrateRun(exitCode, "", "said") { Stopped = true, Interrupted = interrupted, Killed = killed });

        var (exit, _, stderr) = invoker.Run(["Deploy"]);

        Assert.Equal(exitCode, exit);
        Assert.Equal($"said{Environment.NewLine}tamp mcp: the request was cancelled, or the server is stopping, {said}", stderr);
    }

    /// <summary>A server that does not wait for the interrupt and the grace period leaves the build behind.</summary>
    [Fact]
    public void The_Server_Waits_For_The_Interrupt_And_The_Whole_Grace_Period()
    {
        var grace = Mcp.BuildProjectInvoker.StopGrace;
        Assert.True(Mcp.BuildProjectInvoker.ServerStopLimit > (OperatingSystem.IsWindows() ? grace + grace : grace));
    }

    /// <summary>The build forces its own exit after 12 seconds (10, and 2 to unwind); the kill is for one that does not.</summary>
    [Fact]
    public void The_Kill_Comes_After_The_Builds_Own_Forced_Exit() =>
        Assert.True(Mcp.BuildProjectInvoker.StopGrace > TimeSpan.FromSeconds(12));

    /// <summary>The invoker for a build that compiles, where <paramref name="run"/> stands for <c>dotnet run</c>.</summary>
    private static Mcp.BuildProjectInvoker Compiled(GuardedBuild build, Func<IReadOnlyList<string>, StopRequest, MigrateRun> run)
    {
        build.Compile("class Build : Tamp.TampBuild { static int Main(string[] args) => Execute<Build>(args); }", ["Tamp.Core"]);
        var properties = System.Text.Json.JsonSerializer.Serialize(new
        {
            Properties = new
            {
                TargetPath = build.Target,
                RunCommand = "dotnet",
                RunArguments = $"exec \"{build.Target}\"",
                ProjectAssetsFile = Path.Combine(build.Directory, "project.assets.json"),
            },
        });
        return new(build.Project, (_, arguments, _, stop) =>
        {
            var answer = run(arguments, stop);
            return arguments[0] == "build" ? new MigrateRun(0, properties, "") : answer;
        });
    }

    /// <summary>-1 is also "not run": a list or a plan that ended with it still has to say what happened.</summary>
    [Fact]
    public void A_Build_That_Ends_With_Minus_One_Says_So()
    {
        using var build = new GuardedBuild();
        var tools = new Mcp.TampMcpTools(Compiled(build, (_, _) => new MigrateRun(-1, "", "no license")));

        Assert.Contains("ended with exit code -1. no license", tools.ListTargets(), StringComparison.Ordinal);
    }

    /// <summary>The invoker goes through the captured run (no standard input), and a read has a time limit; a real run has none.</summary>
    [Fact]
    public void The_Build_Is_Run_Captured_And_A_Read_Is_Bounded()
    {
        using var build = new GuardedBuild();
        build.Compile("class Build : Tamp.TampBuild { static int Main(string[] args) => Execute<Build>(args); }", ["Tamp.Core"]);
        var invoker = build.Invoker();

        invoker.Run(["--list", "--all", "--format", "json"]);
        invoker.Run(["Pack", "--plan", "--format", "json"]);
        invoker.Run(["Deploy", "--enforce", "agent"]);

        var read = Mcp.BuildProjectInvoker.ReadLimit;
        // The compile before each is bounded whatever follows it.
        Assert.Equal([read, read, read, read, read, Timeout.InfiniteTimeSpan], build.Limits);
    }

    [Fact]
    public void A_Build_That_Does_Not_Answer_In_Time_Is_A_Failure_That_Says_So()
    {
        var invoker = new Mcp.BuildProjectInvoker("build/Build.csproj", (_, _, _) => new MigrateRun(-1, "half a cat", "") { TimedOut = true });

        var (exit, stdout, stderr) = invoker.Run(["--list"]);

        Assert.Equal((-1, ""), (exit, stdout));
        Assert.Contains("did not compile within 10 minutes", stderr, StringComparison.Ordinal);
    }

    /// <summary>#319: a compile whose answer was cut off is no answer, even if the part that came looks like one.</summary>
    [Fact]
    public void A_Build_Is_Not_Started_On_Half_An_Answer_From_The_Compile()
    {
        using var build = new GuardedBuild();
        build.Compile("class Build : Tamp.TampBuild { static int Main(string[] args) => Execute<Build>(args); }", ["Tamp.Core"]);

        var (exit, stdout, stderr) = build.Invoker(cutOff: "build").Run(["--list"]);

        Assert.Equal((-1, ""), (exit, stdout));
        Assert.Contains("compiled, but its output could not be read to the end", stderr, StringComparison.Ordinal);
        Assert.Contains("Nothing was run.", stderr, StringComparison.Ordinal);
        Assert.False(build.WasRun);
    }

    /// <summary>#319: every tool that answers with what the build printed gives an error instead of the part that was read.</summary>
    [Fact]
    public void A_List_Or_Plan_That_Was_Cut_Off_Is_An_Error()
    {
        using var build = new GuardedBuild();
        build.Compile("class Build : Tamp.TampBuild { static int Main(string[] args) => Execute<Build>(args); }", ["Tamp.Core"]);
        var tools = new Mcp.TampMcpTools(build.Invoker(cutOff: "run"));

        foreach (var answer in new[] { tools.ListTargets(), tools.DescribeTarget("Pack"), tools.Plan("Pack") })
        {
            using var document = System.Text.Json.JsonDocument.Parse(answer);
            Assert.Contains("ended with exit code 0, but its output could not be read to the end",
                document.RootElement.GetProperty("error").GetString(), StringComparison.Ordinal);
        }
    }

    /// <summary>A target that did run is not reported as one that did not: its exit code does not come from the output. The text says it may be cut short.</summary>
    [Fact]
    public void A_Target_That_Ran_Keeps_Its_Exit_Code_And_Says_The_Output_Was_Cut_Off()
    {
        using var build = new GuardedBuild();
        build.Compile("class Build : Tamp.TampBuild { static int Main(string[] args) => Execute<Build>(args); }", ["Tamp.Core"]);

        using var result = System.Text.Json.JsonDocument.Parse(new Mcp.TampMcpTools(build.Invoker(cutOff: "run")).RunTarget("Deploy"));

        Assert.Equal(0, result.RootElement.GetProperty("exitCode").GetInt32());
        Assert.Contains("its output could not be read to the end", result.RootElement.GetProperty("stderr").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_Captured_Run_That_Cannot_Start_Says_Why_Instead_Of_Throwing()
    {
        var (run, report) = ProcessReport.Of(() =>
            MigrateForwarder.CaptureProcess(Path.Combine(Path.GetTempPath(), "no-such-dotnet-" + Guid.NewGuid().ToString("N")), ["--version"], TimeSpan.FromMinutes(5)));

        Assert.True(run is { TimedOut: false, StartFailure: not null }, report);
    }

    [Fact]
    public void The_Version_Is_A_Package_Version_Without_Build_Metadata()
    {
        var v = MigrateForwarder.PackageVersion;
        Assert.DoesNotContain('+', v);
        Assert.Matches(@"^\d+\.\d+\.\d+", v);
    }
}
