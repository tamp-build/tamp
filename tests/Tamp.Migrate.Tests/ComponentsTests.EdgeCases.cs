using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tamp.Components;
using Tamp.Migrate.Report;
using Tamp.Migrate.Rewriting;
using Xunit;

namespace Tamp.Migrate.Tests;

/// <summary>
/// The shapes a real components build takes beyond <c>class Build : NukeBuild, ICompile</c>: interfaces of the
/// build's own on top of a component, a component reached through a base class, vendored components, qualified
/// names, a build an earlier version migrated, a build someone has since finished by hand. Each case asserts the
/// emitted code or the marker, that a second run changes nothing, and that no compile error is left without a
/// marker over it (compiled against the in-tree assemblies, as the headline test is).
/// </summary>
public sealed partial class ComponentsTests
{
    private const string MembersMarker = "// TAMP-MIGRATE(components.members): ";
    private const string UnshippedMarker = "// TAMP-MIGRATE(components.unshipped): Tamp.Components doesn't ship this component. Restate on the build class what the build used of it, then remove it. ";

    // ------------------------------------------------------------------ a member the build's own interface overrides

    [Theory]
    [InlineData("IReleaseOnly")]
    [InlineData("IViaAnother")] // transitively: IViaAnother : IReleaseOnly
    public void A_Default_The_Builds_Own_Interface_Overrides_Is_Not_Generated_Over(string listed)
    {
        // A generated `[Parameter] public Configuration Configuration` on the class would win over the
        // interface's override: every build would silently stop being Release-only.
        var (output, _) = Run(Usings
            + "interface IReleaseOnly : IHazConfiguration\n{\n    Configuration IHazConfiguration.Configuration => Configuration.Release;\n}\n"
            + "interface IViaAnother : IReleaseOnly { }\n\n"
            + $"public class Build : NukeBuild, {listed}, ICompile\n{{\n}}\n");

        Assert.Contains($"public class Build : TampBuild, {listed}, IDotNetCompile\n{{\n" + SolutionMember + "}\n", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Configuration Configuration {", output, StringComparison.Ordinal);
        AssertCompiles(output);
        AssertStable(output);

        // The compiled build still gets its configuration from the interface.
        var build = Emit(output).GetType("Build")!;
        var map = build.GetInterfaceMap(typeof(IHazConfiguration));
        Assert.Equal("IReleaseOnly", map.TargetMethods.Single().DeclaringType!.Name);
    }

    [Fact]
    public void An_Artifacts_Directory_The_Builds_Own_Interface_Overrides_Is_Not_Generated_Over()
    {
        var (output, _) = Run("using Nuke.Common;\nusing Nuke.Common.IO;\nusing Nuke.Components;\n\n"
            + "static class Paths { public static AbsolutePath Output; }\n\n"
            + "interface IMyArtifacts : IHazArtifacts\n{\n    AbsolutePath IHazArtifacts.ArtifactsDirectory => Paths.Output;\n}\n\n"
            + "class Build : NukeBuild, IMyArtifacts, IPack\n{\n}\n");

        Assert.Contains("class Build : TampBuild, IMyArtifacts, IDotNetPack\n{\n" + SolutionMember + "\n" + ConfigurationMember + "}\n", output, StringComparison.Ordinal);
        Assert.DoesNotContain("AbsolutePath ArtifactsDirectory =>" + " RootDirectory", output, StringComparison.Ordinal);
        AssertCompiles(output);
        AssertStable(output);
    }

    // ------------------------------------------------------------------ a name the build declares is the build's own

    [Fact]
    public void An_Interface_The_Build_Declares_Under_A_Component_Name_Is_Not_NUKEs()
    {
        // The build's own ITest (NUKE's forces TestProjects); only ICompile is NUKE's.
        var (output, _) = Run(Usings
            + "interface ITest : ICompile\n{\n    Target Test => _ => _\n        .DependsOn(Compile)\n        .Executes(() => { System.Console.WriteLine(\"my own test runner\"); });\n}\n\n"
            + "class Build : NukeBuild, ITest\n{\n    public AbsolutePath TestResultDirectory => RootDirectory / \"results\";\n}\n");

        Assert.Contains("// TAMP-MIGRATE(components.dotnet-bodies): ICompile -> IDotNetCompile (Tamp.Components.NetCli.V10). " + BodiesText + "\ninterface ITest : IDotNetCompile\n", output, StringComparison.Ordinal);
        Assert.Contains("class Build : TampBuild, ITest\n{\n" + SolutionMember + "\n" + ConfigurationMember + "\n    public AbsolutePath TestResultDirectory", output, StringComparison.Ordinal);
        Assert.DoesNotContain("IDotNetTest", output, StringComparison.Ordinal);       // not renamed
        Assert.DoesNotContain("IHazArtifacts", output, StringComparison.Ordinal);     // nothing of NUKE's ITest followed
        Assert.DoesNotContain(MembersMarker, output, StringComparison.Ordinal);       // TestResultDirectory is no hook of the build's ITest
        AssertCompiles(output);
        AssertStable(output);
    }

    [Fact]
    public void A_Vendored_ICompile_Is_Left_Alone_Beside_A_Component_That_Is_NUKEs()
    {
        var (output, _) = Run(Usings
            + "interface ICompile\n{\n    Target Compile => _ => _.Executes(() => { });\n}\n\n"
            + "class Build : NukeBuild, ICompile, IHazArtifacts\n{\n    public Target Compile => _ => _;\n}\n");

        Assert.Contains("class Build : TampBuild, ICompile, IHazArtifacts\n{\n" + ArtifactsMember + "\n    public Target Compile => _ => _;\n}\n", output, StringComparison.Ordinal);
        Assert.DoesNotContain("components.dotnet-bodies", output, StringComparison.Ordinal);
        Assert.DoesNotContain("components.target-override", output, StringComparison.Ordinal);
        Assert.DoesNotContain("using Tamp.Components.NetCli", output, StringComparison.Ordinal);
        AssertCompiles(output);
        AssertStable(output);
    }

    [Fact]
    public void A_Build_With_Vendored_Components_Gets_No_Components_Marker_On_Either_Run()
    {
        // No `using Nuke.Components`: IPack and IHazGitVersion are the build's own files. A components.unshipped
        // marker on the first run used to make the second run treat the build as a components build.
        const string vendored = "using Nuke.Common;\nusing Nuke.Common.Tooling;\nusing Nuke.Common.Tools.DotNet;\n\n"
            + "interface IHazGitVersion { }\n"
            + "interface IPack\n{\n    Configure<DotNetPackSettings> PackSettings => _ => _;\n    string PackagesDirectory => \"x\";\n}\n\n"
            + "class Build : NukeBuild, IPack, IHazGitVersion\n{\n"
            + "    public Configure<DotNetPackSettings> PackSettings => _ => _.EnableNoBuild();\n"
            + "    Target Clean => _ => _.Executes(() => { var d = ((IPack)this).PackagesDirectory; });\n}\n";
        var (once, first) = Run(vendored);
        var (twice, second) = Run(once);

        Assert.DoesNotContain("TAMP-MIGRATE(components.", once, StringComparison.Ordinal);
        Assert.Contains("class Build : TampBuild, IPack, IHazGitVersion\n", once, StringComparison.Ordinal);
        // The delegate is the build's own, so the general advice applies to it.
        Assert.Contains("TAMP-MIGRATE(boilerplate.configure-delegate)", once, StringComparison.Ordinal);
        Assert.Equal(once, twice);
        Assert.DoesNotContain(first.Sites.Concat(second.Sites), s => s.RuleId.StartsWith("components.", StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------ interfaces the build declares on a component

    [Fact]
    public void An_Interface_On_Top_Of_A_Component_Keeps_What_NUKEs_Brought_And_Its_Reads_Are_Marked()
    {
        var (output, report) = Run("using Nuke.Common;\nusing Nuke.Common.IO;\nusing Nuke.Components;\n\n"
            + "interface ICoverage : ITest\n{\n"
            + "    AbsolutePath CoverageDirectory => ArtifactsDirectory / \"coverage\";\n"
            + "    AbsolutePath Results => TestResultDirectory;\n"
            + "    AbsolutePath Again => this.TestResultDirectory;\n"
            + "}\n\n"
            + "class Build : NukeBuild, ICoverage\n{\n}\n");

        var hook = MembersMarker + "NUKE's ITest.TestResultDirectory has no Tamp member: Tamp's ITest declares Test and TestPlan(). It was where NUKE's Test wrote results: ArtifactsDirectory / \"test-results\".";
        Assert.Contains(
            "// TAMP-MIGRATE(components.dotnet-bodies): ITest -> IDotNetTest (Tamp.Components.NetCli.V10). " + BodiesText
            + " Added IHazArtifacts: NUKE's ITest inherits IHazArtifacts and Tamp's doesn't. The interface brought them in NUKE, so it still does.\n"
            + "interface ICoverage : IDotNetTest, IHazArtifacts\n{\n"
            + "    AbsolutePath CoverageDirectory => ArtifactsDirectory / \"coverage\";\n"
            + "    " + hook, output, StringComparison.Ordinal);
        Assert.Equal(2, output.Split(hook).Length - 1);
        // The class gets everything through its interface, and the members to supply.
        Assert.Contains("class Build : TampBuild, ICoverage\n{\n" + SolutionMember + "\n" + ConfigurationMember + "\n" + ArtifactsMember + "}\n", output, StringComparison.Ordinal);
        Assert.Equal(2, report.Sites.Count(s => s.RuleId == "components.members" && s.Outcome == Outcome.Manual));

        // What is left that doesn't compile is the two reads, each under its marker.
        Assert.Equal(2, Diagnostics(output, NullableContextOptions.Disable, DiagnosticSeverity.Error).Count);
        Assert.Empty(Unflagged(output));
        AssertStable(output);
    }

    [Fact]
    public void An_Interface_That_Declares_The_Name_Itself_Is_Reading_Its_Own_Member()
    {
        var (output, _) = Run("using Nuke.Common;\nusing Nuke.Common.IO;\nusing Nuke.Components;\n\n"
            + "interface ICoverage : ITest\n{\n"
            + "    AbsolutePath PackagesDirectory => ArtifactsDirectory / \"mine\";\n"
            + "    AbsolutePath Copy => PackagesDirectory;\n"
            + "    AbsolutePath Local(AbsolutePath TestResultDirectory) => TestResultDirectory;\n"
            + "}\n\n"
            + "class Build : NukeBuild, ICoverage\n{\n}\n");

        Assert.DoesNotContain(MembersMarker, output, StringComparison.Ordinal);
        AssertCompiles(output);
    }

    public static TheoryData<string, string> EvidentReads() => new()
    {
        // a local with a cast initialiser, a typed local, nameof, a parameter, a field, a typed lambda parameter
        { "var pack = (IPack)this; var d = pack.PackagesDirectory;", "IPack.PackagesDirectory" },
        { "IPack p2 = this; var e = p2.PackagesDirectory;", "IPack.PackagesDirectory" },
        { "var n = nameof(ITest.TestResultDirectory);", "ITest.TestResultDirectory" },
        { "var n = Read(this);", "IPack.PackagesDirectory" },
        { "var n = Held.PackagesDirectory;", "IPack.PackagesDirectory" },
        { "System.Func<IPack, object> f = (IPack q) => q.PackagesDirectory;", "IPack.PackagesDirectory" },
        { "var t = this as ITest; var r = t.TestResultDirectory;", "ITest.TestResultDirectory" },
        { "if (this is IPack matched) { var d = matched.PackagesDirectory; }", "IPack.PackagesDirectory" },
        { "var n = this.Held.PackagesDirectory;", "IPack.PackagesDirectory" },
    };

    [Theory]
    [MemberData(nameof(EvidentReads))]
    public void A_Read_Through_A_Variable_Declared_As_The_Interface_Is_Marked(string statements, string member)
    {
        var (output, _) = Run("using Nuke.Common;\nusing Nuke.Common.IO;\nusing Nuke.Components;\n\n"
            + "class Build : NukeBuild, ITest, IPack\n{\n"
            + "    IPack Held => this;\n"
            + "    static object Read(IPack p) => p.PackagesDirectory;\n"
            + "    Target A => _ => _.Executes(() =>\n    {\n        " + statements + "\n    });\n}\n");

        Assert.Contains(MembersMarker + $"NUKE's {member} has no Tamp member: ", output, StringComparison.Ordinal);
        Assert.NotEmpty(Diagnostics(output, NullableContextOptions.Disable, DiagnosticSeverity.Error));
        Assert.Empty(Unflagged(output));
        AssertStable(output);
    }

    [Fact]
    public void A_Read_Through_A_Value_Whose_Type_Is_Not_Written_Is_Not_Found()
    {
        // The limit the components.interfaces marker states: with no semantic model, `p` here has no type.
        var (output, _) = Run("using Nuke.Common;\nusing Nuke.Common.IO;\nusing Nuke.Components;\n\n"
            + "class Build : NukeBuild, IPack\n{\n    IPack Self() => this;\n"
            + "    Target A => _ => _.Executes(() =>\n    {\n        var p = Self();\n        var d = p.PackagesDirectory;\n    });\n}\n");

        Assert.DoesNotContain(MembersMarker, output, StringComparison.Ordinal);
        Assert.Single(Unflagged(output));
        Assert.Contains("isn't found.", Mapping.Rules.Single(r => r.Id == "components.interfaces").Marker, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ a build someone has finished

    [Fact]
    public void A_Finished_Build_That_Kept_The_Using_Marker_Is_Not_Marked_Again()
    {
        // The member marker was resolved and deleted; the assisted marker on the using is still there. A public
        // PackagesDirectory here is the build's own member, not NUKE's hook.
        var resolved = TampUsings.Replace("\n\n", "\nusing Tamp.NetCli.V10;\n\n", StringComparison.Ordinal)
            + "class Build : TampBuild, IDotNetPack\n{\n"
            + "    [Solution] public Solution Solution { get; private set; } = null!;\n"
            + "    public Configuration Configuration => Configuration.Release;\n"
            + "    public AbsolutePath ArtifactsDirectory => RootDirectory / \"artifacts\";\n"
            + "    public AbsolutePath PackagesDirectory => ArtifactsDirectory / \"packages\";\n"
            + "    CommandPlan IPack.PackPlan() => DotNet.Pack(s => s.SetProject(Solution.Path).SetOutput(PackagesDirectory));\n"
            + "}\n";
        AssertCompiles(resolved);

        var (output, report) = Run(resolved);

        Assert.Equal(resolved, output);
        Assert.Empty(report.ChangedFiles);
        Assert.DoesNotContain(report.Sites, s => s.RuleId == "components.members");
    }

    [Fact]
    public void A_Member_That_Still_Carries_Its_Marker_Is_Still_Reported()
    {
        var (once, first) = Run(Usings + "class Build : NukeBuild, IPack\n{\n    public AbsolutePath PackagesDirectory => RootDirectory / \"out\";\n}\n");
        var (twice, second) = Run(once);

        Assert.Equal(once, twice);
        Assert.Single(first.Sites, s => s.RuleId == "components.members");
        Assert.Single(second.Sites, s => s.RuleId == "components.members");
    }

    // ------------------------------------------------------------------ a member in a base class

    [Fact]
    public void A_Base_Class_Member_The_Build_Cannot_Name_Is_Not_Forwarded_To()
    {
        var (output, _) = Run("using Nuke.Common;\nusing Nuke.Common.IO;\nusing Nuke.Common.ProjectModel;\nusing Nuke.Components;\n\n"
            + "abstract class Shared : NukeBuild\n{\n    [Solution] readonly Solution Solution;\n    private AbsolutePath ArtifactsDirectory => RootDirectory / \"out\";\n}\n\n"
            + "class Build : Shared, IPack\n{\n}\n");

        Assert.DoesNotContain("IHazSolution.Solution =>", output, StringComparison.Ordinal);
        Assert.Contains(
            "    // TAMP-MIGRATE(components.haz-members): " + HazText + " Generated to reproduce NUKE's default: the injected solution."
            + " Shared declares a member named Solution too, but it is private there, so this can't forward to it; NUKE's components read the interface's default, as this does."
            + " If .nuke/parameters.json names the solution, pass that path: [Solution(\"<path>\")].\n"
            + "    [Solution] public Solution Solution { get; private set; } = null!;\n", output, StringComparison.Ordinal);
        Assert.Contains("Shared declares a member named ArtifactsDirectory too, but it is private there", output, StringComparison.Ordinal);
        Assert.Contains("    public AbsolutePath ArtifactsDirectory => RootDirectory / \"artifacts\";\n", output, StringComparison.Ordinal);
        AssertCompiles(output);
        AssertStable(output);
    }

    [Fact]
    public void A_Base_Class_Member_The_Build_Can_Name_Is_Forwarded_To()
    {
        var (output, _) = Run("using Nuke.Common;\nusing Nuke.Common.ProjectModel;\nusing Nuke.Components;\n\n"
            + "abstract class Shared : NukeBuild\n{\n    [Solution] protected readonly Solution Solution;\n}\n\n"
            + "class Build : Shared, IRestore\n{\n}\n");

        Assert.Contains("    Solution IHazSolution.Solution => Solution;\n", output, StringComparison.Ordinal);
        Assert.DoesNotContain("[Solution] public Solution Solution", output, StringComparison.Ordinal);
        AssertCompiles(output);
        AssertStable(output);
    }

    // ------------------------------------------------------------------ Inherit in an overridden target

    [Fact]
    public void An_Override_That_Calls_Inherit_Is_Manual_And_Says_What_Inherit_Did()
    {
        var (output, report) = Run(Usings
            + "class Build : NukeBuild, IPack\n{\n"
            + "    Target IPack.Pack => _ => _\n        .Inherit<IPack>()\n        .Executes(() => { });\n\n"
            + "    public Target Compile => _ => _\n        .Inherit<ICompile>(x => x.Compile);\n}\n");

        // Left as written, under a manual marker that doesn't claim "replaces it, as it did in NUKE".
        Assert.Contains(
            "    // TAMP-MIGRATE(components.target-override): This target calls Inherit, which in NUKE started from IPack.Pack's own definition and added to it. Tamp has no Inherit: "
            + "a Target named Pack on the build class replaces the component's whole target, dependencies included (class precedence, ADR 0020). "
            + "Restate what Tamp's IPack.Pack declares (its DependsOn, and `.Executes(((IPack)this).PackPlan)`), add this target's own part, and declare it as `[OverridesComponent] public Target Pack`.\n"
            + "    Target IPack.Pack => _ => _\n        .Inherit<IPack>()\n", output, StringComparison.Ordinal);
        Assert.Contains("This target calls Inherit, which in NUKE started from ICompile.Compile's own definition", output, StringComparison.Ordinal);
        Assert.Contains("\n    public Target Compile => _ => _\n", output, StringComparison.Ordinal);
        Assert.DoesNotContain("    [OverridesComponent]", output, StringComparison.Ordinal);
        Assert.DoesNotContain("as reimplementing it did in NUKE", output, StringComparison.Ordinal);
        Assert.Equal(2, report.Sites.Count(s => s.RuleId == "components.target-override" && s.Outcome == Outcome.Manual));
        Assert.DoesNotContain(report.Sites, s => s.RuleId == "components.target-override" && s.Outcome == Outcome.Assisted);
        AssertStable(output);
    }

    [Fact]
    public void What_The_Inherit_Marker_Advises_Compiles()
    {
        AssertCompiles(TampUsings
            + "class Build : TampBuild, IDotNetPack\n{\n"
            + "    public Solution Solution { get; private set; } = null!;\n    public Configuration Configuration => Configuration.Release;\n    public AbsolutePath ArtifactsDirectory => RootDirectory / \"artifacts\";\n"
            + "    [OverridesComponent] public Target Pack => _ => _\n        .DependsOn(nameof(ICompile.Compile))\n        .Executes(((IPack)this).PackPlan)\n        .Executes(() => { });\n}\n");
    }

    // ------------------------------------------------------------------ types are told apart by their full names

    [Fact]
    public void Two_Types_Of_The_Same_Name_Each_Get_Their_Own_Members()
    {
        var (output, _) = Run(Usings
            + "namespace A { class Build : NukeBuild, ICompile { } }\n"
            + "namespace B { class Build : NukeBuild, IPack { public Target Pack => _ => _; } }\n"
            + "class Outer\n{\n    class Build : NukeBuild, IRestore\n    {\n    }\n}\n");

        Assert.Equal(3, output.Split("[Solution] public Solution Solution").Length - 1);
        Assert.Equal(2, output.Split("[Parameter] public Configuration Configuration").Length - 1);
        Assert.Equal(1, output.Split("public AbsolutePath ArtifactsDirectory").Length - 1);
        Assert.Contains("        " + SolutionMember.Replace("\n    ", "\n        ", StringComparison.Ordinal).TrimStart() + "    }\n}\n", output, StringComparison.Ordinal);
        AssertCompiles(output);
        AssertStable(output);
    }

    [Fact]
    public void A_Type_With_No_Body_Gets_The_Members_To_Declare_In_A_Marker()
    {
        var (output, report) = Run(Usings + "class Build : NukeBuild, ICompile;\n");

        Assert.Contains("// TAMP-MIGRATE(components.haz-members): " + HazText + " Declare IHazSolution.Solution: `[Solution] public Solution Solution { get; private set; } = null!;`\n", output, StringComparison.Ordinal);
        Assert.Contains("class Build : TampBuild, IDotNetCompile;\n", output, StringComparison.Ordinal);
        Assert.Equal(2, report.Sites.Count(s => s.RuleId == "components.haz-members" && s.Outcome == Outcome.Manual));
        Assert.Empty(Unflagged(output));
        AssertStable(output);
    }

    // ------------------------------------------------------------------ layout

    [Fact]
    public void A_Comment_In_A_One_Line_Body_Is_Kept()
    {
        var (output, _) = Run(Usings + "class Build : NukeBuild, ICompile { /* nothing to see here */ }\n");

        Assert.EndsWith(
            "class Build : TampBuild, IDotNetCompile { /* nothing to see here */\n" + SolutionMember + "\n" + ConfigurationMember + "}\n",
            output, StringComparison.Ordinal);
        AssertCompiles(output);
        AssertStable(output);
    }

    [Fact]
    public void A_Member_In_A_One_Line_Body_Moves_To_Its_Own_Line()
    {
        var (output, _) = Run(Usings + "class Build : NukeBuild, ICompile { Target Clean => _ => _; }\n");

        Assert.EndsWith(
            "class Build : TampBuild, IDotNetCompile {\n" + SolutionMember + "\n" + ConfigurationMember + "\n    Target Clean => _ => _;\n}\n",
            output, StringComparison.Ordinal);
        AssertCompiles(output);
        AssertStable(output);
    }

    [Theory]
    [InlineData("", "    [Obsolete]\n    Target IPack.Pack => _ => _\n        .Executes(() => { });\n",
        "    [Obsolete]\n    [OverridesComponent] public Target Pack => _ => _\n        .Executes(() => { });\n")]
    [InlineData("", "    [Obsolete] Target IPack.Pack => _ => _;\n", "    [Obsolete] [OverridesComponent] public Target Pack => _ => _;\n")]
    [InlineData("    // why\n", "    [Obsolete]\n    // and here\n    public Target Pack => _ => _;\n", "    [Obsolete]\n    // and here\n    [OverridesComponent] public Target Pack => _ => _;\n")]
    [InlineData("    /// <summary>Packs.</summary>\n", "    public   Target Pack => _ => _;\n", "    [OverridesComponent] public   Target Pack => _ => _;\n")]
    [InlineData("", "    [Obsolete]\n    [System.ComponentModel.Description(\"x\")]\n    public Target Pack => _ => _;\n",
        "    [Obsolete]\n    [System.ComponentModel.Description(\"x\")]\n    [OverridesComponent] public Target Pack => _ => _;\n")]
    public void An_Override_Keeps_Its_Attributes_And_Comments_Where_They_Were(string comments, string declared, string expected)
    {
        var (output, _) = Run("using System;\n" + Usings + "class Build : NukeBuild, IPack\n{\n" + comments + declared + "}\n");

        // The marker goes where every marker goes, directly above the declaration; the new attribute goes on
        // the modifiers' line, and the attributes already there stay on theirs.
        var marker = "    // TAMP-MIGRATE(components.target-override): " + Mapping.Rules.Single(r => r.Id == "components.target-override").Marker + "\n";
        Assert.Contains("\n" + comments + marker + expected + "}\n", output, StringComparison.Ordinal);
        AssertCompiles(output);
        AssertStable(output);
    }

    // ------------------------------------------------------------------ qualified names

    [Fact]
    public void A_Fully_Qualified_Component_Is_Requalified()
    {
        var (output, _) = Run(Usings
            + "class Build : NukeBuild, Nuke.Components.IHazArtifacts, global::Nuke.Components.ICompile\n{\n"
            + "    Target Clean => _ => _.Executes(() => { var d = ((Nuke.Components.IHazArtifacts)this).ArtifactsDirectory; });\n}\n");

        Assert.Contains("class Build : TampBuild, Tamp.Components.IHazArtifacts, Tamp.Components.NetCli.V10.IDotNetCompile\n", output, StringComparison.Ordinal);
        Assert.Contains("var d = ((Tamp.Components.IHazArtifacts)this).ArtifactsDirectory;", output, StringComparison.Ordinal);
        Assert.Contains("ICompile -> IDotNetCompile (Tamp.Components.NetCli.V10). ", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Nuke.", output, StringComparison.Ordinal);
        AssertCompiles(output);
        AssertStable(output);
    }

    [Fact]
    public void A_Build_That_Only_Ever_Qualifies_Its_Components_Is_Still_A_Components_Build()
    {
        var result = Migrate("using Nuke.Common;\n\nclass Build : NukeBuild, Nuke.Components.ITest\n{\n}\n");
        var output = result.Files[0].Text;

        Assert.Contains("class Build : TampBuild, Tamp.Components.NetCli.V10.IDotNetTest, Tamp.Components.IHazArtifacts\n{\n" + SolutionMember, output, StringComparison.Ordinal);
        Assert.Contains("<PackageReference Include=\"Tamp.Components.NetCli.V10\" Version=\"1.21.2\" />", Project(result), StringComparison.Ordinal);
        AssertCompiles(output);
        AssertStable(output);
    }

    [Fact]
    public void An_Alias_For_The_Components_Namespace_Is_Kept()
    {
        var (output, _) = Run("using Nuke.Common;\nusing NC = Nuke.Components;\n\n"
            + "class Build : NukeBuild, NC.ICompile, NC::IHazArtifacts\n{\n    object M() => ((NC::IHazArtifacts)this).ArtifactsDirectory;\n}\n");

        Assert.Contains("using NC = Tamp.Components;\n", output, StringComparison.Ordinal);
        Assert.Contains("class Build : TampBuild, Tamp.Components.NetCli.V10.IDotNetCompile, NC::IHazArtifacts\n", output, StringComparison.Ordinal);
        Assert.DoesNotContain("using Tamp.Components.NetCli.V10;", output, StringComparison.Ordinal); // nothing names a body by its simple name
        AssertCompiles(output);
        AssertStable(output);
    }

    [Theory]
    [InlineData("Nuke.Components.IPublish", "components.unshipped", "Tamp.Components doesn't ship this component.")]
    [InlineData("Nuke.Components.ISomethingNew", "components.interfaces", "`Nuke.Components.ISomethingNew` has no counterpart in Tamp.Components that the mapping knows: replace the reference.")]
    public void A_Qualified_Name_With_No_Tamp_Counterpart_Is_Marked(string name, string rule, string text)
    {
        var (output, report) = Run(Usings + $"class Build : NukeBuild, {name}\n{{\n}}\n");

        Assert.Contains($"// TAMP-MIGRATE({rule}): {text}", output, StringComparison.Ordinal);
        Assert.Contains(report.Sites, s => s.RuleId == rule && s.Outcome == Outcome.Manual);
        Assert.NotEmpty(Diagnostics(output, NullableContextOptions.Disable, DiagnosticSeverity.Error));
        Assert.Empty(Unflagged(output));
        AssertStable(output);
    }

    // ------------------------------------------------------------------ components Tamp doesn't ship

    [Theory]
    [InlineData("IHazReports")]
    [InlineData("ICreateGitHubRelease")]
    [InlineData("IGlobalTool")]
    [InlineData("IPublish")]
    [InlineData("ISignPackages")]
    public void An_Unshipped_Component_In_The_Base_List_Is_Marked(string name)
    {
        var (output, report) = Run(Usings + $"class Build : NukeBuild, {name}\n{{\n}}\n");

        Assert.Contains(UnshippedMarker + name + ": " + Mapping.Components.UnshippedInterface(name)!.Contributes, output, StringComparison.Ordinal);
        Assert.Contains("\nclass Build : TampBuild, " + name, output, StringComparison.Ordinal);
        Assert.Contains(report.Sites, s => s.RuleId == "components.unshipped" && s.Outcome == Outcome.Manual);
        Assert.Empty(Unflagged(output));
        AssertStable(output);
    }

    [Fact]
    public void Every_Interface_NUKEs_Components_Declare_Has_A_Rule()
    {
        // source/Nuke.Components at 9.0.4, by file name.
        string[] nuke =
        [
            "ICompile", "ICreateGitHubRelease", "IGlobalTool", "IHazArtifacts", "IHazChangelog", "IHazConfiguration", "IHazGitRepository",
            "IHazGitVersion", "IHazNerdbankGitVersioning", "IHazReports", "IHazSolution", "IHazTwitterCredentials", "IPack", "IPublish",
            "IReportCoverage", "IReportDuplicates", "IReportIssues", "IRestore", "ISignPackages", "ITest",
        ];
        var unshipped = Mapping.Rules.Single(r => r.Id == "components.unshipped").Names;

        Assert.All(nuke, n => Assert.True(Mapping.Components.Interface(n) is not null ^ unshipped.Contains(n), n));
    }

    // ------------------------------------------------------------------ a build 1.19 - 1.21 migrated

    private const string LegacyUsings = "using Tamp;\n// TAMP-MIGRATE(components.interfaces): Tamp.Components' interfaces mirror NUKE's but their members differ; check each overridden or configured member.\nusing Tamp.Components;\n\n";

    [Fact]
    public void A_Build_An_Earlier_Version_Migrated_Is_Brought_Up_To_The_Real_Surface()
    {
        // What 1.21.x left: NUKE's names in the base list, which are Tamp's abstract shapes, and five CS0535.
        var legacy = LegacyUsings + "class Build : TampBuild, ICompile, ITest\n{\n    public static int Main(string[] args) => Execute<Build>(args);\n}\n";
        Assert.Equal(5, Diagnostics(legacy, NullableContextOptions.Disable, DiagnosticSeverity.Error).Count);

        var result = Migrate(legacy);
        var output = result.Files[0].Text;

        Assert.Equal(
            TampUsings
            + "// TAMP-MIGRATE(components.dotnet-bodies): ICompile, ITest -> IDotNetCompile, IDotNetTest (Tamp.Components.NetCli.V10). " + BodiesText
            + " Added IHazArtifacts: NUKE's ITest inherits IHazArtifacts and Tamp's doesn't. The class implemented them in NUKE, so it still does.\n"
            + "class Build : TampBuild, IDotNetCompile, IDotNetTest, IHazArtifacts\n{\n"
            + SolutionMember + "\n" + ConfigurationMember + "\n" + ArtifactsMember + "\n"
            + "    public static int Main(string[] args) => Execute<Build>(args);\n}\n",
            output);
        Assert.Contains("<PackageReference Include=\"Tamp.Components.NetCli.V10\" Version=\"1.21.2\" />", Project(result), StringComparison.Ordinal);
        Assert.Contains(result.Report.Sites, s => s.RuleId == "components.interfaces" && s.Outcome == Outcome.Assisted);
        AssertCompiles(output);
        AssertStable(output);
    }

    [Fact]
    public void An_Earlier_Migration_Whose_Plans_Were_Written_By_Hand_Keeps_Them()
    {
        // The owner implemented the shapes themselves and never deleted the using's marker: nothing to rename.
        var legacy = LegacyUsings.Replace("\n\n", "\nusing Tamp.NetCli.V10;\n\n", StringComparison.Ordinal)
            + "class Build : TampBuild, ICompile\n{\n"
            + "    [Solution] public Solution Solution { get; private set; } = null!;\n    public Configuration Configuration => Configuration.Release;\n"
            + "    CommandPlan IRestore.RestorePlan() => DotNet.Restore(s => s.SetProject(Solution.Path));\n"
            + "    CommandPlan ICompile.CompilePlan() => DotNet.Build(s => s.SetProject(Solution.Path));\n}\n";
        AssertCompiles(legacy);

        var (output, _) = Run(legacy);

        Assert.Contains("class Build : TampBuild, ICompile\n", output, StringComparison.Ordinal);
        Assert.DoesNotContain("IDotNet", output.Replace("the dotnet bodies are IDotNet* in", "", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.DoesNotContain("components.dotnet-bodies", output, StringComparison.Ordinal);
        Assert.DoesNotContain("components.haz-members", output, StringComparison.Ordinal);
        AssertCompiles(output);
        AssertStable(output);
    }

    // ------------------------------------------------------------------ the bodies package and the Tamp version

    [Theory]
    [InlineData(11, "1.20.0", "Tamp.Components.NetCli.V11", "1.21.0")]
    [InlineData(11, "1.19.0", "Tamp.Components.NetCli.V11", "1.21.0")]
    [InlineData(10, "1.16.0", "Tamp.Components.NetCli.V10", "1.17.0")]
    public void A_Bodies_Package_The_Tamp_Version_Predates_Is_Said_In_The_Marker(int major, string tampVersion, string package, string since)
    {
        var result = Migrate(Usings + "class Build : NukeBuild, ICompile\n{\n}\n", new MigrationOptions(PackageMajor: major, TampVersion: tampVersion));

        Assert.Contains(
            $"ICompile -> IDotNetCompile ({package}). {BodiesText} {package} first shipped in Tamp {since}, and this migration references Tamp {tampVersion}: "
            + $"no such package version exists, so the build project will not restore. Migrate with --tamp-version {since} or later, or with a --package-major whose components package that version has.\n",
            result.Files[0].Text, StringComparison.Ordinal);
        Assert.Contains($"<PackageReference Include=\"{package}\" Version=\"{tampVersion}\" />", Project(result), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(11, "1.21.0")]
    [InlineData(11, "1.21.0-preview.1")]
    [InlineData(11, "1.22.0")]
    [InlineData(10, "1.17.0")]
    [InlineData(10, "1.20.0")]
    public void A_Bodies_Package_The_Tamp_Version_Has_Gets_No_Such_Note(int major, string tampVersion)
    {
        var result = Migrate(Usings + "class Build : NukeBuild, ICompile\n{\n}\n", new MigrationOptions(PackageMajor: major, TampVersion: tampVersion));

        Assert.Contains($"ICompile -> IDotNetCompile (Tamp.Components.NetCli.V{major}). {BodiesText}\n", result.Files[0].Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Every_Bodies_Major_Says_Which_Tamp_Version_First_Shipped_It()
    {
        Assert.Equal(Mapping.Components.BodiesMajors.Order(), Mapping.Components.BodiesSince.Keys.Order());
        Assert.All(Mapping.Components.BodiesSince.Values, v => Assert.True(Version.TryParse(v, out _), v));
    }

    // ------------------------------------------------------------------ usings inside a namespace, and global usings

    [Theory]
    [InlineData("namespace My.Build;\n\n", "", "")]
    [InlineData("namespace My.Build\n{\n", "    ", "}\n")]
    public void A_Components_Build_Whose_Usings_Are_Inside_Its_Namespace_Gets_The_Bodies_Using_Beside_Them(string open, string indent, string close)
    {
        // The layout of the build the second dogfood ran on: a file-scoped namespace above the usings.
        string Lines(params string[] lines) => string.Concat(lines.Select(l => (l.Length == 0 ? "" : indent + l) + "\n"));
        var (output, _) = Run(open
            + Lines("using Nuke.Common;", "using Nuke.Components;", "", "class Build : NukeBuild, ICompile, ITest, IPack", "{", "}")
            + close);

        var expected = open
            + Lines("using Tamp;", InterfacesMarker.TrimEnd('\n'), "using Tamp.Components;", "using Tamp.Components.NetCli.V10;", "",
                "// TAMP-MIGRATE(components.dotnet-bodies): ICompile, ITest, IPack -> IDotNetCompile, IDotNetTest, IDotNetPack (Tamp.Components.NetCli.V10). " + BodiesText,
                "class Build : TampBuild, IDotNetCompile, IDotNetTest, IDotNetPack", "{")
            + string.Concat((SolutionMember + "\n" + ConfigurationMember + "\n" + ArtifactsMember).Split('\n')[..^1].Select(l => (l.Length == 0 ? "" : indent + l) + "\n"))
            + Lines("}")
            + close;
        Assert.Equal(expected, output);
        Assert.Equal(1, output.Split("using Tamp.Components.NetCli.V10;").Length - 1);
        AssertCompiles(output);
        AssertStable(output);
    }

    [Fact]
    public void A_Components_Using_Inside_A_Namespace_Is_Where_The_Bodies_Using_Goes()
    {
        var (output, _) = Run("using Nuke.Common;\n\nnamespace My.Build\n{\n    using Nuke.Components;\n\n    class Build : NukeBuild, ICompile\n    {\n    }\n}\n");

        Assert.StartsWith("using Tamp;\n\nnamespace My.Build\n{\n    " + InterfacesMarker + "    using Tamp.Components;\n    using Tamp.Components.NetCli.V10;\n\n", output, StringComparison.Ordinal);
        Assert.Equal(1, output.Split("using Tamp.Components.NetCli.V10;").Length - 1);
        AssertCompiles(output);
        AssertStable(output);
    }

    [Fact]
    public void A_Global_Components_Using_Gets_The_Bodies_Using_When_Another_File_Names_A_Body()
    {
        var result = new NukeMigrator(Mapping).Migrate(
        [
            new SourceFile("build/GlobalUsings.cs", "global using Nuke.Common;\nglobal using Nuke.Components;\n"),
            new SourceFile("build/Build.cs", "class Build : NukeBuild, ICompile\n{\n}\n"),
        ]);
        var files = result.Files.ToDictionary(f => f.Path, f => f.Text);

        // `global` is dropped here as it is from `using Tamp;` (the migrator writes no global usings: a limit
        // of the usings rewrite, not of the components mapping), so the two stay in a legal order.
        Assert.Equal("using Tamp;\n" + InterfacesMarker + "using Tamp.Components;\nusing Tamp.Components.NetCli.V10;\n", files["build/GlobalUsings.cs"]);
        Assert.Contains("class Build : TampBuild, IDotNetCompile\n{\n" + SolutionMember, files["build/Build.cs"], StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ helpers

    // A second run over the first run's output changes nothing.
    private static void AssertStable(string output) => Assert.Equal(output, Run(output).Output);

    /// <summary>
    /// The compile errors that no marker stands over: an error is flagged when the statement or member it is in
    /// (or, for an error in a base list, the type) has a TAMP-MIGRATE marker above it.
    /// </summary>
    private static List<string> Unflagged(params string[] sources) =>
        Compilation(NullableContextOptions.Disable, sources).GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error && !IsFlagged(d))
            .Select(d => d.ToString())
            .ToList();

    private static bool IsFlagged(Diagnostic diagnostic)
    {
        var node = diagnostic.Location.SourceTree!.GetRoot().FindNode(diagnostic.Location.SourceSpan, getInnermostNodeForTie: true);
        foreach (var n in node.AncestorsAndSelf())
        {
            var marked = n.GetLeadingTrivia().ToFullString().Contains(NukeMigrator.MarkerPrefix + "(", StringComparison.Ordinal);
            switch (n)
            {
                case BaseTypeDeclarationSyntax type:
                    // A marker on a type speaks for its declaration line, not for everything in its body.
                    return marked && (type is not TypeDeclarationSyntax { OpenBraceToken.RawKind: not 0 } t || diagnostic.Location.SourceSpan.End <= t.OpenBraceToken.SpanStart);
                case StatementSyntax and not BlockSyntax or MemberDeclarationSyntax or UsingDirectiveSyntax when marked:
                    return true;
            }
        }
        return false;
    }
}
