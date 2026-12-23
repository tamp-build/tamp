using Tamp.Migrate.Report;
using Tamp.Migrate.Rewriting;
using Xunit;

namespace Tamp.Migrate.Tests;

// tamp-build/tamp#282: markers that say what changes, and a finished build that stays as it is.
public sealed partial class MigratorTests
{
    // ------------------------------------------------------------------ parameter names

    // Expected values are what Nuke.Utilities 9.0.4 itself returns for SplitCamelHumpsWithKnownWords + JoinDash.
    [Theory]
    [InlineData("Configuration", "configuration")]
    [InlineData("SkipTests", "skip-tests")]
    [InlineData("NuGetSource", "nuget-source")]
    [InlineData("GitHubToken", "github-token")]
    [InlineData("DotNetVersion", "dotnet-version")]
    [InlineData("MSBuildPath", "msbuild-path")]
    [InlineData("MyXMLFile", "my-xmlfile")]
    [InlineData("Net8Version", "net8version")]
    [InlineData("UseHTTPS", "use-https")]
    public void Nukes_Switch_For_A_Member(string member, string expected) => Assert.Equal(expected, ParameterNames.NukeDashed(member));

    [Fact]
    public void A_Parameter_Tamp_Names_Differently_Is_Marked_With_Both_Names()
    {
        const string line = "    [Parameter(\"Feed\")] readonly string NuGetSource;\n";
        var (output, report) = Run(NukeHeader + line + "}\n");

        Assert.Contains("    // TAMP-MIGRATE(injection.parameter-name): NUKE's --nuget-source is --nu-get-source in Tamp. NUKE's environment variable NUGET_SOURCE is NU_GET_SOURCE in Tamp. "
            + "To keep NUKE's, write [Parameter(..., Name = \"nuget-source\", EnvironmentVariable = \"NUGET_SOURCE\")]. " + Mapping.Rule("injection.parameter-name").Marker + "\n" + line, output, StringComparison.Ordinal);
        Assert.Contains("CI file", output, StringComparison.Ordinal);
        Assert.Equal(Outcome.Assisted, Assert.Single(report.Sites, s => s.RuleId == "injection.parameter-name").Outcome);
        Assert.DoesNotContain(report.Sites, s => s.RuleId == "injection.parameter"); // not counted as applied as well
        Assert.Equal(output, Run(output).Output);
    }

    [Theory]
    [InlineData("[Parameter] readonly string Configuration;")]
    [InlineData("[Parameter] readonly bool SkipTests;")]
    [InlineData("[Parameter(Name = \"api-url\", EnvironmentVariable = \"API_URL\")] readonly string ApiURL;")]
    public void A_Parameter_With_The_Same_Names_Is_Not_Marked(string member)
    {
        var (output, report) = Run(NukeHeader + "    " + member + "\n}\n");

        Assert.Equal(TampHeader + "    " + member + "\n}\n", output);
        Assert.Equal(Outcome.Applied, Assert.Single(report.Sites, s => s.RuleId == "injection.parameter").Outcome);
    }

    [Theory]
    // Tamp's switch is Name as written; its variable goes by the member.
    [InlineData("[Parameter(Name = \"ApiUrl\")] readonly string Url;", "NUKE's --api-url is --ApiUrl in Tamp. NUKE's environment variable API_URL is URL in Tamp.")]
    [InlineData("[Parameter(Name = \"feed\")] readonly string Source;", "NUKE's environment variable FEED is SOURCE in Tamp. To keep NUKE's, write [Parameter(..., EnvironmentVariable = \"FEED\")].")]
    [InlineData("[Parameter(Name = Names.Feed)] readonly string Source;", "Source: its name is computed (Name)")]
    public void An_Explicit_Name_Is_Compared_Too(string member, string text)
    {
        var (output, _) = Run(NukeHeader + "    " + member + "\n}\n");
        Assert.Contains("TAMP-MIGRATE(injection.parameter-name): " + text, output, StringComparison.Ordinal);
    }

    [Fact]
    public void Taking_The_Name_Marker_Off_Settles_It()
    {
        var (output, _) = Run(NukeHeader + "    [Parameter] readonly string NuGetSource;\n}\n");
        var settled = WithoutMarkers(output);

        var (again, report) = Run(settled);
        Assert.Equal(settled, again);
        Assert.Empty(report.Markers);
    }

    // The advice, bound by Tamp itself: NUKE's names work once it is followed, and don't before.
    private sealed class Bound : TampBuild
    {
        [Parameter] public string? NuGetSource { get; private set; }
        [Parameter(Name = "nuget-feed", EnvironmentVariable = "NUGET_FEED")] public string? NuGetFeed { get; private set; }
    }

    [Fact]
    public void The_Names_In_The_Marker_Are_The_Ones_Tamp_Reads()
    {
        var source = ParameterNames.Of(nameof(Bound.NuGetSource), null);
        var feed = ParameterNames.Of(nameof(Bound.NuGetFeed), null);

        Assert.Equal(("x", "x"), Bind([$"--{source.TampSwitch}", "x", $"--{feed.NukeSwitch}", "x"], []));
        Assert.Equal(("x", "x"), Bind([], new() { [source.TampVariable] = "x", [feed.NukeVariable] = "x" }));
        // NUKE's, on the parameter without them: nothing arrives, and nothing says so.
        Assert.Equal((null, null), Bind([], new() { [source.NukeVariable] = "x" }));

        static (string?, string?) Bind(string[] args, Dictionary<string, string> env)
        {
            var build = new Bound();
            ParameterBinder.Bind(build, args, env.GetValueOrDefault);
            return (build.NuGetSource, build.NuGetFeed);
        }
    }

    // ------------------------------------------------------------------ parameters Tamp doesn't bind

    [Theory]
    [InlineData("interface IHaz { [Parameter] string NuGetFeed => null; }", "it is a member of an interface")]
    [InlineData("class Build : NukeBuild { [Parameter] string NuGetFeed { get; } }", "it has no setter")]
    [InlineData("class Build : NukeBuild { [Parameter] string NuGetFeed => null; }", "it has no setter")]
    [InlineData("class Build : NukeBuild { [Parameter] static string NuGetFeed; }", "it is static")]
    [InlineData("class Build : NukeBuild { [Parameter] static string NuGetFeed { get; set; } }", "it is static")]
    [InlineData("abstract class Common : NukeBuild { [Parameter] readonly string NuGetFeed; }", "it is private in a base class")]
    [InlineData("class Common : NukeBuild { [Parameter] string NuGetFeed { get; set; } } class Build : Common { }", "it is private in a base class")]
    [InlineData("abstract class Common : NukeBuild { [Parameter] public string NuGetFeed { get; private set; } }", "its setter is private in a base class")]
    public void A_Parameter_Tamp_Does_Not_Bind_Is_Marked_As_Such(string code, string why)
    {
        var (output, report) = Run("using Nuke.Common;\n\n" + code + "\n");

        var site = Assert.Single(report.Sites, s => s.RuleId.StartsWith("injection.parameter", StringComparison.Ordinal));
        Assert.Equal(("injection.parameter-unbound", Outcome.Manual), (site.RuleId, site.Outcome));
        Assert.StartsWith("Not bound, because " + why, site.Marker, StringComparison.Ordinal);
        Assert.Contains(Mapping.Rule("injection.parameter-unbound").Marker!, site.Marker, StringComparison.Ordinal);
        Assert.Contains("Name = \"nuget-feed\", EnvironmentVariable = \"NUGET_FEED\"", site.Marker, StringComparison.Ordinal);
        Assert.DoesNotContain("nu-get-feed", output, StringComparison.Ordinal); // a name Tamp never reads
        Assert.Equal(output, Run(output).Output);
        Assert.Empty(Run(WithoutMarkers(output)).Report.Markers);
    }

    [Theory]
    [InlineData("class Build : NukeBuild { [Parameter] readonly string SkipTests; }")]
    [InlineData("class Build : NukeBuild { [Parameter] public string SkipTests { get; private set; } }")]
    [InlineData("class Build : NukeBuild { [Parameter] string SkipTests { get; init; } }")]
    [InlineData("abstract class Common : NukeBuild { [Parameter] protected readonly string SkipTests; }")]
    [InlineData("abstract class Common : NukeBuild { [Parameter] public string SkipTests { get; set; } }")]
    public void A_Parameter_Tamp_Binds_Is_Not(string code) => Assert.Empty(Run("using Nuke.Common;\n\n" + code + "\n").Report.Markers);

    private interface IFeeds { [Parameter] string? OnInterface => null; }

    private abstract class BaseWithParameters : TampBuild
    {
        [Parameter] private readonly string? PrivateBaseField = null;
        [Parameter] protected readonly string? ProtectedBaseField = null;
        [Parameter] public string? BasePrivateSetter { get; private set; }
        [Parameter] public string? BaseSetter { get; set; }
        public string? Private => PrivateBaseField;
    }

    private sealed class EveryKind : BaseWithParameters, IFeeds
    {
        [Parameter] public static string? Static { get; set; }
        [Parameter] public string? GetOnly { get; }
        [Parameter] public string? PrivateSetter { get; private set; }
        [Parameter] public string? Init { get; init; }
        [Parameter] private readonly string? PrivateField = null;
        public string? Base => ProtectedBaseField;
        public string? Own => PrivateField;
    }

    // The two theories above, answered by Tamp's binder.
    [Fact]
    public void What_Is_Marked_As_Not_Bound_Is_What_Tamp_Does_Not_Bind()
    {
        var build = new EveryKind();
        ParameterBinder.Bind(build, [], _ => "x");

        Assert.All([build.PrivateSetter, build.Init, build.Own, build.Base, build.BaseSetter], v => Assert.Equal("x", v));
        Assert.All([EveryKind.Static, build.GetOnly, build.Private, build.BasePrivateSetter, ((IFeeds)build).OnInterface], Assert.Null);
    }

    [Fact]
    public void A_Secret_Tamp_Does_Not_Bind_Says_So()
    {
        var (_, report) = Run(NukeHeader + "    [Parameter] [Secret] static readonly string Token;\n}\n");
        Assert.Contains("Tamp doesn't bind it here, because it is static: move it to the build class as an instance field.",
            Assert.Single(report.Sites, s => s.RuleId == "injection.secret").Marker, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ secrets

    [Fact]
    public void A_Secrets_Marker_Says_Where_Its_Value_Comes_From()
    {
        var (output, report) = Run(NukeHeader + "    [Parameter(\"Key\")] [Secret] readonly string NuGetApiKey;\n}\n");

        var marker = Assert.Single(report.Sites, s => s.RuleId == "injection.secret").Marker!;
        Assert.StartsWith(Mapping.Rule("injection.secret").Marker!, marker, StringComparison.Ordinal);
        Assert.Contains("the environment variable NU_GET_API_KEY (exactly that; else the OS keychain or a prompt), never from the command line (NUKE's --nuget-api-key).", marker, StringComparison.Ordinal);
        Assert.Contains("NUKE's variable was NUGET_API_KEY: to keep it, write [Secret(..., EnvironmentVariable = \"NUGET_API_KEY\")].", marker, StringComparison.Ordinal);
        Assert.Contains("CI files", marker, StringComparison.Ordinal);
        Assert.Contains("] readonly Secret NuGetApiKey;", output, StringComparison.Ordinal);
        Assert.Equal(output, Run(output).Output);
    }

    [Theory]
    [InlineData("string", "Secret")]
    [InlineData("String", "Secret")]
    [InlineData("System.String", "Secret")]
    [InlineData("string?", "Secret?")]
    public void A_String_Secret_Becomes_A_Secret_However_It_Is_Spelled(string type, string expected)
    {
        var (output, _) = Run(NukeHeader + $"    [Parameter] [Secret] readonly {type} Token;\n}}\n");
        Assert.Contains($"readonly {expected} Token;", output, StringComparison.Ordinal);
        Assert.DoesNotContain("NUKE's variable was", output, StringComparison.Ordinal); // TOKEN in both
    }

    [Fact]
    public void A_Secret_That_Is_Not_A_Field_Is_Left_And_Marked_As_Such()
    {
        const string line = "    [Parameter] [Secret] string Token => null;\n";
        var (output, report) = Run(NukeHeader + line + "}\n");

        Assert.Contains(line, output, StringComparison.Ordinal);
        var site = Assert.Single(report.Sites, s => s.RuleId == "injection.secret");
        Assert.Equal(Outcome.Manual, site.Outcome);
        Assert.StartsWith("Left as written, because it is not a field", site.Marker, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ a finished build

    /// <summary>
    /// What a person ends up with after working through the markers: each member is right as it stands, and each
    /// matches a rule by name. A second run of the migrator put the markers back.
    /// </summary>
    [Theory]
    [InlineData("    [GitRepository] readonly GitRepository Repository;\n    string Url => Repository.RemoteUrl;\n")]
    [InlineData("    [Secret(\"Key\", EnvironmentVariable = \"NUGET_API_KEY\")] readonly Secret NuGetApiKey;\n")]
    [InlineData("    [Secret] readonly Secret? NuGetApiKey;\n")]
    [InlineData("    [Parameter] readonly string NuGetSource;\n")]
    [InlineData("    [Secret] readonly Secret Key;\n    Target A => _ => _.Default().Requires(() => Key != null);\n")]
    [InlineData("    Target A => _ => _.Default().Consumes(\"b\");\n")]
    [InlineData("    void C(AbsolutePath a, AbsolutePath b) { a.Copy(b); a.Move(b); a.CopyToDirectory(b); }\n")]
    [InlineData("    [Parameter] readonly string[] InvokedTargets;\n    bool Packing => InvokedTargets.Contains(\"Pack\");\n")]
    [InlineData("    void R() => ReportSummary(\"x\");\n    void ReportSummary(string text) { }\n")]
    [InlineData("    Target A => _ => _.Default().DependsOn(Names());\n    string[] Names() => [\"B\"];\n")]
    public void A_Second_Run_Changes_Nothing_In_A_Finished_Build(string members)
    {
        var finished = TampHeader + members + "}\n";
        var (output, report) = Run(finished);

        Assert.Equal(finished, output);
        Assert.Empty(report.Markers);
    }

    [Fact]
    public void Only_What_Still_Has_Its_Marker_Is_Reported_Again()
    {
        var (first, _) = Run(NukeHeader + "    [GitRepository] readonly GitRepository Repository;\n    Target A => _ => _.Requires(() => Repository);\n}\n");
        var settled = string.Join("\n", first.Split('\n').Where(l => !l.Contains("(injection.git-repository)", StringComparison.Ordinal)));

        var (second, report) = Run(settled);
        Assert.Equal(settled, second);
        Assert.Equal("target_dsl.requires", Assert.Single(report.Markers).RuleId);
    }

    [Fact]
    public void Nukes_Own_Constructs_Are_Still_Found_In_A_Migrated_Build()
    {
        var (output, report) = Run(TampHeader + "    Target B => _ => _.ProceedAfterFailure();\n    bool Packing => InvokedTargets.Contains(Pack);\n}\n");

        Assert.Contains("TAMP-MIGRATE(target_dsl.proceed-after-failure)", output, StringComparison.Ordinal);
        Assert.Contains(report.Markers, m => m.RuleId == "boilerplate.target-lists");
    }

    // One file can get NUKE from another, so a `using Tamp.*` in it (a vendor's namespace here) says nothing.
    [Theory]
    [InlineData("using Tamp;\n")]
    [InlineData("using Tamp.Acme;\n")]
    public void Any_File_That_Is_Still_Nukes_Makes_It_A_Nuke_Build(string import)
    {
        var git = import + "\npartial class Build\n{\n    [GitRepository] readonly GitRepository Repository;\n    Target B => _ => _.Requires(() => Repository);\n}\n";
        var result = new NukeMigrator(Mapping).Migrate(
        [
            new SourceFile("build/Build.cs", "partial class Build : NukeBuild\n{\n}\n"),
            new SourceFile("build/Usings.cs", "global using Nuke.Common;\n"),
            new SourceFile("build/Build.Git.cs", git),
        ]);

        var output = result.Files.Single(f => f.Path == "build/Build.Git.cs").Text;
        Assert.Contains("TAMP-MIGRATE(injection.git-repository)", output, StringComparison.Ordinal);
        Assert.Contains("TAMP-MIGRATE(target_dsl.requires)", output, StringComparison.Ordinal);
    }

    // NUKE only through the project's <Using> items: no file names it, and none names Tamp but a namespace of the
    // build's own.
    [Fact]
    public void A_Namespace_The_Build_Declares_Is_No_Evidence_Of_Tamp()
    {
        var build = "using Tamp.Acme;\n\nnamespace Tamp.Acme { class Thing { } }\n\nclass Build : Common\n{\n    [GitRepository] readonly GitRepository Repository;\n}\n";
        Assert.Contains("TAMP-MIGRATE(injection.git-repository)", Run(build).Output, StringComparison.Ordinal);
    }

    // A using the migration left under a marker is not a sign that the build is still NUKE's.
    [Fact]
    public void A_Marked_Nuke_Using_Does_Not_Bring_Settled_Markers_Back()
    {
        var (first, _) = Run("using Nuke.Common;\nusing Nuke.Common.Tools.Unheard;\n\nclass Build : NukeBuild\n{\n    [GitRepository] readonly GitRepository Repository;\n}\n");
        Assert.Contains("using Nuke.Common.Tools.Unheard;", first, StringComparison.Ordinal);
        var settled = string.Join("\n", first.Split('\n').Where(l => !l.Contains("(injection.git-repository)", StringComparison.Ordinal)));
        Assert.NotEqual(first, settled);

        Assert.Equal(settled, Run(settled).Output);
    }

    // A person deleted every marker and NUKE using, and resolved nothing: a field, a target or a property that is
    // spelled like NUKE's attribute, type or method doesn't make that the build's own.
    [Theory]
    [InlineData("    [GitVersion] readonly GitVersion GitVersion;\n", "injection.gitversion")]
    [InlineData("    bool Packing => InvokedTargets.Contains(Pack);\n    void M(string[] InvokedTargets) { }\n", "boilerplate.target-lists")]
    [InlineData("    Target B => _ => _.ProceedAfterFailure();\n    void ProceedAfterFailure() { }\n", "target_dsl.proceed-after-failure")]
    public void A_Namesake_Does_Not_Hide_Nukes_Construct(string members, string rule)
    {
        var (output, report) = Run(TampHeader + members + "}\n");
        Assert.Contains(report.Markers, m => m.RuleId == rule);
        Assert.Equal(output, Run(output).Output);
    }

    [Fact]
    public void A_Field_Does_Not_Hide_Nukes_Attribute_On_The_Class()
    {
        var (_, report) = Run("using Tamp;\n\n[GitHubActions(\"ci\")]\nclass Build : TampBuild\n{\n    readonly string GitHubActions;\n}\n");
        Assert.Contains(report.Markers, m => m.RuleId == "boilerplate.ci-generation");
    }

    [Fact]
    public void An_Attribute_Type_Of_The_Builds_Own_Is_Left_Alone()
    {
        const string build = "using Tamp;\n\nclass GitVersionAttribute : System.Attribute { }\n\nclass Build : TampBuild\n{\n    [GitVersion] readonly string Version;\n}\n";
        var (output, report) = Run(build);
        Assert.Equal(build, output);
        Assert.Empty(report.Markers);
    }

    // ------------------------------------------------------------------ components Tamp doesn't ship

    [Fact]
    public void An_Unshipped_Component_Without_A_Target_Says_What_Goes_With_It()
    {
        var (output, report) = Run("using Nuke.Common;\nusing Nuke.Components;\n\nclass Build : NukeBuild, IPack, IHazGitRepository\n{\n}\n");

        var marker = Assert.Single(report.Sites, s => s.RuleId == "components.unshipped").Marker!;
        Assert.StartsWith(Mapping.Rule("components.unshipped").Marker! + " IHazGitRepository: It has no target, so nothing fails without it.", marker, StringComparison.Ordinal);
        Assert.Contains("RepositoryUrl", marker, StringComparison.Ordinal);
        Assert.DoesNotContain("Write its targets", output, StringComparison.Ordinal);
    }

    [Fact]
    public void An_Unshipped_Components_Marker_Includes_What_It_Inherited()
    {
        var (_, report) = Run("using Nuke.Common;\nusing Nuke.Components;\n\nclass Build : NukeBuild, IReportCoverage\n{\n}\n");

        var marker = Assert.Single(report.Sites, s => s.RuleId == "components.unshipped").Marker!;
        Assert.Contains("the target ReportCoverage", marker, StringComparison.Ordinal);
        Assert.Contains("CodecovToken", marker, StringComparison.Ordinal);
        Assert.Contains("It inherited IHazReports:", marker, StringComparison.Ordinal);
        Assert.Contains("It inherited IHazGitRepository:", marker, StringComparison.Ordinal);
    }

    // Said where the component is dropped; everywhere else the build names it, a line is enough.
    [Fact]
    public void Only_The_Base_List_Says_What_An_Unshipped_Component_Contributed()
    {
        var (_, report) = Run("using Nuke.Common;\nusing Nuke.Components;\n\nclass Build : NukeBuild, IPublish\n{\n    object A => (IPublish)this;\n}\n");

        var markers = report.Sites.Where(s => s.RuleId == "components.unshipped").Select(s => s.Marker!).ToList();
        Assert.Equal(2, markers.Count);
        Assert.Contains("the target Publish", markers[0], StringComparison.Ordinal);
        Assert.Equal(Mapping.Rule("components.unshipped").Marker, markers[1]);
    }

    [Fact]
    public void No_Marker_Shows_ReportGenerator_Without_Its_Tool()
    {
        Assert.Contains("ReportGenerator.Run(tool, s => ...)", Mapping.Components.UnshippedInterface("IReportCoverage")!.Hooks["ReportGeneratorSettings"].Call, StringComparison.Ordinal);
        Assert.DoesNotContain("ReportGenerator.Run(s =>", File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "nuke-migration", "mapping.yaml")), StringComparison.Ordinal);
    }

    private static string WithoutMarkers(string text) =>
        string.Join("\n", text.Split('\n').Where(l => !l.Contains(NukeMigrator.MarkerPrefix, StringComparison.Ordinal)));
}
