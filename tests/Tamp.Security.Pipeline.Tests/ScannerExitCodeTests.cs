using Tamp.Sarif;
using Tamp.Security.Pipeline;
using Xunit;

namespace Tamp.Security.Pipeline.Tests;

/// <summary>
/// #250: a scanner that finds something is not a scanner that failed. osv-scanner exits 1 on
/// findings, and that used to fail the build before the adopter's policy had a say. Any other
/// non-zero code still means there is no scan, and must still fail the target.
/// </summary>
/// <remarks>
/// Each test takes the plan the real target returns and runs it through the real executor, with only
/// the executable swapped for a shell that exits with the code under test.
/// </remarks>
public sealed class ScannerExitCodeTests : IDisposable
{
    private readonly string _tempRoot =
        Path.Combine(Path.GetTempPath(), "tamp-sec-exit-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { /* best-effort */ }
    }

    private sealed class ScanBuild(string root) : SecurityPipelineBuild
    {
        protected override string SecurityProductName => "ExitCodes";
        protected override string SecuritySolutionPath => "ExitCodes.slnx";
        protected override AbsolutePath SecurityArtifactsDir => AbsolutePath.Create(root);

        public AbsolutePath SbomFile => SecuritySbomFile;
        public AbsolutePath CveFile => SecuritySarifCveFile;
        public SecurityScanReport CveScan() => ReadSecurityEvidence().Scans.Single(s => s.Tool == "osvscanner");

        public CommandPlan PlanOf(string target)
        {
            var definition = new RecordingDef();
            (target switch
            {
                nameof(SecurityScanCveSbom) => SecurityScanCveSbom,
                nameof(SecurityScanOpenGrep) => SecurityScanOpenGrep,
                nameof(SecurityScanRoslyn) => SecurityScanRoslyn,
                nameof(SecurityScanTrivy) => SecurityScanTrivy,
                nameof(Sbom) => Sbom,
                _ => throw new ArgumentOutOfRangeException(nameof(target)),
            })(definition);
            return Assert.Single(definition.RunExecutes());
        }
    }

    private static ExecutionResult RunWithExitCode(string target, CommandPlan plan, int exitCode)
    {
        var faked = OperatingSystem.IsWindows()
            ? plan with { Executable = "cmd.exe", Arguments = ["/c", $"exit {exitCode}"] }
            : plan with { Executable = "/bin/sh", Arguments = ["-c", $"exit {exitCode}"] };
        var spec = new TargetSpec { Name = target, PlanFactories = [() => [faked]] };
        var graph = new TargetGraph(new Dictionary<string, TargetSpec> { [target] = spec });
        return new Executor(graph, output: TextWriter.Null).Run(target);
    }

    [Fact]
    public void Osv_Scanner_Finding_Vulnerabilities_Leaves_The_Target_Succeeded_And_The_Scan_Completed()
    {
        var build = new ScanBuild(_tempRoot);
        var plan = build.PlanOf("SecurityScanCveSbom");
        SarifWriter.WriteToFile(new SarifLog
        {
            Runs =
            [
                new SarifRun
                {
                    Tool = new(),
                    Results = [new() { RuleId = "CVE-1", Level = SarifLevel.Warning, Message = new SarifMessage { Text = "vulnerable" } }],
                },
            ],
        }, build.CveFile);

        Assert.Equal(0, RunWithExitCode("SecurityScanCveSbom", plan, 1).ExitCode);

        var scan = build.CveScan();
        Assert.Equal(SecurityEvidenceStatus.Completed, scan.Status);
        Assert.Equal(1, scan.Findings);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(127)] // general error: bad arguments, unreadable SBOM, no network
    [InlineData(128)] // no packages found
    [InlineData(129)] // the OSV API failed
    [InlineData(130)] // invalid config file
    public void Osv_Scanner_Failing_To_Scan_Still_Fails_The_Target(int exitCode)
    {
        var plan = new ScanBuild(_tempRoot).PlanOf("SecurityScanCveSbom");

        Assert.Equal(exitCode, RunWithExitCode("SecurityScanCveSbom", plan, exitCode).ExitCode);
    }

    /// <summary>
    /// These exit 0 with findings, given the arguments the pipeline passes; for them 1 is a failure.
    /// If one starts passing a "fail on findings" flag, its accepted codes have to change with it.
    /// </summary>
    [Theory]
    [InlineData("SecurityScanOpenGrep", "--error")]
    [InlineData("SecurityScanTrivy", "--exit-code")]
    [InlineData("SecurityScanRoslyn", null)]
    [InlineData("Sbom", null)]
    public void The_Other_Tools_Accept_Only_Zero_And_Are_Not_Asked_To_Fail_On_Findings(string target, string? failOnFindingsFlag)
    {
        var plan = new ScanBuild(_tempRoot).PlanOf(target);

        if (failOnFindingsFlag is not null)
            Assert.DoesNotContain(plan.Arguments, a => a.StartsWith(failOnFindingsFlag, StringComparison.Ordinal));
        Assert.Equal(1, RunWithExitCode(target, plan, 1).ExitCode);
    }

    [Fact]
    public void The_Sbom_Reaches_Osv_Scanner_Through_Lockfile_Not_The_Deprecated_Flag()
    {
        var build = new ScanBuild(_tempRoot);
        var args = build.PlanOf("SecurityScanCveSbom").Arguments.ToList();

        Assert.DoesNotContain("--sbom", args);
        Assert.Equal($":{build.SbomFile.Value}", args[args.IndexOf("--lockfile") + 1]);
    }
}
