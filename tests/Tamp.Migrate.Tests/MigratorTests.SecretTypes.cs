using Tamp.Migrate.Report;
using Xunit;

namespace Tamp.Migrate.Tests;

/// <summary>#369: a [Secret] of another type than string. It becomes a Secret as well, and its uses are marked.</summary>
public sealed partial class MigratorTests
{
    private const string SecretUse = "injection.secret-use";
    private const string SecretUsings = "using System;\nusing System.Collections.Generic;\nusing Nuke.Common.IO;\n";

    private static (string Output, MigrationReport Report) Secrets(string members, string more = "")
    {
        var (output, report) = Run(SecretUsings + NukeHeader + members + "}\n" + more);
        Assert.Equal(output, Run(output).Output);
        Assert.DoesNotContain(Run(WithoutMarkers(output)).Report.Sites, s => s.RuleId is SecretUse or "injection.secret");
        return (output, report);
    }

    [Theory]
    [InlineData("int", "where that is needed, write int.Parse(Pin.Reveal()).")]
    [InlineData("int?", "where that is needed, write int.Parse(Pin.Reveal()).")]
    [InlineData("bool", "write bool.Parse(Pin.Reveal()).")]
    [InlineData("object", "write Pin.Reveal().")]
    [InlineData("DayOfWeek", "write System.Enum.Parse<DayOfWeek>(Pin.Reveal(), true).")]
    [InlineData("AbsolutePath", "write AbsolutePath.Create(Pin.Reveal()).")]
    [InlineData("Uri", "write (Uri) System.ComponentModel.TypeDescriptor.GetConverter(typeof(Uri)).ConvertFromInvariantString(Pin.Reveal()).")]
    [InlineData("double", "write (double) System.ComponentModel.TypeDescriptor.GetConverter(typeof(double))")]
    [InlineData("Level", "write (Level) System.ComponentModel.TypeDescriptor.GetConverter(typeof(Level))")]
    [InlineData("BuildLib.Level", "write (BuildLib.Level) System.ComponentModel.TypeDescriptor.GetConverter(typeof(BuildLib.Level))")]
    [InlineData("List<string>", "NUKE couldn't make that from text either, so write the conversion of Pin.Reveal() where it is needed.")]
    [InlineData("string[]", "Give each value a [Secret] of its own; or, where the list is needed, write Pin.Reveal().Split(' '), and print no part of it.")]
    [InlineData("int[]", "write Pin.Reveal().Split(' ').Select(x => int.Parse(x)).ToArray(), and print no part of it.")]
    public void A_Secret_Of_Any_Type_Becomes_A_Secret(string type, string how)
    {
        var (output, report) = Secrets($"    [Parameter] [Secret] readonly {type} Pin;\n", WithConverter);

        Assert.Contains("    [Secret] readonly Secret Pin;\n", output, StringComparison.Ordinal);
        // One marker, and nothing of what a [Parameter] of that type is told.
        var marker = Assert.Single(report.Sites, s => s.Marker is not null).Marker!;
        Assert.StartsWith(Mapping.Rule("injection.secret").Marker + $" NUKE had Pin as {type.TrimEnd('?')}: ", marker, StringComparison.Ordinal);
        Assert.Contains(how, marker, StringComparison.Ordinal);
        Assert.Contains("never from the command line (NUKE's --pin)", marker, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Separator = \"+\"", "Pin.Reveal().Split('+')")]
    [InlineData("Separator = Plus", "Pin.Reveal().Split(the attribute's Separator)")]
    public void A_Secret_List_Is_Split_At_Its_Separator(string argument, string how) =>
        Assert.Contains(how, Secrets($"    [Parameter({argument})] [Secret] readonly string[] Pin;\n").Report.Sites.Single(s => s.RuleId == "injection.secret").Marker, StringComparison.Ordinal);

    [Fact]
    public void A_Default_Has_To_Go_And_Is_Not_Repeated()
    {
        var marker = Assert.Single(Secrets("    [Parameter] [Secret] readonly int Pin = 90417;\n").Report.Sites, s => s.Marker is not null).Marker;
        Assert.Contains("Its default is no Secret: take it out here, and use it where Pin is null.", marker, StringComparison.Ordinal);
        Assert.DoesNotContain("90417", marker, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("int X => Pin;")]
    [InlineData("int X() { return this.Pin + 1; }")]
    [InlineData("string X => $\"{Pin}\";")] // these compile, and give the secret's name
    [InlineData("string X => Pin.ToString();")]
    [InlineData("void X() => Console.WriteLine(Pin);")]
    public void Each_Use_Of_It_Is_Marked(string use)
    {
        var (_, report) = Secrets($"    [Parameter] [Secret] readonly int Pin;\n    {use}\n");
        var site = Assert.Single(report.Sites, s => s.RuleId == SecretUse);
        Assert.Equal((Outcome.Assisted, "Pin: " + Mapping.Rule(SecretUse).Marker), (site.Outcome, site.Marker));
    }

    [Fact]
    public void So_Is_One_In_Another_Class()
    {
        var (_, report) = Secrets("}\nabstract class Common : NukeBuild\n{\n    [Parameter] [Secret] protected readonly int Pin;\n}\nclass Other : Common\n{\n    int X => Pin;\n");
        Assert.Single(report.Sites, s => s.RuleId == SecretUse);
    }

    [Fact]
    public void One_Of_An_Own_Enumeration_Is_Parsed_As_The_Enum_That_Its_Class_Becomes()
    {
        var (_, report) = Run("using Nuke.Common.Tooling;\n" + NukeHeader + "    [Parameter] [Secret] readonly Level Pin;\n}\nclass Level : Enumeration { }\n");
        Assert.Contains("write System.Enum.Parse<Level>(Pin.Reveal(), true).", Assert.Single(report.Sites, s => s.RuleId == "injection.secret").Marker, StringComparison.Ordinal);
    }

    // What the tool made of `[Parameter] [Secret] readonly int Pin` before.
    [Fact]
    public void One_That_An_Earlier_Version_Left_Is_Made_A_Secret()
    {
        var (output, report) = Run(TampHeader + "    // TAMP-MIGRATE(injection.secret): The field is now a Secret.\n    [Secret] readonly int Pin;\n    int X => Pin;\n}\n");
        Assert.Contains("    [Secret] readonly Secret Pin;\n", output, StringComparison.Ordinal);
        Assert.Single(report.Sites, s => s.RuleId == SecretUse);
        Assert.Equal(output, Run(output).Output);
    }

    [Fact]
    public void One_That_Sets_It_Says_What_To_Assign()
    {
        var (_, report) = Secrets("    [Secret] int Pin;\n    void X() { Pin = 5; }\n");
        Assert.EndsWith(" To set it, assign a new Secret(\"Pin\", text).", Assert.Single(report.Sites, s => s.RuleId == SecretUse).Marker, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("int?", "bool X => Pin != null;")]
    [InlineData("int?", "bool X => this.Pin is null || Pin is not null;")]
    [InlineData("int", "string X => nameof(Pin);")]
    [InlineData("int", "Target X => _ => _.Default().Requires(() => Pin);")] // has a marker of its own
    [InlineData("int", "int X(int Pin) => Pin;")]
    [InlineData("string", "string X => Pin;")] // as before: the marker on the field is for it
    public void Any_Other_Mention_Is_Not(string type, string use) =>
        Assert.DoesNotContain(Secrets($"    [Parameter] [Secret] readonly {type} Pin;\n    {use}\n").Report.Sites, s => s.RuleId == SecretUse);

    [Fact]
    public void Nor_Is_A_Field_Under_The_Builds_Own_Secret_Attribute()
    {
        const string members = "    [Secret] readonly int Pin;\n    int X => Pin;\n";
        var (output, report) = Run(SecretUsings + NukeHeader + members + "}\nclass SecretAttribute : Attribute { }\n");
        Assert.Contains(members, output, StringComparison.Ordinal);
        Assert.Empty(report.Markers);
    }

    [Theory]
    [InlineData("    [Parameter] [Secret] int Pin { get; set; }\n", true)]
    [InlineData("    [Parameter] [Secret] string Pin { get; set; }\n", true)]
    [InlineData("    [Parameter] [Secret] string Pin => null;\n", true)]
    [InlineData("    [Parameter] [Secret] static int Pin { get; set; }\n", false)]
    [InlineData("}\ninterface IHaz\n{\n    [Parameter] [Secret] int Pin => 5;\n", false)]
    public void A_Property_Is_Left_And_Its_Marker_Says_Whether_The_Build_Starts(string member, bool stops)
    {
        var (output, report) = Run(NukeHeader + member + "}\n");

        Assert.Contains(member[^30..], output, StringComparison.Ordinal);
        var marker = Assert.Single(report.Sites, s => s.RuleId == "injection.secret").Marker!;
        Assert.DoesNotContain("is now a Secret", marker, StringComparison.Ordinal);
        Assert.Equal(stops, marker.Contains("Until then the build doesn't start: Tamp takes a [Secret] of type Secret only.", StringComparison.Ordinal));
        Assert.Equal(member.Contains("int Pin", StringComparison.Ordinal), marker.Contains("int.Parse(Pin.Reveal())", StringComparison.Ordinal));
        Assert.Equal(output, Run(output).Output);
    }

    private sealed class SecretProperties : TampBuild
    {
        [Secret] private static int Static { get; set; }
        public static int Read => Static;
    }

    private sealed class ReadOnlySecret : TampBuild
    {
        [Secret] private int Pin => Id;
        private int Id { get; } = 5;
    }

    // The theory above, answered by Tamp's binder.
    [Fact]
    public void Tamp_Starts_With_A_Static_One_Only()
    {
        SecretBinder.Bind(new SecretProperties(), _ => null);
        Assert.Contains("requires a member of type Tamp.Secret", Assert.Throws<InvalidOperationException>(() => SecretBinder.Bind(new ReadOnlySecret(), _ => null)).Message, StringComparison.Ordinal);
        Assert.Equal(0, SecretProperties.Read);
    }
}
