using Xunit;

namespace Tamp.Sarif.Tests;

public class SarifMergeTests
{
    [Fact]
    public void Combine_Empty_Returns_Defaults()
    {
        var merged = SarifMerge.Combine([]);

        Assert.Equal("2.1.0", merged.Version);
        Assert.Equal("https://json.schemastore.org/sarif-2.1.0.json", merged.Schema);
        Assert.Empty(merged.Runs);
    }

    [Fact]
    public void Combine_Preserves_All_Runs_From_All_Inputs()
    {
        Bogus.Randomizer.Seed = new Random(99);
        var logs = Enumerable.Range(0, 3).Select(_ => SarifFakers.Log().Generate()).ToList();
        var totalRuns = logs.Sum(l => l.Runs.Count);

        var merged = SarifMerge.Combine(logs);

        Assert.Equal(totalRuns, merged.Runs.Count);
    }

    [Fact]
    public void Combine_Preserves_Each_Input_Run_Identity()
    {
        var logA = new SarifLog { Runs = [new SarifRun { Tool = new SarifTool { Driver = new SarifToolComponent { Name = "opengrep" } } }] };
        var logB = new SarifLog { Runs = [new SarifRun { Tool = new SarifTool { Driver = new SarifToolComponent { Name = "trivy" } } }] };

        var merged = SarifMerge.Combine([logA, logB]);

        Assert.Collection(merged.Runs,
            r => Assert.Equal("opengrep", r.Tool.Driver.Name),
            r => Assert.Equal("trivy", r.Tool.Driver.Name));
    }

    [Fact]
    public void Combine_Uses_First_Non_Empty_Version_And_Schema()
    {
        var a = new SarifLog { Version = "", Schema = null };
        var b = new SarifLog { Version = "2.1.0", Schema = "https://b.example/sarif.json" };
        var c = new SarifLog { Version = "9.9.9", Schema = "https://c.example/sarif.json" };

        var merged = SarifMerge.Combine([a, b, c]);

        Assert.Equal("2.1.0", merged.Version);
        Assert.Equal("https://b.example/sarif.json", merged.Schema);
    }

    [Fact]
    public void Combine_Skips_Null_Logs_In_Sequence()
    {
        var real = new SarifLog { Runs = [new SarifRun { Tool = new SarifTool { Driver = new SarifToolComponent { Name = "x" } } }] };

        var merged = SarifMerge.Combine([null!, real, null!]);

        Assert.Single(merged.Runs);
        Assert.Equal("x", merged.Runs[0].Tool.Driver.Name);
    }

    [Fact]
    public void Combine_Throws_On_Null_Input_Sequence()
    {
        Assert.Throws<ArgumentNullException>(() => SarifMerge.Combine(null!));
    }

    private static SarifLog WithProperties(string? bag) =>
        SarifReader.Parse($$"""{ "version": "2.1.0", "runs": []{{(bag is null ? "" : $", \"properties\": {bag}")}} }""");

    /// <summary>#332: the property bag of a log itself was lost in a merge.</summary>
    [Fact]
    public void Combine_Keeps_The_Property_Bags_Of_The_Logs()
    {
        var merged = SarifMerge.Combine([
            WithProperties(null),
            WithProperties("""{ "tags": ["a", "b"], "scanId": 1, "only": { "first": true } }"""),
            WithProperties("""{ "tags": ["b", "c"], "scanId": 2, "other": null }"""),
        ]);

        var bag = System.Text.Json.Nodes.JsonNode.Parse(SarifWriter.Serialize(merged))!["properties"]!.ToJsonString();
        JsonAssert.Equivalent("""{ "tags": ["a", "b", "c"], "scanId": 1, "only": { "first": true }, "other": null }""", bag);
    }

    [Theory]
    [InlineData("""{ "tags": "text" }""")]
    [InlineData("""{ "tags": ["a"], "scanId": 1 }""")]
    [InlineData("{}")]
    public void Combine_Of_A_Log_With_One_Without_Properties_Keeps_The_Bag_As_It_Is(string bag)
    {
        var merged = System.Text.Json.Nodes.JsonNode.Parse(SarifWriter.Serialize(SarifMerge.CombineDistinct([WithProperties(bag), WithProperties(null)])))!;
        JsonAssert.Equivalent(bag, merged["properties"]!.ToJsonString());
    }

    [Fact]
    public void Combine_Of_Logs_Without_Properties_Adds_None() =>
        Assert.DoesNotContain("properties", SarifWriter.Serialize(SarifMerge.Combine([WithProperties(null), WithProperties("7")])));

    [Fact]
    public void Combine_Keeps_The_First_Tags_When_One_Of_Them_Is_No_List()
    {
        var merged = SarifMerge.Combine([WithProperties("""{ "tags": "text" }"""), WithProperties("""{ "tags": ["a"] }""")]);
        Assert.Equal("text", merged.AdditionalProperties!["properties"].GetProperty("tags").GetString());
    }
}
