using System.IO;
using System.Linq;
using Xunit;

namespace Tamp.Core.Tests;

/// <summary>
/// ADR 0020 / epic #57 Phase 1: interface-based components. `CollectTargets` discovers
/// Target-typed default interface members, class targets override same-named component targets,
/// cross-interface name collisions fail closed, component deps resolve via the method map, and
/// the `IHaz*` pattern injects build-provided values into component target bodies. A build that
/// implements no component interface is unaffected (additive).
/// </summary>
public sealed class ComponentDiscoveryTests
{
    // ── Component interfaces (default interface members) ──────────────────────
    private interface ICompileComp
    {
        Target Compile => _ => _.Executes(() => { });
    }

    // Cross-component dependency via a Target reference (exercises the method map,
    // not the string overload): ITestComp : ICompileComp so `Compile` is in scope.
    private interface ITestComp : ICompileComp
    {
        Target Test => _ => _.DependsOn(Compile).Executes(() => { });
    }

    // IHaz* injection: the component needs a value the build provides.
    private interface IHazGreeting { string Greeting { get; } }
    private interface IGreetComp : IHazGreeting
    {
        Target Greet => _ => _.Executes(() => Captured.Greeting = Greeting);
    }
    private static class Captured { public static string? Greeting; }

    // Two unrelated interfaces contributing the SAME target name → ambiguity.
    private interface IAlpha { Target Dup => _ => _.Executes(() => { }); }
    private interface IBravo { Target Dup => _ => _.Executes(() => { }); }

    // ── Builds ────────────────────────────────────────────────────────────────
    private sealed class PlainBuild : TampBuild
    {
        public Target Only => _ => _.Executes(() => { });
    }

    private sealed class ComposedBuild : TampBuild, ITestComp   // brings ICompileComp too
    {
    }

    private sealed class OverrideBuild : TampBuild, ICompileComp
    {
        public static bool ClassCompileRan;
        public Target Compile => _ => _.Executes(() => ClassCompileRan = true);   // overrides the component
    }

    private sealed class GreetBuild : TampBuild, IGreetComp
    {
        public string Greeting => "hello-from-build";
    }

    private sealed class AmbiguousBuild : TampBuild, IAlpha, IBravo { }

    private static void Run(TampBuild build, string target)
        => new Executor(new TargetGraph(TampBuild.CollectTargets(build)), output: TextWriter.Null).Run(target);

    // ── Tests ───────────────────────────────────────────────────────────────

    [Fact]
    public void Build_With_No_Components_Is_Unaffected()
    {
        var targets = TampBuild.CollectTargets(new PlainBuild());
        Assert.Equal(new[] { "Only" }, targets.Keys.OrderBy(k => k));
    }

    [Fact]
    public void Component_Targets_Are_Discovered_And_Wired()
    {
        var targets = TampBuild.CollectTargets(new ComposedBuild());
        Assert.Contains("Compile", targets.Keys);
        Assert.Contains("Test", targets.Keys);
        // The cross-component dependency resolved via the method map, not a magic string.
        Assert.Contains("Compile", targets["Test"].Dependencies);
    }

    [Fact]
    public void Class_Target_Overrides_A_Same_Named_Component_Target()
    {
        OverrideBuild.ClassCompileRan = false;
        var build = new OverrideBuild();
        var targets = TampBuild.CollectTargets(build);
        Assert.Single(targets.Keys, k => k == "Compile");   // exactly one Compile

        Run(build, "Compile");
        Assert.True(OverrideBuild.ClassCompileRan, "the class's Compile body should run, not the component's");
    }

    [Fact]
    public void IHaz_Property_Injects_The_Builds_Value_Into_The_Component_Body()
    {
        Captured.Greeting = null;
        Run(new GreetBuild(), "Greet");
        Assert.Equal("hello-from-build", Captured.Greeting);
    }

    [Fact]
    public void Ambiguous_Component_Target_Across_Interfaces_Fails_Closed()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => TampBuild.CollectTargets(new AmbiguousBuild()));
        Assert.Contains("Dup", ex.Message);
        Assert.Contains(nameof(IAlpha), ex.Message);
        Assert.Contains(nameof(IBravo), ex.Message);
    }

    // ── A component's target implemented explicitly (#312) ───────────────────

    private static readonly List<string> Bodies = [];
    private static Action Body(string name) => () => Bodies.Add(name);

    private interface IPackComp { Target Pack => _ => _.Executes(Body("component")); }

    // Refers to Pack by its delegate, so the name comes from the method map.
    private interface IReleaseComp : IPackComp, ICompileComp
    {
        Target Release => _ => _.DependsOn(Pack, Compile).Executes(Body("Release"));
    }

    private class ExplicitBuild : TampBuild, IReleaseComp
    {
        Target IPackComp.Pack => _ => _.Default().Executes(Body("explicit"));
        public Target Ci => _ => _.DependsOn(nameof(IReleaseComp.Release), nameof(IPackComp.Pack)).Executes(Body("Ci"));
    }

    private sealed class ExplicitInABaseClassBuild : ExplicitBuild { }

    private sealed class ExplicitAndPublicBuild : TampBuild, IReleaseComp
    {
        public Target Pack => _ => _.Executes(Body("public"));
        Target IPackComp.Pack => _ => _.Executes(Body("explicit"));
    }

    private sealed class ExplicitHandlerBuild : TampBuild, IPackComp
    {
        private static void Fail() => throw new InvalidOperationException("broken");
        public Target Broken => _ => _.Executes(() => Fail());
        Target IPackComp.Pack => _ => _.OnFailureOf(nameof(Broken)).Executes(Body("explicit"));
    }

    private sealed class TwoExplicitBuild : TampBuild, IAlpha, IBravo
    {
        Target IAlpha.Dup => _ => _.Executes(Body("alpha"));
        Target IBravo.Dup => _ => _.Executes(Body("bravo"));
    }

    private sealed class TwoExplicitSettledBuild : TampBuild, IAlpha, IBravo
    {
        public Target Dup => _ => _.Executes(Body("public"));
        Target IAlpha.Dup => _ => _.Executes(Body("alpha"));
        Target IBravo.Dup => _ => _.Executes(Body("bravo"));
    }

    private interface IHiddenComp { internal Target Hidden => _ => _; }

    private sealed class ExplicitOfAnInternalMemberBuild : TampBuild, IHiddenComp
    {
        Target IHiddenComp.Hidden => _ => _.Executes(Body("hidden"));
    }

    private static List<string> BodiesRun(TampBuild build, string target)
    {
        Bodies.Clear();
        Run(build, target);
        return [.. Bodies];
    }

    public static TheoryData<TampBuild> ExplicitBuilds => [new ExplicitBuild(), new ExplicitInABaseClassBuild()];

    [Theory]
    [MemberData(nameof(ExplicitBuilds))]
    public void An_Explicit_Implementation_Is_The_Components_Target_Not_A_Second_One(TampBuild build)
    {
        var targets = TampBuild.CollectTargets(build);
        Assert.Equal(["Ci", "Compile", "Pack", "Release"], targets.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(["Pack", "Compile"], targets["Release"].Dependencies);
        Assert.Equal("Pack", Assert.Single(targets.Values, t => t.IsDefault).Name);

        Assert.Equal(["explicit", "Release", "Ci"], BodiesRun(build, "Ci"));   // Pack once, though two targets need it
    }

    [Fact]
    public void An_Explicit_Failure_Handler_Runs_Once()
        => Assert.Equal(["explicit"], BodiesRun(new ExplicitHandlerBuild(), "Broken"));

    [Fact]
    public void A_Public_Target_Wins_Over_An_Explicit_Implementation_Of_The_Same_Name()
    {
        var targets = TampBuild.CollectTargets(new ExplicitAndPublicBuild());
        Assert.Equal(["Compile", "Pack", "Release"], targets.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(["public", "Release"], BodiesRun(new ExplicitAndPublicBuild(), "Release"));
    }

    [Fact]
    public void Explicit_Implementations_For_Two_Interfaces_Stay_Ambiguous_Unless_The_Class_Declares_The_Name()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => TampBuild.CollectTargets(new TwoExplicitBuild()));
        Assert.Contains("Ambiguous component target 'Dup'", ex.Message);

        Assert.Equal(["Dup"], TampBuild.CollectTargets(new TwoExplicitSettledBuild()).Keys);
        Assert.Equal(["public"], BodiesRun(new TwoExplicitSettledBuild(), "Dup"));
    }

    [Fact]
    public void An_Explicit_Implementation_The_Component_Walk_Does_Not_Find_Is_Still_Listed()
        => Assert.EndsWith(".Hidden", Assert.Single(TampBuild.CollectTargets(new ExplicitOfAnInternalMemberBuild()).Keys));

    // ── A component's target reached through its interface (#279) ─────────────

    private static T From<T>(object build) => (T)build;

    // One target in the call: its name is read off the source text, and this isn't a name.
    private sealed class CastReferenceBuild : TampBuild, ICompileComp
    {
        public Target Announce => _ => _.DependsOn(((ICompileComp)this).Compile).Executes(() => { });
    }

    private interface ICastReferenceComp : ICompileComp
    {
        Target Announce => _ => _.TriggeredBy((this as ICompileComp).Compile);
    }

    private sealed class CastReferenceInAComponentBuild : TampBuild, ICastReferenceComp { }

    // Several targets in the call: their names come from the delegates, so the same expressions work.
    private sealed class SeveralCastReferencesBuild : TampBuild, ITestComp
    {
        public Target Clean => _ => _;
        public Target A => _ => _.DependsOn(((ICompileComp)this).Compile, Clean);
        public Target B => _ => _.Before(((ICompileComp)this).Compile, From<ITestComp>(this).Test);
        public Target C => _ => _.After(((ICompileComp)this).Compile, (this as ITestComp).Test);
        public Target D => _ => _.Triggers(((ICompileComp)this).Compile, Clean);
        public Target E => _ => _.TriggeredBy(((ICompileComp)this).Compile, Clean);
    }

    [Fact]
    public void A_Cast_Target_Reference_Fails_With_The_Target_And_What_To_Write()
    {
        var ex = Assert.Throws<ArgumentException>(() => TampBuild.CollectTargets(new CastReferenceBuild()));
        Assert.Contains("Target 'Announce': DependsOn() expects a simple target reference like 'Restore', got '((ICompileComp)this).Compile'.", ex.Message);
        Assert.Contains("Name the target instead: DependsOn(nameof(ICompileComp.Compile)).", ex.Message);
    }

    [Fact]
    public void A_Cast_Target_Reference_In_A_Component_Fails_With_The_Components_Target()
    {
        var ex = Assert.Throws<ArgumentException>(() => TampBuild.CollectTargets(new CastReferenceInAComponentBuild()));
        Assert.Contains("Target 'Announce': TriggeredBy() expects", ex.Message);
        Assert.Contains("Name the target instead: TriggeredBy(nameof(ICompileComp.Compile)).", ex.Message);
    }

    [Theory]
    [InlineData("From<ICompile>().Compile", "nameof(ICompile.Compile)")]
    [InlineData("this.From<ICompile>().Compile", "nameof(ICompile.Compile)")]
    [InlineData("((Tamp.Components.ICompile) this).Compile", "nameof(Tamp.Components.ICompile.Compile)")]
    public void The_Message_Names_A_Component_Target(string expression, string name)
    {
        var ex = Assert.Throws<ArgumentException>(() => TargetDefinition.NormalizeCapturedTargetName(expression, "After", "Pack"));
        Assert.Contains($"Target 'Pack': After() expects a simple target reference like 'Restore', got '{expression}'. Name the target instead: After({name}).", ex.Message);
    }

    [Theory]
    [InlineData("flag ? Restore : Compile")]
    [InlineData("Pick(x).Compile")]
    [InlineData("((ICompile)other).Compile")]
    public void The_Message_Suggests_No_Name_It_Cannot_Read(string expression)
    {
        var ex = Assert.Throws<ArgumentException>(() => TargetDefinition.NormalizeCapturedTargetName(expression, "After", "Pack"));
        Assert.DoesNotContain("Name the target instead", ex.Message);
        Assert.Contains("Use the (string[]) overload for computed names.", ex.Message);
    }

    [Fact]
    public void Several_Cast_Target_References_In_One_Call_Resolve()
    {
        var targets = TampBuild.CollectTargets(new SeveralCastReferencesBuild());
        Assert.Equal(["Compile", "Clean"], targets["A"].Dependencies);
        Assert.Equal(["Compile", "Test"], targets["B"].OrderBefore);
        Assert.Equal(["Compile", "Test"], targets["C"].OrderAfter);
        Assert.Equal(["Compile", "Clean"], targets["D"].Triggers);
        Assert.Equal(["Compile", "Clean"], targets["E"].TriggeredBy);
    }
}
