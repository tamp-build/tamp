namespace Tamp.Migrate;

/// <summary>
/// The exit codes <c>tamp-migrate</c> produces itself. One copy: this file is compiled into Tamp.Migrate and
/// linked into Tamp.Cli, whose <c>tamp migrate</c> forwarder has to tell "the tool ran and said no" from
/// "<c>dotnet tool execute</c> never got it running". Keep it free of anything but constants.
/// </summary>
internal static class MigrateExitCodes
{
    /// <summary>
    /// Migrated (or reported, with <c>--dry-run</c>). With <c>--verify</c>: the migrated build was compiled, the
    /// error list is the whole list, and no error in it is unflagged; and if there is no error at all, the build
    /// also starts (it was run with <c>--list</c>, and with <c>--plan</c>, which fills in its injected members). One of those other
    /// than <c>[Solution]</c> that can't be filled in, such as a tool that isn't on this machine, is reported and still 0.
    /// </summary>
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
    /// <c>--verify</c>: the build could not be verified. Either it never reached the compiler (no project, no
    /// dotnet, a failed restore, a compile that ran past its time limit), or the compiler stopped early and its
    /// error list is partial, with no unflagged error in the part it did report, or it compiles and it could not be
    /// told whether it starts (it was not shown to be a Tamp build and so not started, or it ran past the time
    /// limit), or the output of one of these steps could not be read to its end. Not a pass: nobody knows yet what is wrong with it, if anything.
    /// </summary>
    public const int NotVerified = 5;

    /// <summary>
    /// A report file at the root can't be replaced: the JSON is there and can't be read (it may hold the only record of
    /// the NUKE target graph), one is read-only or a link out of the repository. Or a file the migration has to change can't be
    /// written: it is read-only, or open in another program. Checked before anything is changed. A write
    /// that fails later all the same, of a report or of the build, exits with this too, and the message names what had been changed.
    /// </summary>
    public const int Report = 6;

    /// <summary>
    /// <c>--verify</c>: the migrated build compiles and does not start: run with <c>--list</c>, which runs no target,
    /// it failed, or it lists its targets and Tamp can't load its <c>[Solution]</c>, which stops it before any target,
    /// or <c>dotnet run</c> needs a <c>--framework</c> to run it at all, which <c>tamp</c> doesn't pass. Not <see cref="UnflaggedErrors"/>, which is about what the compiler found.
    /// </summary>
    public const int DoesNotStart = 7;

    /// <summary>Every code above: an exit with one of these means the tool ran and has said what it found.</summary>
    public static readonly int[] All = [Success, Usage, DirtyTree, UnflaggedErrors, NotVerified, Report, DoesNotStart];
}
