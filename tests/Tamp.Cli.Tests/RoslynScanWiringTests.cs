using Xunit;

namespace Tamp.Cli.Tests;

/// <summary>
/// tamp#255: this repository's own Roslyn security scan covers the shipped projects, not the tests. MSBuild is asked
/// for the value, because the mistake was one of evaluation order.
/// </summary>
public sealed class RoslynScanWiringTests
{
    [Theory]
    [InlineData("src/Tamp.Sbom/Tamp.Sbom.csproj", "Tamp.Sbom-net10.0.sarif,version=2.1", "-p:TargetFramework=net10.0")]
    [InlineData("build/Build.csproj", "Build-net10.0.sarif,version=2.1")] // one target framework, set in the project
    [InlineData("tests/Tamp.Sbom.Tests/Tamp.Sbom.Tests.csproj", "", "-p:TargetFramework=net10.0")]
    public void Only_A_Project_That_Is_Not_A_Test_Project_Writes_A_Sarif(string project, string file, params string[] more)
    {
        var (run, report) = ProcessReport.Of(() => MigrateForwarder.CaptureProcess(
            "dotnet",
            ["msbuild", Path.Combine(RepositoryRoot(), project), "-nologo", "-getProperty:ErrorLog", "-p:IncludeSecurityAnalyzers=true", .. more],
            TimeSpan.FromMinutes(5)));

        Assert.True(run.ExitCode == 0 && !run.OutputIncomplete, report);
        Assert.True(Path.GetFileName(run.Stdout.Trim()) == file, report);
    }

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Tamp.slnx"))) return directory.FullName;
        throw new InvalidOperationException("Tamp.slnx was not found above " + AppContext.BaseDirectory);
    }
}
