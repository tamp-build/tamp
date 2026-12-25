using Tamp.Cli.Scaffold.Templates;
using Tamp.Migrate.Mapping;
using Tamp.Migrate.Report;
using Tamp.Migrate.Rewriting;
using Xunit;

namespace Tamp.Migrate.Tests;

/// <summary>
/// ADR 0021 Phase 2 step 4: the build project is rewritten in place and the <c>tamp init</c> bootstrap is
/// written beside NUKE's. Exact output, idempotent, no processes (an in-memory repository).
/// </summary>
public sealed class BuildScaffolderTests
{
    private static readonly MigrationMapping Mapping = MigrationMapping.LoadEmbedded();

    internal const string NukeCsproj = """
        <Project Sdk="Microsoft.NET.Sdk">

          <PropertyGroup>
            <OutputType>Exe</OutputType>
            <TargetFramework>net10.0</TargetFramework>
            <RootNamespace></RootNamespace>
            <NoWarn>CS0649;CS0169;CA1050;CA1822;CA2211;IDE1006</NoWarn>
            <NukeRootDirectory>..</NukeRootDirectory>
            <NukeScriptDirectory>..</NukeScriptDirectory>
            <NukeTelemetryVersion>1</NukeTelemetryVersion>
            <IsPackable>false</IsPackable>
          </PropertyGroup>

          <ItemGroup>
            <PackageReference Include="Nuke.Common" Version="8.1.2" />
            <PackageReference Include="Newtonsoft.Json" Version="13.0.3" />
          </ItemGroup>

          <ItemGroup>
            <PackageDownload Include="GitVersion.Tool" Version="[5.12.0]" />
          </ItemGroup>

        </Project>

        """;

    private const string TampCsproj = """
        <Project Sdk="Microsoft.NET.Sdk">

          <PropertyGroup>
            <OutputType>Exe</OutputType>
            <TargetFramework>net10.0</TargetFramework>
            <!-- Run on a newer .NET where .NET 10 is not installed. -->
            <RollForward>Major</RollForward>
            <RootNamespace></RootNamespace>
            <NoWarn>CS0649;CS0169;CA1050;CA1822;CA2211;IDE1006</NoWarn>
            <IsPackable>false</IsPackable>
          </PropertyGroup>

          <!-- TAMP-MIGRATE(boilerplate.build-project): {marker} -->
          <ItemGroup>
            <PackageReference Include="Newtonsoft.Json" Version="13.0.3" />
            <PackageReference Include="Tamp.Core" Version="1.19.0" />
            <PackageReference Include="Tamp.NetCli.V10" Version="1.19.0" />
          </ItemGroup>

        </Project>

        """;

    private const string DotNetBuild = "using Nuke.Common;\nusing static Nuke.Common.Tools.DotNet.DotNetTasks;\n\nclass Build : NukeBuild\n{\n    Target T => _ => _.Executes(() => DotNetBuild());\n}\n";

    [Fact]
    public void The_Nuke_Build_Project_Is_Rewritten_In_Place()
    {
        var (result, _) = Run(new() { ["build/_build.csproj"] = NukeCsproj });

        var project = Assert.Single(result.Generated, g => g.Path == "build/_build.csproj");
        Assert.False(project.Created);

        // The marker is in the project itself (an XML comment above the package references), not only in the
        // report: it has to survive to the next run, and `--verify` reads it from there.
        var site = Assert.Single(result.Report.Sites, s => s.RuleId == "boilerplate.build-project");
        Assert.Equal(Outcome.Assisted, site.Outcome);
        Assert.Equal(TampCsproj.Replace("{marker}", site.Marker, StringComparison.Ordinal), project.Text);
        Assert.Contains("PackageDownload GitVersion.Tool 5.12.0 -> a [NuGetPackage(\"GitVersion.Tool\", Version = \"5.12.0\", ExecutableName = \"dotnet-gitversion\")] Tool field", site.Marker);
    }

    // #282: `dotnet tool install` takes only .NET tool packages, and most of what a NUKE build downloads isn't one.
    [Theory]
    [InlineData("ReportGenerator", "ReportGenerator is not a .NET tool package, so [NuGetPackage] can't install it; its tool package is dotnet-reportgenerator-globaltool: a [NuGetPackage(\"dotnet-reportgenerator-globaltool\", Version = \"5.2.0\", ExecutableName = \"reportgenerator\")] Tool field (check that it has this version)")]
    [InlineData("reportgenerator", "reportgenerator is not a .NET tool package")] // package ids have no case
    [InlineData("nbgv", "a [NuGetPackage(\"nbgv\", Version = \"5.2.0\")] Tool field")]
    [InlineData("xunit.runner.console", "check whether xunit.runner.console is a .NET tool package")]
    public void The_Note_On_A_Downloaded_Package_Says_Whether_Tamp_Can_Install_It(string package, string note)
    {
        var (result, _) = Run(new() { ["build/_build.csproj"] = NukeCsproj.Replace("GitVersion.Tool", package, StringComparison.Ordinal).Replace("5.12.0", "5.2.0", StringComparison.Ordinal) });

        var marker = Assert.Single(result.Report.Sites, s => s.RuleId == "boilerplate.build-project").Marker!;
        Assert.Contains($"PackageDownload {package} 5.2.0 -> {note}", marker, StringComparison.Ordinal);
        Assert.Contains("only if the package is a .NET tool", marker, StringComparison.Ordinal);
    }

    private const string FinishedBuild = "using Tamp;\n\nclass Build : TampBuild\n{\n    public static int Main(string[] args) => Execute<Build>(args);\n    Target A => _ => _.Default();\n}\n";
    private const string FinishedCsproj = "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <ItemGroup>\n    <PackageReference Include=\"Tamp.Core\" Version=\"1.19.0\" />\n  </ItemGroup>\n</Project>\n";

    // #282: the report of a finished build listed NUKE's leftover scripts as markers, with nothing left to migrate.
    [Fact]
    public void A_Finished_Build_Has_No_Markers_In_Its_Report()
    {
        var repo = new Dictionary<string, string> { ["build/_build.csproj"] = FinishedCsproj, ["build.sh"] = "dotnet run --project build", ["build.cmd"] = "x", [".nuke/parameters.json"] = "{}", ["tamp.sh"] = "x", ["tamp.cmd"] = "x", ["dotnet-tools.json"] = "{}", [".config/dotnet-tools.json"] = "{}" };
        var (first, _) = Run(repo, FinishedBuild);
        foreach (var g in first.Generated) repo[g.Path] = g.Text;

        var (result, _) = Run(repo, FinishedBuild);
        Assert.Empty(result.Generated);
        Assert.Equal(FinishedBuild, Assert.Single(result.Files).Text);
        Assert.Empty(result.Report.Markers);
        var warning = Assert.Single(result.Warnings);
        Assert.Contains("NUKE's own files are still here", warning, StringComparison.Ordinal);
        Assert.Contains("build.sh", warning, StringComparison.Ordinal);
        Assert.Contains(".nuke/parameters.json", warning, StringComparison.Ordinal);
    }

    // #377: its files can still hold values that nobody moved.
    [Fact]
    public void A_Finished_Builds_Warning_Names_The_Values_In_NUKEs_Files()
    {
        var repo = new Dictionary<string, string> { ["build/_build.csproj"] = FinishedCsproj, [".nuke/parameters.json"] = "{ \"$schema\": \"x\", \"Feed\": \"a-value\", \"Also\": 1 }", ["tamp.sh"] = "x", ["tamp.cmd"] = "x", ["dotnet-tools.json"] = "{}", [".config/dotnet-tools.json"] = "{}" };
        var (first, _) = Run(repo, FinishedBuild);
        foreach (var g in first.Generated) repo[g.Path] = g.Text;

        var (result, _) = Run(repo, FinishedBuild);
        Assert.Empty(result.Report.Markers);
        Assert.EndsWith("then delete them (and all of .nuke/). First make sure that no value is still needed of those in .nuke/parameters.json (Also, Feed): Tamp doesn't read them.", Assert.Single(result.Warnings), StringComparison.Ordinal);
    }

    [Fact]
    public void A_Build_With_A_Marker_Left_Still_Lists_The_Leftover_Scripts()
    {
        var repo = new Dictionary<string, string> { ["build/_build.csproj"] = FinishedCsproj, ["build.sh"] = "dotnet run --project build" };
        var (result, _) = Run(repo, FinishedBuild.Replace("    Target A", "    // TAMP-MIGRATE(target_dsl.requires): check\n    Target A", StringComparison.Ordinal));

        Assert.Contains(result.Report.Sites, s => s.RuleId == "boilerplate.bootstrap-scripts" && s.File == "build.sh");
        Assert.DoesNotContain(result.Warnings, w => w.Contains("NUKE's own files", StringComparison.Ordinal));
    }

    [Fact]
    public void A_Bootstrap_Script_That_Calls_Tamp_Is_Not_Nukes()
    {
        var repo = new Dictionary<string, string> { ["build/_build.csproj"] = FinishedCsproj, ["build.sh"] = "exec ./tamp.sh \"$@\"" };
        var (result, _) = Run(repo, FinishedBuild);

        Assert.DoesNotContain(result.Report.Sites, s => s.RuleId == "boilerplate.bootstrap-scripts" && s.File == "build.sh");
        Assert.DoesNotContain(result.Warnings, w => w.Contains("build.sh", StringComparison.Ordinal));
    }

    [Fact]
    public void A_Project_With_No_Package_References_Gets_A_New_Item_Group()
    {
        var bare = "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <OutputType>Exe</OutputType>\n    <TargetFramework>net11.0</TargetFramework>\n  </PropertyGroup>\n</Project>\n";
        var (result, _) = Run(new() { ["build/_build.csproj"] = bare }, cs: "class Build : NukeBuild { }\n");

        Assert.Equal(
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <OutputType>Exe</OutputType>\n    <TargetFramework>net11.0</TargetFramework>\n  </PropertyGroup>\n"
            + $"  <!-- TAMP-MIGRATE(boilerplate.build-project): {Mapping.Rules.Single(r => r.Id == "boilerplate.build-project").Marker} -->\n"
            + "  <ItemGroup>\n    <PackageReference Include=\"Tamp.Core\" Version=\"1.19.0\" />\n  </ItemGroup>\n</Project>\n",
            Assert.Single(result.Generated, g => g.Path == "build/_build.csproj").Text);
    }

    [Fact]
    public void The_Project_Marker_Is_Reported_Until_It_Is_Removed()
    {
        var (first, repo) = Run(new() { ["build/_build.csproj"] = NukeCsproj });
        foreach (var g in first.Generated) repo[g.Path] = g.Text;
        var marker = Assert.Single(first.Report.Sites, s => s.RuleId == "boilerplate.build-project").Marker;

        // Still in the file: the second run changes nothing and reports the same marker.
        var second = new NukeMigrator(Mapping, new MigrationOptions(TampVersion: "1.19.0")).Migrate([first.Files.Single()], repo.Keys, p => repo.GetValueOrDefault(p));
        Assert.DoesNotContain(second.Generated, g => g.Path == "build/_build.csproj");
        Assert.Equal(marker, Assert.Single(second.Report.Sites, s => s.RuleId == "boilerplate.build-project").Marker);

        // Resolved (the comment deleted): it isn't written back, and it isn't reported.
        repo["build/_build.csproj"] = string.Join('\n', repo["build/_build.csproj"].Split('\n').Where(l => !l.Contains("TAMP-MIGRATE", StringComparison.Ordinal)));
        var third = new NukeMigrator(Mapping, new MigrationOptions(TampVersion: "1.19.0")).Migrate([first.Files.Single()], repo.Keys, p => repo.GetValueOrDefault(p));
        Assert.DoesNotContain(third.Generated, g => g.Path == "build/_build.csproj");
        Assert.DoesNotContain(third.Report.Sites, s => s.RuleId == "boilerplate.build-project");
    }

    [Fact]
    public void A_Double_Hyphen_Cannot_Break_The_Project_Marker()
    {
        // `--` is illegal inside an XML comment; a note quoting a version range such as "[1.0--beta]" must not
        // produce a project MSBuild can't load.
        var (result, _) = Run(new() { ["build/_build.csproj"] = NukeCsproj.Replace("[5.12.0]", "[5.12.0---rc]", StringComparison.Ordinal) });
        var text = Assert.Single(result.Generated, g => g.Path == "build/_build.csproj").Text;
        Assert.Contains("5.12.0- - -rc", text, StringComparison.Ordinal);
        System.Xml.Linq.XDocument.Parse(text);
    }

    [Fact]
    public void An_Unsupported_Target_Framework_Moves_To_Net10_And_Says_So()
    {
        var (result, _) = Run(new() { ["build/_build.csproj"] = NukeCsproj.Replace("net10.0", "net6.0", StringComparison.Ordinal) });

        Assert.Contains("<TargetFramework>net10.0</TargetFramework>", Assert.Single(result.Generated, g => g.Path == "build/_build.csproj").Text, StringComparison.Ordinal);
        Assert.Contains("TargetFramework net6.0 -> net10.0", Assert.Single(result.Report.Sites, s => s.RuleId == "boilerplate.build-project").Marker);
    }

    [Fact]
    public void Components_Add_The_Tamp_Components_Package()
    {
        var (result, _) = Run(new() { ["build/_build.csproj"] = NukeCsproj },
            cs: "using Nuke.Common;\nusing Nuke.Components;\n\nclass Build : NukeBuild, ICompile\n{\n}\n");
        Assert.Contains("<PackageReference Include=\"Tamp.Components\" Version=\"1.19.0\" />", result.Generated.Single(g => g.Path == "build/_build.csproj").Text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_Build_Directory_Option_Retargets_The_Project_Rule()
    {
        var files = new Dictionary<string, string> { ["tools/build/_build.csproj"] = NukeCsproj };
        var result = new NukeMigrator(Mapping, new MigrationOptions(TampVersion: "1.19.0", BuildDirectory: "tools/build"))
            .Migrate([new SourceFile("tools/build/Build.cs", DotNetBuild)], files.Keys, p => files.GetValueOrDefault(p));
        Assert.Contains(result.Generated, g => g.Path == "tools/build/_build.csproj");
    }

    [Fact]
    public void The_Bootstrap_Is_Tamp_Inits()
    {
        var (result, _) = Run(new() { ["build/_build.csproj"] = NukeCsproj, ["build.sh"] = "#!/bin/sh\n" });

        var sh = Assert.Single(result.Generated, g => g.Path == "tamp.sh");
        Assert.True(sh.Executable);
        Assert.Equal(BootstrapFiles.TampSh(), sh.Text);
        Assert.Equal(BootstrapFiles.TampCmd(), Assert.Single(result.Generated, g => g.Path == "tamp.cmd").Text);
        Assert.Equal(BootstrapFiles.ToolsJson("1.19.0"), Assert.Single(result.Generated, g => g.Path == ".config/dotnet-tools.json").Text);
    }

    [Fact]
    public void An_Existing_Tool_Manifest_Gets_Dotnet_Tamp_Beside_Nuke()
    {
        var manifest = "{\n  \"version\": 1,\n  \"isRoot\": true,\n  \"tools\": {\n    \"nuke.globaltool\": { \"version\": \"8.1.2\", \"commands\": [\"nuke\"] }\n  }\n}\n";
        var (result, _) = Run(new() { ["build/_build.csproj"] = NukeCsproj, ["build.sh"] = "", [".config/dotnet-tools.json"] = manifest });

        var json = Assert.Single(result.Generated, g => g.Path == ".config/dotnet-tools.json");
        Assert.False(json.Created);
        Assert.Contains("\"nuke.globaltool\"", json.Text, StringComparison.Ordinal);
        Assert.Contains("\"dotnet-tamp\": {\n      \"version\": \"1.19.0\"", json.Text, StringComparison.Ordinal);
        Assert.Contains(result.Report.Sites, s => s.File == ".config/dotnet-tools.json" && s.Marker!.Contains("Remove nuke.globaltool", StringComparison.Ordinal));
    }

    [Fact]
    public void Existing_Tamp_Scripts_Are_Left_Alone()
    {
        var (result, _) = Run(new() { ["build/_build.csproj"] = NukeCsproj, ["build.sh"] = "", ["tamp.sh"] = "mine", ["tamp.cmd"] = "mine" });
        Assert.DoesNotContain(result.Generated, g => g.Path is "tamp.sh" or "tamp.cmd");
    }

    [Fact]
    public void A_Second_Run_Generates_Nothing()
    {
        var (first, repo) = Run(new() { ["build/_build.csproj"] = NukeCsproj, ["build.sh"] = "" });
        foreach (var g in first.Generated) repo[g.Path] = g.Text;
        var cs = first.Files.Single();

        var second = new NukeMigrator(Mapping, new MigrationOptions(TampVersion: "1.19.0"))
            .Migrate([cs], repo.Keys, p => repo.GetValueOrDefault(p));

        Assert.Empty(second.Generated);
        Assert.Empty(second.Report.ChangedFiles);
    }

    [Fact]
    public void Crlf_Project_Files_Stay_Crlf()
    {
        var (result, _) = Run(new() { ["build/_build.csproj"] = NukeCsproj.ReplaceLineEndings("\r\n") });
        var text = Assert.Single(result.Generated, g => g.Path == "build/_build.csproj").Text;
        var marker = Assert.Single(result.Report.Sites, s => s.RuleId == "boilerplate.build-project").Marker;
        Assert.Equal(TampCsproj.Replace("{marker}", marker, StringComparison.Ordinal).ReplaceLineEndings("\r\n"), text);
    }

    [Theory]
    [InlineData("build/*.csproj", "build/_build.csproj", true)]
    [InlineData("build/*.csproj", "build/sub/_build.csproj", false)]
    [InlineData(".nuke/**", ".nuke/temp/build.log", true)]
    [InlineData("build.sh", "build.sh", true)]
    [InlineData("build.sh", "xbuild.sh", false)]
    [InlineData("build/*.csproj", @"build\_build.csproj", true)]
    public void Globs_Match_Per_Segment(string glob, string path, bool matches)
        => Assert.Equal(matches, Glob.Matches(glob, path));

    [Fact]
    public void Without_Git_A_Clean_Tree_Cannot_Be_Confirmed()
    {
        Assert.Contains("git wasn't found", CleanTree.Problem("/repo", git: null), StringComparison.Ordinal);
    }

    private static (MigrationResult Result, Dictionary<string, string> Repo) Run(Dictionary<string, string> repo, string cs = DotNetBuild)
    {
        var result = new NukeMigrator(Mapping, new MigrationOptions(TampVersion: "1.19.0"))
            .Migrate([new SourceFile("build/Build.cs", cs)], repo.Keys, p => repo.GetValueOrDefault(p));
        return (result, repo);
    }
}
