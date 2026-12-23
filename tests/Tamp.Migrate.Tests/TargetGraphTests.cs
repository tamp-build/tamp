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
        // A name given twice is one edge. NUKE's Try* forms declare theirs only if the component is there.
        Assert.Equal("D: dependsOn=A,C", Edges(graph, "D"));
        Assert.Equal([new OptionalEdge("dependsOn", "Test"), new OptionalEdge("after", "A")], graph.Targets.Single(t => t.Name == "D").Optional);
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

    /// <summary>NUKE runs the override, so the edges are its own; `.Base()` is how it adds those of what it overrides.</summary>
    [Theory]
    [InlineData("_.DependsOn(Clean)", "Compile: dependsOn=Clean", "")]
    [InlineData("_.Base().DependsOn(Clean)", "Compile: dependsOn=Clean,Restore after=Clean", "")]
    [InlineData("_.Inherit<IOther>()", "Compile:", ".Inherit<IOther>()")]
    public void An_Overridden_Target_Has_The_Edges_Of_The_Override(string chain, string edges, string unresolved)
    {
        var graph = Extract($$"""
            using Nuke.Common;
            abstract class Root : NukeBuild
            {
                protected virtual Target Compile => _ => _.After(Clean);
            }
            abstract class Shared : Root
            {
                protected Target Clean => _ => _;
                protected Target Restore => _ => _;
                protected override Target Compile => _ => _.Base().DependsOn(Restore);
            }
            class Build : Shared
            {
                protected override Target Compile => _ => {{chain}};
            }
            """);

        Assert.Equal(edges, Edges(graph, "Compile"));
        var compile = graph.Targets.Single(t => t.Name == "Compile");
        Assert.Equal(unresolved.Length == 0 ? [] : [unresolved], compile.Unresolved);
        Assert.Equal(14, compile.Line);
    }

    [Fact]
    public void The_Base_Of_A_Components_Target_Is_Not_In_The_Source()
    {
        var graph = Extract("using Nuke.Common;\nclass Build : NukeBuild, ICompile { Target Compile => _ => _.Base(); }\n");

        Assert.Equal([".Base()"], Assert.Single(graph.Targets).Unresolved);
    }

    [Fact]
    public void A_Target_On_An_Interface_The_Build_Does_Not_Implement_Is_Not_In_The_Graph()
    {
        var graph = Extract("""
            using Nuke.Common;
            interface IUnused : INukeBuild { Target Sign => _ => _; }
            interface IUsed : INukeBuild { Target Lint => _ => _; }
            class Build : NukeBuild, IUsed { Target Compile => _ => _; }
            """);

        Assert.Equal(["Lint", "Compile"], graph.Targets.Select(t => t.Name));
    }

    /// <summary>
    /// The branch NUKE compiled depends on symbols the syntax doesn't have. Neither the skipped branch nor the one
    /// that was read can be vouched for, so each outermost region is a gap, whatever is in it.
    /// </summary>
    [Fact]
    public void Every_Conditional_Region_Is_Recorded_As_A_Gap()
    {
        var graph = Extract("""
            using Nuke.Common;
            #if NET10_0
            using System.Threading;
            #endif
            class Build : NukeBuild
            {
                Target Restore => _ => _;
                Target Compile => _ => _
            #if NET10_0_OR_GREATER
                    .DependsOn(Restore)
            #endif
                    ;
            #if NET10_0_OR_GREATER
            #if DEBUG
                Target Pack => _ => _.DependsOn(Compile);
            #endif
            #endif
            }
            """);

        Assert.Equal(["build/Build.cs:13 is conditional (#if NET10_0_OR_GREATER)", "build/Build.cs:2 is conditional (#if NET10_0)", "build/Build.cs:9 is conditional (#if NET10_0_OR_GREATER)"],
            graph.Gaps.Select(g => g[..g.IndexOf(',')]));
        AssertNotAMatch(graph);
    }

    // ------------------------------------------------------------------ closed world: what it can't vouch for is a gap

    // The same targets and edges on Tamp's side as were read from the NUKE source: what was lost shows in neither.
    private static GraphParity AgainstItself(NukeTargetGraph graph) => GraphParity.Compare(graph, new TampTargetGraph { Targets = graph.Targets
        .Select(t => new TampTarget { Name = t.Name, DependsOn = t.DependsOn, OrderBefore = t.Before, OrderAfter = t.After, Triggers = t.Triggers, TriggeredBy = t.TriggeredBy }).ToList() });

    private static NukeTargetGraph? ReadBack(NukeTargetGraph graph)
    {
        var report = new NukeMigrator(Mapping).Migrate([]).Report;
        report.NukeGraph = graph;
        return NukeTargetGraph.Read(report.ToJson());
    }

    private static void AssertNotAMatch(NukeTargetGraph graph)
    {
        var parity = AgainstItself(graph);
        Assert.Empty(parity.Differences);
        Assert.Equal(ParityStatus.MatchWithGaps, parity.Status);
        Assert.NotEmpty(parity.Caveats);
        // And it survives the report.
        var read = ReadBack(graph);
        Assert.Equal(parity.Caveats, AgainstItself(read!).Caveats);
    }

    /// <summary>Control: everything here is recognised, so there is nothing to warn of. Without it the cases below would prove nothing.</summary>
    [Fact]
    public void A_Build_Made_Of_Known_Parts_Is_A_Plain_Match()
    {
        var graph = Extract("""
            using System;
            using Nuke.Common;
            using static Nuke.Common.Tools.DotNet.DotNetTasks;
            interface ILint : INukeBuild { Target Lint => _ => _.TryBefore<ILint>(x => x.Lint); }
            [GitHubActions("ci")]
            [ShutdownDotNetAfterServerBuildAttribute]
            class Build : NukeBuild, ILint
            {
                public static int Main() => Execute<Build>(x => x.Pack);
                [Parameter] readonly string Configuration;
                Target Compile => _ => _.Description("d").Unlisted().Requires(() => Configuration).Executes(() => DotNetBuild(_ => _.SetX(1)));
                Target Pack => _ => _.DependsOn(Compile).OnlyWhenStatic(() => IsLocalBuild).Produces("*.nupkg").Partition(2).ProceedAfterFailure().Executes(() => { });
            }
            """.Replace(".TryBefore<ILint>(x => x.Lint)", "", StringComparison.Ordinal));

        Assert.Empty(graph.Gaps);
        Assert.Equal(ParityStatus.Match, AgainstItself(graph).Status);
        Assert.Empty(AgainstItself(ReadBack(graph)!).Caveats);
    }

    [Theory]
    // A component behind an interface of the build's own; under a condition; an edge through an extension method.
    [InlineData("interface IMyPack : IPack { } class Build : NukeBuild, IMyPack { Target A => _ => _; }", "IPack")]
    [InlineData("class Build : NukeBuild\n#if CI\n, IPack\n#endif\n{ Target A => _ => _; }", "is conditional (#if CI)")]
    [InlineData("static class X { public static ITargetDefinition AfterClean(this ITargetDefinition d) => d.DependsOn<Build>(x => x.B); } class Build : NukeBuild { Target B => _ => _; Target A => _ => _.AfterClean(); }", ".AfterClean()")]
    // Several levels up, and through a base class.
    [InlineData("interface I1 : I2 { } interface I2 : I3, INukeBuild { } interface I3 : ICompile { } abstract class Base : NukeBuild, I1 { } class Build : Base { Target A => _ => _; }", "ICompile")]
    // Names that only look resolved: another namespace, a generic of the same name, an alias.
    [InlineData("interface IPack { } class Build : NukeBuild, Acme.IPack { Target A => _ => _; }", "Acme.IPack")]
    [InlineData("interface IPack { } class Build : NukeBuild, IPack<Build> { Target A => _ => _; }", "IPack<Build>")]
    [InlineData("using IMine = Acme.IPack; interface IMine { } class Build : NukeBuild, IMine { Target A => _ => _; }", "IMine")]
    // An extension method that has the name of one of NUKE's, and an unknown call in the middle of a chain.
    [InlineData("static class X { public static ITargetDefinition Description(this ITargetDefinition d, int i) => d.DependsOn(\"B\"); } class Build : NukeBuild { Target B => _ => _; Target A => _ => _.Description(1); }", ".Description(1)")]
    [InlineData("class Build : NukeBuild { Target B => _ => _; Target A => _ => _.Description(\"d\").Standard<B>(3).Executes(() => { }); }", ".Standard<B>(3)")]
    // The definition handed to something else, a chain that isn't on it, a statement body, a property on the chain.
    [InlineData("class Build : NukeBuild { Target B => _ => _; Target A => _ => _.Description(With(_)); static string With(ITargetDefinition d) { d.DependsOn(\"B\"); return \"\"; } }", "not written as a fluent chain")]
    [InlineData("class Build : NukeBuild { Target B => _ => _; Target A => d => Common(d).Unlisted(); }", "not written as a fluent chain")]
    [InlineData("class Build : NukeBuild { Target B => _ => _; Target A => _ => { return _.DependsOn(B); }; }", "not written as a fluent chain")]
    [InlineData("class Build : NukeBuild { Target B => _ => _; Target A => _ => _.Defaults.Unlisted(); }", "not written as a fluent chain")]
    [InlineData("class Build : NukeBuild { Target A { get; } = _ => _; }", "not written as a fluent chain")]
    // An edge that names something else than a target, a target under another type name, an attribute that rewires.
    [InlineData("class Build : NukeBuild { Target[] First => new[] { B }; Target B => _ => _; Target A => _ => _.DependsOn(First); }", ".DependsOn(First)")]
    [InlineData("using T = Nuke.Common.Target; class Build : NukeBuild { T B => _ => _; Target A => _ => _; }", "Build.B is declared as T")]
    [InlineData("[EverythingDependsOnClean] class Build : NukeBuild { Target A => _ => _; }", "[EverythingDependsOnClean]")]
    [InlineData("class GitHubActionsAttribute : System.Attribute { } [GitHubActions] class Build : NukeBuild { Target A => _ => _; }", "[GitHubActions]")]
    // Which build it was.
    [InlineData("class Build : NukeBuild { Target A => _ => _; } class Other : NukeBuild { Target B => _ => _; }", "more than one build class (Build, Other)")]
    public void Anything_The_Extraction_Does_Not_Recognise_Is_A_Gap(string source, string named)
    {
        var graph = Extract(source.StartsWith("using ", StringComparison.Ordinal) ? source : "using Nuke.Common;\n" + source);

        AssertNotAMatch(graph);
        Assert.Contains(AgainstItself(graph).Caveats, c => c.Contains(named, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("<ItemGroup><Compile Include=\"../shared/*.cs\" /></ItemGroup>", "<Compile>")]
    [InlineData("<Import Project=\"../eng/build.props\" />", "<Import>")]
    [InlineData("<Target Name=\"Generate\" BeforeTargets=\"CoreCompile\" />", "<Target>")]
    [InlineData("<Choose><When Condition=\"true\" /></Choose>", "<Choose>")]
    [InlineData("<ItemGroup><Analyzer Include=\"gen.dll\" /></ItemGroup>", "<Analyzer>")]
    [InlineData("<ItemGroup><Using Include=\"Acme.IPack\" Alias=\"IMine\" /></ItemGroup>", "<Using>")]
    [InlineData("<PropertyGroup><EnableDefaultCompileItems>false</EnableDefaultCompileItems></PropertyGroup>", "<EnableDefaultCompileItems>")]
    public void A_Project_That_Can_Change_What_Is_Compiled_Is_A_Gap(string element, string named)
    {
        const string source = "using Nuke.Common;\nclass Build : NukeBuild { Target A => _ => _; }\n";
        var project = NukeProject.Replace("</Project>", element + "</Project>", StringComparison.Ordinal);

        foreach (var graph in new[] { Extract(source, project), Extract(source, NukeProject, props: "<Project>" + element + "</Project>") })
        {
            AssertNotAMatch(graph);
            Assert.Contains(named, Assert.Single(graph.Gaps), StringComparison.Ordinal);
        }
        Assert.Empty(Extract(source).Gaps);
    }

    [Fact]
    public void A_Partial_Build_Is_Whole_Only_When_No_Package_Could_Generate_A_Part_Of_It()
    {
        const string source = "using Nuke.Common;\npartial class Build : NukeBuild { Target A => _ => _; }\n";
        Assert.Empty(Extract(source).Gaps);

        var graph = Extract(source, NukeProject.Replace("</Project>", "<ItemGroup><PackageReference Include=\"Acme.Generators\" Version=\"1.0.0\" /></ItemGroup></Project>", StringComparison.Ordinal));
        Assert.Contains("Acme.Generators", Assert.Single(graph.Gaps), StringComparison.Ordinal);
        AssertNotAMatch(graph);
    }

    [Fact]
    public void A_Build_Project_That_Was_Not_Read_Is_A_Gap()
    {
        var graph = new NukeMigrator(Mapping).Migrate([new SourceFile("build/Build.cs", "using Nuke.Common;\nclass Build : NukeBuild { Target A => _ => _; }\n")]).Report.NukeGraph!;

        Assert.Contains("was not read", Assert.Single(graph.Gaps), StringComparison.Ordinal);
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
        // And what did not make sense is not passed over in silence.
        Assert.Contains("another version", Assert.Single(read.Gaps), StringComparison.Ordinal);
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

    /// <summary>
    /// A merge conflict in the report, then an agent's next compile_diagnostics: the run stops with the file as it
    /// was, because the NUKE graph in it can't be made again. The same for a real migration, before it rewrites.
    /// </summary>
    [Theory]
    [InlineData("<<<<<<< HEAD\n=======\n>>>>>>> other\n{\"nukeGraph\":{\"targets\":[]}}", "--dry-run")]
    [InlineData("{\"nukeGraph\":{\"targets\":[{\"name\":\"\\ud800\"}]}}", "--dry-run")]
    [InlineData("", "--allow-dirty")]
    public void A_Report_That_Cannot_Be_Read_Stops_The_Run_And_Is_Not_Overwritten(string damaged, string flag)
    {
        Write(TwoTargets);
        var report = Path.Combine(_root, "tamp-migration.json");
        File.WriteAllText(report, damaged);

        var exit = Program.Run(["nuke", "--root", _root, flag, "--verify"], new NoCompile());

        Assert.Equal(MigrateExitCodes.Report, exit);
        Assert.Equal(damaged, File.ReadAllText(report));
        Assert.Equal(TwoTargets, File.ReadAllText(Path.Combine(_root, "build", "Build.cs")));
        Assert.False(File.Exists(Path.Combine(_root, "tamp-migration.md")));
    }

    /// <summary>Written beside it and renamed: when the new report can't go in, the old one is whole and nothing is left over.</summary>
    [Fact]
    public void A_Report_Is_Replaced_Whole_Or_Not_At_All()
    {
        Write(TwoTargets);
        Assert.Equal(MigrateExitCodes.Success, Program.Run(["nuke", "--root", _root, "--dry-run"], new NoCompile()));
        var report = Path.Combine(_root, "tamp-migration.json");
        var recorded = File.ReadAllText(report);
        File.Delete(Path.Combine(_root, "tamp-migration.md"));
        Directory.CreateDirectory(Path.Combine(_root, "tamp-migration.md")); // a directory can't be renamed over

        Assert.Equal(MigrateExitCodes.Report, Program.Run(["nuke", "--root", _root, "--dry-run"], new NoCompile()));

        Assert.Equal(recorded, File.ReadAllText(report));
        Assert.Empty(Directory.EnumerateFiles(_root, "*.tmp"));
    }

    /// <summary>A full disk, or a run that is stopped, halfway through the write: the old report is still whole.</summary>
    [Fact]
    public void A_Write_That_Fails_Halfway_Leaves_The_Old_Report()
    {
        var report = Path.Combine(_root, "tamp-migration.json");
        File.WriteAllText(report, "old");

        Assert.Throws<IOException>(() => ReportWriter.ReplaceAll([(report, path =>
        {
            File.WriteAllText(path, "ha");
            throw new IOException("disk full");
        })]));

        Assert.Equal("old", File.ReadAllText(report));
        Assert.Empty(Directory.EnumerateFiles(_root, "*.tmp"));
    }

    /// <summary>The two files are one report: when the second can't be replaced, the first is what it was, or not there if it was not.</summary>
    [Theory]
    [InlineData("old")]
    [InlineData(null)]
    public void A_Second_File_That_Cannot_Be_Replaced_Puts_The_First_Back(string? before)
    {
        var json = Path.Combine(_root, "tamp-migration.json");
        var markdown = Path.Combine(_root, "tamp-migration.md");
        if (before is not null) File.WriteAllText(json, before);
        Directory.CreateDirectory(markdown); // appears between the check and the write

        var thrown = Assert.Throws<IOException>(() => ReportWriter.ReplaceAll([(json, p => File.WriteAllText(p, "new")), (markdown, p => File.WriteAllText(p, "new"))]));

        Assert.Contains("tamp-migration.md could not be written", thrown.Message, StringComparison.Ordinal);
        Assert.Contains("are as they were", thrown.Message, StringComparison.Ordinal);
        Assert.Equal(before, File.Exists(json) ? File.ReadAllText(json) : null);
        Assert.Empty(Directory.EnumerateFiles(_root, "*.tmp"));
    }

    /// <summary>Found before anything is rewritten: a real migration must not change the source and then have nowhere to say so.</summary>
    [Theory]
    [InlineData("tamp-migration.json", "--allow-dirty")]
    [InlineData("tamp-migration.md", "--allow-dirty")]
    [InlineData("tamp-migration.md", "--dry-run")]
    public void A_Report_File_That_Cannot_Be_Replaced_Stops_The_Run_Before_It_Changes_Anything(string name, string flag)
    {
        Write(TwoTargets);
        var json = Path.Combine(_root, "tamp-migration.json");
        File.WriteAllText(json, "{\"verify\":{\"status\":\"clean\"}}");
        var project = File.ReadAllText(Path.Combine(_root, "build", "_build.csproj"));
        var path = Path.Combine(_root, name);
        FileStream? held = null;
        try
        {
            // Read-only stops an open for writing on every OS (the CI user is not root); held as well, for one who is.
            if (!File.Exists(path)) File.WriteAllText(path, "{}");
            held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            File.SetAttributes(path, FileAttributes.ReadOnly);

            Assert.Equal(MigrateExitCodes.Report, Program.Run(["nuke", "--root", _root, flag, "--verify"], new NoCompile()));
        }
        finally
        {
            held?.Dispose();
            File.SetAttributes(path, FileAttributes.Normal);
        }

        Assert.Equal(TwoTargets, File.ReadAllText(Path.Combine(_root, "build", "Build.cs")));
        Assert.Equal(project, File.ReadAllText(Path.Combine(_root, "build", "_build.csproj")));
        Assert.Equal("{\"verify\":{\"status\":\"clean\"}}", File.ReadAllText(json));
        Assert.Empty(Directory.EnumerateFiles(_root, "*.tmp"));
    }

    /// <summary>A failure halfway through the rewrite: which files are already Tamp's, and which one stopped it.</summary>
    [Fact]
    public void A_Rewrite_That_Fails_Halfway_Names_What_It_Had_Changed()
    {
        Write(TwoTargets);
        var build = Path.Combine(_root, "build");
        // After Build.cs in the order they are written.
        var second = Path.Combine(build, "Extra.cs");
        File.WriteAllText(second, "using Nuke.Common;\nabstract class Extra : NukeBuild { }\n");
        FileStream held = new(second, FileMode.Open, FileAccess.Read, FileShare.Read);
        File.SetAttributes(second, FileAttributes.ReadOnly);
        var (exit, said) = (0, "");
        try { said = Said(() => exit = Program.Run(["nuke", "--root", _root, "--allow-dirty"], new NoCompile())); }
        finally
        {
            held.Dispose();
            File.SetAttributes(second, FileAttributes.Normal);
        }

        Assert.Equal(MigrateExitCodes.Report, exit);
        Assert.Contains("build/Extra.cs could not be written", said, StringComparison.Ordinal);
        Assert.Contains("already been changed: build/Build.cs", said, StringComparison.Ordinal);
        Assert.Contains("No report was written", said, StringComparison.Ordinal);
        Assert.Contains("TampBuild", File.ReadAllText(Path.Combine(build, "Build.cs")), StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_root, "tamp-migration.json")));
    }

    /// <summary>The compile is over and its result can't be saved: the report from before it stands, and that is what is said.</summary>
    [Fact]
    public void A_Verify_Result_That_Cannot_Be_Saved_Is_Said_To_Be_Lost()
    {
        Write(TwoTargets);
        var (exit, said) = (0, "");

        said = Said(() => exit = Program.Run(["nuke", "--root", _root, "--allow-dirty", "--verify"], new BlocksTheReport(_root)));

        Assert.Equal(MigrateExitCodes.Report, exit);
        Assert.Contains("written before the compile. It has no verify result", said, StringComparison.Ordinal);
        var json = File.ReadAllText(Path.Combine(_root, "tamp-migration.json"));
        Assert.NotNull(NukeTargetGraph.Read(json));
        Assert.Null(VerifyReport.Read(json));
    }

    private sealed class BlocksTheReport(string root) : IBuildCompiler
    {
        public CompileResult Compile(string projectPath, TimeSpan timeout)
        {
            File.Delete(Path.Combine(root, "tamp-migration.md"));
            Directory.CreateDirectory(Path.Combine(root, "tamp-migration.md"));
            return new CompileResult { Succeeded = true };
        }
    }

    // Standard error of a run, and of any test running beside this one: look for what is in it, not for what is not.
    private static string Said(Action run)
    {
        var before = Console.Error;
        var captured = new StringWriter(); // not disposed: another test may still hold it
        Console.SetError(captured);
        try { run(); }
        finally { Console.SetError(before); }
        return captured.ToString();
    }

    [Fact]
    public void What_A_Killed_Run_Left_Is_Not_A_Change_And_Is_Cleaned_Up_Once_Old()
    {
        var old = Path.Combine(_root, $"tamp-migration.json.{Guid.NewGuid():N}.tmp");
        var fresh = Path.Combine(_root, $"tamp-migration.md.{Guid.NewGuid():N}.tmp");
        var other = Path.Combine(_root, "tamp-migration.json.mine.tmp");
        Write(TwoTargets);
        foreach (var file in new[] { old, fresh, other }) File.WriteAllText(file, "half");
        foreach (var file in new[] { old, other }) File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-1));

        Assert.True(ReportWriter.IsTemporary("?? " + Path.GetFileName(old)));
        Assert.False(ReportWriter.IsTemporary("?? " + Path.GetFileName(other)));
        Assert.False(ReportWriter.IsTemporary(" M build/Build.cs"));
        Assert.Equal(MigrateExitCodes.Success, Program.Run(["nuke", "--root", _root, "--dry-run"], new NoCompile()));

        Assert.False(File.Exists(old));
        Assert.True(File.Exists(fresh)); // another run may be writing it
        Assert.True(File.Exists(other)); // not a name this tool makes
    }

    [Theory]
    [InlineData("tamp-migration.json")]
    [InlineData("tamp-migration.md")]
    public void Nothing_Is_Written_Through_A_Link_Out_Of_The_Repository(string name)
    {
        var outside = Path.Combine(_root, "outside.txt");
        var repository = Directory.CreateDirectory(Path.Combine(_root, "repository")).FullName;
        File.WriteAllText(outside, "{}");
        try { File.CreateSymbolicLink(Path.Combine(repository, name), outside); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; } // this account may not make one
        var build = Directory.CreateDirectory(Path.Combine(repository, "build")).FullName;
        File.WriteAllText(Path.Combine(build, "Build.cs"), TwoTargets);

        var exit = Program.Run(["nuke", "--root", repository, "--allow-dirty"], new NoCompile());

        Assert.Equal(MigrateExitCodes.Report, exit);
        Assert.Equal("{}", File.ReadAllText(outside));
        Assert.Equal(TwoTargets, File.ReadAllText(Path.Combine(build, "Build.cs"))); // stopped before the rewrite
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
        Assert.Equal(ParityStatus.Different, parity.Status);

        var without = TampTargetGraph.ReadCatalog(Catalog(T("Pack"), T("Sign")))!;
        Assert.Equal(
            ["Compile: missing-in-tamp", "Pack: edges dependsOn -Compile", "Publish: missing-in-tamp"],
            GraphParity.Compare(nuke, without).Differences.Select(Describe));
    }

    /// <summary>The build may never have had the component: its absence is not a difference, and not a clean match.</summary>
    [Fact]
    public void A_Conditional_Edge_That_Is_Missing_Is_A_Caveat_And_One_That_Is_There_Is_Nothing()
    {
        var nuke = Extract("using Nuke.Common;\nclass Build : NukeBuild { Target Compile => _ => _.TryDependsOn<IRestore>(x => x.Restore); }\n");

        var without = GraphParity.Compare(nuke, TampTargetGraph.ReadCatalog(Catalog(T("Compile")))!);
        Assert.Empty(without.Differences);
        Assert.Equal(ParityStatus.MatchWithGaps, without.Status);
        Assert.Contains("Compile dependsOn Restore", Assert.Single(without.Caveats), StringComparison.Ordinal);

        var with = GraphParity.Compare(nuke, TampTargetGraph.ReadCatalog(Catalog(T("Compile", dependsOn: "Restore"), T("Restore")))!);
        Assert.Empty(with.Differences);
        Assert.Empty(with.Caveats);
        Assert.Equal(ParityStatus.Match, with.Status);
    }

    [Fact]
    public void A_Lost_Edge_Or_Component_Target_That_Was_Never_Read_Is_Not_A_Match()
    {
        var edge = Extract("using Nuke.Common;\nclass Build : NukeBuild { Target Compile => _ => _; Target Pack => _ => _.DependsOn(new Target[] { Compile }); }\n");
        var parity = GraphParity.Compare(edge, TampTargetGraph.ReadCatalog(Catalog(T("Compile"), T("Pack")))!);
        Assert.Empty(parity.Differences);
        Assert.Equal(ParityStatus.MatchWithGaps, parity.Status);

        var component = Extract("using Nuke.Common;\nclass Build : NukeBuild, ICompile { Target Hello => _ => _; }\n");
        parity = GraphParity.Compare(component, TampTargetGraph.ReadCatalog(Catalog(T("Hello")))!);
        Assert.Empty(parity.Differences);
        Assert.Equal(ParityStatus.MatchWithGaps, parity.Status);
        Assert.Contains("MISSING in Tamp is therefore not detected", Assert.Single(parity.Caveats), StringComparison.Ordinal);
    }

    [Fact]
    public void Half_A_Surrogate_Pair_In_A_Graph_Or_A_Catalog_Does_Not_Throw()
    {
        Assert.Equal(["B"], NukeTargetGraph.Read("""{"nukeGraph":{"targets":[{"name":"\ud800"},{"name":"B","dependsOn":["\ud800"]}]}}""")!.Targets.Select(t => t.Name));
        Assert.Equal(["B"], TampTargetGraph.ReadCatalog("""{"targets":[{"name":"\ud800"},{"name":"B"}]}""")!.Targets.Select(t => t.Name));
        Assert.Equal("", Assert.Single(VerifyReport.Read("""{"verify":{"status":"unflagged","diagnostics":[{"id":"CS1","message":"\ud800"}]}}""")!.Diagnostics).Message);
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

    private const string NukeProject = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net8.0</TargetFramework></PropertyGroup>
          <ItemGroup><PackageReference Include="Nuke.Common" Version="9.0.4" /></ItemGroup>
        </Project>
        """;

    private static NukeTargetGraph Extract(string source, string project = NukeProject, string? props = null)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal) { ["build/_build.csproj"] = project };
        if (props is not null) files["Directory.Build.props"] = props;
        var graph = new NukeMigrator(Mapping).Migrate([new SourceFile("build/Build.cs", source)], files.Keys, files.GetValueOrDefault).Report.NukeGraph;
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
        string.Join('\n', graph.Targets.Select(t => $"{Edges(graph, t.Name)} @{t.File}:{t.Line} ?{string.Join('|', t.Unresolved)} ~{string.Join('|', t.Optional)}"))
        + "\ninherited: " + string.Join(',', graph.InheritedFrom) + "\ngaps: " + string.Join('|', graph.Gaps);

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
