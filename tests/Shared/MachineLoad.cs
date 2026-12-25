using System.Globalization;
using System.Runtime.InteropServices;

namespace Tamp.Tests;

/// <summary>How busy the whole machine is, as text for a failure message; "?" where the system does not say (macOS).</summary>
internal static class MachineLoad
{
    /// <summary>The share of processor time in use between two calls of <see cref="CpuTimes"/>.</summary>
    public static string Busy((ulong Idle, ulong Total)? before, (ulong Idle, ulong Total)? after)
    {
        if (before is not { } b || after is not { } a || a.Total <= b.Total) return "?";
        return string.Create(CultureInfo.InvariantCulture, $"{100 - 100.0 * (a.Idle - b.Idle) / (a.Total - b.Total):0}%");
    }

    /// <summary>Of all processors together, since the machine started.</summary>
    public static (ulong Idle, ulong Total)? CpuTimes()
    {
        if (OperatingSystem.IsWindows())
            return GetSystemTimes(out var idle, out var kernel, out var user) ? (idle, kernel + user) : null; // kernel includes idle
        if (!OperatingSystem.IsLinux()) return null;
        // cpu  user nice system idle iowait irq softirq steal ...
        var times = File.ReadLines("/proc/stat").First().Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Take(8)
            .Select(t => ulong.Parse(t, CultureInfo.InvariantCulture)).ToList();
        return (times[3] + times[4], times.Aggregate(0UL, (sum, t) => sum + t));
    }

    public static string MemoryInUse()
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
