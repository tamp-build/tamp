using System.Text.Json.Nodes;
using Xunit;

namespace Tamp.Sarif.Tests;

/// <summary>
/// tamp#248: a result with no level takes it from kind, then from the rule (SARIF 2.1.0 §3.27.10).
/// </summary>
public class SarifEffectiveLevelTests
{
    private static SarifLevel Level(string run)
    {
        var parsed = SarifReader.Parse($$"""{ "version": "2.1.0", "runs": [ {{run}} ] }""").Runs[0];
        return parsed.EffectiveLevel(Assert.Single(parsed.Results!));
    }

    private static string Run(string result, string rules = "[]", string extensions = "[]", string invocations = "[]") => $$"""
        {
          "tool": { "driver": { "name": "t", "guid": "11111111-0000-0000-0000-000000000000", "rules": {{rules}} }, "extensions": {{extensions}} },
          "invocations": {{invocations}},
          "results": [ {{result}} ]
        }
        """;

    private const string ErrorRule = """[ { "id": "A", "defaultConfiguration": { "level": "note" } }, { "id": "B", "guid": "aaaaaaaa-0000-0000-0000-000000000000", "defaultConfiguration": { "level": "error" } } ]""";

    // ─── real output ──────────────────────────────────────────────────────

    [Fact]
    public void OpenGrep_Findings_Are_Graded_By_Their_Rule()
    {
        var run = Assert.Single(SarifReader.Parse(Samples.OpenGrep).Runs);

        Assert.All(run.Results!, r => Assert.Null(r.LevelRaw));      // the premise: severity is on the rule only
        Assert.Equal(
            [("demo-md5", SarifLevel.Error), ("demo-md5", SarifLevel.Error), ("demo-console", SarifLevel.Note), ("demo-random", SarifLevel.Warning)],
            run.Results!.Select(r => (r.RuleId!, run.EffectiveLevel(r))));
    }

    [Fact]
    public void Roslyn_Overrides_Agree_With_The_Level_Roslyn_Wrote_On_The_Result()
    {
        // CA1822 is "note" by default and raised to "warning" by the build. Roslyn also writes the
        // outcome on the result, so removing that shows whether the procedure reaches the same answer.
        var run = Assert.Single(SarifReader.Parse(Samples.Roslyn).Runs);
        var written = Assert.Single(run.Results!, r => r.RuleId == "CA1822");
        Assert.Equal(SarifLevel.Note, run.FindRule(written)!.DefaultConfiguration!.Level);

        Assert.Equal(written.LevelRaw, run.EffectiveLevel(written with { LevelRaw = null }));
    }

    // ─── the procedure ────────────────────────────────────────────────────

    [Theory]
    [InlineData("""{ "ruleId": "B" }""", SarifLevel.Error)]                                 // id only
    [InlineData("""{ "ruleIndex": 1 }""", SarifLevel.Error)]                                // index only
    [InlineData("""{ "rule": { "index": 1 } }""", SarifLevel.Error)]
    [InlineData("""{ "rule": { "id": "B" } }""", SarifLevel.Error)]
    [InlineData("""{ "rule": { "guid": "AAAAAAAA-0000-0000-0000-000000000000" } }""", SarifLevel.Error)]
    [InlineData("""{ "ruleId": "B/md5" }""", SarifLevel.Error)]                             // §3.27.5 hierarchical id
    [InlineData("""{ "ruleId": "B", "ruleIndex": -1 }""", SarifLevel.Error)]                // §3.7.4: -1 is "not set"
    [InlineData("""{ "ruleId": "B", "ruleIndex": 99 }""", SarifLevel.Error)]
    [InlineData("""{ "ruleId": "B", "kind": "fail" }""", SarifLevel.Error)]
    [InlineData("""{ "ruleId": "B", "level": "note" }""", SarifLevel.Note)]                 // its own level wins
    [InlineData("""{ "ruleId": "B", "level": "none" }""", SarifLevel.None)]
    [InlineData("""{ "ruleId": "B", "kind": "pass" }""", SarifLevel.None)]                  // kind before rule
    [InlineData("""{ "ruleId": "B", "kind": "review" }""", SarifLevel.None)]
    [InlineData("""{ "ruleId": "unknown" }""", SarifLevel.Warning)]
    [InlineData("""{ }""", SarifLevel.Warning)]
    public void An_Absent_Level_Is_Resolved_In_Order(string result, SarifLevel expected)
        => Assert.Equal(expected, Level(Run(result, ErrorRule)));

    [Theory]
    [InlineData("""[ { "id": "B" } ]""")]
    [InlineData("""[ { "id": "B", "defaultConfiguration": { "enabled": true } } ]""")]
    public void A_Rule_That_Sets_No_Level_Means_Warning(string rules)
        => Assert.Equal(SarifLevel.Warning, Level(Run("""{ "ruleId": "B" }""", rules)));

    [Theory]
    [InlineData("""{ "rule": { "index": 0, "toolComponent": { "index": 1 } } }""")]
    [InlineData("""{ "ruleIndex": 0, "rule": { "toolComponent": { "index": 1 } } }""")]
    [InlineData("""{ "rule": { "index": 0, "toolComponent": { "guid": "22222222-0000-0000-0000-000000000000" } } }""")]
    [InlineData("""{ "ruleId": "X" }""")]
    public void A_Rule_In_An_Extension_Is_Found(string result)
    {
        const string extensions = """
            [ { "name": "empty" },
              { "name": "pack", "guid": "22222222-0000-0000-0000-000000000000", "rules": [ { "id": "X", "defaultConfiguration": { "level": "error" } } ] } ]
            """;
        Assert.Equal(SarifLevel.Error, Level(Run(result, """[ { "id": "A", "defaultConfiguration": { "level": "note" } } ]""", extensions)));
    }

    [Theory]
    [InlineData("""{ "ruleIndex": 1 }""", 1, SarifLevel.Note)]                                         // §3.48.6: a lone invocation is the default
    [InlineData("""{ "ruleIndex": 1, "provenance": { "invocationIndex": 0 } }""", 2, SarifLevel.Note)]
    [InlineData("""{ "ruleIndex": 1 }""", 2, SarifLevel.Error)]                                        // two invocations: unknown which
    [InlineData("""{ "ruleIndex": 1, "provenance": { "invocationIndex": 1 } }""", 2, SarifLevel.Error)] // the other one has no overrides
    [InlineData("""{ "ruleIndex": 0 }""", 1, SarifLevel.Note)]                                         // an override that sets no level
    public void An_Override_Applies_To_Its_Own_Invocation(string result, int invocationCount, SarifLevel expected)
    {
        const string overrides = """
            { "executionSuccessful": true, "ruleConfigurationOverrides": [
              { "descriptor": { "index": 0 }, "configuration": { "enabled": true } },
              { "descriptor": { "index": 1 }, "configuration": { "level": "note" } } ] }
            """;
        var invocations = invocationCount == 1 ? $"[ {overrides} ]" : $$"""[ {{overrides}}, { "executionSuccessful": true } ]""";
        Assert.Equal(expected, Level(Run(result, ErrorRule, invocations: invocations)));
    }

    // ─── round trip ───────────────────────────────────────────────────────

    [Theory]
    [MemberData(nameof(Samples.All), MemberType = typeof(Samples))]
    public void Reading_And_Writing_Keeps_What_Grading_And_Suppression_Need(string name)
    {
        var before = JsonNode.Parse(Samples.Read(name))!["runs"]![0]!;
        var after = JsonNode.Parse(SarifWriter.Serialize(SarifReader.Parse(Samples.Read(name))))!["runs"]![0]!;

        var resultsBefore = before["results"]!.AsArray();
        var resultsAfter = after["results"]!.AsArray();
        Assert.Equal(resultsBefore.Count, resultsAfter.Count);
        for (var i = 0; i < resultsBefore.Count; i++)
            foreach (var member in new[] { "ruleId", "ruleIndex", "rule", "kind", "level", "suppressions" })
                AssertSame(resultsBefore[i]![member], resultsAfter[i]![member], $"results[{i}].{member}");

        var rulesBefore = before["tool"]!["driver"]!["rules"]!.AsArray();
        var rulesAfter = after["tool"]!["driver"]!["rules"]!.AsArray();
        Assert.Equal(rulesBefore.Count, rulesAfter.Count);
        for (var i = 0; i < rulesBefore.Count; i++)
            AssertSame(rulesBefore[i]!["defaultConfiguration"], rulesAfter[i]!["defaultConfiguration"], $"rules[{i}].defaultConfiguration");

        AssertSame(
            before["invocations"]?.AsArray().FirstOrDefault()?["ruleConfigurationOverrides"],
            after["invocations"]?.AsArray().FirstOrDefault()?["ruleConfigurationOverrides"],
            "ruleConfigurationOverrides");
    }

    [Fact]
    public void Every_New_Member_Survives_A_Round_Trip()
    {
        const string json = """
            {
              "$schema": "https://json.schemastore.org/sarif-2.1.0.json",
              "version": "2.1.0",
              "runs": [ {
                "tool": {
                  "driver": { "name": "t", "rules": [ { "id": "R", "defaultConfiguration": {
                    "enabled": false, "level": "error", "rank": 12.5, "parameters": { "maxLength": 120 }, "properties": { "x": "y" } } } ] },
                  "extensions": [ { "name": "pack", "rules": [ { "id": "X" } ] } ]
                },
                "invocations": [ { "executionSuccessful": true, "ruleConfigurationOverrides": [
                  { "descriptor": { "index": 0 }, "configuration": { "level": "note" } } ] } ],
                "results": [
                  { "ruleId": "R", "ruleIndex": 0, "kind": "fail", "message": { "text": "m" }, "provenance": { "invocationIndex": 0 },
                    "suppressions": [ { "kind": "external", "status": "accepted", "guid": "g", "justification": "j",
                      "location": { "physicalLocation": { "artifactLocation": { "uri": "s.json" } } }, "properties": { "by": "me" } } ] },
                  { "ruleId": "X", "rule": { "id": "X", "index": 0, "toolComponent": { "index": 0 } }, "kind": "pass", "message": { "text": "m" }, "suppressions": [] }
                ]
              } ]
            }
            """;

        JsonAssert.Equivalent(json, SarifWriter.Serialize(SarifReader.Parse(json)));
    }

    [Fact]
    public void The_Machine_Details_In_An_Invocation_Are_Not_Written_Back()
    {
        const string json = """
            { "runs": [ { "invocations": [ { "executionSuccessful": true, "commandLine": "scan --token abc", "account": "me", "environmentVariables": { "K": "V" } } ] } ] }
            """;

        var invocation = JsonNode.Parse(SarifWriter.Serialize(SarifReader.Parse(json)))!["runs"]![0]!["invocations"]![0]!.AsObject();

        Assert.Equal(["executionSuccessful"], invocation.Select(p => p.Key));
    }

    private static void AssertSame(JsonNode? expected, JsonNode? actual, string what)
        => Assert.True(JsonNode.DeepEquals(expected, actual), $"{what}: expected {expected?.ToJsonString() ?? "(absent)"}, got {actual?.ToJsonString() ?? "(absent)"}");
}
