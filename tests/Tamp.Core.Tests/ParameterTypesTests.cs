using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Xunit;

namespace Tamp.Core.Tests;

/// <summary>#366: which types a <c>[Parameter]</c> can have, and how a list is written.</summary>
public sealed class ParameterTypesTests
{
    private sealed class With<T> : TampBuild
    {
        [Parameter] public T? Out { get; set; }
    }

    public enum Color { Red, Blue }

    [TypeConverter(typeof(LevelConverter))]
    public sealed record Level(string Text);

    [TypeConverter(typeof(SizeConverter))]
    public readonly record struct Size(int Value);

    // Has names that are not those of its members.
    [TypeConverter(typeof(SpeedConverter))]
    public enum Speed { Slow, Fast }

    public sealed record Parsed(string Text)
    {
        public static Parsed Parse(string text) => text == "bad" ? throw new FormatException("no such thing") : new(text);
    }

    public sealed record ParsedInCulture(double Value)
    {
        public static ParsedInCulture Parse(string text) => throw new InvalidOperationException($"without the culture: {text}");
        public static ParsedInCulture Parse(string text, IFormatProvider? culture) => new(double.Parse(text, culture));
    }

    public sealed class ParsesSomethingElse
    {
        public static int Parse(string text) => text.Length;
    }

    public sealed class Plain;

    private abstract class FromText : TypeConverter
    {
        public override bool CanConvertFrom(ITypeDescriptorContext? context, Type sourceType) => sourceType == typeof(string);
        public override object? ConvertFrom(ITypeDescriptorContext? context, CultureInfo? culture, object value) => Make((string)value, culture);
        protected abstract object? Make(string text, CultureInfo? culture);
    }

    private sealed class LevelConverter : FromText
    {
        protected override object? Make(string text, CultureInfo? culture) => text switch { "none" => null, "wrong" => 1, _ => new Level(text) };
    }

    private sealed class SizeConverter : FromText
    {
        protected override object? Make(string text, CultureInfo? culture) => new Size(int.Parse(text, culture));
    }

    private sealed class SpeedConverter : FromText
    {
        protected override object? Make(string text, CultureInfo? culture) => text == "quick" ? Speed.Fast : throw new FormatException("no such speed");
    }

    private static string? NoEnv(string _) => null;

    private static T? FromSwitch<T>(params string[] args)
    {
        var build = new With<T>();
        ParameterBinder.Bind(build, args, NoEnv);
        return build.Out;
    }

    private static T? FromVariable<T>(string value)
    {
        var build = new With<T>();
        ParameterBinder.Bind(build, [], name => name == "OUT" ? value : null);
        return build.Out;
    }

    private static T[] ListFromSwitch<T>(params string[] args) => Assert.IsType<T[]>(FromSwitch<T[]>(args));
    private static T[] ListFromVariable<T>(string value) => Assert.IsType<T[]>(FromVariable<T[]>(value));

    private static string Fails<T>(params string[] args) =>
        Assert.Throws<InvalidOperationException>(() => FromSwitch<T>(args)).Message;

    // ------------------------------------------------------------------ one value

    private static void Arrives<T>(string text, T expected)
    {
        Assert.Equal(expected, FromSwitch<T>("--out", text));
        Assert.Equal(expected, FromSwitch<T>("--out=" + text));
        Assert.Equal(expected, FromVariable<T>(text));
    }

    // As a value type, also in its nullable form.
    private static void ArrivesToo<T>(string text, T expected) where T : struct
    {
        Arrives(text, expected);
        Arrives<T?>(text, expected);
        Assert.Null(FromSwitch<T?>());
        Assert.Null(FromVariable<T?>("")); // an empty variable is no value
    }

    [Fact]
    public void Types_Of_DotNet_Arrive()
    {
        Arrives<object>("x", "x");
        Arrives("https://a.b/c", new Uri("https://a.b/c"));
        Arrives("1.2.3", new Version(1, 2, 3));
        Arrives("de-DE", CultureInfo.GetCultureInfo("de-DE"));
        Arrives("1.2.3.4", IPAddress.Parse("1.2.3.4")); // by its Parse
        ArrivesToo("6f9619ff-8b86-d011-b42d-00c04fc964ff", new Guid("6f9619ff-8b86-d011-b42d-00c04fc964ff"));
        ArrivesToo("00:05:00", TimeSpan.FromMinutes(5));
        ArrivesToo("2024-02-03T10:20:30+02:00", new DateTimeOffset(2024, 2, 3, 10, 20, 30, TimeSpan.FromHours(2)));
        ArrivesToo("2024-02-03", new DateOnly(2024, 2, 3));
        ArrivesToo("10:20", new TimeOnly(10, 20));
        ArrivesToo("1.5", (Half)1.5);
        ArrivesToo("7", (Int128)7);
        ArrivesToo("7", (UInt128)7);
    }

    [Fact]
    public void Types_Of_The_Build_Arrive()
    {
        Arrives("high", new Level("high"));
        ArrivesToo("7", new Size(7));
        ArrivesToo("quick", Speed.Fast);
        ArrivesToo("slow", Speed.Slow);
        Arrives("x", new Parsed("x"));
    }

    [Fact]
    public void Text_Is_Read_In_The_Invariant_Culture()
    {
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
        try
        {
            Arrives("1.5", (Half)1.5);
            Arrives("02/03/2024", new DateOnly(2024, 2, 3));
            Arrives("1.5", new ParsedInCulture(1.5));
            Assert.Equal([1.5, 2.5], ListFromSwitch<double>("--out", "1.5", "2.5"));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Fact]
    public void A_Path_Arrives()
    {
        var full = Path.Combine(Path.GetTempPath(), "x");
        Arrives(full, AbsolutePath.Create(full));
        // From the working directory, as a shell completes it.
        Arrives(Path.Combine("a", "..", "b"), AbsolutePath.Create(Path.Combine(Environment.CurrentDirectory, "b")));
        Assert.Null(FromSwitch<AbsolutePath>());
        Assert.Null(FromVariable<AbsolutePath>(""));
    }

    [Fact]
    public void A_Default_Stays_Without_A_Value_And_Goes_With_One()
    {
        var build = new With<TimeSpan[]> { Out = [TimeSpan.Zero] };
        ParameterBinder.Bind(build, [], NoEnv);
        Assert.Equal([TimeSpan.Zero], build.Out);
        ParameterBinder.Bind(build, ["--out", "00:01"], name => name == "OUT" ? "00:02" : null);
        Assert.Equal([TimeSpan.FromMinutes(1)], build.Out);
    }

    // ------------------------------------------------------------------ a list

    [Fact]
    public void A_List_Takes_Every_Word_Up_To_The_Next_Switch()
    {
        Assert.Equal(["a", "b"], ListFromSwitch<string>("Compile", "--out", "a", "b", "--other", "c"));
        Assert.Equal(["a", "-b", "c d"], ListFromSwitch<string>("--out", "a", "-b", "c d"));
        Assert.Equal([1, -2], ListFromSwitch<int>("--out", "1", "-2"));
        Assert.Equal([1, 2], ListFromSwitch<int?>("--out", "1", "2"));
        Assert.Equal([Color.Red, Color.Blue], ListFromSwitch<Color>("--out", "red", "Blue"));
        Assert.Equal([AbsolutePath.Create("a"), AbsolutePath.Create("b")], ListFromSwitch<AbsolutePath>("--out", "a", "b"));
        Assert.Equal([new Level("a"), new Level("b")], ListFromSwitch<Level>("--out", "a", "b"));
        Assert.Equal([new Parsed("a")], ListFromSwitch<Parsed>("--out", "a"));
    }

    [Fact]
    public void With_An_Equals_Sign_Or_From_The_Environment_It_Is_One_Item()
    {
        Assert.Equal(["a"], ListFromSwitch<string>("--out=a", "b"));
        Assert.Equal(["a b,c;d"], ListFromSwitch<string>("--out=a b,c;d"));
        Assert.Equal(["a b,c;d"], ListFromVariable<string>("a b,c;d"));
        Assert.Equal([7], ListFromVariable<int>("7"));
        Assert.Equal([Color.Red], ListFromVariable<Color>("Red"));
        Assert.Equal([AbsolutePath.Create("a")], ListFromVariable<AbsolutePath>("a"));
        Assert.Null(FromVariable<string[]>(""));
    }

    [Fact]
    public void A_List_With_Nothing_After_The_Switch_Is_Empty()
    {
        Assert.Equal([], ListFromSwitch<string>("--out"));
        Assert.Equal([], ListFromSwitch<int>("--out", "--other"));
        Assert.Equal([""], ListFromSwitch<string>("--out", ""));
        Assert.Equal([""], ListFromSwitch<string>("--out="));
    }

    // As for any other parameter.
    [Fact]
    public void The_Last_Of_Two_Switches_Counts()
    {
        Assert.Equal(["b", "c"], ListFromSwitch<string>("--out", "a", "--out", "b", "c"));
        Assert.Equal(["b"], ListFromSwitch<string>("--out", "a", "--out=b"));
        Assert.Equal(["a"], ListFromSwitch<string>("--out", "a", "--output", "b"));
    }

    // ------------------------------------------------------------------ what doesn't fit

    [Fact]
    public void A_Bad_Value_Is_Named_With_The_Parameter_And_The_Type()
    {
        Assert.StartsWith("Failed to bind parameter 'Out' (type TimeSpan?) from value 'soon': ", Fails<TimeSpan?>("--out", "soon"), StringComparison.Ordinal);
        Assert.StartsWith("Failed to bind parameter 'Out' (type Guid) from value 'x': ", Fails<Guid>("--out", "x"), StringComparison.Ordinal);
        Assert.StartsWith("Failed to bind parameter 'Out' (type Int32[]) from value 'x': ", Fails<int[]>("--out", "1", "x", "2"), StringComparison.Ordinal);
        Assert.StartsWith("Failed to bind parameter 'Out' (type Speed) from value 'x': no such speed", Fails<Speed>("--out", "x"), StringComparison.Ordinal);
        Assert.Equal("Failed to bind parameter 'Out' (type Parsed) from value 'bad': no such thing", Fails<Parsed>("--out", "bad"));
        Assert.Equal("Failed to bind parameter 'Out' (type Level) from value 'none': 'none' gives no Level.", Fails<Level>("--out", "none"));
        Assert.Equal("Failed to bind parameter 'Out' (type Level) from value 'wrong': 'wrong' gives no Level.", Fails<Level>("--out", "wrong"));
        var fromVariable = Assert.Throws<InvalidOperationException>(() => FromVariable<Guid>("x")).Message;
        Assert.StartsWith("Failed to bind parameter 'Out' (type Guid) from value 'x': ", fromVariable, StringComparison.Ordinal);
    }

    [Fact]
    public void An_Empty_Value_Is_None_Of_Them()
    {
        // .NET's own converters make the year 1 of it.
        Assert.Contains("(type DateOnly) from value ''", Fails<DateOnly>("--out="), StringComparison.Ordinal);
        Assert.Contains("(type DateTimeOffset?) from value ' '", Fails<DateTimeOffset?>("--out", " "), StringComparison.Ordinal);
        Assert.Contains("(type TimeOnly) from value ''", Fails<TimeOnly>("--out", ""), StringComparison.Ordinal);
        Assert.Contains("(type TimeSpan) from value ''", Fails<TimeSpan>("--out="), StringComparison.Ordinal);
        Assert.Contains("(type Uri) from value ''", Fails<Uri>("--out="), StringComparison.Ordinal);
        Assert.Contains("(type AbsolutePath) from value ''", Fails<AbsolutePath>("--out="), StringComparison.Ordinal);
        Assert.Contains("(type Int32[]) from value ''", Fails<int[]>("--out="), StringComparison.Ordinal);
        Assert.Equal(new Level(""), FromSwitch<Level>("--out=")); // the build's own converter decides
    }

    // `--out --quiet` made a path of "true".
    [Fact]
    public void A_Switch_With_Nothing_After_It_Is_No_Path()
    {
        const string message = "Failed to bind parameter 'Out' (type AbsolutePath): --out has no value after it.";
        Assert.Equal(message, Fails<AbsolutePath>("--out"));
        Assert.Equal(message, Fails<AbsolutePath>("--out", "--quiet"));
        Assert.Equal(message.Replace("AbsolutePath", "TimeSpan?", StringComparison.Ordinal), Fails<TimeSpan?>("--out"));
        // As before.
        Assert.Equal("true", FromSwitch<string>("--out"));
        Assert.Equal("true", FromSwitch<object>("--out"));
        Assert.True(FromSwitch<bool?>("--out"));
    }

    [Fact]
    public void A_Type_That_Is_Not_Made_From_Text_Says_What_To_Write()
    {
        const string asText = "Declare it as a string and convert that where it is used";
        Assert.EndsWith($"No conversion from string to FileInfo is registered. {asText}.", Fails<FileInfo>("--out", "x"), StringComparison.Ordinal);
        Assert.EndsWith($"No conversion from string to FileInfo is registered. {asText}.", Fails<FileInfo[]>("--out", "x"), StringComparison.Ordinal);
        Assert.EndsWith($"No conversion from string to Regex is registered. {asText}.", Fails<Regex>("--out", "x"), StringComparison.Ordinal);
        Assert.EndsWith($"No conversion from string to String[][] is registered. {asText}.", Fails<string[][]>("--out", "x"), StringComparison.Ordinal);
        Assert.EndsWith($"No conversion from string to Dictionary<String, String> is registered. {asText}.", Fails<Dictionary<string, string>>("--out", "x"), StringComparison.Ordinal);
        Assert.EndsWith($"No conversion from string to Plain is registered. {asText}, or give the type a [TypeConverter] or a public static Parse(string).", Fails<Plain>("--out", "x"), StringComparison.Ordinal);
        Assert.Contains("No conversion from string to ParsesSomethingElse is registered.", Fails<ParsesSomethingElse>("--out", "x"), StringComparison.Ordinal);
        Assert.EndsWith("(type List<Int32>) from value 'x': No conversion from string to List<Int32> is registered. For a list, declare it as an array: Int32[].", Fails<List<int>>("--out", "x"), StringComparison.Ordinal);
        Assert.EndsWith("declare it as an array: String[].", Fails<IEnumerable<string>>("--out", "x"), StringComparison.Ordinal);
        Assert.EndsWith("Mark it [Secret] in place of [Parameter].", Fails<Secret>("--out", "x"), StringComparison.Ordinal);
        Assert.EndsWith("Mark it [Secret] in place of [Parameter].", Fails<Secret[]>("--out", "x"), StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ the targets on the same command line

    private sealed class Listed : TampBuild
    {
        [Parameter] public string[] Feeds { get; set; } = [];
        [Parameter(Name = "to")] public AbsolutePath[]? Folders { get; set; }
        [Parameter] public string Configuration { get; set; } = "Debug";
    }

    private static IReadOnlyList<string> Targets(params string[] args)
    {
        var targets = new[] { "Compile", "Test", "Default" }.ToDictionary(n => n, n => new TargetSpec { Name = n });
        return TampBuild.ParseInvocation(args, targets, ParameterBinder.CliKeys(typeof(Listed)), ParameterBinder.ListKeys(typeof(Listed))).Item2;
    }

    [Fact]
    public void Only_Arrays_Are_Lists() =>
        Assert.Equal(["feeds", "to"], ParameterBinder.ListKeys(typeof(Listed)).Order(StringComparer.Ordinal));

    [Fact]
    public void The_Items_Of_A_List_Are_No_Targets()
    {
        Assert.Equal(["Compile"], Targets("Compile", "--feeds", "a", "b", "--to", "c", "d"));
        Assert.Equal(["Default"], Targets("--feeds", "a", "b"));
        Assert.Equal(["Compile"], Targets("--feeds", "a", "--configuration", "Release", "Compile"));
        Assert.Equal(["Compile"], Targets("--feeds=a", "Compile"));
        Assert.Equal(["Compile"], Targets("Compile", "--feeds", "a", "Test")); // the target is known, so Test is an item
    }

    [Fact]
    public void A_Target_Among_The_Items_Does_Not_Run_The_Default_One()
    {
        var message = Assert.Throws<InvalidOperationException>(() => Targets("--feeds", "a", "Compile")).Message;

        Assert.StartsWith("'Compile' is a target, and here it is an item of --feeds, ", message, StringComparison.Ordinal);
        Assert.Contains("To run it, write it before --feeds.", message, StringComparison.Ordinal);
        Assert.Empty(Targets("--list", "--feeds", "a", "Compile")); // runs nothing
        Assert.Equal(["Default"], Targets("--from", "Test", "--feeds", "a", "Compile")); // --from says what runs
    }
}
