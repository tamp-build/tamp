using System.Text.Json;
using Tamp.Migrate.Mapping;
using Tamp.Migrate.Report;
using Tamp.Migrate.Rewriting;
using Tamp.Migrate.Verify;
using Xunit;

namespace Tamp.Migrate.Tests;

/// <summary>
/// The NUKE target graph in the migration report, and the parity diff it is recorded for (tamp-build/tamp#199,
/// ADR 0021 design point 3): what the static extraction reads and what it says it could not read, that the
/// graph survives the later runs on the migrated build, and the diff against a Tamp catalog. Source strings and
/// canned catalogs; <see cref="MigrateCorpusTests"/> runs the same code on whole builds and a real Tamp graph.
/// </summary>
public sealed class TargetGraphTests : IDisposable
{
    private static readonly MigrationMapping Mapping = MigrationMapping.LoadEmbedded();

    private readonly string _root = Directory.CreateTempSubdirectory("tamp-migrate-graph-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the OS temp directory */ }
    }

    // ------------------------------------------------------------------ extraction

    private const string EveryForm = """
        using Nuke.Common;

        class Build : NukeBuild, ICompile, IMine
        {
            Target A => _ => _;

            Target B => _ => _
                .DependsOn(A)
                .Before(C)
                .After(nameof(A))
                .Triggers("D")
                .TriggeredBy(this.A);

            Target C => _ => _.DependentFor(B).DependsOn<IPack>(x => x.Pack, x => x.Push);

            Target D => (_) => _.TryDependsOn<ITest>(x => x.Test).TryAfter(A).DependsOn(A, C).DependsOn(A);

            Target E => _ => _
                .DependsOn<IPack>()
                .Inherit<ICompile>()
                .DependsOn(Names[0])
                .Executes(() => { Other.DependsOn(Z); });

            Target F => Shared;
        }

        interface IMine
        {
            Target Mine => _ => _.DependsOn<Build>(x => x.A);
        }

        """;

    [Fact]
    public void The_Graph_Is_The_Edge_Calls_On_Each_Targets_Chain_As_Written()
    {
        var graph = Extract(EveryForm);

        Assert.Equal(["A", "B", "C", "D", "E", "F", "Mine"], graph.Targets.Select(t => t.Name));
        Assert.Equal("A:", Edges(graph, "A"));
        // An identifier, nameof, a string and a member access all name a target.
        Assert.Equal("B: dependsOn=A before=C after=A triggers=D triggeredBy=A", Edges(graph, "B"));
        // The generic form names the members its lambdas select.
        Assert.Equal("C: dependsOn=Pack,Push dependentFor=B", Edges(graph, "C"));
        // NUKE's Try* forms declare the same edge; a name given twice is one edge.
        Assert.Equal("D: dependsOn=Test,A,C after=A", Edges(graph, "D"));
        Assert.Equal("Mine: dependsOn=A", Edges(graph, "Mine"));
    }

    [Fact]
    public void What_The_Syntax_Does_Not_Name_Is_Recorded_As_Not_Read_Rather_Than_Guessed()
    {
        var graph = Extract(EveryForm);

        var e = graph.Targets.Single(t => t.Name == "E");
        // Every target of IPack, whatever ICompile's own target declared, a computed name: none is in the source.
        Assert.Equal([".DependsOn<IPack>()", ".Inherit<ICompile>()", ".DependsOn(Names[0])"], e.Unresolved);
        Assert.Equal("E:", Edges(graph, "E"));
        // A call inside Executes is not on the target's chain.
        Assert.DoesNotContain(graph.Targets, t => t.DependsOn.Contains("Z"));

        var f = graph.Targets.Single(t => t.Name == "F");
        Assert.Contains("not written as a fluent chain", Assert.Single(f.Unresolved), StringComparison.Ordinal);

        // ICompile is declared outside the build's source, so its targets are not here; IMine is declared in it.
        Assert.Equal(["ICompile"], graph.InheritedFrom);
    }

    [Fact]
    public void A_Target_Is_Located_Where_The_Nuke_Source_Declares_It()
    {
        var result = new NukeMigrator(Mapping).Migrate(
        [
            new SourceFile("build/Build.cs", "using Nuke.Common;\n\npartial class Build : NukeBuild\n{\n    Target Compile => _ => _;\n}\n"),
            new SourceFile("build/Build.Pack.cs", "using Nuke.Common;\n\npartial class Build\n{\n\n    // packs\n    Target Pack => _ => _\n        .DependsOn(Compile);\n}\n"),
        ]);

        var graph = result.Report.NukeGraph;
        Assert.NotNull(graph);
        Assert.Equal(
            [("Compile", "build/Build.cs", 5), ("Pack", "build/Build.Pack.cs", 7)],
            graph.Targets.Select(t => (t.Name, t.File, t.Line)));
        Assert.Equal(["Compile"], graph.Targets[1].DependsOn);
    }

    [Fact]
    public void A_Build_That_Is_Not_Nukes_Has_No_Nuke_Graph()
    {
        // The migrated build has targets too, and they are Tamp's: reading them back as "the NUKE graph" would
        // make the parity check compare Tamp with itself.
        var migrated = new NukeMigrator(Mapping).Migrate([new SourceFile("build/Build.cs", EveryForm)]).Files[0].Text;
        Assert.Contains("class Build : TampBuild", migrated, StringComparison.Ordinal);

        Assert.Null(new NukeMigrator(Mapping).Migrate([new SourceFile("build/Build.cs", migrated)]).Report.NukeGraph);
        Assert.Null(new NukeMigrator(Mapping).Migrate([new SourceFile("build/Helpers.cs", "class Helpers { }\n")]).Report.NukeGraph);
    }

    [Fact]
    public void A_Build_Class_Behind_A_Base_Class_Of_Its_Own_Is_Still_The_Nuke_Build()
    {
        var graph = Extract("""
            using Nuke.Common;
            abstract class BaseBuild : NukeBuild, IHazSolution { Target Restore => _ => _; }
            class Build : BaseBuild, IPack { Target Compile => _ => _.DependsOn(Restore); }
            """);

        Assert.Equal(["Restore", "Compile"], graph.Targets.Select(t => t.Name));
        Assert.Equal(["IHazSolution", "IPack"], graph.InheritedFrom);
    }

    // ------------------------------------------------------------------ in the report

    [Fact]
    public void The_Report_Records_The_Graph_And_Reads_It_Back()
    {
        var report = new NukeMigrator(Mapping).Migrate([new SourceFile("build/Build.cs", EveryForm)]).Report;

        var json = report.ToJson();
        using (var document = JsonDocument.Parse(json))
        {
            var b = document.RootElement.GetProperty("nukeGraph").GetProperty("targets").EnumerateArray().Single(t => t.GetProperty("name").GetString() == "B");
            Assert.Equal("build/Build.cs", b.GetProperty("file").GetString());
            Assert.Equal(7, b.GetProperty("line").GetInt32());
            Assert.Equal(["A"], b.GetProperty("dependsOn").EnumerateArray().Select(x => x.GetString()));
            Assert.Equal(["C"], b.GetProperty("before").EnumerateArray().Select(x => x.GetString()));
            Assert.Equal(["A"], b.GetProperty("after").EnumerateArray().Select(x => x.GetString()));
            Assert.Equal(["D"], b.GetProperty("triggers").EnumerateArray().Select(x => x.GetString()));
            Assert.Equal(["A"], b.GetProperty("triggeredBy").EnumerateArray().Select(x => x.GetString()));
            Assert.Equal(["ICompile"], document.RootElement.GetProperty("nukeGraph").GetProperty("inheritedFrom").EnumerateArray().Select(x => x.GetString()));
        }

        var read = NukeTargetGraph.Read(json);
        Assert.NotNull(read);
        Assert.Equal(Describe(report.NukeGraph!), Describe(read));

        var markdown = report.ToMarkdown();
        Assert.Contains("## NUKE target graph (7 target(s))", markdown, StringComparison.Ordinal);
        Assert.Contains("| `B` | `build/Build.cs:7` | DependsOn: A; Before: C; After: A; Triggers: D; TriggeredBy: A |", markdown, StringComparison.Ordinal);
        Assert.Contains("| `A` | `build/Build.cs:5` | none |", markdown, StringComparison.Ordinal);
        Assert.Contains("not read: `.DependsOn<IPack>()`", markdown, StringComparison.Ordinal);
        Assert.Contains("took members from `ICompile`", markdown, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"nukeGraph":null}""")]
    [InlineData("""{"nukeGraph":"x"}""")]
    public void A_Report_Without_A_Graph_Reads_As_None(string json) => Assert.Null(NukeTargetGraph.Read(json));

    [Fact]
    public void A_Graph_Written_By_Another_Version_Is_Read_As_Far_As_It_Makes_Sense()
    {
        var read = NukeTargetGraph.Read("""{"nukeGraph":{"targets":[{"name":"A","dependsOn":["B",7],"line":"x","later":true},{"file":"no-name.cs"},"junk"]}}""");

        Assert.NotNull(read);
        var a = Assert.Single(read.Targets);
        Assert.Equal(("A", "", 0), (a.Name, a.File, a.Line));
        Assert.Equal(["B"], a.DependsOn);
        Assert.Empty(read.InheritedFrom);
    }

    // ------------------------------------------------------------------ the graph outlives the NUKE source

    private const string TwoTargets = """
        using Nuke.Common;

        class Build : NukeBuild
        {
            public static int Main() => Execute<Build>(x => x.Pack);

            Target Compile => _ => _
                .Executes(() => { });

            Target Pack => _ => _
                .DependsOn(Compile)
                .Executes(() => { });
        }

        """;

    [Fact]
    public void A_Later_Run_On_The_Migrated_Build_Keeps_The_Graph_Recorded_From_The_Nuke_Source()
    {
        Write(TwoTargets);
        Assert.Equal(MigrateExitCodes.Success, Program.Run(["nuke", "--root", _root, "--allow-dirty"], new NoCompile()));
        var recorded = ReadGraph();
        Assert.NotNull(recorded);
        Assert.Equal("Pack: dependsOn=Compile", Edges(recorded, "Pack"));

        // The agent's loop: --dry-run rewrites the report on every pass. The build is Tamp's now, so there is
        // no NUKE graph left in the source to extract; the one on record has to survive.
        Assert.Equal(MigrateExitCodes.Success, Program.Run(["nuke", "--root", _root, "--dry-run"], new NoCompile()));
        Assert.Equal(Describe(recorded), Describe(ReadGraph()!));

        // An edit to the migrated build changes Tamp's graph, never the record of NUKE's.
        var path = Path.Combine(_root, "build", "Build.cs");
        File.WriteAllText(path, File.ReadAllText(path).Replace(".DependsOn(Compile)", ".After(Compile)", StringComparison.Ordinal));
        Assert.Equal(MigrateExitCodes.Success, Program.Run(["nuke", "--root", _root, "--dry-run"], new NoCompile()));
        Assert.Equal(Describe(recorded), Describe(ReadGraph()!));
        Assert.Contains("## NUKE target graph (2 target(s))", File.ReadAllText(Path.Combine(_root, "tamp-migration.md")), StringComparison.Ordinal);
    }

    [Fact]
    public void A_Dry_Run_On_The_Nuke_Build_Records_The_Graph_Without_Rewriting()
    {
        Write(TwoTargets);

        Assert.Equal(MigrateExitCodes.Success, Program.Run(["nuke", "--root", _root, "--dry-run"], new NoCompile()));

        Assert.Equal(Normalise(TwoTargets), Normalise(File.ReadAllText(Path.Combine(_root, "build", "Build.cs"))));
        Assert.Equal(["Compile", "Pack"], ReadGraph()!.Targets.Select(t => t.Name));
    }

    [Fact]
    public void A_Build_That_Was_Never_Nukes_And_Has_No_Report_Gets_No_Graph()
    {
        Write("using Tamp;\n\nclass Build : TampBuild\n{\n    Target Compile => _ => _;\n}\n");

        Program.Run(["nuke", "--root", _root, "--dry-run"], new NoCompile());

        var json = File.ReadAllText(Path.Combine(_root, "tamp-migration.json"));
        Assert.Null(NukeTargetGraph.Read(json));
        Assert.DoesNotContain("nukeGraph", json, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ parity

    private static readonly NukeTargetGraph Nuke = new()
    {
        Targets =
        [
            new NukeTarget { Name = "Clean", Before = ["Restore"] },
            new NukeTarget { Name = "Restore" },
            new NukeTarget { Name = "Compile", DependsOn = ["Restore"] },
            new NukeTarget { Name = "Sign", DependentFor = ["Pack"] },
            new NukeTarget { Name = "Pack", DependsOn = ["Compile"], Triggers = ["Announce"] },
            new NukeTarget { Name = "Announce" },
        ],
    };

    private static string Catalog(params string[] targets) =>
        "{\"tamp_version\":\"1.0.0\",\"defaults\":[],\"targets\":[" + string.Join(",", targets) + "],\"parameters\":[]}";

    private static string T(string name, string dependsOn = "", string before = "", string after = "", string triggers = "", string triggeredBy = "")
    {
        static string List(string names) => "[" + string.Join(",", names.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(n => $"\"{n}\"")) + "]";
        return $"{{\"name\":\"{name}\",\"depends_on\":{List(dependsOn)},\"order_before\":{List(before)},\"order_after\":{List(after)},\"triggers\":{List(triggers)},\"triggered_by\":{List(triggeredBy)}}}";
    }

    [Fact]
    public void The_Same_Graph_Has_No_Differences()
    {
        var tamp = TampTargetGraph.ReadCatalog(Catalog(
            T("Clean", before: "Restore"), T("Restore"), T("Compile", dependsOn: "Restore"), T("Sign"),
            T("Pack", dependsOn: "Compile,Sign", triggers: "Announce"), T("Announce")))!;

        var parity = GraphParity.Compare(Nuke, tamp);

        Assert.Empty(parity.Differences);
        Assert.Empty(parity.Caveats);
        Assert.Equal((6, 6), (parity.NukeTargets, parity.TampTargets));
    }

    [Fact]
    public void An_Edge_Restated_On_Its_Other_End_Is_The_Same_Edge()
    {
        // Before -> After on the other target, Triggers -> TriggeredBy, DependentFor -> DependsOn.
        var tamp = TampTargetGraph.ReadCatalog(Catalog(
            T("Clean"), T("Restore", after: "Clean"), T("Compile", dependsOn: "Restore"), T("Sign"),
            T("Pack", dependsOn: "Sign,Compile"), T("Announce", triggeredBy: "Pack")))!;

        Assert.Empty(GraphParity.Compare(Nuke, tamp).Differences);
    }

    [Fact]
    public void A_Target_That_Did_Not_Come_Across_And_One_That_Was_Added_Are_Named()
    {
        var tamp = TampTargetGraph.ReadCatalog(Catalog(
            T("Clean", before: "Restore"), T("Restore"), T("Compile", dependsOn: "Restore"),
            T("Pack", dependsOn: "Compile", triggers: "Announce"), T("Announce"), T("Lint")))!;

        var parity = GraphParity.Compare(Nuke, tamp);

        Assert.Equal(
            ["Lint: extra-in-tamp", "Pack: edges dependsOn -Sign", "Sign: missing-in-tamp"],
            parity.Differences.Select(Describe));
    }

    [Fact]
    public void Edge_Differences_Are_Listed_Per_Target_And_Kind_In_Both_Directions()
    {
        var tamp = TampTargetGraph.ReadCatalog(Catalog(
            T("Clean"),                                              // lost: Before(Restore)
            T("Restore"),
            T("Compile", dependsOn: "Restore,Clean"),                // gained a dependency
            T("Sign"),
            T("Pack", dependsOn: "Compile,Sign", after: "Clean"),    // lost Triggers(Announce), gained an ordering
            T("Announce")))!;

        var parity = GraphParity.Compare(Nuke, tamp);

        Assert.Equal(
            ["Compile: edges dependsOn +Clean", "Pack: edges after +Clean; triggers -Announce", "Restore: edges after -Clean"],
            parity.Differences.Select(Describe));
    }

    [Fact]
    public void A_Target_Nuke_Only_Names_Is_Known_But_What_It_Had_Is_Not()
    {
        // Compile comes from a component: the NUKE source depends on it but never declares it.
        var nuke = new NukeTargetGraph
        {
            Targets = [new NukeTarget { Name = "Pack", DependsOn = ["Compile"] }, new NukeTarget { Name = "Sign", DependentFor = ["Publish"] }],
            InheritedFrom = ["ICompile"],
        };

        var withBoth = TampTargetGraph.ReadCatalog(Catalog(
            T("Restore"), T("Compile", dependsOn: "Restore"), T("Pack", dependsOn: "Compile"), T("Sign"), T("Publish", dependsOn: "Pack")))!;
        var parity = GraphParity.Compare(nuke, withBoth);
        // Compile is not "extra", and its own dependency on Restore is not an extra edge: NUKE's were never read.
        // Restore is extra as far as the source says, and the caveat says why that may not be a difference.
        // Publish did not get the dependency Sign gave it.
        Assert.Equal(["Publish: edges dependsOn -Sign", "Restore: extra-in-tamp"], parity.Differences.Select(Describe));
        Assert.Contains("ICompile", Assert.Single(parity.Caveats), StringComparison.Ordinal);

        var without = TampTargetGraph.ReadCatalog(Catalog(T("Pack"), T("Sign")))!;
        Assert.Equal(
            ["Compile: missing-in-tamp", "Pack: edges dependsOn -Compile", "Publish: missing-in-tamp"],
            GraphParity.Compare(nuke, without).Differences.Select(Describe));
    }

    [Fact]
    public void Edges_That_Could_Not_Be_Read_Are_A_Caveat_On_The_Target()
    {
        var nuke = new NukeTargetGraph { Targets = [new NukeTarget { Name = "Pack", Unresolved = [".DependsOn<ICompile>()"] }] };

        var parity = GraphParity.Compare(nuke, TampTargetGraph.ReadCatalog(Catalog(T("Pack", dependsOn: "Compile"), T("Compile")))!);

        Assert.Equal(["Compile: extra-in-tamp", "Pack: edges dependsOn +Compile"], parity.Differences.Select(Describe));
        var caveat = Assert.Single(parity.Caveats);
        Assert.Contains("NUKE target Pack", caveat, StringComparison.Ordinal);
        Assert.Contains(".DependsOn<ICompile>()", caveat, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ reading Tamp's catalog

    [Fact]
    public void The_Catalog_Is_Read_Out_Of_Whatever_Else_The_Build_Printed()
    {
        var output = "::add-mask::hunter2\nwarning: something\n{ not json at all\n{\"note\":\"an object, not the catalog\"}\n"
            + Catalog(T("Compile"), T("Pack", dependsOn: "Compile")) + "\ntrailing line\n";

        var graph = TampTargetGraph.ReadCatalog(output);

        Assert.NotNull(graph);
        Assert.Equal(["Compile", "Pack"], graph.Targets.Select(t => t.Name));
        Assert.Equal(["Compile"], graph.Targets[1].DependsOn);
    }

    [Theory]
    [InlineData("")]
    [InlineData("error CS0103: The name 'x' does not exist\n")]
    [InlineData("{\"targets\":\"none\"}")]
    [InlineData("  {\"targets\":[]}")] // the catalog starts a line
    public void Output_With_No_Catalog_Reads_As_None(string output) => Assert.Null(TampTargetGraph.ReadCatalog(output));

    // ------------------------------------------------------------------ helpers

    private static NukeTargetGraph Extract(string source)
    {
        var graph = new NukeMigrator(Mapping).Migrate([new SourceFile("build/Build.cs", source)]).Report.NukeGraph;
        Assert.NotNull(graph);
        return graph;
    }

    internal static string Edges(NukeTargetGraph graph, string name)
    {
        var t = graph.Targets.Single(x => x.Name == name);
        var parts = new List<string>();
        Add("dependsOn", t.DependsOn);
        Add("dependentFor", t.DependentFor);
        Add("before", t.Before);
        Add("after", t.After);
        Add("triggers", t.Triggers);
        Add("triggeredBy", t.TriggeredBy);
        return (t.Name + ": " + string.Join(' ', parts)).TrimEnd();

        void Add(string kind, IReadOnlyList<string> names)
        {
            if (names.Count > 0) parts.Add($"{kind}={string.Join(',', names)}");
        }
    }

    /// <summary>A graph as text, for comparing two of them: records compare their lists by reference.</summary>
    internal static string Describe(NukeTargetGraph graph) =>
        string.Join('\n', graph.Targets.Select(t => $"{Edges(graph, t.Name)} @{t.File}:{t.Line} ?{string.Join('|', t.Unresolved)}"))
        + "\ninherited: " + string.Join(',', graph.InheritedFrom);

    internal static string Describe(TargetDifference d) =>
        d.Kind != ParityKind.Edges
            ? $"{d.Target}: {d.Kind}"
            : $"{d.Target}: edges " + string.Join("; ", d.Edges!.Select(e =>
                (e.Edge + " " + string.Join(' ', e.MissingInTamp.Select(m => "-" + m).Concat(e.ExtraInTamp.Select(x => "+" + x)))).TrimEnd()));

    private static string Normalise(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);

    private NukeTargetGraph? ReadGraph() => NukeTargetGraph.Read(File.ReadAllText(Path.Combine(_root, "tamp-migration.json")));

    private void Write(string buildCs)
    {
        var build = Directory.CreateDirectory(Path.Combine(_root, "build")).FullName;
        File.WriteAllText(Path.Combine(build, "_build.csproj"), BuildScaffolderTests.NukeCsproj);
        File.WriteAllText(Path.Combine(build, "Build.cs"), buildCs);
    }

    /// <summary>None of these runs passes <c>--verify</c>, so nothing is compiled.</summary>
    private sealed class NoCompile : IBuildCompiler
    {
        public CompileResult Compile(string projectPath, TimeSpan timeout) => throw new InvalidOperationException("not expected to compile");
    }
}
