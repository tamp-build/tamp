using System.Reflection;
using Microsoft.CodeAnalysis;
using Tamp.Migrate.Report;
using Tamp.Migrate.Rewriting;
using Xunit;

namespace Tamp.Migrate.Tests;

/// <summary>
/// #235: constructs the reviews of the migrator found left wrong or unmarked. Each is either converted to code that
/// compiles, or has a marker over every error it leaves; and a second run changes nothing.
/// </summary>
public sealed partial class ComponentsTests
{
    private const string Header = "using System;\nusing System.Linq;\nusing System.Collections.Generic;\nusing Nuke.Common;\nusing Nuke.Common.IO;\nusing Nuke.Common.ProjectModel;\n\n";

    // The migrated source: stable, and with no error that a marker doesn't stand over.
    private static (string Output, MigrationReport Report) Checked(string source)
    {
        var (output, report) = Run(source);
        AssertStable(output);
        AssertNoneUnflagged(output);
        return (output, report);
    }

    private static (string Output, MigrationReport Report) Converted(string source)
    {
        var (output, report) = Checked(source);
        AssertCompiles(output);
        return (output, report);
    }

    private static void HasMarker(string output, string id, string text = "") =>
        Assert.Contains($"// TAMP-MIGRATE({id}): {text}", output, StringComparison.Ordinal);

    // ------------------------------------------------------------------ Main

    [Theory]
    [InlineData("static int Main() { Console.WriteLine(\"x\"); return Execute<Build>(x => x.Compile); }", "static int Main(string[] args) { Console.WriteLine(\"x\"); return Execute<Build>(args); }")]
    [InlineData("static int Main(string[] arguments) => Execute<Build>(x => x.Compile);", "static int Main(string[] arguments) => Execute<Build>(arguments);")]
    [InlineData("static int Main() { var code = Execute<Build>(x => x.Compile); return code; }", "static int Main(string[] args) { var code = Execute<Build>(args); return code; }")]
    [InlineData("static int Main() => NukeBuild.Execute<Build>(x => x.Compile);", "static int Main(string[] args) => TampBuild.Execute<Build>(args);")]
    [InlineData("static int Main() { try { return Execute<Build>(x => x.Compile); } finally { Console.WriteLine(); } }", "static int Main(string[] args) { try { return Execute<Build>(args); } finally { Console.WriteLine(); } }")]
    public void Main_Keeps_What_Is_Around_Execute(string main, string expected)
    {
        var (output, report) = Converted(Header + $"class Build : NukeBuild\n{{\n    {main}\n    Target Compile => _ => _.Executes(() => {{ }});\n}}\n");
        Assert.Contains($"    {expected}\n", output, StringComparison.Ordinal);
        Assert.Contains("Target Compile => _ => _.Default().Executes", output, StringComparison.Ordinal);
        Assert.Empty(report.Markers);
    }

    [Fact]
    public void Main_Without_A_Default_Target_Takes_The_Arguments_It_Has()
    {
        var (output, _) = Converted(Header + "class Build : NukeBuild\n{\n    static int Main(string[] args) => Execute<Build>();\n    Target Compile => _ => _.Executes(() => { });\n}\n");
        Assert.Contains("Main(string[] args) => Execute<Build>(args);", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Main_On_Another_Class_Is_Converted()
    {
        var (output, _) = Converted(Header + "class Build : NukeBuild\n{\n    public Target Compile => _ => _.Executes(() => { });\n}\n\nclass Program : NukeBuild\n{\n    static int Main() => Build.Execute<Build>(x => x.Compile);\n}\n");
        Assert.Contains("static int Main(string[] args) => Build.Execute<Build>(args);", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("static int Main() { var args = new[] { \"a\" }; return Execute<Build>(x => x.Compile); }")]
    [InlineData("static int Main() { return Go(); static int Go() => Execute<Build>(x => x.Compile); }")]
    [InlineData("static int Main() => Environment.TickCount > 0 ? Execute<Build>(x => x.Compile) : Execute<Build>(x => x.Test);")]
    [InlineData("static int Main() => Start();\n    static int Start() => Execute<Build>(x => x.Compile);")]
    public void A_Main_That_Cannot_Be_Read_Is_Marked(string main)
    {
        var (output, _) = Checked(Header + $"class Build : NukeBuild\n{{\n    {main}\n    Target Compile => _ => _.Executes(() => {{ }});\n    Target Test => _ => _.Executes(() => {{ }});\n}}\n");
        HasMarker(output, "boilerplate.entrypoint-default");
        Assert.DoesNotContain(".Default()\n", WithoutMarkers(output), StringComparison.Ordinal);
    }

    // NUKE reads the command line of the process and never Main's parameter, so a Main can change it and NUKE doesn't care.
    [Theory]
    [InlineData("var rest = args.Length; args = Array.Empty<string>();")]
    [InlineData("args = new[] { \"--foo\" }; Environment.SetEnvironmentVariable(\"X\", args[0]);")]
    [InlineData("args = args.Where(a => a != \"--chatty\").ToArray();")]
    [InlineData("for (var i = 0; i < args.Length; i++) args[i] = args[i].ToUpperInvariant();")]
    [InlineData("Trim(ref args);")]
    [InlineData("Trim(ref (args));")]
    [InlineData("Swap(ref args[0]);")]
    [InlineData("(args, var n) = (new string[0], 1);")]
    [InlineData("args ??= new string[0];")]
    [InlineData("Array.Reverse(args);")]
    [InlineData("Upper(args);")]
    [InlineData("UpperToo(args);")]
    [InlineData("var same = args; same[0] = \"A\";")]
    public void A_Main_That_Changes_Its_Arguments_Is_Marked(string change)
    {
        var (output, _) = Checked(Header + $"class Build : NukeBuild\n{{\n    static void Trim(ref string[] a) {{ a = new string[0]; }}\n    static void Swap(ref string a) {{ a = \"\"; }}\n"
            + "    static void Upper(string[] a) { a[0] = a[0].ToUpperInvariant(); }\n    static void UpperToo(string[] all) => Upper(all);\n"
            + $"    public static int Main(string[] args)\n    {{\n        {change}\n        return Execute<Build>(x => x.A);\n    }}\n    Target A => _ => _.Executes(() => {{ }});\n}}\n");
        HasMarker(output, "boilerplate.entrypoint-default", "Main changes args,");
        Assert.Contains("        return Execute<Build>(x => x.A);\n", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Console.WriteLine(string.Join(\" \", args) + args.Length + args[0]);")]
    [InlineData("var verbose = args.Contains(\"--chatty\"); foreach (var a in args) Console.WriteLine(a);")]
    [InlineData("Show(args); var copy = args.ToArray(); copy[0] = \"\"; Array.Copy(args, copy, 1);")]
    public void A_Main_That_Only_Reads_Its_Arguments_Is_Converted(string read)
    {
        var (output, report) = Converted(Header + "class Build : NukeBuild\n{\n    static void Show(string[] a) => Console.WriteLine(a[0]);\n"
            + $"    public static int Main(string[] args)\n    {{\n        {read}\n        return Execute<Build>(x => x.A);\n    }}\n    Target A => _ => _.Executes(() => {{ }});\n}}\n");
        Assert.Contains("        return Execute<Build>(args);\n", output, StringComparison.Ordinal);
        Assert.Empty(report.Markers);
    }

    [Theory]
    [InlineData("=> Safe.Execute<int>(() => { Console.WriteLine(\"setup\"); return Execute<Build>(x => x.A); });", "Safe.Execute<int>(() => { Console.WriteLine(\"setup\"); return Execute<Build>(args); });")]
    [InlineData("{ var n = Safe.Execute<int>(() => { Console.WriteLine(\"setup\"); return 1; }); return Execute<Build>(x => x.A); }", "Safe.Execute<int>(() => { Console.WriteLine(\"setup\"); return 1; });")]
    [InlineData("{ var n = Conn.Execute<int>(x => 1); return Execute<Build>(x => x.A); }", "Conn.Execute<int>(x => 1);")]
    [InlineData("{ var s = Pick.Execute<Opt>(x => x.A); return Execute<Build>(x => x.A); }", "Pick.Execute<Opt>(x => x.A);")]
    [InlineData("{ var s = Pick.Execute<Build>(x => \"\"); return Execute<Build>(x => x.A); }", "Pick.Execute<Build>(x => \"\");")]
    public void An_Execute_Of_The_Users_Own_Is_Left_Alone(string main, string kept)
    {
        var (output, report) = Converted(Header + $"public class Build : NukeBuild\n{{\n    public static int Main() {main}\n    Target A => _ => _.Executes(() => {{ }});\n}}\n"
            + "static class Safe { public static T Execute<T>(Func<T> f) { try { return f(); } catch (Exception e) { Console.WriteLine(e); throw; } } }\n"
            + "static class Conn { public static T Execute<T>(Func<int, T> f) => f(0); }\npublic class Opt { public string A = \"a\"; }\n"
            + "static class Pick { public static string Execute<T>(Func<T, string> f) where T : new() => f(new T()); }\n");
        Assert.Contains(kept, output, StringComparison.Ordinal);
        Assert.Contains("return Execute<Build>(args);", output, StringComparison.Ordinal);
        Assert.Empty(report.Markers);
    }

    // ------------------------------------------------------------------ [Solution(GenerateProjects = true)]

    [Fact]
    public void Generated_Project_Accessors_Are_Marked_Where_They_Are_Read()
    {
        var (output, report) = Checked(Header + "class Build : NukeBuild\n{\n    [Solution(\"a.sln\", GenerateProjects = true)] readonly Solution Solution;\n"
            + "    AbsolutePath File => Solution.Path;\n    object App => Solution.src.My_App;\n    object Test => this.Solution?.Tests;\n    object Named => Solution.GetProject(\"x\");\n}\n");

        Assert.Contains("    [Solution(\"a.sln\")] readonly Solution Solution;\n", output, StringComparison.Ordinal);
        HasMarker(output, "injection.solution-generated");
        Assert.Contains("    AbsolutePath File => Solution.Path;\n    // TAMP-MIGRATE(injection.solution-generated): ", output, StringComparison.Ordinal);
        Assert.Equal(3, report.Sites.Count(s => s.RuleId == "injection.solution-generated"));
        Assert.DoesNotContain(report.Sites, s => s.RuleId == "injection.solution");
    }

    [Fact]
    public void An_Argument_Tamps_Attribute_Does_Not_Have_Is_Marked()
    {
        var (output, report) = Checked(Header + "class Build : NukeBuild\n{\n    [Parameter(\"Frameworks\", List = true, Separator = \"+\")] readonly string Frameworks;\n    [Solution(SuppressBuildProjectCheck = true)] readonly Solution Solution;\n}\n");
        Assert.Equal(2, report.Sites.Count(s => s.RuleId == "injection.attribute-arguments"));
        Assert.DoesNotContain(report.Sites, s => s.RuleId is "injection.parameter" or "injection.solution");
        HasMarker(output, "injection.attribute-arguments");
    }

    // ------------------------------------------------------------------ inside an interface

    [Fact]
    public void Static_Members_Of_The_Build_Are_Qualified_Inside_An_Interface()
    {
        var (output, report) = Converted(Header + "interface IMine : INukeBuild\n{\n    AbsolutePath Out => RootDirectory / \"out\";\n    AbsolutePath Tmp => this.TemporaryDirectory;\n    bool Ci => IsServerBuild && !IsLocalBuild;\n}\n\nclass Build : NukeBuild, IMine\n{\n    AbsolutePath Here => RootDirectory;\n    AbsolutePath There => NukeBuild.RootDirectory;\n}\n"
            .Replace(" : INukeBuild", "", StringComparison.Ordinal));
        Assert.Contains("Out => TampBuild.RootDirectory / \"out\";", output, StringComparison.Ordinal);
        Assert.Contains("Tmp => TampBuild.TemporaryDirectory;", output, StringComparison.Ordinal);
        Assert.Contains("Ci => (HostProfileBuilder.Build().Ci is not null) && !(HostProfileBuilder.Build().Ci is null);", output, StringComparison.Ordinal);
        Assert.Contains("Here => RootDirectory;", output, StringComparison.Ordinal);
        Assert.Contains("There => TampBuild.RootDirectory;", output, StringComparison.Ordinal);
        Assert.Empty(report.Markers);
    }

    [Fact]
    public void An_Interfaces_Own_RootDirectory_Is_Left_Alone()
    {
        var (output, _) = Converted(Header + "interface IMine\n{\n    AbsolutePath RootDirectory { get; }\n    AbsolutePath Out => RootDirectory / \"out\";\n}\n\nclass Build : NukeBuild\n{\n}\n");
        Assert.Contains("Out => RootDirectory / \"out\";", output, StringComparison.Ordinal);
    }

    [Fact]
    public void The_Build_Project_Paths_Tamp_Lacks_Are_Marked()
    {
        var (output, _) = Checked(Header + "class Build : NukeBuild\n{\n    AbsolutePath Here => BuildProjectDirectory / \"x\";\n}\n");
        HasMarker(output, "paths.build-project");
    }

    // ------------------------------------------------------------------ names that are the build's own

    [Fact]
    public void A_Member_Of_The_Builds_Own_Named_Like_A_Target_List_Is_Not_Marked()
    {
        var (_, report) = Converted(Header + "class Build : NukeBuild\n{\n    List<string> FailedTargets { get; } = new();\n    Target A => _ => _.Executes(() => { FailedTargets.Add(\"x\"); this.FailedTargets.Clear(); });\n}\n");
        Assert.Empty(report.Markers);
    }

    [Theory]
    [InlineData("var FailedTargets = this.FailedTargets.Select(x => x.Name).ToList(); Console.WriteLine(string.Join(\", \", FailedTargets));")]
    [InlineData("var InvokedTargets = base.InvokedTargets; foreach (var t in InvokedTargets) Console.WriteLine(t.Name);")]
    [InlineData("var ScheduledTargets = this.ScheduledTargets.ToList(); foreach (var t in ScheduledTargets) Console.WriteLine(t);")]
    public void A_Local_Does_Not_Make_A_Member_Read_Through_This_The_Builds_Own(string body)
    {
        var (output, _) = Checked(Header + $"class Build : NukeBuild\n{{\n    void Q()\n    {{\n        {body}\n    }}\n}}\n");
        HasMarker(output, "boilerplate.target-lists");
    }

    [Fact]
    public void Nor_Does_It_Hide_One_That_Is()
    {
        var (_, report) = Converted(Header + "class Build : NukeBuild\n{\n    List<string> FailedTargets { get; } = new();\n    void Q() { var FailedTargets = this.FailedTargets.ToList(); }\n}\n");
        Assert.Empty(report.Markers);
    }

    [Fact]
    public void A_Target_List_That_Is_Nukes_Still_Is()
    {
        var (output, _) = Checked(Header + "class Build : NukeBuild\n{\n    bool Any => base.FailedTargets.Any() || InvokedTargets.Any();\n}\n");
        HasMarker(output, "boilerplate.target-lists");
    }

    // ------------------------------------------------------------------ CI host, ForEach, Base, When, DependsOnContext

    [Fact]
    public void An_Injected_Ci_Host_And_What_It_Lacks_Are_Marked()
    {
        var (output, _) = Checked(Header + "using Nuke.Common.CI;\nusing Nuke.Common.CI.GitHubActions;\n\nclass Build : NukeBuild\n{\n    [CI] readonly GitHubActions GitHubActions;\n    string Owner => GitHubActions.RepositoryOwner;\n}\n".Replace("\n\nusing Nuke.Common.CI;", "\nusing Nuke.Common.CI;", StringComparison.Ordinal));
        HasMarker(output, "injection.ci-host");
        HasMarker(output, "injection.ci-host-members");
        Assert.Contains("GITHUB_REPOSITORY_OWNER", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Nukes_ForEach_Is_Marked_And_Lists_Own_Is_Not()
    {
        var source = "using System.Linq;\nusing System.Collections.Generic;\nusing Nuke.Common;\nusing Nuke.Common.Utilities.Collections;\n\nclass Build : NukeBuild\n{\n"
            + "    void Nukes(IEnumerable<string> all) => all.ForEach(x => { });\n    void Lists(List<string> all) => all.ForEach(x => { });\n    void Made(IEnumerable<string> all) => all.ToList().ForEach(x => { });\n}\n";
        var (output, report) = Checked(source);
        Assert.Single(report.Sites, s => s.RuleId == "boilerplate.for-each");
        Assert.Contains("    // TAMP-MIGRATE(boilerplate.for-each): ", output.Split("void Nukes")[0], StringComparison.Ordinal);
        // Without the namespace, ForEach is somebody else's.
        Assert.DoesNotContain(Run(source.Replace("using Nuke.Common.Utilities.Collections;\n", "", StringComparison.Ordinal)).Report.Sites, s => s.RuleId == "boilerplate.for-each");
    }

    [Theory]
    [InlineData("_.When(IsLocalBuild, _ => _.Description(\"x\"))", "target_dsl.when")]
    [InlineData("_.Base().Description(\"x\")", "target_dsl.base")]
    [InlineData("_.DependsOnContext<IThing>()", "target_dsl.depends-on-context")]
    public void Definition_Methods_Tamp_Lacks_Are_Marked(string definition, string rule)
    {
        var (output, _) = Checked(Header + $"interface IThing {{ }}\n\nclass Build : NukeBuild, IThing\n{{\n    Target A => _ => {definition};\n}}\n");
        HasMarker(output, rule);
    }

    [Fact]
    public void Base_And_When_On_Something_Else_Are_Not()
    {
        var (_, report) = Converted(Header + "class Thing\n{\n    public Thing Base() => this;\n    public Thing When(bool x, Func<Thing, Thing> f) => f(this);\n}\n\nclass Build : NukeBuild\n{\n    object T => new Thing().Base().When(true, t => t);\n}\n");
        Assert.Empty(report.Markers);
    }

    // ------------------------------------------------------------------ a target redeclared in a derived interface

    private const string Zips = OnlyNuke + "public interface IZip\n{\n    Target Zip => _ => _.Executes(() => { });\n}\n\npublic interface IBetterZip : IZip\n{\n    new Target Zip => _ => _.Executes(() => { });\n}\n\n";

    [Fact]
    public void A_Target_Redeclared_In_A_Derived_Interface_Is_Marked()
    {
        var (output, _) = Checked(Zips + "public class Build : NukeBuild, IBetterZip\n{\n}\n");
        HasMarker(output, "target_dsl.redeclared-target");
        // What it says, asked of Tamp: as written the build doesn't start, and declared explicitly it does.
        Assert.Contains("Ambiguous", Assert.Throws<TargetInvocationException>(() => Targets(output)).InnerException!.Message, StringComparison.Ordinal);
        Assert.Contains("Zip", Targets(output.Replace("    new Target Zip", "    Target IZip.Zip", StringComparison.Ordinal)));
    }

    [Fact]
    public void It_Is_Not_When_The_Class_Has_The_Target_Itself()
    {
        var (output, report) = Checked(Zips + "public class Build : NukeBuild, IBetterZip\n{\n    [OverridesComponent] public Target Zip => _ => _.Executes(() => { });\n}\n".Replace("[OverridesComponent] ", "", StringComparison.Ordinal));
        Assert.DoesNotContain(report.Sites, s => s.RuleId == "target_dsl.redeclared-target");
        Assert.NotNull(output);
    }

    private static IEnumerable<string> Targets(string source)
    {
        var build = Activator.CreateInstance(Emit(source).GetType("Build")!)!;
        return ((IReadOnlyDictionary<string, TargetSpec>)typeof(TampBuild).GetMethod("CollectTargets", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [build])!).Keys;
    }

    // ------------------------------------------------------------------ bodies a helper adds

    [Theory]
    [InlineData("Built(_).Executes(() => { })", true)]
    [InlineData("_.Built().Executes(() => { })", true)]
    [InlineData("_.Executes(() => { }).Built()", false)]
    public void Bodies_Added_By_A_Helper_Count_In_Their_Place(string definition, bool marked)
    {
        var build = "class Build : NukeBuild\n{\n    Target A => _ => " + definition + ";\n"
            + (definition.StartsWith("Built", StringComparison.Ordinal) ? "    ITargetDefinition Built(ITargetDefinition _) => _.Executes(() => DotNetBuild());\n}\n" : "}\n");
        var helper = "using Nuke.Common;\nusing static Nuke.Common.Tools.DotNet.DotNetTasks;\n\nstatic class Helpers\n{\n    public static ITargetDefinition Built(this ITargetDefinition _) => _.Executes(() => DotNetBuild());\n}\n";
        var files = Migrated(new Dictionary<string, string>
        {
            ["build/Build.cs"] = "using Nuke.Common;\nusing static Nuke.Common.Tools.DotNet.DotNetTasks;\n\n" + build,
            ["build/Helpers.cs"] = helper,
        });
        Assert.Equal(marked, files["build/Build.cs"].Contains("    // TAMP-MIGRATE(target_dsl.executes-order): ", StringComparison.Ordinal));
        Assert.DoesNotContain("executes-order", files["build/Helpers.cs"], StringComparison.Ordinal);
    }

    // Each helper calls the next one twice: 2^60 paths, 61 methods. Without a result kept per method this does not end.
    [Fact]
    public async Task Helpers_That_Call_Each_Other_Are_Read_Once_Each()
    {
        const int Levels = 60;
        var source = "using Nuke.Common;\nusing static Nuke.Common.Tools.DotNet.DotNetTasks;\n\nclass Build : NukeBuild\n{\n"
            + string.Concat(Enumerable.Range(0, Levels).Select(i => $"    ITargetDefinition H{i}(ITargetDefinition d) => H{i + 1}(H{i + 1}(d));\n"))
            + $"    ITargetDefinition H{Levels}(ITargetDefinition d) => d.Executes(() => DotNetBuild());\n    Target Q => _ => H0(_).Executes(() => {{ }});\n}}\n";

        var (output, _) = await Task.Run(() => Run(source, new MigrationOptions(TampVersion: "1.21.2"))).WaitAsync(TimeSpan.FromMinutes(2));

        HasMarker(output, "target_dsl.executes-order");
    }

    // ------------------------------------------------------------------ components

    [Fact]
    public void A_Component_Through_An_Alias_Gets_Its_Body()
    {
        var (output, _) = Converted("using Nuke.Common;\nusing Pk = Nuke.Components.IPack;\n\npublic class Build : NukeBuild, Pk\n{\n}\n");
        Assert.Contains("class Build : TampBuild, Tamp.Components.NetCli.V10.IDotNetPack", output, StringComparison.Ordinal);
        Assert.Contains("using Pk = Tamp.Components.IPack;", output, StringComparison.Ordinal);
    }

    [Fact]
    public void An_Unshipped_Component_Through_An_Alias_Is_Marked()
    {
        var (output, _) = Checked("using Nuke.Common;\nusing Pub = Nuke.Components.IPublish;\n\npublic class Build : NukeBuild, Pub\n{\n}\n");
        HasMarker(output, "components.unshipped");
    }

    [Fact]
    public void IReportTestCount_Was_Never_Nukes()
    {
        Assert.DoesNotContain("IReportTestCount", Mapping.Rule("components.unshipped").Names);
        Assert.Empty(Run(OnlyNuke + "class Build : NukeBuild, IReportTestCount\n{\n}\n").Report.Markers);
    }

    [Theory]
    [InlineData("IPack Self() => this;", "var p = Self();\n        var d = p.PackagesDirectory;", true)]
    [InlineData("IPack Self() => this;", "var d = Self().PackagesDirectory;", true)]
    [InlineData("dynamic Self() => this;", "var p = Self();\n        var d = p.PackagesDirectory;", true)]
    [InlineData("class Own { public string PackagesDirectory; }\n    Own Self() => new();", "var p = Self();\n        var d = p.PackagesDirectory;", false)]
    public void A_Read_Through_A_Value_Of_Unstated_Type_Is_Marked_Unless_The_Type_Is_The_Builds(string member, string statements, bool marked)
    {
        var (output, _) = Checked("using Nuke.Common;\nusing Nuke.Common.IO;\nusing Nuke.Components;\n\npublic class Build : NukeBuild, IPack\n{\n    " + member
            + "\n    Target A => _ => _.Executes(() =>\n    {\n        " + statements + "\n    });\n}\n");
        Assert.Equal(marked, output.Contains(MembersMarker, StringComparison.Ordinal));
    }

    // Already so before #235: an interface's parameter is not bound, and says so.
    [Fact]
    public void A_Parameter_On_An_Interface_Is_Marked()
    {
        var (output, _) = Run(OnlyNuke + "interface IFeed\n{\n    [Parameter] string Feed => null;\n}\n\nclass Build : NukeBuild, IFeed\n{\n}\n");
        HasMarker(output, "injection.parameter-unbound");
    }

    // ------------------------------------------------------------------ what the run says

    [Fact]
    public void Code_In_An_Inactive_Branch_Is_Warned_About_While_The_Build_Is_Nukes()
    {
        var source = Header + "class Build : NukeBuild\n{\n#if CI\n    Target A => _ => _.OnlyWhenStatic(() => true);\n#endif\n#if OTHER\n    int plain;\n#endif\n}\n";
        var first = new NukeMigrator(Mapping).Migrate([new SourceFile("build/Build.cs", source)]);
        var warning = Assert.Single(first.Warnings);
        Assert.StartsWith("build/Build.cs:11: ", warning, StringComparison.Ordinal);
        Assert.Contains("#if", warning, StringComparison.Ordinal);
        Assert.False(first.AlreadyMigrated);

        var second = new NukeMigrator(Mapping).Migrate([first.Files[0]]);
        Assert.Empty(second.Warnings);
        Assert.True(second.AlreadyMigrated);
    }
}
