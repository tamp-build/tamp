using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Tamp.Cli.Scaffold.Templates;
using Tamp.Tests;
using Xunit;

namespace Tamp.Cli.Tests;

/// <summary>The real <c>tamp</c> command in a process of its own: what it prints, and to which stream (#238, #239, #242).</summary>
public sealed class CommandLineTests : IDisposable
{
    private static readonly TimeSpan Limit = HangWatch.Guard;
    private static readonly string Tamp = Path.Combine(AppContext.BaseDirectory, "Tamp.Cli.dll");

    private readonly TempDirectory _root = new();

    public void Dispose() => _root.Dispose();

    /// <summary>#238: <c>tamp: dispatching to …</c> was the first line of what <c>jq</c> got.</summary>
    [Fact]
    public void What_A_Program_Reads_Is_The_Builds_Output_And_Nothing_Else()
    {
        WriteBuild();

        var list = Run("dotnet", [Tamp, "--list", "--format", "json"]);
        Assert.True(list.ExitCode == 0 && list.Stderr.Length == 0, list.Report);
        Assert.True(IsJson(list.Stdout), list.Report);

        var run = Run("dotnet", [Tamp, "Hello", "--reporter", "json"]);
        Assert.True(run.ExitCode == 0 && run.Stderr.Length == 0, run.Report);
        var lines = run.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.True(lines.Length > 0 && lines.All(IsJson), run.Report);
    }

    /// <summary>#332: <c>dotnet run</c> prints the warnings of the compile on standard output, before the JSON.</summary>
    [Fact]
    public void A_Compiler_Warning_Is_Not_On_The_Standard_Output_A_Program_Reads()
    {
        WriteBuild();
        WarnInBuild();

        foreach (var arguments in new[] { new[] { "--list", "--format", "json" }, ["Hello", "--plan", "--format=json"], ["Hello", "--reporter", "json"] })
        {
            File.AppendAllText(_root.File("build/Build.cs"), "// so that it is compiled again\n");
            var run = Run("dotnet", [Tamp, .. arguments]);

            Assert.True(run.ExitCode == 0 && run.Stderr.Contains("CS1030", StringComparison.Ordinal), run.Report);
            var json = arguments.Contains("--reporter") ? run.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [run.Stdout];
            Assert.True(json.Length > 0 && json.All(IsJson), run.Report);
        }
    }

    [Fact]
    public void A_Compile_Error_Is_Shown_When_Json_Was_Asked_For()
    {
        WriteBuild();
        File.AppendAllText(_root.File("build/Build.cs"), "\n#error not today\n");

        var run = Run("dotnet", [Tamp, "--list", "--format", "json"]);

        Assert.True(run.ExitCode == 1 && run.Stdout.Length == 0, run.Report);
        Assert.True(run.Stderr.Contains("error CS1029", StringComparison.Ordinal) && run.Stderr.Contains("not today", StringComparison.Ordinal), run.Report);
    }

    /// <summary>What the build's own <c>Main</c> prints before the JSON is not JSON either.</summary>
    [Fact]
    public void Text_Of_Main_Before_The_Json_Goes_To_Standard_Error()
    {
        WriteBuild();
        var source = File.ReadAllText(_root.File("build/Build.cs"));
        File.WriteAllText(_root.File("build/Build.cs"), source.Replace("=> Execute<Build>(args);",
            "{ System.Console.WriteLine(\"{hello} from Main\"); return Execute<Build>(args); }", StringComparison.Ordinal));

        var run = Run("dotnet", [Tamp, "--list", "--format", "json"]);

        Assert.True(run.ExitCode == 0 && IsJson(run.Stdout) && run.Stderr.Trim() == "{hello} from Main", run.Report);
    }

    /// <summary>A person reads the warnings where they always were.</summary>
    [Fact]
    public void Without_Json_A_Compiler_Warning_Stays_On_Standard_Output()
    {
        WriteBuild();
        WarnInBuild();

        var run = Run("dotnet", [Tamp, "--list"]);

        Assert.True(run.ExitCode == 0 && run.Stderr.Length == 0 && run.Stdout.Contains("CS1030", StringComparison.Ordinal), run.Report);
    }

    [Theory]
    [InlineData(true, "--list", "--format", "json")]
    [InlineData(true, "--format=JSON", "--list")]
    [InlineData(true, "Ci", "--plan", "--format", "json")]
    [InlineData(true, "--list-tree", "--format=json")]
    [InlineData(true, "Ci", "--reporter", " json ")]
    [InlineData(true, "Ci", "--reporter=json")]
    [InlineData(false, "--list")]
    [InlineData(false, "--list", "--format", "text")]
    [InlineData(false, "--list", "--format")]
    [InlineData(false, "Ci", "--format", "json")] // runs, and prints text
    [InlineData(false, "json", "--formatter", "json")]
    public void It_Is_Known_When_The_Build_Prints_Json(bool json, params string[] args) => Assert.Equal(json, Program.PrintsJson(args));

    /// <summary>A person sees which build is started, also when stdout goes to a file or another program.</summary>
    [LinuxFact("script")]
    public void At_A_Terminal_The_Build_Is_Named_But_Not_On_Standard_Output()
    {
        WriteBuild();

        var terminal = Run("/usr/bin/script", ["-qec", $"exec dotnet '{Tamp}' --list > list.txt", "/dev/null"]);

        Assert.True(terminal.ExitCode == 0 && terminal.Stdout.Contains("tamp: dispatching to ", StringComparison.Ordinal), terminal.Report);
        var list = File.ReadAllText(_root.File("list.txt"));
        Assert.Contains("Hello", list);
        Assert.DoesNotContain("dispatching", list);
    }

    [Fact]
    public void The_Version_Is_The_Packages()
    {
        var run = Run("dotnet", [Tamp, "--version"]);
        Assert.True(run.ExitCode == 0 && run.Stdout.Trim() == $"tamp {MigrateForwarder.PackageVersion}", run.Report);
        Assert.Matches(@"^\d+\.\d+\.\d+(-.+)?$", MigrateForwarder.PackageVersion); // three parts, as on NuGet
    }

    /// <summary>The tests run the project as it is built by default: the package Tamp.Cli with the command <c>tamp</c>.</summary>
    [Fact]
    public void The_Help_Is_For_The_Command_That_Was_Built()
    {
        var run = Run("dotnet", [Tamp, "--help"]);
        Assert.True(run.ExitCode == 0 && run.Stdout.Contains("  tamp init ", StringComparison.Ordinal)
            && run.Stdout.Contains("install --global Tamp.Cli ", StringComparison.Ordinal), run.Report);
    }

    [Theory]
    [InlineData("tamp", "tamp", "Tamp.Cli")]
    [InlineData("dotnet-tamp", "dotnet tamp", "dotnet-tamp")]
    public void The_Help_Names_One_Command_And_Its_Package(string toolCommandName, string command, string package)
    {
        var writer = new StringWriter();
        Program.PrintHelp(writer, toolCommandName);
        var help = writer.ToString();

        foreach (var arguments in new[] { "init ", "mcp ", "migrate nuke ", "<target> ", "--version | --help" })
            Assert.Contains($"  {command} {arguments}", help);
        Assert.Contains($"dotnet tool install --global {package} ", help);
        Assert.Contains("--quiet | --verbose ", help);
        Assert.DoesNotContain("-v ", help); // the build takes it for a target
    }

    /// <summary>
    /// #239: <c>dotnet tool execute</c> took <c>--help</c> for itself and printed its own. There is no Tamp.Migrate on the only
    /// feed here, so nothing can run: that is what it has to say, and not that it needs the SDK it has.
    /// </summary>
    [Theory]
    [InlineData("--help")]
    [InlineData("nuke", "--help")]
    [InlineData("--version")]
    public void The_Sdk_Does_Not_Take_The_Options_Of_Tamp_Migrate(params string[] args)
    {
        Directory.CreateDirectory(_root.File("feed"));
        File.WriteAllText(_root.File("nuget.config"), """
            <configuration><packageSources><clear /><add key="feed" value="feed" /></packageSources></configuration>
            """);

        var run = Run("dotnet", [Tamp, "migrate", .. args]);

        Assert.True(run.ExitCode == 1 && run.Stdout.Length == 0, run.Report);
        Assert.True(run.Stderr.Contains($"{MigrateForwarder.PackageId} {MigrateForwarder.PackageVersion} could not be downloaded or started", StringComparison.Ordinal), run.Report);
        Assert.False(run.Stderr.Contains(".NET 10 SDK", StringComparison.Ordinal), run.Report);
    }

    /// <summary>
    /// #242: a marker file in the repository said that the tools were restored, also after a new pin in the manifest and to
    /// another user. The <c>dotnet</c> here only records how it is called.
    /// </summary>
    [UnixFact]
    public void Tamp_Sh_Restores_Every_Time_And_Says_Nothing_On_Standard_Output()
    {
        if (OperatingSystem.IsWindows()) return; // skipped there; this tells the analyzer
        const UnixFileMode executable = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(_root.File(".config"));
        File.WriteAllText(_root.File(".config/dotnet-tools.json"), BootstrapFiles.ToolsJson("1.0.0"));
        File.WriteAllText(_root.File("tamp.sh"), BootstrapFiles.TampSh());
        File.SetUnixFileMode(_root.File("tamp.sh"), executable);
        Directory.CreateDirectory(_root.File("bin"));
        File.WriteAllText(_root.File("bin/dotnet"), "#!/bin/sh\necho \"$*\" >> calls.txt\necho \"output of $1\"\n[ \"$1\" != tool ] || [ ! -f broken ]\n");
        File.SetUnixFileMode(_root.File("bin/dotnet"), executable);

        for (var i = 0; i < 2; i++)
        {
            var run = Run(_root.File("tamp.sh"), ["Ci", "a b"], fakeDotnet: true);
            Assert.True(run.ExitCode == 0 && run.Stdout == "output of tamp\n", run.Report);
        }
        Assert.Equal(["tool restore", "tamp Ci a b", "tool restore", "tamp Ci a b"], File.ReadAllLines(_root.File("calls.txt")));
        Assert.Equal(["dotnet-tools.json"], Directory.GetFileSystemEntries(_root.File(".config")).Select(Path.GetFileName));

        File.WriteAllText(_root.File("broken"), "");
        var failed = Run(_root.File("tamp.sh"), ["Ci"], fakeDotnet: true);
        Assert.True(failed.ExitCode == 1 && failed.Stdout.Length == 0, failed.Report);
    }

    // ------------------------------------------------------------------ helpers

    private void WriteBuild()
    {
        Directory.CreateDirectory(_root.File("build"));
        Directory.CreateDirectory(_root.File(".tamp"));
        File.WriteAllText(_root.File("Directory.Build.props"), "<Project />");
        File.WriteAllText(_root.File("Directory.Build.targets"), "<Project />");
        File.WriteAllText(_root.File("build/Build.csproj"), $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net{Environment.Version.Major}.0</TargetFramework>
                <UseAppHost>false</UseAppHost>
                <UseSharedCompilation>false</UseSharedCompilation>
              </PropertyGroup>
              <ItemGroup><Reference Include="{typeof(TampBuild).Assembly.Location}" /></ItemGroup>
            </Project>
            """);
        File.WriteAllText(_root.File("build/Build.cs"), """
            using Tamp;

            class Build : TampBuild
            {
                public static int Main(string[] args) => Execute<Build>(args);
                Target Hello => _ => _.Executes(() => { });
            }
            """);
    }

    private void WarnInBuild() => File.AppendAllText(_root.File("build/Build.cs"), "\n#warning look here\n");

    private static bool IsJson(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException) { return false; }
    }

    private sealed record Ended(int ExitCode, string Stdout, string Stderr, string Report);

    private Ended Run(string program, IEnumerable<string> arguments, bool fakeDotnet = false)
    {
        var start = new ProcessStartInfo(program, arguments)
        {
            WorkingDirectory = _root.Path,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        // `dotnet test` sets some of these for its own MSBuild, and a server or node that stays would hold the output open.
        foreach (var name in start.Environment.Keys.Where(k => k.StartsWith("MSBUILD", StringComparison.OrdinalIgnoreCase)).ToList())
            start.Environment.Remove(name);
        start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        start.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        start.Environment["DOTNET_NOLOGO"] = "1";
        // The user's cache may have the Tamp.Migrate of this version.
        start.Environment["NUGET_PACKAGES"] = _root.File("packages");
        if (fakeDotnet) start.Environment["PATH"] = _root.File("bin") + Path.PathSeparator + start.Environment["PATH"];

        var watch = new HangWatch();
        using var process = Process.Start(start)!;
        process.StandardInput.Close();
        var output = new ProcessOutput(process.StandardOutput, process.StandardError);
        string Report(int? exitCode) => ProcessReport.Of(exitCode, output.Stdout, output.Stderr, watch.Elapsed);
        if (!process.WaitForExit(Limit))
        {
            var report = $"{Report(null)}{Environment.NewLine}{watch.Report(process.Id)}";
            process.Kill(entireProcessTree: true);
            Assert.Fail($"It did not end: {report}");
        }
        if (!output.WaitForEnd(Limit)) Assert.Fail($"It ended and its output did not: {Report(process.ExitCode)}{Environment.NewLine}{watch.Report(process.Id)}");
        return new Ended(process.ExitCode, output.Stdout, output.Stderr, Report(process.ExitCode));
    }
}
