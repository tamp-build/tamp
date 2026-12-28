using Tamp.Migrate.Report;
using Tamp.Migrate.Rewriting;
using Xunit;

namespace Tamp.Migrate.Tests;

// The values in NUKE's .nuke/parameters.json and in the files of its profiles, which Tamp doesn't read (#377). Only the path of the
// solution is taken over from there.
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

    [Theory]
    [InlineData("string[] Feeds;", true)]
    [InlineData("string[] Feeds { get; set; }", true)]
    [InlineData("Nuke.Common.IO.AbsolutePath Feeds;", false)]
    public void Of_A_List_It_Says_How_To_Pass_Several(string member, bool list) =>
        Assert.Equal(list, One(WithValue($"    [Parameter] {member}\n", "Feeds"), FileRule).EndsWith(" It is a list: the switch takes several words, an item each, and the variable is one item.", StringComparison.Ordinal));

    [Fact]
    public void A_Secret_Has_It_In_Its_Own_Marker()
    {
        var result = WithValue("    [Parameter] [Secret] readonly string Token;\n", "Token");
        Assert.Contains(InFile, One(result, "injection.secret"), StringComparison.Ordinal);
        Assert.DoesNotContain(result.Report.Sites, s => s.RuleId is FileRule or KeyRule);
    }

    // The path as NUKE 9.0.4 resolves it: each form was run, and Tamp takes the result to the same file.
    [Theory]
    [InlineData("App.sln", "App.sln")]
    [InlineData("src/In.sln", "src/In.sln")]
    [InlineData("src\\\\In.sln", "src/In.sln")]
    [InlineData("./App.sln", "App.sln")]
    [InlineData("src/../App.sln", "App.sln")]
    [InlineData("src//In.sln", "src/In.sln")]
    [InlineData("src/New One.slnx", "src/New One.slnx")]
    public void The_Solution_That_The_File_Names_Is_Written_In(string value, string path)
    {
        var result = SolutionIn("[Solution] readonly Solution Solution;", (Default, $"{{ \"$schema\": \"x\", \"Solution\": \"{value}\" }}"));

        Assert.Contains($"{{\n    [Solution(\"{path}\")] readonly Solution Solution;\n}}", result.Files[0].Text, StringComparison.Ordinal);
        Assert.DoesNotContain("TAMP-MIGRATE", result.Files[0].Text, StringComparison.Ordinal);
        Assert.Equal(Outcome.Applied, Assert.Single(result.Report.Sites, s => s.RuleId == SolutionRule).Outcome);
        Assert.DoesNotContain(result.Report.Sites, s => s.RuleId == KeyRule);
        // Nothing is left in the file that the build needs.
        Assert.EndsWith("then delete them and .nuke/.", One(result, Scripts), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[Solution, Required] readonly Solution Solution;", "[Solution(\"App.sln\"), Required] readonly Solution Solution;")]
    [InlineData("[Solution()] readonly Solution Solution;", "[Solution(\"App.sln\")] readonly Solution Solution;")]
    [InlineData("[SolutionAttribute] Solution Solution { get; set; }", "[SolutionAttribute(\"App.sln\")] Solution Solution { get; set; }")]
    public void The_Rest_Of_The_Member_Stays(string member, string written) =>
        Assert.Contains($"    {written}\n", SolutionIn(member, (Default, "{ \"Solution\": \"App.sln\" }")).Files[0].Text, StringComparison.Ordinal);

    [Theory]
    [InlineData("\"src/Gone.sln\"", "the file that it names isn't there now. NUKE had no solution then, unless something makes the file first")]
    [InlineData("\"../App.sln\"", "the path leads out of the root directory")]
    [InlineData("\"src/../../App.sln\"", "the path leads out of the root directory")]
    [InlineData("\"C:/repo/App.sln\"", "the path is absolute, so it is right on one machine only")]
    [InlineData("\"/repo/App.sln\"", "the path is absolute, so it is right on one machine only")]
    [InlineData("\"a-plain-value\"", "the value isn't the path of a .sln or .slnx file")]
    [InlineData("[\"App.sln\"]", "the value isn't text, and NUKE had no solution then")]
    public void A_Path_That_Can_Not_Be_Used_Is_Marked(string value, string why)
    {
        var result = SolutionIn("[Solution] readonly Solution Solution;", (Default, $"{{ \"Solution\": {value} }}"));
        Assert.Contains("\n    [Solution] readonly Solution Solution;\n", result.Files[0].Text, StringComparison.Ordinal);
        var marker = One(result, SolutionRule);
        Assert.StartsWith("Solution: NUKE took the solution from .nuke/parameters.json. Tamp doesn't read that: ", marker, StringComparison.Ordinal);
        Assert.EndsWith($" Not written in: {why}.", marker, StringComparison.Ordinal);
        Assert.Contains("First move the values in .nuke/parameters.json", One(result, Scripts), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{ \"Solution\": \"App.sln\" }", "{ \"Solution\": \"src/In.sln\" }")]
    [InlineData("{ \"Solution\": \"App.sln\" }", "{ \"Solution\": null }")] // NUKE had none with this profile
    [InlineData("{}", "{ \"Solution\": \"App.sln\" }")]
    public void A_Solution_Of_A_Profile_Is_Marked(string text, string profile)
    {
        var result = SolutionIn("[Solution] readonly Solution Solution;", (Default, text), (Dev, profile));
        Assert.Contains("\n    [Solution] readonly", result.Files[0].Text, StringComparison.Ordinal);
        Assert.EndsWith(" Not written in: a profile's file has it, so it depends on the profile of the run.", One(result, SolutionRule), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[Solution(null)] readonly Solution Solution;", "Solution", "the attribute has other arguments")]
    [InlineData("[Solution(GenerateProjects = true)] readonly Solution Solution;", "Solution", "the attribute has other arguments")]
    [InlineData("[Solution(SuppressBuildProjectCheck = true)] readonly Solution Solution;", "Solution", "the attribute has other arguments")]
    [InlineData("[Solution] readonly Solution Solution, Other;", "Solution", "the attribute is for several fields")]
    [InlineData("[Solution] static readonly Solution Solution;", "Solution", "Tamp doesn't set this member. Declare it on the build class, as a field or as a property with a setter")]
    [InlineData("[Solution] Solution Solution => null;", "Solution", "Tamp doesn't set this member. Declare it on the build class, as a field or as a property with a setter")]
    [InlineData("[Solution] readonly Solution Another;", "Another", "of the values in these files only the one named Solution is read")]
    [InlineData("[Mine] readonly Solution Solution;\n}\nclass MineAttribute : Nuke.Common.ProjectModel.SolutionAttribute\n{\n    public override object GetValue(System.Reflection.MemberInfo m, object o) => null;", "Solution", "the attribute is the build's own (injection.own-attribute)")]
    public void A_Member_That_Can_Not_Take_The_Path_Is_Marked(string member, string key, string why)
    {
        var result = SolutionIn(member, (Default, $"{{ \"{key}\": \"App.sln\" }}"));
        Assert.DoesNotContain("App.sln", result.Files[0].Text, StringComparison.Ordinal);
        Assert.EndsWith($" Not written in: {why}.", One(result, SolutionRule), StringComparison.Ordinal);
        Assert.Contains("First move the values", One(result, Scripts), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[Solution(\"src/App.sln\")] readonly Solution Solution;")] // NUKE took this one before the file
    [InlineData("[Solution] readonly Solution Another;")]
    public void Another_Solution_Is_Left_Alone(string member)
    {
        var result = SolutionIn(member, (Default, "{ \"Solution\": \"App.sln\" }"));
        Assert.Contains($"\n    {member}\n", result.Files[0].Text, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Report.Sites, s => s.RuleId == SolutionRule);
    }

    // The value in the file is done with only when every member it was for has a path.
    [Theory]
    [InlineData("class Build : NukeBuild\n{\n    [Solution(\"src/In.sln\")] readonly Solution Solution;\n}\n", false)]
    [InlineData("class Build : NukeBuild\n{\n    [Solution(\"src/In.sln\")] readonly Solution Another;\n}\n", true)]
    [InlineData("class Build : NukeBuild\n{\n    [Solution(\"src/In.sln\")] readonly Solution Solution;\n}\nclass Other : NukeBuild\n{\n    [Solution(null)] readonly Solution Solution;\n}\n", true)]
    [InlineData("abstract class Shared : NukeBuild\n{\n    [Solution(\"src/In.sln\")] readonly Solution Solution;\n}\nclass Build : Shared, IHazSolution\n{\n}\n", true)]
    public void The_Path_Has_To_Be_Moved_While_A_Member_Needs_It(string source, bool left)
    {
        var files = new Dictionary<string, string> { [Default] = "{ \"Solution\": \"../App.sln\" }", ["src/In.sln"] = "", [".git"] = "" };
        var result = new NukeMigrator(Mapping).Migrate([new SourceFile("build/Build.cs", "using Nuke.Common;\nusing Nuke.Common.ProjectModel;\nusing Nuke.Components;\n" + source)], files.Keys, files.GetValueOrDefault);
        Assert.Equal(left, One(result, Scripts).Contains("First move the values", StringComparison.Ordinal));
    }

    // Tamp's root directory is the nearest folder above the build with .git, .tamp or a solution, NUKE's is the one with .nuke/.
    [Theory]
    [InlineData("build", ".git", true)]
    [InlineData("build", ".tamp", true)]
    [InlineData("build", "Root.slnx", true)]
    [InlineData("build", "../.git", false)]
    [InlineData("build", ".git build/_build.sln", false)]
    [InlineData("tools/build", ".git tools/Tools.sln", false)]
    [InlineData("tools/build", ".git build/_build.sln", true)]
    public void The_Path_Is_Written_In_Only_From_Tamps_Root(string directory, string entries, bool written)
    {
        var files = entries.Split(' ').ToDictionary(e => e, _ => "");
        files[Default] = "{ \"Solution\": \"src/In.sln\" }";
        files["src/In.sln"] = "";
        var result = new NukeMigrator(Mapping, new MigrationOptions(BuildDirectory: directory)).Migrate(
            [new SourceFile($"{directory}/Build.cs", NukeHeader + "    [Solution] readonly Solution Solution;\n}\n")], files.Keys, files.GetValueOrDefault);

        Assert.Equal(written, result.Files[0].Text.Contains("[Solution(\"src/In.sln\")]", StringComparison.Ordinal));
        Assert.Equal(!written, result.Report.Sites.Any(s => s.RuleId == RootRule));
        if (!written) Assert.Contains(" Not written in: Tamp's root directory is another folder (boilerplate.root-directory).", One(result, SolutionRule), StringComparison.Ordinal);
    }

    // The member that the tool adds for IHazSolution has the same rule, and says it once.
    [Fact]
    public void The_Member_For_A_Component_Has_The_Path_Too()
    {
        MigrationResult Component(string text)
        {
            var files = new Dictionary<string, string> { [Default] = text, ["src/In.sln"] = "", [".git"] = "" };
            return new NukeMigrator(Mapping).Migrate([new SourceFile("build/Build.cs", "using Nuke.Common;\nusing Nuke.Components;\nclass Build : NukeBuild, IHazSolution\n{\n}\n")], files.Keys, files.GetValueOrDefault);
        }

        var written = Component("{ \"Solution\": \"src/In.sln\" }");
        Assert.Contains("NUKE's default: the injected solution. The path is the one in .nuke/parameters.json.\n    [Solution(\"src/In.sln\")] public Solution Solution { get; private set; } = null!;\n", written.Files[0].Text, StringComparison.Ordinal);
        Assert.EndsWith("then delete them and .nuke/.", One(written, Scripts), StringComparison.Ordinal);

        var left = Component("{ \"Solution\": \"../In.sln\" }");
        Assert.Contains("the injected solution. NUKE took the solution from .nuke/parameters.json. Tamp doesn't read that: ", left.Files[0].Text, StringComparison.Ordinal);
        Assert.Contains(" Not written in: the path leads out of the root directory.\n    [Solution] public Solution Solution", left.Files[0].Text, StringComparison.Ordinal);
        Assert.Contains("First move the values", One(left, Scripts), StringComparison.Ordinal);

        Assert.DoesNotContain([.. written.Report.Sites, .. left.Report.Sites], s => s.RuleId is SolutionRule or KeyRule);
    }

    [Fact]
    public void A_Second_Run_Leaves_The_Path()
    {
        const string text = "{ \"Solution\": \"App.sln\" }";
        var first = SolutionIn("[Solution] readonly Solution Solution;", (Default, text)).Files[0].Text;
        // Migrated by an earlier version: its `[Solution]` isn't touched.
        foreach (var (source, has) in new[] { (first, false), (first.Replace("(\"App.sln\")", "", StringComparison.Ordinal), true) })
        {
            var files = new Dictionary<string, string> { [Default] = text, ["App.sln"] = "" };
            var second = new NukeMigrator(Mapping).Migrate([new SourceFile("build/Build.cs", source)], files.Keys, files.GetValueOrDefault);
            Assert.Equal(source, second.Files[0].Text);
            Assert.DoesNotContain(second.Report.Sites, s => s.RuleId is SolutionRule or KeyRule);
            Assert.Equal(has, One(second, Scripts).Contains("First move the values", StringComparison.Ordinal));
        }
    }

    private static MigrationResult SolutionIn(string member, params (string Path, string Text)[] files) =>
        WithParameterFiles($"    {member}\n", [.. files, ("App.sln", ""), ("src/In.sln", ""), ("src/New One.slnx", "")]);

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
