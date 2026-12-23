using System.Text.Json;

namespace FindingsIngest;

/// <summary>What the CVE evidence in a directory proves.</summary>
internal enum CveScanState
{
    /// <summary>No evidence at all: the scan failed or never started.</summary>
    Missing,

    /// <summary>A report that does not show a finished scan: it cannot be read as "no CVEs".</summary>
    Incomplete,

    /// <summary>The scan completed. Its matches, possibly none, are the result.</summary>
    Complete,
}

/// <summary>
/// Decides whether <c>grype.json</c> may be recorded as a CVE scan (tamp#276). A failed grype leaves an empty
/// file, and JSON without a match list would otherwise read as zero CVEs. A finished report always has a
/// <c>matches</c> array and names the build of the database it was matched against.
/// </summary>
internal static class GrypeEvidence
{
    public const string ReportFile = "grype.json";

    public static (CveScanState State, string Detail) Read(string evidenceDir)
    {
        var path = Path.Combine(evidenceDir, ReportFile);
        if (!File.Exists(path)) return (CveScanState.Missing, $"missing {path}: the scan did not complete");
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            foreach (var match in root.GetProperty("matches").EnumerateArray())
            {
                // Without these the match would be dropped, and the CVE with it.
                _ = match.GetProperty("vulnerability").GetProperty("id").GetString();
                _ = match.GetProperty("artifact").GetProperty("name").GetString();
            }
            var db = root.GetProperty("descriptor").GetProperty("db");
            var status = db.TryGetProperty("status", out var s) ? s : db; // older grype has no status level
            var built = status.GetProperty("built").GetString();
            return string.IsNullOrEmpty(built)
                ? (CveScanState.Incomplete, $"{ReportFile} does not name its vulnerability database")
                : (CveScanState.Complete, $"database built {built}");
        }
        catch (JsonException ex)
        {
            return (CveScanState.Incomplete, $"unreadable {ReportFile}: {ex.Message}");
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException)
        {
            return (CveScanState.Incomplete, $"{ReportFile} is not a finished report: no usable match list or database build");
        }
    }
}
