using Xunit;

namespace Tamp.Migrate.Tests;

/// <summary>
/// #356: a tool wrapper of the build's own, in the shape NUKE gives its own: a class that extends <c>ToolTasks</c>, the settings of
/// its verbs and the setters for those. Every error it is left with is behind a marker that is about it, and no other error is.
/// </summary>
public sealed partial class ComponentsTests
{
    private const string OwnTool = "boilerplate.own-tool";
    private const string Tooling = "using System.Collections.Generic;\nusing Nuke.Common.Tooling;\n";

    private const string Raw = "    public static IReadOnlyCollection<Output> Acme(ArgumentStringHandler arguments, string workingDirectory = null) => new AcmeTasks().Run(arguments, workingDirectory);\n"
        + "    public static string AcmePath { get => new AcmeTasks().GetToolPathInternal(); set => new AcmeTasks().SetToolPath(value); }\n";
    private const string Verbs = "    public static IReadOnlyCollection<Output> AcmePush(AcmePushSettings options = null) => new AcmeTasks().Run<AcmePushSettings>(options);\n"
        + "    public static IReadOnlyCollection<Output> AcmePush(Configure<AcmePushSettings> configurator) => new AcmeTasks().Run<AcmePushSettings>(configurator.Invoke(new AcmePushSettings()));\n";
    private const string Settings = "[Command(Type = typeof(AcmeTasks), Command = nameof(AcmeTasks.AcmePush), Arguments = \"push\")]\nclass AcmePushSettings : ToolOptions\n{\n"
        + "    [Argument(Format = \"{value}\", Position = 1)] public string Package => Get<string>(() => Package);\n    public bool? Force => Get<bool?>(() => Force);\n}\n";
    private const string Setters = "static class AcmePushSettingsExtensions\n{\n    [Builder(Type = typeof(AcmePushSettings), Property = nameof(AcmePushSettings.Package))]\n"
        + "    public static T SetPackage<T>(this T o, string v) where T : AcmePushSettings => o.Modify(b => b.Set(() => o.Package, v));\n"
        + "    public static AcmePushSettings EnableForce(this AcmePushSettings o) => o.Modify(b => b.Set(() => o.Force, true));\n}\n";

    private static string Tasks(string body, string head = "[NuGetTool(Id = \"Acme.Tool\", Executable = \"acme.dll\")]\nclass AcmeTasks : ToolTasks, IRequireNuGetPackage") => head + "\n{\n" + body + "}\n";

    private static string WithTool(string classes, string statement = "", string members = "", string usings = "") => InTarget(Tooling + usings, statement, members) + "\n" + classes;

    private static List<string> UnflaggedIn(string source) =>
        Verified(Run(source).Output).Where(e => e.FlaggedBy is null).Select(e => e.Message).ToList();

    [Theory]
    [InlineData("[NuGetTool(Id = \"x\")]\nclass AcmeTasks : ToolTasks")]
    [InlineData("class AcmeTasks : ToolTasks")]
    [InlineData("class AcmeTasks : Nuke.Common.Tooling.ToolTasks")]
    [InlineData("[PathTool(Executable = \"acme\")]\nclass AcmeTasks : ToolTasks, IRequirePathTool")]
    [InlineData("[NpmTool(Id = \"acme\")]\nclass AcmeTasks : ToolTasks, IRequireNpmPackage")]
    [InlineData("[AptGetTool(Id = \"acme\")]\nclass AcmeTasks : ToolTasks, IRequireAptGetPackage")]
    [InlineData("class AcmeTasks : IRequireNuGetPackage")] // NUKE 8's shape
    public void An_Own_Tool_Class_Is_Marked_And_Kept(string head)
    {
        var output = AllMarked(WithTool(Tasks("", head), "Console.WriteLine(new AcmeTasks());"), OwnTool, "AcmeTasks");

        Assert.Contains("\n" + Tasks("", head).Split('\n')[^4] + "\n{\n}\n", output, StringComparison.Ordinal);
        // What to write in its place, and that until then nothing runs.
        Assert.Contains("nothing of it runs until it is rewritten", output, StringComparison.Ordinal);
        Assert.Contains("write a method that returns a CommandPlan: X.Plan(", output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_Whole_Wrapper_Has_One_Marker_A_Class_And_One_A_Use()
    {
        var output = AllMarked(WithTool(Tasks(Raw + Verbs) + Settings + Setters, "AcmeTasks.Acme($\"push {1}\");\n        AcmeTasks.AcmePush(s => s.SetPackage(\"a\").EnableForce());"),
            OwnTool, "AcmeTasks", "AcmePushSettings", "AcmePushSettingsExtensions, AcmePushSettings");

        Assert.Equal(5, output.Split($"// TAMP-MIGRATE({OwnTool})").Length - 1);
        Assert.Contains(Setters.Split('\n')[4], output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("var s = new AcmePushSettings().SetPackage(\"a\");\n        Console.WriteLine(s.Package + s.ProcessToolPath);", "")]
    [InlineData("AcmeTasks.AcmePush(s => s.SetPackage(\"a\").SetProcessWorkingDirectory(\"x\").AddProcessAdditionalArguments(\"-v\"));", "")]
    [InlineData("AcmeTasks.AcmePush(Common(new AcmePushSettings()));", "    AcmePushSettings Common(AcmePushSettings s) => s.EnableForce().Apply(x => x);\n")]
    [InlineData("AcmeTasks.AcmePush(Defaults);", "    readonly AcmePushSettings Defaults = new AcmePushSettings().SetPackage(\"a\");\n")]
    [InlineData("AcmeTasks.AcmePush(Push);", "    Configure<AcmePushSettings> Push => _ => _.SetPackage(\"a\");\n")]
    public void So_Is_Each_Way_To_Use_It(string statement, string members) =>
        AllMarked(WithTool(Tasks(Raw + Verbs) + Settings + Setters, statement, members), OwnTool, "AcmeTasks", "AcmePushSettings");

    [Fact]
    public void A_Use_Without_The_Class_Name_Is_Marked_Too() =>
        AllMarked(WithTool(Tasks(Raw + Verbs) + Settings + Setters, "Acme(\"push\");\n        AcmePush(s => s.SetPackage(\"a\"));\n        Console.WriteLine(AcmePath);", usings: "using static AcmeTasks;\n"), OwnTool, "AcmeTasks");

    [Fact]
    public void What_A_Wrapper_Overrides_Is_Its_Markers_Too() =>
        AllMarked(WithTool(Tasks("    protected override string GetToolPath(ToolOptions options = null) => ToolPathResolver.GetPathExecutable(\"acme\");\n"
            + "    protected override T PreProcess<T>(T options) => base.PreProcess(options);\n    protected override IReadOnlyCollection<Output> Run<T>(T options = null) => base.Run(options);\n"
            + "    public static object Info() => new AcmeTasks().Run<ToolOptions, string>(null);\n")), OwnTool, "AcmeTasks");

    [Fact]
    public void So_Is_A_Class_That_Extends_An_Own_Base_With_Settings_Of_Its_Own() =>
        AllMarked(WithTool("abstract class OwnBase<TSettings> : ToolTasks where TSettings : ToolOptions\n{\n    protected void Exec(TSettings s) => Run(s);\n}\nclass AcmeTasks : OwnBase<AcmeSettings>\n{\n"
            + "    public static void Go(AcmeSettings s) => new AcmeTasks().Exec(s);\n}\nclass AcmeSettings : ToolOptions { }\n", "AcmeTasks.Go(new AcmeSettings());"), OwnTool, "OwnBase", "AcmeTasks", "AcmeSettings");

    /// <summary>NUKE 8: settings are properties to set, and each setter works on a copy.</summary>
    [Fact]
    public void So_Are_Settings_In_The_Shape_Of_Nuke_8() =>
        AllMarked(WithTool("class AcmeSettings : ToolSettings\n{\n    public override string ProcessToolPath => base.ProcessToolPath ?? \"acme\";\n    public virtual string Key { get; internal set; }\n"
            + "    protected override Arguments ConfigureProcessArguments(Arguments arguments)\n    {\n        arguments.Add(\"--key {value}\", Key);\n        return base.ConfigureProcessArguments(arguments);\n    }\n}\n"
            + "static class AcmeSettingsExtensions\n{\n    public static T SetKey<T>(this T s, string key) where T : AcmeSettings\n    {\n        s = s.NewInstance();\n        s.Key = key;\n        return s;\n    }\n}\n",
            "Console.WriteLine(new AcmeSettings().SetKey(\"k\"));"), OwnTool, "AcmeSettings", "AcmeSettingsExtensions, AcmeSettings");

    [Theory]
    [InlineData("class MyTasks : DotNetTasks { }", "using Nuke.Common.Tools.DotNet;\n", "For what NUKE's DotNetTasks did, Tamp has DotNet (")]
    [InlineData("class MyTasks : DotNetBuildSettings { }", "using Nuke.Common.Tools.DotNet;\n", "For what NUKE's DotNetTasks did, Tamp has DotNet (")]
    [InlineData("class MyTasks : Nuke.Common.Tools.Docker.DockerOptionsBase { }", "", "For what NUKE's DockerTasks did, Tamp has Docker (")]
    [InlineData("class MyTasks : Nuke.Common.Tools.SignTool.SignToolTasks { }", "", "Part of a tool wrapper")]
    public void One_That_Extends_A_Tool_Of_Nukes_Names_Tamps_For_It(string classes, string usings, string text) =>
        HasMarker(AllMarked(WithTool(classes + "\n", "Console.WriteLine(new MyTasks());", usings: usings), OwnTool, "MyTasks"), OwnTool, "MyTasks: " + text);

    [Fact]
    public void So_Does_One_With_The_Name_Of_A_Tool_Of_Nukes() =>
        HasMarker(AllMarked(WithTool(Tasks("", "class HelmTasks : ToolTasks")), OwnTool, "HelmTasks"), OwnTool, "HelmTasks: For what NUKE's HelmTasks did, Tamp has Helm (");

    /// <summary>The marker is about what NUKE's class gave. An error that has nothing to do with it stays unflagged.</summary>
    [Theory]
    [InlineData("    static int Bad() => NoSuch.Thing;\n", "", "NoSuch")]
    [InlineData("    static int Bad() => \"text\";\n", "", "'int'")]
    [InlineData("    static void Set(int a) { }\n    static void Bad() => Set(1, 2);\n", "", "'Set'")]
    [InlineData("    public static void Go(int a) { }\n", "AcmeTasks.Go(\"x\");", "'int'")]
    [InlineData("", "Console.WriteLine(AcmeTasks.NotThere);", "NotThere")]
    [InlineData("", "Console.WriteLine(new AcmePushSettings().NotThere);", "NotThere")]
    [InlineData("", "AcmeTasks.AcmePush(\"push\");", "'AcmePushSettings'")]
    [InlineData("    public static void One(AcmePushSettings s) { }\n", "AcmeTasks.One(s => s);", "'AcmePushSettings'")]
    [InlineData("", "string s = () => 1;", "'string'")]
    public void Any_Other_Error_In_Or_Beside_A_Wrapper_Is_Not_Its_Markers(string body, string statement, string named) =>
        Assert.Contains(named, Assert.Single(UnflaggedIn(WithTool(Tasks(Raw + Verbs + body) + Settings + Setters, statement))), StringComparison.Ordinal);

    [Fact]
    public void Nor_Is_One_In_The_Setters() =>
        Assert.Contains("'string'", Assert.Single(UnflaggedIn(WithTool(Tasks(Raw + Verbs) + Settings + Setters.Replace("    public static AcmePushSettings Enable",
            "    public static string Mix(this AcmePushSettings o, string x) => x.Modify(1);\n    public static AcmePushSettings Enable", StringComparison.Ordinal)))), StringComparison.Ordinal);

    /// <summary>A static class with other extension methods too is not a wrapper's: only what uses one is marked in it.</summary>
    [Fact]
    public void A_Mixed_Class_Of_Extensions_Is_Marked_Where_It_Uses_The_Settings()
    {
        var output = AllMarked(WithTool(Tasks(Raw + Verbs) + Settings + Setters + "static class Helpers\n{\n    public static string Twice(this string s) => s + s;\n    public static AcmePushSettings Common(this AcmePushSettings s) => s.SetProcessWorkingDirectory(\"x\");\n}\n"), OwnTool, "AcmeTasks");

        Assert.Contains("static class Helpers\n{\n    public static string Twice(this string s) => s + s;\n    // TAMP-MIGRATE(boilerplate.own-tool): AcmePushSettings: ", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("abstract class ToolTasks { public string Run(string a) => a; }\nclass AcmeTasks : ToolTasks { }\nabstract class ToolOptions { }\nclass AcmeSettings : ToolOptions { }\nstatic class E { public static AcmeSettings SetKey(this AcmeSettings s) => s; }")]
    [InlineData("static class AcmeTasks { public static void Run(AcmeSettings s) { } }\nclass AcmeSettings { }\nstatic class E { public static AcmeSettings SetKey(this AcmeSettings s) => s; }")]
    [InlineData("class AcmeTasks : Acme.Thing.ToolTasks { }\nclass AcmeSettings : Acme.Thing.DotNetBuildSettings { }")]
    public void A_Class_That_Only_Shares_A_Name_Is_Left_Alone(string classes)
    {
        var (output, _) = Run(WithTool(classes + "\n"));

        Assert.DoesNotContain(OwnTool, output, StringComparison.Ordinal);
        Assert.Contains(classes, output, StringComparison.Ordinal);
    }

    /// <summary>`Options` is a class of NUKE 9; in a NUKE 8 build it is somebody else's.</summary>
    [Theory]
    [InlineData("8.1.4", false)]
    [InlineData("9.0.4", true)]
    public void A_Name_Of_Another_Major_Is_Not_Nukes(string version, bool marked)
    {
        var project = Csproj.Replace("9.0.4", version, StringComparison.Ordinal);
        var output = new Rewriting.NukeMigrator(Mapping).Migrate([new Rewriting.SourceFile("build/Build.cs", WithTool("class Mine : Options { }\n"))], ["build/_build.csproj"], _ => project).Files[0].Text;

        Assert.Equal(marked, output.Contains($"// TAMP-MIGRATE({OwnTool}): Mine: ", StringComparison.Ordinal));
    }

    [Fact]
    public void Another_Mention_Of_ToolTasks_Is_Marked() =>
        HasMarker(Checked(WithTool("", "Console.WriteLine(Name<ToolTasks>());", "    static string Name<T>() where T : ToolTasks => typeof(T).Name;\n")).Output, "boilerplate.unmapped-name");
}
