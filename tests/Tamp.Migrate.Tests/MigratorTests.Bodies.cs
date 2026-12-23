using Tamp.Migrate.Report;
using Xunit;

namespace Tamp.Migrate.Tests;

// tamp-build/tamp#280: Tamp runs a target's bodies by kind, and records outputs under the root only.
public sealed partial class MigratorTests
{
    private const string Order = "target_dsl.executes-order";
    private const string OutsideRoot = "target_dsl.produces-outside-root";

    [Theory]
    [InlineData("_.Executes(() => DotNetBuild(s => s.SetProjectFile(\"a\"))).Executes(() => { Use(); })")]
    [InlineData("_.Executes(() => DotNetBuild(s => s.SetProjectFile(\"a\")), () => { Use(); })")]
    [InlineData("_.Executes(() => { return DotNetBuild(s => s.SetProjectFile(\"a\")); }).Description(\"d\").Executes(() => Use())")]
    [InlineData("_.Executes(() => { Use(); }).Executes(() => DotNetBuild(s => s.SetProjectFile(\"a\"))).Executes(Use)")]
    [InlineData("_.Executes(async () => { await Wait(); }).Executes(() => { Use(); })")]
    [InlineData("_.Executes(() => Wait()).Executes(() => { Use(); })")]
    [InlineData("_.Executes(() => DotNetBuild(s => s.SetProjectFile(\"a\"))).Executes(async () => { await Wait(); })")]
    [InlineData("_.Executes(Compile).Executes(() => { Use(); })")]
    [InlineData("{ _.Executes(() => DotNetBuild(s => s.SetProjectFile(\"a\"))); if (IsLocalBuild) _.Executes(() => { Use(); }); return _; }")]
    public void Bodies_Tamp_Runs_In_Another_Order_Are_Marked(string definition)
    {
        var (output, report) = Run(Bodies(definition));

        var site = Assert.Single(report.Sites, s => s.RuleId == Order);
        Assert.Equal((Outcome.Manual, Mapping.Rule(Order).Marker), (site.Outcome, site.Marker));
        Assert.Equal(output, Run(output).Output);
        // Settled, once nothing of NUKE's is left (a call in a `return` isn't ported by the rewriter, so its using stays).
        if (!output.Contains("Nuke.", StringComparison.Ordinal)) Assert.DoesNotContain(Run(WithoutMarkers(output)).Report.Markers, m => m.RuleId == Order);
    }

    [Theory]
    [InlineData("_.Executes(() => DotNetBuild(s => s.SetProjectFile(\"a\")))")]
    [InlineData("_.Executes(() => { Use(); }).Executes(() => DotNetBuild(s => s.SetProjectFile(\"a\")))")]
    [InlineData("_.Executes(() => { Use(); }).Executes(async () => { await Wait(); }).Executes(() => DotNetBuild(s => s.SetProjectFile(\"a\")))")]
    [InlineData("_.Executes(() => DotNetBuild(s => s.SetProjectFile(\"a\"))).Executes(() => DotNetBuild(s => s.SetProjectFile(\"b\")))")]
    [InlineData("_.Executes(() => { DotNetBuild(s => s.SetProjectFile(\"a\")); }).Executes(() => { Use(); })")] // a statement: code, run in place
    [InlineData("_.Executes(() => { Use(); }).Executes(() => Use())")]
    [InlineData("{ if (IsLocalBuild) return _.Executes(() => DotNetBuild(s => s.SetProjectFile(\"a\"))); return _.Executes(() => { Use(); }); }")]
    [InlineData("IsLocalBuild ? _.Executes(() => DotNetBuild(s => s.SetProjectFile(\"a\"))) : _.Executes(() => { Use(); })")]
    public void Bodies_That_Keep_Their_Order_Are_Not(string definition) =>
        Assert.DoesNotContain(Run(Bodies(definition)).Report.Sites, s => s.RuleId == Order);

    private static string Bodies(string definition) => NukeDotNetHeader
        + $"    Target A => _ => {definition};\n    void Use() {{ }}\n    Task Wait() => Task.CompletedTask;\n    CommandPlan Compile() => null;\n}}\n";

    // What the marker says, asked of the executor.
    private sealed class Mixed : TampBuild
    {
        public static readonly List<string> Ran = [];
        public Target Go => _ => _
            .Executes(async () => { await Task.Yield(); Ran.Add("async"); })
            .Executes(() => { Ran.Add("code"); });
    }

    [Fact]
    public void Tamp_Runs_Plain_Code_First()
    {
        Assert.Equal(0, TampBuild.Execute<Mixed>(["Go"]));
        Assert.Equal(["code", "async"], Mixed.Ran);
    }

    [Theory]
    [InlineData("RootDirectory.Parent / \"out\" / \"*.zip\"", true)]
    [InlineData("RootDirectory / \"..\" / \"out\" / \"*.zip\"", true)]
    [InlineData("RootDirectory / \"a/../../out\"", true)]
    [InlineData("(AbsolutePath)Path.GetTempPath() / \"x\"", true)]
    [InlineData("RootDirectory / \"a\" / \"..\" / \"out\"", false)]
    [InlineData("RootDirectory / \"out\" / \"*.zip\"", false)]
    [InlineData("OutputDirectory / \"*.zip\"", false)]
    [InlineData("RootDirectory / Name / \"..\" / \"..\"", false)]
    [InlineData("\"out/*.zip\"", false)]
    public void Produces_Is_Marked_Only_Where_It_Is_Plainly_Outside_The_Root(string path, bool outside)
    {
        var (output, report) = Run(NukeHeader + $"    Target A => _ => _.Produces({path});\n}}\n");

        Assert.Contains($".Produces({path});", output, StringComparison.Ordinal);
        Assert.Equal(outside, report.Sites.Any(s => s.RuleId == OutsideRoot));
        Assert.Equal(!outside, report.Sites.Any(s => s.RuleId == "target_dsl.produces"));
        Assert.Equal(output, Run(output).Output);
    }
}
