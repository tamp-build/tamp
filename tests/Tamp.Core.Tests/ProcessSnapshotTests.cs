using System.Diagnostics;
using System.Globalization;
using Tamp.Tests;
using Xunit;

namespace Tamp.Core.Tests;

/// <summary>What the tests of a killed process tree go by (#400).</summary>
public sealed class ProcessSnapshotTests
{
    /// <summary>
    /// The shell starts a child and becomes a <c>sleep</c>, which never collects it: what process 1 of a container without
    /// an init does to every orphan, here on any machine.
    /// </summary>
    [Fact]
    public void A_Killed_Process_That_Nobody_Collects_Is_Not_Running()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var parent = Process.Start(new ProcessStartInfo("/bin/sh", ["-c", "sleep 600 & echo $!; exec sleep 600 >/dev/null"]) { RedirectStandardOutput = true })!;
        try
        {
            var pid = int.Parse(parent.StandardOutput.ReadLine()!, CultureInfo.InvariantCulture);
            using var child = Process.GetProcessById(pid);
            Assert.True(ProcessSnapshot.IsRunning(pid), "a child that is alive counts as running");
            // Until it is the sleep, the parent is still a shell, and that one collects a child that ends just after the echo (#411).
            Assert.True(BuildCancellationTests.WaitUntil(() => ProcessSnapshot.CommandLine(parent.Id)?.StartsWith("sleep ", StringComparison.Ordinal) == true, HangWatch.Guard),
                $"the shell should become a sleep, but is: {ProcessSnapshot.CommandLine(parent.Id)}");

            child.Kill();

            Assert.True(BuildCancellationTests.WaitUntil(() => !ProcessSnapshot.IsRunning(pid), HangWatch.Guard), "a zombie does not count as running");
            Assert.False(child.HasExited, "it should still be listed, or this shows nothing");
        }
        finally { parent.Kill(entireProcessTree: true); }
    }

    [Fact]
    public void A_Running_Process_Is_Running() => Assert.True(ProcessSnapshot.IsRunning(Environment.ProcessId));
}
