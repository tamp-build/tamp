using Tamp.Migrate.Report;
using Tamp.Migrate.Verify;
using Xunit;

namespace Tamp.Migrate.Tests;

/// <summary>
/// #363: Serilog's names in a build without a reference to it of its own, and a <c>Configuration</c> of the build's own beside Tamp's.
/// A marker is about the names it gives, and about no other error. <see cref="ProjectUsingsTests"/> has the builds with a reference.
/// </summary>
public sealed partial class ComponentsTests
{
    private const string SerilogNames = "logging.serilog-names";
    private const string OwnConfiguration = "boilerplate.own-configuration";
    private const string SerilogUsings = "using System.Collections.Generic;\nusing Serilog;\nusing Serilog.Events;\n";

    // `using Serilog;` is an error too, which the marker in the project file is for. There is no project here.
    private static List<VerifiedError> InCode(string output) =>
        Verified(output).Where(e => !output.Split('\n')[e.Line - 1].StartsWith("using ", StringComparison.Ordinal)).ToList();

    private static string SerilogMarked(string source, params string[] named)
    {
        var (output, report) = Run(source);

        AssertStable(output);
        foreach (var name in named) HasMarker(output, SerilogNames, name + ": ");
        Assert.Contains(report.Markers, m => m.RuleId == SerilogNames && m.Outcome == Outcome.Manual);
        var errors = InCode(output);
        Assert.Contains(errors, e => e.FlaggedBy?.RuleId == SerilogNames);
        Assert.All(errors, e => Assert.True(e.FlaggedBy is not null, $"{e}\n{output}"));
        return output;
    }

    [Theory]
    [InlineData("Log.Write(LogEventLevel.Error, \"x\");", "Log.Write, LogEventLevel.Error")]
    [InlineData("Log.Logger = new LoggerConfiguration().WriteTo.Console().CreateLogger();", "Log.Logger, LoggerConfiguration")]
    [InlineData("Log.CloseAndFlush();", "Log.CloseAndFlush")]
    [InlineData("if (Log.IsEnabled(LogEventLevel.Debug)) return;", "Log.IsEnabled, LogEventLevel.Debug")]
    [InlineData("Log.ForContext(\"a\", 1).Information(\"x\");", "Log.ForContext")]
    [InlineData("Log.Logger.Information(\"x\");", "Log.Logger")]
    [InlineData("Action<string> say = Log.Information;", "Log.Information")]
    [InlineData("var level = LogEventLevel.Warning;", "LogEventLevel.Warning")]
    [InlineData("Console.WriteLine(typeof(LogEventLevel) + nameof(ILogger));", "LogEventLevel, ILogger")]
    [InlineData("if ((object) 1 is ILogger) return;", "ILogger")]
    [InlineData("var all = new Dictionary<LogEventLevel, ILogger[]>();", "LogEventLevel, ILogger")]
    [InlineData("Serilog.Log.Write(Serilog.Events.LogEventLevel.Error, \"x\");", "Serilog")]
    [InlineData("global::Serilog.Log.CloseAndFlush();", "Serilog")]
    public void A_Name_Of_Serilogs_Is_Marked(string statement, string named)
    {
        var output = SerilogMarked(InTarget(SerilogUsings, statement), named);

        Assert.Contains(statement, output, StringComparison.Ordinal);
        Assert.Contains("add a PackageReference to it and set the logger, which NUKE did, in the build's constructor: Log.Logger = new LoggerConfiguration().WriteTo.Console().CreateLogger();", output, StringComparison.Ordinal);
        Assert.DoesNotContain("TAMP-MIGRATE(logging.serilog-logger)", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("    static void Say(ILogger log) => log.Information(\"x\");\n")]
    [InlineData("    ILogger[] Many;\n")]
    [InlineData("    ILogger One { get; set; }\n")]
    [InlineData("    static T Of<T>() where T : ILogger => default;\n")]
    public void So_Is_One_In_A_Member(string member) => SerilogMarked(InTarget(SerilogUsings, "", member), "ILogger");

    [Fact]
    public void So_Is_A_Sink_Of_The_Builds() =>
        SerilogMarked(InTarget("using Serilog.Core;\nusing Serilog.Events;\n", "Console.WriteLine(new Sink());") + "\nclass Sink : ILogEventSink\n{\n    public void Emit(LogEvent e) => Console.WriteLine(e.RenderMessage());\n}\n", "ILogEventSink", "LogEvent");

    [Theory]
    [InlineData("Write(LogEventLevel.Error, \"x\");", "Write, LogEventLevel.Error")]
    [InlineData("Information(\"x\");", "Information")]
    [InlineData("Logger.Information(\"x\");", "Logger.Information")] // Tamp has a type of that name
    public void So_Is_One_That_A_Using_Static_Brings(string statement, string named) =>
        SerilogMarked(InTarget("using static Serilog.Log;\nusing Serilog.Events;\n", statement), named);

    [Fact]
    public void A_Call_Of_A_Level_Has_Its_Own_Marker()
    {
        var (output, _) = Run(InTarget(SerilogUsings, "Log.Information(\"x\");"));

        HasMarker(output, "logging.serilog");
        Assert.Contains("To keep Serilog instead, reference its package and set Log.Logger", output, StringComparison.Ordinal);
        Assert.DoesNotContain($"TAMP-MIGRATE({SerilogNames})", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Log.Write(NoSuch.Thing);", "")]
    [InlineData("Log.Logger = NoSuch.Thing;", "")]
    [InlineData("var level = LogEventLevel.Warning; NoSuch.Go();", "")]
    [InlineData("", "    static void Say(ILogger log, NoSuch other) { }\n")]
    public void Its_Marker_Is_About_No_Other_Error(string statement, string member) =>
        Assert.Contains("'NoSuch'", Assert.Single(InCode(Run(InTarget(SerilogUsings, statement, member)).Output), e => e.FlaggedBy is null).Message, StringComparison.Ordinal);

    [Theory]
    [InlineData("using Serilog;\n", "Log.Write(\"x\");", "static class Log { public static void Write(string s) => Console.WriteLine(s); }")]
    [InlineData("using Serilog.Events;\n", "Console.WriteLine(LogEventLevel.Loud);", "enum LogEventLevel { Loud }")]
    [InlineData("using Serilog;\n", "ILogger log = null;", "interface ILogger { }")]
    [InlineData("using Microsoft.Extensions.Logging;\n", "ILogger log = null;", "")] // no reference to it here: its own error
    [InlineData("", "Serilog.Log.Write(\"x\");", "namespace Serilog { static class Log { public static void Write(string s) => Console.WriteLine(s); } }")]
    [InlineData("", "global::Serilog.Log.Write(\"x\");", "namespace Serilog { static class Log { public static void Write(string s) => Console.WriteLine(s); } }")]
    [InlineData("", "Acme.X.Go();", "namespace Acme.Serilog { static class Log { public static void Write(string s) { } } }\nnamespace Acme { static class X { public static void Go() => Serilog.Log.Write(\"x\"); } }")]
    public void A_Name_That_Is_Not_Serilogs_Is_Left_Alone(string usings, string statement, string own) =>
        Assert.DoesNotContain($"TAMP-MIGRATE({SerilogNames})", Run(InTarget(usings, statement) + "\n" + own + "\n").Output, StringComparison.Ordinal);

    // ------------------------------------------------------------------ an own Configuration beside Tamp's

    private const string AcmeConfiguration = "namespace Acme { public class Configuration { public static Configuration Debug = new(); public string V = \"v\"; } public class Thing { } }\n";

    [Theory]
    [InlineData("Console.WriteLine(Configuration.Debug.V);", "")]
    [InlineData("Console.WriteLine(typeof(Configuration));", "")]
    [InlineData("", "    static void Take(Configuration[] all) { }\n")]
    public void An_Own_Configuration_From_An_Import_Is_Marked_Where_Tamps_Is_Imported_Too(string statement, string member)
    {
        var output = AllMarked(InTarget("using Acme;\n", statement, member) + "\n" + AcmeConfiguration, OwnConfiguration, "Configuration");

        Assert.Contains("Write Acme.Configuration, or add `using Configuration = Acme.Configuration;` to the file.", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("using Acme;\n", "Console.WriteLine(Configuration.Debug.V + NoSuch.Thing);", "", "'NoSuch'")]
    [InlineData("using Acme;\nusing Beta;\n", "Console.WriteLine(Configuration.Debug.V + new Thing());", "namespace Beta { public class Thing { } }\n", "'Acme.Thing' and 'Beta.Thing'")]
    [InlineData("using Acme;\nusing Beta;\n", "Console.WriteLine(typeof(Configuration));", "namespace Beta { public class Configuration { } }\n", "")]
    public void Its_Marker_Is_About_That_Ambiguity_Only(string usings, string statement, string more, string named)
    {
        var unflagged = UnflaggedIn(InTarget(usings, statement) + "\n" + AcmeConfiguration + more);
        if (named.Length > 0) Assert.Contains(named, Assert.Single(unflagged), StringComparison.Ordinal);
        else Assert.NotEmpty(unflagged); // ambiguous before the migration too
    }

    [Theory]
    [InlineData("", "Console.WriteLine(Acme.Configuration.Debug.V);")]
    [InlineData("using Acme;\nusing Configuration = Acme.Configuration;\n", "Console.WriteLine(Configuration.Debug.V);")]
    public void One_That_Is_Not_Ambiguous_Is_Not_Marked(string usings, string statement) =>
        Assert.DoesNotContain($"TAMP-MIGRATE({OwnConfiguration})", Checked(InTarget(usings, statement) + "\n" + AcmeConfiguration).Output, StringComparison.Ordinal);

    [Fact]
    public void Nor_Is_One_That_Is_Used_In_Its_Own_Namespace_Or_Has_None()
    {
        const string Inside = "namespace Acme.Sub { static class X { public static string V => Configuration.Debug.V; } }\n";
        Assert.DoesNotContain($"TAMP-MIGRATE({OwnConfiguration})", Checked(InTarget("using Acme;\n", "Console.WriteLine(Acme.Sub.X.V);") + "\n" + AcmeConfiguration + Inside).Output, StringComparison.Ordinal);
        Assert.DoesNotContain($"TAMP-MIGRATE({OwnConfiguration})", Checked(InTarget("", "Console.WriteLine(Configuration.Debug);") + "\npublic class Configuration { public static Configuration Debug = new(); }\n").Output, StringComparison.Ordinal);
    }
}
