using System.Text.Json;
using Xunit;

namespace Tamp.Sarif.Tests;

/// <summary>tamp#249: a result the developer suppressed is not a finding (SARIF 2.1.0 §3.27.23).</summary>
public class SarifSuppressionTests
{
    [Fact]
    public void A_Nosemgrep_Comment_Suppresses_One_OpenGrep_Result()
    {
        var results = SarifReader.Parse(Samples.OpenGrep).Runs[0].Results!;

        Assert.Equal([false, true, false, false], results.Select(r => r.IsSuppressed));
    }

    [Fact]
    public void A_Pragma_And_A_SuppressMessage_Attribute_Suppress_Roslyn_Results()
    {
        var results = SarifReader.Parse(Samples.Roslyn).Runs[0].Results!;

        Assert.Equal([false, true, true], results.Select(r => r.IsSuppressed));
        Assert.Equal("Kept as an instance member for binary compatibility.", results[2].Suppressions![0].Justification);
    }

    [Theory]
    [InlineData("null", false)]                                                     // no information
    [InlineData("[]", false)]                                                       // looked, none
    [InlineData("""[{ "kind": "inSource" }]""", true)]
    [InlineData("""[{ "kind": "external", "status": "accepted" }]""", true)]
    [InlineData("""[{ "kind": "external", "status": "underReview" }]""", false)]
    [InlineData("""[{ "kind": "external", "status": "rejected" }]""", false)]
    [InlineData("""[{ "kind": "inSource" }, { "kind": "external", "status": "rejected" }]""", false)]
    public void The_Status_Of_Every_Entry_Decides(string suppressions, bool expected)
    {
        var log = SarifReader.Parse($$"""{ "runs": [ { "results": [ { "ruleId": "R", "suppressions": {{suppressions}} } ] } ] }""");

        Assert.Equal(expected, log.Runs[0].Results![0].IsSuppressed);
        Assert.DoesNotContain("isSuppressed", SarifWriter.Serialize(log), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Diagnostics_Use_The_Effective_Level_And_Leave_Out_Suppressed_Results()
    {
        var payloads = SarifDiagnostics.Map(SarifReader.Parse(Samples.OpenGrep));

        Assert.Equal(
            [("demo-md5", "error"), ("demo-console", "note"), ("demo-random", "warning")],
            payloads.Select(p => (p.RuleId, p.Level)));
    }

    // ─── merging ──────────────────────────────────────────────────────────

    private static readonly IReadOnlyList<SarifSuppression> InSource = [new() { Kind = "inSource" }];

    private static SarifLog Log(string tool, string message, IReadOnlyList<SarifSuppression>? suppressions) => new()
    {
        Runs =
        [
            new SarifRun
            {
                Tool = new SarifTool { Driver = new SarifToolComponent { Name = tool } },
                Results = [new SarifResult { RuleId = "R", Message = new SarifMessage { Text = message }, Suppressions = suppressions }],
            },
        ],
    };

    private static SarifResult Survivor(params SarifLog[] logs)
        => Assert.Single(SarifMerge.CombineDistinct(logs).Runs.SelectMany(r => r.Results!));

    [Fact]
    public void An_Active_Copy_Is_Never_Dropped_In_Favour_Of_A_Suppressed_One()
    {
        // Suppressed under #if NET10_0, live under net11.0: still a live finding.
        Assert.Equal("live", Survivor(Log("roslyn", "quiet", InSource), Log("roslyn", "live", null)).Message.Text);
        Assert.Equal("live", Survivor(Log("roslyn", "live", null), Log("roslyn", "quiet", InSource)).Message.Text);
        Assert.Equal("first live", Survivor(Log("a", "quiet", InSource), Log("a", "first live", null), Log("a", "second live", null)).Message.Text);
    }

    [Fact]
    public void Copies_That_Are_All_Suppressed_Stay_Suppressed()
        => Assert.True(Survivor(Log("roslyn", "one", InSource), Log("roslyn", "two", InSource)).IsSuppressed);

    [Fact]
    public void Corroboration_Names_The_Suppressed_Tool_When_The_Active_Copy_Wins()
    {
        var survivor = Survivor(Log("first", "quiet", InSource), Log("second", "live", null));

        var recorded = survivor.Properties!.AdditionalProperties![SarifDedup.AlsoReportedByProperty];
        Assert.Equal(["first"], recorded.EnumerateArray().Select(e => e.GetString()));
    }
}
