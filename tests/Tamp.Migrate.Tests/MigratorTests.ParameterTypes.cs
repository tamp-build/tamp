using System.ComponentModel;
using System.Reflection;
using Xunit;

namespace Tamp.Migrate.Tests;

/// <summary>#366: a [Parameter] of a type that NUKE made from text. Tamp makes it too, so it is left as it is, without a marker.</summary>
public sealed partial class MigratorTests
{
    private const string WithConverter = "[System.ComponentModel.TypeConverter(typeof(LevelConverter))]\npublic class Level { }\nclass LevelConverter : System.ComponentModel.TypeConverter { }\n";

    [Theory]
    [InlineData("AbsolutePath Out;")]
    [InlineData("string[] Out;")]
    [InlineData("int[] Out;")]
    [InlineData("AbsolutePath[] Out;")]
    [InlineData("Uri Out = new Uri(\"https://x.y\");")]
    [InlineData("TimeSpan? Out;")]
    [InlineData("object Out;")]
    [InlineData("Level Out;")]
    [InlineData("Level[] Out;")]
    // NUKE couldn't either, and left it at its default. The docs say so.
    [InlineData("List<string> Out;")]
    public void A_Parameter_Is_Not_Marked_For_Its_Type(string declaration)
    {
        var (output, report) = Run("using System;\nusing System.Collections.Generic;\nusing Nuke.Common.IO;\n" + NukeHeader + $"    [Parameter] readonly {declaration}\n}}\n" + WithConverter);

        Assert.Contains($"    [Parameter] readonly {declaration}\n", output, StringComparison.Ordinal);
        Assert.Empty(report.Markers);
    }

    // ------------------------------------------------------------------ NUKE's rule, against Tamp's binder and the list for secrets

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

    private static List<Type> TypesOfDotNet()
    {
        var runtime = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        return Directory.GetFiles(runtime, "*.dll").Select(Path.GetFileNameWithoutExtension).SelectMany(name =>
        {
            try { return Assembly.Load(new AssemblyName(name!)).GetExportedTypes(); }
            catch (Exception ex) when (ex is BadImageFormatException or IOException) { return []; } // not a managed one
        }).Where(t => t is { IsInterface: false, IsByRefLike: false, ContainsGenericParameters: false } && !(t.IsAbstract && t.IsSealed) && t != typeof(void)).ToList();
    }

    [Fact]
    public void Tamp_Makes_Every_Type_Of_DotNets_That_Nuke_Made()
    {
        var types = TypesOfDotNet().Where(NukeConverts).ToList();

        Assert.Contains(typeof(Guid), types);
        Assert.DoesNotContain(types, TampRefuses);
        Assert.DoesNotContain(types, t => TampRefuses(t.MakeArrayType()));
    }

    /// <summary>
    /// The types of the rule for secrets: those that need a converter, so not text, a bool, a number or an enum.
    /// </summary>
    [Fact]
    public void The_Listed_Types_Are_Those_Of_DotNets_That_A_Converter_Makes()
    {
        var listed = Mapping.Rule("injection.secret").Types;

        Assert.Equal(TypesOfDotNet().Where(t => NukeConverts(t) && !typeof(IConvertible).IsAssignableFrom(t)).Select(t => t.FullName!).Distinct().Order(StringComparer.Ordinal),
            listed.Where(t => t.StartsWith("System.", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
        Assert.Contains("Nuke.Common.IO.AbsolutePath", listed);
    }

    [TypeConverter(typeof(OwnConverter))]
    private sealed class Own;

    private sealed class OwnConverter : TypeConverter
    {
        public override bool CanConvertFrom(ITypeDescriptorContext? context, Type sourceType) => sourceType == typeof(string);
    }

    [Fact]
    public void So_Does_It_With_The_Kinds_That_Are_Not_DotNets()
    {
        Assert.All([typeof(Own), typeof(Own[]), typeof(AbsolutePath), typeof(AbsolutePath[]), typeof(DayOfWeek?[])], t => Assert.False(TampRefuses(t), t.Name));
        Assert.All([typeof(List<string>), typeof(string[][]), typeof(FileInfo), typeof(Version[][])], t => Assert.True(TampRefuses(t), t.Name));
    }
}
