using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Tamp.Sarif;
using Tamp.Sbom;
using Xunit;

namespace Tamp.Security.Pipeline.Tests;

/// <summary>
/// #269: a scan that failed, or never ran, must not become "completed, 0 findings" because there is a
/// readable SARIF on disk. The whole chain runs through the real executor; only the external tools (a
/// process that exits with a chosen code after writing a chosen file) and the two servers are fakes.
/// </summary>
public sealed class FailedScanEvidenceTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "tamp-sec-failed-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly FakeServer _server = new();

    public void Dispose()
    {
        _server.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    // ---- the cases of the issue -------------------------------------------------------------------

    [Fact]
    public void A_Scanner_That_Crashes_After_Writing_An_Empty_Sarif_Is_Failed_And_Not_Pushed()
    {
        var build = new ChainBuild(_root, _server);
        build.Tools["SecurityScanCveSbom"] = (() => WriteSarif(build.CveFile), 127);

        var result = build.Run();

        AssertCveFailed(build, "SecurityScanCveSbom", "exit 127");
        Assert.Equal(127, result.ExitCode);
        Assert.Contains(result.ExecutionRecords, r => r is { Name: "SecurityGate", Status: TargetStatus.Failed });
    }

    [Fact]
    public void A_Sarif_From_An_Earlier_Run_Is_Not_The_Result_Of_A_Scanner_That_Wrote_Nothing()
    {
        var build = new ChainBuild(_root, _server);
        WriteOld(build.CveFile, Finding("CVE-OLD"));
        build.Tools["SecurityScanCveSbom"] = (() => { }, 127);

        build.Run();

        AssertCveFailed(build, "SecurityScanCveSbom", "exit 127");
        Assert.DoesNotContain(_server.Uploads, u => u.Contains("CVE-OLD", StringComparison.Ordinal));
        Assert.False(File.Exists(build.CveFile.Value));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_Scan_That_Was_Skipped_Is_Not_Run_Rather_Than_Failed(bool oldSarifOnDisk)
    {
        var build = new ChainBuild(_root, _server);
        if (oldSarifOnDisk) WriteOld(build.CveFile, Finding("CVE-OLD"));

        build.Run("SecurityScanCveSbom");

        var scan = build.ReceiptScan("osvscanner");
        Assert.Equal("not_run", (string?)scan["status"]);
        Assert.Null(scan["findings"]);
        Assert.DoesNotContain("failed", build.Receipt()["reliabilityProblems"]!.ToJsonString(), StringComparison.Ordinal);
        Assert.Equal(2, _server.Uploads.Count);                       // SAST and Trivy
        Assert.Equal("completed", build.Publication("defectdojo"));   // nothing broke
    }

    [Fact]
    public void A_Scan_The_Build_Does_Not_Expect_Is_Not_A_Problem()
    {
        var build = new ChainBuild(_root, _server) { Expected = b => [.. b.DefaultScans.Where(s => s.Tool != "osvscanner")] };

        var result = build.Run("SecurityScanCveSbom");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(3, build.Receipt()["scans"]!.AsArray().Count);
        Assert.True((bool)build.Receipt()["reliable"]!);
        Assert.DoesNotContain("osvscanner", build.Receipt().ToJsonString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void A_Scan_That_Worked_Is_Counted_And_Pushed(int findings)
    {
        var build = new ChainBuild(_root, _server);
        WriteOld(build.CveFile, Finding("CVE-OLD"));
        var results = Enumerable.Range(0, findings).Select(i => Finding($"CVE-NEW-{i}")).ToArray();
        build.Tools["SecurityScanCveSbom"] = (() => WriteSarif(build.CveFile, results), findings > 0 ? 1 : 0);

        var result = build.Run();

        Assert.Equal(0, result.ExitCode);
        var scan = build.ReceiptScan("osvscanner");
        Assert.Equal("completed", (string?)scan["status"]);
        Assert.Equal(findings, (int)scan["findings"]!);
        Assert.Equal(findings + 2, (int)build.Receipt()["totalFindings"]!);      // plus one from each SAST scanner
        var cve = Assert.Single(_server.Uploads, u => u.Contains("SCA (osv-scanner)", StringComparison.Ordinal));
        Assert.Equal(findings, Regex.Count(cve, "CVE-NEW-"));
        Assert.True(ClosesOldFindings(cve));
        Assert.Equal(3, _server.Uploads.Count);
    }

    // ---- the same for every other output ----------------------------------------------------------

    [Theory]
    [InlineData("SecurityScanTrivy", "trivy", "Secrets+Misconfig")]
    [InlineData("SecurityScanCveSbom", "osvscanner", "SCA (osv-scanner)")]
    public void Every_Separately_Pushed_Scan_Follows_The_Rule(string target, string tool, string title)
    {
        var build = new ChainBuild(_root, _server);
        var write = build.Tools[target].Write;
        build.Tools[target] = (write, 3);

        build.Run();

        Assert.Equal("failed", (string?)build.ReceiptScan(tool)["status"]);
        Assert.DoesNotContain(_server.Uploads, u => u.Contains(title, StringComparison.Ordinal));
        Assert.Equal("incomplete", build.Publication("defectdojo"));
    }

    [Theory]
    [InlineData("SecurityScanOpenGrep", "opengrep", "SAST-ROSLYN")]
    [InlineData("SecurityScanRoslyn", "roslyn", "SAST-OPENGREP")]
    public void A_Partial_Sast_Report_Is_Sent_Without_Closing_The_Missing_Scanners_Findings(string target, string tool, string survivor)
    {
        var build = new ChainBuild(_root, _server);
        build.Tools[target] = (build.Tools[target].Write, 3);

        build.Run();

        Assert.Equal("failed", (string?)build.ReceiptScan(tool)["status"]);
        var sast = Assert.Single(_server.Uploads, u => u.Contains("SAST (OpenGrep + Roslyn)", StringComparison.Ordinal));
        Assert.Contains(survivor, sast, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(sast, "\"ruleId\""));
        Assert.False(ClosesOldFindings(sast));
        Assert.Equal("incomplete", build.Publication("defectdojo"));
    }

    [Fact]
    public void With_Both_Sast_Scanners_Failed_There_Is_No_Merged_Report()
    {
        var build = new ChainBuild(_root, _server);
        WriteOld(build.SastFile, Finding("SAST-OLD"));
        build.Tools["SecurityScanOpenGrep"] = (() => WriteSarif(build.OpenGrepFile), 2);
        build.Tools["SecurityScanRoslyn"] = (() => { }, 1);

        build.Run();

        Assert.False(File.Exists(build.SastFile.Value));
        Assert.DoesNotContain(_server.Uploads, u => u.Contains("SAST (OpenGrep + Roslyn)", StringComparison.Ordinal));
    }

    [Fact]
    public void A_Failed_Sbom_Is_Not_Uploaded_And_Nothing_Is_Scanned_From_It()
    {
        var build = new ChainBuild(_root, _server, dependencyTrack: true);
        SbomWriter.WriteToFile(Bom("old"), build.SbomFile);
        MakeOld(build.SbomFile);
        build.Tools["Sbom"] = (() => { }, 1);

        build.Run();

        Assert.Equal("failed", (string?)build.Receipt()["sbom"]!["status"]);
        Assert.Null(build.Receipt()["sbom"]!["components"]);
        Assert.Equal("failed", (string?)build.ReceiptScan("osvscanner")["status"]);
        Assert.Contains("no SBOM from this build", (string?)build.ReceiptScan("osvscanner")["detail"], StringComparison.Ordinal);
        Assert.Equal("incomplete", build.Publication("dependency-track"));
        Assert.DoesNotContain(_server.Paths, p => p.Contains("/bom", StringComparison.Ordinal));
    }

    [Fact]
    public void When_No_Scan_Has_A_Result_The_Receipt_Has_No_Total()
    {
        var build = new ChainBuild(_root, _server);
        foreach (var target in build.Tools.Keys.Where(t => t != "Sbom").ToList())
            build.Tools[target] = (build.Tools[target].Write, 9);

        build.Run();

        Assert.Null(build.Receipt()["totalFindings"]);
        Assert.Null(build.Receipt()["totalSuppressed"]);
        Assert.Empty(_server.Uploads);
    }

    // ---- a push that fails (#288) ----------------------------------------------------------------------

    [Theory]
    [InlineData(500)]
    [InlineData(401)]
    [InlineData(403)]
    public void A_DefectDojo_That_Refuses_Everything_Is_A_Failed_Publication(int status)
    {
        var build = new ChainBuild(_root, _server);
        _server.Respond = (_, _, authorization) => (status, $"You sent Authorization: {authorization}");

        var result = build.Run();

        var push = AssertPushFailed(build, result, "defectdojo", "failed");
        Assert.Contains($"SAST (DefectDojo api/v2/reimport-scan/ failed with HTTP {status}", push, StringComparison.Ordinal);
        Assert.Contains("CVE (", push, StringComparison.Ordinal);
        Assert.Contains("Trivy (", push, StringComparison.Ordinal);
        Assert.DoesNotContain("You sent", push, StringComparison.Ordinal);
        Assert.Equal(3, _server.Uploads.Count); // one refusal does not stop the others from being tried
        AssertNoCredential(build, result);
    }

    [Fact]
    public void One_Refused_Report_Leaves_The_Publication_Incomplete_And_Says_Which_Arrived()
    {
        var build = new ChainBuild(_root, _server);
        _server.Respond = (_, body, _) => body.Contains("SCA (osv-scanner)", StringComparison.Ordinal) ? (500, "boom") : null;

        var result = build.Run();

        var push = AssertPushFailed(build, result, "defectdojo", "incomplete");
        Assert.StartsWith("2 report(s) reimported into engagement 7: SAST, Trivy; failed: CVE (", push, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("SecurityDdUrl", "defectdojo")]
    [InlineData("SecurityDtUrl", "dependency-track")]
    public void A_Server_That_Cannot_Be_Reached_Is_A_Failed_Publication(string url, string sink)
    {
        var build = new ChainBuild(_root, _server, dependencyTrack: true);
        _server.Respond = DependencyTrack();
        build.Inject(url, UnusedUrl());

        var result = build.Run();

        AssertPushFailed(build, result, sink, "failed");
        Assert.Equal("completed", build.Publication(sink == "defectdojo" ? "dependency-track" : "defectdojo"));
    }

    [Fact]
    public void A_Refused_Sbom_Does_Not_Keep_The_Reports_From_DefectDojo()
    {
        var build = new ChainBuild(_root, _server, dependencyTrack: true);
        _server.Respond = DependencyTrack(upload: (500, "dt-key"));

        var result = build.Run();

        Assert.Contains("SBOM not uploaded: Dependency-Track BOM upload failed with HTTP 500",
            AssertPushFailed(build, result, "dependency-track", "failed"), StringComparison.Ordinal);
        Assert.Equal("completed", build.Publication("defectdojo"));
        Assert.Equal(3, _server.Uploads.Count);
        AssertNoCredential(build, result);
    }

    [Fact]
    public void An_Sbom_That_Arrived_Before_The_Export_Failed_Is_Incomplete()
    {
        var build = new ChainBuild(_root, _server, dependencyTrack: true);
        _server.Respond = DependencyTrack(export: (500, ""));

        var push = AssertPushFailed(build, build.Run(), "dependency-track", "incomplete");

        Assert.Contains("SBOM uploaded (token t-1), but findings were not exported: ", push, StringComparison.Ordinal);
    }

    [Fact]
    public void Both_Sinks_Failing_Are_Both_Recorded_And_Both_In_The_Targets_Reason()
    {
        var build = new ChainBuild(_root, _server, dependencyTrack: true);
        _server.Respond = (_, _, _) => (500, "");

        var result = build.Run();

        AssertPushFailed(build, result, "dependency-track", "failed");
        AssertPushFailed(build, result, "defectdojo", "failed");
    }

    [Fact]
    public void With_Everything_Sent_The_Receipt_Is_Reliable()
    {
        var build = new ChainBuild(_root, _server, dependencyTrack: true);
        _server.Respond = DependencyTrack();

        Assert.Equal(0, build.Run().ExitCode);

        Assert.True((bool)build.Receipt()["reliable"]!);
        Assert.Equal("completed", build.Publication("dependency-track"));
        Assert.Equal("4 report(s) reimported into engagement 7: SAST, CVE, Trivy, Dependency-Track FPF", build.PublicationDetail("defectdojo"));
    }

    [Fact]
    public void A_Url_That_Is_Not_A_Url_Is_A_Failed_Publication()
    {
        var build = new ChainBuild(_root, _server);
        build.Inject("SecurityDdUrl", "not a url");

        AssertPushFailed(build, build.Run(), "defectdojo", "failed");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(0)] // the generator says it worked, but there is no file
    public void Without_An_Sbom_The_Other_Reports_Are_Still_Sent(int exitCode)
    {
        var build = new ChainBuild(_root, _server, dependencyTrack: true);
        build.Tools["Sbom"] = (() => { }, exitCode);

        var result = build.Run();

        Assert.NotEqual(0, result.ExitCode);
        Assert.Equal("incomplete", build.Publication("dependency-track"));
        Assert.False((bool)build.Receipt()["reliable"]!);
        Assert.Contains("SAST, Trivy", build.PublicationDetail("defectdojo"), StringComparison.Ordinal);
    }

    [Fact]
    public void A_Project_Id_That_Is_Not_One_Does_Not_Keep_The_Reports_From_DefectDojo()
    {
        var build = new ChainBuild(_root, _server, dependencyTrack: true);
        build.Inject("SecurityDtProjectUuid", "not-a-uuid");

        AssertPushFailed(build, build.Run(), "dependency-track", "failed");
        Assert.Equal("completed", build.Publication("defectdojo"));
    }

    // ---- what is sent is what the scanner wrote (#252) ------------------------------------------------

    [Fact]
    public void DefectDojo_Gets_The_Cve_And_Trivy_Files_As_They_Are()
    {
        // Members Tamp does not model, an explicit null, and a layout of its own.
        static string Raw(string tool) => $$$"""
            {"version":"2.1.0",   "runs":[{"tool":{"driver":{"name":"{{{tool}}}","rules":[{"id":"R1","help":{"text":"Fix it: é"}}]}},
              "invocations":[{"executionSuccessful":true,"endTimeUtc":"2026-01-02T03:04:05Z"}], "language":null, "results":[{"ruleId":"R1","message":{"text":"m"}}]}]}
            """;
        var build = new ChainBuild(_root, _server);
        build.Tools["SecurityScanCveSbom"] = (() => File.WriteAllText(build.CveFile.Value, Raw("osv")), 1);
        build.Tools["SecurityScanTrivy"] = (() => File.WriteAllText(build.TrivyFile.Value, Raw("trivy")), 0);

        build.Run();

        Assert.Contains(Raw("osv"), _server.Uploads.Single(u => u.Contains("SCA (osv-scanner)", StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.Contains(Raw("trivy"), _server.Uploads.Single(u => u.Contains("Secrets+Misconfig (Trivy)", StringComparison.Ordinal)), StringComparison.Ordinal);
    }

    [Fact]
    public void The_Merged_Sast_Report_Keeps_What_Tamp_Does_Not_Model()
    {
        var build = new ChainBuild(_root, _server);
        build.Tools["SecurityScanOpenGrep"] = (() => File.WriteAllText(build.OpenGrepFile.Value, """
            {"version":"2.1.0","runs":[{"tool":{"driver":{"name":"opengrep","rules":[{"id":"R1","help":{"text":"Use SHA256"}}]}},"results":[{"ruleId":"R1","message":{"text":"m"}}]}]}
            """), 0);

        build.Run();

        Assert.Contains("Use SHA256", _server.Uploads.Single(u => u.Contains("SAST (OpenGrep + Roslyn)", StringComparison.Ordinal)), StringComparison.Ordinal);
    }

    [Fact]
    public void Dependency_Track_Gets_Every_Member_Of_The_Sbom_And_No_State_That_Was_Not_In_It()
    {
        const string sbom = """
            { "bomFormat": "CycloneDX", "specVersion": "1.6", "metadata": { "tools": { "components": [ { "type": "application", "name": "gen" } ] } },
              "components": [ { "type": "library", "name": "pkg", "cpe": "cpe:2.3:a:x:y:1:*:*:*:*:*:*:*", "supplier": { "name": "Acme" } } ],
              "vulnerabilities": [ { "id": "CVE-1", "analysis": { "detail": "under review" } } ] }
            """;
        string? sent = null;
        var answer = DependencyTrack();
        _server.Respond = (path, body, authorization) =>
        {
            if (path.EndsWith("/v1/bom", StringComparison.Ordinal)) sent = Encoding.UTF8.GetString(Convert.FromBase64String((string)JsonNode.Parse(body)!["bom"]!));
            return answer(path, body, authorization);
        };
        var build = new ChainBuild(_root, _server, dependencyTrack: true);
        build.Tools["Sbom"] = (() => File.WriteAllText(build.SbomFile.Value, sbom), 0);

        build.Run();

        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(sbom), JsonNode.Parse(sent!)), sent);
    }

    [Fact]
    public void An_Adopters_Own_Push_That_Throws_Without_Recording_Anything_Is_Still_Seen()
    {
        var build = new ChainBuild(_root, _server) { OwnPush = () => throw new InvalidOperationException("dd-token") };

        var result = build.Run();

        AssertPushFailed(build, result, "security-push", "failed");
        Assert.DoesNotContain("dd-token", build.Receipt().ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Timeout_Says_That_The_Report_May_Have_Arrived()
    {
        using var never = new TcpListener(IPAddress.Loopback, 0);
        never.Start();
        using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(100) };
        var timeout = await Assert.ThrowsAsync<TaskCanceledException>(() => http.GetAsync($"http://127.0.0.1:{((IPEndPoint)never.LocalEndpoint).Port}/"));

        Assert.StartsWith("no answer in time, so the server may or may not have processed it: ",
            PublicationFailure.Reason(timeout, new Secret("dd", "dd-token")), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("X failed with HTTP 400 Bad Request. Body: {\"a\":1}", "X failed with HTTP 400 Bad Request")]
    [InlineData("X failed with HTTP 400 key-1. Body: ", "X failed with HTTP 400 <Secret:k>")]
    [InlineData("The format of value 'key-1\n' is invalid.", "The format of value '<Secret:k>' is invalid")]
    [InlineData("first\r\nsecond", "first")]
    public void The_Reason_Is_One_Line_Without_The_Answer_And_Without_The_Credential(string message, string reason) =>
        Assert.Equal(reason, PublicationFailure.Reason(new HttpRequestException(message), new Secret("k", "key-1\n")));

    [Fact]
    public void The_Build_Log_Keeps_The_Answer_Without_The_Credential() =>
        Assert.Equal("X failed. Body: scan_type is wrong, Token <Secret:k>",
            PublicationFailure.LogText(new HttpRequestException("X failed. Body: scan_type is wrong, Token key-1"), new Secret("k", "key-1")));

    // ---- the directories OpenGrep scans (#271) ---------------------------------------------------------

    [Theory]
    [InlineData("src")]
    [InlineData("src", "tests")]
    [InlineData("src", "tests", "build")]
    public void OpenGrep_Gets_The_Default_Directories_That_Exist(params string[] present)
    {
        var build = new ChainBuild(_root, _server, scanRoot: _root);
        foreach (var dir in present) Directory.CreateDirectory(Path.Combine(_root, dir));

        var result = build.Run();

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(present, build.OpenGrepTargetsPassed);
        Assert.Equal("completed", (string?)build.ReceiptScan("opengrep")["status"]);
    }

    [Fact]
    public void Without_Any_Default_Directory_OpenGrep_Is_Not_Run_And_That_Is_Not_A_Clean_Scan()
    {
        var build = new ChainBuild(_root, _server, scanRoot: _root);
        WriteOld(build.OpenGrepFile, Finding("SAST-OLD"));

        var result = build.Run();

        Assert.Null(build.OpenGrepTargetsPassed);
        var scan = build.ReceiptScan("opengrep");
        Assert.Equal("not_run", (string?)scan["status"]);
        Assert.Null(scan["findings"]);
        Assert.Contains("none of src, tests, build exists", (string?)scan["detail"], StringComparison.Ordinal);
        Assert.False((bool)build.Receipt()["reliable"]!);
        Assert.Contains(result.ExecutionRecords, r => r is { Name: "SecurityGate", Status: TargetStatus.Failed });
        var sast = Assert.Single(_server.Uploads, u => u.Contains("SAST (OpenGrep + Roslyn)", StringComparison.Ordinal));
        Assert.False(ClosesOldFindings(sast));
    }

    [Fact]
    public void A_Missing_Directory_In_The_Adopters_Own_List_Fails_The_Scan_And_Is_Named()
    {
        var build = new ChainBuild(_root, _server, scanRoot: _root) { ScanDirs = ["src", "libs"] };
        Directory.CreateDirectory(Path.Combine(_root, "src"));

        var result = build.Run();

        Assert.NotEqual(0, result.ExitCode);
        Assert.Null(build.OpenGrepTargetsPassed);
        Assert.Equal("failed", (string?)build.ReceiptScan("opengrep")["status"]);
        Assert.Contains("SecurityScanTargetDirectories names libs,", (string?)build.ReceiptScan("opengrep")["detail"], StringComparison.Ordinal);
    }

    [Fact]
    public void The_Adopters_Own_List_Is_Passed_As_Given_And_May_Name_A_File()
    {
        var build = new ChainBuild(_root, _server, scanRoot: _root) { ScanDirs = ["lib", "one.py"] };
        Directory.CreateDirectory(Path.Combine(_root, "lib"));
        File.WriteAllText(Path.Combine(_root, "one.py"), "");

        Assert.Equal(0, build.Run().ExitCode);
        Assert.Equal(["lib", "one.py"], build.OpenGrepTargetsPassed!);
    }

    [Fact]
    public void A_Dry_Run_Does_Not_Fail_On_A_Directory_That_Does_Not_Exist_Yet()
    {
        var build = new ChainBuild(_root, _server, scanRoot: _root) { ScanDirs = ["generated"] };

        Assert.Equal(0, build.Run(ExecutionMode.DryRun).ExitCode);
        Assert.Equal(["generated"], build.OpenGrepTargetsPassed!);
    }

    // ---- adopters: overridden targets, their own entries, their own scans ----------------------------

    [Fact]
    public void An_Entry_Written_Without_ProducedBy_Still_Finds_The_Pipelines_Own_Target()
    {
        var build = new ChainBuild(_root, _server) { Expected = b => [new("osvscanner", b.CveFile)] };
        build.Tools["SecurityScanCveSbom"] = (() => WriteSarif(build.CveFile), 127);

        build.Run();

        AssertCveFailed(build, "SecurityScanCveSbom", "exit 127");
    }

    [Fact]
    public void A_Scan_The_Adopter_Added_Uses_The_Target_It_Names()
    {
        var file = AbsolutePath.Create(Path.Combine(_root, "gitleaks.sarif"));
        var build = new ChainBuild(_root, _server)
        {
            Expected = b => [.. b.DefaultScans, new("gitleaks", file) { ProducedBy = "ScanGitleaks" }],
        };
        build.Extra["ScanGitleaks"] = () => { WriteSarif(file); throw new InvalidOperationException("gitleaks crashed"); };

        build.Run();

        Assert.Equal("failed", (string?)build.ReceiptScan("gitleaks")["status"]);
        Assert.Contains("gitleaks crashed", (string?)build.ReceiptScan("gitleaks")["detail"], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, "not_run")]
    [InlineData(false, "completed")]
    public void Without_A_Named_Target_An_Old_File_Is_Still_Not_This_Builds_Result(bool old, string status)
    {
        var file = AbsolutePath.Create(Path.Combine(_root, "gitleaks.sarif"));
        var build = new ChainBuild(_root, _server) { Expected = b => [.. b.DefaultScans, new("gitleaks", file)] };
        WriteOld(file);
        build.Extra["ScanGitleaks"] = () => { if (!old) WriteSarif(file); };

        build.Run();

        Assert.Equal(status, (string?)build.ReceiptScan("gitleaks")["status"]);
    }

    [Fact]
    public void One_Old_File_In_A_Sarif_Directory_Makes_The_Scan_Not_Run()
    {
        var dir = AbsolutePath.Create(Path.Combine(_root, "custom"));
        var build = new ChainBuild(_root, _server)
        {
            Expected = b => [.. b.DefaultScans, new("custom", dir, IsDirectory: true) { ProducedBy = "ScanCustom" }],
        };
        WriteOld(dir / "a.sarif");
        build.Extra["ScanCustom"] = () => WriteSarif(dir / "b.sarif");

        build.Run();

        var scan = build.ReceiptScan("custom");
        Assert.Equal("not_run", (string?)scan["status"]);
        Assert.Contains("1 of 2", (string?)scan["detail"], StringComparison.Ordinal);
    }

    [Fact]
    public void A_Policy_Can_Tell_A_Failed_Scan_From_Zero_Findings()
    {
        var build = new ChainBuild(_root, _server) { RequireReliable = false };
        build.Tools["SecurityScanCveSbom"] = (() => WriteSarif(build.CveFile), 127);

        build.Run();

        var evidence = build.PolicySaw!;
        Assert.Equal("osvscanner", Assert.Single(evidence.FailedScans).Tool);
        Assert.Equal("trivy", Assert.Single(evidence.Scans, s => s.IsClean).Tool);
        Assert.Contains("osvscanner: FAILED — no result", evidence.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_Dry_Run_Deletes_Nothing()
    {
        var build = new ChainBuild(_root, _server);
        WriteOld(build.CveFile);
        WriteOld(build.RoslynDir / "p.sarif");

        build.Run(ExecutionMode.DryRun);

        Assert.True(File.Exists(build.CveFile.Value));
        Assert.True(File.Exists((build.RoslynDir / "p.sarif").Value));
    }

    // ---- helpers ------------------------------------------------------------------------------------

    /// <summary>The push failed its target, the gate and the receipt; returns what the receipt says about the sink.</summary>
    private static string AssertPushFailed(ChainBuild build, ExecutionResult result, string sink, string status)
    {
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(result.ExecutionRecords, r => r is { Name: "SecurityPush", Status: TargetStatus.Failed });
        Assert.Contains(result.ExecutionRecords, r => r is { Name: "SecurityGate", Status: TargetStatus.Failed });
        Assert.Equal(status, build.Publication(sink));
        Assert.False((bool)build.Receipt()["reliable"]!);
        Assert.Contains(build.Receipt()["reliabilityProblems"]!.AsArray(), p => ((string)p!).StartsWith($"{sink}: {status}", StringComparison.Ordinal));
        Assert.All(build.Receipt()["scans"]!.AsArray(), s => Assert.Equal("completed", (string?)s!["status"])); // the scans are fine
        return build.PublicationDetail(sink)!;
    }

    private static void AssertNoCredential(ChainBuild build, ExecutionResult result)
    {
        foreach (var text in result.ExecutionRecords.Select(r => r.FailureReason ?? "").Append(build.Receipt().ToJsonString()))
        {
            Assert.DoesNotContain("dd-token", text, StringComparison.Ordinal);
            Assert.DoesNotContain("dt-key", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Authorization", text, StringComparison.Ordinal);
        }
    }

    /// <summary>A Dependency-Track that works, except for the steps given; everything else gets the default answer.</summary>
    private static Func<string, string, string?, (int, string)?> DependencyTrack((int, string)? upload = null, (int, string)? export = null) =>
        (path, _, _) =>
            path.EndsWith("/v1/bom", StringComparison.Ordinal) ? upload ?? (200, """{"token":"t-1"}""")
            : path.Contains("/bom/token/", StringComparison.Ordinal) ? (200, """{"processing":false}""")
            : path.Contains("/v1/finding/", StringComparison.Ordinal) ? export ?? (200, "{}")
            : null;

    private static string UnusedUrl()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}/";
    }

    private void AssertCveFailed(ChainBuild build, params string[] detail)
    {
        var scan = build.ReceiptScan("osvscanner");
        Assert.Equal("failed", (string?)scan["status"]);
        Assert.False((bool)scan["reliable"]!);
        Assert.Null(scan["findings"]);
        foreach (var part in detail) Assert.Contains(part, (string?)scan["detail"], StringComparison.Ordinal);
        Assert.False((bool)build.Receipt()["reliable"]!);
        Assert.DoesNotContain(_server.Uploads, u => u.Contains("SCA (osv-scanner)", StringComparison.Ordinal));
    }

    private static bool ClosesOldFindings(string upload) =>
        Regex.Match(upload, @"close_old_findings\W+(true|false)").Groups[1].Value == "true";

    private static SarifResult Finding(string rule) =>
        new() { RuleId = rule, Level = SarifLevel.Warning, Message = new SarifMessage { Text = "finding" } };

    private static CycloneDxBom Bom(string component) =>
        new() { Components = [new CycloneDxComponent { Name = component, Type = "library" }] };

    private static void WriteSarif(AbsolutePath path, params SarifResult[] results)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path.Value)!);
        SarifWriter.WriteToFile(new SarifLog { Runs = [new SarifRun { Tool = new(), Results = results }] }, path);
    }

    private static void WriteOld(AbsolutePath path, params SarifResult[] results)
    {
        WriteSarif(path, results);
        MakeOld(path);
    }

    private static void MakeOld(AbsolutePath path)
    {
        var yesterday = DateTime.UtcNow.AddDays(-1);
        File.SetCreationTimeUtc(path.Value, yesterday);
        File.SetLastWriteTimeUtc(path.Value, yesterday);
    }

    private sealed class ChainBuild : SecurityPipelineBuild
    {
        private readonly AbsolutePath _dir;
        private readonly AbsolutePath? _scanRoot;

        public ChainBuild(string root, FakeServer server, bool dependencyTrack = false, string? scanRoot = null)
        {
            _dir = AbsolutePath.Create(root);
            _scanRoot = scanRoot is null ? null : AbsolutePath.Create(scanRoot);
            Directory.CreateDirectory(root);
            Inject(nameof(SecurityDdUrl), server.Url);
            Inject(nameof(SecurityDdToken), new Secret("dd", "dd-token"));
            Inject(nameof(SecurityDdEngagementId), 7);
            if (dependencyTrack)
            {
                Inject(nameof(SecurityDtUrl), server.Url);
                Inject(nameof(SecurityDtApiKey), new Secret("dt", "dt-key"));
                Inject(nameof(SecurityDtProjectUuid), Guid.NewGuid().ToString());
            }
            Tools = new()
            {
                ["Sbom"] = (() => SbomWriter.WriteToFile(Bom("pkg"), SbomFile), 0),
                ["SecurityScanOpenGrep"] = (() => WriteSarif(OpenGrepFile, Finding("SAST-OPENGREP")), 0),
                ["SecurityScanRoslyn"] = (() => WriteSarif(RoslynDir / "p.net10.0.sarif", Finding("SAST-ROSLYN")), 0),
                ["SecurityScanCveSbom"] = (() => WriteSarif(CveFile), 0),
                ["SecurityScanTrivy"] = (() => WriteSarif(TrivyFile), 0),
            };
        }

        public void Inject(string field, object value) =>
            typeof(SecurityPipelineBuild).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(this, value);

        /// <summary>What each external tool writes, and its exit code.</summary>
        public Dictionary<string, (Action Write, int ExitCode)> Tools { get; }

        /// <summary>Targets the adopter added; they run before the gate.</summary>
        public Dictionary<string, Action> Extra { get; } = [];

        public Func<ChainBuild, IReadOnlyList<SecurityScanSource>>? Expected { get; init; }
        public bool RequireReliable { get; init; } = true;

        /// <summary>An adopter's replacement for the body of <c>SecurityPush</c>, when set.</summary>
        public Action? OwnPush { get; init; }

        protected override Target SecurityPush => OwnPush is null
            ? base.SecurityPush
            : _ => _.DependsOn(nameof(SecurityCollect)).AssuredAfterFailure().Executes(OwnPush);

        /// <summary>An adopter's own list, when set.</summary>
        public string[]? ScanDirs { get; init; }

        /// <summary>What OpenGrep was asked to scan; null when it was not run.</summary>
        public string[]? OpenGrepTargetsPassed { get; private set; }
        public SecurityEvidenceSummary? PolicySaw { get; private set; }

        protected override string SecurityProductName => "Chain";
        protected override string SecuritySolutionPath => "Chain.slnx";
        protected override string[] SbomDependencies => [];
        protected override string[] SecurityScanTargetDirectories => ScanDirs ?? base.SecurityScanTargetDirectories;
        internal override AbsolutePath SecurityScanRoot => _scanRoot ?? base.SecurityScanRoot;
        protected override AbsolutePath SecurityArtifactsDir => _dir;
        protected override bool SecurityRequireReliableEvidence => RequireReliable;
        protected override IReadOnlyList<SecurityScanSource> SecurityExpectedScans => Expected?.Invoke(this) ?? DefaultScans;
        protected override void EnforceSecurityPolicy(SecurityEvidenceSummary evidence) => PolicySaw = evidence;

        public IReadOnlyList<SecurityScanSource> DefaultScans => base.SecurityExpectedScans;
        public AbsolutePath SbomFile => SecuritySbomFile;
        public AbsolutePath OpenGrepFile => SecuritySarifOpenGrepFile;
        public AbsolutePath RoslynDir => SecuritySarifRoslynDir;
        public AbsolutePath SastFile => SecuritySarifSastFile;
        public AbsolutePath CveFile => SecuritySarifCveFile;
        public AbsolutePath TrivyFile => SecuritySarifTrivyFile;

        public JsonNode Receipt() => JsonNode.Parse(File.ReadAllText(SecurityReceiptFile.Value))!;
        public JsonNode ReceiptScan(string tool) => Receipt()["scans"]!.AsArray().Single(s => (string?)s!["tool"] == tool)!;
        public string? Publication(string sink) => (string?)ReceiptPublication(sink)["status"];
        public string? PublicationDetail(string sink) => (string?)ReceiptPublication(sink)["detail"];
        private JsonNode ReceiptPublication(string sink) =>
            Receipt()["publications"]!.AsArray().Single(p => (string?)p!["sink"] == sink)!;

        public ExecutionResult Run(params string[] skip) => Run(ExecutionMode.Run, skip);

        public ExecutionResult Run(ExecutionMode mode, params string[] skip)
        {
            var specs = new Dictionary<string, TargetSpec>();
            foreach (var (name, target) in new (string, Target)[]
            {
                (nameof(Sbom), Sbom), (nameof(SecurityScanOpenGrep), SecurityScanOpenGrep),
                (nameof(SecurityScanRoslyn), SecurityScanRoslyn), (nameof(SecurityScan), SecurityScan),
                (nameof(SecurityScanCveSbom), SecurityScanCveSbom), (nameof(SecurityScanTrivy), SecurityScanTrivy),
                (nameof(SecurityCollect), SecurityCollect), (nameof(SecurityMetrics), SecurityMetrics),
                (nameof(SecurityPush), SecurityPush), (nameof(SecurityGate), SecurityGate), (nameof(Security), Security),
            })
            {
                var definition = new RecordingDef();
                target(definition);
                specs[name] = new TargetSpec
                {
                    Name = name,
                    Dependencies = [.. definition.RecordedDependencies, .. Extra.Keys.Where(_ => name == nameof(SecurityMetrics))],
                    AssuredAfterFailure = definition.RecordedAssuredAfterFailure,
                    // A dry run evaluates plan factories only, never the bodies that are plain code.
                    PlanFactories = mode == ExecutionMode.Run || Tools.ContainsKey(name)
                        ? [() => [.. definition.RunExecutes().Select(plan => Fake(name, plan, mode))]]
                        : [],
                };
            }
            foreach (var (name, body) in Extra)
                specs[name] = new TargetSpec { Name = name, AssuredAfterFailure = true, Actions = [body], PlanFactories = [] };

            return new Executor(new TargetGraph(specs), mode, output: TextWriter.Null, skippedByUser: skip.ToHashSet())
                .Run(nameof(Security));
        }

        private CommandPlan Fake(string target, CommandPlan plan, ExecutionMode mode)
        {
            var (write, exitCode) = Tools[target];
            if (target == nameof(SecurityScanOpenGrep)) OpenGrepTargetsPassed = [.. plan.Arguments.SkipWhile(a => a != "--quiet").Skip(1)];
            if (mode == ExecutionMode.Run) write();
            return OperatingSystem.IsWindows()
                ? plan with { Executable = "cmd.exe", Arguments = ["/c", $"exit {exitCode}"] }
                : plan with { Executable = "/bin/sh", Arguments = ["-c", $"exit {exitCode}"] };
        }
    }

    /// <summary>Stands in for DefectDojo and Dependency-Track: records what it is sent.</summary>
    private sealed class FakeServer : IDisposable
    {
        private readonly HttpListener _listener = new();

        public FakeServer()
        {
            using (var probe = new TcpListener(IPAddress.Loopback, 0))
            {
                probe.Start();
                Url = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}/";
            }
            _listener.Prefixes.Add(Url);
            _listener.Start();
            _ = Task.Run(Serve);
        }

        public string Url { get; }
        public List<string> Paths { get; } = [];
        public List<string> Uploads { get; } = [];

        /// <summary>The answer to a request, from its path, body and Authorization header; null for the default.</summary>
        public Func<string, string, string?, (int Status, string Body)?> Respond { get; set; } = (_, _, _) => null;

        private async Task Serve()
        {
            try
            {
                while (true)
                {
                    var context = await _listener.GetContextAsync();
                    using var reader = new StreamReader(context.Request.InputStream);
                    var body = await reader.ReadToEndAsync();
                    Paths.Add(context.Request.Url!.AbsolutePath);
                    if (context.Request.Url.AbsolutePath.Contains("import-scan", StringComparison.Ordinal)) Uploads.Add(body);
                    var (status, answer) = Respond(context.Request.Url.AbsolutePath, body, context.Request.Headers["Authorization"]) ?? (200, """{"test_id":1}""");
                    context.Response.StatusCode = status;
                    context.Response.ContentType = "application/json";
                    context.Response.OutputStream.Write(Encoding.UTF8.GetBytes(answer));
                    context.Response.Close();
                }
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { /* disposed */ }
        }

        public void Dispose() => _listener.Close();
    }
}
