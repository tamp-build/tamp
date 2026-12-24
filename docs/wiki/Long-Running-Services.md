# Long-Running Services and Interrupts

**Tamp.Core 1.18.0+ · [tamp#124](https://github.com/tamp-build/tamp/issues/124), [tamp#125](https://github.com/tamp-build/tamp/issues/125)**

Most targets start a process, wait for it, and read its exit code. Some don't: a dev server, a
storage emulator, a compose stack, a database your integration tests need. Those keep running after
the target that started them returns, and they bring two problems a plain `ProcessRunner.Run` can't
solve.

1. **"Started" is not "usable."** The process exists long before the port answers. A test target that
   runs the moment `npm run dev` is spawned fails on connection-refused.
2. **Somebody has to kill it.** A build that exits leaving a dev server holding port 5173 breaks the
   *next* build, and on CI it can hang the job until the runner times out.

`ManagedProcess` handles both, and the executor is the backstop for the second one: **nothing a
`ManagedProcess` started outlives the build**, including when you Ctrl-C it.

---

## `ManagedProcess`

```csharp
Target Serve => _ => _
    .DependsOn(Compile)
    .Executes(async ct =>
    {
        await using var api = await ManagedProcess.StartAsync(
            DotNet.Run(s => s.SetProject(ApiProject)),
            new ManagedProcessOptions
            {
                Kind       = "api",
                Readiness  = Readiness.Http(new Uri("http://localhost:5000/health")),
                ServiceUrl = "http://localhost:5000/",
                Port       = 5000,
            },
            ct);

        await RunSmokeTests(api.Pid, ct);
    });
```

`StartAsync` returns **only once the readiness check has passed**. It takes a `CommandPlan`, so
anything any wrapper can build can be a service.

### Readiness

Four kinds. Pick the cheapest one that actually proves usability.

| Check | Passes when | Use for |
|---|---|---|
| `Readiness.Http(uri)` | the URL returns a **success status** | anything with a health endpoint |
| `Readiness.Tcp(host, port)` | the port accepts a connection | databases, emulators, anything not HTTP |
| `Readiness.OutputMatches(regex)` | the process's own output matches | tools that announce themselves and nothing else |
| `Readiness.When(check, description)` | your delegate returns true | everything else |

`Readiness.Http` wants a **success status, not just an open port** — the distinction is the whole
point, because a .NET host binds the port well before it can serve. For a dev server with a
self-signed certificate, `Readiness.Http(uri, acceptLoopbackSelfSigned: true)` accepts it **on
loopback hosts only**; it is not a general certificate bypass.

`Readiness` is optional. Omit it and `StartAsync` returns as soon as the process is up, which is
honest only when the thing you started genuinely needs no warm-up.

### Options worth knowing

| Option | Default | Notes |
|---|---|---|
| `Kind` | **required** | Your name for the service (`"api"`, `"heft-dev-server"`). Appears on every event. |
| `ReadyTimeout` | 5 min | Exceeded → `TimeoutException`, stop reason `timeout`. |
| `PollInterval` | 1 s | How often the readiness check runs. |
| `GracefulStopTimeout` | none | On Unix, send SIGTERM and wait this long before SIGKILL. |
| `ShutdownTimeout` | 10 s | How long the stop itself may take. |
| `ServiceUrl`, `Port`, `StatePath` | — | Recorded on `service.ready` for consumers outside the build. |
| `Output` | — | A `TextWriter` that receives the process's output. |
| `TailLines` | 40 | How much output is kept for the failure message. |

### Three ways it fails, and they are distinguishable

- **It exited before becoming ready** — `StartAsync` throws, and the message carries the **last lines
  of its output**. This is the common case (a port already in use, a missing env var) and the tail is
  normally enough to diagnose it without re-running.
- **It never became ready** — `TimeoutException` after `ReadyTimeout`.
- **It exited on its own after becoming ready** — recorded immediately. Poll `HasExited` / `ExitCode`,
  or `await WaitForExitAsync(ct)`.

### Stopping

`await using` (or `Dispose`) stops it and **kills the whole process tree** — which matters, because
`npm run dev` is a shell wrapping a node process, and killing the wrapper leaves the server running.
Stopping is idempotent and safe from several threads; a second caller waits for the first.

A service may deliberately **outlive its target** — start a database in one target, test against it
in the next — by not disposing it there. The executor still stops everything still running before
`build.finished`, so the escape hatch cannot leak.

> **Read the stop `reason`, not the exit code.** A service stopped on purpose was killed, so its
> `tool.exited` code is non-zero — 137 on Linux — for what was a complete success. The `reason`
> (`requested` / `signal` / `exited` / `timeout`) is the field that tells you whether anything went
> wrong.

---

## Interrupts: what Ctrl-C does

Before 1.18.0, Ctrl-C killed `tamp` where it stood: the running tool was orphaned, cleanup targets
never ran, and the exit code was whatever the shell made of it. Now the build handles **SIGINT
(Ctrl-C), SIGTERM and SIGHUP** itself.

**First signal:**

- `TampBuild.BuildCancellation` is cancelled. It is also the `ct` passed to the
  `Executes(async ct => …)` overloads — which is why the example above threads it into
  `StartAsync` and `RunSmokeTests`.
- `ProcessRunner` **kills the running tool's whole process tree** and starts nothing new. A process the tool
  started and detached can be out of reach. The build doesn't wait for it: the log then says that the tool's
  `output is still open`, and that process may need stopping by hand.
- Every `ManagedProcess` is stopped with reason `signal`.
- The running target finishes with status **`cancelled`** (`reason: "signal: SIGINT"`). It gets **no
  failure handlers and no remedy** — it did not fail, it was stopped.
- Targets that hadn't started are **`not_run`**.
- Targets marked `AssuredAfterFailure()` **still run**, with a *fresh* token that cancels when the
  grace period ends. This is the seam for releasing a lock or tearing down a container on Ctrl-C.

**Second signal, or the grace period expiring:** the exit is forced, child process trees killed
first.

**Started through `tamp`**, the command waits for all of this and ends with the build's exit code. In 1.18.0 to
1.21.2 it did not: Ctrl-C ended `tamp` at once, and the build's last output was lost or appeared after the prompt.

### Exit codes

`128 + signal`, on **every OS** including Windows:

| Signal | Exit code |
|---|---|
| SIGINT (Ctrl-C) | **130** |
| SIGTERM | **143** |
| SIGHUP | **129** |

An interrupted build exits `128 + signal` even if a target had already failed. If your CI script
branches on tamp's exit code, treat 130/143/129 as "cancelled", distinct from a build failure.

### The grace period

Default **10 seconds**, for cleanup after the signal:

```bash
tamp Ci --shutdown-timeout 30          # or --shutdown-timeout=30
TAMP_SHUTDOWN_TIMEOUT=30 tamp Ci       # env var; the flag wins
```

Raise it if your cleanup genuinely needs longer (draining a compose stack). Lowering it mostly buys
a faster forced kill.

---

## The events

Four events describe a service, all on **one command span** parented to the target that started it.
`tool.invoked` / `tool.exited` are the ordinary process pair; these two are what `ManagedProcess`
adds:

- **`service.ready`** — it passed its readiness check. Carries `kind`, `url`, and optionally `port`,
  `pid`, `processStartTime` (with `pid`, identifies the process even if the PID is later reused),
  `readinessProbe` (what answered) and `statePath`.
- **`service.stopped`** — it stopped, whether or not it ever became ready. `reason` is `requested`,
  `signal`, `exited` or `timeout`, with optional `pid`, `exitCode` and `durationMs`.

Both are additive — the event schema stayed `1.0`. `url` and `readinessProbe` go through the
secret-redaction table; neither event ever carries credentials or session state.

For a service `ManagedProcess` doesn't fit, emit them yourself with `BuildEvents.ServiceReady(...)`
and `BuildEvents.ServiceStopped(...)`, passing the command span that `BuildEvents.ToolInvoked(plan)`
returned so all four share one span. **Call them from the target's own flow** — the emitters travel
on `AsyncLocal`, so a call from a signal handler lands outside the span. `ManagedProcess` already
handles that.

The full wire contract is in
[docs/agent-first.md](https://github.com/tamp-build/tamp/blob/main/docs/agent-first.md#long-running-services);
`cancelled` is also an [ADR 0018](https://github.com/tamp-build/tamp/blob/main/docs/adr/0018-diagnostics-emission-contract.md)
outcome, so it shows up in any OTel pipeline.

---

## Where next

- **[Agent Channel](Agent-Channel)** — the event stream these events belong to, and `tamp mcp`.
- **[Failure Handling](Failure-Handling)** — `AssuredAfterFailure`, which is what makes cleanup
  survive an interrupt.
- **[Pitfalls](Pitfalls)** — including the destructive-`Clean` patterns worth knowing before you wire
  a service into a build.
