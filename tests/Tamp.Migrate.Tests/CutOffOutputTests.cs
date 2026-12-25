using System.Collections.Concurrent;
using Tamp.Migrate.Verify;
using Xunit;

namespace Tamp.Migrate.Tests;

/// <summary>
/// Output that was not read to its end is not an answer (tamp-build/tamp#321): a process that ended with exit code 0 and of
/// whose output nothing was read used to come back as one that printed nothing, and <c>--verify</c> decided from that.
/// The start check has its test in <see cref="BuildStartTests"/>, because it needs a real build.
/// </summary>
public sealed class CutOffOutputTests : IDisposable
{
    private readonly string _temp = PhysicalPath.Of(Directory.CreateTempSubdirectory("tamp-migrate-cutoff-").FullName);

    public void Dispose()
    {
        try { Directory.Delete(_temp, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the OS temp directory */ }
    }

    private const string CutOff = "its output could not be read to the end";

    // ------------------------------------------------------------------ one process

    private (DotnetBuildCompiler.Finished Run, RunReport Report) DotnetVersion(TimeSpan afterTheEnd, Func<TextReader, TextReader> through)
    {
        // `dotnet --version`: no build, no network. The host this test run is on: <dotnet root>/shared/Microsoft.NETCore.App/<version>/ is the runtime's directory.
        var host = Path.GetFullPath(Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
        var dotnet = File.Exists(host) ? host : "dotnet";
        var report = new RunReport();
        return (report.Add(() => DotnetBuildCompiler.Run(dotnet, ["--version"], _temp, TimeSpan.FromMinutes(5), slow: null, afterTheEnd, through), "dotnet --version"), report);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_Run_Whose_Output_Was_Not_Read_To_The_End_Says_So(bool stdout)
    {
        using var never = new ManualResetEvent(false);
        var streams = 0;

        var (run, report) = DotnetVersion(TimeSpan.FromMilliseconds(200), stream => streams++ == (stdout ? 0 : 1) ? new HeldUp(never) : stream);
        never.Set();

        Assert.True(run is { ExitCode: 0, TimedOut: false, OutputIncomplete: true }, report.ToString());
    }

    [Fact]
    public void A_Run_Whose_Output_Breaks_Off_Is_Incomplete()
    {
        var (run, report) = DotnetVersion(TimeSpan.FromMinutes(1), _ => new HeldUp(null));

        Assert.True(run is { ExitCode: 0, TimedOut: false, OutputIncomplete: true }, report.ToString());
    }

    /// <summary>The pool may have no thread to spare for as long as anyone waits (#319), so the output is read on other threads.</summary>
    [Fact]
    public void The_Output_Is_Read_Whole_And_Not_On_The_Thread_Pool()
    {
        var readers = new ConcurrentBag<bool>();

        var (run, report) = DotnetVersion(TimeSpan.FromMinutes(1), stream => new Observed(stream, () => readers.Add(Thread.CurrentThread.IsThreadPoolThread)));

        Assert.True(run is { ExitCode: 0, TimedOut: false, OutputIncomplete: false } && run.StandardOutput.Trim().Length > 0, report.ToString());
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
    }

    private sealed class Observed(TextReader inner, Action onRead) : TextReader
    {
        public override int Read(char[] buffer, int index, int count)
        {
            onRead();
            return inner.Read(buffer, index, count);
        }

        public override Task<string> ReadToEndAsync() => Task.Run(() => { onRead(); return inner.ReadToEnd(); });
    }

    // ------------------------------------------------------------------ the compile

    /// <summary>
    /// The compile is up to five processes. With all of their output there is a verdict; with any of it cut off there is none,
    /// whatever the exit code and however plausible the part that was read. No process is started here.
    /// </summary>
    [Theory]
    [InlineData("nothing", true, VerifyStatus.StartNotVerified, 4)]
    [InlineData("nothing", false, VerifyStatus.Unflagged, 5)]
    [InlineData("restore", false, VerifyStatus.NotCompiled, 1)]
    [InlineData("evaluate", false, VerifyStatus.NotCompiled, 2)]
    [InlineData("preprocess", false, VerifyStatus.NotCompiled, 3)]
    [InlineData("compile", true, VerifyStatus.NotCompiled, 4)]
    [InlineData("compile", false, VerifyStatus.NotCompiled, 4)]
    [InlineData("compile again", false, VerifyStatus.NotCompiled, 5)]
    public void A_Compile_Is_Not_Verified_When_Any_Of_Its_Output_Is_Cut_Off(string cutOff, bool compiles, string status, int runs)
    {
        var root = Path.Combine(_temp, "repo");
        Directory.CreateDirectory(Path.Combine(root, "build"));
        File.WriteAllText(Path.Combine(root, "build", "_build.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        File.WriteAllText(Path.Combine(root, "build", "Build.cs"), "class Build { }\n");
        var steps = new List<string>();
        DotnetBuildCompiler.Finished Run(string dotnet, IReadOnlyList<string> arguments, string directory, TimeSpan limit)
        {
            var (step, exit, stdout) = Canned(arguments, compiles);
            steps.Add(step);
            return new DotnetBuildCompiler.Finished(exit, stdout, "", TimedOut: false) { OutputIncomplete = step == cutOff };
        }

        var exit = Program.Run(["nuke", "--root", root, "--dry-run", "--verify"], new DotnetBuildCompiler(Directory.CreateDirectory(Path.Combine(_temp, "scratch")).FullName, Run));

        var verify = VerifyReport.Read(File.ReadAllText(Path.Combine(root, "tamp-migration.json")))!;
        Assert.Equal(status, verify.Status);
        Assert.Equal(runs, steps.Count(s => s != "start check"));
        if (cutOff == "nothing") return;
        Assert.Equal(cutOff, steps[^1]); // nothing goes on from half an answer
        Assert.Equal((MigrateExitCodes.NotVerified, 0, false), (exit, verify.Errors, verify.Complete));
        Assert.Contains(CutOff, Assert.Single(verify.BuildErrors), StringComparison.Ordinal);
    }

    /// <summary>
    /// MSBuild that can't evaluate the project has not said which targets the repository adds to it (tamp-build/tamp#326).
    /// The compile went on without them, and its verdict was on another build.
    /// </summary>
    [Theory]
    [InlineData("evaluate", "MSB4019")]
    [InlineData("preprocess", "MSB4019")]
    [InlineData("evaluate", null)]
    [InlineData("preprocess", null)]
    public void A_Project_That_Does_Not_Evaluate_Is_Not_Verified(string fails, string? error)
    {
        var root = Path.Combine(_temp, "repo");
        Directory.CreateDirectory(Path.Combine(root, "build"));
        File.WriteAllText(Path.Combine(root, "build", "_build.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        File.WriteAllText(Path.Combine(root, "build", "Build.cs"), "class Build { }\n");
        var steps = new List<string>();
        DotnetBuildCompiler.Finished Run(string dotnet, IReadOnlyList<string> arguments, string directory, TimeSpan limit)
        {
            var (step, exit, stdout) = Canned(arguments, compiles: true);
            steps.Add(step);
            return step != fails ? new(exit, stdout, "", TimedOut: false)
                : new(1, error is null ? "" : $"{Path.Combine(root, "eng", "after.targets")}(2,3): error {error}: The imported project \"nope.targets\" was not found.\n", "", TimedOut: false);
        }

        var exit = Program.Run(["nuke", "--root", root, "--dry-run", "--verify"], new DotnetBuildCompiler(Directory.CreateDirectory(Path.Combine(_temp, "scratch")).FullName, Run));

        var verify = VerifyReport.Read(File.ReadAllText(Path.Combine(root, "tamp-migration.json")))!;
        Assert.Equal((MigrateExitCodes.NotVerified, VerifyStatus.NotCompiled, 0), (exit, verify.Status, verify.Errors));
        Assert.Equal(fails, steps[^1]); // and nothing was compiled
        Assert.Contains(error ?? "The evaluation of the build project exited 1", Assert.Single(verify.BuildErrors), StringComparison.Ordinal);
    }

    // What each of the processes leaves behind, and prints.
    private (string Step, int Exit, string Stdout) Canned(IReadOnlyList<string> arguments, bool compiles)
    {
        if (arguments.Contains("-t:Restore"))
        {
            var assets = Path.Combine(_temp, "project.assets.json");
            File.WriteAllText(assets, """{ "libraries": { "Tamp.Core/1.0.0": { "type": "package" } } }""");
            return ("restore", 0, assets + "\n");
        }
        if (arguments.Contains("-getProperty:CustomAfterMicrosoftCommonTargets")) return ("evaluate", 0, "\n");
        if (arguments.Any(a => a.StartsWith("-pp:", StringComparison.Ordinal))) return ("preprocess", 0, "");

        const string Output = "-p:TampVerifyOutput=";
        if (arguments.FirstOrDefault(a => a.StartsWith(Output, StringComparison.Ordinal)) is not { } output) return ("start check", 0, "");
        var again = arguments.Any(a => a.StartsWith("-p:TampVerifyGenerated=", StringComparison.Ordinal));
        if (compiles) return ("compile", 0, "");
        var generated = Directory.CreateDirectory(Path.Combine(output[Output.Length..], DotnetBuildCompiler.GeneratedDirectory));
        File.WriteAllText(Path.Combine(generated.FullName, "Some.g.cs"), "");
        static string Result(string id, string level, string text) => $$"""{ "ruleId": "{{id}}", "level": "{{level}}", "message": { "text": "{{text}}" } }""";
        File.WriteAllText(Path.Combine(output[Output.Length..], "_build.sarif"), $$"""
            { "runs": [ { "results": [ {{Result(SarifErrorLog.ProbeRanId, "note", "")}}, {{Result(SarifErrorLog.ProbeErrorId, "note", "CS0103: no such name")}},
              {{Result(SarifErrorLog.ProbeGeneratedId, "note", again ? "1" : "0")}} ] } ] }
            """);
        return (again ? "compile again" : "compile", 1, "");
    }

    // ------------------------------------------------------------------ the other two places that read a process's output

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, "its answer could not be read to the end")]
    public void An_Evaluation_That_Was_Cut_Off_Is_No_Answer(bool cutOff, string? problem)
    {
        const string Answer = """{ "Properties": { "TargetFrameworks": "", "DirectoryBuildPropsPath": "", "DirectoryBuildTargetsPath": "", "DirectoryPackagesPropsPath": "" }, "Items": { "Compile": [] } }""";
        using var said = new StringWriter();

        var answer = ProjectEvaluation.Of(_temp, Path.Combine(_temp, "_build.csproj"), TimeSpan.FromMinutes(1), said,
            (_, _, _, _, _) => new DotnetBuildCompiler.Finished(0, Answer, "", TimedOut: false) { OutputIncomplete = cutOff });

        Assert.Equal(problem, answer.Problem);
    }

    /// <summary>The migration rewrites files in place, so a list of changes that may be longer than what was read is no clean tree.</summary>
    [Fact]
    public void A_Working_Tree_Is_Not_Clean_When_Gits_Answer_Was_Cut_Off()
    {
        string? Problem(DotnetBuildCompiler.Finished finished) => CleanTree.Problem(_temp, "git", (_, _, _, _) => finished);
        var clean = new DotnetBuildCompiler.Finished(0, "", "", TimedOut: false);

        Assert.Null(Problem(clean));
        Assert.Contains(CutOff, Problem(clean with { OutputIncomplete = true }), StringComparison.Ordinal);
        Assert.Contains("timed out", Problem(clean with { TimedOut = true }), StringComparison.Ordinal);
        Assert.Contains("isn't a git working tree (fatal: no)", Problem(clean with { ExitCode = 128, StandardError = "fatal: no\n" }), StringComparison.Ordinal);
        Assert.Contains("has 1 uncommitted change", Problem(clean with { StandardOutput = " M tamp-migration.md\n M build/Build.cs\n" }), StringComparison.Ordinal);
    }
}
