using Tamp.Migrate.Report;
using Tamp.Migrate.Rewriting;
using Xunit;

namespace Tamp.Migrate.Tests;

// NUKE's root directory is the folder with .nuke, Tamp's the nearest one with .git, .tamp or a solution (#382). Each layout was
// run with NUKE 9.0.4 and migrated.
public sealed partial class MigratorTests
{
    private const string RootRule = "boilerplate.root-directory";
    private const string Create = "create a .tamp folder beside .nuke with a file in it and commit that file (git add -f .tamp/.gitkeep): git doesn't keep an empty folder, and a clone would have the other root again.";
    private const string NotEnough = "A .tamp folder beside .nuke isn't enough, because the nearer folder wins.";
    private const string OneClass = "class Build : NukeBuild\n{\n    public static int Main() => Execute<Build>();\n    AbsolutePath Source => RootDirectory / \"src\";\n    AbsolutePath Output => RootDirectory / \"out\";\n}\n";

    private static MigrationResult Rooted(string entries, string directory = "build", string source = OneClass) =>
        new NukeMigrator(Mapping, new MigrationOptions(BuildDirectory: directory)) { RootMarks = entries.Split(' ', StringSplitOptions.RemoveEmptyEntries) }
            .Migrate([new SourceFile($"{directory}/Build.cs", "using Nuke.Common;\nusing Nuke.Common.IO;\n" + source)]);

    [Theory]
    [InlineData("build", ".nuke .git")]
    [InlineData("build", ".nuke .git App.sln ../.git ../../Other.sln")]
    [InlineData("build", ".nuke App.sln")]
    [InlineData("build", ".nuke App.slnx")]
    [InlineData("build", ".nuke .tamp ../.git")] // the marker was followed
    [InlineData("tools/x/build", "tools/x/.nuke tools/x/.tamp .git")]
    [InlineData("eng/build", ".nuke .git other/Other.sln build/_build.sln")] // not above the build
    [InlineData(".", ".nuke .git")]
    [InlineData("build", ".git")] // no .nuke: --root or NUKE_ROOT, which the tool doesn't see
    [InlineData("build", "build/_build.sln .git")]
    [InlineData("build", "")]
    public void The_Same_Root_Has_No_Marker(string directory, string entries) =>
        Assert.DoesNotContain(Rooted(entries, directory).Report.Sites, s => s.RuleId == RootRule);

    [Theory]
    [InlineData("build", ".nuke ../../.git", "the folder that was migrated", "Here that is ../.. (seen from the folder that was migrated), because of .git.")]
    [InlineData("build", ".nuke ../All.sln ../../.git", "the folder that was migrated", "Here that is .. (seen from the folder that was migrated), because of All.sln.")]
    [InlineData("tools/x/build", "tools/x/.nuke .git", "tools/x", "Here that is the folder that was migrated, because of .git.")]
    [InlineData("build", "../.nuke ../../.git", ".. (seen from the folder that was migrated)", "Here that is ../.. (seen from the folder that was migrated), because of .git.")]
    [InlineData("build", ".nuke", "the folder that was migrated", "There is none, so the build stops where it needs the folder.")]
    public void A_Root_Further_Up_Is_Marked(string directory, string entries, string nuke, string tamp)
    {
        var marker = One(Rooted(entries, directory), RootRule);
        Assert.StartsWith($"RootDirectory is another folder in Tamp. NUKE's root directory was {nuke}, which has .nuke. Tamp's is the nearest folder with .git, .tamp or a solution in it, from the build's folder upwards. {tamp} ", marker, StringComparison.Ordinal);
        Assert.EndsWith($" To get NUKE's back, {Create}", marker, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("build", ".nuke .git build/_build.sln", "build, because of _build.sln.", "To get NUKE's back, move build/_build.sln beside .nuke and correct the paths in it, or delete it if nothing needs it. " + NotEnough)]
    [InlineData("eng/build", ".nuke .git eng/Eng.slnx", "eng, because of Eng.slnx.", "To get NUKE's back, move eng/Eng.slnx beside .nuke and correct the paths in it, or delete it if nothing needs it. " + NotEnough)]
    [InlineData("eng/build", ".nuke .git eng/Eng.sln eng/build/B.sln", "eng/build, because of B.sln.", "To get NUKE's back, move eng/build/B.sln and eng/Eng.sln beside .nuke and correct the paths in them, or delete those that nothing needs. " + NotEnough)]
    [InlineData("build", ".nuke ../.git build/_build.sln", "build, because of _build.sln.", NotEnough + " If nothing else marks NUKE's folder then, also " + Create)]
    [InlineData("build", ".nuke .git build/.tamp", "build, because of .tamp.", " Produces and a [Solution] start there now. build/.tamp marks a nearer folder too: delete a .tamp that a run left there, and where the build is in a git repository of its own, write the paths from that one (RootDirectory.Parent). " + NotEnough)]
    [InlineData("build", ".nuke .git build/_build.sln build/.git", "build, because of .git.", "if nothing needs it. build/.git marks a nearer folder too: ")]
    public void A_Root_Nearer_To_The_Build_Is_Marked(string directory, string entries, string tamp, string advice)
    {
        var marker = One(Rooted(entries, directory), RootRule);
        Assert.Contains($"Here that is {tamp}", marker, StringComparison.Ordinal);
        Assert.Contains(advice, marker, StringComparison.Ordinal);
        Assert.Equal(advice.Contains(Create, StringComparison.Ordinal), marker.Contains("git add", StringComparison.Ordinal));
    }

    [Fact]
    public void The_Marker_Is_Once_On_The_Class_That_Runs()
    {
        var result = Rooted(".nuke ../.git", source: "abstract class Shared : NukeBuild\n{\n    protected AbsolutePath Source => RootDirectory / \"src\";\n}\nclass Helper\n{\n}\n" + OneClass.Replace(": NukeBuild", ": Shared", StringComparison.Ordinal));
        var marker = One(result, RootRule);
        Assert.Contains($"\n// TAMP-MIGRATE({RootRule}): {marker}\nclass Build : Shared\n", result.Files[0].Text, StringComparison.Ordinal);
        Assert.Equal(Outcome.Assisted, Assert.Single(result.Report.Sites, s => s.RuleId == RootRule).Outcome);
        Assert.Contains(marker, result.Report.ToMarkdown(), StringComparison.Ordinal);

        // A second run changes nothing, whether the marker is still there or was dealt with.
        foreach (var text in new[] { result.Files[0].Text, result.Files[0].Text.Replace($"// TAMP-MIGRATE({RootRule}): {marker}\n", "", StringComparison.Ordinal) })
        {
            var second = new NukeMigrator(Mapping) { RootMarks = [".nuke", "../.git"] }.Migrate([new SourceFile("build/Build.cs", text)]);
            Assert.Equal(text, second.Files[0].Text);
            Assert.DoesNotContain(second.Report.Sites, s => s.RuleId == RootRule);
        }
    }

    // The parameters file that was read isn't NUKE's then.
    [Fact]
    public void A_Solutions_Path_Is_Not_Written_In_From_Another_Nuke_Folder()
    {
        var files = new Dictionary<string, string> { [Default] = "{ \"Solution\": \"App.sln\" }", ["App.sln"] = "" };
        var result = new NukeMigrator(Mapping, new MigrationOptions(BuildDirectory: "x/build")) { RootMarks = [".nuke", "App.sln", "x/.nuke", "x/.tamp"] }
            .Migrate([new SourceFile("x/build/Build.cs", NukeHeader + "    [Solution] readonly Solution Solution;\n}\n")], files.Keys, files.GetValueOrDefault);
        Assert.EndsWith(" Not written in: NUKE's root directory was another folder, with a .nuke of its own.", One(result, SolutionRule), StringComparison.Ordinal);
        Assert.DoesNotContain(result.Report.Sites, s => s.RuleId == RootRule);
    }

    [Fact]
    public void Code_Without_A_Build_Class_Has_No_Marker() =>
        Assert.DoesNotContain(Rooted(".nuke ../.git", source: "class Helper\n{\n}\n").Report.Sites, s => s.RuleId == RootRule);
}
