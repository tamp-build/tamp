using System.IO;
using System.Linq;
using Xunit;

namespace Tamp.Core.Tests;

/// <summary>
/// #245: the capability gate also covers failure handlers and the commands a target's body starts itself. The verdict
/// on a command a target returns is covered by <see cref="CapabilityTierTests"/>.
/// </summary>
public sealed class CapabilityGateReachTests
{
    private sealed class CapturingSink : IBuildEventSink
    {
        public readonly List<BuildEvent> Events = new();
        public void Emit(BuildEvent e) { lock (Events) Events.Add(e); }
    }

    private sealed record Outcome(ExecutionResult Result, List<BuildEvent> Events, string Log)
    {
        public List<(string? Target, GateEvaluatedPayload Gate)> Gates
            => Events.Where(e => e.Type == BuildEventTypes.GateEvaluated).Select(e => (e.TargetId, (GateEvaluatedPayload)e.Payload)).ToList();

        public int Count(string type) => Events.Count(e => e.Type == type);
    }

    private static Outcome Run(CapabilityMode mode, bool allow, params TargetSpec[] specs)
    {
        var sink = new CapturingSink();
        var log = new StringWriter();
        var result = new Executor(new TargetGraph(specs.ToDictionary(s => s.Name, StringComparer.Ordinal)), output: log, eventSink: sink,
            capabilityMode: mode, allowSideEffects: allow).Run(specs[0].Name);
        return new Outcome(result, sink.Events, log.ToString());
    }

    private static CommandPlan Echo(CapabilityTier tier = CapabilityTier.Safe) => new()
    {
        Executable = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh",
        Arguments = OperatingSystem.IsWindows() ? ["/c", "echo hi"] : ["-c", "echo hi"],
        RequiredCapability = tier,
    };

    private static CommandPlan SideEffect => Echo(CapabilityTier.SideEffectful);
    private static CommandPlan WithSecret => Echo() with { Secrets = [new Secret("Tok", "s3cret-value")] };

    private static TargetSpec Returns(string name, CommandPlan plan) => new() { Name = name, PlanFactories = [() => [plan]] };
    private static TargetSpec Does(string name, Action body) => new() { Name = name, Actions = [body] };
    private static TargetSpec HandlerOf(string failed, TargetSpec spec) => spec with { OnFailureOf = [failed] };

    private static TargetSpec Broken => Does("Deploy", () => throw new InvalidOperationException("broken"));

    // ── Failure handlers ─────────────────────────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_Handlers_Command_Is_Denied_When_The_Failed_Target_Was_Itself_Denied(bool secret)
    {
        var run = Run(CapabilityMode.Agent, allow: false,
            Returns("Deploy", SideEffect),
            HandlerOf("Deploy", Returns("Rollback", secret ? WithSecret : SideEffect)));

        Assert.Equal(0, run.Count(BuildEventTypes.ToolInvoked));
        Assert.Equal(0, run.Count(BuildEventTypes.SecretAccessRequested));
        Assert.Equal(["Deploy", "Rollback"], run.Gates.Select(g => g.Target));
        Assert.All(run.Gates, g => Assert.True(g.Gate.Blocks));
        Assert.Contains("==> Rollback (handler) BLOCKED (blocked: side-effect capability required", run.Log);
        Assert.Equal("Deploy", run.Result.FailedTarget);
        Assert.Equal(1, run.Result.ExitCode);
    }

    [Fact]
    public void A_Handler_Declared_SideEffectful_Is_Denied_Before_Its_Body()
    {
        var ran = false;
        var run = Run(CapabilityMode.Agent, allow: false,
            Broken,
            HandlerOf("Deploy", Does("Rollback", () => ran = true)) with { Capability = CapabilityTier.SideEffectful });

        Assert.False(ran);
        Assert.True(Assert.Single(run.Gates, g => g.Target == "Rollback").Gate.Blocks);
    }

    [Fact]
    public void A_Denied_Dependency_Ends_Its_Handler_But_Not_The_Next_One()
    {
        var ran = new List<string>();
        var run = Run(CapabilityMode.Agent, allow: false,
            Broken,
            Does("Connect", () => ran.Add("Connect")) with { Capability = CapabilityTier.SideEffectful },
            HandlerOf("Deploy", Does("Rollback", () => ran.Add("Rollback"))) with { Dependencies = ["Connect"] },
            HandlerOf("Deploy", Does("Notify", () => ran.Add("Notify"))));

        Assert.Equal(["Notify"], ran);
        Assert.Equal("Connect", Assert.Single(run.Gates).Target);
    }

    [Theory]
    [InlineData(CapabilityMode.Agent, 2)]
    [InlineData(CapabilityMode.Off, 0)]
    public void A_Handler_Runs_When_Elevated_Or_Not_Enforced(CapabilityMode mode, int gates)
    {
        var run = Run(mode, allow: true,
            Broken,
            HandlerOf("Deploy", Returns("Rollback", SideEffect)) with { Capability = CapabilityTier.SideEffectful });

        Assert.Equal(1, run.Count(BuildEventTypes.ToolExited));
        Assert.Equal(gates, run.Gates.Count);   // the target, then its command
        Assert.All(run.Gates, g => Assert.Equal("pass", g.Gate.Verdict));
    }

    // ── Commands a body starts itself ────────────────────────────────────────

    // An executable that isn't there: the calls below either are denied or try to start it.
    private static CommandPlan Missing => SideEffect with { Executable = "tamp-test-no-such-tool" };

    public static TheoryData<string> WaysToStart => ["Execute", "Run", "Capture", "ManagedProcess", "ToolInvoked", "OwnThread"];

    private static void Start(string way, CommandPlan plan)
    {
        switch (way)
        {
            case "Execute": ProcessRunner.Execute(plan, TextWriter.Null, TextWriter.Null); break;
            case "Run": ProcessRunner.Run(plan, TextWriter.Null, TextWriter.Null); break;
            case "Capture": ProcessRunner.Capture(plan); break;
            case "ManagedProcess": ManagedProcess.StartAsync(plan, new ManagedProcessOptions { Kind = "test" }).GetAwaiter().GetResult().Dispose(); break;
            case "ToolInvoked": BuildEvents.ToolInvoked(plan); throw new System.ComponentModel.Win32Exception("a caller would start it here");
            case "OwnThread":
                Exception? thrown = null;
                var thread = new Thread(() => { try { ProcessRunner.Execute(plan, TextWriter.Null, TextWriter.Null); } catch (Exception ex) { thrown = ex; } });
                thread.Start();
                thread.Join();
                if (thrown is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(thrown);
                break;
            default: throw new ArgumentOutOfRangeException(nameof(way), way, null);
        }
    }

    [Theory]
    [MemberData(nameof(WaysToStart))]
    public void A_Command_The_Body_Starts_Is_Denied_And_Fails_The_Target(string way)
    {
        var run = Run(CapabilityMode.Agent, allow: false, Does("Deploy", () => Start(way, Missing)));

        Assert.Equal(0, run.Count(BuildEventTypes.ToolInvoked));
        var (target, gate) = Assert.Single(run.Gates);
        Assert.Equal("Deploy", target);
        Assert.Equal(("capability", "fail", true), (gate.Gate, gate.Verdict, gate.Blocks));
        var record = Assert.Single(run.Result.ExecutionRecords);
        Assert.Equal(TargetStatus.Failed, record.Status);
        Assert.Equal("blocked: side-effect capability required for 'tamp-test-no-such-tool' (agent mode; elevate with --allow-side-effects)", record.FailureReason);
        Assert.Contains("==> Deploy BLOCKED (blocked: ", run.Log);
    }

    [Theory]
    [MemberData(nameof(WaysToStart))]
    public void A_Command_The_Body_Starts_Passes_Once_When_Elevated(string way)
    {
        var run = Run(CapabilityMode.Agent, allow: true, Does("Deploy", () => Start(way, Missing)));

        Assert.Equal("pass", Assert.Single(run.Gates).Gate.Verdict);
        Assert.Contains("threw Win32Exception", run.Log);   // it got as far as starting it
    }

    [Theory]
    [MemberData(nameof(WaysToStart))]
    public void A_Command_The_Body_Starts_Is_Not_Gated_When_Nothing_Is_Enforced(string way)
    {
        var run = Run(CapabilityMode.Off, allow: false, Does("Deploy", () => Start(way, Missing)));

        Assert.Empty(run.Gates);
        Assert.Contains("threw Win32Exception", run.Log);
    }

    [Fact]
    public void A_Command_With_A_Secret_Is_Denied_And_A_Safe_One_Runs()
    {
        var denied = Run(CapabilityMode.Agent, allow: false, Does("Login", () => ProcessRunner.Run(WithSecret, TextWriter.Null, TextWriter.Null)));
        Assert.Equal(0, denied.Count(BuildEventTypes.SecretAccessRequested));
        Assert.True(Assert.Single(denied.Gates).Gate.Blocks);

        var safe = Run(CapabilityMode.Agent, allow: false, Does("Version", () => ProcessRunner.Run(Echo(), TextWriter.Null, TextWriter.Null)));
        Assert.Equal(0, safe.Result.ExitCode);
        Assert.Empty(safe.Gates);
        Assert.Equal(1, safe.Count(BuildEventTypes.ToolExited));
    }

    [Fact]
    public void A_Denied_Command_In_A_Body_Stops_The_Build_Under_FailureMode_Continue()
    {
        var nextRan = false;
        var run = Run(CapabilityMode.Agent, allow: false,
            Does("Ci", () => nextRan = true) with { Dependencies = ["Deploy"] },
            Does("Deploy", () => ProcessRunner.Execute(Missing)) with { FailureMode = FailureMode.Continue });

        Assert.False(nextRan);
        Assert.Equal("Deploy", run.Result.FailedTarget);
    }

    [Fact]
    public void A_Body_That_Catches_The_Denial_Goes_On_Without_The_Command()
    {
        string? denied = null;
        var run = Run(CapabilityMode.Agent, allow: false, Does("Deploy", () =>
        {
            try { ProcessRunner.Execute(Missing); }
            catch (CapabilityDeniedException ex) { denied = ex.Executable; }
        }));

        Assert.Equal("tamp-test-no-such-tool", denied);
        Assert.Equal(0, run.Result.ExitCode);
        Assert.True(Assert.Single(run.Gates).Gate.Blocks);   // still on the stream
        Assert.Equal(0, run.Count(BuildEventTypes.ToolInvoked));
    }
}
