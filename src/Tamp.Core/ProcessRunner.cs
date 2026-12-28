using System.Diagnostics;
using Tamp.Diagnostics;

namespace Tamp;

/// <summary>
/// Dispatches or prints a <see cref="CommandPlan"/>. Owns the boundary
/// between Tamp's typed plan model and the operating system's process API.
/// </summary>
/// <remarks>
/// For v0 this is a sequential, fire-and-wait runner with stdout/stderr
/// passed through to the parent process. Streaming-output redaction
/// (TAM-27) and concurrent execution policies (resource scheduler, retry,
/// parallelism) are explicitly out of scope here and arrive in later
/// subtasks. Secrets in the plan's argument list are not yet substituted —
/// callers should construct plans with literal values and accept that
/// for v0 those values appear in the OS process table while the child
/// runs (an OS-level concern noted in ADR 0009 / the Secret type docs).
/// </remarks>
public static class ProcessRunner
{
    /// <summary>
    /// Spawn <paramref name="plan"/> and capture every stdout / stderr line
    /// in order, with the source stream tagged. Returns the exit code plus
    /// the captured lines for the caller to inspect.
    /// </summary>
    /// <remarks>
    /// Use this when a wrapper needs to read what the tool printed —
    /// e.g., parse <c>dotnet --version</c> output, read a progress JSON
    /// stream, or detect a specific error pattern. For build-pipeline
    /// dispatch where the output should just stream through, use
    /// <see cref="Execute"/>.
    /// </remarks>
    /// <exception cref="CapabilityDeniedException">The build enforces capabilities and denies this command; it was not started.</exception>
    public static CaptureResult Capture(CommandPlan plan, TextWriter? alsoStdout = null, TextWriter? alsoStderr = null)
    {
        if (plan is null) throw new ArgumentNullException(nameof(plan));

        var lines = new List<OutputLine>();

        var psi = new ProcessStartInfo
        {
            FileName = plan.Executable,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = plan.StandardInput is not null,
        };
        if (plan.WorkingDirectory is not null)
            psi.WorkingDirectory = plan.WorkingDirectory;
        foreach (var arg in plan.Arguments)
            psi.ArgumentList.Add(arg);
        foreach (var (k, v) in plan.Environment)
            psi.Environment[k] = v;

        using var process = new Process { StartInfo = psi };
        var output = new ChildOutput(process,
            line =>
            {
                lines.Add(new OutputLine(OutputType.Stdout, line));
                alsoStdout?.WriteLine(line);
            },
            line =>
            {
                lines.Add(new OutputLine(OutputType.Stderr, line));
                alsoStderr?.WriteLine(line);
            });
        var cancellation = BuildInterrupt.CurrentToken;
        cancellation.ThrowIfCancellationRequested();
        BuildEvents.ThrowIfDenied(plan);
        process.Start();
        RunToExit(process, plan, output, cancellation);
        ThrowIfStoppedByCancellation(plan, cancellation, process.ExitCode);
        ThrowIfNotDone(plan, process.ExitCode);
        return new CaptureResult(process.ExitCode, lines);
    }

    /// <summary>Spawn the process described by <paramref name="plan"/> and wait for exit.</summary>
    /// <param name="plan">The plan to execute.</param>
    /// <param name="stdout">Stdout sink; defaults to <see cref="Console.Out"/>, with the secrets of the build redacted.</param>
    /// <param name="stderr">Stderr sink; defaults to <see cref="Console.Error"/>, with the secrets of the build redacted.</param>
    /// <param name="sourceTargetName">
    /// Optional name of the Tamp target dispatching this plan. Surfaced as the
    /// <c>tamp.cmd.source_target</c> tag on the diagnostics span so consumers
    /// can correlate command spans with parent target spans without relying
    /// solely on the activity context chain.
    /// </param>
    /// <exception cref="CapabilityDeniedException">The build enforces capabilities and denies this command; it was not started.</exception>
    public static int Execute(CommandPlan plan, TextWriter? stdout = null, TextWriter? stderr = null, string? sourceTargetName = null)
    {
        if (plan is null) throw new ArgumentNullException(nameof(plan));
        // #245: before the span below, so a command that never ran leaves none.
        BuildEvents.ThrowIfDenied(plan);

        var stdoutSink = stdout ?? Console.Out;
        var stderrSink = stderr ?? Console.Error;
        // A sink of the caller's gets the output as it is. Resolved here: the lines arrive on other threads.
        var secrets = RedactionTable.Ambient;
        secrets?.RegisterAll(plan);
        string Redact(string line) => secrets?.Redact(line) ?? line;

        var psi = new ProcessStartInfo
        {
            FileName = plan.Executable,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = plan.StandardInput is not null,
        };
        if (plan.WorkingDirectory is not null)
            psi.WorkingDirectory = plan.WorkingDirectory;
        foreach (var arg in plan.Arguments)
            psi.ArgumentList.Add(arg);
        foreach (var (k, v) in plan.Environment)
            psi.Environment[k] = v;

        // ── Diagnostics: per-command span (ADR 0018), and the metrics below.
        var shownExecutable = Redact(plan.Executable);
        using var span = TampDiagnostics.CommandsSource.StartActivity($"command:{shownExecutable}", ActivityKind.Client);
        if (span is not null)
        {
            span.SetTag(TampDiagnostics.Tags.CmdExecutable, shownExecutable);
            span.SetTag(TampDiagnostics.Tags.CmdArgsCount, plan.Arguments.Count);
            if (plan.WorkingDirectory is not null) span.SetTag(TampDiagnostics.Tags.CmdWorkingDirectory, Redact(plan.WorkingDirectory));
            span.SetTag(TampDiagnostics.Tags.CmdHadStdin, plan.StandardInput is not null);
            span.SetTag(TampDiagnostics.Tags.CmdHadSecrets, plan.Secrets.Count > 0);
            if (sourceTargetName is not null) span.SetTag(TampDiagnostics.Tags.CmdSourceTarget, sourceTargetName);
        }
        var cmdStartTicks = Stopwatch.GetTimestamp();
        long stdoutBytes = 0, stderrBytes = 0;

        using var process = new Process { StartInfo = psi };

        // stdout + stderr are read on separate threads (BeginOutputReadLine /
        // BeginErrorReadLine) and typically write to the SAME sink (the executor
        // passes one CapturingTextWriter as both). Those writers are single-threaded
        // by contract, and one of them is the secret-redaction writer — so serialize
        // the two handlers (ChildOutput does). Per-line, so a secret can't be split across
        // interleaved concurrent writes (TAM/#31).
        var output = new ChildOutput(process,
            line =>
            {
                System.Threading.Interlocked.Add(ref stdoutBytes, System.Text.Encoding.UTF8.GetByteCount(line) + System.Environment.NewLine.Length);
                stdoutSink.WriteLine(stdout is null ? Redact(line) : line);
            },
            line =>
            {
                System.Threading.Interlocked.Add(ref stderrBytes, System.Text.Encoding.UTF8.GetByteCount(line) + System.Environment.NewLine.Length);
                stderrSink.WriteLine(stderr is null ? Redact(line) : line);
            });
        // #66: announce on the canonical event stream (tool.invoked + secret.access.requested,
        // sharing one command span parented to the current target). No-op when no build scope is
        // active (standalone use) or when the executor's own declarative loop is the caller (it
        // emits these itself and suppresses this). Makes imperative & failure-handler dispatch
        // visible on --events, not only on the ADR-0018 span above.
        // #125: a cancelled build starts nothing new.
        var cancellation = BuildInterrupt.CurrentToken;
        cancellation.ThrowIfCancellationRequested();
        var cmdEventSpanId = BuildEvents.Announce(plan);

        process.Start();
        RunToExit(process, plan, output, cancellation);

        // After-exit child-process tags. Reading these requires the Process object
        // to still hold the handle — safe here because we haven't disposed yet.
        long peakWs = 0, privateMem = 0, virtualMem = 0;
        double cpuUserMs = 0, cpuSysMs = 0, cpuTotalMs = 0;
        int threadCount = 0, handleCount = 0;
        try
        {
            peakWs = process.PeakWorkingSet64;
            privateMem = process.PrivateMemorySize64;
            virtualMem = process.VirtualMemorySize64;
            cpuUserMs = process.UserProcessorTime.TotalMilliseconds;
            cpuSysMs = process.PrivilegedProcessorTime.TotalMilliseconds;
            cpuTotalMs = process.TotalProcessorTime.TotalMilliseconds;
            threadCount = process.Threads.Count;
        }
        catch { /* some platforms restrict these; ignore */ }
        try { handleCount = process.HandleCount; } catch { /* Windows-only */ }

        var endTicks = Stopwatch.GetTimestamp();
        var durationNs = (long)((endTicks - cmdStartTicks) * 1_000_000_000.0 / Stopwatch.Frequency);
        var durationMs = durationNs / 1_000_000.0;
        var outcome = plan.IsSuccess(process.ExitCode) ? TampDiagnostics.Tags.OutcomeSuccess : TampDiagnostics.Tags.OutcomeFailure;

        // #66: pair of the tool.invoked above — records the exit on the same command span.
        BuildEvents.ToolExitedCore(cmdEventSpanId, plan.Executable, process.ExitCode, durationMs, plan.IsSuccess(process.ExitCode));

        if (span is not null)
        {
            span.SetTag(TampDiagnostics.Tags.CmdExitCode, process.ExitCode);
            span.SetTag(TampDiagnostics.Tags.CmdDurationNs, durationNs);
            span.SetTag(TampDiagnostics.Tags.CmdChildPeakWorkingSetBytes, peakWs);
            span.SetTag(TampDiagnostics.Tags.CmdChildPrivateMemoryBytes, privateMem);
            span.SetTag(TampDiagnostics.Tags.CmdChildVirtualMemoryBytes, virtualMem);
            span.SetTag(TampDiagnostics.Tags.CmdChildCpuTimeUserMs, cpuUserMs);
            span.SetTag(TampDiagnostics.Tags.CmdChildCpuTimeSystemMs, cpuSysMs);
            span.SetTag(TampDiagnostics.Tags.CmdChildCpuTimeTotalMs, cpuTotalMs);
            span.SetTag(TampDiagnostics.Tags.CmdChildThreadCount, threadCount);
            span.SetTag(TampDiagnostics.Tags.CmdChildHandleCount, handleCount);
            span.SetTag(TampDiagnostics.Tags.CmdStdoutBytes, stdoutBytes);
            span.SetTag(TampDiagnostics.Tags.CmdStderrBytes, stderrBytes);
            span.SetTag(TampDiagnostics.Tags.OutcomeKey, outcome);
            span.SetStatus(outcome == TampDiagnostics.Tags.OutcomeSuccess ? ActivityStatusCode.Ok : ActivityStatusCode.Error,
                outcome == TampDiagnostics.Tags.OutcomeSuccess ? null : $"exit {process.ExitCode}");
        }
        TampDiagnostics.CommandsExecuted.Add(1,
            new KeyValuePair<string, object?>(TampDiagnostics.Tags.CmdExecutable, shownExecutable),
            new KeyValuePair<string, object?>(TampDiagnostics.Tags.OutcomeKey, outcome));
        TampDiagnostics.CommandDurationMs.Record(durationMs,
            new KeyValuePair<string, object?>(TampDiagnostics.Tags.CmdExecutable, shownExecutable),
            new KeyValuePair<string, object?>(TampDiagnostics.Tags.OutcomeKey, outcome));
        TampDiagnostics.CommandPeakMemoryBytes.Record(peakWs,
            new KeyValuePair<string, object?>(TampDiagnostics.Tags.CmdExecutable, shownExecutable),
            new KeyValuePair<string, object?>(TampDiagnostics.Tags.OutcomeKey, outcome));

        ThrowIfStoppedByCancellation(plan, cancellation, process.ExitCode);
        ThrowIfNotDone(plan, process.ExitCode);
        return process.ExitCode;
    }

    // What BuildInterrupt.Trace is told (#316).
    internal const string ToolStarted = "tool started";
    internal const string ToolExited = "tool exited";
    internal const string OutputEnded = "output ended";
    internal const string OutputEndedAfterKill = "output ended after the kill";
    internal const string OutputAbandoned = "output given up on";

    // Wait for the process, then for the end of its output. #125: on cancellation kill the whole tree (a tool's own
    // children included); a forced exit kills whatever is still tracked.
    private static void RunToExit(Process process, CommandPlan plan, ChildOutput output, CancellationToken cancellation)
    {
        var interrupt = BuildInterrupt.Active;
        using var tracking = interrupt?.TrackChild(process);
        using var killOnCancel = cancellation.Register(() => interrupt?.Kill(process));
        interrupt?.Trace?.Invoke(ToolStarted, process);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        WriteStandardInput(process, plan);

        // With a timeout, WaitForExit waits for the process only, not for its output. int.MaxValue ms is 24 days.
        while (!process.WaitForExit(int.MaxValue)) { }
        interrupt?.Trace?.Invoke(ToolExited, process);

        // Not cancelled: wait for all of the output, however long another holder keeps it open.
        if (output.WaitForEnd(Timeout.InfiniteTimeSpan, cancellation))
        {
            interrupt?.Trace?.Invoke(OutputEnded, process);
            return;
        }

        // #295: cancelled. Let a kill in progress finish, and kill once more now that the process is gone: it may
        // have been starting a child just as it died. Then don't wait on a process the kill can't reach.
        killOnCancel.Dispose();
        interrupt?.Kill(process);
        if (output.WaitForEnd(ChildOutput.AfterKill, CancellationToken.None)) // already cancelled
        {
            interrupt?.Trace?.Invoke(OutputEndedAfterKill, process);
            return;
        }
        output.Abandon();
        interrupt?.Trace?.Invoke(OutputAbandoned, process);
        interrupt?.Note($"{plan.Executable} (pid {process.Id}) was stopped, but its output is still open {ChildOutput.AfterKill.TotalSeconds:0.#}s later. A process it started may still be running.");
    }

    private static void WriteStandardInput(Process process, CommandPlan plan)
    {
        if (plan.StandardInput is null) return;
        process.StandardInput.Write(plan.StandardInput);
        process.StandardInput.Close();
    }

    // #125: the process ended because the build was cancelled (and was killed), so its exit code means nothing;
    // report the cancellation instead of a failure.
    private static void ThrowIfStoppedByCancellation(CommandPlan plan, CancellationToken cancellation, int exitCode)
    {
        if (cancellation.IsCancellationRequested)
            throw new ProcessCancelledException(plan.Executable, exitCode, cancellation);
    }

    private static void ThrowIfNotDone(CommandPlan plan, int exitCode)
    {
        if (plan.IsSuccess(exitCode) && plan.ProblemAfterSuccess?.Invoke() is { } problem)
            throw new NotDoneException(exitCode, problem);
    }

    /// <summary>The command ended with a success code, but <see cref="CommandPlan.ProblemAfterSuccess"/> found that it did not do its job.</summary>
    internal sealed class NotDoneException(int exitCode, string problem) : InvalidOperationException(problem)
    {
        public int ExitCode { get; } = exitCode;
    }

    /// <summary>
    /// Exit-code-safe sibling of <see cref="Execute"/>: dispatch <paramref name="plan"/> and
    /// <b>throw <see cref="ProcessExecutionException"/> on a non-zero exit</b> (any code outside
    /// <see cref="CommandPlan.SuccessExitCodes"/>) instead of returning
    /// the code for the caller to (easily forget to) check.
    /// </summary>
    /// <remarks>
    /// Use this from an imperative <c>Executes(() =&gt; { ... })</c> body when you dispatch a plan
    /// yourself — the throw becomes a target failure under the normal failure model. The declarative
    /// <c>Executes(() =&gt; plan)</c> form already fails the target on a non-zero exit, so prefer it
    /// when the body is just "run this plan"; reach for <see cref="Run"/> when the body interleaves a
    /// dispatch with other work. Emits the same canonical <c>tool.invoked</c>/<c>tool.exited</c>
    /// events as <see cref="Execute"/> (#66).
    /// </remarks>
    public static int Run(CommandPlan plan, TextWriter? stdout = null, TextWriter? stderr = null, string? sourceTargetName = null)
    {
        var exit = Execute(plan, stdout, stderr, sourceTargetName);
        if (!plan.IsSuccess(exit))
            throw new ProcessExecutionException(exit, $"{plan.Executable} exited with code {exit}.");
        return exit;
    }

    /// <summary>
    /// Print the plan in dry-run format. This is the format ADR 0004
    /// (deferred) will eventually canonicalize; for now the shape is
    /// readable, secrets-redacted, and unambiguous.
    /// </summary>
    public static void Print(CommandPlan plan, string targetName, string? sourceModule, TextWriter writer)
    {
        if (plan is null) throw new ArgumentNullException(nameof(plan));
        if (writer is null) throw new ArgumentNullException(nameof(writer));

        // One table for all: see Combine.
        var secrets = RedactionTable.Combine(RedactionTable.Ambient, (writer as RedactingTextWriter)?.Table);
        secrets.RegisterAll(plan);

        var moduleSuffix = string.IsNullOrEmpty(sourceModule) ? string.Empty : $" ({sourceModule})";
        Line($"{targetName}{moduleSuffix}");

        var args = plan.Arguments.Count == 0 ? string.Empty : " " + string.Join(' ', plan.Arguments.Select(QuoteIfNeeded));
        Line($"  $ {plan.Executable}{args}");

        if (plan.WorkingDirectory is not null)
            Line($"  cwd: {plan.WorkingDirectory}");

        if (plan.Environment.Count > 0)
        {
            var pairs = string.Join(", ", plan.Environment.Select(kv => $"{kv.Key}={kv.Value}"));
            Line($"  env: {pairs}");
        }

        if (plan.Secrets.Count > 0)
        {
            var names = string.Join(", ", plan.Secrets.Select(s => s.Name));
            writer.WriteLine($"  secrets: {names} (values redacted)");
        }

        if (plan.StandardInput is not null)
        {
            // Don't print the literal stdin content even after redaction —
            // the table may not yet have a registration for everything fed
            // through stdin (callers are not required to declare every byte
            // as a Secret). Indicate presence and length only.
            writer.WriteLine($"  stdin: <{plan.StandardInput.Length} bytes redacted>");
        }

        writer.WriteLine();

        // Not through a RedactingTextWriter: that would split the text, and the writer behind it could not find a secret
        // of several lines any more.
        void Line(string text) => writer.WriteLine(secrets.Redact(text));
    }

    private static string QuoteIfNeeded(string arg)
    {
        if (string.IsNullOrEmpty(arg)) return "\"\"";
        if (arg.Contains(' ') || arg.Contains('\t') || arg.Contains('"'))
            return "\"" + arg.Replace("\"", "\\\"") + "\"";
        return arg;
    }
}

/// <summary>
/// #125: a process <see cref="ProcessRunner"/> was running was stopped because the build was cancelled (Ctrl+C,
/// SIGTERM, SIGHUP). Its process tree was killed, so <see cref="ExitCode"/> reflects the kill, not the tool.
/// </summary>
public sealed class ProcessCancelledException : OperationCanceledException
{
    /// <summary>Create the exception for <paramref name="executable"/>.</summary>
    public ProcessCancelledException(string executable, int exitCode, CancellationToken token)
        : base($"{executable} was stopped because the build was cancelled.", token)
    {
        Executable = executable;
        ExitCode = exitCode;
    }

    /// <summary>The executable that was stopped.</summary>
    public string Executable { get; }

    /// <summary>Its exit code after the kill.</summary>
    public int ExitCode { get; }
}
