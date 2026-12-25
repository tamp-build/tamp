using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Tamp.Migrate.Mapping;
using Tamp.Migrate.Report;
using Tamp.Migrate.Rewriting;
using Tamp.NetCli.V10;
using Xunit;

namespace Tamp.Migrate.Tests;

/// <summary>
/// #131: the auto-tier rewrite. One before/after case per <c>auto</c> row of the embedded mapping, a marker
/// case per <c>assisted</c> / <c>manual</c> row, the coverage report, idempotence, and the DotNet-family output
/// compiled against the in-tree Tamp.Core and Tamp.NetCli.V10. Source strings only: no SDK, no processes.
/// </summary>
public sealed partial class MigratorTests
{
    private static readonly MigrationMapping Mapping = MigrationMapping.LoadEmbedded();

    private const string NukeHeader = "using Nuke.Common;\n\nclass Build : NukeBuild\n{\n";
    private const string NukeDotNetHeader = "using Nuke.Common;\nusing static Nuke.Common.Tools.DotNet.DotNetTasks;\n\nclass Build : NukeBuild\n{\n";
    private const string TampHeader = "using Tamp;\n\nclass Build : TampBuild\n{\n";
    private const string TampDotNetHeader = "using Tamp;\nusing Tamp.NetCli.V10;\n\nclass Build : TampBuild\n{\n";

    // ------------------------------------------------------------------ auto rows: input -> exact output

    public static TheoryData<string, string, string> AutoCases => new()
    {
        { "boilerplate.base-class", "", "" },
        { "boilerplate.build-type", "    bool Is(object o) => o is NukeBuild && o.GetType() != typeof(Nuke.Common.NukeBuild);\n", "    bool Is(object o) => o is TampBuild && o.GetType() != typeof(Tamp.TampBuild);\n" },
        {
            "boilerplate.entrypoint-default",
            "    public static int Main() => Execute<Build>(x => x.Compile);\n    Target Compile => _ => _\n        .Executes(() => { });\n",
            "    public static int Main(string[] args) => Execute<Build>(args);\n    Target Compile => _ => _.Default()\n        .Executes(() => { });\n"
        },
        { "injection.parameter", "    [Parameter(\"Configuration\")] readonly string Configuration = \"Debug\";\n", "    [Parameter(\"Configuration\")] readonly string Configuration = \"Debug\";\n" },
        { "injection.solution", "    [Solution] readonly Solution Solution;\n", "    [Solution] readonly Solution Solution;\n" },
        { "injection.path-executable", "    [PathExecutable] readonly Tool Npm;\n    [PathVariable(\"git\")] readonly Tool GitTool;\n", "    [FromPath(\"npm\")] readonly Tool Npm;\n    [FromPath(\"git\")] readonly Tool GitTool;\n" },
        { "injection.is-local-build", "    bool Ci => IsServerBuild && !IsLocalBuild;\n", "    bool Ci => IsServerBuild && !IsLocalBuild;\n" },
        { "paths.root-directory", "    AbsolutePath Src => RootDirectory / \"src\";\n", "    AbsolutePath Src => RootDirectory / \"src\";\n" },
        { "paths.temporary-directory", "    AbsolutePath Tmp => TemporaryDirectory / \"x\";\n", "    AbsolutePath Tmp => TemporaryDirectory / \"x\";\n" },
        { "paths.absolute-path", "    AbsolutePath Out => RootDirectory / \"out\";\n", "    AbsolutePath Out => RootDirectory / \"out\";\n" },
        { "paths.glob", "    void G(AbsolutePath d) { d.GlobFiles(\"*.cs\"); d.GlobDirectories(\"*\"); }\n", "    void G(AbsolutePath d) { d.GlobFiles(\"*.cs\"); d.GlobDirectories(\"*\"); }\n" },
        { "paths.create-directory", "    void C(AbsolutePath d) => d.CreateDirectory();\n", "    void C(AbsolutePath d) => d.CreateDirectory();\n" },
        { "paths.create-or-clean-directory", "    void C(AbsolutePath d) => d.CreateOrCleanDirectory();\n", "    void C(AbsolutePath d) => d.DeleteDirectory().CreateDirectory();\n" },
        { "paths.delete", "    void D(AbsolutePath d) { d.DeleteDirectory(); d.DeleteFile(); }\n", "    void D(AbsolutePath d) { d.DeleteDirectory(); d.DeleteFile(); }\n" },
        { "paths.touch", "    void T(AbsolutePath f) => f.TouchFile();\n", "    void T(AbsolutePath f) => f.Touch();\n" },
        { "paths.read-write", "    void R(AbsolutePath f) => f.WriteAllText(f.ReadAllText());\n", "    void R(AbsolutePath f) => f.WriteAllText(f.ReadAllText());\n" },
        { "target_dsl.target", "    Target A => _ => _;\n", "    Target A => _ => _;\n" },
        { "target_dsl.depends-on", "    Target A => _ => _;\n    Target B => _ => _.DependsOn(A);\n", "    Target A => _ => _;\n    Target B => _ => _.DependsOn(A);\n" },
        { "target_dsl.ordering", "    Target A => _ => _;\n    Target C => _ => _;\n    Target B => _ => _.Before(A).After(C);\n", "    Target A => _ => _;\n    Target C => _ => _;\n    Target B => _ => _.Before(A).After(C);\n" },
        { "target_dsl.triggers", "    Target A => _ => _;\n    Target C => _ => _;\n    Target B => _ => _.Triggers(A).TriggeredBy(C);\n", "    Target A => _ => _;\n    Target C => _ => _;\n    Target B => _ => _.Triggers(A).TriggeredBy(C);\n" },
        { "target_dsl.executes", "    Target B => _ => _.Executes(() => { });\n", "    Target B => _ => _.Executes(() => { });\n" },
        { "target_dsl.description", "    Target B => _ => _.Description(\"b\");\n", "    Target B => _ => _.Description(\"b\");\n" },
        { "target_dsl.produces", "    Target B => _ => _.Produces(RootDirectory / \"*.nupkg\");\n", "    Target B => _ => _.Produces(RootDirectory / \"*.nupkg\");\n" },
        { "target_dsl.assured-after-failure", "    Target B => _ => _.AssuredAfterFailure();\n", "    Target B => _ => _.AssuredAfterFailure();\n" },
        { "target_dsl.component-target", "    interface IFoo { Target A { get; } }\n    Target B => _ => _.DependsOn<IFoo>(x => x.A);\n", "    interface IFoo { Target A { get; } }\n    Target B => _ => _.DependsOn(nameof(IFoo.A));\n" },
        { "components.nuke-build-constraint", "    T From<T>() where T : INukeBuild => (T)(object)this;\n", "    T From<T>() => (T)(object)this;\n" },
    };

    [Theory]
    [MemberData(nameof(AutoCases))]
    public void Auto_Row_Is_Applied_Exactly_With_No_Marker(string ruleId, string input, string expected)
    {
        var (output, report) = Run(NukeHeader + input + "}\n");

        Assert.Equal(TampHeader + expected + "}\n", output);
        Assert.Contains(report.Sites, s => s.RuleId == ruleId && s.Outcome == Outcome.Applied);
        Assert.Empty(report.Markers);
        Assert.DoesNotContain(NukeMigrator.MarkerPrefix, output, StringComparison.Ordinal);
    }

    [Fact]
    public void Every_Auto_Rule_Has_A_Before_After_Case()
    {
        var covered = AutoCases.Select(c => (string)c[0]).ToHashSet();
        var auto = Mapping.Rules.Where(r => r.Tier == Tier.Auto).Select(r => r.Id);
        Assert.Empty(auto.Except(covered));
    }

    // ------------------------------------------------------------------ the DotNet family (tools.dotnet)

    public static TheoryData<string, string> DotNetCases => new()
    {
        // expression-bodied Executes: the plan is returned (declarative dispatch)
        {
            "    Target Compile => _ => _.Executes(() => DotNetBuild(s => s.SetProjectFile(\"a.sln\").SetConfiguration(\"Release\").EnableNoRestore()));\n",
            "    Target Compile => _ => _.Executes(() => DotNet.Build(s => s.SetProject(\"a.sln\").SetConfiguration(\"Release\").SetNoRestore(true)));\n"
        },
        // statement: NUKE ran the tool on the call; Tamp runs the plan with ProcessRunner.Run
        {
            "    Target Restore => _ => _.Executes(() =>\n    {\n        DotNetRestore(s => s\n            .SetProjectFile(\"a.sln\"));\n    });\n",
            "    Target Restore => _ => _.Executes(() =>\n    {\n        ProcessRunner.Run(DotNet.Restore(s => s\n            .SetProject(\"a.sln\")));\n    });\n"
        },
        // a template setting, a qualified class receiver, and no settings at all
        {
            "    Target Pack => _ => _.Executes(() => DotNetTasks.DotNetPack(s => s.SetVersion(\"1.2.3\").EnableIncludeSymbols()));\n    Target Clean => _ => _.Executes(() => DotNetClean());\n",
            "    Target Pack => _ => _.Executes(() => DotNet.Pack(s => s.SetProperty(\"Version\", \"1.2.3\").SetIncludeSymbols(true)));\n    Target Clean => _ => _.Executes(() => DotNet.Clean());\n"
        },
    };

    [Theory]
    [MemberData(nameof(DotNetCases))]
    public void DotNet_Task_Calls_Become_DotNet_Plans(string input, string expected)
    {
        var (output, report) = Run(NukeDotNetHeader + input + "}\n");

        Assert.Equal(TampDotNetHeader + expected + "}\n", output);
        Assert.Contains(report.Sites, s => s.RuleId == "tool.dotnet" && s.Outcome == Outcome.Applied);
        Assert.Empty(report.Markers);
    }

    [Fact]
    public void Every_Auto_DotNet_Setting_Is_Renamed_Per_The_Mapping()
    {
        // Data-driven from mapping.yaml: a setting row added there is applied with no code change.
        var dotnet = Mapping.Tools.Single(t => t.Key == "dotnet");
        foreach (var (nuke, setting) in dotnet.Settings.Where(s => s.Value.Tier == Tier.Auto))
        {
            var (output, report) = Run(NukeDotNetHeader + $"    Target T => _ => _.Executes(() => DotNetBuild(s => s.{nuke}(x)));\n}}\n");
            var expected = setting.Template is { } t
                ? "s." + t.Replace("{args}", "x", StringComparison.Ordinal)
                : $"s.{setting.To}({setting.Args ?? "x"})";
            Assert.Contains(expected, output, StringComparison.Ordinal);
            Assert.Empty(report.Markers);
        }
    }

    [Fact]
    public void DotNet_Calls_Use_The_Requested_Package_Major()
    {
        var (output, _) = Run(NukeDotNetHeader + "    Target T => _ => _.Executes(() => DotNetBuild());\n}\n", new MigrationOptions(PackageMajor: 8));
        Assert.Contains("using Tamp.NetCli.V8;", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("DotNetToolRestore()", "has no mapping for DotNetToolRestore", Outcome.Unmapped)]
    [InlineData("DotNetBuild(s => s.SetProjectFile(\"a\").CombineWith(xs, (s, x) => s))", "CombineWith has no tool.dotnet mapping", Outcome.Unmapped)]
    [InlineData("DotNetBuild(settings)", "isn't a `s => s.Set..()` lambda", Outcome.Unmapped)]
    public void An_Unmapped_DotNet_Call_Is_Left_Alone_With_A_Marker(string call, string why, Outcome outcome)
    {
        var input = NukeDotNetHeader + $"    Target T => _ => _.Executes(() =>\n    {{\n        {call};\n    }});\n}}\n";
        var (output, report) = Run(input);

        Assert.Contains($"        {call};\n", output, StringComparison.Ordinal);
        Assert.Contains("// TAMP-MIGRATE(tool.dotnet): ", output, StringComparison.Ordinal);
        Assert.Contains(why, output, StringComparison.Ordinal);
        Assert.Contains(report.Sites, s => s.RuleId == "tool.dotnet" && s.Outcome == outcome);
        // The NUKE using stays while a call still needs it.
        Assert.Contains("using static Nuke.Common.Tools.DotNet.DotNetTasks;", output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_DotNet_Call_Whose_Result_Is_Used_Is_Flagged_Not_Guessed()
    {
        var (output, report) = Run(NukeDotNetHeader + "    void T() { var outputs = DotNetBuild(s => s.SetProjectFile(\"a\")); }\n}\n");
        Assert.Contains("var outputs = DotNetBuild(s => s.SetProjectFile(\"a\"));", output, StringComparison.Ordinal);
        Assert.Contains(report.Sites, s => s.RuleId == "tool.dotnet" && s.Outcome == Outcome.Manual);
    }

    [Fact]
    public void An_Assisted_DotNet_Setting_Is_Converted_And_Marked()
    {
        var (output, report) = Run(NukeDotNetHeader + "    Target T => _ => _.Executes(() => DotNetNuGetPush(s => s.SetSource(Feed).SetApiKey(Key)));\n}\n");
        Assert.Contains("DotNet.NuGetPush(s => s.SetSource(Feed).SetApiKey(Key))", output, StringComparison.Ordinal);
        var site = Assert.Single(report.Sites, s => s.RuleId == "tool.dotnet");
        Assert.Equal(Outcome.Assisted, site.Outcome);
        Assert.Contains("confirm SetSource, SetApiKey", site.Marker, StringComparison.Ordinal);
    }

    [Fact]
    public void A_Family_That_Is_Not_Auto_Is_Marked_And_Left_Alone()
    {
        var input = "using Nuke.Common;\nusing static Nuke.Common.Tools.Docker.DockerTasks;\n\nclass Build : NukeBuild\n{\n    void T() { DockerBuild(s => s.SetPath(\".\")); }\n}\n";
        var (output, report) = Run(input);
        Assert.Contains("DockerBuild(s => s.SetPath(\".\"));", output, StringComparison.Ordinal);
        Assert.Contains("using static Nuke.Common.Tools.Docker.DockerTasks;", output, StringComparison.Ordinal);
        Assert.Contains(report.Sites, s => s.RuleId == "tool.docker" && s.Outcome == Outcome.Manual && s.Marker!.Contains("Docker.Build (Tamp.Docker.V27)", StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------ assisted / manual rows: marker, never a silent guess

    public static TheoryData<string, string> MarkedCases => new()
    {
        { "boilerplate.ci-generation", "    [GitHubActions(\"ci\")] class Nested { }\n" },
        { "boilerplate.build-attributes", "    [ShutdownDotNetAfterServerBuild] class Nested { }\n" },
        { "injection.tool-invocation", "    [PathExecutable] readonly Tool Git;\n    void T() { Git(\"status --short\"); }\n" },
        { "injection.gitversion", "    [GitVersion] readonly GitVersion GitVersion;\n" },
        { "injection.git-repository", "    [GitRepository] readonly GitRepository Repository;\n" },
        { "injection.host", "    bool Gha => Host is GitHubActions;\n" },
        { "paths.copy", "    void C(AbsolutePath a, AbsolutePath b) => a.Copy(b);\n" },
        { "paths.move", "    void M(AbsolutePath a, AbsolutePath b) => a.Move(b);\n" },
        { "paths.copy-to-directory", "    void C(AbsolutePath a, AbsolutePath b) => a.CopyToDirectory(b);\n" },
        { "target_dsl.only-when", "    Target B => _ => _.OnlyWhenStatic(() => IsLocalBuild);\n" },
        { "target_dsl.requires", "    Target B => _ => _.Requires(() => Token);\n" },
        { "target_dsl.consumes", "    Target B => _ => _.Consumes(A);\n" },
        { "target_dsl.proceed-after-failure", "    Target B => _ => _.ProceedAfterFailure();\n" },
        { "target_dsl.unlisted", "    Target B => _ => _.Unlisted();\n" },
        { "target_dsl.partition", "    [Partition(2)] readonly Partition Partition;\n" },
        { "target_dsl.partition-call", "    Target B => _ => _.Partition(2);\n" },
        { "target_dsl.unmapped", "    Target B => _ => _.TryDependsOn(\"A\");\n" },
        { "logging.serilog", "    void L() { Log.Information(\"x {Y}\", 1); }\n" },
        { "boilerplate.lifecycle-hooks", "    protected override void OnBuildInitialized() { }\n" },
        { "boilerplate.configure-delegate", "    Configure<DotNetPackSettings> PackSettings => _ => _;\n" },
        { "boilerplate.report-summary", "    void R() => ReportSummary(_ => _.AddPair(\"Packages\", \"1\"));\n" },
        { "boilerplate.target-lists", "    bool Packing => InvokedTargets.Contains(Pack);\n" },
        { "injection.solution-get-all-projects", "    object Tests(Solution s) => s.GetAllProjects(\"*.Tests\");\n" },
        { "injection.project", "    string Name(Project p) => p.Name;\n" },
        { "injection.solution-all-projects", "    int N(Solution s) => s.AllProjects.Count;\n" },
        { "injection.solution-get-project", "    object App(Solution s) => s.GetProject(\"App\");\n" },
        { "injection.git-repository-members", "    object Tags(GitRepository r) => r.Tags;\n" },
        { "injection.git-repository-branch-tests", "    bool Main(GitRepository r) => r.IsOnMainOrMasterBranch();\n" },
        { "injection.git-repository-factory", "    object Here() => GitRepository.FromLocalDirectory(RootDirectory);\n" },
        { "injection.attribute-arguments", "    [Parameter(List = true)] readonly string Frameworks;\n" },
        { "injection.solution-generated", "    [Solution(GenerateProjects = true)] readonly Solution Solution;\n" },
        { "injection.ci-host", "    [CI] readonly AppVeyor AppVeyor;\n" },
        { "injection.ci-host-members", "    object Owner(GitHubActions a) => a.RepositoryOwner;\n" },
        { "paths.build-project", "    AbsolutePath Here => BuildProjectDirectory;\n" },
        { "target_dsl.when", "    Target B => _ => _.When(true, _ => _.Description(\"x\"));\n" },
        { "target_dsl.base", "    Target B => _ => _.Base();\n" },
        { "target_dsl.depends-on-context", "    Target B => _ => _.DependsOnContext<IThing>();\n" },
        { "target_dsl.redeclared-target", "    interface IA { Target Zip => _ => _; }\n    interface IB : IA { new Target Zip => _ => _; }\n" },
        { "injection.git-protocol", "    bool Ssh(object p) => p is GitProtocol.Ssh;\n" },
        { "paths.delete-many", "    void D(AbsolutePath d) => d.GlobDirectories(\"**/bin\").DeleteDirectories();\n" },
        { "target_dsl.inherit", "    Target B => _ => _.Inherit<IFoo>();\n" },
        { "target_dsl.partition-use", "    object Mine(object[] all) => Partition.GetCurrent(all);\n" },
        { "components.nuke-build", "    interface IX : INukeBuild { }\n" },
        { "boilerplate.build-members", "    int Code() => (int)ExitCode;\n" },
        { "boilerplate.try-get-value", "    interface IX\n    {\n        string Feed => TryGetValue(() => Feed);\n    }\n" },
        { "injection.nuget-package", "    [NuGetPackage(\"x\", \"x.exe\")] readonly Tool X;\n" },
    };

    [Theory]
    [MemberData(nameof(MarkedCases))]
    public void Non_Auto_Row_Leaves_A_Marker(string ruleId, string input)
    {
        var rule = Mapping.Rule(ruleId);
        // A `type` rule scoped to a NUKE namespace needs the file to import it (the using maps to Tamp and goes).
        var imports = rule is { MatchKind: "type", Namespace: { } ns } ? $"using {ns};\n" : "";
        var (output, report) = Run(imports + NukeHeader + input + "}\n");

        Assert.Contains($"// {NukeMigrator.MarkerPrefix}({ruleId}): {rule.Marker}", output, StringComparison.Ordinal);
        var site = Assert.Single(report.Sites, s => s.RuleId == ruleId);
        Assert.NotEqual(Outcome.Applied, site.Outcome);
        Assert.Equal(rule.Marker, site.Marker);

        if (rule.Tier == Tier.Manual)
        {
            // A manual row only adds its marker: drop the marker lines and the member is as it was.
            var withoutMarkers = string.Join("\n", output.Split('\n').Where(l => !l.Contains(NukeMigrator.MarkerPrefix, StringComparison.Ordinal)));
            Assert.Equal(TampHeader + input + "}\n", withoutMarkers);
            Assert.Equal(Outcome.Manual, site.Outcome);
        }
    }

    [Fact]
    public void Every_Non_Auto_Code_Rule_Has_A_Marker_Case()
    {
        var covered = MarkedCases.Select(c => (string)c[0]).ToHashSet();
        // using / file rules, and configuration-class (its class is removed, so its markers land elsewhere),
        // are covered by their own tests below; the components handlers by ComponentsTests, which checks
        // that every components rule fires.
        var marked = Mapping.Rules
            .Where(r => r.Tier != Tier.Auto && r.MatchKind is not ("using" or "file" or "component_member")
                && r.Handler is not ("configuration-class" or "component-bodies" or "component-contracts" or "secret-field" or "parameter-name" or "parameter-unbound" or "parameter-type" or "parameters-file" or "executes-order" or "produces-outside-root")
                && r.Id is not ("boilerplate.parameters-file" or "components.unshipped" or "boilerplate.for-each" or "boilerplate.unmapped-name" or "boilerplate.unmapped-tool" or "boilerplate.inactive-code" or "boilerplate.outside-file" or "injection.own-attribute" or "boilerplate.own-ci-generator" or "boilerplate.own-build-attribute" or "boilerplate.own-tool" or "boilerplate.own-enumeration" or "injection.tool-call" or "injection.secret-use" or "logging.serilog-names" or "logging.serilog-logger" or "boilerplate.own-configuration")) // markers that say more than the rule's text, or depend on more than the name: MigratorTests.Advice, .Bodies, .ParameterTypes and .SecretTypes, ComponentsTests.Unmapped, .OwnAttributes, .OwnGenerators, .OwnTools, .OwnToolParts and .Serilog, LinkedFileTests, ProjectUsingsTests
            .Select(r => r.Id);
        Assert.Empty(marked.Except(covered));
    }

    [Fact]
    public void Assisted_Rewrites_Are_Applied_Under_Their_Marker()
    {
        var (output, _) = Run(NukeHeader + "    Target B => _ => _\n        .OnlyWhenStatic(() => IsLocalBuild)\n        .Unlisted()\n        .ProceedAfterFailure();\n    [Secret] [Parameter] readonly string Token;\n}\n");
        Assert.Contains("        .OnlyWhen(() => IsLocalBuild)\n        .Internal()\n        .FailureMode(FailureMode.Continue);", output, StringComparison.Ordinal);
        Assert.Contains("    [Secret] readonly Secret Token;", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Path_Rules_Never_Fire_On_The_Bcl()
    {
        var (output, report) = Run(NukeHeader + "    void C() { File.Copy(\"a\", \"b\"); File.Move(\"a\", \"b\"); }\n}\n");
        Assert.Contains("File.Copy(\"a\", \"b\"); File.Move(\"a\", \"b\");", output, StringComparison.Ordinal);
        Assert.DoesNotContain(report.Sites, s => s.RuleId is "paths.copy" or "paths.move");
    }

    // ------------------------------------------------------------------ usings, components, gaps, files

    [Fact]
    public void Usings_Map_Per_The_Namespaces_Table_And_Unmapped_Ones_Are_Kept_With_A_Marker()
    {
        var input = "// header\nusing System;\nusing Nuke.Common;\nusing Nuke.Common.IO;\nusing Nuke.Common.Utilities;\nusing Nuke.Common.Tools.DotNet;\n\nclass Build : NukeBuild\n{\n}\n";
        var (output, report) = Run(input);

        Assert.Equal(
            "// header\nusing System;\nusing Tamp;\nusing Tamp.NetCli.V10;\n"
            + "// TAMP-MIGRATE(boilerplate.usings): `Nuke.Common.Utilities` has no Tamp mapping. Replace what this file uses from it, then remove the using.\n"
            + "using Nuke.Common.Utilities;\n\nclass Build : TampBuild\n{\n}\n",
            output);
        Assert.Equal(3, report.Sites.Count(s => s.RuleId == "boilerplate.usings" && s.Outcome == Outcome.Applied));
        Assert.Single(report.Sites, s => s.RuleId == "boilerplate.usings" && s.Outcome == Outcome.Unmapped);
    }

    [Fact]
    public void A_File_Header_On_A_Dropped_Using_Is_Kept()
    {
        var (output, _) = Run("// Copyright (c) Example\nusing Nuke.Common;\n\nclass Build : NukeBuild\n{\n}\n");
        Assert.StartsWith("// Copyright (c) Example\nusing Tamp;\n", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Nuke_Components_Becomes_Tamp_Components_With_A_Marker()
    {
        var (output, report) = Run("using Nuke.Common;\nusing Nuke.Components;\n\nclass Build : NukeBuild, ICompile, ITest\n{\n}\n");
        Assert.Contains("using Tamp.Components;", output, StringComparison.Ordinal);
        // The bodies are the IDotNet* interfaces (#212); ComponentsTests has the rest.
        Assert.Contains("using Tamp.Components.NetCli.V10;", output, StringComparison.Ordinal);
        Assert.Contains("class Build : TampBuild, IDotNetCompile, IDotNetTest, IHazArtifacts", output, StringComparison.Ordinal);
        Assert.Contains(report.Sites, s => s.RuleId == "components.interfaces" && s.Outcome == Outcome.Assisted);
    }

    [Theory]
    [InlineData("Nuke.Common.Tools.Git.GitTasks", "gap.git")]
    [InlineData("Nuke.Common.Tools.PowerShell.PowerShellTasks", "gap.powershell")]
    public void A_Known_Gap_Is_Reported_As_Unmapped(string usingStatic, string gapId)
    {
        var (output, report) = Run($"using Nuke.Common;\nusing static {usingStatic};\n\nclass Build : NukeBuild\n{{\n}}\n");
        Assert.Contains($"// TAMP-MIGRATE({gapId}): ", output, StringComparison.Ordinal);
        Assert.Contains($"using static {usingStatic};", output, StringComparison.Ordinal);
        Assert.Contains(report.Sites, s => s.RuleId == gapId && s.Outcome == Outcome.Unmapped);
    }

    [Fact]
    public void NUKE_Bootstrap_Files_Are_Reported()
    {
        var result = new NukeMigrator(Mapping).Migrate([new SourceFile("build/Build.cs", NukeHeader + "}\n")],
            ["build.sh", "build.cmd", "README.md", ".nuke/parameters.json", ".nuke/temp/x"]);
        var sites = result.Report.Sites.Where(s => s.RuleId == "boilerplate.bootstrap-scripts").ToList();
        Assert.Equal([".nuke/parameters.json", "build.cmd", "build.sh"], sites.Select(s => s.File)); // one per glob, by file
        Assert.All(sites, s => Assert.Equal(Outcome.Assisted, s.Outcome)); // the tamp init bootstrap was generated
        Assert.Equal(["tamp.sh", "tamp.cmd", ".config/dotnet-tools.json"], result.Generated.Select(g => g.Path));
    }

    [Fact]
    public void A_Default_Target_In_Another_Partial_File_Gets_Default()
    {
        var result = new NukeMigrator(Mapping).Migrate([
            new SourceFile("build/Build.cs", "using Nuke.Common;\n\npartial class Build : NukeBuild\n{\n    public static int Main() => Execute<Build>(x => x.Pack);\n}\n"),
            new SourceFile("build/Build.Pack.cs", "using Nuke.Common;\n\npartial class Build\n{\n    Target Pack => _ => _\n        .Executes(() => { });\n}\n"),
        ]);
        Assert.Contains("Target Pack => _ => _.Default()\n", result.Files[1].Text, StringComparison.Ordinal);
        Assert.Equal(["build/Build.cs", "build/Build.Pack.cs"], result.Report.ChangedFiles);
    }

    internal const string TemplateConfiguration = """
        using System.ComponentModel;
        using Nuke.Common.Tooling;

        [TypeConverter(typeof(TypeConverter<Configuration>))]
        public class Configuration : Enumeration
        {
            public static Configuration Debug = new Configuration { Value = nameof(Debug) };
            public static Configuration Release = new Configuration { Value = nameof(Release) };

            public static implicit operator string(Configuration configuration)
            {
                return configuration.Value;
            }
        }

        """;

    [Fact]
    public void The_Template_Configuration_File_Is_Deleted_So_Tamps_Configuration_Applies()
    {
        var result = new NukeMigrator(Mapping).Migrate([
            new SourceFile("build/Build.cs", NukeHeader + "    public static int Main() => Execute<Build>();\n    [Parameter] readonly Configuration Configuration = IsLocalBuild ? Configuration.Debug : Configuration.Release;\n}\n"),
            new SourceFile("build/Configuration.cs", TemplateConfiguration),
        ]);

        Assert.Equal(["build/Configuration.cs"], result.Deleted);
        Assert.Contains(result.Report.Sites, s => s.File == "build/Configuration.cs" && s.RuleId == "boilerplate.configuration-class" && s.Outcome == Outcome.Assisted);
        // Tamp's Configuration is an enum, not NUKE's string-like class: the member that uses it says so.
        Assert.Contains("    // TAMP-MIGRATE(boilerplate.configuration-class): Configuration is now Tamp's built-in enum", result.Files[0].Text, StringComparison.Ordinal);
        // What's left compiles against Tamp's own Configuration.
        var errors = Compile(result.Files[0].Text);
        Assert.True(errors.Count == 0, string.Join("\n", errors));
    }

    private const string OwnEnumeration = "public class Enumeration { public string V = \"v\"; }\n";
    private const string OwnConfiguration = "public class Configuration : Enumeration { public static Configuration Debug = new Configuration(); public static Configuration Release = new Configuration(); }\n";
    private const string UsesConfiguration = "    [Parameter] readonly Configuration Configuration = Configuration.Debug;\n    Configuration Other { get; set; } = Configuration.Release;\n";

    /// <summary>#363: one with the look of the template's that extends another Enumeration was deleted, and Tamp's took its place without a word.</summary>
    [Theory]
    [InlineData("using Nuke.Common.Tooling;\n" + OwnEnumeration + OwnConfiguration, "")]
    [InlineData("using Nuke.Common.Tooling;\n" + OwnConfiguration, OwnEnumeration)]
    [InlineData(OwnConfiguration, OwnEnumeration)]
    [InlineData("using Nuke.Common.Tooling;\nnamespace Acme\n{\n" + OwnEnumeration + OwnConfiguration + "}\n", "global using Acme;\n")]
    [InlineData("using Nuke.Common.Tooling;\npartial class Build\n{\n" + OwnEnumeration + OwnConfiguration + "}\n", "")]
    [InlineData("using Enumeration = Acme.Enumeration;\nusing Nuke.Common.Tooling;\n" + OwnConfiguration, "namespace Acme;\n" + OwnEnumeration)]
    // Of a project that the build references: its source isn't read.
    [InlineData("using BuildLib;\n" + OwnConfiguration, "")]
    [InlineData("using Nuke.Common.Tooling;\npublic class Configuration : BuildLib.Enumeration { public static Configuration Debug = new Configuration(); }\n", "")]
    public void A_Configuration_That_Extends_Another_Enumeration_Is_The_Builds_Own(string configuration, string other)
    {
        var build = NukeHeader.Replace("class Build", "partial class Build", StringComparison.Ordinal) + UsesConfiguration + "}\n";
        var result = new NukeMigrator(Mapping).Migrate([new SourceFile("build/Build.cs", build), new SourceFile("build/C.cs", configuration), new SourceFile("build/E.cs", other)]);

        Assert.Empty(result.Deleted);
        Assert.Contains(UsesConfiguration, string.Join("\n", result.Files[0].Text.Split('\n').Where(l => !l.Contains("TAMP-MIGRATE(boilerplate.own-configuration)", StringComparison.Ordinal))), StringComparison.Ordinal);
        Assert.Contains(configuration[configuration.IndexOf("public class", StringComparison.Ordinal)..], result.Files[1].Text, StringComparison.Ordinal);
        Assert.Equal(other, result.Files[2].Text);
        Assert.DoesNotContain(result.Report.Sites, s => s.RuleId is "boilerplate.configuration-class" or "boilerplate.own-enumeration");
        Assert.Equal(result.Files, new NukeMigrator(Mapping).Migrate(result.Files).Files);
    }

    [Fact]
    public void Beside_The_Templates_Configuration_Another_Of_The_Builds_Own_Stays()
    {
        const string own = "namespace Other;\n" + OwnEnumeration + OwnConfiguration + "public class Holder\n{\n    public Configuration C = Configuration.Debug;\n}\n";
        var result = new NukeMigrator(Mapping).Migrate([
            new SourceFile("build/Build.cs", NukeHeader + "    [Parameter] readonly Configuration Configuration = Configuration.Debug;\n}\n"),
            new SourceFile("build/Configuration.cs", TemplateConfiguration), new SourceFile("build/Own.cs", own),
        ]);

        Assert.Equal(["build/Configuration.cs"], result.Deleted);
        Assert.Equal(own, result.Files[2].Text);
        Assert.Single(result.Report.Sites, s => s.File == "build/Configuration.cs" && s.RuleId == "boilerplate.configuration-class"); // not its fields as well
        Assert.Contains("    // TAMP-MIGRATE(boilerplate.configuration-class): Configuration is now Tamp's built-in enum", result.Files[0].Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("using Nuke.Common.Tooling;", "Enumeration", "")]
    [InlineData("using Nuke.Common.Tooling;", "Enumeration", "namespace Other;\n" + OwnEnumeration)]
    [InlineData("", "Enumeration", "global using Nuke.Common.Tooling;\n")]
    [InlineData("", "Nuke.Common.Tooling.Enumeration", OwnEnumeration)]
    [InlineData("using Enumeration = Nuke.Common.Tooling.Enumeration;", "Enumeration", "")]
    public void The_Templates_Is_Known_By_NUKEs_Enumeration(string usings, string extended, string other)
    {
        var template = TemplateConfiguration.Replace("using Nuke.Common.Tooling;", usings, StringComparison.Ordinal).Replace(" : Enumeration", $" : {extended}", StringComparison.Ordinal);
        var result = new NukeMigrator(Mapping).Migrate([new SourceFile("build/Build.cs", NukeHeader + "    [Parameter] readonly Configuration Configuration = Configuration.Debug;\n}\n"), new SourceFile("build/Configuration.cs", template), new SourceFile("build/Other.cs", other)]);

        Assert.Contains("build/Configuration.cs", result.Deleted);
        Assert.Contains("TAMP-MIGRATE(boilerplate.configuration-class): Configuration is now Tamp's built-in enum", result.Files[0].Text, StringComparison.Ordinal);
    }

    [Fact]
    public void One_In_A_Linked_File_Stays_So_Nothing_Is_Said_Of_Tamps()
    {
        const string member = "\n    [Parameter] readonly Configuration Configuration = Configuration.Debug;\n";
        var result = new NukeMigrator(Mapping) { LinkedOut = path => path == "build/Configuration.cs" }.Migrate([
            new SourceFile("build/Build.cs", NukeHeader + "    int X;" + member + "}\n"), new SourceFile("build/Configuration.cs", TemplateConfiguration),
        ]);

        Assert.Equal(TemplateConfiguration, result.Files[1].Text);
        Assert.Contains("    int X;" + member, result.Files[0].Text, StringComparison.Ordinal);
    }

    [Fact]
    public void One_Whose_Own_Enumeration_Extends_NUKEs_Is_Marked_And_Kept()
    {
        var result = new NukeMigrator(Mapping).Migrate([new SourceFile("build/X.cs", OwnEnumeration.Replace("Enumeration", "Enumeration : Nuke.Common.Tooling.Enumeration", StringComparison.Ordinal) + OwnConfiguration)]);

        Assert.Contains(OwnConfiguration, result.Files[0].Text, StringComparison.Ordinal);
        Assert.Contains("TAMP-MIGRATE(boilerplate.own-enumeration): Configuration: It extends NUKE's Enumeration", result.Files[0].Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("    public static Configuration Debug = new Configuration { Value = nameof(Debug) };\n    public static Configuration Staging = new Configuration { Value = nameof(Staging) };", "values beyond Debug/Release")]
    [InlineData(null, "It extends NUKE's Enumeration, which Tamp doesn't have")]
    public void Other_Enumerations_Are_Marked_Not_Removed(string? members, string why)
    {
        var source = members is null
            ? "using Nuke.Common.Tooling;\n\npublic class Channel : Enumeration\n{\n    public static Channel Beta = new Channel { Value = \"beta\" };\n}\n"
            : "using Nuke.Common.Tooling;\n\npublic class Configuration : Enumeration\n{\n" + members + "\n}\n";
        var result = new NukeMigrator(Mapping).Migrate([new SourceFile("build/X.cs", source)]);

        Assert.Empty(result.Deleted);
        Assert.Contains("public class", result.Files[0].Text, StringComparison.Ordinal);
        Assert.Contains(result.Report.Sites, s => s.RuleId == "boilerplate.own-enumeration" && s.Outcome == Outcome.Manual && s.Marker!.Contains(why, StringComparison.Ordinal));
    }

    [Fact]
    public void A_Nuke_Settings_Type_That_Now_Names_Tamps_Is_Flagged()
    {
        // Same class name in both: after the usings change it silently retargets to Tamp's type.
        var (output, report) = Run(NukeDotNetHeader + "    DotNetBuildSettings Defaults(DotNetBuildSettings s) => s.SetAssemblyVersion(\"1.0\");\n}\n");
        Assert.Contains("// TAMP-MIGRATE(tool.dotnet): DotNetBuildSettings here was NUKE's settings type", output, StringComparison.Ordinal);
        Assert.Contains(report.Sites, s => s.RuleId == "tool.dotnet" && s.Outcome == Outcome.Manual);
    }

    [Fact]
    public void Qualified_Serilog_Calls_Are_Marked_Too()
    {
        var (output, report) = Run(NukeHeader + "    void L() { Serilog.Log.Information(\"x\"); }\n}\n");
        Assert.Contains("// TAMP-MIGRATE(logging.serilog): ", output, StringComparison.Ordinal);
        Assert.Single(report.Sites, s => s.RuleId == "logging.serilog");
    }

    [Fact]
    public void A_Missing_Default_Target_Is_Flagged()
    {
        var (output, report) = Run(NukeHeader + "    public static int Main() => Execute<Build>(x => x.Nope);\n}\n");
        Assert.Contains("TAMP-MIGRATE(boilerplate.entrypoint-default): Default target 'Nope' wasn't found", output, StringComparison.Ordinal);
        Assert.Contains(report.Sites, s => s.RuleId == "boilerplate.entrypoint-default" && s.Outcome == Outcome.Manual);
        // Main itself never depends on finding the target (#218).
        Assert.Contains("    public static int Main(string[] args) => Execute<Build>(args);\n", output, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ usings inside a namespace (#211)

    // One build, and the three places its usings can sit: above the class (NUKE's own template), after a
    // file-scoped `namespace X;`, or inside `namespace X { }`.
    private const string LayoutUsings =
        "using System;\nusing Nuke.Common;\nusing Nuke.Common.IO;\nusing Nuke.Common.Utilities;\nusing Nuke.Components;\nusing static Nuke.Common.Tools.DotNet.DotNetTasks;\n";
    private const string LayoutClass =
        "class Build : NukeBuild, ICompile\n{\n    public static int Main() => Execute<Build>(x => x.Clean);\n    AbsolutePath Out => RootDirectory / \"out\";\n"
        + "    Target Clean => _ => _.Executes(() => DotNetClean(s => s.SetConfiguration(\"Release\")));\n}\n";
    // The components part of the expected text comes from the mapping: ComponentsTests owns its wording.
    private static string ComponentMarker(string rule) => Mapping.Rules.Single(r => r.Id == rule).Marker!.Replace("{N}", "10", StringComparison.Ordinal);
    private static string Supplied(string @interface, string member)
    {
        var supplied = Mapping.Components.Interface(@interface)!.Supply[member];
        return $"    // TAMP-MIGRATE(components.haz-members): {ComponentMarker("components.haz-members")} Generated to reproduce NUKE's default: {supplied.Was}."
            + (supplied.Note is null ? "" : " " + supplied.Note) + $"\n    {supplied.Declaration}\n";
    }

    private static readonly string LayoutTampUsings =
        "using System;\nusing Tamp;\nusing Tamp.NetCli.V10;\n"
        + "// TAMP-MIGRATE(boilerplate.usings): `Nuke.Common.Utilities` has no Tamp mapping. Replace what this file uses from it, then remove the using.\n"
        + "using Nuke.Common.Utilities;\n"
        + "// TAMP-MIGRATE(components.interfaces): " + ComponentMarker("components.interfaces") + "\n"
        + "using Tamp.Components;\nusing Tamp.Components.NetCli.V10;\n";
    private static readonly string LayoutTampClass =
        "// TAMP-MIGRATE(components.dotnet-bodies): ICompile -> IDotNetCompile (Tamp.Components.NetCli.V10). " + ComponentMarker("components.dotnet-bodies") + "\n"
        + "class Build : TampBuild, IDotNetCompile\n{\n"
        + Supplied("IHazSolution", "Solution") + "\n" + Supplied("IHazConfiguration", "Configuration") + "\n"
        + "    public static int Main(string[] args) => Execute<Build>(args);\n    AbsolutePath Out => RootDirectory / \"out\";\n"
        + "    Target Clean => _ => _.Default().Executes(() => DotNet.Clean(s => s.SetConfiguration(\"Release\")));\n}\n";

    private static string Layout(string form, string usings, string cls) => form switch
    {
        "top-level" => usings + "\n" + cls,
        "file-scoped" => "namespace B;\n\n" + usings + "\n" + cls,
        "block" => "namespace B\n{\n" + Indent(usings) + "\n" + Indent(cls) + "}\n",
        _ => throw new ArgumentOutOfRangeException(nameof(form)),
    };

    private static string Indent(string text) =>
        string.Concat(text.Split('\n')[..^1].Select(l => (l.Length > 0 ? "    " + l : l) + "\n"));

    [Theory]
    [InlineData("top-level")]
    [InlineData("file-scoped")]
    [InlineData("block")]
    public void Usings_Are_Converted_Wherever_They_Are_Declared(string form)
    {
        var csproj = "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <ItemGroup>\n    <PackageReference Include=\"Nuke.Common\" Version=\"9.0.4\" />\n  </ItemGroup>\n</Project>\n";
        var result = new NukeMigrator(Mapping, new MigrationOptions(TampVersion: "1.19.0")).Migrate(
            [new SourceFile("build/Build.cs", Layout(form, LayoutUsings, LayoutClass))], ["build/_build.csproj"], _ => csproj);

        // The same code in each layout: Nuke usings dropped, renamed or marked, `using Tamp;` beside the
        // file's other usings (indented with them in a block namespace), and the DotNet call converted.
        Assert.Equal(Layout(form, LayoutTampUsings, LayoutTampClass), result.Files[0].Text);
        Assert.Empty(result.Warnings);

        // ... and the same sites as the top-level form, which was always read.
        var (_, reference) = Run(Layout("top-level", LayoutUsings, LayoutClass));
        static IEnumerable<(string, Outcome, string?)> Sites(MigrationReport r) =>
            r.Sites.Where(s => s.File == "build/Build.cs").Select(s => (s.RuleId, s.Outcome, s.Marker)).Order();
        Assert.Equal(Sites(reference), Sites(result.Report));
        Assert.Equal(3, result.Report.Sites.Count(s => s.RuleId == "boilerplate.usings" && s.Outcome == Outcome.Applied));
        Assert.Single(result.Report.Sites, s => s.RuleId == "tool.dotnet" && s.Outcome == Outcome.Applied);

        // The tool family and the components namespace reach the build project.
        var project = Assert.Single(result.Generated, g => g.Path == "build/_build.csproj").Text;
        Assert.Contains("<PackageReference Include=\"Tamp.NetCli.V10\" Version=\"1.19.0\" />", project, StringComparison.Ordinal);
        Assert.Contains("<PackageReference Include=\"Tamp.Components\" Version=\"1.19.0\" />", project, StringComparison.Ordinal);

        var (twice, second) = Run(result.Files[0].Text);
        Assert.Equal(result.Files[0].Text, twice);
        Assert.Empty(second.ChangedFiles);
    }

    [Fact]
    public void A_File_Scoped_Namespace_Keeps_Its_Header_And_The_Line_Before_Its_Usings()
    {
        // The second dogfood's layout: licence header, `namespace X;`, a blank line, then Nuke usings first.
        var (output, _) = Run("// Copyright (c) Example\nnamespace B;\n\nusing Nuke.Common;\nusing Nuke.Common.IO;\nusing System;\n\nclass Build : NukeBuild\n{\n}\n");
        Assert.Equal("// Copyright (c) Example\nnamespace B;\n\nusing Tamp;\nusing System;\n\nclass Build : TampBuild\n{\n}\n", output);
    }

    [Fact]
    public void A_Comment_On_A_Dropped_Using_Inside_A_Block_Namespace_Is_Kept_At_Its_Indentation()
    {
        var (output, _) = Run("namespace B\n{\n    // the build's usings\n    using Nuke.Common;\n    using static Nuke.Common.Tools.DotNet.DotNetTasks;\n\n    class Build : NukeBuild\n    {\n    }\n}\n");
        Assert.Equal("namespace B\n{\n    // the build's usings\n    using Tamp;\n    using Tamp.NetCli.V10;\n\n    class Build : TampBuild\n    {\n    }\n}\n", output);
    }

    [Fact]
    public void A_Namespace_Does_Not_Repeat_A_Using_Its_File_Already_Has()
    {
        // Usings on both levels: `using Tamp;` goes in once, where the outer Nuke using was.
        var (output, report) = Run("using Nuke.Common;\n\nnamespace B\n{\n    using Nuke.Common.IO;\n    using static Nuke.Common.Tools.DotNet.DotNetTasks;\n\n    class Build : NukeBuild\n    {\n        Target T => _ => _.Executes(() => DotNetBuild());\n    }\n}\n");
        Assert.Equal("using Tamp;\n\nnamespace B\n{\n    using Tamp.NetCli.V10;\n\n    class Build : TampBuild\n    {\n        Target T => _ => _.Executes(() => DotNet.Build());\n    }\n}\n", output);
        Assert.Equal(3, report.Sites.Count(s => s.RuleId == "boilerplate.usings" && s.Outcome == Outcome.Applied));
    }

    [Fact]
    public void An_Unmarked_Nuke_Using_Left_In_A_File_Is_Warned_About_And_Reported()
    {
        // The guard: a `using Nuke.*` the usings rewrite never read (here because the mapping has no rule for them)
        // must not pass in silence, because nothing that depends on it was converted either.
        var mapping = new MigrationMapping
        {
            Version = Mapping.Version, Rules = Mapping.Rules.Where(r => r.Handler != "usings").ToList(), Tools = Mapping.Tools, Gaps = Mapping.Gaps, Namespaces = Mapping.Namespaces,
        };
        var input = "using global::Nuke.Common;\n\nclass Build : NukeBuild\n{\n}\n";
        var result = new NukeMigrator(mapping).Migrate([new SourceFile("build/Build.cs", input)]);

        Assert.Equal("using global::Nuke.Common;\n\nclass Build : TampBuild\n{\n}\n", result.Files[0].Text);
        var warning = Assert.Single(result.Warnings);
        Assert.StartsWith("build/Build.cs:1: `using global::Nuke.Common;` was left in place with no TAMP-MIGRATE marker", warning, StringComparison.Ordinal);
        var site = Assert.Single(result.Report.Sites, s => s.RuleId == "boilerplate.usings");
        Assert.Equal(("build/Build.cs", 1, Outcome.Unmapped), (site.File, site.Line, site.Outcome));
        Assert.Contains("`using global::Nuke.Common;` was left in place with no marker", site.Marker, StringComparison.Ordinal);
        Assert.Contains(site, result.Report.Markers);

        // Still there on a second run, so still reported: the report never gets quieter on its own.
        var second = new NukeMigrator(mapping).Migrate([new SourceFile("build/Build.cs", result.Files[0].Text)]);
        Assert.Empty(second.Report.ChangedFiles);
        Assert.Single(second.Warnings);
    }

    [Fact]
    public void A_Marked_Nuke_Using_Is_Not_Warned_About()
    {
        // Kept on purpose, under a marker: that is the contract, not a miss.
        var result = new NukeMigrator(Mapping).Migrate([new SourceFile("build/Build.cs", "namespace B;\nusing Nuke.Common;\nusing Nuke.Common.Utilities;\n\nclass Build : NukeBuild\n{\n}\n")]);
        Assert.Contains("// TAMP-MIGRATE(boilerplate.usings): `Nuke.Common.Utilities` has no Tamp mapping.", result.Files[0].Text, StringComparison.Ordinal);
        Assert.Empty(result.Warnings);
        Assert.Single(result.Report.Sites, s => s.RuleId == "boilerplate.usings" && s.Outcome == Outcome.Unmapped);
    }

    // ------------------------------------------------------------------ a whole build: report, idempotence, compiles

    private const string Corpus = """
        using System;
        using System.IO;
        using Nuke.Common;
        using Nuke.Common.IO;
        using Nuke.Common.ProjectModel;
        using Nuke.Common.Tooling;
        using Serilog;
        using static Nuke.Common.Tools.DotNet.DotNetTasks;

        class Build : NukeBuild
        {
            public static int Main() => Execute<Build>(x => x.Compile);

            [Parameter("Configuration")] readonly Configuration Configuration = IsLocalBuild ? Configuration.Debug : Configuration.Release;
            [Solution] readonly Solution Solution;
            [Secret] [Parameter] readonly string NuGetApiKey;
            [PathExecutable] readonly Tool Git;

            AbsolutePath ArtifactsDirectory => RootDirectory / "artifacts";

            Target Clean => _ => _
                .Before(Restore)
                .Executes(() =>
                {
                    ArtifactsDirectory.CreateOrCleanDirectory();
                });

            Target Restore => _ => _
                .Executes(() =>
                {
                    DotNetRestore(s => s
                        .SetProjectFile(Solution));
                });

            Target Compile => _ => _
                .DependsOn(Restore)
                .Executes(() => DotNetBuild(s => s
                    .SetProjectFile("Example.sln")
                    .SetConfiguration(Configuration)
                    .EnableNoRestore()));

            Target Pack => _ => _
                .DependsOn(Compile)
                .Produces(ArtifactsDirectory / "*.nupkg")
                .Executes(() =>
                {
                    Log.Information("Packing into {Dir}", ArtifactsDirectory);
                    DotNetPack(s => s
                        .SetProject("Example.sln")
                        .SetConfiguration(Configuration)
                        .EnableNoBuild()
                        .SetOutputDirectory(ArtifactsDirectory)
                        .SetVersion("1.0.0"));
                });
        }

        """;

    [Fact]
    public void The_Coverage_Report_Counts_Every_Site()
    {
        var (_, report) = Run(Corpus);

        // auto: 5 usings (4 + the DotNetTasks using static), base class, entrypoint, [Parameter], IsLocalBuild,
        //       [PathExecutable], RootDirectory, AbsolutePath, CreateOrCleanDirectory, Before, DependsOn x2,
        //       Executes x4, Produces, Target x4, the 3 DotNet calls, and [Solution] = 29.
        Assert.Equal(new CoverageSummary(Applied: 29, Assisted: 1, Manual: 1, Unmapped: 0), report.Summary);
        Assert.Collection(report.Markers,
            m => Assert.Equal(("injection.secret", Outcome.Assisted, 16), (m.RuleId, m.Outcome, m.Line)),
            m => Assert.Equal(("logging.serilog", Outcome.Manual, 47), (m.RuleId, m.Outcome, m.Line)));
        Assert.Equal(3, report.Sites.Count(s => s.RuleId == "tool.dotnet" && s.Outcome == Outcome.Applied));
        Assert.Equal(["build/Build.cs"], report.ChangedFiles);

        var json = report.ToJson();
        Assert.Contains("\"applied\": 29", json, StringComparison.Ordinal);
        Assert.Contains("\"ruleId\": \"logging.serilog\"", json, StringComparison.Ordinal);
        Assert.Contains("\"outcome\": \"Manual\"", json, StringComparison.Ordinal);
        Assert.Contains("| `build/Build.cs:47` | `logging.serilog` | manual |", report.ToMarkdown(), StringComparison.Ordinal);
    }

    [Fact]
    public void Running_Twice_Changes_Nothing_The_Second_Time()
    {
        var (once, _) = Run(Corpus);
        var (twice, report) = Run(once);

        Assert.Equal(once, twice);
        Assert.Empty(report.ChangedFiles);
    }

    [Fact]
    public void A_Crlf_Build_Stays_Crlf_And_Is_Still_Idempotent()
    {
        // Normalise first: this test file is itself CRLF on a Windows checkout.
        var crlf = Corpus.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal)
            + "class Extra { void T() { Log.Warning(\"w\"); } }\r\n";
        var (once, _) = Run(crlf);
        var (twice, _) = Run(once);

        Assert.DoesNotContain("\n", once.Replace("\r\n", "", StringComparison.Ordinal), StringComparison.Ordinal); // no bare LF
        Assert.Contains("// TAMP-MIGRATE(logging.serilog): ", once, StringComparison.Ordinal);
        Assert.Equal(once, twice);
    }

    [Fact]
    public void Running_Twice_On_A_Marked_Build_Adds_No_Second_Marker()
    {
        var input = NukeDotNetHeader + "    void T() { DotNetToolRestore(); Log.Warning(\"w\"); }\n    [GitRepository] readonly GitRepository Repo;\n}\n";
        var (once, _) = Run(input);
        var (twice, report) = Run(once);

        Assert.Equal(once, twice);
        Assert.Empty(report.ChangedFiles);
        Assert.NotEmpty(report.Markers); // still reported: they're unresolved
    }

    [Fact]
    public void The_Converted_Corpus_Compiles_Against_Tamp()
    {
        var (output, _) = Run(Corpus);
        // The one Serilog call is a marker for a person; take it out so the rest must compile as written.
        // Line by line, not by "...\n": on a Windows checkout this file (and so Corpus) is CRLF.
        var tamp = string.Join("\n", output.Split('\n')
            .Where(l => l.TrimEnd('\r') != "using Serilog;" && !l.Contains("Log.Information(", StringComparison.Ordinal)));

        var errors = Compile(tamp);
        Assert.True(errors.Count == 0, string.Join("\n", errors) + "\n---\n" + tamp);
    }

    // ------------------------------------------------------------------ helpers

    private static (string Output, MigrationReport Report) Run(string source, MigrationOptions? options = null)
    {
        var result = new NukeMigrator(Mapping, options).Migrate([new SourceFile("build/Build.cs", source)]);
        return (result.Files[0].Text, result.Report);
    }

    private static List<string> Compile(string source)
    {
        var platform = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
        var references = platform
            .Concat([typeof(TampBuild).Assembly.Location, typeof(DotNet).Assembly.Location])
            .Select(p => MetadataReference.CreateFromFile(p));
        var compilation = CSharpCompilation.Create("Converted",
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest))],
            references,
            new CSharpCompilationOptions(OutputKind.ConsoleApplication, nullableContextOptions: NullableContextOptions.Disable));
        return compilation.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => d.ToString())
            .ToList();
    }
}
