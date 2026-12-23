using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;
using System.Xml.Linq;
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
    MigrateRun Run(IReadOnlyList<string> args, TimeSpan timeout);
}

/// <summary>Real <see cref="IMigrateInvoker"/>: the separate Tamp.Migrate tool, through <c>dotnet tool execute</c>.</summary>
internal sealed class ForwardingMigrateInvoker : IMigrateInvoker
{
    public MigrateRun Run(IReadOnlyList<string> args, TimeSpan timeout) => MigrateForwarder.Capture(args, timeout);
}

/// <summary>Where the migration tools work: the repository root and the build project's directory under it.</summary>
/// <param name="Root">The repository root (absolute): where <c>tamp-migration.json</c> is.</param>
/// <param name="BuildDirectory">The build project's directory, relative to <paramref name="Root"/>, with forward slashes.</param>
/// <param name="Project">The build project itself (absolute): what <c>list_targets</c> runs.</param>
internal sealed record MigrationWorkspace(string Root, string BuildDirectory, string Project)
{
    /// <summary>From the build project <c>tamp mcp</c> located: <c>&lt;root&gt;/build/Build.csproj</c>, <c>&lt;root&gt;/.tamp/build/…</c>.</summary>
    public static MigrationWorkspace For(string buildProject)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(buildProject))!;
        var root = Path.GetDirectoryName(directory) ?? directory;
        // `.tamp/build` is the one conventional build folder that is two levels down (BuildProjectLocator).
        if (Path.GetFileName(root) == ".tamp" && Path.GetDirectoryName(root) is { } above) root = above;
        return new MigrationWorkspace(root, Path.GetRelativePath(root, directory).Replace('\\', '/'), Path.GetFullPath(buildProject));
    }

    /// <summary>
    /// Whether the build project still references <c>Nuke.*</c>: the build is NUKE's, not migrated yet. The same
    /// question <c>--verify</c> asks before it compiles.
    /// </summary>
    public bool IsStillNuke()
    {
        try
        {
            return XDocument.Load(Project).Descendants()
                .Where(e => e.Name.LocalName == "PackageReference")
                .Any(e => (e.Attribute("Include")?.Value ?? "").StartsWith("Nuke.", StringComparison.OrdinalIgnoreCase));
        }
        // No project, or one that isn't XML: nothing dotnet could run either.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException) { return false; }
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
/// Nothing a child process printed is passed on as it came. A build's standard output can carry lines that are
/// not for an agent (<c>::add-mask::</c>), so only what is parsed out of it is returned.
/// </para>
/// </summary>
internal sealed class MigrationTools
{
    internal const string ReportFile = "tamp-migration.json";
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
    /// errors, each with the marker that accounts for it or none. Exit codes 4 (unflagged errors) and 5 (could
    /// not be verified) are results, reported as a status; only a run that produced no verify result at all is
    /// reported as <c>not-compiled</c> with the reason.
    /// </summary>
    /// <param name="unflaggedOnly">Return only the errors no marker accounts for. The counts still cover all of them.</param>
    /// <param name="maxDiagnostics">The most errors to return; the rest are counted, and <c>truncated</c> says so.</param>
    /// <param name="timeoutSeconds">How long the compile may take before it is stopped and reported as not verified.</param>
    public string CompileDiagnostics(bool unflaggedOnly = false, int maxDiagnostics = DefaultMaxDiagnostics, int timeoutSeconds = DefaultTimeoutSeconds)
    {
        var limit = Math.Clamp(timeoutSeconds, 10, 3600);
        var seconds = limit.ToString(CultureInfo.InvariantCulture);
        string[] args = ["nuke", "--dry-run", "--verify", "--verify-timeout", seconds, "--root", _where.Root, "--build-dir", _where.BuildDirectory];

        var run = _migrate.Run(args, TimeSpan.FromSeconds(limit) + Grace);

        if (run.StartFailure is { } why)
            return NotCompiled(unflaggedOnly, $"tamp migrate could not be started, so nothing was compiled: {why}");
        if (run.TimedOut)
            return NotCompiled(unflaggedOnly,
                $"tamp migrate did not finish within {seconds} s (plus {Grace.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s to fetch the tool and write the report) and was stopped. "
                + "Nothing was verified: this is not a pass. Raise timeoutSeconds.");
        if (MigrateForwarder.DispatchFailed(run.ExitCode))
            return NotCompiled(unflaggedOnly,
                $"`dotnet tool execute {MigrateForwarder.PackageId}@{MigrateForwarder.PackageVersion}` exited {run.ExitCode} without the tool reporting a result, so nothing was compiled. "
                + "It needs the .NET 10 SDK and that package on a NuGet feed." + Said(run.Stderr));
        if (run.ExitCode is MigrateExitCodes.Usage or MigrateExitCodes.DirtyTree)
            return NotCompiled(unflaggedOnly, $"tamp migrate refused the run (exit code {run.ExitCode}), so nothing was compiled." + Said(run.Stderr));

        // Exit 0, 4 or 5: the tool ran --verify and wrote its result into the report. Read it from there.
        var path = Path.Combine(_where.Root, ReportFile);
        VerifyReport? verify;
        try { verify = File.Exists(path) ? VerifyReport.Read(File.ReadAllText(path)) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return NotCompiled(unflaggedOnly, $"tamp migrate ran (exit code {run.ExitCode}) but {ReportFile} could not be read: {ex.Message}");
        }
        if (verify is null)
            return NotCompiled(unflaggedOnly, $"tamp migrate ran (exit code {run.ExitCode}) but {ReportFile} has no verify section, so there is no result to report.");
        // The exit code follows from the status. If they disagree, the report on disk is not this run's.
        if (verify.ExitCode != run.ExitCode)
            return NotCompiled(unflaggedOnly,
                $"tamp migrate exited {run.ExitCode}, which does not match the verify status '{verify.Status}' in {ReportFile}. "
                + "The report was not written by this run, so its result is not reported.");

        return JsonSerializer.Serialize(Diagnostics(verify, unflaggedOnly, Math.Clamp(maxDiagnostics, 0, MaxListed)), Json);
    }

    private static CompileDiagnosticsResult Diagnostics(VerifyReport v, bool unflaggedOnly, int max)
    {
        // Unflagged first: they are the contract metric, and what is cut by `max` should be the errors already accounted for.
        var selected = v.Diagnostics.Where(d => !unflaggedOnly || d.FlaggedBy is null).OrderBy(d => d.FlaggedBy is null ? 0 : 1).ToList();
        var returned = selected.Take(max).Select(d => new DiagnosticItem(
            d.File, d.Line, d.Column, d.EndLine, d.EndColumn, d.Id, d.Message,
            d.FlaggedBy is { } by ? new FlaggedByItem(by.Via, by.RuleId, by.File, by.Line) : null)).ToList();
        var generated = v.GeneratedSources > 0;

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
                VerifyStatus.Clean or VerifyStatus.Flagged or VerifyStatus.Unflagged => null,
                VerifyStatus.Incomplete =>
                    "The compiler stopped before its later stages (it does on a syntax error), so this list is partial. No error in it is unflagged, "
                    + "but the ones not reported yet may be. This is not a pass: fix these and run compile_diagnostics again.",
                VerifyStatus.NotCompiled => "The build never reached the compiler, so no error was counted. This is not a pass: see buildErrors.",
                _ => $"The report's verify status '{v.Status}' is not one this version of tamp knows. It is treated as not verified.",
            },
            BuildErrors = v.Status == VerifyStatus.NotCompiled ? Capped(v.BuildErrors) : null,
            GeneratedSources = generated ? v.GeneratedSources : null,
            GeneratedSourcesIncluded = generated ? v.GeneratedSourcesIncluded : null,
            Diagnostics = returned,
            Returned = returned.Count,
            Truncated = returned.Count < selected.Count,
            UnflaggedOnly = unflaggedOnly,
        };
    }

    // No verify result at all: by VerifyStatus's own definition the build never reached the compiler.
    private static string NotCompiled(bool unflaggedOnly, string why) => JsonSerializer.Serialize(new CompileDiagnosticsResult
    {
        Status = VerifyStatus.NotCompiled,
        Complete = false,
        NotVerified = why,
        UnflaggedOnly = unflaggedOnly,
    }, Json);

    private static List<string> Capped(IReadOnlyList<string> lines)
    {
        var kept = lines.Take(MaxBuildErrors).Select(Short).ToList();
        if (lines.Count > MaxBuildErrors) kept.Add($"… and {lines.Count - MaxBuildErrors} more in tamp-migration.md.");
        return kept;
    }

    // The last lines of what the tool said on standard error, for a run that produced no result. Bounded, and
    // without workflow-command lines (`::add-mask::…`), which are written for a CI runner and can carry a value
    // that is being hidden.
    private static string Said(string stderr)
    {
        var lines = stderr.Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith("::", StringComparison.Ordinal))
            .TakeLast(8)
            .Select(Short)
            .ToList();
        return lines.Count == 0 ? "" : " It said: " + string.Join(" | ", lines);
    }

    private static string Short(string text) => text.Length <= MaxTextLength ? text : text[..MaxTextLength] + "…";

    // ------------------------------------------------------------------ migration_status

    /// <summary>
    /// Where the migration stands: the markers still in the source, the last verify result in the report, and
    /// the graph-parity diff (the NUKE graph the report recorded against Tamp's current graph).
    /// </summary>
    /// <param name="maxMarkers">The most markers to list; all of them are counted.</param>
    public string MigrationStatus(int maxMarkers = DefaultMaxMarkers)
    {
        var reportPath = Path.Combine(_where.Root, ReportFile);
        string? report = null;
        DateTime? writtenAt = null;
        try
        {
            if (File.Exists(reportPath))
            {
                report = File.ReadAllText(reportPath);
                writtenAt = File.GetLastWriteTimeUtc(reportPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { report = null; }

        var sources = BuildFiles();
        var markers = sources.SelectMany(Markers).ToList();
        // A build file changed after the report was written: what the report says about the build is about an older one.
        var newer = writtenAt is { } at
            ? sources.Where(s => s.WrittenAt > at).OrderByDescending(s => s.WrittenAt).Select(s => s.Path).FirstOrDefault()
            : null;

        var listed = markers.Take(Math.Clamp(maxMarkers, 0, MaxListed)).ToList();
        return JsonSerializer.Serialize(new MigrationStatusResult
        {
            Report = new ReportInfo(ReportFile, report is not null, writtenAt is { } w ? Timestamp(w) : null, newer),
            Markers = new MarkersInfo(
                markers.Count,
                markers.GroupBy(m => m.RuleId, StringComparer.Ordinal)
                    .Select(g => new RuleCount(g.Key, g.Count()))
                    .OrderByDescending(r => r.Count).ThenBy(r => r.RuleId, StringComparer.Ordinal).ToList(),
                listed,
                listed.Count < markers.Count),
            Verify = LastVerify(report, writtenAt, newer),
            Parity = Parity(report),
        }, Json);
    }

    private static VerifyInfo LastVerify(string? report, DateTime? writtenAt, string? newer)
    {
        if (report is null)
            return new VerifyInfo { Status = "none", Note = $"There is no {ReportFile} at the repository root, so no verify result. Run compile_diagnostics." };
        if (VerifyReport.Read(report) is not { } v)
            return new VerifyInfo { Status = "none", Note = $"{ReportFile} has no verify result: the last run did not verify. Run compile_diagnostics." };
        return new VerifyInfo
        {
            Status = v.Status,
            Unflagged = v.Unflagged,
            Errors = v.Errors,
            TakenAt = writtenAt is { } w ? Timestamp(w) : null,
            Stale = newer is not null,
            Note = newer is not null
                ? $"{newer} changed after this result was taken, so the counts are those of an older build. Run compile_diagnostics for the current ones."
                : v.ExitCode == MigrateExitCodes.NotVerified
                    ? "That run could not verify the build (the build did not compile at all, or the error list is partial): the unflagged count is not a result."
                    : null,
        };
    }

    private ParityInfo Parity(string? report)
    {
        if (report is null)
            return ParityInfo.Unavailable($"There is no {ReportFile} at the repository root, so there is no recorded NUKE target graph to compare against.");
        if (NukeTargetGraph.Read(report) is not { } nuke)
            return ParityInfo.Unavailable(
                $"{ReportFile} records no NUKE target graph (nukeGraph): it was written by a Tamp.Migrate that did not record one, or from a build that was not NUKE's. "
                + "The graph can only be read from the NUKE source: run `tamp migrate nuke --dry-run` on the commit before the migration and keep that report's nukeGraph.");

        // `tamp mcp` also locates a NUKE `_build.csproj`. NUKE ignores arguments it doesn't know and runs the default
        // target, so asking an unmigrated build for its catalog would run the build. This tool only reads.
        if (_where.IsStillNuke())
            return ParityInfo.Unavailable(
                "The build project still references Nuke.* packages, so there is no Tamp graph yet, and it was not run. "
                + "Run `tamp migrate nuke` first.") with { NukeTargets = nuke.Targets.Count };

        // The same catalog list_targets returns. Only the graph parsed out of it is used: none of the build's output is passed on.
        var (exit, stdout, _) = _build.Run(["--list", "--all", "--format", "json"]);
        if (TampTargetGraph.ReadCatalog(stdout) is not { } tamp)
            return ParityInfo.Unavailable(
                $"Tamp's target graph could not be read: the build project did not list its targets (exit code {exit.ToString(CultureInfo.InvariantCulture)}). "
                + "It has to compile first; compile_diagnostics says what is in the way.") with { NukeTargets = nuke.Targets.Count };

        var parity = GraphParity.Compare(nuke, tamp);
        return new ParityInfo
        {
            Status = parity.Differences.Count == 0 ? "match" : "different",
            NukeTargets = parity.NukeTargets,
            TampTargets = parity.TampTargets,
            Differences = parity.Differences
                .Select(d => new DifferenceItem(d.Target, d.Kind, d.Edges?.Select(e => new EdgeItem(e.Edge, e.MissingInTamp, e.ExtraInTamp)).ToList()))
                .ToList(),
            Caveats = parity.Caveats,
        };
    }

    // ------------------------------------------------------------------ the source as it is now

    private sealed record BuildFile(string Path, string FullPath, DateTime WrittenAt);

    // The build's C# files and its project file(s), bin/ and obj/ aside: where a marker can be. Paths relative to the root.
    private List<BuildFile> BuildFiles()
    {
        var buildRoot = Path.Combine(_where.Root, _where.BuildDirectory);
        if (!Directory.Exists(buildRoot)) return [];
        try
        {
            return Directory.EnumerateFiles(buildRoot, "*", SearchOption.AllDirectories)
                .Where(f => Path.GetExtension(f) is ".cs" or ".csproj")
                .Select(f => (Full: f, Relative: Path.GetRelativePath(_where.Root, f).Replace('\\', '/')))
                .Where(f => !f.Relative.Split('/').Any(part => part.Equals("bin", StringComparison.OrdinalIgnoreCase) || part.Equals("obj", StringComparison.OrdinalIgnoreCase)))
                .OrderBy(f => f.Relative, StringComparer.Ordinal)
                .Select(f => new BuildFile(f.Relative, f.Full, File.GetLastWriteTimeUtc(f.Full)))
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

    private static string Timestamp(DateTime utc) => utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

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
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? GeneratedSources { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? GeneratedSourcesIncluded { get; init; }
        public IReadOnlyList<DiagnosticItem> Diagnostics { get; init; } = [];
        public int Returned { get; init; }
        public bool Truncated { get; init; }
        public bool UnflaggedOnly { get; init; }
    }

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
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? WrittenAt,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OlderThan);

    private sealed record MarkersInfo(int Count, IReadOnlyList<RuleCount> ByRule, IReadOnlyList<MarkerItem> Items, bool Truncated);

    private sealed record RuleCount(string RuleId, int Count);

    private sealed record MarkerItem(string File, int Line, string RuleId, string Text);

    private sealed record VerifyInfo
    {
        public required string Status { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Unflagged { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Errors { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? TakenAt { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Stale { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Note { get; init; }
    }

    private sealed record ParityInfo
    {
        public required string Status { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Reason { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? NukeTargets { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? TampTargets { get; init; }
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
