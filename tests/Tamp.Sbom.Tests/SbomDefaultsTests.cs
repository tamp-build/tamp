using Xunit;

namespace Tamp.Sbom.Tests;

/// <summary>
/// tamp#253: what a BOM does not say reads the same on every target framework, and is not made up on the way out.
/// Before .NET 11 the JSON source generator overwrote a property's initial value with <c>default(T)</c>, so an absent
/// <c>analysis.state</c> was <see cref="CycloneDxVexState.Resolved"/>. See <c>SarifDefaultsTests</c>.
/// </summary>
public sealed class SbomDefaultsTests
{
    private const string Undecided = """
        { "bomFormat": "CycloneDX", "specVersion": "1.6",
          "vulnerabilities": [ { "ratings": [ { "score": 7.5 } ], "analysis": { "detail": "under review" } } ] }
        """;

    [Fact]
    public void A_State_Nobody_Gave_Is_Not_Resolved_And_Can_Be_Told_From_One_That_Was()
    {
        var absent = SbomReader.Parse(Undecided).Vulnerabilities![0].Analysis!;
        var given = SbomReader.Parse(Undecided.Replace("\"detail\"", "\"state\": \"resolved\", \"detail\"", StringComparison.Ordinal)).Vulnerabilities![0].Analysis!;

        Assert.Equal(CycloneDxVexState.InTriage, absent.State);
        Assert.Null(absent.StateRaw);
        Assert.Equal(CycloneDxVexState.Resolved, given.State);
        Assert.Equal(CycloneDxVexState.Resolved, given.StateRaw);
    }

    [Fact]
    public void Absent_State_Severity_And_Id_Stay_Absent_When_Written() =>
        JsonAssert.Equivalent(Undecided, SbomWriter.Serialize(SbomReader.Parse(Undecided)));

    [Fact]
    public void A_Rating_Without_A_Severity_Is_Unknown()
    {
        var rating = SbomReader.Parse(Undecided).Vulnerabilities![0].Ratings![0];

        Assert.Equal(CycloneDxSeverity.Unknown, rating.Severity);
        Assert.Null(rating.SeverityRaw);
    }

    [Fact]
    public void State_And_Severity_Set_In_Code_Are_Written()
    {
        var bom = new CycloneDxBom
        {
            Vulnerabilities =
            [
                new()
                {
                    Id = "CVE-1",
                    Ratings = [new() { Severity = CycloneDxSeverity.Unknown }],
                    Analysis = new() { State = CycloneDxVexState.InTriage },
                },
            ],
        };

        JsonAssert.Equivalent("""
            { "bomFormat": "CycloneDX", "specVersion": "1.6",
              "vulnerabilities": [ { "id": "CVE-1", "ratings": [ { "severity": "unknown" } ], "analysis": { "state": "in_triage" } } ] }
            """, SbomWriter.Serialize(bom));
    }

    [Fact]
    public void Text_That_Is_Not_There_Is_The_Declared_Default_And_Never_Null()
    {
        var bom = SbomReader.Parse("""
            { "components": [ { "hashes": [ {} ] } ], "dependencies": [ {} ], "properties": [ {} ], "vulnerabilities": [ { "affects": [ {} ] } ] }
            """);

        Assert.Equal("CycloneDX", bom.BomFormat);
        Assert.Equal("1.6", bom.SpecVersion);
        Assert.Equal("library", bom.Components![0].Type);
        Assert.Equal("", bom.Components[0].Name);
        Assert.Equal("", bom.Components[0].Hashes![0].Alg);
        Assert.Equal("", bom.Components[0].Hashes![0].Content);
        Assert.Equal("", bom.Dependencies![0].Ref);
        Assert.Equal("", bom.Properties![0].Name);
        Assert.Equal("", bom.Vulnerabilities![0].Id);
        Assert.Equal("", bom.Vulnerabilities[0].Affects![0].Ref);
    }
}
