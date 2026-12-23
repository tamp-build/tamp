using System.Reflection;
using System.Text.Json;
using Tamp.Migrate.Report;
using Tamp.Migrate.Rewriting;
using Xunit;

namespace Tamp.Migrate.Tests;

/// <summary>
/// Inputs on which the rules of #215, #216, #217 and #218 once broke "flagged, never guessed": a rewrite recorded
/// as applied that did not compile or meant something else, a use passed over with no marker, a comment lost.
/// Each is compiled (or its plan is computed) against the in-tree assemblies where that is what decides it.
/// </summary>
public sealed partial class ComponentsTests
{
    private const string OnlyNuke = "using Nuke.Common;\n\n";
    private const string WithProjectModel = "using System.Linq;\nusing System.Collections.Generic;\nusing Nuke.Common;\nusing Nuke.Common.ProjectModel;\n\n";

    private static string WithoutMarkers(string text) =>
        string.Join("\n", text.Split('\n').Where(l => !l.TrimStart().StartsWith("// TAMP-MIGRATE(", StringComparison.Ordinal)));

    private static void AssertNoneUnflagged(params string[] sources)
    {
        var errors = Unflagged(sources);
        Assert.True(errors.Count == 0, string.Join("\n", errors) + "\n\n" + string.Join("\n\n", sources));
    }

    // ------------------------------------------------------------------ component-typed target references

    private const string TriggersBuild = OnlyNuke
        + "public interface IAnnounce\n{\n    Target Announce => _ => _.Executes(() => { });\n}\n\n"
        + "public class Build : NukeBuild, IAnnounce\n{\n    public static int Main() => Execute<Build>(x => x.Publish);\n\n"
        + "    Target Publish => _ => _\n        .Triggers<IAnnounce>(x => x.Announce)\n        .Executes(() => { });\n}\n";

    [Fact]
    public void A_Migrated_Triggers_Runs_The_Triggered_Target_After_The_Triggering_One()
    {
        var (output, report) = Run(TriggersBuild);
        Assert.Contains("        .Triggers(nameof(IAnnounce.Announce))\n", output, StringComparison.Ordinal);
        Assert.Empty(report.Markers);

        // `Announce` sorts before `Publish`: only an ordering edge puts it second, which is NUKE's order.
        var build = Activator.CreateInstance(Emit(output).GetType("Build")!)!;
        var targets = typeof(TampBuild).GetMethod("CollectTargets", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [build]);
        var plan = new TargetGraph((IReadOnlyDictionary<string, TargetSpec>)targets!).ComputeExecutionOrder("Publish");
        Assert.Equal(["Publish", "Announce"], plan.Select(t => t.Name));
    }

    [Theory]
    [InlineData("1.21.2", true)]
    [InlineData("1.22.0", false)]
    [InlineData("1.22.0-preview.1", false)]
    [InlineData("2.0.0", false)]
    [InlineData(null, false)]
    public void Triggers_Is_Assisted_Only_For_A_Tamp_That_Does_Not_Order_It(string? tampVersion, bool marked)
    {
        var input = TriggersBuild.Replace("        .Executes(() => { });\n}\n", "        .Executes(() => { });\n    Target Other => _ => _.Triggers(Publish).TriggeredBy<IAnnounce>(x => x.Announce);\n}\n", StringComparison.Ordinal);
        var options = new MigrationOptions(TampVersion: tampVersion);
        var (output, report) = Run(input, options);

        // The rewrite is the same either way; .TriggeredBy, ordered in every version, is never marked.
        Assert.Contains("        .Triggers(nameof(IAnnounce.Announce))\n", output, StringComparison.Ordinal);
        Assert.Contains("    Target Other => _ => _.Triggers(Publish).TriggeredBy(nameof(IAnnounce.Announce));\n", output, StringComparison.Ordinal);
        Assert.Equal(marked ? 2 : 0, report.Markers.Count());
        Assert.All(report.Markers, m => Assert.Equal(("target_dsl.triggers", Outcome.Assisted), (m.RuleId, m.Outcome)));
        Assert.Equal(marked ? 2 : 0, output.Split("// TAMP-MIGRATE(target_dsl.triggers): This build references a Tamp older than 1.22.0").Length - 1);

        var (again, second) = Run(output, options);
        Assert.Equal(output, again);
        Assert.Empty(second.CarriedMarkers); // the second run arrives at the same two
    }

    [Theory]
    [InlineData("DependsOn")]
    [InlineData("Before")]
    [InlineData("After")]
    [InlineData("Triggers")]
    [InlineData("TriggeredBy")]
    public void A_Named_Argument_Loses_The_Name_Tamp_Does_Not_Have(string method)
    {
        var (output, report) = Run(OnlyNuke + "interface IMine\n{\n    Target Compile => _ => _;\n}\n\nclass Build : NukeBuild, IMine\n{\n"
            + $"    Target Pack => _ => _.{method}<IMine>(targets: x => x.Compile).Executes(() => {{ }});\n}}\n");

        Assert.Contains($"    Target Pack => _ => _.{method}(nameof(IMine.Compile)).Executes(() => {{ }});\n", output, StringComparison.Ordinal);
        Assert.Empty(report.Markers);
        AssertCompiles(output); // `targets:` was CS1739
    }

    [Fact]
    public void Several_Named_Arguments_Are_Marked_And_Left_As_Written()
    {
        var line = "    Target Pack => _ => _.DependsOn<IMine>(a: x => x.Compile, b: x => x.Test);\n";
        var (output, report) = Run(OnlyNuke + "interface IMine\n{\n    Target Compile => _ => _;\n    Target Test => _ => _;\n}\n\nclass Build : NukeBuild, IMine\n{\n" + line + "}\n");

        Assert.Contains("    // TAMP-MIGRATE(target_dsl.component-target): DependsOn<IMine>(...) passes its targets as named arguments, and Tamp's DependsOn names its parameter differently and has no generic form: write .DependsOn(nameof(IMine.Compile), nameof(IMine.Test)).\n" + line, output, StringComparison.Ordinal);
        Assert.Equal(Outcome.Manual, Assert.Single(report.Markers).Outcome);
    }

    [Fact]
    public void A_Directive_Among_The_Arguments_Is_Marked_And_Left_As_Written()
    {
        var target = "    Target Pack => _ => _.DependsOn<IMine>(\n#if CI\n        x => x.Test,\n#endif\n        x => x.Compile);\n";
        var (output, report) = Run(OnlyNuke + "interface IMine\n{\n    Target Compile => _ => _;\n    Target Test => _ => _;\n}\n\nclass Build : NukeBuild, IMine\n{\n" + target + "}\n");

        Assert.Contains(target, output, StringComparison.Ordinal);
        Assert.Contains("DependsOn<IMine>(...) has a preprocessor directive among its arguments", Assert.Single(report.Markers).Marker, StringComparison.Ordinal);
    }

    [Theory]
    // a component Tamp ships, and the target it declares: the name exists after the migration
    [InlineData("ICompile", "Compile", null)]
    [InlineData("IPack", "Pack", null)]
    // a component Tamp ships that declares no such target
    [InlineData("IPack", "Publish", "Tamp's IPack declares ")]
    // neither the build's nor Tamp's: a NUKE-based package's
    [InlineData("ICompanyBuild", "Lint", "ICompanyBuild is not declared in this build and is not a component Tamp ships")]
    public void A_Component_Target_Is_Applied_Only_When_The_Name_Is_Known_To_Exist(string component, string target, string? why)
    {
        var (output, report) = Run(Usings + $"class Build : NukeBuild, ICompile, IPack\n{{\n    Target All => _ => _.DependsOn<{component}>(x => x.{target});\n}}\n");

        Assert.Contains($"    Target All => _ => _.DependsOn(nameof({component}.{target}));\n", output, StringComparison.Ordinal);
        var site = Assert.Single(report.Sites, s => s.RuleId == "target_dsl.component-target");
        Assert.Equal(why is null ? Outcome.Applied : Outcome.Assisted, site.Outcome);
        if (why is not null) Assert.Contains(why, site.Marker, StringComparison.Ordinal);
        AssertNoneUnflagged(output);
        AssertStable(output);
        if (why is not null) return;

        // Compiles, and names a target the migrated build has: the class-side body IDotNet* brings it in.
        AssertCompiles(output);
        var build = Activator.CreateInstance(Emit(output.Replace("class Build", "public class Build", StringComparison.Ordinal)).GetType("Build")!)!;
        var targets = (IReadOnlyDictionary<string, TargetSpec>)typeof(TampBuild).GetMethod("CollectTargets", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [build])!;
        Assert.Contains(target, new TargetGraph(targets).ComputeExecutionOrder("All").Select(t => t.Name));
    }

    [Fact]
    public void Inherit_On_An_Overridden_Component_Target_Gets_One_Marker_In_Every_Run()
    {
        var (output, report) = Run(Usings + "class Build : NukeBuild, ICompile\n{\n    public Target Compile => _ => _.Inherit<ICompile>().Executes(() => { });\n}\n");

        Assert.Contains("This target calls Inherit", output, StringComparison.Ordinal);
        Assert.DoesNotContain("TAMP-MIGRATE(target_dsl.inherit)", output, StringComparison.Ordinal);
        Assert.DoesNotContain(report.Sites, s => s.RuleId == "target_dsl.inherit");
        AssertStable(output);
    }

    // ------------------------------------------------------------------ GitRepository

    [Fact]
    public void Every_Git_Member_Tamp_Lacks_Is_Marked_Where_It_Is_Used()
    {
        // No [GitRepository] field, so no marker at a declaration; and the namespace's using is mapped.
        var (output, report) = Run("using Nuke.Common;\nusing Nuke.Common.Git;\n\npartial class Build : NukeBuild\n{\n"
            + "    GitRepository GitRepository => GitRepository.FromLocalDirectory(RootDirectory);\n\n"
            + "    Target Publish => _ => _\n        .Executes(() =>\n        {\n"
            + "            if (GitRepository.IsOnMainOrMasterBranch() && GitRepository.Protocol == GitProtocol.Ssh)\n"
            + "                System.Console.WriteLine(GitRepository.HttpsUrl + GitRepository.Tags.Count);\n        });\n}\n");

        Assert.StartsWith("using Tamp;\n\n", output, StringComparison.Ordinal);
        AssertNoneUnflagged(output);
        AssertStable(output);
        Assert.Equal(
            ["injection.git-protocol", "injection.git-repository-branch-tests", "injection.git-repository-factory", "injection.git-repository-members"],
            report.Markers.Select(m => m.RuleId).Distinct().Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("repo.Tags", "members")]
    [InlineData("repo.Head", "members")]
    [InlineData("repo.HttpsUrl", "members")]
    [InlineData("repo.SshUrl", "members")]
    [InlineData("repo.Identifier", "members")]
    [InlineData("repo.Endpoint", "members")]
    [InlineData("repo.Protocol", "members")]
    [InlineData("repo?.Tags", "members")]
    [InlineData("repo is { Head: null }", "members")]
    [InlineData("repo is { Tags.Count: 0 }", "members")]
    [InlineData("repo.IsOnMainOrMasterBranch()", "branch-tests")]
    [InlineData("repo.IsOnMainBranch()", "branch-tests")]
    [InlineData("repo.IsOnMasterBranch()", "branch-tests")]
    [InlineData("repo.IsOnDevelopBranch()", "branch-tests")]
    [InlineData("repo.IsOnFeatureBranch()", "branch-tests")]
    [InlineData("repo.IsOnReleaseBranch()", "branch-tests")]
    [InlineData("repo.IsOnHotfixBranch()", "branch-tests")]
    [InlineData("repo?.IsOnMainBranch()", "branch-tests")]
    [InlineData("GitRepository.FromUrl(\"https://example.com/a/b\")", "factory")]
    [InlineData("GitRepository.FromLocalDirectory(\".\")", "factory")]
    [InlineData("repo.SetBranch(\"main\")", "factory")]
    public void A_Git_Member_Tamp_Lacks_Is_Marked(string expression, string rule)
    {
        var line = $"    object Read(GitRepository repo) => {expression};\n";
        var (output, report) = Run("using Nuke.Common;\nusing Nuke.Common.Git;\n\nclass Build : NukeBuild\n{\n" + line + "}\n");

        Assert.Contains(line, output, StringComparison.Ordinal);
        Assert.Equal(("injection.git-repository-" + rule, Outcome.Manual), Assert.Single(report.Markers) is var m ? (m.RuleId, m.Outcome) : default);
        Assert.NotEmpty(Compilation(Microsoft.CodeAnalysis.NullableContextOptions.Disable, output).GetDiagnostics().Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error));
        AssertNoneUnflagged(output);
        AssertStable(output);
    }

    [Fact]
    public void A_Build_That_Never_Names_GitRepository_Gets_No_Git_Marker()
    {
        var (_, report) = Run(OnlyNuke + "class Build : NukeBuild\n{\n    object Read(System.Uri image) => image.Tags + image.Head.Protocol;\n}\n");
        Assert.Empty(report.Markers);
    }

    // ------------------------------------------------------------------ where T : INukeBuild

    [Theory]
    [InlineData("    AbsolutePath RootOf<T>() where T : INukeBuild => From<T>().RootDirectory;\n", "    AbsolutePath RootOf<T>() => From<T>().RootDirectory;\n")] // a receiver
    [InlineData("    static bool Local<T>(T build) where T : INukeBuild => build.IsLocalBuild;\n", "    static bool Local<T>(T build) => build.IsLocalBuild;\n")] // a parameter
    [InlineData("    object Local<T>() where T : INukeBuild { T b = default; return b.RootDirectory; }\n", "    object Local<T>() { T b = default; return b.RootDirectory; }\n")] // a local
    [InlineData("    System.Collections.Generic.List<T> All<T>() where T : INukeBuild => null;\n", "    System.Collections.Generic.List<T> All<T>() => null;\n")] // inside the return type
    [InlineData("    object Root<T>() where T : INukeBuild => ((T)(object)this).RootDirectory;\n", "    object Root<T>() => ((T)(object)this).RootDirectory;\n")] // the cast, read from
    public void Dropping_The_Constraint_Is_Marked_When_The_Declaration_Uses_T(string member, string expected)
    {
        const string Helper = "    T From<T>() where T : INukeBuild => (T)(object)this;\n";
        var (output, report) = Run("using Nuke.Common;\nusing Nuke.Common.IO;\n\nclass Build : NukeBuild\n{\n" + Helper + member + "}\n");

        Assert.Contains("    T From<T>() => (T)(object)this;\n    // TAMP-MIGRATE(components.nuke-build-constraint): Removed `where T : INukeBuild` (Tamp has no INukeBuild). ", output, StringComparison.Ordinal);
        Assert.Contains(expected, output, StringComparison.Ordinal);
        Assert.Equal([Outcome.Applied, Outcome.Assisted], report.Sites.Where(s => s.RuleId == "components.nuke-build-constraint").Select(s => s.Outcome));
        AssertNoneUnflagged(output);
        AssertStable(output);
    }

    [Theory]
    [InlineData( // on both sides, each on a line
        "    T From<T>()\n        // through the build\n        where T : INukeBuild // the marker interface\n        => (T)(object)this;\n",
        "    T From<T>()\n        // through the build\n        // the marker interface\n        => (T)(object)this;\n")]
    [InlineData("    class Holder<T> /* the build */ where T : INukeBuild\n    {\n    }\n", "    class Holder<T> /* the build */\n    {\n    }\n")]
    [InlineData("    void K<T>() where T : INukeBuild /* why */ { }\n", "    void K<T>() /* why */ { }\n")]
    [InlineData("    abstract void K<T>() where T : INukeBuild;\n", "    abstract void K<T>();\n")] // no space left in front of `;`
    public void Comments_Around_A_Removed_Constraint_Survive(string member, string expected)
    {
        var (output, report) = Run(OnlyNuke + "class Build : NukeBuild\n{\n" + member + "}\n");

        Assert.Equal("using Tamp;\n\nclass Build : TampBuild\n{\n" + expected + "}\n", output);
        Assert.Empty(report.Markers);
    }

    [Theory]
    [InlineData("class Holder<T>\n#if !LEGACY\n    where T : INukeBuild\n#endif\n{\n}\n", "a preprocessor directive sits around or inside the clause")]
    [InlineData("class Holder<T>\n    where T : /* any */ INukeBuild\n{\n}\n", "the clause has a comment inside it")]
    public void A_Constraint_That_Cannot_Be_Removed_Cleanly_Is_Marked_And_Left_As_Written(string holder, string why)
    {
        var (output, report) = Run(OnlyNuke + holder);

        Assert.Equal(holder, output[output.IndexOf("class Holder", StringComparison.Ordinal)..]);
        var marker = Assert.Single(report.Markers);
        Assert.Equal(("components.nuke-build-constraint", Outcome.Manual), (marker.RuleId, marker.Outcome));
        Assert.Contains(why, marker.Marker, StringComparison.Ordinal);
        AssertStable(output);
        // CS1028 was the `#endif` left alone; what is left now is INukeBuild, under the marker.
        Assert.All(Diagnostics(output, Microsoft.CodeAnalysis.NullableContextOptions.Disable, Microsoft.CodeAnalysis.DiagnosticSeverity.Error), d => Assert.Contains("CS0246", d, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("x => /* first: see #42 */ x.Compile", "/* first: see #42 */ nameof(ICompile.Compile)")]
    [InlineData("/* a */ x /* b */ => x.Compile /* c */", "/* a */ /* b */ nameof(ICompile.Compile) /* c */")]
    [InlineData("x => // first: see #42\n            x.Compile", "// first: see #42\n            nameof(ICompile.Compile)")]
    public void Comments_In_A_Component_Target_Lambda_Survive(string argument, string expected)
    {
        var (output, _) = Run(Usings + $"class Build : NukeBuild, ICompile\n{{\n    Target Pack => _ => _\n        .DependsOn<ICompile>({argument});\n}}\n");

        Assert.Contains($"        .DependsOn({expected});\n", output, StringComparison.Ordinal);
        AssertCompiles(output);
    }

    // ------------------------------------------------------------------ Project

    [Theory]
    [InlineData("Nuke.Common.ProjectModel.Project", "Tamp.SolutionProject")]
    [InlineData("global::Nuke.Common.ProjectModel.Project", "global::Tamp.SolutionProject")]
    public void A_Project_Named_In_Full_Is_Renamed_And_Marked(string nuke, string tamp)
    {
        // With and without the import: the full name needs none.
        foreach (var usings in new[] { WithProjectModel, "using System.Linq;\nusing System.Collections.Generic;\nusing Nuke.Common;\n\n" })
        {
            var (output, report) = Run(usings + $"class Build : NukeBuild\n{{\n    IEnumerable<{nuke}> All => null;\n}}\n");

            Assert.Contains($"    IEnumerable<{tamp}> All => null;\n", output, StringComparison.Ordinal);
            Assert.Equal(("injection.project", Outcome.Assisted), Assert.Single(report.Markers) is var m ? (m.RuleId, m.Outcome) : default);
            AssertCompiles(output);
            AssertStable(output);
        }
    }

    [Fact]
    public void A_Project_Alias_Keeps_Its_Meaning()
    {
        const string Body = "class Build : NukeBuild\n{\n    Project Load(string path) => new Project(path);\n}\n";
        const string Alias = "using Project = Microsoft.Build.Evaluation.Project;\n";

        var (output, report) = Run("using Nuke.Common;\nusing Nuke.Common.ProjectModel;\n" + Alias + "\n" + Body);
        Assert.Contains("    Project Load(string path) => new Project(path);\n", output, StringComparison.Ordinal);
        Assert.DoesNotContain(report.Sites, s => s.RuleId == "injection.project");

        // ... and when it is a global using in another file.
        var global = new NukeMigrator(Mapping).Migrate([new SourceFile("build/Build.cs", WithProjectModel + Body), new SourceFile("build/Usings.cs", "global " + Alias)]);
        Assert.Contains("    Project Load(string path) => new Project(path);\n", global.Files[0].Text, StringComparison.Ordinal);
        Assert.DoesNotContain(global.Report.Sites, s => s.RuleId == "injection.project");
    }

    [Fact]
    public void The_Builds_Own_Project_Type_Is_Left_Alone_In_Every_File()
    {
        const string Body = "class Build : NukeBuild\n{\n    List<Project> Mine = new() { new Project(\"a\", 1) };\n    int First() { foreach (Project p in Mine) return p.Weight; return 0; }\n}\n";
        var result = new NukeMigrator(Mapping).Migrate([new SourceFile("build/Build.cs", WithProjectModel + Body), new SourceFile("build/Project.cs", "record Project(string Name, int Weight);\n")]);

        Assert.EndsWith(Body.Replace("NukeBuild", "TampBuild", StringComparison.Ordinal), result.Files[0].Text, StringComparison.Ordinal);
        Assert.Empty(result.Report.Markers);
        Assert.Empty(Compilation(Microsoft.CodeAnalysis.NullableContextOptions.Disable, result.Files.Select(f => f.Text).ToArray()).GetDiagnostics().Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error));
    }

    [Fact]
    public void A_Global_Using_In_Another_File_Brings_Project_Into_Scope()
    {
        var result = new NukeMigrator(Mapping).Migrate(
        [
            new SourceFile("build/Build.cs", OnlyNuke + "class Build : NukeBuild\n{\n    [Solution] readonly Solution Solution;\n    Project App => null;\n}\n"),
            new SourceFile("build/GlobalUsings.cs", "global using Nuke.Common.ProjectModel;\n"),
        ]);

        Assert.Contains("    SolutionProject App => null;\n", result.Files[0].Text, StringComparison.Ordinal);
        Assert.Single(result.Report.Sites, s => s.RuleId == "injection.project" && s.Outcome == Outcome.Assisted);
        AssertCompiles(result.Files[0].Text);
    }

    [Fact]
    public void Where_A_Project_Comes_From_Is_Marked_When_Its_Type_Is_Never_Written()
    {
        var (output, report) = Run(WithProjectModel + "class Build : NukeBuild\n{\n    [Solution] readonly Solution Solution;\n\n    Target Clean => _ => _.Executes(() =>\n    {\n"
            + "        var app = Solution.GetProject(\"App\");\n        foreach (var p in Solution.AllProjects)\n            System.Console.WriteLine(p.Name + app.Name);\n    });\n}\n");

        const string What = "SolutionProject (Name, Path, SolutionFolderPath), not NUKE's Project: no Directory (use Path.Parent), no GetProperty() / GetTargetFrameworks() or other MSBuild members, and no implicit conversion to string (pass .Path).";
        Assert.Equal(
            [("injection.solution-get-project", Outcome.Manual), ("injection.solution-all-projects", Outcome.Assisted)],
            report.Markers.Select(m => (m.RuleId, m.Outcome)));
        Assert.All(report.Markers, m => Assert.Contains(What, m.Marker, StringComparison.Ordinal));
        Assert.Contains("        var app = Solution.GetProject(\"App\");\n", output, StringComparison.Ordinal);
        Assert.Contains("        foreach (var p in Solution.Projects)\n", output, StringComparison.Ordinal);
        AssertCompiles(output);
        AssertStable(output);
    }

    // ------------------------------------------------------------------ markers an earlier run left

    [Fact]
    public void A_Second_Run_Reports_The_Markers_It_Did_Not_Arrive_At()
    {
        var (output, first) = Run(OnlyNuke + "class Build : NukeBuild\n{\n    public static int Main() => Execute<Build>(x => ((ICompile)x).Compile);\n    void Log() => Serilog.Log.Information(\"x\");\n}\n");
        Assert.Empty(first.CarriedMarkers);
        Assert.DoesNotContain("Markers from an earlier run", first.ToMarkdown(), StringComparison.Ordinal);
        Assert.False(JsonDocument.Parse(first.ToJson()).RootElement.TryGetProperty("carriedMarkers", out _));

        var (again, second) = Run(output);
        Assert.Equal(output, again);

        // `Main` is Tamp's already, so no rule arrives at it; the Serilog call is found again and stays a site.
        var carried = Assert.Single(second.CarriedMarkers);
        Assert.Equal(("build/Build.cs", "boilerplate.entrypoint-default"), (carried.File, carried.RuleId));
        Assert.Contains("TAMP-MIGRATE(boilerplate.entrypoint-default)", output.Split('\n')[carried.Line - 1], StringComparison.Ordinal);
        Assert.StartsWith("Default target 'Compile' is inherited", carried.Marker, StringComparison.Ordinal);
        Assert.Equal("logging.serilog", Assert.Single(second.Markers).RuleId);

        var markdown = second.ToMarkdown();
        Assert.Contains("## Markers from an earlier run (1)", markdown, StringComparison.Ordinal);
        Assert.Contains($"| `build/Build.cs:{carried.Line}` | `boilerplate.entrypoint-default` | Default target", markdown, StringComparison.Ordinal);
        var json = JsonDocument.Parse(second.ToJson()).RootElement.GetProperty("carriedMarkers").EnumerateArray().Single();
        Assert.Equal(("build/Build.cs", carried.Line, "boilerplate.entrypoint-default"),
            (json.GetProperty("file").GetString(), json.GetProperty("line").GetInt32(), json.GetProperty("ruleId").GetString()));
    }

    [Fact]
    public void No_Markers_Were_Left_Is_Said_Only_When_None_Are_In_The_Source()
    {
        const string Said = "No `TAMP-MIGRATE` markers were left.";
        var (output, _) = Run(OnlyNuke + "class Build : NukeBuild\n{\n    public static int Main() => Execute<Build>(x => ((ICompile)x).Compile);\n}\n");
        Assert.Contains("TAMP-MIGRATE(", output, StringComparison.Ordinal);

        Assert.DoesNotContain(Said, Run(output).Report.ToMarkdown(), StringComparison.Ordinal);
        Assert.Contains(Said, Run(WithoutMarkers(output)).Report.ToMarkdown(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_Carried_Markers_Line_Is_Its_Line_After_The_Run()
    {
        // The second run has something to do above the marker, which moves it.
        var (output, report) = Run("using Tamp;\n\nclass Build : TampBuild\n{\n    void Log() => Serilog.Log.Information(\"x\");\n    // TAMP-MIGRATE(boilerplate.entrypoint-default): Add .Default().\n    void Other() { }\n}\n");

        var carried = Assert.Single(report.CarriedMarkers);
        Assert.Equal(7, carried.Line);
        Assert.Contains("TAMP-MIGRATE(boilerplate.entrypoint-default)", output.Split('\n')[6], StringComparison.Ordinal);
    }
}
