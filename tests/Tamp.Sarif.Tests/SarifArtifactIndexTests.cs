using System.Linq;
using Xunit;

namespace Tamp.Sarif.Tests;

/// <summary>
/// #343: a location may name its file only by <c>artifactLocation.index</c>, a position in the run's <c>artifacts</c>
/// (SARIF 2.1.0 §3.4.5). Reading only its <c>uri</c> made findings in different files look like one.
/// </summary>
public sealed class SarifArtifactIndexTests
{
    private const string TwoFiles = """[{ "location": { "uri": "src/A.cs" } }, { "location": { "uri": "src/B.cs" } }]""";

    private static SarifLog Log(string artifacts, params string[] artifactLocations) =>
        SarifReader.Parse($$"""
            { "version": "2.1.0", "runs": [{
              "tool": { "driver": { "name": "scanner" } },
              "artifacts": {{artifacts}},
              "results": [{{string.Join(",", artifactLocations.Select(l => $$"""
                { "ruleId": "R1", "message": { "text": "m" }, "locations": [{ "physicalLocation": {
                  "artifactLocation": {{l}}, "region": { "startLine": 7, "startColumn": 3 } } }] }
                """))}}]
            }] }
            """);

    private static int Merged(params SarifLog[] logs) => SarifMerge.CombineDistinct(logs).Runs.Sum(r => r.Results!.Count);

    [Fact]
    public void Findings_In_Different_Files_Named_By_Index_Are_Both_Kept() =>
        Assert.Equal(2, Merged(Log(TwoFiles, """{ "index": 0 }""", """{ "index": 1 }""")));

    // Tamp before #342 added the empty uri itself.
    [Fact]
    public void An_Empty_Uri_Does_Not_Hide_The_Index() =>
        Assert.Equal(2, Merged(Log(TwoFiles, """{ "uri": "", "index": 0 }""", """{ "uri": "", "index": 1 }""")));

    [Fact]
    public void The_Same_File_Named_By_Index_Is_One_Finding() =>
        Assert.Equal(1, Merged(Log(TwoFiles, """{ "index": 1 }""", """{ "index": 1 }""")));

    [Theory]
    [InlineData("""{ "uri": "src/B.cs" }""")]
    [InlineData("""{ "uri": "src/B.cs", "index": 1 }""")]
    public void A_Uri_And_An_Index_Of_The_Same_File_Are_One_Finding(string withUri)
    {
        Assert.Equal(1, Merged(Log(TwoFiles, withUri, """{ "index": 1 }""")));
        Assert.Equal(1, Merged(Log(TwoFiles, """{ "index": 1 }""", withUri)));
    }

    [Fact]
    public void An_Index_Belongs_To_Its_Own_Run()
    {
        const string swapped = """[{ "location": { "uri": "src/B.cs" } }, { "location": { "uri": "src/A.cs" } }]""";

        Assert.Equal(2, Merged(Log(TwoFiles, """{ "index": 0 }"""), Log(swapped, """{ "index": 0 }""")));
        Assert.Equal(1, Merged(Log(TwoFiles, """{ "index": 0 }"""), Log(swapped, """{ "index": 1 }""")));
    }

    /// <summary>What the index points at names no file: the index tells files of one run apart, and says nothing across runs.</summary>
    [Theory]
    [InlineData("""[{ "offset": 10 }, { "offset": 90 }]""")]
    [InlineData("""[{ "location": {} }, { "location": { "uri": "" } }]""")]
    [InlineData("""[{ "location": { "uri": 5 } }, 7]""")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{}")]
    // Paths inside two archives: the same path is not the same file.
    [InlineData("""[{ "location": { "uri": "/a.txt" }, "parentIndex": 2 }, { "location": { "uri": "/a.txt" }, "parentIndex": 3 }, { "location": { "uri": "x.zip" } }, { "location": { "uri": "y.zip" } }]""")]
    public void An_Index_That_Leads_To_No_Uri_Identifies_The_File_Within_Its_Run(string artifacts)
    {
        var log = Log(artifacts, """{ "index": 0 }""", """{ "index": 1 }""", """{ "index": 1 }""");

        Assert.Equal(2, Merged(log));
        Assert.Equal(4, Merged(log, log));
    }

    [Theory]
    [InlineData("2147483647")]
    [InlineData("99999999999")]
    [InlineData("-1")]
    [InlineData("-7")]
    [InlineData("1.5")]
    [InlineData("\"1\"")]
    [InlineData("null")]
    public void An_Index_That_Is_No_Position_Does_Not_Throw(string index)
    {
        var log = Log(TwoFiles, $$"""{ "index": {{index}} }""", """{ "index": 0 }""");

        Assert.Equal(2, Merged(log));
        Assert.Equal(2, SarifDiagnostics.Map(log).Count);
    }

    [Fact]
    public void A_Key_Selector_Sees_The_File_The_Index_Names()
    {
        var log = Log(TwoFiles, """{ "index": 0 }""", """{ "index": 1 }""", """{ "uri": "src/A.cs" }""", """{ "uri": "src/B.cs" }""");

        Assert.Equal(2, SarifMerge.CombineDistinct([log], r => SarifDedup.DefaultKey(r) + "|mine").Runs[0].Results!.Count);
        Assert.Equal(2, SarifMerge.CombineDistinct([log], r => r.Locations![0].PhysicalLocation!.ArtifactLocation!.Uri).Runs[0].Results!.Count);
    }

    [Fact]
    public void The_Merged_Log_Has_The_Locations_As_The_Scanner_Wrote_Them()
    {
        var merged = SarifMerge.CombineDistinct([Log(TwoFiles, """{ "index": 1 }""", """{ "index": 9 }""")]);

        Assert.All(merged.Runs[0].Results!, r => Assert.Null(r.Locations![0].PhysicalLocation!.ArtifactLocation!.UriRaw));
    }

    [Fact]
    public void The_Default_Key_Alone_Tells_Two_Indexes_Apart()
    {
        var results = Log(TwoFiles, """{ "index": 0 }""", """{ "index": 1 }""").Runs[0].Results!;

        Assert.NotEqual(SarifDedup.DefaultKey(results[0]), SarifDedup.DefaultKey(results[1]));
    }

    [Fact]
    public void A_Diagnostic_Has_The_File_The_Index_Names()
    {
        var diagnostics = SarifDiagnostics.Map(Log(TwoFiles, """{ "index": 1 }""", """{ "uri": "src/A.cs" }""", """{ "index": 9 }"""));

        Assert.Equal(["src/B.cs", "src/A.cs", null], diagnostics.Select(d => d.Location?.File));
        Assert.Equal(7, diagnostics[0].Location!.Line);
    }
}
