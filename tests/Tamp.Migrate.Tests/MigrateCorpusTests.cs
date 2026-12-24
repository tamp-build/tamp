using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Tamp.Migrate.Report;
using Tamp.Migrate.Verify;
using Tamp.NetCli.V10;
using Xunit;

namespace Tamp.Migrate.Tests;

/// <summary>
/// The migrate corpus on disk (<c>tests/corpus/migrate/&lt;case&gt;</c>, tamp-build/tamp#199): a NUKE build, the
/// build as it stands after the migration, the report the migration wrote and the target catalog the migrated
/// build prints. These tests are what makes the three derived files true: each is produced again here, from the
/// NUKE source, by the real command and by the real Tamp runtime, and compared with what is checked in. The
/// <c>tamp mcp</c> tests in Tamp.Cli.Tests read the same files, because Tamp.Cli may not reference Tamp.Migrate
/// or Roslyn and so cannot produce them itself.
/// <para>
/// The sources are stored as <c>Build.cs.txt</c>: they are data, not code of this repository, so no build or analyzer reads them.
/// The migrated build is compiled in memory against the in-tree Tamp assemblies and asked for
/// <c>--list --all --format json</c> in this process: Tamp's own graph, with no <c>dotnet build</c> and no network.
/// </para>
/// <para>
/// When a change to the mapping moves what the migration writes, run the tests once with
/// <c>TAMP_UPDATE_CORPUS=1</c> to write the derived files again, and review the diff.
/// </para>
/// </summary>
public sealed class MigrateCorpusTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("tamp-migrate-corpus-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the OS temp directory, or an assembly still loaded */ }
    }

    /// <summary>The graph converted exactly: nothing to report.</summary>
    [Fact]
    public void Exact_The_Migrated_Build_Has_The_Graph_The_Nuke_Build_Had()
    {
        var corpus = Produce("exact", migrated => migrated);

        var nuke = NukeTargetGraph.Read(corpus.Report);
        Assert.NotNull(nuke);
        Assert.Equal(["Clean", "Restore", "Compile", "Test", "Report", "Pack", "Announce"], nuke.Targets.Select(t => t.Name));
        Assert.Equal("Test: dependsOn=Compile after=Clean triggers=Report", TargetGraphTests.Edges(nuke, "Test"));
        Assert.Equal("Clean: before=Restore", TargetGraphTests.Edges(nuke, "Clean"));
        Assert.Equal("Announce: triggeredBy=Pack", TargetGraphTests.Edges(nuke, "Announce"));

        var tamp = TampTargetGraph.ReadCatalog(corpus.Catalog);
        Assert.NotNull(tamp);
        var parity = GraphParity.Compare(nuke, tamp);

        Assert.Empty(parity.Differences);
        Assert.Empty(parity.Caveats);
        Assert.Equal((7, 7), (parity.NukeTargets, parity.TampTargets));
    }

    /// <summary>
    /// <c>Sign.DependentFor(Pack)</c> has no Tamp counterpart. The migration marks it; here the marker was
    /// resolved by deleting the call, which compiles and quietly drops the edge. The diff names the target.
    /// </summary>
    [Fact]
    public void Drifted_The_Diff_Names_The_Target_That_Lost_An_Edge()
    {
        var corpus = Produce("drifted", DeleteTheDependentForCall);

        var nuke = NukeTargetGraph.Read(corpus.Report);
        Assert.NotNull(nuke);
        Assert.Equal("Sign: dependsOn=Compile dependentFor=Pack", TargetGraphTests.Edges(nuke, "Sign"));
        var tamp = TampTargetGraph.ReadCatalog(corpus.Catalog);
        Assert.NotNull(tamp);

        var parity = GraphParity.Compare(nuke, tamp);

        var difference = Assert.Single(parity.Differences);
        Assert.Equal("Pack: edges dependsOn -Sign", TargetGraphTests.Describe(difference));
    }

    /// <summary>The same build with the edge restated where Tamp can say it: no difference left.</summary>
    [Fact]
    public void Drifted_Restating_The_Edge_On_Pack_Closes_The_Difference()
    {
        var corpus = Read("drifted");
        var restated = corpus.Tamp.Replace("Target Pack => _ => _", "Target Pack => _ => _\n        .DependsOn(Sign)", StringComparison.Ordinal);
        Assert.NotEqual(corpus.Tamp, restated);

        var parity = GraphParity.Compare(NukeTargetGraph.Read(corpus.Report)!, TampTargetGraph.ReadCatalog(TampCatalog(restated))!);

        Assert.Empty(parity.Differences);
    }

    /// <summary>What the migration leaves of the drifted build before anyone touches it: marked, and not compiling.</summary>
    [Fact]
    public void Drifted_The_Migration_Itself_Marks_The_Call_It_Cannot_Convert()
    {
        var migrated = Migrate(Read("drifted").Nuke).Migrated;

        Assert.Contains("// TAMP-MIGRATE(target_dsl.unmapped): ", migrated, StringComparison.Ordinal);
        Assert.Contains(".DependentFor(Pack)", migrated, StringComparison.Ordinal);
    }

    /// <summary>
    /// <c>Pack</c> depends on a choice of two targets. The migration marks the call and leaves it, it compiles, and Tamp
    /// refuses it when it builds the graph: on every run (tamp-build/tamp#281). Verify says so; "clean" it is not.
    /// </summary>
    [Fact]
    public void Cannot_Start_Compiles_And_Is_Reported_With_The_Exception()
    {
        var corpus = Read("cannot-start");
        var (migrated, _) = Migrate(corpus.Nuke, out var root);
        if (Environment.GetEnvironmentVariable("TAMP_UPDATE_CORPUS") == "1")
        {
            Directory.CreateDirectory(Path.Combine(SourceDirectory(), "cannot-start", "tamp"));
            File.WriteAllText(Path.Combine(SourceDirectory(), "cannot-start", "tamp", "Build.cs.txt"), migrated);
        }
        else Assert.Equal(corpus.Tamp, migrated);

        var exit = Program.Run(["nuke", "--root", root, "--dry-run", "--verify"], new InProcessCompiler());

        var verify = VerifyReport.Read(File.ReadAllText(Path.Combine(root, "tamp-migration.json")))!;
        Assert.Equal((MigrateExitCodes.DoesNotStart, VerifyStatus.DoesNotStart, 0), (exit, verify.Status, verify.Errors));
        Assert.Equal("System.ArgumentException", verify.Start?.ExceptionType);
        Assert.StartsWith("Target 'Pack': DependsOn() expects a simple target reference like 'Restore', got 'IsServerBuild ? Test : Compile'.", verify.Start?.Message, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ the corpus

    private sealed record Corpus(string Nuke, string Tamp, string Report, string Catalog);

    // The NUKE build project of every case. The corpus keeps no project file (a package manifest in the tree is
    // read by dependency tooling); the report still says what the migration did to this one.
    private const string NukeProject = """
        <Project Sdk="Microsoft.NET.Sdk">

          <PropertyGroup>
            <OutputType>Exe</OutputType>
            <TargetFramework>net10.0</TargetFramework>
            <NukeRootDirectory>..</NukeRootDirectory>
          </PropertyGroup>

          <ItemGroup>
            <PackageReference Include="Nuke.Common" Version="9.0.4" />
          </ItemGroup>

        </Project>

        """;

    // The hand edit of the drifted case: the marker and the call it sits on are deleted, nothing is restated.
    private static string DeleteTheDependentForCall(string migrated)
    {
        var kept = migrated.Split('\n')
            .Where(l => !l.Contains("TAMP-MIGRATE(target_dsl.unmapped)", StringComparison.Ordinal) && !l.Contains(".DependentFor(", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(migrated.Split('\n').Length - 2, kept.Count);
        return string.Join('\n', kept);
    }

    // Produces the case's derived files from its NUKE source and holds them against what is checked in.
    private Corpus Produce(string name, Func<string, string> handEdit)
    {
        var checkedIn = Read(name);
        var (migrated, report) = Migrate(checkedIn.Nuke);
        var tamp = handEdit(migrated);
        var catalog = TampCatalog(tamp);

        if (Environment.GetEnvironmentVariable("TAMP_UPDATE_CORPUS") == "1")
        {
            var directory = Path.Combine(SourceDirectory(), name, "tamp");
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "Build.cs.txt"), tamp);
            File.WriteAllText(Path.Combine(directory, "tamp-migration.json"), report);
            File.WriteAllText(Path.Combine(directory, "targets.json"), catalog);
            return new Corpus(checkedIn.Nuke, tamp, report, catalog);
        }

        Assert.Equal(checkedIn.Tamp, tamp);
        Assert.Equal(checkedIn.Report, report);
        // The catalog names the Tamp version; what has to hold is the graph in it.
        Assert.Equal(Describe(TampTargetGraph.ReadCatalog(checkedIn.Catalog)), Describe(TampTargetGraph.ReadCatalog(catalog)));
        return checkedIn;
    }

    // The whole command, on a copy of the NUKE build in a temporary repository.
    private (string Migrated, string Report) Migrate(string nuke) => Migrate(nuke, out _);

    private (string Migrated, string Report) Migrate(string nuke, out string root)
    {
        root = Directory.CreateDirectory(Path.Combine(_root, Guid.NewGuid().ToString("N"))).FullName;
        var build = Directory.CreateDirectory(Path.Combine(root, "build")).FullName;
        File.WriteAllText(Path.Combine(build, "_build.csproj"), NukeProject);
        File.WriteAllText(Path.Combine(build, "Build.cs"), nuke);

        var exit = Program.Run(["nuke", "--root", root, "--allow-dirty"], new NoCompile(), (_, _) => new ProjectEvaluation { Compiled = ["build/Build.cs"] });

        Assert.Equal(MigrateExitCodes.Success, exit);
        return (Normalise(File.ReadAllText(Path.Combine(build, "Build.cs"))), Normalise(File.ReadAllText(Path.Combine(root, "tamp-migration.json"))));
    }

    private static Corpus Read(string name)
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "corpus", "migrate", name);
        string Text(params string[] path) => File.Exists(Path.Combine([directory, .. path])) ? Normalise(File.ReadAllText(Path.Combine([directory, .. path]))) : "";
        return new Corpus(Text("nuke", "Build.cs.txt"), Text("tamp", "Build.cs.txt"), Text("tamp", "tamp-migration.json"), Text("tamp", "targets.json"));
    }

    private static string SourceDirectory()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Tamp.slnx")))
                return Path.Combine(directory.FullName, "tests", "corpus", "migrate");
        throw new InvalidOperationException("TAMP_UPDATE_CORPUS=1 needs the repository: Tamp.slnx was not found above " + AppContext.BaseDirectory);
    }

    private static string Normalise(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string Describe(TampTargetGraph? graph) => graph is null
        ? "(no catalog)"
        : string.Join('\n', graph.Targets.OrderBy(t => t.Name, StringComparer.Ordinal).Select(t =>
            $"{t.Name}: dependsOn={string.Join(',', t.DependsOn)} before={string.Join(',', t.OrderBefore)} after={string.Join(',', t.OrderAfter)} "
            + $"triggers={string.Join(',', t.Triggers)} triggeredBy={string.Join(',', t.TriggeredBy)}"));

    // ------------------------------------------------------------------ Tamp's own graph, in this process

    private static readonly Regex BuildAssembly = new("\"build_assembly\": \"[^\"]*\"", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    /// <summary>
    /// What a build prints for <c>--list --all --format json</c>: the catalog the <c>list_targets</c> tool of
    /// <c>tamp mcp</c> returns. The build is compiled against the in-tree Tamp.Core and Tamp.NetCli.V10, loaded
    /// and run through <see cref="TampBuild.Execute{T}"/>, so the graph is the one the Tamp runtime resolves.
    /// </summary>
    private static string TampCatalog(string buildCs)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Concat([typeof(TampBuild).Assembly.Location, typeof(DotNet).Assembly.Location])
            .Select(p => MetadataReference.CreateFromFile(p));
        var compilation = CSharpCompilation.Create("CorpusBuild",
            [CSharpSyntaxTree.ParseText(buildCs, new CSharpParseOptions(LanguageVersion.Latest))],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Disable));
        var (exit, stdout, stderr) = InProcessBuild.Run(compilation, "--list", "--all", "--format", "json");

        Assert.True(exit == 0, stderr);
        var output = Normalise(stdout);
        Assert.NotNull(TampTargetGraph.ReadCatalog(output));
        // Only the catalog, and without this machine's temporary path in it.
        var start = output.IndexOf("{\n", StringComparison.Ordinal);
        var end = output.LastIndexOf("\n}", StringComparison.Ordinal);
        return BuildAssembly.Replace(output[start..(end + 2)], "\"build_assembly\": \"build/bin/Debug/_build.dll\"") + "\n";
    }

    /// <summary>The corpus is migrated without <c>--verify</c>: nothing is compiled by the command.</summary>
    private sealed class NoCompile : IBuildCompiler
    {
        public CompileResult Compile(string projectPath, TimeSpan timeout) => throw new InvalidOperationException("not expected to compile");

        public BuildStart Start(string root, string projectPath, TimeSpan timeout) => throw new InvalidOperationException("not expected to start");
    }
}
