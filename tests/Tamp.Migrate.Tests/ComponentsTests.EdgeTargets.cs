using Tamp.Migrate.Report;
using Xunit;

namespace Tamp.Migrate.Tests;

// tamp-build/tamp#279: a target named through a cast or From<I>() was recorded as applied. It compiles, and Tamp,
// which reads a single target's name off the source text, stops every run of the build at start-up.
public sealed partial class ComponentsTests
{
    private const string Edge = "target_dsl.component-target";

    // From<I>() as NUKE builds declare it (NUKE's own, protected in NukeBuild, or a copy).
    private static string EdgeBuild(string call, string members = "") =>
        "using Nuke.Common;\nusing Nuke.Components;\n\nclass Build : NukeBuild, ICompile, ITest\n{\n    Target Own => _ => _\n" + $"        .{call};\n{members}}}\n";

    public static TheoryData<string, string> Edges()
    {
        var data = new TheoryData<string, string>();
        foreach (var method in new[] { "DependsOn", "Before", "After", "Triggers", "TriggeredBy" })
            foreach (var target in new[] { "((ICompile)this).Compile", "(this as ICompile).Compile", "(this as ICompile)!.Compile", "From<ICompile>().Compile", "(((ICompile)this)).Compile", "(((ICompile)this).Compile)", "((ICompile)(object)this).Compile" })
                data.Add(method, target);
        return data;
    }

    [Theory]
    [MemberData(nameof(Edges))]
    public void A_Target_Named_Through_Its_Component_Becomes_Its_Name(string method, string target)
    {
        var (output, report) = Run(EdgeBuild($"{method}({target})"));

        Assert.Contains($"        .{method}(nameof(ICompile.Compile));\n", output, StringComparison.Ordinal);
        Assert.Equal(Outcome.Applied, Assert.Single(report.Sites, s => s.RuleId == Edge).Outcome);
        AssertCompiles(output.Replace("    // TAMP-MIGRATE", "    //", StringComparison.Ordinal));
        AssertStable(output);
    }

    [Theory]
    [InlineData("    Target Pack2 => _ => { ICompile c = this; return _.DependsOn(c.Compile); };\n", "DependsOn(nameof(ICompile.Compile))")]
    [InlineData("    Target Pack2 => _ => { var c = (ICompile)this; return _.DependsOn(c.Compile); };\n", "DependsOn(nameof(ICompile.Compile))")]
    [InlineData("    Target Pack2 => _ => { var c = this as ICompile; return _.After(c.Compile); };\n", "After(nameof(ICompile.Compile))")]
    [InlineData("    ICompile Compiling => this;\n    Target Pack2 => _ => _.DependsOn(Compiling.Compile);\n", "DependsOn(nameof(ICompile.Compile))")]
    [InlineData("    ICompile Compiling => this;\n    Target Pack2 => _ => _.DependsOn(this.Compiling.Compile);\n", "DependsOn(nameof(ICompile.Compile))")]
    // Inherited: ITest's Compile is ICompile's, in both.
    [InlineData("    Target Pack2 => _ => _.DependsOn(((ITest)this).Compile);\n", "DependsOn(nameof(ITest.Compile))")]
    [InlineData("    Target Pack2 => _ => _.DependsOn<ITest>(x => x.Compile);\n", "DependsOn(nameof(ITest.Compile))")]
    public void A_Local_Or_A_Member_Holding_The_Component_Is_Read_Through(string member, string expected)
    {
        var (output, report) = Run(EdgeBuild("Executes(() => { })", member));

        Assert.Contains(expected, output, StringComparison.Ordinal);
        Assert.Equal(Outcome.Applied, Assert.Single(report.Sites, s => s.RuleId == Edge).Outcome);
        AssertCompiles(output);
        AssertStable(output);
    }

    [Theory]
    [InlineData("DependsOn((Own2))", "DependsOn(Own2)")]
    [InlineData("DependsOn(Own2!)", "DependsOn(Own2)")]
    [InlineData("After(this.Own2)", "After(this.Own2)")]
    [InlineData("DependsOn(Own2)", "DependsOn(Own2)")]
    public void The_Build_Classs_Own_Target_Stays_A_Plain_Reference(string call, string expected)
    {
        var (output, report) = Run(EdgeBuild(call, "    Target Own2 => _ => _;\n"));

        Assert.Contains($"        .{expected};\n", output, StringComparison.Ordinal);
        Assert.DoesNotContain(report.Markers, m => m.RuleId == Edge);
        AssertCompiles(output);
        AssertStable(output);
    }

    // Tamp's overloads for several targets go by the delegates, as NUKE does (Tamp.Core's
    // Several_Cast_Target_References_In_One_Call_Resolve), so there is nothing to change.
    [Fact]
    public void Several_Targets_In_One_Call_Stay_As_Written()
    {
        const string call = "DependsOn(((ICompile)this).Compile, ((ITest)this).Test)";
        var (output, report) = Run(EdgeBuild(call));

        Assert.Contains($"        .{call};\n", output, StringComparison.Ordinal);
        Assert.DoesNotContain(report.Markers, m => m.RuleId == Edge);
        AssertCompiles(output);
    }

    [Theory]
    [InlineData("var t = ((ICompile)this).Compile; return _.DependsOn(t);", "DependsOn(t)")]
    [InlineData("return _.DependsOn(Ci ? Own : ((ICompile)this).Compile);", "DependsOn(Ci ? Own : ((ICompile)this).Compile)")]
    [InlineData("return _.Before((this as ICompile)?.Compile);", "Before((this as ICompile)?.Compile)")]
    [InlineData("return _.After(Pick());", "After(Pick())")]
    [InlineData("return _.Triggers(All[0]);", "Triggers(All[0])")]
    [InlineData("return _.TriggeredBy(Other.Compile);", "TriggeredBy(Other.Compile)")]
    public void Any_Other_Single_Target_Is_Marked(string body, string call)
    {
        var member = $"    Target Pack2 => _ => {{ {body} }};\n";
        var (output, report) = Run(EdgeBuild("Executes(() => { })", member + "    bool Ci => false;\n    Target Pick() => Own;\n    Target[] All => [Own];\n"));

        Assert.Contains($"// TAMP-MIGRATE({Edge}): {call} names its target in a way the rewrite can't read.", output, StringComparison.Ordinal);
        Assert.Contains($"_.{call};", output, StringComparison.Ordinal); // left as written
        Assert.Equal(Outcome.Manual, Assert.Single(report.Sites, s => s.RuleId == Edge).Outcome);
        AssertStable(output);
    }

    [Theory]
    [InlineData("DependsOn")]
    [InlineData("Before")]
    [InlineData("After")]
    [InlineData("Triggers")]
    [InlineData("TriggeredBy")]
    public void A_Target_Of_A_Component_Tamp_Does_Not_Ship_Is_Marked(string method)
    {
        var (output, report) = Run(EdgeBuild($"{method}(((IPublish)this).Publish)"));

        Assert.Contains($"// TAMP-MIGRATE({Edge}): {method}(((IPublish)this).Publish) names IPublish.Publish, and IPublish has no Tamp counterpart (components.unshipped).", output, StringComparison.Ordinal);
        Assert.Contains($"once that target is on the build class, write .{method}(Publish).", output, StringComparison.Ordinal);
        Assert.Contains($".{method}(((IPublish)this).Publish);", output, StringComparison.Ordinal);
        Assert.Equal(Outcome.Manual, Assert.Single(report.Sites, s => s.RuleId == Edge).Outcome);
        AssertStable(output);
    }

    // The build's own interface gets Publish from NUKE's IPublish: declared here, but not its target.
    [Fact]
    public void A_Target_An_Own_Interface_Had_From_An_Unshipped_One_Is_Marked()
    {
        var (output, report) = Run("using Nuke.Common;\nusing Nuke.Components;\n\ninterface IMine : IPublish\n{\n    Target Extra => _ => _;\n}\n\nclass Build : NukeBuild, IMine\n{\n"
            + "    Target A => _ => _.DependsOn(((IMine)this).Publish);\n    Target B => _ => _.DependsOn(((IMine)this).Extra);\n    Target C => _ => _.DependsOn(((IMine)this).Compile);\n}\n");

        Assert.Contains("names IMine.Publish, and IMine had it from IPublish, which has no Tamp counterpart", output, StringComparison.Ordinal);
        Assert.Contains("    Target B => _ => _.DependsOn(nameof(IMine.Extra));\n", output, StringComparison.Ordinal);
        Assert.Equal(1, report.Sites.Count(s => s.RuleId == Edge && s.Outcome == Outcome.Manual));
    }

    [Theory]
    [InlineData("((IVendor)this).Scan", "nameof(IVendor.Scan)")]
    [InlineData("From<IVendor>().Scan", "nameof(IVendor.Scan)")]
    public void A_Component_From_Elsewhere_Is_Rewritten_Under_A_Marker(string target, string expected)
    {
        var (output, report) = Run(EdgeBuild($"DependsOn({target})"));

        Assert.Contains($".DependsOn({expected});", output, StringComparison.Ordinal);
        var site = Assert.Single(report.Sites, s => s.RuleId == Edge);
        Assert.Equal(Outcome.Assisted, site.Outcome);
        Assert.Contains("IVendor is not declared in this build and is not a component Tamp ships", site.Marker, StringComparison.Ordinal);
        AssertStable(output);
    }

    // No Tamp counterpart by name: marked whatever the target is written as, and never applied.
    [Theory]
    [InlineData("DependentFor")]
    [InlineData("TryDependsOn")]
    [InlineData("TryBefore")]
    [InlineData("TryAfter")]
    [InlineData("TryTriggers")]
    [InlineData("TryTriggeredBy")]
    [InlineData("TryDependentFor")]
    public void The_Methods_Tamp_Does_Not_Have_Are_Marked_In_Every_Form(string method)
    {
        foreach (var call in new[] { $"{method}(((ICompile)this).Compile)", $"{method}(From<ICompile>().Compile)", $"{method}<ICompile>(x => x.Compile)" })
        {
            var (output, report) = Run(EdgeBuild(call));
            Assert.Contains(call, output, StringComparison.Ordinal);
            Assert.Contains(report.Markers, m => m.File == "build/Build.cs" && m.RuleId.StartsWith("target_dsl.", StringComparison.Ordinal));
            AssertStable(output);
        }
    }

    // A build migrated by an earlier version has the crash in it, with no marker. A run of this one repairs it.
    [Fact]
    public void A_Build_Already_Migrated_With_The_Failing_Form_Is_Repaired()
    {
        var (output, _) = Run("using Tamp;\nusing Tamp.Components;\nusing Tamp.Components.NetCli.V10;\n\nclass Build : TampBuild, IDotNetCompile\n{\n    Target Own => _ => _.DependsOn(((ICompile)this).Compile);\n}\n");
        Assert.Contains(".DependsOn(nameof(ICompile.Compile));", output, StringComparison.Ordinal);
    }
}
