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
/// network, no SDK process. The real compiler path is covered by its parts in <see cref="VerifyCompilerTests"/>.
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
        using Nuke.Common.Git;
        using Serilog;

        """ + Head + """
            [GitRepository] readonly GitRepository GitRepository;
            [Secret] [Parameter] readonly string NuGetApiKey;

            Target Publish => _ => _
                .DependsOn(Compile)
                .Executes(() =>
                {
                    Log.Information("Publishing");
                    var tagged = GitRepository.Tags.Any();
                    var output = ArtifactsDirectory / Configuration;
                    string key = NuGetApiKey;
                    Console.WriteLine(output + key + tagged);
                });
        }

        """;

    /// <summary>
    /// The flagged build plus a call into a helper that isn't in the build directory (shared build code, say).
    /// The migrator never saw it and left no marker; the compiler can't find it. That is an unflagged error.
    /// </summary>
    private const string UnflaggedBuild = """
        using Nuke.Common.Git;
        using Serilog;

        """ + Head + """
            Target Notify => _ => _
                .Executes(() =>
                {
                    SharedBuildHelpers.Announce("done");
                });
        }

        """;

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
        Assert.Contains("`build/_build.csproj` compiles: no compiler errors.", markdown, StringComparison.Ordinal);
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
        Assert.Equal((FlaggedVia.Declaration, "injection.git-repository"), By(verify, "CS1061", "'Tags'"));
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
            && !l.Contains("using Nuke.Common.Git;", StringComparison.Ordinal)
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

        Assert.Equal(MigrateExitCodes.VerifyNotCompiled, exit);
        Assert.Equal(5, exit);
        Assert.Equal(0, compiler.Calls);
        var verify = VerifyReport.Read(File.ReadAllText(Path.Combine(_root, "tamp-migration.json")))!;
        Assert.Equal(VerifyStatus.NotCompiled, verify.Status);
        Assert.Contains("still references Nuke.*", Assert.Single(verify.BuildErrors), StringComparison.Ordinal);
        Assert.Equal(before, Snapshot());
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

        Assert.Equal(MigrateExitCodes.VerifyNotCompiled, exit);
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

        Assert.Equal(MigrateExitCodes.VerifyNotCompiled, exit);
    }

    [Fact]
    public void Without_A_Build_Project_There_Is_Nothing_To_Compile()
    {
        Directory.CreateDirectory(Path.Combine(_root, "build"));
        File.WriteAllText(Path.Combine(_root, "build", "Build.cs"), CleanBuild);
        var compiler = new InProcessCompiler();

        var exit = Program.Run(["nuke", "--root", _root, "--verify", "--allow-dirty"], compiler);

        Assert.Equal(MigrateExitCodes.VerifyNotCompiled, exit);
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
    public void An_Incomplete_Error_List_Says_So()
    {
        var report = new MigrationReport
        {
            MappingVersion = "1", Files = [], ChangedFiles = [], Sites = [],
            Verify = VerifyReport.Compiled("build/_build.csproj", [new VerifiedError("build/Build.cs", 5, 20, 5, 20, "CS1002", "; expected", null)], complete: false),
        };

        Assert.Contains("**This list is not complete.**", report.ToMarkdown(), StringComparison.Ordinal);
    }

    [Fact]
    public void Every_Exit_Code_Is_Listed_For_The_Forwarder()
    {
        var declared = typeof(MigrateExitCodes).GetFields().Where(f => f.IsLiteral).Select(f => (int)f.GetRawConstantValue()!).Order();
        Assert.Equal(declared, MigrateExitCodes.All.Order());
        Assert.Equal([0, 2, 3, 4, 5], MigrateExitCodes.All.Order());
    }

    // ------------------------------------------------------------------ helpers

    private void Write(string buildCs)
    {
        var build = Directory.CreateDirectory(Path.Combine(_root, "build")).FullName;
        File.WriteAllText(Path.Combine(build, "_build.csproj"), BuildScaffolderTests.NukeCsproj);
        File.WriteAllText(Path.Combine(build, "Build.cs"), buildCs);
        File.WriteAllText(Path.Combine(build, "Configuration.cs"), MigratorTests.TemplateConfiguration);
    }

    private (int Exit, VerifyReport Verify, string Markdown) Verify(string flag)
    {
        var exit = Program.Run(["nuke", "--root", _root, "--verify", flag], new InProcessCompiler());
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

    private sealed class CannedCompiler(CompileResult result) : IBuildCompiler
    {
        public CompileResult Compile(string projectPath) => result;
    }

    /// <summary>
    /// Compiles the C# files beside the project against the in-tree Tamp assemblies. Like the real compile plus
    /// its probe, it reports the errors of every stage.
    /// </summary>
    private sealed class InProcessCompiler : IBuildCompiler
    {
        public int Calls { get; private set; }

        public CompileResult Compile(string projectPath)
        {
            Calls++;
            var trees = Directory.EnumerateFiles(Path.GetDirectoryName(projectPath)!, "*.cs", SearchOption.AllDirectories)
                .OrderBy(f => f, StringComparer.Ordinal)
                .Select(f => CSharpSyntaxTree.ParseText(File.ReadAllText(f), new CSharpParseOptions(LanguageVersion.Latest), path: f));
            var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
                .Concat([typeof(TampBuild).Assembly.Location, typeof(DotNet).Assembly.Location])
                .Select(p => MetadataReference.CreateFromFile(p));
            var compilation = CSharpCompilation.Create("Migrated", trees, references,
                new CSharpCompilationOptions(OutputKind.ConsoleApplication, nullableContextOptions: NullableContextOptions.Disable));

            var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).Select(d =>
            {
                if (!d.Location.IsInSource) return new CompilerError(null, 0, 0, 0, 0, d.Id, d.GetMessage(CultureInfo.InvariantCulture));
                var span = d.Location.GetLineSpan();
                return new CompilerError(span.Path, span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1,
                    span.EndLinePosition.Line + 1, span.EndLinePosition.Character + 1, d.Id, d.GetMessage(CultureInfo.InvariantCulture));
            }).ToList();
            return new CompileResult { Succeeded = errors.Count == 0, Errors = errors };
        }
    }
}
