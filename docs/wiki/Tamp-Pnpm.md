# Tamp.Pnpm.V12

Wrapper for the **pnpm 12** package manager, written for build machines: typed `install`, `add`, `remove`, `run`, `exec`, `dlx`, `fetch`, `audit`, `store path` / `store prune`, `pack`, `publish`, `deploy` and an idempotent version stamp. Verified against pnpm 12.16.1. The `.V12` pin marks the major boundary: a pnpm 13 wrapper would be a new package, so a build pinned to 12 keeps working. Current release 0.3.0 multi-targets `net10.0;net11.0` (0.2.0 and earlier targeted net8/net9/net10).

```csharp
using Tamp.Pnpm.V12;
```

Full reference lives in the satellite repo: <https://github.com/tamp-build/tamp-pnpm>.

## Verbs

```csharp
Pnpm.Install(tool, s => …)        // pnpm install --frozen-lockfile | --no-frozen-lockfile (always explicit)
Pnpm.Add(tool, s => …)            // pnpm add <package…>
Pnpm.Remove(tool, s => …)         // pnpm remove <package…>
Pnpm.Run(tool, s => …)            // pnpm run [pnpm flags] <script> [script args, no "--"]
Pnpm.Exec(tool, s => …)           // pnpm exec <command> [args…]
Pnpm.Dlx(tool, s => …)            // pnpm dlx <name@x.y.z> — exact versions only
Pnpm.Fetch(tool, s => …)          // pnpm fetch — fill the store from the lockfile alone
Pnpm.Audit(tool, s => …)          // pnpm audit (never --fix)
Pnpm.StorePath(tool, s => …)      // pnpm store path
Pnpm.StorePrune(tool, s => …)     // pnpm store prune
Pnpm.Pack(tool, s => …)           // pnpm pack
Pnpm.Publish(tool, s => …)        // pnpm publish --no-git-checks (OTP typed as Secret, sent via env)
Pnpm.Deploy(tool, s => …)         // pnpm deploy --frozen-lockfile | --no-frozen-lockfile <dir>
Pnpm.SetVersion(tool, "1.4.2")    // pnpm version 1.4.2 --no-git-tag-version --allow-same-version --no-git-checks
Pnpm.Raw(tool, "why", "left-pad") // escape hatch, unvalidated
```

`Install`, `Fetch`, `Audit`, `StorePath`, `StorePrune`, `Pack` and `Publish` take an optional configure lambda; `Add`, `Remove`, `Run`, `Exec`, `Dlx` and `Deploy` require one (a package, script, command or directory is mandatory). `SetVersion` also has a configure-lambda form for the working directory and registry.

Common knobs (every verb) live on `PnpmSettingsBase`: `SetWorkingDirectory`, `SetEnvironmentVariable`, `SetRegistry`, `SetAuthToken` (a `Secret`), `SetAuthTokenRegistry`, `SetAllowInsecureAuth`, `SetStoreDir` (`--store-dir`), `SetReporter` (`default`, `append-only`, `ndjson` or `silent`; anything else throws), `SetUseCorepack`, `SetAllowIgnoredPnpmField` and `AddExtraArgument` (flags the wrapper doesn't model, placed before the positional arguments).

Workspace selection lives on `PnpmWorkspaceSettingsBase`, used by `Install`, `Add`, `Remove`, `Run`, `Exec`, `Publish` and `Deploy`: `AddFilter` (repeatable `--filter`), `SetRecursive`, `SetWorkspaceRoot`, `SetFailIfNoMatch`.

`PnpmAuditReport.Parse(json)` reads `pnpm audit --json` output: `Vulnerabilities` (counts by severity), `AdvisoryCount`, `Total`, and `AtOrAbove("high")`. It reads only `metadata.vulnerabilities` and the `advisories` count, and throws `FormatException` on anything that isn't an audit report.

## Tool resolution

```csharp
[FromPath("pnpm")] readonly Tool PnpmTool = null!;
```

On Windows `[FromPath]` probes `.cmd`, `.exe`, `.bat`, `.ps1` and the bare name, in that order, so it finds the `pnpm.cmd` shim.

To run pnpm through Corepack (the version then comes from the `packageManager` field of `package.json`), either run `corepack enable` on the machine so `[FromPath("pnpm")]` finds the shim, or resolve `corepack` itself and set `SetUseCorepack()`: the wrapper prepends `pnpm` to the arguments, giving `corepack pnpm install --frozen-lockfile`.

## CI behaviour to know about

**Frozen lockfile is always explicit.** pnpm 12 turns `--frozen-lockfile` on by itself when `CI` is set and a lockfile exists, so the same build behaves differently on a laptop and a runner. `Install` and `Deploy` always emit exactly one of `--frozen-lockfile` / `--no-frozen-lockfile`; frozen is the default. `SetNoFrozenLockfile()` (or `SetFrozenLockfile(false)`) opts out. `SetLockfileOnly()` defaults to not frozen and throws if combined with an explicit `SetFrozenLockfile(true)`. The wrapper never sets or clears `CI`.

**`--filter` matching nothing fails.** pnpm 12 exits 0 when a filter matches no project, so a renamed package silently skips a step. Whenever a filter is set the wrapper adds `--fail-if-no-match`; `SetFailIfNoMatch(false)` turns that off. A blank filter throws.

**Script arguments go after the script name, with no `--`.** pnpm 12 forwards everything after the script name verbatim, including a literal `--`. `Run` therefore emits pnpm's own flags (`--filter`, `--recursive`, `--parallel`, `--workspace-concurrency`, `--stream`, `--if-present`) before the script name and `AddScriptArg` values after it. A `--filter` passed as a script argument reaches the script, not pnpm.

**Registry and credentials travel through the environment, never argv.** pnpm 12 reads `PNPM_CONFIG_*` variables and ignores most `npm_config_*` ones (the opposite of pnpm 10).

- Every plan, `Raw` included, sets `PNPM_CONFIG_REGISTRY` to `Registry`, or to an empty string when none is given (pnpm treats empty as unset, so `.npmrc` decides). An inherited value can't redirect the build, and this wins over `SetEnvironmentVariable`.
- `SetAuthToken` puts the token in `PNPM_CONFIG_//<host>/<path>/:_authToken`, keyed from `AuthTokenRegistry`, else `Registry`, else `https://registry.npmjs.org/`, and registers it for redaction. A token for a plain-`http` registry on a non-loopback host is refused unless `SetAllowInsecureAuth()`.
- `Publish` sends `SetOtp` as `PNPM_CONFIG_OTP` (redacted), never `--otp`. Without an OTP it sets the variable to empty so an inherited one isn't sent.
- Registry URLs must be absolute `http`/`https` URLs, or the plan throws.

**Settings stranded in the `package.json` `pnpm` field are refused.** pnpm 11 and 12 no longer read that field: they warn once and exit 0, so the install runs without those settings. The SharePoint Framework generator (1.24.x) writes its security overrides there. Before planning `Install`, `Add`, `Remove`, `Deploy` or `Fetch`, the wrapper finds the workspace root (nearest directory with `pnpm-workspace.yaml`, else with `package.json`) and throws `InvalidOperationException` when the `pnpm` field holds settings `pnpm-workspace.yaml` lacks:

- each `overrides` entry must appear in `pnpm-workspace.yaml` `overrides` with the same value;
- `onlyBuiltDependencies`, `onlyBuiltDependenciesFile`, `neverBuiltDependencies` and `ignoredBuiltDependencies` require `allowBuilds` (pnpm 11 replaced them);
- any other key needs a key of the same name.

The error lists each problem and prints the `overrides` block to add. `SetAllowIgnoredPnpmField()` skips the check. An unreadable `package.json` or `pnpm-workspace.yaml` is left for pnpm to report.

**`dlx` refuses floating versions.** The package must be `name@x.y.z` or `@scope/name@x.y.z` (pre-release and build suffixes allowed). A bare name, `@latest`, a range or a non-registry spec throws unless `SetAllowUnpinned()`. `PnpmDlxSettings.IsPinned(spec)` is the public check.

**`SetVersion` is idempotent.** Plain `pnpm version` exits 1 when the package is already at the target and fails in a dirty git tree, so all three of `--no-git-tag-version --allow-same-version --no-git-checks` are always emitted. Only an exact semver is accepted; bump keywords such as `patch` throw.

**`Publish`** defaults `--no-git-checks` on (CI checks out a detached HEAD; `SetNoGitChecks(false)` turns it off) and stamps the plan `CapabilityTier.SideEffectful` unless `SetDryRun()`.

**Validation is eager.** Mutually exclusive flags (`--prod` with `--dev`, `--offline` with `--prefer-offline`, `SaveDev` with `SaveOptional`, `PackDestination` with `Out`), a missing script, command, package or deploy directory, a bad `--audit-level` (`info`, `low`, `moderate`, `high`, `critical`) or `--access` (`public`, `restricted`), and `WorkspaceConcurrency` below 1 all throw `InvalidOperationException` when the plan is built.

**Not exercised live upstream:** `deploy` (flags from `pnpm help deploy` only; pnpm 10+ also needs `inject-workspace-packages` or `SetLegacy()` in a workspace), a real `publish`, and `add` / `remove` / `dlx`. Environment-variable names containing `/` and `:` were run on Linux locally; Windows and macOS rely on CI.

## Quick example — frozen install, filtered test, publish

```csharp
[FromPath("pnpm")] readonly Tool PnpmTool = null!;

[Secret("Registry token", EnvironmentVariable = "FEED_TOKEN")]
readonly Secret? FeedToken = null;

[Secret("npm publish OTP", EnvironmentVariable = "NPM_OTP")]
readonly Secret? NpmOtp = null;

const string Registry = "https://pkgs.contoso.test/npm/";

Target Install => _ => _.Executes(() =>
    Pnpm.Install(PnpmTool, s => s
        .SetRegistry(Registry)
        .SetAuthToken(FeedToken)          // PNPM_CONFIG_//pkgs.contoso.test/npm/:_authToken, redacted
        .SetIgnoreScripts()
        .SetPreferOffline()               // --frozen-lockfile is emitted by default
        .SetWorkingDirectory(RootDirectory / "frontend")));

Target Test => _ => _
    .DependsOn(nameof(Install))
    .Executes(() =>
        Pnpm.Run(PnpmTool, s => s
            .AddFilter("@contoso/web...")  // --fail-if-no-match is added automatically
            .SetScript("test")
            .AddScriptArg("--ci")          // reaches the script, no "--" separator
            .SetWorkingDirectory(RootDirectory / "frontend")));

Target Publish => _ => _
    .DependsOn(nameof(Test))
    .Executes(() =>
        Pnpm.Publish(PnpmTool, s => s
            .SetRegistry(Registry)
            .SetAuthToken(FeedToken)
            .SetAccess("public")
            .SetOtp(NpmOtp)                // PNPM_CONFIG_OTP, never --otp
            .SetWorkingDirectory(RootDirectory / "frontend" / "packages" / "sdk")));
```

For a Docker layer or offline CI, `Pnpm.Fetch` fills the store from the lockfile alone, then `Pnpm.Install(PnpmTool, s => s.SetOffline())` links it.

## See also

- [Module Catalog](Module-Catalog)
- [Tamp.Yarn](Tamp-Yarn): the Yarn Berry 4 wrapper
- [Tamp.Turbo](Tamp-Turbo): Turborepo 2, the monorepo task runner
- [Parameter & Secret Injection](Parameter-And-Secret-Injection)
- Satellite repo: <https://github.com/tamp-build/tamp-pnpm>

## Settings authoring style

The example(s) above use the fluent `Set*`-chain shape. Every wrapper verb on this page also accepts a `new XxxSettings { ... }` object-init form. Both produce identical `CommandPlan`s; the fluent shape stays canonical in docs and the `tamp init` template. See [Build Script Authoring → Two authoring styles](Build-Script-Authoring#two-authoring-styles-for-wrapper-calls-120) for the side-by-side comparison.

The one exception is `Pnpm.Raw`, which takes only `params string[]`.
