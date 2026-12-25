using System.Diagnostics;
using System.Globalization;
using Tamp.Tests;
using Xunit;
using Xunit.Sdk;

namespace Tamp.Core.Tests;

/// <summary>#341: what a test prints when its hang guard ends it. It is only ever needed when nobody can look any more.</summary>
public sealed class HangWatchTests
{
    /// <summary>A shell that waits for a child of its own, for longer than any test does.</summary>
    private static Process Sleeper()
    {
        var plan = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe", ["/c", "ping -n 600 127.0.0.1 >nul"])
            : new ProcessStartInfo("/bin/sh", ["-c", "sleep 600; true"]);
        plan.CreateNoWindow = true;
        return Process.Start(plan)!;
    }

    private static readonly string Child = OperatingSystem.IsWindows() ? "ping" : "sleep 600";

    [Fact]
    public void The_Report_Has_The_Process_And_What_It_Started_With_Their_Command_Lines()
    {
        var watch = new HangWatch();
        using var process = Sleeper();
        try
        {
            string report;
            do report = watch.Report(process.Id); // until the shell has got to its child
            while (report.Split('\n').Count(l => l.StartsWith("  ", StringComparison.Ordinal) && l.Contains(Child, StringComparison.Ordinal)) < 2 && watch.Elapsed < HangWatch.Guard);

            var lines = report.Split('\n').Select(l => l.TrimEnd()).ToList();
            var root = lines.FindIndex(l => l.StartsWith($"  {process.Id} ", StringComparison.Ordinal));
            Assert.True(root > 0, report);
            Assert.True(lines[root].Contains($"started {process.StartTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture)}", StringComparison.Ordinal), report);
            Assert.True(lines[root].Contains(" threads", StringComparison.Ordinal) && lines[root].Contains(" s (+", StringComparison.Ordinal), report);
            Assert.True(lines.Skip(root + 1).Any(l => l.StartsWith("    ", StringComparison.Ordinal) && l.Contains(Child, StringComparison.Ordinal)), report);
            Assert.True(report.Contains($"machine: {Environment.ProcessorCount} processors", StringComparison.Ordinal), report);
            Assert.True(lines.Any(l => l.StartsWith("all processes still there: +", StringComparison.Ordinal)), report);
        }
        finally { process.Kill(entireProcessTree: true); }
    }

    [Fact]
    public void A_Process_That_Has_Ended_Is_Reported_As_Ended()
    {
        var watch = new HangWatch();
        using var process = Sleeper();
        process.Kill(entireProcessTree: true);
        process.WaitForExit();

        var report = watch.Report(process.Id);

        Assert.True(report.Contains($"{process.Id} has ended", StringComparison.Ordinal), report);
    }

    [Fact]
    public void What_Waits_By_Itself_Is_Looked_At_While_It_Runs()
    {
        Assert.Equal((5, null), HangWatch.During(() => 5));

        using var looked = new ManualResetEventSlim();
        using var process = Sleeper();
        try
        {
            var (inTime, report) = HangWatch.During(() => looked.Wait(HangWatch.Guard), after: TimeSpan.Zero, looked.Set);

            Assert.True(inTime);
            Assert.Contains($"processes under {Environment.ProcessId},", report, StringComparison.Ordinal);
            Assert.True(report!.Contains($"    {process.Id} ", StringComparison.Ordinal), report);
        }
        finally { process.Kill(entireProcessTree: true); }
    }

    [Fact]
    public async Task A_Task_That_Does_Not_End_Fails_With_The_Report()
    {
        Assert.Equal(5, await HangWatch.Within(Task.FromResult(5)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => HangWatch.Within(Task.FromException(new InvalidOperationException())));

        var ex = await Assert.ThrowsAsync<FailException>(() => HangWatch.Within(new TaskCompletionSource().Task, TimeSpan.FromMilliseconds(1)));

        Assert.Contains($"processes under {Environment.ProcessId},", ex.Message, StringComparison.Ordinal);
    }
}
