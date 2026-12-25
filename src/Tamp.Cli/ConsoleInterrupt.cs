using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Tamp.Cli;

/// <summary>
/// Ctrl+C for a process that has a Windows console of its own, as everything <c>CaptureProcess</c>
/// (<see cref="MigrateForwarder"/>) starts does. Windows only lets a process on that console send it, and one that joins the console gets the event too. So a
/// second <c>tamp</c> does it: this process keeps its own console, and its handlers see nothing.
/// </summary>
internal static class ConsoleInterrupt
{
    /// <summary>What the second <c>tamp</c> is started with, followed by a process id and the name of an event. Not for people, so not in <c>--help</c>.</summary>
    internal const string Verb = "--interrupt-console-of";

    private const int Sent = 0, Failed = 1;

    // How long it may take to notice that nobody needs the second tamp any more. Its end is noticed at once.
    private static readonly TimeSpan Look = TimeSpan.FromMilliseconds(100);

    private static readonly TimeSpan AfterTheKill = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Interrupt everything on <paramref name="process"/>'s console. False when that was not done: it could not be, the process
    /// ended first, or the second <c>tamp</c> had not got that far after <paramref name="limit"/>. True does not mean that the
    /// process will stop: a program may ignore it.
    /// </summary>
    /// <param name="process">Any process on that console.</param>
    /// <param name="limit">How long the second <c>tamp</c> may take.</param>
    /// <param name="tamp">Its assembly, when it is not to be this one (tests).</param>
    internal static bool Send(Process process, TimeSpan limit, string? tamp = null)
    {
        tamp ??= typeof(ConsoleInterrupt).Assembly.Location;
        if (tamp.Length == 0 || ExecutableLocator.Current.ResolveDotnet() is not { } dotnet) return false;
        try
        {
            var name = $@"Local\tamp-interrupt-{Guid.NewGuid():N}";
            using var pressing = new EventWaitHandle(false, EventResetMode.ManualReset, name);
            using var sender = Process.Start(new ProcessStartInfo(dotnet, [tamp, Verb, process.Id.ToString(CultureInfo.InvariantCulture), name])
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                // None of ours: under `tamp mcp` they are the protocol.
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            if (sender is null) return false;
            return WaitFor(sender.WaitForExit, () => GiveUp(sender), () => pressing.WaitOne(0), () => process.HasExited, limit, TimeProvider.System)
                ?? sender.ExitCode == Sent;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// Wait for the second <c>tamp</c>. Null when it has ended by itself, and so has an answer. Otherwise it was not needed any
    /// more or took too long, and this is whether it may have pressed Ctrl+C. It is killed, unless it has and the process has ended.
    /// </summary>
    /// <param name="senderEnded">Waits for the end of the second <c>tamp</c>, for a time.</param>
    /// <param name="giveUp">Kills it. Afterwards it does nothing more.</param>
    /// <param name="pressing">Whether it had got as far as Ctrl+C.</param>
    /// <param name="processEnded">Whether the process to interrupt has ended.</param>
    /// <param name="limit">How long the second <c>tamp</c> may take.</param>
    /// <param name="time">The clock for <paramref name="limit"/>.</param>
    internal static bool? WaitFor(Func<TimeSpan, bool> senderEnded, Action giveUp, Func<bool> pressing, Func<bool> processEnded, TimeSpan limit, TimeProvider time)
    {
        var start = time.GetTimestamp();
        while (true)
        {
            var left = limit - time.GetElapsedTime(start);
            if (senderEnded(left < TimeSpan.Zero ? TimeSpan.Zero : left < Look ? left : Look)) return null;
            if (processEnded())
            {
                if (pressing()) return true; // its work is done: it ends by itself, and must not be killed while it does
            }
            else if (time.GetElapsedTime(start) < limit) continue;
            giveUp();
            return pressing(); // only now: until it was killed it could still get there
        }
    }

    private static void GiveUp(Process sender)
    {
        try
        {
            sender.Kill();
            sender.WaitForExit(AfterTheKill);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { /* it is ending already */ }
    }

    /// <summary>
    /// The second <c>tamp</c>: join the console of <paramref name="processId"/> and press Ctrl+C there. Its exit code. It sets the
    /// event <paramref name="pressing"/> just before, so that the first one knows what it did if it is killed.
    /// </summary>
    internal static int Run(string processId, string pressing)
    {
        if (!int.TryParse(processId, NumberStyles.None, CultureInfo.InvariantCulture, out var pid)) return Failed;
        using var announced = new EventWaitHandle(false, EventResetMode.ManualReset, pressing);
        FreeConsole();
        return AttachConsole(pid)
            && SetConsoleCtrlHandler(0, true) // not this process
            && announced.Set()
            && GenerateConsoleCtrlEvent(0 /* CTRL_C_EVENT */, 0 /* everything on the console */) ? Sent : Failed;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeConsole();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleCtrlHandler(nint handler, bool add);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GenerateConsoleCtrlEvent(uint control, uint processGroup);
}
