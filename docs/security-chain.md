# Tamp Security & Compliance Chain

The security chain wires the packages below into a single end-to-end
flow: build → SBOM → SAST → SCA → Dependency-Track → DefectDojo. Every step
produces a standards-shaped artifact (CycloneDX or SARIF) that survives
tool replacement.

The chain is **opt-in**: adopters wire it into their `TampBuild` via the
satellites below. Tamp itself dogfoods the chain: the build class in
[`build/Build.cs`](../build/Build.cs) inherits `SecurityPipelineBuild`, which has
the `Sbom` / `SecurityScan` / `SecurityPush` / `Security` targets.

## The packages

| Package | Role | What it emits |
|---|---|---|
| [`Tamp.Sarif`](../src/Tamp.Sarif) | Contract package | Typed `SarifLog` record + `IFindingSource` interface (SARIF 2.1.0) |
| [`Tamp.Sbom`](../src/Tamp.Sbom) | Contract package | Typed `CycloneDxBom` record + `ISbomSource`/`ISbomSink` (CycloneDX 1.6 with first-class VEX) |
| [`Tamp.CycloneDx.V6`](https://github.com/tamp-build/tamp-cyclonedx) | SBOM producer (.NET) | CommandPlan wrapping `dotnet-CycloneDX 6.x`; emits a CycloneDX JSON BOM. Best signal for managed .NET projects (just the NuGet graph; ~18 components on Tamp). |
| [`Tamp.Syft`](https://github.com/tamp-build/tamp-syft) | SBOM producer (universal) | CommandPlan wrapping Anchore `syft 1.x`. `Syft.Scan` takes a directory, a file or a container image. Catalogs every ecosystem syft knows (npm / PyPI / Cargo / Go / Maven / NuGet / Gem / Composer / Pub / Conan / etc.) plus file-level cataloging. The right SBOM producer for non-.NET source trees and for container images. |
| [`Tamp.OpenGrep`](https://github.com/tamp-build/tamp-opengrep) | SAST producer (pattern) | CommandPlan wrapping `opengrep 1.x`; emits SARIF findings. See the package README for the GitHub-Releases install path (no winget / scoop / brew / PyPI / NuGet distribution). |
| Roslyn analyzers (built-in path) | SAST producer (semantic) | `SonarAnalyzer.CSharp` + `Roslynator.Analyzers` + `Microsoft.CodeAnalysis.NetAnalyzers` activated via `/p:IncludeSecurityAnalyzers=true`; per-(project, TFM) SARIF via MSBuild's `ErrorLog` property. No separate satellite — see TAM-248. |
| [`Tamp.OsvScanner.V2`](https://github.com/tamp-build/tamp-osv-scanner) | SCA producer (cross-ecosystem) | CommandPlan wrapping `osv-scanner 2.x`; reads the CycloneDX SBOM and queries OSV.dev (npm / PyPI / Cargo / Go / Maven / NuGet / Packagist / Pub). SARIF output, slots into the chain like the SAST sources but kept as a separate file (`cve.sarif`) so DefectDojo can route SAST and SCA to different triage queues. |
| [`Tamp.Trivy`](https://github.com/tamp-build/tamp-trivy) | Secrets + IaC misconfiguration | CommandPlan wrapping `trivy`. The pipeline runs a filesystem scan with the secret and misconfiguration scanners; its vulnerability scanner is off, because osv-scanner has that job. Writes `trivy.sarif`. |
| [`Tamp.DependencyTrack.V1`](https://github.com/tamp-build/tamp-dependency-track) | SBOM/CVE/VEX hub | REST client for OWASP Dependency-Track v4.x (upload BOM, wait for analysis, export FPF) |
| [`Tamp.DefectDojo.V2`](https://github.com/tamp-build/tamp-defectdojo) | Findings sink | REST client for DefectDojo v2 (import / reimport SARIF or FPF) |
| [`Tamp.Security.Pipeline`](../src/Tamp.Security.Pipeline) | One-import meta-package | Abstract `SecurityPipelineBuild : TampBuild`. Adopters inherit, override `SecurityProductName` + `SecuritySolutionPath`, and get every Sbom / SecurityScan* / SecurityPush / Security target above for free. |

Plus one Core addition:

| Helper | Role |
|---|---|
| [`Tamp.Polling.Until`](../src/Tamp.Core/Polling.cs) | Generic poll-until-condition helper. First consumer is the DT analysis wait; designed to also fit Azure deployments and NuGet index propagation. |

## Quick adoption — `SecurityPipelineBuild`

Drop the meta-package PackageReference into your build script, inherit and
override two properties:

```csharp
using Tamp;
using Tamp.NetCli.V10;
using Tamp.Security.Pipeline;

class Build : SecurityPipelineBuild
{
    public static int Main(string[] args) => Execute<Build>(args);

    [Solution] readonly Solution Solution = null!;
    [Parameter] Configuration Configuration = IsLocalBuild ? Configuration.Debug : Configuration.Release;

    protected override string SecurityProductName  => "HoldFast";   // or "Strata", etc.
    protected override string SecuritySolutionPath => Solution.Path;

    Target Restore => _ => _.Executes(() => DotNet.Restore(s => s.SetProject(Solution.Path)));
    Target Compile => _ => _.DependsOn(nameof(Restore))
                            .Executes(() => DotNet.Build(s => s.SetProject(Solution.Path)
                                                              .SetConfiguration(Configuration)));
    // … your other targets stay as-is
}
```

`tamp Security` now runs the whole chain. It starts `dotnet-CycloneDX`,
`opengrep`, `osv-scanner` and `trivy`, so install them first and have them on
your `PATH`.

Set
`TAMP_DT_URL/TAMP_DT_API_KEY/TAMP_DT_PROJECT_UUID` to push to
Dependency-Track and/or `TAMP_DD_URL/TAMP_DD_TOKEN/TAMP_DD_ENGAGEMENT_ID`
to push to DefectDojo. Without them `SecurityPush` logs a clean skip
and the producer half still runs.

The Roslyn semantic-SAST leg also needs two parts in your MSBuild files, both
conditioned on `IncludeSecurityAnalyzers=true`. Without them the `roslyn` scan
has no result and `SecurityGate` fails. Copy these parts from Tamp:

- The last `ItemGroup` of [`Directory.Build.props`](../Directory.Build.props)
  has the analyzer PackageReferences (SonarAnalyzer.CSharp +
  Roslynator.Analyzers) for projects that are not test projects. Tamp uses
  Central Package Management. If you do not, add a `Version` to both;
  otherwise add both to your `Directory.Packages.props`.
- [`Directory.Build.targets`](../Directory.Build.targets) sets `<ErrorLog>`
  to a SARIF path per project and target framework. It has to be the
  `.targets` file: in `.props`, `IsTestProject` and a single
  `TargetFramework` are not known yet, so test projects are scanned too.

Every inherited target is `virtual` — override `Sbom`,
`SecurityScanTrivy`, etc. when defaults don't fit your repo layout
(e.g. non-.NET adopters swap `Sbom` to use `Tamp.Syft`).

## Three stages: collect, publish, enforce

`tamp Security` runs three ordered stages, and the ordering is the contract.

```
SecurityCollect   Sbom + SecurityScan(OpenGrep, Roslyn) + SecurityScanCveSbom + SecurityScanTrivy
      |           every scanner runs; nothing is enforced
      v
SecurityMetrics   metrics emitted          }  publish stage, unconditional:
SecurityPush      SBOM + SARIF pushed      }  never contingent on what the findings say
      |
      v
SecurityGate      read the evidence, write the receipt, fail on policy
```

**Why publication comes before enforcement.** The obvious way to enforce a policy is to fail a scan
target when findings exceed a threshold. Do that and both publishing targets are skipped, so the SBOM
is not pushed, the SARIF is not uploaded and no metrics are emitted — **precisely in the runs where
findings exist.** Evidence then arrives reliably when there is nothing to report and unreliably when
there is. Every stage from `SecurityCollect` onward is declared `AssuredAfterFailure()`, so failing
the gate costs no evidence, and one scanner crashing does not suppress the others' output.

What is published does depend on there being a result: see
[A failed scan is not a clean one](#a-failed-scan-is-not-a-clean-one).

### Outcomes per scanner

| State | Meaning | How it is reported |
| --- | --- | --- |
| **Completed clean** | the scanner ran and found nothing — a positive result | `status{status="completed"}`, no findings points, `IsClean` true |
| **Completed with findings** | the scanner ran and found something; policy decides whether that blocks | `status{status="completed"}` plus `findings_count` points |
| **Failed** | the scan's target ran in this build and did not succeed; whatever it left on disk is not read | `status{status="failed"}`, **no** findings points |
| **Not run / unreadable** | the scan was skipped or left no output from this build, or the output does not parse | `status{status="not_run"}` or `"unreadable"`, **no** findings points |

Before this, a missing SARIF emitted nothing at all and `findings_count` reported the same
observation — zero — for "this scanner ran and found nothing" and "this scanner never ran". The absent
case is the one that should raise an alarm, so it is now the one that is loudest.

`tamp.security.scan.status` and `tamp.security.sbom.status` are what carry it. **Alert on
`status="failed"` and `status="not_run"`**: `findings_count` alone cannot distinguish a clean build from an absent scan,
because a clean scan emits no findings point either.

### A failed scan is not a clean one

A file on disk does not prove that a scan worked. osv-scanner without network exits `127` and still
writes a valid, empty SARIF; a scanner that never starts leaves the file of the previous build. So an
output counts as a result only when **the target that writes it succeeded in this build** and the file
is not older than the build. Each scan target also deletes its old output before it starts.

| What happened | Receipt and report | DefectDojo | `SecurityGate` |
| --- | --- | --- | --- |
| scan crashed and wrote an empty SARIF | `failed`, `findings: null` | not sent | fails |
| scan crashed and wrote nothing, old SARIF present | `failed`, `findings: null`; the old file is deleted | not sent | fails |
| scan's target skipped (`--skip`, `OnlyWhen`) | `not_run`, `findings: null` | not sent | fails, as evidence is missing |
| none of OpenGrep's default directories exists | `not_run`, `findings: null` | not sent | fails, as evidence is missing |
| scan removed from `SecurityExpectedScans` | not listed | nothing expected | not affected |
| scan ran clean | `completed`, `findings: 0` | sent | passes |
| scan ran with findings | `completed`, the count | sent | your policy decides |

Not sending matters: a reimport closes the findings that are missing from the new report, so an empty
report from a crashed scan would mark every open finding as mitigated. If only one of OpenGrep and
Roslyn has a result, the merged SAST report is sent with "close old findings" off. When a report is
withheld because its scan failed, the `defectdojo` publication is `incomplete` and names the scan.

The SBOM follows the same rule. If `Sbom` fails, nothing is uploaded to Dependency-Track and
`SecurityScanCveSbom` fails too, rather than scanning an SBOM from an earlier build.

**What OpenGrep scans.** By default those of `src`, `tests` and `build` that exist. If none does, OpenGrep
is not started and the scan is `not_run`. For another layout override `SecurityScanTargetDirectories`.
Every entry of your own list must exist, or the scan fails and names the entry: OpenGrep refuses to scan
anything when one path is missing, and leaving the entry out would make a scan of the rest look complete.

**One build, one run.** Results do not carry over between `tamp` invocations. `tamp SecurityGate
--skip-deps`, or `--from SecurityPush`, reports every scan as `not_run` even if an earlier step of the
same CI job ran it. Run the chain in one invocation.

**If you added a scan**, name the target that runs it:

```csharp
protected override IReadOnlyList<SecurityScanSource> SecurityExpectedScans =>
[
    .. base.SecurityExpectedScans,
    new("gitleaks", GitleaksSarif) { ProducedBy = nameof(ScanGitleaks) },
];
```

Without `ProducedBy` only the age of the file is checked, so a scan that fails after writing a readable
file still counts as completed; `SecurityGate` prints a note about it. The pipeline's own outputs do not
need it. If the file really comes from outside the build, copy it into place in a target, give the copy a
current modification time (`File.SetLastWriteTimeUtc`; a copy keeps the old one), and name that
target.

### What is sent

| Report | What the server gets |
| --- | --- |
| CVE and Trivy SARIF (DefectDojo) | the file as the scanner wrote it |
| merged SAST SARIF (DefectDojo) | `sast.sarif` as it is on disk. The merge keeps everything in the scanners' runs except most of `invocations`, see below |
| SBOM (Dependency-Track) | every member of the file, but written out again: other white space, and times with `+00:00` instead of `Z` |

A SARIF `invocation` can hold the command line, environment variables and account of the machine that ran
the scan. `Tamp.Sarif` therefore keeps only `executionSuccessful` and `ruleConfigurationOverrides` of it.
That applies to the merged SAST report. The CVE and Trivy files are not filtered; osv-scanner and Trivy
write no invocation details. If you put another scanner in their place, check what it writes.

### A push that failed

`SecurityPush` tries every report and both servers, whatever happened to the one before, records each
outcome, and then fails if anything could not be sent. `SecurityGate` still runs and writes the receipt:

| What happened | Publication `status` | `reliable` | `SecurityPush` | `SecurityGate` |
| --- | --- | --- | --- | --- |
| everything sent | `completed` | `true` | succeeds | passes |
| no report could be sent (HTTP 401, 500, not reachable) | `failed` | `false` | fails | fails |
| some reports sent, others not | `incomplete`; the detail names both | `false` | fails | fails |
| SBOM uploaded, but its findings could not be exported | `incomplete` | `false` | fails | fails |
| analysis in Dependency-Track not finished in time | `incomplete` | `false` | succeeds | fails |
| report withheld because its scan failed | `incomplete`; the detail names the scan | `false` | succeeds | fails |
| your own `SecurityPush` threw without calling `RecordSecurityPublication` | an extra entry, `security-push`: `failed` | `false` | fails | fails |
| credentials not set | `notconfigured` | `true` | succeeds | passes |

```json
"publications": [
  { "sink": "dependency-track", "status": "failed", "reliable": false,
    "detail": "SBOM not uploaded: Dependency-Track BOM upload failed with HTTP 500 Internal Server Error" },
  { "sink": "defectdojo", "status": "incomplete", "reliable": false,
    "detail": "2 report(s) reimported into engagement 7: SAST, Trivy; failed: CVE (DefectDojo api/v2/reimport-scan/ failed with HTTP 500 Internal Server Error)" }
],
"reliable": false
```

The receipt has the reason in one line; what the server answered is in the build log only. After a timeout
the reason says that the server may have processed the report anyway. The scans keep their own status and
metrics: a failed push does not change what was found. There is no metric for publications. Running
`tamp SecurityPush` without `SecurityGate` writes no receipt.

### Writing a policy

A scanner that finds something has not failed: `osv-scanner` exits `1` on findings and the target still
succeeds, while any other non-zero exit means there is no scan and fails it. To block on known CVEs, say
so in the policy. osv-scanner reports every vulnerability at SARIF level `warning`, whatever its CVSS
score, so `FindingsAtOrAbove("error")` does not see them; count that scan's findings instead:

```csharp
var osv = evidence.Scans.Single(s => s.Tool == "osvscanner");
if (!osv.IsReliable) throw new InvalidOperationException($"No CVE scan: {osv.Detail}");
if (osv.Findings > 0) throw new InvalidOperationException($"{osv.Findings} known vulnerabilities.");
```

`Findings` is `0` for a scan with no result, which is why the status is checked first. By default the
gate has already failed before your policy runs in that case; the check matters if you turn
`SecurityRequireReliableEvidence` off. `evidence.FailedScans` lists the scans that broke.

Thresholds belong to the adopter, so there are none built in. Override `EnforceSecurityPolicy` and
throw:

```csharp
protected override void EnforceSecurityPolicy(SecurityEvidenceSummary evidence)
{
    var blocking = evidence.FindingsAtOrAbove("error");
    if (blocking > 0)
        throw new InvalidOperationException($"{blocking} error-level finding(s) exceed policy.");
}
```

It runs in `SecurityGate`, after both publishing targets, so throwing here loses nothing that was
already published. `evidence` carries per-scanner counts, the SBOM, the publication outcomes and
`ReliabilityProblems`.

Two rules decide what those counts contain:

- **Severity is the SARIF *effective* level.** A result that has no `level` of its own takes it from
  its rule. OpenGrep writes severity only on the rule, so an `ERROR` rule counts as `error`.
- **Suppressed results are not findings.** A hit under `#pragma warning disable`,
  `[SuppressMessage]` or `// nosemgrep` stays in the SARIF, marked as suppressed, but is left out of
  `Findings`, `FindingsBySeverity`, `FindingsAtOrAbove` and `tamp.security.scan.findings_count`. Each
  scan reports how many there were in `Suppressed` (and `evidence.TotalSuppressed`), so a policy can
  limit them. A suppression that is still under review, or was rejected, does not count as one.

### Evidence integrity is enforced; severity is not

`SecurityGate` fails by default when the evidence cannot be relied on — an expected scan that failed
or did not run, an unreadable output, an absent or empty SBOM, or a publication that was attempted and did not
land. That is not a severity policy; it is the refusal to treat an unknown outcome as a good one.

> **This is the one change that can fail a build that used to pass.** A scanner that is not installed
> previously produced a skipped target, zero findings and a green build. There are three ways to go
> green again, and the first two are the honest ones:
>
> 1. install the scanner;
> 2. remove it from `SecurityExpectedScans`, which states that the surface is deliberately not
>    covered;
> 3. set `SecurityRequireReliableEvidence` to `false`, which keeps the receipt and the `status`
>    metrics so the gap stays visible even though it no longer blocks.

An empty SBOM counts as unreliable for a reason worth stating: every SCA result derived from a
component-less SBOM is *vacuously* clean, which is the most convincing kind of false negative.

### The receipt

`SecurityGate` writes `artifacts/security/security-receipt.json` — what ran, what each scanner found,
and what could not be believed. It is written **before** the gate throws, because the run where
evidence matters most is the run where something went wrong.

```json
{
  "schema": "tamp.security.receipt/1",
  "scans": [
    { "tool": "opengrep", "status": "completed", "findings": 3, "suppressed": 1, "reliable": true },
    { "tool": "osvscanner", "status": "failed",  "findings": null, "reliable": false,
      "detail": "target SecurityScanCveSbom failed (exit 127); the output on disk was not read" }
  ],
  "totalFindings": 3,
  "reliable": false,
  "reliabilityProblems": ["osvscanner: failed — target SecurityScanCveSbom failed (exit 127); …"]
}
```

`findings` is `null`, not `0`, for a scan with no result — a reader cannot mistake "no result" for
"found nothing". `totalFindings` adds up the scans that have a result, and is `null` when none has. Publish the receipt: a green publishing job is weak evidence that a consumer accepted
anything, because most report ingestion is asynchronous. The receipt is what gives a *missing* report
a single meaning.

## End-to-end recipe (manual wiring)

This is a shorter version of the flow, for when you can't (or won't) inherit
`SecurityPipelineBuild`: SBOM, OpenGrep and the two pushes. It has no Roslyn, CVE
or Trivy scan and no `SecurityGate`, so nothing checks that the evidence is complete.

```csharp
using Tamp;
using Tamp.Sarif;
using Tamp.Sbom;
using Tamp.CycloneDx.V6;
using Tamp.OpenGrep;
using Tamp.DependencyTrack.V1;
using Tamp.DefectDojo.V2;

class Build : TampBuild
{
    public static int Main(string[] args) => Execute<Build>(args);

    [Solution] readonly Solution Solution = null!;

    AbsolutePath SecurityDir => RootDirectory / "artifacts" / "security";
    AbsolutePath SbomFile    => SecurityDir / "bom.json";
    AbsolutePath SarifFile   => SecurityDir / "scan.sarif";

    [Parameter(EnvironmentVariable = "TAMP_DT_URL")]          readonly string? DtUrl = null;
    [Secret   (EnvironmentVariable = "TAMP_DT_API_KEY")]      readonly Secret? DtApiKey = null;
    [Parameter(EnvironmentVariable = "TAMP_DT_PROJECT_UUID")] readonly string? DtProjectUuid = null;
    [Parameter(EnvironmentVariable = "TAMP_DD_URL")]          readonly string? DdUrl = null;
    [Secret   (EnvironmentVariable = "TAMP_DD_TOKEN")]        readonly Secret? DdToken = null;
    [Parameter(EnvironmentVariable = "TAMP_DD_ENGAGEMENT_ID")] readonly int? DdEngagementId = null;

    Target Sbom => _ => _
        .Executes(() => CycloneDx.Generate(s => s
            .SetPath(Solution.Path)
            .SetOutputDirectory(SecurityDir)
            .SetFilename("bom.json")
            .SetFormat(CycloneDxFormat.Json)
            .SetRecursive(true)
            .SetExcludeTestProjects(true)));

    Target SecurityScan => _ => _
        .Executes(() => OpenGrep.Scan(s => s
            .AddTarget("src").AddTarget("tests")
            .AddConfig("auto")
            .SetOutputFile(SarifFile)
            .SetQuiet(true)));

    Target SecurityPush => _ => _
        .DependsOn(nameof(Sbom), nameof(SecurityScan))
        .Executes(async () =>
        {
            string? fpf = null;

            if (DtUrl is not null && DtApiKey is not null && DtProjectUuid is not null)
            {
                using var dt = new DependencyTrackClient(new()
                {
                    BaseUrl = new Uri(DtUrl),
                    ApiKey  = DtApiKey,
                });
                var upload  = await dt.UploadBomAsync(Guid.Parse(DtProjectUuid), SbomReader.LoadFromFile(SbomFile));
                var settled = await dt.WaitForAnalysisCompleteAsync(upload.Token, TimeSpan.FromMinutes(5));
                if (settled) fpf = await dt.ExportFindingsAsync(Guid.Parse(DtProjectUuid));
            }

            if (DdUrl is not null && DdToken is not null && DdEngagementId is { } eid)
            {
                using var dd = new DefectDojoClient(new() { BaseUrl = new Uri(DdUrl), Token = DdToken });
                if (File.Exists(SarifFile))
                    await dd.ReimportScanAsync(DefectDojoScanType.Sarif, eid, File.ReadAllText(SarifFile));
                if (fpf is not null)
                    await dd.ReimportScanAsync(DefectDojoScanType.DependencyTrackFpf, eid, fpf);
            }
        });

    Target Security => _ => _.DependsOn(nameof(Sbom), nameof(SecurityScan), nameof(SecurityPush));
}
```

Run it:

```sh
# Producer-only (no DT/DD needed; artifacts land in ./artifacts/security/):
tamp Security

# Full chain (set the env vars then re-run):
export TAMP_DT_URL=https://dt.example.com
export TAMP_DT_API_KEY=<key>
export TAMP_DT_PROJECT_UUID=<uuid>
export TAMP_DD_URL=https://dd.example.com
export TAMP_DD_TOKEN=<token>
export TAMP_DD_ENGAGEMENT_ID=42
tamp Security
```

When the DT or DD env vars aren't set, `SecurityPush` sends nothing there
and succeeds, so the producer half stays green before you have either server.

## Is Dependency-Track required?

**No.** The chain works with just OSV-Scanner → DefectDojo for SCA.
Tamp.DependencyTrack.V1 is opt-in: when the `TAMP_DT_*` env vars are
unset, `SecurityPush` skips the DT leg cleanly. DefectDojo still gets the
SAST, CVE and Trivy reports.

DT is the right choice when you need any of:
- **Continuous monitoring** — alerts when a newly-published CVE matches
  a package already in an uploaded SBOM (without re-running the chain).
- **Portfolio-wide queries** — "which of our N projects use vulnerable
  log4j 2.x?" answered in one call.
- **Persistent VEX state** — mark a CVE not-exploitable once; survives
  every re-upload of the SBOM, so noise stays suppressed across builds.
- **Multi-source CVE reconciliation** — DT pulls NVD + GHSA + OSV + OSS
  Index + (optional) VulnDB in one feed.
- **Federal compliance evidence trail** — auditor-grade record of
  what-was-known-when, paired with VEX justifications.

For single-repo or laptop-scale evaluation, OSV-Scanner + DefectDojo
covers ~80% of DT's value at zero operational cost. Stand up DT when
the portfolio or compliance story is real.

## Why two SAST sources

OpenGrep is a pattern-matcher. The C# ruleset on Semgrep Registry is
~30 rules vs. SonarQube's ~700 — structurally thin coverage for C#.
The chain pairs it with Roslyn analyzers (SonarAnalyzer.CSharp +
Roslynator + NetAnalyzers) emitted as SARIF via MSBuild's `ErrorLog` property.

| Source | What it catches | What it misses |
|---|---|---|
| OpenGrep | Codified policies, hardcoded secrets, generic OWASP patterns, multi-language sweeps | Deep C# semantics — dataflow, taint, type-aware checks |
| Roslyn analyzers (Sonar + Roslynator + NetAnalyzers) | Dataflow-aware C# issues (`S6966 await WriteLineAsync`, `CA1510 ArgumentNullException.ThrowIfNull`, `S127 stop-condition mutation`, ~1400 findings on a clean Tamp tree) | Cross-language patterns; codified non-C# policy rules |

Both emit SARIF. `SecurityScan` merges them via
`Tamp.Sarif.SarifMerge.CombineDistinct` — runs are preserved separately, so a consumer still sees
every tool that ran, and duplicate results are collapsed. That dedup is the point here: the Roslyn
leg emits one copy of each source-level finding per target framework via `ErrorLog`, and
`CombineDistinct` folds those back to one entry. If a finding is suppressed in one copy and active in
another, the active copy is the one kept. A location that names its file by `index` into the run's
`artifacts`, or its logical location by `index` into `logicalLocations`, is looked up there first; an
index that leads to no name never matches one of another run.

The same relative uri in two reports is one file, unless the reports show that it is not: their
`originalUriBaseIds` put it in different places, or one tool uses two `uriBaseId`s. OpenGrep and
Semgrep write only the name `%SRCROOT%`, so **their reports from two directories cannot be told
apart**: scan from the root of the repository. Reports from checkouts at different paths are kept
apart if the scanner writes `originalUriBaseIds`, as Trivy does; remove it before merging to match
them.

> **Only code-scanner SARIF goes through this merge** ([#155](https://github.com/tamp-build/tamp/issues/155)).
> The dedup key is `(ruleId, URI, line, column, logical fullyQualifiedName)` — it has no component or
> version term of its own. A dependency scanner reports the advisory as `ruleId`, the lockfile as the
> URI, the same line for every result, and the affected version only in the message text, so
> **distinct affected versions of one package collapse into one result** — measured on grype
> 0.112.0's native SARIF, 299 results become 268. That is why the CVE and Trivy SARIFs are published
> separately rather than merged into `sast.sarif`, and why adding them to this merge would silently
> under-report.
>
> A producer that puts component identity in `logicalLocations.fullyQualifiedName` is safe under the
> default key — `Tamp.Grype` 0.2.0 puts the purl there, and the same document passes through 299 →
> 299. Otherwise use `SarifMerge.Combine`, or pass a key selector to the `CombineDistinct` overload.

Note also that `CombineDistinct` collapses duplicates *across* runs, so a finding two tools both
reported is attributed to whichever run came first in input order. For deliberately overlapping
scanners, where agreement between two independent tools is itself a signal, use `Combine`.

## Locked decisions

These are settled and not revisited without a TAM ticket pinning the
reversal rationale:

| Decision | Why |
|---|---|
| **OpenGrep over Semgrep** | License stability — multi-vendor governance, no proprietary Pro tier that can paywall rules. The OSS engine is the same fork point; SARIF output is identical. |
| **CycloneDX over SPDX** | First-class inline VEX (`vulnerability.analysis.state` / `.justification` / `.response`). SPDX needs a sidecar file for the same thing. |
| **FPF flows raw end-to-end** | DT exports its Finding Packaging Format; DefectDojo ingests FPF as a known `scan_type`. No SARIF normalisation in the middle — preserves DT-specific suppression rationale. |
| **Every push uses `reimport-scan`, the first one too** | DefectDojo reconciles against the prior scan in the engagement: marks closed CVEs inactive, reactivates regressions, preserves triage notes. `import-scan` loses history. |
| **DT analysis-complete uses `Polling.Until`, not webhooks** | Webhooks aren't testable from build runners. Polling is honest, observable, and bounded. |
| **Telemetry emits per-scan counts + status only** | No per-finding events. High-cardinality cost; per-scan tags (tool, severity) are enough for trend dashboards. The `SecurityMetrics` target emits them. |

## Environment variables

See [`docs/security-env-vars.md`](security-env-vars.md) for the
canonical contract: `TAMP_<TOOL>_<FIELD>` naming, required-vs-optional,
defaults.

## Format choices

| Artifact | Format | Where |
|---|---|---|
| Findings (SAST / IaC / secrets / container) | **SARIF 2.1.0** | OASIS-standard; ingested by every aggregator worth using |
| SBOM | **CycloneDX 1.6** | OWASP-standard; chosen over SPDX for inline VEX |

Tooling rule: **if a tool can't emit SARIF (for findings) or CycloneDX
(for SBOM), it doesn't join the chain.** That's the adoption gate.

## Wave 2 / Wave 3

| Wave | Shipped | Not shipped |
|---|---|---|
| 2 | `Tamp.Syft` (non-.NET SBOM), `Tamp.Trivy` (container + IaC + secrets) | `Tamp.Gitleaks` (specialised secrets), `Tamp.Checkov` (specialised IaC) |
| 3 | `Tamp.Security.Pipeline` (curated meta-package wiring the whole chain) | `Tamp.Cosign` (artifact signing), `Tamp.Slsa` (provenance) |

Tracked under TAM-235 (Wave 2) and TAM-236 (Wave 3).
