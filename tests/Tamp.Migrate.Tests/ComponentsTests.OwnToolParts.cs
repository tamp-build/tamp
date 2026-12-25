using Xunit;

namespace Tamp.Migrate.Tests;

/// <summary>
/// #360: what goes with a tool wrapper of the build's own: an <c>Enumeration</c> for its arguments, a method for the settings of any
/// tool, a <c>Tool</c> that no attribute injected, and the log levels in NUKE's attributes. Each marker is about its own errors only.
/// </summary>
public sealed partial class ComponentsTests
{
    private const string OwnEnumeration = "boilerplate.own-enumeration";
    private const string ToolCall = "injection.tool-call";

    private const string Level = "class AcmeLevel : Enumeration\n{\n    public static AcmeLevel High = new AcmeLevel { Value = \"high\" };\n    public static AcmeLevel Low = new AcmeLevel { Value = \"low\" };\n}\n";
    private const string TakesText = "    static void Take(string s) { }\n";

    private static string LevelWith(string members) => Level[..^2] + members + "}\n";

    // ------------------------------------------------------------------ an own Enumeration

    [Theory]
    [InlineData("class AcmeLevel : Enumeration", "    public static AcmeLevel High = new AcmeLevel { Value = \"high\" };\n")]
    [InlineData("class AcmeLevel : Nuke.Common.Tooling.Enumeration", "    public static AcmeLevel High = new AcmeLevel { Value = \"high\" };\n")]
    // As NUKE generates its own.
    [InlineData("[Serializable]\n[TypeConverter(typeof(TypeConverter<AcmeLevel>))]\npartial class AcmeLevel : Enumeration", "    public static AcmeLevel High = (AcmeLevel) \"high\";\n    public static implicit operator AcmeLevel(string value)\n    {\n        return new AcmeLevel { Value = value };\n    }\n")]
    [InlineData("class AcmeLevel : Enumeration", "    public string Upper => Value.ToUpperInvariant();\n    public bool Is(string s) => this.Value == s;\n    static string Of(AcmeLevel l) => l.Value;\n    static string Text(AcmeLevel l) => l;\n")]
    public void An_Own_Enumeration_Is_Marked_And_Kept(string head, string members)
    {
        var output = AllMarked(WithTool($"{head}\n{{\n{members}}}\n", usings: "using System.ComponentModel;\n"), OwnEnumeration, "AcmeLevel");

        Assert.Contains($"\n{head}\n{{\n{members}}}\n", output, StringComparison.Ordinal);
        Assert.Contains("make it an enum: on the command line a value is given by its name", output, StringComparison.Ordinal);
        Assert.DoesNotContain("TAMP-MIGRATE(boilerplate.configuration-class)", output, StringComparison.Ordinal);
    }

    [Fact]
    public void So_Is_One_That_Extends_An_Own_Base() =>
        AllMarked(WithTool("abstract class Base : Enumeration { }\nclass AcmeLevel : Base\n{\n    public static AcmeLevel High = new AcmeLevel { Value = \"high\" };\n}\n", "string s = AcmeLevel.High;"), OwnEnumeration, "Base", "AcmeLevel");

    [Theory]
    [InlineData("string s = AcmeLevel.High;")]
    [InlineData("Take(AcmeLevel.High);")]
    [InlineData("var all = new string[] { AcmeLevel.High, \"x\" };")]
    [InlineData("var l = AcmeLevel.High; if (l == \"high\") return;")]
    [InlineData("Take((string) AcmeLevel.High);")]
    [InlineData("Take(AcmeLevel.High ?? AcmeLevel.Low);")]
    // No errors, and another text.
    [InlineData("Console.WriteLine(AcmeLevel.High);")]
    [InlineData("Take($\"--level {AcmeLevel.High}\");")]
    [InlineData("Take(\"--level \" + AcmeLevel.High);")]
    [InlineData("Take(AcmeLevel.High.ToString());")]
    public void Where_A_Value_Is_Used_As_Text_Is_Marked_Too(string statement)
    {
        var output = AllMarked(WithTool(Level, statement, TakesText), OwnEnumeration, "AcmeLevel");

        Assert.Contains($"// TAMP-MIGRATE({OwnEnumeration}): AcmeLevel: Used as text here", output, StringComparison.Ordinal);
    }

    [Fact]
    public void So_Is_One_That_A_Setter_Of_Tamps_No_Longer_Takes() =>
        AllMarked(WithTool(Level, "DotNetTasks.DotNetBuild(s => s.SetConfiguration(AcmeLevel.High));", usings: "using Nuke.Common.Tools.DotNet;\n"), OwnEnumeration, "AcmeLevel");

    [Theory]
    [InlineData("var l = AcmeLevel.High; if (l == AcmeLevel.Low) Keep(l);", "    static void Keep(AcmeLevel l) { }\n")]
    [InlineData("Same(AcmeLevel.High);", "    static T Same<T>(T l) => l;\n")]
    [InlineData("Console.WriteLine(nameof(AcmeLevel));", "    [Parameter] readonly AcmeLevel Level = AcmeLevel.Low;\n")]
    public void Any_Other_Use_Is_Not(string statement, string members) =>
        Assert.Equal(1, AllMarked(WithTool(Level, statement, members), OwnEnumeration, "AcmeLevel").Split($"TAMP-MIGRATE({OwnEnumeration})").Length - 1);

    [Fact]
    public void An_Enumeration_In_A_Wrapper_Has_Its_Own_Marker() =>
        AllMarked(WithTool(Tasks(Raw + Verbs) + Settings + Setters + Level + "static class LevelExtensions\n{\n    public static AcmePushSettings SetLevel(this AcmePushSettings o, AcmeLevel l) => o.SetPackage(l);\n}\n",
            "AcmeTasks.AcmePush(s => s.SetLevel(AcmeLevel.High));"), OwnEnumeration, "AcmeLevel");

    [Theory]
    [InlineData("    static int Bad() => NoSuch.Thing;\n", "", "NoSuch")]
    [InlineData("    static int Bad() => \"text\";\n", "", "'int'")]
    [InlineData("    static int Bad(string s) => s.Value;\n", "", "'string'")]
    [InlineData("", "string s = AcmeLevel.High; NoSuch.Call();", "NoSuch")]
    [InlineData("", "string s = AcmeLevel.High; int i = AcmeLevel.High;", "'int'")]
    [InlineData("", "Console.WriteLine(AcmeLevel.Mid);", "Mid")]
    [InlineData("", "Console.WriteLine(AcmeLevel.High.Value);", "'Value'")]
    [InlineData("", "string s = AcmeLevel.High; Two(AcmeLevel.High, 1); Two(\"\" + AcmeLevel.High + AcmeLevel.High.Value, 1);", "'Value'")]
    [InlineData("", "Two(AcmeLevel.High, \"x\");", "'int'")]
    public void Any_Other_Error_In_Or_Beside_An_Own_Enumeration_Is_Not_Its_Markers(string body, string statement, string named) =>
        Assert.Contains(named, Assert.Single(UnflaggedIn(WithTool(LevelWith(body), statement, "    static void Two(string s, int i) { }\n"))), StringComparison.Ordinal);

    [Fact]
    public void The_Templates_Configuration_Is_Replaced_And_Not_Marked_As_One()
    {
        var (output, _) = Run(WithTool(MigratorTests.TemplateConfiguration[MigratorTests.TemplateConfiguration.IndexOf('[')..], "Console.WriteLine(Configuration);", "    [Parameter] readonly Configuration Configuration = Configuration.Debug;\n", "using System.ComponentModel;\n"));

        Assert.DoesNotContain(OwnEnumeration, output, StringComparison.Ordinal);
        Assert.DoesNotContain("class Configuration", output, StringComparison.Ordinal);
        HasMarker(output, "boilerplate.configuration-class", "Configuration is now Tamp's built-in enum");
    }

    [Fact]
    public void An_Enumeration_Of_The_Builds_Own_Is_Left_Alone()
    {
        const string own = "class Enumeration { public string Value { get; set; } }\n";
        var (output, _) = Run(WithTool(own + Level, "Console.WriteLine(AcmeLevel.High);"));

        Assert.DoesNotContain("TAMP-MIGRATE", output, StringComparison.Ordinal);
        Assert.EndsWith(own + Level, output, StringComparison.Ordinal);
    }

    /// <summary>A build that an earlier version migrated has the other rule's marker, and keeps just that.</summary>
    [Fact]
    public void One_That_Was_Marked_Before_Keeps_Its_Marker()
    {
        var migrated = Run(WithTool(Level)).Output;
        var line = migrated.Split('\n').Single(l => l.Contains(OwnEnumeration, StringComparison.Ordinal));

        AssertStable(migrated.Replace(line, "// TAMP-MIGRATE(boilerplate.configuration-class): NUKE's Enumeration has no Tamp equivalent. Make this an enum, or a string with the allowed values checked in a target.", StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------ a method for the settings of any tool

    [Theory]
    [InlineData("static class E\n{\n    public static T Quiet<T>(this T s) where T : ToolOptions => s.DisableProcessOutputLogging().SetProcessWorkingDirectory(\"x\");\n}\n", "ToolOptions")]
    [InlineData("static class E\n{\n    public static T Env<T>(this T s, string v) where T : ToolSettings\n    {\n        return s.SetProcessEnvironmentVariable(\"A\", v);\n    }\n}\n", "ToolSettings")]
    [InlineData("static class E\n{\n    static T Raw<T>(T s, string v) where T : ToolOptions => s.Modify(o => o.Set(() => s.ProcessToolPath, v));\n}\n", "ToolOptions")]
    public void A_Method_For_Any_Tools_Settings_Is_Marked(string classes, string named)
    {
        var output = AllMarkedAsUnmapped(WithTool(classes));

        HasMarker(output, "boilerplate.unmapped-name", $"{named}: NUKE's, with no Tamp counterpart. Tamp's settings have no common base class");
    }

    [Theory]
    [InlineData("static T Bad<T>(this T s) where T : ToolOptions => s.Nope();", "'Nope'")]
    [InlineData("static int Bad<T>(this T s) where T : ToolOptions => NoSuch.Thing;", "NoSuch")]
    [InlineData("static void Bad<T>(this T s, string x) where T : ToolOptions => x.DisableProcessOutputLogging();", "'string'")]
    [InlineData("static T Bad<T, TOther>(this T s, TOther x) where T : ToolOptions where TOther : Uri => x.SetProcessToolPath(\"a\");", "'TOther'")]
    public void Any_Other_Error_In_One_Is_Not_Its_Markers(string method, string named) =>
        Assert.Contains(named, Assert.Single(UnflaggedIn(WithTool($"static class E\n{{\n    public {method}\n}}\n"))), StringComparison.Ordinal);

    // ------------------------------------------------------------------ a Tool that no attribute injected

    [Theory]
    [InlineData("Acme(\"push\");", "    static Tool Acme => ToolResolver.GetPathTool(\"acme\");\n", "Acme")]
    [InlineData("Acme(\"push\");", "    readonly Tool Acme = ToolResolver.GetNuGetTool(\"Acme.Tool\", \"acme.dll\");\n", "Acme")]
    [InlineData("Acme($\"push {1}\", workingDirectory: \"x\");", "    Tool Acme { get { return ToolResolver.GetPathTool(\"acme\"); } }\n", "Acme")]
    [InlineData("Tool acme = ToolResolver.GetPathTool(\"acme\");\n        acme(\"push\");", "", "acme")]
    [InlineData("Go(ToolResolver.GetPathTool(\"acme\"));", "    static void Go(Tool t) => t(\"push\");\n", "t")]
    [InlineData("Nested.Acme(\"push\");", "    static class Nested { public static Tool Acme => ToolResolver.GetPathTool(\"acme\"); }\n", "Acme")]
    [InlineData("Acme(\"a\"); Other(\"b\");", "    static Tool Acme => ToolResolver.GetPathTool(\"a\");\n    static Tool Other => ToolResolver.GetPathTool(\"b\");\n", "Other")]
    public void A_Call_Of_A_Tool_From_ToolResolver_Is_Marked(string statement, string members, string named)
    {
        var output = AllMarked(WithTool("", statement, members), ToolCall, named);

        Assert.Contains("write X.Plan(\"push\", file), one argument per element", output, StringComparison.Ordinal);
        Assert.Contains("ToolResolver.Get", output, StringComparison.Ordinal);
        Assert.Contains("NUKE's, with no Tamp counterpart. Declare the program as a field: [FromPath(\"acme\")] readonly Tool Acme", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Acme(\"push\"); NoSuch.Call();", "NoSuch")]
    [InlineData("Acme(NoSuch.Thing);", "NoSuch")]
    [InlineData("Go(Acme(\"push\"), Name(\"x\"));", "Name")]
    [InlineData("Acme(\"push\"); Acme.Nope();", "'Nope'")]
    public void Any_Other_Error_Beside_Such_A_Call_Is_Not_Its_Markers(string statement, string named) =>
        Assert.Contains(named, Assert.Single(UnflaggedIn(WithTool("", statement, "    static Tool Acme => ToolResolver.GetPathTool(\"acme\");\n    static string Name => \"n\";\n    static void Go(object a, object b) { }\n"))), StringComparison.Ordinal);

    [Fact]
    public void A_Tool_Of_The_Builds_Own_Is_Left_Alone()
    {
        var (output, _) = Run(WithTool("delegate void Tool(string s);\n", "Acme(\"push\");", "    static Tool Acme => Console.WriteLine;\n"));

        Assert.DoesNotContain("TAMP-MIGRATE", output, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ Serilog's levels in NUKE's attributes

    [Theory]
    [InlineData("Serilog.Events.LogEventLevel.", "")]
    [InlineData("global::Serilog.Events.LogEventLevel.", "")]
    [InlineData("LogEventLevel.", "using Serilog.Events;\n")]
    [InlineData("", "using static Serilog.Events.LogEventLevel;\n")]
    public void The_Level_In_A_Logging_Attribute_Is_The_Attributes(string prefix, string usings)
    {
        var head = $"[LogErrorAsStandard]\n[LogLevelPattern({prefix}Warning, \"^warn\")]\n[DefaultLogLevel({prefix}Information)]\nclass AcmeTasks : ToolTasks";
        var output = Run(WithTool(Tasks("", head), usings: usings)).Output;

        AssertStable(output);
        HasMarker(output, "boilerplate.unmapped-name", "[LogErrorAsStandard], [LogLevelPattern], [DefaultLogLevel]: NUKE's, with no Tamp counterpart. Tamp gives a tool's output no log levels");
        Assert.DoesNotContain(UnflaggedIn(WithTool(Tasks("", head), usings: usings)), m => !m.Contains("The type or namespace name 'Serilog'", StringComparison.Ordinal) || prefix.StartsWith("global", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("[LogLevelPattern(Serilog.Events.LogEventLevel.Warning, NoSuch.Thing)]", "NoSuch")]
    [InlineData("[Obsolete(NoSuch.Thing)]\n[DefaultLogLevel(Serilog.Events.LogEventLevel.Information)]", "NoSuch")]
    [InlineData("[DefaultLogLevel(Serilog.Events.LogEventLevel.Nope)]", "Serilog")]
    public void Any_Other_Error_In_An_Attribute_Is_Not_Its_Markers(string attributes, string named) =>
        Assert.Contains(named, Assert.Single(UnflaggedIn(WithTool(Tasks("", attributes + "\nclass AcmeTasks : ToolTasks")))), StringComparison.Ordinal);

    private static string AllMarkedAsUnmapped(string source)
    {
        var (output, _) = Run(source);
        AssertStable(output);
        var errors = Verified(output);
        Assert.NotEmpty(errors);
        Assert.All(errors, e => Assert.True(e.FlaggedBy is not null, $"{e}\n{output}"));
        return output;
    }
}
