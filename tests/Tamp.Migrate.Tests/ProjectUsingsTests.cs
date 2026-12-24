using System.Text;
using Tamp.Migrate.Mapping;
using Tamp.Migrate.Report;
using Tamp.Migrate.Rewriting;
using Tamp.Migrate.Verify;
using Xunit;

namespace Tamp.Migrate.Tests;

/// <summary>
/// The <c>&lt;Using&gt;</c> items of a build project and of the Directory.Build files it takes in (#234): which files are
/// read, which are written, and what is left of them. <see cref="BuildStartTests"/> compiles a build that inherits them.
/// </summary>
public sealed class ProjectUsingsTests : IDisposable
{
    private static readonly MigrationMapping Mapping = MigrationMapping.LoadEmbedded();

    private readonly string _root = Directory.CreateTempSubdirectory("tamp-migrate-usings-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the OS temp directory */ }
    }

    private const string Build = "class Build : NukeBuild\n{\n    public static int Main() => Execute<Build>(x => x.A);\n    Target A => _ => _.Executes(() => { });\n}\n";
    private const string Import = "  <Import Project=\"$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildThisFileDirectory)../'))\" />\n";

    private static string Project(string body = "") =>
        "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n  <ItemGroup>\n    <PackageReference Include=\"Nuke.Common\" Version=\"9.0.4\" />\n  </ItemGroup>\n" + body + "</Project>\n";

    private static string Items(params string[] items) => "  <ItemGroup>\n" + string.Concat(items.Select(i => $"    {i}\n")) + "  </ItemGroup>\n";

    private static string Props(params string[] items) => "<Project>\n" + Items(items) + "</Project>\n";

    // The migrated files. A second run changes none of them.
    private static (Dictionary<string, string> Files, MigrationReport Report) Migrate(params (string Path, string Text)[] files)
    {
        var (after, report) = Once(files.ToDictionary(f => f.Path, f => f.Text));
        var (again, second) = Once(after);
        Assert.Equal(after, again);
        Assert.Empty(second.ChangedFiles);
        return (after, report);

        static (Dictionary<string, string>, MigrationReport) Once(Dictionary<string, string> files)
        {
            var result = new NukeMigrator(Mapping, new MigrationOptions(TampVersion: "1.21.2")).Migrate(
                files.Where(f => f.Key.StartsWith("build/", StringComparison.Ordinal) && f.Key.EndsWith(".cs", StringComparison.Ordinal)).Select(f => new SourceFile(f.Key, f.Value)).ToList(),
                files.Keys, files.GetValueOrDefault);
            var after = new Dictionary<string, string>(files);
            foreach (var f in result.Files) after[f.Path] = f.Text;
            foreach (var g in result.Generated) after[g.Path] = g.Text;
            return (after, result.Report);
        }
    }

    // ------------------------------------------------------------------ files other projects use

    [Fact]
    public void A_Props_File_Above_The_Build_Is_Not_Changed_And_The_Project_Takes_Its_Items_Out()
    {
        var props = Props("<Using Include='Nuke.Common'/>", "<Using Include='Nuke.Common.Utilities;System.Text'/>", "<Using Include='Nuke.Common.Tools.DotNet.DotNetTasks' Static='true'/>");
        var (files, report) = Migrate(("Directory.Build.props", props), ("build/_build.csproj", Project()), ("build/Build.cs", Build));

        Assert.Equal(props, files["Directory.Build.props"]);
        Assert.DoesNotContain("Directory.Build.props", report.ChangedFiles);
        var project = files["build/_build.csproj"];
        Assert.Contains("  <ItemGroup>\n    <Using Remove=\"Nuke.Common;Nuke.Common.Utilities;Nuke.Common.Tools.DotNet.DotNetTasks\" />\n    <Using Include=\"Tamp\" />\n    <Using Include=\"Tamp.NetCli.V10\" />\n  </ItemGroup>\n", project, StringComparison.Ordinal);
        Assert.Contains("  <!-- TAMP-MIGRATE(boilerplate.usings): `Directory.Build.props` " + ProjectUsings.SharedNote, project, StringComparison.Ordinal);
        Assert.Contains("<!-- TAMP-MIGRATE(boilerplate.usings): `Nuke.Common.Utilities` was imported", project, StringComparison.Ordinal);
        Assert.Contains("<PackageReference Include=\"Tamp.NetCli.V10\"", project, StringComparison.Ordinal);
        Assert.Contains(report.Sites, s => s is { File: "build/_build.csproj", RuleId: "boilerplate.usings", Outcome: Outcome.Assisted });
    }

    [Fact]
    public void An_Item_From_A_Targets_File_Is_Taken_Out_While_The_Build_Runs()
    {
        var targets = Props("<Using Include=\"Nuke.Common\" />");
        var (files, _) = Migrate(("Directory.Build.targets", targets), ("build/_build.csproj", Project()), ("build/Build.cs", Build));

        Assert.Equal(targets, files["Directory.Build.targets"]);
        Assert.Contains("  <Target Name=\"RemoveInheritedNukeUsings\" BeforeTargets=\"GenerateGlobalUsings\">\n    <ItemGroup>\n      <Using Remove=\"Nuke.Common\" />\n    </ItemGroup>\n  </Target>\n", files["build/_build.csproj"], StringComparison.Ordinal);
        Assert.Contains("    <Using Include=\"Tamp\" />\n", files["build/_build.csproj"], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", false)] // a nearer file, and MSBuild looks no further
    [InlineData(Import, true)]
    public void Only_A_File_The_Project_Imports_Counts(string import, bool imported)
    {
        var root = Props("<Using Include=\"Nuke.Common\" />");
        var near = $"<Project>\n{import}</Project>\n";
        var (files, _) = Migrate(("Directory.Build.props", root), ("build/Directory.Build.props", near), ("build/_build.csproj", Project()), ("build/Build.cs", "using Nuke.Common;\n\n" + Build));

        Assert.Equal((root, near), (files["Directory.Build.props"], files["build/Directory.Build.props"]));
        Assert.Equal(imported, files["build/_build.csproj"].Contains("<Using Remove=\"Nuke.Common\" />", StringComparison.Ordinal));
    }

    [Fact]
    public void What_The_Project_Takes_Out_Already_Is_Not_Inherited()
    {
        var (files, _) = Migrate(("Directory.Build.props", Props("<Using Include='Nuke.Common'/>")), ("build/_build.csproj", Project(Items("<Using Remove=\"Nuke.Common\" />"))),
            ("build/Build.cs", "using Nuke.Common;\n\n" + Build));
        Assert.DoesNotContain("<Using Include", files["build/_build.csproj"], StringComparison.Ordinal);
        Assert.DoesNotContain("(boilerplate.usings)", files["build/_build.csproj"], StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ whose namespace it is

    [Theory]
    [InlineData("Directory.Build.props")]
    [InlineData("build/Directory.Build.props")]
    [InlineData("build/_build.csproj")]
    public void A_Namespace_That_Is_Not_Nukes_Is_Left_Alone(string at)
    {
        const string Item = "<Using Include=\"Nuke.MyCompany.Stuff\" />";
        var files = new Dictionary<string, string>
        {
            ["build/_build.csproj"] = Project(), ["build/Build.cs"] = "using Nuke.Common;\n\n" + Build,
            ["build/Stuff.cs"] = "namespace Nuke.MyCompany.Stuff\n{\n    public static class Thing { public static void Do() { } }\n}\n",
        };
        files[at] = at.EndsWith(".csproj", StringComparison.Ordinal) ? Project(Items(Item)) : Props(Item);
        var (after, _) = Migrate(files.Select(f => (f.Key, f.Value)).ToArray());

        Assert.Contains("    " + Item + "\n", after[at], StringComparison.Ordinal);
        Assert.DoesNotContain("(boilerplate.usings)", after["build/_build.csproj"], StringComparison.Ordinal);
        Assert.DoesNotContain("Remove=", after["build/_build.csproj"], StringComparison.Ordinal);
    }

    [Fact]
    public void One_Of_Nukes_That_The_Build_Declares_Too_Stays_Beside_Tamps()
    {
        var (files, _) = Migrate(("build/_build.csproj", Project(Items("<Using Include=\"Nuke.Common\" />"))), ("build/Build.cs", Build),
            ("build/More.cs", "namespace Nuke { namespace Common { static class More { } } }\n"));
        Assert.Contains("<Using Include=\"Nuke.Common;Tamp\" />", files["build/_build.csproj"], StringComparison.Ordinal);
    }

    [Fact]
    public void A_Full_Name_In_A_Namespace_Of_The_Builds_Own_Is_Not_Marked()
    {
        const string Uses = "    Target B => _ => _.Executes(() => { Helper.Do(); Nuke.Acme.Util.Helper.Do(); });\n    Nuke.Acme.Util.Helper2 H;\n    Nuke.Common.Extra.Own O;\n";
        var (files, _) = Migrate(("build/_build.csproj", Project()),
            ("build/Build.cs", "using Nuke.Common;\n\nnamespace Nuke.Acme;\n\n" + Build.Replace("    Target A", Uses + "    Target A", StringComparison.Ordinal)),
            ("build/Helper.cs", "namespace Nuke.Acme.Util { public static class Helper { public static void Do() { } } public class Helper2 { } }\nnamespace Nuke.Common.Extra { public class Own { } }\n"));
        Assert.Contains(Uses, files["build/Build.cs"], StringComparison.Ordinal);
        Assert.DoesNotContain(NukeMigrator.MarkerPrefix, files["build/Build.cs"], StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ conditions

    [Fact]
    public void Items_Under_Different_Conditions_Are_Not_Duplicates()
    {
        const string Never = "  <ItemGroup Condition=\"'$(Never)' == 'true'\">\n    <Using Include=\"Nuke.Common\" />\n  </ItemGroup>\n";
        var (files, _) = Migrate(("build/_build.csproj", Project(Never + Items("<Using Include=\"Nuke.Common\" />", "<Using Include=\"Nuke.Common.IO\" />",
            "<Using Include=\"Nuke.Common.Git\" Condition=\"'$(A)' == 'x'\" />", "<Using Include=\"Nuke.Common.Tooling\" Condition=\"'$(A)' != 'x'\" />"))), ("build/Build.cs", Build));
        Assert.Contains(Never.Replace("Nuke.Common", "Tamp", StringComparison.Ordinal)
            + Items("<Using Include=\"Tamp\" />", "<Using Include=\"Tamp\" Condition=\"'$(A)' == 'x'\" />", "<Using Include=\"Tamp\" Condition=\"'$(A)' != 'x'\" />"), files["build/_build.csproj"], StringComparison.Ordinal);
    }

    [Fact]
    public void An_Inherited_Items_Condition_Goes_With_It()
    {
        var (files, _) = Migrate(("build/_build.csproj", Project()), ("build/Build.cs", Build),
            ("Directory.Build.props", "<Project>\n  <ItemGroup Condition=\"'$(MSBuildProjectName)' == 'Tools'\">\n    <Using Include=\"Nuke.Common.IO\" />\n  </ItemGroup>\n"
                + "  <ItemGroup Condition=\"'$(MSBuildProjectName)' == '_build'\">\n    <Using Include=\"Nuke.Common\" />\n  </ItemGroup>\n</Project>\n"));
        Assert.Contains("    <Using Include=\"Tamp\" Condition=\"'$(MSBuildProjectName)' == 'Tools'\" />\n    <Using Include=\"Tamp\" Condition=\"'$(MSBuildProjectName)' == '_build'\" />\n",
            files["build/_build.csproj"], StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ the text around the items

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void Nothing_But_The_Items_Changes_In_A_File_Of_The_Builds_Directory(string eol)
    {
        const string Before = "<?xml version='1.0' encoding='utf-8'?>\n<!-- lic -->\n<Project>\n  <PropertyGroup   Label='a > b'\n     Condition=\" '$(A)' != '' \" >\n    <B></B><C/>\n  </PropertyGroup>\n"
            + "  <ItemGroup><Using Include='Nuke.Common'/></ItemGroup>\n  <ItemGroup>\n    <Using\n       Include = 'Nuke.Common.Git;System.Text'\n       Condition=\"'$(A)' == ''\"/>\n    <Using Include='Nuke.Common.IO'/>\n"
            + "    <Using Include='Nuke.Common.Tools.DotNet.DotNetTasks' Static='true'/>\n    <Using Include='Nuke.Common.Utilities'><!-- x --></Using> <!-- y -->\n  </ItemGroup>\n</Project>\n<!-- end -->\n\n";
        const string After = "<?xml version='1.0' encoding='utf-8'?>\n<!-- lic -->\n<Project>\n  <PropertyGroup   Label='a > b'\n     Condition=\" '$(A)' != '' \" >\n    <B></B><C/>\n  </PropertyGroup>\n"
            + "  <ItemGroup><Using Include='Tamp'/></ItemGroup>\n  <ItemGroup>\n    <Using\n       Include = 'System.Text;Tamp'\n       Condition=\"'$(A)' == ''\"/>\n"
            + "    <Using Include='Tamp.NetCli.V10'/>\n    <!-- TAMP-MIGRATE(boilerplate.usings): `Nuke.Common.Utilities` was imported for every file of the build here, and has no Tamp mapping, so it is gone. Replace what the build uses from it. --> <!-- y -->\n  </ItemGroup>\n</Project>\n<!-- end -->\n\n";
        Write("build/_build.csproj", Project());
        Write("build/Build.cs", Build);
        var props = Path.Combine(_root, "build", "Directory.Build.props");
        File.WriteAllText(props, Before.ReplaceLineEndings(eol), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        Assert.Equal(0, Program.Run(["nuke", "--root", _root, "--allow-dirty"], new NoCompiler()));

        Assert.Equal([0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(After.ReplaceLineEndings(eol))], File.ReadAllBytes(props));
        const string Said = "its <Using> items of NUKE's namespaces, and nothing else in it";
        Assert.Contains($"| `build/Directory.Build.props` | {Said} |", File.ReadAllText(Path.Combine(_root, "tamp-migration.md")), StringComparison.Ordinal);
        using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(_root, "tamp-migration.json")));
        var other = Assert.Single(json.RootElement.GetProperty("otherChangedFiles").EnumerateArray());
        Assert.Equal(("build/Directory.Build.props", Said), (other.GetProperty("file").GetString(), other.GetProperty("change").GetString()));
    }

    [Fact]
    public void Each_File_That_Is_Neither_Source_Nor_Project_Is_Announced()
    {
        var (_, report) = Migrate(("build/_build.csproj", Project()), ("build/Build.cs", Build), ("build/Directory.Build.props", Props("<Using Include=\"Nuke.Common\" />")),
            ("build.sh", "nuke\n"), (".config/dotnet-tools.json", "{ \"version\": 1, \"isRoot\": true, \"tools\": {} }\n"));
        Assert.Equal(["also changed build/Directory.Build.props: its <Using> items of NUKE's namespaces, and nothing else in it.", "also changed .config/dotnet-tools.json: dotnet-tamp was added to the tool manifest."],
            Program.Notices(report, dryRun: false));
        Assert.StartsWith("would also change build/Directory.Build.props: ", Program.Notices(report, dryRun: true).First(), StringComparison.Ordinal);
    }

    private void Write(string path, string text)
    {
        var full = Path.Combine([_root, .. path.Split('/')]);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    private sealed class NoCompiler : IBuildCompiler
    {
        public CompileResult Compile(string project, TimeSpan timeout) => throw new InvalidOperationException("nothing is verified here");
        public BuildStart Start(string root, string projectPath, TimeSpan timeout) => throw new InvalidOperationException("nor started");
    }
}
