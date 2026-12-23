using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Tamp.Cli.Scaffold.Commands;
using Tamp.Cli.Scaffold.Sources;
using Tamp.NetCli.V10;
using Tamp.Scaffold;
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
    public enum Repo { NoSolution, OneSolution, SeveralSolutions, SolutionFlag }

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

    public ScaffoldedBuildCompilesTests() => Directory.CreateDirectory(_root);

    public void Dispose() { try { Directory.Delete(_root, recursive: true); } catch { } }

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

    private void Init(string template, SettingsStyle style, Repo repo)
    {
        const string solution = """
            <Solution>
              <Project Path="src/Alpha/Alpha.csproj" />
              <Project Path="tests/Alpha.Tests/Alpha.Tests.csproj" />
              <Project Path="tests/Beta.Tests/Beta.Tests.csproj" />
            </Solution>
            """;
        var app = Path.Combine(_root, "App.slnx");
        if (repo != Repo.NoSolution) File.WriteAllText(app, solution);
        if (repo == Repo.SeveralSolutions) File.WriteAllText(Path.Combine(_root, "Other.slnx"), solution);

        List<string> args = ["--template", template, "--settings-style", style.ToString()];
        if (repo == Repo.SolutionFlag) args.AddRange(["--solution", app]);
        args.Add(_root);

        var stderr = new StringWriter();
        var exit = InitCommand.Run([.. args], new StringWriter(), stderr, new FakeVersionFeed(InitCommand.ResolveCliVersion()));
        Assert.True(exit == InitCommand.ExitOk, stderr.ToString());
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

    private List<string> PlannedCommands(string target)
        => RunBuild(target, "--dry-run").Split('\n').Where(l => l.Contains("dotnet")).ToList();

    // In a process of its own: a build locates its root from where its assembly is, and keeps it in statics.
    private string RunBuild(params string[] args)
    {
        var bin = Directory.CreateDirectory(Path.Combine(_root, "build", "bin")).FullName;
        var dll = Path.Combine(bin, "Build.dll");
        var emitted = Compile().Emit(dll);
        Assert.True(emitted.Success, string.Join(Environment.NewLine, emitted.Diagnostics));

        foreach (var file in Directory.GetFiles(AppContext.BaseDirectory, "*.dll")
                     .Where(f => Path.GetFileName(f).StartsWith("Tamp.", StringComparison.Ordinal)
                              || Path.GetFileName(f).StartsWith("Microsoft.Extensions.", StringComparison.Ordinal)))
            File.Copy(file, Path.Combine(bin, Path.GetFileName(file)));
        File.WriteAllText(Path.Combine(bin, "Build.runtimeconfig.json"),
            JsonSerializer.Serialize(new
            {
                runtimeOptions = new { framework = new { name = "Microsoft.NETCore.App", version = Environment.Version.ToString() } },
            }));

        var start = new ProcessStartInfo("dotnet", [dll, .. args])
        {
            WorkingDirectory = _root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        using var process = Process.Start(start)!;
        var stderr = process.StandardError.ReadToEndAsync();
        var stdout = process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit(TimeSpan.FromMinutes(1)))
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail($"`{string.Join(' ', args)}` did not finish within a minute.");
        }
        var output = stdout.GetAwaiter().GetResult();
        Assert.True(process.ExitCode == 0, output + stderr.GetAwaiter().GetResult());
        return output;
    }
}
