using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Tamp.Migrate.Report;
using Tamp.Migrate.Verify;
using Tamp.NetCli.V10;
using Xunit;

namespace Tamp.Migrate.Tests;

/// <summary>
/// <c>tamp-migrate nuke --verify</c> end to end on three small NUKE builds (tamp-build/tamp#198): one that
/// compiles clean once migrated, one whose every error has a marker behind it, one with an error nothing
/// flagged. The whole command runs (arguments, rewrite on disk, report files, exit code) except the
/// <c>dotnet build</c> process: <see cref="InProcessCompiler"/> stands in for it behind the same seam and
/// compiles what the command left on disk against the in-tree Tamp assemblies. So no package restore, no
/// network, no SDK process. The stand-in can also do what the real compile does when things are not that
/// tidy: stop at a syntax error with a partial list, and name files by another path than the one it was
/// given. The real compiler path is covered by its parts in <see cref="VerifyCompilerTests"/> and run once, for
/// real, in <see cref="VerifyBuildTests"/>.
/// </summary>
public sealed class VerifyCommandTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("tamp-migrate-tests-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the OS temp directory */ }
    }

    // ------------------------------------------------------------------ the three builds

    private const string Head = """
        using System;
        using System.Linq;
        using Nuke.Common;
        using Nuke.Common.IO;
        using static Nuke.Common.Tools.DotNet.DotNetTasks;

        class Build : NukeBuild
        {
            public static int Main() => Execute<Build>(x => x.Compile);

            [Parameter] readonly Configuration Configuration = IsLocalBuild ? Configuration.Debug : Configuration.Release;

            AbsolutePath ArtifactsDirectory => RootDirectory / "artifacts";

            Target Compile => _ => _
                .Executes(() =>
                {
                    DotNetBuild(s => s.SetProjectFile("Example.sln").SetConfiguration(Configuration));
                });

        """;

    /// <summary>Everything in it has a mapping whose result compiles. Markers are left (they always are); errors aren't.</summary>
    private const string CleanBuild = Head + "}\n";

    /// <summary>
    /// The shapes the NSwag dogfood found (docs/nuke-migration/dogfood-nswag.md): an error under its marker, and
    /// errors away from any marker that depend on something flagged where it is declared.
    /// </summary>
    private const string FlaggedBuild = """
        using Nuke.Common.Tools.GitHub;
        using Serilog;

        """ + Head + """
            [GitRepository] readonly GitRepository GitRepository;
            [Secret] [Parameter] readonly string NuGetApiKey;

            Target Publish => _ => _
                .DependsOn(Compile)
                .Executes(() =>
                {
                    Log.Information("Publishing");
                    var owner = GitRepository.GetGitHubOwner();
                    var output = ArtifactsDirectory / Configuration;
                    string key = NuGetApiKey;
                    Console.WriteLine(output + key + owner);
                });
        }

        """;

    /// <summary>
    /// The flagged build plus a call into a helper that isn't in the build directory (shared build code, say).
    /// The migrator never saw it and left no marker; the compiler can't find it. That is an unflagged error.
    /// </summary>
    private const string UnflaggedBuild = """
        using Nuke.Common.Tools.GitHub;
        using Serilog;

        """ + Head + """
            Target Notify => _ => _
                .Executes(() =>
                {
                    SharedBuildHelpers.Announce("done");
                });
        }

        """;

    /// <summary>
    /// Two targets with the same broken call. One of them also has <c>.OnlyWhenStatic(..)</c>, which the
    /// rewriter renames and marks above the target. That marker is about the <c>OnlyWhen</c> call: it must not
    /// take the error in the body of <c>Executes</c> with it, or the same line is flagged in one target and
    /// unflagged in the other.
    /// </summary>
    private const string TwoTargetsBuild = Head + """
            Target Notify => _ => _
                .OnlyWhenStatic(() => true)
                .Executes(() =>
                {
                    SharedBuildHelpers.Announce("done");
                });

            Target Tell => _ => _
                .Executes(() =>
                {
                    SharedBuildHelpers.Announce("done");
                });
        }

        """;

    [Fact]
    public void A_Marker_For_One_Call_In_A_Target_Does_Not_Flag_The_Targets_Body()
    {
        Write(TwoTargetsBuild);

        var (exit, verify, _) = Verify("--allow-dirty");

        var source = File.ReadAllText(Path.Combine(_root, "build", "Build.cs"));
        Assert.Contains("// TAMP-MIGRATE(target_dsl.only-when)", source, StringComparison.Ordinal); // the rewriter did mark the target
        Assert.Equal(MigrateExitCodes.UnflaggedErrors, exit);
        Assert.Equal((2, 0, 0, 2), (verify.Errors, verify.UnderMarker, verify.AtDeclaration, verify.Unflagged));
        Assert.All(verify.Diagnostics, d => Assert.Contains("'SharedBuildHelpers'", d.Message, StringComparison.Ordinal));
    }

    [Fact]
    public void A_Build_That_Compiles_Clean_Exits_Zero()
    {
        Write(CleanBuild);

        var (exit, verify, markdown) = Verify("--allow-dirty");

        Assert.Equal(MigrateExitCodes.Success, exit);
        Assert.Equal(VerifyStatus.Clean, verify.Status);
        Assert.Equal("build/_build.csproj", verify.Project);
        Assert.True(verify.Complete);
        Assert.Equal(0, verify.Errors);
        Assert.Empty(verify.Diagnostics);
        Assert.Contains("`build/_build.csproj` compiles: no compiler errors. It also starts", markdown, StringComparison.Ordinal);
        // Clean is about the compiler, not about markers: the report still lists what is left to review.
        Assert.Contains("## Markers to resolve", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void A_Build_With_Only_Flagged_Errors_Exits_Zero_And_Says_Which_Marker_Accounts_For_Each()
    {
        Write(FlaggedBuild);

        var (exit, verify, markdown) = Verify("--allow-dirty");

        Assert.Equal(MigrateExitCodes.Success, exit);
        Assert.Equal(VerifyStatus.Flagged, verify.Status);
        Assert.Equal((6, 2, 4, 0), (verify.Errors, verify.UnderMarker, verify.AtDeclaration, verify.Unflagged));
        Assert.Equal(new VerifyFileSummary("build/Build.cs", 6, 2, 4, 0), Assert.Single(verify.Files));

        // Under a marker: the using with no mapping, and the Serilog call.
        Assert.Equal((FlaggedVia.Marker, "boilerplate.usings"), By(verify, "CS0246", "'Nuke'"));
        Assert.Equal((FlaggedVia.Marker, "logging.serilog"), By(verify, "CS0103", "'Log'"));
        // At a declaration: nothing is wrong on the line itself; what it uses was flagged where it is declared.
        Assert.Equal((FlaggedVia.Declaration, "injection.git-repository"), By(verify, "CS1061", "'GetGitHubOwner'"));
        Assert.Equal((FlaggedVia.Declaration, "boilerplate.configuration-class"), By(verify, "CS0019", "'/'"));
        Assert.Equal((FlaggedVia.Declaration, "injection.secret"), By(verify, "CS0029", "'Tamp.Secret'"));
        // At the build project: Serilog came in through NUKE, and the project's own marker says so.
        Assert.Equal((FlaggedVia.BuildProject, "boilerplate.build-project"), By(verify, "CS0246", "'Serilog'"));
        Assert.Equal("build/_build.csproj", verify.Diagnostics.Single(d => d.Message.Contains("'Serilog'", StringComparison.Ordinal)).FlaggedBy!.File);

        Assert.Contains("has **6 compiler error(s)**; **0 unflagged**", markdown, StringComparison.Ordinal);
        Assert.Contains("### Flagged at a declaration (4)", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("### Unflagged errors", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void A_Build_With_An_Unflagged_Error_Exits_Four_And_Names_It()
    {
        Write(UnflaggedBuild);

        var (exit, verify, markdown) = Verify("--allow-dirty");

        Assert.Equal(MigrateExitCodes.UnflaggedErrors, exit);
        Assert.Equal(4, exit);
        Assert.Equal(VerifyStatus.Unflagged, verify.Status);
        Assert.Equal(1, verify.Unflagged);
        var unflagged = Assert.Single(verify.Diagnostics, d => d.FlaggedBy is null);
        Assert.Equal("CS0103", unflagged.Id);
        Assert.Contains("'SharedBuildHelpers'", unflagged.Message, StringComparison.Ordinal);
        Assert.Equal("build/Build.cs", unflagged.File);
        // Located as the file is now: the line the rewritten Build.cs has the call on.
        Assert.Contains("SharedBuildHelpers.Announce", File.ReadAllLines(Path.Combine(_root, "build", "Build.cs"))[unflagged.Line - 1], StringComparison.Ordinal);
        // The flagged ones don't make it a failure, and don't hide it either.
        Assert.Equal(verify.Errors - 1, verify.UnderMarker + verify.AtDeclaration);
        Assert.Contains("### Unflagged errors (1)", markdown, StringComparison.Ordinal);
        Assert.Contains($"| `build/Build.cs:{unflagged.Line}` | CS0103 |", markdown, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ an error in a marked statement that isn't the marker's (#364)

    /// <summary>
    /// The three rows of the issue passed: the marker of the statement claimed every error in it. The three controls, the same
    /// error with no such marker, never did.
    /// </summary>
    [Theory]
    [InlineData("Target B => _ => _.Requires(() => NoSuch.Thing).Executes(() => { });", "CS0103", "target_dsl.requires")]
    [InlineData("void B() { Log.Information(\"x {A}\", NoSuch.Thing); }", "CS0103", "logging.serilog")]
    [InlineData("void B() { Log.Information(\"x {A}\", Take(\"s\")); }", "CS1503", "logging.serilog")]
    [InlineData("void B() { Console.WriteLine(NoSuch.Thing); }", "CS0103", null)]
    [InlineData("void B() { Assert.True(NoSuch.Thing, \"x\"); }", "CS0103", null)]
    [InlineData("Target B => _ => _.Requires(() => IsLocalBuild).Executes(() => { Console.WriteLine(NoSuch.Thing); });", "CS0103", null)]
    public void An_Error_No_Marker_Speaks_Of_Exits_Four_Whatever_Statement_It_Is_In(string member, string id, string? marker)
    {
        Write("using Serilog;\n" + Head + $"    {member}\n    static string Take(int value) => value.ToString();\n}}\n");

        var (exit, verify, _) = Verify("--allow-dirty");

        Assert.Equal(MigrateExitCodes.UnflaggedErrors, exit);
        Assert.Equal(id, Assert.Single(verify.Diagnostics, d => d.FlaggedBy is null).Id);
        if (marker is not null) Assert.Contains($"TAMP-MIGRATE({marker})", File.ReadAllText(Path.Combine(_root, "build", "Build.cs")), StringComparison.Ordinal);
    }

    /// <summary>The same statements without it: every error is the marker's, and the migration passes.</summary>
    [Theory]
    [InlineData("AbsolutePath Feed => null; Target B => _ => _.Requires(() => Feed).Executes(() => { });", "CS0029", "target_dsl.requires")]
    [InlineData("void B() { Log.Information(\"x {A}\", Take(5)); }", "CS0103", "logging.serilog")]
    public void An_Error_The_Marker_Speaks_Of_Is_Still_Its(string member, string id, string marker)
    {
        Write("using Serilog;\n" + Head + $"    {member}\n    static string Take(int value) => value.ToString();\n}}\n");

        var (exit, verify, _) = Verify("--allow-dirty");

        Assert.Equal(MigrateExitCodes.Success, exit);
        Assert.Contains(verify.Diagnostics, d => d.Id == id && d.FlaggedBy?.RuleId == marker);
    }

    /// <summary>A settings object in a field, and each form of a settings lambda: the field's setter that takes another type now is what its marker is about.</summary>
    [Theory]
    [InlineData("\"Release\"", "CS1503", "tool.dotnet")]
    [InlineData("NoSuch.Thing", "CS0103", null)]
    public void A_Setter_That_Differs_On_A_Settings_Field_Is_Its_Markers(string value, string id, string? marker)
    {
        Write("using Nuke.Common.Tools.DotNet;\nusing static Nuke.Common.Tools.DotNet.DotNetTasks;\n" + Head + $$"""
                static DotNetBuildSettings Common = new DotNetBuildSettings().SetConfiguration({{value}});
                Target B => _ => _.Executes(() =>
                {
                    DotNetBuild(s => Common);
                    DotNetBuild(_ => Common.SetNoRestore(true));
                    DotNetBuild((s) => s);
                    DotNetBuild(s => (s));
                    DotNetBuild(s => { return s; });
                    DotNetBuild(delegate (DotNetBuildSettings s) { return s; });
                    DotNetBuild(s => s!);
                });
            }

            """);

        var (exit, verify, _) = Verify("--allow-dirty");

        Assert.Equal(marker is null ? MigrateExitCodes.UnflaggedErrors : MigrateExitCodes.Success, exit);
        Assert.Equal(marker, Assert.Single(verify.Diagnostics, d => d.Id == id && d.Line < 40 && (d.Message.Contains("Configuration", StringComparison.Ordinal) || d.Message.Contains("NoSuch", StringComparison.Ordinal))).FlaggedBy?.RuleId);
    }

    // ------------------------------------------------------------------ compiles, and then (tamp-build/tamp#281)

    /// <summary>What <c>.DependsOn(IsLocalBuild ? Compile : Test)</c> is left as: marked, compiling, and refused by Tamp on every run.</summary>
    private const string CannotStartBuild = Head + """
            Target Test => _ => _.Executes(() => Console.WriteLine("test"));

            Target Pack => _ => _
                .DependsOn(IsLocalBuild ? Compile : Test)
                .Executes(() => Console.WriteLine("pack"));
        }

        """;

    [Fact]
    public void A_Build_That_Compiles_But_Does_Not_Start_Exits_Seven_With_The_Exception()
    {
        Write(CannotStartBuild);
        var compiler = new InProcessCompiler();

        var (exit, verify, markdown) = Verify("--allow-dirty", compiler);

        Assert.Equal((MigrateExitCodes.DoesNotStart, 7), (exit, exit));
        Assert.Equal((VerifyStatus.DoesNotStart, 0, true), (verify.Status, verify.Errors, verify.Complete));
        Assert.Equal((StartOutcome.Failed, "System.ArgumentException"), (verify.Start?.Outcome, verify.Start?.ExceptionType));
        Assert.Contains("Target 'Pack': DependsOn() expects a simple target reference like 'Restore', got 'IsLocalBuild ? Compile : Test'", verify.Start?.Message, StringComparison.Ordinal);
        Assert.Contains("**it does not start**", markdown, StringComparison.Ordinal);
        Assert.Contains("- System.ArgumentException: Target 'Pack'", markdown, StringComparison.Ordinal);
        Assert.Equal(1, compiler.Starts);

        // A second run of the migration on the same tree: the same answer, and nothing rewritten.
        var migrated = Snapshot();
        Assert.Equal(7, Verify("--allow-dirty").Exit);
        Assert.Equal(migrated, Snapshot());
    }

    /// <summary>#381: Tamp's own message for a file that isn't there, from the build as it is run. <c>--list</c> says nothing of it.</summary>
    [Fact]
    public void A_Build_Whose_Solution_Can_Not_Be_Loaded_Exits_Seven_Though_It_Lists_Its_Targets()
    {
        Write(CleanBuild.Replace("AbsolutePath ArtifactsDirectory", "[Nuke.Common.ProjectModel.Solution(\"no/such-381.sln\")] readonly Nuke.Common.ProjectModel.Solution Solution;\n\n    AbsolutePath ArtifactsDirectory", StringComparison.Ordinal));

        var (exit, verify, markdown) = Verify("--allow-dirty");

        Assert.Equal((7, VerifyStatus.DoesNotStart, "--plan"), (exit, verify.Status, verify.Start?.RunWith));
        Assert.StartsWith("Failed to inject value into 'Solution' via [SolutionAttribute]: [Solution(\"no/such-381.sln\")]", verify.Start?.Message, StringComparison.Ordinal);
        Assert.Contains("**it does not start**: it lists its targets with `--list`", markdown, StringComparison.Ordinal);
    }

    /// <summary>
    /// #381: the build stops at a tool that isn't here, before it gets to its solution. Where the tool is, it would stop at that:
    /// two below the root, and none in it.
    /// </summary>
    [Theory]
    [InlineData("[Solution] readonly Solution Solution;", 7)]
    [InlineData("[Solution(\"src/A.sln\")] readonly Solution Solution;", 0)]
    [InlineData("[Solution(Path = \"src/C.sln\")] readonly Solution Solution;", 7)]
    [InlineData("[Solution(Name)] readonly Solution Solution; const string Name = \"src/C.sln\";", 0)] // not computed
    [InlineData("[Solution] static readonly Solution Solution;", 0)] // Tamp doesn't fill it in
    [InlineData("} class Other { [Solution] readonly Solution Solution;", 0)] // nor in a class that isn't run
    [InlineData("} class SolutionAttribute : System.Attribute { } class Other {", 0)]
    public void A_Tool_That_Is_Not_Here_Does_Not_Hide_The_Solution(string member, int expected)
    {
        Directory.CreateDirectory(Path.Combine(_root, ".git"));
        Directory.CreateDirectory(Path.Combine(_root, "src"));
        File.WriteAllText(Path.Combine(_root, "src", "A.sln"), "");
        File.WriteAllText(Path.Combine(_root, "src", "B.sln"), "");
        Directory.CreateDirectory(Path.Combine(_root, "build"));
        File.WriteAllText(Path.Combine(_root, "build", "_build.csproj"), "<Project />\n");
        File.WriteAllText(Path.Combine(_root, "build", "Build.cs"), $"using Tamp; class Build : TampBuild {{ static int Main(string[] a) => Execute<Build>(a); {member} }}\n");
        var stopped = BuildStarter.ReadPlan(1, "tamp: Failed to inject value into 'Docker' via [FromPathAttribute]: x\n", _root, new Dictionary<string, string>());

        var exit = Program.Run(["nuke", "--root", _root, "--dry-run", "--verify"], new CannedCompiler(new CompileResult { Succeeded = true }, stopped));

        var verify = VerifyReport.Read(File.ReadAllText(Path.Combine(_root, "tamp-migration.json")))!;
        Assert.Equal(expected, exit);
        if (expected == 7) Assert.StartsWith("`Solution`: [Solution", verify.Start?.Reason, StringComparison.Ordinal);
        else
        {
            Assert.Contains("`Docker` ([FromPath])", verify.Start?.NotChecked, StringComparison.Ordinal);
            Assert.Contains("**Not all was checked:** `Docker`", File.ReadAllText(Path.Combine(_root, "tamp-migration.md")), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A_Build_That_Was_Not_Seen_To_Start_Is_Not_Clean()
    {
        Write(CleanBuild);

        var (exit, verify, markdown) = Verify("--allow-dirty", new CannedCompiler(new CompileResult { Succeeded = true }, BuildStart.NotVerified("It was stopped.")));

        Assert.Equal(MigrateExitCodes.NotVerified, exit);
        Assert.Equal((VerifyStatus.StartNotVerified, "It was stopped."), (verify.Status, verify.Start?.Reason));
        Assert.Contains("**it is not known whether it starts**. This is not a pass.", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void Only_A_Build_Without_Errors_Is_Started()
    {
        var compiler = new InProcessCompiler();
        Write(FlaggedBuild);
        Assert.Null(Verify("--allow-dirty", compiler).Verify.Start);
        Write(UnflaggedBuild);
        Assert.Null(Verify("--allow-dirty", compiler).Verify.Start);
        Assert.Equal((2, 0), (compiler.Calls, compiler.Starts));

        Write(CleanBuild);
        Assert.Equal(StartOutcome.Started, Verify("--allow-dirty", compiler).Verify.Start?.Outcome);
        Assert.Equal(1, compiler.Starts);
    }

    [Fact]
    public void What_Came_Of_The_Start_Round_Trips_Through_The_Report_File()
    {
        foreach (var start in new[]
        {
            new BuildStart { Outcome = StartOutcome.Started },
            new BuildStart { Outcome = StartOutcome.Failed, ExitCode = 1, ExceptionType = "System.Exception", Message = "m" },
            new BuildStart { Outcome = StartOutcome.Failed, ExitCode = 2, Reason = "r" },
            new BuildStart { Outcome = StartOutcome.Failed, RunWith = "--plan", ExitCode = 1, Message = "m" },
            new BuildStart { Outcome = StartOutcome.Started, NotChecked = "n" },
            BuildStart.NotVerified("r"),
        })
        {
            var written = VerifyReport.Compiled("build/_build.csproj", []).With(start);
            var report = new MigrationReport { MappingVersion = "1", Files = [], ChangedFiles = [], Sites = [], Verify = written };

            var read = VerifyReport.Read(report.ToJson())!;

            Assert.Equal((written.Status, start), (read.Status, read.Start));
        }
    }

    // ------------------------------------------------------------------ re-checking (the agent loop)

    [Fact]
    public void Dry_Run_Verify_Rechecks_A_Migrated_Build_Without_Rewriting_It()
    {
        Write(UnflaggedBuild);
        var (_, first, _) = Verify("--allow-dirty");
        var migrated = Snapshot();

        var (exit, again, _) = Verify("--dry-run");

        Assert.Equal(MigrateExitCodes.UnflaggedErrors, exit);
        Assert.Equal(migrated, Snapshot());
        Assert.Equal(first.Diagnostics, again.Diagnostics);

        // The agent fixes the unflagged error and resolves one marker; the next check shows exactly that.
        var path = Path.Combine(_root, "build", "Build.cs");
        File.WriteAllLines(path, File.ReadAllLines(path).Where(l =>
            !l.Contains("SharedBuildHelpers", StringComparison.Ordinal)
            && !l.Contains("using Nuke.Common.Tools.GitHub;", StringComparison.Ordinal)
            && !l.Contains("TAMP-MIGRATE(boilerplate.usings)", StringComparison.Ordinal)));

        var (fixedExit, afterFix, _) = Verify("--dry-run");

        Assert.Equal(MigrateExitCodes.Success, fixedExit);
        Assert.Equal(0, afterFix.Unflagged);
        Assert.Equal(first.Errors - 2, afterFix.Errors);
    }

    [Fact]
    public void Verify_Never_Compiles_A_Build_That_Still_References_Nuke()
    {
        Write(CleanBuild);
        var before = Snapshot();
        var compiler = new InProcessCompiler();

        // --dry-run on a build that was never migrated: there is nothing of Tamp's to compile yet.
        var exit = Program.Run(["nuke", "--root", _root, "--dry-run", "--verify"], compiler);

        Assert.Equal(MigrateExitCodes.NotVerified, exit);
        Assert.Equal(5, exit);
        Assert.Equal(0, compiler.Calls);
        var verify = VerifyReport.Read(File.ReadAllText(Path.Combine(_root, "tamp-migration.json")))!;
        Assert.Equal(VerifyStatus.NotCompiled, verify.Status);
        Assert.Contains("still references Nuke.Common", Assert.Single(verify.BuildErrors), StringComparison.Ordinal);
        Assert.Equal(before, Snapshot());
    }

    [Fact]
    public void Verify_Refuses_A_Build_That_Only_Resolves_To_Nuke()
    {
        Write(CleanBuild);

        var exit = Program.Run(["nuke", "--root", _root, "--verify", "--allow-dirty"],
            new CannedCompiler(new CompileResult { Succeeded = false, NukePackage = "Nuke.Common" }));

        Assert.Equal(MigrateExitCodes.NotVerified, exit);
        var verify = VerifyReport.Read(File.ReadAllText(Path.Combine(_root, "tamp-migration.json")))!;
        Assert.Equal(VerifyStatus.NotCompiled, verify.Status);
        Assert.Contains("still references Nuke.Common", Assert.Single(verify.BuildErrors), StringComparison.Ordinal);
    }

    /// <summary>What <c>migration_status</c> tells a current result from another build's by.</summary>
    [Fact]
    public void The_Result_Says_Which_Build_It_Is_Of_And_When_It_Was_Taken()
    {
        Write(CleanBuild);
        Program.Run(["nuke", "--root", _root, "--verify", "--allow-dirty"], new CannedCompiler(new CompileResult { Succeeded = true }));
        VerifyReport Read() => VerifyReport.Read(File.ReadAllText(Path.Combine(_root, "tamp-migration.json")))!;

        var verify = Read();
        Assert.StartsWith("sha256:", verify.InputsHash, StringComparison.Ordinal);
        Assert.Equal(BuildInputs.Hash(_root, "build"), verify.InputsHash);
        Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ$", verify.TakenAt);

        // Build output is not an input.
        Directory.CreateDirectory(Path.Combine(_root, "build", "obj"));
        File.WriteAllText(Path.Combine(_root, "build", "obj", "x.cs"), "");
        Assert.Equal(verify.InputsHash, BuildInputs.Hash(_root, "build"));
    }

    // ------------------------------------------------------------------ could not compile

    [Fact]
    public void A_Build_That_Could_Not_Be_Compiled_Exits_Five_And_Is_Not_A_Pass()
    {
        Write(CleanBuild);
        var restoreFailed = new CannedCompiler(new CompileResult
        {
            Succeeded = false,
            Complete = false,
            BuildErrors = ["NU1102: Unable to find package Tamp.Core with version (>= 99.0.0)"],
        });

        var exit = Program.Run(["nuke", "--root", _root, "--verify", "--allow-dirty"], restoreFailed);

        Assert.Equal(MigrateExitCodes.NotVerified, exit);
        var verify = VerifyReport.Read(File.ReadAllText(Path.Combine(_root, "tamp-migration.json")))!;
        Assert.Equal(VerifyStatus.NotCompiled, verify.Status);
        Assert.False(verify.Complete);
        Assert.Equal(["NU1102: Unable to find package Tamp.Core with version (>= 99.0.0)"], verify.BuildErrors);
        var markdown = File.ReadAllText(Path.Combine(_root, "tamp-migration.md"));
        Assert.Contains("**could not be compiled**, so no error was counted. This is not a pass.", markdown, StringComparison.Ordinal);
        Assert.Contains("- NU1102: Unable to find package Tamp.Core", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void A_Failed_Build_With_Nothing_To_Show_For_It_Is_Not_Reported_Clean()
    {
        Write(CleanBuild);

        var exit = Program.Run(["nuke", "--root", _root, "--verify", "--allow-dirty"], new CannedCompiler(new CompileResult { Succeeded = false }));

        Assert.Equal(MigrateExitCodes.NotVerified, exit);
    }

    // ------------------------------------------------------------------ a partial error list

    /// <summary>
    /// The compiler stops at a syntax error and reports nothing of the later stages. Here the syntax error is
    /// in a marked directive, so every error in the list is flagged, and the unmarked broken call further
    /// down has not been reported at all. That is not a pass: exit 5, status <c>incomplete</c>.
    /// </summary>
    [Fact]
    public void A_Partial_Error_List_With_No_Unflagged_Error_Is_Not_A_Pass()
    {
        Write("using Nuke.Common..Utilities;\n" + Head + """
                Target Publish => _ => _
                    .Executes(() =>
                    {
                        NoSuchHelper.Announce();
                    });
            }

            """);

        var (exit, verify, markdown) = Verify("--allow-dirty", new InProcessCompiler { Staged = true });

        Assert.Equal(MigrateExitCodes.NotVerified, exit);
        Assert.Equal(5, exit);
        Assert.Equal(VerifyStatus.Incomplete, verify.Status);
        Assert.False(verify.Complete);
        Assert.True(verify.Errors > 0);
        Assert.Equal(0, verify.Unflagged);
        Assert.DoesNotContain(verify.Diagnostics, d => d.Message.Contains("NoSuchHelper", StringComparison.Ordinal)); // never reported
        Assert.Contains("**Not verified.**", markdown, StringComparison.Ordinal);
        Assert.Contains("This is not a pass", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void A_Partial_Error_List_With_An_Unflagged_Error_Still_Exits_Four()
    {
        Write(Head + """
                Target Publish => _ => _
                    .Executes(() =>
                    {
                        NoSuchHelper.Announce( ;
                    });
            }

            """);

        var (exit, verify, markdown) = Verify("--allow-dirty", new InProcessCompiler { Staged = true });

        Assert.Equal(MigrateExitCodes.UnflaggedErrors, exit);
        Assert.Equal(VerifyStatus.Unflagged, verify.Status);
        Assert.False(verify.Complete);
        Assert.Contains("**This list is not complete.**", markdown, StringComparison.Ordinal);
    }

    /// <summary>The same build with the whole list: the difference the staging makes, and why 5 is not 0.</summary>
    [Fact]
    public void The_Whole_List_Of_That_Build_Has_The_Unflagged_Error()
    {
        Write(Head + """
                Target Publish => _ => _
                    .Executes(() =>
                    {
                        Log.Information("published");
                        NoSuchHelper.Announce();
                    });
            }

            """);

        var (exit, verify, _) = Verify("--allow-dirty", new InProcessCompiler { Staged = true });

        Assert.Equal(MigrateExitCodes.UnflaggedErrors, exit);
        Assert.Contains(verify.Diagnostics, d => d.FlaggedBy is null && d.Message.Contains("NoSuchHelper", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(VerifyStatus.Clean, 0)]
    [InlineData(VerifyStatus.Flagged, 0)]
    [InlineData(VerifyStatus.Unflagged, 4)]
    [InlineData(VerifyStatus.Incomplete, 5)]
    [InlineData(VerifyStatus.NotCompiled, 5)]
    [InlineData(VerifyStatus.StartNotVerified, 5)]
    [InlineData(VerifyStatus.DoesNotStart, 7)]
    [InlineData("a-status-of-a-later-version", 5)]
    [InlineData("", 5)]
    public void Only_The_Two_Passing_Statuses_Exit_Zero(string status, int exit)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new { verify = new { project = "build/_build.csproj", status, complete = true } });
        var read = VerifyReport.Read(json)!;

        Assert.Equal(status, read.Status);
        Assert.Equal(exit, read.ExitCode);
    }

    // ------------------------------------------------------------------ where the repository is

    // Windows gives a link's target back in the case it has on disk, which need not be the case it was named in.
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// The compiler names files by their physical path. A <c>--root</c> that goes through a symbolic link used
    /// to leave every error unflagged: none of them was found in the build's files. (On macOS every temp
    /// directory is behind one: /var is /private/var.)
    /// </summary>
    [Fact]
    public void A_Root_Behind_A_Symbolic_Link_Attributes_The_Same()
    {
        Write(FlaggedBuild);
        var link = _root + "-link";
        try
        {
            try { Directory.CreateSymbolicLink(link, _root); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; } // this OS account may not create links: nothing to test

            var physical = new InProcessCompiler { Root = PhysicalPath.Of(_root) };
            var exit = Program.Run(["nuke", "--root", link, "--verify", "--allow-dirty"], physical);

            Assert.Equal(MigrateExitCodes.Success, exit);
            // The build is compiled where it really is, so what the compiler reports and what was read agree.
            Assert.StartsWith(PhysicalPath.Of(_root), physical.ProjectPath, PathComparison);
            var verify = VerifyReport.Read(File.ReadAllText(Path.Combine(_root, "tamp-migration.json")))!;
            Assert.Equal((6, 2, 4, 0), (verify.Errors, verify.UnderMarker, verify.AtDeclaration, verify.Unflagged));
            Assert.All(verify.Diagnostics, d => Assert.Equal("build/Build.cs", d.File));
        }
        finally
        {
            if (Directory.Exists(link)) Directory.Delete(link);
        }
    }

    [Fact]
    public void A_Path_Through_A_Symbolic_Link_Resolves_To_Where_It_Leads()
    {
        var real = PhysicalPath.Of(Directory.CreateDirectory(Path.Combine(_root, "real", "repo")).FullName);
        var link = Path.Combine(_root, "link");
        try { Directory.CreateSymbolicLink(link, Path.Combine(_root, "real")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }

        // `real` is itself resolved: the temp directory can be behind a link of its own (macOS: /var is /private/var).
        // Windows gives a link's target back in the case it has on disk, hence the comparison.
        var ignoreCase = OperatingSystem.IsWindows();
        Assert.Equal(real, PhysicalPath.Of(Path.Combine(link, "repo")), ignoreCase);
        // What is past the last link need not exist: a file the compiler names and this run never read.
        Assert.Equal(Path.Combine(real, "not-there.cs"), PhysicalPath.Of(Path.Combine(link, "repo", "not-there.cs")), ignoreCase);
        // Nothing left to resolve: unchanged.
        Assert.Equal(real, PhysicalPath.Of(real));
    }

    /// <summary>The compiler spells a path the way the build did; on Windows that can differ in case from the directory listing.</summary>
    [Fact]
    public void A_Path_That_Differs_Only_In_Case_Is_Still_The_Builds_File()
    {
        Write(FlaggedBuild);

        var (exit, verify, _) = Verify("--allow-dirty", new InProcessCompiler { Rename = path => path.Replace("Build.cs", "build.cs", StringComparison.Ordinal) });

        Assert.Equal(MigrateExitCodes.Success, exit);
        Assert.Equal((6, 0), (verify.Errors, verify.Unflagged));
    }

    /// <summary>A constraint the rewrite had to leave (a directive around it) is an error its type's marker accounts for.</summary>
    [Fact]
    public void A_Constraint_Left_In_Place_On_A_Type_Is_Under_The_Types_Marker()
    {
        Write(CleanBuild + "\nclass Holder<T>\n#if !LEGACY\n    where T : INukeBuild\n#endif\n{\n}\n");

        var (exit, verify, _) = Verify("--allow-dirty");

        Assert.Equal(MigrateExitCodes.Success, exit);
        Assert.Equal((1, 0), (verify.Errors, verify.Unflagged));
        Assert.Equal((FlaggedVia.Marker, "components.nuke-build-constraint"), By(verify, "CS0246", "'INukeBuild'"));
    }

    /// <summary>An error in a file that isn't one of the build's is never flagged, wherever the file is.</summary>
    [Fact]
    public void An_Error_Outside_The_Repository_Is_Unflagged()
    {
        Write(CleanBuild);
        var elsewhere = Path.Combine(Path.GetTempPath(), "shared-" + Guid.NewGuid().ToString("N"), "Helpers.cs");
        var compiler = new CannedCompiler(new CompileResult
        {
            Succeeded = false,
            Errors = [new CompilerError(elsewhere, 3, 1, 3, 9, "CS0103", "The name 'Missing' does not exist"), new CompilerError("(generated)/G/Regex.g.cs", 1, 1, 1, 2, "CS0103", "x")],
        });

        var exit = Program.Run(["nuke", "--root", _root, "--verify", "--allow-dirty"], compiler);

        Assert.Equal(MigrateExitCodes.UnflaggedErrors, exit);
        var verify = VerifyReport.Read(File.ReadAllText(Path.Combine(_root, "tamp-migration.json")))!;
        Assert.Equal(2, verify.Unflagged);
        // Only that, and which error: the message and the path are not the repository's own source.
        Assert.Contains(verify.Diagnostics, d => d is { File: "(outside the repository)", Line: 3, Id: "CS0103" } && d.Message == SafeOutput.Withheld);
        Assert.DoesNotContain("shared-", File.ReadAllText(Path.Combine(_root, "tamp-migration.json")), StringComparison.Ordinal);
        Assert.Contains(verify.Diagnostics, d => d is { File: "(generated)/…", Line: 1 } && d.Message == SafeOutput.Withheld);
    }

    /// <summary>A message about a file the build made, or about no file, can quote anything the build was given.</summary>
    [Fact]
    public void A_Message_Is_Returned_Only_For_A_Source_File_Of_The_Repository()
    {
        Write(CleanBuild);
        string File_(params string[] parts)
        {
            var path = Path.Combine([_root, .. parts]);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "");
            return path;
        }
        var written = File_("shared", "WrittenByTheBuild.cs");
        File.SetLastWriteTimeUtc(written, DateTime.UtcNow.AddMinutes(5));
        CompilerError At(string? file, string message, string id = "CS0103") => new(file, 3, 1, 3, 9, id, message);
        var compiler = new CannedCompiler(new CompileResult
        {
            Succeeded = false,
            Errors =
            [
                At(Path.Combine(_root, "build", "Build.cs"), "shown 1"), At(File_("shared", "Helpers.cs"), "shown 2"),
                At(null, "hunter2 a"), At(File_("build", "obj", "hunter2", "Gen.cs"), "hunter2 b"), At(File_("artifacts", "obj", "hunter2.cs"), "hunter2 c"),
                At(written, "hunter2 d"), At(Path.Combine(_root, "hunter2-gone.cs"), "hunter2 e", "CS2001"),
            ],
        });

        Program.Run(["nuke", "--root", _root, "--verify", "--allow-dirty"], compiler);

        var json = File.ReadAllText(Path.Combine(_root, "tamp-migration.json"));
        Assert.Equal(
            [
                " CS0103 withheld", "artifacts/obj/… CS0103 withheld", "build/Build.cs CS0103 shown 1", "build/obj/… CS0103 withheld",
                "(file not found) CS2001 withheld", "shared/Helpers.cs CS0103 shown 2", "shared/WrittenByTheBuild.cs CS0103 withheld",
            ],
            VerifyReport.Read(json)!.Diagnostics.Select(d => $"{d.File} {d.Id} {(d.Message == SafeOutput.Withheld ? "withheld" : d.Message)}").OrderBy(l => l.TrimStart('('), StringComparer.Ordinal));
        Assert.DoesNotContain("hunter2", json, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", File.ReadAllText(Path.Combine(_root, "tamp-migration.md")), StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ what a result is of

    /// <summary>Every kind of file, wherever it is under the build directory, and what the tools look for above it.</summary>
    [Theory]
    [InlineData("repo/build/Strings.resx", true)]
    [InlineData("repo/build/value.txt", true)]
    [InlineData("repo/build/parts/bin/Extra.cs", true)]
    [InlineData("repo/build/parts/obj/data.bin", true)]
    [InlineData("repo/Directory.Build.props", true)]
    [InlineData("Directory.Build.props", true)]
    [InlineData("Directory.Build.targets", true)]
    [InlineData("Directory.Packages.props", true)]
    [InlineData("nuget.config", true)]
    [InlineData(".editorconfig", true)]
    [InlineData(".globalconfig", true)]
    [InlineData("global.json", true)]
    // What a build writes, and what is not looked for.
    [InlineData("repo/build/obj/x.txt", false)]
    [InlineData("repo/build/bin/Debug/x.dll", false)]
    [InlineData("repo/build/tools/bin/x.dll", false)] // tools/ has a project of its own
    [InlineData("repo/shared/Helpers.cs", false)]
    [InlineData("value.txt", false)]
    public void What_The_Hash_Is_Of(string file, bool recorded)
    {
        var up = Path.Combine(_root, "up");
        var root = Path.Combine(up, "repo");
        Directory.CreateDirectory(Path.Combine(root, "build", "tools"));
        File.WriteAllText(Path.Combine(root, "build", "tools", "Tool.csproj"), "<Project />");
        var path = Path.Combine(up, Path.Combine(file.Split('/')));
        var before = BuildInputs.Hash(root, "build");
        Assert.NotNull(before);

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "");
        var added = BuildInputs.Hash(root, "build"); // that it is there counts, even empty
        File.WriteAllText(path, "changed");
        var changed = BuildInputs.Hash(root, "build");

        Assert.Equal((!recorded, !recorded), (before == added, added == changed));
        // The build's own output is accounted for too: nothing has to be said about it.
        var output = file.Contains("build/obj/", StringComparison.Ordinal) || file.Contains("/bin/", StringComparison.Ordinal);
        Assert.Equal(recorded || output, BuildInputs.Covers(root, "build", path));
    }

    /// <summary>With the build at the root, the report is beside the project and changes with every run.</summary>
    [Fact]
    public void The_Report_Itself_Is_Not_Hashed()
    {
        var before = BuildInputs.Hash(_root, ".");
        File.WriteAllText(Path.Combine(_root, "tamp-migration.json"), "{}");
        Assert.Equal(before, BuildInputs.Hash(_root, "."));
        File.WriteAllText(Path.Combine(_root, "Build.cs"), "");
        Assert.NotEqual(before, BuildInputs.Hash(_root, "."));
    }

    // ------------------------------------------------------------------ source generators in the build

    [Fact]
    public void Generated_Sources_That_Could_Not_Be_Compiled_In_Make_The_Counts_An_Upper_Bound()
    {
        Write(CleanBuild);
        var compiler = new CannedCompiler(new CompileResult
        {
            Succeeded = false,
            Errors = [new CompilerError(Path.Combine(_root, "build", "Build.cs"), 3, 1, 3, 9, "CS8795", "Partial method must have an implementation part")],
            GeneratedSources = 2,
            GeneratedSourcesIncluded = false,
        });

        var exit = Program.Run(["nuke", "--root", _root, "--verify", "--allow-dirty"], compiler);

        Assert.Equal(MigrateExitCodes.UnflaggedErrors, exit);
        var json = File.ReadAllText(Path.Combine(_root, "tamp-migration.json"));
        var verify = VerifyReport.Read(json)!;
        Assert.Equal((2, false), (verify.GeneratedSources, verify.GeneratedSourcesIncluded));
        Assert.Contains("\"generatedSources\": 2", json, StringComparison.Ordinal);
        Assert.Contains("\"generatedSourcesIncluded\": false", json, StringComparison.Ordinal);
        var markdown = File.ReadAllText(Path.Combine(_root, "tamp-migration.md"));
        Assert.Contains("**These counts are an upper bound.**", markdown, StringComparison.Ordinal);
        Assert.Contains("may include errors that generated code resolves", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void Generated_Sources_That_Were_Compiled_In_Are_Said_To_Be()
    {
        Write(CleanBuild);
        var compiler = new CannedCompiler(new CompileResult
        {
            Succeeded = false,
            Errors = [new CompilerError(Path.Combine(_root, "build", "Build.cs"), 3, 1, 3, 9, "CS0103", "The name 'Missing' does not exist")],
            GeneratedSources = 2,
            GeneratedSourcesIncluded = true,
        });

        Program.Run(["nuke", "--root", _root, "--verify", "--allow-dirty"], compiler);

        var verify = VerifyReport.Read(File.ReadAllText(Path.Combine(_root, "tamp-migration.json")))!;
        Assert.Equal((2, true), (verify.GeneratedSources, verify.GeneratedSourcesIncluded));
        var markdown = File.ReadAllText(Path.Combine(_root, "tamp-migration.md"));
        Assert.Contains("was compiled in on a second pass", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("upper bound", markdown, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ a verify that fails or runs long

    /// <summary>The rewrite is on disk by the time verify runs. Whatever verify does, the tree keeps its report.</summary>
    [Fact]
    public void A_Verify_That_Throws_Leaves_The_Migration_Report_And_Exits_Five()
    {
        Write(FlaggedBuild);

        var exit = Program.Run(["nuke", "--root", _root, "--verify", "--allow-dirty"], new ThrowingCompiler());

        Assert.Equal(MigrateExitCodes.NotVerified, exit);
        var json = File.ReadAllText(Path.Combine(_root, "tamp-migration.json"));
        Assert.Contains("\"logging.serilog\"", json, StringComparison.Ordinal); // the migration's own findings are there
        var verify = VerifyReport.Read(json)!;
        Assert.Equal(VerifyStatus.NotCompiled, verify.Status);
        Assert.Contains("failed before it had a result (", Assert.Single(verify.BuildErrors), StringComparison.Ordinal);
        var markdown = File.ReadAllText(Path.Combine(_root, "tamp-migration.md"));
        Assert.Contains("## Markers to resolve", markdown, StringComparison.Ordinal);
        Assert.Contains("failed before it had a result (", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void The_Compile_Gets_Fifteen_Minutes_Unless_Told_Otherwise()
    {
        Write(CleanBuild);
        var byDefault = new CannedCompiler(new CompileResult { Succeeded = true });
        var told = new CannedCompiler(new CompileResult { Succeeded = true });

        Program.Run(["nuke", "--root", _root, "--verify", "--allow-dirty"], byDefault);
        Program.Run(["nuke", "--root", _root, "--verify", "--dry-run", "--verify-timeout", "90"], told);

        Assert.Equal(TimeSpan.FromMinutes(15), byDefault.Timeout);
        Assert.Equal(TimeSpan.FromSeconds(90), told.Timeout);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("soon")]
    public void A_Timeout_That_Is_Not_A_Number_Of_Seconds_Is_A_Usage_Error(string value)
    {
        Write(CleanBuild);
        var compiler = new InProcessCompiler();

        var exit = Program.Run(["nuke", "--root", _root, "--verify", "--allow-dirty", "--verify-timeout", value], compiler);

        Assert.Equal(MigrateExitCodes.Usage, exit);
        Assert.Equal(0, compiler.Calls);
    }

    [Fact]
    public void Without_A_Build_Project_There_Is_Nothing_To_Compile()
    {
        Directory.CreateDirectory(Path.Combine(_root, "build"));
        File.WriteAllText(Path.Combine(_root, "build", "Build.cs"), CleanBuild);
        var compiler = new InProcessCompiler();

        var exit = Program.Run(["nuke", "--root", _root, "--verify", "--allow-dirty"], compiler);

        Assert.Equal(MigrateExitCodes.NotVerified, exit);
        Assert.Equal(0, compiler.Calls);
    }

    [Fact]
    public void The_Build_Project_Is_The_Conventional_One_Or_The_Only_One()
    {
        var build = Directory.CreateDirectory(Path.Combine(_root, "build")).FullName;
        Assert.Null(Verifier.FindProject(build, out var none));
        Assert.Contains("no build project", none, StringComparison.Ordinal);

        File.WriteAllText(Path.Combine(build, "Pipeline.csproj"), "<Project />");
        Assert.Equal(Path.Combine(build, "Pipeline.csproj"), Verifier.FindProject(build, out _));

        File.WriteAllText(Path.Combine(build, "Helpers.csproj"), "<Project />");
        Assert.Null(Verifier.FindProject(build, out var several));
        Assert.Contains("2 projects", several, StringComparison.Ordinal);

        File.WriteAllText(Path.Combine(build, "_build.csproj"), "<Project />");
        Assert.Equal(Path.Combine(build, "_build.csproj"), Verifier.FindProject(build, out _));
    }

    // ------------------------------------------------------------------ the report and the command line

    [Fact]
    public void Without_Verify_The_Report_Has_No_Verify_Section_And_Nothing_Is_Compiled()
    {
        Write(UnflaggedBuild);
        var compiler = new InProcessCompiler();

        var exit = Program.Run(["nuke", "--root", _root, "--allow-dirty"], compiler);

        Assert.Equal(MigrateExitCodes.Success, exit);
        Assert.Equal(0, compiler.Calls);
        Assert.Null(VerifyReport.Read(File.ReadAllText(Path.Combine(_root, "tamp-migration.json"))));
        Assert.DoesNotContain("## Verify", File.ReadAllText(Path.Combine(_root, "tamp-migration.md")), StringComparison.Ordinal);
    }

    /// <summary>
    /// The <c>verify</c> section of tamp-migration.json is the machine-readable result (what <c>tamp mcp</c>
    /// will read, #199): everything in the report survives the file.
    /// </summary>
    [Fact]
    public void The_Verify_Section_Round_Trips_Through_The_Report_File()
    {
        var written = VerifyReport.Compiled("build/_build.csproj",
        [
            new VerifiedError("build/Build.cs", 12, 5, 12, 8, "CS0103", "The name 'Log' does not exist", new FlaggedBy(FlaggedVia.Marker, "logging.serilog", "build/Build.cs", 11)),
            new VerifiedError("build/Build.cs", 3, 7, 3, 14, "CS0246", "'Serilog' could not be found", new FlaggedBy(FlaggedVia.BuildProject, "boilerplate.build-project", "build/_build.csproj", 9)),
            new VerifiedError(null, 0, 0, 0, 0, "CS5001", "no Main", null),
        ], complete: false);
        var report = new MigrationReport { MappingVersion = "1", Files = [], ChangedFiles = [], Sites = [], Verify = written };

        var read = VerifyReport.Read(report.ToJson())!;

        Assert.Equal((written.Project, written.Status, written.Complete), (read.Project, read.Status, read.Complete));
        Assert.Equal((3, 1, 1, 1), (read.Errors, read.UnderMarker, read.AtDeclaration, read.Unflagged));
        Assert.Equal(written.Files, read.Files);
        Assert.Equal(written.Diagnostics, read.Diagnostics);
        Assert.Null(read.Diagnostics[0].File); // errors with no location first
        Assert.Equal(MigrateExitCodes.UnflaggedErrors, read.ExitCode);
        Assert.DoesNotContain("exitCode", report.ToJson(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("{\"summary\":{}}")]
    [InlineData("{\"verify\":null}")]
    public void A_Report_Without_A_Verify_Section_Reads_As_None(string json) => Assert.Null(VerifyReport.Read(json));

    [Fact]
    public void An_Incomplete_Error_List_Says_So_And_Never_Counts_As_A_Pass()
    {
        var marker = new FlaggedBy(FlaggedVia.Marker, "logging.serilog", "build/Build.cs", 4);
        var unflagged = VerifyReport.Compiled("build/_build.csproj", [new VerifiedError("build/Build.cs", 5, 20, 5, 20, "CS1002", "; expected", null)], complete: false);
        var flagged = VerifyReport.Compiled("build/_build.csproj", [new VerifiedError("build/Build.cs", 5, 20, 5, 20, "CS1002", "; expected", marker)], complete: false);
        var none = VerifyReport.Compiled("build/_build.csproj", [], complete: false);

        Assert.Equal((VerifyStatus.Unflagged, 4), (unflagged.Status, unflagged.ExitCode));
        Assert.Equal((VerifyStatus.Incomplete, 5), (flagged.Status, flagged.ExitCode));
        Assert.Equal((VerifyStatus.Incomplete, 5), (none.Status, none.ExitCode));

        MigrationReport Report(VerifyReport verify) => new() { MappingVersion = "1", Files = [], ChangedFiles = [], Sites = [], Verify = verify };
        Assert.Contains("**This list is not complete.**", Report(unflagged).ToMarkdown(), StringComparison.Ordinal);
        Assert.Contains("**Not verified.**", Report(flagged).ToMarkdown(), StringComparison.Ordinal);
    }

    [Fact]
    public void Every_Exit_Code_Is_Listed_For_The_Forwarder()
    {
        var declared = typeof(MigrateExitCodes).GetFields().Where(f => f.IsLiteral).Select(f => (int)f.GetRawConstantValue()!).Order();
        Assert.Equal(declared, MigrateExitCodes.All.Order());
        Assert.Equal([0, 2, 3, 4, 5, 6, 7], MigrateExitCodes.All.Order());
    }

    // ------------------------------------------------------------------ helpers

    private void Write(string buildCs)
    {
        var build = Directory.CreateDirectory(Path.Combine(_root, "build")).FullName;
        File.WriteAllText(Path.Combine(build, "_build.csproj"), BuildScaffolderTests.NukeCsproj);
        File.WriteAllText(Path.Combine(build, "Build.cs"), buildCs);
        File.WriteAllText(Path.Combine(build, "Configuration.cs"), MigratorTests.TemplateConfiguration);
    }

    private (int Exit, VerifyReport Verify, string Markdown) Verify(string flag, IBuildCompiler? compiler = null)
    {
        var exit = Program.Run(["nuke", "--root", _root, "--verify", flag], compiler ?? new InProcessCompiler());
        var verify = VerifyReport.Read(File.ReadAllText(Path.Combine(_root, "tamp-migration.json")));
        Assert.NotNull(verify);
        return (exit, verify, File.ReadAllText(Path.Combine(_root, "tamp-migration.md")));
    }

    private static (string Via, string RuleId) By(VerifyReport verify, string id, string inMessage)
    {
        var error = Assert.Single(verify.Diagnostics, d => d.Id == id && d.Message.Contains(inMessage, StringComparison.Ordinal));
        Assert.NotNull(error.FlaggedBy);
        return (error.FlaggedBy.Via, error.FlaggedBy.RuleId);
    }

    // The build directory's files and their text, the reports aside.
    private SortedDictionary<string, string> Snapshot() => new(
        Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)
            .Where(f => !Path.GetFileName(f).StartsWith("tamp-migration.", StringComparison.Ordinal))
            .ToDictionary(f => Path.GetRelativePath(_root, f), File.ReadAllText),
        StringComparer.Ordinal);

    private sealed class CannedCompiler(CompileResult result, BuildStart? start = null) : IBuildCompiler
    {
        public TimeSpan Timeout { get; private set; }

        public CompileResult Compile(string projectPath, TimeSpan timeout)
        {
            Timeout = timeout;
            return result;
        }

        public BuildStart Start(string root, string projectPath, TimeSpan timeout) => start ?? new BuildStart { Outcome = StartOutcome.Started };
    }

    private sealed class ThrowingCompiler : IBuildCompiler
    {
        public CompileResult Compile(string projectPath, TimeSpan timeout) => throw new InvalidDataException("the compiler fell over");

        public BuildStart Start(string root, string projectPath, TimeSpan timeout) => throw new InvalidOperationException("nothing compiled, so nothing is started");
    }
}
