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

    // ------------------------------------------------------------------ files that are imported by name (#311)

    [Theory]
    [InlineData("usings.props", "build/usings.props")]
    [InlineData("$(MSBuildThisFileDirectory)sub\\usings.props", "build/sub/usings.props")]
    [InlineData("$(MSBuildProjectDirectory)/usings.props", "build/usings.props")]
    public void A_File_The_Project_Imports_From_The_Build_Directory_Is_Converted(string written, string path)
    {
        var (files, report) = Migrate((path, Props("<Using Include=\"Nuke.Common\" />")), ("build/_build.csproj", Project($"  <Import Project=\"{written}\" />\n")), ("build/Build.cs", Build));
        Assert.Equal(Props("<Using Include=\"Tamp\" />"), files[path]);
        Assert.Contains(path, report.ChangedFiles);
        Assert.DoesNotContain("<Using", files["build/_build.csproj"], StringComparison.Ordinal); // the file has it for the project
    }

    [Fact]
    public void A_File_The_Project_Imports_From_Elsewhere_Is_Left_And_Its_Items_Are_Taken_Out_Late()
    {
        var props = Props("<Using Include=\"Nuke.Common\" />");
        var (files, _) = Migrate(("eng/usings.props", props), ("build/_build.csproj", Project("  <Import Project=\"..\\eng\\usings.props\" />\n")), ("build/Build.cs", Build));
        Assert.Equal(props, files["eng/usings.props"]);
        var project = files["build/_build.csproj"];
        Assert.Contains("`eng/usings.props` " + ProjectUsings.SharedNote, project, StringComparison.Ordinal);
        Assert.Contains("<!-- eng/usings.props is read after this point, so", project, StringComparison.Ordinal);
        Assert.Contains("<Target Name=\"RemoveInheritedNukeUsings\"", project, StringComparison.Ordinal);
        Assert.Contains("<Using Remove=\"Nuke.Common\" />", project, StringComparison.Ordinal);
        Assert.Contains("<Using Include=\"Tamp\" />", project, StringComparison.Ordinal);
    }

    [Fact]
    public void An_Imported_File_Behind_A_Link_Out_Of_The_Build_Directory_Is_Not_Written()
    {
        var props = Props("<Using Include=\"Nuke.Common\" />");
        Write("shared/usings.props", props);
        Write("build/_build.csproj", Project("  <Import Project=\"link/usings.props\" />\n"));
        Write("build/Build.cs", Build);
        var link = DirectoryLink.Create(Path.Combine(_root, "build", "link"), Path.Combine(_root, "shared"));
        try
        {
            Assert.Equal(0, Program.Run(["nuke", "--root", _root, "--allow-dirty"], new NoCompiler()));

            Assert.Equal(props, File.ReadAllText(Path.Combine(_root, "shared", "usings.props")));
            Assert.Contains("`build/link/usings.props` " + ProjectUsings.SharedNote, File.ReadAllText(Path.Combine(_root, "build", "_build.csproj")), StringComparison.Ordinal);
        }
        finally { Directory.Delete(link); } // the link, not what it leads to
    }

    [Fact]
    public void An_Import_Of_An_Import_Is_Followed()
    {
        var (files, _) = Migrate(("Directory.Build.props", "<Project>\n  <Import Project=\"eng/a.props\" />\n</Project>\n"), ("eng/a.props", "<Project>\n  <Import Project=\"b.props\" />\n  <Import Project=\"a.props\" />\n</Project>\n"),
            ("eng/b.props", Props("<Using Include=\"Nuke.Common\" />")), ("build/_build.csproj", Project()), ("build/Build.cs", Build));
        Assert.Contains("`eng/b.props` " + ProjectUsings.SharedNote, files["build/_build.csproj"], StringComparison.Ordinal);
        Assert.Contains("    <Using Remove=\"Nuke.Common\" />\n    <Using Include=\"Tamp\" />\n", files["build/_build.csproj"], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("$(Eng)/usings.props")]
    [InlineData("*.props")]
    [InlineData("../../elsewhere.props")]
    public void An_Import_That_Cannot_Be_Followed_Is_Reported(string written)
    {
        var (_, report) = Migrate(("build/_build.csproj", Project($"  <Import Project=\"{written}\" />\n")), ("build/Build.cs", Build));
        var site = Assert.Single(report.Sites, s => s.Marker?.Contains($"imports `{written}`", StringComparison.Ordinal) == true);
        Assert.Equal(("build/_build.csproj", Outcome.Manual), (site.File, site.Outcome));
    }

    [Theory]
    [InlineData("build/_build.csproj")]
    [InlineData("build/Directory.Build.props")]
    [InlineData("Directory.Build.props")]
    public void A_Project_File_That_Is_Not_Xml_Is_Named(string path)
    {
        var files = new Dictionary<string, string> { ["build/_build.csproj"] = Project(), ["build/Build.cs"] = Build };
        files[path] = "<Project>\n  <ItemGroup>\n    <Using Include=\"Nuke.Common\" />\n";
        var result = new NukeMigrator(Mapping, new MigrationOptions(TampVersion: "1.21.2")).Migrate([new SourceFile("build/Build.cs", Build)], files.Keys, files.GetValueOrDefault);
        Assert.Single(result.Warnings, w => w.StartsWith($"{path} was skipped: it isn't valid XML (line ", StringComparison.Ordinal));
        Assert.Contains(result.Report.Sites, s => s.File == path && s.Outcome == Outcome.Manual);
    }

    // ------------------------------------------------------------------ Serilog, and NukeBuild itself

    [Fact]
    public void A_Serilog_Item_Goes_With_Nukes_Package()
    {
        var (files, _) = Migrate(("build/_build.csproj", Project(Items("<Using Include=\"Nuke.Common\" />", "<Using Include=\"Serilog\" />"))), ("build/Build.cs", Build.Replace("{ });", "{ Log.Information(\"x\"); });", StringComparison.Ordinal)));
        Assert.DoesNotContain("<Using Include=\"Serilog\"", files["build/_build.csproj"], StringComparison.Ordinal); // CS0246 in a generated file
        Assert.Contains("<!-- TAMP-MIGRATE(boilerplate.usings): `Serilog` was imported for every file of the build here.", files["build/_build.csproj"], StringComparison.Ordinal);
        Assert.Contains("// TAMP-MIGRATE(logging.serilog): ", files["build/Build.cs"], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("build/_build.csproj")]
    [InlineData("Directory.Build.props")]
    public void A_Serilog_Item_Of_A_Build_With_Its_Own_Serilog_Stays(string where)
    {
        const string Reference = "<PackageReference Include=\"Serilog.Sinks.Console\" Version=\"6.0.0\" />";
        var items = Items("<Using Include=\"Serilog\" />", where.StartsWith("build", StringComparison.Ordinal) ? Reference : "<None Include=\"x\" />");
        var (files, _) = Migrate(("build/_build.csproj", Project(items)), ("Directory.Build.props", Props(where.StartsWith("build", StringComparison.Ordinal) ? "<None Include=\"y\" />" : Reference)), ("build/Build.cs", "using Nuke.Common;\n" + Build));
        Assert.Contains("<Using Include=\"Serilog\" />", files["build/_build.csproj"], StringComparison.Ordinal);
    }

    [Fact]
    public void A_Static_Item_For_NukeBuild_Goes_And_Its_Names_Are_Written_Out()
    {
        var (files, report) = Migrate(("build/_build.csproj", Project(Items("<Using Include=\"Nuke.Common;Nuke.Common.IO\" />", "<Using Include=\"Nuke.Common.NukeBuild\" Static=\"true\" />"))),
            ("build/Build.cs", Build + "static class H\n{\n    public static AbsolutePath Out => RootDirectory / \"x\";\n}\n"));
        Assert.All(report.Markers, m => Assert.Equal("boilerplate.build-project", m.RuleId)); // every migrated project has it
        Assert.DoesNotContain("NukeBuild", files["build/_build.csproj"], StringComparison.Ordinal);
        Assert.Contains("Out => TampBuild.RootDirectory / \"x\";", files["build/Build.cs"], StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ the bytes of a file

    public static TheoryData<string> Encodings => ["latin1", "utf-16LE", "utf-16BE", "utf-8 BOM", "utf-8"];

    [Theory]
    [MemberData(nameof(Encodings))]
    public void A_Changed_File_Keeps_Its_Encoding(string name)
    {
        Encoding encoding = name switch
        {
            "latin1" => Encoding.Latin1,
            "utf-16LE" => new UnicodeEncoding(bigEndian: false, byteOrderMark: true),
            "utf-16BE" => new UnicodeEncoding(bigEndian: true, byteOrderMark: true),
            _ => new UTF8Encoding(name.EndsWith("BOM", StringComparison.Ordinal)),
        };
        // A declaration that names the encoding, for the one that nothing else gives away.
        var project = (name == "latin1" ? "<?xml version=\"1.0\" encoding=\"iso-8859-1\"?>\n" : "") + Project("  <!-- \u00fcber -->\n");
        var source = "using Nuke.Common;\n// h\u00e9llo\n" + Build;
        Directory.CreateDirectory(Path.Combine(_root, "build"));
        File.WriteAllText(Path.Combine(_root, "build", "Build.cs"), source, encoding);
        File.WriteAllText(Path.Combine(_root, "build", "_build.csproj"), project, encoding);

        Assert.Equal(0, Program.Run(["nuke", "--root", _root, "--allow-dirty"], new NoCompiler()));

        Assert.Equal(Bytes("using Tamp;\n// h\u00e9llo\n" + Build.Replace("NukeBuild", "TampBuild", StringComparison.Ordinal).Replace("Main() => Execute<Build>(x => x.A)", "Main(string[] args) => Execute<Build>(args)", StringComparison.Ordinal).Replace("_ => _.Exec", "_ => _.Default().Exec", StringComparison.Ordinal)),
            File.ReadAllBytes(Path.Combine(_root, "build", "Build.cs")));
        var after = File.ReadAllBytes(Path.Combine(_root, "build", "_build.csproj"));
        Assert.Equal(encoding.GetPreamble(), after[..encoding.GetPreamble().Length]);
        Assert.Contains("\u00fcber", encoding.GetString(after), StringComparison.Ordinal);
        Assert.Contains("Tamp.Core", encoding.GetString(after), StringComparison.Ordinal);

        byte[] Bytes(string text) => [.. encoding.GetPreamble(), .. encoding.GetBytes(text)];
    }

    [Fact]
    public void What_The_Migration_Does_Not_Change_In_The_Project_Stays_As_Written()
    {
        const string Odd = "  <PropertyGroup Label='x'   Condition=\"'$(A)' == ''\"><A>1</A   ></PropertyGroup>\n  <ItemGroup>\n    <Compile\n       Remove='x.cs'\n       />\n    <None Include='a&#x20;b.txt' /><!-- keep -->\n  </ItemGroup>\n";
        var (files, _) = Migrate(("build/_build.csproj", Project(Odd)), ("build/Build.cs", "using Nuke.Common;\n" + Build));
        Assert.Contains(Odd, files["build/_build.csproj"], StringComparison.Ordinal);
        Assert.DoesNotContain("Nuke.Common", files["build/_build.csproj"], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("<!ENTITY v \"9.0.4\">", "ENTITY v")]
    [InlineData("<!-- it's -->", "<!DOCTYPE Project [<!-- it's -->]>")] // an odd quote: the text doesn't divide into tags
    public void A_Project_With_A_Document_Type_Loses_Nothing(string subset, string kept)
    {
        var (files, _) = Migrate(("build/_build.csproj", $"<!DOCTYPE Project [{subset}]>\n" + Project("  <!-- keep -->\n")), ("build/Build.cs", "using Nuke.Common;\n" + Build));
        Assert.Contains(kept, files["build/_build.csproj"], StringComparison.Ordinal);
        Assert.Contains("<!-- keep -->", files["build/_build.csproj"], StringComparison.Ordinal);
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

    /// <summary>A name that only some majors of NUKE have, in a build of another: somebody else's.</summary>
    [Theory]
    [InlineData("8.1.4", false)]
    [InlineData("9.0.4", true)]
    [InlineData("[10.1.0]", true)]
    [InlineData("$(NukeVersion)", true)] // not known: said rather than left out
    public void A_Name_Counts_Where_The_Builds_Version_Of_Nuke_Has_It(string version, bool marked)
    {
        var (files, _) = Migrate(("build/_build.csproj", Project().Replace("9.0.4", version, StringComparison.Ordinal)),
            ("build/Build.cs", "using Nuke.Common;\nusing Nuke.Common.Tooling;\n" + Build + "static class M { public static object O = Options.Create(1); }\n"));
        Assert.Equal(marked, files["build/Build.cs"].Contains("(boilerplate.unmapped-name): Options.Create: ", StringComparison.Ordinal));
    }

    /// <summary>The second run has no reference to NUKE to read a version from, and changes nothing (<see cref="Migrate"/>).</summary>
    [Theory]
    [InlineData("8.1.4", true)]
    [InlineData("9.0.4", false)]
    public void A_Name_Of_One_Major_Beside_One_Of_All_Is_The_Same_On_A_Second_Run(string version, bool marked)
    {
        var (files, _) = Migrate(("build/_build.csproj", Project().Replace("9.0.4", version, StringComparison.Ordinal)),
            ("build/Build.cs", "using Nuke.Common;\nusing Nuke.Common.Tools.CloudFoundry;\nusing Nuke.Common.Tools.SignTool;\n" + Build + "static class M { public static object O = $\"{typeof(SignToolDigestAlgorithm)}{typeof(HealthCheckType)}\"; }\n"));
        var names = $"SignToolDigestAlgorithm{(marked ? ", HealthCheckType" : "")}: ";
        Assert.Contains("(boilerplate.unmapped-tool): " + names, files["build/Build.cs"], StringComparison.Ordinal);

        var (_, later) = Migrate([.. files.Select(f => (f.Key, f.Value))]);
        Assert.StartsWith(names, Assert.Single(later.Sites, s => s.RuleId == "boilerplate.unmapped-tool").Marker, StringComparison.Ordinal);
    }

    [Fact]
    public void The_Major_Of_Nuke_Is_Read_From_Central_Versions_Too()
    {
        var (files, _) = Migrate(("build/_build.csproj", Project().Replace(" Version=\"9.0.4\"", "", StringComparison.Ordinal)),
            ("Directory.Packages.props", Props("<PackageVersion Include=\"Nuke.Common\" Version=\"8.1.4\" />")),
            ("build/Build.cs", "using Nuke.Common;\nusing Nuke.Common.Tooling;\n" + Build + "static class M { public static object O = Options.Create(1); }\n"));
        Assert.DoesNotContain("boilerplate.unmapped-name", files["build/Build.cs"], StringComparison.Ordinal);
    }

    [Fact]
    public void A_Serilog_Reference_Counts_However_Its_Id_Is_Written()
    {
        var project = Project(Items("<Using Include=\"Serilog\" />", "<PackageReference Include=\"serilog\" Version=\"4.2.0\" />"));
        var (files, _) = Migrate(("build/_build.csproj", project), ("build/Build.cs", "using Nuke.Common;\n" + Build));
        Assert.Contains("<Using Include=\"Serilog\" />", files["build/_build.csproj"], StringComparison.Ordinal);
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

    // ------------------------------------------------------------------ Serilog's logger in a build with its own reference (#363)

    private const string SerilogReference = "<PackageReference Include=\"Serilog\" Version=\"4.2.0\" />";
    private const string ConsoleReference = "<PackageReference Include=\"Serilog.Sinks.Console\" Version=\"6.0.0\" />";
    private const string SetLogger = "Log.Logger = new LoggerConfiguration().WriteTo.Console().CreateLogger();";

    private static string Logs(string body, string members = "") => "using Serilog;\n\n" + Build.Replace("{ });", "{ " + body + " });", StringComparison.Ordinal).Replace("    Target A", members + "    Target A", StringComparison.Ordinal);

    private static int Markers(Dictionary<string, string> files, string id) => files.Where(f => f.Key.EndsWith(".cs", StringComparison.Ordinal)).Sum(f => f.Value.Split($"// TAMP-MIGRATE({id}): ").Length - 1);

    [Theory]
    [InlineData("Log.Information(\"x\"); Log.Error(\"y\");")]
    [InlineData("Log.Write(Serilog.Events.LogEventLevel.Error, \"x\"); Log.ForContext(\"a\", 1).Error(\"y\");")]
    [InlineData("Serilog.Log.Debug(\"x\");")]
    [InlineData("Log.Logger = Log.ForContext(\"a\", 1); Log.Information(\"x\");")]
    public void A_Build_That_Never_Sets_Its_Logger_Has_One_Marker_On_Its_Class(string body)
    {
        var (files, report) = Migrate(("build/_build.csproj", Project(Items(SerilogReference))), ("build/Build.cs", Logs(body)), ("build/More.cs", "static class More { static void Go() => Serilog.Log.Information(\"z\"); }\n"));

        Assert.Equal(1, Markers(files, "logging.serilog-logger"));
        Assert.Equal(1, files["build/Build.cs"].Split("// TAMP-MIGRATE(").Length - 1); // none at a call
        Assert.Matches(@"TAMP-MIGRATE\(logging\.serilog-logger\): [^\n]*" + System.Text.RegularExpressions.Regex.Escape(SetLogger) + @"[^\n]*Serilog\.Sinks\.Console: reference that too\.\nclass Build ", files["build/Build.cs"]);
        Assert.Contains(body, files["build/Build.cs"], StringComparison.Ordinal);
        Assert.Contains(report.Markers, m => m is { File: "build/Build.cs", RuleId: "logging.serilog-logger", Outcome: Outcome.Assisted });
    }

    [Theory]
    [InlineData("build/_build.csproj", ConsoleReference)]
    [InlineData("Directory.Build.props", SerilogReference)]
    [InlineData("build/_build.csproj", "<PackageReference Include=\"Serilog\" Version=\"4.2.0\" Condition=\"'$(X)' == ''\" />")]
    [InlineData("build/_build.csproj", "<PackageReference Include=\"Serilog\" />")] // its version is in Directory.Packages.props
    public void Any_Reference_To_Serilog_Counts_And_A_Sink_That_Is_There_Is_Not_Asked_For(string file, string reference)
    {
        var (files, _) = Migrate(("Directory.Build.props", file == "Directory.Build.props" ? Props(reference) : Props()), ("build/_build.csproj", Project(file == "Directory.Build.props" ? "" : Items(reference))), ("build/Build.cs", Logs("Log.Information(\"x\");")));

        Assert.Equal(1, Markers(files, "logging.serilog-logger"));
        Assert.Equal(0, Markers(files, "logging.serilog"));
        Assert.Equal(reference != ConsoleReference, files["build/Build.cs"].Contains("reference that too", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Log.Information(\"x\");", "    public Build() => " + SetLogger + "\n")]
    [InlineData("if (IsServerBuild) " + SetLogger + " Log.Information(\"x\");", "")] // not evaluated
    [InlineData("var x = " + "1;", "")]
    [InlineData("var log = new LoggerConfiguration().CreateLogger(); log.Information(\"x\");", "")]
    public void A_Build_That_Sets_It_Or_Does_Not_Log_Through_It_Has_No_Marker(string body, string members)
    {
        var (files, report) = Migrate(("build/_build.csproj", Project(Items(SerilogReference))), ("build/Build.cs", Logs(body, members)));

        Assert.DoesNotContain(report.Sites, s => s.RuleId.StartsWith("logging.", StringComparison.Ordinal));
        Assert.Contains(body, files["build/Build.cs"], StringComparison.Ordinal);
    }

    [Fact]
    public void Without_The_Reference_The_Names_Are_Marked_And_Not_The_Build()
    {
        var (files, _) = Migrate(("Directory.Packages.props", Props("<PackageVersion Include=\"Serilog\" Version=\"4.2.0\" />")), ("build/_build.csproj", Project()), ("build/Build.cs", Logs("Log.CloseAndFlush();")));

        Assert.Equal((1, 0), (Markers(files, "logging.serilog-names"), Markers(files, "logging.serilog-logger")));
    }

    [Fact]
    public void The_Marker_Does_Not_Come_Back_When_It_Was_Followed_And_Removed()
    {
        var project = ("build/_build.csproj", Project(Items(SerilogReference, ConsoleReference)));
        var (files, _) = Migrate(project, ("build/Build.cs", Logs("Log.Information(\"x\");")));
        var done = string.Join("\n", files["build/Build.cs"].Split('\n').Where(l => !l.Contains("TAMP-MIGRATE", StringComparison.Ordinal))).Replace("    Target A", "    public Build() => " + SetLogger + "\n    Target A", StringComparison.Ordinal);

        var (again, report) = Migrate(("build/_build.csproj", files["build/_build.csproj"]), ("build/Build.cs", done));

        Assert.Equal(done, again["build/Build.cs"]);
        Assert.DoesNotContain(report.Sites, s => s.RuleId.StartsWith("logging.", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("<ProjectReference Include=\"../lib/lib.csproj\" />", true)]
    [InlineData("<None Include=\"x\" />", false)]
    public void The_Configuration_Marker_Speaks_Of_A_Referenced_Project_Only_Where_There_Is_One(string item, bool says)
    {
        const string Template = "using Nuke.Common.Tooling;\n\npublic class Configuration : Enumeration\n{\n    public static Configuration Debug = new Configuration { Value = nameof(Debug) };\n    public static Configuration Release = new Configuration { Value = nameof(Release) };\n}\n";
        var (files, _) = Migrate(("build/_build.csproj", Project(Items(item))), ("build/Configuration.cs", Template), ("build/Build.cs", Build.Replace("    Target A", "    [Parameter] readonly Configuration Configuration = Configuration.Debug;\n    Target A", StringComparison.Ordinal)));

        Assert.Equal(1, Markers(files, "boilerplate.configuration-class"));
        Assert.Equal(says, files["build/Build.cs"].Contains("If Enumeration came from a project that this build references, it was not NUKE's: put your Configuration class back.", StringComparison.Ordinal));
    }
}
