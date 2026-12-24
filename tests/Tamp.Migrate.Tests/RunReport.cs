using System.Diagnostics;
using System.Globalization;
using Tamp.Migrate.Verify;

namespace Tamp.Migrate.Tests;

/// <summary>
/// Runs processes as <c>--verify</c> does and keeps an account of each, so that a failure seen once in CI can be explained
/// (#310): what was run, how it ended, how long it took, what it printed, and the state of the thread pool.
/// </summary>
internal sealed class RunReport
{
    private readonly List<string> _runs = [];

    public DotnetBuildCompiler.Finished Run(string executable, IReadOnlyList<string> arguments, string directory, TimeSpan limit) =>
        Add(() => DotnetBuildCompiler.Run(executable, arguments, directory, limit), string.Join(' ', arguments));

    public DotnetBuildCompiler.Finished Add(Func<DotnetBuildCompiler.Finished> run, string what)
    {
        var clock = Stopwatch.StartNew();
        var finished = run();
        ThreadPool.GetMinThreads(out var min, out _);
        ThreadPool.GetMaxThreads(out var max, out _);
        _runs.Add(string.Create(CultureInfo.InvariantCulture, $"""
            {what}
            exit code {finished.ExitCode} after {clock.Elapsed.TotalSeconds:0.000} s; timed out: {finished.TimedOut}; output incomplete: {finished.OutputIncomplete}
            thread pool: {ThreadPool.ThreadCount} threads ({min} to {max}), {ThreadPool.PendingWorkItemCount} queued, {Environment.ProcessorCount} processors
            --- stdout
            {finished.StandardOutput}
            --- stderr
            {finished.StandardError}
            ---
            """));
        return finished;
    }

    public override string ToString() => string.Join("\n", _runs);
}
