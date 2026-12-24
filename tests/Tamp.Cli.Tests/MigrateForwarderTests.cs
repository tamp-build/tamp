using System.Text.RegularExpressions;
using Xunit;

namespace Tamp.Cli.Tests;

/// <summary><c>tamp migrate</c> forwards to Tamp.Migrate at the CLI's own version (ADR 0021).</summary>
public sealed class MigrateForwarderTests
{
    [Fact]
    public void Forwards_Everything_After_Migrate_To_The_Same_Version_Of_Tamp_Migrate()
    {
        var args = MigrateForwarder.Arguments("1.19.0", ["nuke", "--dry-run", "--root", "../repo"]);

        // SDK options before the package id: anything after it reaches the tool, not `dotnet tool execute`.
        Assert.Equal(["tool", "execute", "--allow-roll-forward", "Tamp.Migrate@1.19.0", "nuke", "--dry-run", "--root", "../repo"], args);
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
        // No time at all: the process is stopped before it can finish, and the call still returns.
        var (run, report) = ProcessReport.Of(() => MigrateForwarder.CaptureProcess(Dotnet, ["--info"], TimeSpan.Zero));

        Assert.True(run is { TimedOut: true, StartFailure: null }, report);
    }

    /// <summary>
    /// The .NET 10 SDK asks before it downloads a package, and the captured run has nobody to answer. An SDK option,
    /// so before the package id: after it, it would be the tool's.
    /// </summary>
    [Fact]
    public void Only_The_Captured_Run_Confirms_The_Download()
    {
        Assert.Equal(
            ["tool", "execute", "--yes", "--allow-roll-forward", "Tamp.Migrate@1.22.0", "nuke", "--dry-run"],
            MigrateForwarder.Arguments("1.22.0", ["nuke", "--dry-run"], confirmed: true));
        Assert.DoesNotContain("--yes", MigrateForwarder.Arguments("1.22.0", ["nuke"]));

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

        var (run, report) = ProcessReport.Of(() => MigrateForwarder.CaptureProcess(reader, arguments, TimeSpan.FromSeconds(60)));

        Assert.True(run is { TimedOut: false, OutputIncomplete: false, StartFailure: null, Stdout: "" }, report);
    }

    // ------------------------------------------------------------------ the build project behind `tamp mcp`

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
