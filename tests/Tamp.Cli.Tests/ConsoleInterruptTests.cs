using System.Diagnostics;
using Tamp.Core.Tests;
using Tamp.Tests;
using Xunit;

namespace Tamp.Cli.Tests;

/// <summary>
/// The second <c>tamp</c> that presses Ctrl+C on a build's console (Windows), and how long the first one waits for it (#358).
/// What it does when all goes well is in <see cref="MigrateForwarderTests"/> and <see cref="McpServerProcessTests"/>.
/// </summary>
public sealed class ConsoleInterruptTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    private readonly ManualClock _clock = new();
    private readonly List<string> _steps = [];

    /// <summary>Waits for a sender that ends after <paramref name="senderTakes"/>, on behalf of a process that ends after <paramref name="processTakes"/>.</summary>
    private bool? WaitFor(TimeSpan senderTakes, TimeSpan processTakes, bool pressing = false) => ConsoleInterrupt.WaitFor(
        limit =>
        {
            _clock.Advance(limit);
            return _clock.Elapsed >= senderTakes;
        },
        () => _steps.Add("killed"),
        () => { _steps.Add("asked"); return pressing; },
        () => _clock.Elapsed >= processTakes,
        Limit, _clock);

    [Theory]
    [InlineData(1)]
    [InlineData(6)] // it was killed after 5 s, and the build with it
    [InlineData(15)]
    public void The_Sender_Has_The_Whole_Limit(int seconds)
    {
        Assert.Null(WaitFor(TimeSpan.FromSeconds(seconds), TimeSpan.MaxValue));

        Assert.Empty(_steps);
        Assert.Equal(TimeSpan.FromSeconds(seconds), _clock.Elapsed);
    }

    /// <summary>
    /// It may have pressed Ctrl+C at the last moment. The build is cleaning up then, so that counts as sent. It is asked for
    /// after the kill, or it could still happen after the question.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_Sender_That_Takes_Too_Long_Is_Killed_And_Then_Asked_How_Far_It_Got(bool pressing)
    {
        Assert.Equal(pressing, WaitFor(TimeSpan.MaxValue, TimeSpan.MaxValue, pressing));

        Assert.Equal(["killed", "asked"], _steps);
        Assert.Equal(Limit, _clock.Elapsed);
    }

    /// <summary>One that has pressed Ctrl+C has only its own end left, and is let go. Any other could still do it, on a console that is not the build's any more.</summary>
    [Theory]
    [InlineData(true, "asked")]
    [InlineData(false, "asked", "killed", "asked")]
    public void Nobody_Waits_For_The_Sender_When_The_Process_Has_Ended(bool pressing, params string[] steps)
    {
        Assert.Equal(pressing, WaitFor(TimeSpan.MaxValue, TimeSpan.FromSeconds(3), pressing));

        Assert.Equal(steps, _steps);
        Assert.Equal(TimeSpan.FromSeconds(3), _clock.Elapsed);
    }

    /// <summary>
    /// With no time at all the real one is killed, nearly always before it can do anything. On a busy machine it can still have
    /// got there, and then the answer says so.
    /// </summary>
    [WindowsFact]
    public void A_Process_Whose_Interrupt_Was_Not_Sent_Goes_On()
    {
        using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "ping.exe"), ["-n", "600", "127.0.0.1"])
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        })!;
        try
        {
            if (!ConsoleInterrupt.Send(process, TimeSpan.Zero, ForChildProcesses.File("Tamp.Cli"))) Assert.False(process.HasExited);
        }
        finally { process.Kill(); }

        Assert.True(process.WaitForExit(HangWatch.Guard));
        Assert.False(ConsoleInterrupt.Send(process, HangWatch.Guard, ForChildProcesses.File("Tamp.Cli"))); // and one that has ended has no console to press it on
    }
}
