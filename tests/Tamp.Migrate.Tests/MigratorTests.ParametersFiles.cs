using Tamp.Migrate.Report;
using Tamp.Migrate.Rewriting;
using Xunit;

namespace Tamp.Migrate.Tests;

// The values in NUKE's .nuke/parameters.json and in the files of its profiles, which Tamp doesn't read (#377).
public sealed partial class MigratorTests
{
    private const string Default = ".nuke/parameters.json", Dev = ".nuke/parameters.dev.json";
    private const string FileRule = "injection.parameters-file", SolutionRule = "injection.solution-file", KeyRule = "boilerplate.parameters-file", Scripts = "boilerplate.bootstrap-scripts";
    private const string InCode = " To keep the value, make it the default in code (not if it is a secret), or pass it ";

    private static string One(MigrationResult result, string rule) => Assert.Single(result.Report.Sites, s => s.RuleId == rule).Marker!;

    private static MigrationResult WithValue(string member, string key, string file = Default) => WithParameterFiles(member, (file, $"{{ \"{key}\": \"{Plain}\" }}"));

    private const string Plain = "a-plain-value";

    [Fact]
    public void A_Parameter_With_A_Value_In_NUKEs_File_Is_Marked()
    {
        var result = WithValue("    [Parameter] readonly string Feed;\n    [Parameter] readonly string Other;\n", "Feed");

        const string marker = "Feed: NUKE took a value for it from .nuke/parameters.json when no switch or variable gave one. Tamp doesn't read that, so it has its default in code."
            + InCode + "with --feed or the environment variable FEED in what starts the build.";
        Assert.Equal(marker, One(result, FileRule));
        Assert.Contains($"    // TAMP-MIGRATE({FileRule}): {marker}\n    [Parameter] readonly string Feed;\n    [Parameter] readonly string Other;\n", result.Files[0].Text, StringComparison.Ordinal);
        Assert.Contains(marker, result.Report.ToMarkdown(), StringComparison.Ordinal);
        Assert.DoesNotContain(result.Report.Sites, s => s.RuleId == KeyRule);
    }

    // Each was run with NUKE 9.0.4 and took its value from the file.
    [Theory]
    [InlineData("[Parameter] readonly bool Flag;", "Flag", "--flag", "FLAG")]
    [InlineData("[Parameter] readonly int? Num = 5;", "Num", "--num", "NUM")]
    [InlineData("[Parameter] readonly DayOfWeek Day;", "Day", "--day", "DAY")]
    [InlineData("[Parameter] string Text { get; set; }", "Text", "--text", "TEXT")]
    [InlineData("[Parameter(Name = \"Other\")] readonly string Named;", "Other", "--Other", "NAMED")]
    [InlineData("[Parameter(Name = \"my-dash\")] readonly string Dashed;", "my-dash", "--my-dash", "DASHED")]
    [InlineData("[Parameter] readonly string NuGetSource;", "NuGetSource", "--nu-get-source", "NU_GET_SOURCE")]
    public void It_Names_What_Tamp_Reads(string member, string key, string option, string variable) =>
        Assert.Contains($"with {option} or the environment variable {variable} in what starts the build.", One(WithValue($"    {member}\n", key), FileRule), StringComparison.Ordinal);

    [Fact]
    public void A_Profiles_Value_Belongs_To_Its_Runs()
    {
        const string member = "    [Parameter] readonly string Feed;\n";
        var only = One(WithValue(member, "Feed", Dev), FileRule);
        Assert.Contains($"from {Dev} when", only, StringComparison.Ordinal);
        Assert.EndsWith(" Only runs with the profile dev had the value of that file: pass it in those, with --feed or the environment variable FEED.", only, StringComparison.Ordinal);
        Assert.DoesNotContain("default in code (", only, StringComparison.Ordinal);

        var both = One(WithParameterFiles(member, (Default, "{ \"Feed\": \"x\" }"), (Dev, "{ \"Feed\": \"y\" }"), (".nuke/parameters.ci.json", "{ \"Feed\": \"z\" }")), FileRule);
        Assert.Contains($"from .nuke/parameters.ci.json and {Dev} and {Default} when", both, StringComparison.Ordinal);
        Assert.Contains(InCode, both, StringComparison.Ordinal);
        Assert.EndsWith(" Only runs with the profile ci or dev had the value of that file: pass it in those.", both, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("    [Parameter] readonly string[] Feeds;\n", "Feeds", "injection.parameter-type", "The switch and the variable work once it takes text (injection.parameter-type).")]
    [InlineData("    [Parameter] readonly Nuke.Common.IO.AbsolutePath Feeds;\n", "Feeds", "injection.parameter-type", "The switch and the variable work once it takes text (injection.parameter-type).")]
    [InlineData("    [Parameter] readonly string NuGetSource;\n", "NuGetSource", "injection.parameter-name", "These are the names as the code has them (injection.parameter-name).")]
    [InlineData("}\ninterface IComp : INukeBuild\n{\n    [Parameter] string Feed => TryGetValue(() => Feed);\n", "Feed", "injection.parameter-unbound", "That needs the parameter on the build class first (injection.parameter-unbound).")]
    [InlineData("}\n[ParameterPrefix(\"My\")]\ninterface IComp : INukeBuild\n{\n    [Parameter] string Feed => TryGetValue(() => Feed);\n", "MyFeed", "injection.parameter-unbound", "That needs the parameter on the build class first (injection.parameter-unbound).")]
    [InlineData("    [Feed] readonly string Url;\n}\nclass FeedAttribute : ParameterAttribute\n{\n    public override string Description => Environment.NewLine;\n", "Url", "injection.own-attribute", "That needs [Parameter] in place of the build's own attribute first (injection.own-attribute).")]
    public void It_Refers_To_The_Other_Marker_On_The_Member(string member, string key, string other, string says)
    {
        var result = WithValue(member, key);
        Assert.Contains(result.Report.Sites, s => s.RuleId == other);
        Assert.Contains(says, One(result, FileRule), StringComparison.Ordinal);
        Assert.Single(One(result, FileRule).Split("injection.").Skip(1));
        Assert.DoesNotContain(result.Report.Sites, s => s.RuleId == KeyRule);
    }

    [Fact]
    public void A_Secret_Has_It_In_Its_Own_Marker()
    {
        var result = WithValue("    [Parameter] [Secret] readonly string Token;\n", "Token");
        Assert.Contains(InFile, One(result, "injection.secret"), StringComparison.Ordinal);
        Assert.DoesNotContain(result.Report.Sites, s => s.RuleId is FileRule or KeyRule);
    }

    [Theory]
    [InlineData("[Solution] readonly Solution Solution;", true)]
    [InlineData("[Solution(null)] readonly Solution Solution;", true)]
    [InlineData("[Solution(SuppressBuildProjectCheck = true)] readonly Solution Solution;", true)]
    [InlineData("[Solution(\"src/App.sln\")] readonly Solution Solution;", false)] // NUKE took this one before the file
    [InlineData("[Solution] readonly Solution Another;", false)]
    public void A_Solution_From_The_File_Is_Marked(string member, bool marked)
    {
        var sites = WithValue($"    {member}\n", "Solution").Report.Sites.Where(s => s.RuleId is SolutionRule or FileRule).ToList();
        Assert.Equal(marked ? [SolutionRule] : [], sites.Select(s => s.RuleId));
        if (!marked) return;
        Assert.StartsWith("Solution: NUKE loaded the solution that .nuke/parameters.json names. Tamp doesn't read that: ", sites[0].Marker, StringComparison.Ordinal);
        Assert.EndsWith("write [Solution(\"<path>\")], with the path from the root directory.", sites[0].Marker, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Target", "Tamp runs the target with .Default().")]
    [InlineData("Skip", "Pass --skip <target>")]
    [InlineData("Verbosity", "Pass --verbosity")]
    [InlineData("NoLogo", "Dropped: ")]
    [InlineData("Continue", "Dropped: ")]
    [InlineData("Partition", "Dropped: ")]
    [InlineData("Host", "NUKE didn't take this one from a file")]
    [InlineData("Profile", "NUKE didn't take this one from a file")]
    [InlineData("Solution", "[Solution(\"<path>\")]")]
    [InlineData("NuGetFeed", "No [Parameter] of this name was found in the source. If a component from a package has it, set it on the build's member for that: in code (not if it is a secret), or with --nu-get-feed or the environment variable NU_GET_FEED.")]
    [InlineData("target", "No [Parameter] of this name")] // NUKE looks for the exact name
    public void A_Name_Without_A_Member_Is_In_The_Report(string key, string says)
    {
        var result = WithParameterFiles("", (Default, $"{{ \"$schema\": \"x\", \"{key}\": \"{Plain}\" }}"), (Dev, $"{{ \"{key}\": \"{Plain}\" }}"));
        var site = Assert.Single(result.Report.Sites, s => s.RuleId == KeyRule);
        Assert.Equal(Dev, site.File);
        Assert.StartsWith($"{key} (in {Dev} and {Default}): ", site.Marker, StringComparison.Ordinal);
        Assert.Contains(says, site.Marker, StringComparison.Ordinal);
        Assert.DoesNotContain("TAMP-MIGRATE", result.Files[0].Text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_Member_Of_The_Builds_Own_Goes_Before_NUKEs_Setting() =>
        Assert.DoesNotContain(WithValue("    [Parameter] readonly string Target;\n", "Target").Report.Sites, s => s.RuleId == KeyRule);

    [Theory]
    [InlineData("{ \"Feed\": \"x\" }", true)]
    [InlineData("{ \"$schema\": \"./build.schema.json\" }", false)]
    [InlineData("{}", false)]
    [InlineData("{", false)]
    public void NUKEs_Folder_Is_Not_To_Be_Deleted_While_It_Has_Values(string text, bool has)
    {
        var said = One(WithParameterFiles("    [Parameter] readonly string Feed;\n", (Default, text)), Scripts);
        Assert.Equal(has, said.EndsWith("then delete them and .nuke/. First move the values in .nuke/parameters.json that the build needs: Tamp doesn't read them.", StringComparison.Ordinal));
        Assert.Equal(!has, said.EndsWith("then delete them and .nuke/.", StringComparison.Ordinal));
    }

    [Fact]
    public void No_Value_Is_In_Anything_The_Tool_Writes()
    {
        var result = WithParameterFiles("    [Parameter] readonly string Feed;\n    [Parameter] readonly string[] Feeds;\n    [Solution] readonly Solution Solution;\n",
            (Default, $"{{ \"Feed\": \"{Plain}\", \"Feeds\": [\"{Plain}\"], \"Solution\": \"{Plain}\", \"Nope\": \"{Plain}\", \"Skip\": [\"{Plain}\"], \"Verbosity\": \"{Plain}\" }}"), (Dev, $"{{ \"Feed\": \"{Plain}\" }}"));
        Assert.Equal(6, result.Report.Sites.Count(s => s.RuleId is FileRule or SolutionRule or KeyRule));
        Assert.DoesNotContain(Plain, result.Files[0].Text + result.Report.ToMarkdown() + result.Report.ToJson() + string.Concat(result.Warnings) + string.Concat(result.Generated.Select(g => g.Text)), StringComparison.Ordinal);
    }

    [Fact]
    public void A_Second_Run_Says_The_Same_And_Adds_Nothing()
    {
        var files = new Dictionary<string, string> { [Default] = "{ \"Feed\": \"x\", \"Later\": \"y\", \"Nope\": \"z\", \"Token\": \"v\" }" };
        var first = new NukeMigrator(Mapping).Migrate([new SourceFile("build/Build.cs", NukeHeader + "    [Parameter] readonly string Feed;\n    [Parameter] [Secret] readonly string Token;\n}\n")], files.Keys, files.GetValueOrDefault);
        // A parameter that is written after the migration has nothing to do with NUKE's file.
        var source = first.Files[0].Text.Replace("    [Secret]", "    [Parameter] readonly string Later;\n    [Secret]", StringComparison.Ordinal);
        var second = new NukeMigrator(Mapping).Migrate([new SourceFile("build/Build.cs", source)], files.Keys, files.GetValueOrDefault);

        Assert.Equal(source, second.Files[0].Text);
        Assert.StartsWith("Feed: ", One(second, FileRule), StringComparison.Ordinal);
        Assert.StartsWith("Nope (in ", One(second, KeyRule), StringComparison.Ordinal);
    }
}
