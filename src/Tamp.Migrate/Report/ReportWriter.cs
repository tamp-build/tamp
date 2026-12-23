using Tamp.Migrate.Verify;

namespace Tamp.Migrate.Report;

/// <summary>Writes the two report files at the repository root, whole or not at all.</summary>
internal static class ReportWriter
{
    private const string Markdown = "tamp-migration.md";

    /// <summary>
    /// Why a run must not start: what is there now could not be replaced without losing something. Checked before
    /// anything is rewritten.
    /// </summary>
    /// <param name="root">The repository root, a physical path.</param>
    /// <param name="existing">The report that is there now.</param>
    public static string? Problem(string root, ReportFile existing)
    {
        foreach (var name in new[] { ReportFile.Name, Markdown })
            if (Target(root, name) is null)
                return $"{name} is a symbolic link that leads outside the repository, and nothing is written through it";
        return existing.Problem is { } why
            ? $"{ReportFile.Name} exists but {why}. It may hold the only record of the NUKE target graph, so it was not overwritten. Repair it, or move it away to start over"
            : null;
    }

    /// <exception cref="IOException">A file could not be written; the one that was there is as it was.</exception>
    public static void Write(string root, MigrationReport report)
    {
        Replace(root, ReportFile.Name, report.ToJson());
        Replace(root, Markdown, report.ToMarkdown());
    }

    // The file a report is written to: itself, or what it links to; null when that is outside the root.
    private static string? Target(string root, string name)
    {
        var path = PhysicalPath.Of(Path.Combine(root, name));
        var relative = Path.GetRelativePath(root, path);
        return relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(relative) ? null : path;
    }

    // To a new file beside it, then renamed over it: a reader, or a run that is stopped, never sees half a report.
    private static void Replace(string root, string name, string text)
    {
        var target = Target(root, name) ?? throw new IOException($"{name} is a symbolic link that leads outside the repository.");
        Replace(target, path => File.WriteAllText(path, text));
    }

    /// <param name="target">The file to replace.</param>
    /// <param name="write">Writes the new content to the path it is given.</param>
    internal static void Replace(string target, Action<string> write)
    {
        var temporary = $"{target}.{Guid.NewGuid():N}.tmp";
        try
        {
            write(temporary);
            File.Move(temporary, target, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temporary); }
            catch (Exception again) when (again is IOException or UnauthorizedAccessException) { /* the first failure is the one to report */ }
            throw new IOException($"{Path.GetFileName(target)} could not be written: {ex.Message}", ex);
        }
    }
}
