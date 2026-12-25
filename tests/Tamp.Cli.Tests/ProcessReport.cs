using System.Diagnostics;

namespace Tamp.Cli.Tests;

/// <summary>What a failed assertion about a process prints, so that a failure seen once in CI can be explained (#319).</summary>
internal static class ProcessReport
{
    public static string Of(int? exitCode, string stdout, string stderr, TimeSpan elapsed) =>
        $"""
        exit code {exitCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none (still running)"} after {elapsed.TotalSeconds:0.000} s; {Pool()}
        --- stdout
        {stdout}
        --- stderr
        {stderr}
        ---
        """;

    /// <summary>A captured run, with how long it took and what came of it.</summary>
    public static (MigrateRun Run, string Report) Of(Func<MigrateRun> capture)
    {
        var clock = Stopwatch.StartNew();
        var run = capture();
        return (run, $"timed out: {run.TimedOut}; output incomplete: {run.OutputIncomplete}; start failure: {run.StartFailure ?? "none"}; {Of(run.ExitCode, run.Stdout, run.Stderr, clock.Elapsed)}");
    }

    /// <summary>
    /// The descendants of a process that did not end in time, with the processor time each has used: which of them it waits
    /// for, and whether that one is busy or stuck.
    /// </summary>
    public static string Tree(int pid)
    {
        try
        {
            var table = OperatingSystem.IsWindows() ? WindowsTable() : ProcessTable.Read();
            var children = table.ToLookup(p => p.Parent);
            var lines = new List<string>();
            void Add(ProcessEntry process, int depth)
            {
                lines.Add($"{new string(' ', depth * 2)}{process.Pid} ({Used(process.Pid)}) {process.Command}");
                if (depth < 10) foreach (var child in children[process.Pid]) Add(child, depth + 1);
            }
            foreach (var root in table.Where(p => p.Pid == pid)) Add(root, 0);
            return $"--- processes{Environment.NewLine}{string.Join(Environment.NewLine, lines)}";
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception) { return $"--- processes: {ex.Message}"; }
    }

    private static List<ProcessEntry> WindowsTable()
    {
        const string script = "Get-CimInstance Win32_Process | ForEach-Object { \"$($_.ProcessId) $($_.ParentProcessId) 0 $($_.CommandLine)\" }";
        using var powershell = Process.Start(new ProcessStartInfo("powershell", ["-NoProfile", "-NonInteractive", "-Command", script])
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        })!;
        return ProcessTable.ParsePs(powershell.StandardOutput.ReadToEnd());
    }

    private static string Used(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return $"{process.TotalProcessorTime.TotalSeconds:0.0} s of processor, {process.Threads.Count} threads, started {process.StartTime:HH:mm:ss}";
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return "ended"; }
    }

    private static string Pool()
    {
        ThreadPool.GetMinThreads(out var min, out _);
        ThreadPool.GetMaxThreads(out var max, out _);
        return $"thread pool: {ThreadPool.ThreadCount} threads ({min} to {max}), {ThreadPool.PendingWorkItemCount} queued, {Environment.ProcessorCount} processors";
    }
}
