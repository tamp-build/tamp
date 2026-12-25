using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Tamp;

/// <summary>
/// The build's interrupt state (#125): the cancellation token targets and helpers observe, the signal that
/// cancelled it, and the shutdown grace period. One per <see cref="Executor"/> run; reached through
/// <see cref="TampBuild.BuildCancellation"/>.
/// </summary>
/// <remarks>
/// <para>
/// The first SIGINT (Ctrl+C), SIGTERM or SIGHUP cancels the build token and starts the grace period. The running
/// target is reported <c>cancelled</c>, the remaining targets <c>not_run</c>, and <c>AssuredAfterFailure</c>
/// cleanup targets still run, with a token of their own that cancels when the grace period ends. A second signal,
/// or the grace period running out, forces the exit: every child process tree <see cref="ProcessRunner"/> started
/// is killed and the process exits with <c>128 + signal</c> (130, 143, 129) on every OS.
/// </para>
/// <para>
/// Signals are only handled while a run that asked for it is executing (<c>tamp</c> does; an
/// <see cref="Executor"/> constructed in a test doesn't, unless told to).
/// </para>
/// </remarks>
internal sealed class BuildInterrupt : IDisposable
{
    /// <summary>The default shutdown grace period.</summary>
    internal static readonly TimeSpan DefaultGracePeriod = TimeSpan.FromSeconds(10);

    // How long past the grace deadline a forced exit waits, so a cleanup target that honours its token can unwind.
    private static readonly TimeSpan ForceSlack = TimeSpan.FromSeconds(2);

    private static readonly AsyncLocal<BuildInterrupt?> Current = new();

    private readonly CancellationTokenSource _build = new();
    private readonly ChildProcesses _children = new();
    private readonly ConcurrentDictionary<ManagedProcess, byte> _managed = new();
    private readonly AsyncLocal<CancellationTokenSource?> _cleanup = new();
    private readonly List<PosixSignalRegistration> _registrations = new();
    private readonly TextWriter _log;
    private readonly Action<int> _exit;
    private readonly Action<string, int>? _onForcedExit;
    private readonly object _gate = new();
    private readonly TimeProvider _time;
    private ITimer? _forceTimer;
    private DateTimeOffset _deadline;
    private bool _interruptRequested;
    private int _forced;

    /// <param name="gracePeriod">How long cleanup targets get after the first interrupt.</param>
    /// <param name="log">Where the interrupt's own messages go.</param>
    /// <param name="handleSignals">Register SIGINT / SIGTERM / SIGHUP handlers for this run.</param>
    /// <param name="onForcedExit">Records the forced exit (reason, exit code) before the process ends.</param>
    /// <param name="exit">Ends the process on a forced exit; <see cref="Environment.Exit"/> unless a test replaces it.</param>
    /// <param name="time">
    /// The clock the grace period runs on: the deadline, the cleanup token's timeout and the forced-exit timer all
    /// read it. <see cref="TimeProvider.System"/> outside tests; a test passes a virtual one so it can assert the
    /// deadlines themselves instead of timing a runner (#153).
    /// </param>
    internal BuildInterrupt(TimeSpan gracePeriod, TextWriter log, bool handleSignals, Action<string, int>? onForcedExit = null, Action<int>? exit = null, TimeProvider? time = null)
    {
        if (gracePeriod < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(gracePeriod), gracePeriod, "The grace period can't be negative.");
        GracePeriod = gracePeriod;
        _time = time ?? TimeProvider.System;
        _log = log;
        _onForcedExit = onForcedExit;
        _exit = exit ?? Environment.Exit;
        if (handleSignals) RegisterSignals();
    }

    /// <summary>The interrupt for the current run's flow, or null outside a run.</summary>
    internal static BuildInterrupt? Active => Current.Value;

    /// <summary>The token to observe right now: the cleanup token inside a cleanup target, else the build token.</summary>
    internal static CancellationToken CurrentToken => Current.Value?.Token ?? CancellationToken.None;

    /// <summary>The shutdown grace period.</summary>
    internal TimeSpan GracePeriod { get; }

    /// <summary>How long past the grace deadline a forced exit waits.</summary>
    internal static TimeSpan ForcedExitSlack => ForceSlack;

    /// <summary>True once a signal (or <see cref="RequestInterrupt"/>) has cancelled the build.</summary>
    internal bool IsInterrupted => _build.IsCancellationRequested;

    /// <summary>True once a forced exit has begun.</summary>
    internal bool HasForcedExit => Volatile.Read(ref _forced) == 1;

    /// <summary>The signal's name, e.g. <c>SIGINT</c>, once interrupted.</summary>
    internal string? Signal { get; private set; }

    /// <summary><c>128 + signal number</c>, once interrupted.</summary>
    internal int ExitCode { get; private set; }

    /// <summary>The reason recorded on the stream, e.g. <c>signal: SIGINT</c>.</summary>
    internal string Reason => $"signal: {Signal}";

    /// <summary>The build token, or the cleanup token while <see cref="EnterCleanup"/> is in effect.</summary>
    internal CancellationToken Token => _cleanup.Value?.Token ?? _build.Token;

    /// <summary>Register a <see cref="ManagedProcess"/> of this run, so the executor can stop it if target code doesn't.</summary>
    internal IDisposable RegisterManaged(ManagedProcess process)
    {
        _managed.TryAdd(process, 0);
        return new Restore(() => _managed.TryRemove(process, out _));
    }

    /// <summary>
    /// Stop every managed process still running (the end-of-run backstop: a service started in one target may serve
    /// later ones, but none outlives the build). Returns how many were stopped.
    /// </summary>
    internal int StopManagedProcesses(string reason)
    {
        var running = _managed.Keys.ToList();
        foreach (var p in running) p.Stop(reason);
        return running.Count;
    }

    /// <summary>Track a child process of this run, so a forced exit kills its tree. Dispose when it has exited.</summary>
    internal IDisposable TrackChild(Process process) => _children.Track(process);

    /// <summary>Kill a child's process tree, and say so in the log if that failed: the child may still be running.</summary>
    internal void Kill(Process process)
    {
        Trace?.Invoke(KillStarted, process);
        var failure = ChildProcesses.KillTree(process);
        Trace?.Invoke(failure is null ? KillReturned : KillFailed, process);
        if (failure is not null) Note(failure);
    }

    /// <summary>
    /// Test seam (#316): told when a child of the run has started, when it is killed, when it has exited, and when its
    /// output has ended or was given up on, on the thread that does it or waits for it. Null outside tests.
    /// </summary>
    internal Action<string, Process>? Trace { get; set; }

    internal const string KillStarted = "kill started";
    internal const string KillReturned = "kill returned";
    internal const string KillFailed = "kill failed";

    /// <summary>Write one line to the interrupt's log.</summary>
    internal void Note(string message) => WriteLine($"tamp: {message}");

    /// <summary>Make this the interrupt for the current flow; dispose to restore the previous one.</summary>
    internal IDisposable Activate()
    {
        var previous = Current.Value;
        Current.Value = this;
        return new Restore(() => Current.Value = previous);
    }

    /// <summary>
    /// Run the code that follows (a cleanup target after an interrupt) with a fresh token that cancels when the
    /// grace period ends, instead of the already-cancelled build token.
    /// </summary>
    internal IDisposable EnterCleanup()
    {
        var remaining = _deadline - _time.GetUtcNow();
        var cts = remaining > TimeSpan.Zero ? new CancellationTokenSource(remaining, _time) : new CancellationTokenSource();
        if (remaining <= TimeSpan.Zero) cts.Cancel();
        var previous = _cleanup.Value;
        _cleanup.Value = cts;
        return new Restore(() => { _cleanup.Value = previous; cts.Dispose(); });
    }

    /// <summary>
    /// Interrupt the build as if <paramref name="signal"/> had arrived. The first call cancels the build token and
    /// starts the grace period; a second forces the exit. Called by the signal handlers, and by tests.
    /// </summary>
    internal void RequestInterrupt(string signal, int signalNumber)
    {
        bool first;
        lock (_gate)
        {
            // Not the token: it is cancelled further down, outside the lock, and a second signal that arrives before
            // that would count as the first as well (#316).
            first = !_interruptRequested;
            if (first)
            {
                _interruptRequested = true;
                Signal = signal;
                ExitCode = 128 + signalNumber;
                _deadline = _time.GetUtcNow() + GracePeriod;
            }
        }

        if (!first)
        {
            ForceExit($"second interrupt ({signal})");
            return;
        }

        WriteLine($"tamp: {signal} received; stopping (cleanup targets get {GracePeriod.TotalSeconds:0.#}s). Press Ctrl+C again to force.");
        _forceTimer = _time.CreateTimer(_ => ForceExit($"the {GracePeriod.TotalSeconds:0.#}s shutdown grace period ran out"), null, GracePeriod + ForceSlack, Timeout.InfiniteTimeSpan);
        // Token callbacks (ProcessRunner's tree kills) run synchronously here; they're quick.
        try { _build.Cancel(); }
        catch (ObjectDisposedException) { }
        catch (AggregateException ex) { WriteLine($"tamp: a cancellation callback failed: {ex.InnerException?.Message}"); }
    }

    private void ForceExit(string why)
    {
        if (Interlocked.Exchange(ref _forced, 1) == 1) return;
        WriteLine($"tamp: forcing exit: {why}.");
        foreach (var failure in _children.KillAll()) Note(failure);
        try { _onForcedExit?.Invoke(Reason, ExitCode); }
        catch (Exception ex) { WriteLine($"tamp: could not record the forced exit: {ex.Message}"); }
        try { _log.Flush(); } catch (ObjectDisposedException) { }
        _exit(ExitCode);
    }

    private void RegisterSignals()
    {
        foreach (var (signal, name, number) in new[]
                 {
                     (PosixSignal.SIGINT, "SIGINT", 2),
                     (PosixSignal.SIGTERM, "SIGTERM", 15),
                     (PosixSignal.SIGHUP, "SIGHUP", 1),
                 })
        {
            try
            {
                _registrations.Add(PosixSignalRegistration.Create(signal, context =>
                {
                    // Take over from the default action (terminate): the build stops in an orderly way, and a
                    // second signal or the grace period forces it.
                    context.Cancel = true;
                    RequestInterrupt(name, number);
                }));
            }
            catch (PlatformNotSupportedException) { }
        }
    }

    private void WriteLine(string line)
    {
        try { lock (_log) _log.WriteLine(line); }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        foreach (var r in _registrations) r.Dispose();
        _registrations.Clear();
        _forceTimer?.Dispose();
        _build.Dispose();
    }

    private sealed class Restore : IDisposable
    {
        private Action? _restore;
        public Restore(Action restore) => _restore = restore;
        public void Dispose() => Interlocked.Exchange(ref _restore, null)?.Invoke();
    }
}

/// <summary>
/// Child processes <see cref="ProcessRunner"/> has running in one build, so a forced exit can kill their trees rather
/// than leave them behind (#125). Per run, so one build's forced exit never touches another's children.
/// </summary>
internal sealed class ChildProcesses
{
    private readonly ConcurrentDictionary<Process, byte> _all = new();

    internal IDisposable Track(Process process)
    {
        _all.TryAdd(process, 0);
        return new Untrack(_all, process);
    }

    /// <summary>Kill every tracked tree. One that fails doesn't stop the rest; returns what failed.</summary>
    internal IReadOnlyList<string> KillAll(Action<Process>? kill = null) =>
        _all.Keys.Select(p => KillTree(p, kill)).OfType<string>().ToList();

    /// <summary>
    /// Kill <paramref name="process"/> and its descendants. Null if that worked or there was nothing left to kill,
    /// else what went wrong. Never throws for a kill that failed: the callers are shutting down and must go on.
    /// </summary>
    /// <remarks>
    /// Also worth calling when the process itself has exited (#295). On Windows its children can still be found by
    /// their parent's id, which can't be reused while we hold the handle. On Unix they have a new parent by then, and
    /// the runtime does nothing. A process whose parent, other than <paramref name="process"/>, has exited is out of
    /// reach on either.
    /// </remarks>
    /// <param name="process">The root of the tree.</param>
    /// <param name="kill">Test seam: replaces <see cref="Process.Kill(bool)"/>.</param>
    internal static string? KillTree(Process process, Action<Process>? kill = null)
    {
        try
        {
            if (kill is not null) kill(process);
            else process.Kill(entireProcessTree: true);
            return null;
        }
        catch (InvalidOperationException) { return null; } // no longer associated with a process
        // AggregateException: some of the descendants could not be killed.
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or NotSupportedException or AggregateException)
        {
            return $"could not stop all of the process tree of pid {PidOf(process)}: {ex.Message}";
        }
    }

    private static string PidOf(Process process)
    {
        try { return process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture); }
        catch (InvalidOperationException) { return "unknown"; }
    }

    private sealed class Untrack : IDisposable
    {
        private readonly ConcurrentDictionary<Process, byte> _running;
        private readonly Process _process;
        public Untrack(ConcurrentDictionary<Process, byte> running, Process process) { _running = running; _process = process; }
        public void Dispose() => _running.TryRemove(_process, out _);
    }
}
