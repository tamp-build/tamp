using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Tamp.Tests;

/// <summary>
/// The processes of the machine at one moment. On Windows and Linux it starts no process to find out: it is taken when a
/// machine does not get its processes going (#341).
/// </summary>
internal sealed class ProcessSnapshot
{
    private readonly Dictionary<int, One> _all;

    public ProcessSnapshot(Dictionary<int, One> all) => _all = all;

    /// <param name="Started">Null when this user may not know, or it has ended.</param>
    internal sealed record One(int Pid, int Parent, string Name, DateTime? Started, TimeSpan? Used);

    public IEnumerable<One> All => _all.Values;

    public One? Find(int pid) => _all.GetValueOrDefault(pid);

    public static ProcessSnapshot Take() => new(Table().Select(p =>
    {
        var (started, used) = Times(p.Pid);
        return new One(p.Pid, p.Parent, p.Name, started, used);
    }).DistinctBy(p => p.Pid).ToDictionary(p => p.Pid));

    /// <summary>What a process started. One that is older than its parent belongs to an earlier process with that id.</summary>
    public IEnumerable<One> ChildrenOf(int pid) =>
        _all.Values.Where(p => p.Parent == pid && p.Pid != pid && !(p.Started < Find(pid)?.Started)).OrderBy(p => p.Started);

    private static (DateTime? Started, TimeSpan? Used) Times(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return (process.StartTime, process.TotalProcessorTime);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException) { return default; }
    }

    /// <summary>
    /// Whether a process is there and has not ended, whoever started it. On Linux one that was killed stays listed, as a
    /// zombie, until its parent collects it. When that is process 1 of a container without an init, nobody ever does (#400).
    /// </summary>
    public static bool IsRunning(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.HasExited) return false;
        }
        catch (ArgumentException) { return false; }
        if (!OperatingSystem.IsLinux()) return true;
        try
        {
            // pid (name) state ...; the name may have anything in it, also parentheses.
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            return stat[stat.LastIndexOf(')') + 2] != 'Z';
        }
        catch (IOException) { return false; } // it has just gone
    }

    /// <summary>How many threads it has, and on Windows what they are doing: "Ready" waits for a processor, "UserRequest" for an event.</summary>
    public static string Threads(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            var threads = process.Threads.Cast<ProcessThread>().ToList();
            var states = OperatingSystem.IsWindows()
                ? $" ({string.Join(", ", threads.GroupBy(State).OrderByDescending(g => g.Count()).Select(g => $"{g.Count()} {g.Key}"))})"
                : "";
            return $"{threads.Count} threads{states}";
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException) { return "threads unknown"; }
    }

    private static string State(ProcessThread thread) =>
        OperatingSystem.IsWindows() && thread.ThreadState == System.Diagnostics.ThreadState.Wait ? thread.WaitReason.ToString() : thread.ThreadState.ToString();

    /// <summary>Null when it cannot be read.</summary>
    public static string? CommandLine(int pid)
    {
        try
        {
            if (OperatingSystem.IsWindows()) return WindowsCommandLine(pid);
            var text = OperatingSystem.IsLinux() ? File.ReadAllText($"/proc/{pid}/cmdline").Replace('\0', ' ') : Ps("command=", "-p", pid.ToString(CultureInfo.InvariantCulture));
            return text.Trim() is { Length: > 0 } line ? line : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception) { return null; }
    }

    private static IEnumerable<(int Pid, int Parent, string Name)> Table() =>
        OperatingSystem.IsWindows() ? WindowsTable() : OperatingSystem.IsLinux() ? LinuxTable() : PsTable();

    private static List<(int, int, string)> LinuxTable()
    {
        var table = new List<(int, int, string)>();
        foreach (var directory in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(directory), NumberStyles.None, CultureInfo.InvariantCulture, out var pid)) continue;
            try
            {
                // pid (name) state parent ...; the name may have anything in it, also parentheses.
                var stat = File.ReadAllText(Path.Combine(directory, "stat"));
                var end = stat.LastIndexOf(')');
                table.Add((pid, int.Parse(stat[(end + 2)..].Split(' ')[1], CultureInfo.InvariantCulture), stat[(stat.IndexOf('(') + 1)..end]));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* it has ended */ }
        }
        return table;
    }

    private static IEnumerable<(int, int, string)> PsTable() =>
        Ps("pid=,ppid=,comm=", "-A").Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Where(f => f.Length == 3)
            .Select(f => (int.Parse(f[0], CultureInfo.InvariantCulture), int.Parse(f[1], CultureInfo.InvariantCulture), Path.GetFileName(f[2])));

    private static string Ps(string columns, params string[] which)
    {
        using var ps = Process.Start(new ProcessStartInfo("/bin/ps", [.. which, "-ww", "-o", columns]) { RedirectStandardOutput = true })!;
        return ps.StandardOutput.ReadToEnd();
    }

    private static List<(int, int, string)> WindowsTable()
    {
        var table = new List<(int, int, string)>();
        var snapshot = CreateToolhelp32Snapshot(2 /* processes */, 0);
        if (snapshot == -1) throw new Win32Exception();
        try
        {
            var entry = new Entry { Size = (uint)Marshal.SizeOf<Entry>() };
            for (var more = Process32First(snapshot, ref entry); more; more = Process32Next(snapshot, ref entry))
                table.Add(((int)entry.Pid, (int)entry.Parent, entry.Name));
        }
        finally { CloseHandle(snapshot); }
        return table;
    }

    private static string? WindowsCommandLine(int pid)
    {
        var process = OpenProcess(0x1000 /* query limited information */, false, pid);
        if (process == 0) return null;
        var buffer = Marshal.AllocHGlobal(1 << 17); // a command line has at most 32767 characters
        try
        {
            // A UNICODE_STRING (length in bytes, capacity, pointer to the text) with the text behind it.
            return NtQueryInformationProcess(process, 60 /* command line */, buffer, 1 << 17, out _) == 0
                ? Marshal.PtrToStringUni(Marshal.ReadIntPtr(buffer, IntPtr.Size), (ushort)Marshal.ReadInt16(buffer) / 2)
                : null;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
            CloseHandle(process);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Entry
    {
        public uint Size, Usage, Pid;
        public nuint Heap;
        public uint Module, Threads, Parent;
        public int Priority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateToolhelp32Snapshot(uint flags, uint pid);

    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32First(nint snapshot, ref Entry entry);

    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32Next(nint snapshot, ref Entry entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint handle);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(nint process, int what, nint buffer, int size, out int needed);
}
