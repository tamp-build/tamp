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
    /// <summary>What the second <c>tamp</c> is started with, followed by a process id. Not for people, so not in <c>--help</c>.</summary>
    internal const string Verb = "--interrupt-console-of";

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Interrupt everything on <paramref name="process"/>'s console. False when that could not be done. True
    /// does not mean that it will stop: a program may ignore it.
    /// </summary>
    internal static bool Send(Process process)
    {
        var tamp = typeof(ConsoleInterrupt).Assembly.Location;
        if (tamp.Length == 0 || ExecutableLocator.Current.ResolveDotnet() is not { } dotnet) return false;
        try
        {
            using var sender = Process.Start(new ProcessStartInfo(dotnet, [tamp, Verb, process.Id.ToString(CultureInfo.InvariantCulture)])
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                // None of ours: under `tamp mcp` they are the protocol.
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            if (sender is null) return false;
            if (sender.WaitForExit(Limit)) return sender.ExitCode == 0;
            sender.Kill();
            return false;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return false; }
    }

    /// <summary>The second <c>tamp</c>: join the console of <paramref name="processId"/> and press Ctrl+C there. Its exit code.</summary>
    internal static int Run(string processId)
    {
        if (!int.TryParse(processId, NumberStyles.None, CultureInfo.InvariantCulture, out var pid)) return 1;
        FreeConsole();
        return AttachConsole(pid)
            && SetConsoleCtrlHandler(0, true) // not this process
            && GenerateConsoleCtrlEvent(0 /* CTRL_C_EVENT */, 0 /* everything on the console */) ? 0 : 1;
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
