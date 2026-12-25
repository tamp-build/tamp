using Tamp.CycloneDx.V6;
using Tamp.DefectDojo.V2;
using Tamp.DependencyTrack.V1;
using Tamp.NetCli.V10;
using Tamp.OpenGrep;
using Tamp.OsvScanner.V2;
using Tamp.Sarif;
using Tamp.Sbom;
using Tamp.Trivy;
// Class aliases — needed because we live in namespace Tamp.Security.Pipeline,
// which causes C# name lookup to resolve `CycloneDx`/`OpenGrep`/`OsvScanner`/`Trivy`
// to the namespace `Tamp.CycloneDx`/etc. before reaching the imported wrapper
// class of the same name. Unpinned satellites (OpenGrep, Trivy) and pinned
// (CycloneDx.V6, OsvScanner.V2) both need the alias for the same reason.
using CycloneDxCli = Tamp.CycloneDx.V6.CycloneDx;
using OpenGrepCli = Tamp.OpenGrep.OpenGrep;
using OsvScannerCli = Tamp.OsvScanner.V2.OsvScanner;
using TrivyCli = Tamp.Trivy.Trivy;

namespace Tamp.Security.Pipeline;

/// <summary>
/// One-import base class that wires the whole Wave 1+2 security chain.
/// Adopters inherit, override <see cref="SecurityProductName"/> +
/// <see cref="SecuritySolutionPath"/>, and run <c>tamp Security</c>.
/// </summary>
/// <remarks>
/// Producer half (Sbom + SecurityScan + SecurityScanCveSbom +
/// SecurityScanTrivy) runs unconditionally. Push half is env-var-gated:
/// supply <c>TAMP_DT_URL/API_KEY/PROJECT_UUID</c> for Dependency-Track
/// and/or <c>TAMP_DD_URL/TOKEN/ENGAGEMENT_ID</c> for DefectDojo. Without
/// them <see cref="SecurityPush"/> logs clean skips and the build stays
/// green.
///
/// v0 is .NET-focused: <see cref="Sbom"/> uses Tamp.CycloneDx.V6
/// (dotnet-CycloneDX). Non-.NET adopters override <see cref="Sbom"/> to
/// use Tamp.Syft.V1 instead.
///
/// Most targets are <see langword="virtual"/> so adopters can override
/// individual ones — e.g. add `.DependsOn(nameof(Compile))` to Sbom in
/// a project where Compile is the natural pre-req.
/// </remarks>
public abstract class SecurityPipelineBuild : TampBuild
{
    // ------------------------------------------------------------------
    // Required overrides
    // ------------------------------------------------------------------

    /// <summary>Product identity used in DefectDojo product/engagement names, SBOM metadata.component.name, and default file paths.</summary>
    protected abstract string SecurityProductName { get; }

    /// <summary>Path passed to <c>dotnet-CycloneDX</c> (a .sln/.slnx, .csproj, or directory).</summary>
    protected abstract string SecuritySolutionPath { get; }

    // ------------------------------------------------------------------
    // Optional overrides
    // ------------------------------------------------------------------

    /// <summary>Targets <see cref="Sbom"/> depends on. Default <c>["Restore"]</c> — most TampBuild adopters define a Restore target. Override to <c>[]</c> for non-.NET adopters.</summary>
    protected virtual string[] SbomDependencies { get; } = ["Restore"];

    /// <summary>CycloneDX spec version emitted by <see cref="Sbom"/>. Default 1.6 (osv-scanner 2.x doesn't yet accept 1.7).</summary>
    protected virtual string SecurityCycloneDxSpecVersion => "1.6";

    /// <summary>Skip test projects when generating the SBOM. Default true.</summary>
    protected virtual bool SecurityExcludeTestProjectsFromSbom => true;

    /// <summary>
    /// Directories (or files) OpenGrep scans, relative to the repository root. Default: those of <c>src</c>,
    /// <c>tests</c> and <c>build</c> that exist.
    /// </summary>
    /// <remarks>
    /// Without an override, a missing directory is left out, and if none exists the scan is reported as not run.
    /// Every entry of a list you set yourself must exist: a missing one fails the scan, because a scan of the rest
    /// would look complete.
    /// </remarks>
    protected virtual string[] SecurityScanTargetDirectories => _defaultScanTargetDirectories;

    private readonly string[] _defaultScanTargetDirectories = ["src", "tests", "build"];

    /// <summary>What <see cref="SecurityScanTargetDirectories"/> is relative to. Tests point it at a directory of their own.</summary>
    internal virtual AbsolutePath SecurityScanRoot => RootDirectory;

    /// <summary>Path globs the secondary scanners skip. Default covers binaries, build outputs, and the artifacts tree.</summary>
    protected virtual string[] SecurityScanSkipDirs { get; } = ["artifacts", "**/bin/**", "**/obj/**"];

    /// <summary>DefectDojo engagement display name. Default <c>"{ProductName} CI"</c>.</summary>
    protected virtual string SecurityEngagementName => $"{SecurityProductName} CI";

    /// <summary>DefectDojo test title for the merged SAST findings.</summary>
    protected virtual string SecuritySastTestTitle => $"{SecurityProductName} SAST (OpenGrep + Roslyn)";

    /// <summary>DefectDojo test title for OSV-Scanner CVE findings.</summary>
    protected virtual string SecurityScaOsvTestTitle => $"{SecurityProductName} SCA (osv-scanner)";

    /// <summary>DefectDojo test title for Dependency-Track FPF passthrough findings.</summary>
    protected virtual string SecurityScaDtFpfTestTitle => $"{SecurityProductName} SCA (Dependency-Track FPF)";

    /// <summary>DefectDojo test title for Trivy secrets+misconfig findings.</summary>
    protected virtual string SecuritySecretsTestTitle => $"{SecurityProductName} Secrets+Misconfig (Trivy)";

    // ------------------------------------------------------------------
    // Derived paths (override only when default layout doesn't fit)
    // ------------------------------------------------------------------

    /// <summary>Where all security artifacts land. Default <c>{RootDirectory}/artifacts/security/</c>.</summary>
    protected virtual AbsolutePath SecurityArtifactsDir => RootDirectory / "artifacts" / "security";

    /// <summary>The CycloneDX SBOM. Filename uses the canonical <c>*.cdx.json</c> pattern osv-scanner's extractor requires.</summary>
    protected virtual AbsolutePath SecuritySbomFile => SecurityArtifactsDir / $"{SecurityProductName.ToLowerInvariant()}.cdx.json";

    protected virtual AbsolutePath SecuritySarifOpenGrepFile => SecurityArtifactsDir / "opengrep.sarif";
    protected virtual AbsolutePath SecuritySarifRoslynDir => SecurityArtifactsDir / "roslyn";
    protected virtual AbsolutePath SecuritySarifRoslynFile => SecurityArtifactsDir / "roslyn.sarif";
    protected virtual AbsolutePath SecuritySarifSastFile => SecurityArtifactsDir / "sast.sarif";
    protected virtual AbsolutePath SecuritySarifCveFile => SecurityArtifactsDir / "cve.sarif";
    protected virtual AbsolutePath SecuritySarifTrivyFile => SecurityArtifactsDir / "trivy.sarif";

    // ------------------------------------------------------------------
    // Env-var inputs (initialiser = null silences CS0649; bound by reflection)
    // ------------------------------------------------------------------

    [Parameter("Dependency-Track base URL.", EnvironmentVariable = "TAMP_DT_URL")]
    protected readonly string? SecurityDtUrl = null;

    [Secret("Dependency-Track API key.", EnvironmentVariable = "TAMP_DT_API_KEY")]
    protected readonly Secret? SecurityDtApiKey = null;

    [Parameter("Dependency-Track project UUID for this build.", EnvironmentVariable = "TAMP_DT_PROJECT_UUID")]
    protected readonly string? SecurityDtProjectUuid = null;

    [Parameter("DefectDojo base URL.", EnvironmentVariable = "TAMP_DD_URL")]
    protected readonly string? SecurityDdUrl = null;

    [Secret("DefectDojo API v2 token.", EnvironmentVariable = "TAMP_DD_TOKEN")]
    protected readonly Secret? SecurityDdToken = null;

    [Parameter("DefectDojo engagement id for this build.", EnvironmentVariable = "TAMP_DD_ENGAGEMENT_ID")]
    protected readonly int? SecurityDdEngagementId = null;

    // ------------------------------------------------------------------
    // Targets
    // ------------------------------------------------------------------

    protected virtual Target Sbom => _ => _
        .Description($"Generate a CycloneDX SBOM (spec {SecurityCycloneDxSpecVersion}) into {nameof(SecuritySbomFile)}.")
        .DependsOn(SbomDependencies)
        // #151 collect stage: assured so one scanner's failure cannot suppress the others'
        // evidence, nor the publish stage downstream. The target still reports failed and the
        // build still fails — what changes is that the remaining evidence is produced anyway.
        .AssuredAfterFailure()
        .Executes(() =>
        {
            SecurityArtifactsDir.CreateDirectory();
            ClearOutput(SecuritySbomFile);
            return CycloneDxCli.Generate(s => s
                .SetPath(SecuritySolutionPath)
                .SetOutputDirectory(SecurityArtifactsDir)
                .SetFilename(System.IO.Path.GetFileName(SecuritySbomFile.Value))
                .SetFormat(CycloneDxFormat.Json)
                .SetSpecVersion(SecurityCycloneDxSpecVersion)
                .SetRecursive(true)
                .SetExcludeTestProjects(SecurityExcludeTestProjectsFromSbom)
                .SetMetadataComponentName(SecurityProductName)
                .SetWorkingDirectory(RootDirectory));
        });

    protected virtual Target SecurityScanOpenGrep => _ => _
        .Description("Pattern-based SAST via OpenGrep.")
        // #151 collect stage: assured so one scanner's failure cannot suppress the others'
        // evidence, nor the publish stage downstream. The target still reports failed and the
        // build still fails — what changes is that the remaining evidence is produced anyway.
        .AssuredAfterFailure()
        .Executes(IEnumerable<CommandPlan> () =>
        {
            SecurityArtifactsDir.CreateDirectory();
            ClearOutput(SecuritySarifOpenGrepFile);

            var targets = OpenGrepTargets();
            if (targets.Length == 0)
            {
                _openGrepNotRun = "there is nothing to scan: "
                    + (SecurityScanTargetDirectories is { Length: > 0 } none ? $"none of {string.Join(", ", none)} exists in {SecurityScanRoot.Value}" : "the list is empty")
                    + $". Set {nameof(SecurityScanTargetDirectories)}";
                Console.WriteLine($"[security] OpenGrep was not run: {_openGrepNotRun}.");
                return [];
            }

            return
            [
                OpenGrepCli.Scan(s =>
                {
                    s.AddTargets(targets);
                    foreach (var skip in SecurityScanSkipDirs) s.AddExclude(skip);
                    s.AddConfig("auto")
                     .SetOutputFile(SecuritySarifOpenGrepFile)
                     .SetQuiet(true)
                     .SetWorkingDirectory(SecurityScanRoot);
                }),
            ];
        });

    /// <summary>Why <see cref="SecurityScanOpenGrep"/> succeeded without running the scanner, or null.</summary>
    private string? _openGrepNotRun;

    /// <summary>
    /// The entries of <see cref="SecurityScanTargetDirectories"/> to pass to OpenGrep, which exits 2 and scans nothing
    /// at all when one of them does not exist (#271).
    /// </summary>
    private string[] OpenGrepTargets()
    {
        var all = SecurityScanTargetDirectories;
        var missing = all.Where(entry => !Path.Exists(Path.Combine(SecurityScanRoot.Value, entry))).ToArray();
        if (missing.Length == 0) return all;

        if (ReferenceEquals(all, _defaultScanTargetDirectories))
        {
            var present = all.Except(missing).ToArray();
            if (present.Length > 0)
                Console.WriteLine($"[security] OpenGrep scans {string.Join(", ", present)}; this repository has no {string.Join(", ", missing)}.");
            return present;
        }

        // A dry run prints the command; an earlier target may still create the directory.
        return !BuildRun.IsActive
            ? all
            : throw new InvalidOperationException(
                $"{nameof(SecurityScanTargetDirectories)} names {string.Join(", ", missing)}, which does not exist in {SecurityScanRoot.Value}. "
                + "OpenGrep was not run. Correct the entry, or remove it if there is nothing to scan.");
    }

    protected virtual Target SecurityScanRoslyn => _ => _
        .Description("Semantic SAST via SonarAnalyzer + Roslynator + NetAnalyzers, captured to per-(project,TFM) SARIFs via MSBuild /p:ErrorLog. Requires the adopter repo to include the analyzer PackageReferences and set ErrorLog when IncludeSecurityAnalyzers=true (see Tamp's own Directory.Build.props and Directory.Build.targets for the canonical wiring).")
        .DependsOn(SbomDependencies)
        // #151 collect stage: assured so one scanner's failure cannot suppress the others'
        // evidence, nor the publish stage downstream. The target still reports failed and the
        // build still fails — what changes is that the remaining evidence is produced anyway.
        .AssuredAfterFailure()
        .Executes(() =>
        {
            SecurityArtifactsDir.CreateDirectory();
            SecuritySarifRoslynDir.CreateDirectory();
            foreach (var f in SecuritySarifRoslynDir.GlobFiles("*.sarif")) ClearOutput(f);

            return DotNet.Build(s => s
                .SetProject(SecuritySolutionPath)
                .SetProperty("IncludeSecurityAnalyzers", "true")
                .SetProperty("TreatWarningsAsErrors", "false")
                .SetNoIncremental(true));
        });

    /// <summary>
    /// Merge the SAST sources into one SARIF. <b>Code scanners only</b> — see the remarks.
    /// </summary>
    /// <remarks>
    /// <c>CombineDistinct</c> is correct here and only here: both inputs are code scanners, and the
    /// Roslyn leg emits one copy of each source-level finding per target framework via
    /// <c>/p:ErrorLog</c>, which is exactly what the dedup key folds back together.
    /// <para>
    /// <b>Do not add the CVE or Trivy SARIF to this merge</b> (tamp#155). The dedup key has no
    /// component or version term, so package findings — which share an advisory id, a lockfile URI
    /// and a line, and differ only in message text — collapse one per affected version. Measured on
    /// grype 0.112.0's native SARIF: 299 results become 268. Those reports are published separately
    /// for that reason, and merging them here would under-report silently.
    /// </para>
    /// </remarks>
    protected virtual Target SecurityScan => _ => _
        .Description($"Combine OpenGrep SARIF + per-(project, TFM) Roslyn SARIFs into {nameof(SecuritySarifSastFile)} via SarifMerge.CombineDistinct. Code scanners only — package findings would collapse (tamp#155).")
        .DependsOn(nameof(SecurityScanOpenGrep), nameof(SecurityScanRoslyn))
        // #151 collect stage: assured so one scanner's failure cannot suppress the others'
        // evidence, nor the publish stage downstream. The target still reports failed and the
        // build still fails — what changes is that the remaining evidence is produced anyway.
        .AssuredAfterFailure()
        .Executes(() =>
        {
            var logs = new List<SarifLog>();
            ClearOutput(SecuritySarifSastFile);
            ClearOutput(SecuritySarifRoslynFile);

            // A scanner that failed, or did not run in this build, has nothing to merge, whatever is on
            // disk (#269). SecurityPush knows the result is then partial.
            if (MayMerge(OpenGrepScan) && File.Exists(SecuritySarifOpenGrepFile))
                logs.Add(SarifReader.LoadFromFile(SecuritySarifOpenGrepFile));

            var roslynSarifs = MayMerge(RoslynScan) ? SecuritySarifRoslynDir.GlobFiles("*.sarif").ToList() : [];
            foreach (var sarif in roslynSarifs)
                logs.Add(SarifReader.LoadFromFile(sarif));

            if (roslynSarifs.Count > 0)
            {
                var roslynOnly = SarifMerge.CombineDistinct(roslynSarifs.Select(f => SarifReader.LoadFromFile(f)));
                SarifWriter.WriteToFile(roslynOnly, SecuritySarifRoslynFile);
            }

            if (logs.Count == 0 && BuildRun.IsActive)
            {
                Console.WriteLine($"[security] No SAST result to merge; {SecuritySarifSastFile.Value} was not written.");
                return;
            }

            var merged = SarifMerge.CombineDistinct(logs);
            SarifWriter.WriteToFile(merged, SecuritySarifSastFile);

            var results = merged.Runs.SelectMany(r => r.Results ?? []).ToList();
            var suppressed = results.Count(r => r.IsSuppressed);
            Console.WriteLine($"[security] Merged {logs.Count} SARIF source(s) → {SecuritySarifSastFile.Value} ({merged.Runs.Count} runs, {results.Count - suppressed} distinct findings, {suppressed} suppressed)");
        });

    protected virtual Target SecurityScanCveSbom => _ => _
        .Description($"Cross-ecosystem SCA: osv-scanner against {nameof(SecuritySbomFile)} → {nameof(SecuritySarifCveFile)}.")
        .DependsOn(nameof(Sbom))
        // #151 collect stage: assured so one scanner's failure cannot suppress the others'
        // evidence, nor the publish stage downstream. The target still reports failed and the
        // build still fails — what changes is that the remaining evidence is produced anyway.
        .AssuredAfterFailure()
        .Executes(() =>
        {
            SecurityArtifactsDir.CreateDirectory();
            ClearOutput(SecuritySarifCveFile);

            // A scan of a missing, partial or earlier SBOM finds nothing for the wrong reason (#269). A
            // skipped Sbom target is different: --skip says the SBOM on disk is the one to scan.
            if (BuildRun.OutcomeOf(nameof(Sbom)) is { Status: not TargetStatus.Skipped }
                && ReadSbomEvidence() is { Status: SecurityEvidenceStatus.Failed or SecurityEvidenceStatus.NotRun } sbom)
                throw new InvalidOperationException($"There is no SBOM from this build to scan: {sbom.Detail}.");

            var plan = OsvScannerCli.ScanSource(s => s
                // -L/--lockfile is how osv-scanner takes an SBOM; --sbom is deprecated. The leading
                // colon is its documented escape for a path that itself contains one.
                .AddLockfile($":{SecuritySbomFile.Value}")
                .SetOutputFile(SecuritySarifCveFile)
                .SetFormat(OsvScannerFormat.Sarif)
                .SetAllowNoLockfiles(true)
                .SetWorkingDirectory(RootDirectory));

            // osv-scanner exits 1 when the scan worked and found vulnerabilities; whether they fail
            // the build is EnforceSecurityPolicy's decision (#250). Everything else (127 general
            // error, 128 nothing to scan, 129 API failure, 130 bad config) means there is no
            // scan to rely on, and still fails the target.
            return plan with { SuccessExitCodes = [0, 1] };
        });

    protected virtual Target SecurityScanTrivy => _ => _
        .Description($"Trivy fs scan: secrets + IaC misconfig → {nameof(SecuritySarifTrivyFile)}. Vuln scanner deliberately OFF — osv-scanner is the canonical SCA path.")
        // #151 collect stage: assured so one scanner's failure cannot suppress the others'
        // evidence, nor the publish stage downstream. The target still reports failed and the
        // build still fails — what changes is that the remaining evidence is produced anyway.
        .AssuredAfterFailure()
        .Executes(() =>
        {
            SecurityArtifactsDir.CreateDirectory();
            ClearOutput(SecuritySarifTrivyFile);
            return TrivyCli.ScanFilesystem(s =>
            {
                s.SetPath(".")
                 .AddScanner(TrivyScanner.Secret)
                 .AddScanner(TrivyScanner.Misconfig)
                 .SetOutputFile(SecuritySarifTrivyFile)
                 .SetQuiet(true)
                 .SetNoProgress(true)
                 .SetWorkingDirectory(RootDirectory);
                foreach (var skip in SecurityScanSkipDirs) s.AddSkipDir(skip);
            });
        });

    protected virtual Target SecurityPush => _ => _
        .Description("Push SBOM to Dependency-Track + merged SAST + CVE + Trivy SARIF + DT FPF to DefectDojo. Both legs are env-var-gated and no-op cleanly when unset.")
        .DependsOn(nameof(SecurityCollect))
        // #151 publish stage: assured, so evidence is published even when a scanner failed or a
        // policy gate is about to fail the build. Publication must never be contingent on the
        // content of the findings, or evidence arrives reliably only when there is nothing to report.
        // It is contingent on there being a result (#269): a failed scan's empty SARIF, reimported
        // into DefectDojo, would close every finding the last good scan reported.
        .AssuredAfterFailure()
        // Each sink, and each report, is tried whatever happened to the one before it, and its outcome is
        // recorded before the target fails (#288): the receipt has to say what did not arrive.
        .Executes(async () =>
        {
            _securityPublications.Clear();
            _securityPushFailureRecorded = false;

            var failures = new List<string>();
            var exportedFpf = await PushToDependencyTrackAsync(failures);
            await PushToDefectDojoAsync(exportedFpf, failures);

            if (failures.Count == 0) return;
            _securityPushFailureRecorded = true;
            throw new InvalidOperationException($"Security evidence was not published completely. {string.Join("; ", failures)}");
        });

    /// <summary>
    /// Upload the SBOM and wait for Dependency-Track's findings. Records the outcome; an exception ends up in
    /// <paramref name="failures"/>. Returns the exported findings, or null when there are none to pass on.
    /// </summary>
    private async Task<string?> PushToDependencyTrackAsync(List<string> failures)
    {
        const string sink = "dependency-track";
        if (string.IsNullOrEmpty(SecurityDtUrl) || SecurityDtApiKey is null || string.IsNullOrEmpty(SecurityDtProjectUuid))
        {
            Console.WriteLine("[security] TAMP_DT_URL / TAMP_DT_API_KEY / TAMP_DT_PROJECT_UUID not all set — skipping Dependency-Track push.");
            RecordSecurityPublication(new SecurityPublicationReport
            {
                Sink = sink,
                Status = SecurityPublicationStatus.NotConfigured,
                Detail = "TAMP_DT_URL / TAMP_DT_API_KEY / TAMP_DT_PROJECT_UUID not all set",
            });
            return null;
        }

        if (ReadSbomEvidence() is { IsReliable: false } noSbom)
        {
            Console.WriteLine($"[security] Not uploading to Dependency-Track — {noSbom}");
            RecordSecurityPublication(new SecurityPublicationReport
            {
                Sink = sink,
                Status = SecurityPublicationStatus.Incomplete,
                Detail = $"nothing uploaded, because this build has no SBOM: {noSbom.Detail}",
            });
            return null;
        }

        string? uploadToken = null;
        try
        {
            Console.WriteLine($"[security] Uploading SBOM to Dependency-Track at {SecurityDtUrl} (project {SecurityDtProjectUuid})…");
            var dtSettings = new DependencyTrackSettings { BaseUrl = new Uri(SecurityDtUrl), ApiKey = SecurityDtApiKey };
            using var dt = new DependencyTrackClient(dtSettings);
            // The client takes a parsed BOM only and writes it out again. Tamp.Sbom keeps what it does not model, so
            // no member is lost (#252), but the text is not byte for byte that of the file.
            var bom = SbomReader.LoadFromFile(SecuritySbomFile);
            var upload = await dt.UploadBomAsync(Guid.Parse(SecurityDtProjectUuid), bom);
            uploadToken = upload.Token;
            Console.WriteLine($"[security] DT upload token: {upload.Token}; waiting for async analysis…");
            var settled = await dt.WaitForAnalysisCompleteAsync(upload.Token, dtSettings.DefaultAnalysisTimeout, Backoff.Constant(TimeSpan.FromSeconds(3)));
            if (!settled)
            {
                // #151: this used to log and continue, so an unsettled analysis and a completed
                // one both produced a green SecurityPush. The upload may have landed and the
                // analysis may still finish later, so this is Incomplete rather than Failed —
                // but it is not success, and the gate sees it.
                Console.WriteLine("[security] DT analysis didn't settle within budget; no findings export. Recorded as an incomplete publication.");
                RecordSecurityPublication(new SecurityPublicationReport
                {
                    Sink = sink,
                    Status = SecurityPublicationStatus.Incomplete,
                    Detail = $"SBOM uploaded (token {upload.Token}) but analysis did not settle within "
                           + $"{dtSettings.DefaultAnalysisTimeout.TotalSeconds:0}s, so findings were not exported",
                });
                return null;
            }

            var exportedFpf = await dt.ExportFindingsAsync(Guid.Parse(SecurityDtProjectUuid));
            Console.WriteLine($"[security] DT findings exported ({exportedFpf.Length} bytes of FPF JSON).");
            RecordSecurityPublication(new SecurityPublicationReport
            {
                Sink = sink,
                Status = SecurityPublicationStatus.Completed,
                Detail = $"SBOM uploaded and analysis settled; {exportedFpf.Length} bytes of FPF exported",
            });
            return exportedFpf;
        }
        catch (Exception ex)
        {
            var reason = PublicationFailure.Report("Dependency-Track", ex, SecurityDtApiKey);
            var report = new SecurityPublicationReport
            {
                Sink = sink,
                Status = uploadToken is null ? SecurityPublicationStatus.Failed : SecurityPublicationStatus.Incomplete,
                Detail = uploadToken is null
                    ? $"SBOM not uploaded: {reason}"
                    : $"SBOM uploaded (token {uploadToken}), but findings were not exported: {reason}",
            };
            RecordSecurityPublication(report);
            failures.Add(report.ToString());
            return null;
        }
    }

    /// <summary>
    /// Reimport every report that has a result. Records one outcome for the sink; reports that could not be sent end up
    /// in <paramref name="failures"/>.
    /// </summary>
    private async Task PushToDefectDojoAsync(string? exportedFpf, List<string> failures)
    {
        const string sink = "defectdojo";
        if (string.IsNullOrEmpty(SecurityDdUrl) || SecurityDdToken is null || SecurityDdEngagementId is not { } engagementId)
        {
            Console.WriteLine("[security] TAMP_DD_URL / TAMP_DD_TOKEN / TAMP_DD_ENGAGEMENT_ID not all set — skipping DefectDojo push.");
            RecordSecurityPublication(new SecurityPublicationReport
            {
                Sink = sink,
                Status = SecurityPublicationStatus.NotConfigured,
                Detail = "TAMP_DD_URL / TAMP_DD_TOKEN / TAMP_DD_ENGAGEMENT_ID not all set",
            });
            return;
        }

        var sent = new List<string>();
        var failed = new List<string>();
        // Expected scans with no result to send, for the receipt.
        var missing = new List<SecurityScanReport>();

        try
        {
            Console.WriteLine($"[security] Pushing findings to DefectDojo at {SecurityDdUrl} (engagement {engagementId})…");
            var ddSettings = new DefectDojoSettings { BaseUrl = new Uri(SecurityDdUrl), Token = SecurityDdToken };
            using var dd = new DefectDojoClient(ddSettings);

            var sastOptions = new DefectDojoImportOptions
            {
                ProductName = SecurityProductName,
                EngagementName = SecurityEngagementName,
                TestTitle = SecuritySastTestTitle,
            };
            var cveOptions = sastOptions with { TestTitle = SecurityScaOsvTestTitle };
            var trivyOptions = sastOptions with { TestTitle = SecuritySecretsTestTitle };
            var fpfOptions = sastOptions with { TestTitle = SecurityScaDtFpfTestTitle };

            Task Reimport(string label, Func<Task<DefectDojoScanResult>> send) =>
                ReimportAsync(label, send, SecurityDdToken, sent, failed);

            // The file as it is on disk, not a SarifLog written out again: DefectDojo gets what the scanner wrote (#252).
            Task ReimportSarif(string label, AbsolutePath file, DefectDojoImportOptions options) =>
                Reimport(label, async () => await dd.ReimportScanAsync(DefectDojoScanType.Sarif, engagementId, await File.ReadAllTextAsync(file), options));

            // Reads the scan and says whether it has a result; an expected one without is noted.
            bool HasResult(SecurityScanSource source)
            {
                var report = ReadScanEvidence(source);
                if (report.IsReliable) return true;
                if (IsExpectedScan(source))
                {
                    Console.WriteLine($"[security] Not sending to DefectDojo — {report}");
                    missing.Add(report);
                }
                return false;
            }

            var sastParts = new[] { OpenGrepScan, RoslynScan }.Where(IsExpectedScan).ToList();
            var sastPartsPresent = sastParts.Count(HasResult);
            var merge = ReadScanEvidence(new("sast", SecuritySarifSastFile) { ProducedBy = nameof(SecurityScan) });
            if (merge.IsReliable && (sastParts.Count == 0 || sastPartsPresent > 0))
            {
                // One scanner of the merge is missing. Send the rest, but do not let DefectDojo close
                // the missing scanner's findings because they are not in this report.
                var partial = sastPartsPresent < sastParts.Count;
                if (partial) Console.WriteLine("[security] SAST report is partial; sending it without closing old findings.");
                await ReimportSarif("SAST", SecuritySarifSastFile, partial ? sastOptions with { CloseOldFindings = false } : sastOptions);
            }
            else if (merge.Status is SecurityEvidenceStatus.Failed or SecurityEvidenceStatus.Unreadable)
            {
                Console.WriteLine($"[security] Not sending to DefectDojo — {merge}");
                missing.Add(merge);
            }

            if (HasResult(CveScan)) await ReimportSarif("CVE", SecuritySarifCveFile, cveOptions);
            if (HasResult(TrivyScan)) await ReimportSarif("Trivy", SecuritySarifTrivyFile, trivyOptions);
            if (exportedFpf is not null)
                await Reimport("Dependency-Track FPF", () => dd.ReimportScanAsync(DefectDojoScanType.DependencyTrackFpf, engagementId, exportedFpf, fpfOptions));
        }
        catch (Exception ex)
        {
            // Not one report: the client could not be set up, for example because the URL is not valid.
            failed.Add(PublicationFailure.Report("DefectDojo", ex, SecurityDdToken));
        }

        var outcome = DefectDojoOutcome(engagementId, sent, failed, missing);
        RecordSecurityPublication(outcome);
        if (failed.Count > 0) failures.Add(outcome.ToString());
    }

    /// <summary>
    /// One entry for the receipt from what was sent, what could not be sent, and which scans had no result to send.
    /// </summary>
    /// <remarks>
    /// Imported is not the same as ingested: DefectDojo's dedupe and the consumer's own processing are asynchronous.
    /// This records that the import call returned, which is the strongest claim this build can honestly make.
    /// </remarks>
    private static SecurityPublicationReport DefectDojoOutcome(
        int engagementId, List<string> sent, List<string> failed, List<SecurityScanReport> missing)
    {
        // A scan that was not run leaves nothing to publish; one that broke leaves a hole.
        var incomplete = failed.Count > 0
            || missing.Any(s => s.Status is SecurityEvidenceStatus.Failed or SecurityEvidenceStatus.Unreadable);
        var status = incomplete ? SecurityPublicationStatus.Incomplete : SecurityPublicationStatus.Completed;
        if (failed.Count > 0 && sent.Count == 0) status = SecurityPublicationStatus.Failed;

        var detail = $"{sent.Count} report(s) reimported into engagement {engagementId}";
        if (sent.Count > 0) detail += $": {string.Join(", ", sent)}";
        if (failed.Count > 0) detail += $"; failed: {string.Join(", ", failed)}";
        if (missing.Count > 0)
            detail += "; no result to send for "
                + string.Join(", ", missing.Select(s => $"{s.Tool} ({SecurityEvidenceSummary.StatusTag(s.Status)})"));

        return new SecurityPublicationReport { Sink = "defectdojo", Status = status, Detail = detail };
    }

    /// <summary>Send one report and note under <paramref name="sent"/> or <paramref name="failed"/> how it went.</summary>
    private static async Task ReimportAsync(
        string label, Func<Task<DefectDojoScanResult>> send, Secret token, List<string> sent, List<string> failed)
    {
        try
        {
            var r = await send();
            Console.WriteLine($"[security] DD {label} reimport → test {r.TestId}");
            sent.Add(label);
        }
        catch (Exception ex)
        {
            failed.Add($"{label} ({PublicationFailure.Report($"DefectDojo {label} reimport", ex, token)})");
        }
    }

    /// <summary>
    /// Read the produced SBOM + per-scanner SARIF files and emit OTel metrics via
    /// <see cref="SecurityPipelineMetrics"/>: <c>tamp.security.sbom.components_count</c>
    /// tagged by producer + component-type, and <c>tamp.security.scan.findings_count</c>
    /// tagged by tool + severity. A scan without a result in this build (failed, skipped, unreadable)
    /// emits its <c>status</c> and no findings; files that fail to parse also log a stderr warning.
    /// </summary>
    /// <remarks>
    /// Override <see cref="SecurityMetricsToolTagForRoslynSarif"/> /
    /// <see cref="SecurityMetricsProducerTagForSbom"/> if the adopter has substituted
    /// the upstream tool (e.g. swapped CycloneDX → Syft on the Sbom target — set
    /// <see cref="SecurityMetricsProducerTagForSbom"/> to <c>"syft"</c>).
    /// </remarks>
    protected virtual Target SecurityMetrics => _ => _
        .Description("Emit tamp.security.sbom.components_count + tamp.security.scan.findings_count OTel metrics from the produced SBOM + SARIF files.")
        .DependsOn(nameof(SecurityCollect))
        // #151 publish stage: see SecurityPush.
        .AssuredAfterFailure()
        .Executes(() =>
        {
            // Read the whole expected set, then emit. Reading through SecurityPipelineMetrics'
            // readers is what makes an absent scan emit status="not_run" instead of emitting
            // nothing at all, which is indistinguishable from a clean scan.
            var evidence = ReadSecurityEvidence();

            if (evidence.Sbom is { } sbom) SecurityPipelineMetrics.Emit(sbom);
            foreach (var scan in evidence.Scans) SecurityPipelineMetrics.Emit(scan);

            Console.WriteLine("[security] evidence:");
            Console.WriteLine(evidence.ToString());
        });

    /// <summary>
    /// The scan outputs this pipeline expects to exist, and the tool tag each is reported under.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This list is what turns "did this scan run?" into an answerable question. A scanner that was
    /// never wired and a scanner that crashed are otherwise both simply absent, and no consumer can
    /// tell them apart.
    /// </para>
    /// <para>
    /// <b>An adopter who deliberately drops a scanner should remove it here</b> — that is an explicit
    /// statement that the surface is not covered, rather than a silent gap that the gate will report
    /// as missing evidence. Likewise, an adopter who adds a scanner should add it, or its findings
    /// will never reach the metrics or the gate. Set <see cref="SecurityScanSource.ProducedBy"/> on it to
    /// the target that runs the scanner; without that, a failed scan that left a readable file cannot
    /// be told from a good one. The pipeline's own output paths do not need it.
    /// </para>
    /// <para>
    /// The merged <c>sast.sarif</c> is deliberately absent: it is derived from the OpenGrep and
    /// Roslyn outputs, which are both here, and counting it too would double every SAST finding.
    /// </para>
    /// </remarks>
    protected virtual IReadOnlyList<SecurityScanSource> SecurityExpectedScans =>
    [
        OpenGrepScan,
        RoslynScan,
        CveScan,
        TrivyScan,
    ];

    private SecurityScanSource OpenGrepScan => new("opengrep", SecuritySarifOpenGrepFile) { ProducedBy = nameof(SecurityScanOpenGrep) };
    private SecurityScanSource RoslynScan => new(SecurityMetricsToolTagForRoslynSarif, SecuritySarifRoslynDir, IsDirectory: true) { ProducedBy = nameof(SecurityScanRoslyn) };
    private SecurityScanSource CveScan => new("osvscanner", SecuritySarifCveFile) { ProducedBy = nameof(SecurityScanCveSbom) };
    private SecurityScanSource TrivyScan => new("trivy", SecuritySarifTrivyFile) { ProducedBy = nameof(SecurityScanTrivy) };

    /// <summary>The adopter's own entry for this output, or null when the scan is not expected.</summary>
    private SecurityScanSource? ExpectedEntry(SecurityScanSource source) =>
        SecurityExpectedScans.FirstOrDefault(s => s.Path.Value == source.Path.Value);

    private bool IsExpectedScan(SecurityScanSource source) => ExpectedEntry(source) is not null;

    /// <summary>
    /// The target that writes a scan's output: what the adopter's entry says, else the pipeline target
    /// that owns the path (entries written before <see cref="SecurityScanSource.ProducedBy"/> existed).
    /// </summary>
    private string? ProducerOf(SecurityScanSource source) =>
        ExpectedEntry(source)?.ProducedBy
        ?? source.ProducedBy
        ?? new[] { OpenGrepScan, RoslynScan, CveScan, TrivyScan }.FirstOrDefault(s => s.Path.Value == source.Path.Value)?.ProducedBy;

    /// <summary>One scan's evidence: its output file, but only when this build's scan produced it.</summary>
    private SecurityScanReport ReadScanEvidence(SecurityScanSource source) =>
        (EvidenceProvenance.WhyNoResult(ProducerOf(source), source.Path, source.IsDirectory) ?? WhyOpenGrepDidNotRun(source)) is { } none
            ? new SecurityScanReport { Tool = source.Tool, Status = none.Status, Path = source.Path.Value, Detail = none.Detail }
            : SecurityPipelineMetrics.ReadScan(source);

    private (SecurityEvidenceStatus Status, string Detail)? WhyOpenGrepDidNotRun(SecurityScanSource source) =>
        _openGrepNotRun is { } reason && source.Path.Value == SecuritySarifOpenGrepFile.Value ? (SecurityEvidenceStatus.NotRun, reason) : null;

    /// <summary>The SBOM's evidence, by the same rule as <see cref="ReadScanEvidence"/>.</summary>
    private SecuritySbomReport ReadSbomEvidence() =>
        EvidenceProvenance.WhyNoResult(nameof(Sbom), SecuritySbomFile) is { } none
            ? new SecuritySbomReport { Producer = SecurityMetricsProducerTagForSbom, Status = none.Status, Path = SecuritySbomFile.Value, Detail = none.Detail }
            : SecurityPipelineMetrics.ReadBom(SecuritySbomFile, SecurityMetricsProducerTagForSbom);

    private bool MayMerge(SecurityScanSource source)
    {
        if (EvidenceProvenance.WhyNoResult(ProducerOf(source), source.Path, source.IsDirectory) is not { } none) return true;
        Console.WriteLine($"[security] {source.Tool} left out of the SAST merge: {none.Detail}");
        return false;
    }

    /// <summary>
    /// Delete a tool's output before the tool runs, so that a file found afterwards is this build's.
    /// Does nothing outside a run: a dry run evaluates target bodies and must not delete anything.
    /// </summary>
    private static void ClearOutput(AbsolutePath file)
    {
        if (BuildRun.IsActive && File.Exists(file.Value)) File.Delete(file.Value);
    }

    /// <summary>
    /// Read every expected scan plus the SBOM, and fold in the publication outcomes recorded by
    /// <see cref="SecurityPush"/>. Pure: no metrics are emitted and nothing is written.
    /// </summary>
    /// <remarks>
    /// Both the metrics target and the gate call this. It re-reads rather than caching, so the gate's
    /// verdict never depends on whether the metrics target happened to run first.
    /// <para>
    /// Inside a build run a file counts only when its target succeeded in that run and the file is not
    /// older than the run. Otherwise the entry is <see cref="SecurityEvidenceStatus.Failed"/> or
    /// <see cref="SecurityEvidenceStatus.NotRun"/> and the file is not read. Outside a run (unit tests)
    /// only the files are known.
    /// </para>
    /// </remarks>
    protected SecurityEvidenceSummary ReadSecurityEvidence() => new()
    {
        Sbom = ReadSbomEvidence(),
        Scans = [.. SecurityExpectedScans.Select(ReadScanEvidence)],
        Publications = ReadPublications(),
    };

    /// <summary>
    /// What <see cref="SecurityPush"/> recorded. If the target failed without recording why (an adopter's override that
    /// threw, a timeout), that failure is an entry of its own, so that it cannot be missed (#288).
    /// </summary>
    private IReadOnlyList<SecurityPublicationReport> ReadPublications() =>
        !_securityPushFailureRecorded
        && BuildRun.OutcomeOf(nameof(SecurityPush)) is { Status: TargetStatus.Failed or TargetStatus.Cancelled } push
            ?
            [
                .. _securityPublications,
                new SecurityPublicationReport
                {
                    Sink = "security-push",
                    Status = SecurityPublicationStatus.Failed,
                    Detail = $"target {nameof(SecurityPush)} {(push.Status == TargetStatus.Failed ? "failed" : "was cancelled")}; the build log says why",
                },
            ]
            : _securityPublications;

    /// <summary>Tool tag emitted for each Roslyn per-(project,TFM) SARIF. Default <c>"roslyn"</c>.</summary>
    protected virtual string SecurityMetricsToolTagForRoslynSarif => "roslyn";

    /// <summary>Producer tag emitted for the SBOM. Default <c>"cyclonedx"</c> (matches the dotnet-CycloneDX path). Override to <c>"syft"</c> when <see cref="Sbom"/> has been swapped to Syft.</summary>
    protected virtual string SecurityMetricsProducerTagForSbom => "cyclonedx";

    /// <summary>
    /// The collect stage, as a named target: every scanner has run and written whatever it produced.
    /// Depending on this rather than on the individual scanners is what lets the publish stage be a
    /// single edge in the graph.
    /// </summary>
    protected virtual Target SecurityCollect => _ => _
        .Description("Collect stage: run every scanner and the SBOM generator to completion. Produces evidence; enforces nothing.")
        .DependsOn(nameof(Sbom), nameof(SecurityScan), nameof(SecurityScanCveSbom), nameof(SecurityScanTrivy))
        // Assured for the same reason as its dependencies: the stage completes so the publish stage
        // downstream is reached even when a scanner failed.
        .AssuredAfterFailure()
        .Executes(() => { });

    /// <summary>
    /// The enforcement stage: read the collected evidence, write the receipt, and apply policy. Runs
    /// <b>after</b> publication, so failing it costs no evidence.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Two separate things happen here, and only the first is built in.
    /// </para>
    /// <para>
    /// <b>Evidence integrity</b> — when <see cref="SecurityRequireReliableEvidence"/> is set (the
    /// default), the gate fails if any expected scan failed, did not run or could not be parsed, if the
    /// SBOM is absent, unreadable or empty, or if a publication was attempted and did not land. This is
    /// not a severity policy: it is the refusal to treat an unknown outcome as a good one, which is
    /// the failure direction a security control must never take.
    /// </para>
    /// <para>
    /// <b>Policy</b> — thresholds belong to the adopter, so there are none here. Override
    /// <see cref="EnforceSecurityPolicy"/> and throw to fail the build on whatever the policy is. The
    /// summary handed to it carries per-scanner counts and <see cref="SecurityEvidenceSummary.FindingsAtOrAbove"/>.
    /// </para>
    /// </remarks>
    protected virtual Target SecurityGate => _ => _
        .Description($"Enforce stage: read the collected evidence, write {nameof(SecurityReceiptFile)}, fail on unreliable evidence, then apply the adopter's policy via EnforceSecurityPolicy.")
        .DependsOn(nameof(SecurityMetrics), nameof(SecurityPush))
        // Assured so the receipt is written and the verdict reported even when a scanner failed
        // upstream — the run where the evidence matters most is the run where something went wrong.
        .AssuredAfterFailure()
        .Executes(() =>
        {
            var evidence = ReadSecurityEvidence();

            SecurityArtifactsDir.CreateDirectory();
            File.WriteAllText(SecurityReceiptFile.Value, evidence.ToJson());
            Console.WriteLine($"[security] receipt → {SecurityReceiptFile.Value}");
            Console.WriteLine(evidence.ToString());
            foreach (var source in SecurityExpectedScans.Where(s => ProducerOf(s) is null))
                Console.WriteLine($"[security] note: {source.Tool} does not say which target runs it, so a failed {source.Tool} scan "
                    + $"that left a readable file looks like a good one. Set {nameof(SecurityScanSource.ProducedBy)} on its {nameof(SecurityExpectedScans)} entry.");

            var problems = evidence.ReliabilityProblems;
            if (problems.Count > 0)
            {
                Console.WriteLine($"[security] {problems.Count} reliability problem(s):");
                foreach (var problem in problems) Console.WriteLine($"  - {problem}");

                if (SecurityRequireReliableEvidence)
                    throw new InvalidOperationException(
                        $"Security evidence is incomplete, so this build has no information about {problems.Count} "
                        + "thing(s) it is supposed to check — which is not the same as having good news. "
                        + $"See {SecurityReceiptFile.Value}. Problems: {string.Join("; ", problems)}. "
                        + $"Set {nameof(SecurityRequireReliableEvidence)} to false to downgrade this to a warning, "
                        + $"or drop the scanner from {nameof(SecurityExpectedScans)} if it is deliberately not run.");

                Console.WriteLine($"[security] {nameof(SecurityRequireReliableEvidence)} is false — continuing with incomplete evidence.");
            }
            else
            {
                Console.WriteLine($"[security] evidence is complete: {evidence.Scans.Count} scan(s) ran, {evidence.TotalFindings} finding(s) total.");
            }

            EnforceSecurityPolicy(evidence);
        });

    /// <summary>
    /// The policy seam. Default implementation does nothing: a severity threshold is the adopter's
    /// decision, not core's.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Throw to fail the build. Because this runs in the enforce stage — after
    /// <see cref="SecurityMetrics"/> and <see cref="SecurityPush"/>, both of which are assured —
    /// failing here costs no evidence: the SBOM is pushed, the SARIFs are uploaded, the metrics are
    /// emitted and the receipt is written before this is called.
    /// </para>
    /// <para>
    /// That ordering is the point. Enforcing by failing a scan target instead would skip publication
    /// in exactly the runs where findings exist, so evidence would arrive reliably only when there
    /// was nothing to report.
    /// </para>
    /// <example>
    /// <code>
    /// protected override void EnforceSecurityPolicy(SecurityEvidenceSummary evidence)
    /// {
    ///     // Only needed with SecurityRequireReliableEvidence off: a scan with no result counts as 0 below.
    ///     if (evidence.FailedScans.Count > 0)
    ///         throw new InvalidOperationException("A security scan failed.");
    ///
    ///     var blocking = evidence.FindingsAtOrAbove("error");
    ///     if (blocking > 0)
    ///         throw new InvalidOperationException($"{blocking} error-level finding(s) exceed policy.");
    /// }
    /// </code>
    /// </example>
    /// </remarks>
    /// <param name="evidence">Everything the collect and publish stages produced.</param>
    protected virtual void EnforceSecurityPolicy(SecurityEvidenceSummary evidence) { }

    /// <summary>
    /// Fail <see cref="SecurityGate"/> when the evidence cannot be relied on — an expected scan that
    /// failed or did not run, an unreadable output, an absent or empty SBOM, or a publication that did not
    /// land. Default <see langword="true"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This is the one behavioural change in #151 that can fail a build that used to pass.</b> A
    /// scanner that is not installed previously produced a skipped target, zero findings and a green
    /// build; it now fails the gate, because a pipeline that silently does not scan a surface is the
    /// bug being fixed.
    /// </para>
    /// <para>
    /// Two honest ways to go green again: install the scanner, or remove it from
    /// <see cref="SecurityExpectedScans"/> to state that the surface is deliberately not covered.
    /// Setting this to <see langword="false"/> is the third, and it keeps the receipt and the
    /// <c>status</c> metrics, so the gap stays visible even though it no longer blocks.
    /// </para>
    /// </remarks>
    protected virtual bool SecurityRequireReliableEvidence => true;

    /// <summary>
    /// Where <see cref="SecurityGate"/> writes the evidence receipt. Default
    /// <c>{SecurityArtifactsDir}/security-receipt.json</c>.
    /// </summary>
    /// <remarks>
    /// A positive artifact recording what ran, what each scanner found, and what could not be
    /// believed. Publish it: a green publishing job is weak evidence that a consumer accepted
    /// anything, because most report ingestion is asynchronous. The receipt is what gives a missing
    /// report a single meaning.
    /// </remarks>
    protected virtual AbsolutePath SecurityReceiptFile => SecurityArtifactsDir / "security-receipt.json";

    /// <summary>Publication outcomes recorded by <see cref="SecurityPush"/> for the gate to read.</summary>
    private readonly List<SecurityPublicationReport> _securityPublications = [];

    /// <summary>True when <see cref="SecurityPush"/> failed and <see cref="_securityPublications"/> says why.</summary>
    private bool _securityPushFailureRecorded;

    /// <summary>Record one publication leg's outcome. Called by <see cref="SecurityPush"/>.</summary>
    protected void RecordSecurityPublication(SecurityPublicationReport report)
    {
        if (report is null) throw new ArgumentNullException(nameof(report));
        Console.WriteLine($"[security] publication — {report}");
        _securityPublications.Add(report);
    }

    /// <summary>
    /// End-to-end security chain, in three ordered stages: <b>collect</b> (every scanner runs),
    /// <b>publish</b> (evidence and metrics go out unconditionally), <b>enforce</b> (the gate reads
    /// the evidence and applies policy).
    /// </summary>
    /// <remarks>
    /// The ordering is the contract. Publication never depends on what the findings say, so evidence
    /// arrives on the runs that matter; enforcement happens last, so failing the build costs nothing
    /// that was already published.
    /// </remarks>
    protected virtual Target Security => _ => _
        .Description("End-to-end security chain in three stages: collect (scanners + SBOM) → publish (metrics + env-gated DT/DD push, unconditional) → enforce (gate reads the evidence and applies policy).")
        .DependsOn(nameof(SecurityCollect), nameof(SecurityMetrics), nameof(SecurityPush), nameof(SecurityGate));
}
