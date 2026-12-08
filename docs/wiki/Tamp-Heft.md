# Tamp.Heft.V1

Wrapper for **Rushstack Heft 1.x**, the build orchestrator behind SharePoint Framework 1.22+ and Rush monorepos. It provides typed `build` / `test` / `clean` / `run` verbs, any phase action a rig defines (`package-solution` for SPFx), and a managed dev server (`heft start`). The `.V1` suffix marks the Heft 1.x major. It always runs the project's own pinned Heft and never downloads one.

```csharp
using Tamp.Heft.V1;
```

Full reference: <https://github.com/tamp-build/tamp-heft>.

## Which SPFx package?

This is the foundation layer of the three SharePoint Framework packages:

- **Tamp.Heft.V1** (this page) wraps Heft itself. Use it on its own for any Heft project, Rush or SPFx, when you only need the typed verbs.
- **[Tamp.Spfx](Tamp-Spfx)** builds on this package for SPFx 1.22+ projects. It adds `--production` by default, the SPFx project model, version stamping, the `.sppkg` deploy gate and SharePoint debug-page URLs. On an SPFx project, start there.
- **[Tamp.SpfxCli](Tamp-SpfxCli)** scaffolds new SPFx solutions with `spfx create`. It never builds them.

## Verbs

```csharp
Heft.Build(s => …)                      // heft build
Heft.Test(s => …)                       // heft test (build, then Jest)
Heft.Clean(s => …)                      // heft clean [--to | --to-except | --only]
Heft.Run(s => …)                        // heft run --to … [-- <scoped args>]; a phase selection is required
Heft.Phase("package-solution", s => …)  // any rig-defined phase action, by name
Heft.Raw(workingDirectory, args…)       // escape hatch: same binary resolution, no validation

HeftDevServer.StartAsync(s => …)        // managed `heft start`; returns once the manifests are served
HeftDevServer.RunUntilCancelled(s => …) // serve until Ctrl+C
HeftBinaryResolver.IsAvailable(dir)     // pre-flight: is Heft installed for this directory?
```

`Build`, `Test`, `Clean` and `Run` also have overloads that take a pre-built settings object (`HeftBuildSettings`, `HeftTestSettings`, `HeftCleanSettings`, `HeftRunSettings`). `Phase` has only the configure-lambda form. `HeftDevServer.StartAsync` and `RunUntilCancelledAsync` accept a `HeftDevServerSettings` object.

## Settings worth knowing

| Applies to | Setters |
|---|---|
| Every verb, and the dev server | `SetWorkingDirectory` (also where binary resolution starts), `SetEnvironmentVariable`, `SetNodeOptions` (sets `NODE_OPTIONS`, e.g. `--max-old-space-size=8192`), `SetBinary`, `SetDebug` (`--debug`), `SetUnmanaged` (`--unmanaged`), `AddArgument` (plugin-defined parameters such as `--emit-stats`) |
| `Build`, `Test`, `Phase` | `SetVerbose`, `SetProduction`, `SetClean`, `AddLocale` |
| `Test` (Jest plugin flags) | `SetJestConfig`, `SetMaxWorkers` (`"3"` or `"50%"`), `SetTestPathPattern`, `AddTestPathIgnorePattern`, `SetTestNamePattern`, `SetTestTimeoutMs`, `SetSilent`, `SetDisableCodeCoverage`, `SetDetectOpenHandles`, `AddFindRelatedTests`, `SetLogHeapUsage`, `SetUpdateSnapshots` |
| `Clean`, `Run` | `AddTo`, `AddToExcept`, `AddOnly`; `Clean` also has `SetVerbose`; `Run` has `AddScopedArgument` (emitted after `--`) |
| Dev server | `SetAction`, `SetVerbose`, `SetClean`, `SetServeConfigPath`, `SetServerUrl`, `SetReadinessPath`, `SetReadyTimeout`, `SetPollInterval`, `SetShutdownTimeout`, `SetStatePath`, `SetOutput` |

`SetUpdateSnapshots` rewrites snapshot files, so leave it off on a build machine. `SetUnmanaged` skips Heft's check that the project pins its own Heft, which is rarely right on a build machine where the pinned version is the point.

## Behaviour to know about

**Heft is resolved, never downloaded.** `HeftBinaryResolver` looks for these, in order:

1. The installed `@rushstack/heft` package in `node_modules` at the working directory *or any parent*, so a hoisted monorepo install is found. It is run as `node <package>/bin/heft`.
2. The `node_modules/.bin/heft` shim (`heft.cmd` on Windows), used only when `node` isn't on `PATH`.
3. A global `heft` on `PATH`.

There is no `npm exec` / `npx` fallback, because either can fetch a package that isn't in the lockfile. If nothing is found, building the plan throws and tells you to run your package install first. Check `HeftBinaryResolver.IsAvailable(dir)` if you'd rather skip the target. Running `node <bin script>` instead of the `.cmd` shim also keeps the argument list away from `cmd.exe` quoting. The package's `bin` entry must resolve inside the package directory. `SetBinary(...)` replaces resolution entirely.

**Watch modes are refused.** `start` and any `*-watch` action never exit, so `Build`, `Test` and `Phase` throw rather than hang the build machine. Action names must be lowercase letters, digits and `-`. For a dev server use `HeftDevServer`. `Heft.Raw` applies no validation, so it will run a watch action if you really mean it.

**Exit codes.** Heft exits non-zero when any task fails (compile, lint, test, bundle). There is no "findings found" code to tolerate, so the default `ProcessRunner` behaviour is right.

**`Heft.Run` needs a phase selection.** Without `AddTo`, `AddToExcept` or `AddOnly`, it throws. Action parameters such as `--production` are scoped in `heft run`, so pass them with `AddScopedArgument("--production")`, which places them after `--`.

## Dev server: `HeftDevServer`

`HeftDevServer` runs the project's pinned Heft as `heft start` (the SPFx rig's alias for `build-watch --serve`) for local browser work. It is opt-in and separate from the `Heft.*` verbs, so keep it out of your CI target's dependencies. It is built on Tamp.Core's `ManagedProcess` and needs Tamp.Core 1.18.0 or later. See [Long-Running Services](Long-Running-Services).

- **Ready means served.** `StartAsync` returns only once an HTTP(S) GET of `temp/build/manifests.js` succeeds (`SetReadinessPath` changes it). That file only exists after the first webpack compilation. If Heft exits first, or `ReadyTimeout` runs out, it throws. Defaults: `ReadyTimeout` 5 minutes, `PollInterval` 1 second, `ShutdownTimeout` 10 seconds. The certificate check is relaxed only for loopback hosts, so the self-signed SPFx dev certificate is accepted.
- **Where it listens.** This comes from `config/serve.json`, read the way the SPFx rig reads it: `hostname`, else `ipAddress`, else `localhost`; `port` (default 4321); `https` (default false). A wildcard bind address (`0.0.0.0`, `::`) is probed as `localhost`. A hostname with a placeholder such as `{tenantDomain}` throws; use `SetServerUrl` for that case, or for rigs other than SPFx's.
- **No stale servers.** Startup refuses if the port is already in use, or if the state file belongs to a server from an earlier run that is still alive (same PID *and* process start time). A state file left by a dead process is removed.
- **State file and events.** Once ready, it writes a `HeftDevServerState` JSON file atomically. The default path is `.tamp/temp/heft-dev-server/<port>.json`; `SetStatePath` changes it. The file holds the URL, manifests URL, port, PID, process start time, ready time and versions, and nothing else: no cookies or credentials. On the event stream the server reports `tool.invoked`, `service.ready` and `service.stopped` (kind `heft-dev-server`), and `tool.exited`.
- **Shutdown.** Disposing the handle, Ctrl+C / SIGTERM / SIGHUP, and the end of the build all kill the whole process tree and delete the state file. A server started in one target can serve later targets, but it never outlives the build. Use `StopReason` (`requested`, `signal`, `exited`, `timeout`) to tell why it stopped, not `ExitCode`: a server stopped on purpose is killed, so its exit code is non-zero. Inside a `tamp` run, Ctrl+C ends a `RunUntilCancelled` target as cancelled.
- **Never deploys.** Only `start` or a `*-watch` action can run (for a rig without the alias, use `SetAction("build-watch").AddArgument("--serve")`). Any action or argument containing `deploy` is refused.
- **Windows and the dev certificate.** Heft needs its dev CA in the current user's trusted root store, and Windows allows that only after an interactive confirmation. Run `heft trust-dev-cert` (or [`Spfx.TrustDevCertificate`](Tamp-Spfx)) once on the machine and accept the prompt. The satellite's real-SPFx integration test runs on Linux only for this reason.

## Quick example

```csharp
AbsolutePath Web => RootDirectory / "web";

Target Test => _ => _
    .DependsOn(nameof(Restore))           // npm ci first: Heft is never downloaded
    .Executes(() => Heft.Test(s => s
        .SetWorkingDirectory(Web)
        .SetProduction()
        .SetClean()
        .SetMaxWorkers("50%")
        .SetNodeOptions("--max-old-space-size=8192")));

// A phase action the rig defines, by name:
Target Package => _ => _
    .DependsOn(nameof(Test))
    .Executes(() => Heft.Phase("package-solution", s => s
        .SetWorkingDirectory(Web)
        .SetProduction()));

// Serve, run browser automation against it, then stop. Disposing kills the process tree.
Target BrowserEvidence => _ => _
    .DependsOn(nameof(Restore))
    .Executes(async () =>
    {
        await using var server = await HeftDevServer.StartAsync(s => s
            .SetWorkingDirectory(Web)
            .SetReadyTimeout(TimeSpan.FromMinutes(3)));
        await RunPlaywrightAsync(server.Url, server.ManifestsUrl);   // your own automation
    });
```

On an SPFx project, [Tamp.Spfx](Tamp-Spfx)'s `Spfx.Test` / `Spfx.PackageSolution` do the same with `--production` already on.

## See also

- [Module Catalog](Module-Catalog)
- [Tamp.Spfx](Tamp-Spfx): SPFx build, `.sppkg` deploy gate and debug URLs, built on this package
- [Tamp.SpfxCli](Tamp-SpfxCli): scaffolding SPFx solutions with `spfx create`
- [Long-Running Services](Long-Running-Services): the `ManagedProcess` model `HeftDevServer` runs on
- Satellite repo: <https://github.com/tamp-build/tamp-heft>
