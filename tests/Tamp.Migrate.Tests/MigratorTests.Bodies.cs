using Tamp.Migrate.Report;
using Tamp.Migrate.Rewriting;
using Xunit;

namespace Tamp.Migrate.Tests;

// tamp-build/tamp#280: before 1.22.0 Tamp ran a target's bodies by kind. It records outputs under the root only.
public sealed partial class MigratorTests
{
    private const string Order = "target_dsl.executes-order";
    private const string OutsideRoot = "target_dsl.produces-outside-root";

    private static readonly MigrationOptions OrdersByKind = new(TampVersion: "1.21.2");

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
    public void Bodies_An_Older_Tamp_Runs_In_Another_Order_Are_Marked(string definition)
    {
        var (output, report) = Run(Bodies(definition), OrdersByKind);

        var site = Assert.Single(report.Sites, s => s.RuleId == Order);
        Assert.Equal((Outcome.Manual, Mapping.Rule(Order).Marker), (site.Outcome, site.Marker));
        Assert.Equal(output, Run(output, OrdersByKind).Output);
        // Not for a Tamp that runs them as NUKE did.
        Assert.DoesNotContain(Run(Bodies(definition)).Report.Sites, s => s.RuleId == Order);
        // Settled, once nothing of NUKE's is left (a call in a `return` isn't ported by the rewriter, so its using stays).
        if (!output.Contains("Nuke.", StringComparison.Ordinal)) Assert.DoesNotContain(Run(WithoutMarkers(output), OrdersByKind).Report.Markers, m => m.RuleId == Order);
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
        Assert.DoesNotContain(Run(Bodies(definition), OrdersByKind).Report.Sites, s => s.RuleId == Order);

    [Theory]
    [InlineData("1.21.2", true)]
    [InlineData("1.22.0", false)]
    [InlineData("1.22.0-preview.1", false)]
    [InlineData("2.0.0", false)]
    [InlineData(null, false)]
    public void The_Order_Is_Marked_Only_For_A_Tamp_That_Changes_It(string? tampVersion, bool marked)
    {
        var (output, report) = Run(Bodies("_.Executes(() => DotNetBuild(s => s.SetProjectFile(\"a\"))).Executes(() => { Use(); })"), new MigrationOptions(TampVersion: tampVersion));

        Assert.Equal(marked ? 1 : 0, report.Sites.Count(s => s.RuleId == Order));
        Assert.Equal(marked, output.Contains($"// TAMP-MIGRATE({Order}): This build references a Tamp older than 1.22.0", StringComparison.Ordinal));
        // The bodies themselves are Tamp's as they are, either way.
        Assert.Equal(2, report.Sites.Count(s => s.RuleId == "target_dsl.executes" && s.Outcome == Outcome.Applied));
    }

    private static string Bodies(string definition) => NukeDotNetHeader
        + $"    Target A => _ => {definition};\n    void Use() {{ }}\n    Task Wait() => Task.CompletedTask;\n    CommandPlan Compile() => null;\n}}\n";

    // Why there is no marker for this Tamp, asked of the executor.
    private sealed class Mixed : TampBuild
    {
        public static readonly List<string> Ran = [];
        public Target Go => _ => _
            .Executes(async () => { await Task.Yield(); Ran.Add("async"); })
            .Executes(() => { Ran.Add("code"); });
    }

    [Fact]
    public void This_Tamp_Runs_The_Bodies_As_Written()
    {
        Assert.Equal(0, TampBuild.Execute<Mixed>(["Go"]));
        Assert.Equal(["async", "code"], Mixed.Ran);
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
