using System.Text.RegularExpressions;
using Tamp.Migrate.Verify;

namespace Tamp.Migrate.Report;

/// <summary>Writes the two report files at the repository root: both, or neither.</summary>
internal static class ReportWriter
{
    private const string Markdown = "tamp-migration.md";

    // What an interrupted run can leave behind: the names Temporary makes.
    private static readonly Regex TemporaryName = new(@"tamp-migration\.(json|md)\.[0-9a-f]{32}\.tmp$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    /// <summary>
    /// Why a run must not start: what is there now could not be replaced, or not without losing something. Checked
    /// before anything is rewritten.
    /// </summary>
    /// <param name="root">The repository root, a physical path.</param>
    /// <param name="existing">The report that is there now.</param>
    public static string? Problem(string root, ReportFile existing)
    {
        foreach (var name in new[] { ReportFile.Name, Markdown })
        {
            if (Target(root, name) is not { } target)
                return $"{name} is a symbolic link that leads outside the repository, and nothing is written through it. Nothing was changed";
            if (Unwritable(target) is { } why) return $"{name} can't be replaced: {why}. Nothing was changed";
        }
        return existing.Problem is { } damaged
            ? $"{ReportFile.Name} exists but {damaged}. It may hold the only record of the NUKE target graph, so it was not overwritten, and nothing else was changed. Repair it, or move it away to start over"
            : null;
    }

    /// <exception cref="IOException">They could not both be written; the ones that were there are as they were.</exception>
    public static void Write(string root, MigrationReport report)
    {
        var files = new[] { (ReportFile.Name, Text: report.ToJson()), (Name: Markdown, Text: report.ToMarkdown()) }
            .Select(f => (Target: Target(root, f.Name) ?? throw new IOException($"{f.Name} is a symbolic link that leads outside the repository"), f.Text))
            .ToList();
        ReplaceAll(files.Select(f => (f.Target, (Action<string>)(path => File.WriteAllText(path, f.Text)))).ToList());
        foreach (var directory in files.Select(f => Path.GetDirectoryName(f.Target)!).Distinct(StringComparer.Ordinal)) RemoveLeftovers(directory);
    }

    /// <summary>A name this tool gives a file while it writes a report, at the end of a path or a <c>git status</c> line.</summary>
    public static bool IsTemporary(string path) => TemporaryName.IsMatch(path);

    /// <summary>
    /// Writes each file beside its target, and only when all are complete renames them over the targets. A reader, or a
    /// run that is stopped, never sees half a report; when a rename fails, the ones before it are put back.
    /// </summary>
    /// <param name="files">The file to replace, and what writes the new content to the path it is given.</param>
    internal static void ReplaceAll(IReadOnlyList<(string Target, Action<string> Write)> files)
    {
        var temporaries = files.Select(f => Temporary(f.Target)).ToList();
        var replaced = new List<(string Target, byte[]? Before)>();
        var at = "";
        try
        {
            for (var i = 0; i < files.Count; i++)
            {
                at = files[i].Target;
                files[i].Write(temporaries[i]);
            }
            for (var i = 0; i < files.Count; i++)
            {
                at = files[i].Target;
                var before = File.Exists(at) ? File.ReadAllBytes(at) : null;
                File.Move(temporaries[i], at, overwrite: true);
                replaced.Add((at, before));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            foreach (var temporary in temporaries) Try(() => File.Delete(temporary));
            var lost = replaced.Where(r => !PutBack(r.Target, r.Before)).Select(r => Path.GetFileName(r.Target)).ToList();
            throw new IOException(
                $"{Path.GetFileName(at)} could not be written ({ex.Message.TrimEnd('.')}). "
                + (lost.Count == 0 ? "The report files are as they were" : $"{string.Join(", ", lost)} had already been replaced and could not be put back"), ex);
        }
    }

    private static bool PutBack(string target, byte[]? before) => Try(() =>
    {
        if (before is null)
        {
            File.Delete(target);
            return;
        }
        var temporary = Temporary(target);
        File.WriteAllBytes(temporary, before);
        File.Move(temporary, target, overwrite: true);
    });

    // The file a report is written to: itself, or what it links to; null when that is outside the root.
    private static string? Target(string root, string name)
    {
        var path = PhysicalPath.Of(Path.Combine(root, name));
        var relative = Path.GetRelativePath(root, path);
        return relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(relative) ? null : path;
    }

    // By trying it: read-only, locked, no permission, a full disk and a directory in the way all show only then.
    private static string? Unwritable(string target)
    {
        if (Directory.Exists(target)) return "there is a directory of that name";
        try
        {
            if (File.Exists(target))
                using (new FileStream(target, FileMode.Open, FileAccess.ReadWrite, FileShare.Read)) { }
            var probe = Temporary(target);
            File.WriteAllText(probe, "{}");
            File.Delete(probe);
            return null;
        }
        catch (UnauthorizedAccessException) { return "it is read-only, or this account may not write there"; }
        catch (IOException) { return "another program has it open, or its directory can't be written to"; }
    }

    // From a run that was killed between writing and renaming. Old ones only: another run could be at work.
    private static void RemoveLeftovers(string directory) => Try(() =>
    {
        foreach (var file in Directory.EnumerateFiles(directory, "tamp-migration.*.tmp"))
            if (IsTemporary(file) && File.GetLastWriteTimeUtc(file) < DateTime.UtcNow.AddHours(-1)) File.Delete(file);
    });

    internal static string Temporary(string target) => $"{target}.{Guid.NewGuid():N}.tmp";

    private static bool Try(Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}
