using System.Text.Json.Nodes;
using Xunit;

namespace Tamp.Sbom.Tests;

/// <summary>
/// tamp#252: what the producer of a BOM wrote is still there after Tamp has read and written it. Compared with the
/// original input: comparing one output with the next cannot see a member that the first read lost.
/// </summary>
public sealed class SbomLosslessTests
{
    [Theory]
    [InlineData("dotnet-cyclonedx-6.2.0.cdx.json")]
    [InlineData("syft-1.44.0.cdx.json")]
    public void Reading_And_Writing_A_Bom_Loses_Nothing(string sample)
    {
        var input = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Samples", sample));

        AssertSame(JsonNode.Parse(input)!);
    }

    [Fact]
    public void A_Member_Nobody_Knows_Survives_On_Every_Object()
    {
        var bom = JsonNode.Parse("""
            {
              "bomFormat": "CycloneDX", "specVersion": "1.6",
              "metadata": { "component": { "type": "application", "name": "app" }, "properties": [ { "name": "a", "value": "b" } ] },
              "components": [ {
                "type": "library", "name": "x", "hashes": [ { "alg": "SHA-256", "content": "ab" } ],
                "licenses": [ { "license": { "name": "Own", "text": { "content": "All of it" } } } ],
                "components": [ { "type": "file", "name": "y" } ]
              } ],
              "dependencies": [ { "ref": "x", "provides": [ "y" ] } ],
              "vulnerabilities": [ {
                "id": "CVE-1", "source": { "name": "NVD" }, "ratings": [ { "score": 7.5, "severity": "high", "source": { "name": "NVD" } } ],
                "affects": [ { "ref": "x", "versions": [ { "version": "1", "status": "affected" } ] } ],
                "analysis": { "state": "not_affected", "firstIssued": "2026-01-01T00:00:00Z" }
              } ]
            }
            """)!;
        AddToEveryObject(bom);

        AssertSame(bom);
    }

    private static void AssertSame(JsonNode bom)
    {
        var written = SbomWriter.Serialize(SbomReader.Parse(bom.ToJsonString()));

        // The one normalisation: the same instant, with the offset written as +00:00 instead of Z.
        if ((string?)bom["metadata"]!["timestamp"] is { } timestamp) bom["metadata"]!["timestamp"] = timestamp.Replace("Z", "+00:00", StringComparison.Ordinal);
        JsonAssert.Equivalent(bom.ToJsonString(), written);
    }

    private static void AddToEveryObject(JsonNode? node)
    {
        if (node is JsonArray array)
            foreach (var item in array) AddToEveryObject(item);
        if (node is not JsonObject obj) return;
        foreach (var (_, value) in obj.ToList()) AddToEveryObject(value);
        obj["x-unknown"] = 1;
    }
}
