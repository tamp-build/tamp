using System.Text.Json;

namespace FindingsIngest;

/// <summary>What the secrets evidence in a directory proves.</summary>
internal enum SecretsScanState
{
    /// <summary>No evidence at all: the scan failed or never started.</summary>
    Missing,

    /// <summary>Results without a usable completion summary: they cannot be read as clean.</summary>
    Incomplete,

    /// <summary>The scan completed and found no verified secret.</summary>
    Clean,

    /// <summary>At least one verified secret.</summary>
    Verified,
}

/// <summary>
/// Reads what <c>.github/scripts/secrets-scan.sh</c> leaves behind. trufflehog prints nothing when it finds
/// nothing, so an empty <c>trufflehog.json</c> is what both a clean scan and a crashed one produce (tamp#270).
/// Only trufflehog's own "finished scanning" summary, in <c>trufflehog.scan.json</c>, tells them apart.
/// </summary>
internal static class SecretsEvidence
{
    public const string ResultsFile = "trufflehog.json";
    public const string SummaryFile = "trufflehog.scan.json";

    public static (SecretsScanState State, string Detail) Read(string evidenceDir)
    {
        var results = Path.Combine(evidenceDir, ResultsFile);
        var summary = Path.Combine(evidenceDir, SummaryFile);
        if (!File.Exists(results)) return (SecretsScanState.Missing, $"missing {results}: the scan did not complete");

        // Checked first: a verified secret counts even when the rest of the evidence is unusable.
        var verified = File.ReadLines(results).Count(l => l.Contains("\"Verified\":true", StringComparison.Ordinal));
        if (verified > 0) return (SecretsScanState.Verified, $"{verified} VERIFIED secret(s)");

        if (!File.Exists(summary)) return (SecretsScanState.Incomplete, $"{ResultsFile} without {SummaryFile}: nothing shows that the scan completed");
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(summary));
            var chunks = doc.RootElement.GetProperty("chunks").GetInt64();
            var reported = doc.RootElement.GetProperty("verified_secrets").GetInt64();
            if (reported > 0) return (SecretsScanState.Verified, $"{reported} VERIFIED secret(s)");
            return chunks > 0
                ? (SecretsScanState.Clean, $"{chunks} chunks scanned")
                : (SecretsScanState.Incomplete, "the scan covered nothing (0 chunks)");
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return (SecretsScanState.Incomplete, $"unreadable {SummaryFile}: {ex.Message}");
        }
    }
}
