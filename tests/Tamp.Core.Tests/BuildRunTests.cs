using Xunit;

namespace Tamp.Core.Tests;

/// <summary>#269: an assured target can ask how the targets before it ended.</summary>
public sealed class BuildRunTests
{
    private static TargetSpec Spec(string name, Action body, params string[] dependsOn) => new()
    {
        Name = name,
        Dependencies = dependsOn,
        AssuredAfterFailure = true,
        Actions = [body],
        PlanFactories = [],
    };

    private static ExecutionResult Run(ExecutionMode mode, string root, IReadOnlySet<string>? skip, params TargetSpec[] specs) =>
        new Executor(new TargetGraph(specs.ToDictionary(s => s.Name)), mode, TextWriter.Null, skippedByUser: skip).Run(root);

    [Fact]
    public void A_Target_Sees_How_Earlier_Targets_Ended()
    {
        var seen = new Dictionary<string, TargetExecutionRecord?>();
        var before = DateTimeOffset.UtcNow;
        DateTimeOffset? started = null;

        Run(ExecutionMode.Run, "Last", new HashSet<string> { "Skipped" },
            Spec("Good", () => { }),
            Spec("Bad", () => throw new InvalidOperationException("boom")),
            Spec("Skipped", () => { }),
            Spec("Last", () =>
            {
                started = BuildRun.StartedAt;
                foreach (var name in new[] { "Good", "Bad", "Skipped", "Last", "Nowhere" }) seen[name] = BuildRun.OutcomeOf(name);
            }, "Good", "Bad", "Skipped"));

        Assert.Equal(TargetStatus.Done, seen["Good"]!.Status);
        Assert.Equal(TargetStatus.Failed, seen["Bad"]!.Status);
        Assert.Equal("boom", seen["Bad"]!.FailureReason);
        Assert.Equal(TargetStatus.Skipped, seen["Skipped"]!.Status);
        Assert.Null(seen["Last"]);          // still running
        Assert.Null(seen["Nowhere"]);
        Assert.InRange(started!.Value, before, DateTimeOffset.UtcNow);
    }

    [Fact]
    public void Secrets_Are_Scrubbed_From_The_Reason()
    {
        string? reason = null;
        var graph = new TargetGraph(new[]
        {
            Spec("Bad", () => throw new InvalidOperationException("login with hunter2-hunter2 failed")),
            Spec("Last", () => reason = BuildRun.OutcomeOf("Bad")!.FailureReason, "Bad"),
        }.ToDictionary(s => s.Name));
        var executor = new Executor(graph, output: TextWriter.Null);
        executor.RedactionTable.Register(new Secret("password", "hunter2-hunter2"));

        executor.Run("Last");

        Assert.NotNull(reason);
        Assert.DoesNotContain("hunter2", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Nothing_Is_Active_Outside_A_Run_Or_In_A_Dry_Run()
    {
        var active = true;
        var dry = Spec("T", () => { }) with { PlanFactories = [() => { active = BuildRun.IsActive; return []; }] };

        Run(ExecutionMode.DryRun, "T", null, dry);

        Assert.False(active);
        Assert.False(BuildRun.IsActive);
        Assert.Null(BuildRun.StartedAt);
        Assert.Null(BuildRun.OutcomeOf("T"));
        Assert.Throws<ArgumentException>(() => BuildRun.OutcomeOf(""));
    }

    [Fact]
    public void The_Run_Is_No_Longer_Active_Once_It_Ends()
    {
        var during = false;
        Run(ExecutionMode.Run, "T", null, Spec("T", () => during = BuildRun.IsActive));

        Assert.True(during);
        Assert.False(BuildRun.IsActive);
    }
}
