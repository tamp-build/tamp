using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Tamp.Migrate.Mapping;
using Tamp.Migrate.Rewriting;
using Tamp.Migrate.Verify;
using Tamp.NetCli.V10;
using Xunit;

namespace Tamp.Migrate.Tests;

/// <summary>
/// What a marker claims of the statement or member it is above (tamp-build/tamp#364), rule by rule. Each build is migrated by the
/// real rewriter and compiled, so an error here is one that the rewrite does leave behind, in the compiler's own words.
/// </summary>
public sealed class VerifyMarkerClaimsTests
{
    private static readonly MigrationMapping Mapping = MigrationMapping.LoadEmbedded();

    private static readonly MetadataReference[] References = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
        .Concat([typeof(TampBuild).Assembly.Location, typeof(DotNet).Assembly.Location, typeof(Tamp.Components.ICompile).Assembly.Location, typeof(Tamp.Components.NetCli.V10.IDotNetCompile).Assembly.Location])
        .Distinct(StringComparer.OrdinalIgnoreCase).Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)).ToArray();

    // Serilog came with NUKE: the build project's marker has the directive.
    private static readonly SourceFile Project = new("build/_build.csproj", "<Project>\n  <!-- TAMP-MIGRATE(boilerplate.build-project): confirm -->\n</Project>\n");

    private const string Usings = """
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using Nuke.Common;
        using Nuke.Common.CI;
        using Nuke.Common.CI.AppVeyor;
        using Nuke.Common.CI.GitHubActions;
        using Nuke.Common.CI.TeamCity;
        using Nuke.Common.Execution;
        using Nuke.Common.Git;
        using Nuke.Common.IO;
        using Nuke.Common.ProjectModel;
        using Nuke.Common.Tooling;
        using Nuke.Common.Tools.Docker;
        using Nuke.Common.Tools.DotNet;
        using Nuke.Common.Tools.GitVersion;
        using Nuke.Common.Utilities.Collections;
        using Nuke.Components;
        using Serilog;
        using static Nuke.Common.IO.FileSystemTasks;
        using static Nuke.Common.Tools.Docker.DockerTasks;
        using static Nuke.Common.Tools.DotNet.DotNetTasks;

        """;

    // What the build has besides, none of it in error and none of it with a marker that matters here.
    private const string Rest = """
            static string Take(int value) => value.ToString();
            static T Same<T>(T value) => value;
            AbsolutePath Out => RootDirectory / "out";
            Target Compile => _ => _.Executes(() => { });
        """;

    private sealed record Migrated(string Text, IReadOnlyList<VerifiedError> Errors);

    private static Migrated Migrate(string members, string bases = "NukeBuild", string outside = "", string attributes = "")
    {
        var source = $"{Usings}{attributes}\nclass Build : {bases}\n{{\n{members}\n\n{Rest}\n}}\n{outside}\n";
        var result = new NukeMigrator(Mapping).Migrate([new SourceFile("build/Build.cs", source), new SourceFile("build/Configuration.cs", MigratorTests.TemplateConfiguration)]);
        return new Migrated(result.Files[0].Text, Verify([.. result.Files]));
    }

    private static IReadOnlyList<VerifiedError> Verify(IReadOnlyList<SourceFile> files)
    {
        var compilation = CSharpCompilation.Create("Migrated", files.Select(f => CSharpSyntaxTree.ParseText(f.Text, new CSharpParseOptions(LanguageVersion.Latest), f.Path)), References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        return new ErrorAttributor(files, Project, Verifier.RuleNames(Mapping)).Attribute(compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).Select(d =>
        {
            var at = d.Location.GetLineSpan();
            return new CompilerError(at.Path, at.StartLinePosition.Line + 1, at.StartLinePosition.Character + 1, at.EndLinePosition.Line + 1, at.EndLinePosition.Character + 1, d.Id, d.GetMessage(System.Globalization.CultureInfo.InvariantCulture));
        }).ToList());
    }

    // The rule's marker is there and has the error that is about it; the unrelated error beside that is nobody's; and there is no other unflagged one.
    private static void AssertClaims(string rule, string own, Migrated build)
    {
        var shown = $"{build.Text[build.Text.IndexOf("class Build", StringComparison.Ordinal)..]}\n{string.Join("\n", build.Errors.Select(e => $"{e.FlaggedBy?.RuleId ?? "UNFLAGGED"} {e.Line}:{e.Column} {e.Id} {e.Message}"))}";
        var unrelated = build.Errors.Where(IsUnrelated).ToList();
        Assert.True(build.Text.Contains($"TAMP-MIGRATE({rule})", StringComparison.Ordinal), $"no marker\n{shown}");
        Assert.True(build.Errors.Any(e => e.Message.Contains(own, StringComparison.Ordinal) && e.FlaggedBy?.RuleId == rule), $"'{own}' isn't {rule}'s\n{shown}");
        Assert.True(unrelated.Count > 0, $"no unrelated error\n{shown}");
        Assert.True(unrelated.All(e => e.FlaggedBy is null), $"the unrelated error is claimed\n{shown}");
        Assert.True(build.Errors.All(e => IsUnrelated(e) || e.FlaggedBy is not null), $"an error of the migration is unflagged\n{shown}");
    }

    // `NoSuch.Thing` is missing. `Take("s")` is there and is given the wrong thing: what it returns is known, so the compiler still looks at the rest.
    private static bool IsUnrelated(VerifiedError e) => e.Message.Contains("'NoSuch'", StringComparison.Ordinal) || e.Message.Contains("'string' to 'int'", StringComparison.Ordinal);

    [Theory]
    // boilerplate
    [InlineData("boilerplate.usings", "'Nuke'", "void X() { Nuke.Common.Tools.DotNet.DotNetTasks.DotNetBuild(NoSuch.Thing); }")]
    [InlineData("boilerplate.lifecycle-hooks", "no suitable method found to override", "protected override void OnBuildInitialized() { NoSuch.Thing(); }")]
    [InlineData("boilerplate.lifecycle-hooks", "'OnBuildFinished'", "protected override void OnBuildFinished() { base.OnBuildFinished(); NoSuch.Thing(); }")]
    [InlineData("boilerplate.configure-delegate", "'Configure<>'", "static void X(Configure<string> c, NoSuch other) { }")]
    [InlineData("boilerplate.report-summary", "'ReportSummary'", "void X() { Same<object>(ReportSummary(_ => _) ?? NoSuch.Thing); }")]
    [InlineData("boilerplate.target-lists", "'InvokedTargets'", "bool X => InvokedTargets.Contains(NoSuch.Thing);")]
    [InlineData("boilerplate.for-each", "'ForEach'", "void X() { Out.GlobFiles(\"*\").ForEach(x => Console.WriteLine(x), NoSuch.Thing); }")]
    [InlineData("boilerplate.for-each", "'DeleteDirectory'", "void X() { Out.GlobDirectories(NoSuch.Thing).ForEach(DeleteDirectory); }")]
    // injection
    [InlineData("injection.attribute-arguments", "'List'", "[Parameter(List = false, Separator = NoSuch.Thing)] readonly string[] X;")]
    [InlineData("injection.ci-host", "'CI'", "[CI] readonly GitHubActions X = Same(NoSuch.Thing);")]
    [InlineData("injection.ci-host", "'GitHubActions'", "string X => GitHubActions.Instance.Ref + NoSuch.Thing;")]
    [InlineData("injection.nuget-package", "'NuGetPackageAttribute'", "[NuGetPackage(NoSuch.Thing, \"x.exe\", Framework = \"net8.0\")] readonly Tool X;")]
    [InlineData("injection.gitversion", "'GitVersion'", "[GitVersion(Framework = NoSuch.Thing)] readonly GitVersion X;")]
    [InlineData("injection.secret", "'int' to 'Tamp.Secret'", "[Secret] readonly int X = 5, Y = NoSuch.Thing;")]
    [InlineData("injection.git-repository-members", "'Identifier'", "string X(GitRepository repo) => repo.Identifier + NoSuch.Thing;")]
    [InlineData("injection.git-repository-branch-tests", "'IsOnMainBranch'", "bool X(GitRepository repo) => repo.IsOnMainBranch() || NoSuch.Thing;")]
    [InlineData("injection.git-repository-factory", "'FromUrl'", "object X() => GitRepository.FromUrl(NoSuch.Thing);")]
    [InlineData("injection.git-protocol", "'GitProtocol'", "bool X(object p) => p is GitProtocol.Ssh || NoSuch.Thing;")]
    [InlineData("injection.solution-all-projects", "'Directory'", "object X(Solution s) => new object[] { s.AllProjects.First().Directory, NoSuch.Thing };")]
    [InlineData("injection.solution-get-project", "'Directory'", "object X(Solution s) => new object[] { s.GetProject(\"a\").Directory, NoSuch.Thing };")]
    [InlineData("injection.solution-get-project", "'Tamp.SolutionProject' to 'string", "object X(Solution s) => new object[] { System.IO.Path.GetFileName(s.GetProject(\"a\")), NoSuch.Thing };")]
    [InlineData("injection.solution-get-all-projects", "'GetAllProjects'", "object X(Solution s) => s.GetAllProjects(NoSuch.Thing);")]
    [InlineData("injection.project", "'Directory'", "object X(Project p) => Same(NoSuch.Thing) ?? p.Directory;")]
    [InlineData("injection.host", "'Host'", "bool X => Host is GitHubActions || NoSuch.Thing;")]
    [InlineData("injection.tool-invocation", "'workingDirectory'", "[PathExecutable] readonly Tool Rg; void X() { Same(new object[] { Rg(\"a\", workingDirectory: Out), NoSuch.Thing }); }")]
    // paths
    [InlineData("paths.build-project", "'BuildProjectDirectory'", "object X => BuildProjectDirectory / NoSuch.Thing;")]
    [InlineData("paths.delete-many", "'DeleteDirectories'", "void X() { Same<object>(NoSuch.Thing ?? Out.GlobDirectories(\"*\").DeleteDirectories()); }")]
    [InlineData("paths.copy", "'createDirectories'", "void X() { Same(new object[] { Out.Copy(Out, createDirectories: true), NoSuch.Thing }); }")]
    [InlineData("paths.move", "'createDirectories'", "void X() { Same(new object[] { Out.Move(Out, createDirectories: true), NoSuch.Thing }); }")]
    [InlineData("paths.copy-to-directory", "'createDirectories'", "void X() { Same(new object[] { Out.CopyToDirectory(Out, createDirectories: true), NoSuch.Thing }); }")]
    // target_dsl
    [InlineData("target_dsl.component-target", "DependsOn", "Target X => _ => _.DependsOn<ICompile>().Description(NoSuch.Thing);")]
    [InlineData("target_dsl.inherit", "'Inherit'", "Target X => _ => _.Inherit(NoSuch.Thing);")]
    [InlineData("target_dsl.only-when", "'string'", "Target X => _ => _.OnlyWhenStatic(() => IsLocalBuild, () => IsServerBuild).Description(NoSuch.Thing);")]
    [InlineData("target_dsl.only-when", "takes 3 arguments", "Target X => _ => _.OnlyWhenStatic(() => IsLocalBuild, () => IsLocalBuild, () => IsServerBuild).Description(NoSuch.Thing);")]
    [InlineData("target_dsl.requires", "takes 3 arguments", "Target X => _ => _.Requires(() => IsLocalBuild, () => IsLocalBuild, () => IsServerBuild).Description(NoSuch.Thing);")]
    [InlineData("target_dsl.requires", "to 'bool'", "Target X => _ => _.Requires(() => Out).Requires(() => NoSuch.Thing);")]
    [InlineData("target_dsl.requires", "to type 'string'", "Target X => _ => _.Requires(() => IsLocalBuild, () => IsServerBuild).Description(NoSuch.Thing);")]
    [InlineData("target_dsl.consumes", "Consumes", "Target X => _ => _.Consumes(Compile).Description(NoSuch.Thing);")]
    [InlineData("target_dsl.partition", "'Partition'", "[Partition(NoSuch.Thing)] readonly Partition X;")]
    [InlineData("target_dsl.partition-call", "'Partition'", "Target X => _ => _.Partition(NoSuch.Thing);")]
    [InlineData("target_dsl.partition-use", "'Partition'", "object X => Partition.GetCurrent(NoSuch.Thing);")]
    [InlineData("target_dsl.unmapped", "'WhenSkipped'", "Target X => _ => _.WhenSkipped(DependencyBehavior.Skip).Description(NoSuch.Thing);")]
    [InlineData("target_dsl.unmapped", "'DependencyBehavior'", "Target X => _ => _.WhenSkipped(DependencyBehavior.Skip).Description(NoSuch.Thing);")]
    [InlineData("target_dsl.unmapped", "'TryAfter'", "Target X => _ => _.TryAfter(NoSuch.Thing);")]
    [InlineData("target_dsl.when", "'When'", "Target X => _ => _.When(NoSuch.Thing, _ => _.Description(\"x\"));")]
    [InlineData("target_dsl.base", "'Base'", "Target X => _ => _.Base().Description(NoSuch.Thing);")]
    [InlineData("target_dsl.depends-on-context", "'DependsOnContext'", "Target X => _ => _.DependsOnContext<NoSuch>();")]
    // logging and tools
    [InlineData("logging.serilog", "'Log'", "void X() { Log.Information(\"{A}\", NoSuch.Thing); }")]
    [InlineData("logging.serilog", "'Serilog'", "void X() { Serilog.Log.Information(\"{A}\", NoSuch.Thing); }")]
    [InlineData("tool.dotnet", "'DotNetRun'", "void X() { DotNetRun(s => s, NoSuch.Thing); }")]
    [InlineData("tool.dotnet", "'DotNetTasks'", "void X() { Same<object>(DotNetTasks.DotNetRun(s => s) ?? NoSuch.Thing); }")]
    [InlineData("tool.dotnet", "'DotNetRun'", "Target X => _ => _.Description(NoSuch.Thing).Executes(() => DotNetRun(s => s));")]
    [InlineData("tool.dotnet", "'SetAssemblyVersion'", "DotNetBuildSettings X(DotNetBuildSettings s) { return s.SetAssemblyVersion(NoSuch.Thing); }")]
    [InlineData("tool.dotnet", "'minimal'", "void X() { DotNetBuild(s => s.SetProjectFile(NoSuch.Thing).SetVerbosity(DotNetVerbosity.minimal)); }")]
    [InlineData("tool.dotnet", "'string' to 'Tamp.Secret'", "void X() { DotNetNuGetPush(s => s.SetTargetPath(NoSuch.Thing).SetApiKey(\"key\")); }")]
    [InlineData("tool.dotnet", "'<null>' to 'Tamp.NetCli.V10.DotNetVerbosity'", "void X() { DotNetBuild(s => s.SetProjectFile(NoSuch.Thing).SetVerbosity(null)); }")]
    [InlineData("injection.solution-get-project", "'System.Guid' to 'string'", "object X(Solution s) => new object[] { s.GetProject(Guid.Empty), NoSuch.Thing };")]
    [InlineData("tool.docker", "'DockerBuild'", "void X() { Same<object>(DockerBuild(s => s) ?? NoSuch.Thing); }")]
    public void A_Marker_Claims_What_Its_Rule_Is_About_And_Not_Another_Error_Beside_It(string rule, string own, string members) => AssertClaims(rule, own, Migrate("    " + members));

    /// <summary>In the arguments of the rule's own call too. The compiler then says nothing of the call itself, so this is the only error, and it is nobody's.</summary>
    [Theory]
    [InlineData("paths.copy", "void X() { Out.Copy(Out / Take(\"s\"), createDirectories: true); }")]
    [InlineData("paths.move", "void X() { Out.Move(Out / Take(\"s\"), createDirectories: true); }")]
    [InlineData("paths.copy-to-directory", "void X() { Out.CopyToDirectory(Out / Take(\"s\"), createDirectories: true); }")]
    [InlineData("paths.delete-many", "void X() { Out.GlobDirectories(Take(\"s\")).DeleteDirectories(); }")]
    [InlineData("injection.solution-all-projects", "object X(Solution s) => s.AllProjects.First(p => p.Name == Take(\"s\")).Directory;")]
    [InlineData("injection.solution-get-project", "object X(Solution s) => s.GetProject(Take(\"s\")).Directory;")]
    [InlineData("target_dsl.only-when", "Target X => _ => _.OnlyWhenStatic(() => Take(\"s\") == null, () => IsLocalBuild);")]
    [InlineData("target_dsl.requires", "Target X => _ => _.Requires(() => Take(\"s\") == null, () => IsLocalBuild);")]
    [InlineData("injection.solution-get-project", "string X(Solution s) => System.IO.Path.Combine(s.GetProject(\"a\"), Take(\"s\"));")]
    [InlineData("injection.tool-invocation", "[PathExecutable] readonly Tool Rg; void X() { Rg(Take(\"s\"), workingDirectory: Out); }")]
    [InlineData("target_dsl.requires", "Target X => _ => _.Requires(() => NoSuch.Thing).Executes(() => { });")]
    [InlineData("target_dsl.only-when", "Target X => _ => _.OnlyWhenDynamic(() => NoSuch.Thing);")]
    [InlineData("target_dsl.consumes", "Target X => _ => _.Consumes(NoSuch.Thing);")]
    [InlineData("logging.serilog", "void X() { Log.Information(\"{A}\", Take(\"s\")); }")]
    [InlineData("tool.dotnet", "void X() { DotNetBuild(s => s.SetProjectFile(NoSuch.Thing).SetVerbosity(DotNetVerbosity.Quiet)); }")]
    [InlineData("tool.dotnet", "void X() { DotNetNuGetPush(s => s.SetTargetPath(\"*\").SetApiKey(Take(\"s\"))); }")]
    [InlineData("injection.solution-get-project", "object X(Solution s) => s.GetProject(NoSuch.Thing);")]
    [InlineData("boilerplate.for-each", "void X() { Out.GlobDirectories(\"*\").ForEach(NoSuch); }")]
    public void An_Error_In_The_Arguments_Of_The_Rules_Own_Call_Is_Not_The_Markers(string rule, string members)
    {
        var build = Migrate("    " + members);

        Assert.Contains($"TAMP-MIGRATE({rule})", build.Text, StringComparison.Ordinal);
        var unrelated = build.Errors.Where(IsUnrelated).ToList();
        Assert.NotEmpty(unrelated);
        Assert.All(unrelated, e => Assert.True(e.FlaggedBy is null, $"{e}\n{build.Text}"));
    }

    /// <summary>
    /// "DotNetTestSettings here was NUKE's settings type .. whose setters differ. Check each setter used on it": a setter of it that
    /// doesn't take what NUKE's did is what the marker is about, whatever the compiler calls that. The same mistake inside the argument isn't.
    /// </summary>
    [Theory]
    [InlineData("CS1503", ".SetConfiguration(\"Release\")")] // Tamp's Configuration, for NUKE's string
    [InlineData("CS1503", ".SetConfiguration(IsLocalBuild ? (\"Debug\") : \"Release\")")]
    [InlineData("CS1503", ".SetVerbosity(\"quiet\")")]
    [InlineData("CS1503", ".SetProperty(\"Key\", true)")] // an object
    [InlineData("CS1503", ".SetNoRestore(null)")] // a bool?
    [InlineData("CS1503", ".SetProject(new[] { \"a\" })")]
    [InlineData("CS1660", ".SetProject(() => \"a\")")]
    [InlineData("CS7036", ".SetNoRestore()")]
    [InlineData("CS1501", ".AddLogger(\"trx\", \"html\")")]
    [InlineData("CS1739", ".SetConfiguration(configuration: \"Release\")")]
    [InlineData("CS0117", ".SetVerbosity(DotNetVerbosity.minimal)")]
    [InlineData("CS1061", ".SetProjectFile(\"a.csproj\")")]
    [InlineData("CS1503", ".SetFramework(\"net10.0\").SetConfiguration(\"Release\")")]
    public void A_Settings_Types_Marker_Claims_A_Setter_That_Differs(string id, string setters)
    {
        const string New = "new DotNetTestSettings()";
        foreach (var members in new[]
        {
            $"static DotNetTestSettings Common = {New}{setters};",
            $"DotNetTestSettings Common => ({New}){setters};",
            $"DotNetTestSettings Common(DotNetTestSettings s) => s{setters};",
            $"DotNetTestSettings Common(DotNetTestSettings s) {{ return s{setters}; }}",
            $"object Common() {{ var a = {New}{setters}; return a; }}",
            $"DotNetTestSettings Common(DotNetTestSettings s) {{ var a = s; DotNetTestSettings b = a; return b{setters}; }}",
            $"DotNetTestSettings Common(DotNetTestSettings s) {{ return Local(){setters}; DotNetTestSettings Local() => s; }}",
            $"DotNetTestSettings A = {New}; DotNetTestSettings Common => A{setters}; DotNetTestSettings B() => this.A{setters}; DotNetTestSettings C => B(){setters};",
            $"Func<DotNetTestSettings, DotNetTestSettings> Common = s => s{setters};",
            $"Func<DotNetTestSettings, DotNetTestSettings> Common => (s) => s{setters};",
        })
        {
            var build = Migrate("    static bool IsLocalBuild => true;\n    " + members);

            Assert.True(build.Errors.Any(e => e.Id == id && e.FlaggedBy?.RuleId == "tool.dotnet"), $"no {id} is the marker's\n{build.Text}\n{string.Join("\n", build.Errors)}");
            Assert.All(build.Errors, e => Assert.True(e.FlaggedBy is not null, $"{e}\n{build.Text}"));
        }
    }

    [Theory]
    [InlineData("static DotNetTestSettings X = new DotNetTestSettings().SetConfiguration(NoSuch.Thing);")]
    [InlineData("static DotNetTestSettings X = new DotNetTestSettings().SetProject(Take(\"s\"));")]
    [InlineData("static DotNetTestSettings X = new DotNetTestSettings().SetConfiguration(Take(\"s\"));")]
    [InlineData("DotNetTestSettings X(DotNetTestSettings s) { Take(\"s\"); return s; }")]
    // The setter of another object, whatever its name.
    [InlineData("class Other { public Other SetCount(int value) => this; } object X(DotNetTestSettings s, Other o) => o.SetCount(\"s\");")]
    [InlineData("class Other { public Other SetCount(int value) => this; } Other O; object X(DotNetTestSettings s) { var o = O; return o.SetCount(\"s\"); }")]
    [InlineData("class Other { public Other SetCount(int value) => this; } Func<Other, DotNetTestSettings, object> X = (o, s) => o.SetCount(\"s\");")]
    [InlineData("class Other { public Other SetCount(int value) => this; } object X(DotNetTestSettings s) { Func<Other, object> f = s => s.SetCount(\"s\"); return f; }")]
    // What isn't a setter.
    [InlineData("object X(DotNetTestSettings s) => s.Equals(Take(\"s\"));")]
    public void A_Settings_Types_Marker_Does_Not_Claim_Another_Error_Beside_Its_Setters(string members)
    {
        var build = Migrate("    " + members);

        Assert.Contains("DotNetTestSettings here was NUKE's settings type", build.Text, StringComparison.Ordinal);
        var unrelated = Assert.Single(build.Errors, IsUnrelated);
        Assert.True(unrelated.FlaggedBy is null, $"{unrelated}\n{build.Text}");
    }

    /// <summary>Every tool's, on code as the migration leaves it: the claim is no list of the .NET CLI's setters.</summary>
    [Fact]
    public void Every_Tools_Settings_Marker_Claims_The_Same()
    {
        Assert.True(Mapping.Tools.Count > 3);
        Assert.All(Mapping.Tools, tool =>
        {
            var type = tool.Verbs.Keys.First() + "Settings";
            var errors = VerifyMembers($$"""
                    class {{type}} { public {{type}} SetPath(string value) => this; public {{type}} SetFlag(bool value) => this; }
                    // TAMP-MIGRATE({{tool.Id}}): {{type}} here was NUKE's settings type; it now names Tamp's {{type}}, whose setters differ. Check each setter used on it.
                    object X => new object[] { new {{type}}().SetPath(1), new {{type}}().SetFlag(), new {{type}}().SetPath("a", "b"), new {{type}}().SetPath(path: "a"), new {{type}}().SetGone(1), new {{type}}().SetPath(NoSuch.Thing), Take("s") };
                """);

            Assert.Equal(["CS1061", "CS1501", "CS1503", "CS1739", "CS7036"], errors.Where(e => e.FlaggedBy is not null).Select(e => e.Id).Order());
            Assert.Equal(["CS0103", "CS1503"], errors.Where(e => e.FlaggedBy is null).Select(e => e.Id).Order());
        });
    }

    /// <summary>Code that doesn't compile can name itself.</summary>
    [Fact]
    public void A_Local_That_Is_Its_Own_Value_Is_No_Settings()
    {
        var errors = VerifyMembers("""
                // TAMP-MIGRATE(tool.dotnet): DotNetTestSettings here was NUKE's settings type; it now names Tamp's.
                object X() { var a = b.SetPath(1); var b = a.SetPath(1); var c = c.SetPath(1); return c; }
            """);

        Assert.NotEmpty(errors);
        Assert.All(errors, e => Assert.Null(e.FlaggedBy));
    }

    /// <summary>Rules whose marker needs more of the build than a member of its class.</summary>
    [Theory]
    [InlineData("boilerplate.ci-generation", "'GitHubActionsImage'", "", "NukeBuild", "", "[GitHubActions(\"ci\", GitHubActionsImage.UbuntuLatest, On = new[] { GitHubActionsTrigger.Push }, CacheKeyFiles = new[] { NoSuch.Thing })]")]
    [InlineData("boilerplate.ci-generation", "'IPublish'", "", "NukeBuild", "", "[GitHubActions(\"ci\", InvokedTargets = new[] { nameof(IPublish.Publish) }, CacheKeyFiles = new[] { NoSuch.Thing })]")]
    [InlineData("boilerplate.ci-generation", "no target type", "", "NukeBuild", "", "[GitHubActions(\"ci\", OnPushBranches = [\"main\"], CacheKeyFiles = new[] { NoSuch.Thing })]")]
    [InlineData("boilerplate.ci-generation", "'TeamCityAgentPlatform'", "", "NukeBuild", "", "[TeamCity(TeamCityAgentPlatform.Windows, Version = NoSuch.Thing)]")]
    [InlineData("boilerplate.build-attributes", "'ShutdownDotNetAfterServerBuild'", "", "NukeBuild", "", "[ShutdownDotNetAfterServerBuild(NoSuch.Thing)]")]
    [InlineData("boilerplate.entrypoint-default", "to 'string[]'", "static System.Linq.Expressions.Expression<Func<Build, Target>> Chosen => x => x.Compile; static object X => new object[] { Execute<Build>(Chosen), NoSuch.Thing }; public static int Main() => Execute<Build>(Chosen);", "NukeBuild", "", "")]
    [InlineData("boilerplate.configuration-class", "'Tamp.Configuration' to 'string", "[Parameter] readonly Configuration Configuration = NoSuch.Thing;\n    string X => System.IO.Path.GetFileName(Configuration);", "NukeBuild", "", "")]
    [InlineData("injection.solution-generated", "'Core'", "[Solution(GenerateProjects = true)] readonly Solution Solution; object X => new object[] { Solution.Core, NoSuch.Thing };", "NukeBuild", "", "")]
    [InlineData("injection.git-repository", "'GetGitHubOwner'", "[GitRepository] readonly GitRepository Repo = NoSuch.Thing;\n    string X => Repo.GetGitHubOwner();", "NukeBuild", "", "")]
    [InlineData("components.target-override", "'Inherit'", "public Target Restore => _ => _.Inherit<IRestore>().Description(NoSuch.Thing);", "NukeBuild, IRestore", "", "")]
    [InlineData("components.unshipped", "'IPublish'", "object X => new object[] { this as IPublish, NoSuch.Thing };", "NukeBuild", "", "")]
    [InlineData("components.nuke-build", "'INukeBuild'", "object X => new object[] { this as INukeBuild, NoSuch.Thing };", "NukeBuild", "", "")]
    [InlineData("components.nuke-build-constraint", "'IsLocalBuild'", "static object X<T>(T build) where T : INukeBuild => new object[] { build.IsLocalBuild, NoSuch.Thing };", "NukeBuild", "", "")]
    [InlineData("components.members", "'PackagesDirectory'", "object X => new object[] { ((IPack)this).PackagesDirectory, NoSuch.Thing };", "NukeBuild", "", "")]
    [InlineData("components.members", "'Build.PackSettings' in explicit interface declaration", "object IPack.PackSettings => NoSuch.Thing;", "NukeBuild", "", "")]
    [InlineData("gap.git", "'GitTasks'", "object X => new object[] { Nuke1(), GitTasks.Git(\"status\"), NoSuch.Thing }; static object Nuke1() => null;", "NukeBuild", "", "")]
    public void A_Marker_Claims_What_Its_Rule_Is_About_In_A_Whole_Build(string rule, string own, string members, string bases, string outside, string attributes) =>
        AssertClaims(rule, own, Migrate("    " + members, bases, outside, attributes));

    // What a person has changed since still has the errors of what is left.
    private static IReadOnlyList<VerifiedError> VerifyMembers(string members) => Verify([new SourceFile("build/Build.cs", $"using System;\nusing Tamp;\n\nclass Build : TampBuild\n{{\n{members}\n\n{Rest}\n}}\n")]);

    [Fact]
    public void A_Members_Marker_Still_Has_Them_When_Its_Host_Is_Tamps()
    {
        var errors = VerifyMembers("""
                GitHubActionsHost GitHubActions => CiHost.Detect() as GitHubActionsHost;
                // TAMP-MIGRATE(injection.ci-host-members): Tamp's GitHubActionsHost doesn't have this member.
                object X => new object[] { GitHubActions.RepositoryOwner, GitHubActions?.RunAttempt, GitHubActions.Missing, "".RepositoryOwner };
            """);

        Assert.Equal(["'RepositoryOwner'", "'RunAttempt'"], errors.Where(e => e.FlaggedBy?.RuleId == "injection.ci-host-members").Select(e => e.Message.Split(' ').First(w => w is "'RepositoryOwner'" or "'RunAttempt'")));
        Assert.Equal(2, errors.Count(e => e.FlaggedBy is null)); // a member the rule doesn't have, and the name on another type
    }

    /// <summary>Not a rule of the mapping: a marker of a person's own has the names it starts with, as one for a tool with no counterpart has.</summary>
    [Fact]
    public void A_Marker_Of_No_Rule_Claims_The_Names_It_Starts_With()
    {
        var errors = VerifyMembers("""
                // TAMP-MIGRATE(acme.shared): Shared.Announce, Other: moved to another repository.
                object X => new object[] { Shared.Announce("x"), Other.Call(), NoSuch.Thing };
                // TAMP-MIGRATE(acme.todo): look at this again
                object Y => NoSuch.Thing;
            """);

        Assert.Equal(["Shared", "Other"], errors.Where(e => e.FlaggedBy?.RuleId == "acme.shared").Select(e => e.Message.Split('\'')[1]));
        Assert.Equal(2, errors.Count(e => e.FlaggedBy is null && IsUnrelated(e)));
        Assert.DoesNotContain(errors, e => e.FlaggedBy?.RuleId == "acme.todo");
    }

    /// <summary>A NUKE name in the arguments of a marked call has a marker of its own: the call's says nothing of it, and so doesn't claim it.</summary>
    [Fact]
    public void A_Nuke_Name_In_The_Arguments_Of_A_Marked_Call_Has_Its_Own_Marker()
    {
        var build = Migrate("    void X() { Out.GlobFiles(\"*\").ForEach(EnsureCleanDirectory); }");

        Assert.Contains("TAMP-MIGRATE(boilerplate.for-each)", build.Text, StringComparison.Ordinal);
        Assert.Contains("TAMP-MIGRATE(boilerplate.unmapped-name): EnsureCleanDirectory", build.Text, StringComparison.Ordinal);
        Assert.All(build.Errors, e => Assert.NotNull(e.FlaggedBy));
    }

    /// <summary>
    /// Every rule and every tool of the mapping, a new one included: whatever its marker is about, a name that none of them could
    /// know is not claimed by it, in a statement, in a target's chain or in an attribute.
    /// </summary>
    [Fact]
    public void No_Rule_And_No_Tool_Claims_A_Name_It_Does_Not_Know()
    {
        var ids = Mapping.Rules.Select(r => r.Id).Concat(Mapping.Tools.Select(t => t.Id)).ToList();
        Assert.True(ids.Count > 100);
        Assert.All(ids, id =>
        {
            var errors = VerifyMembers($$"""
                    // TAMP-MIGRATE({{id}}): confirm
                    object X => NoSuch.Thing;
                    // TAMP-MIGRATE({{id}}): confirm
                    Target Y => _ => _.Description(NoSuch.Thing).Executes(() => Console.WriteLine(NoSuch.Thing));
                    // TAMP-MIGRATE({{id}}): confirm
                    [Parameter(NoSuch.Thing)] readonly NoSuch Z = Take("s");
                    void W()
                    {
                        // TAMP-MIGRATE({{id}}): confirm
                        Console.WriteLine(NoSuch.Thing);
                        // TAMP-MIGRATE({{id}}): confirm
                        foreach (var x in NoSuch.Things) Console.WriteLine(x);
                    }
                """);
            Assert.True(errors.Count >= 7, $"{id}: {errors.Count}");
            Assert.All(errors, e => Assert.True(e.FlaggedBy is null, $"{id}: {e}"));
        });
    }

    /// <summary>Some claims read which member is missing from which type, so the compiler has to say it in English on every machine.</summary>
    [Fact]
    public void The_Compiler_Is_Asked_For_English()
    {
        var (shell, arguments) = OperatingSystem.IsWindows() ? ("cmd.exe", new[] { "/d", "/c", "echo %DOTNET_CLI_UI_LANGUAGE%" }) : ("/bin/sh", ["-c", "echo $DOTNET_CLI_UI_LANGUAGE"]);

        var finished = RunReport.RunToItsEnd(shell, arguments, Path.GetTempPath(), TimeSpan.FromMinutes(5));

        Assert.Equal("en", finished.StandardOutput.Trim());
    }
}
