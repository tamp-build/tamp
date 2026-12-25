using System.ComponentModel;
using System.Reflection;
using Tamp.Migrate.Report;
using Xunit;

namespace Tamp.Migrate.Tests;

/// <summary>#366: a [Parameter] of a type that NUKE made from text and Tamp's binder doesn't. It compiles, and stops when a value is given.</summary>
public sealed partial class MigratorTests
{
    private const string ParameterType = "injection.parameter-type";
    private const string WithConverter = "[System.ComponentModel.TypeConverter(typeof(LevelConverter))]\npublic class Level { }\nclass LevelConverter : System.ComponentModel.TypeConverter { }\n";

    private static string? TypeMarker(string member, string more = "", string usings = "using System;\nusing System.Collections.Generic;\nusing Nuke.Common.IO;\nusing Nuke.Common.Tooling;\n")
    {
        var (output, report) = Run(usings + NukeHeader + "    " + member + "\n}\n" + more);

        Assert.Equal(output, Run(output).Output);
        // It compiles: a marker that was followed, or not agreed with, and removed stays away.
        Assert.DoesNotContain(Run(WithoutMarkers(output)).Report.Sites, s => s.RuleId == ParameterType);
        Assert.Contains(member[member.IndexOf(']', StringComparison.Ordinal)..].Replace("Nuke.Common.IO.", "Tamp.", StringComparison.Ordinal), output, StringComparison.Ordinal);
        var site = report.Sites.SingleOrDefault(s => s.RuleId == ParameterType);
        if (site is not null) Assert.Equal(Outcome.Assisted, site.Outcome);
        return site?.Marker;
    }

    [Theory]
    [InlineData("AbsolutePath Out;", "AbsolutePath", "make Out a property with its default where OutText is null, and else AbsolutePath.Create(OutText).")]
    [InlineData("Nuke.Common.IO.AbsolutePath Out;", "Nuke.Common.IO.AbsolutePath", "AbsolutePath.Create(OutText).")]
    [InlineData("string[] Out;", "string[]", "split it: OutText?.Split(' '). Give a list as one value in quotes, \"a b\": NUKE also took several (--out a b), and Tamp takes the second for a target. From the environment, NUKE took the whole value as one item.")]
    [InlineData("int[] Out;", "int[]", "split it")]
    [InlineData("AbsolutePath[] Out;", "AbsolutePath[]", "split it")]
    [InlineData("DayOfWeek[] Out;", "DayOfWeek[]", "split it")]
    [InlineData("Uri Out = new Uri(\"https://x.y\");", "Uri", "(Uri) System.ComponentModel.TypeDescriptor.GetConverter(typeof(Uri)).ConvertFromInvariantString(OutText), which is what NUKE did.")]
    [InlineData("TimeSpan? Out;", "TimeSpan", "(TimeSpan) System.ComponentModel.TypeDescriptor.GetConverter(typeof(TimeSpan))")]
    [InlineData("System.Version Out;", "System.Version", "typeof(System.Version)")]
    [InlineData("object Out;", "object", "convert that where it is used.")]
    [InlineData("Level Out;", "Level", "If its values are a fixed set of names, make it an enum instead")]
    [InlineData("Level[] Out;", "Level[]", "split it")]
    public void A_Parameter_That_Tamp_Cannot_Make_From_Text_Is_Marked(string declaration, string type, string how)
    {
        var marker = TypeMarker("[Parameter] readonly " + declaration, WithConverter);

        Assert.StartsWith($"Out: NUKE made a value of type {type} from text, and Tamp doesn't. The build works until a value is given", marker, StringComparison.Ordinal);
        Assert.Contains("Take the text, [Parameter(Name = \"out\", EnvironmentVariable = \"OUT\")] readonly string OutText, and ", marker, StringComparison.Ordinal);
        Assert.Contains(how, marker, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[Parameter] public Uri Out { get; private set; }", "")]
    [InlineData("[Parameter] readonly Level Out;", "[System.ComponentModel.TypeConverter(typeof(LevelConverter))] public abstract class Base { }\npublic class Level : Base { }\nclass LevelConverter : System.ComponentModel.TypeConverter { }\n")]
    [InlineData("[Parameter] readonly Level Out;", "public partial class Level { }\n[System.ComponentModel.TypeConverter(typeof(LevelConverter))] partial class Level { }\nclass LevelConverter : System.ComponentModel.TypeConverter { }\n")]
    [InlineData("[Parameter] readonly Configuration[] Out;", "public class Configuration : Enumeration\n{\n    public static Configuration Debug = new Configuration { Value = nameof(Debug) };\n    public static Configuration Release = new Configuration { Value = nameof(Release) };\n}\n")]
    public void So_Is(string member, string more) => Assert.NotNull(TypeMarker(member, more));

    [Theory]
    [InlineData("\"+\"", "OutText?.Split('+').")]
    [InlineData("Plus", "split it where OutText is used, at the Separator that the attribute gives.")]
    public void A_List_With_A_Separator_Is_Split_At_It(string separator, string how) =>
        Assert.EndsWith(how, TypeMarker($"[Parameter(Separator = {separator})] readonly string[] Out;"), StringComparison.Ordinal);

    [Fact]
    public void It_Is_Said_Beside_What_Else_There_Is_To_Say()
    {
        var (_, report) = Run("using System;\n" + NukeHeader + "    [Parameter] readonly Uri NuGetSource;\n}\ninterface IHaz : INukeBuild { [Parameter] Uri Feed => TryGetValue(() => Feed); }\n");

        Assert.Equal(["Feed", "NuGetSource"], report.Sites.Where(s => s.RuleId == ParameterType).Select(s => s.Marker!.Split(':')[0]).Order());
        Assert.Contains(report.Sites, s => s.RuleId == "injection.parameter-name");
        Assert.Contains(report.Sites, s => s.RuleId == "injection.parameter-unbound");
    }

    [Theory]
    [InlineData("[Parameter] readonly string Out;", "")]
    [InlineData("[Parameter] readonly bool? Out;", "")]
    [InlineData("[Parameter] readonly decimal Out;", "")]
    [InlineData("[Parameter] readonly DateTime Out;", "")]
    [InlineData("[Parameter] readonly DayOfWeek? Out;", "")]
    [InlineData("[Parameter] readonly Color Out;", "enum Color { Red }\n")]
    // The build's own, under the name of one of .NET's or NUKE's.
    [InlineData("[Parameter] readonly Guid Out;", "enum Guid { One }\n")]
    [InlineData("[Parameter] readonly AbsolutePath Out;", "enum AbsolutePath { One }\n")]
    [InlineData("[Parameter] readonly Int32 Out;", "class Int32 { }\n")]
    // NUKE couldn't either.
    [InlineData("[Parameter] readonly Level Out;", "class Level { }\n")]
    [InlineData("[Parameter] readonly System.IO.FileInfo Out;", "")]
    [InlineData("[Parameter] readonly System.IO.FileInfo[] Out;", "")]
    [InlineData("[Parameter] readonly List<string> Out;", "")]
    [InlineData("[Parameter] readonly string[][] Out;", "")]
    // Another marker is for these, and another project's type isn't read.
    [InlineData("[Parameter] readonly Level Out;", "[System.ComponentModel.TypeConverter(typeof(TypeConverter<Level>))]\nclass Level : Enumeration { }\n")]
    [InlineData("[Parameter] readonly BuildLib.Level Out;", "")]
    [InlineData("[CI] readonly Uri Out;", "")]
    public void Any_Other_Is_Not(string member, string more) => Assert.Null(TypeMarker(member, more));

    // ------------------------------------------------------------------ the list, against Tamp's binder and NUKE's rule

    private sealed class With<T> : TampBuild
    {
        [Parameter] public T? Out { get; private set; }
    }

    // Tamp's binder has no way to make the type from text, whatever the text is.
    private static bool TampRefuses(Type type)
    {
        var build = (TampBuild)Activator.CreateInstance(typeof(With<>).MakeGenericType(type))!;
        var stopped = Record.Exception(() => ParameterBinder.Bind(build, ["--out", "x"], _ => null));
        return stopped?.Message.Contains("No conversion from string to", StringComparison.Ordinal) == true;
    }

    // ReflectionUtility.Convert of NUKE 9.0.4: a string where one fits, else what the type's converter makes of it.
    private static bool NukeConverts(Type type) => type.IsAssignableFrom(typeof(string)) || TypeDescriptor.GetConverter(type).CanConvertFrom(typeof(string));

    [Fact]
    public void The_Listed_Types_Are_Those_Of_DotNets_That_Nuke_Converts_And_Tamp_Does_Not()
    {
        var runtime = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var types = Directory.GetFiles(runtime, "*.dll").Select(Path.GetFileNameWithoutExtension).SelectMany(name =>
        {
            try { return Assembly.Load(new AssemblyName(name!)).GetExportedTypes(); }
            catch (Exception ex) when (ex is BadImageFormatException or IOException) { return []; } // not a managed one
        }).Where(t => t is { IsInterface: false, IsByRefLike: false, ContainsGenericParameters: false } && !(t.IsAbstract && t.IsSealed) && t != typeof(void)).ToList();

        Assert.Contains(typeof(Guid), types);
        Assert.Equal(types.Where(t => NukeConverts(t) && TampRefuses(t)).Select(t => t.FullName!).Distinct().Order(StringComparer.Ordinal),
            Mapping.Rule(ParameterType).Types.Where(t => t.StartsWith("System.", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
    }

    [TypeConverter(typeof(OwnConverter))]
    private sealed class Own;

    private sealed class OwnConverter : TypeConverter
    {
        public override bool CanConvertFrom(ITypeDescriptorContext? context, Type sourceType) => sourceType == typeof(string);
    }

    /// <summary>What the rule says beside its list. When the binder learns one of these, the marker for it has to go.</summary>
    [Fact]
    public void So_Are_The_Kinds_That_Are_Not_In_The_List()
    {
        Assert.All([typeof(string[]), typeof(int[]), typeof(DayOfWeek[]), typeof(Own), typeof(AbsolutePath)], t => Assert.True(TampRefuses(t), t.Name));
        Assert.All([typeof(string), typeof(int), typeof(int?), typeof(DayOfWeek), typeof(DateTime)], t => Assert.False(TampRefuses(t), t.Name));
        Assert.True(NukeConverts(typeof(Own)));
        Assert.Contains("Nuke.Common.IO.AbsolutePath", Mapping.Rule(ParameterType).Types);
    }
}
