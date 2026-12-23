using FindingsIngest;
using Xunit;

namespace Tamp.Core.Tests;

/// <summary>
/// tamp#276: tools/findings-ingest must not record "scanned, no CVEs" for a scan that did not finish.
/// The tool is not in Tamp.slnx, so its reader is compiled into this project.
/// </summary>
public sealed class GrypeEvidenceTests : IDisposable
{
    private const string Descriptor = """
        "descriptor":{"name":"grype","version":"0.119.0","db":{"status":{"schemaVersion":"v6.1.11","built":"2026-12-23T06:20:21Z","valid":true}}}
        """;

    private readonly string _dir = Directory.CreateTempSubdirectory("tamp-grype-evidence-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Theory]
    [InlineData(null, "Missing")]
    [InlineData("""{"matches":[],""" + Descriptor + "}", "Complete")]
    [InlineData("""{"matches":[{"vulnerability":{"id":"GHSA-5crp-9r3c-p9vr"},"artifact":{"name":"Newtonsoft.Json"}}],""" + Descriptor + "}", "Complete")]
    [InlineData("""{"matches":[],"descriptor":{"db":{"built":"2026-12-23T06:20:21Z"}}}""", "Complete")]
    // What a failed grype 0.119.0 leaves behind.
    [InlineData("", "Incomplete")]
    [InlineData("""{"matches":[""", "Incomplete")]
    // Valid JSON that is not a finished report. Reading these as zero CVEs is the bug.
    [InlineData("{}", "Incomplete")]
    [InlineData("[]", "Incomplete")]
    [InlineData("null", "Incomplete")]
    [InlineData("{" + Descriptor + "}", "Incomplete")]
    [InlineData("""{"matches":null,""" + Descriptor + "}", "Incomplete")]
    [InlineData("""{"matches":[]}""", "Incomplete")]
    [InlineData("""{"matches":[],"descriptor":{"db":null}}""", "Incomplete")]
    [InlineData("""{"matches":[],"descriptor":{"db":{"status":{"built":""}}}}""", "Incomplete")]
    // A match that would be dropped on the way.
    [InlineData("""{"matches":[{"vulnerability":{"id":"GHSA-5crp-9r3c-p9vr"}}],""" + Descriptor + "}", "Incomplete")]
    public void Only_a_finished_report_counts_as_a_scan(string? report, string expected)
    {
        if (report is not null) File.WriteAllText(Path.Combine(_dir, GrypeEvidence.ReportFile), report);

        Assert.Equal(expected, GrypeEvidence.Read(_dir).State.ToString());
    }
}
