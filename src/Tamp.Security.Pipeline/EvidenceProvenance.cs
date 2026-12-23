namespace Tamp.Security.Pipeline;

/// <summary>
/// Decides whether an output file on disk is this run's result (#269). A file alone cannot say: a scanner that crashed
/// can leave a valid, empty SARIF, and a scanner that never started leaves the previous run's.
/// </summary>
internal static class EvidenceProvenance
{
    /// <summary>
    /// Linux stamps files from a coarse clock that can lag the wall clock by a few milliseconds, so a file written in
    /// the first instants of a run may look slightly older than the run.
    /// </summary>
    private static readonly TimeSpan ClockSlack = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Why the output at <paramref name="path"/> is not a result of the current run, or null when it may be read.
    /// Always null outside a build run, where nothing is known beyond the file itself.
    /// </summary>
    /// <param name="producedBy">The target that writes the output; null when unknown, which leaves only the file's age to go by.</param>
    /// <param name="path">The output file, or a directory of SARIFs.</param>
    /// <param name="isDirectory">Whether <paramref name="path"/> is a directory of SARIFs.</param>
    public static (SecurityEvidenceStatus Status, string Detail)? WhyNoResult(string? producedBy, AbsolutePath path, bool isDirectory = false)
    {
        if (BuildRun.StartedAt is not { } runStarted) return null;

        var files = OutputFiles(path, isDirectory);
        var unread = files.Length > 0 ? "; the output on disk was not read" : "";

        if (producedBy is not null)
        {
            var outcome = BuildRun.OutcomeOf(producedBy);
            var reason = outcome?.FailureReason is { Length: > 0 } text ? $" ({text})" : "";
            switch (outcome?.Status)
            {
                case null:
                    return (SecurityEvidenceStatus.NotRun, $"target {producedBy} did not run in this build{unread}");
                case TargetStatus.Skipped or TargetStatus.NotRun:
                    return (SecurityEvidenceStatus.NotRun, $"target {producedBy} was skipped in this build{reason}{unread}");
                case TargetStatus.Failed:
                    return (SecurityEvidenceStatus.Failed, $"target {producedBy} failed{reason}{unread}");
                case TargetStatus.Cancelled:
                    return (SecurityEvidenceStatus.Failed, $"target {producedBy} was cancelled{reason}{unread}");
            }
        }

        // One old file spoils a directory: counting only the new ones would understate the scan by an unknown amount.
        var stale = files.Count(f => WrittenAt(f) < runStarted.UtcDateTime - ClockSlack);
        return stale == 0
            ? null
            : (SecurityEvidenceStatus.NotRun,
                (isDirectory ? $"{stale} of {files.Length} SARIF file(s) are" : "the file on disk is")
                + $" older than this build, which started at {runStarted:yyyy-MM-dd HH:mm:ss}Z, so this build's scan did not write it; not read");
    }

    private static string[] OutputFiles(AbsolutePath path, bool isDirectory)
    {
        if (isDirectory)
            return Directory.Exists(path.Value) ? Directory.GetFiles(path.Value, "*.sarif", SearchOption.TopDirectoryOnly) : [];
        return File.Exists(path.Value) ? [path.Value] : [];
    }

    /// <summary>The later of written and created: copying a file into place keeps its old modification time.</summary>
    private static DateTime WrittenAt(string file)
    {
        var written = File.GetLastWriteTimeUtc(file);
        var created = File.GetCreationTimeUtc(file);
        return written > created ? written : created;
    }
}
