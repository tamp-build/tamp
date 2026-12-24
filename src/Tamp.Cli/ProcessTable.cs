using System.Diagnostics;
using System.Globalization;

namespace Tamp.Cli;

/// <summary>One process: its id, its parent's, its process group's, and its command line.</summary>
internal readonly record struct ProcessEntry(int Pid, int Parent, int Group, string Command);

/// <summary>The running processes of a Unix system, as far as <see cref="ChildSignals"/> needs them.</summary>
internal static class ProcessTable
{
    /// <summary>
    /// <paramref name="root"/> and its descendants that are in its process group: what a terminal's Ctrl+C reaches of
    /// that tree. A server that left the group (the compiler server does) is not in it. Just <paramref name="root"/>
    /// when the table does not list it.
    /// </summary>
    internal static IReadOnlyList<int> SameGroupTree(IReadOnlyList<ProcessEntry> table, int root)
    {
        var group = table.FirstOrDefault(p => p.Pid == root).Group;
        var children = table.ToLookup(p => p.Parent);
        List<int> tree = [root];
        for (var i = 0; i < tree.Count; i++)
            tree.AddRange(children[tree[i]].Where(p => p.Group == group && !tree.Contains(p.Pid)).Select(p => p.Pid));
        return tree;
    }

    /// <summary>
    /// Whether <paramref name="dotnet"/> (<c>dotnet run</c>, <c>dotnet tool execute</c>) has got as far as starting
    /// the program: it has a living child in its group that is not at work on the compile. Null when the table does not
    /// list it, so it cannot be told.
    /// </summary>
    internal static bool? HasStartedProgram(IReadOnlyList<ProcessEntry> table, int dotnet) =>
        table.Where(p => p.Pid == dotnet).Select(d => (bool?)table.Any(p =>
            p.Parent == dotnet && p.Group == d.Group && !HasEnded(p) && !CompileTools.Any(t => p.Command.Contains(t, StringComparison.OrdinalIgnoreCase)))).FirstOrDefault();

    // What `dotnet run` starts before the program: MSBuild nodes and the MSBuild server, the shell of an <Exec> task, the
    // compiler when no server is used.
    private static readonly string[] CompileTools = ["/nodemode:", ".exec.cmd", "/Roslyn/bincore/"];

    // A process that is ending has no command line any more; `ps` writes something in its place.
    private static bool HasEnded(ProcessEntry process) => process.Command.Trim() is "" or "<defunct>";

    /// <summary>Every process that can be read; empty when none can.</summary>
    internal static IReadOnlyList<ProcessEntry> Read()
    {
        try { return OperatingSystem.IsLinux() ? FromProc() : FromPs("/bin/ps"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException) { return []; }
    }

    // Not `ps` on Linux: slim container images do not have it.
    private static List<ProcessEntry> FromProc()
    {
        var table = new List<ProcessEntry>();
        foreach (var directory in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(directory), NumberStyles.None, CultureInfo.InvariantCulture, out _)) continue;
            try
            {
                if (ParseStat(File.ReadAllText(Path.Combine(directory, "stat"))) is { } entry)
                    table.Add(entry with { Command = File.ReadAllText(Path.Combine(directory, "cmdline")).Replace('\0', ' ') });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* it has just ended */ }
        }
        return table;
    }

    /// <summary><c>pid (name) state ppid pgrp …</c>, where the name may itself hold spaces and parentheses. The command line is elsewhere.</summary>
    internal static ProcessEntry? ParseStat(string stat)
    {
        var open = stat.IndexOf('(');
        var close = stat.LastIndexOf(')');
        if (open < 0 || close < open) return null;
        var rest = stat[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return rest.Length < 3 ? null : Entry(stat[..open], rest[1], rest[2], "");
    }

    internal static List<ProcessEntry> FromPs(string ps)
    {
        using var process = Process.Start(new ProcessStartInfo(ps, ["-A", "-o", "pid=,ppid=,pgid=,args="]) { UseShellExecute = false, RedirectStandardOutput = true });
        return process is null ? [] : ParsePs(process.StandardOutput.ReadToEnd());
    }

    internal static List<ProcessEntry> ParsePs(string output) =>
        [.. output.Split('\n')
            .Select(line => line.Split(' ', 4, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(f => f.Length >= 3 ? Entry(f[0], f[1], f[2], f.Length > 3 ? f[3] : "") : null)
            .OfType<ProcessEntry>()];

    private static ProcessEntry? Entry(string pid, string parent, string group, string command) =>
        int.TryParse(pid, CultureInfo.InvariantCulture, out var id)
        && int.TryParse(parent, CultureInfo.InvariantCulture, out var parentId)
        && int.TryParse(group, CultureInfo.InvariantCulture, out var groupId)
            ? new ProcessEntry(id, parentId, groupId, command)
            : null;
}
