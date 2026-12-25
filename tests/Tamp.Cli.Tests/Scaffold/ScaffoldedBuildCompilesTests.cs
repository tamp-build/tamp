using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Tamp.Cli.Scaffold.Commands;
using Tamp.Cli.Scaffold.Sources;
using Tamp.Migrate.Verify;
using Tamp.NetCli.V10;
using Tamp.Scaffold;
using Tamp.Tests;
using Xunit;

namespace Tamp.Cli.Tests.Scaffold;

/// <summary>
/// #236: whatever <c>tamp init</c> writes has to compile and start. The library and monorepo templates
/// shipped calls to members that do not exist, because the tests only compared strings.
/// </summary>
/// <remarks>
/// The cases come from the embedded source and the <see cref="SettingsStyle"/> enum, not from a list here,
/// so a new template or style is covered without touching this file. The compile takes its settings and
/// its Tamp references from the scaffolded <c>Build.csproj</c>.
/// </remarks>
public sealed class ScaffoldedBuildCompilesTests : IDisposable
{
    /// <summary>What the repo looks like, and whether <c>--solution</c> is passed.</summary>
    public enum Repo { NoSolution, OneSolution, TwoSolutionsAndFlag, OwnMSBuildSettings, ProjectAtRoot }

    // #272: settings a repository makes for its own projects. Each file breaks the scaffolded project on its own
    // if the project reads it: NU1008 for a version on a PackageReference, NU1015 for the analyzer that has none.
    private static readonly Dictionary<string, string> OwnMSBuildSettings = new()
    {
        ["Directory.Packages.props"] = """
            <Project>
              <PropertyGroup>
                <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
                <CentralPackageTransitivePinningEnabled>true</CentralPackageTransitivePinningEnabled>
              </PropertyGroup>
              <ItemGroup>
                <PackageVersion Include="House.Analyzers" Version="1.0.0" />
              </ItemGroup>
            </Project>
            """,
        ["Directory.Build.props"] = """
            <Project>
              <PropertyGroup>
                <TargetFrameworks>net8.0;net10.0</TargetFrameworks>
                <LangVersion>8.0</LangVersion>
                <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
                <AnalysisMode>All</AnalysisMode>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="House.Analyzers" PrivateAssets="all" />
              </ItemGroup>
            </Project>
            """,
        ["Directory.Build.targets"] = """
            <Project>
              <ItemGroup>
                <PackageReference Include="House.Analyzers.More" PrivateAssets="all" />
              </ItemGroup>
            </Project>
            """,
        // The scaffolded project does read this one, so the scaffolded code has to pass the strictest setting.
        [".editorconfig"] = """
            root = true
            [*.cs]
            dotnet_analyzer_diagnostic.severity = error
            """,
    };

    // The packages a scaffolded csproj may reference, as built in this repo.
    private static readonly Dictionary<string, Assembly> InTreePackages = new()
    {
        ["Tamp.Core"] = typeof(TampBuild).Assembly,
        ["Tamp.NetCli.V10"] = typeof(DotNet).Assembly,
    };

    // What ImplicitUsings adds for Microsoft.NET.Sdk.
    private const string ImplicitUsings = """
        global using global::System;
        global using global::System.Collections.Generic;
        global using global::System.IO;
        global using global::System.Linq;
        global using global::System.Net.Http;
        global using global::System.Threading;
        global using global::System.Threading.Tasks;
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "tamp-init-compile-" + Guid.NewGuid().ToString("N"));

    // Where the system reports a working directory by its real path, the repository is behind a link here: on macOS the
    // temp directory always is (/var is /private/var), and a test that compares the two as strings fails only there.
    public ScaffoldedBuildCompilesTests()
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(_root);
        else Directory.CreateSymbolicLink(_root, Directory.CreateDirectory(RealRoot).FullName);
    }

    private string RealRoot => _root + "-real";

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: OperatingSystem.IsWindows()); } catch { }
        try { if (!OperatingSystem.IsWindows()) Directory.Delete(RealRoot, recursive: true); } catch { }
    }

    private static IEnumerable<string> TemplateNames()
        => new EmbeddedTemplateSource().ListAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult().Select(t => t.Name);

    public static TheoryData<string, SettingsStyle> TemplatesAndStyles()
    {
        var data = new TheoryData<string, SettingsStyle>();
        foreach (var template in TemplateNames())
            foreach (var style in Enum.GetValues<SettingsStyle>())
                data.Add(template, style);
        return data;
    }

    public static TheoryData<string, SettingsStyle, Repo> EveryCombination()
    {
        var data = new TheoryData<string, SettingsStyle, Repo>();
        foreach (var template in TemplateNames())
            foreach (var style in Enum.GetValues<SettingsStyle>())
                foreach (var repo in Enum.GetValues<Repo>())
                    data.Add(template, style, repo);
        return data;
    }

    [Theory]
    [MemberData(nameof(EveryCombination))]
    public void Scaffolded_Build_Cs_Compiles_Without_Errors_Or_Warnings(string template, SettingsStyle style, Repo repo)
    {
        Init(template, style, repo);

        // Warnings too: a repo whose Directory.Build.props sets TreatWarningsAsErrors applies it to build/.
        var problems = Compile().GetDiagnostics().Where(d => d.Severity >= DiagnosticSeverity.Warning).ToList();

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Theory]
    [MemberData(nameof(TemplatesAndStyles))]
    public void Scaffolded_Build_Lists_Its_Targets(string template, SettingsStyle style)
    {
        Init(template, style, Repo.OneSolution);

        var output = RunBuild("--list");

        Assert.Contains("Compile", output);
        Assert.Contains("Test", output);
    }

    /// <summary>#273: from the root and from a subdirectory, the build uses the solution <c>--solution</c> named.</summary>
    [Theory]
    [MemberData(nameof(TemplatesAndStyles))]
    public void Scaffolded_Build_Uses_The_Solution_It_Was_Given(string template, SettingsStyle style)
    {
        Init(template, style, Repo.TwoSolutionsAndFlag);

        Assert.Contains("Compile", RunBuild("--list"));
        foreach (var directory in new[] { _root, Path.Combine(_root, "b") })
        {
            var build = Assert.Single(PlannedCommands("Compile", directory), l => l.Contains(" build "));
            AssertBuildsTheGivenSolution(build);
        }
    }

    // The build names the solution by the path the system gave it, which has the links in the temp path resolved.
    private void AssertBuildsTheGivenSolution(string command)
    {
        var solution = Regex.Match(command, " build \"?(?<path>[^\"]+?\\.slnx)");
        Assert.True(solution.Success, command);
        Assert.Equal(PhysicalPath.Of(Path.Combine(_root, "a", "App.slnx")), PhysicalPath.Of(solution.Groups["path"].Value));
    }

    /// <summary>#244: in a linked worktree <c>.git</c> is a file, and the build went on to a root further up.</summary>
    [Fact]
    public void Scaffolded_Build_Uses_The_Solution_It_Was_Given_In_A_Linked_Worktree()
    {
        Init("minimal", SettingsStyle.Fluent, Repo.TwoSolutionsAndFlag, linkedWorktree: true);

        var build = Assert.Single(PlannedCommands("Compile"), l => l.Contains(" build "));

        AssertBuildsTheGivenSolution(build);
    }

    /// <summary>
    /// #272. The other tests compile with Roslyn and never see what MSBuild and NuGet make of the project,
    /// so this one runs the real <c>dotnet build</c>, against packages made from the assemblies in this repo.
    /// </summary>
    [Theory]
    [MemberData(nameof(TemplatesAndStyles))]
    public void Scaffolded_Project_Restores_And_Builds_Whatever_The_Repository_Sets_For_Its_Own_Projects(string template, SettingsStyle style)
    {
        Init(template, style, Repo.OwnMSBuildSettings);

        BuildWithMSBuild();

        var output = Path.Combine(_root, "build", "bin", "Debug", Framework);
        Assert.True(File.Exists(Path.Combine(output, "Build.dll")));
        // #240: what lets the host start it on a newer .NET, when only that is installed.
        using var runtime = JsonDocument.Parse(File.ReadAllText(Path.Combine(output, "Build.runtimeconfig.json")));
        Assert.Equal("Major", runtime.RootElement.GetProperty("runtimeOptions").GetProperty("rollForward").GetString());
    }

    /// <summary>
    /// #284: the default globbing of a project at the root takes in <c>build/</c>. After <c>tamp init</c> it does not
    /// build, and adding what <c>tamp init</c> printed, and nothing else, makes it build and keeps out the rest of <c>build/</c>.
    /// </summary>
    [Fact]
    public void A_Project_At_The_Root_Builds_Once_It_Has_The_Lines_Init_Printed()
    {
        var printed = Init("minimal", SettingsStyle.Fluent, Repo.ProjectAtRoot);
        BuildWithMSBuild(); // Its bin/ and obj/ are in the way as well.
        var app = Path.Combine(_root, "App.csproj");
        string[] build = ["build", app, .. MSBuildFlags];

        var (exitCode, output) = TryDotnet(_root, build);
        Assert.NotEqual(0, exitCode);
        Assert.Contains("CS0246", output);

        // The project is a web project, where <Compile Remove> is not enough: `dotnet publish` copies build/obj.
        var lines = printed[printed.IndexOf("<PropertyGroup>", StringComparison.Ordinal)..];
        File.WriteAllText(app, File.ReadAllText(app).Replace("</Project>", lines + "</Project>", StringComparison.Ordinal));

        RunDotnet(_root, build);
        var items = RunDotnet(_root, "msbuild", app, "-getItem:Compile,Content,None,EmbeddedResource", "-nodeReuse:false");
        Assert.Contains("Program.cs", items);
        Assert.DoesNotContain("Build.", items);
    }

    [Theory]
    [InlineData("library", SettingsStyle.Fluent)]
    [InlineData("library", SettingsStyle.Init)]
    [InlineData("monorepo", SettingsStyle.Fluent)]
    [InlineData("monorepo", SettingsStyle.Init)]
    public void Pack_Writes_To_The_Nupkg_Directory(string template, SettingsStyle style)
    {
        Init(template, style, Repo.OneSolution);

        var pack = Assert.Single(PlannedCommands("Pack"), l => l.Contains(" pack "));

        Assert.Contains("--output", pack);
        Assert.Contains(Path.Combine("artifacts", "nupkg"), pack);
    }

    [Theory]
    [InlineData(SettingsStyle.Fluent)]
    [InlineData(SettingsStyle.Init)]
    public void Monorepo_Test_Runs_Each_Test_Project_Of_The_Solution_And_Nothing_Else(SettingsStyle style)
    {
        Init("monorepo", style, Repo.OneSolution);

        var tests = PlannedCommands("Test").Where(l => l.Contains(" test ")).ToList();

        Assert.Equal(2, tests.Count);
        Assert.Contains(tests, l => l.Contains("Alpha.Tests.csproj"));
        Assert.Contains(tests, l => l.Contains("Beta.Tests.csproj"));
    }

    // ------------------------------------------------------------------ helpers

    // The in-tree assemblies are built for the framework this test runs on, so the projects have to target it too.
    private static readonly string Framework = $"net{Environment.Version.Major}.0";

    private static readonly string[] MSBuildFlags = ["-p:UseAppHost=false", "-p:UseSharedCompilation=false", "-nodeReuse:false", "-tl:off"];

    /// <summary>The real <c>dotnet build</c> of the scaffolded project.</summary>
    private void BuildWithMSBuild()
    {
        var project = Path.Combine(_root, "build", "Build.csproj");
        File.WriteAllText(project, File.ReadAllText(project)
            .Replace("<TargetFramework>net10.0<", $"<TargetFramework>{Framework}<", StringComparison.Ordinal));
        WritePackages(Framework);

        RunDotnet(_root, ["build", project, .. MSBuildFlags]);
    }

    /// <summary>Runs <c>tamp init</c> and returns what it printed.</summary>
    private string Init(string template, SettingsStyle style, Repo repo, bool linkedWorktree = false)
    {
        const string solution = """
            <Solution>
              <Project Path="src/Alpha/Alpha.csproj" />
              <Project Path="tests/Alpha.Tests/Alpha.Tests.csproj" />
              <Project Path="tests/Beta.Tests/Beta.Tests.csproj" />
            </Solution>
            """;
        // With no solution at the root, .git is what tells the build where the root is.
        var git = Path.Combine(_root, ".git");
        if (linkedWorktree) File.WriteAllText(git, "gitdir: ../app/.git/worktrees/feature\n");
        else Directory.CreateDirectory(git);
        var app = Path.Combine(_root, repo == Repo.TwoSolutionsAndFlag ? "a" : "", "App.slnx");
        if (repo == Repo.TwoSolutionsAndFlag)
        {
            Directory.CreateDirectory(Path.Combine(_root, "a"));
            Directory.CreateDirectory(Path.Combine(_root, "b"));
            File.WriteAllText(Path.Combine(_root, "b", "Other.slnx"), solution);
        }
        if (repo != Repo.NoSolution) File.WriteAllText(app, solution);

        if (repo == Repo.OwnMSBuildSettings)
            foreach (var (name, content) in OwnMSBuildSettings) File.WriteAllText(Path.Combine(_root, name), content);

        if (repo == Repo.ProjectAtRoot)
        {
            File.WriteAllText(Path.Combine(_root, "App.csproj"), $"""
                <Project Sdk="Microsoft.NET.Sdk.Web">
                  <PropertyGroup>
                    <TargetFramework>{Framework}</TargetFramework>
                  </PropertyGroup>
                </Project>
                """);
            File.WriteAllText(Path.Combine(_root, "Program.cs"), "class Program { static void Main() { } }");
        }

        List<string> args = ["--template", template, "--settings-style", style.ToString()];
        if (repo == Repo.TwoSolutionsAndFlag) args.AddRange(["--solution", app]);
        args.Add(_root);

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = InitCommand.Run([.. args], stdout, stderr, new FakeVersionFeed(InitCommand.ResolveCliVersion()));
        Assert.True(exit == InitCommand.ExitOk, stderr.ToString());
        return stdout.ToString();
    }

    // A feed with the Tamp packages the scaffolded project references, and a package cache of its own: the
    // version is a released one, and must not take its place in the user's cache.
    private void WritePackages(string framework)
    {
        var feed = Directory.CreateDirectory(Path.Combine(_root, "feed")).FullName;
        foreach (var id in InTreePackages.Keys)
        {
            using var package = ZipFile.Open(Path.Combine(feed, $"{id}.{InitCommand.ResolveCliVersion()}.nupkg"), ZipArchiveMode.Create);
            package.CreateEntryFromFile(ForChildProcesses.File(id), $"lib/{framework}/{id}.dll");
            using var nuspec = new StreamWriter(package.CreateEntry($"{id}.nuspec").Open());
            nuspec.Write($"""
                <package>
                  <metadata>
                    <id>{id}</id>
                    <version>{InitCommand.ResolveCliVersion()}</version>
                    <authors>test</authors>
                    <description>test</description>
                  </metadata>
                </package>
                """);
        }
        // nuget.org only for a targeting pack this machine doesn't have.
        File.WriteAllText(Path.Combine(_root, "nuget.config"), """
            <configuration>
              <packageSources>
                <clear />
                <add key="feed" value="feed" />
                <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
              </packageSources>
              <packageSourceMapping>
                <packageSource key="feed"><package pattern="Tamp.*" /></packageSource>
                <packageSource key="nuget.org"><package pattern="*" /></packageSource>
              </packageSourceMapping>
            </configuration>
            """);
    }

    private CSharpCompilation Compile()
    {
        var project = XDocument.Load(Path.Combine(_root, "build", "Build.csproj")).Root!;
        string Property(string name) => project.Descendants(name).SingleOrDefault()?.Value ?? "";

        List<string> sources = [File.ReadAllText(Path.Combine(_root, "build", "Build.cs"))];
        if (Property("ImplicitUsings") == "enable") sources.Add(ImplicitUsings);

        // The framework and the referenced packages, not this test project's own dependencies.
        var framework = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(p => Path.GetDirectoryName(p) == Path.GetDirectoryName(typeof(object).Assembly.Location));
        var packages = project.Descendants("PackageReference")
            .Select(r => InTreePackages[r.Attribute("Include")!.Value].Location);

        return CSharpCompilation.Create("Build",
            sources.Select(s => CSharpSyntaxTree.ParseText(s, new CSharpParseOptions(LanguageVersion.Latest))),
            framework.Concat(packages).Select(p => MetadataReference.CreateFromFile(p)),
            new CSharpCompilationOptions(
                OutputKind.ConsoleApplication,
                nullableContextOptions: Property("Nullable") == "enable" ? NullableContextOptions.Enable : NullableContextOptions.Disable));
    }

    private List<string> PlannedCommands(string target, string? workingDirectory = null)
        => RunBuildIn(workingDirectory ?? _root, target, "--dry-run").Split('\n').Where(l => l.Contains("dotnet")).ToList();

    // In a process of its own: a build locates its root from where its assembly is, and keeps it in statics.
    private string RunBuild(params string[] args) => RunBuildIn(_root, args);

    private string RunBuildIn(string workingDirectory, params string[] args)
    {
        var bin = Directory.CreateDirectory(Path.Combine(_root, "build", "bin")).FullName;
        var dll = Path.Combine(bin, "Build.dll");
        if (File.Exists(dll)) return RunDotnet(workingDirectory, [dll, .. args]);
        var emitted = Compile().Emit(dll);
        Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));

        foreach (var file in Directory.GetFiles(AppContext.BaseDirectory, "*.dll")
                     .Where(f => Path.GetFileName(f).StartsWith("Tamp.", StringComparison.Ordinal)
                              || Path.GetFileName(f).StartsWith("Microsoft.Extensions.", StringComparison.Ordinal)))
            File.Copy(InTreePackages.ContainsKey(Path.GetFileNameWithoutExtension(file)) ? ForChildProcesses.File(Path.GetFileNameWithoutExtension(file)) : file,
                Path.Combine(bin, Path.GetFileName(file)));
        File.WriteAllText(Path.Combine(bin, "Build.runtimeconfig.json"),
            JsonSerializer.Serialize(new
            {
                runtimeOptions = new { framework = new { name = "Microsoft.NETCore.App", version = Environment.Version.ToString() } },
            }));

        return RunDotnet(workingDirectory, [dll, .. args]);
    }

    private string RunDotnet(string workingDirectory, params string[] args)
    {
        var clock = Stopwatch.StartNew();
        var (exitCode, output) = TryDotnet(workingDirectory, args);
        Assert.True(exitCode == 0, $"`{string.Join(' ', args)}`: {ProcessReport.Of(exitCode, output, "(above)", clock.Elapsed)}");
        return output;
    }

    private (int ExitCode, string Output) TryDotnet(string workingDirectory, params string[] args)
    {
        var start = new ProcessStartInfo("dotnet", args)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            Environment = { ["NUGET_PACKAGES"] = Path.Combine(_root, "packages") },
        };
        // `dotnet test` points its children at its own SDK.
        foreach (var name in start.Environment.Keys.Where(k => k.StartsWith("MSBUILD", StringComparison.OrdinalIgnoreCase)).ToList())
            start.Environment.Remove(name);
        var watch = new HangWatch();
        using var process = Process.Start(start)!;
        var output = new ProcessOutput(process.StandardOutput, process.StandardError);
        if (!process.WaitForExit(HangWatch.Guard))
        {
            var report = $"{ProcessReport.Of(null, output.Stdout, output.Stderr, watch.Elapsed)}{Environment.NewLine}{watch.Report(process.Id)}";
            process.Kill(entireProcessTree: true);
            Assert.Fail($"`{string.Join(' ', args)}` did not finish: {report}");
        }
        if (!output.WaitForEnd(HangWatch.Guard))
            Assert.Fail($"`{string.Join(' ', args)}` ended and its output did not: {ProcessReport.Of(process.ExitCode, output.Stdout, output.Stderr, watch.Elapsed)}{Environment.NewLine}{watch.Report(process.Id)}");
        return (process.ExitCode, output.Stdout + output.Stderr);
    }
}
