using Tamp.Migrate.Verify;
using Xunit;

namespace Tamp.Migrate.Tests;

/// <summary>
/// The place the real compile runs (<see cref="BuildStartTests"/> has the real start): <c>--verify</c> through <see cref="DotnetBuildCompiler"/>, which starts
/// <c>dotnet build</c> with the injected targets file and the embedded probe. Everything else about the compile
/// is tested from canned input; what is here can only be seen in a real build:
/// <list type="bullet">
/// <item>a generator still runs before the compiler's declaration-stage gate (the whole count depends on it;
/// a compiler that changes this must fail a test, not quietly halve the numbers);</item>
/// <item>the compiler names files by their physical path, so the repository is reached through a symbolic
/// link where the OS lets the test make one;</item>
/// <item>the build has a source generator of its own (<c>[GeneratedRegex]</c>), whose output the probe can't
/// see on its own;</item>
/// <item>the repository customises its build in the two ways that used to defeat the injection: its own
/// <c>CustomAfterMicrosoftCommonTargets</c>, and an <c>ErrorLog</c> set in Directory.Build.targets;</item>
/// <item>the probe changes nothing about a build that is clean, and the run leaves nothing behind.</item>
/// </list>
/// The project under test references no package, targets the framework of the SDK that builds it, and sits
/// under a NuGet.config with no package source, so the build needs nothing but the SDK the tests already run
/// on: no network, no Tamp package. Nothing here is timed.
/// </summary>
[Collection(BuildStartTests.RealBuilds)]
public sealed class VerifyBuildTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("tamp-migrate-tests-").FullName;

    public void Dispose()
    {
        try
        {
            foreach (var link in new[] { Path.Combine(_temp, "link"), Path.Combine(_temp, "real", "Shared") }.Where(l => new DirectoryInfo(l).LinkTarget is not null))
                Directory.Delete(link); // the link, not what it leads to
            Directory.Delete(_temp, recursive: true);
        }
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

    // The repository hooks a targets file of its own in where verify hooks its file in. The build needs it.
    private const string DirectoryBuildProps = """
        <Project>
          <PropertyGroup>
            <CustomAfterMicrosoftCommonTargets>$(MSBuildThisFileDirectory)eng/after.targets</CustomAfterMicrosoftCommonTargets>
          </PropertyGroup>
        </Project>

        """;

    private const string AfterTargets = """
        <Project>
          <PropertyGroup>
            <DefineConstants>$(DefineConstants);REPOSITORY_HOOK</DefineConstants>
          </PropertyGroup>
        </Project>

        """;

    // Evaluated after anything imported from Microsoft.Common.targets, so at evaluation this would win.
    private const string DirectoryBuildTargets = """
        <Project>
          <PropertyGroup>
            <ErrorLog>$(MSBuildProjectDirectory)/obj/own.sarif,version=2.1</ErrorLog>
          </PropertyGroup>
        </Project>

        """;

    private const string Head = """
        using System.Text.RegularExpressions;

        #if !REPOSITORY_HOOK
        #error The repository's own CustomAfterMicrosoftCommonTargets was not imported.
        #endif

        """;

    private const string Broken = Head + """
        partial class Build : NoSuchBase
        {
            [GeneratedRegex("a+")] private static partial Regex Letters();
            [GeneratedRegex("[0-9]+")] private static partial Regex Digits();

            void Publish()
            {
                // TAMP-MIGRATE(logging.serilog): Tamp captures each target's console output; there is no build Logger.
                Log.Information("published");
                NoSuchHelper.Announce();
            }
        }

        """;

    private const string Fixed = Head + """
        partial class Build
        {
            [GeneratedRegex("a+")] private static partial Regex Letters();
            [GeneratedRegex("[0-9]+")] private static partial Regex Digits();

            void Publish()
            {
                System.Console.WriteLine(Letters().IsMatch("published") || Digits().IsMatch("1"));
            }
        }

        """;

    private string Repository(string buildCs)
    {
        var real = Directory.CreateDirectory(Path.Combine(_temp, "real")).FullName;
        var build = Directory.CreateDirectory(Path.Combine(real, "build")).FullName;
        Directory.CreateDirectory(Path.Combine(real, "eng"));
        // Nothing above the temporary directory reaches this build, and it can't go looking for packages.
        File.WriteAllText(Path.Combine(real, "NuGet.config"), "<configuration><packageSources><clear /></packageSources></configuration>\n");
        File.WriteAllText(Path.Combine(real, "Directory.Build.props"), DirectoryBuildProps);
        File.WriteAllText(Path.Combine(real, "Directory.Build.targets"), DirectoryBuildTargets);
        File.WriteAllText(Path.Combine(real, "Directory.Packages.props"), "<Project />\n");
        File.WriteAllText(Path.Combine(real, "eng", "after.targets"), AfterTargets);
        File.WriteAllText(Path.Combine(build, "_build.csproj"), Project);
        File.WriteAllText(Path.Combine(build, "Build.cs"), buildCs);
        return real;
    }

    // The repository as the user names it: through a symbolic link where this account may create one.
    private string Linked(string real)
    {
        var link = Path.Combine(_temp, "link");
        try { Directory.CreateSymbolicLink(link, real); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return real; }
        return link;
    }

    // What is in the repository, the build's own output and the reports aside.
    private static List<string> Listing(string real) =>
        Directory.EnumerateFiles(real, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(real, f).Replace('\\', '/'))
            .Where(f => !f.StartsWith("build/bin/", StringComparison.Ordinal) && !f.StartsWith("build/obj/", StringComparison.Ordinal)
                && !f.StartsWith("tamp-migration.", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToList();

    private static int Line(string text, string of) =>
        Array.FindIndex(text.ReplaceLineEndings("\n").Split('\n'), l => l.Contains(of, StringComparison.Ordinal)) + 1;

    [Fact]
    public void A_Real_Build_Reports_Every_Stage_And_Then_Compiles_Clean()
    {
        var real = Repository(Broken);
        var root = Linked(real);
        var scratch = Directory.CreateDirectory(Path.Combine(_temp, "scratch")).FullName;
        var before = Listing(real);
        var runs = new RunReport();

        var exit = Program.Run(["nuke", "--root", root, "--dry-run", "--verify"], new DotnetBuildCompiler(scratch, runs.Run));

        var verify = VerifyReport.Read(File.ReadAllText(Path.Combine(real, "tamp-migration.json")))!;
        Assert.True(verify.Status != VerifyStatus.NotCompiled, string.Join("\n", verify.BuildErrors.Append(runs.ToString())));
        Assert.True(verify.Complete, "the probe did not run: " + string.Join("\n", verify.Diagnostics.Select(d => $"{d.File}:{d.Line} {d.Id}: {d.Message}").Append(runs.ToString())));
        // The base type is a declaration-stage error: csc reports it and stops. The two names are in a method
        // body it never binds; they are here because the probe relayed them. The two [GeneratedRegex] methods
        // are not here: the regex generator implements them, and its output was compiled in on a second pass.
        // No CS1029 either: the repository's own targets file, which defines the constant, was still imported.
        Assert.True(verify.Diagnostics.Select(d => d.Id).SequenceEqual(["CS0246", "CS0103", "CS0103"]),
            string.Join("\n", verify.Diagnostics.Select(d => $"{d.File}:{d.Line} {d.Id}: {d.Message}")));
        Assert.True(verify.GeneratedSources > 0);
        Assert.True(verify.GeneratedSourcesIncluded);
        // Relative to the root although the compiler named them by their physical path.
        Assert.All(verify.Diagnostics, d => Assert.Equal("build/Build.cs", d.File));
        Assert.Equal([Line(Broken, "NoSuchBase"), Line(Broken, "Log.Information"), Line(Broken, "NoSuchHelper")], verify.Diagnostics.Select(d => d.Line));
        Assert.Equal(new FlaggedBy(FlaggedVia.Marker, "logging.serilog", "build/Build.cs", Line(Broken, "TAMP-MIGRATE")), verify.Diagnostics[1].FlaggedBy);
        Assert.Null(verify.Diagnostics[0].FlaggedBy);
        Assert.Null(verify.Diagnostics[2].FlaggedBy);
        Assert.Equal(MigrateExitCodes.UnflaggedErrors, exit);
        // Of everything the compile read, the repository's own targets file is the one the hash does not cover.
        Assert.Equal(["eng/after.targets"], verify.InputsNotHashed);
        // Nothing of the verify run is left: not in its scratch directory, and not in the repository, where
        // only the build's own output and the two reports are new.
        Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        Assert.Equal(before, Listing(real));

        // The agent's next turn: fix it, check again.
        File.WriteAllText(Path.Combine(real, "build", "Build.cs"), Fixed);

        runs = new RunReport();
        var again = Program.Run(["nuke", "--root", root, "--dry-run", "--verify"], new DotnetBuildCompiler(scratch, runs.Run));

        var clean = VerifyReport.Read(File.ReadAllText(Path.Combine(real, "tamp-migration.json")))!;
        // It compiles. It has nothing of Tamp's in it, so it was not started, and that is no pass (BuildStartTests has one that is).
        Assert.True(clean.Status == VerifyStatus.StartNotVerified, string.Join("\n", clean.BuildErrors.Concat(clean.Diagnostics.Select(d => $"{d.Id}: {d.Message}")).Append(runs.ToString())));
        Assert.Contains("could not be shown to be a Tamp build, so it was not run", clean.Start?.Reason, StringComparison.Ordinal);
        Assert.Equal(MigrateExitCodes.NotVerified, again);
        Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        Assert.Equal(before, Listing(real));
    }

    /// <summary>
    /// The build project names nothing of NUKE's: <c>Directory.Build.props</c> gives it another project, and that one
    /// is where it comes from. A project stands in for the package, so the real restore needs no network.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the repository reached through a link, as every one in macOS's temp directory is
    public void A_Nuke_Reference_Behind_A_Props_File_And_Another_Project_Is_Found_And_Nothing_Is_Compiled(bool linked)
    {
        var real = NukeBehindAnotherProject();
        var root = linked ? DirectoryLink.Create(Path.Combine(_temp, "link"), real) : real;
        var scratch = Directory.CreateDirectory(Path.Combine(_temp, "scratch")).FullName;

        var exit = Program.Run(["nuke", "--root", root, "--dry-run", "--verify"], new DotnetBuildCompiler(scratch, RunReport.RunToItsEnd));

        var verify = VerifyReport.Read(File.ReadAllText(Path.Combine(real, "tamp-migration.json")))!;
        Assert.Contains("Nuke.Components", Assert.Single(verify.BuildErrors), StringComparison.Ordinal);
        Assert.Equal((VerifyStatus.NotCompiled, MigrateExitCodes.NotVerified), (verify.Status, exit));
        Assert.False(Directory.Exists(Path.Combine(real, "build", "bin")));
    }

    /// <summary>
    /// A link further down can't be resolved for NuGet. On Windows it loses nothing; elsewhere the restore succeeds without
    /// NUKE in it, and the build is not compiled because that can't be told.
    /// </summary>
    [Fact]
    public void A_Nuke_Reference_Behind_A_Linked_Project_Is_Not_Compiled_Either()
    {
        var real = PhysicalPath.Of(NukeBehindAnotherProject());
        var elsewhere = Path.Combine(_temp, "elsewhere");
        Directory.Move(Path.Combine(real, "Shared"), elsewhere);
        DirectoryLink.Create(Path.Combine(real, "Shared"), elsewhere);
        var scratch = Directory.CreateDirectory(Path.Combine(_temp, "scratch")).FullName;

        var result = new DotnetBuildCompiler(scratch, RunReport.RunToItsEnd).Compile(Path.Combine(real, "build", "_build.csproj"), TimeSpan.FromMinutes(10));

        Assert.False(result.Succeeded);
        Assert.False(Directory.Exists(Path.Combine(real, "build", "bin")));
        if (OperatingSystem.IsWindows()) Assert.Equal("Nuke.Components", result.NukePackage);
        else Assert.Contains("Shared.csproj is reached through a symbolic link", Assert.Single(result.BuildErrors), StringComparison.Ordinal);
    }

    private string NukeBehindAnotherProject()
    {
        var real = Repository(Fixed);
        foreach (var name in new[] { "Shared", "Nuke.Components" })
        {
            Directory.CreateDirectory(Path.Combine(real, name));
            var reference = name == "Shared" ? "<ItemGroup><ProjectReference Include=\"../Nuke.Components/Nuke.Components.csproj\" /></ItemGroup></Project>" : "</Project>";
            File.WriteAllText(Path.Combine(real, name, name + ".csproj"), Project.Replace("</Project>", reference, StringComparison.Ordinal));
        }
        File.WriteAllText(Path.Combine(real, "build", "Directory.Build.props"),
            "<Project><ItemGroup><ProjectReference Include=\"../Shared/Shared.csproj\" /></ItemGroup></Project>\n");
        return real;
    }

    /// <summary>What a task prints, however it is dressed, is not in the report; which error it was and where, is.</summary>
    [Fact]
    public void What_The_Builds_Own_Tasks_Print_Is_Not_Repeated()
    {
        var real = Repository(Fixed);
        File.WriteAllText(Path.Combine(real, "build", "Directory.Build.targets"), """
            <Project>
              <Target Name="Login" BeforeTargets="CoreCompile">
                <Exec Command="echo login : error AUTH401: token $(FEED_TOKEN) was rejected" ContinueOnError="true" />
                <Error Code="ACME1" Text="$(FEED_TOKEN)" ContinueOnError="ErrorAndContinue" />
                <Exec Command="echo $(FEED_TOKEN) &amp;&amp; exit 3" />
              </Target>
              <PropertyGroup><FEED_TOKEN>s3cr3t-value</FEED_TOKEN></PropertyGroup>
            </Project>

            """);
        var scratch = Directory.CreateDirectory(Path.Combine(_temp, "scratch")).FullName;

        var exit = Program.Run(["nuke", "--root", real, "--dry-run", "--verify"], new DotnetBuildCompiler(scratch, RunReport.RunToItsEnd));

        Assert.Equal(MigrateExitCodes.NotVerified, exit);
        var json = File.ReadAllText(Path.Combine(real, "tamp-migration.json"));
        Assert.DoesNotContain("s3cr3t", json, StringComparison.Ordinal);
        Assert.DoesNotContain("s3cr3t", File.ReadAllText(Path.Combine(real, "tamp-migration.md")), StringComparison.Ordinal);
        var errors = VerifyReport.Read(json)!.BuildErrors;
        Assert.Contains(errors, e => e.StartsWith("ACME1 (build/Directory.Build.targets, line 4): (message withheld", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("MSB3073 (build/Directory.Build.targets, line 5): a command the build runs failed", StringComparison.Ordinal));
    }

    /// <summary>
    /// A compile that runs past its limit is stopped and reported as such. The limit here is one that no
    /// <c>dotnet</c> process can meet, so the outcome doesn't depend on how fast the machine is.
    /// </summary>
    [Fact]
    public void A_Compile_Past_Its_Time_Limit_Is_Stopped_And_Is_Not_A_Pass()
    {
        var real = Repository(Fixed);
        var scratch = Directory.CreateDirectory(Path.Combine(_temp, "scratch")).FullName;

        var result = new DotnetBuildCompiler(scratch).Compile(Path.Combine(real, "build", "_build.csproj"), TimeSpan.FromTicks(1));

        Assert.False(result.Succeeded);
        Assert.Empty(result.Errors);
        Assert.Contains("did not finish within", Assert.Single(result.BuildErrors), StringComparison.Ordinal);
        Assert.Contains("--verify-timeout", result.BuildErrors[0], StringComparison.Ordinal);

        var report = Verifier.Run(real, "build", [], new DotnetBuildCompiler(scratch), Mapping.MigrationMapping.LoadEmbedded(), TimeSpan.FromTicks(1));
        Assert.Equal(VerifyStatus.NotCompiled, report.Status);
        Assert.Equal(MigrateExitCodes.NotVerified, report.ExitCode);
    }

    /// <summary>
    /// MSBuild's own answer to which files a project compiles, from an evaluation: no restore, nothing written. Each file here
    /// is brought in by something the text of the project and of the files usually beside it does not show.
    /// </summary>
    [Fact]
    public void MSBuild_Says_Which_Files_A_Project_Compiles_However_They_Come_In()
    {
        var root = Path.Combine(PhysicalPath.Of(_temp), "above", "repo");
        void File_(string path, string text)
        {
            var full = Path.GetFullPath(Path.Combine([root, .. path.Split('/')]));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
        }
        string Adds(string folder) => $"<Project><ItemGroup><Compile Include=\"$(MSBuildThisFileDirectory){folder}/*.cs\" /></ItemGroup></Project>";
        File_("build/_build.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <DirectoryBuildTargetsPath>$(MSBuildThisFileDirectory)../eng/x.targets</DirectoryBuildTargetsPath>
              </PropertyGroup>
            </Project>
            """);
        File_("build/_build.csproj.user", Adds("../user"));
        File_("eng/x.targets", Adds("../redirected"));
        File_("../Directory.Build.props", Adds("outside"));
        foreach (var file in new[] { "build/Build.cs", "build/parts/bin/Nested.cs", "build/obj/Old.cs", "user/User.cs", "redirected/Redirected.cs", "../outside/Outside.cs", "other/Not.cs" })
            File_(file, "");

        // Still running after no time at all, so what is waited for is said, once; not after the whole limit.
        using var said = new StringWriter();
        var answer = ProjectEvaluation.Of(root, Path.Combine(root, "build", "_build.csproj"), TimeSpan.Zero, said);
        Assert.Equal("tamp-migrate: waiting for `dotnet msbuild` to say which files _build.csproj compiles (it is stopped after 2 minutes, and the run goes on without the answer).", said.ToString().TrimEnd());
        using var nothing = new StringWriter();
        Assert.Null(ProjectEvaluation.Of(root, Path.Combine(root, "build", "_build.csproj"), TimeSpan.FromMinutes(2), nothing).Problem);
        Assert.Empty(nothing.ToString());

        Assert.Null(answer.Problem);
        Assert.Equal(["(outside the repository)", "build/Build.cs", "build/parts/bin/Nested.cs", "redirected/Redirected.cs", "user/User.cs"], answer.Compiled.Order(StringComparer.Ordinal));
        Assert.Equal(["(outside the repository)", "eng/x.targets", "build/_build.csproj.user"], answer.Imports.Select(i => i.Path));
        Assert.Equal(["Old.cs"], Directory.EnumerateFileSystemEntries(Path.Combine(root, "build", "obj")).Select(Path.GetFileName));

        File_("build/_build.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><Broken");
        Assert.NotNull(ProjectEvaluation.Of(root, Path.Combine(root, "build", "_build.csproj")).Problem);
    }
}
