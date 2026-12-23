namespace Tamp;

/// <summary>
/// The build run in progress, as seen from inside a target: which targets have finished so far, and how.
/// </summary>
/// <remarks>
/// For targets that run after a failure (<see cref="ITargetDefinition.AssuredAfterFailure"/>) and must not mistake a
/// failed upstream target for a successful one: the file it was meant to write can be missing, partial, or left over
/// from an earlier run, and none of that is visible on disk.
/// <para>
/// Inactive outside a real run: in unit code, in <c>--plan</c> and in <c>--dry-run</c>. It flows like
/// <see cref="BuildEvents"/>, through a target's async continuations but not into threads the target starts itself.
/// Targets run by a failure handler (<see cref="ITargetDefinition.OnFailureOf(string[])"/>) are not recorded.
/// </para>
/// </remarks>
public static class BuildRun
{
    private static readonly AsyncLocal<Scope?> Current = new();

    /// <summary>True while a build run is executing targets.</summary>
    public static bool IsActive => Current.Value is not null;

    /// <summary>When the run started (UTC), or null when no run is active.</summary>
    public static DateTimeOffset? StartedAt => Current.Value?.StartedAt;

    /// <summary>
    /// How <paramref name="targetName"/> ended in this run. Null when it has not finished, is not part of the run, or
    /// no run is active. Registered secrets are scrubbed from <see cref="TargetExecutionRecord.FailureReason"/>.
    /// </summary>
    public static TargetExecutionRecord? OutcomeOf(string targetName)
    {
        if (string.IsNullOrEmpty(targetName)) throw new ArgumentException("targetName is required.", nameof(targetName));
        if (Current.Value is not { } scope) return null;
        var record = scope.Records.LastOrDefault(r => string.Equals(r.Name, targetName, StringComparison.Ordinal));
        return record?.FailureReason is { } reason
            ? record with { FailureReason = scope.Redaction.Redact(reason) }
            : record;
    }

    /// <summary>Make a run current for this async flow; dispose restores the previous one. Executor-internal.</summary>
    internal static IDisposable Activate(IReadOnlyList<TargetExecutionRecord> records, RedactionTable redaction)
    {
        var previous = Current.Value;
        Current.Value = new Scope(DateTimeOffset.UtcNow, records, redaction);
        return new Restorer(previous);
    }

    private sealed record Scope(DateTimeOffset StartedAt, IReadOnlyList<TargetExecutionRecord> Records, RedactionTable Redaction);

    private sealed class Restorer(Scope? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }
}
