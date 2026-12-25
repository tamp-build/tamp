using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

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
        var before = CpuTimes();
        for (var i = 0; ; i++)
        {
            var asked = _now();
            if (_stop.Wait(Interval)) return;
            var late = _now() - asked - Interval;
            if (i % PrintEvery != 0 && late < LateBy) continue;
            var after = CpuTimes();
            var note = string.Create(CultureInfo.InvariantCulture,
                $"{_now().TotalSeconds,8:0.000}s cpu {Busy(before, after)}, memory {MemoryInUse()}, this note {late.TotalSeconds:0.0}s late, {ProcessState()}");
            before = after;
            lock (_gate) _notes.Add(note);
        }
    }

    private static string Busy((ulong Idle, ulong Total)? before, (ulong Idle, ulong Total)? after)
    {
        if (before is not { } b || after is not { } a || a.Total <= b.Total) return "?";
        return string.Create(CultureInfo.InvariantCulture, $"{100 - 100.0 * (a.Idle - b.Idle) / (a.Total - b.Total):0}%");
    }

    // Of the whole machine, since it started.
    private static (ulong Idle, ulong Total)? CpuTimes()
    {
        if (OperatingSystem.IsWindows())
            return GetSystemTimes(out var idle, out var kernel, out var user) ? (idle, kernel + user) : null; // kernel includes idle
        if (!OperatingSystem.IsLinux()) return null;
        // cpu  user nice system idle iowait irq softirq steal ...
        var times = File.ReadLines("/proc/stat").First().Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Take(8)
            .Select(t => ulong.Parse(t, CultureInfo.InvariantCulture)).ToList();
        return (times[3] + times[4], times.Aggregate(0UL, (sum, t) => sum + t));
    }

    private static string MemoryInUse()
    {
        if (OperatingSystem.IsWindows())
        {
            var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
            if (!GlobalMemoryStatusEx(ref status)) return "?";
            var committed = 100.0 * (status.TotalPageFile - status.AvailablePageFile) / status.TotalPageFile;
            return string.Create(CultureInfo.InvariantCulture, $"{status.Load}% ({committed:0}% of the commit limit)");
        }
        if (!OperatingSystem.IsLinux()) return "?";
        var kb = File.ReadLines("/proc/meminfo").Take(3)
            .Select(l => double.Parse(l.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1], CultureInfo.InvariantCulture)).ToList();
        return string.Create(CultureInfo.InvariantCulture, $"{100 - 100 * kb[2] / kb[0]:0}%"); // MemTotal, MemFree, MemAvailable
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length;
        public uint Load;
        public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
    }
}
