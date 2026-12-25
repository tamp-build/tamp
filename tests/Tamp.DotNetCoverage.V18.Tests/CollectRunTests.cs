using System.Reflection;
using Tamp.Tests;
using Xunit;

namespace Tamp.DotNetCoverage.V18.Tests;

/// <summary>
/// #258, #263: which arguments the inner command gets is decided by dotnet-coverage, so these run the real one, from the
/// package the project downloads.
/// </summary>
public sealed class CollectRunTests : IClassFixture<CollectRunTests.ArgumentPrinter>
{
    private static readonly string[] Awkward =
    [
        // Options dotnet-coverage has too.
        "--settings", "x.runsettings", "--output", "inner-out", "-o", "short", "--nologo", "--help", "@response-file",
        // Put on one command line between quotes, which are not escaped.
        "--results-directory", @"C:\work\coverage\", "next", @"C:\two words\\", "-p:NoWarn=\"A;B\"", "say \"hi there\"", @"a\""b", "",
        // The inner command's own separator.
        "--", "end",
    ];

    private readonly ArgumentPrinter _printer;

    public CollectRunTests(ArgumentPrinter printer) => _printer = printer;

    [Fact]
    public void The_Inner_Command_Gets_Exactly_Its_Own_Arguments()
    {
        using var dir = new TempDirectory();
        var output = dir.File("outer.coverage");

        var run = Run(DotNetCoverage.Collect(Tool, Inner(dir, Awkward), s => s.SetOutput(output)));

        Assert.True(run.ExitCode == 0, run.Report);
        Assert.Equal(Awkward, ArgumentPrinter.Received(run.Stdout));
        Assert.True(File.Exists(output), run.Report);
        Assert.False(File.Exists(dir.File("inner-out")), run.Report);
    }

    /// <summary>#332: dotnet-coverage started the command without its argument.</summary>
    [Fact]
    public void An_Argument_That_Is_The_Same_As_The_Executable_Arrives()
    {
        using var dir = new TempDirectory();
        var inner = new CommandPlan { Executable = _printer.Program, Arguments = [_printer.Program], WorkingDirectory = dir.Path };

        var run = Run(DotNetCoverage.Collect(Tool, inner, s => s.SetOutput(dir.File("outer.coverage"))));

        Assert.True(run.ExitCode == 0, run.Report);
        Assert.True(ArgumentPrinter.Received(run.Stdout).SequenceEqual([_printer.Program]), run.Report);
    }

    private CommandPlan Inner(TempDirectory dir, params string[] arguments) =>
        new() { Executable = "dotnet", Arguments = [_printer.Assembly, .. arguments], WorkingDirectory = dir.Path };

    private static Tool Tool => new(AbsolutePath.Create(Path.GetFullPath("dotnet-coverage")));

    /// <summary>The plan, but with the tool started from the package: what an installed tool's executable does.</summary>
    private static ChildRun Run(CommandPlan plan)
    {
        var package = typeof(CollectRunTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "DotNetCoveragePackage").Value!;
        var tool = Assert.Single(Directory.GetFiles(package, "dotnet-coverage.dll", SearchOption.AllDirectories));
        var environment = new Dictionary<string, string>(plan.Environment)
        {
            ["DOTNET_COVERAGE_TELEMETRY_OPTOUT"] = "1",
        };
        return ChildRun.Of("dotnet", [tool, .. plan.Arguments], plan.WorkingDirectory, environment);
    }

    /// <summary>A program that prints each argument it gets on a line.</summary>
    public sealed class ArgumentPrinter : IDisposable
    {
        private readonly TempDirectory _dir = new();

        public ArgumentPrinter()
        {
            File.WriteAllText(_dir.File("printer.csproj"),
                $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net{Environment.Version.Major}.0</TargetFramework></PropertyGroup></Project>");
            File.WriteAllText(_dir.File("Program.cs"), "foreach (var a in args) System.Console.WriteLine(\"ARG:\" + a);");
            var build = ChildRun.Of("dotnet", ["build", "-o", _dir.File("out"), "--nologo"], _dir.Path);
            Assert.True(build.ExitCode == 0, build.Report);
            Assembly = Path.Combine(_dir.File("out"), "printer.dll");
        }

        public string Assembly { get; }

        /// <summary>The same as a program of its own.</summary>
        public string Program => Path.ChangeExtension(Assembly, OperatingSystem.IsWindows() ? ".exe" : null);

        public static string[] Received(string stdout) =>
            [.. stdout.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.StartsWith("ARG:", StringComparison.Ordinal)).Select(l => l[4..])];

        public void Dispose() => _dir.Dispose();
    }
}
