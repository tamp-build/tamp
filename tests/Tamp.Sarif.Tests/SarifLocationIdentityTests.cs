using System.Linq;
using Xunit;

namespace Tamp.Sarif.Tests;

/// <summary>
/// #350: what else, next to its uri, says where a finding is. The base of a relative uri (SARIF 2.1.0 §3.4.4, §3.14.14), the
/// container of a nested artifact (§3.24.3), and the run's <c>logicalLocations</c> (§3.33.3).
/// </summary>
public sealed class SarifLocationIdentityTests
{
    private const string App = """{ "uri": "src/app.cs" }""";

    private static string At(string baseId) => $$"""{ "uri": "src/app.cs", "uriBaseId": "{{baseId}}" }""";

    private static string Bases(string members) => $$""" "originalUriBaseIds": { {{members}} }, """;

    private static string Root(string id, string uri) => Bases($$""" "{{id}}": { "uri": "{{uri}}" } """);

    private static SarifLog Physical(string tool, string runMembers, params string[] artifactLocations) =>
        Log(tool, runMembers, artifactLocations.Select(l => $$"""{ "physicalLocation": { "artifactLocation": {{l}}, "region": { "startLine": 10 } } }"""));

    private static SarifLog Logical(string runMembers, params string[] logicalLocations) =>
        Log("scanner", runMembers, logicalLocations.Select(l => $$"""{ "logicalLocations": [{{l}}] }"""));

    private static SarifLog Log(string tool, string runMembers, IEnumerable<string> locations) =>
        SarifReader.Parse($$"""
            { "version": "2.1.0", "runs": [{
              "tool": { "driver": { "name": "{{tool}}" } }, {{runMembers}}
              "results": [{{string.Join(",", locations.Select(l => $$"""{ "ruleId": "R1", "message": { "text": "m" }, "locations": [{{l}}] }"""))}}]
            }] }
            """);

    private static int Merged(params SarifLog[] logs) => SarifMerge.CombineDistinct(logs).Runs.Sum(r => r.Results!.Count);

    // ─── uriBaseId ────────────────────────────────────────────────────────

    [Theory]
    [InlineData("""  "SRCROOT": { "uri": "file:///C:/work/" }, "BUILDROOT": { "uri": "file:///C:/out/" } """)]
    [InlineData("""  "SRCROOT": { "uri": "file:///C:/work/" }, "BUILDROOT": { "description": { "text": "left out" } } """)]
    [InlineData("""  "TOP": { "uri": "file:///C:/" }, "SRCROOT": { "uri": "work/", "uriBaseId": "TOP" }, "BUILDROOT": { "uri": "out/", "uriBaseId": "TOP" } """)]
    [InlineData("""  "TOP": {}, "SRCROOT": { "uri": "work/", "uriBaseId": "TOP" }, "BUILDROOT": { "uri": "out/", "uriBaseId": "TOP" } """)]
    // Not resolvable, but one tool does not give one place two names.
    [InlineData("")]
    [InlineData("""  "SRCROOT": { "uri": "a/", "uriBaseId": "BUILDROOT" }, "BUILDROOT": { "uri": "b/", "uriBaseId": "SRCROOT" } """)]
    [InlineData("""  "SRCROOT": 5, "BUILDROOT": { "uri": 5, "uriBaseId": 5 } """)]
    public void The_Same_Uri_Under_Two_Bases_Of_A_Run_Is_Two_Files(string bases)
    {
        var log = Physical("scanner", Bases(bases), At("SRCROOT"), At("BUILDROOT"));

        Assert.Equal(2, Merged(log));
        Assert.Equal(2, Merged(log, log));
    }

    [Fact]
    public void The_Same_Uri_Under_Two_Roots_Of_Two_Scanners_Is_Two_Files() =>
        Assert.Equal(2, Merged(
            Physical("a", Root("ROOT", "file:///C:/one/"), At("ROOT")),
            Physical("b", Root("ROOT", "file:///C:/two/"), At("ROOT"))));

    // What the documentation tells people to do whose checkouts are at different paths.
    [Fact]
    public void Two_Checkouts_Match_Without_Their_Paths()
    {
        SarifLog[] logs = [Physical("a", Root("ROOT", "file:///C:/one/"), At("ROOT")), Physical("a", Root("ROOT", "file:///home/two/"), At("ROOT"))];
        Assert.Equal(2, Merged(logs));

        foreach (var run in logs.SelectMany(l => l.Runs)) run.AdditionalProperties!.Remove("originalUriBaseIds");
        Assert.Equal(1, Merged(logs));
    }

    [Fact]
    public void A_Path_Below_An_Unknown_Root_Is_Compared_As_Far_As_It_Is_Known()
    {
        static SarifLog Below(string tool, string directory) =>
            Physical(tool, Bases($$""" "TOP": {}, "ROOT": { "uri": "{{directory}}", "uriBaseId": "TOP" } """), At("ROOT"));

        Assert.Equal(2, Merged(Below("a", "api/"), Below("b", "web/")));
        Assert.Equal(2, Merged(Below("a", "api/"), Physical("b", Root("X", "file:///C:/work/web/"), At("X"))));
        Assert.Equal(1, Merged(Below("a", "api/"), Physical("b", Root("X", "file:///C:/work/api/"), At("X"))));
    }

    public static TheoryData<string, string, string> Bases_Of_One_Place => new()
    {
        // This scanner writes no base; the others write one that can be, or cannot be, resolved.
        { "", App, "none" },
        { "", At("%SRCROOT%"), "a name only" },
        { Root("X", "file:///C:/work/my%20app/"), At("X"), "the same uri under another name" },
        { Root("X", "FILE:///c:/work/my app"), At("X"), "the same uri written differently" },
        { Root("X", "file://localhost/C:/work/my%20app/"), At("X"), "the same uri with a host" },
        { Bases(""" "T": { "uri": "file:///C:/work/" }, "X": { "uri": "my%20app/", "uriBaseId": "T" } """), At("X"), "a nested base" },
        { Bases(""" "ROOTPATH": {} """), At("ROOTPATH"), "the same name, its uri left out" },
    };

    [Theory]
    [MemberData(nameof(Bases_Of_One_Place))]
    public void The_Same_File_From_Two_Scanners_Is_One_Finding(string runMembers, string location, string what)
    {
        var trivy = Physical("trivy", Root("ROOTPATH", "file:///C:/work/my%20app/"), At("ROOTPATH"));
        var other = Physical("other", runMembers, location);

        Assert.True(Merged(trivy, other) == 1, what);
        Assert.True(Merged(other, trivy) == 1, what);
        var kept = Assert.Single(SarifMerge.CombineDistinct([trivy, other]).Runs[0].Results!);
        Assert.Equal("other", kept.Properties!.AdditionalProperties![SarifDedup.AlsoReportedByProperty][0].GetString());
    }

    // Names are the tool's own (§3.4.4), so two names from two tools say nothing about the place.
    [Fact]
    public void Two_Names_From_Two_Scanners_Do_Not_Make_Two_Files()
    {
        Assert.Equal(1, Merged(Physical("a", "", At("SRCROOT")), Physical("b", "", At("ROOTPATH"))));
        Assert.Equal(2, Merged(Physical("a", "", At("SRCROOT")), Physical("a", "", At("BUILDROOT"))));
    }

    // It is the file in one of the two roots, or in a third one. Nothing says which.
    [Fact]
    public void A_Uri_Without_A_Base_Is_Not_Put_Into_One_Of_Two_Roots() =>
        Assert.Equal(3, Merged(
            Physical("a", Root("ROOT", "file:///C:/one/"), At("ROOT")),
            Physical("b", Root("ROOT", "file:///C:/two/"), At("ROOT")),
            Physical("c", "", App)));

    // A third scanner that saw the file somewhere else, with another finding, does not undo the match.
    [Fact]
    public void Other_Findings_In_The_File_Have_No_Influence()
    {
        var elsewhere = Physical("c", Root("ROOT", "file:///src/"), At("ROOT"));
        elsewhere = elsewhere with { Runs = [elsewhere.Runs[0] with { Results = [elsewhere.Runs[0].Results![0] with { RuleId = "R2" }] }] };

        Assert.Equal(2, Merged(Physical("a", Root("ROOT", "file:///C:/one/"), At("ROOT")), Physical("b", "", App), elsewhere));
    }

    [Fact]
    public void The_Base_Of_An_Artifact_Counts_For_The_Locations_That_Point_At_It()
    {
        var run = Bases(""" "A": { "uri": "file:///C:/one/" }, "B": { "uri": "file:///C:/two/" } """)
            + $$""" "artifacts": [{ "location": {{At("A")}} }, { "location": {{At("B")}} }], """;

        Assert.Equal(2, Merged(Physical("scanner", run, """{ "index": 0 }""", """{ "index": 1 }""")));
        Assert.Equal(2, Merged(Physical("scanner", run, """{ "uri": "src/app.cs", "index": 0 }""", """{ "uri": "src/app.cs", "index": 1 }""")));
        Assert.Equal(1, Merged(Physical("scanner", run, """{ "index": 1 }""", At("B"))));
    }

    [Fact]
    public void A_Key_Selector_Gets_The_Uri_As_Written_Unless_It_Stands_For_Two_Files()
    {
        static string Uri(SarifResult r) => r.Locations![0].PhysicalLocation!.ArtifactLocation!.Uri;
        List<string> seen = [];
        string Selector(SarifResult r) { seen.Add(Uri(r)); return Uri(r); }

        var one = Physical("a", Root("ROOT", "file:///C:/one/"), At("ROOT"));
        SarifMerge.CombineDistinct([one, Physical("b", "", App)], Selector);
        Assert.All(seen, uri => Assert.Equal("src/app.cs", uri));

        var merged = SarifMerge.CombineDistinct([one, Physical("b", Root("ROOT", "file:///C:/two/"), At("ROOT"))], Selector);
        Assert.Contains("file:///C:/one/src/app.cs", seen);
        Assert.Contains("file:///C:/two/src/app.cs", seen);
        Assert.All(merged.Runs, r => Assert.Equal("src/app.cs", Uri(Assert.Single(r.Results!))));
        Assert.Single(SarifMerge.CombineDistinct([merged], _ => "all").Runs.SelectMany(r => r.Results!));
    }

    // ─── a uri and the index of a nested artifact ─────────────────────────

    private const string TwoArchives = """
        "artifacts": [
          { "location": { "uri": "x.zip" } }, { "location": { "uri": "y.zip" } },
          { "location": { "uri": "a.txt" }, "parentIndex": 0 }, { "location": { "uri": "a.txt" }, "parentIndex": 1 }],
        """;

    [Fact]
    public void The_Same_Path_In_Two_Archives_Is_Two_Files()
    {
        var log = Physical("scanner", TwoArchives, """{ "uri": "a.txt", "index": 2 }""", """{ "uri": "a.txt", "index": 3 }""");

        Assert.Equal(2, Merged(log));
        Assert.Equal(2, Merged(log, log));
    }

    [Fact]
    public void The_Same_File_In_An_Archive_Is_One_Finding()
    {
        const string otherOrder = """
            "originalUriBaseIds": { "ROOT": { "uri": "file:///C:/work/" } },
            "artifacts": [{ "location": { "uri": "a.txt" }, "parentIndex": 1 }, { "location": { "uri": "x.zip", "uriBaseId": "ROOT" } }],
            """;

        Assert.Equal(1, Merged(Physical("scanner", TwoArchives, """{ "uri": "a.txt", "index": 2 }""", """{ "index": 2 }""")));
        Assert.Equal(1, Merged(
            Physical("a", TwoArchives, """{ "uri": "a.txt", "index": 2 }"""),
            Physical("b", otherOrder, """{ "uri": "a.txt", "index": 0 }""")));
    }

    [Theory]
    [InlineData("""[{ "location": { "uri": "a.txt" }, "parentIndex": 9 }, { "location": { "uri": "a.txt" }, "parentIndex": 8 }]""")]
    [InlineData("""[{ "location": { "uri": "a.txt" }, "parentIndex": 1 }, { "location": { "uri": "a.txt" }, "parentIndex": 0 }]""")]
    [InlineData("""[{ "location": { "uri": "a.txt" }, "parentIndex": 2 }, { "location": { "uri": "a.txt" }, "parentIndex": 3 }, {}, 7]""")]
    public void An_Archive_That_Cannot_Be_Named_Is_Known_By_Its_Index(string artifacts) =>
        Assert.Equal(2, Merged(Physical("scanner", $"\"artifacts\": {artifacts},", """{ "uri": "a.txt", "index": 0 }""", """{ "uri": "a.txt", "index": 1 }""")));

    // ─── logicalLocations[].index ─────────────────────────────────────────

    private const string TwoTypes = """
        "logicalLocations": [
          { "name": "f", "fullyQualifiedName": "N.A.f" }, { "name": "f", "fullyQualifiedName": "N.B.f" }, { "name": "top" }],
        """;

    [Theory]
    [InlineData("""{ "index": 0 }""", """{ "index": 1 }""")]
    [InlineData("""{ "name": "f", "index": 0 }""", """{ "name": "f", "index": 1 }""")]
    [InlineData("""{ "index": 0 }""", """{ "index": 7 }""")]
    [InlineData("""{ "index": 7 }""", """{ "index": 8 }""")]
    // The index is wrong for one of them; the names say what is meant.
    [InlineData("""{ "name": "g", "index": 0 }""", """{ "name": "h", "index": 0 }""")]
    public void Two_Logical_Locations_Named_By_Index_Are_Both_Kept(string first, string second) =>
        Assert.Equal(2, Merged(Logical(TwoTypes, first, second)));

    [Theory]
    [InlineData("""{ "index": 1 }""", """{ "index": 1 }""")]
    [InlineData("""{ "index": 1 }""", """{ "fullyQualifiedName": "N.B.f" }""")]
    [InlineData("""{ "index": 1 }""", """{ "name": "f", "fullyQualifiedName": "N.B.f", "index": 1 }""")]
    [InlineData("""{ "index": 2 }""", """{ "name": "top" }""")]
    [InlineData("""{ "index": 7 }""", """{ "index": 7 }""")]
    [InlineData("""{ "index": -1 }""", "{}")]
    public void The_Same_Logical_Location_Is_One_Finding(string first, string second)
    {
        Assert.Equal(1, Merged(Logical(TwoTypes, first, second)));
        Assert.Equal(1, Merged(Logical(TwoTypes, second, first)));
    }

    [Fact]
    public void A_Logical_Index_Belongs_To_Its_Own_Run()
    {
        const string swapped = """ "logicalLocations": [{ "fullyQualifiedName": "N.B.f" }, { "fullyQualifiedName": "N.A.f" }], """;

        Assert.Equal(2, Merged(Logical(TwoTypes, """{ "index": 0 }"""), Logical(swapped, """{ "index": 0 }""")));
        Assert.Equal(1, Merged(Logical(TwoTypes, """{ "index": 0 }"""), Logical(swapped, """{ "index": 1 }""")));
        Assert.Equal(2, Merged(Logical("", """{ "index": 0 }"""), Logical("", """{ "index": 0 }""")));
    }

    // §3.33.5: a nested one SHOULD have a fullyQualifiedName. Without it, the parents tell two of one name apart.
    [Fact]
    public void A_Nested_Name_Is_Read_With_Its_Parents()
    {
        const string nested = """
            "logicalLocations": [
              { "name": "f", "parentIndex": 2 }, { "name": "f", "parentIndex": 3 }, { "name": "A" }, { "name": "B" },
              { "name": "f", "parentIndex": 5 }, { "name": "f", "parentIndex": 4 }],
            """;

        Assert.Equal(2, Merged(Logical(nested, """{ "index": 0 }""", """{ "index": 1 }""", """{ "name": "f", "parentIndex": 3 }""")));
        Assert.Equal(2, Merged(Logical(nested, """{ "index": 0 }""", """{ "index": 1 }"""), Logical(nested, """{ "index": 1 }""")));
        Assert.Equal(2, Merged(Logical(nested, """{ "index": 4 }""", """{ "index": 5 }""")));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("[7, null]")]
    [InlineData("""[{ "name": 5 }, { "fullyQualifiedName": "", "parentIndex": "x" }]""")]
    public void Unreadable_Logical_Locations_Are_Known_By_Their_Index(string cached) =>
        Assert.Equal(2, Merged(Logical($"\"logicalLocations\": {cached},", """{ "index": 0 }""", """{ "index": 1 }""")));

    [Fact]
    public void The_Default_Key_Alone_Tells_Two_Logical_Indexes_Apart()
    {
        var results = Logical(TwoTypes, """{ "index": 0 }""", """{ "index": 1 }""").Runs[0].Results!;

        Assert.NotEqual(SarifDedup.DefaultKey(results[0]), SarifDedup.DefaultKey(results[1]));
    }

    [Fact]
    public void The_Merged_Log_Has_The_Logical_Locations_As_The_Scanner_Wrote_Them() =>
        Assert.Null(SarifMerge.CombineDistinct([Logical(TwoTypes, """{ "index": 1 }""")]).Runs[0].Results![0].Locations![0].LogicalLocations![0].Name);

    // ─── what scanners really write ───────────────────────────────────────

    /// <summary>Each captured report, read again as if other tools had found the same things and written the location their way.</summary>
    [Theory]
    [MemberData(nameof(Samples.All), MemberType = typeof(Samples))]
    public void Other_Scanners_That_Find_The_Same_Add_Nothing_To_A_Real_Report(string sample)
    {
        var report = SarifReader.Parse(Samples.Read(sample));
        var alone = Merged(report);

        Assert.Equal(alone, Merged(report, Rebased(report, "no-base", null)));
        Assert.Equal(alone, Merged(report, Rebased(report, "opengrep-like", "%SRCROOT%")));
        Assert.Equal(alone, Merged(report, Rebased(report, "no-base", null), Rebased(report, "opengrep-like", "%SRCROOT%"), report));
    }

    /// <summary>The report as a tool writes it that gives <paramref name="baseId"/> (or none) and never says where it is.</summary>
    private static SarifLog Rebased(SarifLog report, string tool, string? baseId) => report with
    {
        Runs = [.. report.Runs.Select(run => new SarifRun
        {
            Tool = new SarifTool { Driver = new SarifToolComponent { Name = tool } },
            Results = [.. run.Results!.Select(r => r with { Locations = [.. r.Locations!.Select(l => l with
            {
                PhysicalLocation = l.PhysicalLocation! with
                {
                    ArtifactLocation = new SarifArtifactLocation { Uri = l.PhysicalLocation.ArtifactLocation!.Uri, UriBaseId = baseId },
                },
            })] })],
        })],
    };
}
