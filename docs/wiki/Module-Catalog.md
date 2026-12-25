# Module Catalog

Every first-party Tamp module currently shipping. **The Version column is live** — each badge is read from nuget.org when the page loads, so it shows the current version, not the version when this page was written. Versions differ by family: the core line moves together, each satellite on its own.

This page is checked nightly against nuget.org (`tools/wiki/catalog-check.mjs`): a published package with no row here, or a row for a package that isn't published, fails the check. One package per row, so every id is copyable. The contract for each is the same: import the namespace, call a static method that returns a `CommandPlan`, hand it to the executor.

> **1.2.0 surface note** — CLI wrappers ship fluent `s => s.Set*()` configurers and, for most verbs, object-init `new() { ... }` overloads. Not every package is that shape: [Tamp.McpScanner](Tamp-McpScanner) sets plain properties in its lambda, [Tamp.Conformance](Tamp-Conformance) is configured through records, and [Tamp.Go](Tamp-Go) has object-init overloads on nine verbs only. A package's own page says which it is. See [Module shape](#module-shape-what-youll-see-in-every-wrapper) below for the comparison.
>
> **1.6.0 surface note** — `Secret.Reveal()` is now `public`, gated by the [TAMP004 analyzer](Tamp-Analyzers#tamp004) instead of per-satellite `[InternalsVisibleTo]` entries. Net-new satellites no longer require a Tamp.Core bump just to handle a service-principal secret or cert password.
>
> **1.9.0 surface note** — TAMP005 + TAMP006 analyzers added; the full analyzer family is now TAMP001–TAMP006. See [Analyzers](Tamp-Analyzers).

## Framework + global tool

| Package | Version | Wraps | Reference |
|---|---|---|---|
| `Tamp.Core` | [![Tamp.Core on nuget.org](https://img.shields.io/nuget/v/Tamp.Core?label=)](https://www.nuget.org/packages/Tamp.Core) | The framework itself — target executor, parameter injection, path API, host detection, secret handling, dry-run, `Polling.Until` async helper, ADR-0018 diagnostics contract. Ships the analyzer family (TAMP001–TAMP006) bundled at `analyzers/dotnet/cs/`. Targets `net10.0;net11.0`. | [analyzers](Tamp-Analyzers) |
| `Tamp.Cli` | [![Tamp.Cli on nuget.org](https://img.shields.io/nuget/v/Tamp.Cli?label=)](https://www.nuget.org/packages/Tamp.Cli) | The global tool, bare-command flavor (`tamp <target>`) | — |
| `dotnet-tamp` | [![dotnet-tamp on nuget.org](https://img.shields.io/nuget/v/dotnet-tamp?label=)](https://www.nuget.org/packages/dotnet-tamp) | The global tool, dotnet-verb flavor (`dotnet tamp <target>`) | — |
| `Tamp.Components` | [![Tamp.Components on nuget.org](https://img.shields.io/nuget/v/Tamp.Components?label=)](https://www.nuget.org/packages/Tamp.Components) | Reusable target *shapes* as interface mixins — `IRestore` / `ICompile` / `ITest` / `IPack` plus the `IHaz*` injection contracts (`IHazSolution`, `IHazConfiguration`, `IHazArtifacts`). Tool-agnostic: the interfaces declare the shape, a companion package supplies the bodies. Compose with `class Build : TampBuild, ICompile, ITest, IPack`. ([ADR 0020](https://github.com/tamp-build/tamp/blob/main/docs/adr/0020-tamp-components.md)) | inside `tamp` core repo |
| `Tamp.Components.NetCli.V10` | [![Tamp.Components.NetCli.V10 on nuget.org](https://img.shields.io/nuget/v/Tamp.Components.NetCli.V10?label=)](https://www.nuget.org/packages/Tamp.Components.NetCli.V10) | The concrete `dotnet` bodies for those shapes, written for the SDK 10 CLI. The package does not select the SDK: your `PATH` and `global.json` do. [Which one to pick](Build-Components#the-two-layers). | inside `tamp` core repo |
| `Tamp.Components.NetCli.V11` | [![Tamp.Components.NetCli.V11 on nuget.org](https://img.shields.io/nuget/v/Tamp.Components.NetCli.V11?label=)](https://www.nuget.org/packages/Tamp.Components.NetCli.V11) | The same bodies, written for the SDK 11 CLI. | inside `tamp` core repo |
| `Tamp.Migrate` | [![Tamp.Migrate on nuget.org](https://img.shields.io/nuget/v/Tamp.Migrate?label=)](https://www.nuget.org/packages/Tamp.Migrate) | The NUKE → Tamp rewriter behind `tamp migrate nuke` (**preview**). A separate dotnet tool so Roslyn stays out of the `tamp` tool every CI run installs. Parses the NUKE build with no restore and no compile, applies the `auto` rows of the embedded `mapping.yaml`, and leaves a `// TAMP-MIGRATE(<rule-id>)` marker at every site it will not touch. Refuses to run on a dirty git tree. `--verify` then compiles the migrated build and reports the compiler errors no marker accounts for, and starts a build that compiles with `--list`, which runs no target. Exit codes: 0 nothing unflagged, and a build without errors starts; 4 unflagged errors; 5 could not be verified; 6 a report file can't be read or written; 7 it compiles but does not start. ([ADR 0021](https://github.com/tamp-build/tamp/blob/main/docs/adr/0021-nuke-to-tamp-migration.md)) | [Migrating from NUKE](Migrating-From-NUKE) |

## .NET toolchain

| Package | Version | Wraps | Reference |
|---|---|---|---|
| [`Tamp.NetCli.V8`](Tamp-NetCli) | [![Tamp.NetCli.V8 on nuget.org](https://img.shields.io/nuget/v/Tamp.NetCli.V8?label=)](https://www.nuget.org/packages/Tamp.NetCli.V8) | .NET 8 SDK CLI (`dotnet build / test / pack / publish / restore / clean / format`). **Retargeted, not retired** at 1.21.0: the assembly loads on `net10.0`/`net11.0` and still drives the `dotnet 8` CLI. | [reference](Tamp-NetCli) |
| [`Tamp.NetCli.V9`](Tamp-NetCli) | [![Tamp.NetCli.V9 on nuget.org](https://img.shields.io/nuget/v/Tamp.NetCli.V9?label=)](https://www.nuget.org/packages/Tamp.NetCli.V9) | .NET 9 SDK CLI | [reference](Tamp-NetCli) |
| [`Tamp.NetCli.V10`](Tamp-NetCli) | [![Tamp.NetCli.V10 on nuget.org](https://img.shields.io/nuget/v/Tamp.NetCli.V10?label=)](https://www.nuget.org/packages/Tamp.NetCli.V10) | .NET 10 SDK CLI | [reference](Tamp-NetCli) |
| [`Tamp.NetCli.V11`](Tamp-NetCli) | [![Tamp.NetCli.V11 on nuget.org](https://img.shields.io/nuget/v/Tamp.NetCli.V11?label=)](https://www.nuget.org/packages/Tamp.NetCli.V11) | .NET 11 SDK CLI. Same surface as V10; opened at 1.21.0 when .NET 11 shipped. | [reference](Tamp-NetCli) |
| [`Tamp.DotNetCoverage.V18`](Tamp-DotNetCoverage) | [![Tamp.DotNetCoverage.V18 on nuget.org](https://img.shields.io/nuget/v/Tamp.DotNetCoverage.V18?label=)](https://www.nuget.org/packages/Tamp.DotNetCoverage.V18) | `dotnet-coverage` collector and merge | [reference](Tamp-DotNetCoverage) |
| `Tamp.Coverlet.V6` | [![Tamp.Coverlet.V6 on nuget.org](https://img.shields.io/nuget/v/Tamp.Coverlet.V6?label=)](https://www.nuget.org/packages/Tamp.Coverlet.V6) | Coverlet 6 config-builder — type-safe Format / Include / Exclude / UseSourceLink for `dotnet test --collect "XPlat Code Coverage"` | [`tamp-coverlet`](https://github.com/tamp-build/tamp-coverlet) |
| `Tamp.ReportGenerator.V5` | [![Tamp.ReportGenerator.V5 on nuget.org](https://img.shields.io/nuget/v/Tamp.ReportGenerator.V5?label=)](https://www.nuget.org/packages/Tamp.ReportGenerator.V5) | ReportGenerator — coverage HTML / badge / markdown | [`tamp-reportgenerator`](https://github.com/tamp-build/tamp-reportgenerator) |
| `Tamp.EFCore.V8` | [![Tamp.EFCore.V8 on nuget.org](https://img.shields.io/nuget/v/Tamp.EFCore.V8?label=)](https://www.nuget.org/packages/Tamp.EFCore.V8) | EF Core 8 `dotnet ef` migrations. | [`tamp-ef`](https://github.com/tamp-build/tamp-ef) |
| `Tamp.EFCore.V9` | [![Tamp.EFCore.V9 on nuget.org](https://img.shields.io/nuget/v/Tamp.EFCore.V9?label=)](https://www.nuget.org/packages/Tamp.EFCore.V9) | EF Core 9 `dotnet ef` migrations. | [`tamp-ef`](https://github.com/tamp-build/tamp-ef) |
| `Tamp.EFCore.V10` | [![Tamp.EFCore.V10 on nuget.org](https://img.shields.io/nuget/v/Tamp.EFCore.V10?label=)](https://www.nuget.org/packages/Tamp.EFCore.V10) | EF Core 10 `dotnet ef` migrations, plus `MigrationFanout` for multi-tenant rollouts (strict serial ordering at `Concurrency=1` since 0.4.0). | [`tamp-ef`](https://github.com/tamp-build/tamp-ef) |
| `Tamp.GitVersion.V6` | [![Tamp.GitVersion.V6 on nuget.org](https://img.shields.io/nuget/v/Tamp.GitVersion.V6?label=)](https://www.nuget.org/packages/Tamp.GitVersion.V6) | GitVersion 6 — SemVer from git history | [`tamp-gitversion`](https://github.com/tamp-build/tamp-gitversion) |

## Containers + build

| Package | Version | Wraps | Reference |
|---|---|---|---|
| [`Tamp.Docker.V27`](Tamp-Docker) | [![Tamp.Docker.V27 on nuget.org](https://img.shields.io/nuget/v/Tamp.Docker.V27?label=)](https://www.nuget.org/packages/Tamp.Docker.V27) | Docker 27.x CLI. **0.3.0:** `Docker.Build` routes to BuildKit (`docker buildx build`); pre-BuildKit builder available as `Docker.LegacyBuild`. `tag`, `push`, `pull`, full `compose` + `buildx` sub-facades. | [reference](Tamp-Docker) |
| `Tamp.Testcontainers.V4` | [![Tamp.Testcontainers.V4 on nuget.org](https://img.shields.io/nuget/v/Tamp.Testcontainers.V4?label=)](https://www.nuget.org/packages/Tamp.Testcontainers.V4) | Diagnostic library for testcontainers-dotnet pipelines. Probes Docker capability + sibling-container restrictions for CI gating. | [`tamp-testcontainers`](https://github.com/tamp-build/tamp-testcontainers) |
| `Tamp.AdjacentContainer` | [![Tamp.AdjacentContainer on nuget.org](https://img.shields.io/nuget/v/Tamp.AdjacentContainer?label=)](https://www.nuget.org/packages/Tamp.AdjacentContainer) | Host-mode contracts for reaching an adjacent sidecar through a connection-string env var (`TampHostConnection.FromEnvironment`). **No Testcontainers dependency** — for build and orchestration projects. | [`tamp-adjacent-container`](https://github.com/tamp-build/tamp-adjacent-container) |
| `Tamp.AdjacentContainer.Local` | [![Tamp.AdjacentContainer.Local on nuget.org](https://img.shields.io/nuget/v/Tamp.AdjacentContainer.Local?label=)](https://www.nuget.org/packages/Tamp.AdjacentContainer.Local) | The dual-mode test-project package: probe for the sidecar's env var, fall back to spawning one locally with Testcontainers. Postgres / Azurite / Service Bus emulator builders. | [`tamp-adjacent-container`](https://github.com/tamp-build/tamp-adjacent-container) |
| `Tamp.AdjacentContainer.Provisioning` | [![Tamp.AdjacentContainer.Provisioning on nuget.org](https://img.shields.io/nuget/v/Tamp.AdjacentContainer.Provisioning?label=)](https://www.nuget.org/packages/Tamp.AdjacentContainer.Provisioning) | The CI-side companion: generates the `docker-compose.yml` for the sidecars. | [`tamp-adjacent-container-provisioning`](https://github.com/tamp-build/tamp-adjacent-container-provisioning) |
| `Tamp.Helm.V3` | [![Tamp.Helm.V3 on nuget.org](https://img.shields.io/nuget/v/Tamp.Helm.V3?label=)](https://www.nuget.org/packages/Tamp.Helm.V3) | Helm v3 CLI — Upgrade, Template, Lint, Package, Push | [`tamp-helm`](https://github.com/tamp-build/tamp-helm) |
| `Tamp.Kubectl` | [![Tamp.Kubectl on nuget.org](https://img.shields.io/nuget/v/Tamp.Kubectl?label=)](https://www.nuget.org/packages/Tamp.Kubectl) | `kubectl` — apply, rollout, get, delete, context selection. Unsuffixed because the CLI's surface is stable across majors (ADR 0002). | [`tamp-kubectl`](https://github.com/tamp-build/tamp-kubectl) |
| `Tamp.Sccache` | [![Tamp.Sccache on nuget.org](https://img.shields.io/nuget/v/Tamp.Sccache?label=)](https://www.nuget.org/packages/Tamp.Sccache) | mozilla/sccache shared compile cache — transparent `RUSTC_WRAPPER`. Backends: local, S3, Azure Blob, GCS, Redis, memcached, GitHub Actions cache. | [`tamp-sccache`](https://github.com/tamp-build/tamp-sccache) |

## JavaScript / TypeScript toolchain

| Package | Version | Wraps | Reference |
|---|---|---|---|
| [`Tamp.Yarn.V4`](Tamp-Yarn) | [![Tamp.Yarn.V4 on nuget.org](https://img.shields.io/nuget/v/Tamp.Yarn.V4?label=)](https://www.nuget.org/packages/Tamp.Yarn.V4) | Yarn Berry 4 (`install`, `run`, workspaces, `npm publish`) | [reference](Tamp-Yarn) |
| `Tamp.Npm.V10` | [![Tamp.Npm.V10 on nuget.org](https://img.shields.io/nuget/v/Tamp.Npm.V10?label=)](https://www.nuget.org/packages/Tamp.Npm.V10) | npm 10+ CLI — sibling to Tamp.Yarn.V4 | [`tamp-npm`](https://github.com/tamp-build/tamp-npm) |
| [`Tamp.Pnpm.V12`](Tamp-Pnpm) | [![Tamp.Pnpm.V12 on nuget.org](https://img.shields.io/nuget/v/Tamp.Pnpm.V12?label=)](https://www.nuget.org/packages/Tamp.Pnpm.V12) | pnpm 12 CLI — `install`, `run`, `exec`, `dlx`, workspace filtering (`--filter`), `--frozen-lockfile` for CI | [`tamp-pnpm`](https://github.com/tamp-build/tamp-pnpm) |
| [`Tamp.Turbo.V2`](Tamp-Turbo) | [![Tamp.Turbo.V2 on nuget.org](https://img.shields.io/nuget/v/Tamp.Turbo.V2?label=)](https://www.nuget.org/packages/Tamp.Turbo.V2) | Turborepo 2 (`run`, `prune --docker`, `ls`, `info`, `daemon`) | [reference](Tamp-Turbo) |
| [`Tamp.Vite.V5`](Tamp-Vite) | [![Tamp.Vite.V5 on nuget.org](https://img.shields.io/nuget/v/Tamp.Vite.V5?label=)](https://www.nuget.org/packages/Tamp.Vite.V5) | Vite 5 (`dev`, `build`, `preview`, `optimize`) **and** Vitest 1 (`run`, `watch`, `related`, `bench`, `typecheck`) | [reference](Tamp-Vite) |
| [`Tamp.GraphQLCodegen.V5`](Tamp-GraphQLCodegen) | [![Tamp.GraphQLCodegen.V5 on nuget.org](https://img.shields.io/nuget/v/Tamp.GraphQLCodegen.V5?label=)](https://www.nuget.org/packages/Tamp.GraphQLCodegen.V5) | `graphql-code-generator` 5 (`generate`, `init`, `--watch`, `--require`) | [reference](Tamp-GraphQLCodegen) |
| [`Tamp.Playwright.V1`](Tamp-Playwright) | [![Tamp.Playwright.V1 on nuget.org](https://img.shields.io/nuget/v/Tamp.Playwright.V1?label=)](https://www.nuget.org/packages/Tamp.Playwright.V1) | Playwright 1 (test, install, codegen, show-report, merge-reports, sharding) | [reference](Tamp-Playwright) |
| `Tamp.Eslint.V9` | [![Tamp.Eslint.V9 on nuget.org](https://img.shields.io/nuget/v/Tamp.Eslint.V9?label=)](https://www.nuget.org/packages/Tamp.Eslint.V9) | ESLint v9 CLI — TS/JS style + best-practice linting with SARIF output for the security pipeline. Smart binary resolution: project-local `node_modules/.bin/eslint` → `pnpm exec` → `npm exec` → global PATH → pre-flight skip via `EslintBinaryResolver.IsAvailable`. | [`tamp-eslint`](https://github.com/tamp-build/tamp-eslint) |

## Rust + desktop ship chain (Microsoft Store)

End-to-end: Rust core → Tauri bundle → MSIX package → signed → Partner Center submission. Each step a typed Tamp target.

| Package | Version | Wraps | Reference |
|---|---|---|---|
| `Tamp.Cargo` | [![Tamp.Cargo on nuget.org](https://img.shields.io/nuget/v/Tamp.Cargo?label=)](https://www.nuget.org/packages/Tamp.Cargo) | `cargo` CLI — build, test, check, clippy, fmt, run, bench, doc, update | [`tamp-cargo`](https://github.com/tamp-build/tamp-cargo) |
| `Tamp.Tauri.V2` | [![Tamp.Tauri.V2 on nuget.org](https://img.shields.io/nuget/v/Tamp.Tauri.V2?label=)](https://www.nuget.org/packages/Tamp.Tauri.V2) | Tauri 2.x CLI + the load-bearing `Tauri.ExternalBinPath` helper for the sidecar `binaries/<name>-<target-triple>[.exe]` contract | [`tamp-tauri`](https://github.com/tamp-build/tamp-tauri) |
| `Tamp.Msix` | [![Tamp.Msix on nuget.org](https://img.shields.io/nuget/v/Tamp.Msix?label=)](https://www.nuget.org/packages/Tamp.Msix) | Windows MSIX toolchain (`makeappx` + `signtool`) plus `Msix.SetAppxManifestVersion` for 3-part-SemVer-to-4-part-MSIX normalization | [`tamp-msix`](https://github.com/tamp-build/tamp-msix) |
| `Tamp.MicrosoftStoreCli` | [![Tamp.MicrosoftStoreCli on nuget.org](https://img.shields.io/nuget/v/Tamp.MicrosoftStoreCli?label=)](https://www.nuget.org/packages/Tamp.MicrosoftStoreCli) | Microsoft Store Developer CLI (msstore-cli) — Partner Center auth + Publish + Submission lifecycle + Flights + Rollout. Replaces the manual Partner Center web-UI submission. | [`tamp-msstore-cli`](https://github.com/tamp-build/tamp-msstore-cli) |

## Go toolchain

| Package | Version | Wraps | Reference |
|---|---|---|---|
| [`Tamp.Go`](Tamp-Go) | [![Tamp.Go on nuget.org](https://img.shields.io/nuget/v/Tamp.Go?label=)](https://www.nuget.org/packages/Tamp.Go) | The `go` CLI — `build`, `test`, `vet`, `mod`. Cross-compilation is **env-driven** (`GOOS` / `GOARCH`) rather than flag-driven, and version stamping goes through `-ldflags`; there is deliberately no `go.mod` version editor. | [`tamp-go`](https://github.com/tamp-build/tamp-go) |

## SharePoint Framework

| Package | Version | Wraps | Reference |
|---|---|---|---|
| [`Tamp.Spfx`](Tamp-Spfx) | [![Tamp.Spfx on nuget.org](https://img.shields.io/nuget/v/Tamp.Spfx?label=)](https://www.nuget.org/packages/Tamp.Spfx) | SPFx 1.22+ build + package chain (verified against 1.24), with a `.sppkg` deploy gate | [`tamp-spfx`](https://github.com/tamp-build/tamp-spfx) |
| [`Tamp.SpfxCli`](Tamp-SpfxCli) | [![Tamp.SpfxCli on nuget.org](https://img.shields.io/nuget/v/Tamp.SpfxCli?label=)](https://www.nuget.org/packages/Tamp.SpfxCli) | `@microsoft/spfx-cli` | [`tamp-spfx-cli`](https://github.com/tamp-build/tamp-spfx-cli) |
| [`Tamp.Heft.V1`](Tamp-Heft) | [![Tamp.Heft.V1 on nuget.org](https://img.shields.io/nuget/v/Tamp.Heft.V1?label=)](https://www.nuget.org/packages/Tamp.Heft.V1) | Rush Stack `heft` 1.x — the build orchestrator behind SPFx 1.22+ | [`tamp-heft`](https://github.com/tamp-build/tamp-heft) |

## Azure + ADO ops

| Package | Version | Wraps | Reference |
|---|---|---|---|
| `Tamp.AzureCli.V2` | [![Tamp.AzureCli.V2 on nuget.org](https://img.shields.io/nuget/v/Tamp.AzureCli.V2?label=)](https://www.nuget.org/packages/Tamp.AzureCli.V2) | `az` 2.x — full subscription/resource/identity surface; access tokens typed as `Secret` | [`tamp-azure-cli`](https://github.com/tamp-build/tamp-azure-cli) |
| `Tamp.Bicep` | [![Tamp.Bicep on nuget.org](https://img.shields.io/nuget/v/Tamp.Bicep?label=)](https://www.nuget.org/packages/Tamp.Bicep) | Bicep CLI (`build`, `lint`, `format`, `version`) plus `az deployment group create` via the unified facade | [`tamp-bicep`](https://github.com/tamp-build/tamp-bicep) |
| `Tamp.AzureAppService` | [![Tamp.AzureAppService on nuget.org](https://img.shields.io/nuget/v/Tamp.AzureAppService?label=)](https://www.nuget.org/packages/Tamp.AzureAppService) | App Service slot orchestration + lifecycle (`webapp deployment slot swap / list / create / delete`) | [`tamp-azure-app-service`](https://github.com/tamp-build/tamp-azure-app-service) |
| `Tamp.Kudu` | [![Tamp.Kudu on nuget.org](https://img.shields.io/nuget/v/Tamp.Kudu?label=)](https://www.nuget.org/packages/Tamp.Kudu) | Azure App Service Kudu REST + adjacent Management API endpoints (vfs, command, config references) | [`tamp-kudu`](https://github.com/tamp-build/tamp-kudu) |
| `Tamp.PostgresFlex` | [![Tamp.PostgresFlex on nuget.org](https://img.shields.io/nuget/v/Tamp.PostgresFlex?label=)](https://www.nuget.org/packages/Tamp.PostgresFlex) | Azure Database for PostgreSQL Flexible Server admin — lifecycle, firewall, parameters | [`tamp-postgres-flex`](https://github.com/tamp-build/tamp-postgres-flex) |
| `Tamp.AzureFunctionsCoreTools.V4` | [![Tamp.AzureFunctionsCoreTools.V4 on nuget.org](https://img.shields.io/nuget/v/Tamp.AzureFunctionsCoreTools.V4?label=)](https://www.nuget.org/packages/Tamp.AzureFunctionsCoreTools.V4) | Azure Functions Core Tools (`func`) 4.x — publish, log streaming, settings sync; access token typed as `Secret` via stdin | [`tamp-azure-functions-core-tools`](https://github.com/tamp-build/tamp-azure-functions-core-tools) |
| `Tamp.AzureStaticWebApps.V2` | [![Tamp.AzureStaticWebApps.V2 on nuget.org](https://img.shields.io/nuget/v/Tamp.AzureStaticWebApps.V2?label=)](https://www.nuget.org/packages/Tamp.AzureStaticWebApps.V2) | `@azure/static-web-apps-cli` (swa) — Azure SWA deploy CLI | [`tamp-azure-static-web-apps`](https://github.com/tamp-build/tamp-azure-static-web-apps) |
| `Tamp.ServiceBus.V7` | [![Tamp.ServiceBus.V7 on nuget.org](https://img.shields.io/nuget/v/Tamp.ServiceBus.V7?label=)](https://www.nuget.org/packages/Tamp.ServiceBus.V7) | Azure Service Bus admin CRUD + topology convergence helper | [`tamp-servicebus`](https://github.com/tamp-build/tamp-servicebus) |
| `Tamp.AdoGit` | [![Tamp.AdoGit on nuget.org](https://img.shields.io/nuget/v/Tamp.AdoGit?label=)](https://www.nuget.org/packages/Tamp.AdoGit) | PAT-injected git for Azure DevOps — bakes `-c http.extraHeader=…` into every fetch/push/clone | [`tamp-ado-git`](https://github.com/tamp-build/tamp-ado-git) |
| `Tamp.AdoRest.V7` | [![Tamp.AdoRest.V7 on nuget.org](https://img.shields.io/nuget/v/Tamp.AdoRest.V7?label=)](https://www.nuget.org/packages/Tamp.AdoRest.V7) | Azure DevOps REST API 7.1 — typed surface for PRs, builds, service endpoints, environments, agent pools, branch policies; PAT typed as `Secret` | [`tamp-ado-rest`](https://github.com/tamp-build/tamp-ado-rest) |
| `Tamp.AdoServiceConnection.V1` | [![Tamp.AdoServiceConnection.V1 on nuget.org](https://img.shields.io/nuget/v/Tamp.AdoServiceConnection.V1?label=)](https://www.nuget.org/packages/Tamp.AdoServiceConnection.V1) | End-to-end ADO WIF (Workload Identity Federation) service connection creation — orchestrates `az` + ADO REST | [`tamp-ado-service-connection`](https://github.com/tamp-build/tamp-ado-service-connection) |
| `Tamp.YouTrack` | [![Tamp.YouTrack on nuget.org](https://img.shields.io/nuget/v/Tamp.YouTrack?label=)](https://www.nuget.org/packages/Tamp.YouTrack) | Typed YouTrack REST client. Issues create / update / search / set-state. Bearer auth via `Secret`-typed permanent token. Built on `Tamp.Http`. | [`tamp-youtrack`](https://github.com/tamp-build/tamp-youtrack) |

## Classic Windows deploy chain (Wave 4)

Database publishing + on-prem IIS deploy chain for hybrid / modernized .NET stacks. `Tamp.SqlPackage` and `Tamp.SqlCmd` are cross-platform; `Tamp.MSBuildClassic` and `Tamp.MsDeploy` wrap Windows-only `msbuild.exe` / `msdeploy.exe`.

| Package | Version | Wraps | Reference |
|---|---|---|---|
| `Tamp.SqlPackage` | [![Tamp.SqlPackage on nuget.org](https://img.shields.io/nuget/v/Tamp.SqlPackage?label=)](https://www.nuget.org/packages/Tamp.SqlPackage) | `sqlpackage` (Microsoft.SqlPackage dotnet tool) — `.dacpac` Publish / Extract / Script for SQL Server + Azure SQL. Cross-platform. Connection strings + AAD access tokens tracked as `Secret`. | [`tamp-sqlpackage`](https://github.com/tamp-build/tamp-sqlpackage) |
| `Tamp.SqlCmd` | [![Tamp.SqlCmd on nuget.org](https://img.shields.io/nuget/v/Tamp.SqlCmd?label=)](https://www.nuget.org/packages/Tamp.SqlCmd) | Cross-platform `sqlcmd` (go-sqlcmd) — `RunScript` (one or more `.sql` files) and `RunInline` (`-Q "..."`). Three mutually-exclusive auth modes enforced (SQL / Windows integrated / Azure AD). TLS knobs, SqlCmd variables, exit-on-error default true. | [`tamp-sqlcmd`](https://github.com/tamp-build/tamp-sqlcmd) |
| `Tamp.MSBuildClassic` | [![Tamp.MSBuildClassic on nuget.org](https://img.shields.io/nuget/v/Tamp.MSBuildClassic?label=)](https://www.nuget.org/packages/Tamp.MSBuildClassic) | Windows `msbuild.exe` for .NET Framework / legacy MSBuild projects. Separate from `Tamp.DotNet` — different CLI semantics (`/p:Foo=Bar` vs `--property Foo=Bar`), Windows-only runtime. Verbs: Build, Restore, Clean. URL-encodes `;` and `,` in `/p:` values (per TAM-270). | [`tamp-msbuild-classic`](https://github.com/tamp-build/tamp-msbuild-classic) |
| `Tamp.MsDeploy` | [![Tamp.MsDeploy on nuget.org](https://img.shields.io/nuget/v/Tamp.MsDeploy?label=)](https://www.nuget.org/packages/Tamp.MsDeploy) | Windows `msdeploy.exe` (Web Deploy) — Sync + Dump verbs with typed `MsDeployProvider` records (`ContentPath`, `IisApp`, `Package`, `ArchiveDir`, `Custom`) and typed `MsDeploySkipRule`s. Payload sync only; site lifecycle is a separate future concern. | [`tamp-msdeploy`](https://github.com/tamp-build/tamp-msdeploy) |

## Supply-chain security

The Wave 1+2+3 security chain: SBOM + SAST + SCA + secrets producers, plus the typed contract packages and the one-import meta-package that wires them together.

> **Since 1.12.0** the wrapper packages below (`Tamp.CycloneDx.V6`, `Tamp.OpenGrep`, `Tamp.OsvScanner.V2`, `Tamp.Trivy`, `Tamp.DependencyTrack.V1`, `Tamp.DefectDojo.V2`) ship from their own `tamp-build/tamp-*` satellite repos on their own release cadence — they are no longer in the core monorepo, and their version line has diverged from `Tamp.Core`'s. Only the contract packages (`Tamp.Sarif`, `Tamp.Sbom`) and `Tamp.Security.Pipeline` still ship from the core repo.

### Contract packages (foundation)

| Package | Version | Role |
|---|---|---|
| `Tamp.Sarif` | [![Tamp.Sarif on nuget.org](https://img.shields.io/nuget/v/Tamp.Sarif?label=)](https://www.nuget.org/packages/Tamp.Sarif) | Typed SARIF 2.1.0 record + `SarifLog.LoadFromFile` / `SarifReader` / `SarifMerge.CombineDistinct` + `IFindingSource` interface. The canonical wire format every producer emits and every sink (`Tamp.DefectDojo.V2`, `tamp.findings`) consumes. |
| `Tamp.Sbom` | [![Tamp.Sbom on nuget.org](https://img.shields.io/nuget/v/Tamp.Sbom?label=)](https://www.nuget.org/packages/Tamp.Sbom) | Typed CycloneDX 1.6 / 1.7 record with first-class VEX support + `ISbomSource` / `ISbomSink` interfaces. |

### SBOM producers

| Package | Version | Wraps | Scope |
|---|---|---|---|
| `Tamp.CycloneDx.V6` | [![Tamp.CycloneDx.V6 on nuget.org](https://img.shields.io/nuget/v/Tamp.CycloneDx.V6?label=)](https://www.nuget.org/packages/Tamp.CycloneDx.V6) | `dotnet-CycloneDX 6.x` | .NET projects — narrow signal but exact for managed dependency graphs |
| `Tamp.Syft` | [![Tamp.Syft on nuget.org](https://img.shields.io/nuget/v/Tamp.Syft?label=)](https://www.nuget.org/packages/Tamp.Syft) | Anchore `syft 1.x` (`ScanDirectory` / `ScanImage` / `ScanArchive`) | Universal — 20+ ecosystems (npm / PyPI / Cargo / Go / Maven / NuGet / Gem / Composer / Pub / Conan / …) plus file-level cataloging. The right SBOM producer for non-.NET source trees and container images. |

### Vulnerability + risk scanners

| Package | Version | Wraps | Concern |
|---|---|---|---|
| [`Tamp.TruffleHog.V3`](Tamp-TruffleHog) | [![Tamp.TruffleHog.V3 on nuget.org](https://img.shields.io/nuget/v/Tamp.TruffleHog.V3?label=)](https://www.nuget.org/packages/Tamp.TruffleHog.V3) | TruffleHog 3 (git, github, filesystem, docker; PAT typed as Secret) | leaked secrets in source / git history |
| [`Tamp.CodeQL.V2`](Tamp-CodeQL) | [![Tamp.CodeQL.V2 on nuget.org](https://img.shields.io/nuget/v/Tamp.CodeQL.V2?label=)](https://www.nuget.org/packages/Tamp.CodeQL.V2) | CodeQL 2 (database, github upload-results, resolve, pack, query; PAT via stdin) | code-pattern vulns (SQLi, XSS, taint) |
| `Tamp.OpenGrep` | [![Tamp.OpenGrep on nuget.org](https://img.shields.io/nuget/v/Tamp.OpenGrep?label=)](https://www.nuget.org/packages/Tamp.OpenGrep) | OpenGrep 1.x — multi-vendor fork of Semgrep with stable licensing. SARIF default. | pattern-based SAST (multi-language) |
| `Tamp.OsvScanner.V2` | [![Tamp.OsvScanner.V2 on nuget.org](https://img.shields.io/nuget/v/Tamp.OsvScanner.V2?label=)](https://www.nuget.org/packages/Tamp.OsvScanner.V2) | Google `osv-scanner 2.x` — reads the CycloneDX BOM and queries OSV.dev | cross-ecosystem CVE matching (npm / PyPI / Cargo / Go / Maven / NuGet / Packagist / Pub) |
| `Tamp.Trivy` | [![Tamp.Trivy on nuget.org](https://img.shields.io/nuget/v/Tamp.Trivy?label=)](https://www.nuget.org/packages/Tamp.Trivy) | Aqua `trivy` — `ScanImage` / `ScanConfig` / `ScanFs` | container / IaC / filesystem misconfig + vulnerability + secret detection |
| `Tamp.Grype` | [![Tamp.Grype on nuget.org](https://img.shields.io/nuget/v/Tamp.Grype?label=)](https://www.nuget.org/packages/Tamp.Grype) | Anchore `grype` — reads Syft SBOMs. EPSS + KEV + CVSS composite 0-10 risk scoring. `--fail-on severity` for CI gating. | dep CVEs / vuln matching |
| `Tamp.SonarScanner.V10` | [![Tamp.SonarScanner.V10 on nuget.org](https://img.shields.io/nuget/v/Tamp.SonarScanner.V10?label=)](https://www.nuget.org/packages/Tamp.SonarScanner.V10) | SonarScanner for .NET 10 | code quality + coverage gating |
| `Tamp.SonarScannerCli.V6` | [![Tamp.SonarScannerCli.V6 on nuget.org](https://img.shields.io/nuget/v/Tamp.SonarScannerCli.V6?label=)](https://www.nuget.org/packages/Tamp.SonarScannerCli.V6) | The standalone SonarScanner CLI | code quality + coverage gating |
| `Tamp.Eslint.V9` (listed under JS/TS) | [![Tamp.Eslint.V9 on nuget.org](https://img.shields.io/nuget/v/Tamp.Eslint.V9?label=)](https://www.nuget.org/packages/Tamp.Eslint.V9) | ESLint v9 — SARIF emit via `@microsoft/eslint-formatter-sarif` | TS/JS style + best-practice |
| [`Tamp.McpScanner`](Tamp-McpScanner) | [![Tamp.McpScanner on nuget.org](https://img.shields.io/nuget/v/Tamp.McpScanner?label=)](https://www.nuget.org/packages/Tamp.McpScanner) | Cisco `mcp-scanner` — normalises its JSON to SARIF, carrying the scanned server's identity in `logicalLocations`. Stack-aware YARA packs. | prompt-injection / tool-poisoning in **MCP server** definitions |

### Runtime scanners (DAST)

Every scanner above reads an artefact at rest — source, a lockfile, an image, a repo's history. These two need a **running application with a URL**, so they cannot share a job with the build that produced the package; they run after a deploy. Both emit SARIF natively, with no converter step.

| Package | Version | Wraps | Concern |
|---|---|---|---|
| [`Tamp.Zap`](Tamp-Zap) | [![Tamp.Zap on nuget.org](https://img.shields.io/nuget/v/Tamp.Zap?label=)](https://www.nuget.org/packages/Tamp.Zap) | ZAP (Zed Attack Proxy) — Automation Framework (canonical) + the packaged `zap-baseline` / `zap-full-scan` / `zap-api-scan` scripts. Docker by default; `ZapAutomationPlan` generates plans for anonymous / session-auth / API / SPA auth surfaces. | full DAST against a deployed app, including authenticated routes |
| [`Tamp.Nuclei`](Tamp-Nuclei) | [![Tamp.Nuclei on nuget.org](https://img.shields.io/nuget/v/Tamp.Nuclei?label=)](https://www.nuget.org/packages/Tamp.Nuclei) | ProjectDiscovery `nuclei` — single static Go binary, MIT engine *and* template corpus. Plain, a known-issue prober; with `-dast`, an API fuzzer driven off an OpenAPI spec. | known CVEs / exposed panels / default creds, and (opt-in) active injection fuzzing |

Two cautions that belong in the catalog rather than only on the pages:

- **ZAP's packaged scripts cannot express an authentication context.** A single packaged scan sees only anonymous routes, which is how a team gets a green DAST scan that never got past the login page. Prefer `Zap.Automation`.
- **Nuclei's `-dast` mode writes.** Fuzzing templates create, modify and delete data through whatever endpoints answer. Disposable environments only. Nuclei also exits `0` on a completed scan whether or not it found anything, so a gate must read the SARIF rather than the exit code.

### Triage sinks + meta-package

| Package | Version | Role |
|---|---|---|
| `Tamp.DependencyTrack.V1` | [![Tamp.DependencyTrack.V1 on nuget.org](https://img.shields.io/nuget/v/Tamp.DependencyTrack.V1?label=)](https://www.nuget.org/packages/Tamp.DependencyTrack.V1) | REST client for OWASP Dependency-Track v4.x — upload CycloneDX BOM, poll async analysis to completion (uses `Tamp.Polling.Until`), export FPF findings for downstream passthrough to DefectDojo. |
| `Tamp.DefectDojo.V2` | [![Tamp.DefectDojo.V2 on nuget.org](https://img.shields.io/nuget/v/Tamp.DefectDojo.V2?label=)](https://www.nuget.org/packages/Tamp.DefectDojo.V2) | REST client for DefectDojo v2 — import/reimport SARIF or FPF. First-push idempotency via `product_name + auto_create_context`. |
| `Tamp.Security.Pipeline` | [![Tamp.Security.Pipeline on nuget.org](https://img.shields.io/nuget/v/Tamp.Security.Pipeline?label=)](https://www.nuget.org/packages/Tamp.Security.Pipeline) | One-import meta-package. Abstract `SecurityPipelineBuild : TampBuild` — adopters inherit, override `SecurityProductName` + `SecuritySolutionPath`, and get the full Sbom / SecurityScan* / SecurityPush / Security target chain for free. Wave 3. |

Roslyn analyzer SARIF (`SonarAnalyzer.CSharp` + `Roslynator.Analyzers` + `Microsoft.CodeAnalysis.NetAnalyzers`) is activated via `/p:IncludeSecurityAnalyzers=true` and captured per-(project, TFM) via MSBuild's `/p:ErrorLog`. No separate satellite. See [security-chain.md](https://github.com/tamp-build/tamp/blob/main/docs/security-chain.md) in the main repo for the assembled-chain narrative.

## Accessibility

| Package | Version | Wraps | Reference |
|---|---|---|---|
| `Tamp.AxeCore` | [![Tamp.AxeCore on nuget.org](https://img.shields.io/nuget/v/Tamp.AxeCore?label=)](https://www.nuget.org/packages/Tamp.AxeCore) | `@axe-core/cli` for the scan + `axe-sarif-converter` for SARIF emission. Web accessibility findings land in the same SARIF pipeline as every other scanner, so they flow into DefectDojo / `tamp-findings` alongside SAST and SCA. | [`tamp-axe-core`](https://github.com/tamp-build/tamp-axe-core) |

## Notifications

| Package | Version | Wraps | Reference |
|---|---|---|---|
| `Tamp.Telegram` | [![Tamp.Telegram on nuget.org](https://img.shields.io/nuget/v/Tamp.Telegram?label=)](https://www.nuget.org/packages/Tamp.Telegram) | `IBuildReporter` implementation that posts build-outcome messages to a Telegram channel via the Bot API. `FromEnvironment()` factory reads `TELEGRAM_BOT_TOKEN` / `TELEGRAM_CHAT_ID` / `TELEGRAM_BUILD_LABEL` and returns null when missing (graceful skip). | [`tamp-telegram`](https://github.com/tamp-build/tamp-telegram) |

`Tamp.Slack` (TAM-228) and `Tamp.Discord` (TAM-229) under the `Tamp.Notify` epic (TAM-227) are planned siblings; not yet shipped.

## Source control / VCS

| Package | Version | Wraps | Reference |
|---|---|---|---|
| `Tamp.GitHubCli.V2` | [![Tamp.GitHubCli.V2 on nuget.org](https://img.shields.io/nuget/v/Tamp.GitHubCli.V2?label=)](https://www.nuget.org/packages/Tamp.GitHubCli.V2) | `gh` CLI (release, pr, issue, api, repo, auth) | [`tamp-gh`](https://github.com/tamp-build/tamp-gh) |
| `Tamp.GitHubAttest` | [![Tamp.GitHubAttest on nuget.org](https://img.shields.io/nuget/v/Tamp.GitHubAttest?label=)](https://www.nuget.org/packages/Tamp.GitHubAttest) | `gh attestation` subcommand — verify / sign / list GitHub Artifact Attestations (Sigstore-backed SLSA provenance for GitHub Actions builds). | [`tamp-gh-attest`](https://github.com/tamp-build/tamp-gh-attest) |

## Telemetry / observability backend

| Package | Version | Wraps | Reference |
|---|---|---|---|
| `Tamp.Telemetry` | [![Tamp.Telemetry on nuget.org](https://img.shields.io/nuget/v/Tamp.Telemetry?label=)](https://www.nuget.org/packages/Tamp.Telemetry) | OpenTelemetry **emit-side** bridge — wraps opentelemetry-dotnet SDK setup as a one-call adopter surface, so a build exports the ADR-0018 contract over OTLP without hand-wiring the SDK. | [`tamp-telemetry`](https://github.com/tamp-build/tamp-telemetry) |
| `Tamp.Ingest.V1` | [![Tamp.Ingest.V1 on nuget.org](https://img.shields.io/nuget/v/Tamp.Ingest.V1?label=)](https://www.nuget.org/packages/Tamp.Ingest.V1) | Typed C# client + DTOs for the **`tamp-ingest-v1`** egress contract — sbom / findings / coverage / test-results / scan-runs / sbom-vulnerabilities. Implement against this if you're building your own sink. | [`tamp-ingest-v1`](https://github.com/tamp-build/tamp-ingest-v1) |
| `Tamp.Observer.Connector.AspNetCore` | [![Tamp.Observer.Connector.AspNetCore on nuget.org](https://img.shields.io/nuget/v/Tamp.Observer.Connector.AspNetCore?label=&include_prereleases)](https://www.nuget.org/packages/Tamp.Observer.Connector.AspNetCore) | **tamp-observer** connector for ASP.NET Core (prerelease): thin OpenTelemetry wiring that exports traces, metrics and logs over OTLP to a tamp-observer collector and stamps the `tamp.project.key` ingestion identity on the resource. | [`tamp-observer`](https://github.com/tamp-build/tamp-observer) |
| `Tamp.Observer.Connector.Blazor` | [![Tamp.Observer.Connector.Blazor on nuget.org](https://img.shields.io/nuget/v/Tamp.Observer.Connector.Blazor?label=&include_prereleases)](https://www.nuget.org/packages/Tamp.Observer.Connector.Blazor) | **tamp-observer** connector for Blazor, Interactive Server and WebAssembly (prerelease): session replay with rrweb, browser and WebAssembly error capture, and session-id correlation linking server errors to the exact replay. | [`tamp-observer`](https://github.com/tamp-build/tamp-observer) |
| `tamp-findings` *(self-host server, not a NuGet package)* | — | Security / quality dashboard with federal-readiness evidence. Ingests SARIF, CycloneDX SBOMs, coverage, test results, and SLSA / in-toto / DSSE provenance; scores each build against a risk policy; produces CISA SSDF attestations, VEX, POA&M, KEV exposure tracking, VDP metadata. Built on `Tamp.Security.Pipeline`, dogfooded on itself. | [`tamp-findings`](https://github.com/tamp-build/tamp-findings) |

## ADR conformance (agentic)

Model-backed review of a repo against its own ADRs, emitting the `conformance.evaluated` evidence of
[ADR 0023](https://github.com/tamp-build/tamp/blob/main/docs/adr/0023-attestation-evidence-contract.md)
— a four-valued verdict with a structured reason, provenance, and optional control mapping. The model
is **BYOK**: pick the adapter for the key you already have; none of them ship a key. Each defaults to its provider's public endpoint (Anthropic, OpenAI, the region's Bedrock runtime) and takes `ModelConfig.Endpoint` to point elsewhere. Full reference: [Tamp.Conformance](Tamp-Conformance).

| Package | Version | Role |
|---|---|---|
| [`Tamp.Conformance`](Tamp-Conformance) | [![Tamp.Conformance on nuget.org](https://img.shields.io/nuget/v/Tamp.Conformance?label=)](https://www.nuget.org/packages/Tamp.Conformance) | The capability itself plus the provider-agnostic abstraction. Findings route to `tamp-findings`. |
| `Tamp.Conformance.Anthropic` | [![Tamp.Conformance.Anthropic on nuget.org](https://img.shields.io/nuget/v/Tamp.Conformance.Anthropic?label=)](https://www.nuget.org/packages/Tamp.Conformance.Anthropic) | Anthropic API adapter |
| `Tamp.Conformance.Bedrock` | [![Tamp.Conformance.Bedrock on nuget.org](https://img.shields.io/nuget/v/Tamp.Conformance.Bedrock?label=)](https://www.nuget.org/packages/Tamp.Conformance.Bedrock) | Amazon Bedrock adapter |
| `Tamp.Conformance.OpenAiCompatible` | [![Tamp.Conformance.OpenAiCompatible on nuget.org](https://img.shields.io/nuget/v/Tamp.Conformance.OpenAiCompatible?label=)](https://www.nuget.org/packages/Tamp.Conformance.OpenAiCompatible) | Any `/chat/completions` endpoint — OpenAI, Azure OpenAI, Poolside, self-hosted vLLM / Ollama |
| `Tamp.Conformance.Quality` | [![Tamp.Conformance.Quality on nuget.org](https://img.shields.io/nuget/v/Tamp.Conformance.Quality?label=)](https://www.nuget.org/packages/Tamp.Conformance.Quality) | Quality + SAST evidence capability — multi-source normalisation, dedup, route-by-type, and analysis-coverage completeness. Model-free, and references neither `Tamp.Conformance` nor `Tamp.Core`. |

Source: [`tamp-conformance`](https://github.com/tamp-build/tamp-conformance).

## Foundation libraries

| Package | Version | Role |
|---|---|---|
| `Tamp.Http` | [![Tamp.Http on nuget.org](https://img.shields.io/nuget/v/Tamp.Http?label=)](https://www.nuget.org/packages/Tamp.Http) | Foundation `TampApiClient` base class for HTTP-API satellite wrappers — `Secret`-redacted auth, JSON serialization, error mapping. Plus `HttpProbe.WaitForHealthy` for post-deploy smoke. Shared substrate beneath `Tamp.Kudu` / `Tamp.AdoRest.V7` / `Tamp.MicrosoftStoreCli` / `Tamp.PostgresFlex` / `Tamp.YouTrack` / `Tamp.DependencyTrack.V1` / `Tamp.DefectDojo.V2`. |
| `Tamp.Templates.AspNet` | [![Tamp.Templates.AspNet on nuget.org](https://img.shields.io/nuget/v/Tamp.Templates.AspNet?label=)](https://www.nuget.org/packages/Tamp.Templates.AspNet) | NuGet-distributed scaffold template resolved by `tamp init` when you name it and the package is restorable. Preview. |

## Editor integration

| Tool | What it is | Install |
|---|---|---|
| [Tamp for VS Code](https://github.com/tamp-build/tamp-vscode) | VS Code extension: activity-bar targets tree (live from `dotnet tamp --list --format=json`), Run / Dry Run / View Plan via right-click or CodeLens above each `Target Foo => _ => _.…` declaration, plan-preview webview, hover docs, run history per workspace. Requires `dotnet-tamp` global tool 1.9.0+. | `.vsix` sideload from [GitHub Releases](https://github.com/tamp-build/tamp-vscode/releases) — `code --install-extension tamp-vscode.vsix`. Not on the VS Code Marketplace yet (deferred). |

A JetBrains Fleet sibling (`tamp-fleet`) is planned for v2 — see roadmap in the main README.

NuGet listing: <https://www.nuget.org/profiles/tamp> · the **`Tamp.*`** prefix is reserved to the project so every package on the listing carries the verified-publisher checkmark.

## Common stacks (worked examples)

Several common adopter scenarios pair specific satellites together. Pick the family that matches your project shape:

- **Polyglot Microsoft Store desktop app** (Rust + Node + .NET → MSIX → Store): `Tamp.Cargo` → `Tamp.Tauri.V2` → `Tamp.Msix` → `Tamp.MicrosoftStoreCli`, optionally + `Tamp.Sccache` for the Rust compile cache.
- **Azure-deployed .NET service**: `Tamp.NetCli.V10` (build) + `Tamp.EFCore.V10` (migrations) + `Tamp.AzureCli.V2` (auth) + `Tamp.Kudu` (Kudu deploy) + `Tamp.AzureAppService` (slot swap).
- **Helm-deployed cluster app**: `Tamp.Docker.V27` (image) + `Tamp.Helm.V3` (chart) + `Tamp.GitHubCli.V2` (release).
- **Compliance-aware ship**: any stack + `Tamp.Security.Pipeline` (one inheritance pulls in the full chain), with `Tamp.DependencyTrack.V1` + `Tamp.DefectDojo.V2` for triage sinks.
- **Hybrid / modernized .NET on-prem deploy**: `Tamp.MSBuildClassic` (legacy `.sln`) + `Tamp.SqlPackage` (`.dacpac` publish) + `Tamp.SqlCmd` (post-deploy seed scripts) + `Tamp.MsDeploy` (IIS payload sync).
- **Integration tests with sidecars**: `Tamp.AdjacentContainer.Provisioning` (CI-side generator) + `Tamp.Docker.V27.Docker.Compose` (lifecycle) + `Tamp.AdjacentContainer` (fixture-side) + `Tamp.EFCore.V10` (migrations against the sidecar).

## How satellites depend on `Tamp.Core`

Every satellite declares a `Tamp.Core` dependency in its `.nuspec` (driven by `Directory.Packages.props`). The dependency is **a minimum, not a pin** — NuGet's `PackageReference` semantics interpret `Version="1.11.1"` as `>= 1.11.1`, not `== 1.11.1`.

```xml
<!-- Inside a satellite's Directory.Packages.props: -->
<PackageVersion Include="Tamp.Core" Version="1.11.1" />
```

When an adopter has Tamp.Core **1.11.5** and pulls in a satellite that declared **1.11.1**, NuGet resolves 1.11.5 — the satellite gets the newer Core transparently. **No satellite re-publish is needed when Tamp.Core ships a minor or patch.**

### When does a satellite *actually* need to bump its `Tamp.Core` minimum?

| Scenario | Bump? |
|---|---|
| Tamp.Core ships a patch (1.11.1 → 1.11.2) | **No.** Existing `>= 1.11.1` dep is satisfied. |
| Tamp.Core ships a minor (1.11.x → 1.12.0) | **No.** Same reason. |
| Satellite wants to *use* new Core API (a new method, new analyzer) | **Yes.** Bump min to the version that introduced it. |
| Satellite gets tripped by a new analyzer rule | **Yes**, after fixing the violation. |
| Tamp.Core ships a major (1.x → 2.x) | **Yes** — breaking by SemVer. Sweep is expected. |

### Why this matters — and what changed in 1.6.0

Pre-1.6.0, a class of forced satellite-sweep DID exist: any satellite needing `Secret.Reveal()` had to be added to `Tamp.Core/AssemblyInfo.cs`'s `[InternalsVisibleTo]` list, which forced a Tamp.Core minor bump *and* a satellite-side min-version bump. Across an onboarding wave that was a per-satellite sweep just to ship credential handling.

Tamp.Core **1.6.0** retired this via the [TAMP004 analyzer](Tamp-Analyzers#tamp004). `Secret.Reveal()` is now public, gated by the analyzer instead of by IVT. Net-new satellites no longer require *any* Tamp.Core change to handle secrets — they just call `Reveal()` from inside their `*Settings` classes (the TAMP004-approved context). Satellite-sweep-per-Core-bump is the failure mode we eliminated.

### NuGet range syntax (for reference)

If you want tighter intent than the default min-version semantics, NuGet supports the full SemVer range syntax:

| Syntax | Means | npm equivalent |
|---|---|---|
| `Version="1.11.1"` | `>= 1.11.1` (NuGet default) | `^1.11.1` (close enough) |
| `Version="[1.11.1]"` | exactly `1.11.1` | `1.11.1` |
| `Version="[1.11.1,2.0.0)"` | any 1.x `>= 1.11.1` | `^1.11.1` precisely |
| `Version="1.11.*"` | floating — picks highest 1.11.x at restore | `~1.11.0` |
| `Version="1.*"` | floating — picks highest 1.x at restore | `^1.0.0` |

Tamp's first-party satellites stay on the bare `1.11.1` form. It's already min-version semantics, and tighter pinning is an adopter choice (build script reproducibility) rather than something the satellite should impose.

## Naming convention

```
Tamp.{ToolFamily}{.V{Major}}?
```

The `.V{Major}` suffix is present **only when** the wrapped tool's CLI surface breaks across majors. Recorded in [ADR 0002 — Package naming convention](https://github.com/tamp-build/tamp/blob/main/docs/adr/0002-package-naming-convention.md).

| Pattern | Example | Why |
|---|---|---|
| Pinned | `Tamp.NetCli.V10` | `dotnet` CLI breaks across majors; consumers on .NET 10 stay on V10 indefinitely |
| Pinned | `Tamp.Docker.V27` | Docker majors break wrapper code |
| Pinned | `Tamp.Yarn.V4` | Berry 4 broke from classic Yarn; future Berry 5 would be a sibling package |
| Pinned | `Tamp.Vite.V5` | Vite 6 reworked the build pipeline → new major → sibling package |
| Pinned | `Tamp.Eslint.V9` | ESLint v9 dropped legacy `.eslintrc` config in favor of flat config — breaking enough for a major-pinned wrapper |
| Unpinned | `Tamp.OpenGrep` | Single-major-line so far; will pin when a breaking V2 ships |
| Unpinned | `Tamp.MSBuildClassic` | Classic msbuild.exe is stable across .NET Framework versions |

Decision rule: **does the new tool major break wrapper code?** If yes → new package. If no → keep the existing package and branch on the tool's reported version inside the wrapper.

### 1.11.1 naming reconcile

At Tamp.Core 1.11.1 (2026-05-17), two security-chain wrappers had their version pins reconciled:

- `Tamp.OpenGrep.V1` → `Tamp.OpenGrep` (dropped the `.V1` since OpenGrep was forked at 1.x and the project committed to surface stability — no prior 0.x to break compat with)
- `Tamp.Syft.V1` → `Tamp.Syft` (same rationale; syft 1.x has held its CLI surface stable across minors)

| Package | Version | Replaced by |
|---|---|---|
| `Tamp.OpenGrep.V1` | [![Tamp.OpenGrep.V1 on nuget.org](https://img.shields.io/nuget/v/Tamp.OpenGrep.V1?label=)](https://www.nuget.org/packages/Tamp.OpenGrep.V1) | `Tamp.OpenGrep` |
| `Tamp.Syft.V1` | [![Tamp.Syft.V1 on nuget.org](https://img.shields.io/nuget/v/Tamp.Syft.V1?label=)](https://www.nuget.org/packages/Tamp.Syft.V1) | `Tamp.Syft` |

The old `.V1`-suffixed packages remain on nuget.org at 1.11.0 but are superseded by the unsuffixed names at 1.11.1+. Adopters should migrate the package reference (same namespace and API) the next time they touch their `Directory.Packages.props`.

## Module shape (what you'll see in every wrapper)

```csharp
using Tamp.NetCli.V10;       // namespace = package name

// Single static class per module, named after the tool.
DotNet.Build(...)
DotNet.Pack(...)
Docker.Login(...)
Docker.Push(...)
```

Each verb takes an `Action<TSettings>` configurer **or** an already-populated settings instance, and returns a `CommandPlan` (1.2.0+ — object-init overloads fanned out across every first-party wrapper):

```csharp
// fluent — chains read top-to-bottom
var plan = DotNet.Build(s => s
    .SetConfiguration(Configuration.Release)
    .SetNoRestore(true)
    .SetVerbosity(DotNetVerbosity.Minimal));

// object-init — flatter, integrates with target-typed new()
var plan = DotNet.Build(new()
{
    Configuration = Configuration.Release,
    NoRestore = true,
    Verbosity = DotNetVerbosity.Minimal,
});

// either way:
// plan.Executable == "dotnet"
// plan.Arguments  == ["build", "--configuration", "Release", "--no-restore", "--verbosity", "minimal"]
```

Both styles produce byte-identical `CommandPlan`s. Settings classes are mutable while the configurer runs, then frozen into the returned `CommandPlan`. The runner takes care of dispatch.

### When a wrapper takes a `Secret`

Wrappers handling sensitive values (passwords, tokens) accept the typed `Secret` parameter and emit the secret via stdin where the wrapped tool supports it:

```csharp
Docker.Login(s => s
    .SetServer("registry.example.com")
    .SetUsername("ci")
    .SetPassword(RegistryPassword));   // Secret type, not string
// produces:
//   docker login --username ci --password-stdin registry.example.com
//   stdin: <password value>
//
// the password value is never on the command line, never in the
// process table, and is automatically registered with the executor's
// redaction table.
```

## Building your own module

A first-party-shaped module is roughly:

1. New csproj `Tamp.<Family>{.V<N>}` referencing `Tamp.Core`.
2. Per-verb settings record (mutable, fluent setters).
3. Common base if the tool has shared knobs (verbosity, working directory).
4. Static class with one method per verb, returning `CommandPlan`.
5. Tests: argument shape, edge cases, secret handling.

`Tamp.Docker.V27` is the worked example for a from-scratch module; `Tamp.NetCli.V10` is the worked example with a shared base across multiple verbs. The most recent satellites (`tamp-eslint`, `tamp-sqlpackage`, `tamp-sqlcmd`, `tamp-msdeploy`) are good cribsheets for the current envelope (slnx + Directory.Build.props version pinning + dogfood Release workflow).

Schema-driven codegen for wrappers is on the roadmap (deferred ADR 0013) and will eliminate hand-authoring most of this; for now it's small enough to write by hand.

## Where next

- [Tamp.NetCli](Tamp-NetCli) — full reference for the .NET SDK wrapper
- [Tamp.Docker](Tamp-Docker) — full reference for the Docker wrapper
- [Build Script Authoring](Build-Script-Authoring) — how to consume modules from a build script
- [Tamp Analyzers](Tamp-Analyzers) — the compile-time analyzer family (TAMP001–TAMP006)
