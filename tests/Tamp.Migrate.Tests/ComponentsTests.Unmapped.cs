using System.Reflection;
using Tamp.Migrate.Report;
using Tamp.Migrate.Rewriting;
using Xunit;

namespace Tamp.Migrate.Tests;

/// <summary>
/// #229 and the silent cases of #311: what the migration left behind without a word. A NUKE name no row of the mapping
/// converts, the default target of a build with a base class, the members NUKE's build class had, and what the
/// build's own `using`s bring in.
/// </summary>
public sealed partial class ComponentsTests
{
    private static string InTarget(string usings, string statement, string members = "") =>
        $"using System;\nusing System.Linq;\nusing Nuke.Common;\n{usings}\nclass Build : NukeBuild\n{{\n    public static int Main() => Execute<Build>(x => x.A);\n{members}    Target A => _ => _.Executes(() =>\n    {{\n        {statement}\n    }});\n}}\n";

    private static void MarkerIsAbove(string output, string id, string statement)
    {
        var lines = output.Split('\n').Select(l => l.Trim()).ToList();
        var at = lines.FindIndex(l => l.StartsWith(statement, StringComparison.Ordinal));
        Assert.True(at > 0, $"no line starts with: {statement}\n\n{output}");
        Assert.StartsWith($"// TAMP-MIGRATE({id}): ", lines[at - 1], StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ names with no mapping (#229)

    [Theory]
    // A tool family the mapping lists as a gap, one it doesn't know, and one it has, for what isn't a call.
    [InlineData("using static Nuke.Common.Tools.NuGet.NuGetTasks;\n", "NuGetPack(s => s);", "gap.nuget-exe", "NuGetPack")]
    [InlineData("using Nuke.Common.Tools.Chocolatey;\n", "ChocolateyTasks.ChocolateyPush(s => s);", "gap.chocolatey", "ChocolateyTasks.ChocolateyPush")]
    [InlineData("using static Nuke.Common.Tools.SignTool.SignToolTasks;\n", "var o = SignTool(s => s);", "boilerplate.unmapped-tool", "SignTool")]
    [InlineData("using Nuke.Common.Tools.SignTool;\n", "SignToolTasks.SignTool(s => s);", "boilerplate.unmapped-tool", "SignToolTasks.SignTool")]
    [InlineData("using Nuke.Common.Tools.SignTool;\n", "Func<SignToolSettings, object> c = s => s;", "boilerplate.unmapped-tool", "SignToolSettings")]
    [InlineData("using Nuke.Common.Tools.DotNet;\n", "Console.WriteLine(DotNetTasks.DotNetPath);", "tool.dotnet", "DotNetTasks.DotNetPath")]
    [InlineData("using static Nuke.Common.Tools.Slack.SlackTasks;\n", "SendSlackMessage(m => m, \"https://x\");", "gap.slack", "SendSlackMessage")]
    // Classes and types that are no tool's.
    [InlineData("using static Nuke.Common.Tooling.ProcessTasks;\n", "StartProcess(\"git\", \"status\");", "boilerplate.unmapped-name", "StartProcess")]
    [InlineData("using Nuke.Common.Tooling;\n", "ProcessTasks.StartProcess(\"git\", \"status\");", "boilerplate.unmapped-name", "ProcessTasks.StartProcess")]
    [InlineData("using Nuke.Common.Tooling;\n", "bool std = OutputType.Std != default;", "boilerplate.unmapped-name", "OutputType.Std")]
    [InlineData("using Nuke.Common.Tooling;\n", "Func<Output, string> text = o => o.Text;", "boilerplate.unmapped-name", "Output")]
    [InlineData("using Nuke.Common.IO;\n", "HttpTasks.HttpDownloadFile(\"https://x\", RootDirectory / \"x\");", "boilerplate.unmapped-name", "HttpTasks.HttpDownloadFile")]
    [InlineData("using static Nuke.Common.EnvironmentInfo;\n", "if (IsWin) Console.WriteLine(1);", "boilerplate.unmapped-name", "IsWin")]
    [InlineData("", "Assert.True(true);", "boilerplate.unmapped-name", "Assert.True")]
    [InlineData("using static Nuke.Common.ControlFlow;\n", "SuppressErrors(() => { });", "boilerplate.unmapped-name", "SuppressErrors")]
    [InlineData("using Nuke.Common.Tooling;\n", "try { } catch (ProcessException) { }", "boilerplate.unmapped-name", "ProcessException")]
    public void A_Nuke_Name_With_No_Mapping_Is_Marked_Where_It_Is_Used(string usings, string statement, string id, string name)
    {
        var (output, report) = Checked(InTarget(usings, statement));

        MarkerIsAbove(output, id, statement);
        HasMarker(output, id, name + ": ");
        Assert.Contains(report.Markers, m => m.RuleId == id && m.Marker!.StartsWith(name + ": ", StringComparison.Ordinal));
        Assert.Contains($"        {statement}\n", output, StringComparison.Ordinal); // marked, not changed
    }

    [Fact]
    public void Several_Unmapped_Names_Of_One_Statement_Share_A_Marker()
    {
        var (output, _) = Checked(InTarget("using Nuke.Common.Tools.NuGet;\n", "", "    NuGetPackSettings Quiet(NuGetPackSettings s) => s.SetVerbosity(NuGetVerbosity.Quiet);\n"));
        HasMarker(output, "gap.nuget-exe", "NuGetPackSettings, NuGetVerbosity.Quiet: ");
        Assert.Single(output.Split('\n'), l => l.Contains("(gap.nuget-exe): NuGetPackSettings", StringComparison.Ordinal));
    }

    [Fact]
    public void An_Unmapped_Attribute_Is_Marked()
    {
        var (output, _) = Checked(InTarget("using Nuke.Common.Tooling;\n", "", "    [LatestNuGetVersion(\"x\")] readonly string Latest;\n    [Required] [Parameter] readonly string Feed;\n"));
        HasMarker(output, "boilerplate.unmapped-name", "[LatestNuGetVersion]: ");
        HasMarker(output, "boilerplate.unmapped-name", "[Required]: ");
    }

    [Fact]
    public void A_Class_Derived_From_A_Nuke_Attribute_Is_Marked()
    {
        var (output, _) = Checked("using Nuke.Common;\nusing Nuke.Common.CI.GitHubActions;\n\nclass MineAttribute : GitHubActionsAttribute { }\n\nclass Build : NukeBuild { }\n");
        MarkerIsAbove(output, "boilerplate.own-ci-generator", "class MineAttribute");
    }

    [Theory] // the call has a marker that says all of it
    [InlineData("", "    Target B => _ => _.WhenSkipped(DependencyBehavior.Skip);\n", "DependencyBehavior")]
    [InlineData("using Nuke.Common.Tools.Docker;\nusing static Nuke.Common.Tools.Docker.DockerTasks;\n", "    void Up() { DockerBuild(s => s.SetProgress(DockerProgressType.plain)); }\n", "DockerProgressType")]
    public void An_Argument_Of_A_Marked_Call_Gets_No_Marker_Of_Its_Own(string usings, string member, string name)
    {
        var (output, report) = Checked(InTarget(usings, "", member));
        Assert.Contains(name, output, StringComparison.Ordinal);
        Assert.DoesNotContain(report.Markers, m => m.Marker!.StartsWith(name, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("AzurePipelines")]
    [InlineData("TeamCity")]
    [InlineData("GitHubActions")]
    public void The_Host_Classes_Of_Nuke_Are_Marked_Where_They_Are_Used(string host)
    {
        var (output, _) = Checked(InTarget($"using Nuke.Common.CI.{host};\n", $"Console.WriteLine({host}.Instance);", $"    {host} Server => {host}.Instance;\n    [CI] readonly {host} Injected;\n"));
        MarkerIsAbove(output, "injection.ci-host", "Console.WriteLine(");
        MarkerIsAbove(output, "injection.ci-host", $"{host} Server");
        Assert.Equal(3, output.Split("TAMP-MIGRATE(injection.ci-host)").Length - 1); // the attribute's own marker is enough for its field
    }

    // Names of the build's own that only look like NUKE's, and NUKE's names without the using that would make them so.
    [Theory]
    [InlineData("using static Nuke.Common.Tools.NuGet.NuGetTasks;\n", "    static void NuGetHello() { }\n    void M() { NuGetHello(); var NuGetX = 1; Console.WriteLine(NuGetX); Func<int> NuGetF = () => 1; NuGetF(); }\n")]
    [InlineData("using Nuke.Common.Tooling;\n", "    enum OutputType { Std }\n    object T => OutputType.Std;\n")]
    [InlineData("using Nuke.Common.Tooling;\n", "    class ProcessTasks { public static void StartProcess(string a) { } }\n    void M() => ProcessTasks.StartProcess(\"x\");\n")]
    [InlineData("", "    int Verbosity => 1;\n    static string TryGetValue(Func<string> f) => f();\n    string M() => TryGetValue(() => \"x\") + Verbosity;\n")]
    [InlineData("", "    int ExitCode(System.Diagnostics.Process process) => process.ExitCode;\n    void Set() { var o = new { IsFailing = true, Verbosity = 1 }; Console.WriteLine(o.IsFailing); }\n")]
    [InlineData("using System.Collections.Generic;\n", "    bool M(Dictionary<string, string> d) => d.TryGetValue(\"x\", out _);\n")]
    public void The_Builds_Own_Names_Are_Not_Marked(string usings, string members)
    {
        var source = InTarget(usings, "", members);
        var (output, report) = Checked(source);
        Assert.DoesNotContain(report.Markers, m => m.RuleId.StartsWith("boilerplate.", StringComparison.Ordinal) && m.RuleId != "boilerplate.usings");
        Assert.DoesNotContain(report.Markers, m => m.RuleId.StartsWith("gap.", StringComparison.Ordinal) && m.Marker!.Contains("NuGet", StringComparison.Ordinal) && m.Marker.Contains(": reached", StringComparison.Ordinal));
        Assert.Contains(members, output, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ what NUKE's build class had

    [Theory]
    [InlineData("Console.WriteLine(Verbosity);")]
    [InlineData("if (IsFailing) Console.WriteLine(1);")]
    [InlineData("Console.WriteLine(this.ExitCode);")]
    public void A_Member_Tamps_Build_Class_Does_Not_Have_Is_Marked(string statement)
    {
        var (output, _) = Checked(InTarget("", statement));
        MarkerIsAbove(output, "boilerplate.build-members", statement);
    }

    [Fact]
    public void TryGetValue_Of_An_Interface_Is_Marked()
    {
        var (output, _) = Checked(OnlyNuke + "interface IFeed : INukeBuild\n{\n    [Parameter] string Feed => TryGetValue(() => Feed) ?? \"x\";\n    [Parameter] int? Count => this.TryGetValue<int?>(() => Count);\n}\n");
        MarkerIsAbove(output, "boilerplate.try-get-value", "[Parameter] string Feed");
        MarkerIsAbove(output, "boilerplate.try-get-value", "[Parameter] int? Count");
    }

    [Fact]
    public void A_Static_Import_Of_NukeBuild_Is_Written_Out()
    {
        const string Source = "using System;\nusing Nuke.Common;\nusing Nuke.Common.IO;\nusing static Nuke.Common.NukeBuild;\n\nclass Build : NukeBuild\n{\n    AbsolutePath Out => RootDirectory / \"out\";\n}\n\n"
            + "static class Paths\n{\n    public static AbsolutePath Temp => TemporaryDirectory;\n    public static AbsolutePath Src => RootDirectory / \"src\";\n    public static bool Here => IsLocalBuild && !IsServerBuild;\n}\n";
        var (output, report) = Converted(Source);
        Assert.Empty(report.Markers);
        Assert.DoesNotContain("using static", output, StringComparison.Ordinal);
        Assert.Contains("Out => RootDirectory / \"out\";", output, StringComparison.Ordinal); // inherited in the build class
        Assert.Contains("Temp => TampBuild.TemporaryDirectory;", output, StringComparison.Ordinal);
        Assert.Contains("Src => TampBuild.RootDirectory / \"src\";", output, StringComparison.Ordinal);
    }

    [Fact]
    public void IsLocalBuild_Of_The_Build_Class_Read_By_Another_Class_Is_Converted()
    {
        var (output, report) = Converted(OnlyNuke + "class Build : NukeBuild { }\n\nstatic class M\n{\n    public static bool Here => Build.IsLocalBuild;\n    public static string Root => Build.RootDirectory;\n}\n");
        Assert.Empty(report.Markers);
        Assert.DoesNotContain("Build.IsLocalBuild", output, StringComparison.Ordinal); // protected in Tamp: CS0122
        Assert.Contains("Root => Build.RootDirectory;", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("class Build : BaseBuild { }\nabstract class BaseBuild : NukeBuild\n{\n    public static new bool IsLocalBuild => false;\n}\n")]
    [InlineData("class Build : Mid { }\nabstract class Mid : Lib.BaseBuild { }\nnamespace Lib\n{\n    abstract class BaseBuild : NukeBuild\n    {\n        public static new string IsLocalBuild => \"mine\";\n    }\n}\n")]
    [InlineData("class Build : BaseBuild<int> { }\nabstract class BaseBuild<T> : NukeBuild\n{\n    public new const bool IsLocalBuild = false;\n}\n")]
    public void An_IsLocalBuild_That_A_Base_Of_The_Build_Declares_Is_Its_Own(string classes)
    {
        var (output, report) = Checked(OnlyNuke + "static class M\n{\n    public static object Here => Build.IsLocalBuild;\n}\n\n" + classes);
        Assert.Contains("    public static object Here => Build.IsLocalBuild;\n", output, StringComparison.Ordinal);
        Assert.Empty(report.Markers);
    }

    [Fact]
    public void IsLocalBuild_Of_A_Build_Whose_Base_Is_Not_In_The_Files_Is_Marked()
    {
        var (output, _) = Run(OnlyNuke + "class Build : Ext.BaseBuild\n{\n    Target A => _ => _.Executes(() => { });\n}\n\nstatic class M\n{\n    public static bool Here => Build.IsLocalBuild;\n}\n");
        MarkerIsAbove(output, "injection.is-local-build", "public static bool Here => Build.IsLocalBuild;");
        Assert.Contains("Build derives from Ext.BaseBuild, which isn't in the build's files", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("global::Build.IsLocalBuild")]
    [InlineData("global::My.Ns.Build.IsServerBuild")]
    [InlineData("My.Ns.Build.IsServerBuild")]
    [InlineData("B.IsLocalBuild")]
    public void IsLocalBuild_On_A_Qualified_Build_Class_Is_Converted(string read)
    {
        var (output, report) = Converted("using System;\nusing Nuke.Common;\nusing B = Build;\n\nclass Build : NukeBuild { }\nnamespace My.Ns { class Build : NukeBuild { } }\nnamespace Zed { class Build { public static bool IsLocalBuild => true; } }\n\n"
            + $"static class M\n{{\n    public static bool Here => {read};\n    public static string Name => nameof({read});\n    public static bool Other => Zed.Build.IsLocalBuild && global::Zed.Build.IsLocalBuild;\n}}\n");
        Assert.Empty(report.Markers);
        Assert.DoesNotContain(read, output, StringComparison.Ordinal);
        Assert.Contains($"Name => \"{read.Split('.')[^1]}\";", output, StringComparison.Ordinal);
        Assert.Contains("Other => Zed.Build.IsLocalBuild && global::Zed.Build.IsLocalBuild;", output, StringComparison.Ordinal); // not a build class
    }

    [Fact]
    public void IsLocalBuild_On_A_Qualified_Build_Class_With_An_Unknown_Base_Is_Marked()
    {
        var (output, _) = Run(OnlyNuke + "class Build : Ext.BaseBuild\n{\n    Target A => _ => _.Executes(() => { });\n}\n\nstatic class M\n{\n    public static bool Here => global::Build.IsLocalBuild;\n}\n");
        MarkerIsAbove(output, "injection.is-local-build", "public static bool Here => global::Build.IsLocalBuild;");
    }

    // ------------------------------------------------------------------ an Execute<T> of the build's own

    private static string WithExecute(string own, string body = "", string main = "Execute<Build>(x => x.Pack)", string before = "") =>
        "using System;\n" + OnlyNuke + $"{before}class Build : NukeBuild\n{{\n    public static int Main() => {main};\n    {own}\n    void Q() {{ {body} }}\n    string Name => \"n\";\n    Target Pack => _ => _.Executes(() => {{ }});\n}}\n";

    /// <summary>C# calls the one of the build class only if it can take the arguments, and else NUKE's.</summary>
    [Theory]
    [InlineData("static int Execute<T>(int n) => n;", "Execute<Build>(3);")]
    [InlineData("static int Execute<T>(string a, int n) => n;", "Execute<Build>(\"a\", 3);")]
    [InlineData("static int Execute<T>() => 0;", "Execute<Build>();")]
    [InlineData("static int Execute<T>(T value) => 0;", "Execute<string>(\"a\");")]
    [InlineData("static int Execute<T>(Func<T, int> f) => 0;", "Execute<string>(x => x.Length);")]
    [InlineData("static int Execute<T>(Func<int, T, int> f) => 0;", "Execute<string>((n, x) => n);")]
    [InlineData("static int Execute<T>(string[] a) => 0; static int Execute<T>(int n, int m = 0) => 0;", "Execute<string>(1);")]
    [InlineData("static int Execute(Func<Build, Target> f) => 0;", "Execute(x => x.Pack);")]
    public void A_Call_The_Builds_Own_Execute_Cannot_Take_Is_For_Nukes(string own, string body)
    {
        var (output, report) = Converted(WithExecute(own, body));
        Assert.Empty(report.Markers);
        Assert.Contains("Main(string[] args) => Execute<Build>(args);", output, StringComparison.Ordinal);
        Assert.Contains("_.Default()", output, StringComparison.Ordinal);
        Assert.Contains(own, output, StringComparison.Ordinal);
        Assert.Contains($"{{ {body} }}", output, StringComparison.Ordinal);
    }

    [Fact]
    public void An_Execute_Of_A_Base_In_The_Files_Is_Looked_At_Too()
    {
        var (output, _) = Converted(OnlyNuke + "abstract class BaseBuild : NukeBuild\n{\n    protected static int Execute<T>(int n) => n;\n}\n\nclass Build : BaseBuild\n{\n    public static int Main() => Build.Execute<Build>(x => x.Pack);\n    int Q() => Execute<Build>(3) + Build.Execute<Build>(4);\n    Target Pack => _ => _.Executes(() => { });\n}\n");
        Assert.Contains("Main(string[] args) => Build.Execute<Build>(args);", output, StringComparison.Ordinal);
        Assert.Contains("Q() => Execute<Build>(3) + Build.Execute<Build>(4);", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("static int Execute<T>(Func<T, Target> f) => 0;")]
    [InlineData("static int Execute<T>(params System.Linq.Expressions.Expression<Func<T, Target>>[] f) => 0;")]
    [InlineData("static int Execute<T>(Func<T, object> f, int n = 0) => 0;")]
    public void A_Call_The_Builds_Own_Execute_Takes_Is_Left(string own)
    {
        var (output, report) = Checked(WithExecute(own));
        Assert.Contains("    public static int Main() => Execute<Build>(x => x.Pack);\n", output, StringComparison.Ordinal);
        Assert.Empty(report.Markers);
    }

    /// <summary>A delegate of the build's own, and a member that is no target: what the lambda gives isn't looked up.</summary>
    [Theory]
    [InlineData("static int Execute<T>(Pick<T> f) => 0;", "", "Execute<Build>(x => x.Pack)", "public static int Main() =>")]
    [InlineData("static int Execute<T>(Func<T, string> f) => 0;", "Execute<Build>(x => x.Name);", "0", "Execute<Build>(x => x.Name); }")]
    public void A_Call_That_May_Be_For_Either_Is_Left_And_Marked(string own, string body, string main, string at)
    {
        var (output, report) = Checked(WithExecute(own, body, main, "delegate object Pick<T>(T build);\n"));
        MarkerIsAbove(output, "boilerplate.entrypoint-default", at);
        Assert.Contains("The build declares an Execute<T> of its own", Assert.Single(report.Markers).Marker, StringComparison.Ordinal);
        Assert.DoesNotContain("Execute<Build>(args)", output, StringComparison.Ordinal);
    }

    /// <summary>The build is Tamp's by then: a call written since, or one whose marker was settled, is not NUKE's.</summary>
    [Fact]
    public void In_A_Migrated_Build_Only_A_Marked_Call_Is_Marked()
    {
        var once = Checked(WithExecute("static int Execute<T>(Pick<T> f) => 0;", before: "delegate object Pick<T>(T build);\n")).Output;
        var settled = string.Join('\n', once.Split('\n').Where(l => !l.Contains("TAMP-MIGRATE(boilerplate.entrypoint-default)", StringComparison.Ordinal)));
        Assert.NotEqual(once, settled);
        Assert.Equal(settled, Run(settled).Output);
    }

    // ------------------------------------------------------------------ names of the list that are somebody else's

    [Theory]
    [InlineData("using Nuke.Common.Tooling;\n", "IOptions<string> o = null;")]
    [InlineData("using Nuke.Common.Tools.CloudFoundry;\n", "var s = new Stack<int>();")]
    [InlineData("using Nuke.Common.Utilities.Collections;\n", "LookupTable<int> t = null;")]
    public void A_Generic_Type_Is_Not_The_One_Of_Nukes_With_Another_Arity(string usings, string statement)
    {
        var (output, _) = Run(InTarget(usings, statement));
        Assert.DoesNotContain("boilerplate.unmapped", output, StringComparison.Ordinal);
        Assert.DoesNotContain("(gap.", output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_Generic_Type_Of_Nukes_Is_Marked()
    {
        var (output, _) = Checked(InTarget("using Nuke.Common.Utilities.Collections;\n", "LookupTable<int, string> t = null;"));
        HasMarker(output, "boilerplate.unmapped-name", "LookupTable: ");
    }

    [Theory]
    [InlineData("[System.Serializable] class M { [Required] public string Name { get; set; } }", false)]
    [InlineData("class M { [LatestNuGetVersion(\"x\")] public string Name; }", true)] // DataAnnotations has no such name
    public void An_Import_Of_A_Namespace_Declaration_Is_Nearer_Than_The_Files(string type, bool nukes)
    {
        var (output, _) = Checked("using Nuke.Common;\nusing Nuke.Common.Tooling;\n\nnamespace Models\n{\n    using System.ComponentModel.DataAnnotations;\n\n    " + type + "\n}\n\nclass Build : NukeBuild { }\n");
        Assert.Equal(nukes, output.Contains("(boilerplate.unmapped-name): ", StringComparison.Ordinal));
    }

    [Fact]
    public void Nameof_In_An_Interface_Keeps_Its_Value()
    {
        var (output, _) = Checked(OnlyNuke + "interface IMine : INukeBuild\n{\n    string Names => nameof(IsLocalBuild) + nameof(NukeBuild.IsServerBuild);\n}\n");
        Assert.Contains("Names => \"IsLocalBuild\" + \"IsServerBuild\";", output, StringComparison.Ordinal);
    }

    [Fact]
    public void An_Interface_In_A_File_Without_Usings_Gets_Names_That_Resolve()
    {
        var result = new NukeMigrator(Mapping).Migrate([
            new SourceFile("build/Base.cs", OnlyNuke + "public interface IBase : INukeBuild { }\n"),
            new SourceFile("build/Mine.cs", "public interface IMine : IBase\n{\n    bool Here => IsLocalBuild;\n    string Root => RootDirectory;\n}\n")]);
        var mine = result.Files.Single(f => f.Path == "build/Mine.cs").Text;
        Assert.Contains("Root => global::Tamp.TampBuild.RootDirectory;", mine, StringComparison.Ordinal);
        Assert.Contains("Here => (global::Tamp.HostProfileBuilder.Build().Ci is null);", mine, StringComparison.Ordinal);
        AssertNoneUnflagged(result.Files.Select(f => f.Text).ToArray());
    }

    // ------------------------------------------------------------------ [NuGetPackage]

    [Theory]
    [InlineData("\"x\", \"x.exe\"")]
    [InlineData("\"x\", \"a.exe\", \"a.dll\"")]
    [InlineData("packageId: \"x\", packageExecutable: \"x.dll\", Version = \"1.0.0\"")]
    [InlineData("\"x\", \"x.exe\", Framework = \"net8.0\"")]
    public void A_NuGetPackage_That_Names_A_File_Is_Marked(string arguments)
    {
        var (output, _) = Checked(InTarget("using Nuke.Common.Tooling;\n", "", $"    [NuGetPackage({arguments})] readonly Tool Merge;\n"));
        MarkerIsAbove(output, "injection.nuget-package", $"[NuGetPackage({arguments})]");
    }

    [Fact]
    public void Tamps_Own_NuGetPackage_Is_Not_Marked()
    {
        const string Tamp = "using Tamp;\n\nclass Build : TampBuild\n{\n    [NuGetPackage(\"dotnet-ilrepack\", Version = \"1.0.0\", ExecutableName = \"ilrepack\")] readonly Tool Merge;\n}\n";
        var (output, report) = Converted(Tamp);
        Assert.Equal(Tamp, output);
        Assert.Empty(report.Markers);
    }

    // ------------------------------------------------------------------ settings, aliases, directives, #if

    [Theory]
    [InlineData("s => s", "s => { }")]
    [InlineData("_ => _", "_ => { }")]
    public void A_Settings_Lambda_That_Sets_Nothing_Compiles(string nuke, string tamp)
    {
        var (output, report) = Converted("using Nuke.Common;\nusing static Nuke.Common.Tools.DotNet.DotNetTasks;\n\nclass Build : NukeBuild\n{\n"
            + $"    Target A => _ => _.Executes(() => DotNetTest({nuke}));\n    Target B => _ => _.Executes(() => {{ DotNetBuild({nuke}); }});\n}}\n");
        Assert.Empty(report.Markers);
        Assert.Contains($"DotNet.Test({tamp})", output, StringComparison.Ordinal);
        Assert.Contains($"DotNet.Build({tamp})", output, StringComparison.Ordinal);
    }

    [Fact]
    public void An_Alias_Named_Tamp_Gives_Way_To_The_Namespace()
    {
        var (output, report) = Converted("using Nuke.Common;\nusing Tamp = Nuke.Common.IO;\n\nclass Build : NukeBuild\n{\n    Tamp.AbsolutePath Root => RootDirectory;\n}\n");
        Assert.Empty(report.Markers);
        Assert.DoesNotContain("using Tamp =", output, StringComparison.Ordinal);
        Assert.Contains("    Tamp.AbsolutePath Root => RootDirectory;", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("global ")]
    [InlineData("")]
    public void A_Comment_Kept_From_A_Dropped_Using_Does_Not_Swallow_The_Directive_After_It(string global)
    {
        var (output, _) = Converted($"{global}using Nuke.Common;\n/* io */ {global}using Nuke.Common.IO;\n#pragma warning disable CS1591\n{global}using Nuke.Common.ProjectModel;\nclass Build : NukeBuild {{ }}\n");
        Assert.Contains("/* io */\n#pragma warning disable CS1591\n", output, StringComparison.Ordinal); // on one line it was CS1040
    }

    [Theory]
    [InlineData("#if DEBUG\n    public static int Main() => Execute<Build>(x => x.A);\n#else\n    public static int Main() => Execute<Build>(x => x.B);\n#endif\n", "")]
    [InlineData("#if X\n    public static int Main() => Execute<Build>(x => x.A);\n#else\n    public static int Main() => Execute<Build>(x => x.B);\n#endif\n", "#define X\n")]
    public void The_Branch_That_Compiles_Is_The_One_Converted(string mains, string define)
    {
        var result = new NukeMigrator(Mapping).Migrate([new SourceFile("build/Build.cs", define + OnlyNuke + "class Build : NukeBuild\n{\n" + mains + "    Target A => _ => _;\n    Target B => _ => _;\n}\n")]);
        var output = result.Files[0].Text;
        Assert.Contains("    public static int Main(string[] args) => Execute<Build>(args);\n#else\n    public static int Main() => Execute<Build>(x => x.B);\n", output, StringComparison.Ordinal);
        Assert.Contains("Target A => _ => _.Default();", output, StringComparison.Ordinal);
        Assert.Single(result.Warnings, w => w.Contains("this #if branch isn't active", StringComparison.Ordinal));
        Assert.Single(result.Report.Sites, s => s.RuleId == "boilerplate.inactive-code" && s.Outcome == Outcome.Manual);
    }

    // ------------------------------------------------------------------ the default target

    private static string BaseAndBuild(string inBase, string inBuild, string main = "    public static int Main() => Execute<Build>(x => x.Pack);\n") =>
        OnlyNuke + $"abstract class BaseBuild : NukeBuild\n{{\n{inBase}}}\n\nclass Build : BaseBuild\n{{\n{main}{inBuild}}}\n";

    private const string BasePack = "    public virtual Target Pack => _ => _.Executes(() => { });\n";

    // The names of the targets Tamp would run with no argument.
    private static List<string> DefaultsOf(string output, string build = "Build")
    {
        var instance = Activator.CreateInstance(Emit(output).GetType(build)!)!;
        var targets = (IReadOnlyDictionary<string, TargetSpec>)typeof(TampBuild).GetMethod("CollectTargets", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [instance])!;
        return targets.Values.Where(t => t.IsDefault).Select(t => t.Name).ToList();
    }

    [Theory]
    [InlineData(BasePack, "    public override Target Pack => _ => _.Executes(() => { });\n")]
    [InlineData("    public Target Pack => _ => _.Executes(() => { });\n", "    public new Target Pack => _ => _.Executes(() => { });\n")]
    [InlineData(BasePack, "")]
    public void The_Declaration_The_Build_Runs_Is_The_Default(string inBase, string inBuild)
    {
        var (output, report) = Converted(BaseAndBuild(inBase, inBuild));
        Assert.Empty(report.Markers);
        Assert.Equal(["Pack"], DefaultsOf(output)); // `.Default()` on the overridden one alone left the build with none
        Assert.Equal(1, output.Split(".Default()").Length - 1);
    }

    [Theory]
    [InlineData("_ => _.Executes(() => { System.Console.WriteLine(S.Default()); })")]
    [InlineData("_ => _.Description(S.Default()).Executes(() => { })")]
    public void A_Default_Method_Of_The_Builds_Own_Is_Not_Tamps(string target)
    {
        var (output, report) = Converted(OnlyNuke + "static class S { public static string Default() => \"x\"; }\n\nclass Build : NukeBuild\n{\n    public static int Main() => Execute<Build>(x => x.Pack);\n    public Target Pack => " + target + ";\n}\n");
        Assert.Empty(report.Markers);
        Assert.Equal(["Pack"], DefaultsOf(output));
    }

    [Fact]
    public void An_Override_That_Calls_Its_Base_Is_The_Default_Once()
    {
        var (output, _) = Converted(BaseAndBuild(BasePack, "    public override Target Pack => _ => base.Pack(_).Executes(() => { });\n"));
        Assert.Equal(["Pack"], DefaultsOf(output));
    }

    [Fact]
    public void The_Default_Is_Looked_Up_On_The_Build_That_Main_Executes()
    {
        var (output, _) = Converted(OnlyNuke + "class Other : NukeBuild\n{\n    public Target Pack => _ => _.Description(\"other\");\n}\n\nclass Build : NukeBuild\n{\n    public static int Main() => Execute<Build>(x => x.Pack);\n    public Target Pack => _ => _.Description(\"build\");\n}\n");
        Assert.Equal(["Pack"], DefaultsOf(output));
        Assert.Empty(DefaultsOf(output, "Other"));
    }

    [Theory]
    [InlineData("    public override Target Pack => _ => { return _.Executes(() => { }); };\n")]
    [InlineData("    public override Target Pack { get { return _ => _.Executes(() => { }); } }\n")]
    [InlineData("    Target Inner => _ => _;\n    public override Target Pack => Inner;\n")]
    public void A_Default_Declared_In_A_Form_The_Rewrite_Cannot_Add_To_Is_Marked_On_Main(string inBuild)
    {
        var (output, _) = Checked(BaseAndBuild(BasePack, inBuild));
        MarkerIsAbove(output, "boilerplate.entrypoint-default", "public static int Main(");
        Assert.DoesNotContain(".Default()\n", output, StringComparison.Ordinal);
        Assert.Contains(BasePack, output, StringComparison.Ordinal); // not put on the one it hides
    }
}
