using FindingsIngest;
using Xunit;

namespace Tamp.Core.Tests;

/// <summary>
/// tamp#270: tools/findings-ingest must not record "scanned, no secrets" for a scan that did not happen.
/// The tool is not in Tamp.slnx, so its reader is compiled into this project.
/// </summary>
public sealed class SecretsEvidenceTests : IDisposable
{
    private const string Finished = """{"level":"info-0","msg":"finished scanning","chunks":994,"bytes":8131561,"verified_secrets":0,"unverified_secrets":1}""";

    private readonly string _dir = Directory.CreateTempSubdirectory("tamp-secrets-evidence-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Theory]
    // No results file: a failed scan leaves none.
    [InlineData(null, null, "Missing")]
    [InlineData(null, Finished, "Missing")]
    // An empty results file is clean only next to a completion summary.
    [InlineData("", null, "Incomplete")]
    [InlineData("", Finished, "Clean")]
    [InlineData("""{"Verified":false}""", null, "Incomplete")]
    [InlineData("""{"Verified":false}""", Finished, "Clean")]
    // Summaries that prove nothing.
    [InlineData("", "", "Incomplete")]
    [InlineData("", "not json", "Incomplete")]
    [InlineData("", "[]", "Incomplete")]
    [InlineData("", """{"msg":"finished scanning"}""", "Incomplete")]
    [InlineData("", """{"chunks":"many","verified_secrets":0}""", "Incomplete")]
    [InlineData("", """{"chunks":0,"verified_secrets":0}""", "Incomplete")]
    // A verified secret is reported whichever file shows it.
    [InlineData("""{"Verified":true}""", null, "Verified")]
    [InlineData("""{"Verified":true}""", Finished, "Verified")]
    [InlineData("", """{"chunks":5,"verified_secrets":1}""", "Verified")]
    public void Only_a_completed_scan_reads_as_clean(string? results, string? summary, string expected)
    {
        if (results is not null) File.WriteAllText(Path.Combine(_dir, SecretsEvidence.ResultsFile), results);
        if (summary is not null) File.WriteAllText(Path.Combine(_dir, SecretsEvidence.SummaryFile), summary);

        Assert.Equal(expected, SecretsEvidence.Read(_dir).State.ToString());
    }
}
