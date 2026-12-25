using System.Diagnostics;
using Xunit;

namespace Tamp.Core.Tests;

/// <summary>
/// What <see cref="ProcessGitRunner"/> returns when git's output outlives git (#247). The "git" is a shell that ends at
/// once and leaves a process behind that holds the output, which makes the race between the two certain.
/// </summary>
public sealed class ProcessGitRunnerTests : IDisposable
{
    private readonly Tamp.Tests.TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    /// <summary>Run the script for this platform as git.</summary>
    private (GitCommandResult Result, string Report) RunAsGit(string windows, string unix, TimeSpan afterExit)
    {
        var bin = Directory.CreateDirectory(_temp.File("bin")).FullName;
        var repo = AbsolutePath.Create(Directory.CreateDirectory(_temp.File("repo")).FullName);
        string[] args = [];
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(Path.Combine(bin, "git.cmd"), $"@echo off\r\n{windows}\r\nexit /b 0\r\n");
        }
        else
        {
            // Not a script file: running one that was written a moment ago can fail with "text file busy".
            File.CreateSymbolicLink(Path.Combine(bin, "git"), "/bin/sh");
            args = ["-c", unix];
        }

        var runner = new ProcessGitRunner(new ExecutableLocator(bin, repo.Value, OperatingSystem.IsWindows()), afterExit);
        var clock = Stopwatch.StartNew();
        var result = runner.Run(repo, args, TimeSpan.FromSeconds(60));
        return (result, $"exit code {result.ExitCode} after {clock.Elapsed.TotalSeconds:0.000} s\n--- stdout\n{result.StdOut}\n--- stderr\n{result.StdErr}\n---");
    }

    [Fact]
    public void Output_That_Arrives_After_Git_Has_Ended_Is_Returned()
    {
        var (result, report) = RunAsGit(
            windows: "start \"\" /b cmd /c \"ping -n 2 127.0.0.1 >nul & echo 7\"",
            unix: "(sleep 1; echo 7) & exit 0",
            afterExit: TimeSpan.FromSeconds(60));

        Assert.True(result.ExitCode == 0 && result.StdOut.Trim() == "7", report);
    }

    [Fact]
    public void A_Process_That_Keeps_The_Output_Open_Does_Not_Hold_Up_The_Answer()
    {
        // As ssh does with ControlPersist, here for 40 s.
        var clock = Stopwatch.StartNew();
        var (result, report) = RunAsGit(
            windows: "start \"\" /b ping -n 41 127.0.0.1 >nul\r\necho 7",
            unix: "sleep 40 >/dev/null & echo 7",
            afterExit: TimeSpan.FromSeconds(3));

        Assert.True(result.ExitCode == 0 && result.StdOut.Trim() == "7" && clock.Elapsed < TimeSpan.FromSeconds(30), report);
    }
}
