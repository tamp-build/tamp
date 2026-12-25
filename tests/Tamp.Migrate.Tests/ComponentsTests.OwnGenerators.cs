using Tamp.Migrate.Report;
using Tamp.Migrate.Rewriting;
using Xunit;

namespace Tamp.Migrate.Tests;

/// <summary>
/// #352: classes of the build's own that extend a CI generator of NUKE's, a part of what one generates, or any other attribute
/// of NUKE's that Tamp has nothing for. The class and its uses are marked, and every error of theirs is behind a marker.
/// </summary>
public sealed partial class ComponentsTests
{
    private const string OwnCi = "boilerplate.own-ci-generator";
    private const string OwnBuildAttribute = "boilerplate.own-build-attribute";

    private const string Ci = "using System.Collections.Generic;\nusing Nuke.Common.CI;\nusing Nuke.Common.Execution;\nusing Nuke.Common.Tooling;\nusing Nuke.Common.Utilities;\n"
        + "using Nuke.Common.CI.GitHubActions;\nusing Nuke.Common.CI.GitHubActions.Configuration;\n";

    private const string MyCi = "class MyCiAttribute : GitHubActionsAttribute\n{\n    public MyCiAttribute(string name, GitHubActionsImage image) : base(name, image) { }\n";
    private const string UseMyCi = "[MyCi(\"ci\", GitHubActionsImage.UbuntuLatest, On = new[] { GitHubActionsTrigger.Push }, InvokedTargets = new[] { \"A\" })]";

    // The attribute is on the build class, where NUKE looks for it.
    private static string OnBuild(string use, string classes, string usings = Ci, string statement = "") =>
        (InTarget(usings, statement) + "\n" + classes + "\n").Replace("class Build ", use + "\nclass Build ", StringComparison.Ordinal);

    private static string AllMarked(string source, string rule, params string[] marked)
    {
        var (output, report) = Run(source);

        AssertStable(output);
        foreach (var name in marked) HasMarker(output, rule, name + ": ");
        Assert.Contains(report.Markers, m => m.RuleId == rule && m.Outcome == Outcome.Manual);
        var errors = Verified(output);
        Assert.Contains(errors, e => e.FlaggedBy?.RuleId == rule);
        Assert.All(errors, e => Assert.True(e.FlaggedBy is not null, $"{e}\n{output}"));
        return output;
    }

    [Theory]
    [InlineData("}")]
    [InlineData("    protected override GitHubActionsJob GetJobs(GitHubActionsImage image, IReadOnlyCollection<ExecutableTarget> targets)\n    {\n        var job = base.GetJobs(image, targets);\n        job.Name = \"x\";\n        return job;\n    }\n}")]
    [InlineData("    public override ConfigurationEntity GetConfiguration(IReadOnlyCollection<ExecutableTarget> targets)\n    {\n        PublishArtifacts = false;\n        this.CacheKeyFiles = new string[0];\n        return base.GetConfiguration(targets);\n    }\n}")]
    public void An_Own_CI_Generator_Is_Marked_With_Its_Uses_And_Kept(string body)
    {
        var output = AllMarked(OnBuild(UseMyCi, MyCi + body), OwnCi, "MyCiAttribute", "[MyCi]");

        // The user's design stays to be read, and the marker says that it is not applied.
        foreach (var line in (MyCi + body).Split('\n').Append(UseMyCi)) Assert.Contains(line, output, StringComparison.Ordinal);
        Assert.Contains("(an overridden GetConfiguration, GetJobs or Write, a property it sets) is no longer applied", output, StringComparison.Ordinal);
        // Not NUKE's own attribute, and not the build class's list of invoked targets.
        Assert.DoesNotContain("TAMP-MIGRATE(boilerplate.ci-generation)", output, StringComparison.Ordinal);
        Assert.DoesNotContain("TAMP-MIGRATE(boilerplate.target-lists)", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Nuke.Common.CI.AppVeyor.AppVeyorAttribute", "InvokedTargets = new[] { \"A\" }")]
    [InlineData("Nuke.Common.CI.AzurePipelines.AzurePipelinesAttribute", "NonEntryTargets = new[] { \"A\" }")]
    [InlineData("Nuke.Common.CI.SpaceAutomation.SpaceAutomationAttribute", "VolumeSize = \"1\"")]
    [InlineData("Nuke.Common.CI.TeamCity.TeamCityAttribute", "VcsTriggeredTargets = new[] { \"A\" }")]
    [InlineData("Nuke.Common.CI.TeamCity.TeamCityTokenAttribute", "")]
    [InlineData("Nuke.Common.CI.ConfigurationAttributeBase", "AutoGenerate = false")]
    public void So_Is_One_That_Extends_Any_Other_Of_Nukes_Generators(string nuke, string arguments)
    {
        var name = nuke[(nuke.LastIndexOf('.') + 1)..];
        AllMarked(OnBuild($"[MyCi({arguments})]", $"class MyCiAttribute : {name}\n{{\n    public MyCiAttribute() : base(\"x\") {{ }}\n}}", $"using {nuke[..nuke.LastIndexOf('.')]};\n"), OwnCi, "MyCiAttribute", "[MyCi]");
        AllMarked(OnBuild("[MyCi]", $"abstract class AAttribute : {nuke} {{ }}\nclass MyCiAttribute : AAttribute {{ }}", ""), OwnCi, "AAttribute", "MyCiAttribute", "[MyCi]");
    }

    /// <summary>A build that overrides GetJobs mostly does it for steps of its own (NSwag does).</summary>
    [Fact]
    public void A_Step_Of_The_Builds_Own_Is_Marked_Where_It_Is_Declared_And_Used()
    {
        AllMarked(OnBuild(UseMyCi, MyCi + "    protected override GitHubActionsJob GetJobs(GitHubActionsImage image, IReadOnlyCollection<ExecutableTarget> targets)\n    {\n        var job = base.GetJobs(image, targets);\n"
            + "        var steps = new List<GitHubActionsStep>(job.Steps);\n        steps.Insert(0, new SetupStep { Sdk = \"10\" });\n        job.Steps = steps.ToArray();\n        return job;\n    }\n}\n"
            + "class SetupStep : GitHubActionsStep\n{\n    public string Sdk { get; set; }\n    public override void Write(CustomFileWriter writer) => writer.WriteLine(Sdk);\n}"), OwnCi, "MyCiAttribute", "[MyCi]", "SetupStep");
    }

    [Theory]
    [InlineData("BuildExtensionAttributeBase, IOnBuildCreated\n{\n    public override float Priority => 1;\n    public void OnBuildCreated(IReadOnlyCollection<ExecutableTarget> targets) => Console.WriteLine(Build);\n}", "[My(Priority = 2)]")]
    [InlineData("ShutdownDotNetAfterServerBuildAttribute { }", "[My(EnableLogging = true)]")]
    [InlineData("UnsetVisualStudioEnvironmentVariablesAttribute { }", "[My]")]
    [InlineData("VerbosityMappingAttribute\n{\n    public MyAttribute() : base(typeof(ConsoleColor)) { }\n}", "[My(Quiet = \"Red\")]")]
    [InlineData("Nuke.Common.Tools.DotNet.DotNetVerbosityMappingAttribute { }", "[My]")]
    [InlineData("ArgumentsFromGitCommitMessageAttribute { }", "[My(Prefix = \"x\")]")]
    [InlineData("DisableDefaultOutputAttribute { }", "[My]")]
    [InlineData("RequiresAttribute<System.Text.StringBuilder> { }", "[My(Version = \"1\")]")]
    public void An_Own_Attribute_That_Extends_Another_Build_Attribute_Is_Marked(string extends, string use) =>
        AllMarked(OnBuild(use, "class MyAttribute : " + extends), OwnBuildAttribute, "MyAttribute", "[My]");

    [Fact]
    public void One_On_The_Assembly_Has_Its_Marker_Above_The_Whole_Line()
    {
        var output = AllMarked(InTarget(Ci + "[assembly: My]\n", "") + "class MyAttribute : EnumValueAttribute\n{\n    public MyAttribute() : base(\"x\") { }\n}\n", OwnBuildAttribute, "MyAttribute", "[My]");

        Assert.Contains("\n[assembly: My]\n", output, StringComparison.Ordinal);
    }

    /// <summary>The marker is about the class of NUKE's too: no other says the same of it.</summary>
    [Fact]
    public void What_An_Own_Class_Extends_Has_No_Marker_Of_Its_Own()
    {
        var output = AllMarked(OnBuild("[My]", "class MyAttribute : CheckPathEnvironmentVariableAttribute { }"), OwnBuildAttribute, "MyAttribute", "[My]");

        Assert.DoesNotContain("TAMP-MIGRATE(boilerplate.unmapped-name)", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("class GitHubActionsAttribute : Attribute { }\nclass MyCiAttribute : GitHubActionsAttribute { }")]
    [InlineData("class MyCiAttribute : Attribute { }")]
    [InlineData("class MyCiAttribute : Acme.Thing.GitHubActionsAttribute { }")]
    public void An_Own_Class_That_Only_Looks_Like_A_Generator_Is_Left_Alone(string classes)
    {
        var (output, report) = Run(OnBuild("[MyCi]", classes));

        Assert.Contains("\n[MyCi]\nclass Build", output, StringComparison.Ordinal);
        Assert.Contains(classes, output, StringComparison.Ordinal);
        Assert.DoesNotContain(report.Markers, m => m.RuleId is OwnCi or OwnBuildAttribute);
    }

    [Fact]
    public void An_Error_In_A_Generator_That_Is_Not_About_The_Base_Is_Not_Flagged()
    {
        var (output, _) = Run(OnBuild("[MyCi(\"ci\", Gone.Image)]", MyCi + "    static int Bad() => NoSuch.Thing;\n}\n", statement: "Missing.Call();"));

        var unflagged = Verified(output).Where(e => e.FlaggedBy is null).Select(e => e.Message).ToList();

        Assert.Equal(3, unflagged.Count);
        foreach (var name in new[] { "NoSuch", "Gone", "Missing" }) Assert.Contains(unflagged, m => m.Contains(name, StringComparison.Ordinal));
    }

    /// <summary>The build class has an InvokedTargets of its own from NUKE. Only the attribute's is not that one.</summary>
    [Fact]
    public void InvokedTargets_Of_The_Build_Class_Keeps_Its_Marker()
    {
        var (output, _) = Run(OnBuild(UseMyCi, MyCi + "}", statement: "Console.WriteLine(InvokedTargets.Count);"));

        AssertStable(output);
        HasMarker(output, "boilerplate.target-lists");
        Assert.Equal(1, output.Split("boilerplate.target-lists").Length - 1);
    }
}
