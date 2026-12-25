using System.IO;
using System.Text.Json;
using Xunit;

namespace Tamp.Core.Tests;

/// <summary>
/// Tests for the #22 introspection JSON the MCP control surface consumes: the target
/// catalog (`--list --format json`) now carries `produces` + `capability`, and
/// `--plan --format json` emits the resolved execution order.
/// </summary>
[Collection(nameof(ConsoleCaptureCollection))]
public sealed class McpIntrospectionJsonTests
{
    private sealed class TB : TampBuild
    {
        public Target Restore => _ => _.Executes(() => { });
        public Target Pack => _ => _
            .DependsOn(nameof(Restore))
            .Produces("artifacts/*.nupkg")
            .Capability(CapabilityTier.SideEffectful)
            .Executes(() => { });
    }

    private static string CapturedStdout(string[] args)
    {
        var stdout = new StringWriter();
        var prev = Console.Out;
        Console.SetOut(stdout);
        try { TampBuild.Execute<TB>(args); return stdout.ToString(); }
        finally { Console.SetOut(prev); }
    }

    private static JsonElement ParseObject(string text)
    {
        foreach (var line in text.Split('\n'))
        {
            var t = line.Trim();
            if (t.StartsWith('{')) { /* first { starts the doc */ }
        }
        var start = text.IndexOf('{');
        return JsonDocument.Parse(text[start..]).RootElement;
    }

    [Fact]
    public void Catalog_Json_Includes_Produces_And_Capability()
    {
        var root = ParseObject(CapturedStdout(new[] { "--list", "--format", "json" }));
        var pack = root.GetProperty("targets").EnumerateArray().Single(t => t.GetProperty("name").GetString() == "Pack");
        Assert.Equal("artifacts/*.nupkg", pack.GetProperty("produces")[0].GetString());
        Assert.Equal("SideEffectful", pack.GetProperty("capability").GetString());
        Assert.Equal("Restore", pack.GetProperty("depends_on")[0].GetString());
    }

    [Fact]
    public void Plan_Json_Emits_Execution_Order_With_Capability()
    {
        var root = ParseObject(CapturedStdout(new[] { "Pack", "--plan", "--format", "json" }));
        var order = root.GetProperty("order").EnumerateArray().Select(s => s.GetProperty("name").GetString()!).ToList();
        Assert.Equal(new[] { "Restore", "Pack" }, order);   // dependency ordered
        var pack = root.GetProperty("order").EnumerateArray().Single(s => s.GetProperty("name").GetString() == "Pack");
        Assert.Equal("SideEffectful", pack.GetProperty("capability").GetString());
        Assert.Equal("Pack", root.GetProperty("roots")[0].GetString());
        Assert.All(root.GetProperty("order").EnumerateArray(), s => Assert.False(s.TryGetProperty("skipped", out _), s.ToString()));
    }

    [Fact]
    public void Plan_Json_Marks_Targets_Outside_The_From_Slice()   // #305
    {
        var root = ParseObject(CapturedStdout(new[] { "--from", "Pack", "--plan", "--format", "json" }));
        var steps = root.GetProperty("order").EnumerateArray().ToDictionary(s => s.GetProperty("name").GetString()!);
        Assert.Equal(new[] { "Restore", "Pack" }, steps.Keys);   // still listed: the field is an addition
        Assert.Equal("assumed satisfied (outside --from slice)", steps["Restore"].GetProperty("skipped").GetString());
        Assert.False(steps["Pack"].TryGetProperty("skipped", out _), steps["Pack"].ToString());
    }

    [Theory]   // #317
    [InlineData("skipped by --skip", "Pack", "--skip", "Restore", "--plan", "--format", "json")]
    [InlineData("skipped by --skip-deps", "Pack", "--skip-deps", "--plan", "--format", "json")]
    public void Plan_Json_Marks_Targets_The_User_Skips(string reason, params string[] args)
    {
        var steps = ParseObject(CapturedStdout(args)).GetProperty("order").EnumerateArray().ToDictionary(s => s.GetProperty("name").GetString()!);
        Assert.Equal(new[] { "Restore", "Pack" }, steps.Keys);
        Assert.Equal(reason, steps["Restore"].GetProperty("skipped").GetString());
        Assert.False(steps["Pack"].TryGetProperty("skipped", out _), steps["Pack"].ToString());
    }
}
