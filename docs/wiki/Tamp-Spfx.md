# Tamp.Spfx

Build support for **SharePoint Framework 1.22+**, the Heft toolchain. It provides typed build / test / package verbs over [Tamp.Heft.V1](Tamp-Heft), a model of the project's configuration, solution version stamping that doesn't reformat the file, a managed dev server that builds SharePoint debug-page URLs, and a **`.sppkg` inspector with a deploy policy gate** that writes JSON evidence and SARIF. The package has no `.V<N>` suffix. It was verified against SPFx 1.24.0 (`@microsoft/spfx-web-build-rig` 1.24.0, Heft 1.3.2).

```csharp
using Tamp.Spfx;
using Tamp.Heft.V1;   // the fluent setters for the Spfx verbs (SetWorkingDirectory, SetClean, …) live here
```

Full reference: <https://github.com/tamp-build/tamp-spfx>.

## Which SPFx package?

- **Tamp.Spfx** (this page) is the one to pick for building, testing, packaging and gating an SPFx 1.22+ solution.
- **[Tamp.Heft.V1](Tamp-Heft)** is the layer underneath. The `Spfx` verbs take its settings types, so every Heft setter (Jest flags, `SetNodeOptions`, …) works here too. Use it directly for Heft projects that aren't SPFx.
- **[Tamp.SpfxCli](Tamp-SpfxCli)** scaffolds new solutions with `spfx create`. The `@microsoft/spfx-cli` scaffolder is deliberately not wrapped here.

## Verbs

```csharp
Spfx.Build(s => …)                // heft build --production
Spfx.Test(s => …)                 // heft test --production (JUnit + Cobertura under jest-output/)
Spfx.PackageSolution(s => …)      // heft package-solution --production -> the .sppkg
Spfx.Clean(s => …)                // heft clean
Spfx.TrustDevCertificate(s => …)  // heft trust-dev-cert (interactive; once per machine)
Spfx.StartDevServerAsync(s => …)  // managed heft start -> SpfxDevServer, with DebugUrl(...)
```

Alongside the verbs:

```csharp
SpfxProject.Load(dir)                                 // read package.json + config/*.json; runs nothing
SpfxSolutionVersion.FromSemVer("1.4.2-rc.1", 512)     // -> 1.4.2.512
PackageSolutionEditor.SetVersion(project, version)    // stamp only the version literals
SppkgInspector.Inspect(sppkgPath)                     // read the package; nothing is extracted
new SppkgPolicy { … }.Evaluate(inspection, previous)  // the deploy gate -> SppkgPolicyResult
SppkgSarif.WriteSarif(result, path)                   // SARIF 2.1.0 with logical locations
SpfxDebugUrl.Build(SpfxServeConfig.Load(dir), …)      // a debug-page URL without a running server
SpfxNodeSupport.Bundled.Check(project, nodeVersion)   // is this Node major supported for this SPFx?
```

And a base class, `SpfxPipelineBuild`, that carries the whole graph (see [below](#one-import-pipeline-spfxpipelinebuild)).

`Build`, `Test`, `Clean` and `TrustDevCertificate` take Tamp.Heft.V1's settings types (`HeftBuildSettings`, `HeftTestSettings`, `HeftCleanSettings`, `HeftActionSettings`). `StartDevServerAsync` takes `HeftDevServerSettings`. `PackageSolution` takes `SpfxPackageSolutionSettings`, which adds `SetPrettyPrintXml` (`--pretty-print-xml`) and `SetNoSppkg` (emits Heft's own spelling, `--no-spppkg`). Every verb takes a configure lambda; there are no settings-object overloads.

## Behaviour to know about

**`--production` is on by default** for `Build`, `Test` and `PackageSolution`. `s.SetProduction(false)` gives a debug build.

**Gulp projects are refused.** If the working directory holds `package.json` and `config/package-solution.json`, and the project is recognisably on the legacy gulp toolchain (SPFx 1.21 and earlier: `@microsoft/sp-build-web` or a `gulpfile.js`), the verb throws with an explanation rather than handing the project to Heft.

**`package-solution` does not rebuild.** It packages whatever the last build left behind, and exits 0 even after a failed build. Always run it after a successful `Test` or `Build` in the same mode, as the template's `npm run build` does (`heft test --clean --production && heft package-solution --production`). If you stamp a version per build, `SppkgPolicy.ExpectedVersion` catches a stale package.

**Jest finds no tests on Windows** with SPFx 1.24.0 (Heft Jest plugin 2.0.19, Jest 30): `heft test` runs zero suites and coverage reports `NaN`. The same project on Linux runs its tests. The satellite README reports this as an upstream rig issue, not a bug in this package. CI on `ubuntu-latest` is unaffected.

**`TrustDevCertificate` prompts** on Windows and macOS, so it isn't for headless CI.

## Project model and version stamping

`SpfxProject.Load(dir)` reads `package.json`, `config/package-solution.json` and `config/config.json`, accepting the comments and trailing commas the SPFx generators write. It exposes the SPFx version, the toolchain (`Heft`, `Gulp` or `Unknown`), `engines.node`, the solution (`Solution.Name`, `Id`, `Version`, `SkipFeatureDeployment`, `WebApiPermissionRequests`, features), the CDN externals, and **`Outputs`**, where the rig writes things: `Outputs.Sppkg` (`sharepoint/` + `paths.zippedPackage`), `LintSarif` (`release/analysis-logs/lint.sarif`), `CoberturaCoverage`, `CoverageSummary`, `JUnitResults` and `ComponentDependencyAudit`.

`SpfxSolutionVersion` is the four-part `major.minor.build.revision` that SharePoint compares numerically. `FromSemVer` drops pre-release and build metadata, because SharePoint has nowhere to put them. Pass an increasing `revision` (a CI run number) so pre-releases still order correctly. `PackageSolutionEditor.SetVersion` rewrites only the version string literals: `solution.version` and, by default, every feature version (`includeFeatures: false` to skip those). Comments, key order, indentation, line endings and a BOM are untouched. It returns `false` and leaves the file alone when nothing changes.

## `.sppkg` inspection and the deploy policy

`SppkgInspector.Inspect(path)` reads the exact bytes you would upload and reports the following:

- the package SHA-256 and size;
- the `AppManifest.xml` version, product id, `SkipFeatureDeployment` and permission requests;
- the features;
- each component, listed once, with whether it requires custom script and every script it loads from outside the package;
- the extension registrations;
- every `ClientSideAssets/` file with its digest.

The package is treated as untrusted input. Nothing is extracted to disk, XML is parsed with DTDs prohibited, and entry names are never used as paths. Size limits are set by `SppkgInspectorOptions` (defaults: 256 MiB package, 20,000 entries, 64 MiB decompressed per entry), so a zip bomb fails the inspection, not the machine. `WriteJson` / `SppkgInspection.ReadJson` round-trip an inspection. Keep the deployed release's copy, because the next release is compared against it.

`SppkgPolicy` (object-initialiser properties) evaluates an inspection. An *allowed* item is recorded as a note, so the evidence still shows it.

| Rule | Checks | Default |
|---|---|---|
| SPFX001 / 002 | Part of the package unreadable / unsafe archive entry path | error |
| SPFX003 | Version malformed, or not `ExpectedVersion` | error |
| SPFX004 | Solution id not `ExpectedSolutionId` | error |
| SPFX005 | Over `MaxPackageBytes` | error |
| SPFX010 | API permission request not in `AllowedPermissions` | error (`AllowAnyPermission` to skip) |
| SPFX011 | Tenant-wide deployable | error, but only when `AllowTenantWideDeployment = false` (default `true`, as in the templates) |
| SPFX012 | Component requires custom script | error (`AllowCustomScript`) |
| SPFX013 | Script from a host not in `AllowedScriptHosts` (`*.contoso.com` matches subdomains), or over plain `http` | error (`AllowInsecureScriptUrls` for http) |
| SPFX014 | Extension that runs on every site when deployed tenant-wide | warning (`TenantWideExtensionSeverity`) |

Pass the previous release's inspection as `Evaluate(current, previous)` to add the comparison rules. These are SPFX020 (version not greater than the deployed one: error), SPFX021 (new permission request: `NewPermissionSeverity`, warning), SPFX022 (became tenant-wide), SPFX023 (new script origin) and SPFX024 (component removed), all warnings, plus SPFX025 (component added: note). `result.ThrowIfFailed()` throws `SppkgPolicyException` when any finding is an error.

`SppkgSarif.ToSarif` / `WriteSarif` render the result as SARIF for the Tamp security pipeline. A finding concerns the package, not a source file, so each result carries a logical location, `sppkg://<solution id>/<subject>`, and the subject stays the same across releases.

## Dev server and debug URLs

`Spfx.StartDevServerAsync` runs `heft start` through Tamp.Heft's [`HeftDevServer`](Tamp-Heft#dev-server-heftdevserver). Readiness, the state file, stopping and the never-deploy rule are all inherited from it. The returned `SpfxDevServer` also builds the SharePoint debug-page URL for any `serve.json` serve configuration:

- `DebugUrl(configuration, tenantDomain)` takes a key of `serveConfigurations` (omit it for `default`). `ConfigurationNames` lists the keys. `{tenantDomain}` comes from the argument, else the `SPFX_SERVE_TENANT_DOMAIN` environment variable.
- Unlike the rig, an unknown configuration name throws instead of silently falling back to `default`. A `{tenantDomain}` placeholder with no tenant domain also throws.
- The URL is built on demand and never written to the state file. `SpfxDebugUrl.Build(SpfxServeConfig.Load(dir), …)` builds one without a running server.
- `StopReason`, `HasExited`, `ExitCode` and `WaitForExitAsync` pass through from `HeftDevServer`. Disposing is idempotent.

## One-import pipeline: `SpfxPipelineBuild`

Inherit the graph instead of re-deriving it. Override `SpfxWebDirectory` (required) and run `tamp SpfxAll`:

```
SpfxPreflight   load the project, check the SPFx/Node pair      <- before anything builds
SpfxCollect     SpfxRestore -> SpfxStamp -> SpfxTest -> SpfxPackage
SpfxPublish     inspect the .sppkg, evaluate the policy, write the SARIF
SpfxGate        judge the policy result; fail on errors         <- last
```

Every target from restore onward is `AssuredAfterFailure()`, so the inspection and its SARIF are written even when a test failed or the gate is about to fail. The policy is *evaluated* in publish, because the SARIF describes a policy result. Only the verdict belongs to the gate. The aggregate is `SpfxAll`, not `Spfx`, because a member named `Spfx` would shadow the `Spfx` facade.

| Seam | Default |
|---|---|
| `SpfxWebDirectory` | required (abstract) |
| `SpfxSolutionVersionSource` | `null`: the committed version ships unchanged |
| `SpfxSolutionVersionRevision` | `0`: the fourth part when the source is a three-part version |
| `SpfxPreviousSppkg` | `null`: no comparison against a deployed release |
| `SpfxDeployPolicy` | `null`: nothing enforced, but a SARIF is still written against the default `SppkgPolicy` |
| `SpfxProductionPackage` | `true` |
| `SpfxRequireSupportedNode` | `false`: an unsupported Node is a warning |
| `SpfxNodeCompatibility` | `SpfxNodeSupport.Bundled` |
| `SpfxArtifactsDir` / `SpfxSppkgSarifFile` | `artifacts/spfx` / `artifacts/spfx/sppkg.sarif` |
| `SpfxRestorePlan()` | `npm ci` in the web directory |
| `SpfxResolveNodeVersion()` | `node --version` (null if Node can't be found) |

Things the source makes worth spelling out:

- **`SpfxSolutionVersionSource` takes either form.** A four-part value is stamped as-is; a semantic version such as `1.4.2` (or `1.4.2-rc.1`) goes through `SpfxSolutionVersion.FromSemVer` and becomes `1.4.2.<SpfxSolutionVersionRevision>`, so pass an increasing revision (a CI run number) to keep pre-releases ordered. Anything else fails with a message naming both forms. Before 0.6.0 only the four-part form worked ([tamp-spfx#14](https://github.com/tamp-build/tamp-spfx/issues/14)).
- **The deployed-release rules need `SpfxPreviousSppkg`.** Point it at the last released `.sppkg` and publish inspects it and passes it to `Evaluate(current, previous)`, so SPFX020–025 can fire. Left null, publish logs that they weren't evaluated; set but missing (a first release), it says so and carries on. Before 0.6.0 the pipeline had no way to supply one ([tamp-spfx#15](https://github.com/tamp-build/tamp-spfx/issues/15)).
- **No `.sppkg`, no SARIF.** If packaging didn't complete, publish says so and writes nothing, and the gate then throws rather than report a pass for a package that was never built.

**Node check.** `SpfxNodeSupport` returns one of three verdicts: `Supported`, `Unsupported`, or `Unknown` (the SPFx version couldn't be read or is newer than the data). `Unknown` is never reported as supported and never fails the build. The compatibility table is embedded data transcribed from Microsoft's compatibility reference. `SpfxNodeSupport.LoadFrom(path)` teaches a build about a newer SPFx release without waiting for a package release. The project's `engines.node` is read as a cross-check and reported when it disagrees.

## Quick example

Hand-wiring the same chain, with a version stamp and a deploy gate:

```csharp
AbsolutePath Web => RootDirectory / "web";
SpfxProject Project => SpfxProject.Load(Web);

[Parameter] readonly string ReleaseVersion = "1.0.0";   // e.g. from GitVersion
[Parameter] readonly int BuildNumber = 0;               // monotonically increasing
SpfxSolutionVersion SolutionVersion => SpfxSolutionVersion.FromSemVer(ReleaseVersion, BuildNumber);

Target Stamp => _ => _.Executes(() =>
{
    PackageSolutionEditor.SetVersion(Project, SolutionVersion);
});

Target Test => _ => _
    .DependsOn(nameof(Restore), nameof(Stamp))          // Restore = npm ci
    .Executes(() => Spfx.Test(s => s
        .SetWorkingDirectory(Web)
        .SetClean()));

Target Package => _ => _
    .DependsOn(nameof(Test))
    .Executes(() => Spfx.PackageSolution(s => s
        .SetWorkingDirectory(Web)));

Target Gate => _ => _
    .DependsOn(nameof(Package))
    .Executes(() =>
    {
        var inspection = SppkgInspector.Inspect(Project.Outputs.Sppkg);
        inspection.WriteJson(RootDirectory / "artifacts" / "spfx" / "sppkg-inspection.json");

        var result = new SppkgPolicy
        {
            ExpectedVersion = SolutionVersion,
            ExpectedSolutionId = Project.Solution.Id,
            AllowedPermissions = [new("Microsoft Graph", "Sites.Read.All")],
            AllowedScriptHosts = ["cdn.contoso.com"],
        }.Evaluate(inspection);

        SppkgSarif.WriteSarif(result, RootDirectory / "artifacts" / "security" / "sppkg.sarif");
        result.ThrowIfFailed();   // after the SARIF is on disk, so a failure costs no evidence
    });
```

## See also

- [Module Catalog](Module-Catalog)
- [Tamp.Heft.V1](Tamp-Heft): the Heft verbs and `HeftDevServer` this package builds on
- [Tamp.SpfxCli](Tamp-SpfxCli): scaffolding SPFx solutions with `spfx create`
- [Long-Running Services](Long-Running-Services): the `ManagedProcess` model behind the dev server
- Satellite repo: <https://github.com/tamp-build/tamp-spfx>
