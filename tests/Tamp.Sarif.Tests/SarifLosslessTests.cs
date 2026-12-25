using System.Text.Json.Nodes;
using Xunit;

namespace Tamp.Sarif.Tests;

/// <summary>
/// tamp#252: what a scanner wrote is still there after Tamp has read, merged and written the log. Compared with the
/// original input: comparing one output with the next cannot see a member that the first read lost.
/// </summary>
public sealed class SarifLosslessTests
{
    [Theory]
    [MemberData(nameof(Samples.All), MemberType = typeof(Samples))]
    public void Reading_And_Writing_A_Log_Loses_Nothing(string sample) =>
        JsonAssert.Equivalent(Expected(Samples.Read(sample)), SarifWriter.Serialize(SarifReader.Parse(Samples.Read(sample))));

    [Theory]
    [MemberData(nameof(Samples.All), MemberType = typeof(Samples))]
    public void A_Merge_Loses_Nothing_Of_The_Runs(string sample)
    {
        var merged = JsonNode.Parse(SarifWriter.Serialize(SarifMerge.CombineDistinct([SarifReader.Parse(Samples.Read(sample))])))!;

        JsonAssert.Equivalent(JsonNode.Parse(Expected(Samples.Read(sample)))!["runs"]!.ToJsonString(), merged["runs"]!.ToJsonString());
    }

    [Theory]
    [MemberData(nameof(Samples.All), MemberType = typeof(Samples))]
    public void A_Member_Nobody_Knows_Survives_On_Every_Object(string sample)
    {
        var log = JsonNode.Parse(Samples.Read(sample))!;
        AddToEveryObject(log);

        JsonAssert.Equivalent(Expected(log.ToJsonString()), SarifWriter.Serialize(SarifReader.Parse(log.ToJsonString())));
    }

    [Fact]
    public void An_Invocation_Keeps_Only_What_Grades_A_Result_Wherever_It_Is()
    {
        // The command line, environment and account of the machine are not for publishing.
        const string invocation = """{ "executionSuccessful": true, "commandLine": "scan --all", "account": "someone", "environmentVariables": { "A": "b" } }""";

        var json = SarifWriter.Serialize(SarifReader.Parse($$"""
            { "runs": [ { "tool": { "driver": { "name": "t" } }, "invocations": [ {{invocation}} ],
                          "conversion": { "tool": { "driver": { "name": "c" } }, "invocation": {{invocation}}, "analysisToolLogFiles": [] } } ] }
            """));

        JsonAssert.Equivalent($$"""
            { "$schema": "{{SarifLog.CanonicalSchema}}", "version": "2.1.0",
              "runs": [ { "tool": { "driver": { "name": "t" } }, "invocations": [ { "executionSuccessful": true } ],
                          "conversion": { "tool": { "driver": { "name": "c" } }, "invocation": { "executionSuccessful": true }, "analysisToolLogFiles": [] } } ] }
            """, json);
    }

    /// <summary>The input, less the members of an invocation that are dropped on purpose.</summary>
    private static string Expected(string input)
    {
        var log = JsonNode.Parse(input)!;
        foreach (var invocation in log["runs"]!.AsArray().SelectMany(r => r!["invocations"]?.AsArray() ?? []))
            foreach (var name in invocation!.AsObject().Select(m => m.Key).Except(["executionSuccessful", "ruleConfigurationOverrides"]).ToList())
                invocation.AsObject().Remove(name);
        return log.ToJsonString();
    }

    private static void AddToEveryObject(JsonNode? node)
    {
        if (node is JsonArray array)
            foreach (var item in array) AddToEveryObject(item);
        if (node is not JsonObject obj) return;
        foreach (var (name, value) in obj.ToList())
            if (name is not ("fingerprints" or "partialFingerprints")) // name to string: every member is modelled
                AddToEveryObject(value);
        obj["x-unknown"] = 1;
    }

    /// <summary>#332: a location that points at the run's artifacts with an index got an added <c>"uri": ""</c>.</summary>
    [Theory]
    [InlineData("""{ "index": 0 }""", "")]
    [InlineData("""{ "uri": "", "index": 0 }""", "")]
    [InlineData("""{ "uri": "src/a.cs", "index": 0 }""", "src/a.cs")]
    public void A_Location_Gets_No_Uri_It_Did_Not_Have(string location, string uri)
    {
        var input = $$"""
            { "$schema": "s", "version": "2.1.0", "runs": [ { "tool": { "driver": { "name": "t" } }, "artifacts": [ { "location": { "uri": "src/a.cs" } } ],
              "results": [ { "message": { "text": "m" }, "locations": [ { "physicalLocation": { "artifactLocation": {{location}} } } ] } ] } ] }
            """;
        var log = SarifReader.Parse(input);

        Assert.Equal(uri, log.Runs[0].Results![0].Locations![0].PhysicalLocation!.ArtifactLocation!.Uri);
        JsonAssert.Equivalent(input, SarifWriter.Serialize(log));
    }
}
