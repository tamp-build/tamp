using Tamp.Migrate.Report;
using Tamp.Migrate.Rewriting;
using Xunit;

namespace Tamp.Migrate.Tests;

/// <summary>
/// The small gaps the second dogfood found (#215, #216, #217, #218): constructs a <c>Nuke.Components</c> build
/// uses that were either recorded as applied without compiling, or passed with no marker at all. Each case
/// asserts the emitted code or the marker.
/// </summary>
public sealed partial class MigratorTests
{
    private static readonly string[] OrderingRules = ["target_dsl.depends-on", "target_dsl.ordering", "target_dsl.triggers"];

    // ------------------------------------------------------------------ #215: component-typed target references

    [Theory]
    [InlineData("DependsOn")]
    [InlineData("Before")]
    [InlineData("After")]
    [InlineData("Triggers")]
    [InlineData("TriggeredBy")]
    public void A_Component_Typed_Target_Reference_Becomes_The_Targets_Name(string method)
    {
        var input = NukeHeader
            + "    public static int Main() => Execute<Build>();\n"
            + "    Target A => _ => _;\n"
            + $"    Target B => _ => _.{method}<IFoo>(x => x.Shared).Executes(() => {{ }});\n"
            + "}\n\ninterface IFoo\n{\n    Target Shared => _ => _;\n}\n";
        var (output, report) = Run(input);

        Assert.Contains($"    Target B => _ => _.{method}(nameof(IFoo.Shared)).Executes(() => {{ }});\n", output, StringComparison.Ordinal);
        Assert.Single(report.Sites, s => s.RuleId == "target_dsl.component-target" && s.Outcome == Outcome.Applied);
        // The rule that keeps `.Before(X)` as written says nothing about `.Before<T>(..)`.
        Assert.DoesNotContain(report.Sites, s => OrderingRules.Contains(s.RuleId));
        Assert.Empty(report.Markers);

        // Counted as applied, so it has to compile: Tamp's method takes the name.
        var errors = Compile(output);
        Assert.True(errors.Count == 0, string.Join("\n", errors) + "\n---\n" + output);
    }

    [Theory]
    [InlineData("DependsOn")]
    [InlineData("Before")]
    [InlineData("After")]
    [InlineData("Triggers")]
    [InlineData("TriggeredBy")]
    public void A_Bare_Component_Typed_Target_Reference_Is_Marked_Never_Applied(string method)
    {
        // `.Before<IRestore>()` is NUKE's shorthand for "the one target IRestore declares": no name to write.
        var line = $"    Target Clean => _ => _.{method}<IRestore>().Executes(() => {{ }});\n";
        var (output, report) = Run(NukeHeader + line + "}\n");

        Assert.Contains(
            $"    // TAMP-MIGRATE(target_dsl.component-target): NUKE's {method}<IRestore>() is shorthand for the one target IRestore declares. "
            + $"Tamp's {method} takes targets or names and has no generic form: write .{method}(nameof(IRestore.<Target>)) with that target's name.\n" + line,
            output, StringComparison.Ordinal);
        var site = Assert.Single(report.Sites, s => s.RuleId == "target_dsl.component-target");
        Assert.Equal(Outcome.Manual, site.Outcome);
        Assert.DoesNotContain(report.Sites, s => OrderingRules.Contains(s.RuleId));
    }

    [Fact]
    public void Several_Component_Targets_In_A_Fluent_Chain_Keep_Their_Layout()
    {
        var (output, report) = Run(NukeHeader
            + "    Target A => _ => _;\n    Target B => _ => _\n        .DependsOn<IFoo>(x => x.One, y => y.Two)\n        .After<IFoo>((x) => x.One)\n        .DependsOn(A)\n        .Executes(() => { });\n    interface IFoo { Target One { get; } Target Two { get; } }\n}\n");

        Assert.Contains(
            "    Target B => _ => _\n        .DependsOn(nameof(IFoo.One), nameof(IFoo.Two))\n        .After(nameof(IFoo.One))\n        .DependsOn(A)\n        .Executes(() => { });\n",
            output, StringComparison.Ordinal);
        Assert.Equal(2, report.Sites.Count(s => s.RuleId == "target_dsl.component-target" && s.Outcome == Outcome.Applied));
        Assert.Single(report.Sites, s => s.RuleId == "target_dsl.depends-on" && s.Outcome == Outcome.Applied); // the plain .DependsOn(A)
        Assert.Empty(report.Markers);
    }

    [Fact]
    public void A_Target_Of_A_Component_Tamp_Does_Not_Ship_Is_Left_As_Written_And_Marked()
    {
        // nameof(IPublish.Publish) would name a type the migrated build never has.
        var line = "    Target Announce => _ => _.TriggeredBy<IPublish>(x => x.Publish);\n";
        var (output, report) = Run(NukeHeader + line + "}\n");

        Assert.Contains(line, output, StringComparison.Ordinal);
        Assert.Contains(
            "// TAMP-MIGRATE(target_dsl.component-target): TriggeredBy<IPublish>(...) names a target of IPublish, which has no Tamp counterpart (components.unshipped). "
            + "Tamp's TriggeredBy has no generic form: once that target is on the build class, write .TriggeredBy(Publish).",
            output, StringComparison.Ordinal);
        Assert.Contains("// TAMP-MIGRATE(components.unshipped): ", output, StringComparison.Ordinal);
        Assert.Equal(Outcome.Manual, Assert.Single(report.Sites, s => s.RuleId == "target_dsl.component-target").Outcome);
    }

    [Fact]
    public void A_Component_Target_Named_Some_Other_Way_Is_Marked()
    {
        var line = "    Target B => _ => _.DependsOn<IFoo>(x => ((IBar)x).Other);\n";
        var (output, report) = Run(NukeHeader + line + "}\n");

        Assert.Contains(line, output, StringComparison.Ordinal);
        Assert.Contains("// TAMP-MIGRATE(target_dsl.component-target): DependsOn<IFoo>(...) names its targets in a way the rewrite can't read (it expects `x => x.Target`).", output, StringComparison.Ordinal);
        Assert.Equal(Outcome.Manual, Assert.Single(report.Sites, s => s.RuleId == "target_dsl.component-target").Outcome);
        Assert.DoesNotContain(report.Sites, s => s.RuleId == "target_dsl.depends-on");
    }

    [Fact]
    public void A_Component_Named_With_Its_Namespace_Is_Marked()
    {
        // nameof(Nuke.Components.ICompile.Compile) would carry a namespace the migrated build doesn't have.
        var line = "    Target B => _ => _.DependsOn<Nuke.Components.ICompile>(x => x.Compile);\n";
        var (output, report) = Run(NukeHeader + line + "}\n");

        Assert.Contains(
            "    // TAMP-MIGRATE(target_dsl.component-target): DependsOn<Nuke.Components.ICompile> isn't a form the mapping reads. "
            + "Tamp's DependsOn takes targets or names and has no generic form: write .DependsOn(nameof(<Component>.<Target>)).\n"
            + "    Target B => _ => _.DependsOn<Tamp.Components.ICompile>(x => x.Compile);\n", // the components mapping's namespace, nothing else
            output, StringComparison.Ordinal);
        Assert.Equal(Outcome.Manual, Assert.Single(report.Sites, s => s.RuleId == "target_dsl.component-target").Outcome);
    }

    [Fact]
    public void An_Auto_Rule_Never_Applies_To_A_Call_With_Type_Arguments()
    {
        // No rule covers NUKE's Executes<T>(Func<T>), and Tamp's Executes isn't generic: marked, not "applied".
        var line = "    Target B => _ => _.Executes<int>(() => 1);\n";
        var (output, report) = Run(NukeHeader + line + "}\n");

        Assert.Contains(
            "    // TAMP-MIGRATE(target_dsl.executes): Executes<int> has type arguments; target_dsl.executes covers the call without them, and no rule covers this form. Port it by hand.\n" + line,
            output, StringComparison.Ordinal);
        Assert.Equal(Outcome.Manual, Assert.Single(report.Sites, s => s.RuleId == "target_dsl.executes").Outcome);
    }

    [Theory]
    [InlineData("Inherit<ICompile>()")]
    [InlineData("Inherit<ICompile>(x => x.Compile)")]
    [InlineData("Inherit(A)")]
    [InlineData("Inherit()")]
    public void Inherit_Is_Marked_In_Every_Form(string call)
    {
        var line = $"    Target Compile => _ => _.{call}.Executes(() => {{ }});\n";
        var (output, report) = Run(NukeHeader + line + "}\n");

        Assert.Contains("    // TAMP-MIGRATE(target_dsl.inherit): Tamp has no Inherit. " + "A target declared on the build class replaces a component's target of the same name outright", output, StringComparison.Ordinal);
        Assert.Contains(line, output, StringComparison.Ordinal);
        Assert.Equal(Outcome.Manual, Assert.Single(report.Sites, s => s.RuleId == "target_dsl.inherit").Outcome);
    }

    // ------------------------------------------------------------------ #216: INukeBuild

    [Fact]
    public void The_From_Helper_Compiles_Once_Its_INukeBuild_Constraint_Is_Dropped()
    {
        var input = NukeHeader
            + "    public static int Main() => Execute<Build>();\n"
            + "    T From<T>() where T : INukeBuild => (T)(object)this;\n"
            + "    Target Pack => _ => _.Executes(() => From<IHazOutput>().Output.CreateDirectory());\n"
            + "    public AbsolutePath Output => RootDirectory / \"out\";\n"
            + "}\n\ninterface IHazOutput\n{\n    AbsolutePath Output { get; }\n}\n";
        var (output, report) = Run(input.Replace("class Build : NukeBuild", "class Build : NukeBuild, IHazOutput", StringComparison.Ordinal));

        Assert.Contains("    T From<T>() => (T)(object)this;\n", output, StringComparison.Ordinal);
        Assert.Single(report.Sites, s => s.RuleId == "components.nuke-build-constraint" && s.Outcome == Outcome.Applied);
        Assert.DoesNotContain(report.Sites, s => s.RuleId == "components.nuke-build"); // the constraint isn't an "other use"
        Assert.Empty(report.Markers);

        var errors = Compile(output);
        Assert.True(errors.Count == 0, string.Join("\n", errors) + "\n---\n" + output);
    }

    [Theory]
    // one of several constraints: only INukeBuild goes
    [InlineData("    T From<T>() where T : class, INukeBuild => (T)(object)this;\n", "    T From<T>() where T : class => (T)(object)this;\n")]
    [InlineData("    T From<T>() where T : INukeBuild, new() => new T();\n", "    T From<T>() where T : new() => new T();\n")]
    // a clause on its own line
    [InlineData("    T From<T>()\n        where T : INukeBuild\n        => (T)(object)this;\n", "    T From<T>()\n        => (T)(object)this;\n")]
    // a clause that ends the line above a brace: the brace stays on its own line
    [InlineData("    class Holder<T> where T : INukeBuild\n    {\n    }\n", "    class Holder<T>\n    {\n    }\n")]
    // one clause of two
    [InlineData("    void Pair<T, U>() where T : INukeBuild where U : class { }\n", "    void Pair<T, U>() where U : class { }\n")]
    // both clauses, the second ending the line
    [InlineData("    class Both<T, U> where T : INukeBuild where U : INukeBuild\n    {\n    }\n", "    class Both<T, U>\n    {\n    }\n")]
    [InlineData("    void Both<T, U>()\n        where T : INukeBuild\n        where U : INukeBuild\n    {\n    }\n", "    void Both<T, U>()\n    {\n    }\n")]
    public void An_INukeBuild_Constraint_Is_Dropped_Whatever_Its_Layout(string input, string expected)
    {
        var (output, report) = Run(NukeHeader + input + "}\n");

        Assert.Equal(TampHeader + expected + "}\n", output);
        Assert.Equal(input.Split("INukeBuild").Length - 1, report.Sites.Count(s => s.RuleId == "components.nuke-build-constraint" && s.Outcome == Outcome.Applied));
        Assert.Empty(report.Markers);
    }

    [Theory]
    [InlineData("    interface IMyComponent : INukeBuild\n    {\n    }\n")]
    [InlineData("    INukeBuild Self => (INukeBuild)this;\n")]
    [InlineData("    void Use(INukeBuild build) { }\n")]
    public void Any_Other_Use_Of_INukeBuild_Is_Marked(string member)
    {
        var (output, report) = Run(NukeHeader + member + "}\n");

        Assert.Contains("    // TAMP-MIGRATE(components.nuke-build): Tamp has no INukeBuild: its components share no base interface.", output, StringComparison.Ordinal);
        Assert.Contains(member, output, StringComparison.Ordinal); // left as written
        Assert.Contains(report.Sites, s => s.RuleId == "components.nuke-build" && s.Outcome == Outcome.Manual);
        Assert.DoesNotContain(report.Sites, s => s.RuleId == "components.nuke-build" && s.Outcome != Outcome.Manual);
        Assert.DoesNotContain(report.Sites, s => s.RuleId == "components.nuke-build-constraint");
    }

    // ------------------------------------------------------------------ #217: the missing mapping rows

    [Theory]
    [InlineData("DeleteDirectories")]
    [InlineData("DeleteFiles")]
    public void Deleting_A_Collection_Of_Paths_Is_Marked(string method)
    {
        // Nuke.Common.IO's using is dropped as mapped, so nothing else would flag these.
        var statement = $"        Out.GlobDirectories(\"**/bin\", \"**/obj\").{method}();\n";
        var (output, report) = Run("using Nuke.Common;\nusing Nuke.Common.IO;\n\nclass Build : NukeBuild\n{\n    AbsolutePath Out => RootDirectory;\n    Target Clean => _ => _.Executes(() =>\n    {\n" + statement + "    });\n}\n");

        Assert.Contains(
            "        // TAMP-MIGRATE(paths.delete-many): Tamp deletes one path at a time; there is no DeleteDirectories() / DeleteFiles() on a collection. "
            + "Loop: foreach (var p in paths) p.DeleteDirectory(); (or p.DeleteFile()).\n" + statement,
            output, StringComparison.Ordinal);
        Assert.Equal(Outcome.Manual, Assert.Single(report.Sites, s => s.RuleId == "paths.delete-many").Outcome);
        Assert.Single(report.Sites, s => s.RuleId == "paths.glob" && s.Outcome == Outcome.Applied); // the glob itself is fine
        Assert.DoesNotContain(report.Sites, s => s.RuleId == "paths.delete"); // DeleteDirectory's rule doesn't claim the plural
    }

    [Fact]
    public void Report_Summary_Is_Marked()
    {
        var statement = "        ReportSummary(_ => _.AddPair(\"Packages\", \"1\"));\n";
        var (output, report) = Run(NukeHeader + "    Target Pack => _ => _.Executes(() =>\n    {\n" + statement + "    });\n}\n");

        Assert.Contains("        // TAMP-MIGRATE(boilerplate.report-summary): TampBuild has no ReportSummary. Write the values to the console (Tamp captures each target's output), or drop the call.\n" + statement, output, StringComparison.Ordinal);
        Assert.Equal(Outcome.Manual, Assert.Single(report.Sites, s => s.RuleId == "boilerplate.report-summary").Outcome);
    }

    [Fact]
    public void Partition_Used_But_Declared_By_A_Component_Is_Marked()
    {
        // In a components build NUKE's ITest declares the [Partition] member; the build only uses it.
        var member = "    IEnumerable<string> Mine => Partition.GetCurrent(All);\n";
        var (output, report) = Run(NukeHeader + member + "}\n");

        Assert.Contains("    // TAMP-MIGRATE(target_dsl.partition-use): No Tamp equivalent for partitioned parallelism, and Tamp's ITest declares no Partition member. Run serially, or shard outside Tamp.\n" + member, output, StringComparison.Ordinal);
        Assert.Equal(Outcome.Manual, Assert.Single(report.Sites, s => s.RuleId == "target_dsl.partition-use").Outcome);
    }

    [Fact]
    public void A_Declared_Partition_Member_Gets_One_Marker_And_Its_Uses_Their_Own()
    {
        var (output, report) = Run(NukeHeader + "    [Partition(2)] readonly Partition Partition;\n    object Mine(object[] all) => Partition.GetCurrent(all);\n}\n");

        Assert.Equal(
            TampHeader
            + "    // TAMP-MIGRATE(target_dsl.partition): No Tamp equivalent for partitioned parallelism. Run serially, or shard outside Tamp.\n"
            + "    [Partition(2)] readonly Partition Partition;\n"
            + "    // TAMP-MIGRATE(target_dsl.partition-use): No Tamp equivalent for partitioned parallelism, and Tamp's ITest declares no Partition member. Run serially, or shard outside Tamp.\n"
            + "    object Mine(object[] all) => Partition.GetCurrent(all);\n}\n",
            output);
        Assert.Single(report.Sites, s => s.RuleId == "target_dsl.partition");
        Assert.Single(report.Sites, s => s.RuleId == "target_dsl.partition-use");
    }

    private const string ProjectModelHeader = "using System.Collections.Generic;\nusing Nuke.Common;\nusing Nuke.Common.ProjectModel;\n\nclass Build : NukeBuild\n{\n";

    [Fact]
    public void Project_Becomes_SolutionProject_And_GetAllProjects_Is_Marked()
    {
        var (output, report) = Run(ProjectModelHeader + "    [Solution] readonly Solution Solution;\n    IEnumerable<Project> TestProjects => Solution.GetAllProjects(\"*.Tests\");\n}\n");

        Assert.Equal(
            "using System.Collections.Generic;\nusing Tamp;\n\nclass Build : TampBuild\n{\n    [Solution] readonly Solution Solution;\n"
            + "    // TAMP-MIGRATE(injection.project): Tamp's SolutionProject has Name, Path (the project file) and SolutionFolderPath. NUKE's Directory is Path.Parent; GetProperty(), GetTargetFrameworks() and the rest of the MSBuild model aren't there (read the project file). NUKE's Project also converted implicitly to string (its path) and was accepted where NUKE took a path as a string; SolutionProject does neither: pass .Path.\n"
            + "    // TAMP-MIGRATE(injection.solution-get-all-projects): Tamp's Solution has Projects and GetProject(name), no wildcard lookup. Filter Projects by Name, e.g. Solution.Projects.Where(p => p.Name.EndsWith(\".Tests\")).\n"
            + "    IEnumerable<SolutionProject> TestProjects => Solution.GetAllProjects(\"*.Tests\");\n}\n",
            output);
        Assert.Equal(Outcome.Assisted, Assert.Single(report.Sites, s => s.RuleId == "injection.project").Outcome);
        Assert.Equal(Outcome.Manual, Assert.Single(report.Sites, s => s.RuleId == "injection.solution-get-all-projects").Outcome);
    }

    [Fact]
    public void Project_Is_Renamed_Only_Where_It_Is_A_Type()
    {
        // A return type, a parameter, a local, a cast and a type argument are types. The member named
        // Project, and the reads of it, are not: renaming those would break a build that compiled.
        var (output, report) = Run(ProjectModelHeader
            + "    Project Project => Pick(null);\n"
            + "    Project Pick(Project given)\n    {\n        Project local = (Project)given;\n        var all = new List<Project>();\n        return local ?? Project;\n    }\n"
            + "    string Name => Project.Name;\n}\n");

        Assert.Equal(
            "using System.Collections.Generic;\nusing Tamp;\n\nclass Build : TampBuild\n{\n"
            + "    SolutionProject Project => Pick(null);\n"
            + "    SolutionProject Pick(SolutionProject given)\n    {\n        SolutionProject local = (SolutionProject)given;\n        var all = new List<SolutionProject>();\n        return local ?? Project;\n    }\n"
            + "    string Name => Project.Name;\n}\n",
            string.Join("\n", output.Split('\n').Where(l => !l.TrimStart().StartsWith("// TAMP-MIGRATE(injection.project)", StringComparison.Ordinal))));
        // Every renamed use is an assisted site; the member and its reads are no site at all.
        Assert.Equal(6, report.Sites.Count(s => s.RuleId == "injection.project"));
        Assert.All(report.Sites.Where(s => s.RuleId == "injection.project"), s => Assert.Equal(Outcome.Assisted, s.Outcome));
    }

    [Fact]
    public void A_Project_Type_From_Somewhere_Else_Is_Left_Alone()
    {
        // No `using Nuke.Common.ProjectModel;`, so this Project isn't NUKE's (Microsoft.Build has one too).
        var member = "    void Load(Microsoft.Build.Evaluation.ProjectCollection all, Project p) { }\n";
        var (output, report) = Run("using Microsoft.Build.Evaluation;\n" + NukeHeader + member + "}\n");

        Assert.Contains(member, output, StringComparison.Ordinal);
        Assert.DoesNotContain(report.Sites, s => s.RuleId == "injection.project");
    }

    [Theory]
    [InlineData("InvokedTargets")]
    [InlineData("SucceededTargets")]
    [InlineData("FailedTargets")]
    public void The_Plans_Target_Lists_Are_Marked(string list)
    {
        var member = $"    bool Publishing => {list}.Contains(Publish);\n";
        var (output, report) = Run(NukeHeader + member + "}\n");

        Assert.Contains("    // TAMP-MIGRATE(boilerplate.target-lists): TampBuild doesn't expose which targets were invoked or how they ended.", output, StringComparison.Ordinal);
        Assert.Contains(member, output, StringComparison.Ordinal);
        Assert.Equal(Outcome.Manual, Assert.Single(report.Sites, s => s.RuleId == "boilerplate.target-lists").Outcome);
    }

    [Theory]
    [InlineData("ICreateGitHubRelease")]
    [InlineData("IGlobalTool")]
    [InlineData("IHazReports")]
    public void The_Rest_Of_Nuke_Components_Is_Marked_As_Unshipped(string component)
    {
        var (output, report) = Run($"using Nuke.Common;\nusing Nuke.Components;\n\nclass Build : NukeBuild, {component}\n{{\n}}\n");

        Assert.Contains(
            $"// TAMP-MIGRATE(components.unshipped): Tamp.Components doesn't ship this component. Restate on the build class what the build used of it, then remove it. {component}: ",
            output, StringComparison.Ordinal);
        Assert.Contains($"\nclass Build : TampBuild, {component}", output, StringComparison.Ordinal); // IHazReports also brings IHazArtifacts, which NUKE's inherits
        Assert.Equal(Outcome.Manual, Assert.Single(report.Sites, s => s.RuleId == "components.unshipped").Outcome);
    }

    [Fact]
    public void The_Git_Namespace_Maps_To_Tamp()
    {
        // GitRepository lives in Tamp; the field's own rule says which NUKE members it lacks.
        var (output, report) = Run("using Nuke.Common;\nusing Nuke.Common.Git;\n\nclass Build : NukeBuild\n{\n    [GitRepository] readonly GitRepository Repository;\n}\n");

        Assert.StartsWith("using Tamp;\n\nclass Build : TampBuild\n", output, StringComparison.Ordinal);
        Assert.Equal(2, report.Sites.Count(s => s.RuleId == "boilerplate.usings" && s.Outcome == Outcome.Applied));
        Assert.DoesNotContain(report.Sites, s => s.RuleId == "boilerplate.usings" && s.Outcome == Outcome.Unmapped);
        Assert.Single(report.Sites, s => s.RuleId == "injection.git-repository" && s.Outcome == Outcome.Assisted);

        // The marker is a comment: what is left compiles against Tamp's GitRepository.
        var errors = Compile(output + "static class P { static int Main(string[] args) => 0; }\n");
        Assert.True(errors.Count == 0, string.Join("\n", errors) + "\n---\n" + output);
    }

    // ------------------------------------------------------------------ #218: Main when the default target is inherited

    [Theory]
    [InlineData("    public static int Main() => Execute<Build>(x => ((ICompile)x).Compile);\n", "    public static int Main(string[] args) => Execute<Build>(args);\n")]
    [InlineData("    public static int Main() => Execute<Build>(x => (x as ICompile).Compile);\n", "    public static int Main(string[] args) => Execute<Build>(args);\n")]
    [InlineData("    public static int Main()\n    {\n        return Execute<Build>(x => ((ICompile)x).Compile);\n    }\n", "    public static int Main(string[] args)\n    {\n        return Execute<Build>(args);\n    }\n")]
    public void Main_Is_Rewritten_When_The_Default_Target_Is_A_Components(string main, string expected)
    {
        var (output, report) = Run(NukeHeader + main + "}\n");

        // One marker, about the only part that is left: where .Default() goes.
        Assert.Equal(
            TampHeader
            + "    // TAMP-MIGRATE(boilerplate.entrypoint-default): Default target 'Compile' is inherited from the component ICompile, "
            + "so the build has no declaration to put .Default() on. Add a target marked .Default() that DependsOn(nameof(ICompile.Compile)).\n"
            + expected + "}\n",
            output);
        var marker = Assert.Single(report.Markers);
        Assert.Equal(("boilerplate.entrypoint-default", Outcome.Manual), (marker.RuleId, marker.Outcome));
        Assert.Single(report.Sites, s => s.RuleId == "boilerplate.entrypoint-default" && s.Outcome == Outcome.Applied);

        // NUKE's Main was CS1660 against Tamp's Execute<T>(string[]); the rewritten one compiles.
        var errors = Compile(output);
        Assert.True(errors.Count == 0, string.Join("\n", errors) + "\n---\n" + output);
    }

    [Fact]
    public void Main_Is_Rewritten_When_The_Default_Target_Cannot_Be_Read()
    {
        // Not `x => x.Target`: there is no name to look for, and Main still can't stay as NUKE wrote it.
        var (output, report) = Run(NukeHeader + "    public static int Main() => Execute<Build>(x => Pick(x));\n    static Target Pick(Build b) => b.A;\n    Target A => _ => _;\n}\n");

        Assert.Contains(
            "    // TAMP-MIGRATE(boilerplate.entrypoint-default): NUKE's default target was given as `x => Pick(x)`, which the rewrite can't read as a target. Add .Default() to that target.\n"
            + "    public static int Main(string[] args) => Execute<Build>(args);\n",
            output, StringComparison.Ordinal);
        Assert.Contains("    Target A => _ => _;\n", output, StringComparison.Ordinal); // not guessed at
        Assert.Equal(Outcome.Manual, Assert.Single(report.Markers).Outcome);

        var errors = Compile(output);
        Assert.True(errors.Count == 0, string.Join("\n", errors) + "\n---\n" + output);
    }

    [Fact]
    public void A_Default_Target_In_A_Parenthesised_Lambda_Is_Still_Found()
    {
        var (output, report) = Run(NukeHeader + "    public static int Main() => Execute<Build>((x) => x.A);\n    Target A => _ => _;\n}\n");

        Assert.Equal(TampHeader + "    public static int Main(string[] args) => Execute<Build>(args);\n    Target A => _ => _.Default();\n}\n", output);
        Assert.Empty(report.Markers);
    }

    [Fact]
    public void Main_Is_Rewritten_When_Nuke_Named_Several_Default_Targets()
    {
        var (output, report) = Run(NukeHeader + "    public static int Main() => Execute<Build>(x => x.Test, x => x.Pack);\n    Target Test => _ => _;\n    Target Pack => _ => _;\n}\n");

        Assert.Contains(
            "    // TAMP-MIGRATE(boilerplate.entrypoint-default): NUKE named several default targets (Test, Pack); Tamp has one. Mark one target .Default(), or add a target that DependsOn the others.\n"
            + "    public static int Main(string[] args) => Execute<Build>(args);\n",
            output, StringComparison.Ordinal);
        // Neither target was picked for the user. The marker itself says `.Default()`, so it is not looked at.
        Assert.DoesNotContain(".Default()", string.Join("\n", output.Split('\n').Where(l => !l.Contains("TAMP-MIGRATE(", StringComparison.Ordinal))), StringComparison.Ordinal);
        Assert.Equal(Outcome.Manual, Assert.Single(report.Markers).Outcome);

        var errors = Compile(output);
        Assert.True(errors.Count == 0, string.Join("\n", errors) + "\n---\n" + output);
    }
}
