using System.Text.Json;
using Tamp;

namespace Tamp.Cli.Mcp;

/// <summary>
/// Runs the build project on behalf of the MCP tools. The real implementation shells to
/// the located build project (as the CLI already does); tests inject a fake.
/// </summary>
internal interface IBuildInvoker
{
    (int ExitCode, string Stdout, string Stderr) Run(IReadOnlyList<string> args, CancellationToken cancel = default);
}

/// <summary>
/// The #22 MCP control-surface logic — pure and transport-agnostic (no MCP SDK types),
/// so it's unit-testable with a fake <see cref="IBuildInvoker"/>. The SDK wiring is a thin
/// layer over this. Read tools need no elevation; <see cref="RunTarget"/> drives the build
/// under <c>--enforce=agent</c> (default-deny side effects, #20) unless elevated.
/// </summary>
internal sealed class TampMcpTools
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };
    private readonly IBuildInvoker _invoker;
    private IReadOnlyList<BuildEvent> _lastRunEvents = Array.Empty<BuildEvent>();
    private (string Target, int ExitCode, string Stderr)? _lastRun;

    public TampMcpTools(IBuildInvoker invoker) => _invoker = invoker ?? throw new ArgumentNullException(nameof(invoker));

    /// <summary>The full target catalog as JSON (targets with deps / produces / capability, parameters).</summary>
    public string ListTargets(CancellationToken cancel = default) => Read("list its targets", "targets", cancel, "--list", "--all", "--format", "json");

    // The JSON document the build printed, or an error object: the build was not run, it failed, or it printed something else (#322).
    private string Read(string task, string items, CancellationToken cancel, params string[] args)
    {
        var (exit, stdout, stderr) = _invoker.Run(args, cancel);
        if (exit == BuildProjectInvoker.NotRun) return Error(stderr);
        if (exit != 0) return Failed($"The build ended with exit code {exit} when it was asked to {task}. stderr has what it said.");
        return Document(stdout, items)
            ?? Failed($"The build ended with exit code 0 when it was asked to {task}, but did not print the JSON for it. stdout has what it printed instead.");

        string Failed(string error) => JsonSerializer.Serialize(new { error, exitCode = exit, stderr = Excerpt(stderr), stdout = Excerpt(stdout) }, Json);
    }

    private static string Error(string error) => JsonSerializer.Serialize(new { error }, Json);

    /// <summary>Whether <paramref name="answer"/> is an error object, one of those made here.</summary>
    internal static bool IsError(string answer) => answer.StartsWith("{\"error\":", StringComparison.Ordinal);

    /// <summary>The most characters of a build's output that go into an error.</summary>
    internal const int ExcerptLength = 4000;

    /// <summary>
    /// <paramref name="output"/> when it is short, else its first and last part: an exception's message is at the top,
    /// what a build says before it gives up at the bottom. Null when there is nothing in it. Without
    /// the masking commands (<see cref="WithoutMaskingCommands"/>).
    /// </summary>
    internal static string? Excerpt(string output)
    {
        var text = WithoutMaskingCommands(output);
        if (text.Length <= ExcerptLength) return text.Length == 0 ? null : text;
        const int half = ExcerptLength / 2;
        return $"{text[..half]}\n[... {text.Length - ExcerptLength} characters left out ...]\n{text[^half..]}";
    }

    /// <summary>
    /// What a build printed, without the commands with which a build on CI tells the CI server which values to mask: they
    /// contain those values.
    /// </summary>
    private static string WithoutMaskingCommands(string output)
        => string.Join('\n', output.Split('\n').Where(line => !IsMaskingCommand(line))).Trim();

    private static bool IsMaskingCommand(string line)
        => line.Contains("::add-mask::", StringComparison.Ordinal)
            || line.Contains("##vso[task.setsecret]", StringComparison.Ordinal)
            || line.Contains(";issecret=true]", StringComparison.Ordinal);

    /// <summary>
    /// The object with a list of named <paramref name="items"/> in what a build printed; null when there is none. It starts
    /// at the beginning of a line. The rest is dropped: a build's constructor or Main may print too. (The rule
    /// <c>migration_status</c> has, TampTargetGraph.ReadCatalog.)
    /// </summary>
    private static string? Document(string output, string items)
    {
        for (var at = output.StartsWith('\uFEFF') ? 1 : 0; at < output.Length;)
        {
            if (output[at] == '{' && Parse(output[at..], items) is { } document) return document;
            var newline = output.IndexOf('\n', at);
            if (newline < 0) break;
            at = newline + 1;
        }
        return null;
    }

    private static string? Parse(string text, string items)
    {
        var reader = new Utf8JsonReader(System.Text.Encoding.UTF8.GetBytes(text));
        try
        {
            using var document = JsonDocument.ParseValue(ref reader);
            var root = document.RootElement;
            return root.TryGetProperty(items, out var list) && list.ValueKind == JsonValueKind.Array
                && list.EnumerateArray().All(i => i.ValueKind == JsonValueKind.Object && i.TryGetProperty("name", out var name) && name.GetString() is not null)
                    ? root.GetRawText() : null;
        }
        // InvalidOperationException: a name that is not a string, or not Unicode.
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return null; }
    }

    /// <summary>A single target's catalog entry (inputs/outputs/deps/capability tier), or an error object if unknown.</summary>
    public string DescribeTarget(string name, CancellationToken cancel = default)
    {
        var catalog = ListTargets(cancel);
        if (IsError(catalog)) return catalog;
        using var doc = JsonDocument.Parse(catalog);
        foreach (var t in doc.RootElement.GetProperty("targets").EnumerateArray())
            if (t.GetProperty("name").GetString() == name)
                return t.GetRawText();
        return Error($"unknown target '{name}'");
    }

    /// <summary>The resolved execution order for a target (DAG slice), without running anything.</summary>
    public string Plan(string target, CancellationToken cancel = default) => NotATarget(target)
        ?? Read($"plan '{target}'", "order", cancel, target, "--plan", "--format", "json");

    // The target goes on the build's command line, where one of these would be an option (#242): an error object for it, else null.
    private static string? NotATarget(string target) => target.StartsWith('-') || target == "/?"
        ? Error($"'{target}' is not a target name but would be read as an option. Nothing was run.") : null;

    /// <summary>
    /// Run a target under agent enforcement (default-deny side effects unless
    /// <paramref name="allowSideEffects"/>). Captures the canonical event stream for
    /// <see cref="GetResult"/> / <see cref="GetLog"/>; returns an exit + per-target summary. When
    /// <paramref name="cancel"/> is cancelled the build is interrupted, and what it did until then is kept all the same.
    /// </summary>
    public string RunTarget(string target, bool allowSideEffects = false, CancellationToken cancel = default)
    {
        if (NotATarget(target) is { } refused) return refused;

        var eventsFile = Path.Combine(Path.GetTempPath(), $"tamp-mcp-{Guid.NewGuid():N}.ndjson");
        // #23: --capture-logs so get_log can lazily fetch the one failing target's full log
        // from .tamp/logs/<buildId>/<target>.log instead of holding the whole output stream.
        var args = new List<string> { target, "--enforce", "agent", "--reporter", "json", "--events", eventsFile, "--capture-logs" };
        if (allowSideEffects) args.Add("--allow-side-effects");

        var (exit, stdout, stderr) = _invoker.Run(args, cancel);
        _lastRunEvents = ReadEvents(eventsFile);
        _lastRun = (target, exit, stderr);

        var finished = _lastRunEvents
            .Where(e => e.Type == BuildEventTypes.TargetFinished && e.Payload is TargetFinishedPayload)
            .Select(e => (TargetFinishedPayload)e.Payload)
            .Select(p => new { target = p.Target, status = p.Status, remedy = p.Remedy })
            .ToList();
        var blocked = _lastRunEvents.Any(e => e.Type == BuildEventTypes.GateEvaluated
            && e.Payload is GateEvaluatedPayload g && g.Blocks);
        // #125: succeeded | failed | cancelled, plus why for an interrupted run.
        var build = _lastRunEvents.LastOrDefault(e => e.Type == BuildEventTypes.BuildFinished)?.Payload as BuildFinishedPayload;

        return JsonSerializer.Serialize(new
        {
            target,
            exitCode = exit,
            status = build?.Status,
            reason = build?.Reason,
            blockedByCapability = blocked,
            targets = finished,
            stderr = WithoutMaskingCommands(stderr) is { Length: > 0 } said ? said : null,
            // Normally the event stream, which is read from the file. A build that failed before its first event may have said why here.
            stdout = exit != 0 && _lastRunEvents.Count == 0 ? Excerpt(stdout) : null,
        }, Json);
    }

    /// <summary>The typed result (#12) for a target from the last <see cref="RunTarget"/> — status, outputs, inputsHash, remedy.</summary>
    public string GetResult(string target)
    {
        var e = _lastRunEvents.LastOrDefault(x => x.Type == BuildEventTypes.TargetFinished
            && x.Payload is TargetFinishedPayload p && p.Target == target);
        return e is null ? NoResult(target) : BuildEventJson.Serialize(e);
    }

    // A killed build has no result for the target it was at. Nobody has had the answer of a run_target that was cancelled, so
    // what became of it is said here (#358).
    private string NoResult(string target)
    {
        if (_lastRun is not { } run || (run.Target != target && !_lastRunEvents.Any(e => e.TargetId == target)))
            return Error($"no result for '{target}' — run_target first");
        return run.ExitCode == BuildProjectInvoker.NotRun
            ? Error($"no result for '{target}': the build was not run by the last run_target. {Excerpt(run.Stderr)}")
            : JsonSerializer.Serialize(new
            {
                error = $"no result for '{target}': the last run_target ended with exit code {run.ExitCode} and left none. stderr has what it said.",
                exitCode = run.ExitCode,
                stderr = Excerpt(run.Stderr),
            }, Json);
    }

    /// <summary>
    /// The per-target log from the last <see cref="RunTarget"/> (#23 agent economics). Prefers the
    /// full addressable per-target log file (<c>.tamp/logs/&lt;buildId&gt;/&lt;target&gt;.log</c>, redacted)
    /// captured under <c>--capture-logs</c>; falls back to the event-derived tool list + failure tail
    /// when no file was captured. Lets an agent fetch one failing log lazily rather than hold the stream.
    /// </summary>
    public string GetLog(string target)
    {
        var forTarget = _lastRunEvents.Where(e => e.TargetId == target).ToList();
        if (forTarget.Count == 0) return Error($"no log for '{target}' — run_target first");

        var finished = forTarget.LastOrDefault(e => e.Type == BuildEventTypes.TargetFinished)?.Payload as TargetFinishedPayload;

        // #23: prefer the full captured log file when present. Its path is relative to the build's own root, which the build
        // reports: TampBuild.RootDirectory is, in this process, the root of wherever the tool is installed (#242).
        var root = _lastRunEvents.Select(e => e.Payload).OfType<BuildStartedPayload>().FirstOrDefault()?.Worktree;
        if (finished?.LogPath is { } rel && root is not null && Path.Combine(root, rel) is var full && File.Exists(full))
        {
            try
            {
                return JsonSerializer.Serialize(new { target, logPath = rel, log = File.ReadAllText(full) }, Json);
            }
            catch { /* fall through to the event tail */ }
        }

        var tools = forTarget.Where(e => e.Type == BuildEventTypes.ToolExited && e.Payload is ToolExitedPayload)
            .Select(e => (ToolExitedPayload)e.Payload)
            .Select(p => new { tool = p.Tool, exitCode = p.ExitCode, durationMs = p.DurationMs })
            .ToList();

        return JsonSerializer.Serialize(new
        {
            target,
            tools,
            outputTail = finished?.OutputTail,
            logPath = finished?.LogPath,
            note = "no captured log file (run without --capture-logs, or it was unavailable); showing the last run's event tail.",
        }, Json);
    }

    private static IReadOnlyList<BuildEvent> ReadEvents(string path)
    {
        if (!File.Exists(path)) return Array.Empty<BuildEvent>();
        try
        {
            var events = new List<BuildEvent>();
            foreach (var line in File.ReadAllLines(path))
            {
                var t = line.Trim();
                if (t.Length == 0) continue;
                if (BuildEventJson.Deserialize(t) is { } e) events.Add(e);
            }
            return events;
        }
        catch { return Array.Empty<BuildEvent>(); }
        finally { try { File.Delete(path); } catch { /* best effort */ } }
    }
}
