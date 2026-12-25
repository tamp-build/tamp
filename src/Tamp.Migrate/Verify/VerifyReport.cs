using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tamp.Migrate.Verify;

// The `verify` section of tamp-migration.json: what `tamp migrate nuke --verify` found when it compiled the
// migrated build and, if that worked, started it. This file is the contract, and it is self-contained on purpose: System.Text.Json and
// MigrateExitCodes.cs, nothing else from Tamp.Migrate, no Roslyn. A consumer that must not reference
// Tamp.Migrate, such as `tamp mcp` in Tamp.Cli, links this file and reads the section with VerifyReport.Read.

/// <summary>The outcomes of a verify run. The exit code follows from it (<see cref="MigrateExitCodes"/>).</summary>
internal static class VerifyStatus
{
    /// <summary>The build compiles, and it starts: <c>--list</c> ran to its end. What that left open is in <see cref="BuildStart.NotChecked"/>.</summary>
    public const string Clean = "clean";

    /// <summary>There are compiler errors, the list is the whole list, and a marker accounts for every one of them.</summary>
    public const string Flagged = "flagged";

    /// <summary>
    /// The compiler stopped early (a syntax error, or the probe didn't run), so the list is partial. Every error
    /// in it is flagged, but the ones not reported yet may not be: not a pass.
    /// </summary>
    public const string Incomplete = "incomplete";

    /// <summary>At least one compiler error has no marker behind it: the tool left broken code without saying so.</summary>
    public const string Unflagged = "unflagged";

    /// <summary>The build never reached the compiler (no project, no dotnet, a failed restore, a timeout), or what it printed could not be read to the end: nothing was counted.</summary>
    public const string NotCompiled = "not-compiled";

    /// <summary>The build compiles, and every run of it fails before a target runs: <c>--list</c> did, or <c>--plan</c> at its <c>[Solution]</c>.</summary>
    public const string DoesNotStart = "does-not-start";

    /// <summary>The build compiles, and it is not known whether it starts: it was not started, stopped at the time limit, or its output could not be read to the end. Not a pass.</summary>
    public const string StartNotVerified = "start-not-verified";
}

/// <summary>What came of starting a build that compiles.</summary>
internal static class StartOutcome
{
    /// <summary>It listed its targets and exited 0.</summary>
    public const string Started = "started";

    /// <summary>It ended with another exit code.</summary>
    public const string Failed = "failed";

    /// <summary>It was not started, stopped at the time limit, or its output could not be read to the end: nothing is known about it.</summary>
    public const string NotVerified = "not-verified";
}

/// <summary>
/// What came of running a build that compiles with <c>--list</c>, which builds its target graph and runs no target, and then with
/// <c>--plan</c>, which also fills in its injected members and runs none either.
/// </summary>
internal sealed record BuildStart
{
    /// <summary>One of <see cref="StartOutcome"/>.</summary>
    public required string Outcome { get; init; }

    /// <summary>With <see cref="StartOutcome.Failed"/>: <c>--plan</c> when it listed its targets and failed with that. Null: <c>--list</c>.</summary>
    public string? RunWith { get; init; }

    /// <summary>With <see cref="StartOutcome.Started"/>: what is not known, in this tool's words. Null when all injected members were filled in.</summary>
    public string? NotChecked { get; init; }

    /// <summary>It stopped at a member that is not the solution, and the ones after it were not tried.</summary>
    [JsonIgnore]
    public bool HidesOthers { get; init; }

    /// <summary>With <see cref="StartOutcome.Failed"/>: what it exited with.</summary>
    public int? ExitCode { get; init; }

    /// <summary>With <see cref="StartOutcome.Failed"/>: the type of the exception that stopped it, when it named one.</summary>
    public string? ExceptionType { get; init; }

    /// <summary>The first line of that exception's message, with the values of environment variables taken out.</summary>
    public string? Message { get; init; }

    /// <summary>In this tool's words: why nothing is known, or that no exception was named.</summary>
    public string? Reason { get; init; }

    /// <summary>All of it in one line; empty for a build that started.</summary>
    [JsonIgnore]
    public string Why => ExceptionType is null ? Reason ?? "" : string.IsNullOrEmpty(Message) ? ExceptionType : $"{ExceptionType}: {Message}";

    public static BuildStart NotVerified(string reason) => new() { Outcome = StartOutcome.NotVerified, Reason = reason };
}

/// <summary>How an error was tied to a marker.</summary>
internal static class FlaggedVia
{
    /// <summary>The error is inside the statement or member the marker sits on.</summary>
    public const string Marker = "marker";

    /// <summary>The failing expression names a member of the build whose declaration carries the marker.</summary>
    public const string Declaration = "declaration";

    /// <summary>A using for a namespace the build project no longer references, under the project's own marker.</summary>
    public const string BuildProject = "build-project";
}

/// <summary>The marker that accounts for an error.</summary>
/// <param name="Via">One of <see cref="FlaggedVia"/>.</param>
/// <param name="RuleId">The mapping rule in the marker: <c>TAMP-MIGRATE(&lt;rule-id&gt;)</c>.</param>
/// <param name="File">The file the marker is in, relative to the repository root.</param>
/// <param name="Line">The marker's line there (1-based), as the file stands now.</param>
internal sealed record FlaggedBy(string Via, string RuleId, string File, int Line);

/// <summary>
/// One compiler error, with the marker that accounts for it when there is one. <c>File</c> is relative to the
/// repository root (<see cref="VerifyReport.Outside"/> for a file outside it; a path is cut off after <c>bin/</c> or <c>obj/</c>), and null when the compiler gave no location. Lines and columns are 1-based (0 with no
/// location) and <c>EndColumn</c> is exclusive. A null <c>FlaggedBy</c> means the error is unflagged.
/// </summary>
internal sealed record VerifiedError(
    string? File, int Line, int Column, int EndLine, int EndColumn, string Id, string Message, FlaggedBy? FlaggedBy);

/// <summary>Counts for one file.</summary>
internal sealed record VerifyFileSummary(string File, int Errors, int UnderMarker, int AtDeclaration, int Unflagged);

/// <summary>The result of compiling the migrated build.</summary>
internal sealed record VerifyReport
{
    /// <summary>The build project that was compiled, relative to the repository root.</summary>
    public required string Project { get; init; }

    /// <summary>One of <see cref="VerifyStatus"/>.</summary>
    public required string Status { get; init; }

    /// <summary>
    /// False when the compiler stopped before its later stages (it does on a syntax error), so
    /// <see cref="Diagnostics"/> is what it reported so far and more can follow once those are fixed.
    /// </summary>
    public bool Complete { get; init; } = true;

    /// <summary>All compiler errors.</summary>
    public int Errors { get; init; }

    /// <summary>Errors inside a statement or member that carries a marker.</summary>
    public int UnderMarker { get; init; }

    /// <summary>Errors outside any marked code that depend on something flagged where it is declared.</summary>
    public int AtDeclaration { get; init; }

    /// <summary>The contract metric: errors no marker accounts for.</summary>
    public int Unflagged { get; init; }

    /// <summary>
    /// The build that was compiled (<see cref="BuildInputs.Hash"/>, taken before the compile). Null in a report from a
    /// version that did not record it: whether the result is of the build as it is now can't be told then.
    /// </summary>
    public string? InputsHash { get; init; }

    /// <summary>
    /// Files the build was compiled from that <see cref="InputsHash"/> does not cover, so a change to one of them would not
    /// show. Empty when it covers all of them; null when that was not established (the build failed before it compiled).
    /// </summary>
    public IReadOnlyList<string>? InputsNotHashed { get; init; }

    /// <summary>When the compile started, UTC, as <c>yyyy-MM-ddTHH:mm:ssZ</c>.</summary>
    public string? TakenAt { get; init; }

    public IReadOnlyList<VerifyFileSummary> Files { get; init; } = [];

    public IReadOnlyList<VerifiedError> Diagnostics { get; init; } = [];

    /// <summary>With <see cref="VerifyStatus.NotCompiled"/>: why. No text a build printed (<see cref="SafeOutput"/>).</summary>
    public IReadOnlyList<string> BuildErrors { get; init; } = [];

    /// <summary>Source files the build's own source generators produced. 0 for a build that uses none.</summary>
    public int GeneratedSources { get; init; }

    /// <summary>
    /// Whether the errors were computed with those files compiled in. False with a non-zero
    /// <see cref="GeneratedSources"/>: the list may hold errors that generated code resolves (a partial method a
    /// generator implements), so its counts are an upper bound, not the definitive list.
    /// </summary>
    public bool GeneratedSourcesIncluded { get; init; }

    /// <summary>What came of starting the build. Null when it was not tried: it does not compile.</summary>
    public BuildStart? Start { get; init; }

    /// <summary>In place of the path of a file outside the repository.</summary>
    public const string Outside = "(outside the repository)";

    /// <summary>
    /// The exit code this result stands for. Only the two statuses that are a pass exit 0: a status this
    /// version doesn't know (a report written by a later one) is not a pass.
    /// </summary>
    [JsonIgnore]
    public int ExitCode => Status switch
    {
        VerifyStatus.Clean or VerifyStatus.Flagged => MigrateExitCodes.Success,
        VerifyStatus.Unflagged => MigrateExitCodes.UnflaggedErrors,
        VerifyStatus.DoesNotStart => MigrateExitCodes.DoesNotStart,
        _ => MigrateExitCodes.NotVerified,
    };

    /// <param name="project">The build project, relative to the repository root.</param>
    /// <param name="errors">Every error the compile reported, attributed.</param>
    /// <param name="complete">False when the compiler stopped early and <paramref name="errors"/> is partial.</param>
    /// <param name="generatedSources">Source files the build's own generators produced.</param>
    /// <param name="generatedSourcesIncluded">Whether <paramref name="errors"/> was computed with them compiled in.</param>
    public static VerifyReport Compiled(string project, IReadOnlyList<VerifiedError> errors, bool complete = true, int generatedSources = 0, bool generatedSourcesIncluded = false)
    {
        var ordered = errors
            .OrderBy(e => e.File is null ? 0 : 1).ThenBy(e => e.File, StringComparer.Ordinal)
            .ThenBy(e => e.Line).ThenBy(e => e.Column).ThenBy(e => e.Id, StringComparer.Ordinal)
            .ToList();
        var unflagged = ordered.Count(e => e.FlaggedBy is null);
        return new VerifyReport
        {
            Project = project,
            // An unflagged error is one whatever else is missing. Without one, a partial list proves nothing.
            Status = unflagged > 0 ? VerifyStatus.Unflagged : !complete ? VerifyStatus.Incomplete : ordered.Count == 0 ? VerifyStatus.Clean : VerifyStatus.Flagged,
            Complete = complete,
            GeneratedSources = generatedSources,
            GeneratedSourcesIncluded = generatedSourcesIncluded,
            Errors = ordered.Count,
            UnderMarker = ordered.Count(UnderAMarker),
            AtDeclaration = ordered.Count(AtADeclaration),
            Unflagged = unflagged,
            Files = ordered.GroupBy(e => e.File ?? "(no location)", StringComparer.Ordinal)
                .Select(g => new VerifyFileSummary(g.Key, g.Count(), g.Count(UnderAMarker), g.Count(AtADeclaration), g.Count(e => e.FlaggedBy is null)))
                .ToList(),
            Diagnostics = ordered,
        };
    }

    public static VerifyReport NotCompiled(string project, IReadOnlyList<string> why) =>
        new() { Project = project, Status = VerifyStatus.NotCompiled, Complete = false, BuildErrors = why };

    /// <summary>This result, of a build that compiles, with what came of starting it.</summary>
    public VerifyReport With(BuildStart start) => this with
    {
        Start = start,
        Status = start.Outcome switch
        {
            StartOutcome.Started => Status,
            StartOutcome.Failed => VerifyStatus.DoesNotStart,
            _ => VerifyStatus.StartNotVerified,
        },
    };

    private static bool UnderAMarker(VerifiedError e) => e.FlaggedBy?.Via == FlaggedVia.Marker;

    private static bool AtADeclaration(VerifiedError e) => e.FlaggedBy is { Via: not FlaggedVia.Marker };

    /// <summary>
    /// Reads the <c>verify</c> section of a <c>tamp-migration.json</c>. Null when the report has none (the
    /// migration ran without <c>--verify</c>) or isn't a migration report.
    /// </summary>
    public static VerifyReport? Read(string migrationReportJson)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(migrationReportJson); }
        catch (JsonException) { return null; }
        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("verify", out var v) || v.ValueKind != JsonValueKind.Object)
                return null;
            return new VerifyReport
            {
                Project = Text(v, "project") ?? "",
                Status = Text(v, "status") ?? VerifyStatus.NotCompiled,
                Complete = v.TryGetProperty("complete", out var c) && c.ValueKind == JsonValueKind.True,
                Errors = Number(v, "errors"),
                UnderMarker = Number(v, "underMarker"),
                AtDeclaration = Number(v, "atDeclaration"),
                Unflagged = Number(v, "unflagged"),
                InputsHash = Text(v, "inputsHash"),
                TakenAt = Text(v, "takenAt"),
                InputsNotHashed = v.TryGetProperty("inputsNotHashed", out var n) && n.ValueKind == JsonValueKind.Array
                    ? n.EnumerateArray().Select(i => (i.ValueKind == JsonValueKind.String ? String(i) : null) ?? "(unreadable)").ToList() : null,
                GeneratedSources = Number(v, "generatedSources"),
                GeneratedSourcesIncluded = v.TryGetProperty("generatedSourcesIncluded", out var g) && g.ValueKind == JsonValueKind.True,
                Files = Items(v, "files").Select(f => new VerifyFileSummary(
                    Text(f, "file") ?? "", Number(f, "errors"), Number(f, "underMarker"), Number(f, "atDeclaration"), Number(f, "unflagged"))).ToList(),
                Diagnostics = Items(v, "diagnostics").Select(d => new VerifiedError(
                    Text(d, "file"), Number(d, "line"), Number(d, "column"), Number(d, "endLine"), Number(d, "endColumn"),
                    Text(d, "id") ?? "", Text(d, "message") ?? "",
                    d.ValueKind == JsonValueKind.Object && d.TryGetProperty("flaggedBy", out var by) && by.ValueKind == JsonValueKind.Object
                        ? new FlaggedBy(Text(by, "via") ?? "", Text(by, "ruleId") ?? "", Text(by, "file") ?? "", Number(by, "line"))
                        : null)).ToList(),
                Start = v.TryGetProperty("start", out var s) && s.ValueKind == JsonValueKind.Object
                    ? new BuildStart
                    {
                        Outcome = Text(s, "outcome") ?? StartOutcome.NotVerified,
                        RunWith = Text(s, "runWith"),
                        NotChecked = Text(s, "notChecked"),
                        ExitCode = s.TryGetProperty("exitCode", out _) ? Number(s, "exitCode") : null,
                        ExceptionType = Text(s, "exceptionType"),
                        Message = Text(s, "message"),
                        Reason = Text(s, "reason"),
                    }
                    : null,
                BuildErrors = Items(v, "buildErrors").Where(e => e.ValueKind == JsonValueKind.String).Select(String).OfType<string>().ToList(),
            };
        }
    }

    // A report written by another version is read as far as it makes sense: a missing or mistyped value is its default.
    private static string? Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? String(p) : null;

    // Half of an escaped surrogate pair parses, and throws when it is read.
    private static string? String(JsonElement e)
    {
        try { return e.GetString(); }
        catch (InvalidOperationException) { return null; }
    }

    private static int Number(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var n) ? n : 0;

    private static IEnumerable<JsonElement> Items(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Array ? p.EnumerateArray().ToList() : [];
}
