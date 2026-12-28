# Logging & Verbosity

Tamp ships its own minimal logger rather than a third-party dependency. Single sink (a `TextWriter`), level-filtered, secret-aware via the redaction layer.

## Levels

| Level | Use |
|---|---|
| `Trace` | Per-step internal trace; chatty. |
| `Debug` | Plan generation, skip reasons, deeper detail. |
| `Info` (default) | Target start/end, build summary. |
| `Warn` | Recoverable issues, deprecations. |
| `Error` | Things that abort a target or the build. |

`Info` lines have no prefix; everything else carries `[TRACE]` / `[DEBUG]` / `[WARN]` / `[ERROR]`.

## CLI control

```bash
tamp Compile --verbosity quiet         # errors only
tamp Compile --verbosity minimal       # warnings + errors
tamp Compile --verbosity normal        # default
tamp Compile --verbosity verbose       # + debug
tamp Compile --verbosity diagnostic    # + trace

# Shortcuts
tamp Compile --quiet
tamp Compile --verbose
tamp Compile --diagnostic
```

Both `--verbosity quiet` and `--verbosity=quiet` forms work. Short forms also accepted: `--verbosity q | m | n | v | d`.

## Build summary

Always prints, regardless of verbosity. Quiet mode hides target progress lines but the summary table at the end of the run is always there:

```
─── Build Summary ───
  Target          Status      Duration
  Restore         ✓ Done      1.2 s
  Compile         ✓ Done      14.5 s
  Test            ✓ Done      8.3 s
  Pack            ✓ Done      4.0 s
                              ─────
  Total                       28.0 s
```

Status glyphs:

| | Status |
|---|---|
| ✓ | Done |
| ✗ | Failed |
| · | Skipped (OnlyWhen / etc.) |
| — | NotRun (after a failure aborted the plan) |

## Writing from a target action

Inside a target's `Executes` lambda you can reach the executor's logger via `TampBuild.CurrentLog` … *(forthcoming — for now, just `Console.WriteLine`s flow through the redaction layer in the executor's normal output path).*

The Logger surface, when reachable from build scripts, will be:

```csharp
Log.Trace("…");
Log.Debug("…");
Log.Info("…");
Log.Warn("…");
Log.Error("…");
Log.WriteRaw("…");      // bypasses level filter (used internally for the build summary)
```

## Secret redaction

Every write through the executor's logger goes through a `RedactingTextWriter` first. The value of every `[Secret]` member that has one is registered when the run starts, whether or not a command lists it, and also when the build script assigned it or computes it in a property. A `Secret` on a `CommandPlan.Secrets` list is registered before the command runs. From then on its value is scrubbed from the log:

```
WARN: Authorization failed: bearer abc123def456
       ↓
WARN: Authorization failed: bearer <Secret:RegistryToken>
```

The redaction is per-line, including child-process stdout/stderr that flows through the executor. A secret split across two stream callbacks (e.g., the value arrives as two chunks) still redacts correctly because the `RedactingTextWriter` buffers per line.

The same applies to the event stream (`--events`, `--reporter=json`), captured logs, `[BuildReporter]` reporters, the messages of exceptions, trace spans, and what `--dry-run`, `--list` and `--help` print. Names of targets and parameters are never changed.

A value is also found with its quotes escaped, as `--dry-run` (`\"`), `SetProperty` (`%22`) and `DotNetCoverage.Collect` write them, and without the spaces around it. Each line of a multi-line secret is scrubbed on its own if it has at least six characters.

> **A structured file as a `[Secret]` hides ordinary words.** Every line of a kubeconfig, a `.env` file or a JSON key is treated as secret, so `kind: Config`, `users:` or `NODE_ENV=production` becomes `<Secret:name>` everywhere in the log, and `***` in the log of the CI server. Put only the token or the password into a `[Secret]` where you can, and give the tool the file by its path.

What the redaction does NOT cover:

- Output the build script writes via raw `Console.Write` (not through the executor's logger). If you bypass the framework's writer, you bypass redaction. The same goes for a command that gets a writer of yours, such as `ProcessRunner.Capture(plan, Console.Out)`: that writer gets the output as it is.
- A command started from a thread that does not inherit the execution context (`Thread.UnsafeStart`, `ThreadPool.UnsafeQueueUserWorkItem`), when it writes to the console.
- A value that a tool encodes in another way, such as base64. Register the encoded form too, with `Secret.Derive`.
- A `[Secret]` member that gets its value while a target runs, and a secret that a target fetches, until a command lists it in `Secrets`.
- **Short lines of a multi-line secret.** A line of fewer than six characters can't be told from ordinary text. It is hidden only where Tamp writes the whole value at once, not where a tool prints the value: then the short line stands alone. A run prints a warning when the short lines hold more than eight letters or digits together, or when no line of the secret is long enough to be hidden. The short last line of a PEM key gives no warning.
- **A secret with non-ASCII characters on Windows, when the console is not set to UTF-8.** `é`, `中` and the like are the problem; other secrets are not affected. A build with redirected output uses the code page of the console, such as 437, and this has two effects:
  - The command that tells the CI server to hide the value contains `?` or another byte for these characters, so the server does not know the real value. What the build itself prints is changed in the same way.
  - A tool that prints UTF-8 is read in the wrong encoding, so Tamp does not recognise the value, and **it reaches the log in clear**. The CI server may not hide it either.

  Run `chcp 65001` before the build, in the same script, or use a secret with ASCII characters only. An earlier step may not be enough, because each step can have its own console.
- **The hash of an `InputHash` text that contains a secret.** Tamp writes a SHA-256 of the text to `.tamp/cache/input-hashes.json`. Someone who can read the file can find a short or guessable secret by trying values. Do not build an input hash from a secret, and do not publish that file or put it in a cache that others can read.
- A value of fewer than six characters between spaces, when a tool prints it without the spaces.
- A value that code writes in two parts with a `Flush()` between them.
- The exception of a build class constructor or static field that quotes a value which is not in the environment, such as one from the OS credential store. There is no build object to read it from yet.
- Process arguments visible to the OS process table while a child process runs. Use `CommandPlan.StandardInput` / wrappers like `Docker.Login`'s `--password-stdin` for sensitive values that need to reach a child.

## CI vendor logs

When running under a recognised CI vendor, target actions can emit vendor-specific log commands via the typed `CiHost` adapter — `OpenGroup`, `LogError`, `SetVariable`, etc. See [CI Host Integrations](CI-Host-Integrations) for details.

## Future: Tamp.Logging.Serilog

The `Logger` is deliberately minimal so it has no external deps. A future opt-in package `Tamp.Logging.Serilog` (not yet shipped) would adapt the `Logger` calls into a Serilog pipeline for consumers who want structured logging, sinks beyond the console, and cross-build aggregation.

## See also

- [Failure Handling](Failure-Handling) — what shows up in the summary's Failed / Skipped / NotRun rows
- [Build Script Authoring](Build-Script-Authoring) — the DSL that drives all this
