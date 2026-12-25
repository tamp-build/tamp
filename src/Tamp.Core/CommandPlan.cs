namespace Tamp;

/// <summary>
/// What a tool wrapper produces, what the runner dispatches.
/// A plan describes everything the runner needs to execute (or print, in dry-run)
/// without further consultation with the wrapper.
/// </summary>
public sealed record CommandPlan
{
    public required string Executable { get; init; }
    public required IReadOnlyList<string> Arguments { get; init; }
    public IReadOnlyDictionary<string, string> Environment { get; init; }
        = EmptyEnvironment;
    public string? WorkingDirectory { get; init; }
    public IReadOnlyList<Secret> Secrets { get; init; } = Array.Empty<Secret>();

    /// <summary>
    /// The capability tier this command requires (#20). Wrappers stamp
    /// <see cref="CapabilityTier.SideEffectful"/> for external mutation (registry push,
    /// deploy, …) or <see cref="CapabilityTier.Grey"/> for a worktree-scoped resource;
    /// the default is <see cref="CapabilityTier.Safe"/>. A plan that declares
    /// <see cref="Secrets"/> is treated as side-effectful regardless (secret reveal).
    /// </summary>
    public CapabilityTier RequiredCapability { get; init; } = CapabilityTier.Safe;

    /// <summary>The tier the capability gate judges this command by: declared secrets make it side-effectful.</summary>
    internal CapabilityTier GatedTier
        => Secrets.Count > 0 && RequiredCapability < CapabilityTier.SideEffectful ? CapabilityTier.SideEffectful : RequiredCapability;

    /// <summary>
    /// Optional content fed to the child process's standard input. Used by
    /// wrappers whose underlying tool accepts a sensitive value via stdin
    /// rather than as a command-line argument (<c>docker login
    /// --password-stdin</c>, <c>gh auth login --with-token</c>, etc.) — this
    /// keeps the value out of the OS process table for the lifetime of the
    /// child process. The runner pipes this string verbatim and closes
    /// stdin afterwards.
    /// </summary>
    public string? StandardInput { get; init; }

    /// <summary>
    /// The exit codes that mean the command did its job. Default: <c>0</c> only. Set it for a tool
    /// that reports a result through its exit code: <c>osv-scanner</c> exits <c>1</c> when the scan
    /// worked and found vulnerabilities, so its plan declares <c>[0, 1]</c>.
    /// </summary>
    /// <remarks>
    /// The list replaces the default, so include <c>0</c> unless it really is a failure. A plan that
    /// exits with any other code still fails its target, and <see cref="ProcessRunner.Run"/> still
    /// throws. Declare only codes the tool documents as "ran to completion": a code it also uses for
    /// a crash or bad arguments would turn a run that never happened into a success.
    /// <see cref="ProcessRunner.Execute"/> and <see cref="ProcessRunner.Capture"/> return the raw
    /// exit code either way.
    /// </remarks>
    public IReadOnlyList<int> SuccessExitCodes { get; init; } = ZeroOnly;

    internal bool IsSuccess(int exitCode) => SuccessExitCodes.Contains(exitCode);

    /// <summary>
    /// For a tool that can exit with a success code and not have done its job (#337): looks at what the run left, and says
    /// what is wrong with it, or null. <see cref="ProcessRunner"/> asks after a run with a success code, and throws.
    /// </summary>
    internal Func<string?>? ProblemAfterSuccess { get; init; }

    // Shared instance: record equality compares the list by reference.
    private static readonly IReadOnlyList<int> ZeroOnly = [0];

    private static readonly IReadOnlyDictionary<string, string> EmptyEnvironment
        = new Dictionary<string, string>(0);
}
