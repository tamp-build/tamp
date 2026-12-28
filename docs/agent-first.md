---
title: Agent-first
description: Tamp's machine output channel and control surface for agentic development.
---

# Agent-first — the machine output channel

Tamp was designed for a world that arrived while it was being built: one where the thing
reading your build output is increasingly **not a human scrolling a terminal, but an agent
deciding what to do next.**

When Tamp started, a build tool had one audience. It printed to a console, a person read the
console, and the person decided whether the build was good. Every build tool in .NET —
MSBuild, Cake, NUKE — is shaped by that assumption: text first, structure bolted on afterward
(MSBuild's binlog is structured, but it is a post-hoc artifact, not the primary channel).

A year of building software alongside coding agents changed the assumption. The author's own
work is now agentic across several projects at once — N agents in N git worktrees, each
editing, building, and retrying constantly. In that world the build tool has a **second
first-class consumer**, and that consumer has different needs than a human:

- It reads **structure**, not prose. A regex over console text is a fork waiting to break.
- It works in **parallel** with other agents and with you — so the build must be collision-free
  by construction, and every result must say **who** produced it.
- It pays for its context **by the token**, so terse, addressable output beats a firehose.
- It shouldn't be able to **deploy to production by accident** while iterating on a test.
- It wants to **call the build like an API** — list targets, plan a slice, run one, read the
  typed result — not screen-scrape a CLI.

Tamp's answer is one rule, applied everywhere: **emit structure first, render text second.**
The human console is a *view* of a single canonical event stream — never a separate code path.
This is the whole of [ADR 0019](adr/0019-agent-first-toolchain.md); what follows is the surface
it produces. Everything here is **additive and opt-in** — the human console is still the
default, and every existing consumer keeps working untouched.

---

## The canonical event stream

Every build fact — build/target lifecycle, each tool invocation and exit, diagnostics,
produced artifacts, capability gates, secret-access requests — is emitted **once** as a typed
`BuildEvent`, then projected to each consumer. The human console, the `IBuildReporter` surface,
and the ADR-0018 OpenTelemetry spans/meters are all *projections* of that one stream, not
parallel emitters. (Removing the last hand-synced dual-path — the old `TampDiagnostics`
emission — was the unnumbered prerequisite for the whole initiative.)

Turn on the agent channel with a flag or an env var; it writes newline-delimited JSON
(NDJSON, one event per line, LF, UTF-8, flushed per line) to a separate sink so the human
console is untouched:

```bash
dotnet tamp Ci --events build.ndjson       # or: TAMP_EVENTS=build.ndjson dotnet tamp Ci
dotnet tamp Ci --reporter=json             # quiet-JSON: the SAME canonical envelope, to stdout, human console suppressed
```

Both flags carry the **identical** envelope — `--events` to a file (additive, human console untouched),
`--reporter=json` to stdout (human console suppressed: framework decorations and target-body `Console`
writes are redirected off the stream). They can be combined; the stream fans out to both. There is one
schema, not two.

Each event carries a stable envelope: `type`, `buildId` / `runId`, `traceId` / `spanId` /
`parentSpanId` (so the stream reconstructs into a span tree), a monotonic `seq`, a `ts`, the
resolved `workerId` (see [Attribution](#attribution-by-construction)), and a typed payload.

## Typed target results + remedies

A finished target doesn't just say pass/fail. `target.finished` carries the structured result
an agent can act on without parsing logs:

- **`outputs`** — the artifacts the target produced (path + `sha256` + kind + size), synthesized
  from its declared `Produces` globs, with one `artifact.produced` event per file. **`Produces`
  globs are relative to the worktree root** (`RootDirectory`), not to the artifacts dir or the
  working dir. An absolute path under the root (`ArtifactsDirectory / "*.nupkg"`) is read as the
  root-relative glob, and the output is recorded root-relative. An existing directory stands for all
  files in it. For a path **outside** the root, absolute or `../`, nothing is recorded; the target succeeds with a console warning and a `diagnostic.emitted`
  (`ruleId: tamp.produces.outside_root`, level `warning`). A glob that matches **no files** yields empty `outputs` on a normal run, but
  is treated as a **missing artifact** by slice-running and **fail-closes `--from`** (see below) —
  so declare only what a target produces *unconditionally*, and put conditional outputs on the
  target that actually emits them. A target declaring **no** `Produces` omits the `outputs` key
  entirely (machine-distinct from `outputs: []` = declared-but-unmatched).
- **`inputsHash`** — the target's declared input hash (observability today; the migration
  primitive toward cache-aware execution). It **populates only when the target declares an
  `InputHash(...)` producer** (author-supplied, optional per ADR 0019); `null` otherwise is
  working-as-designed, not a defect. `outputs` and `remedy` populate automatically — this one is opt-in.
- **`remedy`** — on failure, a `{ class, reproduce, hint }`: a coarse class (`config` / `code` /
  …), a **command that re-runs just this failure** (e.g. `tamp Compile --rule CS0246`), and the
  reason. The agent gets a next action, not a stack trace to mine.

**Auditing `Produces` coverage.** A build that declares no `Produces` anywhere emits well-formed
events but records **zero artifacts** — an adoption that *looks* healthy with nil attestation
value. Two things surface the gap: (1) `tamp --list --format json` (and MCP `list_targets`)
report each target's **declared** `produces`, so coverage is a query, not a source grep; and
(2) a run that executes ≥1 target with **zero** `Produces` declared emits a build-level
`diagnostic.emitted` (`ruleId: tamp.produces.none`, level `note`) on the event stream — visible
to an attestation consumer, quiet on the human console.

## Reading the build outcome (exit codes)

`tamp` returns the **first failed target's exit code**; `0` only when every target succeeded. A
failed target aborts the build (later targets go `NotRun`) and the process exits non-zero — this
has always held for the default `Fatal` mode. `FailureMode.Continue` also **fails** the build
(records the target `Failed`, exits non-zero); it runs the *remaining* work but does **not** swallow
the failure (fixed in 1.15.0 — before, a `Continue` failure could report `Done` + exit 0).

**An interrupted build exits `128 + signal`**, on every OS: **130** (Ctrl+C / SIGINT), **143** (SIGTERM, e.g. a
CI cancel), **129** (SIGHUP, terminal closed). Those codes never mean a target failed; `build.finished` says
`status: "cancelled"` with the signal in `reason`. See [Interrupts](#interrupts-ctrlc-sigterm-sighup).

**Footgun:** piping or backgrounding the build can replace tamp's exit code with the pipe's —
`tamp Ci | tail`, `tamp Ci &`, or a CI wrapper reading the wrong process's status will see `0`
even on failure. Read the exit code from `tamp` **directly**, or — more robustly for automation —
key off **`build.finished.exitCode`** in the event stream (`--events` / `--reporter=json`), which
is immune to shell plumbing. Never infer pass/fail by scraping console text.

**Declarative dispatch is the exit-code-safe form.** Returning a `CommandPlan` from a target —
`Executes(() => DotNet.Test(...))` — lets the executor dispatch it, check the exit code, and fail
the target on non-zero (default `Fatal`). If instead you dispatch imperatively inside an
`Executes(Action)` body, `ProcessRunner.Execute(plan)` **returns** the exit code rather than
throwing — a body that ignores the return leaves a failing tool as a green target. Prefer the
declarative form; when a body must interleave a dispatch with other work, use
`ProcessRunner.Run(plan)`, which **throws** on non-zero so the target fails normally. Either way
the dispatch now emits canonical `tool.invoked` / `tool.exited` events (a bare
`ProcessRunner.Execute` used to be invisible on `--events`), and a target that finishes green
*despite* a non-zero tool exit raises a `tamp.tool.nonzero_ignored` note on the stream.

**A tool whose non-zero exit is a result, not a failure**, declares that on the plan:
`plan with { SuccessExitCodes = [0, 1] }`. The target succeeds on those codes and fails on every other
one, `ProcessRunner.Run` does the same, and `tool.exited.exitCode` still carries the real code. The
security pipeline uses it for `osv-scanner`, which exits `1` when it finds vulnerabilities.

## Interrupts (Ctrl+C, SIGTERM, SIGHUP)

`tamp` handles interrupts itself, so an interrupted build stops in an orderly way and says so on the stream:

1. **The first signal cancels the build.** `TampBuild.BuildCancellation` is cancelled. `ProcessRunner` kills the
   running tool's whole process tree (its own children too), and starts nothing new. A process the tool started
   and detached can be out of reach of the kill. The build does not wait for it: if the tool's output is still
   open 2 s after the kill, the build goes on and says so in the log (`its output is still open`).
2. **The running target finishes `cancelled`**, with `reason: "signal: SIGINT"` (no remedy, no failure handlers:
   nothing failed). Targets after it are `not_run` (`build cancelled (signal: SIGINT)`).
3. **Cleanup targets still run.** `AssuredAfterFailure` targets run as they do after a failure, but with a
   **fresh** token that cancels when the shutdown grace period ends (default **10 s**; `--shutdown-timeout
   <seconds>` / `TAMP_SHUTDOWN_TIMEOUT`). A cleanup target cut off by that is `cancelled`; one that genuinely
   fails is still `failure`.
4. **`build.finished`** is `status: "cancelled"`, `reason: "signal: SIGINT"`, `cancelled: <count>`, and the exit
   code is 128 + signal (above).
5. **A second signal, or the grace period running out, forces the exit:** child process trees are killed,
   `build.finished` is recorded with `reason: "...; forced exit"`, and the process exits at once.

The `tamp` command stays until the build it started has ended, and exits with the build's exit code. It also passes
on a SIGINT or SIGTERM that a supervisor sent to `tamp` alone, up to a second later; one sent to the whole process
group, as a terminal does, reaches the build directly and is not sent again. On Linux and macOS a signal that arrives
while the build project is still compiling stops it before any target has run, with exit code `128 + signal`.

**SIGTERM to the whole process group** (`timeout 600 tamp Ci`, systemd's default) forces the exit without cleanup:
`dotnet run` passes on a SIGTERM that the build already has, so the build counts two. Signal `tamp` alone
(`timeout --foreground`, `KillMode=mixed`), or use SIGINT.

Target bodies get the token as a parameter, or read it ambiently:

```csharp
Target Smoke => _ => _.Executes(async ct => await http.GetAsync(url, ct));   // stops promptly on Ctrl+C
// in a helper: await Task.Delay(delay, TampBuild.BuildCancellation);
```

It flows like `BuildEvents`, through the target's async continuations but not into threads a target starts
itself. Outside a run it is `CancellationToken.None`. `IBuildReporter.OnTargetCancelled` reports a cancelled
target; by default it forwards to `OnTargetNotRun`, so existing reporters keep working.

## Long-running services

Some targets start something that keeps running: a dev server, a storage emulator, a compose stack. The
service's process is still announced with `tool.invoked` / `tool.exited`, but those can't say "it's usable now"
or "it stopped on purpose". Two events do:

- **`service.ready`**: the service passed its readiness check. Carries `kind` (the wrapper's name for it, e.g.
  `heft-dev-server`), `url`, and optionally `port`, `pid`, `processStartTime` (UTC; with `pid` it identifies the
  process even if the PID is reused), `readinessProbe` (what answered the check) and `statePath` (a state file
  for readers outside the build). Never credentials or session state; `url` and `readinessProbe` go through the
  secret-redaction table.
- **`service.stopped`**: the service stopped, whether or not it became ready. `reason` is one of `requested`
  (stopped on purpose), `signal` (Ctrl+C, SIGTERM, SIGHUP), `exited` (it exited on its own, crash or failed
  start) or `timeout` (never became ready). Optional `pid`, `exitCode` and `durationMs`.

**Read `reason`, not the exit code.** A service stopped on purpose is usually killed, so its `tool.exited`
code is non-zero (137 on Linux) for what was a success.

### `ManagedProcess`: the usual way to run one

`ManagedProcess` starts a `CommandPlan`, waits until it's ready, and emits all four events on one command span,
parented to the target that started it:

```csharp
await using var api = await ManagedProcess.StartAsync(plan, new ManagedProcessOptions
{
    Kind = "api",
    Readiness = Readiness.Http(new Uri("http://localhost:5000/health")),   // or Tcp(host, port), OutputMatches(regex), When(check, "...")
    ServiceUrl = "http://localhost:5000/",
    Port = 5000,
});
```

- **Ready means the check passed.** `Readiness.Http` needs a success status, not just an open port, and
  `acceptLoopbackSelfSigned: true` accepts a dev server's self-signed certificate on loopback hosts only. If the
  process exits first, `StartAsync` throws with the last lines of its output (reason `exited`). If the check
  times out (`ReadyTimeout`, default 5 min), it throws `TimeoutException` (reason `timeout`).
- **Stopping kills the whole tree.** Dispose stops it with reason `requested`. On Unix, `GracefulStopTimeout`
  sends SIGTERM first. Stopping is idempotent and safe from several threads at once; a second caller waits for
  the first to finish.
- **The build is the backstop.** On Ctrl+C / SIGTERM / SIGHUP it is stopped immediately (reason `signal`). It may
  outlive its target (start a database in one target, test against it in the next), but anything still running
  when the build ends is stopped before `build.finished`.
- **It exiting on its own is recorded straight away** (reason `exited`). `HasExited` and `WaitForExitAsync` show it.

For a service `ManagedProcess` doesn't fit, emit the events yourself with `BuildEvents.ServiceReady(...)` /
`BuildEvents.ServiceStopped(...)`. Pass the command span `BuildEvents.ToolInvoked(plan)` returned, so all four
events share one span, and call it before you start the process: under `--enforce=agent` it throws for a
[side-effectful plan](#capability-tiers--correct-by-default). Those emitters flow through `AsyncLocal`, so call them from
the target's own flow, not from a signal handler; `ManagedProcess` handles that for you.

## `tamp mcp` — the control surface

`tamp mcp` runs Tamp as a [Model Context Protocol](https://modelcontextprotocol.io) server over
stdio, exposing the build graph as callable tools so an agent drives the build like an API
instead of screen-scraping the CLI:

| Tool | What it does |
|------|--------------|
| `list_targets` | the catalog — targets with deps, produced artifacts, capability tier |
| `describe_target` | one target's inputs/outputs/deps/capability |
| `plan` | the resolved execution order (DAG slice) for a target, without running anything |
| `run_target` | run a target **under agent capability enforcement** (see below) |
| `get_result` | the typed result of the last run (status, outputs, inputsHash, remedy) |
| `get_log` | the addressable per-target log from the last run |
| `compile_diagnostics` | NUKE migration: the build's compiler errors, each with the `TAMP-MIGRATE` marker that accounts for it, or none |
| `migration_status` | NUKE migration: markers left, the last verify result, and the NUKE graph against Tamp's |

Read tools need no elevation; `run_target` executes under default-deny side-effect
enforcement unless explicitly elevated.

**Entrypoint.** The MCP server is a verb of the **global `tamp` tool** — run `tamp mcp` from the
repo. It locates your build project and drives it for you; the tool calls above are answered from
your build's own graph. You do **not** run the build exe with an `mcp` argument
(`dotnet run --project build -- mcp` is not the server — the build exe hosts targets, not the MCP
protocol; doing so errors with a pointer here). This keeps the MCP SDK out of `Tamp.Core` and off
every satellite.

### Which builds are started

`list_targets`, `describe_target`, `plan`, `run_target` and `migration_status` compile the build project, and refuse to
start it unless all of these hold. `compile_diagnostics` and `tamp migrate nuke --verify` make the same check before they
start a build that compiles.

- it resolves the package `Tamp.Core` and none of NUKE's;
- its `Main` can be followed to `TampBuild.Execute<T>` through code the tool can read: the build's own code, a list of
  everyday .NET types, and `Tamp.*` packages. A use of any other type on the way is a refusal;
- its `Main` uses its arguments. One that calls `Execute<Build>(["Pack"])` would run `Pack` when asked for a list. That
  it passes them on unchanged is not checked.

A NUKE build would ignore Tamp's arguments and run its default target. On a refusal nothing is run and the reason is
returned: `{"error": "_build.csproj could not be shown to be a Tamp build, so it was not run: …"}` (from `run_target`,
exit code `-1` with the reason in `stderr`; from `migration_status`, parity `unavailable`). If your `Main` does more than
`Execute<Build>(args)`, move the rest into the build. A project with several target frameworks is refused too;
a `<TargetFrameworks>` with one entry is run for that one. On Linux
and macOS so is one that is, or references, a project reached through a symbolic link inside the repository: a restore
leaves out what such a project references. Of compile errors these tools name the id and the place only;
`compile_diagnostics` or `dotnet build` shows the messages.

The same places carry the error when the output of the compile, or of a list or plan, could not be read to its end within
30 seconds of the process ending, as when something it started still holds the output open. The part that was read is not
returned. A target that `run_target` ran keeps its own exit code and status, and `stderr` says that its text may be cut
short.

The check does not look at .NET startup hooks, at initializers of referenced assemblies, or at anything from
`Execute<T>` on, the build class's constructor included.

### What these checks are for

They protect against **accidents**: running a NUKE or half-migrated build by mistake, a secret from the environment that a
build tool happened to print ending up in an agent's context or a committed report, an agent trusting a result that is out
of date or incomplete. **They are not a sandbox against a repository that sets out to deceive.** Compiling a build project
already executes that repository's MSBuild targets, analyzers and source generators. Point these tools only at a
repository whose build you would run yourself.

### When the build fails

`list_targets`, `describe_target` and `plan` return the build's JSON and nothing else: text that the build prints before
or after it is left out. When there is no such JSON, they return an error object:

```json
{"error": "The build ended with exit code 1 when it was asked to plan 'Deploy'. stderr has what it said.",
 "exitCode": 1, "stderr": "tamp: Target 'Deploy' not found. Known: Ci, Pack, Test", "stdout": null}
```

- **The build ended with another exit code than 0**: an unknown target, an injected value that can't be resolved, an
  exception in the build class's constructor. The answer is an error even if the build had printed its JSON.
- **It ended with 0 but printed something else.** `stdout` has what it printed.
- `stderr` and `stdout` are what the build wrote, or null for nothing. Each is cut to its first and last 2,000 characters
  when it is longer than 4,000, with a note of how many were left out.
- **When the build was not run**, or was stopped, there is only `error`, with the reason (see above). `describe_target` for
  a target that is not in the list, and `get_result` and `get_log` without a run to read from, have only `error` too.
  When the last run ended without a result for the target, `get_result` adds its `exitCode` and `stderr`.
- **A `target` that starts with `-`** (or is `/?`) would be an option on the build's command line. `plan` and `run_target`
  refuse it, with only `error`, and start nothing. To permit side effects use `allowSideEffects`.

Every answer with an `error` is also marked `isError: true` in the MCP result. A failed build is not an error of
`run_target`: read its `exitCode` and `status`. Its `stdout` field is null unless the build failed without a single event,
and then has what the build printed, cut in the same way.

### Cancelling a run

A build does not outlive the wish for it. `run_target`'s build is interrupted when

- the client cancels the request (`notifications/cancelled`, which many clients also send when **their own time limit** for
  a tool call is over);
- the client goes away, which closes the server's standard input;
- the server gets SIGTERM, SIGINT or, on Windows, Ctrl+C.

It gets the [first signal](#interrupts-ctrlc-sigterm-sighup) of an ordinary interrupt: the running target is cancelled,
cleanup targets run within the grace period (10 s, or `TAMP_SHUTDOWN_TIMEOUT`), and the build ends. If it is still there
5 seconds after the grace period, its process tree is killed. The server exits once the build has ended. Further signals
to the server are not passed on, because clients end a server with several in a row. If the client kills the server before
the build has ended, the interrupted build finishes its cleanup on its own.

On Windows, a second `tamp` process has to press Ctrl+C on the build's console, and on a busy machine it can take seconds to
start. That time is not taken from the grace period, which begins when Ctrl+C has been sent. If it has not been sent within
the same time again (15 s by default: the grace period and the 5 seconds), the build is killed without it.

After a cancelled request the server goes on. `get_result` and `get_log` show how far the run got, with status `cancelled`.
If the build was killed, it has no result for the target it was at. `get_result` for that target, or for the one you asked
`run_target` for, then has an `error` with the `exitCode` (137) and `stderr`. The end of `stderr` says whether the build was
interrupted first.
A compile, a list, a plan or `compile_diagnostics` has nothing to clean up and is killed at once.

What this does not cover: a server that is killed outright (SIGKILL, Task Manager) can't pass anything on, so its build runs
to the end.

### The NUKE migration loop

Two read tools let an agent finish what [`tamp migrate nuke`](adr/0021-nuke-to-tamp-migration.md) left marked: resolve
a marker, call `compile_diagnostics`, call `migration_status`, repeat. The migration is done when no marker is left, a
`compile_diagnostics` run just now is `clean`, and the targets agree with NUKE's own `--help` output, recorded before the
migration, with every parity difference and caveat checked by hand: a finished build that uses components lists their
targets as `extra-in-tamp`. The [playbook](nuke-migration/agent-playbook.md) says how to read it.
Neither tool changes a source file.

Both run code from the repository. `compile_diagnostics` builds the build project, which executes the repository's
MSBuild targets, analyzers and source generators. If the build compiles and is
[shown to be a Tamp build](#which-builds-are-started), it is then run with `--list`, and if that works with
`--plan --format json`. Neither runs a target, but both run **the build class's constructor and field initializers, which
are the repository's own code**, and fill in its injected members, which for a `[NuGetPackage]` installs the tool. The build
gets your environment and no standard input. `migration_status` restores, builds and runs the migrated build
project to list its targets.

**`compile_diagnostics`** runs `tamp migrate nuke --dry-run --verify`. That writes `tamp-migration.json` and
`tamp-migration.md` at the repository root and the build's `bin/` and `obj/`, restores the build's packages, and fetches
the `Tamp.Migrate` tool (.NET 10 SDK). Arguments: `unflaggedOnly` (default `false`), `maxDiagnostics` (default 50),
`timeoutSeconds` (default 300).

```json
{
  "status": "unflagged",
  "project": "build/Build.csproj",
  "complete": true,
  "errors": 2, "underMarker": 1, "atDeclaration": 0, "unflagged": 1,
  "diagnostics": [
    { "file": "build/Build.cs", "line": 40, "column": 13, "endLine": 40, "endColumn": 31, "id": "CS0103",
      "message": "The name 'SharedBuildHelpers' does not exist in the current context", "flaggedBy": null },
    { "file": "build/Build.cs", "line": 20, "column": 9, "endLine": 20, "endColumn": 12, "id": "CS0103",
      "message": "The name 'Log' does not exist in the current context",
      "flaggedBy": { "via": "marker", "ruleId": "logging.serilog", "file": "build/Build.cs", "line": 19 } }
  ],
  "returned": 2, "truncated": false, "unflaggedOnly": false
}
```

| `status` | Meaning |
|---|---|
| `clean` | it compiles, and it starts: `--list` ran to its end. No target was run. If `start` has `notChecked`, an injected member could not be filled in on this machine, or that is not known |
| `flagged` | every error has a marker that accounts for it |
| `unflagged` | at least one error has none |
| `incomplete` | the compiler stopped early and the list is partial: **not a pass** |
| `not-compiled` | the build never reached the compiler, ran out of time, or its output could not be read to the end, so nothing was counted: **not a pass** |
| `does-not-start` | it compiles, and with `--list` it failed, so every run of it fails; or it lists its targets and Tamp can't load its `[Solution]`, so every run of a target fails. `start` has the exception |
| `start-not-verified` | it compiles, and it is not known whether it starts, because it was not started, ran past the time limit, or its output could not be read to the end: **not a pass** |
| `not-run` | the check itself could not be made: the tool could not be fetched, crashed, ran out of time or its output was cut off, or `tamp-migration.json` is damaged. It says nothing about the build |

The counts always cover every error; `unflaggedOnly` and `maxDiagnostics` bound the list only, and unflagged errors come
first. `via` is `marker`, `declaration` or `build-project`. These fields appear only when they apply: `notVerified` (why,
for `incomplete`, `not-compiled`, `start-not-verified` and `not-run`), `start` (for a build that compiles), `buildErrors` (for `not-compiled`), and `generatedSources` with `generatedSourcesIncluded`
for a build that uses source generators (`false` means the counts are an upper bound).

`start` says what came of running the build with `--list` and `--plan`:

```json
"start": { "outcome": "failed", "exitCode": 134, "exceptionType": "System.ArgumentException",
  "message": "Target 'Pack': DependsOn() expects a simple target reference like 'Restore', got '((ITest)this).Test'. …" }
```

`--list` passes over an injected member that can't be filled in, so that a build can be listed on a machine without its tools.
`--plan` stops at it, as every target does. For a `[Solution]` (none found, several below the root and none in it, or a path
that isn't there) the outcome is `failed` with `"runWith": "--plan"`: that is a matter of the repository's files. For any other
member, such as a `[FromPath]` tool, it is `started`, and `notChecked` names the member and says what is not known.

`outcome` is `started`, `failed` or `not-verified`; `reason` says why it is `not-verified`, or that a build that failed
named no exception. Of an exception a wrapper is skipped (`TargetInvocationException`, `TypeInitializationException`,
`AggregateException`) and the first line of the message is kept, up to 600 characters. In it, the value of an environment
variable the build was given is replaced by `(value of NAME)`: a whole value or a line of one from 5 characters on, and a
part between `;`, `,`, `&`, `=` or `|` from 8 on. Credentials in an address are taken out too. Nothing else the build
printed is returned. The compile and the start share `timeoutSeconds`.

`file` is relative to the repository root. A file elsewhere is `(outside the repository)`, one that isn't there is
`(file not found)`, and the path of one the build generated is cut short.

The text of an error is returned only for a compiler error (ids `CS`, `CA`, `IDE`, `SYSLIB`, `TAMP`) in a source file that
is in the repository, not under a `bin` or `obj` folder, and was there before the compile started. For every other error
the message says that it was withheld. `buildErrors` names each error by id, with its file and line when it has them, and a
fixed sentence for well-known NuGet, MSBuild and SDK errors; for a NuGet error also the level and the package id. NuGet's
own text, addresses and paths are not returned. Run `dotnet build` yourself to read the rest. `tamp-migration.json` and
`.md` hold the same.

What that rule does not cover: compiler text quotes names, constant values and `[Obsolete]` texts, including ones declared
in generated or referenced code, so a secret in one can appear. An analyzer or generator that reports under one of those ids is taken for the compiler. A source file that an
earlier build wrote into the repository counts as source, and `#line` can place an error in one. An error id is shown when
it is 2 to 10 capital letters and up to 6 digits, whoever chose it.

A `tamp-migration.json` that can't be read (a merge conflict in it, say) stops the run and is left as it is: it may be
the only record of the NUKE target graph.

**`migration_status`** reads the source and the report. To get Tamp's current graph it builds and lists the build
project, as `list_targets` does, and with the same check: [only a Tamp build is started](#which-builds-are-started).
Argument: `maxMarkers` (default 100).

```json
{
  "report": { "path": "tamp-migration.json", "exists": true },
  "markers": {
    "count": 1,
    "byRule": [ { "ruleId": "logging.serilog", "count": 1 } ],
    "items": [ { "file": "build/Build.cs", "line": 19, "ruleId": "logging.serilog", "text": "…" } ],
    "truncated": false
  },
  "verify": { "status": "unflagged", "unflagged": 1, "errors": 2, "takenAt": "2026-12-23T10:00:00Z", "freshness": "stale", "note": "…" },
  "parity": {
    "status": "different", "nukeTargets": 4, "tampTargets": 4,
    "differences": [
      { "target": "Pack", "kind": "edges", "edges": [ { "edge": "dependsOn", "missingInTamp": ["Sign"], "extraInTamp": [] } ] }
    ],
    "caveats": []
  }
}
```

- `markers` is read from the source on every call, and it decides what is left. The report's own lists (`sites` and
  `carriedMarkers`) are what one run saw: they can still name a marker you have resolved since, and they leave out one
  in a disabled `#if` region.
- `report.problem` says why a report that is there can't be read. `verify.status` is then `unreadable`; it is `none`
  when there is no verify result.
- `verify.freshness` is `current`, `stale` or `unknown`. `current` means that the inputs this tool records are unchanged
  since the result was taken: every file under the build directory except the projects' own `bin/` and `obj/`, and
  `Directory.*.props` / `.targets`, `Directory.Build.rsp`, `global.json`, `nuget.config`, `packages.lock.json`,
  `.editorconfig` and `.globalconfig` in every directory above it up to the filesystem root (so another machine can read
  `stale`). When the compile read any other file (a linked source, an import from elsewhere, another project), the result is
  `unknown` and `note` names some of them. It does not see the installed SDK, restored packages, user-level configuration,
  environment variables, a file outside the build directory that only a target reads, or one outside it that did not exist
  when the result was taken. `compile_diagnostics` is the authority: run it again before relying on a result for anything
  that matters, such as calling the migration done.
- `parity.status` compares the NUKE graph recorded in the report at migration time with Tamp's graph now:
  - `match`: no difference was found between NUKE's graph, as read from the files MSBuild says are compiled, and Tamp's,
    and nothing unrecognised was met. **It is not proof that the builds are equivalent.** The ground truth is NUKE's own
    `--help` output, recorded before the migration (Phase 1 of the [playbook](nuke-migration/agent-playbook.md)).
  - `match-with-gaps`: no difference was found, but `caveats` names what could not be compared.
  - `different`, or `unavailable` (with a `reason`).
- A difference's `kind` is `missing-in-tamp`, `extra-in-tamp`, `edges`, `default-missing-in-tamp` or
  `default-extra-in-tamp` (what runs when no target is named). An edge is `dependsOn`, `after` or `triggers`. Restating an
  edge on its other end is not a difference: `A.Before(B)` is `B.After(A)`. A default target that was added only to depend
  on NUKE's defaults is a caveat, not a difference.
- `parity.nukeDefaultTargets` and `nukeDefaultTargetsFrom` appear only when `.nuke/parameters.json` sets `Target`. NUKE runs
  those targets when none is named, whatever `Execute<Build>(…)` says, and its `--help` does not show it. Runs with a
  profile (`parameters.<profile>.json`) are not compared; a profile that sets `Target` is a caveat.
- The recorded graph is that of the class the source gives to `Execute<T>`. A target that is `static`, or `private` in a base
  class, is not in it: NUKE does not run those.
- `parity.caveats` lists what was met in the NUKE source or build project and not recognised. Examples are a component
  from a package, a base type that could be another one than the source's, a partial build class whose project references
  another project or a package (either can generate a part of it), no single `Execute<T>` for a class of the source, a call on a target that is not NUKE's own, any
  `#if`, syntax the tool can't read, a file that is compiled and was not read, a `Try*` edge Tamp does not have. A report
  from a version that did not record this has a caveat too. **Something lost there is not detected**, so check each by hand.
- What `match` does not cover: an extension method in a package with the name of one of NUKE's own calls, code that changes
  the graph when the build runs, and source files that a target adds during the build without a `<Target>` this tool sees.

To know which files are compiled, `tamp migrate nuke` asks MSBuild to evaluate the NUKE build project
(`dotnet msbuild -getItem:Compile`). That runs no target and restores nothing, but it does evaluate the project. If it
fails, that is a caveat.

## Capability tiers — correct-by-default

An agent iterating on a test target should not be able to publish a package or deploy a service
because a dependency happened to be side-effectful. Targets and commands carry a capability tier
(`Safe` / `Grey` / `SideEffectful`; a command that declares a `Secret` is side-effectful). Under agent
enforcement, side-effectful work is **denied by default** and each decision is emitted as a
`gate.evaluated` event:

```bash
dotnet tamp Deploy --enforce=agent                        # side effects blocked, gate.evaluated emitted
dotnet tamp Deploy --enforce=agent --allow-side-effects   # explicit elevation
```

`--enforce` **fails closed**: a misspelled value (`--enforce=agnet`) or flag is a hard error, never
a silent Off — a safety flag must not disable on a typo. Unknown flags in general are rejected (run
`--help` for the list).

**What the gate covers in a run.** A denied command is not started, and its `secret.access.requested` is not emitted.

- **A target** declared `.Capability(CapabilityTier.SideEffectful)`, before its body.
- **A command a target returns** from `Executes(...)`.
- **A command target code starts itself** with `ProcessRunner.Execute`, `Run` or `Capture`, with `ManagedProcess`, or
  announces with `BuildEvents.ToolInvoked`. The call throws `CapabilityDeniedException`. Left uncaught, it fails the target and
  stops the build, under `FailureMode.Continue` too. A body that catches it goes on without the command, and
  `gate.evaluated` still says `blocks: true`.
- **`OnFailureOf` handlers and their dependencies**, in all of these ways. A denied target or command ends that handler,
  the other handlers still run, and the original failure stands. Handlers also run when the target that failed was itself
  denied.

**It judges by the declared tier.** Work that is not a `CommandPlan`, such as an HTTP client, an SDK or
`System.Diagnostics.Process`, has none: put `.Capability(CapabilityTier.SideEffectful)` on the target that does it.
Declare it on a failure handler as well.

**Declaring the tier + requirements (fluent API).** A target states its own capability and host
requirements, which `--list --format json` (and `describe_target`) then report and `--enforce=agent`
acts on:

```csharp
Target Deploy => _ => _
    .Capability(CapabilityTier.SideEffectful)   // Safe (default) | Grey | SideEffectful
    .RequiresNetwork()                          // → requires_network
    .RequiresDocker()                           // → requires_docker
    .RequiresAdmin()                            // → requires_admin
    .Executes(() => ...);
```

A command that declares a `Secret` is `SideEffectful` even without `.Capability(...)`. The declarations surface as
`capability` / `requires_network` / `requires_docker` / `requires_admin` in the target catalog, so
an agent can see what a target needs before running it.

Off by default — humans are unaffected. This is the same idiom as the caching dial and slice
scoping: **correct-by-default, fast-by-explicit-scope, fail-closed.**

## Slice-running — fast-by-explicit-scope

`--from <target>` runs a target and everything **downstream** of it (its transitive dependents),
treating upstream targets as already-satisfied — and **fail-closed**: if an assumed-satisfied
upstream target's declared `Produces` artifacts are missing, the build fails rather than running
on stale or absent inputs. An agent that just changed one file reruns exactly the affected slice.
Add `--dry-run` or `--plan` to see the slice first: upstream targets are listed as skipped, and in
`--plan --format json` they carry a `skipped` field with the reason. So do targets left out by
`--skip` and `--skip-deps`.

## Agent economics

Agents pay per token of context, so Tamp is frugal by default and lets an agent fetch detail
lazily:

- **Compact failure summary** — after the summary table, a terse `FAILED (N):` block lists each
  failed target with its `remedy.reproduce`. The actionable bit, without scrolling.
- **Addressable per-target logs** — `--capture-logs` tees each target's output to a redacted
  `.tamp/logs/<buildId>/<target>.log`; `target.finished.logPath` carries the path, and MCP
  `get_log` reads the one failing log instead of holding the whole stream. Secrets are redacted
  on the way to disk: the log writer is a `RedactingTextWriter` over the file, so any registered
  `Secret` value is replaced with a `<Secret:name>` placeholder before bytes hit disk.

**Verifying redaction.** The guarantee is otherwise unobservable in a normal build — secrets pass
as command-line *arguments*, which never reach the child's captured stdout/stderr, so a clean log
proves nothing was emitted, not that redaction fired. To demonstrate (and regression-guard) it, run
`--verify-redaction`: it writes a unique sentinel `Secret` through the exact capture writer to a real
file and shows the value replaced by its placeholder on disk. **Caveat:** redaction matches the
registered value *literally*, plus the forms Tamp itself writes (escaped quotes, `%22`, single lines of
six or more characters of a multi-line value) — a tool that transforms a secret before emitting it (base64/url-encoding
it into a header, hashing it) produces a different, unregistered string that is **not** redacted;
register such derived forms as `Secret`s too.

```bash
dotnet tamp --verify-redaction     # PASS/FAIL: proves a Secret is scrubbed on the way to a capture log
```

## Attribution by construction

Every event and artifact carries a resolved `workerId` — who produced this build, an agent or a
human. Resolution order mirrors the host layering: `TAMP_WORKER_ID` (explicit; agent ids look
like `agent:pool/3`) → CI actor → git author → `human:<login>`. That id flows onto the ingest
wire as an `actor { id, kind }` ([`tamp-ingest-v1`](https://github.com/tamp-build/tamp-findings#tamp-ingest-v1)
v1.3) and is persisted by `tamp-findings`, so every finding, artifact, and build is attributable
end-to-end without anyone bolting attribution on afterward.

## Parallel-safety

N agents in N worktrees must not collide on a container name, a host port, or a shared cache.
The satellites that spin up local resources namespace them per-worker by default (correct-by-
default, opt out for intentional sharing): per-worker sccache directories and shared-backend key
prefixes, per-worker compose project names and host-port bands, per-worker container labels for
attribution and cleanup. Two agents can run the same container-spinning target concurrently with
no collision.

---

## See also

- [ADR 0019 — Agent-first toolchain](adr/0019-agent-first-toolchain.md) — the five invariants,
  nine pillars, and two load-bearing design decisions behind everything above.
- [ADR 0018 — Diagnostics emission contract](adr/0018-diagnostics-emission-contract.md) — the
  OpenTelemetry projection the agent stream shares a source of truth with.
