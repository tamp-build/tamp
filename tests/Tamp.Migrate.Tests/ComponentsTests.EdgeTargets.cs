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

        Assert.Contains($"// TAMP-MIGRATE({Edge}): {call} names its target in a way the rewrite can't read", output, StringComparison.Ordinal);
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

    // ------------------------------------------------------------------ a component written in full, or by an alias

    // The receiver is a variable, so its type is written somewhere else, and is Tamp's by the time this is compiled.
    [Theory]
    [InlineData("Nuke.Components.ICompile c = this; return _.DependsOn(c.Compile);", "Tamp.Components.ICompile")]
    [InlineData("var c = (Nuke.Components.ICompile)this; return _.DependsOn(c.Compile);", "Tamp.Components.ICompile")]
    [InlineData("return _.DependsOn(Held.Compile);", "global::Tamp.Components.ICompile")]
    [InlineData("return _.DependsOn(((Nuke.Components.ICompile)this).Compile);", "Tamp.Components.ICompile")]
    [InlineData("return _.DependsOn(((global::Nuke.Components.ICompile)this).Compile);", "global::Tamp.Components.ICompile")]
    public void A_Fully_Qualified_Component_Gets_Its_Tamp_Name(string body, string expected)
    {
        var (output, report) = Run("using Nuke.Common;\n\nclass Build : NukeBuild, Nuke.Components.ICompile\n{\n    global::Nuke.Components.ICompile Held => this;\n    Target Own => _ => { " + body + " };\n}\n");

        Assert.Contains($".DependsOn(nameof({expected}.Compile));", output, StringComparison.Ordinal);
        Assert.Equal(Outcome.Applied, Assert.Single(report.Sites, s => s.RuleId == Edge).Outcome);
        AssertCompiles(output);
        AssertStable(output);
    }

    [Theory]
    [InlineData("using IC = Nuke.Components.ICompile;\n", "ICompile", "Compile", Outcome.Applied, null)]
    [InlineData("using IC = Nuke.Components.IPublish;\n", "IPublish", "Publish", Outcome.Manual, "IC (Nuke.Components.IPublish) has no Tamp counterpart (components.unshipped)")]
    [InlineData("using IC = Acme.IVendor;\n", "ICompile", "Scan", Outcome.Assisted, "IC (Acme.IVendor) is not declared in this build and is not a component Tamp ships")]
    public void An_Alias_Is_Followed_Before_The_Component_Is_Judged(string alias, string component, string target, Outcome expected, string? why)
    {
        var (output, report) = Run($"using Nuke.Common;\nusing Nuke.Components;\n{alias}\nclass Build : NukeBuild, {component}\n{{\n    Target Own => _ => _.DependsOn(((IC)this).{target});\n}}\n");

        var site = Assert.Single(report.Sites, s => s.RuleId == Edge);
        Assert.Equal(expected, site.Outcome);
        if (why is null) Assert.Contains(".DependsOn(nameof(IC.Compile));", output, StringComparison.Ordinal);
        else Assert.Contains(why, site.Marker, StringComparison.Ordinal);
        AssertStable(output);
    }

    // ------------------------------------------------------------------ a name that is not a target's

    // Each of these holds a target under a name that isn't its own. In the ones called Own2 the build has a target of
    // that very name, and the edge silently went there.
    [Theory]
    [InlineData("switch (1) { default: Target Own2 = ((ICompile)this).Compile; return _.DependsOn(Own2); }", "Own2 is a local variable")]
    [InlineData("switch (1) { default: var t = ((ICompile)this).Compile; return _.DependsOn(t); }", "t is a local variable")]
    [InlineData("for (Target Own2 = ((ICompile)this).Compile; ; ) return _.DependsOn(Own2);", "Own2 is a local variable")]
    [InlineData("foreach (var Own2 in All) _.DependsOn(Own2); return _;", "Own2 is a local variable")]
    [InlineData("if (All[0] is Target Own2) return _.DependsOn(Own2); return _;", "Own2 is a local variable")]
    [InlineData("Pick(out var Own2); return _.DependsOn(Own2);", "Own2 is a local variable")]
    [InlineData("Target Edge(Target Own2) => x => _.DependsOn(Own2); return Edge(All[0])(_);", "Own2 is a parameter")]
    [InlineData("return _.DependsOn(HeldField);", "HeldField is a field")]
    [InlineData("return _.DependsOn(this.HeldField);", "this.HeldField")]
    [InlineData("return _.DependsOn(Settable);", "Settable is a property, but not a read-only one of type Target")]
    [InlineData("return _.DependsOn(Nowhere);", "no target Nowhere that the rewrite can see is declared in the build")]
    public void A_Name_That_Is_Not_A_Targets_Is_Marked(string body, string why)
    {
        var members = "    Target Own2 => _ => _;\n    Target[] All => [Own2];\n    void Pick(out Target t) => t = Own2;\n    static Target HeldField;\n    Target Settable { get; set; }\n    Target Uses => _ => { " + body + " };\n";
        var (output, report) = Run(EdgeBuild("Executes(() => { })", members));

        var site = Assert.Single(report.Sites, s => s.RuleId == Edge);
        Assert.Equal(Outcome.Manual, site.Outcome);
        Assert.Contains(why, site.Marker, StringComparison.Ordinal);
        Assert.DoesNotContain(report.Sites, s => s.RuleId == "target_dsl.depends-on" && s.Outcome == Outcome.Applied);
        AssertStable(output);
    }

    // Declared by the build, wherever: another part, a base class, an interface of its own, or a component it extends.
    [Fact]
    public void A_Target_The_Build_Has_From_Elsewhere_Stays_A_Plain_Reference()
    {
        const string build = "using Nuke.Common;\nusing Nuke.Components;\n\ninterface IBase\n{\n    Target Zip => _ => _;\n}\n\ninterface IDerived : IBase, ICompile\n{\n    Target Deploy => _ => _.DependsOn(Zip).After(Compile);\n}\n\n"
            + "abstract class Common : NukeBuild\n{\n    protected Target Lint => _ => _;\n}\n\npartial class Build : Common, IDerived\n{\n    Target A => _ => _.DependsOn(Lint).Before(B);\n}\n\npartial class Build\n{\n    Target B => _ => _;\n}\n";
        var (output, report) = Run(build);

        Assert.Contains(".DependsOn(Zip).After(Compile);", output, StringComparison.Ordinal);
        Assert.Contains(".DependsOn(Lint).Before(B);", output, StringComparison.Ordinal);
        Assert.DoesNotContain(report.Sites, s => s.RuleId == Edge);
        AssertStable(output);
    }

    // ------------------------------------------------------------------ calls that aren't edges

    [Theory]
    [InlineData("DateTime.Now.Before(Tomorrow)")]
    [InlineData("When.Before(Tomorrow)")]
    [InlineData("Clock().After(Tomorrow)")]
    public void A_Method_Of_The_Same_Name_On_Something_Else_Is_Not_An_Edge(string call)
    {
        var (output, report) = Run("using System;\nusing Nuke.Common;\n\nstatic class Dates\n{\n    public static bool Before(this DateTime a, DateTime b) => a < b;\n    public static bool After(this DateTime a, DateTime b) => a > b;\n}\n\n"
            + "class Build : NukeBuild\n{\n    DateTime Tomorrow => DateTime.Now.AddDays(1);\n    DateTime When => DateTime.Now;\n    DateTime Clock() => When;\n    Target A => _ => _.Executes(() => { Console.WriteLine(" + call + "); });\n}\n");

        Assert.Contains(call, output, StringComparison.Ordinal);
        Assert.Empty(report.Markers);
        AssertCompiles(output);
    }

    // The definition under other names than `_`, and in the places a build puts it.
    [Theory]
    [InlineData("    Target X => target => target.DependsOn(t());\n")]
    [InlineData("    Target X => (ITargetDefinition d) => d.Description(\"x\").DependsOn(t());\n")]
    [InlineData("    Target X => _ => { var d = _.Description(\"x\"); return d.DependsOn(t()); };\n")]
    [InlineData("    Target X => delegate (ITargetDefinition d) { return d.DependsOn(t()); };\n")]
    [InlineData("    ITargetDefinition Common(ITargetDefinition d) => d.DependsOn(t());\n")]
    [InlineData("    Target Make() => _ => _.DependsOn(t());\n")]
    [InlineData("    Target X => _ => Common(_).DependsOn(t());\n    ITargetDefinition Common(ITargetDefinition d) => d;\n")]
    public void An_Edge_Is_Found_On_Any_Target_Definition(string members)
    {
        var (_, report) = Run(EdgeBuild("Executes(() => { })", members + "    Target t() => Own;\n"));
        Assert.Equal(Outcome.Manual, Assert.Single(report.Sites, s => s.RuleId == Edge).Outcome);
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
