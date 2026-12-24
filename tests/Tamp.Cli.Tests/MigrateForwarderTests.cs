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
        var run = MigrateForwarder.CaptureProcess(Dotnet, ["--version"], TimeSpan.FromMinutes(5));

        Assert.Equal(0, run.ExitCode);
        Assert.False(run.TimedOut);
        Assert.Null(run.StartFailure);
        Assert.Matches(@"^\d+\.\d+\.\d+", run.Stdout.Trim());
    }

    [Fact]
    public void A_Captured_Run_That_Fails_Returns_Its_Exit_Code_And_What_It_Said()
    {
        var run = MigrateForwarder.CaptureProcess(Dotnet, ["no-such-file-to-execute.dll"], TimeSpan.FromMinutes(5));

        Assert.NotEqual(0, run.ExitCode);
        Assert.True(MigrateForwarder.DispatchFailed(run.ExitCode));
        Assert.False(run.TimedOut);
        Assert.Contains("no-such-file-to-execute.dll", run.Stdout + run.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void A_Captured_Run_Past_Its_Time_Limit_Is_Stopped_And_Says_So()
    {
        // No time at all: the process is stopped before it can finish, and the call still returns.
        var run = MigrateForwarder.CaptureProcess(Dotnet, ["--info"], TimeSpan.Zero);

        Assert.True(run.TimedOut);
        Assert.Null(run.StartFailure);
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

        var run = MigrateForwarder.CaptureProcess(reader, arguments, TimeSpan.FromSeconds(60));

        Assert.Null(run.StartFailure);
        Assert.False(run.TimedOut);
        Assert.Equal("", run.Stdout);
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

    [Fact]
    public void A_Captured_Run_That_Cannot_Start_Says_Why_Instead_Of_Throwing()
    {
        var run = MigrateForwarder.CaptureProcess(Path.Combine(Path.GetTempPath(), "no-such-dotnet-" + Guid.NewGuid().ToString("N")), ["--version"], TimeSpan.FromMinutes(5));

        Assert.NotNull(run.StartFailure);
        Assert.False(run.TimedOut);
    }

    [Fact]
    public void The_Version_Is_A_Package_Version_Without_Build_Metadata()
    {
        var v = MigrateForwarder.PackageVersion;
        Assert.DoesNotContain('+', v);
        Assert.Matches(@"^\d+\.\d+\.\d+", v);
    }
}
