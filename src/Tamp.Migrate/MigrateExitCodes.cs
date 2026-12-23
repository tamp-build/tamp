namespace Tamp.Migrate;

/// <summary>
/// The exit codes <c>tamp-migrate</c> produces itself. One copy: this file is compiled into Tamp.Migrate and
/// linked into Tamp.Cli, whose <c>tamp migrate</c> forwarder has to tell "the tool ran and said no" from
/// "<c>dotnet tool execute</c> never got it running". Keep it free of anything but constants.
/// </summary>
internal static class MigrateExitCodes
{
    /// <summary>Migrated (or reported, with <c>--dry-run</c>). With <c>--verify</c>: no unflagged compiler error.</summary>
    public const int Success = 0;

    /// <summary>Bad arguments, or no build directory.</summary>
    public const int Usage = 2;

    /// <summary>The working tree has uncommitted work, and the migration rewrites in place.</summary>
    public const int DirtyTree = 3;

    /// <summary>
    /// <c>--verify</c>: the migrated build has compiler errors that no <c>TAMP-MIGRATE</c> marker accounts for.
    /// The contract is "flagged, never guessed", so this is the code CI and an agent loop gate on.
    /// </summary>
    public const int UnflaggedErrors = 4;

    /// <summary>
    /// <c>--verify</c>: the build project couldn't be compiled at all (no project, no dotnet, a failed restore),
    /// so there is no error count to report. Not a pass.
    /// </summary>
    public const int VerifyNotCompiled = 5;

    /// <summary>Every code above: an exit with one of these means the tool ran and has said what it found.</summary>
    public static readonly int[] All = [Success, Usage, DirtyTree, UnflaggedErrors, VerifyNotCompiled];
}
