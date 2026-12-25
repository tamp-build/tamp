using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using Tamp.Migrate.Verify;
using Tamp.Tests;
using Xunit;

namespace Tamp.Migrate.Tests;

/// <summary>
/// <c>--verify</c> starts a build that compiles (tamp-build/tamp#281), here with real <c>dotnet</c> processes: what only they
/// show is how the runtime reports an exception, that a build that hangs is really stopped, and that one which is not Tamp's
/// never runs. The builds use the in-tree Tamp.Core, as a package in a folder the test makes: nothing comes from the network, and
/// the packages are restored beside the project. What is made of the output is in <see cref="BuildStarterTests"/>.
/// </summary>
[Collection(RealBuilds)]
public sealed class BuildStartTests : IDisposable
{
    /// <summary>The classes that start real builds, one test at a time: each is several <c>dotnet</c> processes.</summary>
    internal const string RealBuilds = "real builds";

    private readonly string _temp = PhysicalPath.Of(Directory.CreateTempSubdirectory("tamp-migrate-start-").FullName);
    private readonly string _root;

    public BuildStartTests()
    {
        _root = Path.Combine(_temp, "repo");
        Write("repo/NuGet.config", "<configuration><packageSources><clear /><add key=\"local\" value=\"../feed\" /></packageSources></configuration>\n");
        Write("repo/Directory.Build.props", "<Project />\n");
        Write("repo/Directory.Build.targets", "<Project />\n");
        Write("repo/Directory.Packages.props", "<Project />\n");
        Write("repo/build/_build.csproj", Project());
        Directory.CreateDirectory(Path.Combine(_root, ".git")); // what Tamp finds the root by
        var from = Path.GetDirectoryName(typeof(TampBuild).Assembly.Location)!;
        // The build is started.
        Pack("Tamp.Core", ForChildProcesses.File("Tamp.Core"), Path.Combine(from, "Microsoft.Extensions.FileSystemGlobbing.dll"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_temp, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the OS temp directory */ }
    }

    private const string Key = "TAMP_MIGRATE_TESTS_START_KEY";

    // Whatever way it runs, it leaves a file: when Main starts, and when a target does.
    private static string Build(string constructor) => $$"""
        using System;
        using System.IO;
        using Tamp;

        class Build : TampBuild
        {
            public static int Main(string[] args) => Execute<Build>(args);

            public Build()
            {
                {{constructor}}
            }

            Target Default => _ => _.Default().Executes(() => File.WriteAllText(RootDirectory / "TARGET-RAN.txt", ""));
        }

        """;

    /// <summary>The whole command. The build reads its standard input first: it is closed, so nothing waits there.</summary>
    [Fact]
    public void A_Build_Whose_Constructor_Throws_Is_Not_Clean_And_Once_Fixed_It_Is()
    {
        Write("repo/build/Build.cs", Build($"throw new ApplicationException($\"no access with {{Console.ReadLine() ?? Environment.GetEnvironmentVariable(\"{Key}\")}}\");"));
        Environment.SetEnvironmentVariable(Key, "s3cr3t-start-value");
        int exit;
        try { exit = Verify(); }
        finally { Environment.SetEnvironmentVariable(Key, null); }

        var json = File.ReadAllText(Path.Combine(_root, "tamp-migration.json"));
        var verify = VerifyReport.Read(json)!;
        Assert.True(verify.Status == VerifyStatus.DoesNotStart, Describe(verify));
        Assert.Equal(MigrateExitCodes.DoesNotStart, exit);
        Assert.Equal(("System.ApplicationException", $"no access with (value of {Key})"), (verify.Start?.ExceptionType, verify.Start?.Message));
        Assert.DoesNotContain("s3cr3t", json, StringComparison.Ordinal);
        Assert.DoesNotContain("s3cr3t", File.ReadAllText(Path.Combine(_root, "tamp-migration.md")), StringComparison.Ordinal);

        Write("repo/build/Build.cs", Build(""));

        exit = Verify();

        verify = VerifyReport.Read(File.ReadAllText(Path.Combine(_root, "tamp-migration.json")))!;
        Assert.True(verify.Status == VerifyStatus.Clean, Describe(verify));
        Assert.Equal((MigrateExitCodes.Success, StartOutcome.Started), (exit, verify.Start?.Outcome));
        Assert.False(File.Exists(Path.Combine(_root, "TARGET-RAN.txt")));
    }

    /// <summary>#381: it lists its targets, and stops before any of them. With a solution in the root it is clean, and still nothing ran.</summary>
    [Fact]
    public void A_Build_With_Two_Solutions_Below_The_Root_Does_Not_Start_Until_Tamp_Can_Tell_Which()
    {
        const string Solution = "Microsoft Visual Studio Solution File, Format Version 12.00\nGlobal\nEndGlobal\n";
        Write("repo/build/Build.cs", Build("").Replace("public Build()", "[Solution] readonly Solution Solution = null!;\n\n    public Build()", StringComparison.Ordinal));
        Write("repo/src/A.sln", Solution);
        Write("repo/src/B.sln", Solution);

        var exit = Verify();

        var verify = VerifyReport.Read(File.ReadAllText(Path.Combine(_root, "tamp-migration.json")))!;
        Assert.True(verify.Status == VerifyStatus.DoesNotStart, Describe(verify));
        Assert.Equal((MigrateExitCodes.DoesNotStart, "--plan"), (exit, verify.Start?.RunWith));
        // Tamp names them in the order the file system has them in.
        var (a, b) = (Path.Combine("src", "A.sln"), Path.Combine("src", "B.sln"));
        Assert.True(new[] { $"{a}; {b}", $"{b}; {a}" }.Any(both => verify.Start!.Message!.Contains($"under the repository root: {both}; Set Path", StringComparison.Ordinal)), Describe(verify));

        // The second start has the same limits as the first.
        var calls = new List<IReadOnlyList<string>>();
        var project = Path.Combine(_root, "build", "_build.csproj");
        var stopped = new BuildStarter((dotnet, arguments, directory, limit) =>
        {
            calls.Add(arguments);
            return arguments.Contains("--plan") ? new DotnetBuildCompiler.Finished(-1, "", "", TimedOut: true) : RunReport.RunToItsEnd(dotnet, arguments, directory, limit);
        }).Start(_root, project, TimeSpan.FromMinutes(10));
        Assert.Equal(StartOutcome.NotVerified, stopped.Outcome);
        Assert.Contains("Run with --plan, which fills in its injected members too, it did not end within the time limit", stopped.Reason, StringComparison.Ordinal);
        Assert.Equal(["run", "--no-build", "--no-launch-profile", "--project", project, "--", "--plan", "--format", "json"], calls[^1]);

        Write("repo/A.sln", Solution);

        exit = Verify();

        verify = VerifyReport.Read(File.ReadAllText(Path.Combine(_root, "tamp-migration.json")))!;
        Assert.True(verify.Status == VerifyStatus.Clean, Describe(verify));
        Assert.Equal((MigrateExitCodes.Success, null), (exit, verify.Start?.NotChecked));
        Assert.False(File.Exists(Path.Combine(_root, "TARGET-RAN.txt")));
    }

    /// <summary>
    /// NUKE's namespaces come from a file above the build that another project uses. The file stays as it is, the migrated
    /// build compiles and starts, and with warnings as errors: nothing is imported that isn't there, or twice.
    /// </summary>
    [Theory]
    [InlineData("Directory.Build.props")]
    [InlineData("Directory.Build.targets")] // read after the project, so only a target can take its items out
    public void A_Build_That_Inherits_Nukes_Usings_Compiles_And_The_Shared_File_Is_Not_Changed(string shared)
    {
        const string Items = "<Project>\n  <ItemGroup>\n    <Using Include='Nuke.Common'/>\n    <Using Include='Nuke.Common.IO' Condition=\"'$(MSBuildProjectName)' == '_build'\"/>\n    <Using Include='Nuke.Common.Utilities'/>\n  </ItemGroup>\n</Project>\n";
        Write($"repo/{shared}", Items);
        Write("repo/build/_build.csproj", Project().Replace("Tamp.Core\" Version=\"1.0.0", "Nuke.Common\" Version=\"9.0.4", StringComparison.Ordinal)
            .Replace("$(BundledNETCoreAppTargetFrameworkVersion)", $"{Environment.Version.Major}.0", StringComparison.Ordinal) // one the migration keeps
            .Replace("<OutputType>", "<TreatWarningsAsErrors>true</TreatWarningsAsErrors>\n    <OutputType>", StringComparison.Ordinal));
        Write("repo/build/Build.cs", "class Build : NukeBuild\n{\n    public static int Main() => Execute<Build>(x => x.A);\n    AbsolutePath Out => RootDirectory / \"out\";\n    Target A => _ => _.Executes(() => { });\n}\n");

        var exit = Program.Run(["nuke", "--root", _root, "--allow-dirty", "--tamp-version", "1.0.0", "--verify"], new DotnetBuildCompiler(Directory.CreateDirectory(Path.Combine(_temp, "scratch")).FullName, RunReport.RunToItsEnd));

        var verify = VerifyReport.Read(File.ReadAllText(Path.Combine(_root, "tamp-migration.json")))!;
        Assert.True(verify.Status == VerifyStatus.Clean, Describe(verify));
        Assert.Equal(MigrateExitCodes.Success, exit);
        Assert.Equal(Items, File.ReadAllText(Path.Combine(_root, shared)));
    }

    /// <summary>
    /// Every kind of NUKE build project in a repository with central package versions (#285), restored for real and with
    /// warnings as errors. The repository gives every project an analyzer and leaves its version to the central file, and
    /// that file is as it was afterwards, what it has of NUKE's included.
    /// </summary>
    [Theory]
    [InlineData("central", "")]
    [InlineData("central, in the build directory", "")]
    [InlineData("overridden", " VersionOverride=\"9.0.4\"")]
    [InlineData("opted out", " Version=\"9.0.4\"")]
    public void A_Build_In_A_Repository_With_Central_Package_Versions_Restores_And_Starts(string versions, string nuke)
    {
        const string Central = "<Project>\n  <PropertyGroup>\n    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>\n  </PropertyGroup>\n  <ItemGroup>\n"
            + "    <PackageVersion Include=\"Nuke.Common\" Version=\"9.0.4\" />\n    <PackageVersion Include=\"Acme.Analyzers\" Version=\"1.0.0\" />\n  </ItemGroup>\n</Project>\n";
        Pack("Acme.Analyzers");
        Write("repo/Directory.Packages.props", Central);
        if (versions == "central, in the build directory") Write("repo/build/Directory.Packages.props", Central);
        if (versions == "opted out") Write("repo/build/Directory.Packages.props", "<Project />\n");
        else Write("repo/Directory.Build.props", "<Project>\n  <ItemGroup>\n    <PackageReference Include=\"Acme.Analyzers\" PrivateAssets=\"all\" />\n  </ItemGroup>\n</Project>\n");
        Write("repo/build/_build.csproj", Project().Replace("Tamp.Core\" Version=\"1.0.0\"", $"Nuke.Common\"{nuke}", StringComparison.Ordinal)
            .Replace("$(BundledNETCoreAppTargetFrameworkVersion)", $"{Environment.Version.Major}.0", StringComparison.Ordinal) // one the migration keeps
            .Replace("<OutputType>", "<TreatWarningsAsErrors>true</TreatWarningsAsErrors>\n    <OutputType>", StringComparison.Ordinal));
        Write("repo/build/Build.cs", "using Nuke.Common;\n\nclass Build : NukeBuild\n{\n    public static int Main() => Execute<Build>(x => x.A);\n    Target A => _ => _.Executes(() => { });\n}\n");

        var exit = Program.Run(["nuke", "--root", _root, "--allow-dirty", "--tamp-version", "1.0.0", "--verify"], new DotnetBuildCompiler(Directory.CreateDirectory(Path.Combine(_temp, "scratch")).FullName, RunReport.RunToItsEnd));

        var verify = VerifyReport.Read(File.ReadAllText(Path.Combine(_root, "tamp-migration.json")))!;
        Assert.True(verify.Status == VerifyStatus.Clean, Describe(verify));
        Assert.Equal(MigrateExitCodes.Success, exit);
        Assert.Equal(Central, File.ReadAllText(Path.Combine(_root, "Directory.Packages.props")));
    }

    /// <summary>#346: a list of one is started as <c>tamp</c> starts it. What fails in it is that, and not that nobody looked.</summary>
    [Theory]
    [InlineData("", StartOutcome.Started)]
    [InlineData("throw new ApplicationException(\"boom\");", StartOutcome.Failed)]
    public void A_Build_With_One_Framework_In_TargetFrameworks_Is_Started(string constructor, string expected)
    {
        Write("repo/build/_build.csproj", Project().Replace("TargetFramework>", "TargetFrameworks>", StringComparison.Ordinal));
        Write("repo/build/Build.cs", Build(constructor));
        var runs = new RunReport();

        var start = new BuildStarter(runs.Run).Start(_root, Path.Combine(_root, "build", "_build.csproj"), TimeSpan.FromMinutes(10));

        // An SDK before 10.0.200 refuses `dotnet run` here, with the same reason as for several.
        if (expected == StartOutcome.Started && start.Outcome == StartOutcome.Failed)
            Assert.True(start.Reason?.Contains("Make it <TargetFramework>", StringComparison.Ordinal) == true, $"{start}\n{runs}");
        else
            Assert.True(start.Outcome == expected, $"{start}\n{runs}");
        if (expected == StartOutcome.Failed) Assert.True(start is { ExceptionType: "System.ApplicationException", Message: "boom" }, $"{start}\n{runs}");
        Assert.False(File.Exists(Path.Combine(_root, "TARGET-RAN.txt")));
    }

    /// <summary>
    /// #346: with several, the build starts when it is told which, and <c>tamp</c> tells it none. That is said, with the switch.
    /// The second is never built: only one runtime and one targeting pack are here.
    /// </summary>
    [Fact]
    public void A_Build_With_Several_Frameworks_Does_Not_Start_And_The_Switch_Is_Named()
    {
        var current = $"net{Environment.Version.Major}.0";
        Write("repo/build/_build.csproj", Project().Replace("<TargetFramework>net$(BundledNETCoreAppTargetFrameworkVersion)</TargetFramework>", $"<TargetFrameworks>{current};netstandard2.0</TargetFrameworks>", StringComparison.Ordinal));
        Write("repo/build/Build.cs", Build(""));
        var project = Path.Combine(_root, "build", "_build.csproj");
        var runs = new RunReport();
        var calls = new List<IReadOnlyList<string>>();

        // The restore of the second framework is not what is asked here: the first build is answered as the SDK answers it.
        var start = new BuildStarter((dotnet, arguments, directory, limit) =>
        {
            calls.Add(arguments);
            if (arguments[0] == "build" && !arguments.Contains("-f")) return new DotnetBuildCompiler.Finished(1, "", $"{project} : error MSB4057: The target \"ComputeRunArguments\" does not exist in the project.\n", TimedOut: false);
            return runs.Run(dotnet, arguments[0] == "build" ? [.. arguments, $"-p:TargetFrameworks={current}"] : arguments, directory, limit);
        }).Start(_root, project, TimeSpan.FromMinutes(10));

        Assert.True(start.Outcome == StartOutcome.Failed, $"{start}\n{runs}");
        Assert.True(start.Reason?.Contains($"`dotnet run --framework {current}`", StringComparison.Ordinal) == true, $"{start}\n{runs}");
        Assert.Equal(["build", "msbuild", "build", "run"], calls.Select(c => c[0]));
        Assert.Equal(["--framework", current, "--", "--list"], calls[^1].TakeLast(4));
        Assert.Equal(MigrateExitCodes.DoesNotStart, VerifyReport.Compiled("build/_build.csproj", []).With(start).ExitCode);
    }

    /// <summary>
    /// The limit of the start alone is short here, however long the compile takes. The build would run for ever. On a machine
    /// so slow that the build had not got to its constructor by then (#341), it is started again with a longer limit.
    /// </summary>
    [Fact]
    public void A_Build_That_Hangs_Is_Stopped_And_Is_Not_Verified()
    {
        Write("repo/build/Build.cs", Build("File.WriteAllText(RootDirectory / \"pid.txt\", Environment.ProcessId.ToString()); System.Threading.Thread.Sleep(-1);"));
        var pid = Path.Combine(_root, "pid.txt");
        bool Started() => File.Exists(pid) && new FileInfo(pid).Length > 0;
        var runs = new RunReport();
        var calls = new List<IReadOnlyList<string>>();
        var starter = new BuildStarter((dotnet, arguments, directory, limit) =>
        {
            calls.Add(arguments);
            if (arguments[0] != "run") return RunReport.RunToItsEnd(dotnet, arguments, directory, limit);
            var run = runs.Run(dotnet, arguments, directory, TimeSpan.FromSeconds(15));
            if (run.TimedOut && !Started()) run = runs.Run(dotnet, arguments, directory, HangWatch.Guard);
            return run;
        });

        var start = starter.Start(_root, Path.Combine(_root, "build", "_build.csproj"), TimeSpan.FromMinutes(10));

        Assert.Contains("did not end within the time limit and was stopped", start.Reason, StringComparison.Ordinal);
        var report = VerifyReport.Compiled("build/_build.csproj", []).With(start);
        Assert.Equal((VerifyStatus.StartNotVerified, MigrateExitCodes.NotVerified), (report.Status, report.ExitCode));
        // --list, and nothing else.
        Assert.Equal(["run", "--no-build", "--no-launch-profile", "--project", Path.Combine(_root, "build", "_build.csproj"), "--", "--list"], calls[^1]);
        Assert.Equal(["build", "run"], calls.Select(c => c[0]));
        Assert.True(Started(), $"The build never got to its constructor: {runs}");
        // On Linux a process that was killed is listed until its parent has collected it, which takes a moment on a busy
        // machine. One that was not killed sleeps for ever, and is still there at the end.
        var id = int.Parse(File.ReadAllText(pid), CultureInfo.InvariantCulture);
        Assert.True(SpinWait.SpinUntil(() => !IsRunning(id), HangWatch.Guard), "the build is still running");
    }

    /// <summary>#321: a build that is fine, of which one of the two outputs was not read to the end: there is no verdict, whatever the part that was read says.</summary>
    [Theory]
    [InlineData("build", "so the build was not started")]
    [InlineData("run", "Run with --list, the build ended with exit code 0, but")]
    public void A_Start_Whose_Output_Was_Cut_Off_Is_Not_Verified(string cutOff, string reason)
    {
        Write("repo/build/Build.cs", Build(""));
        var runs = new RunReport();
        var calls = new List<string>();
        var starter = new BuildStarter((dotnet, arguments, directory, limit) =>
        {
            calls.Add(arguments[0]);
            var run = runs.Run(dotnet, arguments, directory, limit);
            return run with { OutputIncomplete = run.OutputIncomplete || arguments[0] == cutOff };
        });

        var start = starter.Start(_root, Path.Combine(_root, "build", "_build.csproj"), TimeSpan.FromMinutes(10));

        Assert.True(start.Outcome == StartOutcome.NotVerified, $"{start}\n{runs}");
        Assert.True(start.Reason!.Contains(reason, StringComparison.Ordinal) && start.Reason.Contains("its output could not be read to the end", StringComparison.Ordinal), $"{start}\n{runs}");
        Assert.Equal(cutOff == "build" ? ["build"] : ["build", "run"], calls);
        var report = VerifyReport.Compiled("build/_build.csproj", []).With(start);
        Assert.Equal((VerifyStatus.StartNotVerified, MigrateExitCodes.NotVerified), (report.Status, report.ExitCode));
    }

    /// <summary>Either would run its default target, whatever it is given.</summary>
    [Theory]
    [InlineData("half migrated", "does not call TampBuild.Execute<T>")]
    [InlineData("NUKE's", "resolves to the package Nuke.Common, so it is a NUKE build")]
    [InlineData("arguments dropped", "does not use its arguments")]
    public void A_Build_That_Would_Not_Just_List_Its_Targets_Is_Not_Started(string build, string reason)
    {
        var source = Build("").Replace("Execute<Build>(args)",
            build == "arguments dropped" ? "Execute<Build>([\"Default\"])" : "Go()", StringComparison.Ordinal)
            .Replace("public Build()", "static int Go() { File.WriteAllText(RootDirectory / \"TARGET-RAN.txt\", \"\"); return 0; }\n    public Build()", StringComparison.Ordinal);
        Write("repo/build/Build.cs", source);
        if (build == "NUKE's")
        {
            Write("repo/Nuke.Common/Nuke.Common.csproj", Project().Replace("<PackageReference Include=\"Tamp.Core\" Version=\"1.0.0\" />", "", StringComparison.Ordinal).Replace("Exe", "Library", StringComparison.Ordinal));
            Write("repo/build/_build.csproj", Project().Replace("</ItemGroup>", "<ProjectReference Include=\"../Nuke.Common/Nuke.Common.csproj\" /></ItemGroup>", StringComparison.Ordinal));
        }

        var start = new BuildStarter(RunReport.RunToItsEnd).Start(_root, Path.Combine(_root, "build", "_build.csproj"), TimeSpan.FromMinutes(10));

        Assert.Equal(StartOutcome.NotVerified, start.Outcome);
        Assert.Contains(reason, start.Reason, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_root, "TARGET-RAN.txt")));
        Assert.Equal(MigrateExitCodes.NotVerified, VerifyReport.Compiled("build/_build.csproj", []).With(start).ExitCode);
    }

    private int Verify() => Program.Run(["nuke", "--root", _root, "--dry-run", "--verify"], new DotnetBuildCompiler(Directory.CreateDirectory(Path.Combine(_temp, "scratch")).FullName, RunReport.RunToItsEnd));

    private static string Describe(VerifyReport verify) =>
        string.Join("\n", verify.BuildErrors.Concat(verify.Diagnostics.Select(d => $"{d.Id}: {d.Message}")).Append($"{verify.Status}: {verify.Start?.Why}"));

    private static bool IsRunning(int id)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            return !process.HasExited;
        }
        catch (ArgumentException) { return false; }
    }

    private void Write(string path, string text)
    {
        var full = Path.Combine([_temp, .. path.Split('/')]);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    private static string Project() => """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net$(BundledNETCoreAppTargetFrameworkVersion)</TargetFramework>
            <OutputType>Exe</OutputType>
            <NuGetAudit>false</NuGetAudit>
            <RestorePackagesPath>$(MSBuildThisFileDirectory)../../packages</RestorePackagesPath>
          </PropertyGroup>
          <ItemGroup><PackageReference Include="Tamp.Core" Version="1.0.0" /></ItemGroup>
        </Project>

        """;

    // Of Tamp.Core, the one these tests run on, with what it needs beside it: a package here depends on nothing.
    private void Pack(string id, params string[] assemblies)
    {
        Directory.CreateDirectory(Path.Combine(_temp, "feed"));
        using var package = ZipFile.Open(Path.Combine(_temp, "feed", $"{id}.1.0.0.nupkg"), ZipArchiveMode.Create);
        using (var nuspec = new StreamWriter(package.CreateEntry($"{id}.nuspec").Open()))
            nuspec.Write($"<package><metadata><id>{id}</id><version>1.0.0</version><authors>test</authors><description>test</description></metadata></package>");
        foreach (var dll in assemblies)
            package.CreateEntryFromFile(dll, $"lib/net{Environment.Version.Major}.0/{Path.GetFileName(dll)}");
    }
}
