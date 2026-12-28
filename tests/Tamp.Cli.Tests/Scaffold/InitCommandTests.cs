using System;
using System.IO;
using Tamp.Cli.Scaffold.Commands;
using Xunit;

namespace Tamp.Cli.Tests.Scaffold;

/// <summary>
/// End-to-end exercises for the `tamp init` flow against fabricated working dirs.
/// </summary>
public sealed class InitCommandTests : IDisposable
{
    private readonly string _root;
    private readonly StringWriter _stdout = new();
    private readonly StringWriter _stderr = new();

    // No network in unit tests (#119): the version lookup sees a feed holding only this CLI's version.
    private readonly FakeVersionFeed _feed = new(InitCommand.ResolveCliVersion());

    public InitCommandTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "tamp-init-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose() { try { Directory.Delete(_root, recursive: true); } catch { } }

    private int Run(params string[] args)
        => InitCommand.Run([.. args, _root], _stdout, _stderr, _feed);

    [Fact]
    public void Bare_Init_In_Empty_Dir_Writes_Five_Files()
    {
        var exit = Run();
        Assert.Equal(InitCommand.ExitOk, exit);

        Assert.True(File.Exists(Path.Combine(_root, "build", "Build.cs")));
        Assert.True(File.Exists(Path.Combine(_root, "build", "Build.csproj")));
        Assert.True(File.Exists(Path.Combine(_root, ".config", "dotnet-tools.json")));
        Assert.True(File.Exists(Path.Combine(_root, "tamp.sh")));
        Assert.True(File.Exists(Path.Combine(_root, "tamp.cmd")));

        var stdout = _stdout.ToString();
        Assert.Contains("wrote", stdout);
        Assert.Contains("Next steps:", stdout);
    }

    [Fact]
    public void Tamp_Sh_Is_Emitted_With_Unix_Executable_Bit_On_Posix()
    {
        if (OperatingSystem.IsWindows()) return;                                // POSIX-only check
        Run();
        var mode = File.GetUnixFileMode(Path.Combine(_root, "tamp.sh"));
        Assert.True(mode.HasFlag(UnixFileMode.UserExecute), "owner execute bit must be set");
        Assert.True(mode.HasFlag(UnixFileMode.GroupExecute), "group execute bit must be set");
        Assert.True(mode.HasFlag(UnixFileMode.OtherExecute), "other execute bit must be set");
    }

    [Fact]
    public void Init_Refuses_When_Build_Cs_Already_Exists()
    {
        Directory.CreateDirectory(Path.Combine(_root, "build"));
        File.WriteAllText(Path.Combine(_root, "build", "Build.cs"), "// preexisting");

        var exit = Run();
        Assert.Equal(InitCommand.ExitFileExists, exit);

        // The preexisting file is intact.
        Assert.Equal("// preexisting", File.ReadAllText(Path.Combine(_root, "build", "Build.cs")));
    }

    /// <summary>#242: Build.cs was written before the project file was found to be in the way.</summary>
    [Fact]
    public void Init_That_Refuses_Has_Written_Nothing()
    {
        Directory.CreateDirectory(Path.Combine(_root, "build"));
        File.WriteAllText(Path.Combine(_root, "build", "Build.csproj"), "<Project />");

        Assert.Equal(InitCommand.ExitFileExists, Run());

        Assert.Equal([Path.Combine(_root, "build", "Build.csproj")], Directory.GetFiles(_root, "*", SearchOption.AllDirectories));
        Assert.Contains("Build.csproj", _stderr.ToString());
    }

    /// <summary>#242: both ended in an unhandled exception.</summary>
    [Fact]
    public void Init_In_A_Directory_That_Is_Not_There_Is_An_Error()
    {
        var missing = Path.Combine(_root, "typo");

        Assert.Equal(InitCommand.ExitUsage, InitCommand.Run([missing], _stdout, _stderr, _feed));

        Assert.Contains($"there is no directory '{missing}'", _stderr.ToString());
        Assert.False(Directory.Exists(missing));
    }

    [Theory]
    [InlineData(null, "couldn't check not a url/")]
    [InlineData("1.21.2", "pinned with --tamp-version")]
    public void A_Feed_Address_That_Is_None_Does_Not_Stop_Init(string? pinned, string says)
    {
        string[] args = pinned is null ? [_root] : ["--tamp-version", pinned, _root];

        var exit = InitCommand.Run(args, _stdout, _stderr, new Tamp.Cli.Scaffold.NuGetFlatContainerVersionFeed("not a url"));

        // It once ended with 64 on Windows CI, and the log had nothing of what it said (#415).
        Assert.True(exit == InitCommand.ExitOk, $"exit code {exit}, directory there: {Directory.Exists(_root)}\nstdout:\n{_stdout}\nstderr:\n{_stderr}");
        Assert.Contains(says, _stdout.ToString());
    }

    [Fact]
    public void Init_DryRun_Writes_Nothing_But_Lists_Planned_Files()
    {
        var exit = Run("--dry-run");
        Assert.Equal(InitCommand.ExitOk, exit);

        Assert.False(File.Exists(Path.Combine(_root, "build", "Build.cs")));
        Assert.False(File.Exists(Path.Combine(_root, "build", "Build.csproj")));

        var stdout = _stdout.ToString();
        Assert.Contains("would-write", stdout);
        Assert.Contains("(dry-run; nothing was written.)", stdout);
    }

    [Fact]
    public void Init_Preserves_Existing_Dotnet_Tools_Json()
    {
        Directory.CreateDirectory(Path.Combine(_root, ".config"));
        var existing = "{\"version\":1,\"isRoot\":true,\"tools\":{\"other-tool\":{\"version\":\"1.0.0\",\"commands\":[\"other-tool\"]}}}";
        File.WriteAllText(Path.Combine(_root, ".config", "dotnet-tools.json"), existing);

        var exit = Run();
        Assert.Equal(InitCommand.ExitOk, exit);

        // Existing tools.json untouched (SkipIfExists mode).
        Assert.Equal(existing, File.ReadAllText(Path.Combine(_root, ".config", "dotnet-tools.json")));
        // But the other two files DID land.
        Assert.True(File.Exists(Path.Combine(_root, "build", "Build.cs")));
    }

    [Fact]
    public void Init_Surfaces_Solution_Probe_Diagnostic_When_No_Solution_Present()
    {
        var exit = Run();
        Assert.Equal(InitCommand.ExitOk, exit);

        Assert.Contains("no-solution-found", _stdout.ToString());
    }

    [Fact]
    public void Init_Lists_Templates_With_List_Templates_Flag()
    {
        // List flag is informational; doesn't need a fabricated working dir to exist.
        var exit = InitCommand.Run(["--list-templates"], _stdout, _stderr, _feed);
        Assert.Equal(InitCommand.ExitOk, exit);

        var stdout = _stdout.ToString();
        Assert.Contains("minimal", stdout);
        Assert.Contains("(embedded)", stdout);
    }

    [Theory]
    [InlineData("--template-source")]
    [InlineData("--offline")]
    [InlineData("--with-ci")]
    [InlineData("--interactive")]
    public void Reserved_Flags_Exit_With_Clean_Message(string flag)
    {
        // Some of these reserve a value-token; pass a value to satisfy any consumer.
        var args = flag is "--template-source" or "--with-ci"
            ? new[] { flag, "x", _root }
            : new[] { flag, _root };

        var exit = InitCommand.Run(args, _stdout, _stderr, _feed);
        Assert.Equal(InitCommand.ExitNotImplemented, exit);

        var stderr = _stderr.ToString();
        Assert.Contains(flag, stderr);
        Assert.Contains("not implemented yet", stderr);
        Assert.DoesNotMatch(@"\d+\.\d+", stderr); // #332: it named a version of long ago
        Assert.Empty(Directory.GetFileSystemEntries(_root));
    }

    // ─── TAM-122 / TAM-125: --template + --force ─────────────────────────

    [Theory]
    [InlineData("minimal")]
    [InlineData("library")]
    [InlineData("monorepo")]
    public void Template_Flag_Selects_Embedded_Template(string templateName)
    {
        var exit = InitCommand.Run(
            new[] { "--template", templateName, _root },
            _stdout, _stderr, _feed);
        Assert.Equal(InitCommand.ExitOk, exit);
        var buildCs = System.IO.Path.Combine(_root, "build", "Build.cs");
        Assert.True(System.IO.File.Exists(buildCs));
    }

    [Fact]
    public void Template_Flag_Without_Value_Errors_With_Usage()
    {
        var exit = InitCommand.Run(new[] { "--template" }, _stdout, _stderr, _feed);
        Assert.Equal(InitCommand.ExitUsage, exit);
        Assert.Contains("--template requires a name", _stderr.ToString());
    }

    [Fact]
    public void Unknown_Template_Name_Exits_With_TemplateNotFound()
    {
        var exit = InitCommand.Run(
            new[] { "--template", "unknown-template", _root },
            _stdout, _stderr, _feed);
        Assert.Equal(InitCommand.ExitTemplateNotFound, exit);
        Assert.Contains("no template named 'unknown-template'", _stderr.ToString());
    }

    [Fact]
    public void Library_Template_Writes_Pack_Target()
    {
        var exit = InitCommand.Run(
            new[] { "--template", "library", _root },
            _stdout, _stderr, _feed);
        Assert.Equal(InitCommand.ExitOk, exit);
        var buildCs = System.IO.Path.Combine(_root, "build", "Build.cs");
        var content = System.IO.File.ReadAllText(buildCs);
        Assert.Contains("Target Pack", content);
        Assert.Contains("NupkgOut", content);
        Assert.Contains("DotNet.Pack", content);
    }

    [Fact]
    public void Monorepo_Template_Writes_Test_Fanout_And_Ci_Aggregate()
    {
        var exit = InitCommand.Run(
            new[] { "--template", "monorepo", _root },
            _stdout, _stderr, _feed);
        Assert.Equal(InitCommand.ExitOk, exit);
        var content = System.IO.File.ReadAllText(System.IO.Path.Combine(_root, "build", "Build.cs"));
        Assert.Contains("Target Test", content);
        Assert.Contains("Solution.Projects", content);
        Assert.Contains("Target Ci", content);
    }

    [Fact]
    public void Force_Flag_Overwrites_Existing_BuildCs()
    {
        // First run — succeeds.
        var first = InitCommand.Run(new[] { _root }, _stdout, _stderr, _feed);
        Assert.Equal(InitCommand.ExitOk, first);

        // Second run without --force — refused.
        var refused = InitCommand.Run(new[] { _root }, _stdout, _stderr, _feed);
        Assert.Equal(InitCommand.ExitFileExists, refused);
        Assert.Contains("already exists", _stderr.ToString());

        _stdout.GetStringBuilder().Clear();
        _stderr.GetStringBuilder().Clear();

        // Third run WITH --force — succeeds, and the Build.cs differs since
        // we used a different template.
        var forced = InitCommand.Run(
            new[] { "--template", "library", "--force", _root },
            _stdout, _stderr, _feed);
        Assert.Equal(InitCommand.ExitOk, forced);

        var content = System.IO.File.ReadAllText(System.IO.Path.Combine(_root, "build", "Build.cs"));
        Assert.Contains("Target Pack", content);    // library template overwrote the minimal one
    }

    [Fact]
    public void Force_Flag_Result_Reports_Overwrote_Distinct_From_Wrote()
    {
        InitCommand.Run(new[] { _root }, _stdout, _stderr, _feed);
        _stdout.GetStringBuilder().Clear();

        var exit = InitCommand.Run(new[] { "--force", _root }, _stdout, _stderr, _feed);
        Assert.Equal(InitCommand.ExitOk, exit);
        Assert.Contains("overwrote", _stdout.ToString());
    }

    [Fact]
    public void ListTemplates_Surface_Includes_All_Three_Embedded()
    {
        var exit = InitCommand.Run(new[] { "--list-templates" }, _stdout, _stderr, _feed);
        Assert.Equal(InitCommand.ExitOk, exit);
        var stdout = _stdout.ToString();
        Assert.Contains("minimal", stdout);
        Assert.Contains("library", stdout);
        Assert.Contains("monorepo", stdout);
    }

    [Fact]
    public void Default_Settings_Style_Is_Fluent()
    {
        var exit = Run();
        Assert.Equal(InitCommand.ExitOk, exit);
        var buildCs = File.ReadAllText(Path.Combine(_root, "build", "Build.cs"));

        // Fluent shape: lambda `s => s.SetXxx(...)` chains, no `new DotNetBuildSettings`.
        Assert.Contains(".SetProject(Solution.Path)", buildCs);
        Assert.Contains(".SetConfiguration(Configuration)", buildCs);
        Assert.DoesNotContain("new DotNetBuildSettings", buildCs);
        Assert.DoesNotContain("new DotNetRestoreSettings", buildCs);
        Assert.DoesNotContain("new DotNetTestSettings", buildCs);
    }

    [Theory]
    [InlineData("minimal")]
    [InlineData("library")]
    [InlineData("monorepo")]
    public void Settings_Style_Init_Switches_Templates_To_Object_Initializer_Shape(string template)
    {
        var exit = InitCommand.Run(
            new[] { "--template", template, "--settings-style", "init", _root },
            _stdout, _stderr, _feed);
        Assert.Equal(InitCommand.ExitOk, exit);
        var buildCs = File.ReadAllText(Path.Combine(_root, "build", "Build.cs"));

        // Object-init shape: explicit `new XxxSettings { Project = ..., ... }`.
        Assert.Contains("new DotNetRestoreSettings", buildCs);
        Assert.Contains("new DotNetBuildSettings", buildCs);
        Assert.Contains("new DotNetTestSettings", buildCs);
        Assert.Contains("Project = Solution.Path,", buildCs);
        // Fluent setters should NOT appear on the wrapper calls.
        Assert.DoesNotContain(".SetProject(Solution.Path)", buildCs);
        Assert.DoesNotContain(".SetConfiguration(Configuration)", buildCs);
    }

    [Theory]
    [InlineData("Fluent", "fluent")]
    [InlineData("fluent", "fluent")]
    [InlineData("FLUENT", "fluent")]
    [InlineData("Init",   "init")]
    [InlineData("init",   "init")]
    [InlineData("INIT",   "init")]
    public void Settings_Style_Value_Is_Case_Insensitive(string supplied, string expected)
    {
        var exit = InitCommand.Run(
            new[] { "--settings-style", supplied, _root },
            _stdout, _stderr, _feed);
        Assert.Equal(InitCommand.ExitOk, exit);

        var buildCs = File.ReadAllText(Path.Combine(_root, "build", "Build.cs"));
        if (expected == "init")
            Assert.Contains("new DotNetBuildSettings", buildCs);
        else
            Assert.Contains(".SetProject(Solution.Path)", buildCs);
    }

    [Fact]
    public void Settings_Style_Flag_Without_Value_Errors_With_Usage()
    {
        var exit = InitCommand.Run(new[] { "--settings-style" }, _stdout, _stderr, _feed);
        Assert.Equal(InitCommand.ExitUsage, exit);
        Assert.Contains("--settings-style requires a value", _stderr.ToString());
    }

    [Fact]
    public void Settings_Style_Rejects_Unknown_Value()
    {
        var exit = InitCommand.Run(new[] { "--settings-style", "wat", _root }, _stdout, _stderr, _feed);
        Assert.Equal(InitCommand.ExitUsage, exit);
        Assert.Contains("--settings-style: unknown value 'wat'", _stderr.ToString());
    }

    [Fact]
    public void Pack_Target_In_Library_Template_Uses_Init_Style_When_Requested()
    {
        var exit = InitCommand.Run(
            new[] { "--template", "library", "--settings-style", "init", _root },
            _stdout, _stderr, _feed);
        Assert.Equal(InitCommand.ExitOk, exit);
        var buildCs = File.ReadAllText(Path.Combine(_root, "build", "Build.cs"));
        Assert.Contains("new DotNetPackSettings", buildCs);
        Assert.Contains("Output = NupkgOut,", buildCs);
    }

    [Fact]
    public void Help_Mentions_Settings_Style_Flag()
    {
        var exit = InitCommand.Run(new[] { "--help" }, _stdout, _stderr, _feed);
        Assert.Equal(InitCommand.ExitOk, exit);
        var help = _stdout.ToString();
        Assert.Contains("--settings-style", help);
        Assert.Contains("fluent | init", help);
    }

    [Fact]
    public void Unknown_Flag_Exits_Usage_With_Help()
    {
        var exit = InitCommand.Run(["--made-up-flag", _root], _stdout, _stderr, _feed);
        Assert.Equal(InitCommand.ExitUsage, exit);
        Assert.Contains("unknown flag", _stderr.ToString());
        Assert.Contains("tamp init —", _stderr.ToString());           // help text follows
    }

    [Fact]
    public void Solution_Override_Bypasses_Probe()
    {
        var explicitSolution = Path.Combine(_root, "Foo.slnx");
        File.WriteAllText(explicitSolution, "");
        Run("--solution", explicitSolution);

        var buildCs = File.ReadAllText(Path.Combine(_root, "build", "Build.cs"));
        Assert.Contains("[Solution(\"Foo.slnx\")] readonly Solution Solution = null!;", buildCs);
        Assert.DoesNotContain("no-solution-found", _stdout.ToString());
    }

    // ─── #273: which solution, and what [Solution] says ──────────────────

    private string AddFile(params string[] path)
    {
        var file = Path.Combine([_root, .. path]);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "<Solution />");
        return file;
    }

    // Without it the root of the build is wherever a .git, .tamp or solution turns up above the temp directory.
    private void AddGitDirectory() => Directory.CreateDirectory(Path.Combine(_root, ".git"));

    private string BuildCs(params string[] directory) => File.ReadAllText(Path.Combine([_root, .. directory, "build", "Build.cs"]));

    [Theory]
    [InlineData("A.slnx", "B.slnx")]
    [InlineData("A.sln", "B.sln")]
    [InlineData("a/A.slnx", "b/B.slnx")]
    [InlineData("a/A.slnx", "b/B.sln")]
    public void Several_Solutions_Without_The_Flag_Is_An_Error_That_Names_Them_And_The_Flag(string first, string second)
    {
        AddFile(first.Split('/'));
        AddFile(second.Split('/'));

        Assert.Equal(InitCommand.ExitUsage, Run());

        var stderr = _stderr.ToString();
        Assert.Contains("--solution", stderr);
        Assert.Contains(Path.GetFileName(first), stderr);
        Assert.Contains(Path.GetFileName(second), stderr);
        Assert.False(Directory.Exists(Path.Combine(_root, "build")), "nothing may be written");
    }

    [Theory]
    [InlineData("App.slnx")]
    [InlineData("src/App.slnx")]
    [InlineData("App.slnx", "App.sln")]
    [InlineData("App.slnx", "samples/Samples.slnx")]
    public void A_Solution_That_Auto_Discovery_Finds_Keeps_The_Bare_Attribute(params string[] files)
    {
        AddGitDirectory();
        foreach (var file in files) AddFile(file.Split('/'));

        Assert.Equal(InitCommand.ExitOk, Run());

        Assert.Contains("[Solution] readonly", BuildCs());
        Assert.DoesNotContain("no-solution-found", _stdout.ToString());
    }

    [Fact]
    public void Solution_Flag_Writes_The_Path_Relative_To_The_Repository_With_Forward_Slashes()
    {
        AddGitDirectory();
        var solution = AddFile("src", "a", "A.slnx");
        AddFile("src", "b", "B.slnx");

        Assert.Equal(InitCommand.ExitOk, Run("--solution", solution));

        Assert.Contains("[Solution(\"src/a/A.slnx\")] readonly", BuildCs());
    }

    // The build resolves the path from the directory that holds .git, not from the one that holds build/.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Init_In_A_Subdirectory_Writes_The_Path_Relative_To_The_Repository_Root(bool withFlag)
    {
        AddGitDirectory();
        var solution = AddFile("svc", "src", "Svc.slnx");
        AddFile("other", "Other.slnx");
        string[] flag = withFlag ? ["--solution", solution] : [];

        var exit = InitCommand.Run([.. flag, Path.Combine(_root, "svc")], _stdout, _stderr, _feed);

        Assert.Equal(InitCommand.ExitOk, exit);
        Assert.Contains("[Solution(\"svc/src/Svc.slnx\")] readonly", BuildCs("svc"));
    }

    // In a worktree or submodule .git is a file. The path must be right in an ordinary clone too.
    [Fact]
    public void A_Worktree_Inside_The_Repository_Is_Its_Own_Root()
    {
        AddGitDirectory();
        var solution = AddFile("wt", "a", "A.slnx");
        File.WriteAllText(Path.Combine(_root, "wt", ".git"), "gitdir: ../.git/worktrees/wt");

        InitCommand.Run(["--solution", solution, Path.Combine(_root, "wt")], _stdout, _stderr, _feed);

        Assert.Contains("[Solution(\"a/A.slnx\")] readonly", BuildCs("wt"));
    }

    [Theory]
    [InlineData("Missing.slnx")]
    [InlineData("App.csproj")]
    [InlineData("src")]
    public void Solution_Flag_Must_Name_A_Solution_File(string path)
    {
        AddFile("App.csproj");
        Directory.CreateDirectory(Path.Combine(_root, "src"));

        Assert.Equal(InitCommand.ExitUsage, Run("--solution", Path.Combine(_root, path)));

        Assert.Contains(Path.Combine(_root, path), _stderr.ToString());
        Assert.False(Directory.Exists(Path.Combine(_root, "build")), "nothing may be written");
    }

    // ─── #284: a project whose globbing takes in build/ ──────────────────

    private const string ExcludeBuild = "<DefaultItemExcludes>$(DefaultItemExcludes);build/**</DefaultItemExcludes>";

    [Theory]
    [InlineData("<Project Sdk=\"Microsoft.NET.Sdk\" />")]
    [InlineData("<Project><Sdk Name=\"Microsoft.NET.Sdk\" /></Project>")]
    [InlineData("<Project><Import Project=\"Sdk.props\" Sdk=\"Microsoft.NET.Sdk\" /></Project>")]
    [InlineData("<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><Compile Remove=\"tests/**\" /></ItemGroup></Project>")]
    [InlineData("<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><DefaultItemExcludes>$(DefaultItemExcludes);tests/**</DefaultItemExcludes></PropertyGroup></Project>")]
    public void Init_Says_What_To_Add_To_A_Project_That_Would_Compile_The_Build(string project)
    {
        var path = AddProject(project, "App.csproj");

        Assert.Equal(InitCommand.ExitOk, Run());

        Assert.Contains("warning: App.csproj", _stdout.ToString());
        Assert.Contains(ExcludeBuild, _stdout.ToString());
        Assert.Equal(project, File.ReadAllText(path));
    }

    [Theory]
    [InlineData("<Project><ItemGroup><Compile Include=\"A.cs\" /></ItemGroup></Project>")]
    [InlineData("<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><EnableDefaultCompileItems>false</EnableDefaultCompileItems></PropertyGroup></Project>")]
    [InlineData("<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><EnableDefaultItems>False</EnableDefaultItems></PropertyGroup></Project>")]
    [InlineData("<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup>" + ExcludeBuild + "</PropertyGroup></Project>")]
    [InlineData("<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><Compile Remove=\"build\\**\" /></ItemGroup></Project>")]
    [InlineData("<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><Compile Remove=\"obj/**;./build/**/*.cs\" /></ItemGroup></Project>")]
    [InlineData("not xml")]
    public void Init_Is_Silent_About_A_Project_That_Does_Not_Compile_The_Build(string project)
    {
        AddProject(project, "App.csproj");

        Assert.Equal(InitCommand.ExitOk, Run());

        Assert.DoesNotContain("warning:", _stdout.ToString());
    }

    // MSBuild reads .props before it collects the files and .targets after it, so a Remove works in the second only.
    [Theory]
    [InlineData("Directory.Build.props", "<Project><PropertyGroup>" + ExcludeBuild + "</PropertyGroup></Project>", false)]
    [InlineData("Directory.Build.targets", "<Project><ItemGroup><Compile Remove=\"build/**\" /></ItemGroup></Project>", false)]
    [InlineData("Directory.Build.props", "<Project><ItemGroup><Compile Remove=\"build/**\" /></ItemGroup></Project>", true)]
    public void Init_Takes_The_Directory_Build_Files_Into_Account(string file, string content, bool warns)
    {
        AddProject("<Project Sdk=\"Microsoft.NET.Sdk\" />", "App.csproj");
        AddProject(content, file);

        Assert.Equal(InitCommand.ExitOk, Run());

        Assert.Equal(warns, _stdout.ToString().Contains("warning:", StringComparison.Ordinal));
    }

    [Fact]
    public void Init_In_A_Subdirectory_Finds_The_Project_At_The_Repository_Root_But_Not_Above_It()
    {
        AddProject("<Project Sdk=\"Microsoft.NET.Sdk\" />", "Outside.csproj");
        AddProject("<Project Sdk=\"Microsoft.NET.Sdk\" />", "repo", "App.csproj");
        Directory.CreateDirectory(Path.Combine(_root, "repo", ".git"));
        var service = Directory.CreateDirectory(Path.Combine(_root, "repo", "svc")).FullName;

        InitCommand.Run(["--dry-run", service], _stdout, _stderr, _feed);

        Assert.Contains("<DefaultItemExcludes>$(DefaultItemExcludes);svc/build/**</DefaultItemExcludes>", _stdout.ToString());
        Assert.DoesNotContain("Outside.csproj", _stdout.ToString());
    }

    private string AddProject(string content, params string[] path)
    {
        var file = AddFile(path);
        File.WriteAllText(file, content);
        return file;
    }

    [Fact]
    public void Drift_Gate_Helper_Compares_SemVer_Coarsely()
    {
        Assert.True(InitCommand.TampCoreVersionIsAtLeast("1.4.0", "1.3.0"));
        Assert.True(InitCommand.TampCoreVersionIsAtLeast("1.3.0", "1.3.0"));
        Assert.False(InitCommand.TampCoreVersionIsAtLeast("1.2.0", "1.3.0"));
        Assert.True(InitCommand.TampCoreVersionIsAtLeast("2.0.0", "1.5.0"));
        // Prerelease suffix tolerated (coarse compare strips it).
        Assert.True(InitCommand.TampCoreVersionIsAtLeast("1.4.0-alpha.1", "1.3.0"));
    }

    [Fact]
    public void Resolve_Cli_Version_Yields_Three_Dotted_Components()
    {
        var v = InitCommand.ResolveCliVersion();
        var parts = v.Split('.');
        Assert.Equal(3, parts.Length);
        Assert.All(parts, p => Assert.True(int.TryParse(p, out _), $"non-integer in '{v}': '{p}'"));
    }
}
