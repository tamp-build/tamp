using Microsoft.CodeAnalysis;
using Tamp.Migrate.Report;
using Tamp.Migrate.Rewriting;
using Xunit;

namespace Tamp.Migrate.Tests;

/// <summary>
/// #234: a NUKE build whose namespaces come from a <c>global using</c>, a <c>&lt;Using&gt;</c> item of the project, a
/// <c>global::</c> name or an alias. What one file imports for the others has to stay imported for the others.
/// </summary>
public sealed partial class ComponentsTests
{
    private const string BuildWithoutUsings = "class Build : NukeBuild\n{\n    public static int Main() => Execute<Build>(x => x.Compile);\n\n"
        + "    [Solution] readonly Solution Solution;\n    [Parameter] readonly string Feed = IsLocalBuild ? \"local\" : \"ci\";\n\n"
        + "    Target Compile => _ => _\n        .Executes(() => DotNetBuild(s => s.SetProjectFile(Solution)));\n}\n";

    // The files of a build, by path. A project or props file is passed the way the command passes it.
    private static (Dictionary<string, string> Files, MigrationResult Result) MigrateAll(IReadOnlyDictionary<string, string> files)
    {
        var result = new NukeMigrator(Mapping, new MigrationOptions(TampVersion: "1.21.2")).Migrate(
            files.Where(f => f.Key.EndsWith(".cs", StringComparison.Ordinal)).Select(f => new SourceFile(f.Key, f.Value)).ToList(),
            files.Keys, files.GetValueOrDefault);
        var after = files.ToDictionary(f => f.Key, f => f.Value);
        foreach (var f in result.Files) after[f.Path] = f.Text;
        foreach (var g in result.Generated) after[g.Path] = g.Text;
        return (after, result);
    }

    private static Dictionary<string, string> Migrated(IReadOnlyDictionary<string, string> files)
    {
        var (after, _) = MigrateAll(files);
        var (again, second) = MigrateAll(after);
        Assert.Equal(after, again); // a second run changes nothing
        Assert.Empty(second.Report.ChangedFiles);
        return after;
    }

    private static string[] Sources(Dictionary<string, string> files) => files.Where(f => f.Key.EndsWith(".cs", StringComparison.Ordinal)).Select(f => f.Value).ToArray();

    // What the SDK writes to obj/ for the project's <Using> items.
    private static string ProjectUsings(string project) => string.Concat(System.Xml.Linq.XDocument.Parse(project).Descendants("Using").Select(u =>
        $"global using {(u.Attribute("Static") is null ? "" : "static ")}{(u.Attribute("Alias") is { } a ? a.Value + " = " : "")}{u.Attribute("Include")!.Value};\n"));

    private static List<string> Errors(params string[] sources) => Diagnostics(DiagnosticSeverity.Error, NullableContextOptions.Disable, sources);

    [Fact]
    public void Global_Usings_Stay_Global_And_The_Other_Files_Compile()
    {
        var files = Migrated(new Dictionary<string, string>
        {
            ["build/GlobalUsings.cs"] = "// Shared by every file.\nglobal using System;\nglobal using Nuke.Common;\nglobal using Nuke.Common.ProjectModel;\nglobal using static Nuke.Common.Tools.DotNet.DotNetTasks;\n",
            ["build/Build.cs"] = BuildWithoutUsings,
        });

        Assert.Equal("// Shared by every file.\nglobal using System;\nglobal using Tamp;\nglobal using Tamp.NetCli.V10;\n", files["build/GlobalUsings.cs"]);
        Assert.Contains("DotNet.Build(s => s.SetProject(Solution))", files["build/Build.cs"], StringComparison.Ordinal);
        Assert.DoesNotContain(NukeMigrator.MarkerPrefix, files["build/Build.cs"], StringComparison.Ordinal);
        Assert.Empty(Errors(Sources(files)));
    }

    [Fact]
    public void Global_And_Plain_Usings_In_One_File_Keep_Their_Order()
    {
        // CS8915: a global using may not follow a plain one.
        var files = Migrated(new Dictionary<string, string>
        {
            ["build/Build.cs"] = "global using Nuke.Common;\nusing Nuke.Common.IO;\nusing static Nuke.Common.Tools.DotNet.DotNetTasks;\n\n" + BuildWithoutUsings,
        });

        Assert.StartsWith("global using Tamp;\nusing Tamp.NetCli.V10;\n\nclass Build", files["build/Build.cs"], StringComparison.Ordinal);
        Assert.Empty(Errors(Sources(files)));
    }

    [Fact]
    public void A_Global_Tool_Using_Stays_While_Any_File_Has_A_Call_Left()
    {
        var files = Migrated(new Dictionary<string, string>
        {
            ["build/GlobalUsings.cs"] = "global using Nuke.Common;\nglobal using static Nuke.Common.Tools.DotNet.DotNetTasks;\n",
            ["build/Build.cs"] = "class Build : NukeBuild\n{\n    Target A => _ => _.Executes(() => DotNetToolRestore());\n}\n",
        });

        Assert.Equal("global using Tamp;\nglobal using Tamp.NetCli.V10;\n"
            + "// TAMP-MIGRATE(tool.dotnet): Kept while a DotNetTasks call in this build is unconverted; remove it once they're ported.\n"
            + "global using static Nuke.Common.Tools.DotNet.DotNetTasks;\n", files["build/GlobalUsings.cs"]);
        Assert.Empty(Unflagged(Sources(files)));
    }

    [Fact]
    public void A_Global_Components_Using_Stays_Global_With_Its_Bodies()
    {
        var files = Migrated(new Dictionary<string, string>
        {
            ["build/GlobalUsings.cs"] = "global using Nuke.Common;\nglobal using Nuke.Components;\n",
            ["build/Build.cs"] = "public class Build : NukeBuild, ICompile\n{\n}\n",
        });

        Assert.Equal("global using Tamp;\n" + InterfacesMarker + "global using Tamp.Components;\nglobal using Tamp.Components.NetCli.V10;\n", files["build/GlobalUsings.cs"]);
        Assert.Empty(Errors(Sources(files)));
    }

    [Fact]
    public void A_Using_Written_With_Global_Colon_Colon_Is_Converted()
    {
        var files = Migrated(new Dictionary<string, string>
        {
            ["build/Build.cs"] = "using global::Nuke.Common;\nusing global::Nuke.Common.ProjectModel;\nusing static global::Nuke.Common.Tools.DotNet.DotNetTasks;\n\n" + BuildWithoutUsings,
        });
        Assert.StartsWith("using Tamp;\nusing Tamp.NetCli.V10;\n\nclass Build : TampBuild", files["build/Build.cs"], StringComparison.Ordinal);
        Assert.Empty(Errors(Sources(files)));
    }

    [Fact]
    public void An_Alias_Of_A_Mapped_Namespace_Names_The_Tamp_One()
    {
        var files = Migrated(new Dictionary<string, string>
        {
            ["build/Build.cs"] = "using NC = Nuke.Common;\nusing IO = global::Nuke.Common.IO;\n\nclass Build : NC.NukeBuild\n{\n    [NC.Parameter] readonly string Feed;\n"
                + "    IO.AbsolutePath Out => RootDirectory / \"out\";\n    NC.IO.AbsolutePath Other => Out;\n    NC.Target A => _ => _.Executes(() => { });\n}\n",
        });

        var build = files["build/Build.cs"];
        Assert.Contains("using NC = Tamp;\nusing IO = global::Tamp;\n", build, StringComparison.Ordinal);
        Assert.Contains("    Tamp.AbsolutePath Other => Out;\n", build, StringComparison.Ordinal);
        Assert.DoesNotContain("Nuke", build, StringComparison.Ordinal);
        Assert.Empty(Errors(build));
    }

    [Fact]
    public void Names_Written_In_Full_Follow_Their_Namespace_Or_Are_Marked()
    {
        var files = Migrated(new Dictionary<string, string>
        {
            ["build/Build.cs"] = "class Build : Nuke.Common.NukeBuild\n{\n    [global::Nuke.Common.Parameter] readonly string Feed;\n    Nuke.Common.IO.AbsolutePath Out => RootDirectory / \"out\";\n"
                + "    Nuke.Common.Tooling.IProcess Run() => null;\n    void Log() => Nuke.Common.Logger.Info(\"x\");\n}\n",
        });

        var build = files["build/Build.cs"];
        Assert.Contains("[global::Tamp.Parameter]", build, StringComparison.Ordinal);
        Assert.Contains("    Tamp.AbsolutePath Out", build, StringComparison.Ordinal);
        Assert.Contains("    // TAMP-MIGRATE(boilerplate.usings): `Nuke.Common.Tooling.IProcess` ", build, StringComparison.Ordinal);
        Assert.Contains("    // TAMP-MIGRATE(boilerplate.usings): `Nuke.Common.Logger.Info` ", build, StringComparison.Ordinal);
        Assert.Contains("class Build : Tamp.TampBuild\n", build, StringComparison.Ordinal);
        Assert.Empty(Unflagged(build));
    }

    [Fact]
    public void A_Target_Typed_Through_An_Alias_Or_In_Full_Gets_The_Default()
    {
        foreach (var type in new[] { "NC.Target", "Nuke.Common.Target" })
        {
            var files = Migrated(new Dictionary<string, string> { ["build/Build.cs"] =
                $"using NC = Nuke.Common;\n\nclass Build : NC.NukeBuild\n{{\n    static int Main() => Execute<Build>(x => x.Go);\n\n    {type} Go => _ => _.Executes(() => {{ }});\n}}\n" });
            Assert.Contains("Go => _ => _.Default().Executes(", files["build/Build.cs"], StringComparison.Ordinal);
            Assert.DoesNotContain(NukeMigrator.MarkerPrefix, files["build/Build.cs"], StringComparison.Ordinal);
        }
    }

    // Tamp.Logger is not NUKE's Logger, nor Tamp.LogLevel its LogLevel: the same name isn't enough to requalify.
    [Theory]
    [InlineData("object L => Nuke.Common.LogLevel.Error;")]
    [InlineData("Nuke.Common.LogLevel L;")]
    public void A_Name_Tamp_Uses_For_Something_Else_Is_Marked(string member)
    {
        var files = Migrated(new Dictionary<string, string> { ["build/Build.cs"] = $"using Nuke.Common;\n\nclass Build : NukeBuild\n{{\n    {member}\n}}\n" });
        Assert.Contains($"{NukeMigrator.MarkerPrefix}(boilerplate.usings): `Nuke.Common.LogLevel", files["build/Build.cs"], StringComparison.Ordinal);
        Assert.Contains($"    {member}\n", files["build/Build.cs"], StringComparison.Ordinal);
    }

    [Fact]
    public void An_Alias_Of_A_Tool_Namespace_Is_Marked_Not_Dropped()
    {
        var files = Migrated(new Dictionary<string, string>
        {
            ["build/Build.cs"] = "using Nuke.Common;\nusing DN = Nuke.Common.Tools.DotNet;\n\nclass Build : NukeBuild\n{\n    Target A => _ => _.Executes(() => DN.DotNetTasks.DotNetBuild());\n}\n",
        });
        Assert.Contains("using DN = Nuke.Common.Tools.DotNet;", files["build/Build.cs"], StringComparison.Ordinal);
        Assert.Empty(Unflagged(files["build/Build.cs"]));
    }

    private static string ProjectWith(string items) => Csproj.Replace("</Project>", $"  <ItemGroup>\n{items}  </ItemGroup>\n</Project>", StringComparison.Ordinal);

    [Fact]
    public void Using_Items_Of_The_Project_Are_Converted()
    {
        var files = Migrated(new Dictionary<string, string>
        {
            ["build/_build.csproj"] = ProjectWith("    <Using Include=\"Nuke.Common\" />\n    <Using Include=\"Nuke.Common.ProjectModel\" />\n    <Using Include=\"Nuke.Common.Tools.DotNet.DotNetTasks\" Static=\"true\" />\n    <Using Include=\"System.Text\" />\n"),
            ["build/Build.cs"] = BuildWithoutUsings,
        });

        var project = files["build/_build.csproj"];
        Assert.Contains("    <Using Include=\"Tamp\" />\n    <Using Include=\"Tamp.NetCli.V10\" />\n    <Using Include=\"System.Text\" />\n", project, StringComparison.Ordinal);
        Assert.Contains("<PackageReference Include=\"Tamp.NetCli.V10\"", project, StringComparison.Ordinal);
        Assert.Contains("DotNet.Build(", files["build/Build.cs"], StringComparison.Ordinal);
        Assert.Empty(Errors([ProjectUsings(project), .. Sources(files)]));
    }

    [Fact]
    public void A_Using_Item_With_No_Tamp_Mapping_Leaves_A_Marker_In_The_Project()
    {
        var before = new Dictionary<string, string>
        {
            ["build/_build.csproj"] = ProjectWith("    <Using Include=\"Nuke.Common;Nuke.Common.Utilities;System.Text\" />\n"),
            ["build/Build.cs"] = "class Build : NukeBuild\n{\n}\n",
        };
        var files = Migrated(before);

        var project = files["build/_build.csproj"];
        Assert.Contains("<Using Include=\"System.Text;Tamp\" />", project, StringComparison.Ordinal);
        Assert.Contains("<!-- TAMP-MIGRATE(boilerplate.usings): `Nuke.Common.Utilities` was imported for every file of the build", project, StringComparison.Ordinal);
        Assert.Single(MigrateAll(before).Result.Report.Sites, s => s.RuleId == "boilerplate.usings" && s.File == "build/_build.csproj" && s.Outcome == Outcome.Unmapped);
        Assert.Single(MigrateAll(files).Result.Report.Sites, s => s.RuleId == "boilerplate.usings" && s.File == "build/_build.csproj" && s.Outcome == Outcome.Unmapped);
    }

    [Fact]
    public void Using_Items_In_Directory_Build_Props_Are_Converted_And_Bring_The_Component_Bodies()
    {
        var files = Migrated(new Dictionary<string, string>
        {
            ["build/_build.csproj"] = Csproj,
            ["build/Directory.Build.props"] = "<Project>\n  <ItemGroup>\n    <Using Include=\"Nuke.Common\" />\n    <Using Include=\"Nuke.Components\" />\n    <Using Include=\"Nuke.Common.IO\" Alias=\"IO\" />\n  </ItemGroup>\n</Project>\n",
            ["build/Build.cs"] = "public class Build : NukeBuild, ICompile\n{\n    IO.AbsolutePath Out => RootDirectory;\n}\n",
        });

        var props = files["build/Directory.Build.props"];
        Assert.Contains("    <Using Include=\"Tamp\" />\n    <Using Include=\"Tamp.Components;Tamp.Components.NetCli.V10\" />\n    <Using Include=\"Tamp\" Alias=\"IO\" />\n", props, StringComparison.Ordinal);
        Assert.Contains("<PackageReference Include=\"Tamp.Components.NetCli.V10\"", files["build/_build.csproj"], StringComparison.Ordinal);
        Assert.Empty(Errors([ProjectUsings(props.Replace("\"Tamp.Components;Tamp.Components.NetCli.V10\" />", "\"Tamp.Components\" /><Using Include=\"Tamp.Components.NetCli.V10\" />", StringComparison.Ordinal)), .. Sources(files)]));
    }
}
