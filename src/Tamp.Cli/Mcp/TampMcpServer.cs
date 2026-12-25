using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Tamp.Cli.Mcp;

/// <summary>
/// The <c>tamp mcp</c> server (#22): exposes the build graph to an agent over MCP (stdio).
/// Read tools (<c>list_targets</c> / <c>describe_target</c> / <c>plan</c> / <c>get_result</c> /
/// <c>get_log</c>) need no elevation; <c>run_target</c> drives the build under agent enforcement
/// (default-deny side effects, #20) unless elevated. The migration loop's two read tools (#199),
/// <c>compile_diagnostics</c> and <c>migration_status</c>, are in <see cref="MigrationTools"/>. All logic lives in
/// <see cref="TampMcpTools"/> and <see cref="MigrationTools"/>; this is the transport wiring.
/// </summary>
internal static class TampMcpServer
{
    public static async Task<int> RunAsync(string buildProject)
    {
        var builder = Host.CreateApplicationBuilder();
        // stdio is the MCP transport — keep stdout clean; route any logs to stderr.
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = Microsoft.Extensions.Logging.LogLevel.Trace);

        // A running build is interrupted when the server has to stop, and gets its time to clean up.
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = BuildProjectInvoker.ServerStopLimit);

        builder.Services.AddSingleton<IBuildInvoker>(new BuildProjectInvoker(buildProject));
        builder.Services.AddSingleton<TampMcpTools>();
        builder.Services.AddSingleton(MigrationWorkspace.For(buildProject));
        builder.Services.AddSingleton<IMigrateInvoker, ForwardingMigrateInvoker>();
        builder.Services.AddSingleton<MigrationTools>();
        builder.Services.AddSingleton<TampMcpToolset>();
        builder.Services
            .AddMcpServer()
            .WithStdioServerTransport()
            .WithTools<TampMcpToolset>();

        using var host = builder.Build();
        // The end of our input is the client gone. The SDK then waits for the tool calls that are still running, and drops
        // their answers. Stopping the host cancels them.
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        _ = host.Services.GetRequiredService<ITransport>().MessageReader.Completion.ContinueWith(_ => lifetime.StopApplication(), TaskScheduler.Default);
        await host.RunAsync();
        return 0;
    }
}

/// <summary>MCP tool surface (#22, #199) — thin delegation to <see cref="TampMcpTools"/> and <see cref="MigrationTools"/>.</summary>
[McpServerToolType]
internal sealed class TampMcpToolset
{
    private readonly TampMcpTools _tools;
    private readonly MigrationTools _migration;

    public TampMcpToolset(TampMcpTools tools, MigrationTools migration)
    {
        _tools = tools;
        _migration = migration;
    }

    // The text is the tool's JSON either way; an error object is marked as an error for a client that does not read it.
    private static CallToolResult Reply(string answer) => new()
    {
        Content = [new TextContentBlock { Text = answer }],
        IsError = TampMcpTools.IsError(answer) ? true : null,
    };

    // One check for every tool that starts the build (BuildGuard).
    private const string Starts =
        "Compiles the build project first, and starts it only when no NUKE package is resolved and its Main can be followed to "
        + "TampBuild.Execute<T> through code this tool can read; otherwise the reason is returned.";

    [McpServerTool(Name = "list_targets"), Description("List the build's targets with their dependencies, produced artifacts, and capability tier (JSON). " + Starts)]
    public CallToolResult ListTargets(CancellationToken cancel) => Reply(_tools.ListTargets(cancel));

    [McpServerTool(Name = "describe_target"), Description("Describe one target: inputs/outputs, dependencies, and capability tier (JSON). " + Starts)]
    public CallToolResult DescribeTarget([Description("The target name.")] string name, CancellationToken cancel) => Reply(_tools.DescribeTarget(name, cancel));

    [McpServerTool(Name = "plan"), Description("Show the resolved execution order (DAG slice) for a target without running any target (JSON). " + Starts)]
    public CallToolResult Plan([Description("The target to plan.")] string target, CancellationToken cancel) => Reply(_tools.Plan(target, cancel));

    [McpServerTool(Name = "run_target"), Description("Run a target under agent capability enforcement (side-effectful work is denied unless allowSideEffects=true). Returns an exit + per-target summary. Cancelling the request interrupts the build, which runs its cleanup targets and ends. " + Starts)]
    public CallToolResult RunTarget(
        [Description("The target to run.")] string target,
        [Description("Elevate to permit side-effectful work (publish/deploy/secret-reveal). Default false.")] bool allowSideEffects = false,
        CancellationToken cancel = default)
        => Reply(_tools.RunTarget(target, allowSideEffects, cancel));

    [McpServerTool(Name = "get_result"), Description("The typed result of a target from the last run_target: status, outputs (path/hash/kind), inputsHash, remedy (JSON).")]
    public CallToolResult GetResult([Description("The target name.")] string target) => Reply(_tools.GetResult(target));

    [McpServerTool(Name = "get_log"), Description("The per-target log from the last run_target: tool invocations and, on failure, the captured output tail (JSON).")]
    public CallToolResult GetLog([Description("The target name.")] string target) => Reply(_tools.GetLog(target));

    internal const string CompileDiagnosticsDescription =
        "NUKE-to-Tamp migration loop: compile the build project as it stands and return its compiler errors, each tied to the "
        + "// TAMP-MIGRATE(rule-id) marker that accounts for it, or to none. Read-only for your source: it runs "
        + "`tamp migrate nuke --dry-run --verify`, which changes no source file but does write tamp-migration.json and "
        + "tamp-migration.md at the repository root and the build project's bin/ and obj/, restores the build's packages, and "
        + "fetches the Tamp.Migrate tool (.NET 10 SDK). Compiling builds the repository's build project, which executes that "
        + "repository's MSBuild targets, analyzers and source generators. A build that compiles is then run with --list and with --plan, which run no target but do "
        + "run the build class's constructor and field initializers and fill in its injected members ([NuGetPackage] installs its tool); one that can't be shown to be Tamp's is not run. "
        + "Returns JSON: status (clean: it compiles and starts, and start.notChecked, if there, says what is not known | flagged: every error has a marker | "
        + "unflagged: at least one has none | incomplete: the compiler stopped early and the list is partial, not a pass | "
        + "not-compiled: the build never reached the compiler, ran out of time or its output could not be read to the end, and nothing was counted, not a pass | "
        + "does-not-start: it compiles and --list failed, or its [Solution] can't be loaded, so every run of a target fails | start-not-verified: it compiles and it is not known whether it starts, not a pass | not-run: the check itself "
        + "could not be made (the tool could not be fetched, crashed, ran out of time, or tamp-migration.json is damaged), which "
        + "says nothing about the build), project, complete, errors, "
        + "underMarker, atDeclaration, unflagged, diagnostics[] {file (repository-relative; a file elsewhere is (outside the repository), one the build generated is cut short), line, column, endLine, endColumn "
        + "(1-based, end exclusive), id, message (the compiler's text for an error in a source file of the repository; withheld, and saying so, for any other), flaggedBy {via: marker | declaration | build-project, ruleId, file, line} or null "
        + "when no marker accounts for it}, returned, truncated, unflaggedOnly. Also notVerified (why, when incomplete, "
        + "not-compiled, start-not-verified or not-run), start {outcome: started | failed | not-verified, exitCode, exceptionType, message, reason} for a build that compiles, buildErrors[] (not-compiled: error ids, with a fixed explanation for well-known ones), and generatedSources with generatedSourcesIncluded when the build uses "
        + "source generators (false: the counts are an upper bound). Unflagged errors are listed first.";

    internal const string MigrationStatusDescription =
        "NUKE-to-Tamp migration loop: where the migration stands, from tamp-migration.json plus the source as it is now. Changes "
        + "no source file. To read Tamp's graph it restores, builds and runs the migrated build project to list its targets (bin/, "
        + "obj/), as list_targets does; a build that can't be shown to be Tamp's (one that is still NUKE's, say) is not run, and parity is unavailable with the reason. Returns JSON: "
        + "report {path, exists, problem: why it can't be read}; markers {count, byRule[] "
        + "{ruleId, count}, items[] {file, line, ruleId, text}, truncated}: the // TAMP-MIGRATE(rule-id) comments in the "
        + "build's source now (this list decides what is left, not the marker lists in the report, which are one run's); verify {status, unflagged, errors, takenAt, freshness: current | stale | unknown, note}: the last "
        + "compile_diagnostics / --verify result in the report, status \"none\" when there is none. freshness current means only that the inputs this tool records are unchanged: every file under "
        + "the build directory except the projects' own bin/ and obj/, and the MSBuild, NuGet, SDK and .editorconfig files above it, up to the "
        + "filesystem root. It is unknown when the compile read another file. compile_diagnostics is the authority: run it again "
        + "before relying on a result for anything that matters, such as calling the migration done; parity {status: match | match-with-gaps | different | unavailable, reason, "
        + "nukeTargets, tampTargets, differences[] {target, kind: missing-in-tamp | extra-in-tamp | edges | default-missing-in-tamp | default-extra-in-tamp, edges[] {edge: "
        + "dependsOn | after | triggers, missingInTamp[], extraInTamp[]}}, caveats[]}: the NUKE target graph recorded at "
        + "migration time against Tamp's current graph. Edges are compared in one direction each, so A.Before(B) equals "
        + "B.After(A), A.TriggeredBy(B) equals B.Triggers(A), and A.DependentFor(B) equals B.DependsOn(A). match means no "
        + "difference was found between NUKE's graph, as read from the files MSBuild says are compiled, and Tamp's, and nothing "
        + "unrecognised was met. It is not proof of equivalence: the ground truth is NUKE's own --help output, recorded before migrating "
        + "(Phase 1 of docs/nuke-migration/agent-playbook.md). match-with-gaps means no difference was found but caveats[] names what could not be "
        + "compared, so something there may be lost. The migration is done when markers.count is 0, a compile_diagnostics run just now is clean, and "
        + "the targets agree with that --help output, with every difference and caveat checked by hand: a finished build that uses components "
        + "reports their targets as extra-in-tamp. Never remove a target or an edge only to reach match.";

    [McpServerTool(Name = "compile_diagnostics"), Description(CompileDiagnosticsDescription)]
    public string CompileDiagnostics(
        [Description("Return only the errors no marker accounts for. The counts still cover every error. Default false.")] bool unflaggedOnly = false,
        [Description("The most errors to return (default 50); the rest are counted and `truncated` is true.")] int maxDiagnostics = MigrationTools.DefaultMaxDiagnostics,
        [Description("How long the compile and the start may take together, in seconds (default 300). Past it the build is stopped and nothing is verified.")] int timeoutSeconds = MigrationTools.DefaultTimeoutSeconds,
        CancellationToken cancel = default)
        => _migration.CompileDiagnostics(unflaggedOnly, maxDiagnostics, timeoutSeconds, cancel);

    [McpServerTool(Name = "migration_status"), Description(MigrationStatusDescription)]
    public string MigrationStatus(
        [Description("The most markers to list (default 100); all of them are counted and `truncated` says when some are not listed.")] int maxMarkers = MigrationTools.DefaultMaxMarkers,
        CancellationToken cancel = default)
        => _migration.MigrationStatus(maxMarkers, cancel);
}
