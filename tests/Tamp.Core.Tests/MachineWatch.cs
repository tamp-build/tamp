using System.Diagnostics;
using System.Globalization;
using Tamp.Tests;

namespace Tamp.Core.Tests;

/// <summary>
/// Watches the machine and one process while a test runs, to tell a slow machine from a slow build (#316). Twice a
/// second or so it notes how busy the CPUs and the memory are, whether the process has ended, and how late the note
/// itself is: a thread that asked for half a second and got five was not being run.
/// </summary>
internal sealed class MachineWatch : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(500);

    // Print a note only every so often, unless something is out of the ordinary.
    private const int PrintEvery = 10;
    private static readonly TimeSpan LateBy = TimeSpan.FromSeconds(1);

    private readonly object _gate = new();
    private readonly List<string> _notes = new();
    private readonly Func<TimeSpan> _now;
    private readonly DateTime _started;
    private readonly ManualResetEventSlim _stop = new();
    private readonly Thread _thread;
    private Process? _process;

    /// <param name="now">The time since the test started.</param>
    public MachineWatch(Func<TimeSpan> now)
    {
        _now = now;
        _started = DateTime.Now - now();
        _thread = new Thread(Sample) { IsBackground = true, Name = "machine watch" };
        _thread.Start();
    }

    /// <summary>Watch this process as well. Call while it is running: its exit time is read through our own handle.</summary>
    public void Watch(int pid)
    {
        try
        {
            var process = Process.GetProcessById(pid);
            _ = process.SafeHandle; // opens it now
            lock (_gate) _process = process;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Gone already.
        }
    }

    /// <summary>
    /// Whether the watched process has ended, and on Windows when the system says it did. That is what separates a
    /// process that was slow to die from a runner that was slow to see it.
    /// </summary>
    public string ProcessState()
    {
        lock (_gate)
        {
            if (_process is null) return "tool not watched";
            try
            {
                // HasExited can be true for a process that has been told to end but has not: its exit code is set first.
                if (!_process.WaitForExit(0)) return $"tool {_process.Id} {(_process.HasExited ? "killed but not gone" : "running")}";
                return OperatingSystem.IsWindows()
                    ? string.Create(CultureInfo.InvariantCulture, $"tool {_process.Id} ended at {(_process.ExitTime - _started).TotalSeconds:0.000}s")
                    : $"tool {_process.Id} ended";
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
            {
                return $"tool state unknown ({ex.Message})";
            }
        }
    }

    /// <summary>The notes so far, one a line.</summary>
    public string Describe()
    {
        lock (_gate)
            return $"machine ({Environment.ProcessorCount} processors):{Environment.NewLine}{string.Join(Environment.NewLine, _notes)}";
    }

    public void Dispose()
    {
        _stop.Set();
        _thread.Join();
        _stop.Dispose();
        lock (_gate) _process?.Dispose();
    }

    private void Sample()
    {
        var before = MachineLoad.CpuTimes();
        for (var i = 0; ; i++)
        {
            var asked = _now();
            if (_stop.Wait(Interval)) return;
            var late = _now() - asked - Interval;
            if (i % PrintEvery != 0 && late < LateBy) continue;
            var after = MachineLoad.CpuTimes();
            var note = string.Create(CultureInfo.InvariantCulture,
                $"{_now().TotalSeconds,8:0.000}s cpu {MachineLoad.Busy(before, after)}, memory {MachineLoad.MemoryInUse()}, this note {late.TotalSeconds:0.0}s late, {ProcessState()}");
            before = after;
            lock (_gate) _notes.Add(note);
        }
    }
}
