using FindingsIngest;
using Xunit;

namespace Tamp.Core.Tests;

/// <summary>
/// tamp#291: tools/findings-ingest must not record a clean SAST scan for an opengrep that failed, or an SBOM
/// that lists nothing. The tool is not in Tamp.slnx, so its readers are compiled into this project.
/// </summary>
public sealed class SastAndSbomEvidenceTests : IDisposable
{
    private const string Rules = """ "tool":{"driver":{"name":"Opengrep OSS","rules":[{"id":"r"}],"semanticVersion":"1.30.0"}} """;
    private const string NoRules = """ "tool":{"driver":{"name":"Opengrep OSS","rules":[],"semanticVersion":"1.30.0"}} """;

    private readonly string _dir = Directory.CreateTempSubdirectory("tamp-sast-sbom-evidence-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Theory]
    [InlineData(null, "Missing")]
    [InlineData("""{"runs":[{"invocations":[{"executionSuccessful":true,"toolExecutionNotifications":[]}],"results":[],""" + Rules + "}]}", "Complete")]
    [InlineData("""{"runs":[{"results":[{"ruleId":"r"}],""" + Rules + "}]}", "Complete")]
    // A file that could not be parsed completely. Our own scans have these.
    [InlineData("""{"runs":[{"invocations":[{"executionSuccessful":true,"toolExecutionNotifications":[{"descriptor":{"id":"Syntax error"},"level":"warning","message":{"text":"Syntax error at line a.sh:1"}}]}],"results":[],""" + Rules + "}]}", "Complete")]
    // What opengrep 1.30.0 writes when it fails: a missing path (exit 2), and one rule of two broken (exit 2).
    [InlineData("""{"runs":[{"invocations":[{"executionSuccessful":true,"toolExecutionNotifications":[{"descriptor":{"id":"SemgrepError"},"level":"error","message":{"text":"Invalid scanning root: ./nope"}}]}],"results":[],""" + NoRules + "}]}", "Incomplete")]
    [InlineData("""{"runs":[{"invocations":[{"executionSuccessful":true,"toolExecutionNotifications":[{"descriptor":{"id":"Rule parse error"},"level":"error","message":{"text":"Rule parse error in rule bad"}}]}],"results":[],""" + Rules + "}]}", "Incomplete")]
    [InlineData("""{"runs":[{"results":[],""" + NoRules + "}]}", "Incomplete")]
    [InlineData("""{"runs":[{""" + Rules + "}]}", "Incomplete")]
    [InlineData("""{"runs":[]}""", "Incomplete")]
    [InlineData("{}", "Incomplete")]
    [InlineData("[]", "Incomplete")]
    [InlineData("", "Incomplete")]
    public void Only_a_finished_opengrep_report_counts_as_a_scan(string? report, string expected)
    {
        if (report is not null) File.WriteAllText(Path.Combine(_dir, SastEvidence.ReportFile), report);

        Assert.Equal(expected, SastEvidence.Read(_dir).State.ToString());
    }

    [Theory]
    [InlineData(null, "Missing")]
    [InlineData("""{"bomFormat":"CycloneDX","components":[{"type":"library","name":"xunit","version":"2.9.3"}]}""", "Complete")]
    // What CycloneDX for .NET 6.2.0 writes, with exit 0, when it finds no packages.
    [InlineData("""{"bomFormat":"CycloneDX","specVersion":"1.7","metadata":{"component":{"type":"application","name":"E"}},"components":[],"dependencies":[{"ref":"E@0.0.0","dependsOn":[]}]}""", "Incomplete")]
    [InlineData("""{"bomFormat":"CycloneDX"}""", "Incomplete")]
    [InlineData("""{"components":null}""", "Incomplete")]
    [InlineData("[]", "Incomplete")]
    [InlineData("", "Incomplete")]
    public void An_sbom_without_components_is_not_a_result(string? sbom, string expected)
    {
        if (sbom is not null) File.WriteAllText(Path.Combine(_dir, SbomFileEvidence.SbomFile), sbom);

        Assert.Equal(expected, SbomFileEvidence.Read(_dir).State.ToString());
    }
}
