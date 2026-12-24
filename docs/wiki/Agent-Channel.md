# Agent Channel

**Tamp.Core 1.15.0+ · [ADR 0019](https://github.com/tamp-build/tamp/blob/main/docs/adr/0019-agent-first-toolchain.md)**

A Tamp build emits a **machine channel** alongside the human console: a typed event stream and an MCP
control surface. The point is that a coding agent reads a build the way a program should — typed
events, typed results, an addressable log — rather than parsing console output that was designed for
a person and is free to change.

> **The full wire contract lives in
> [`docs/agent-first.md`](https://github.com/tamp-build/tamp/blob/main/docs/agent-first.md) in the
> main repo**, versioned with the code that emits it. This page is the orientation: what exists,
> which flag turns it on, and the parts that surprise people. For field-by-field event payloads,
> read that document.

---

## Turning it on

```bash
tamp Ci --events build.ndjson     # NDJSON to a file; human console untouched
TAMP_EVENTS=build.ndjson tamp Ci  # same thing via env var
tamp Ci --reporter=json           # the same envelope to stdout; human console suppressed
```

**One schema, not two.** `--events` and `--reporter=json` carry the *identical* envelope — the first
is additive to a file, the second replaces the console on stdout. They can be combined; the stream
fans out. Newline-delimited JSON, one event per line, LF, UTF-8, flushed per line, so a reader can
consume it live.

Every build fact is emitted **once** as a typed `BuildEvent` and then *projected*: the human console,
the `IBuildReporter` surface and the [ADR 0018](https://github.com/tamp-build/tamp/blob/main/docs/adr/0018-diagnostics-emission-contract.md)
OpenTelemetry spans and meters are all views of that one stream rather than parallel emitters. That
is what makes them unable to disagree.

Each event carries a stable envelope: `type`, `buildId` / `runId`, `traceId` / `spanId` /
`parentSpanId` — so the stream reconstructs into a span tree — a monotonic `seq`, a `ts`, and the
resolved `workerId`.

---

## `tamp mcp` — the control surface

`tamp mcp` runs Tamp as a [Model Context Protocol](https://modelcontextprotocol.io) server over
stdio, exposing the build graph as callable tools:

| Tool | What it does |
|---|---|
| `list_targets` | the catalog — targets with deps, produced artifacts, capability tier |
| `describe_target` | one target's inputs / outputs / deps / capability |
| `plan` | the resolved execution order for a target, running nothing |
| `run_target` | run a target **under agent capability enforcement** |
| `get_result` | the typed result of the last run (status, outputs, `inputsHash`, `remedy`) |
| `get_log` | the addressable per-target log from the last run |
| `compile_diagnostics` | NUKE migration: the build's compiler errors, each with the `TAMP-MIGRATE` marker that accounts for it, or none; and whether a build that compiles starts |
| `migration_status` | NUKE migration: markers left, the last verify result, and the NUKE graph against Tamp's |

The last two are the [NUKE migration loop](https://github.com/tamp-build/tamp/blob/main/docs/agent-first.md#the-nuke-migration-loop).

Read tools need no elevation. `run_target` executes under default-deny side-effect enforcement unless
explicitly elevated.

> **`tamp mcp` is a verb of the global `tamp` tool, run from the repo root.** It locates your build
> project and drives it. You do **not** pass `mcp` to the build executable —
> `dotnet run --project build -- mcp` is not the server, because the build exe hosts targets, not the
> MCP protocol. Doing it errors with a pointer rather than failing obscurely. This is what keeps the
> MCP SDK out of `Tamp.Core` and off every satellite.

---

## Capability tiers

An agent iterating on a test target should not be able to publish a package because something
upstream happened to be side-effectful. Targets and commands carry a tier — `Safe` (the default),
`Grey`, `SideEffectful` — and under agent enforcement side-effectful work is **denied by default**,
with every decision emitted as a `gate.evaluated` event.

```bash
tamp Deploy --enforce=agent                        # side effects blocked
tamp Deploy --enforce=agent --allow-side-effects   # explicit elevation
```

Declare a target's tier and host requirements on the target itself:

```csharp
Target Deploy => _ => _
    .Capability(CapabilityTier.SideEffectful)
    .RequiresNetwork()
    .RequiresDocker()
    .RequiresAdmin()
    .Executes(() => ...);
```

Those surface as `capability` / `requires_network` / `requires_docker` / `requires_admin` in the
target catalog, so an agent can see what a target needs *before* running it.

**A command that declares a `Secret` is `SideEffectful`** even with no `.Capability(...)` call.

The gate covers targets, the commands they return, the commands their code starts through `ProcessRunner` or
`ManagedProcess`, and all of these in `OnFailureOf` handlers. Work that is not a `CommandPlan` (an HTTP client, an SDK)
is covered only by `.Capability(...)` on the target.
[Details](https://github.com/tamp-build/tamp/blob/main/docs/agent-first.md#capability-tiers--correct-by-default).

**`--enforce` fails closed.** A misspelled value (`--enforce=agnet`) is a hard error, never a silent
Off — a safety flag must not disable itself on a typo. Unknown flags are rejected generally.

Enforcement is **off by default**, so humans are unaffected.

---

## The rest, in one line each

- **Typed results + `remedy`** — a target result is a record with a status, outputs and an
  `inputsHash`, and a failure can carry a machine-readable `remedy` saying what to do about it.
- **Exit codes** — a build outcome is readable from the exit code without parsing anything; an
  interrupt exits `128 + signal` (see **[Long-Running Services](Long-Running-Services)**).
- **Slice-running** — `--from <target>` runs a target and everything downstream, treating upstream as
  satisfied. **Fail-closed**: if an assumed-satisfied target's declared `Produces` artifacts are
  missing, the build fails rather than running on absent inputs.
- **Agent economics** — `--capture-logs` makes per-target logs addressable, so an agent fetches the
  one log it needs instead of carrying the whole console in its context.
- **Attribution** — the resolved `workerId` is on every event, so a build knows which worker (human
  or agent) did what, by construction rather than convention.
- **`service.ready` / `service.stopped`** — dev servers and emulators; see
  **[Long-Running Services](Long-Running-Services)**.

---

## Where next

- **[`docs/agent-first.md`](https://github.com/tamp-build/tamp/blob/main/docs/agent-first.md)** — the
  contract: event payloads, exit-code table, parallel-safety rules.
- **[Long-Running Services](Long-Running-Services)** — services and interrupts.
- **[Logging & Verbosity](Logging-And-Verbosity)** — the human side of the same stream.
- [ADR 0019](https://github.com/tamp-build/tamp/blob/main/docs/adr/0019-agent-first-toolchain.md) —
  why dual-channel emission rather than a verbose mode.
