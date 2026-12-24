using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Tamp.Components;
using Tamp.Components.NetCli.V10;
using Tamp.Migrate.Mapping;
using Tamp.Migrate.Report;
using Tamp.Migrate.Rewriting;
using Tamp.NetCli.V10;
using Xunit;

namespace Tamp.Migrate.Tests;

/// <summary>
/// #212 / #213 / #214: a <c>Nuke.Components</c> build. NUKE's IRestore / ICompile / ITest / IPack become the
/// IDotNet* bodies, the IHaz* members NUKE defaults are generated, and every NUKE component member Tamp's
/// interfaces lack is marked where the build declares or reads it. The migrated output is compiled against the
/// in-tree Tamp.Core, Tamp.Components and Tamp.Components.NetCli.V10 (project references: no SDK, no network),
/// and the mapping's <c>components</c> section is checked against the same assemblies by reflection.
/// </summary>
public sealed partial class ComponentsTests
{
    private static readonly MigrationMapping Mapping = MigrationMapping.LoadEmbedded();

    private const string Usings = "using Nuke.Common;\nusing Nuke.Components;\n\n";
    private const string TampUsings = "using Tamp;\n" + InterfacesMarker + "using Tamp.Components;\nusing Tamp.Components.NetCli.V10;\n\n";

    private const string InterfacesMarker = "// TAMP-MIGRATE(components.interfaces): Tamp.Components keeps NUKE's interface names, but IRestore / ICompile / ITest / IPack are abstract shapes here (a target and a *Plan()); the dotnet bodies are IDotNet* in Tamp.Components.NetCli.V10. A member NUKE's interfaces have and Tamp's lack is marked where the build declares it, and where it reads it through the interface by name: From<I>(), a cast, a variable declared as the interface, nameof, or the bare name inside an interface that extends the component; and, by the member's name, where the code doesn't say what type the value is.\n";
    private const string BodiesText = "NUKE's interface carried the dotnet body; in Tamp the same name is an abstract shape and the body is the IDotNet* interface. Explicit implementations, casts and From<I>() keep the shape's name. The bodies are Tamp's, not NUKE's: compare what each target runs.";
    private const string HazText = "NUKE defaults this member on the interface; Tamp's is abstract (ADR 0020), so the build declares it.";

    private const string SolutionMember =
        "    // TAMP-MIGRATE(components.haz-members): " + HazText + " Generated to reproduce NUKE's default: the injected solution. If .nuke/parameters.json names the solution, pass that path: [Solution(\"<path>\")].\n"
        + "    [Solution] public Solution Solution { get; private set; } = null!;\n";
    private const string ConfigurationMember =
        "    // TAMP-MIGRATE(components.haz-members): " + HazText + " Generated to reproduce NUKE's default: a parameter that is Debug on a local build and Release on a server build.\n"
        + "    [Parameter] public Configuration Configuration { get; private set; } = IsLocalBuild ? Configuration.Debug : Configuration.Release;\n";
    private const string ArtifactsMember =
        "    // TAMP-MIGRATE(components.haz-members): " + HazText + " Generated to reproduce NUKE's default: RootDirectory / \"artifacts\".\n"
        + "    public AbsolutePath ArtifactsDirectory => RootDirectory / \"artifacts\";\n";

    // ------------------------------------------------------------------ the headline (#212 + #214)

    [Fact]
    public void A_Plain_Components_Build_Migrates_To_Code_That_Compiles()
    {
        var (output, report) = Run(Usings + "class Build : NukeBuild, ICompile, ITest, IPack { }\n");

        Assert.Equal(
            TampUsings
            + "// TAMP-MIGRATE(components.dotnet-bodies): ICompile, ITest, IPack -> IDotNetCompile, IDotNetTest, IDotNetPack (Tamp.Components.NetCli.V10). " + BodiesText + "\n"
            + "class Build : TampBuild, IDotNetCompile, IDotNetTest, IDotNetPack {\n"
            + SolutionMember + "\n" + ConfigurationMember + "\n" + ArtifactsMember
            + "}\n",
            output);
        AssertCompiles(output);

        Assert.Equal(0, report.Summary.Manual);
        Assert.Equal(0, report.Summary.Unmapped);
        Assert.Equal(3, report.Sites.Count(s => s.RuleId == "components.haz-members" && s.Outcome == Outcome.Assisted));
        Assert.Contains(report.Sites, s => s.RuleId == "components.dotnet-bodies" && s.Outcome == Outcome.Assisted);
    }

    [Fact]
    public void A_Build_Migrated_For_Dotnet_11_Compiles_Against_The_V11_Bodies()
    {
        var result = Migrate(Usings + "public class Build : NukeBuild, ICompile, ITest, IPack { }\n", new MigrationOptions(PackageMajor: 11, TampVersion: "1.21.2"));
        var output = result.Files[0].Text;

        Assert.Contains("using Tamp.Components;\nusing Tamp.Components.NetCli.V11;\n", output, StringComparison.Ordinal);
        Assert.Contains("<PackageReference Include=\"Tamp.Components.NetCli.V11\" Version=\"1.21.2\" />", Project(result), StringComparison.Ordinal);
        AssertCompiles(output, major: 11);
        // ... and it is the V11 assembly that makes it compile: against V10's the using names nothing.
        Assert.NotEmpty(Compilation(NullableContextOptions.Disable, 10, output).GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));

        using var image = new MemoryStream();
        Assert.True(Compilation(NullableContextOptions.Disable, 11, output).Emit(image).Success);
        var build = Assembly.Load(image.ToArray()).GetType("Build")!;
        Assert.True(typeof(Tamp.Components.NetCli.V11.IDotNetPack).IsAssignableFrom(build));
        Assert.True(typeof(Tamp.Components.NetCli.V11.IDotNetTest).IsAssignableFrom(build));
    }

    [Fact]
    public void The_Migrated_Build_Compiles_With_Nullable_Enabled_And_No_Warnings()
    {
        var (output, _) = Run(Usings + "class Build : NukeBuild, ICompile, ITest, IPack\n{\n    public static int Main() => Execute<Build>();\n}\n");

        Assert.Empty(Diagnostics(output, NullableContextOptions.Enable, DiagnosticSeverity.Warning));
        Assert.Empty(Diagnostics(output, NullableContextOptions.Disable, DiagnosticSeverity.Warning));
    }

    [Fact]
    public void The_Compiled_Build_Has_The_Component_Targets_And_Plans()
    {
        // Not only "no errors": the type the compiler built implements the bodies, and the three members the
        // migration generated are the ones the interfaces read.
        var (output, _) = Run(Usings + "public class Build : NukeBuild, ICompile, ITest, IPack { }\n");
        var build = Emit(output).GetType("Build")!;

        Assert.True(typeof(IDotNetCompile).IsAssignableFrom(build));
        Assert.True(typeof(IDotNetTest).IsAssignableFrom(build));
        Assert.True(typeof(IDotNetPack).IsAssignableFrom(build));
        foreach (var (contract, member) in new[] { (typeof(IHazSolution), "Solution"), (typeof(IHazConfiguration), "Configuration"), (typeof(IHazArtifacts), "ArtifactsDirectory") })
        {
            var map = build.GetInterfaceMap(contract);
            var implemented = map.TargetMethods[Array.IndexOf(map.InterfaceMethods, contract.GetProperty(member)!.GetMethod)];
            Assert.Equal(build, implemented.DeclaringType);
        }
        // The plans stay the IDotNet* interfaces': the class doesn't implement them.
        Assert.Equal(typeof(IDotNetCompile), build.GetInterfaceMap(typeof(ICompile)).TargetMethods.Single(m => m.Name.EndsWith("CompilePlan", StringComparison.Ordinal)).DeclaringType);
    }

    [Fact]
    public void A_Body_On_Its_Own_Lines_Keeps_Its_Layout_And_Its_Line_Endings()
    {
        var input = Usings + "class Build : NukeBuild, IPack\n{\n    Target Clean => _ => _.Executes(() => { });\n}\n";
        var expected = TampUsings
            + "// TAMP-MIGRATE(components.dotnet-bodies): IPack -> IDotNetPack (Tamp.Components.NetCli.V10). " + BodiesText + "\n"
            + "class Build : TampBuild, IDotNetPack\n{\n"
            + SolutionMember + "\n" + ConfigurationMember + "\n" + ArtifactsMember + "\n"
            + "    Target Clean => _ => _.Executes(() => { });\n}\n";

        Assert.Equal(expected, Run(input).Output);
        Assert.Equal(expected.Replace("\n", "\r\n", StringComparison.Ordinal), Run(input.Replace("\n", "\r\n", StringComparison.Ordinal)).Output);
        AssertCompiles(expected);
    }

    // ------------------------------------------------------------------ the base list (#212)

    [Theory]
    [InlineData("IRestore", "IDotNetRestore", "IRestore -> IDotNetRestore (Tamp.Components.NetCli.V10). ")]
    [InlineData("ICompile", "IDotNetCompile", "ICompile -> IDotNetCompile (Tamp.Components.NetCli.V10). ")]
    [InlineData("IPack, ITest", "IDotNetPack, IDotNetTest", "IPack, ITest -> IDotNetPack, IDotNetTest (Tamp.Components.NetCli.V10). ")]
    public void A_Body_Interface_Is_Renamed_In_The_Base_List(string nuke, string tamp, string summary)
    {
        var (output, _) = Run(Usings + $"class Build : NukeBuild, {nuke}\n{{\n}}\n");

        Assert.Contains($"class Build : TampBuild, {tamp}\n", output, StringComparison.Ordinal);
        Assert.Contains("// TAMP-MIGRATE(components.dotnet-bodies): " + summary + BodiesText + "\n", output, StringComparison.Ordinal);
        AssertCompiles(output);
    }

    [Fact]
    public void ITest_Alone_Keeps_IHazArtifacts_Which_Only_NUKEs_ITest_Inherits()
    {
        var (output, _) = Run(Usings + "class Build : NukeBuild, ITest\n{\n}\n");

        Assert.Contains("class Build : TampBuild, IDotNetTest, IHazArtifacts\n", output, StringComparison.Ordinal);
        Assert.Contains("ITest -> IDotNetTest (Tamp.Components.NetCli.V10). " + BodiesText
            + " Added IHazArtifacts: NUKE's ITest inherits IHazArtifacts and Tamp's doesn't. The class implemented them in NUKE, so it still does.\n", output, StringComparison.Ordinal);
        Assert.Contains(ArtifactsMember, output, StringComparison.Ordinal);
        AssertCompiles(output);
    }

    [Fact]
    public void An_Unshipped_Component_Leaves_Behind_The_Shipped_Ones_It_Inherited()
    {
        // IPublish : IPack, ITest in NUKE. Tamp has no IPublish, so the class would otherwise lose Pack and Test.
        var (output, report) = Run(Usings + "class Build : NukeBuild, IPublish\n{\n}\n");

        Assert.Contains("class Build : TampBuild, IPublish, IDotNetTest, IDotNetPack\n", output, StringComparison.Ordinal);
        Assert.Contains("// TAMP-MIGRATE(components.dotnet-bodies): Added IDotNetTest, IDotNetPack: NUKE's IPublish inherits ITest and IPack, and Tamp.Components doesn't ship IPublish. The class implemented them in NUKE, so it still does.\n", output, StringComparison.Ordinal);
        Assert.Contains("using Tamp.Components.NetCli.V10;\n", output, StringComparison.Ordinal);
        Assert.Contains(SolutionMember, output, StringComparison.Ordinal);
        Assert.Contains(ConfigurationMember, output, StringComparison.Ordinal);
        Assert.Contains(ArtifactsMember, output, StringComparison.Ordinal);
        Assert.Contains(report.Sites, s => s.RuleId == "components.unshipped" && s.Outcome == Outcome.Manual);
        // Everything but the unshipped name compiles.
        AssertCompiles(output.Replace("IPublish, ", "", StringComparison.Ordinal));
    }

    [Fact]
    public void A_Haz_Interface_Alone_Needs_No_Bodies_Package()
    {
        var result = Migrate(Usings + "class Build : NukeBuild, IHazSolution\n{\n}\n");
        var output = result.Files[0].Text;

        Assert.Equal(
            "using Tamp;\n" + InterfacesMarker + "using Tamp.Components;\n\nclass Build : TampBuild, IHazSolution\n{\n" + SolutionMember + "}\n",
            output);
        Assert.DoesNotContain(result.Report.Sites, s => s.RuleId == "components.dotnet-bodies");
        Assert.DoesNotContain("NetCli", Project(result), StringComparison.Ordinal);
        AssertCompiles(output);
    }

    [Fact]
    public void A_Component_Reached_Through_The_Builds_Own_Interface_Or_Base_Class_Is_Followed()
    {
        var (output, _) = Run(Usings
            + "interface IMyBuild : ICompile\n{\n}\n\n"
            + "abstract class Shared : NukeBuild, IHazArtifacts\n{\n}\n\n"
            + "class Build : Shared, IMyBuild\n{\n}\n");

        Assert.Contains("interface IMyBuild : IDotNetCompile\n", output, StringComparison.Ordinal);
        // Each member is generated once, on the class that first implements its interface.
        Assert.Contains("abstract class Shared : TampBuild, IHazArtifacts\n{\n" + ArtifactsMember + "}\n", output, StringComparison.Ordinal);
        Assert.Contains("class Build : Shared, IMyBuild\n{\n" + SolutionMember + "\n" + ConfigurationMember + "}\n", output, StringComparison.Ordinal);
        AssertCompiles(output);
    }

    [Fact]
    public void A_Partial_Class_Is_Read_Across_Its_Files()
    {
        var result = new NukeMigrator(Mapping).Migrate([
            new SourceFile("build/Build.cs", Usings + "partial class Build : NukeBuild, IPack\n{\n}\n"),
            new SourceFile("build/Build.Paths.cs", "using Nuke.Common;\nusing Nuke.Common.IO;\n\npartial class Build\n{\n    public AbsolutePath ArtifactsDirectory => RootDirectory / \"out\";\n}\n"),
        ]);

        Assert.DoesNotContain("ArtifactsDirectory", result.Files[0].Text, StringComparison.Ordinal);
        Assert.Contains(SolutionMember + "\n" + ConfigurationMember + "}\n", result.Files[0].Text, StringComparison.Ordinal);
        Assert.DoesNotContain(NukeMigrator.MarkerPrefix, result.Files[1].Text, StringComparison.Ordinal);
        Assert.Empty(Diagnostics(DiagnosticSeverity.Error, NullableContextOptions.Disable, result.Files.Select(f => f.Text).ToArray()));
    }

    [Theory]
    [InlineData(null, 10, null)]
    [InlineData(10, 10, null)]
    [InlineData(11, 11, null)]
    [InlineData(9, 10, " Tamp.Components.NetCli has no V9: V10 is referenced, and its bodies run dotnet through Tamp.NetCli.V10.")]
    [InlineData(8, 10, " Tamp.Components.NetCli has no V8: V10 is referenced, and its bodies run dotnet through Tamp.NetCli.V10.")]
    [InlineData(12, 11, " Tamp.Components.NetCli has no V12: V11 is referenced, and its bodies run dotnet through Tamp.NetCli.V11.")]
    public void The_Bodies_Package_Follows_The_Package_Major(int? requested, int used, string? note)
    {
        var result = Migrate(Usings + "class Build : NukeBuild, ICompile\n{\n}\n", new MigrationOptions(PackageMajor: requested, TampVersion: "1.21.2"));
        var output = result.Files[0].Text;

        Assert.Contains($"using Tamp.Components;\nusing Tamp.Components.NetCli.V{used};\n", output, StringComparison.Ordinal);
        Assert.Contains($"the dotnet bodies are IDotNet* in Tamp.Components.NetCli.V{used}.", output, StringComparison.Ordinal);
        Assert.Contains($"ICompile -> IDotNetCompile (Tamp.Components.NetCli.V{used}). {BodiesText}{note}\n", output, StringComparison.Ordinal);
        Assert.Contains($"    <PackageReference Include=\"Tamp.Components\" Version=\"1.21.2\" />\n    <PackageReference Include=\"Tamp.Components.NetCli.V{used}\" Version=\"1.21.2\" />\n", Project(result), StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ the IHaz* members (#214)

    [Theory]
    [InlineData("    public Solution Solution { get; set; }\n    public Configuration Configuration => Configuration.Release;\n    public AbsolutePath ArtifactsDirectory => RootDirectory / \"out\";\n")]
    [InlineData("    Solution IHazSolution.Solution => null;\n    Configuration IHazConfiguration.Configuration => Configuration.Release;\n    AbsolutePath IHazArtifacts.ArtifactsDirectory => RootDirectory / \"out\";\n")]
    public void A_Build_That_Declares_The_Members_Is_Left_Alone(string members)
    {
        var (output, report) = Run("using Nuke.Common;\nusing Nuke.Common.IO;\nusing Nuke.Common.ProjectModel;\nusing Nuke.Components;\n\nclass Build : NukeBuild, IPack\n{\n" + members + "}\n");

        Assert.Contains("class Build : TampBuild, IDotNetPack\n{\n" + members + "}\n", output, StringComparison.Ordinal);
        Assert.DoesNotContain(report.Sites, s => s.RuleId == "components.haz-members");
        AssertCompiles(output);
    }

    [Fact]
    public void A_Member_That_Cannot_Implement_The_Interface_Is_Forwarded_To()
    {
        // The nuke :setup shape: private injected fields, beside components that read the same names.
        var (output, report) = Run("using Nuke.Common;\nusing Nuke.Common.IO;\nusing Nuke.Common.ProjectModel;\nusing Nuke.Components;\n\n"
            + "class Build : NukeBuild, IPack\n{\n"
            + "    [Solution] readonly Solution Solution;\n"
            + "    [Parameter] readonly Configuration Configuration = IsLocalBuild ? Configuration.Debug : Configuration.Release;\n"
            + "    AbsolutePath ArtifactsDirectory => RootDirectory / \"out\";\n"
            + "}\n");

        const string why = " can't implement {0} (it is a field, or not public), so this forwards to it. NUKE's components didn't read the build's member, they read the interface's default ({1}): confirm they should read this one.\n";
        Assert.Contains(
            "class Build : TampBuild, IDotNetPack\n{\n"
            + "    // TAMP-MIGRATE(components.haz-members): " + HazText + " This build's own Solution" + string.Format(System.Globalization.CultureInfo.InvariantCulture, why, "IHazSolution.Solution", "the injected solution")
            + "    Solution IHazSolution.Solution => Solution;\n\n"
            + "    // TAMP-MIGRATE(components.haz-members): " + HazText + " This build's own Configuration" + string.Format(System.Globalization.CultureInfo.InvariantCulture, why, "IHazConfiguration.Configuration", "a parameter that is Debug on a local build and Release on a server build")
            + "    Configuration IHazConfiguration.Configuration => Configuration;\n\n"
            + "    // TAMP-MIGRATE(components.haz-members): " + HazText + " This build's own ArtifactsDirectory" + string.Format(System.Globalization.CultureInfo.InvariantCulture, why, "IHazArtifacts.ArtifactsDirectory", "RootDirectory / \"artifacts\"")
            + "    AbsolutePath IHazArtifacts.ArtifactsDirectory => ArtifactsDirectory;\n\n"
            + "    [Solution] readonly Solution Solution;\n",
            output, StringComparison.Ordinal);
        Assert.Equal(3, report.Sites.Count(s => s.RuleId == "components.haz-members" && s.Outcome == Outcome.Assisted));
        AssertCompiles(output);
    }

    [Fact]
    public void A_Member_Of_Another_Type_Is_Marked_And_Nothing_Is_Generated_For_It()
    {
        var (output, report) = Run(Usings + "class Build : NukeBuild, ICompile\n{\n    [Parameter] readonly string Configuration = \"Release\";\n}\n");

        Assert.Contains(
            "    // TAMP-MIGRATE(components.haz-members): " + HazText + " This Configuration can't implement IHazConfiguration.Configuration, which is a Configuration."
            + " Add `Configuration IHazConfiguration.Configuration => ...;` to the build class (NUKE's default: a parameter that is Debug on a local build and Release on a server build).\n"
            + "    [Parameter] readonly string Configuration = \"Release\";\n",
            output, StringComparison.Ordinal);
        Assert.DoesNotContain("IHazConfiguration.Configuration =>", output.Replace("`Configuration IHazConfiguration.Configuration => ...;`", "", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains(SolutionMember, output, StringComparison.Ordinal);
        Assert.Contains(report.Sites, s => s.RuleId == "components.haz-members" && s.Outcome == Outcome.Manual);
    }

    // ------------------------------------------------------------------ members Tamp's interfaces lack (#213)

    private const string CompileSettingsText = "NUKE's ICompile.CompileSettings has no Tamp member: Tamp's ICompile declares Compile and CompilePlan(). It added settings to NUKE's dotnet build call. To keep it, implement `CommandPlan ICompile.CompilePlan()` on the build class and return DotNet.Build(s => ...) with those settings; that replaces IDotNetCompile's plan, so restate what it sets (the solution, the configuration, --no-restore).";

    [Fact]
    public void A_Settings_Hook_Is_Marked_With_The_Plan_To_Implement_Not_With_Inline_Advice()
    {
        var (output, report) = Run("using Nuke.Common;\nusing Nuke.Common.Tooling;\nusing Nuke.Common.Tools.DotNet;\nusing Nuke.Components;\n\n"
            + "class Build : NukeBuild, ICompile\n{\n"
            + "    public Configure<DotNetBuildSettings> CompileSettings => _ => _.EnableNoLogo();\n"
            + "    Configure<DotNetBuildSettings> Mine => _ => _.EnableNoLogo();\n"
            + "}\n");

        Assert.Contains("    // TAMP-MIGRATE(components.members): " + CompileSettingsText + "\n", output, StringComparison.Ordinal);
        // The component's hook has no DotNet.Build call in the build to be inlined into; a delegate of the
        // build's own still gets that advice.
        var hook = output[output.IndexOf("    // TAMP-MIGRATE(components.members)", StringComparison.Ordinal)..output.IndexOf("    public Configure<DotNetBuildSettings> CompileSettings", StringComparison.Ordinal)];
        Assert.DoesNotContain("boilerplate.configure-delegate", hook, StringComparison.Ordinal);
        Assert.Single(report.Sites, s => s.RuleId == "boilerplate.configure-delegate");
        Assert.Equal(output.IndexOf("TAMP-MIGRATE(boilerplate.configure-delegate)", StringComparison.Ordinal), output.LastIndexOf("TAMP-MIGRATE(boilerplate.configure-delegate)", StringComparison.Ordinal));
        Assert.True(output.IndexOf("TAMP-MIGRATE(boilerplate.configure-delegate)", StringComparison.Ordinal) > output.IndexOf("CompileSettings =>", StringComparison.Ordinal));
        Assert.Contains(report.Sites, s => s.RuleId == "components.members" && s.Outcome == Outcome.Manual && s.Marker == CompileSettingsText);
    }

    /// <summary>Every hook the mapping lists, declared the two ways a build can: each is marked, at the member.</summary>
    public static TheoryData<string, string> Hooks()
    {
        var data = new TheoryData<string, string>();
        foreach (var i in Mapping.Components.Interfaces)
            foreach (var hook in i.Hooks.Keys)
                data.Add(i.Name, hook);
        return data;
    }

    [Theory]
    [MemberData(nameof(Hooks))]
    public void Every_Hook_Is_Marked_Where_It_Is_Declared(string @interface, string hook)
    {
        var expected = $"    // TAMP-MIGRATE(components.members): NUKE's {@interface}.{hook} has no Tamp member: Tamp's {@interface} declares ";

        var (asExplicit, report) = Run(Usings + $"class Build : NukeBuild, {@interface}\n{{\n    object {@interface}.{hook} => null;\n}}\n");
        Assert.Contains(expected, asExplicit, StringComparison.Ordinal);
        Assert.Contains(report.Sites, s => s.RuleId == "components.members" && s.Outcome == Outcome.Manual && s.Line == 6);

        var (asPublic, _) = Run(Usings + $"class Build : NukeBuild, IPublish, IReportCoverage\n{{\n    public object {hook} => null;\n}}\n");
        Assert.Contains(expected, asPublic, StringComparison.Ordinal);

        // Not a member of anything: the class doesn't implement the interface, or the member can't implement it.
        Assert.DoesNotContain("components.members", Run(Usings + $"class Build : NukeBuild, IHazSolution\n{{\n    public object {hook} => null;\n}}\n").Output, StringComparison.Ordinal);
        Assert.DoesNotContain("components.members", Run(Usings + $"class Build : NukeBuild, {@interface}\n{{\n    object {hook} => null;\n}}\n").Output, StringComparison.Ordinal);
    }

    [Fact]
    public void TestProjects_Is_Marked_At_The_Member()
    {
        var (output, _) = Run("using System.Collections.Generic;\nusing Nuke.Common;\nusing Nuke.Common.ProjectModel;\nusing Nuke.Components;\n\n"
            + "class Build : NukeBuild, ITest\n{\n    IEnumerable<Project> ITest.TestProjects => Solution.GetAllProjects(\"*.Tests\");\n}\n");

        Assert.Contains(
            "    // TAMP-MIGRATE(components.members): NUKE's ITest.TestProjects has no Tamp member: Tamp's ITest declares Test and TestPlan()."
            + " It named the projects NUKE's Test ran dotnet test on, one call each (NUKE leaves it abstract, so every ITest build declares it)."
            + " IDotNetTest runs dotnet test once, on the solution. To test these projects only, implement `CommandPlan ITest.TestPlan()` on the build class when there is one, or declare `[OverridesComponent] public Target Test` and return a DotNet.Test(s => ...) plan per project from its Executes. Otherwise delete the member.\n"
            + "    // TAMP-MIGRATE(injection.project): ",
            output, StringComparison.Ordinal);
        Assert.Contains("\n    IEnumerable<SolutionProject> ITest.TestProjects =>", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("From<IPack>().PackagesDirectory", "NUKE's IPack.PackagesDirectory has no Tamp member: Tamp's IPack declares Pack and PackPlan(). It was where NUKE's Pack wrote packages: ArtifactsDirectory / \"packages\".")]
    [InlineData("this.From<IPack>().PackagesDirectory", "NUKE's IPack.PackagesDirectory has no Tamp member")]
    [InlineData("((ITest)this).TestResultDirectory", "NUKE's ITest.TestResultDirectory has no Tamp member: Tamp's ITest declares Test and TestPlan().")]
    [InlineData("(this as ITest).TestResultDirectory", "NUKE's ITest.TestResultDirectory has no Tamp member")]
    [InlineData("(this as ITest)?.TestResultDirectory", "NUKE's ITest.TestResultDirectory has no Tamp member")]
    [InlineData("From<IPack>().CompileSettingsBase", "NUKE's ICompile.CompileSettingsBase has no Tamp member")] // inherited: named by its own interface
    [InlineData("From<ITest>().ArtifactsDirectory", "NUKE's ITest inherits IHazArtifacts and Tamp's doesn't, so ArtifactsDirectory isn't reachable through ITest: write ((IHazArtifacts)this).ArtifactsDirectory.")]
    [InlineData("From<ICompile>().NotInThisVersion", "ICompile.NotInThisVersion isn't a member of Tamp's ICompile, which declares Compile and CompilePlan(). If it was one of NUKE's, it has no Tamp counterpart; if it is an extension method of the build's own, nothing changes.")]
    public void A_Read_Of_A_Member_Tamp_Lacks_Is_Marked_At_The_Statement(string expression, string marker)
    {
        var (output, report) = Run(Usings + "class Build : NukeBuild, ITest, IPack\n{\n    void M()\n    {\n        var before = 1;\n        var x = " + expression + ";\n    }\n}\n");

        Assert.Contains("        var before = 1;\n        // TAMP-MIGRATE(components.members): " + marker, output, StringComparison.Ordinal);
        Assert.Contains("\n        var x = " + expression + ";\n", output, StringComparison.Ordinal); // the code is not touched
        Assert.Contains(report.Sites, s => s.RuleId == "components.members" && s.Outcome == Outcome.Manual && s.Line == 9);
    }

    [Theory]
    [InlineData("From<IPack>().Pack")]
    [InlineData("From<IPack>().PackPlan()")]
    [InlineData("From<IPack>().ArtifactsDirectory")]
    [InlineData("((IPack)this).Compile")] // inherited in Tamp too
    [InlineData("((ITest)this).Solution")]
    [InlineData("((IHazArtifacts)this).ArtifactsDirectory")]
    [InlineData("(this as ICompile).Configuration")]
    [InlineData("((ICompile)this).ToString()")] // not a component member at all
    [InlineData("((System.IDisposable)this).Dispose")] // not a component
    public void A_Read_Of_A_Member_Tamp_Has_Is_Not_Marked(string expression)
    {
        var (output, _) = Run(Usings + "class Build : NukeBuild, ITest, IPack\n{\n    object M() => " + expression + ";\n}\n");

        Assert.DoesNotContain("components.members", output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_Hook_Of_An_Unshipped_Component_Names_The_Target_To_Write()
    {
        var (output, _) = Run("using Nuke.Common;\nusing Nuke.Common.Tooling;\nusing Nuke.Common.Tools.DotNet;\nusing Nuke.Common.Tools.ReportGenerator;\nusing Nuke.Components;\n\n"
            + "class Build : NukeBuild, IPublish, IReportCoverage\n{\n"
            + "    public Configure<DotNetNuGetPushSettings> PushSettings => _ => _.EnableSkipDuplicate();\n"
            + "    Configure<ReportGeneratorSettings> IReportCoverage.ReportGeneratorSettings => _ => _;\n"
            + "}\n");

        Assert.Contains("    // TAMP-MIGRATE(components.members): NUKE's IPublish.PushSettings configured IPublish's Publish target, and Tamp.Components doesn't ship IPublish. Write Publish on the build class and put these settings in its DotNet.NuGetPush(s => ...) call.\n", output, StringComparison.Ordinal);
        Assert.Contains("    // TAMP-MIGRATE(components.members): NUKE's IReportCoverage.ReportGeneratorSettings configured IReportCoverage's ReportCoverage target, and Tamp.Components doesn't ship IReportCoverage. Write ReportCoverage on the build class and put these settings in its ReportGenerator.Run(tool, s => ...) call (Tamp.ReportGenerator.V5; `tool` is a [NuGetPackage(\"dotnet-reportgenerator-globaltool\", Version = \"<v>\", ExecutableName = \"reportgenerator\")] Tool field).\n", output, StringComparison.Ordinal);
        Assert.DoesNotContain("boilerplate.configure-delegate", output, StringComparison.Ordinal);
    }

    [Fact]
    public void What_The_Markers_Advise_Is_Code_That_Compiles_And_Takes_Effect()
    {
        // A build resolved the way the components.members markers say: a plan implemented on the class, a
        // target overridden for per-project tests, a publish target after Compile, reporting after Test.
        const string resolved = "using System.Collections.Generic;\nusing System.Linq;\nusing Tamp;\nusing Tamp.Components;\nusing Tamp.Components.NetCli.V10;\nusing Tamp.NetCli.V10;\n\n"
            + "public class Build : TampBuild, IDotNetTest, IDotNetPack\n{\n"
            + "    [Solution] public Solution Solution { get; private set; } = null!;\n"
            + "    public Configuration Configuration => Configuration.Release;\n"
            + "    public AbsolutePath ArtifactsDirectory => RootDirectory / \"artifacts\";\n"
            + "    CommandPlan ICompile.CompilePlan() => DotNet.Build(s => s.SetProject(Solution.Path).SetConfiguration(Configuration).SetNoRestore(true));\n"
            + "    CommandPlan IPack.PackPlan() => DotNet.Pack(s => s.SetProject(Solution.Path).SetConfiguration(Configuration).SetNoBuild(true).SetOutput(ArtifactsDirectory / \"packages\"));\n"
            + "    [OverridesComponent] public Target Test => _ => _\n        .DependsOn(nameof(ICompile.Compile))\n"
            + "        .Executes(() => new[] { \"a.Tests\", \"b.Tests\" }.Select(p => DotNet.Test(s => s.SetProject(p).SetNoBuild(true).SetResultsDirectory((RootDirectory / \"artifacts\" / \"test-results\").Value))));\n"
            + "    Target Publish => _ => _.DependsOn(nameof(ICompile.Compile)).Executes(() => DotNet.Publish(s => s.SetProject(Solution.Path)));\n"
            + "    Target Report => _ => _.TriggeredBy(nameof(ITest.Test)).Executes(() => { });\n"
            + "}\n";
        AssertCompiles(resolved);

        // The class's plan is the one the shape's target runs, not IDotNetCompile's.
        var build = Emit(resolved).GetType("Build")!;
        Assert.Equal(build, build.GetInterfaceMap(typeof(ICompile)).TargetMethods.Single(m => m.Name.EndsWith("CompilePlan", StringComparison.Ordinal)).DeclaringType);
        Assert.Equal(build, build.GetInterfaceMap(typeof(IPack)).TargetMethods.Single(m => m.Name.EndsWith("PackPlan", StringComparison.Ordinal)).DeclaringType);
        Assert.Equal(typeof(IDotNetRestore), build.GetInterfaceMap(typeof(IRestore)).TargetMethods.Single(m => m.Name.EndsWith("RestorePlan", StringComparison.Ordinal)).DeclaringType);
    }

    // ------------------------------------------------------------------ target overrides

    private const string OverrideMarker = "    // TAMP-MIGRATE(components.target-override): In Tamp a Target of the same name on the build class overrides the component's target (class precedence, ADR 0020); [OverridesComponent] records that it is deliberate. It replaces the whole target, dependencies included, as reimplementing it did in NUKE.";

    [Theory]
    [InlineData("    Target IPack.Pack => _ => _\n        .Executes(() => { });\n")]
    [InlineData("    public Target Pack => _ => _\n        .Executes(() => { });\n")]
    public void A_Reimplemented_Component_Target_Becomes_A_Class_Override(string target)
    {
        var (output, report) = Run(Usings + "class Build : NukeBuild, IPack\n{\n    /// <summary>Packs.</summary>\n" + target + "}\n");

        Assert.Contains(
            "    /// <summary>Packs.</summary>\n" + OverrideMarker + "\n"
            + "    [OverridesComponent] public Target Pack => _ => _\n        .Executes(() => { });\n",
            output, StringComparison.Ordinal);
        Assert.Contains(report.Sites, s => s.RuleId == "components.target-override" && s.Outcome == Outcome.Assisted);
        AssertCompiles(output);
    }

    [Theory]
    [InlineData("    [OverridesComponent] public Target Pack => _ => _;\n")] // already says so
    [InlineData("    Target Pack => _ => _;\n")] // not public: NUKE refuses to start such a build ("must be marked public to override"), so none exists
    [InlineData("    public Target Publish => _ => _;\n")] // not a component target of this class
    [InlineData("    public Target Test => _ => _;\n")] // ITest isn't implemented
    public void A_Target_That_Overrides_Nothing_Is_Left_Alone(string target)
    {
        var (output, report) = Run(Usings + "class Build : NukeBuild, IPack\n{\n" + target + "}\n");

        Assert.Contains("\n" + ConfigurationMember + "\n" + ArtifactsMember + "\n" + target + "}\n", output, StringComparison.Ordinal);
        Assert.DoesNotContain(report.Sites, s => s.RuleId == "components.target-override");
    }

    [Fact]
    public void An_Explicit_Override_Beside_A_Member_Of_The_Same_Name_Is_Marked_Not_Renamed()
    {
        var (output, report) = Run(Usings + "class Build : NukeBuild, IPack\n{\n    Target IPack.Pack => _ => _;\n    void Pack() { }\n}\n");

        Assert.Contains(OverrideMarker + " This class has another member named Pack, so the override can't take that name: merge the two.\n    Target IPack.Pack => _ => _;\n", output, StringComparison.Ordinal);
        Assert.Contains(report.Sites, s => s.RuleId == "components.target-override" && s.Outcome == Outcome.Manual);
    }

    // ------------------------------------------------------------------ the whole thing, twice

    private const string Corpus = "using System.Collections.Generic;\nusing Nuke.Common;\nusing Nuke.Common.IO;\nusing Nuke.Common.ProjectModel;\nusing Nuke.Common.Tooling;\nusing Nuke.Common.Tools.DotNet;\nusing Nuke.Components;\n\n"
        + "class Build : NukeBuild, ICompile, ITest, IPack, IPublish\n{\n"
        + "    [Parameter] readonly string Configuration = \"Release\";\n"
        + "    public Configure<DotNetBuildSettings> CompileSettings => _ => _.EnableNoLogo();\n"
        + "    public Configure<DotNetNuGetPushSettings> PushSettings => _ => _.EnableSkipDuplicate();\n"
        + "    IEnumerable<Project> ITest.TestProjects => From<IHazSolution>().Solution.GetAllProjects(\"*.Tests\");\n"
        + "    Target IPack.Pack => _ => _\n        .Produces(From<IPack>().PackagesDirectory / \"*.nupkg\")\n        .Executes(() => { });\n"
        + "    Target Clean => _ => _.Executes(() => ((IHazArtifacts)this).ArtifactsDirectory.CreateOrCleanDirectory());\n"
        + "}\n";

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void Running_Twice_Changes_Nothing_And_Still_Reports_What_Is_Unresolved(string eol)
    {
        var input = Corpus.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", eol, StringComparison.Ordinal);
        var (once, first) = Run(input);
        var (twice, second) = Run(once);

        Assert.Equal(once, twice);
        Assert.Empty(second.ChangedFiles);
        if (eol == "\r\n") Assert.DoesNotContain("\n", once.Replace("\r\n", "", StringComparison.Ordinal), StringComparison.Ordinal);

        // The manual sites are found again (the names are still NUKE's while a components marker is left)...
        Assert.Equal(
            first.Sites.Where(s => s.RuleId is "components.members" or "components.unshipped").Select(s => (s.RuleId, s.Marker)).Order(),
            second.Sites.Where(s => s.RuleId is "components.members" or "components.unshipped").Select(s => (s.RuleId, s.Marker)).Order());
        // ...and the settings hooks don't pick up the inline-it advice on the second pass.
        Assert.DoesNotContain(second.Sites, s => s.RuleId == "boilerplate.configure-delegate");
        Assert.DoesNotContain("boilerplate.configure-delegate", twice, StringComparison.Ordinal);
    }

    // The rules of the components handlers, and the identifier rule for what Tamp doesn't ship. Other rules may
    // share the category (INukeBuild has its own); they are not this mapping's to exercise.
    private static readonly string[] ComponentRules = Mapping.Rules
        .Where(r => r.Category == "components" && (r.Handler is not null || r.MatchKind == "component_member" || r.Id == "components.unshipped"))
        .Select(r => r.Id).ToArray();

    [Fact]
    public void The_Components_Rules_Are_The_Six_The_Reference_Names()
    {
        Assert.Equal(
            ["components.dotnet-bodies", "components.haz-members", "components.interfaces", "components.members", "components.target-override", "components.unshipped"],
            ComponentRules.Order());
    }

    [Fact]
    public void Every_Components_Rule_Fires_On_The_Corpus()
    {
        var (_, report) = Run(Corpus);
        var fired = report.Sites.Select(s => s.RuleId).ToHashSet();
        Assert.Empty(ComponentRules.Except(fired));
    }

    [Fact]
    public void A_Tamp_Build_That_Was_Never_NUKEs_Is_Not_Touched()
    {
        // Same names, Tamp's meaning: with no Nuke.Components using and no components marker there is nothing to migrate.
        const string tamp = "using Tamp;\nusing Tamp.Components;\n\nclass Build : TampBuild, ICompile\n{\n"
            + "    public Solution Solution { get; set; }\n    public Configuration Configuration => Configuration.Release;\n"
            + "    public object CompileSettings => null;\n    public CommandPlan RestorePlan() => null;\n    public CommandPlan CompilePlan() => null;\n"
            + "    public Target Compile => _ => _;\n    object M() => ((ICompile)this).CompileSettings;\n}\n";
        var (output, report) = Run(tamp);

        Assert.Equal(tamp, output);
        Assert.Empty(report.Markers);
    }

    // ------------------------------------------------------------------ the mapping's components section, against the real interfaces

    private static readonly Assembly Shapes = typeof(ICompile).Assembly;
    private static readonly Assembly Bodies = typeof(IDotNetCompile).Assembly;

    // Every Tamp.Components.NetCli.V{N} in the tree, with the Tamp.NetCli.V{N} it drives.
    private static readonly Dictionary<int, (Assembly Bodies, Assembly Cli)> BodiesByMajor = new()
    {
        [10] = (Bodies, typeof(DotNet).Assembly),
        [11] = (typeof(Tamp.Components.NetCli.V11.IDotNetCompile).Assembly, typeof(Tamp.NetCli.V11.DotNet).Assembly),
    };
    private const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    public static TheoryData<string> Interfaces() => new(Mapping.Components.Interfaces.Select(i => i.Name));

    [Fact]
    public void The_Mapping_Lists_Every_Tamp_Component_Interface()
    {
        Assert.Equal("Tamp.Components", Mapping.Components.Namespace);
        Assert.Equal(Shapes.GetName().Name, Mapping.Components.Package);
        Assert.Equal(
            Shapes.GetExportedTypes().Where(t => t.IsInterface).Select(t => t.Name).Order(),
            Mapping.Components.Interfaces.Select(i => i.Name).Order());
        Assert.Equal(Mapping.Components.BodiesMajors.Order(), BodiesByMajor.Keys.Order());
        foreach (var (major, (bodies, _)) in BodiesByMajor)
        {
            Assert.Equal(Mapping.Components.BodiesPackageFor(major), bodies.GetName().Name);
            Assert.All(bodies.GetExportedTypes(), t => Assert.Equal(Mapping.Components.BodiesNamespaceFor(major), t.Namespace));
            Assert.Equal(
                bodies.GetExportedTypes().Where(t => t.IsInterface).Select(t => t.Name).Order(),
                Mapping.Components.Interfaces.Where(i => i.HasBody).Select(i => i.To).Order());
        }
    }

    [Theory]
    [MemberData(nameof(Interfaces))]
    public void An_Interface_Entry_Matches_The_Tamp_Interface(string name)
    {
        var entry = Mapping.Components.Interface(name)!;
        var shape = Shapes.GetType($"{Mapping.Components.Namespace}.{name}")!;

        // members: exactly what the shape declares (accessors aside).
        Assert.Equal(
            shape.GetMembers(Declared).Where(m => m is not MethodInfo { IsSpecialName: true } && !m.Name.StartsWith('<')).Select(m => m.Name).Order(),
            entry.Members.Order());
        // tamp_inherits: the shape's own inheritance.
        Assert.Equal(
            shape.GetInterfaces().Select(i => i.Name).Order(),
            Mapping.Components.TampClosure(name).Skip(1).Order());
        // hooks: none of them is reachable through the Tamp shape, or it would not need a marker.
        var reachable = Mapping.Components.TampClosure(name).SelectMany(n => Mapping.Components.Interface(n)!.Members).ToHashSet();
        Assert.Empty(entry.Hooks.Keys.Intersect(reachable));
        Assert.All(entry.Hooks.Values, h => Assert.False(string.IsNullOrWhiteSpace(h.Was)));

        if (entry.HasBody)
        {
            Assert.Equal(typeof(Target), shape.GetProperty(entry.Target!)!.PropertyType);
            var plan = shape.GetMethod(entry.Plan!)!;
            Assert.True(plan.IsAbstract);
            Assert.Equal(typeof(CommandPlan), plan.ReturnType);
            Assert.False(string.IsNullOrWhiteSpace(entry.Sets));
            var call = entry.Call!.Split('.');
            Assert.Equal(nameof(DotNet), call[0]);

            // In every major the tree ships: the body is what implements the plan, and `call` is the wrapper
            // verb the advice tells the user to return.
            foreach (var (major, (bodies, cli)) in BodiesByMajor)
            {
                var body = bodies.GetType($"{Mapping.Components.BodiesNamespaceFor(major)}.{entry.To}");
                Assert.True(body is not null, $"V{major}: no {entry.To}");
                Assert.True(shape.IsAssignableFrom(body));
                Assert.Contains(body!.GetMethods(Declared), m => m.Name.EndsWith("." + entry.Plan, StringComparison.Ordinal));
                // The bodies inherit as the mapping says the shapes do: IDotNetTest brings IDotNetCompile.
                Assert.Equal(
                    Mapping.Components.TampClosure(name).Skip(1).Select(Mapping.Components.Interface).Where(i => i!.HasBody).Select(i => i!.To).Order(),
                    body.GetInterfaces().Where(i => i.Assembly == bodies).Select(i => i.Name).Order());
                var facade = cli.GetType($"{cli.GetName().Name}.{call[0]}")!;
                Assert.Contains(facade.GetMethods(BindingFlags.Public | BindingFlags.Static), m => m.Name == call[1] && m.ReturnType == typeof(CommandPlan));
            }
        }
        else
        {
            Assert.Equal(name, entry.To);
            Assert.Null(entry.Plan);
        }

        // supply: the abstract members, each of the type the entry says.
        Assert.Equal(
            shape.GetProperties(Declared).Where(p => p.GetMethod!.IsAbstract).Select(p => p.Name).Order(),
            entry.Supply.Keys.Order());
        foreach (var (member, supplied) in entry.Supply)
        {
            Assert.Equal(shape.GetProperty(member)!.PropertyType.Name, supplied.Type);
            Assert.Contains($" {supplied.Type} {member} ", supplied.Declaration, StringComparison.Ordinal);
            Assert.StartsWith("public ", supplied.Declaration.Replace("[Solution] ", "", StringComparison.Ordinal).Replace("[Parameter] ", "", StringComparison.Ordinal), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void The_Bodies_Majors_Are_Packages_That_Exist()
    {
        Assert.Equal("dotnet", Mapping.Components.BodiesTool);
        Assert.Contains(Mapping.Tools, t => t.Key == Mapping.Components.BodiesTool);
        Assert.Equal(Bodies.GetName().Name, Mapping.Components.BodiesPackageFor(10));
        Assert.Equal(typeof(IDotNetCompile).Namespace, Mapping.Components.BodiesNamespaceFor(10));

        // src/Tamp.Components.NetCli.V{N}: one project per major the mapping may reference.
        var src = Path.Combine(RepositoryRoot(), "src");
        var shipped = Directory.GetDirectories(src, "Tamp.Components.NetCli.V*")
            .Select(d => int.Parse(Path.GetFileName(d)["Tamp.Components.NetCli.V".Length..], System.Globalization.CultureInfo.InvariantCulture)).Order();
        Assert.Equal(shipped, Mapping.Components.BodiesMajors.Order());
    }

    [Fact]
    public void Unshipped_Entries_Are_Not_Tamp_Interfaces_And_Only_Inherit_Known_Names()
    {
        var unshippedRule = Mapping.Rules.Single(r => r.Id == "components.unshipped");
        foreach (var u in Mapping.Components.Unshipped)
        {
            Assert.Null(Shapes.GetType($"{Mapping.Components.Namespace}.{u.Name}"));
            Assert.Null(Mapping.Components.Interface(u.Name));
            Assert.Contains(u.Name, unshippedRule.Names); // a use of the name is marked by that rule
            Assert.False(string.IsNullOrWhiteSpace(u.Contributes), u.Name); // and the marker says what the build got from it
            Assert.All(u.Targets, t => Assert.Contains(t, u.Contributes, StringComparison.Ordinal));
        }
        foreach (var i in Mapping.Components.Interfaces)
            Assert.All(i.Inherits, b => Assert.NotNull(Mapping.Components.Interface(b)));
    }

    [Fact]
    public void The_Reference_Describes_The_Components_Mapping()
    {
        var reference = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "nuke-migration", "mapping-reference.md"));
        foreach (var i in Mapping.Components.Interfaces)
        {
            Assert.Contains($"`{i.To}`", reference, StringComparison.Ordinal);
            foreach (var hook in i.Hooks.Keys) Assert.Contains($"`{hook}`", reference, StringComparison.Ordinal);
        }
        Assert.Contains("Tamp.Components.NetCli.V{N}", reference, StringComparison.Ordinal);
        foreach (var id in ComponentRules)
            Assert.Contains($"`{id}`", reference, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ helpers

    private static (string Output, MigrationReport Report) Run(string source, MigrationOptions? options = null)
    {
        var result = new NukeMigrator(Mapping, options).Migrate([new SourceFile("build/Build.cs", source)]);
        return (result.Files[0].Text, result.Report);
    }

    private const string Csproj = "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <OutputType>Exe</OutputType>\n    <TargetFramework>net10.0</TargetFramework>\n  </PropertyGroup>\n  <ItemGroup>\n    <PackageReference Include=\"Nuke.Common\" Version=\"9.0.4\" />\n    <PackageReference Include=\"Nuke.Components\" Version=\"9.0.4\" />\n  </ItemGroup>\n</Project>\n";

    private static MigrationResult Migrate(string source, MigrationOptions? options = null)
    {
        var files = new Dictionary<string, string> { ["build/_build.csproj"] = Csproj };
        return new NukeMigrator(Mapping, options ?? new MigrationOptions(TampVersion: "1.21.2"))
            .Migrate([new SourceFile("build/Build.cs", source)], files.Keys, p => files.GetValueOrDefault(p));
    }

    private static string Project(MigrationResult result) => result.Generated.Single(g => g.Path == "build/_build.csproj").Text;

    private static void AssertCompiles(string source, int major = 10)
    {
        var errors = Compilation(NullableContextOptions.Disable, major, source).GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.ToString()).ToList();
        Assert.True(errors.Count == 0, string.Join("\n", errors) + "\n\n" + source);
    }

    private static List<string> Diagnostics(string source, NullableContextOptions nullable, DiagnosticSeverity atLeast) =>
        Diagnostics(atLeast, nullable, source);

    private static List<string> Diagnostics(DiagnosticSeverity atLeast, NullableContextOptions nullable, params string[] sources) =>
        Compilation(nullable, sources).GetDiagnostics()
            .Where(d => d.Severity >= atLeast)
            .Select(d => d.ToString())
            .ToList();

    // The migrated source against the in-tree assemblies the test project references as projects.
    private static CSharpCompilation Compilation(NullableContextOptions nullable, params string[] sources) => Compilation(nullable, 10, sources);

    // ... with the bodies and the dotnet wrapper of one major only, as a migrated build project references them.
    private static CSharpCompilation Compilation(NullableContextOptions nullable, int major, params string[] sources)
    {
        // The trusted platform assemblies include this test project's own dependencies, so the Tamp ones are
        // taken out and only the four a build project would reference go back in.
        var platform = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(p => !Path.GetFileName(p).StartsWith("Tamp.", StringComparison.OrdinalIgnoreCase));
        var references = platform
            .Concat([typeof(TampBuild).Assembly.Location, BodiesByMajor[major].Cli.Location, Shapes.Location, BodiesByMajor[major].Bodies.Location])
            .Distinct()
            .Select(p => MetadataReference.CreateFromFile(p));
        return CSharpCompilation.Create("Migrated",
            sources.Select(s => CSharpSyntaxTree.ParseText(s, new CSharpParseOptions(LanguageVersion.Latest))),
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: nullable));
    }

    private static Assembly Emit(string source)
    {
        using var image = new MemoryStream();
        var result = Compilation(NullableContextOptions.Disable, source).Emit(image);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        return Assembly.Load(image.ToArray());
    }

    private static string RepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Tamp.slnx")) || Directory.Exists(Path.Combine(dir.FullName, ".git")))
                return dir.FullName;
        throw new InvalidOperationException("repository root not found above " + AppContext.BaseDirectory);
    }
}
