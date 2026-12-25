using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Tamp.Tests;
using Xunit;

namespace Tamp.DotNetCoverage.V18.Tests;

/// <summary>#337: on Windows, a tool installed at a long path collects nothing and exits 0. These run the real one.</summary>
public sealed class ProfilerPathTests(CollectRunTests.ArgumentPrinter program) : IClassFixture<CollectRunTests.ArgumentPrinter>
{
    private sealed class WindowsFactAttribute : FactAttribute
    {
        public WindowsFactAttribute()
        {
            if (!OperatingSystem.IsWindows()) Skip = "The limit is one of Windows.";
        }
    }

    private static string EngineName => RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64";

    // Below the limit by more than a short name in the path to the temp directory (RUNNER~1) can grow to.
    private const int Works = ProfilerPath.Longest - 10;

    [WindowsFact]
    public void Below_The_Limit_There_Is_Coverage()
    {
        using var dir = new TempDirectory();
        var tool = Install(dir, Works);
        var output = dir.File("result.cobertura.xml");

        var (exitCode, text) = Run(DotNetCoverage.Collect(tool, Program, s => s.SetOutput(output).SetOutputFormat(CoverageFormat.Cobertura)));

        Assert.True(exitCode == 0, text);
        Assert.False(ProfilerPath.IsEmpty(output), text);
        Assert.Contains("<package ", File.ReadAllText(output), StringComparison.Ordinal);
    }

    [WindowsFact]
    public void Over_The_Limit_The_Run_Fails_And_Says_Why()
    {
        using var dir = new TempDirectory();
        var tool = Install(dir, ProfilerPath.Longest + 1);

        foreach (var format in new[] { CoverageFormat.Cobertura, CoverageFormat.Xml, CoverageFormat.Coverage })
        {
            var output = dir.File($"result.{format}");
            var ex = Assert.ThrowsAny<InvalidOperationException>(() => Run(DotNetCoverage.Collect(tool, Program, s => s.SetOutput(output).SetOutputFormat(format))));
            Assert.Contains($"'{output}' is empty", ex.Message, StringComparison.Ordinal);
            Assert.Contains("shorter by at least 1 character(s)", ex.Message, StringComparison.Ordinal);
        }
    }

    [WindowsFact]
    public void Over_The_Limit_The_Default_Output_Is_Looked_At_Too()
    {
        using var dir = new TempDirectory();
        var tool = Install(dir, ProfilerPath.Longest + 1);
        var ex = Assert.ThrowsAny<InvalidOperationException>(() => Run(DotNetCoverage.Collect(tool, Program with { WorkingDirectory = dir.Path }, s => s.SetOutputFormat(CoverageFormat.Cobertura))));
        Assert.Contains(dir.File("output.cobertura.xml"), ex.Message, StringComparison.Ordinal);
    }

    /// <summary>An empty file that is right: no .NET program ran, so there is nothing to cover.</summary>
    [WindowsFact]
    public void An_Empty_Result_Of_A_Tool_That_Works_Is_No_Error()
    {
        using var dir = new TempDirectory();
        var tool = Install(dir, Works);
        var output = dir.File("result.coverage");

        var (exitCode, text) = Run(DotNetCoverage.Collect(tool, new CommandPlan { Executable = "where", Arguments = ["cmd"] }, s => s.SetOutput(output)));

        Assert.True(exitCode == 0, text);
        Assert.True(ProfilerPath.IsEmpty(output), text);
    }

    [Theory]
    [InlineData("<?xml version=\"1.0\"?>\n<coverage line-rate=\"1\">\n  <packages />\n</coverage>", true)]
    [InlineData("<?xml version=\"1.0\"?>\n<results />", true)]
    [InlineData("PCH\u00ff\u0001\0\0\0\0\0", true)]
    [InlineData("<coverage line-rate=\"1\"><packages><package name=\"a\" /></packages></coverage>", false)]
    [InlineData("<results><modules><module name=\"a\" /></modules></results>", false)]
    public void Only_A_File_Without_A_Module_Is_Empty(string content, bool empty)
    {
        using var dir = new TempDirectory();
        File.WriteAllText(dir.File("result"), content, Encoding.Latin1);
        Assert.Equal(empty, ProfilerPath.IsEmpty(dir.File("result")));
    }

    [Fact]
    public void A_File_That_Is_Not_There_Is_Not_Called_Empty()
    {
        using var dir = new TempDirectory();
        Assert.False(ProfilerPath.IsEmpty(dir.File("result")));
    }

    private CommandPlan Program => new() { Executable = "dotnet", Arguments = [program.Assembly, "hello"] };

    private static (int ExitCode, string Output) Run(CommandPlan plan)
    {
        var output = new StringWriter(); // the runner writes a line at a time
        var exitCode = ProcessRunner.Execute(plan, output, output);
        return (exitCode, $"exit code {exitCode}{Environment.NewLine}{output}");
    }

    /// <summary>What <c>[NuGetPackage]</c> does, in a directory that gives the profiler's path this length.</summary>
    private static Tool Install(TempDirectory dir, int length)
    {
        var package = typeof(ProfilerPathTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "DotNetCoveragePackage").Value!;
        var version = Path.GetFileName(package);
        var profiler = Path.Combine(".store", "dotnet-coverage", version, "dotnet-coverage", version, "tools", "net8.0", "any", EngineName, $"MicrosoftInstrumentationEngine_{EngineName}.dll");
        var toolPath = Path.Combine(dir.Path, new string('x', length - dir.Path.Length - profiler.Length - 2));

        var install = ChildRun.Of("dotnet", ["tool", "install", "dotnet-coverage", "--version", version, "--tool-path", toolPath, "--source", package], dir.Path);
        Assert.True(install.ExitCode == 0, install.Report);
        Assert.True(File.Exists(Path.Combine(toolPath, profiler)), install.Report);
        Assert.Equal(length, Path.Combine(toolPath, profiler).Length);
        return new Tool(AbsolutePath.Create(Path.Combine(toolPath, "dotnet-coverage.exe")));
    }
}
