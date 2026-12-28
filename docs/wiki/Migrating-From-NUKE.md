# Migrating from NUKE

Tamp is deliberately NUKE-shaped at the surface — the target authoring DSL syntax is similar because the syntax is good. The architecture underneath is what was rebuilt. This guide is a concept-by-concept mapping for someone porting an existing NUKE build.

## Start with the tool

`tamp migrate nuke` (1.19.0+, out of preview since 1.22.0) converts the build class and the build project in place and leaves a `TAMP-MIGRATE` marker at every site it will not touch. To finish from there:

- [Agent playbook](https://github.com/tamp-build/tamp/blob/main/docs/nuke-migration/agent-playbook.md): the order to work in, what to run, when to stop and ask. It reads just as well for a person.
- [Mapping reference](https://github.com/tamp-build/tamp/blob/main/docs/nuke-migration/mapping-reference.md): what each marker's rule means.
- Two real migrations, with counts: [NSwag](https://github.com/tamp-build/tamp/blob/main/docs/nuke-migration/dogfood-nswag.md) and [NtfyCator](https://github.com/tamp-build/tamp/blob/main/docs/nuke-migration/dogfood-ntfycator.md), a `Nuke.Components` build.

## What's the same

- **Build class shape.** Derive from a base class, declare `Target`-typed properties, lambda configurer with `_ => _.X().Y().Z()`. NUKE's `class Build : NukeBuild` → Tamp's `class Build : TampBuild`.
- **Target authoring.** `DependsOn`, `Before`, `After`, `Triggers`, `TriggeredBy`, `OnlyWhen` (split here into `OnlyWhenStatic` / `OnlyWhenDynamic` in NUKE), `Requires`, `Executes`, `Description`. Same idioms.
- **Parameter injection.** `[Parameter]` attribute with environment-variable + CLI override. Same precedence (CLI > env > default).
- **Built-in statics.** `RootDirectory`, `TemporaryDirectory`, `IsLocalBuild`, `IsServerBuild` — same names.
- **AbsolutePath.** First-class path type with `/` operator, glob, hash, copy/move, plus OS temp-path factories and a build-scoped `Scratch(...)` helper. Tamp's `AbsolutePath` is a near-port; see [Paths & Filesystem](Paths-And-Filesystem) for the full method reference.
- **Tool-wrapper shape.** `Tool.Build(s => s.SetX(...))` — typed configurer returning a plan. Tamp's wrappers follow the same pattern.

## What's different on purpose

### Naming convention

NUKE: one big `Nuke.Common` package with all the wrapper extensions inside, plus `Nuke.Build`, `Nuke.GlobalTool`, etc.

Tamp: each tool wrapper is an **independently versioned package**, with the wrapped-tool major in the name when the CLI surface breaks across majors:

| NUKE | Tamp |
|---|---|
| `using Nuke.Common.Tools.DotNet;` | `using Tamp.NetCli.V10;` (or `.V8`, `.V9`) |
| `using Nuke.Common.Tools.Docker;` | `using Tamp.Docker.V27;` |

Recorded in [ADR 0002](https://github.com/tamp-build/tamp/blob/main/docs/adr/0002-package-naming-convention.md). The motivation is the lifecycle problem that broke NUKE: every wrapper bottlenecked on one repo's release cadence. Tamp pushes wrappers out where each can move independently.

### Failure handling — added

NUKE has `AssuredAfterFailure` (always run after the build) and `ProceedAfterFailure` (this target's failure shouldn't stop the build, equivalent to Tamp's `FailureMode.Continue`). Tamp adds **`OnFailureOf(name)`** — a true catch handler that runs only when the named target fails. NUKE has nothing like this; the closest in NUKE is wrapping the failing target in try/catch inside a single `Executes` block.

```csharp
// Tamp:
Target Notify => _ => _
    .OnFailureOf(nameof(Deploy))
    .Executes(() => Slack.Post(...));
```

See [Failure Handling](Failure-Handling) for the full decision matrix.

### Dependency edges

NUKE: `DependsOn`, `DependentFor`, `Before`, `After`, `Triggers`, `TriggeredBy`. Tamp has the same except `DependentFor` (the inverse direction of `DependsOn`) — you can express the same thing by adding `DependsOn` on the receiving end, and we found this clearer in practice.

### Internal vs Unlisted

NUKE: `Unlisted()` hides a target from `--list`.

Tamp 1.1.0+: every target is top-level (listed) by default; mark internal helpers with `.Internal()`. Same shape as NUKE's `Unlisted()` — different name to avoid implying the target is unreachable. Hidden targets stay invokable by name and surface under `--list --all`. The pre-1.1.0 inverse `TopLevel()` marker is obsolete and a no-op; remove it during the upgrade.

### Components / mixins

NUKE has `Nuke.Components`, an interface-based mixin pattern for target reuse. Tamp has [`Tamp.Components`](https://github.com/tamp-build/tamp/blob/main/docs/adr/0020-tamp-components.md) since 1.17.0, with the same idea and a smaller surface:

- `IRestore`, `ICompile`, `ITest` and `IPack` declare a target and a `*Plan()`. The `dotnet` bodies are `IDotNetRestore`, `IDotNetCompile`, `IDotNetTest` and `IDotNetPack` in `Tamp.Components.NetCli.V10` / `.V11`.
- There are no settings hooks (`CompileSettings`, `PackSettings`, …). To change one setting you implement the `*Plan()` and restate the whole command ([#219](https://github.com/tamp-build/tamp/issues/219)).
- `IPublish`, `IReportCoverage`, `IHazGitRepository` and others are not shipped. You write those targets out ([#220](https://github.com/tamp-build/tamp/issues/220) covers the first two).

### CI configuration generation

NUKE generates CI YAML from build code (`[GitHubActions(...)]`, `[AzurePipelines(...)]`, etc.). Tamp does **not** ship this. Configuration is hand-written YAML for now. The thinking: most teams treat their CI YAML as the source of truth for *when* things run, and the build script as the source of truth for *what* runs. Tamp builds the latter and stays out of the former.

### Schema-driven wrapper codegen

NUKE has `Nuke.Tooling.Generator` — JSON schemas describe each tool's CLI; codegen produces the wrapper classes. Tamp's wrappers are hand-authored today. Codegen is on the roadmap (deferred [ADR 0013](https://github.com/tamp-build/tamp/tree/main/docs/adr)) and will eliminate the V8/V9/V10 duplication; for the moment it's small enough to maintain manually.

### Logging

NUKE uses Serilog. Tamp ships a minimal in-house `Logger` with `Trace/Debug/Info/Warn/Error` levels, no external deps. Output flows through a `RedactingTextWriter` so registered secrets are scrubbed automatically. A future `Tamp.Logging.Serilog` package would adapt the calls into a Serilog pipeline for consumers who want it.

## Concept mapping table

| NUKE | Tamp |
|---|---|
| `class Build : NukeBuild` | `class Build : TampBuild` |
| `[Parameter] string Configuration` | `[Parameter] string Configuration` |
| `[Solution] readonly Solution Solution` | `[Solution] readonly Solution Solution` |
| `[GitRepository] readonly GitRepository GitRepository` | `[GitRepository] readonly GitRepository Git` |
| `[GitVersion] readonly GitVersion GitVersion` | (not yet — `Tamp.GitVersion` planned) |
| `[NuGetPackage("foo")] readonly Tool Foo` | `[NuGetPackage("foo")] readonly Tool Foo` |
| `Target Compile => _ => _.DependsOn(Restore).Executes(...)` | `Target Compile => _ => _.DependsOn(nameof(Restore)).Executes(...)` |
| `OnlyWhenStatic / OnlyWhenDynamic` | `OnlyWhen` (single method; expression always captured) |
| `Requires(() => Solution)` | `Requires(() => Solution != null)`. Checked when the target is reached, not before the build starts: [details](Build-Script-Authoring#when-requirements-are-checked) |
| `Triggers(...)` / `TriggeredBy(...)` | same |
| `AssuredAfterFailure()` | same |
| `ProceedAfterFailure()` | `FailureMode(FailureMode.Continue)` |
| (no equivalent) | `OnFailureOf(nameof(X))` — catch handler |
| `Unlisted()` | `Internal()` (1.1.0+) — same shape, renamed to remove the "unreachable" implication |
| `DotNetTasks.DotNetBuild(...)` | `DotNet.Build(...)` (different namespace per major: `Tamp.NetCli.V10`) |
| `DockerTasks.DockerBuild(...)` | `Docker.Build(...)` (`Tamp.Docker.V27`) |
| `RootDirectory` / `TemporaryDirectory` | same |

## Migration recipe

1. **Project setup.** Create `build/Build.csproj` referencing `Tamp.Core` + the modules you need. Replace NUKE references.
2. **Class.** Change `: NukeBuild` to `: TampBuild`.
3. **Imports.** `using Nuke.Common.Tools.DotNet;` → `using Tamp.NetCli.V10;` (pick the V matching your dotnet SDK).
4. **Targets.** Convert wrapper calls — `DotNetTasks.DotNetBuild` → `DotNet.Build`. Most flag setters keep identical names.
5. **Parameter expressions.** `Requires(() => Solution)` becomes `Requires(() => Solution != null)`.
6. **`nameof` for dep references.** Tamp's `DependsOn` takes target names; NUKE accepts both delegates and names. Use `nameof(OtherTarget)`.
7. **`Unlisted` → `Internal()`.** Targets are visible by default in Tamp 1.1.0+; mark helpers you don't want surfaced in `--list` with `.Internal()`. If you've migrated from a pre-1.1.0 Tamp build, strip the obsolete `.TopLevel()` calls — they're now no-ops.
8. **Components.** If you used `Nuke.Components` interfaces, see [Components / mixins](#components--mixins) above.
9. **CI YAML.** If NUKE was generating your YAML, hand-write it. Tamp ships GitHub Actions / Azure DevOps / TeamCity vendor adapters but doesn't generate the workflow files themselves.

## See also

- [Build Script Authoring](Build-Script-Authoring) — full DSL surface
- [Module Catalog](Module-Catalog) — every wrapper Tamp ships
- [Migrating from Cake](Migrating-From-Cake) — sibling guide
