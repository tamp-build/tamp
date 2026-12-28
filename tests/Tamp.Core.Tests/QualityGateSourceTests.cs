using System.Text.Json;
using FindingsIngest;
using Xunit;

namespace Tamp.Core.Tests;

/// <summary>
/// tamp-conformance#60: the quality-gate verdict that tools/findings-ingest posts names the Sonar server and project
/// it came from.
/// </summary>
public sealed class QualityGateSourceTests
{
    [Theory]
    [InlineData("https://sonarcloud.io", "tamp-build_tamp", "sonarcloud:tamp-build_tamp")]
    [InlineData("https://SonarCloud.io/", "tamp-build_tamp", "sonarcloud:tamp-build_tamp")]
    [InlineData("https://sonar.example.com/sonar/", "k", "sonarqube:sonar.example.com:k")]
    [InlineData("http://sonar.example.com:9000", "k", "sonarqube:sonar.example.com:9000:k")]
    [InlineData("https://someuser:pw@sonar.example.com", "k", "sonarqube:sonar.example.com:k")]
    [InlineData("https://sonarcloud.io.example.com", "k", "sonarqube:sonarcloud.io.example.com:k")]
    [InlineData("not a url", "k", "sonarqube:k")]
    public void The_Source_Names_The_Server_And_The_Project(string sonarUrl, string projectKey, string expected)
        => Assert.Equal(expected, QualityGateSource.For(sonarUrl, projectKey));

    [Fact]
    public void A_Source_Is_Cut_To_What_Findings_Can_Store()
    {
        var source = QualityGateSource.For("https://sonarcloud.io", new string('k', 400));

        Assert.Equal("sonarcloud:" + new string('k', 245), source);
    }

    [Fact]
    public void A_Body_Without_A_Source_Gets_One_And_Keeps_The_Rest()
    {
        const string body = """{"commitSha":"abc","status":"pass","conditions":[{"metric":"coverage","threshold":"80.0","actual":"88.9"}],"analysisId":null,"measures":{"coverage":88.9}}""";

        using var json = JsonDocument.Parse(QualityGateSource.AddTo(body, "sonarcloud:k"));

        var root = json.RootElement;
        Assert.Equal("sonarcloud:k", root.GetProperty("source").GetString());
        Assert.Equal("abc", root.GetProperty("commitSha").GetString());
        Assert.Equal("pass", root.GetProperty("status").GetString());
        Assert.Equal("80.0", root.GetProperty("conditions")[0].GetProperty("threshold").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("analysisId").ValueKind);
        Assert.Equal("88.9", root.GetProperty("measures").GetProperty("coverage").GetRawText());
    }

    [Theory]
    [InlineData("""{"status":"pass","source":null}""")]
    [InlineData("""{"status":"pass","source":""}""")]
    public void A_Body_With_An_Empty_Source_Gets_One(string body)
    {
        using var json = JsonDocument.Parse(QualityGateSource.AddTo(body, "sonarcloud:k"));

        Assert.Equal("sonarcloud:k", json.RootElement.GetProperty("source").GetString());
    }

    [Fact]
    public void A_Source_The_Body_Already_Names_Is_Kept()
    {
        const string body = """{"status":"pass","source":"sonarqube:sonar.example.com:k"}""";

        Assert.Equal(body, QualityGateSource.AddTo(body, "sonarcloud:k"));
    }
}
