using System.Diagnostics;
using System.Globalization;
using Xunit;

namespace Tamp.Tests;

/// <summary>
/// What a test prints when something it waited for did not happen before the hang guard (#341): which process it waited
/// for, whether that one was busy, stuck or not being run, and what else kept the machine busy. Make one just before the
/// process is started, and ask for the report before anything is killed.
/// </summary>
internal sealed class HangWatch
{
    /// <summary>How long to wait for something real. No test is about this time: it only ends one that has failed.</summary>
    public static readonly TimeSpan Guard = TimeSpan.FromSeconds(180);

    // The report must not be the next thing that hangs.
    private static readonly TimeSpan ReportLimit = TimeSpan.FromSeconds(60);

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly DateTime _started = DateTime.Now;
    private readonly (ulong, ulong)? _cpu = MachineLoad.CpuTimes();

    public TimeSpan Elapsed => _clock.Elapsed;

    /// <summary>
    /// Runs something that waits for a process by itself, and so gives no chance to look before the process is killed. If it
    /// is still running after <paramref name="after"/> (<see cref="Guard"/>), the report is taken then, of everything this
    /// test process has started; null if it was done sooner. <paramref name="looked"/> is called once it is taken.
    /// </summary>
    public static (T Result, string? Report) During<T>(Func<T> run, TimeSpan? after = null, Action? looked = null)
    {
        var watch = new HangWatch();
        string? report = null;
        using var done = new ManualResetEventSlim();
        var looker = new Thread(() =>
        {
            if (done.Wait(after ?? Guard)) return;
            report = watch.Report(Environment.ProcessId);
            looked?.Invoke();
        }) { IsBackground = true, Name = "hang watch" };
        looker.Start();
        T result;
        try { result = run(); }
        finally
        {
            done.Set();
            looker.Join();
        }
        return (result, report);
    }

    /// <summary>
    /// Waits for a task up to the hang guard, and then fails with the report. The wait has a thread of its own: a timer of
    /// the thread pool comes late just when the pool is what is stuck.
    /// </summary>
    public static async Task Within(Task task, TimeSpan? guard = null)
    {
        var watch = new HangWatch();
        var hung = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var ended = new ManualResetEventSlim();
        var looker = new Thread(() =>
        {
            if (!ended.Wait(guard ?? Guard)) hung.SetResult(watch.Report(Environment.ProcessId));
        }) { IsBackground = true, Name = "hang watch" };
        looker.Start();
        await Task.WhenAny(task, hung.Task);
        ended.Set();
        looker.Join();
        if (!task.IsCompleted) Assert.Fail($"It did not end.{Environment.NewLine}{await hung.Task}");
        await task;
    }

    /// <inheritdoc cref="Within(Task, TimeSpan?)"/>
    public static async Task<T> Within<T>(Task<T> task, TimeSpan? guard = null)
    {
        await Within((Task)task, guard);
        return await task;
    }

    /// <summary>The machine, and the processes under <paramref name="pid"/>. Takes a second, to see which of them are at work.</summary>
    public string Report(int pid)
    {
        var elapsed = Elapsed;
        var text = "it took too long";
        // Not on the thread pool, which may be what is stuck.
        var writer = new Thread(() =>
        {
            try { text = Describe(pid); }
            catch (Exception ex) { text = ex.ToString(); } // the test has failed already, and says why
        }) { IsBackground = true, Name = "hang report" };
        writer.Start();
        writer.Join(ReportLimit);
        return string.Create(CultureInfo.InvariantCulture, $"--- waited {elapsed.TotalSeconds:0.0} s, since {_started:HH:mm:ss}{Environment.NewLine}{text}{Environment.NewLine}---");
    }

    private string Describe(int pid)
    {
        var (cpu, before, clock) = (MachineLoad.CpuTimes(), ProcessSnapshot.Take(), Stopwatch.StartNew());
        Thread.Sleep(1000);
        var (cpuNow, now, interval) = (MachineLoad.CpuTimes(), ProcessSnapshot.Take(), clock.Elapsed);

        ThreadPool.GetMinThreads(out var min, out _);
        var lines = new List<string>
        {
            $"machine: {Environment.ProcessorCount} processors, {MachineLoad.Busy(_cpu, cpuNow)} busy since then and {MachineLoad.Busy(cpu, cpuNow)} in the last {Seconds(interval)} s; memory {MachineLoad.MemoryInUse()}",
            $"thread pool of the tests: {ThreadPool.ThreadCount} threads (at least {min}), {ThreadPool.PendingWorkItemCount} queued",
            $"processes under {pid}, with the processor time each has used, and used in the last {Seconds(interval)} s:",
        };

        var listed = new HashSet<int>();
        void Add(ProcessSnapshot.One process, int depth)
        {
            if (!listed.Add(process.Pid)) return;
            lines.Add($"{new string(' ', 2 + depth * 2)}{Line(process)}, {ProcessSnapshot.Threads(process.Pid)}: {ProcessSnapshot.CommandLine(process.Pid) ?? "command line unknown"}");
            foreach (var child in now.ChildrenOf(process.Pid)) Add(child, depth + 1);
        }
        string Line(ProcessSnapshot.One process) =>
            $"{process.Pid} {process.Name}, started {process.Started?.ToString("HH:mm:ss", CultureInfo.InvariantCulture) ?? "?"}, {Seconds(process.Used)} s (+{Seconds(UsedSince(process))})";
        TimeSpan? UsedSince(ProcessSnapshot.One process) => before.Find(process.Pid) is { } earlier && earlier.Started == process.Started ? process.Used - earlier.Used : process.Used;

        if (now.Find(pid) is { } root) Add(root, 0);
        else
        {
            lines.Add($"  {pid} has ended");
            foreach (var child in now.ChildrenOf(pid).Where(c => c.Started >= _started)) Add(child, 1);
        }

        // What an ended process of the tree left behind is under nobody (Windows), or under the first process.
        var leftBehind = now.All.Where(p => p.Started >= _started && !listed.Contains(p.Pid) && (p.Parent <= 1 || now.Find(p.Parent) is null)).ToList();
        if (leftBehind.Count > 0) lines.Add("started since then by a process that has ended, here or in another test:");
        foreach (var process in leftBehind.Take(20)) Add(process, 0);

        // Names only: these are not the test's own.
        lines.Add("busiest others:");
        lines.AddRange(now.All.Where(p => p.Pid != 0 && !listed.Contains(p.Pid) && UsedSince(p) > TimeSpan.Zero)
            .OrderByDescending(UsedSince).Take(10).Select(p => $"  {Line(p)}"));

        // On a busy machine, much less than all means many short processes, or one that does not say (a virus scanner).
        var used = TimeSpan.FromTicks(now.All.Where(p => p.Pid != 0).Sum(p => UsedSince(p)?.Ticks ?? 0));
        var silent = now.All.Where(p => p.Pid != 0 && p.Used is null).Select(p => p.Name).Distinct().Order(StringComparer.Ordinal).Take(20).ToList();
        lines.Add($"all processes still there: +{Seconds(used)} s of the {Seconds(interval * Environment.ProcessorCount)} s there were; time unknown for: {(silent.Count > 0 ? string.Join(", ", silent) : "none")}");
        return string.Join(Environment.NewLine, lines);
    }

    private static string Seconds(TimeSpan? time) => time?.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) ?? "?";
}
