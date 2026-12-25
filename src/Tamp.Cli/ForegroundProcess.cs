using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Tamp.Cli;

/// <summary>
/// Runs a <c>dotnet</c> command that starts a program (<c>run</c>, <c>tool execute</c>) on this process's console, and
/// leaves it to that program what an interrupt means (#305). The build cancels, runs its cleanup targets and chooses
/// the exit code (<c>BuildInterrupt</c> in Tamp.Core); that only reaches the user if this process is still there when
/// the child ends.
/// </summary>
internal static class ForegroundProcess
{
    /// <param name="ExitCode">
    /// The child's exit code; <c>128 + signal</c> when the signal came before <c>dotnet</c> had started the program
    /// (<see cref="ChildSignals.ExitCode"/>).
    /// </param>
    /// <param name="Interrupted">A signal arrived while it ran, so its exit code says nothing about what it was doing.</param>
    internal readonly record struct Outcome(int ExitCode, bool Interrupted);

    // What an interrupted child leaves behind can hold its output open for long, and nobody waits for the rest of it.
    private static readonly TimeSpan AfterASignal = TimeSpan.FromSeconds(2);

    /// <summary>Start the child, wait until it has ended, and pass on the signals it did not get itself. Null when it could not be started.</summary>
    /// <param name="startInfo">What to start.</param>
    /// <param name="stdoutTo">Gets what the child printed on standard output, once it has ended; null leaves it on this process's own.</param>
    internal static Outcome? Run(ProcessStartInfo startInfo, TextWriter? stdoutTo = null)
    {
        startInfo.RedirectStandardOutput = stdoutTo is not null;
        var signals = new ChildSignals();
        try
        {
            using var child = Process.Start(startInfo);
            if (child is null) return null;
            signals.Attach(child);
            var output = stdoutTo is null ? null : new ProcessOutput(child.StandardOutput, TextReader.Null);
            child.WaitForExit();
            signals.Detach();
            output?.WaitForEnd(signals.Received ? AfterASignal : ProcessOutput.AfterTheEnd);
            // Nothing at all when there is nothing to say: some callers take any text on stderr for a failure (#238).
            if (output is not null && !string.IsNullOrWhiteSpace(output.Stdout)) stdoutTo!.Write(output.Stdout);
            return new Outcome(signals.ExitCode(child.ExitCode), signals.Received);
        }
        finally { signals.Dispose(); }
    }
}

/// <summary>
/// Keeps this process alive through SIGINT and SIGTERM (Ctrl+C and Ctrl+Break on Windows) while a child runs, and
/// relays the signal if the child did not get it.
/// </summary>
/// <remarks>
/// <para>
/// Whether the child got it matters: to a build the second signal means "force the exit now", without cleanup. A
/// terminal signals its whole foreground process group, so the child has it already; a supervisor may signal this
/// process alone. The handler is not told which. So a <em>witness</em> runs in the same process group: a <c>cat</c>
/// that reads a pipe nobody writes to and dies of the first signal it gets. Dead of this signal, the group had it;
/// still alive, only this process had it. If this process is killed, the pipe closes and the witness ends too.
/// </para>
/// <para>
/// On Windows nothing is relayed: a console event goes to every process on the console, or to a process group with
/// all its descendants.
/// </para>
/// </remarks>
internal sealed class ChildSignals : IDisposable
{
    // How long a signal sent to the whole group may take to show on the witness. Too short on a busy machine and the
    // child is signalled twice; the only cost of waiting is that a relayed signal arrives this much later.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(1);

    private readonly object _gate = new();
    private readonly List<PosixSignalRegistration> _registrations = [];
    private Process? _child;
    private Process? _witness;
    private PosixSignal _groupSignal;
    private long _groupSignalAt;
    private int _signal;            // the first one
    private bool? _programStarted;  // by the last signal; null if that could not be seen

    private readonly bool _once;

    /// <param name="once">
    /// Pass on one interrupt and no more. For <c>tamp mcp</c>: a client ends its server with the end of its input, SIGINT and
    /// SIGTERM in quick succession, in whatever order. That is one wish, and to a build a second signal is the end of its cleanup.
    /// </param>
    internal ChildSignals(bool once = false)
    {
        _once = once;
        _witness = StartWitness();
        _registrations.Add(PosixSignalRegistration.Create(PosixSignal.SIGINT, Handle));
        // On Windows SIGTERM is the system shutting down, and SIGQUIT is Ctrl+Break.
        _registrations.Add(PosixSignalRegistration.Create(OperatingSystem.IsWindows() ? PosixSignal.SIGQUIT : PosixSignal.SIGTERM, Handle));
    }

    /// <summary>The process that shows whether a signal went to the whole group (tests).</summary>
    internal int? WitnessId => _witness?.Id;

    /// <summary>A signal arrived while the child ran.</summary>
    internal bool Received => _signal != 0;

    /// <summary>From here on signals are the child's business; before this one still ends this process.</summary>
    internal void Attach(Process child)
    {
        lock (_gate) _child = child;
    }

    /// <summary>The child has ended. Waits for a handler that is still looking at it.</summary>
    internal void Detach()
    {
        lock (_gate) _child = null;
    }

    /// <summary>
    /// Interrupt the child for a reason other than a signal, or because of one that this process has been told of elsewhere:
    /// it gets a SIGTERM unless it has had a signal already.
    /// </summary>
    internal void Interrupt()
    {
        lock (_gate)
        {
            if (_child is not { } child || Received) return;
            // A signal to the whole group is the child's too, and the host may hear of it before Handle does.
            if (_witness is { } witness && witness.WaitForExit(TimeSpan.FromMilliseconds(200))
                && witness.ExitCode - 128 is 2 or 15) return;
            _ = ReadTable(child);
            _signal = Number(PosixSignal.SIGTERM);
            if (!child.HasExited) Send(PosixSignal.SIGTERM, [child.Id]);
        }
    }

    /// <summary>
    /// The exit code to report for a child that ended with <paramref name="childExitCode"/>: that one, except when the
    /// signal stopped <c>dotnet</c> before it had started the program. Then there is no build to speak for itself and it
    /// is <c>128 + signal</c>. <c>dotnet run</c> exits 0 when SIGTERM stops its compile, which must not pass for a build
    /// that succeeded, so a 0 is not believed either when it could not be seen how far <c>dotnet</c> had got.
    /// </summary>
    internal int ExitCode(int childExitCode) =>
        Received && (_programStarted == false || (_programStarted is null && childExitCode == 0 && !OperatingSystem.IsWindows()))
            ? 128 + _signal
            : childExitCode;

    private void Handle(PosixSignalContext context)
    {
        lock (_gate)
        {
            if (_child is null) return;
            context.Cancel = true;
            if (_once && Received) return;
            if (!Received) _signal = Number(context.Signal);
            if (OperatingSystem.IsWindows()) return;

            _ = ReadTable(_child);
            var groupHadIt = GroupHadIt(context.Signal, _child);
            var table = ReadTable(_child); // again: that can take a while
            if (_child.HasExited) return;
            if (_programStarted == false)
            {
                // No build yet, so nothing to clean up and no first signal to count. `dotnet run` can miss a SIGINT
                // while it compiles, the terminal's too, and would then start the build; SIGTERM it obeys.
                Send(PosixSignal.SIGTERM, [_child.Id]);
            }
            else if (!groupHadIt)
            {
                Relay(context.Signal, _child.Id, table);
            }
        }
    }

    /// <summary>The processes as they are now, and with them whether <c>dotnet</c> has got as far as the program.</summary>
    private IReadOnlyList<ProcessEntry> ReadTable(Process child)
    {
        var table = ProcessTable.Read();
        if (_programStarted != true) _programStarted = ProcessTable.HasStartedProgram(table, child.Id) ?? _programStarted;
        return table;
    }

    /// <summary>Whether <paramref name="signal"/> went to the whole process group, <paramref name="child"/> included.</summary>
    private bool GroupHadIt(PosixSignal signal, Process child)
    {
        // `timeout` signals its child and then the group: two signals here, one there. The second is no news.
        if (_groupSignalAt != 0 && _groupSignal == signal && Stopwatch.GetElapsedTime(_groupSignalAt) < Patience) return true;

        // Without a witness: SIGINT is nearly always a terminal's, SIGTERM nearly always a supervisor's.
        if (_witness is not { } witness) return signal == PosixSignal.SIGINT;
        var waiting = Stopwatch.StartNew();
        while (!witness.WaitForExit(TimeSpan.FromMilliseconds(20)))
            if (waiting.Elapsed > Patience || child.HasExited) return false;

        var groupHadIt = witness.ExitCode == 128 + Number(signal);
        witness.Dispose();
        _witness = StartWitness();
        if (groupHadIt) (_groupSignal, _groupSignalAt) = (signal, Stopwatch.GetTimestamp());
        return groupHadIt;
    }

    private static void Relay(PosixSignal signal, int child, IReadOnlyList<ProcessEntry> table)
    {
        // `dotnet run` and `dotnet tool execute` pass SIGTERM on to the program they started. SIGINT they ignore,
        // because the terminal has sent it to that program too. So SIGINT has to go where the terminal would send it.
        Send(signal, signal == PosixSignal.SIGINT ? ProcessTable.SameGroupTree(table, child) : [child]);
    }

    private static void Send(PosixSignal signal, IReadOnlyList<int> processes)
    {
        foreach (var pid in processes) _ = SysKill(pid, Number(signal)); // one that has just ended needs no signal
    }

    private static int Number(PosixSignal signal) => signal == PosixSignal.SIGINT ? 2 : 15;

    private static Process? StartWitness()
    {
        const string cat = "/bin/cat";
        if (OperatingSystem.IsWindows() || !File.Exists(cat)) return null;
        try
        {
            return Process.Start(new ProcessStartInfo(cat)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException) { return null; }
    }

    public void Dispose()
    {
        foreach (var registration in _registrations) registration.Dispose();
        lock (_gate)
        {
            _child = null;
            _witness?.Dispose(); // closes its pipe, which ends it
            _witness = null;
        }
    }

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int SysKill(int pid, int sig);
}
