using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tamp.Migrate.Verify;

namespace Tamp.Migrate.Report;

/// <summary>What happened at one site the rewriter recognised.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<Outcome>))]
public enum Outcome
{
    /// <summary>Rewritten (or valid as written) with no marker: an <c>auto</c> row applied.</summary>
    Applied,
    /// <summary>Rewritten, and a marker left for a person to confirm.</summary>
    Assisted,
    /// <summary>Not rewritten; a marker says what to do by hand.</summary>
    Manual,
    /// <summary>NUKE surface with no mapping row (or a known gap); marker only.</summary>
    Unmapped,
}

/// <summary>One recognised site: where, which mapping row, what happened, and the marker if one was left.</summary>
public sealed record MigrationSite(string File, int Line, string RuleId, Outcome Outcome, string? Marker);

/// <summary>
/// A <c>TAMP-MIGRATE</c> marker that was already in a file when the run read it, and that the run did not
/// arrive at again: what it marked was rewritten by an earlier run (an assisted rewrite, <c>Main</c>), so
/// nothing in the file matches its rule any more. It is still in the source and still to be resolved.
/// </summary>
/// <param name="File">The file, relative to the repository root.</param>
/// <param name="Line">The marker's line in the file as the run leaves it (1-based).</param>
/// <param name="RuleId">The rule the marker names.</param>
/// <param name="Marker">The marker's text.</param>
public sealed record CarriedMarker(string File, int Line, string RuleId, string Marker);

/// <summary>An existing file the migration changed that is neither the build's C# nor its project.</summary>
/// <param name="File">The file, relative to the repository root.</param>
/// <param name="Change">What was changed in it.</param>
public sealed record OtherChange(string File, string Change);

/// <summary>Counts per outcome.</summary>
public sealed record CoverageSummary(int Applied, int Assisted, int Manual, int Unmapped)
{
    public int Total => Applied + Assisted + Manual + Unmapped;
}

/// <summary>
/// The coverage report (<c>tamp-migration.json</c> plus a Markdown summary): every site the rewriter
/// recognised, by outcome, with the markers it left, and the NUKE target graph as the source declared it. With
/// <c>--verify</c> it also carries what compiling the migrated build found.
/// </summary>
public sealed class MigrationReport
{
    public required string MappingVersion { get; init; }
    public required IReadOnlyList<string> Files { get; init; }
    public required IReadOnlyList<string> ChangedFiles { get; init; }
    public required IReadOnlyList<MigrationSite> Sites { get; init; }

    /// <summary>Those of <see cref="ChangedFiles"/> that existed and are neither C# nor the build project.</summary>
    public IReadOnlyList<OtherChange> OtherChangedFiles { get; init; } = [];

    /// <summary>Markers an earlier run left that are still in the source and are not among <see cref="Sites"/>.</summary>
    public IReadOnlyList<CarriedMarker> CarriedMarkers { get; init; } = [];

    /// <summary>
    /// The NUKE build's target graph, read from the source while it was still NUKE's: what Tamp's own graph is
    /// compared against after the migration (the parity check). Null when the source scanned is not a NUKE build.
    /// A later run on the migrated build cannot extract it again, so <c>tamp-migrate</c> carries the recorded one
    /// forward (<see cref="NukeTargetGraph.Read"/>).
    /// </summary>
    internal NukeTargetGraph? NukeGraph { get; set; }

    /// <summary><c>--verify</c>: the compile of the migrated build, and its start. Null when the run didn't verify.</summary>
    internal VerifyReport? Verify { get; set; }

    public CoverageSummary Summary => new(
        Sites.Count(s => s.Outcome == Outcome.Applied),
        Sites.Count(s => s.Outcome == Outcome.Assisted),
        Sites.Count(s => s.Outcome == Outcome.Manual),
        Sites.Count(s => s.Outcome == Outcome.Unmapped));

    /// <summary>Sites that left a marker, i.e. what a person (or the agent path) still has to resolve.</summary>
    public IEnumerable<MigrationSite> Markers => Sites.Where(s => s.Marker is not null);

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string ToJson() => JsonSerializer.Serialize(new
    {
        mappingVersion = MappingVersion,
        summary = Summary,
        files = Files,
        changedFiles = ChangedFiles,
        otherChangedFiles = OtherChangedFiles.Count > 0 ? OtherChangedFiles : null,
        sites = Sites,
        carriedMarkers = CarriedMarkers.Count > 0 ? CarriedMarkers : null,
        nukeGraph = NukeGraph is { } g ? GraphJson(g) : null,
        verify = Verify,
    }, Json);

    // The `nukeGraph` section; NukeTargetGraph.Read is its reader. A list with nothing in it is left out, except `gaps`:
    // that it is there and empty is what says the whole graph was read.
    private static object GraphJson(NukeTargetGraph g) => new
    {
        targets = g.Targets.Select(t => new
        {
            name = t.Name,
            file = t.File,
            line = t.Line,
            dependsOn = Some(t.DependsOn),
            dependentFor = Some(t.DependentFor),
            before = Some(t.Before),
            after = Some(t.After),
            triggers = Some(t.Triggers),
            triggeredBy = Some(t.TriggeredBy),
            optional = t.Optional.Count > 0 ? t.Optional : null,
            unresolved = Some(t.Unresolved),
        }),
        defaultTargets = g.DefaultTargets,
        defaultTargetsFrom = g.DefaultTargetsFrom,
        inheritedFrom = Some(g.InheritedFrom),
        gaps = g.Gaps,
    };

    private static IReadOnlyList<string>? Some(IReadOnlyList<string> names) => names.Count > 0 ? names : null;

    public string ToMarkdown()
    {
        var s = Summary;
        var md = new StringBuilder();
        md.AppendLine("# NUKE → Tamp migration report").AppendLine();
        md.AppendLine($"Mapping schema {MappingVersion}. {Files.Count} file(s) scanned, {ChangedFiles.Count} changed.").AppendLine();
        md.AppendLine("| Outcome | Sites |").AppendLine("|---|---|");
        md.AppendLine($"| applied (auto) | {s.Applied} |");
        md.AppendLine($"| assisted (rewritten, confirm) | {s.Assisted} |");
        md.AppendLine($"| manual (marker only) | {s.Manual} |");
        md.AppendLine($"| unmapped / gap | {s.Unmapped} |");
        md.AppendLine();

        if (OtherChangedFiles.Count > 0)
        {
            md.AppendLine($"## Other files changed ({OtherChangedFiles.Count})").AppendLine();
            md.AppendLine("Neither the build's C# nor its project. Review these too.").AppendLine();
            md.AppendLine("| File | What changed |").AppendLine("|---|---|");
            foreach (var o in OtherChangedFiles) md.AppendLine($"| `{o.File}` | {Cell(o.Change)} |");
            md.AppendLine();
        }

        var markers = Markers.ToList();
        if (markers.Count == 0 && CarriedMarkers.Count == 0)
            md.AppendLine("No `TAMP-MIGRATE` markers were left.");
        if (markers.Count > 0)
        {
            md.AppendLine($"## Markers to resolve ({markers.Count})").AppendLine();
            md.AppendLine("| Where | Rule | Outcome | What to do |").AppendLine("|---|---|---|---|");
            foreach (var m in markers)
                md.AppendLine($"| `{m.File}:{m.Line}` | `{m.RuleId}` | {m.Outcome.ToString().ToLowerInvariant()} | {Cell(m.Marker!)} |");
        }
        if (CarriedMarkers.Count > 0)
        {
            if (markers.Count > 0) md.AppendLine();
            md.AppendLine($"## Markers from an earlier run ({CarriedMarkers.Count})").AppendLine();
            md.AppendLine("These were in the source before this run, and this run found nothing left for their rule to match: an");
            md.AppendLine("earlier run already rewrote what they mark. They are not in the counts above and are still to be resolved.").AppendLine();
            md.AppendLine("| Where | Rule | What to do |").AppendLine("|---|---|---|");
            foreach (var m in CarriedMarkers)
                md.AppendLine($"| `{m.File}:{m.Line}` | `{m.RuleId}` | {Cell(m.Marker)} |");
        }

        if (NukeGraph is { } g) GraphMarkdown(md.AppendLine(), g);
        if (Verify is { } v) VerifyMarkdown(md.AppendLine(), v);
        return md.ToString();
    }

    private static void GraphMarkdown(StringBuilder md, NukeTargetGraph g)
    {
        md.AppendLine($"## NUKE target graph ({g.Targets.Count} target(s))").AppendLine();
        md.AppendLine("Read from the NUKE source, as written. The migrated build's own graph (`tamp --list`) has to show the same");
        md.AppendLine("targets and edges; `migration_status` on `tamp mcp` compares the two.").AppendLine();
        if (g.Targets.Count > 0)
        {
            md.AppendLine("| Target | Declared at | Edges |").AppendLine("|---|---|---|");
            foreach (var t in g.Targets)
                md.AppendLine($"| `{t.Name}` | `{t.File}:{t.Line}` | {Cell(Edges(t))} |");
        }
        if (g.DefaultTargets is { } defaults)
            md.AppendLine().AppendLine(defaults.Count == 0 ? "NUKE had no default target." : $"NUKE's default target: {string.Join(", ", defaults.Select(d => $"`{d}`"))}{(g.DefaultTargetsFrom is { } from ? $", set in `{from}`" : "")}.");
        if (g.InheritedFrom.Count > 0)
            md.AppendLine().AppendLine(
                $"The build class also took members from {string.Join(", ", g.InheritedFrom.Select(i => $"`{i}`"))}, declared outside the build's source: "
                + "targets and edges they brought in are **not** in this graph.");
        if (g.Gaps.Count > 0)
        {
            md.AppendLine().AppendLine("Not everything around these targets could be read, so check these by hand:").AppendLine();
            foreach (var gap in g.Gaps) md.AppendLine($"- {gap}");
        }

        static string Edges(NukeTarget t)
        {
            var parts = new List<string>();
            Add("DependsOn", t.DependsOn);
            Add("DependentFor", t.DependentFor);
            Add("Before", t.Before);
            Add("After", t.After);
            Add("Triggers", t.Triggers);
            Add("TriggeredBy", t.TriggeredBy);
            Add("only if the component is there", t.Optional.Select(o => $"{o.Edge} {o.Target}").ToList());
            if (t.Unresolved.Count > 0) parts.Add("not read: " + string.Join(" ", t.Unresolved.Select(u => $"`{u}`")));
            return parts.Count == 0 ? "none" : string.Join("; ", parts);

            void Add(string kind, IReadOnlyList<string> names)
            {
                if (names.Count > 0) parts.Add($"{kind}: {string.Join(", ", names)}");
            }
        }
    }

    private static void VerifyMarkdown(StringBuilder md, VerifyReport v)
    {
        md.AppendLine("## Verify: the migrated build, compiled and started").AppendLine();
        switch (v.Status)
        {
            case VerifyStatus.NotCompiled:
                md.AppendLine($"`{v.Project}` **could not be compiled**, so no error was counted. This is not a pass.").AppendLine();
                foreach (var why in v.BuildErrors) md.AppendLine($"- {why}");
                return;
            case VerifyStatus.Clean:
                md.AppendLine(v.Start?.NotChecked is null
                    ? $"`{v.Project}` compiles: no compiler errors. It also starts: `--list` ran to its end, and so did `--plan`, which also fills in the injected members (`[Solution]`, `[FromPath]` and the like). No target was run."
                    : $"`{v.Project}` compiles: no compiler errors. It also lists its targets: `--list` ran to its end. No target was run. **Not all was checked:** {v.Start.NotChecked}");
                return;
            case VerifyStatus.DoesNotStart:
                md.AppendLine(v.Start?.RunWith is { } with
                    ? $"`{v.Project}` compiles, but **it does not start**: it lists its targets with `--list`, which passes over injected members that can't be filled in. Run with `{with}`, which runs no target, it failed, and so does every run of a target."
                    : $"`{v.Project}` compiles, but **it does not start**: run with `--list`, which runs no target, it failed. Every other run fails the same way.").AppendLine();
                md.AppendLine($"- {Cell(v.Start?.Why ?? "")}");
                return;
            case VerifyStatus.StartNotVerified:
                md.AppendLine($"`{v.Project}` compiles, but **it is not known whether it starts**. This is not a pass.").AppendLine();
                md.AppendLine($"- {Cell(v.Start?.Why ?? "")}");
                return;
        }

        md.AppendLine($"`{v.Project}` has **{v.Errors} compiler error(s)**; **{v.Unflagged} unflagged**.").AppendLine();
        if (v.Status == VerifyStatus.Incomplete)
            md.AppendLine("**Not verified.** The compiler stopped before its later stages (it does on a syntax error, and when the build keeps the verify probe from loading), so this is only part of the list. None of the errors below is unflagged, but the ones the compiler has not reported yet may be. This is not a pass: fix these and verify again.").AppendLine();
        else if (!v.Complete)
            md.AppendLine("**This list is not complete.** The compiler stopped before its later stages (it does on a syntax error, and when the build keeps the verify probe from loading), so more errors can appear once these are fixed.").AppendLine();
        if (v.GeneratedSources > 0)
            md.AppendLine(v.GeneratedSourcesIncluded
                ? $"The build uses source generators. Their output ({v.GeneratedSources} file(s)) was compiled in on a second pass, so code that a generator completes is not listed as an error."
                : $"**These counts are an upper bound.** The build uses source generators ({v.GeneratedSources} generated file(s)) and their output could not be compiled in, so the list may include errors that generated code resolves.").AppendLine();
        md.AppendLine("An error under a marker, or one that depends on something flagged where it is declared, is the migration");
        md.AppendLine("working as designed: the site was flagged and left for a person or an agent. An **unflagged** error is code");
        md.AppendLine("the migration left broken without saying so.").AppendLine();
        md.AppendLine("| File | Errors | Under a marker | At a flagged declaration | Unflagged |").AppendLine("|---|---|---|---|---|");
        foreach (var f in v.Files)
            md.AppendLine($"| `{f.File}` | {f.Errors} | {f.UnderMarker} | {f.AtDeclaration} | {f.Unflagged} |");
        md.AppendLine($"| **Total** | **{v.Errors}** | **{v.UnderMarker}** | **{v.AtDeclaration}** | **{v.Unflagged}** |");

        var unflagged = v.Diagnostics.Where(d => d.FlaggedBy is null).ToList();
        if (unflagged.Count > 0)
        {
            md.AppendLine().AppendLine($"### Unflagged errors ({unflagged.Count})").AppendLine();
            md.AppendLine("| Where | Error | Message |").AppendLine("|---|---|---|");
            foreach (var d in unflagged)
                md.AppendLine($"| {Where(d)} | {d.Id} | {Cell(d.Message)} |");
        }

        var declared = v.Diagnostics.Where(d => d.FlaggedBy is { Via: not FlaggedVia.Marker }).ToList();
        if (declared.Count > 0)
        {
            md.AppendLine().AppendLine($"### Flagged at a declaration ({declared.Count})").AppendLine();
            md.AppendLine("| Where | Error | Message | Flagged by |").AppendLine("|---|---|---|---|");
            foreach (var d in declared)
                md.AppendLine($"| {Where(d)} | {d.Id} | {Cell(d.Message)} | `{d.FlaggedBy!.RuleId}` at `{d.FlaggedBy.File}:{d.FlaggedBy.Line}` |");
        }

        static string Where(VerifiedError d) => d.File is null ? "(no location)" : $"`{d.File}:{d.Line}`";
    }

    private static string Cell(string text) => text.Replace("|", "\\|", StringComparison.Ordinal).ReplaceLineEndings(" ");
}
