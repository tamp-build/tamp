using System.Text;
using System.Text.Json;

namespace Tamp.Migrate.Report;

// The `nukeGraph` section of tamp-migration.json, and the parity check it exists for: NUKE's target graph as
// the migration read it from the source, against the graph Tamp reports for the migrated build
// (`--list --all --format json`). Like Verify/VerifyReport.cs this file is a contract and is self-contained on
// purpose: System.Text.Json, nothing else from Tamp.Migrate, no Roslyn. `tamp mcp` in Tamp.Cli links it for
// its `migration_status` tool. The extraction itself needs a parser and lives in Rewriting/TargetGraphExtractor.cs.

/// <summary>
/// An edge from one of NUKE's <c>Try*</c> calls: it is there only when the build has the component that declares
/// the other target. <c>Edge</c> is the list it would be in (<c>dependsOn</c>, <c>before</c>, …).
/// </summary>
internal sealed record OptionalEdge(string Edge, string Target);

/// <summary>
/// One NUKE target and the edges its fluent chain declares, as written. Names are target names; nothing is
/// resolved or inverted here (<see cref="GraphParity"/> does that when it compares).
/// </summary>
internal sealed record NukeTarget
{
    public required string Name { get; init; }

    /// <summary>The file that declares it, relative to the repository root, as it was before the rewrite.</summary>
    public string File { get; init; } = "";

    /// <summary>The declaration's line there (1-based), before the rewrite.</summary>
    public int Line { get; init; }

    public IReadOnlyList<string> DependsOn { get; init; } = [];

    /// <summary><c>.DependentFor(X)</c>: X depends on this target.</summary>
    public IReadOnlyList<string> DependentFor { get; init; } = [];

    public IReadOnlyList<string> Before { get; init; } = [];

    public IReadOnlyList<string> After { get; init; } = [];

    public IReadOnlyList<string> Triggers { get; init; } = [];

    public IReadOnlyList<string> TriggeredBy { get; init; } = [];

    /// <summary>Edges of <c>.TryDependsOn&lt;T&gt;(..)</c> and its siblings.</summary>
    public IReadOnlyList<OptionalEdge> Optional { get; init; } = [];

    /// <summary>
    /// Edge calls in the chain whose targets could not be read as names from the syntax (<c>.DependsOn&lt;IPack&gt;()</c>,
    /// <c>.Inherit&lt;ICompile&gt;()</c>, a computed argument), as written. Their edges are not in the lists above.
    /// </summary>
    public IReadOnlyList<string> Unresolved { get; init; } = [];
}

/// <summary>
/// The NUKE build's target graph, extracted statically when the build was still NUKE's (ADR 0021, design
/// point 3). It is what the source declares: a target a component interface brings in from a package is not in it.
/// </summary>
internal sealed record NukeTargetGraph
{
    public IReadOnlyList<NukeTarget> Targets { get; init; } = [];

    /// <summary>
    /// The targets NUKE ran when none was named (<c>Execute&lt;Build&gt;(x =&gt; x.Compile)</c>, or the parameters file). Null when
    /// that was not read; <see cref="Gaps"/> says why.
    /// </summary>
    public IReadOnlyList<string>? DefaultTargets { get; init; }

    /// <summary>The file that set them, <c>.nuke/parameters.json</c>. Null when they are the ones given to <c>Execute&lt;T&gt;</c>.</summary>
    public string? DefaultTargetsFrom { get; init; }

    /// <summary>
    /// Base-list entries of the build class that are declared outside the build's own source (NUKE components
    /// such as <c>ICompile</c>). Their targets and edges are not in <see cref="Targets"/>.
    /// </summary>
    public IReadOnlyList<string> InheritedFrom { get; init; } = [];

    /// <summary>
    /// What else the extraction could not vouch for, as sentences. Empty only when it recognised everything it met. The
    /// section always has this list: a graph without it was not checked, and is read as having a gap.
    /// </summary>
    public IReadOnlyList<string> Gaps { get; init; } = [];

    /// <summary>
    /// Reads the <c>nukeGraph</c> section of a <c>tamp-migration.json</c>. Null when the report has none (it was
    /// written by a version that did not record it, or from a build that was not NUKE's) or isn't a report.
    /// </summary>
    public static NukeTargetGraph? Read(string migrationReportJson)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(migrationReportJson); }
        catch (JsonException) { return null; }
        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("nukeGraph", out var g) || g.ValueKind != JsonValueKind.Object)
                return null;
            return new NukeTargetGraph
            {
                Targets = Json.Items(g, "targets")
                    .Where(t => Json.Text(t, "name") is { Length: > 0 })
                    .Select(t => new NukeTarget
                    {
                        Name = Json.Text(t, "name")!,
                        File = Json.Text(t, "file") ?? "",
                        Line = Json.Number(t, "line"),
                        DependsOn = Json.Names(t, "dependsOn"),
                        DependentFor = Json.Names(t, "dependentFor"),
                        Before = Json.Names(t, "before"),
                        After = Json.Names(t, "after"),
                        Triggers = Json.Names(t, "triggers"),
                        TriggeredBy = Json.Names(t, "triggeredBy"),
                        Optional = Json.Items(t, "optional")
                            .Where(o => Json.Text(o, "edge") is not null && Json.Text(o, "target") is not null)
                            .Select(o => new OptionalEdge(Json.Text(o, "edge")!, Json.Text(o, "target")!)).ToList(),
                        Unresolved = Json.Names(t, "unresolved"),
                    }).ToList(),
                DefaultTargets = g.TryGetProperty("defaultTargets", out _) ? Json.Names(g, "defaultTargets") : null,
                DefaultTargetsFrom = Json.Text(g, "defaultTargetsFrom"),
                InheritedFrom = Json.Names(g, "inheritedFrom"),
                Gaps = Json.Names(g, "gaps").Concat(Whole(g) ? [] : [NotWhole]).ToList(),
            };
        }
    }

    private const string NotWhole = "The recorded graph is damaged or was written by another version of Tamp.Migrate, so what is missing from it is not known.";

    private static readonly HashSet<string> TargetLists =
        new(StringComparer.Ordinal) { "dependsOn", "dependentFor", "before", "after", "triggers", "triggeredBy", "unresolved" };

    // Everything in the section is something this version writes, so the reader above dropped nothing.
    private static bool Whole(JsonElement g) =>
        g.TryGetProperty("gaps", out var gaps) && (g.TryGetProperty("defaultTargets", out _) || Json.Names(g, "gaps").Count > 0) && gaps.ValueKind == JsonValueKind.Array && g.TryGetProperty("targets", out var targets) && targets.ValueKind == JsonValueKind.Array
        && g.EnumerateObject().All(p => p.Name switch
        {
            "targets" => true,
            "gaps" or "inheritedFrom" or "defaultTargets" => IsNames(p.Value),
            "defaultTargetsFrom" => p.Value.ValueKind == JsonValueKind.String,
            _ => false,
        })
        && targets.EnumerateArray().All(t => Json.Text(t, "name") is { Length: > 0 } && t.EnumerateObject().All(p =>
            p.Name is "name" or "file" or "line"
            || (TargetLists.Contains(p.Name) && IsNames(p.Value))
            || (p.Name == "optional" && p.Value.ValueKind == JsonValueKind.Array && p.Value.EnumerateArray().All(o => Json.Text(o, "target") is { Length: > 0 }
                && Json.Text(o, "edge") is "dependsOn" or "dependentFor" or "before" or "after" or "triggers" or "triggeredBy"))));

    private static bool IsNames(JsonElement e) =>
        e.ValueKind == JsonValueKind.Array && e.EnumerateArray().All(i => i.ValueKind == JsonValueKind.String && Json.String(i) is { Length: > 0 });
}

/// <summary>One target of the migrated build, as Tamp's own catalog lists it.</summary>
internal sealed record TampTarget
{
    public required string Name { get; init; }
    public IReadOnlyList<string> DependsOn { get; init; } = [];
    public IReadOnlyList<string> OrderBefore { get; init; } = [];
    public IReadOnlyList<string> OrderAfter { get; init; } = [];
    public IReadOnlyList<string> Triggers { get; init; } = [];
    public IReadOnlyList<string> TriggeredBy { get; init; } = [];
}

/// <summary>Tamp's current target graph: what the build project prints for <c>--list --all --format json</c>.</summary>
internal sealed record TampTargetGraph
{
    public IReadOnlyList<TampTarget> Targets { get; init; } = [];

    /// <summary>What Tamp runs when no target is named. Null when the catalog does not say.</summary>
    public IReadOnlyList<string>? Defaults { get; init; }

    /// <summary>
    /// Reads the catalog out of a build's standard output. Only the JSON document is read: a build can print
    /// other lines before it, and none of them is kept or passed on. Null when the output holds no catalog.
    /// </summary>
    public static TampTargetGraph? ReadCatalog(string buildOutput)
    {
        // The catalog is one JSON object that starts at the beginning of a line.
        for (var at = 0; at >= 0 && at < buildOutput.Length; at = NextLine(buildOutput, at))
        {
            if (buildOutput[at] != '{') continue;
            if (Parse(buildOutput[at..]) is { } graph) return graph;
        }
        return null;
    }

    private static int NextLine(string text, int from)
    {
        var newline = text.IndexOf('\n', from);
        return newline < 0 ? -1 : newline + 1;
    }

    private static TampTargetGraph? Parse(string text)
    {
        // One value, and whatever follows it is ignored (a build may print after the catalog too).
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(text), new JsonReaderOptions { AllowTrailingCommas = true });
        JsonDocument? document;
        try
        {
            if (!JsonDocument.TryParseValue(ref reader, out document) || document is null) return null;
        }
        catch (JsonException) { return null; }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("targets", out var targets) || targets.ValueKind != JsonValueKind.Array)
                return null;
            return new TampTargetGraph
            {
                Defaults = root.TryGetProperty("defaults", out var defaults) && defaults.ValueKind == JsonValueKind.Array ? Json.Names(root, "defaults") : null,
                Targets = Json.Items(root, "targets")
                    .Where(t => Json.Text(t, "name") is { Length: > 0 })
                    .Select(t => new TampTarget
                    {
                        Name = Json.Text(t, "name")!,
                        DependsOn = Json.Names(t, "depends_on"),
                        OrderBefore = Json.Names(t, "order_before"),
                        OrderAfter = Json.Names(t, "order_after"),
                        Triggers = Json.Names(t, "triggers"),
                        TriggeredBy = Json.Names(t, "triggered_by"),
                    }).ToList(),
            };
        }
    }
}

/// <summary>What the parity check says.</summary>
internal static class ParityStatus
{
    /// <summary>
    /// No difference was found between the NUKE graph, as read from the files MSBuild says are compiled, and Tamp's, and nothing
    /// was met that was not recognised. That is not proof that the builds are equivalent.
    /// </summary>
    public const string Match = "match";

    /// <summary>No difference in what could be compared, but <see cref="GraphParity.Caveats"/> names what could not be.</summary>
    public const string MatchWithGaps = "match-with-gaps";

    public const string Different = "different";
}

/// <summary>What kind of difference a <see cref="TargetDifference"/> is.</summary>
internal static class ParityKind
{
    /// <summary>NUKE declared the target, or named it in an edge; Tamp's graph has no target of that name.</summary>
    public const string MissingInTamp = "missing-in-tamp";

    /// <summary>Tamp's graph has the target; the NUKE source neither declared it nor named it.</summary>
    public const string ExtraInTamp = "extra-in-tamp";

    /// <summary>The target is in both graphs and its edges differ.</summary>
    public const string Edges = "edges";

    /// <summary>NUKE ran the target when none was named; Tamp does not.</summary>
    public const string DefaultMissingInTamp = "default-missing-in-tamp";

    /// <summary>Tamp runs the target when none is named; NUKE did not.</summary>
    public const string DefaultExtraInTamp = "default-extra-in-tamp";
}

/// <summary>
/// The edges of one kind that differ on a target. <c>Edge</c> is <c>dependsOn</c>, <c>after</c> or
/// <c>triggers</c>: the three directions every edge is compared in (see <see cref="GraphParity"/>).
/// </summary>
internal sealed record EdgeDifference(string Edge, IReadOnlyList<string> MissingInTamp, IReadOnlyList<string> ExtraInTamp);

/// <summary>One target that is not the same in both graphs. <c>Kind</c> is one of <see cref="ParityKind"/>.</summary>
internal sealed record TargetDifference(string Target, string Kind, IReadOnlyList<EdgeDifference>? Edges = null);

/// <summary>
/// The graph-parity diff: NUKE's recorded graph against Tamp's current one, per target. Empty
/// <see cref="Differences"/> means the two agree only when there are no <see cref="Caveats"/> either.
/// <para>
/// Edges are compared by what they mean, not by which target they were written on. Each is put in one
/// direction first: <c>A.DependentFor(B)</c> is <c>B dependsOn A</c>; <c>A.Before(B)</c> is <c>B after A</c>;
/// <c>A.TriggeredBy(B)</c> is <c>B triggers A</c>. So restating an edge on its other end is not a difference.
/// </para>
/// </summary>
internal sealed record GraphParity
{
    /// <summary>Targets the NUKE source declares.</summary>
    public int NukeTargets { get; init; }

    public int TampTargets { get; init; }

    public IReadOnlyList<TargetDifference> Differences { get; init; } = [];

    /// <summary>What could not be compared: a difference there is not in <see cref="Differences"/>.</summary>
    public IReadOnlyList<string> Caveats { get; init; } = [];

    /// <summary>One of <see cref="ParityStatus"/>.</summary>
    public string Status => Differences.Count > 0 ? ParityStatus.Different : Caveats.Count > 0 ? ParityStatus.MatchWithGaps : ParityStatus.Match;

    public const string DependsOn = "dependsOn";
    public const string After = "after";
    public const string Triggers = "triggers";

    private static readonly string[] EdgeKinds = [DependsOn, After, Triggers];

    public static GraphParity Compare(NukeTargetGraph nuke, TampTargetGraph tamp)
    {
        var nukeEdges = new EdgeSet();
        var optional = new EdgeSet();
        foreach (var t in nuke.Targets)
        {
            foreach (var o in t.Optional) AddOptional(optional, t.Name, o);
            foreach (var x in t.DependsOn) nukeEdges.Add(DependsOn, t.Name, x);
            foreach (var x in t.DependentFor) nukeEdges.Add(DependsOn, x, t.Name);
            foreach (var x in t.After) nukeEdges.Add(After, t.Name, x);
            foreach (var x in t.Before) nukeEdges.Add(After, x, t.Name);
            foreach (var x in t.Triggers) nukeEdges.Add(Triggers, t.Name, x);
            foreach (var x in t.TriggeredBy) nukeEdges.Add(Triggers, x, t.Name);
        }

        var tampEdges = new EdgeSet();
        foreach (var t in tamp.Targets)
        {
            foreach (var x in t.DependsOn) tampEdges.Add(DependsOn, t.Name, x);
            foreach (var x in t.OrderAfter) tampEdges.Add(After, t.Name, x);
            foreach (var x in t.OrderBefore) tampEdges.Add(After, x, t.Name);
            foreach (var x in t.Triggers) tampEdges.Add(Triggers, t.Name, x);
            foreach (var x in t.TriggeredBy) tampEdges.Add(Triggers, x, t.Name);
        }

        var declared = nuke.Targets.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        // A target the NUKE source names in an edge existed in NUKE even when the source doesn't declare it
        // (a component's target): it is not "extra" in Tamp, and it is missing there when Tamp has none.
        var known = new HashSet<string>(declared, StringComparer.Ordinal);
        known.UnionWith(nukeEdges.Names);
        known.UnionWith(nuke.DefaultTargets ?? []);
        // Named only by a Try* call: it may never have been in the NUKE build, so it is neither missing nor extra.
        var perhaps = optional.Names.Where(n => !known.Contains(n)).ToHashSet(StringComparer.Ordinal);
        var inTamp = tamp.Targets.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        // The way to keep several default targets, or one a component declares: a target of Tamp's own that only depends on them.
        var standIn = nuke.DefaultTargets is { Count: > 0 } wanted && tamp.Defaults is [var only] && !known.Contains(only)
            && tampEdges.Of(DependsOn, only).ToHashSet(StringComparer.Ordinal).SetEquals(wanted) && !tampEdges.Touches(only, except: DependsOn) ? only : null;

        var differences = new List<TargetDifference>();
        foreach (var name in known.Union(inTamp).Where(n => !perhaps.Contains(n) && n != standIn).Order(StringComparer.Ordinal))
        {
            if (!inTamp.Contains(name))
            {
                differences.Add(new TargetDifference(name, ParityKind.MissingInTamp));
                continue;
            }
            if (!known.Contains(name))
            {
                differences.Add(new TargetDifference(name, ParityKind.ExtraInTamp));
                continue;
            }

            var edges = new List<EdgeDifference>();
            foreach (var kind in EdgeKinds)
            {
                var before = nukeEdges.Of(kind, name);
                var now = tampEdges.Of(kind, name);
                var missing = before.Except(now, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
                // What NUKE gave a target it did not declare in the source is unknown, so nothing Tamp has on it is "extra".
                var extra = declared.Contains(name)
                    ? now.Except(before, StringComparer.Ordinal).Except(optional.Of(kind, name), StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList()
                    : [];
                if (missing.Count > 0 || extra.Count > 0) edges.Add(new EdgeDifference(kind, missing, extra));
            }
            if (edges.Count > 0) differences.Add(new TargetDifference(name, ParityKind.Edges, edges));
        }
        if (nuke.DefaultTargets is { } ranInNuke && tamp.Defaults is { } runInTamp && standIn is null)
        {
            differences.AddRange(ranInNuke.Except(runInTamp, StringComparer.Ordinal).Where(inTamp.Contains).Select(t => new TargetDifference(t, ParityKind.DefaultMissingInTamp)));
            differences.AddRange(runInTamp.Except(ranInNuke, StringComparer.Ordinal).Where(known.Contains).Select(t => new TargetDifference(t, ParityKind.DefaultExtraInTamp)));
        }

        return new GraphParity
        {
            NukeTargets = nuke.Targets.Count,
            TampTargets = tamp.Targets.Count,
            Differences = differences,
            Caveats = [.. CaveatsOf(nuke, optional.Except(nukeEdges).Except(tampEdges)),
                .. nuke.DefaultTargets is null && nuke.Gaps.Count == 0 ? ["The recorded NUKE graph does not say what NUKE's default target was."] : Array.Empty<string>(),
                .. tamp.Defaults is null ? ["Tamp's target list does not say what its default target is, so it was not compared."] : Array.Empty<string>(),
                .. standIn is null ? Array.Empty<string>() : [$"Tamp's default target {standIn} stands in for NUKE's ({string.Join(", ", nuke.DefaultTargets!)}): it is not in the NUKE graph, and depends on exactly those."]],
        };
    }

    private static void AddOptional(EdgeSet edges, string target, OptionalEdge o)
    {
        switch (o.Edge)
        {
            case "dependsOn": edges.Add(DependsOn, target, o.Target); break;
            case "dependentFor": edges.Add(DependsOn, o.Target, target); break;
            case "after": edges.Add(After, target, o.Target); break;
            case "before": edges.Add(After, o.Target, target); break;
            case "triggers": edges.Add(Triggers, target, o.Target); break;
            case "triggeredBy": edges.Add(Triggers, o.Target, target); break;
        }
    }

    private static List<string> CaveatsOf(NukeTargetGraph nuke, EdgeSet notInTamp)
    {
        var caveats = new List<string>();
        if (nuke.InheritedFrom.Count > 0)
            caveats.Add(
                $"The NUKE build class also took members from {string.Join(", ", nuke.InheritedFrom)}, declared outside the build's source. "
                + "Targets and edges they brought in are not in the recorded NUKE graph. One that is MISSING in Tamp is therefore not detected: "
                + "check each component's targets by hand. One that Tamp has from the matching component is listed as extra-in-tamp.");
        foreach (var t in nuke.Targets.Where(t => t.Unresolved.Count > 0))
            caveats.Add(
                $"NUKE target {t.Name}: {string.Join(" ", t.Unresolved)} could not be read from the source, "
                + "so the edges it declared are not in the recorded NUKE graph, and one that is missing in Tamp is not detected.");
        foreach (var gap in nuke.Gaps)
            caveats.Add($"In the NUKE source: {gap} What that hides, and Tamp has lost, is not detected.");
        foreach (var (kind, target, other) in notInTamp.All)
            caveats.Add(
                $"NUKE's {target} {kind} {other} was a Try* call, which counts only when the build has {other}. Tamp has no such edge. "
                + "If the NUKE build had that component, the edge was lost.");
        return caveats;
    }

    // Edges in one direction each: (kind, the target the edge is listed on) -> the targets at its other end.
    private sealed class EdgeSet
    {
        private readonly Dictionary<(string Kind, string Target), HashSet<string>> _edges = [];

        public HashSet<string> Names { get; } = new(StringComparer.Ordinal);

        public void Add(string kind, string target, string other)
        {
            if (!_edges.TryGetValue((kind, target), out var set))
                _edges[(kind, target)] = set = new HashSet<string>(StringComparer.Ordinal);
            set.Add(other);
            Names.Add(target);
            Names.Add(other);
        }

        // An edge of another kind, or one of any kind on another target that leads to this one.
        public bool Touches(string target, string except) => All.Any(e => (e.Target == target && e.Kind != except) || e.Other == target);

        public IEnumerable<(string Kind, string Target, string Other)> All =>
            _edges.SelectMany(e => e.Value.Select(other => (e.Key.Kind, e.Key.Target, Other: other)))
                .OrderBy(e => e.Target, StringComparer.Ordinal).ThenBy(e => e.Kind, StringComparer.Ordinal).ThenBy(e => e.Other, StringComparer.Ordinal);

        public EdgeSet Except(EdgeSet others)
        {
            var left = new EdgeSet();
            foreach (var (kind, target, other) in All)
                if (!others.Of(kind, target).Contains(other, StringComparer.Ordinal)) left.Add(kind, target, other);
            return left;
        }

        public IReadOnlyCollection<string> Of(string kind, string target) =>
            _edges.TryGetValue((kind, target), out var set) ? set : [];
    }
}

// A report or a catalog written by another version is read as far as it makes sense: a missing or mistyped value is its default.
file static class Json
{
    public static string? Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? String(p) : null;

    // Half of an escaped surrogate pair parses, and throws when it is read (ReportFile.Open says so for a report).
    public static string? String(JsonElement e)
    {
        try { return e.GetString(); }
        catch (InvalidOperationException) { return null; }
    }

    public static int Number(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var n) ? n : 0;

    public static List<JsonElement> Items(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Array ? p.EnumerateArray().ToList() : [];

    public static List<string> Names(JsonElement e, string name) =>
        Items(e, name).Where(i => i.ValueKind == JsonValueKind.String).Select(String).OfType<string>().ToList();
}
