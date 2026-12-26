using System.Globalization;
using System.Text;
using Tamp.Migrate.Mapping;
using Tamp.Migrate.Report;
using Tamp.Migrate.Rewriting;
using Tamp.Migrate.Verify;

namespace Tamp.Migrate;

/// <summary>
/// <c>tamp-migrate nuke [--root &lt;dir&gt;] [--build-dir &lt;dir&gt;] [--dry-run] [--verify] [--verify-timeout &lt;s&gt;]
/// [--allow-dirty] [--package-major &lt;N&gt;] [--tamp-version &lt;v&gt;]</c>, also reached as <c>tamp migrate nuke …</c>.
/// Rewrites the NUKE build in place (review with <c>git diff</c>): its C# files, its build project, NUKE's
/// <c>&lt;Using&gt;</c> items in a <c>Directory.Build</c> file beside it, and <c>tamp init</c>'s bootstrap. Writes <c>tamp-migration.json</c> and <c>tamp-migration.md</c> to the root.
/// With <c>--verify</c> it then compiles the migrated build, reports the compiler errors no marker
/// accounts for, and starts a build that compiles with <c>--list</c>. Exit codes: <see cref="MigrateExitCodes"/>.
/// </summary>
internal static class Program
{
    internal const int ExitUsage = MigrateExitCodes.Usage;
    internal const int ExitDirtyTree = MigrateExitCodes.DirtyTree;

    // How many unflagged errors the console lists; the report has all of them.
    private const int UnflaggedShown = 15;

    /// <summary>How long <c>--verify</c>'s compile and start may take together unless <c>--verify-timeout</c> says otherwise.</summary>
    internal static readonly TimeSpan DefaultVerifyTimeout = TimeSpan.FromMinutes(15);

    public static int Main(string[] args) => Run(args, new DotnetBuildCompiler(), ProjectEvaluation.Of);

    /// <summary><see cref="Main"/>, with what starts a <c>dotnet</c> process handed in, so that a test starts none.</summary>
    /// <param name="args">The command line.</param>
    /// <param name="compiler">What <c>--verify</c> compiles with.</param>
    /// <param name="evaluate">Asks MSBuild what a build project compiles: (repository root, build project). Null asks nothing.</param>
    /// <param name="warned">Gets each warning that is printed.</param>
    internal static int Run(string[] args, IBuildCompiler compiler, Func<string, string, ProjectEvaluation>? evaluate = null, Action<string>? warned = null)
    {
        if (args.Length == 0 || args[0] is "--help" or "-h")
        {
            Usage(Console.Out);
            return args.Length == 0 ? ExitUsage : 0;
        }
        if (args[0] is "--version") return Version();
        if (args[0] != "nuke")
        {
            Console.Error.WriteLine($"tamp-migrate: unknown source '{args[0]}' (only 'nuke' is supported).");
            Usage(Console.Error);
            return ExitUsage;
        }

        var root = Directory.GetCurrentDirectory();
        var buildDir = "build";
        var dryRun = false;
        var allowDirty = false;
        var verify = false;
        var verifyTimeout = DefaultVerifyTimeout;
        int? major = null;
        string? tampVersion = null;
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--root" when i + 1 < args.Length: root = Path.GetFullPath(args[++i]); break;
                case "--build-dir" when i + 1 < args.Length: buildDir = args[++i].Replace('\\', '/').TrimEnd('/'); break;
                case "--package-major" when i + 1 < args.Length && int.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var n):
                    major = n;
                    i++;
                    break;
                case "--tamp-version" when i + 1 < args.Length: tampVersion = args[++i]; break;
                case "--dry-run": dryRun = true; break;
                case "--allow-dirty": allowDirty = true; break;
                case "--verify": verify = true; break;
                case "--help" or "-h":
                    Usage(Console.Out);
                    return MigrateExitCodes.Success;
                case "--version": return Version();
                case "--verify-timeout" when i + 1 < args.Length && int.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds > 0:
                    verifyTimeout = TimeSpan.FromSeconds(seconds);
                    i++;
                    break;
                default:
                    Console.Error.WriteLine($"tamp-migrate: unknown or incomplete option '{args[i]}'.");
                    Usage(Console.Error);
                    return ExitUsage;
            }
        }

        Console.WriteLine($"tamp-migrate {ToolVersion.Current} (preview): assisted, not automatic. Review every change with git diff.");

        // The physical path: the compiler reports files that way, so a root reached through a symbolic link (or
        // macOS's /var) has to be spelled the same or --verify would find no error in the build's own files.
        root = PhysicalPath.Of(root);
        var buildRoot = Path.Combine(root, buildDir);
        if (!Directory.Exists(buildRoot))
        {
            Console.Error.WriteLine($"tamp-migrate: no build directory at {buildRoot} (use --build-dir).");
            return ExitUsage;
        }

        // The rewrite is in place, and git is the undo: refuse to mix it into uncommitted work.
        if (!dryRun && !allowDirty && CleanTree.Problem(root) is { } problem)
        {
            Console.Error.WriteLine($"tamp-migrate: {problem}.");
            Console.Error.WriteLine("  The migration rewrites files in place and `git diff` is how you review and undo it.");
            Console.Error.WriteLine("  Commit or stash first, run with --dry-run to see the report only, or pass --allow-dirty.");
            return ExitDirtyTree;
        }

        // Before anything is rewritten: every run replaces the report, so one that can't be read would be lost.
        var recorded = ReportFile.Open(Path.Combine(root, ReportFile.Name));
        if (ReportWriter.Problem(root, recorded) is { } unusable)
        {
            Console.Error.WriteLine($"tamp-migrate: {unusable}.");
            return MigrateExitCodes.Report;
        }

        var files = SourceFiles(root, buildRoot, TextFile.Read, out var nowhere);
        var repositoryFiles = Directory.EnumerateFileSystemEntries(root, "*", SearchOption.TopDirectoryOnly)
            .Concat(Directory.EnumerateFiles(buildRoot, "*", SearchOption.TopDirectoryOnly))
            .Concat(Existing(Path.Combine(root, ".config")))
            .Concat(Existing(Path.Combine(root, ".nuke"), SearchOption.AllDirectories))
            .Concat(Existing(Path.Combine(root, ".github", "workflows")))
            .Select(f => Relative(root, f))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var options = new MigrationOptions(major, tampVersion, buildDir);
        var mapping = MigrationMapping.LoadEmbedded();
        // Asked only when the source is a NUKE build, and before anything is rewritten.
        var result = new NukeMigrator(mapping, options)
        {
            LinkedOut = path => LeadsOut(root, buildDir, path),
            LeadNowhere = nowhere,
            RootMarks = RootMarks(root, buildRoot),
            Evaluate = evaluate is null ? null : () => Verifier.FindProject(buildRoot, out var none) is { } project ? evaluate(root, project) : new ProjectEvaluation { Problem = none },
        }
            .Migrate(files, repositoryFiles, path => new FileInfo(Path.Combine(root, path)) is { Exists: true } file && !BuildInputs.LeadsNowhere(file) ? TextFile.Read(file.FullName) : null);

        var written = new List<string>();
        if (!dryRun && Rewrite(root, buildDir, result, written) is { } failed)
        {
            Console.Error.WriteLine($"tamp-migrate: {failed}. {Rewritten(written)} No report was written.");
            return MigrateExitCodes.Report;
        }

        // Every run rewrites the report, and a build that is already migrated has no NUKE graph left in its source.
        // Keep the one recorded while it was still NUKE's: the parity check compares Tamp's graph against it.
        result.Report.NukeGraph ??= recorded.Text is { } previous ? NukeTargetGraph.Read(previous) : null;

        // The rewrite is on disk, so its report goes there before anything else can go wrong: a compile that is
        // interrupted must not leave a migrated tree with no account of what was done to it.
        if (!WriteReports(root, result.Report, Rewritten(written)))
            return MigrateExitCodes.Report;

        // With --dry-run nothing was rewritten, so this compiles the build as it stands (a migrated one, re-checked).
        if (verify)
        {
            Console.WriteLine($"tamp-migrate: verify: compiling the build project under {buildDir}, and starting it with --list and --plan if it compiles ...");
            // Before the compile: an edit made while it runs is not in the result.
            var inputs = BuildInputs.Hash(root, buildDir);
            var takenAt = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            try
            {
                result.Report.Verify = Verifier.Run(root, buildDir, SourceFiles(root, buildRoot, TextFile.ReadAsCompiled, out _), compiler, mapping, verifyTimeout);
            }
#pragma warning disable CA1031 // whatever went wrong in verify, the migration itself is done and reported; say so and exit 5
            catch (Exception ex)
#pragma warning restore CA1031
            {
                result.Report.Verify = VerifyReport.NotCompiled(buildDir, [$"--verify failed before it had a result ({ex.GetType().Name})."]);
            }
            result.Report.Verify = result.Report.Verify with { InputsHash = inputs, TakenAt = takenAt };
            if (!WriteReports(root, result.Report, "That report is this run's, written before the compile. It has no verify result, and the one from this compile is lost: run it again."))
                return MigrateExitCodes.Report;
        }

        // Quartz.NET-style forks (Fallout): say so rather than report silence.
        // Not when re-checking with --dry-run --verify: there an already-migrated build is the expected input.
        if (result.AlreadyMigrated)
            Console.WriteLine($"tamp-migrate: the build under {buildDir} is already migrated: this run looked for markers that are left.");
        else if (!(dryRun && verify) && !result.Report.Sites.Any(x => x.RuleId is "boilerplate.base-class" or "boilerplate.usings"))
            Console.Error.WriteLine($"tamp-migrate: warning: no NukeBuild class and no Nuke.* usings under {buildDir}. "
                + "Is this a NUKE 8+ build? (Forks with their own namespaces, such as Fallout, aren't recognised.)");

        foreach (var notice in Notices(result.Report, dryRun)) Console.WriteLine($"tamp-migrate: {notice}");
        foreach (var warning in result.Warnings)
        {
            Console.Error.WriteLine($"tamp-migrate: warning: {warning}");
            warned?.Invoke(warning);
        }

        var s = result.Report.Summary;
        Console.WriteLine(
            $"tamp-migrate: {files.Count} C# file(s), {result.Report.ChangedFiles.Count} file(s) {(dryRun ? "would change" : "changed")}; "
            + $"{s.Applied} applied, {s.Assisted} assisted, {s.Manual} manual, {s.Unmapped} unmapped. See tamp-migration.md.");
        return result.Report.Verify is { } verified ? Announce(verified) : MigrateExitCodes.Success;
    }

    /// <summary>One line for each file changed that is neither the build's C# nor its project: a user need not expect those.</summary>
    internal static IEnumerable<string> Notices(MigrationReport report, bool dryRun) =>
        report.OtherChangedFiles.Select(o => $"{(dryRun ? "would also change" : "also changed")} {o.File}: {o.Change}.");

    // Puts the migrated build on disk. `written` gets each file as it is done; the result says which one failed, if one did.
    // The one place that writes, apart from the two reports (ReportWriter has the same check): whatever the migration made of
    // a file, it isn't touched when its real path is somewhere else.
    internal static string? Rewrite(string root, string buildDir, MigrationResult result, List<string> written)
    {
        var steps = result.Files.Where(f => result.Report.ChangedFiles.Contains(f.Path)).Select(f => (f.Path, Do: (Action<string>)(target => TextFile.Replace(target, f.Text))))
            .Concat(result.Deleted.Select(gone => (Path: gone, Do: (Action<string>)File.Delete)))
            .Concat(result.Generated.Select(g => (g.Path, Do: (Action<string>)(target =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if (File.Exists(target)) TextFile.Replace(target, g.Text);
                else File.WriteAllText(target, g.Text, Utf8);
                if (g.Executable && !OperatingSystem.IsWindows())
                    File.SetUnixFileMode(target, File.GetUnixFileMode(target) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
            })))).ToList();
        // Before the first one: a run that stops here has changed nothing.
        if (steps.Find(s => LeadsOut(root, buildDir, s.Path)).Path is { } outside)
            return $"{outside} is reached through a link and is not in {(IsInBuild(root, buildDir, outside) ? "the build directory" : "the repository")}, so nothing was written";
        if (Unwritable(root, steps.Select(s => s.Path)) is { } blocked) return blocked;
        foreach (var (path, step) in steps)
        {
            try { step(Path.Combine(root, path)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return $"{path} could not be written ({ex.GetType().Name})"; }
            written.Add(path);
        }
        return null;
    }

    // Why the files can't all be written; null when they can. Each is opened as it will be for the change, and nothing is
    // written to it. For one that is to be made or deleted, its directory has to take a file.
    private static string? Unwritable(string root, IEnumerable<string> paths)
    {
        var blocked = new List<string>();
        foreach (var path in paths)
        {
            var target = Path.Combine(root, path);
            try
            {
                if (File.Exists(target))
                {
                    using var file = new FileStream(target, FileMode.Open, FileAccess.Write, FileShare.Read);
                }
                else
                {
                    var directory = Path.GetDirectoryName(target)!;
                    while (!Directory.Exists(directory))
                    {
                        if (File.Exists(directory)) throw new IOException();
                        directory = Path.GetDirectoryName(directory)!;
                    }
                    using var probe = new FileStream(ReportWriter.Temporary(Path.Combine(directory, ReportFile.Name)), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                blocked.Add($"{path} ({(!File.Exists(target) ? "its directory can't take a file" : new FileInfo(target).IsReadOnly ? "it is read-only"
                    : ex is UnauthorizedAccessException ? "this account may not write it" : "another program has it open")})");
            }
        }
        return blocked.Count == 0 ? null : $"the migration has to change what can't be written: {string.Join(", ", blocked)}";
    }

    /// <summary>
    /// A link takes a file out of where its path says it is: out of the build directory, or for a file beside that (the
    /// bootstrap) out of the repository. Such a file is read and never written.
    /// </summary>
    private static bool LeadsOut(string root, string buildDir, string path) =>
        !PhysicalPath.IsIn(PhysicalPath.Of(IsInBuild(root, buildDir, path) ? Path.Combine(root, buildDir) : root), Path.Combine(root, path));

    private static bool IsInBuild(string root, string buildDir, string path) => BuildInputs.IsUnder(Path.GetFullPath(buildDir, root), Path.GetFullPath(path, root));

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    internal static string Rewritten(List<string> written) => written.Count == 0
        ? "No file of the build was changed."
        : $"These files had already been changed: {string.Join(", ", written)}. Undo them with git, clear the problem and run again.";

    // `otherwise` is what else there is to know when the report could not be written.
    private static bool WriteReports(string root, MigrationReport report, string otherwise)
    {
        try
        {
            ReportWriter.Write(root, report);
            return true;
        }
        catch (IOException ex)
        {
            Console.Error.WriteLine($"tamp-migrate: {ex.Message}. {otherwise}");
            return false;
        }
    }

    // The verify result on the console, and the exit code it stands for.
    private static int Announce(VerifyReport v)
    {
        switch (v.Status)
        {
            case VerifyStatus.Clean:
                Console.WriteLine(v.Start?.NotChecked is { } open
                    ? $"tamp-migrate: verify: {v.Project} compiles and lists its targets (--list). No compiler errors. Not all was checked: {open}"
                    : $"tamp-migrate: verify: {v.Project} compiles and starts (--list, and --plan, which also fills in its injected members). No compiler errors. No target was run.");
                break;
            case VerifyStatus.DoesNotStart:
                Console.Error.WriteLine($"tamp-migrate: verify: {v.Project} compiles, but it does not start ({(v.Start?.RunWith is { } with ? $"it lists its targets, and run with {with}, as with any target, it failed" : "run with --list, it failed")}):");
                Console.Error.WriteLine($"  {v.Start?.Why}");
                break;
            case VerifyStatus.StartNotVerified:
                Console.Error.WriteLine($"tamp-migrate: verify: {v.Project} compiles, but it is not known whether it starts (this is not a pass):");
                Console.Error.WriteLine($"  {v.Start?.Why}");
                break;
            case VerifyStatus.NotCompiled:
                Console.Error.WriteLine($"tamp-migrate: verify: {v.Project} could not be compiled, so no error was counted (this is not a pass):");
                foreach (var why in v.BuildErrors) Console.Error.WriteLine($"  {why}");
                break;
            default:
                Console.WriteLine(
                    $"tamp-migrate: verify: {v.Project}: {v.Errors} compiler error(s): {v.UnderMarker} under a marker, "
                    + $"{v.AtDeclaration} at a flagged declaration, {v.Unflagged} unflagged.");
                if (!v.Complete)
                    Console.Error.WriteLine("tamp-migrate: verify: the compiler stopped early, so this list is partial and more errors can follow."
                        + (v.Status == VerifyStatus.Incomplete ? " Not verified (this is not a pass): fix these and run it again." : ""));
                if (v.GeneratedSources > 0 && !v.GeneratedSourcesIncluded)
                    Console.Error.WriteLine("tamp-migrate: verify: the build uses source generators whose output could not be compiled in; "
                        + "the list may include errors that generated code resolves.");
                var unflagged = v.Diagnostics.Where(d => d.FlaggedBy is null).ToList();
                foreach (var d in unflagged.Take(UnflaggedShown))
                    Console.Error.WriteLine($"  unflagged: {(d.File is null ? "" : $"{d.File}({d.Line},{d.Column}): ")}{d.Id}: {d.Message}");
                if (unflagged.Count > UnflaggedShown)
                    Console.Error.WriteLine($"  ... and {unflagged.Count - UnflaggedShown} more in tamp-migration.md.");
                break;
        }
        return v.ExitCode;
    }

    private static int Version()
    {
        Console.WriteLine($"tamp-migrate {ToolVersion.Current} (preview)");
        return MigrateExitCodes.Success;
    }

    // The build's C# files as they are on disk, the project's bin/ and obj/ aside, and the links that lead nowhere. Paths
    // relative to the root.
    private static List<SourceFile> SourceFiles(string root, string buildRoot, Func<string, string> read, out List<string> nowhere)
    {
        var files = BuildInputs.Files(buildRoot, out var links);
        nowhere = links.Select(l => Relative(root, l)).Order(StringComparer.Ordinal).ToList();
        return files.Where(f => Path.GetExtension(f).Equals(".cs", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f, StringComparer.Ordinal)
            .Select(f => new SourceFile(Relative(root, f), read(f)))
            .ToList();
    }

    private static IEnumerable<string> Existing(string dir, SearchOption option = SearchOption.TopDirectoryOnly) =>
        Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "*", option) : [];

    // What marks NUKE's or Tamp's root directory, in the build's folder and all above it, found the way they find it. A folder that
    // can't be listed has nothing to say.
    private static List<string> RootMarks(string root, string buildRoot)
    {
        var marks = new List<string>();
        for (var dir = new DirectoryInfo(Path.GetFullPath(buildRoot)); dir is not null; dir = dir.Parent)
        {
            // NUKE leaves out the user's own folder: the .nuke there is for its settings.
            var isHome = dir.FullName == Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            marks.AddRange(new[] { ".git", isHome ? "" : ".nuke" }.Where(n => n.Length > 0).Select(n => Path.Combine(dir.FullName, n)).Where(Path.Exists));
            if (Directory.Exists(Path.Combine(dir.FullName, ".tamp"))) marks.Add(Path.Combine(dir.FullName, ".tamp"));
            try { marks.AddRange(dir.GetFiles("*.sln").Concat(dir.GetFiles("*.slnx")).Select(f => f.FullName)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* nor can Tamp list it */ }
        }
        return marks.Select(m => Relative(root, m)).Distinct(StringComparer.Ordinal).ToList();
    }

    private static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');

    private static void Usage(TextWriter w)
    {
        w.WriteLine("tamp migrate nuke [--root <dir>] [--build-dir <dir>] [--dry-run] [--verify] [--verify-timeout <s>] [--allow-dirty] [--package-major <N>] [--tamp-version <v>]");
        w.WriteLine();
        w.WriteLine("  Preview. Rewrites a NUKE build to Tamp in place: its C# files, its build project, NUKE's <Using>");
        w.WriteLine("  items in a Directory.Build.props or .targets in the build directory, and the tamp init bootstrap");
        w.WriteLine("  (tamp.sh, tamp.cmd, the dotnet-tamp entry in .config/dotnet-tools.json). NUKE's package versions in a");
        w.WriteLine("  Directory.Packages.props in the build directory become Tamp's. A Directory.Build or Directory.Packages");
        w.WriteLine("  file above the build directory is not changed. Auto-tier mappings are applied; every other recognised");
        w.WriteLine("  site gets a // TAMP-MIGRATE(<id>) marker. Writes tamp-migration.json and tamp-migration.md to the root.");
        w.WriteLine();
        w.WriteLine("  --root           repository root (default: current directory)");
        w.WriteLine("  --build-dir      the NUKE build project's directory, relative to the root (default: build)");
        w.WriteLine("  --dry-run        report only; change no files");
        w.WriteLine("  --verify         then compile the migrated build project (dotnet build; restores its packages) and add");
        w.WriteLine("                   the compiler errors to the report, each tied to the marker that accounts for it.");
        w.WriteLine("                   Errors with no marker behind them are reported as unflagged. With --dry-run it");
        w.WriteLine("                   compiles the build as it stands: use that to re-check a build already migrated.");
        w.WriteLine("                   A build that compiles is then run with --list and with --plan, which run no target but do");
        w.WriteLine("                   run the build class's constructor and field initializers and fill in its injected members");
        w.WriteLine("                   ([NuGetPackage] installs its tool).");
        w.WriteLine("  --verify-timeout how long all of that may take, in seconds (default 900); past it the build is stopped");
        w.WriteLine("  --allow-dirty    run even if the git working tree has uncommitted changes");
        w.WriteLine("  --package-major  major for versioned wrappers, e.g. 8 for Tamp.NetCli.V8 (default: newest)");
        w.WriteLine("  --tamp-version   version for the Tamp package references (default: this tool's version)");
        w.WriteLine("  --help, -h       print this and exit");
        w.WriteLine("  --version        print this tool's version and exit");
        w.WriteLine();
        w.WriteLine("  Exit codes: 0 done (with --verify: compiled, no unflagged error, and it starts if it has no error),");
        w.WriteLine("  2 usage, 3 uncommitted changes,");
        w.WriteLine("  4 --verify found unflagged compiler errors, 5 --verify could not verify the build: it did not");
        w.WriteLine("  compile at all (no project, a failed restore, the time limit), the compiler stopped early");
        w.WriteLine("  (a syntax error) and its partial error list has no unflagged error in it, it compiles and was");
        w.WriteLine("  not started or did not finish starting in time, or the output of one of these steps could not be");
        w.WriteLine("  read to the end. 5 is not a pass.");
        w.WriteLine("  6 a report file at the root can't be read or replaced, or a file the migration has to change can't be");
        w.WriteLine("  written (read-only, open elsewhere). Checked before anything is changed.");
        w.WriteLine("  7 --verify: the build compiles and does not start, or it lists its targets and stops before any of");
        w.WriteLine("  them because Tamp can't tell which solution its [Solution] is. The report has the exception.");
    }
}

/// <summary>Is the repository a git working tree with nothing uncommitted? (The migration's undo is <c>git diff</c>.)</summary>
internal static class CleanTree
{
    /// <returns>Null when the tree is clean; otherwise why the migration should not run.</returns>
    // The strict resolver (#133): never a git planted in the repository being migrated.
    public static string? Problem(string root) => Problem(root, ExecutableLocator.Current.Resolve("git", root));

    /// <param name="root">The repository root.</param>
    /// <param name="git">The resolved git executable; null when there is none.</param>
    /// <param name="run">Runs it: executable, arguments, working directory, time limit.</param>
    internal static string? Problem(string root, string? git, Func<string, IReadOnlyList<string>, string, TimeSpan, DotnetBuildCompiler.Finished>? run = null)
    {
        if (git is null) return "git wasn't found on PATH, so a clean working tree can't be confirmed";

        try
        {
            var status = (run ?? DotnetBuildCompiler.Run)(git, ["status", "--porcelain", "--untracked-files=normal"], root, TimeSpan.FromSeconds(30));
            if (status.TimedOut) return "git status timed out, so a clean working tree can't be confirmed";
            if (status.OutputIncomplete) return $"git status {status.CutOff}, so a clean working tree can't be confirmed";
            if (status.ExitCode != 0) return $"{root} isn't a git working tree ({status.StandardError.Trim()})";
            // This tool's own report files don't count: re-running after a migration is normal.
            var changed = status.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Count(l => !ReportWriter.IsTemporary(l.TrimEnd('\r', '"'))
                         && !l.TrimEnd('\r').EndsWith("tamp-migration.json", StringComparison.Ordinal)
                         && !l.TrimEnd('\r').EndsWith("tamp-migration.md", StringComparison.Ordinal));
            return changed == 0 ? null : $"the working tree has {changed} uncommitted change(s)";
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return $"git couldn't be run ({ex.Message})";
        }
    }
}
