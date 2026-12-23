using Tamp.Migrate.Verify;
using Xunit;

namespace Tamp.Migrate.Tests;

/// <summary>
/// The one place the real compile runs: <c>--verify</c> through <see cref="DotnetBuildCompiler"/>, which starts
/// <c>dotnet build</c> with the injected targets file and the embedded probe. It is here because everything
/// else about the compile is tested from canned input, and two things can only be seen in a real build:
/// that a generator still runs before the compiler's declaration-stage gate (the whole count depends on it; a
/// compiler that changes this must fail a test, not quietly halve the numbers), and that the probe changes
/// nothing about a build that is clean.
///
/// The project under test references no package, targets the framework of the SDK that builds it, and sits
/// under a NuGet.config with no package source, so the build needs nothing but the SDK the tests already run
/// on: no network, no Tamp package. Nothing here is timed.
/// </summary>
public sealed class VerifyBuildTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("tamp-migrate-tests-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the OS temp directory */ }
    }

    // TreatWarningsAsErrors: the probe reports notes, and a strict build must still pass with it attached.
    private const string Project = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net$(BundledNETCoreAppTargetFrameworkVersion)</TargetFramework>
            <OutputType>Library</OutputType>
            <ImplicitUsings>disable</ImplicitUsings>
            <Nullable>disable</Nullable>
            <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
            <NuGetAudit>false</NuGetAudit>
          </PropertyGroup>
        </Project>

        """;

    private const string Broken = """
        class Build : NoSuchBase
        {
            void Publish()
            {
                // TAMP-MIGRATE(logging.serilog): Tamp captures each target's console output; there is no build Logger.
                Log.Information("published");
                NoSuchHelper.Announce();
            }
        }

        """;

    private const string Fixed = """
        class Build
        {
            void Publish()
            {
                System.Console.WriteLine("published");
            }
        }

        """;

    [Fact]
    public void A_Real_Build_Reports_Every_Stage_And_Then_Compiles_Clean()
    {
        var build = Directory.CreateDirectory(Path.Combine(_root, "build")).FullName;
        // Nothing above the temporary directory reaches this build, and it can't go looking for packages.
        File.WriteAllText(Path.Combine(_root, "NuGet.config"), "<configuration><packageSources><clear /></packageSources></configuration>\n");
        File.WriteAllText(Path.Combine(_root, "Directory.Build.props"), "<Project />\n");
        File.WriteAllText(Path.Combine(_root, "Directory.Build.targets"), "<Project />\n");
        File.WriteAllText(Path.Combine(_root, "Directory.Packages.props"), "<Project />\n");
        File.WriteAllText(Path.Combine(build, "_build.csproj"), Project);
        File.WriteAllText(Path.Combine(build, "Build.cs"), Broken);

        var exit = Program.Run(["nuke", "--root", _root, "--dry-run", "--verify"], new DotnetBuildCompiler());

        var verify = VerifyReport.Read(File.ReadAllText(Path.Combine(_root, "tamp-migration.json")))!;
        Assert.True(verify.Status != VerifyStatus.NotCompiled, string.Join("\n", verify.BuildErrors));
        Assert.True(verify.Complete);
        // The base type is a declaration-stage error: csc reports it and stops. The two names are in a method
        // body it never binds; they are here because the probe relayed them.
        Assert.Equal(["CS0246", "CS0103", "CS0103"], verify.Diagnostics.Select(d => d.Id));
        Assert.All(verify.Diagnostics, d => Assert.Equal("build/Build.cs", d.File));
        Assert.Equal([1, 6, 7], verify.Diagnostics.Select(d => d.Line));
        Assert.Equal(new FlaggedBy(FlaggedVia.Marker, "logging.serilog", "build/Build.cs", 5), verify.Diagnostics[1].FlaggedBy);
        Assert.Null(verify.Diagnostics[0].FlaggedBy);
        Assert.Null(verify.Diagnostics[2].FlaggedBy);
        Assert.Equal(MigrateExitCodes.UnflaggedErrors, exit);

        // The agent's next turn: fix it, check again.
        File.WriteAllText(Path.Combine(build, "Build.cs"), Fixed);

        var again = Program.Run(["nuke", "--root", _root, "--dry-run", "--verify"], new DotnetBuildCompiler());

        var clean = VerifyReport.Read(File.ReadAllText(Path.Combine(_root, "tamp-migration.json")))!;
        Assert.True(clean.Status == VerifyStatus.Clean, string.Join("\n", clean.BuildErrors.Concat(clean.Diagnostics.Select(d => $"{d.Id}: {d.Message}"))));
        Assert.Equal(MigrateExitCodes.Success, again);
        // Nothing of the verify run is left in the repository but the build's own output.
        Assert.Empty(Directory.EnumerateFiles(_root, "*.sarif", SearchOption.AllDirectories));
        Assert.Empty(Directory.EnumerateFiles(_root, "verify.targets", SearchOption.AllDirectories));
    }
}
