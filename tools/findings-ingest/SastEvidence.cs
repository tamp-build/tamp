using System.Text.Json;

namespace FindingsIngest;

/// <summary>What the SAST evidence in a directory proves.</summary>
internal enum SastScanState
{
    /// <summary>No evidence at all: the scan failed or never started.</summary>
    Missing,

    /// <summary>A report that does not show a finished scan: it cannot be read as "no findings".</summary>
    Incomplete,

    /// <summary>The report shows a finished scan. Its results, possibly none, are the result.</summary>
    Complete,
}

/// <summary>
/// Decides whether <c>opengrep.sarif</c> may be recorded as a SAST scan (tamp#291). An opengrep that failed on
/// its rules or its path still writes a report with no results and <c>executionSuccessful: true</c>. What gives
/// it away is that it lists no rules, or carries an error-level notification. The report cannot prove
/// everything (the exit code and the number of files scanned are not in it), so
/// <c>.github/scripts/sast-scan.sh</c> checks those and leaves no report when the scan did not complete.
/// </summary>
internal static class SastEvidence
{
    public const string ReportFile = "opengrep.sarif";

    public static (SastScanState State, string Detail) Read(string evidenceDir)
    {
        var path = Path.Combine(evidenceDir, ReportFile);
        if (!File.Exists(path)) return (SastScanState.Missing, $"missing {path}: the scan did not complete");
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var run = doc.RootElement.GetProperty("runs")[0];
            var results = run.GetProperty("results").GetArrayLength();
            var rules = run.GetProperty("tool").GetProperty("driver").GetProperty("rules").GetArrayLength();
            if (FirstError(run) is { } error) return (SastScanState.Incomplete, $"opengrep reported an error: {error}");
            return rules == 0
                ? (SastScanState.Incomplete, $"{path} lists no rules, so nothing was checked")
                : (SastScanState.Complete, $"{results} results from {rules} rules");
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or IndexOutOfRangeException)
        {
            return (SastScanState.Incomplete, $"{path} is not a finished opengrep report ({ex.Message})");
        }
    }

    // Warnings do not count: opengrep reports every file it could not parse completely as one, and exits 0.
    private static string? FirstError(JsonElement run)
    {
        if (!run.TryGetProperty("invocations", out var invocations)) return null;
        foreach (var invocation in invocations.EnumerateArray())
        {
            if (!invocation.TryGetProperty("toolExecutionNotifications", out var notifications)) continue;
            foreach (var n in notifications.EnumerateArray())
                if (n.TryGetProperty("level", out var level) && level.GetString() == "error")
                    return n.TryGetProperty("message", out var m) && m.TryGetProperty("text", out var t) ? t.GetString() : "no message";
        }
        return null;
    }
}
