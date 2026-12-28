# Tamp

> Pack the build down tight.

[![tamp-findings status](https://tamp-findings.brewingcoder.com/badge/ee63b033cff34f5f9e891ba10e86b6ae.svg)](https://tamp-findings.brewingcoder.com)

A small-core, plugin-driven build automation framework for .NET 10 and .NET 11. Cross-platform. Honest about resources. Forkable — and **agent-first**: the build emits a canonical machine channel (a typed event stream + an MCP control surface), not just a human console, so a coding agent is a first-class parallel worker rather than something screen-scraping your CLI. → [**Agent-first**](docs/agent-first.md).

---

## Where Tamp came from, and why

NUKE was the right idea executed in a way that didn't survive its maintainer. Every tool wrapper lived in the framework's main assembly, every release was bottlenecked on one person's evenings, and every breaking change in `dotnet`, `docker`, or `sonar-scanner` waited for an upstream cut. When NUKE's lifecycle stalled, the .NET community had no fallback that wasn't also a lifecycle bet.

Tamp fixes the architecture, not the personality. Core stays small. Tool wrappers ship as independently-versioned NuGet packages from independent satellite repos. The host environment — Windows + Defender, Linux in a cgroup-limited pod, macOS with sandbox quirks — is a first-class concept rather than something the framework pretends doesn't exist. Builds run identically on a developer's laptop and in a runner pod, with the framework adapting to what it finds rather than assuming uniformity.

This is a pragmatic project. It does not aspire to be everything. It aspires to be the thing that's still working in five years when the next NUKE has gone quiet.

### Attribution

Tamp draws design lessons from:

- **NUKE** — target authoring style, IDE integration goals, the operator-pain documented in [NUKE Discussion #1564](https://github.com/nuke-build/nuke/discussions/1564) (the governance lessons learned the hard way).
- **Bullseye** — small-core philosophy, target DAG executor.
- **Bazel** — declarative resource consumption, dependency-driven scheduling.
- **Cake** — addin-versioning lessons (good) and DSL-script lessons (avoided).

What's different: Tamp's *architecture* is the resilience strategy. One small core; satellite packages versioned to the tools they wrap; no single bottleneck for the ecosystem.

---

## Status

**`Tamp.Core` 1.22.0** is the current public API; the `Tamp.*` NuGet prefix is reserved to the project ([nuget.org/profiles/tamp](https://www.nuget.org/profiles/tamp)). **91 first-party packages** are live and pin against core via standard `PackageReference`. The dogfood Release pipeline (refuses to publish if the commit's CI hasn't passed on Linux and Windows, on every target framework) ships every satellite end-to-end through Tamp itself.

Tamp is actively maintained and in daily production use — it drives dev / test / prod pipelines for several private client projects. Public releases track that work: the security chain (1.11.0) came straight out of an adopter's compliance requirement. **The [agent-first toolchain](docs/agent-first.md) ([ADR 0019](docs/adr/0019-agent-first-toolchain.md)) shipped in 1.15.0** — the canonical event stream, `tamp mcp` control surface, typed results + remedies, capability enforcement, agent economics, and end-to-end attribution are all live. **Current focus: evidence integrity** — the security pipeline's collect → publish → enforce staging and its evidence receipt (1.20.0), and the attestation evidence contract ([ADR 0023](docs/adr/0023-attestation-evidence-contract.md)) that [`tamp-findings`](#downstream-consumers--dashboards--observability) ingests.

Latest surface additions worth knowing: **NUKE → Tamp migration out of preview** — `tamp migrate nuke --verify` compiles and starts the migrated build and reports every error no marker accounts for, and `tamp mcp` gains `compile_diagnostics` and `migration_status`; the `Executes` bodies of a target run in the order written; a `[Parameter]` can be a path, a list or any type made from text; and a `[Secret]` is hidden in everything a run writes (1.22.0); **`net10.0;net11.0`** on every assembly, `Tamp.NetCli.V11` + `Tamp.Components.NetCli.V11`, and the SARIF absent-`level` fix — an omitted `level` now reads as `Warning` on every TFM rather than `None` on some of them, which had been writing `"level": "none"` into evidence files (1.21.0, [#166](https://github.com/tamp-build/tamp/issues/166)); **security-pipeline staging** — `Security` is now collect → publish → enforce, so failing a gate no longer costs the evidence, plus `EnforceSecurityPolicy`, an evidence receipt, `SecurityExpectedScans` and per-scan `status` metrics that distinguish *did not run* from *found nothing*; and SARIF dedup identity — `Distinct`/`CombineDistinct` key selectors and `tamp.alsoReportedBy` corroboration (1.20.0); **`tamp migrate nuke`** as a preview — the `Tamp.Migrate` NUKE rewriter, plus absolute-path command resolution and one shared regex match timeout (1.19.0); **long-running services** — build cancellation, `ManagedProcess`, `service.*` events (1.18.0); **`Tamp.Components`** — reusable target shapes via interface mixins, `class Build : TampBuild, ICompile, ITest, IPack` ([ADR 0020](docs/adr/0020-tamp-components.md)), and the attestation evidence contract ([ADR 0023](docs/adr/0023-attestation-evidence-contract.md)) (1.17.0). Before those: the **agent-first toolchain** — canonical `BuildEvent` stream + agent NDJSON channel (`--events` / `--reporter=json`), `tamp mcp` control surface, typed target results + `remedy`, capability tiers (`--enforce=agent`), slice-running (`--from`), agent economics (`--capture-logs`), and worker-identity attribution (1.15.0); XML documentation now ships in every package (1.15.0); `Tamp.Security.Pipeline` OTel metrics — findings + component counts (1.13.0); Wave 1+2 security wrappers split out to their own satellite repos (1.12.0); the SBOM → SAST → SCA → secrets → Dependency-Track / DefectDojo chain behind one import (1.11.0, [`docs/security-chain.md`](docs/security-chain.md)); adopter `IBuildReporter` plug-in via `[BuildReporter]` (1.10.0 — **breaking for `IBuildReporter` implementers**: `OnTargetFailed` now takes a `TargetFailureDetail` record carrying the failing target's output tail); `--list --format=json` + NDJSON `--reporter=json` (1.9.0); full TAMP001–TAMP006 analyzer family bundled with `Tamp.Core` (1.9.0+); `Tamp.Polling.Until` async helper (1.11.0+); native filesystem surface on `AbsolutePath` (1.8.0+); `Secret.Reveal()` public + TAMP004-gated (1.6.0+); async `Executes(Func<Task>)` overloads (1.5.0+); ADR-0018 diagnostics emission contract (three `ActivitySource`s + the `Tamp.Build` `Meter`), plain OpenTelemetry that goes to whatever OTLP endpoint `OTEL_EXPORTER_OTLP_ENDPOINT` names.

> **Deprecated:** `Tamp.Syft.V1` and `Tamp.OpenGrep.V1` (both 1.11.0) were reconciled away in 1.11.1. Use **`Tamp.Syft`** and **`Tamp.OpenGrep`** instead. The old IDs still resolve on nuget.org but receive no further updates.

---

## On-ramp — 30 seconds

```bash
dotnet tool install -g dotnet-tamp
cd your-repo
dotnet tamp init                          # writes build/Build.cs, build/Build.csproj, .config/dotnet-tools.json, tamp.sh/.cmd
dotnet tool restore && dotnet tamp Test
```

Needs the **.NET 10 SDK or newer** — the scaffolded `build/Build.csproj` targets `net10.0`, so SDK 11 is only required if your own projects target `net11.0`. With only SDK 11 installed, the build runs on .NET 11. `tamp init` won't overwrite an existing scaffold (`--force` does). Its templates are embedded in the CLI, so the only network call is a nuget.org lookup for the version to pin — which falls back to the CLI's own version after 5s, leaving the on-ramp working offline. The global tool ships as two NuGet packages — `Tamp.Cli` (bare command: `tamp Test`) and `dotnet-tamp` (verb form: `dotnet tamp Test`) — same code, pick whichever you prefer.

---

## What a build looks like

A Tamp build is a regular .NET console project that references `Tamp.Core` and the tool modules it needs. Standard C#, standard NuGet, no DSL, no manifest format.

```csharp
using Tamp;
using Tamp.NetCli.V10;
using Tamp.Docker.V27;

class Build : TampBuild
{
    public static int Main(string[] args) => Execute<Build>(args);

    [Parameter] Configuration Configuration = IsLocalBuild ? Configuration.Debug : Configuration.Release;
    [Secret] readonly Secret RegistryPassword = null!;
    [Solution] readonly Solution Solution = null!;
    [FromPath("docker")] readonly Tool DockerBin = null!;

    Target Clean => _ => _.Executes(() => CleanArtifacts());

    Target Compile => _ => _
        .Default()
        .DependsOn(Clean)
        .Executes(() => DotNet.Build(s => s.SetProject(Solution.Path).SetConfiguration(Configuration)));

    Target Test => _ => _
        .DependsOn(Compile)
        .Executes(() => DotNet.Test(s => s.SetProject(Solution.Path).SetConfiguration(Configuration).SetNoBuild(true)));

    Target Pack => _ => _
        .DependsOn(Test)
        .Produces("artifacts/*.nupkg")
        .Executes(() => DotNet.Pack(s => s.SetProject(Solution.Path).SetConfiguration(Configuration).SetOutput("artifacts")));

    Target Ci => _ => _.DependsOn(Pack);
}
```

```bash
dotnet tamp Ci                             # full pipeline
dotnet tamp Pack --configuration Release   # one target + parameter
dotnet tamp Ci --dry-run                   # show what would happen, run nothing
dotnet tamp --list-tree                    # targets + their dependencies
```

Target names are case-sensitive: `Ci`, not `ci`. Parameters have no short form: `--configuration`, not `-c`.

For deeper authoring patterns (target shapes, `[FromPath]` conventions, dependency declaration, `.Before(...)` ordering, the indirect-config pattern, cross-platform path helpers), see the wiki: **[Build Script Authoring](https://github.com/tamp-build/tamp/wiki/Build-Script-Authoring)** and **[Pitfalls](https://github.com/tamp-build/tamp/wiki/Pitfalls)**.

---

## Agent-first — Tamp speaks to machines, not just humans

When Tamp started, a build tool had one audience: it printed to a console and a person read it.
Every .NET build tool is shaped by that assumption — text first, structure bolted on afterward.
A year of building software alongside coding agents changed the assumption. Today the author's
own work is agentic across several projects — N agents in N git worktrees, editing, building, and
retrying constantly — and in that world the build has a **second first-class consumer** that
reads structure, not prose; works in parallel; pays for context by the token; and wants to call
the build like an API rather than screen-scrape a CLI.

Tamp's answer is one rule applied everywhere: **emit structure first, render text second.** The
human console is a *view* of a single canonical event stream, never a separate code path — no
"human mode vs machine mode" fork ([ADR 0019](docs/adr/0019-agent-first-toolchain.md)). Everything
below is additive and opt-in; the human console stays the default.

- **One canonical event stream.** Every build fact is emitted once as a typed `BuildEvent`; the
  console, the `IBuildReporter` surface, and the ADR-0018 OTel spans/meters are projections of
  it. `--events build.ndjson` (or `TAMP_EVENTS=…`) writes the agent NDJSON firehose to its own
  channel; `--reporter=json` gives quiet stdout NDJSON.
- **`tamp mcp` control surface.** Runs Tamp as a [Model Context Protocol](https://modelcontextprotocol.io)
  server — `list_targets` / `describe_target` / `plan` / `run_target` / `get_result` / `get_log`,
  plus `compile_diagnostics` / `migration_status` for a NUKE migration — so an agent drives the build as callable tools.
- **Typed results + remedies.** `target.finished` carries produced `outputs` (path + sha256 +
  kind), `inputsHash`, and on failure a `remedy { class, reproduce, hint }` — a command that
  re-runs *just* that failure, not a stack trace to mine.
- **Capability tiers, correct-by-default.** Under `--enforce=agent`, side-effectful work
  (publish / deploy / secret reveal) is denied unless explicitly elevated, each decision emitted
  as `gate.evaluated`. An agent iterating on a test can't deploy to prod by accident.
- **Agent economics.** A compact `FAILED (N):` summary with reproduce commands, plus opt-in
  addressable per-target logs (`--capture-logs` → `.tamp/logs/<buildId>/<target>.log`, redacted)
  so an agent fetches the one failing log instead of holding the firehose.
- **Attribution + parallel-safety by construction.** Every event/artifact carries a resolved
  `workerId` (`agent:pool/3` / `human:<login>`) that flows onto the ingest wire and into
  `tamp-findings`; satellites that spin up containers/caches namespace them per-worker so N agents
  in N worktrees don't collide.

Full surface: [**docs/agent-first.md**](docs/agent-first.md). Rationale: [ADR 0019](docs/adr/0019-agent-first-toolchain.md).

---

## Design philosophy

- **Core stays small.** `Tamp.Core` contains the target dependency graph executor, parameter injection, path utilities, process invocation, host detection, secret handling, and dry-run support. Nothing else. No tool knowledge, no CI YAML generation, no Sonar integration.
- **Modules are independently versioned.** Each tool wrapper is its own NuGet package, on its own release cadence. New `dotnet` SDK → new wrapper. Old wrapper keeps working. No forced flag day.
- **The host is real.** Tamp detects OS, container status, cgroup limits, CI vendor, tool availability. Targets declare what they need; Tamp warns or fails fast when the host can't deliver.
- **Dry runs are mandatory.** Every wrapper produces a `CommandPlan` — a typed description of what would run. The runner either dispatches the plan or prints it. Dry-run output is exactly what would execute.
- **Secrets stay secret.** Sensitive parameters are typed differently from regular parameters. The runner redacts them in logs, dry-run output, error messages, and stack traces. The type system makes leaks hard; the runtime makes them harder.
- **Structure first, text second.** Every result, diagnostic, and event is emitted once as a typed `BuildEvent`; the human console is a *view* over that one stream, and the agent NDJSON channel + MCP control surface are other views. There is no separate "machine mode" code path to drift from the human one. See [Agent-first](docs/agent-first.md).
- **Forkable by default.** Core is small enough that one person can maintain it on weekends. Modules are decoupled enough that abandoning one doesn't break the rest. The architecture is the resilience strategy.

---

## Package convention

```
Tamp.{ToolFamily}.{TargetVersion?}
```

- **`Tamp.`** — fixed brand prefix; reserved on NuGet.
- **`{ToolFamily}`** — what's wrapped: `Core`, `NetCli`, `Docker`, `Sonar`, `Yarn`, `Kubectl`, ...
- **`{TargetVersion}`** — `V{major}` of the wrapped tool, ONLY when the tool's CLI surface breaks across majors (`Tamp.NetCli.V10`, `Tamp.Docker.V27`). Stable-surface tools ship without a version suffix (`Tamp.Cargo`, `Tamp.Kubectl`).

The NuGet semver field tracks the *plugin's own* evolution within that line — so `Tamp.NetCli.V10` 1.0.0 → 1.0.1 → 1.1.0 → 2.0.0 are all wrappers for .NET 10; when .NET 11 shipped, a new package `Tamp.NetCli.V11` opened alongside it. (The `V{N}` packages that ship from *this* repo version in lockstep with `Tamp.Core`, so `Tamp.NetCli.V11` opened at 1.21.0 rather than at 1.0.0; satellites in their own repos do carry their own line.)

Full rationale: [ADR 0002 — Package naming convention](docs/adr/0002-package-naming-convention.md).

---

## Ecosystem — 91 first-party packages

The wiki's **[Module Catalog](https://github.com/tamp-build/tamp/wiki/Module-Catalog)** is the canonical reference for every published `Tamp.*` package — what it wraps, latest version, and source repo. Categories include:

- **.NET toolchain** — `Tamp.NetCli.V8/9/10/11`, `Tamp.EFCore.V8/9/10`, `Tamp.Coverlet.V6`, `Tamp.ReportGenerator.V5`, `Tamp.DotNetCoverage.V18`, `Tamp.GitVersion.V6`
- **Containers + cluster ops** — `Tamp.Docker.V27`, `Tamp.Helm.V3`, `Tamp.Kubectl`, `Tamp.Sccache`, `Tamp.AdjacentContainer(.Local/.Provisioning)`, `Tamp.Testcontainers.V4`
- **JavaScript / TypeScript** — `Tamp.Yarn.V4`, `Tamp.Npm.V10`, `Tamp.Pnpm.V12`, `Tamp.Turbo.V2`, `Tamp.Vite.V5`, `Tamp.Playwright.V1`, `Tamp.GraphQLCodegen.V5`, `Tamp.Eslint.V9`
- **Rust + desktop ship chain** — `Tamp.Cargo`, `Tamp.Tauri.V2`, `Tamp.Msix`, `Tamp.MicrosoftStoreCli`
- **Go** — `Tamp.Go` (`go build / test / vet / mod`; env-driven cross-compile + `-ldflags` version stamping)
- **SharePoint Framework** — `Tamp.Spfx`, `Tamp.SpfxCli`, `Tamp.Heft.V1` (SPFx 1.24 Heft build + `.sppkg` deploy gate)
- **Azure + ADO** — `Tamp.AzureCli.V2`, `Tamp.Bicep`, `Tamp.AzureAppService`, `Tamp.Kudu`, `Tamp.PostgresFlex`, `Tamp.AzureFunctionsCoreTools.V4`, `Tamp.AzureStaticWebApps.V2`, `Tamp.ServiceBus.V7`, `Tamp.AdoGit`, `Tamp.AdoRest.V7`, `Tamp.AdoServiceConnection.V1`
- **Database deploy** — `Tamp.SqlPackage`, `Tamp.SqlCmd`, `Tamp.MSBuildClassic`, `Tamp.MsDeploy`
- **Supply-chain security** — `Tamp.TruffleHog.V3`, `Tamp.CodeQL.V2`, `Tamp.Syft`, `Tamp.Grype`, `Tamp.SonarScanner.V10/Cli.V6`, `Tamp.OpenGrep`, `Tamp.OsvScanner.V2`, `Tamp.Trivy`, `Tamp.CycloneDx.V6`, `Tamp.DependencyTrack.V1`, `Tamp.DefectDojo.V2`, `Tamp.McpScanner` (MCP-server scanning), `Tamp.Security.Pipeline`
- **Runtime security (DAST)** — `Tamp.Zap` (OWASP ZAP automation + packaged scans), `Tamp.Nuclei` (template-driven active scanning); both normalise to SARIF and feed the same pipeline
- **Accessibility** — `Tamp.AxeCore` (axe-core scan + SARIF emit, feeds the same security pipeline)
- **Attestation + provenance** — `Tamp.GitHubAttest` (`gh attestation` + cosign keyless artifact signing / verification)
- **Observability + notifications** — `Tamp.Telemetry` (OTel emit-side bridge), `Tamp.Telegram` (`IBuildReporter` → Telegram Bot API; Slack + Discord siblings planned), `Tamp.Ingest.V1` (typed client for the `tamp-ingest-v1` egress contract)
- **Source control + tracking** — `Tamp.GitHubCli.V2`, `Tamp.YouTrack`
- **Reusable build components** — `Tamp.Components` ([ADR 0020](docs/adr/0020-tamp-components.md)): tool-agnostic target-shape interfaces (`IRestore` / `ICompile` / `ITest` / `IPack`) plus the `IHaz*` injection contracts (`IHazSolution` / `IHazConfiguration` / `IHazArtifacts`); concrete tool bodies ship as `Tamp.Components.NetCli.V10` and `Tamp.Components.NetCli.V11`. Compose a standard build with `class Build : TampBuild, ICompile, ITest, IPack`. (Tamp's answer to `Nuke.Components`.)
- **ADR conformance (agentic)** — `Tamp.Conformance` plus BYOK model adapters `Tamp.Conformance.Anthropic` / `.Bedrock` / `.OpenAiCompatible`, and `Tamp.Conformance.Quality`. Emits the `conformance.evaluated` evidence of [ADR 0023](docs/adr/0023-attestation-evidence-contract.md).
- **Migration** — `Tamp.Migrate`, the NUKE → Tamp rewriter behind `tamp migrate nuke` ([ADR 0021](docs/adr/0021-nuke-to-tamp-migration.md), [agent playbook](docs/nuke-migration/agent-playbook.md))
- **Foundation** — `Tamp.Http`, `Tamp.Sarif`, `Tamp.Sbom`, `Tamp.Templates.AspNet`
- **Editor integration** — **[Tamp for VS Code](https://github.com/tamp-build/tamp-vscode)** (`.vsix` sideload from the repo's GitHub Releases; activity-bar targets tree, Run / Dry Run / View Plan, CodeLens, hover docs, run history)

Only `Tamp.Core`, `Tamp.Cli` / `dotnet-tamp`, `Tamp.NetCli.V8/9/10/11`, `Tamp.Components` (+ `.NetCli.V10` / `.NetCli.V11`), `Tamp.Migrate`, `Tamp.DotNetCoverage.V18`, `Tamp.Sarif`, `Tamp.Sbom`, and `Tamp.Security.Pipeline` ship from this repo. Everything else lives in its own `tamp-build/tamp-*` satellite repo on its own release cadence — including the security wrappers, which moved out in 1.12.0.

All satellites ship through Tamp itself — `dotnet tamp Ci && dotnet tamp Push` running in the satellite repo's CI, dogfooding the framework end-to-end. See any satellite's `build/Build.cs` and `.github/workflows/release.yml` for the pattern.

---

## Downstream consumers — dashboards + observability

Tamp builds emit a frozen diagnostics contract (ADR-0018): three `ActivitySource`s (`Tamp.Build` / `Tamp.Build.Targets` / `Tamp.Build.Commands`), one `Meter` (`Tamp.Build`) with counters and histograms covering builds / targets / commands / memory / outcomes. Any OTel-compatible receiver picks it up — and two first-party consumers ship as self-hostable images so you can stand up the whole observability + evidence stack without an SaaS dependency:

- **[`tamp-findings`](https://github.com/tamp-build/tamp-findings)** — security / quality dashboard with federal-readiness evidence ([dashboard overview](https://github.com/tamp-build/tamp-findings/blob/main/docs/dashboard-overview.png)). Ingests SARIF (via `/ingest/findings`), CycloneDX SBOMs, coverage reports, test results, SLSA / in-toto / DSSE provenance, and per-scanner receipts; scores each build against a configurable risk policy; produces CISA SSDF attestations, VEX, POA&M, KEV exposure tracking, and VDP metadata. Built on `Tamp.Security.Pipeline` and dogfooded on itself. Token-based ingest (`cli_` / `prj_` bearer tokens, SHA-256 hashed). The egress contract is published as the [**tamp-ingest-v1**](https://github.com/tamp-build/tamp-ingest-v1) spec so other sinks can implement against the same shape. Repo: [`tamp-build/tamp-findings`](https://github.com/tamp-build/tamp-findings).

If you build a different consumer (a defect tracker, an evidence vault, a CI insights surface) and want it to receive the same wrapper output without sink-specific glue, implement against the `tamp-ingest-v1` contract — the shape is stable and the producer side already exists.

---

## Documentation

- **[Wiki](https://github.com/tamp-build/tamp/wiki)** — task-shaped guides: Build Script Authoring, Module Catalog, Parameter & Secret Injection, Paths & Filesystem, Failure Handling, Logging & Verbosity, CI Host integrations (GitHub Actions / Azure DevOps / TeamCity), Pitfalls, FAQ, Migrating from NUKE, Migrating from Cake.
- **[ADRs](docs/adr/)** — architectural decision records. The "why" behind every load-bearing choice.
- **[Security chain](docs/security-chain.md)** — the SBOM + SAST + SCA + secrets + sink chain assembled from supply-chain satellites.
- **Per-satellite READMEs** — each `tamp-build/tamp-*` repo ships its own README + CHANGELOG.

---

## Supported .NET versions

Tamp's first-party assemblies (`Tamp.Core`, `Tamp.Cli`, every `Tamp.NetCli.V{N}`, every satellite) multi-target every .NET release Microsoft considers in support — both LTS and STS. We track [Microsoft's support calendar](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core) exactly: a TFM gets added the day a new release ships, dropped the day Microsoft EOLs it.

Today: `net10.0;net11.0` (.NET 11 shipped 2026-11-10; .NET 8 and .NET 9 reached EOL the same day). Full rationale incl. the federal / regulated VDI consumer cohort: [ADR 0015 — Target framework strategy](docs/adr/0015-target-framework-strategy.md).

---

## Roadmap

**v0 — Walking skeleton.** Shipped 2026-05. Executor, parameter injection, `CommandPlan` dry-run, `Secret` type, host detection, `Tamp.Cli` + `dotnet-tamp`, `Tamp.NetCli.V8/V9/V10` (`V11` added 2026-11). Tamp self-hosts.

**v1 — Real-world coverage.** Shipped 2026-05. `Tamp.Core` API frozen for satellite pinning. `Tamp.*` NuGet prefix confirmed reserved. Tier-1 .NET + container + JS + supply-chain satellites all live. 3-OS × multi-TFM CI matrix on every satellite. Release workflow refuses to publish if the commit's CI hasn't passed.

**v1.x — Ecosystem fill.** Shipped. ADR backfill (0001–0018), per-satellite wiki pages, [migration guides from NUKE and Cake](https://github.com/tamp-build/tamp/wiki/Migrating-From-NUKE), the security chain, the VS Code extension, `tamp-findings` (and `tamp-beacon`, since retired: [ADR 0028](docs/adr/0028-retire-tamp-beacon.md)). Additional wrappers continue to land as adopters ask.

**v2 — Adoption (current).** The **[agent-first toolchain](docs/agent-first.md) shipped** ([ADR 0019](docs/adr/0019-agent-first-toolchain.md)): one canonical `BuildEvent` stream with the agent NDJSON channel, the `tamp mcp` MCP control surface (targets as callable tools), typed target results + remedies, capability-tier enforcement, agent economics (compact summaries + addressable logs), worker-identity attribution through to `tamp-findings`, and the satellite parallel-safety sweep. Reporting + attestation remains an active workstream (`tamp-findings`, `Tamp.GitHubAttest`, SLSA / in-toto / DSSE provenance, CISA SSDF evidence). **`Tamp.Components` shipped** ([ADR 0020](docs/adr/0020-tamp-components.md)) — reusable target-shape interfaces + `IHaz*` injection contracts, Tamp's answer to `Nuke.Components`. Still queued: schema-driven wrapper generation with AI-assisted bootstrapping from `--help` output ([ADR 0013](docs/adr/0013-schema-driven-wrappers.md)); JetBrains Fleet extension (`tamp-fleet`), sibling to the VS Code one; community module template.

**Explicitly out of scope:** distributed builds (Bazel-style remote execution is a different project). Build script DSLs (Tamp builds are .NET console projects, period). CI YAML generation — most teams treat CI config as the source of truth for *when* things run and the build script as the source of truth for *what* runs; Tamp owns the latter and stays out of the former.

---

## Known gaps — read before you migrate

Honest limits, so you find them here rather than halfway through a port:

- **NUKE → Tamp conversion is assisted, not automatic.** `tamp migrate nuke` rewrites what it has a mapping for and leaves a `// TAMP-MIGRATE(<rule-id>)` marker at every place it does not touch. You finish those by hand, with the [migration guide](https://github.com/tamp-build/tamp/wiki/Migrating-From-NUKE); `--verify` then tells you whether anything the compiler rejects is left without a marker. A build that customises the targets of `Nuke.Components` has those restated by hand. There is no converter for Cake.
- **Wrapper codegen isn't built.** Wrappers are hand-authored, which is why `NetCli.V8/V9/V10/V11` carry real duplication. Deferred in [ADR 0013](docs/adr/0013-schema-driven-wrappers.md); tractable by hand at current scale.
- **Logging is in-house, not Serilog.** `Tamp.Core` ships a minimal `Logger` with no external dependencies, routed through a `RedactingTextWriter` so registered secrets are scrubbed. A `Tamp.Logging.Serilog` adapter would be a welcome satellite; nobody has written one.
- **The community module registry is empty.** [`docs/community-modules.md`](docs/community-modules.md) exists and the inclusion criteria are written, but no third-party module is listed yet. Be the first.

---

## Governance

Community-maintained. Contributions from humans and AI agents welcome, and there is **no CLA**. Full rules: [ADR 0009 — Governance and namespace policy](docs/adr/0009-governance-and-namespace-policy.md).

The package convention is the contract: anyone can publish `Tamp.{ToolFamily}.V{N}` packages without coordinating with core maintainers. Core maintainers reserve the right to bless packages as "official first-party" but do not gatekeep what can exist, and will not pursue takedowns on naming grounds alone. Forkability without gatekeeping is the point.

How to engage, by size of change:

- **Typo** → open a PR.
- **Bug fix / new wrapper verb** → [open an issue](https://github.com/tamp-build/tamp/issues) first, then a PR. See [CONTRIBUTING.md](CONTRIBUTING.md).
- **Wrap a new tool** → just publish it as `Tamp.{Tool}`. No permission needed. Then send a PR adding it to [`docs/community-modules.md`](docs/community-modules.md).
- **Change a load-bearing design decision** (e.g. *generate CI YAML from the build script*) → open a PR adding an ADR with `Status: Proposed`. Anyone may propose one (ADR 0009 §3.1); lazy consensus carries it after 7 days without objection.

Decision-making is currently BDFL with a single maintainer ([MAINTAINERS.md](MAINTAINERS.md)); ADR 0009 §2.5 retires that rule automatically once the team reaches four maintainers. Two process ADRs bound the review loop in both directions: [0016](docs/adr/0016-decision-silence-forfeits.md) (maintainer silence forfeits the right to weigh in) and [0017](docs/adr/0017-pr-staleness-autoclose.md) (contributor silence on review feedback auto-closes the PR — reopenable freely).

Participation is governed by the [Code of Conduct](CODE_OF_CONDUCT.md); vulnerabilities go through [SECURITY.md](SECURITY.md).

License: MIT — see [LICENSE](LICENSE) and [ADR 0007](docs/adr/0007-license-mit.md) for the rationale.

## CI platform coverage

Every pull request and every push to `main` is built and tested on **Linux and Windows**, on both `net10.0` and
`net11.0`. **macOS** is built and tested every night, and on a manual run of the CI workflow, not on each change
([tamp#296](https://github.com/tamp-build/tamp/issues/296)). So a release has passed Linux and Windows on its own
commit, and macOS on a commit that can be up to a day older.

> Hosted macOS runners are scarce. With macOS on every change, a job could wait a day for a runner and then be
> cancelled, which marked a run as failed although every test in it had passed.
>
> If a macOS job is **cancelled with an empty `runner_name` and no steps**, no runner was assigned to it. That is
> capacity, never a test failure, because no test ran, and **re-running the job is the fix**.
