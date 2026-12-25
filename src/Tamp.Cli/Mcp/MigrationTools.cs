using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tamp.Migrate;
using Tamp.Migrate.Report;
using Tamp.Migrate.Verify;

namespace Tamp.Cli.Mcp;

/// <summary>
/// Runs <c>tamp migrate …</c> on behalf of the MCP tools and hands back what it printed. The real
/// implementation is <see cref="MigrateForwarder.Capture"/>; tests inject a fake.
/// </summary>
internal interface IMigrateInvoker
{
    MigrateRun Run(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken cancel = default);
}

/// <summary>Real <see cref="IMigrateInvoker"/>: the separate Tamp.Migrate tool, through <c>dotnet tool execute</c>.</summary>
internal sealed class ForwardingMigrateInvoker : IMigrateInvoker
{
    public MigrateRun Run(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken cancel = default) => MigrateForwarder.Capture(args, timeout, cancel);
}

/// <summary>Where the migration tools work: the repository root and the build project's directory under it.</summary>
/// <param name="Root">The repository root (absolute): where <c>tamp-migration.json</c> is.</param>
/// <param name="BuildDirectory">The build project's directory, relative to <paramref name="Root"/>, with forward slashes.</param>
/// <param name="Project">The build project itself (absolute): what <c>list_targets</c> runs.</param>
internal sealed record MigrationWorkspace(string Root, string BuildDirectory, string Project)
{
    /// <summary>From the build project <c>tamp mcp</c> located: <c>&lt;root&gt;/build/Build.csproj</c>, <c>&lt;root&gt;/.tamp/build/…</c>.</summary>
    /// <remarks>
    /// The root is the physical one, as <c>tamp migrate</c> takes it: through a link above the repository (macOS's
    /// <c>/var</c>, say) a restore loses references to other projects (<see cref="ResolvedPackages"/>).
    /// </remarks>
    public static MigrationWorkspace For(string buildProject)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(buildProject))!;
        var root = Path.GetDirectoryName(directory) ?? directory;
        // `.tamp/build` is the one conventional build folder that is two levels down (BuildProjectLocator).
        if (Path.GetFileName(root) == ".tamp" && Path.GetDirectoryName(root) is { } above) root = above;
        var build = Path.GetRelativePath(root, directory);
        root = PhysicalPath.Of(root);
        return new MigrationWorkspace(root, build.Replace('\\', '/'), Path.Combine(root, build, Path.GetFileName(buildProject)));
    }
}

/// <summary>
/// The two <c>tamp mcp</c> tools of the NUKE-to-Tamp migration loop (ADR 0021 design point 4, tamp-build/tamp#199):
/// <c>compile_diagnostics</c> and <c>migration_status</c>. Like <see cref="TampMcpTools"/> this is the logic, with
/// no MCP SDK types, so it is tested with fakes.
/// <para>
/// Tamp.Cli references neither Tamp.Migrate nor Roslyn, so nothing here parses C# or attributes an error. The
/// compile and the attribution are the Tamp.Migrate tool's (<c>tamp migrate nuke --dry-run --verify</c>); this
/// reads what it wrote, through the two contract files linked from Tamp.Migrate.
/// </para>
/// <para>
/// What a build printed is not passed on: what is returned of its messages is decided by where they come from
/// (<see cref="SafeOutput"/>). Of Tamp.Migrate, when it gave no result, its own messages on standard error are; when it could not be
/// fetched, a few lines of the <c>dotnet</c> command's, with addresses cut to their host.
/// </para>
/// </summary>
internal sealed class MigrationTools
{
    /// <summary>
    /// <c>compile_diagnostics</c> has no verdict on the build at all: the check itself did not run to its end. Not a
    /// <see cref="VerifyStatus"/>, which all say something about a build.
    /// </summary>
    internal const string NotRunStatus = "not-run";

    internal const string MarkerPrefix = "TAMP-MIGRATE(";

    internal const int DefaultMaxDiagnostics = 50;
    internal const int DefaultMaxMarkers = 100;
    internal const int DefaultTimeoutSeconds = 300;

    // Around the compile's own limit: fetching the tool, reading the source, writing the report.
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(120);

    private const int MaxListed = 1000;
    private const int MaxBuildErrors = 20;
    private const int MaxTextLength = 400;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly MigrationWorkspace _where;
    private readonly IBuildInvoker _build;
    private readonly IMigrateInvoker _migrate;

    public MigrationTools(MigrationWorkspace where, IBuildInvoker build, IMigrateInvoker migrate)
    {
        _where = where ?? throw new ArgumentNullException(nameof(where));
        _build = build ?? throw new ArgumentNullException(nameof(build));
        _migrate = migrate ?? throw new ArgumentNullException(nameof(migrate));
    }

    // ------------------------------------------------------------------ compile_diagnostics

    /// <summary>
    /// Compile the build as it stands (<c>tamp migrate nuke --dry-run --verify</c>) and return its compiler
    /// errors, each with the marker that accounts for it or none, and for a build that compiles, whether it starts.
    /// Exit codes 4 (unflagged errors), 5 (could not be verified) and 7 (does not start) are results, reported as a status; a run that produced no verify result at all is
    /// <c>not-run</c> with the reason, which says nothing about the build.
    /// </summary>
    /// <param name="unflaggedOnly">Return only the errors no marker accounts for. The counts still cover all of them.</param>
    /// <param name="maxDiagnostics">The most errors to return; the rest are counted, and <c>truncated</c> says so.</param>
    /// <param name="timeoutSeconds">How long the compile may take before it is stopped and reported as not verified.</param>
    /// <param name="cancel">The answer is not needed any more: stop the process.</param>
    public string CompileDiagnostics(bool unflaggedOnly = false, int maxDiagnostics = DefaultMaxDiagnostics, int timeoutSeconds = DefaultTimeoutSeconds, CancellationToken cancel = default)
    {
        var limit = Math.Clamp(timeoutSeconds, 10, 3600);
        var seconds = limit.ToString(CultureInfo.InvariantCulture);
        string[] args = ["nuke", "--dry-run", "--verify", "--verify-timeout", seconds, "--root", _where.Root, "--build-dir", _where.BuildDirectory];

        var run = _migrate.Run(args, TimeSpan.FromSeconds(limit) + Grace, cancel);

        if (run.StartFailure is { } why)
            return NotRun(unflaggedOnly, $"tamp migrate could not be started, so nothing was compiled: {why}");
        if (run.Stopped)
            return NotRun(unflaggedOnly, "The request was cancelled, or the server is stopping: tamp migrate was stopped. Nothing was verified: this is not a pass.");
        if (run.TimedOut)
            return NotRun(unflaggedOnly,
                $"tamp migrate did not finish within {seconds} s (plus {Grace.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s to fetch the tool and write the report) and was stopped. "
                + "Nothing was verified: this is not a pass. Raise timeoutSeconds.");
        if (run.OutputIncomplete)
            return NotRun(unflaggedOnly,
                $"tamp migrate ended with exit code {run.ExitCode}, but {MigrateRun.IncompleteOutput} "
                + "Nothing is reported from such a run: this is not a pass. Run compile_diagnostics again.");
        if (MigrateForwarder.DispatchFailed(run.ExitCode))
            return NotRun(unflaggedOnly,
                Started(run)
                ? $"The {MigrateForwarder.PackageId} tool crashed (exit code {run.ExitCode}), so there is no result. This says nothing about the build." + Said(run.Stderr, ofTheTool: true)
                : $"The {MigrateForwarder.PackageId} tool could not be fetched or started (`dotnet tool execute {MigrateForwarder.PackageId}@{MigrateForwarder.PackageVersion}` exited {run.ExitCode}), "
                  + "so nothing was compiled. It needs the .NET 10 SDK and that package on a NuGet feed. Run that command to see what it says." + Said(run.Stderr));
        if (run.ExitCode == MigrateExitCodes.Usage && run.Stderr.Contains("unknown or incomplete option '--verify", StringComparison.Ordinal))
            return NotRun(unflaggedOnly,
                $"The published {MigrateForwarder.PackageId} {MigrateForwarder.PackageVersion} that was fetched is older than this tamp ({MigrateForwarder.CliVersion}): "
                + "it has no --verify, so nothing was compiled. Update tamp to a released version whose Tamp.Migrate has it.");
        if (run.ExitCode is MigrateExitCodes.Usage or MigrateExitCodes.DirtyTree or MigrateExitCodes.Report)
            return NotRun(unflaggedOnly, $"tamp migrate refused the run (exit code {run.ExitCode}), so nothing was compiled." + Said(run.Stderr, ofTheTool: true));

        // Exit 0, 4, 5 or 7: the tool ran --verify and wrote its result into the report. Read it from there.
        var report = OpenReport();
        if (report.Problem is { } unreadable)
            return NotRun(unflaggedOnly, $"tamp migrate ran (exit code {run.ExitCode}) but {ReportFile.Name} can't be read: {unreadable}.");
        if ((report.Text is { } text ? VerifyReport.Read(text) : null) is not { } verify)
            return NotRun(unflaggedOnly, $"tamp migrate ran (exit code {run.ExitCode}) but {ReportFile.Name} has no verify section, so there is no result to report.");
        // The exit code follows from the status. If they disagree, the report on disk is not this run's.
        if (verify.ExitCode != run.ExitCode)
            return NotRun(unflaggedOnly,
                $"tamp migrate exited {run.ExitCode}, which does not match the verify status '{verify.Status}' in {ReportFile.Name}. "
                + "The report was not written by this run, so its result is not reported.");

        return JsonSerializer.Serialize(Diagnostics(verify, unflaggedOnly, Math.Clamp(maxDiagnostics, 0, MaxListed)), Json);
    }

    private static CompileDiagnosticsResult Diagnostics(VerifyReport v, bool unflaggedOnly, int max)
    {
        // Unflagged first: they are the contract metric, and what is cut by `max` should be the errors already accounted for.
        var selected = v.Diagnostics.Where(d => !unflaggedOnly || d.FlaggedBy is null).OrderBy(d => d.FlaggedBy is null ? 0 : 1).ToList();
        var returned = selected.Take(max).Select(d => new DiagnosticItem(
            Located(d.File), d.Line, d.Column, d.EndLine, d.EndColumn, d.Id, d.Message,
            d.FlaggedBy is { } by ? new FlaggedByItem(by.Via, by.RuleId, Located(by.File)!, by.Line) : null)).ToList();
        var generated = v.GeneratedSources > 0;
        var start = v.Start is { } s ? new StartItem(s.Outcome, s.RunWith, s.ExitCode, s.ExceptionType, Shortened(s.Message), Shortened(s.Reason), Shortened(s.NotChecked)) : null;

        return new CompileDiagnosticsResult
        {
            Status = v.Status,
            Project = v.Project,
            Complete = v.Complete,
            Errors = v.Errors,
            UnderMarker = v.UnderMarker,
            AtDeclaration = v.AtDeclaration,
            Unflagged = v.Unflagged,
            NotVerified = v.Status switch
            {
                VerifyStatus.Clean or VerifyStatus.Flagged or VerifyStatus.Unflagged or VerifyStatus.DoesNotStart => null,
                VerifyStatus.StartNotVerified => "The build compiles, but it is not known whether it starts. This is not a pass: see start.reason.",
                VerifyStatus.Incomplete =>
                    "The compiler stopped before its later stages (it does on a syntax error), so this list is partial. No error in it is unflagged, "
                    + "but the ones not reported yet may be. This is not a pass: fix these and run compile_diagnostics again.",
                VerifyStatus.NotCompiled => "The build never reached the compiler, or what came of it could not be read, so no error was counted. This is not a pass: see buildErrors.",
                _ => $"The report's verify status '{v.Status}' is not one this version of tamp knows. It is treated as not verified.",
            },
            BuildErrors = v.Status == VerifyStatus.NotCompiled ? Capped(v.BuildErrors) : null,
            Start = start,
            GeneratedSources = generated ? v.GeneratedSources : null,
            GeneratedSourcesIncluded = generated ? v.GeneratedSourcesIncluded : null,
            Diagnostics = returned,
            Returned = returned.Count,
            Truncated = returned.Count < selected.Count,
            UnflaggedOnly = unflaggedOnly,
        };
    }

    // No verify result at all: nothing is known about the build.
    private static string NotRun(bool unflaggedOnly, string why) => JsonSerializer.Serialize(new CompileDiagnosticsResult
    {
        Status = NotRunStatus,
        Complete = false,
        NotVerified = why,
        UnflaggedOnly = unflaggedOnly,
    }, Json);

    // A report from an earlier version can name a file outside the repository by its path on this machine.
    private static string? Located(string? file) =>
        file is not null && Path.IsPathRooted(file) ? VerifyReport.Outside : file;

    // The tool's first line on standard output is its own banner: with it, the tool ran, and an exit code that is
    // none of its own is a crash. Without it only `dotnet` ran, which exits 1 when it can't get the package.
    private static bool Started(MigrateRun run) =>
        run.ExitCode != 1 || run.Stdout.Split('\n').Any(l => l.StartsWith("tamp-migrate ", StringComparison.Ordinal));

    private static List<string> Capped(IReadOnlyList<string> lines)
    {
        var kept = lines.Take(MaxBuildErrors).Select(Short).ToList();
        if (lines.Count > MaxBuildErrors) kept.Add($"… and {lines.Count - MaxBuildErrors} more in tamp-migration.md.");
        return kept;
    }

    // Why a run produced no result, from its standard error. The tool's own lines are its own words. Of anything else (what
    // `dotnet` says when it can't get the tool, an unhandled exception) only which error it was: the text can name package
    // sources and paths on this machine.
    private static string Said(string stderr, bool ofTheTool = false)
    {
        var said = stderr.Split('\n').Select(l => l.Trim()).ToList();
        var thrown = said.Select(l => Thrown.Match(l)).FirstOrDefault(m => m.Success);
        var lines = thrown is not null ? [$"Unhandled exception: {thrown.Groups["type"].Value}"]
            : ofTheTool ? said.Where(l => l.StartsWith("tamp-migrate: ", StringComparison.Ordinal)).TakeLast(8).Select(Short).ToList()
            : SafeOutput.FailuresIn(stderr, ".").Select(f => $"{SafeOutput.ShownId(f.Id)}: {SafeOutput.Explain(f, [])[0]}").Distinct(StringComparer.Ordinal).Take(8).ToList();
        return lines.Count == 0 ? "" : " It said: " + string.Join(" | ", lines);
    }

    private static readonly System.Text.RegularExpressions.Regex Thrown = new(@"^Unhandled exception[.:]\s+(?<type>[A-Za-z_][\w.]*)",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    private static string? Shortened(string? text) => text is null ? null : Short(text);

    private static string Short(string text) => text.Length <= MaxTextLength ? text : text[..MaxTextLength] + "…";

    // ------------------------------------------------------------------ migration_status

    /// <summary>
    /// Where the migration stands: the markers still in the source, the last verify result in the report, and
    /// the graph-parity diff (the NUKE graph the report recorded against Tamp's current graph).
    /// </summary>
    /// <param name="maxMarkers">The most markers to list; all of them are counted.</param>
    /// <param name="cancel">The answer is not needed any more: stop the process.</param>
    public string MigrationStatus(int maxMarkers = DefaultMaxMarkers, CancellationToken cancel = default)
    {
        var report = OpenReport();
        var markers = BuildFiles().SelectMany(Markers).ToList();
        var listed = markers.Take(Math.Clamp(maxMarkers, 0, MaxListed)).ToList();
        return JsonSerializer.Serialize(new MigrationStatusResult
        {
            Report = new ReportInfo(ReportFile.Name, report.Exists, report.Problem),
            Markers = new MarkersInfo(
                markers.Count,
                markers.GroupBy(m => m.RuleId, StringComparer.Ordinal)
                    .Select(g => new RuleCount(g.Key, g.Count()))
                    .OrderByDescending(r => r.Count).ThenBy(r => r.RuleId, StringComparer.Ordinal).ToList(),
                listed,
                listed.Count < markers.Count),
            Verify = LastVerify(report),
            Parity = Parity(report, cancel),
        }, Json);
    }

    // Whether the result is of the build as it is now is a question of content: BuildInputs.Hash.
    private VerifyInfo LastVerify(ReportFile report)
    {
        if (!report.Exists)
            return new VerifyInfo { Status = "none", Note = $"There is no {ReportFile.Name} at the repository root, so no verify result. Run compile_diagnostics." };
        if (report.Text is null)
            return new VerifyInfo { Status = "unreadable", Note = $"{ReportFile.Name} is there but can't be read ({report.Problem}), so a verify result in it can't either. Repair the file first: compile_diagnostics will not overwrite it." };
        if (VerifyReport.Read(report.Text) is not { } v)
            return new VerifyInfo { Status = "none", Note = $"{ReportFile.Name} has no verify result: the last run did not verify. Run compile_diagnostics." };

        var now = v.InputsHash is null ? null : BuildInputs.Hash(_where.Root, _where.BuildDirectory);
        // "current" only when nothing the compile read is outside the hash.
        var freshness = now is null ? "unknown" : now != v.InputsHash ? "stale" : v.InputsNotHashed is { Count: 0 } ? "current" : "unknown";
        return new VerifyInfo
        {
            Status = v.Status,
            Unflagged = v.Unflagged,
            Errors = v.Errors,
            TakenAt = v.TakenAt,
            Freshness = freshness,
            Note = freshness switch
            {
                "stale" => "The build's files are not the ones this result was taken from, so the counts are those of another build. Run compile_diagnostics for the current ones.",
                "unknown" when now is not null && v.InputsNotHashed is { Count: > 0 } others =>
                    $"It can't be told whether this result is of the build as it is now: the build also reads files that are not checked for changes ({string.Join(", ", others.Take(5))}{(others.Count > 5 ? ", …" : "")}). Run compile_diagnostics again.",
                "unknown" => "It can't be told whether this result is of the build as it is now. Run compile_diagnostics again.",
                _ when v.Status is VerifyStatus.DoesNotStart => Short($"The build compiles, but it does not start: {v.Start?.Why}"),
                _ when v.Status is VerifyStatus.StartNotVerified => Short($"The build compiles, but it is not known whether it starts: {v.Start?.Why}"),
                _ when v.Start?.NotChecked is { } open => Short($"The build compiles and lists its targets. Not all was checked: {open}"),
                _ => v.ExitCode == MigrateExitCodes.NotVerified
                    ? "That run could not verify the build (the build did not compile at all, or the error list is partial): the unflagged count is not a result."
                    : null,
            },
        };
    }

    private ParityInfo Parity(ReportFile report, CancellationToken cancel)
    {
        if (!report.Exists)
            return ParityInfo.Unavailable($"There is no {ReportFile.Name} at the repository root, so there is no recorded NUKE target graph to compare against.");
        if (report.Text is null)
            return ParityInfo.Unavailable($"{ReportFile.Name} is there but can't be read ({report.Problem}), so the NUKE target graph in it can't be compared. Repair it; don't delete it, it may be the only record.");
        if (NukeTargetGraph.Read(report.Text) is not { } nuke)
            return ParityInfo.Unavailable(
                $"{ReportFile.Name} records no NUKE target graph (nukeGraph): it was written by a Tamp.Migrate that did not record one, or from a build that was not NUKE's. "
                + "The graph can only be read from the NUKE source: run `tamp migrate nuke --dry-run` on the commit before the migration and keep that report's nukeGraph.");

        // The same catalog list_targets returns, from a build that was shown to be Tamp's (BuildGuard; NUKE would run its
        // default target). Only the graph parsed out of it is used: none of the build's output is passed on.
        var (exit, stdout, stderr) = _build.Run(["--list", "--all", "--format", "json"], cancel);
        if (exit == BuildProjectInvoker.NotRun) return ParityInfo.Unavailable("There is no Tamp graph to compare with: " + stderr) with { NukeTargets = nuke.Targets.Count };
        if (TampTargetGraph.ReadCatalog(stdout) is not { } tamp)
            return ParityInfo.Unavailable(
                $"Tamp's target graph could not be read: the build ran but did not list its targets (exit code {exit.ToString(CultureInfo.InvariantCulture)}).") with { NukeTargets = nuke.Targets.Count };

        var parity = GraphParity.Compare(nuke, tamp);
        return new ParityInfo
        {
            Status = parity.Status,
            NukeTargets = parity.NukeTargets,
            TampTargets = parity.TampTargets,
            NukeDefaultTargets = nuke.DefaultTargetsFrom is null ? null : nuke.DefaultTargets,
            NukeDefaultTargetsFrom = nuke.DefaultTargetsFrom,
            Differences = parity.Differences
                .Select(d => new DifferenceItem(d.Target, d.Kind, d.Edges?.Select(e => new EdgeItem(e.Edge, e.MissingInTamp, e.ExtraInTamp)).ToList()))
                .ToList(),
            Caveats = parity.Caveats,
        };
    }

    // ------------------------------------------------------------------ the source as it is now

    private ReportFile OpenReport() => ReportFile.Open(Path.Combine(_where.Root, ReportFile.Name));

    private sealed record BuildFile(string Path, string FullPath);

    // The build's C# files and its project file(s), what it builds aside: where a marker can be. Paths relative to the root.
    private List<BuildFile> BuildFiles()
    {
        var buildRoot = Path.Combine(_where.Root, _where.BuildDirectory);
        if (!Directory.Exists(buildRoot)) return [];
        try
        {
            return BuildInputs.Files(buildRoot)
                .Where(f => Path.GetExtension(f) is ".cs" or ".csproj")
                .Select(f => (Full: f, Relative: Path.GetRelativePath(_where.Root, f).Replace('\\', '/')))
                .OrderBy(f => f.Relative, StringComparer.Ordinal)
                .Select(f => new BuildFile(f.Relative, f.Full))
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    // `// TAMP-MIGRATE(rule-id): text` in C#, `<!-- TAMP-MIGRATE(rule-id): text -->` in the build project. A scan
    // of the text: no parser, so a marker in a disabled #if region counts, and so would one inside a string.
    // The report's own lists (sites with a marker, carriedMarkers) are what one run saw. They are not read here:
    // a marker resolved since would still be on them, and one in a disabled region is on neither.
    private static IEnumerable<MarkerItem> Markers(BuildFile file)
    {
        string[] lines;
        try { lines = File.ReadAllLines(file.FullPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { yield break; }

        var csharp = file.Path.EndsWith(".cs", StringComparison.Ordinal);
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var at = line.IndexOf(MarkerPrefix, StringComparison.Ordinal);
            if (at < 0) continue;
            var opener = csharp ? "//" : "<!--";
            if (line.AsSpan(0, at).IndexOf(opener, StringComparison.Ordinal) < 0) continue;

            var idStart = at + MarkerPrefix.Length;
            var close = line.IndexOf(')', idStart);
            if (close <= idStart) continue;
            var id = line[idStart..close];
            if (id.Any(char.IsWhiteSpace)) continue;

            var text = line[(close + 1)..].Trim();
            if (text.StartsWith(':')) text = text[1..].Trim();
            if (!csharp && text.EndsWith("-->", StringComparison.Ordinal)) text = text[..^3].Trim();
            yield return new MarkerItem(file.Path, i + 1, id, Short(text));
        }
    }

    // ------------------------------------------------------------------ what the tools return (documented in docs/agent-first.md)

    private sealed record CompileDiagnosticsResult
    {
        public required string Status { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Project { get; init; }
        public bool Complete { get; init; }
        public int Errors { get; init; }
        public int UnderMarker { get; init; }
        public int AtDeclaration { get; init; }
        public int Unflagged { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? NotVerified { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<string>? BuildErrors { get; init; }
        /// <summary>Only for a build that compiles.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public StartItem? Start { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? GeneratedSources { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? GeneratedSourcesIncluded { get; init; }
        public IReadOnlyList<DiagnosticItem> Diagnostics { get; init; } = [];
        public int Returned { get; init; }
        public bool Truncated { get; init; }
        public bool UnflaggedOnly { get; init; }
    }

    private sealed record StartItem(
        string Outcome,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RunWith,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ExitCode,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ExceptionType,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Message,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? NotChecked);

    // FlaggedBy is written when it is null too: null is the answer "no marker accounts for this error".
    private sealed record DiagnosticItem(string? File, int Line, int Column, int EndLine, int EndColumn, string Id, string Message, FlaggedByItem? FlaggedBy);

    private sealed record FlaggedByItem(string Via, string RuleId, string File, int Line);

    private sealed record MigrationStatusResult
    {
        public required ReportInfo Report { get; init; }
        public required MarkersInfo Markers { get; init; }
        public required VerifyInfo Verify { get; init; }
        public required ParityInfo Parity { get; init; }
    }

    private sealed record ReportInfo(
        string Path,
        bool Exists,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Problem);

    private sealed record MarkersInfo(int Count, IReadOnlyList<RuleCount> ByRule, IReadOnlyList<MarkerItem> Items, bool Truncated);

    private sealed record RuleCount(string RuleId, int Count);

    private sealed record MarkerItem(string File, int Line, string RuleId, string Text);

    private sealed record VerifyInfo
    {
        public required string Status { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Unflagged { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Errors { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? TakenAt { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Freshness { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Note { get; init; }
    }

    private sealed record ParityInfo
    {
        public required string Status { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Reason { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? NukeTargets { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? TampTargets { get; init; }
        /// <summary>Only when a file sets them, not the call of <c>Execute</c>: NUKE's own <c>--help</c> does not show that.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<string>? NukeDefaultTargets { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? NukeDefaultTargetsFrom { get; init; }
        public IReadOnlyList<DifferenceItem> Differences { get; init; } = [];
        public IReadOnlyList<string> Caveats { get; init; } = [];

        public static ParityInfo Unavailable(string reason) => new() { Status = "unavailable", Reason = reason };
    }

    private sealed record DifferenceItem(
        string Target,
        string Kind,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<EdgeItem>? Edges);

    private sealed record EdgeItem(string Edge, IReadOnlyList<string> MissingInTamp, IReadOnlyList<string> ExtraInTamp);
}
