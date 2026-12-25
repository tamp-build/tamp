using System.Diagnostics;
using Tamp.Tests;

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

    /// <summary>
    /// A captured run, with how long it took and what came of it; if that was longer than the hang guard, also what was
    /// running then.
    /// </summary>
    public static (MigrateRun Run, string Report) Of(Func<MigrateRun> capture)
    {
        var clock = Stopwatch.StartNew();
        var (run, hang) = HangWatch.During(capture);
        return (run, $"timed out: {run.TimedOut}; output incomplete: {run.OutputIncomplete}; start failure: {run.StartFailure ?? "none"}; {Of(run.ExitCode, run.Stdout, run.Stderr, clock.Elapsed)}{(hang is null ? "" : Environment.NewLine + hang)}");
    }

    private static string Pool()
    {
        ThreadPool.GetMinThreads(out var min, out _);
        ThreadPool.GetMaxThreads(out var max, out _);
        return $"thread pool: {ThreadPool.ThreadCount} threads ({min} to {max}), {ThreadPool.PendingWorkItemCount} queued, {Environment.ProcessorCount} processors";
    }
}
