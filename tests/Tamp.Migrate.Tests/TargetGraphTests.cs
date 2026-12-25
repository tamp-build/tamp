using System.Text.Json;
using System.Text.RegularExpressions;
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
            abstract class BaseBuild : NukeBuild, IHazSolution { protected Target Restore => _ => _; }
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
    private static GraphParity AgainstItself(NukeTargetGraph graph) => GraphParity.Compare(graph, new TampTargetGraph { Defaults = graph.DefaultTargets ?? [], Targets = graph.Targets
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
    [InlineData("class Build : NukeBuild { Target A => _ => _; } class Other : NukeBuild { Target B => _ => _; static int Go() => Start.Execute<int>(); }", "more than one build class (Build, Other)")]
    [InlineData("class Build : NukeBuild { Target A => _ => _; static int Main() => Run<Build>(); static int Run<T>() => Execute<T>(); }", "Execute<T> is called for T, which is not a class of the source")]
    [InlineData("class Build : NukeBuild { Target A => _ => _; static int Main() => Ci ? Execute<Build>(x => x.A) : Execute<Other>(x => x.B); } class Other : NukeBuild { Target B => _ => _; }", "several calls of Execute<T>")]
    [InlineData("class Build : NukeBuild { Target A => _ => _; } namespace Old { class Build { } }", "the source has more than one type of that name")]
    // An edge that names a property NUKE does not run, or one of two that hide each other.
    [InlineData("class Build : NukeBuild { Target A => _ => _.DependsOn(Clean); static Target Clean => _ => _; }", ".DependsOn(Clean)")]
    [InlineData("abstract class Shared : NukeBuild { protected Target Clean => _ => _; protected Target Test => _ => _.DependsOn(Clean); } class Build : Shared { new Target Clean => _ => _; Target A => _ => _; }", ".DependsOn(Clean)")]
    // NUKE 9.0.4 stops with an error on this.
    [InlineData("interface IMine : INukeBuild { Target Pack => _ => _; } class Build : NukeBuild, IMine { Target Pack => _ => _; }", "NUKE may not start with")]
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

        Assert.Contains(graph.Gaps, g => g.Contains("build project was not read", StringComparison.Ordinal));
        Assert.Contains(graph.Gaps, g => g.StartsWith("MSBuild was not asked", StringComparison.Ordinal));
    }

    /// <summary>A generator project of the repository's own, or a project that hands on the generators of its packages.</summary>
    [Theory]
    [InlineData("<ProjectReference Include=\"../gen/Gen.csproj\" OutputItemType=\"Analyzer\" ReferenceOutputAssembly=\"false\" />")]
    [InlineData("<ProjectReference Include=\"../gen/Gen.csproj\"><OutputItemType>Analyzer</OutputItemType></ProjectReference>")]
    [InlineData("<ProjectReference Include=\"../shared/Shared.csproj\" />")]
    public void A_Partial_Build_That_References_A_Project_Is_Not_Known_To_Be_Whole(string reference)
    {
        const string source = "using Nuke.Common;\npartial class Build : NukeBuild { Target A => _ => _; }\n";
        var items = "<ItemGroup>" + reference + "</ItemGroup></Project>";

        foreach (var graph in new[] { Extract(source, NukeProject.Replace("</Project>", items, StringComparison.Ordinal)), Extract(source, props: "<Project>" + items) })
        {
            Assert.Contains("references a project, which could generate another part", Assert.Single(graph.Gaps), StringComparison.Ordinal);
            AssertNotAMatch(graph);
        }
        Assert.Empty(Extract(source.Replace("partial ", "", StringComparison.Ordinal), NukeProject.Replace("</Project>", items, StringComparison.Ordinal)).Gaps);
    }

    // ------------------------------------------------------------------ which properties NUKE runs

    /// <summary>NUKE runs the type argument of <c>Execute</c>. What derives from it, or stands beside it, is not in its graph.</summary>
    [Fact]
    public void The_Graph_Is_That_Of_The_Class_NUKE_Runs()
    {
        var graph = Extract("""
            using Nuke.Common;
            abstract class Shared : NukeBuild { protected Target Restore => _ => _; }
            class Build : Shared
            {
                static int Main() => Execute<Build>(x => x.Compile);
                Target Compile => _ => _.DependsOn(Restore);
                public virtual Target Publish => _ => _.DependsOn(Compile);
            }
            interface ISign : INukeBuild { Target Sign => _ => _; }
            [Rewires]
            class LocalBuild : Build, ISign, IPack { public override Target Publish => _ => _; Target Try => _ => _; }
            class OtherBuild : NukeBuild { Target Other => _ => _; }
            """);

        Assert.Equal(["Restore", "Compile", "Publish"], graph.Targets.Select(t => t.Name));
        Assert.Equal("Publish: dependsOn=Compile", Edges(graph, "Publish"));
        Assert.Equal(["Compile"], graph.DefaultTargets);
        Assert.Empty(graph.InheritedFrom);
        Assert.Equal(ParityStatus.Match, AgainstItself(graph).Status);
    }

    /// <summary>Each row is what the <c>--help</c> of NUKE 9.0.4 lists for the same source.</summary>
    [Theory]
    [InlineData("", "Own", "abstract class Shared : NukeBuild { MOD Target Base => _ => _; } class Build : Shared { MOD Target Own => _ => _; }")]
    [InlineData("private", "Own", "abstract class Shared : NukeBuild { MOD Target Base => _ => _; } class Build : Shared { MOD Target Own => _ => _; }")]
    [InlineData("static", "", "abstract class Shared : NukeBuild { MOD Target Base => _ => _; } class Build : Shared { MOD Target Own => _ => _; }")]
    [InlineData("public static", "", "abstract class Shared : NukeBuild { MOD Target Base => _ => _; } class Build : Shared { MOD Target Own => _ => _; }")]
    [InlineData("public", "Base,Own", "abstract class Shared : NukeBuild { MOD Target Base => _ => _; } class Build : Shared { MOD Target Own => _ => _; }")]
    [InlineData("internal", "Base,Own", "abstract class Shared : NukeBuild { MOD Target Base => _ => _; } class Build : Shared { MOD Target Own => _ => _; }")]
    [InlineData("protected", "Base,Own", "abstract class Shared : NukeBuild { MOD Target Base => _ => _; } class Build : Shared { MOD Target Own => _ => _; }")]
    [InlineData("protected internal", "Base,Own", "abstract class Shared : NukeBuild { MOD Target Base => _ => _; } class Build : Shared { MOD Target Own => _ => _; }")]
    [InlineData("private protected", "Base,Own", "abstract class Shared : NukeBuild { MOD Target Base => _ => _; } class Build : Shared { MOD Target Own => _ => _; }")]
    [InlineData("", "Own", "abstract class Root : NukeBuild { MOD Target Base => _ => _; } abstract class Shared : Root { } class Build : Shared { MOD Target Own => _ => _; }")]
    [InlineData("", "Pack", "interface IMine : INukeBuild { MOD Target Pack => _ => _; } class Build : NukeBuild, IMine { }")]
    [InlineData("private", "Pack", "interface IMine : INukeBuild { MOD Target Pack => _ => _; } class Build : NukeBuild, IMine { }")]
    [InlineData("internal", "Pack", "interface IMine : INukeBuild { MOD Target Pack => _ => _; } class Build : NukeBuild, IMine { }")]
    [InlineData("protected", "Pack", "interface IMine : INukeBuild { MOD Target Pack => _ => _; } class Build : NukeBuild, IMine { }")]
    [InlineData("static", "", "interface IMine : INukeBuild { MOD Target Pack => _ => _; } class Build : NukeBuild, IMine { }")]
    // Which one it is, when several have the name: the row's is the one that depends on Yes.
    [InlineData("public", "Pack>Yes", "interface IMine : INukeBuild { Target Pack => _ => _; } class Build : NukeBuild, IMine { MOD Target Pack => _ => _.DependsOn(Yes); }")]
    [InlineData("", "Pack>Yes", "interface IMine : INukeBuild { Target Pack => _ => _; } class Build : NukeBuild, IMine { Target IMine.Pack => _ => _.DependsOn(Yes); }")]
    [InlineData("", "Pack>Yes", "interface IMine : INukeBuild { Target Pack { get; } } abstract class Shared : NukeBuild, IMine { Target IMine.Pack => _ => _.DependsOn(Yes); } class Build : Shared { }")]
    [InlineData("", "Pack>Yes", "interface IMine : INukeBuild { Target Pack => _ => _; } interface IMore : IMine { Target IMine.Pack => _ => _.DependsOn(Yes); } class Build : NukeBuild, IMore { }")]
    [InlineData("new", "Pack>Yes", "interface IMine : INukeBuild { Target Pack => _ => _; } interface IMore : IMine { MOD Target Pack => _ => _.DependsOn(Yes); } class Build : NukeBuild, IMore { }")]
    [InlineData("public", "Pack>Yes", "interface IMine : INukeBuild { Target Pack => _ => _; } abstract class Shared : NukeBuild { MOD Target Pack => _ => _.DependsOn(Yes); } class Build : Shared, IMine { }")]
    [InlineData("new", "Pack>Yes", "abstract class Shared : NukeBuild { protected Target Pack => _ => _; } class Build : Shared { MOD Target Pack => _ => _.DependsOn(Yes); }")]
    [InlineData("", "Pack>Yes", "abstract class Shared : NukeBuild { MOD Target Pack => _ => _; } class Build : Shared { MOD Target Pack => _ => _.DependsOn(Yes); }")]
    [InlineData("new", "Pack>Yes", "abstract class Root : NukeBuild { protected Target Pack => _ => _.DependsOn(Yes); } abstract class Shared : Root { MOD Target Pack => _ => _; } class Build : Shared { }")]
    [InlineData("new public static", "Pack>Yes", "abstract class Shared : NukeBuild { public Target Pack => _ => _.DependsOn(Yes); } class Build : Shared { MOD Target Pack => _ => _; }")]
    [InlineData("new", "Pack>Yes", "abstract class Shared : NukeBuild { public Target Pack => _ => _.DependsOn(Yes); } class Build : Shared { MOD string Pack => \"\"; }")]
    [InlineData("private", "Own", "abstract class Shared<T> : NukeBuild { MOD Target Base => _ => _; } class Build : Shared<Build> { MOD Target Own => _ => _; }")]
    [InlineData("protected", "Base,Own", "abstract class Shared<T> : NukeBuild where T : NukeBuild { MOD Target Base => _ => _; } class Build : Shared<Build> { MOD Target Own => _ => _; }")]
    [InlineData("", "Own,Pack", "interface IMine<T> : INukeBuild { MOD Target Pack => _ => _; } class Build : NukeBuild, IMine<string> { MOD Target Own => _ => _; }")]
    public void The_Targets_Are_The_Properties_Nuke_Lists(string modifiers, string listed, string source)
    {
        var graph = Extract("using Nuke.Common;\nclass Program { static int Main() => NukeBuild.Execute<Build>(); }\n" + source.Replace("MOD", modifiers, StringComparison.Ordinal));

        Assert.Equal(listed, string.Join(',', graph.Targets.Select(t => t.Name + string.Concat(t.DependsOn.Select(d => ">" + d))).Order(StringComparer.Ordinal)));
        Assert.Empty(graph.Gaps);
        Assert.All(graph.Targets, t => Assert.Empty(t.Unresolved));
    }

    // ------------------------------------------------------------------ which type a base is

    [Theory]
    // The name is in the source, and C# would not find it from there.
    [InlineData("namespace Legacy { interface IMine { } } class Build : NukeBuild, IMine { Target A => _ => _; }", "took members from IMine")]
    [InlineData("interface IMine<T> { } class Build : NukeBuild, IMine { Target A => _ => _; }", "took members from IMine")]
    [InlineData("static class Old { public interface IMine { } } class Build : NukeBuild, IMine { Target A => _ => _; }", "took members from IMine")]
    // It would, but it is also the name of a component, of another type, or in a scope behind one a package can add to.
    [InlineData("interface IPack { } class Build : NukeBuild, IPack { Target A => _ => _; }", "NUKE has a component of that name")]
    [InlineData("interface IHazLicense { } class Build : NukeBuild, IHazLicense { Target A => _ => _; }", "NUKE has a component of that name")]
    [InlineData("namespace Legacy { interface IMine { } } interface IMine { } class Build : NukeBuild, IMine { Target A => _ => _; }", "more than one type of that name")]
    [InlineData("interface IMine { } namespace Ci { class Build : NukeBuild, IMine { Target A => _ => _; } }", "a package could have one in Ci")]
    [InlineData("interface IMine { } namespace Ci { using Acme; class Build : NukeBuild, IMine { Target A => _ => _; } }", "in a namespace used there")]
    [InlineData("interface IMine { } class Outer { class Build : NukeBuild, IMine { Target A => _ => _; } }", "nested in another type")]
    [InlineData("interface IMine<T> { } namespace Ci { class Build : NukeBuild, IMine<int> { Target A => _ => _; } }", "a package could have one in Ci")]
    [InlineData("interface IMine<T> { Target M => _ => _; } class Build : NukeBuild, IMine<int>, IMine<string> { Target A => _ => _; }", "IMine<int> and IMine<string>")]
    [InlineData("namespace Legacy { class NukeBuild { } } class Build : NukeBuild { Target A => _ => _; }", "was taken for NUKE's")]
    [InlineData("delegate object Target(object o); class Build : NukeBuild { Target A => _ => _; }", "whether that is a target was not determined")]
    public void A_Base_That_Could_Be_Another_Type_Is_A_Gap(string source, string named)
    {
        var graph = Extract("using Nuke.Common;\n" + source);

        AssertNotAMatch(graph);
        Assert.Contains(AgainstItself(graph).Caveats, c => c.Contains(named, StringComparison.Ordinal));
    }

    /// <summary>Control: found by C#'s lookup, one candidate. Its targets are read.</summary>
    [Theory]
    [InlineData("interface IMine { Target M => _ => _; } class Build : NukeBuild, IMine { Target A => _ => _; }")]
    [InlineData("namespace Ci { interface IMine { Target M => _ => _; } class Build : NukeBuild, IMine { Target A => _ => _; } }")]
    [InlineData("namespace Ci { using Parts; class Build : NukeBuild, IMine { Target A => _ => _; } } namespace Parts { interface IMine { Target M => _ => _; } }")]
    [InlineData("namespace Parts { interface IMine { Target M => _ => _; } } class Build : NukeBuild, Parts.IMine { Target A => _ => _; }")]
    [InlineData("static class Parts { public interface IMine { Target M => _ => _; } } class Build : Nuke.Common.NukeBuild, global::Parts.IMine { Target A => _ => _; }")]
    // #300: a generic one is as much in the source as any other.
    [InlineData("abstract class BuildBase<T> : NukeBuild where T : NukeBuild { protected Target M => _ => _; } class Build : BuildBase<Build> { Target A => _ => _; }")]
    [InlineData("namespace Parts { abstract class BuildBase<T> : Nuke.Common.NukeBuild { protected Target M => _ => _; } } class Build : Parts.BuildBase<int> { Target A => _ => _; }")]
    [InlineData("interface IMine<T> { Target M => _ => _; } class Build : NukeBuild, IMine<string> { Target A => _ => _; }")]
    [InlineData("abstract class Root<T> : NukeBuild { public Target M => _ => _; } abstract class Shared<T> : Root<T> { } class Build : Shared<Build> { Target A => _ => _; }")]
    public void A_Base_Found_In_The_Source_Is_Part_Of_The_Build(string source)
    {
        var graph = Extract("using Nuke.Common;\n" + source);

        Assert.Equal(["A", "M"], graph.Targets.Select(t => t.Name).Order());
        Assert.Equal(ParityStatus.Match, AgainstItself(graph).Status);
    }

    /// <summary>C# reads all three as the same identifier.</summary>
    [Theory]
    [InlineData("@Target")]
    [InlineData("\\u0054arget")]
    [InlineData("Nuke.Common.@Target")]
    public void A_Target_Is_Found_However_Its_Type_Is_Spelled(string type)
    {
        var graph = Extract($"using Nuke.Common;\nclass Build : @NukeBuild {{ Target A => _ => _; {type} @B => _ => _.@DependsOn(@A); }}\n");

        Assert.Equal(["A", "B"], graph.Targets.Select(t => t.Name));
        Assert.Equal("B: dependsOn=A", Edges(graph, "B"));
        Assert.Empty(graph.Gaps);
    }

    /// <summary>C# 14's extension blocks, which this parser takes for something else: what is in them is not known.</summary>
    [Theory]
    [InlineData("static class X { extension(ITargetDefinition d) { public ITargetDefinition Description(string s, string t) => d.DependsOn<Build>(x => x.A); } }")]
    [InlineData("static class X { extension(ITargetDefinition d) { } }")]
    [InlineData("class X { int = ; }")]
    public void A_File_With_Syntax_That_Is_Not_Understood_Is_A_Gap(string code)
    {
        var graph = Extract("using Nuke.Common;\nclass Build : NukeBuild { Target A => _ => _; Target B => _ => _.Description(\"x\", \"A\"); }\n" + code + "\n");

        AssertNotAMatch(graph);
        Assert.Contains(graph.Gaps, g => g.StartsWith("build/Build.cs:3 is not C# that this tool can read", StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------ which files

    [Fact]
    public void The_Files_Read_Are_Held_Against_The_Ones_MSBuild_Says_Are_Compiled()
    {
        const string source = "using Nuke.Common;\nclass Build : NukeBuild { Target A => _ => _; }\n";
        string Gap(ProjectEvaluation evaluated)
        {
            var graph = Extract(source, evaluated: evaluated);
            AssertNotAMatch(graph);
            return Assert.Single(graph.Gaps);
        }

        Assert.Equal("The build project compiles files that were not read: (outside the repository), build/obj/…, shared/Extra.cs.",
            Gap(new ProjectEvaluation { Compiled = ["build/Build.cs", "shared/Extra.cs", "(outside the repository)", "build/obj/x/Gen.cs"] }));
        Assert.Equal("Files were read that the build project does not compile: build/Build.cs.", Gap(new ProjectEvaluation()));
        Assert.Contains("(exited 1)", Gap(new ProjectEvaluation { Problem = "exited 1" }), StringComparison.Ordinal);
        // An import the project redirects to is held to the same rules as one found by its name.
        Assert.Contains("eng/x.targets has a <Target>", Gap(new ProjectEvaluation { Compiled = ["build/Build.cs"], Imports = [("eng/x.targets", "<Project><Target Name=\"G\" /></Project>")] }), StringComparison.Ordinal);
    }

    [Fact]
    public void MSBuilds_Answer_Is_Read_And_Anything_Else_Is_No_Answer()
    {
        var project = Path.Combine(_root, "build", "_build.csproj");
        Directory.CreateDirectory(Path.Combine(_root, "build"));
        File.WriteAllText(Path.Combine(_root, "after.targets"), "<Project />");
        File.WriteAllText(project + ".user", "<Project/>");
        string Answer(string frameworks) => JsonSerializer.Serialize(new
        {
            Properties = new { TargetFrameworks = frameworks, DirectoryBuildPropsPath = "", DirectoryBuildTargetsPath = Path.Combine("..", "after.targets"), DirectoryPackagesPropsPath = Path.Combine(_root, "none.props") },
            Items = new { Compile = new[] { new { Identity = "Build.cs", FullPath = Path.Combine(_root, "build", "Build.cs") }, new { Identity = "x", FullPath = Path.Combine(Path.GetTempPath(), "elsewhere.cs") } } },
        });

        var read = ProjectEvaluation.Read(Answer(""), _root, project);
        Assert.Null(read.Problem);
        Assert.Equal(["build/Build.cs", "(outside the repository)"], read.Compiled);
        Assert.Equal([("after.targets", "<Project />"), ("build/_build.csproj.user", "<Project/>")], read.Imports);

        Assert.Contains("several target frameworks", ProjectEvaluation.Read(Answer("net10.0;net11.0"), _root, project).Problem, StringComparison.Ordinal);
        Assert.Contains("<TargetFrameworks> lists could not be read", ProjectEvaluation.Read(Answer("net 10"), _root, project).Problem, StringComparison.Ordinal);
        Assert.Null(ProjectEvaluation.Read(Answer("net10.0"), _root, project, "net10.0").Problem);
        foreach (var other in new[] { "", "a line\n" + Answer(""), "[]", "{}", "{\"Properties\":{},\"Items\":{}}" })
            Assert.Contains("could not be read", ProjectEvaluation.Read(other, _root, project).Problem, StringComparison.Ordinal);
    }

    /// <summary>#352: a list of one is no gap. What the project compiles for that framework is only known when it is evaluated for it.</summary>
    [Theory]
    [InlineData("net10.0", "net10.0")]
    [InlineData(" net10.0; ", "net10.0")]
    [InlineData("", null)]
    [InlineData("net10.0;net11.0", null)]
    public void A_List_Of_One_Framework_Is_Evaluated_For_It(string listed, string? evaluatedFor)
    {
        Directory.CreateDirectory(Path.Combine(_root, "build"));
        var asked = new List<string?>();

        var answer = ProjectEvaluation.Of(_root, Path.Combine(_root, "build", "_build.csproj"), TimeSpan.FromMinutes(1), TextWriter.Null, (_, arguments, _, _, _) =>
        {
            asked.Add(arguments.SingleOrDefault(a => a.StartsWith("-p:", StringComparison.Ordinal)));
            return new DotnetBuildCompiler.Finished(0, JsonSerializer.Serialize(new
            {
                Properties = new { TargetFrameworks = listed, DirectoryBuildPropsPath = "", DirectoryBuildTargetsPath = "", DirectoryPackagesPropsPath = "" },
                Items = new { Compile = new[] { new { FullPath = Path.Combine(_root, "build", asked[^1] is null ? "Any.cs" : "Net10.cs") } } },
            }), "", TimedOut: false);
        });

        Assert.Equal(evaluatedFor is null ? [null] : [null, "-p:TargetFramework=" + evaluatedFor], asked);
        if (listed.Contains("net11.0", StringComparison.Ordinal)) Assert.Contains("several target frameworks", answer.Problem, StringComparison.Ordinal);
        else Assert.Equal([evaluatedFor is null ? "build/Any.cs" : "build/Net10.cs"], answer.Compiled);
    }

    /// <summary>The SDK leaves out the project's own bin and obj. A folder of that name further down is compiled.</summary>
    [Fact]
    public void A_Source_Folder_Called_Bin_Is_Read_And_Migrated()
    {
        Write(TwoTargets.Replace("class Build", "partial class Build", StringComparison.Ordinal));
        var nested = Directory.CreateDirectory(Path.Combine(_root, "build", "parts", "bin")).FullName;
        var output = Directory.CreateDirectory(Path.Combine(_root, "build", "obj")).FullName;
        File.WriteAllText(Path.Combine(nested, "Extra.cs"), "using Nuke.Common;\npartial class Build { Target Extra => _ => _.DependsOn(Pack); }\n");
        File.WriteAllText(Path.Combine(output, "Old.cs"), "using Nuke.Common;\npartial class Build { Target Old => _ => _; }\n");

        Assert.Equal(MigrateExitCodes.Success, Program.Run(["nuke", "--root", _root, "--allow-dirty"], new NoCompile(),
            (_, _) => new ProjectEvaluation { Compiled = ["build/Build.cs", "build/parts/bin/Extra.cs"] }));

        var graph = ReadGraph()!;
        Assert.Equal(["Compile", "Pack", "Extra"], graph.Targets.Select(t => t.Name));
        Assert.DoesNotContain(graph.Gaps, g => g.Contains("MSBuild", StringComparison.Ordinal) || g.Contains("compile", StringComparison.Ordinal));
        Assert.Contains("using Tamp;", File.ReadAllText(Path.Combine(nested, "Extra.cs")), StringComparison.Ordinal);
        Assert.Contains("using Nuke.Common;", File.ReadAllText(Path.Combine(output, "Old.cs")), StringComparison.Ordinal);
    }

    [Fact]
    public void MSBuild_Is_Asked_About_The_Nuke_Build_And_Not_About_A_Migrated_One()
    {
        var asked = new List<(string, string)>();
        ProjectEvaluation Evaluate(string root, string project)
        {
            asked.Add((Path.GetFileName(root), Path.GetFileName(project)));
            Assert.Contains("NukeBuild", File.ReadAllText(Path.Combine(root, "build", "Build.cs")), StringComparison.Ordinal);
            return new ProjectEvaluation { Compiled = ["build/Build.cs"] };
        }
        Write(TwoTargets);

        Program.Run(["nuke", "--root", _root, "--allow-dirty"], new NoCompile(), Evaluate);
        Program.Run(["nuke", "--root", _root, "--dry-run"], new NoCompile(), Evaluate);

        Assert.Equal([(Path.GetFileName(_root), "_build.csproj")], asked);
        Assert.Empty(ReadGraph()!.Gaps);
    }

    // ------------------------------------------------------------------ the default target

    [Theory]
    [InlineData("Execute<Build>(x => x.A)", "A")]
    [InlineData("NukeBuild.Execute<Build>(x => x.A, x => ((ICompile)x).@Compile)", "A,Compile")]
    [InlineData("Execute<Build>()", "")]
    public void The_Default_Target_Is_Recorded(string call, string names)
    {
        var graph = Extract($"using Nuke.Common;\nclass Build : NukeBuild {{ static int Main() => {call}; int F() => Policy.Execute<int>(() => 1); Target A => _ => _; }}\n");

        Assert.Equal(names, string.Join(',', graph.DefaultTargets!));
        Assert.Empty(graph.Gaps);
        Assert.Equal(graph.DefaultTargets, ReadBack(graph)!.DefaultTargets);
    }

    [Theory]
    [InlineData("static int Main() => Execute<Build>(Chosen);", "it is given as (Chosen)")]
    [InlineData("static int Main() => Execute<Build>(x => Pick(x));", "it is given as")]
    [InlineData("static int Main() => Ci ? Execute<Build>(x => x.A) : Execute<Build>(x => x.B);", "several calls")]
    [InlineData("static int Main() => Start.Execute<int>();", "no call")]
    public void A_Default_Target_That_Is_Not_Plain_Is_A_Gap(string main, string why)
    {
        var graph = Extract($"using Nuke.Common;\nclass Build : NukeBuild {{ {main} Target A => _ => _; }}\n");

        Assert.Null(graph.DefaultTargets);
        Assert.Contains(why, Assert.Single(graph.Gaps), StringComparison.Ordinal);
        AssertNotAMatch(graph);
    }

    /// <summary>As NUKE 9.0.4 reads its parameters file: the exact key, a list, names in any case. Its <c>--help</c> doesn't show it.</summary>
    [Theory]
    [InlineData("""{ "$schema": "./build.schema.json", "Target": [ "Publish" ] }""", "Publish", true)]
    [InlineData("""{ /* c */ "Target": ["publish", "COMPILE"], }""", "Publish,Compile", true)]
    [InlineData("""{ "Target": ["Compile"], "Target": ["Publish"] }""", "Publish", true)]
    [InlineData("""{ "target": ["Publish"], "Verbosity": "Quiet" }""", "Compile", false)]
    [InlineData("""{ "Target": null }""", "Compile", false)]
    [InlineData("""{ "Target": "" }""", "Compile", false)]
    [InlineData("{}", "Compile", false)]
    public void The_Default_Target_Of_The_Parameters_File_Comes_First(string parameters, string names, bool fromFile)
    {
        var graph = Extract(WithParameters, parameters: new() { [".nuke/parameters.json"] = parameters, [".nuke/build.schema.json"] = "{" });

        Assert.Equal(names, string.Join(',', graph.DefaultTargets!));
        Assert.Equal(fromFile ? ".nuke/parameters.json" : null, graph.DefaultTargetsFrom);
        Assert.Empty(graph.Gaps);
        var read = ReadBack(graph)!;
        Assert.Equal((graph.DefaultTargetsFrom, 0), (read.DefaultTargetsFrom, read.Gaps.Count));

        var report = new NukeMigrator(Mapping).Migrate([]).Report;
        report.NukeGraph = graph;
        Assert.Equal(fromFile, report.ToMarkdown().Contains(", set in `.nuke/parameters.json`.", StringComparison.Ordinal));
        // Tamp's default is what Execute named, so this is what an agent is told.
        var parity = GraphParity.Compare(graph, new TampTargetGraph { Defaults = ["Compile"], Targets = [new TampTarget { Name = "Compile" }, new TampTarget { Name = "Publish" }] });
        Assert.Equal(names.Contains("Publish", StringComparison.Ordinal), parity.Differences.Any(d => Describe(d) == "Publish: default-missing-in-tamp"));
    }

    [Fact]
    public void The_Parameters_File_Of_The_Repository_Is_Read()
    {
        Write(WithParameters);
        Directory.CreateDirectory(Path.Combine(_root, ".nuke"));
        File.WriteAllText(Path.Combine(_root, ".nuke", "parameters.json"), """{ "Target": ["Publish"] }""");

        Program.Run(["nuke", "--root", _root, "--dry-run"], new NoCompile());

        Assert.Equal(["Publish"], ReadGraph()!.DefaultTargets);
        Assert.Equal(".nuke/parameters.json", ReadGraph()!.DefaultTargetsFrom);
    }

    private const string WithParameters = "using Nuke.Common;\nclass Build : NukeBuild { static int Main() => Execute<Build>(x => x.Compile); Target Compile => _ => _; Target Publish => _ => _; }\n";

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{ "Target": "Publish" }""")] // NUKE stops with an error on these
    [InlineData("""{ "Target": [] }""")]
    [InlineData("""{ "Target": [1] }""")]
    public void A_Parameters_File_That_Cannot_Be_Read_Is_A_Gap(string parameters)
    {
        var graph = Extract(WithParameters, parameters: new() { [".nuke/parameters.json"] = parameters });

        Assert.Null(graph.DefaultTargets);
        Assert.Contains(".nuke/parameters.json says about it could not be read", Assert.Single(graph.Gaps), StringComparison.Ordinal);
        AssertNotAMatch(graph);
    }

    [Fact]
    public void A_Default_Target_That_Is_Not_There_And_One_Of_A_Profile_Are_Gaps()
    {
        var unknown = Extract(WithParameters, parameters: new() { [".nuke/parameters.json"] = """{ "Target": ["Deploy"] }""" });
        Assert.Contains("has NUKE run Deploy, which was not found", Assert.Single(unknown.Gaps), StringComparison.Ordinal);

        var profiles = Extract(WithParameters, parameters: new()
        {
            [".nuke/parameters.ci.json"] = """{ "Target": ["Publish"] }""",
            [".nuke/parameters.local.json"] = """{ "Verbosity": "Quiet" }""",
            [".nuke/parameters.old.json"] = "{",
        });
        Assert.Equal(["Compile"], profiles.DefaultTargets);
        Assert.Equal([".nuke/parameters.ci.json sets", ".nuke/parameters.old.json could not be read"], profiles.Gaps.Select(g => g.Split(" the targets")[0].Split(", so it")[0]));
    }

    private static GraphParity WithDefaults(string[] nuke, string tampDefaults, params string[] targets) => GraphParity.Compare(
        new NukeTargetGraph { DefaultTargets = nuke, Targets = [new NukeTarget { Name = "Clean" }, new NukeTarget { Name = "Compile" }] },
        TampTargetGraph.ReadCatalog(Catalog(targets).Replace("\"defaults\":[]", tampDefaults, StringComparison.Ordinal))!);

    [Fact]
    public void Another_Default_Target_Is_A_Difference()
    {
        var changed = WithDefaults(["Compile"], "\"defaults\":[\"Clean\"]", T("Clean"), T("Compile"));
        Assert.Equal(["Compile: default-missing-in-tamp", "Clean: default-extra-in-tamp"], changed.Differences.Select(Describe));

        Assert.Equal(["Compile: default-missing-in-tamp"], WithDefaults(["Compile"], "\"defaults\":[]", T("Clean"), T("Compile")).Differences.Select(Describe));
        Assert.Equal(["Clean: default-extra-in-tamp"], WithDefaults([], "\"defaults\":[\"Clean\"]", T("Clean"), T("Compile")).Differences.Select(Describe));
        // Not there at all is one difference, not two.
        Assert.Equal(["Pack: missing-in-tamp"], WithDefaults(["Pack"], "\"defaults\":[]", T("Clean"), T("Compile")).Differences.Select(Describe));
        Assert.Equal(ParityStatus.Match, WithDefaults(["Compile"], "\"defaults\":[\"Compile\"]", T("Clean"), T("Compile")).Status);
    }

    [Fact]
    public void A_Default_Target_Neither_Side_Names_Is_A_Caveat()
    {
        var parity = WithDefaults(["Compile"], "\"x\":0", T("Clean"), T("Compile"));
        Assert.Equal(ParityStatus.MatchWithGaps, parity.Status);
        Assert.Contains("not say what its default target is", Assert.Single(parity.Caveats), StringComparison.Ordinal);
    }

    /// <summary>What the entry-point marker asks for when Tamp can't mark NUKE's own default(s).</summary>
    [Fact]
    public void A_Default_Added_To_Stand_In_For_Nukes_Is_A_Caveat()
    {
        const string tamp = "\"defaults\":[\"Default\"]";
        var parity = WithDefaults(["Clean", "Compile"], tamp, T("Clean"), T("Compile"), T("Default", dependsOn: "Compile,Clean"));
        Assert.Empty(parity.Differences);
        Assert.Contains("Default stands in for NUKE's (Clean, Compile)", Assert.Single(parity.Caveats), StringComparison.Ordinal);

        // Anything less, or more, is a target that was added and a default that was changed.
        Assert.Equal(["Default: extra-in-tamp", "Clean: default-missing-in-tamp", "Compile: default-missing-in-tamp"],
            WithDefaults(["Clean", "Compile"], tamp, T("Clean"), T("Compile"), T("Default", dependsOn: "Compile")).Differences.Select(Describe));
        Assert.Contains("Default: extra-in-tamp",
            WithDefaults(["Clean", "Compile"], tamp, T("Clean"), T("Compile"), T("Default", dependsOn: "Compile,Clean", after: "Clean")).Differences.Select(Describe));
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

    /// <summary>A failure halfway through the rewrite, that could not be seen before it: which files are already Tamp's, and which one stopped it.</summary>
    [Fact]
    public void A_Rewrite_That_Fails_Halfway_Names_What_It_Had_Changed()
    {
        // The second needs a directory where the first makes a file.
        var result = new MigrationResult([], [new GeneratedFile("new", "1", Created: true), new GeneratedFile("new/other", "2", Created: true)], new MigrationReport { MappingVersion = "1", Files = [], ChangedFiles = [], Sites = [] });
        var written = new List<string>();
        Assert.Contains("new/other could not be written", Program.Rewrite(_root, "build", result, written), StringComparison.Ordinal);
        Assert.Contains("already been changed: new.", Program.Rewritten(written), StringComparison.Ordinal);
        Assert.Equal("1", File.ReadAllText(Path.Combine(_root, "new")));
    }

    /// <summary>One that could: every file that is in the way is named, and none is changed.</summary>
    [Fact]
    public void Files_That_Cannot_Be_Written_Are_Named_Before_Any_Is_Changed()
    {
        Write(TwoTargets);
        var build = Path.Combine(_root, "build");
        // After Build.cs in the order they are written.
        var second = Path.Combine(build, "Extra.cs");
        File.WriteAllText(second, "using Nuke.Common;\nabstract class Extra : NukeBuild { }\n");
        FileStream held = new(second, FileMode.Open, FileAccess.Read, FileShare.Read);
        File.SetAttributes(second, FileAttributes.ReadOnly);
        File.WriteAllText(Path.Combine(_root, "build.sh"), "#!/bin/sh\n"); // so that Tamp's bootstrap is made
        File.WriteAllText(Path.Combine(_root, ".config"), "a file, where the directory of dotnet-tools.json goes");
        var before = File.ReadAllText(Path.Combine(build, "Build.cs"));
        var (exit, said) = (0, "");
        try { said = Said(() => exit = Program.Run(["nuke", "--root", _root, "--allow-dirty"], new NoCompile())); }
        finally
        {
            held.Dispose();
            File.SetAttributes(second, FileAttributes.Normal);
        }

        Assert.Equal(MigrateExitCodes.Report, exit);
        Assert.Contains("can't be written: build/Extra.cs (it is read-only), .config/dotnet-tools.json (its directory can't take a file). No file of the build was changed. No report was written", said, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllText(Path.Combine(build, "Build.cs")));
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

        public BuildStart Start(string root, string projectPath, TimeSpan timeout) => new() { Outcome = StartOutcome.Started };
    }

    // Standard error of a run, and of any test running beside this one: look for what is in it, not for what is not.
    private static string Said(Action run)
    {
        lock (InProcessBuild.ConsoleGate)
        {
            var before = Console.Error;
            var captured = new StringWriter(); // not disposed: another test may still hold it
            Console.SetError(captured);
            try { run(); }
            finally { Console.SetError(before); }
            return captured.ToString();
        }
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
        DefaultTargets = [],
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
            DefaultTargets = [],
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

        var without = GraphParity.Compare(nuke, TampTargetGraph.ReadCatalog(Catalog(T("Compile")).Replace("\"defaults\":[]", "\"defaults\":[\"Compile\"]", StringComparison.Ordinal))!);
        Assert.Empty(without.Differences);
        Assert.Equal(ParityStatus.MatchWithGaps, without.Status);
        Assert.Contains("Compile dependsOn Restore", Assert.Single(without.Caveats), StringComparison.Ordinal);

        var with = GraphParity.Compare(nuke, TampTargetGraph.ReadCatalog(Catalog(T("Compile", dependsOn: "Restore"), T("Restore")).Replace("\"defaults\":[]", "\"defaults\":[\"Compile\"]", StringComparison.Ordinal))!);
        Assert.Empty(with.Differences);
        Assert.Empty(with.Caveats);
        Assert.Equal(ParityStatus.Match, with.Status);
    }

    [Fact]
    public void A_Lost_Edge_Or_Component_Target_That_Was_Never_Read_Is_Not_A_Match()
    {
        var edge = Extract("using Nuke.Common;\nclass Build : NukeBuild { Target Compile => _ => _; Target Pack => _ => _.DependsOn(new Target[] { Compile }); }\n");
        var parity = GraphParity.Compare(edge, TampTargetGraph.ReadCatalog(Catalog(T("Compile"), T("Pack")).Replace("\"defaults\":[]", "\"defaults\":[\"Compile\"]", StringComparison.Ordinal))!);
        Assert.Empty(parity.Differences);
        Assert.Equal(ParityStatus.MatchWithGaps, parity.Status);

        var component = Extract("using Nuke.Common;\nclass Build : NukeBuild, ICompile { Target Hello => _ => _; }\n");
        parity = GraphParity.Compare(component, TampTargetGraph.ReadCatalog(Catalog(T("Hello")).Replace("\"defaults\":[]", "\"defaults\":[\"Hello\"]", StringComparison.Ordinal))!);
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
        var nuke = new NukeTargetGraph { DefaultTargets = [], Targets = [new NukeTarget { Name = "Pack", Unresolved = [".DependsOn<ICompile>()"] }] };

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

    private static NukeTargetGraph Extract(string source, string project = NukeProject, string? props = null, ProjectEvaluation? evaluated = null, Dictionary<string, string>? parameters = null)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal) { ["build/_build.csproj"] = project };
        if (props is not null) files["Directory.Build.props"] = props;
        foreach (var (path, text) in parameters ?? []) files[path] = text;
        // Every build has an entry point; most sources here are not about it. On the same line, so the numbers stay.
        if (!source.Contains("Execute<", StringComparison.Ordinal))
            source = new Regex(@"class Build\b[^{]*\{", RegexOptions.None, TimeSpan.FromSeconds(5)).Replace(source, "$0 public static int Main() => Execute<Build>(x => x." + Regex.Match(source, @"Target (\w+) (=>|\{)", RegexOptions.None, TimeSpan.FromSeconds(5)).Groups[1].Value + ");", 1);
        var graph = new NukeMigrator(Mapping) { Evaluate = () => evaluated ?? new ProjectEvaluation { Compiled = ["build/Build.cs"] } }
            .Migrate([new SourceFile("build/Build.cs", source)], files.Keys, files.GetValueOrDefault).Report.NukeGraph;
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
        + "\ndefault: " + string.Join(',', graph.DefaultTargets ?? ["?"]) + "\ninherited: " + string.Join(',', graph.InheritedFrom) + "\ngaps: " + string.Join('|', graph.Gaps);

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

        public BuildStart Start(string root, string projectPath, TimeSpan timeout) => throw new InvalidOperationException("not expected to start");
    }
}
