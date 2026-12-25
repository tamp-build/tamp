using System.Text.Json;
using System.Text.Json.Serialization;
using Tamp.Cli.Mcp;
using Tamp.Migrate;
using Tamp.Migrate.Verify;
using Xunit;

namespace Tamp.Cli.Tests;

/// <summary>
/// The two migration tools of <c>tamp mcp</c> (tamp-build/tamp#199), <c>compile_diagnostics</c> and
/// <c>migration_status</c>, with fakes where a process would start: <see cref="IMigrateInvoker"/> for
/// <c>tamp migrate nuke --dry-run --verify</c> and <see cref="IBuildInvoker"/> for the build project. No
/// <c>dotnet build</c>, no network.
/// <para>
/// The builds are the migrate corpus (<c>tests/corpus/migrate</c>): the migrated source, the report the
/// migration wrote and the catalog the migrated build prints. Tamp.Cli cannot produce those (it references
/// neither Tamp.Migrate nor Roslyn); <c>MigrateCorpusTests</c> in Tamp.Migrate.Tests produces them again on
/// every run and fails when the checked-in copies differ.
/// </para>
/// </summary>
public sealed class McpMigrationToolsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("tamp-mcp-migration-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the OS temp directory */ }
    }

    // ================================================================== migration_status: graph parity

    [Fact]
    public void Parity_Is_Empty_For_A_Corpus_Build_Whose_Graph_Converted_Exactly()
    {
        var build = Corpus("exact");
        var tools = Tools(build);

        var status = Parse(tools.MigrationStatus());

        var parity = status.GetProperty("parity");
        Assert.Equal("match", parity.GetProperty("status").GetString());
        Assert.Empty(parity.GetProperty("differences").EnumerateArray());
        Assert.Empty(parity.GetProperty("caveats").EnumerateArray());
        Assert.Equal((7, 7), (parity.GetProperty("nukeTargets").GetInt32(), parity.GetProperty("tampTargets").GetInt32()));
        Assert.False(parity.TryGetProperty("reason", out _));
        Assert.False(parity.TryGetProperty("nukeDefaultTargets", out _));
        // Tamp's graph is the catalog list_targets returns.
        Assert.Equal(["--list", "--all", "--format", "json"], Assert.Single(build.Calls));
    }

    [Fact]
    public void Parity_Names_The_Target_For_A_Corpus_Build_Whose_Graph_Did_Not()
    {
        var tools = Tools(Corpus("drifted"));

        var parity = Parse(tools.MigrationStatus()).GetProperty("parity");

        Assert.Equal("different", parity.GetProperty("status").GetString());
        var difference = Assert.Single(parity.GetProperty("differences").EnumerateArray());
        // NUKE's Sign.DependentFor(Pack) is Pack depending on Sign, and the migrated build's Pack does not.
        Assert.Equal("Pack", difference.GetProperty("target").GetString());
        Assert.Equal("edges", difference.GetProperty("kind").GetString());
        var edge = Assert.Single(difference.GetProperty("edges").EnumerateArray());
        Assert.Equal("dependsOn", edge.GetProperty("edge").GetString());
        Assert.Equal(["Sign"], edge.GetProperty("missingInTamp").EnumerateArray().Select(e => e.GetString()));
        Assert.Empty(edge.GetProperty("extraInTamp").EnumerateArray());
        Assert.Equal((4, 4), (parity.GetProperty("nukeTargets").GetInt32(), parity.GetProperty("tampTargets").GetInt32()));
    }

    [Fact]
    public void A_Missing_And_An_Extra_Target_Are_Named_Without_An_Edge_List()
    {
        var build = Corpus("exact");
        // The same catalog with Report renamed: NUKE's Report is gone, Summary is new, and Test triggers the new one.
        build.Catalog = build.Catalog.Replace("\"Report\"", "\"Summary\"", StringComparison.Ordinal);

        var parity = Parse(Tools(build).MigrationStatus()).GetProperty("parity");

        Assert.Equal("different", parity.GetProperty("status").GetString());
        Assert.Equal(
            ["Report: missing-in-tamp", "Summary: extra-in-tamp", "Test: edges"],
            parity.GetProperty("differences").EnumerateArray().Select(d => $"{d.GetProperty("target").GetString()}: {d.GetProperty("kind").GetString()}"));
        Assert.False(parity.GetProperty("differences")[0].TryGetProperty("edges", out _));
        var triggers = Assert.Single(parity.GetProperty("differences")[2].GetProperty("edges").EnumerateArray());
        Assert.Equal("triggers", triggers.GetProperty("edge").GetString());
        Assert.Equal(["Report"], triggers.GetProperty("missingInTamp").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["Summary"], triggers.GetProperty("extraInTamp").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public void Nothing_The_Build_Printed_Around_Its_Catalog_Is_Passed_On()
    {
        var build = Corpus("exact");
        build.Catalog = "::add-mask::hunter2-the-secret\nwarning: restoring\n" + build.Catalog + "\nBuild succeeded.\n";
        build.Stderr = "::add-mask::another-secret\n";

        var text = Tools(build).MigrationStatus();

        Assert.Equal("match", Parse(text).GetProperty("parity").GetProperty("status").GetString());
        Assert.DoesNotContain("hunter2", text, StringComparison.Ordinal);
        Assert.DoesNotContain("another-secret", text, StringComparison.Ordinal);
        Assert.DoesNotContain("add-mask", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Build succeeded", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_Build_That_Does_Not_List_Its_Targets_Yet_Makes_Parity_Unavailable_Not_Different()
    {
        var build = Corpus("drifted");
        build.Exit = 1;
        build.Catalog = "";
        build.Stderr = "Build.cs(12,9): error CS0103: The name 'DotNetToolRestore' does not exist\n::add-mask::s3cr3t\n";

        var text = Tools(build).MigrationStatus();

        var parity = Parse(text).GetProperty("parity");
        Assert.Equal("unavailable", parity.GetProperty("status").GetString());
        Assert.Contains("exit code 1", parity.GetProperty("reason").GetString(), StringComparison.Ordinal);
        Assert.Empty(parity.GetProperty("differences").EnumerateArray());
        Assert.Equal(4, parity.GetProperty("nukeTargets").GetInt32());
        Assert.False(parity.TryGetProperty("tampTargets", out _));
        // The compiler errors are compile_diagnostics' to report, attributed; the build's raw output is not returned.
        Assert.DoesNotContain("s3cr3t", text, StringComparison.Ordinal);
        Assert.DoesNotContain("CS0103", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Without_A_Report_There_Is_No_Nuke_Graph_To_Compare_And_The_Build_Is_Not_Run()
    {
        var build = Corpus("exact");
        File.Delete(Path.Combine(_root, "tamp-migration.json"));

        var status = Parse(Tools(build).MigrationStatus());

        Assert.False(status.GetProperty("report").GetProperty("exists").GetBoolean());
        Assert.False(status.GetProperty("report").TryGetProperty("writtenAt", out _));
        Assert.Equal("unavailable", status.GetProperty("parity").GetProperty("status").GetString());
        Assert.Contains("no tamp-migration.json", status.GetProperty("parity").GetProperty("reason").GetString(), StringComparison.Ordinal);
        Assert.Equal("none", status.GetProperty("verify").GetProperty("status").GetString());
        Assert.Empty(build.Calls);
        // The markers are in the source, not in the report: they are still counted.
        Assert.Equal(2, status.GetProperty("markers").GetProperty("count").GetInt32());
    }

    /// <summary>The build was not started: the reason is the guard's (<see cref="BuildGuardTests"/>), and it is passed on.</summary>
    [Fact]
    public void A_Build_That_Was_Not_Run_Makes_Parity_Unavailable_With_The_Reason()
    {
        var build = Corpus("exact");
        build.Exit = BuildProjectInvoker.NotRun;
        build.Stderr = "_build.csproj could not be shown to be a Tamp build, so it was not run: x.";

        var parity = Parse(Tools(build).MigrationStatus()).GetProperty("parity");

        Assert.Equal("unavailable", parity.GetProperty("status").GetString());
        Assert.EndsWith(build.Stderr, parity.GetProperty("reason").GetString(), StringComparison.Ordinal);
        Assert.Equal(7, parity.GetProperty("nukeTargets").GetInt32());
        Assert.False(parity.TryGetProperty("tampTargets", out _));
    }

    /// <summary>No difference found is not "nothing was lost" when part of the NUKE graph could not be read.</summary>
    [Theory]
    [InlineData("\"unresolved\":[\".DependsOn(Names)\"]", ",\"gaps\":[]", ".DependsOn(Names)")]
    [InlineData("\"line\":3", ",\"gaps\":[],\"inheritedFrom\":[\"ICompile\"]", "MISSING in Tamp is therefore not detected")]
    [InlineData("\"line\":3", ",\"gaps\":[\"build/Build.cs:9 is conditional.\"]", "build/Build.cs:9 is conditional.")]
    // A graph from a version that did not say what it missed, or one with something in it this version doesn't know.
    [InlineData("\"line\":3", "", "not known")]
    [InlineData("\"line\":3", ",\"gaps\":[],\"conditional\":[\"build/Build.cs:9 #if DEBUG\"]", "not known")]
    [InlineData("\"dependsOn\":[7]", ",\"gaps\":[]", "not known")]
    [InlineData("\"finally\":[\"Report\"]", ",\"gaps\":[]", "not known")]
    [InlineData("\"optional\":[{\"edge\":\"dependsOn\",\"target\":\"Restore\"}]", ",\"gaps\":[]", "was a Try* call")]
    public void A_Graph_With_Gaps_Never_Reads_As_A_Plain_Match(string onTarget, string onGraph, string caveat)
    {
        var build = Corpus("exact");
        build.Catalog = """{"defaults":["Pack"],"targets":[{"name":"Pack"}]}""";
        File.WriteAllText(Path.Combine(_root, "tamp-migration.json"), "{\"nukeGraph\":{\"defaultTargets\":[\"Pack\"],\"targets\":[{\"name\":\"Pack\"," + onTarget + "}]" + onGraph + "}}");

        var parity = Parse(Tools(build).MigrationStatus()).GetProperty("parity");

        Assert.Equal("match-with-gaps", parity.GetProperty("status").GetString());
        Assert.Empty(parity.GetProperty("differences").EnumerateArray());
        Assert.Contains(caveat, Assert.Single(parity.GetProperty("caveats").EnumerateArray()).GetString(), StringComparison.Ordinal);
    }

    /// <summary>NUKE's own <c>--help</c> shows the other one, so the difference has to say where it comes from.</summary>
    [Fact]
    public void A_Default_Target_From_The_Parameters_File_Is_Named_With_The_File()
    {
        var build = Corpus("exact");
        build.Catalog = """{"defaults":["Compile"],"targets":[{"name":"Compile"},{"name":"Pack"}]}""";
        File.WriteAllText(Path.Combine(_root, "tamp-migration.json"),
            """{"nukeGraph":{"targets":[{"name":"Compile","line":3},{"name":"Pack","line":4}],"defaultTargets":["Pack"],"defaultTargetsFrom":".nuke/parameters.json","gaps":[]}}""");

        var parity = Parse(Tools(build).MigrationStatus()).GetProperty("parity");

        Assert.Equal(["Pack default-missing-in-tamp", "Compile default-extra-in-tamp"],
            parity.GetProperty("differences").EnumerateArray().Select(d => $"{d.GetProperty("target").GetString()} {d.GetProperty("kind").GetString()}"));
        Assert.Empty(parity.GetProperty("caveats").EnumerateArray());
        Assert.Equal(["Pack"], parity.GetProperty("nukeDefaultTargets").EnumerateArray().Select(t => t.GetString()));
        Assert.Equal(".nuke/parameters.json", parity.GetProperty("nukeDefaultTargetsFrom").GetString());
    }

    [Theory]
    [InlineData("""{"mappingVersion":"0.2","sites":[]}""")] // a report from a Tamp.Migrate that recorded no graph
    [InlineData("""{"nukeGraph":null}""")]
    public void A_Report_Without_A_Nuke_Graph_Says_So_Instead_Of_Reporting_A_Match(string report)
    {
        var build = Corpus("exact");
        File.WriteAllText(Path.Combine(_root, "tamp-migration.json"), report);

        var parity = Parse(Tools(build).MigrationStatus()).GetProperty("parity");

        Assert.Equal("unavailable", parity.GetProperty("status").GetString());
        Assert.Contains("records no NUKE target graph", parity.GetProperty("reason").GetString(), StringComparison.Ordinal);
        Assert.Empty(build.Calls);
    }

    // ================================================================== migration_status: markers

    [Fact]
    public void Markers_Are_Read_From_The_Source_As_It_Is_Now()
    {
        var tools = Tools(Corpus("exact"));

        var markers = Parse(tools.MigrationStatus()).GetProperty("markers");

        Assert.Equal(2, markers.GetProperty("count").GetInt32());
        Assert.False(markers.GetProperty("truncated").GetBoolean());
        Assert.Collection(markers.GetProperty("items").EnumerateArray(),
            m =>
            {
                Assert.Equal(("build/Build.cs", 11, "injection.secret"), (m.GetProperty("file").GetString(), m.GetProperty("line").GetInt32(), m.GetProperty("ruleId").GetString()));
                Assert.StartsWith("The field is now a Secret", m.GetProperty("text").GetString(), StringComparison.Ordinal);
            },
            m =>
            {
                Assert.Equal(("build/_build.csproj", 8, "boilerplate.build-project"), (m.GetProperty("file").GetString(), m.GetProperty("line").GetInt32(), m.GetProperty("ruleId").GetString()));
                // An XML comment in the project: its closing is not part of the text.
                Assert.Equal("Review the rewritten build project.", m.GetProperty("text").GetString());
            });

        // The agent resolves the one in the source: it is gone from the next answer, whatever the report still lists.
        var path = Path.Combine(_root, "build", "Build.cs");
        File.WriteAllLines(path, File.ReadAllLines(path).Where(l => !l.Contains("TAMP-MIGRATE(", StringComparison.Ordinal)));
        Assert.Contains("\"injection.secret\"", File.ReadAllText(Path.Combine(_root, "tamp-migration.json")), StringComparison.Ordinal);

        var after = Parse(tools.MigrationStatus()).GetProperty("markers");
        Assert.Equal(1, after.GetProperty("count").GetInt32());
        Assert.Equal("boilerplate.build-project", Assert.Single(after.GetProperty("byRule").EnumerateArray()).GetProperty("ruleId").GetString());
    }

    /// <summary>
    /// The report has marker lists of its own (sites, and carriedMarkers from an earlier run). They are one run's
    /// view; what an agent is told is what the source says now, whichever way the two differ.
    /// </summary>
    [Fact]
    public void The_Source_Decides_What_Is_Left_Not_The_Marker_Lists_In_The_Report()
    {
        var build = Corpus("exact");
        File.WriteAllText(Path.Combine(_root, "build", "Build.cs"), """
            #if NEVER
            // TAMP-MIGRATE(logging.serilog): only the source has this one.
            #endif
            class Build { }
            """);
        File.WriteAllText(Path.Combine(_root, "tamp-migration.json"),
            """{"sites":[],"carriedMarkers":[{"file":"build/Build.cs","line":9,"ruleId":"boilerplate.entrypoint-default","marker":"resolved since"}]}""");

        var markers = Parse(Tools(build).MigrationStatus()).GetProperty("markers");

        Assert.Equal(["boilerplate.build-project", "logging.serilog"],
            markers.GetProperty("items").EnumerateArray().Select(m => m.GetProperty("ruleId").GetString()).Order(StringComparer.Ordinal));
        Assert.Equal(2, markers.GetProperty("count").GetInt32());
    }

    [Fact]
    public void Markers_Are_Counted_By_Rule_And_The_List_Can_Be_Bounded()
    {
        Corpus("exact");
        var build = Path.Combine(_root, "build");
        File.WriteAllText(Path.Combine(build, "Build.Extra.cs"), """
            partial class Extra
            {
                // TAMP-MIGRATE(logging.serilog): Serilog isn't referenced any more.
                void A() { }
                    // TAMP-MIGRATE(logging.serilog): Serilog isn't referenced any more.
                void B() { } // TAMP-MIGRATE(logging.serilog)
                // TAMP-MIGRATE(target_dsl.unmapped):No direct Tamp equivalent.
                string NotAMarker = "TAMP-MIGRATE(in.a.string): not a comment";
                // TAMP-MIGRATE(not an id): the id has no spaces
                // TAMP-MIGRATE(: no id at all
            }
            """);
        // Build output is not source.
        Directory.CreateDirectory(Path.Combine(build, "obj"));
        File.WriteAllText(Path.Combine(build, "obj", "Generated.cs"), "// TAMP-MIGRATE(in.obj): generated\n");
        Directory.CreateDirectory(Path.Combine(build, "bin", "Debug"));
        File.WriteAllText(Path.Combine(build, "bin", "Debug", "Copied.cs"), "// TAMP-MIGRATE(in.bin): copied\n");
        File.WriteAllText(Path.Combine(build, "notes.md"), "// TAMP-MIGRATE(in.notes): not a build file\n");

        var markers = Parse(Tools(new FakeBuild()).MigrationStatus(maxMarkers: 3)).GetProperty("markers");

        // Every marker is counted, whatever the list is cut to.
        Assert.Equal(6, markers.GetProperty("count").GetInt32());
        Assert.Equal(
            ["logging.serilog=3", "boilerplate.build-project=1", "injection.secret=1", "target_dsl.unmapped=1"],
            markers.GetProperty("byRule").EnumerateArray().Select(r => $"{r.GetProperty("ruleId").GetString()}={r.GetProperty("count").GetInt32()}"));
        Assert.True(markers.GetProperty("truncated").GetBoolean());
        Assert.Equal(
            ["build/Build.Extra.cs:3", "build/Build.Extra.cs:5", "build/Build.Extra.cs:6"],
            markers.GetProperty("items").EnumerateArray().Select(m => $"{m.GetProperty("file").GetString()}:{m.GetProperty("line").GetInt32()}"));
        Assert.Equal("", markers.GetProperty("items")[2].GetProperty("text").GetString());

        var all = Parse(Tools(new FakeBuild()).MigrationStatus()).GetProperty("markers");
        Assert.False(all.GetProperty("truncated").GetBoolean());
        Assert.Equal("No direct Tamp equivalent.", all.GetProperty("items").EnumerateArray().Single(m => m.GetProperty("ruleId").GetString() == "target_dsl.unmapped").GetProperty("text").GetString());
    }

    // ================================================================== migration_status: the last verify result

    private const string Taken = "2026-12-01T10:30:15Z";

    // As the tool records it: the result with the hash of the build it was taken from.
    private VerifyReport OfThisBuild(VerifyReport verify) => verify with { InputsHash = BuildInputs.Hash(_root, "build"), InputsNotHashed = [], TakenAt = Taken };

    private JsonElement VerifyStatusOf(FakeBuild build) => Parse(Tools(build).MigrationStatus()).GetProperty("verify");

    [Fact]
    public void The_Last_Verify_Result_Is_Reported_With_When_It_Was_Taken()
    {
        var build = Corpus("exact");
        WriteReport(VerifyJson(OfThisBuild(TwoFlaggedOneUnflagged())));

        var verify = VerifyStatusOf(build);

        Assert.Equal("unflagged", verify.GetProperty("status").GetString());
        Assert.Equal((1, 3), (verify.GetProperty("unflagged").GetInt32(), verify.GetProperty("errors").GetInt32()));
        Assert.Equal(Taken, verify.GetProperty("takenAt").GetString());
        Assert.Equal("current", verify.GetProperty("freshness").GetString());
        Assert.False(verify.TryGetProperty("note", out _));
    }

    /// <summary>Nothing here changes a file's time in a way that would show: only the content tells.</summary>
    [Theory]
    [InlineData("edited")]
    [InlineData("deleted")]
    [InlineData("props")]
    [InlineData("root-props")]
    [InlineData("global.json")]
    [InlineData(".editorconfig")]
    [InlineData("build/.editorconfig")]
    [InlineData("build/.globalconfig")]
    public void A_Result_Of_A_Build_That_Has_Changed_Since_Is_Stale(string change)
    {
        var build = Corpus("exact");
        var extra = Path.Combine(_root, "build", "Extra.cs");
        File.WriteAllText(extra, "class Extra { }\n");
        WriteReport(VerifyJson(OfThisBuild(VerifyReport.Compiled("build/_build.csproj", []))));
        Assert.Equal("current", VerifyStatusOf(build).GetProperty("freshness").GetString());

        var old = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        string? written = change switch
        {
            "edited" => extra,
            "props" => Path.Combine(_root, "build", "Directory.Build.props"),
            "root-props" => Path.Combine(_root, "Directory.Packages.props"),
            "deleted" => null,
            _ => Path.Combine(_root, change.Replace('/', Path.DirectorySeparatorChar)),
        };
        if (written is null) File.Delete(extra);
        else
        {
            File.WriteAllText(written, "changed\n");
            File.SetLastWriteTimeUtc(written, old);
        }

        var verify = VerifyStatusOf(build);
        Assert.Equal("stale", verify.GetProperty("freshness").GetString());
        Assert.Contains("compile_diagnostics", verify.GetProperty("note").GetString(), StringComparison.Ordinal);
    }

    /// <summary>A clone has new file times everywhere, and may have other line endings.</summary>
    [Fact]
    public void The_Same_Build_In_A_Fresh_Clone_Is_Current_And_A_Changed_One_Is_Not()
    {
        var build = Corpus("exact");
        var source = Path.Combine(_root, "build", "Build.cs");
        File.WriteAllText(source, File.ReadAllText(source).ReplaceLineEndings("\n"));
        WriteReport(VerifyJson(OfThisBuild(VerifyReport.Compiled("build/_build.csproj", []))));

        File.WriteAllText(source, File.ReadAllText(source).ReplaceLineEndings("\r\n"));
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)) File.SetLastWriteTimeUtc(file, DateTime.UtcNow);
        Assert.Equal("current", VerifyStatusOf(build).GetProperty("freshness").GetString());

        File.AppendAllText(source, "// broken since\n");
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)) File.SetLastWriteTimeUtc(file, DateTime.UtcNow);
        Assert.Equal("stale", VerifyStatusOf(build).GetProperty("freshness").GetString());
    }

    [Fact]
    public void A_Result_Without_A_Hash_Is_Never_Called_Current()
    {
        var build = Corpus("exact");
        WriteReport(VerifyJson(VerifyReport.Compiled("build/_build.csproj", [])));

        var verify = VerifyStatusOf(build);

        Assert.Equal("unknown", verify.GetProperty("freshness").GetString());
        Assert.Contains("Run compile_diagnostics again", verify.GetProperty("note").GetString(), StringComparison.Ordinal);
    }

    /// <summary>The hash is the same, and says nothing about a file it does not cover: "current" would be a guess.</summary>
    [Fact]
    public void A_Result_Of_A_Build_That_Reads_Files_Outside_The_Hash_Is_Never_Called_Current()
    {
        var build = Corpus("exact");
        WriteReport(VerifyJson(OfThisBuild(VerifyReport.Compiled("build/_build.csproj", [])) with { InputsNotHashed = ["shared/Helpers.cs"] }));

        var verify = VerifyStatusOf(build);
        Assert.Equal("unknown", verify.GetProperty("freshness").GetString());
        Assert.Contains("shared/Helpers.cs", verify.GetProperty("note").GetString(), StringComparison.Ordinal);

        WriteReport(VerifyJson(OfThisBuild(VerifyReport.Compiled("build/_build.csproj", [])) with { InputsNotHashed = null }));
        Assert.Equal("unknown", VerifyStatusOf(build).GetProperty("freshness").GetString());
    }

    // ================================================================== a report that can't be read

    /// <summary>The file is there and may hold the only NUKE graph: "no report" would invite an agent to make a new one.</summary>
    [Theory]
    [InlineData("<<<<<<< HEAD\n{}\n", "not valid JSON")]
    [InlineData("[]", "not a migration report")]
    [InlineData("""{"nukeGraph":{"targets":[{"name":"\ud800"}]}}""", "not valid Unicode")]
    public void A_Damaged_Report_Is_Said_To_Be_Damaged_Not_Missing(string content, string problem)
    {
        var build = Corpus("exact");
        File.WriteAllText(Path.Combine(_root, "tamp-migration.json"), content);

        var status = Parse(Tools(build).MigrationStatus());

        Assert.True(status.GetProperty("report").GetProperty("exists").GetBoolean());
        Assert.Contains(problem, status.GetProperty("report").GetProperty("problem").GetString(), StringComparison.Ordinal);
        Assert.Equal("unreadable", status.GetProperty("verify").GetProperty("status").GetString());
        Assert.Equal("unavailable", status.GetProperty("parity").GetProperty("status").GetString());
        Assert.Contains("can't be read", status.GetProperty("parity").GetProperty("reason").GetString(), StringComparison.Ordinal);
        Assert.Equal(2, status.GetProperty("markers").GetProperty("count").GetInt32()); // the source still answers
        Assert.Empty(build.Calls);
    }

    [Fact]
    public void A_Locked_Report_Is_Not_A_Missing_One()
    {
        var build = Corpus("exact");
        // An exclusive handle: enforced on Windows, and advisory but honoured by .NET elsewhere.
        using var held = new FileStream(Path.Combine(_root, "tamp-migration.json"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var status = Parse(Tools(build).MigrationStatus());

        Assert.True(status.GetProperty("report").GetProperty("exists").GetBoolean());
        Assert.Contains("locked", status.GetProperty("report").GetProperty("problem").GetString(), StringComparison.Ordinal);
        Assert.Equal("unreadable", status.GetProperty("verify").GetProperty("status").GetString());
    }

    [Fact]
    public void A_Report_With_No_Verify_Result_Says_There_Is_None()
    {
        var verify = Parse(Tools(Corpus("exact")).MigrationStatus()).GetProperty("verify");

        Assert.Equal("none", verify.GetProperty("status").GetString());
        Assert.Contains("no verify result", verify.GetProperty("note").GetString(), StringComparison.Ordinal);
        Assert.False(verify.TryGetProperty("unflagged", out _));
        Assert.False(verify.TryGetProperty("takenAt", out _));
    }

    [Fact]
    public void A_Result_That_Could_Not_Verify_Is_Not_Read_As_Zero_Unflagged()
    {
        var build = Corpus("exact");
        WriteReport(VerifyJson(OfThisBuild(VerifyReport.NotCompiled("build/_build.csproj", ["NU1102: Unable to find package Tamp.Core"]))));

        var verify = Parse(Tools(build).MigrationStatus()).GetProperty("verify");

        Assert.Equal("not-compiled", verify.GetProperty("status").GetString());
        Assert.Equal(0, verify.GetProperty("unflagged").GetInt32());
        Assert.Contains("the unflagged count is not a result", verify.GetProperty("note").GetString(), StringComparison.Ordinal);
    }

    // ================================================================== compile_diagnostics

    [Fact]
    public void It_Runs_The_Dry_Run_Verify_Of_Tamp_Migrate_On_This_Repository()
    {
        Corpus("exact");
        var migrate = new FakeMigrate(this, VerifyReport.Compiled("build/_build.csproj", []));

        var result = Parse(Tools(new FakeBuild(), migrate).CompileDiagnostics());

        // --dry-run: the tool compiles the build as it stands and rewrites no source file.
        Assert.Equal(
            ["nuke", "--dry-run", "--verify", "--verify-timeout", "300", "--root", PhysicalPath.Of(_root), "--build-dir", "build"],
            Assert.Single(migrate.Calls));
        // The compile's own limit, plus room to fetch the tool and write the report.
        Assert.Equal(TimeSpan.FromSeconds(420), migrate.Timeout);
        Assert.Equal("clean", result.GetProperty("status").GetString());
        Assert.Equal("build/_build.csproj", result.GetProperty("project").GetString());
        Assert.True(result.GetProperty("complete").GetBoolean());
        Assert.Equal(0, result.GetProperty("errors").GetInt32());
        Assert.Empty(result.GetProperty("diagnostics").EnumerateArray());
        Assert.False(result.TryGetProperty("notVerified", out _));
        Assert.False(result.TryGetProperty("generatedSources", out _));
    }

    [Theory]
    [InlineData(1, "10")]
    [InlineData(45, "45")]
    [InlineData(99999, "3600")]
    public void The_Time_Limit_Is_Passed_On_Within_Bounds(int asked, string passed)
    {
        Corpus("exact");
        var migrate = new FakeMigrate(this, VerifyReport.Compiled("build/_build.csproj", []));

        Tools(new FakeBuild(), migrate).CompileDiagnostics(timeoutSeconds: asked);

        var call = Assert.Single(migrate.Calls);
        Assert.Equal(passed, call[call.ToList().IndexOf("--verify-timeout") + 1]);
    }

    [Fact]
    public void Unflagged_Errors_Exit_Four_And_Are_A_Result_With_Each_Error_Attributed()
    {
        Corpus("exact");
        var migrate = new FakeMigrate(this, TwoFlaggedOneUnflagged());
        Assert.Equal(MigrateExitCodes.UnflaggedErrors, migrate.Exit);

        var text = Tools(new FakeBuild(), migrate).CompileDiagnostics();

        var result = Parse(text);
        Assert.Equal("unflagged", result.GetProperty("status").GetString());
        Assert.Equal(
            (3, 1, 1, 1),
            (result.GetProperty("errors").GetInt32(), result.GetProperty("underMarker").GetInt32(), result.GetProperty("atDeclaration").GetInt32(), result.GetProperty("unflagged").GetInt32()));
        Assert.Equal((3, false, false), (result.GetProperty("returned").GetInt32(), result.GetProperty("truncated").GetBoolean(), result.GetProperty("unflaggedOnly").GetBoolean()));
        Assert.False(result.TryGetProperty("notVerified", out _));

        var diagnostics = result.GetProperty("diagnostics").EnumerateArray().ToList();
        // The unflagged error first, although it is the last in the file.
        var unflagged = diagnostics[0];
        Assert.Equal("CS0103", unflagged.GetProperty("id").GetString());
        Assert.Equal("The name 'SharedBuildHelpers' does not exist in the current context", unflagged.GetProperty("message").GetString());
        Assert.Equal("build/Build.cs", unflagged.GetProperty("file").GetString());
        Assert.Equal(
            (40, 13, 40, 31),
            (unflagged.GetProperty("line").GetInt32(), unflagged.GetProperty("column").GetInt32(), unflagged.GetProperty("endLine").GetInt32(), unflagged.GetProperty("endColumn").GetInt32()));
        // Written, and null: "no marker accounts for this" is an answer, not a missing field.
        Assert.Equal(JsonValueKind.Null, unflagged.GetProperty("flaggedBy").ValueKind);

        var underMarker = diagnostics[1].GetProperty("flaggedBy");
        Assert.Equal(
            ("marker", "logging.serilog", "build/Build.cs", 19),
            (underMarker.GetProperty("via").GetString(), underMarker.GetProperty("ruleId").GetString(), underMarker.GetProperty("file").GetString(), underMarker.GetProperty("line").GetInt32()));
        var atDeclaration = diagnostics[2].GetProperty("flaggedBy");
        Assert.Equal(("declaration", "injection.git-repository"), (atDeclaration.GetProperty("via").GetString(), atDeclaration.GetProperty("ruleId").GetString()));
    }

    [Fact]
    public void The_Payload_Can_Be_Bounded_By_Count_And_To_The_Unflagged_Errors()
    {
        Corpus("exact");
        var tools = Tools(new FakeBuild(), new FakeMigrate(this, TwoFlaggedOneUnflagged()));

        var two = Parse(tools.CompileDiagnostics(maxDiagnostics: 2));
        Assert.Equal((2, true), (two.GetProperty("returned").GetInt32(), two.GetProperty("truncated").GetBoolean()));
        Assert.Equal(2, two.GetProperty("diagnostics").GetArrayLength());
        // What is cut is an error a marker already accounts for; the counts are still of all three.
        Assert.Equal(JsonValueKind.Null, two.GetProperty("diagnostics")[0].GetProperty("flaggedBy").ValueKind);
        Assert.Equal((3, 1), (two.GetProperty("errors").GetInt32(), two.GetProperty("unflagged").GetInt32()));

        var only = Parse(tools.CompileDiagnostics(unflaggedOnly: true));
        Assert.Equal((1, false, true), (only.GetProperty("returned").GetInt32(), only.GetProperty("truncated").GetBoolean(), only.GetProperty("unflaggedOnly").GetBoolean()));
        Assert.Equal("CS0103", Assert.Single(only.GetProperty("diagnostics").EnumerateArray()).GetProperty("id").GetString());
        Assert.Equal(3, only.GetProperty("errors").GetInt32());

        var counts = Parse(tools.CompileDiagnostics(maxDiagnostics: 0));
        Assert.Empty(counts.GetProperty("diagnostics").EnumerateArray());
        Assert.Equal((0, true, 3), (counts.GetProperty("returned").GetInt32(), counts.GetProperty("truncated").GetBoolean(), counts.GetProperty("errors").GetInt32()));

        // The default is a bound too.
        var many = VerifyReport.Compiled("build/_build.csproj", Enumerable.Range(1, 80).Select(i => new VerifiedError("build/Build.cs", i, 1, i, 2, "CS0103", $"name {i}", null)).ToList());
        var byDefault = Parse(Tools(new FakeBuild(), new FakeMigrate(this, many)).CompileDiagnostics());
        Assert.Equal((80, 50, true), (byDefault.GetProperty("errors").GetInt32(), byDefault.GetProperty("returned").GetInt32(), byDefault.GetProperty("truncated").GetBoolean()));
    }

    [Fact]
    public void Flagged_Only_Exits_Zero_And_Says_Which_Marker_Accounts_For_Each_Error()
    {
        Corpus("exact");
        var flagged = VerifyReport.Compiled("build/_build.csproj",
            [new VerifiedError("build/Build.cs", 20, 9, 20, 12, "CS0103", "The name 'Log' does not exist in the current context", new FlaggedBy(FlaggedVia.BuildProject, "boilerplate.build-project", "build/_build.csproj", 8))]);
        var migrate = new FakeMigrate(this, flagged);
        Assert.Equal(MigrateExitCodes.Success, migrate.Exit);

        var result = Parse(Tools(new FakeBuild(), migrate).CompileDiagnostics());

        Assert.Equal("flagged", result.GetProperty("status").GetString());
        Assert.Equal("build-project", result.GetProperty("diagnostics")[0].GetProperty("flaggedBy").GetProperty("via").GetString());
        Assert.Equal(0, result.GetProperty("unflagged").GetInt32());
    }

    [Fact]
    public void A_Partial_Error_List_Exits_Five_And_Is_Reported_As_Not_Verified()
    {
        Corpus("exact");
        var partial = VerifyReport.Compiled("build/_build.csproj",
            [new VerifiedError("build/Build.cs", 20, 9, 20, 12, "CS1026", ") expected", new FlaggedBy(FlaggedVia.Marker, "logging.serilog", "build/Build.cs", 19))],
            complete: false);
        var migrate = new FakeMigrate(this, partial);
        Assert.Equal(MigrateExitCodes.NotVerified, migrate.Exit);

        var result = Parse(Tools(new FakeBuild(), migrate).CompileDiagnostics());

        Assert.Equal("incomplete", result.GetProperty("status").GetString());
        Assert.False(result.GetProperty("complete").GetBoolean());
        Assert.Contains("This is not a pass", result.GetProperty("notVerified").GetString(), StringComparison.Ordinal);
        Assert.Equal(1, result.GetProperty("diagnostics").GetArrayLength()); // the part that was reported is still returned
    }

    [Fact]
    public void A_Compile_Past_Its_Time_Limit_Is_Not_Verified_In_The_Builds_Own_Words()
    {
        Corpus("exact");
        var timedOut = VerifyReport.NotCompiled("build/_build.csproj", ["dotnet build did not finish within 300 s and was stopped (--verify-timeout <seconds> raises the limit)."]);

        var result = Parse(Tools(new FakeBuild(), new FakeMigrate(this, timedOut)).CompileDiagnostics());

        Assert.Equal("not-compiled", result.GetProperty("status").GetString());
        Assert.False(result.GetProperty("complete").GetBoolean());
        Assert.Contains("no error was counted", result.GetProperty("notVerified").GetString(), StringComparison.Ordinal);
        Assert.Contains("did not finish within 300 s", Assert.Single(result.GetProperty("buildErrors").EnumerateArray()).GetString(), StringComparison.Ordinal);
        Assert.Equal(0, result.GetProperty("errors").GetInt32());
    }

    /// <summary>It compiles and does not start (tamp-build/tamp#281): a result, exit 7, with the exception.</summary>
    [Fact]
    public void A_Build_That_Does_Not_Start_Is_A_Result_With_The_Exception()
    {
        var build = Corpus("exact");
        var verify = VerifyReport.Compiled("build/_build.csproj", [])
            .With(new BuildStart { Outcome = StartOutcome.Failed, ExitCode = 134, ExceptionType = "System.ArgumentException", Message = "Target 'Pack': no" });
        var migrate = new FakeMigrate(this, verify);
        Assert.Equal(7, migrate.Exit);

        var result = Parse(Tools(build, migrate).CompileDiagnostics());

        Assert.Equal(("does-not-start", true, 0), (result.GetProperty("status").GetString(), result.GetProperty("complete").GetBoolean(), result.GetProperty("errors").GetInt32()));
        Assert.Equal("""{"outcome":"failed","exitCode":134,"exceptionType":"System.ArgumentException","message":"Target 'Pack': no"}""", result.GetProperty("start").GetRawText());
        Assert.False(result.TryGetProperty("notVerified", out _));

        WriteReport(VerifyJson(OfThisBuild(verify)));
        var last = VerifyStatusOf(build);
        Assert.Equal("does-not-start", last.GetProperty("status").GetString());
        Assert.Equal("The build compiles, but it does not start: System.ArgumentException: Target 'Pack': no", last.GetProperty("note").GetString());
    }

    /// <summary>#381: a member that this machine can't fill in. It is clean, and both tools say what is open.</summary>
    [Fact]
    public void What_The_Start_Did_Not_Check_Is_Returned()
    {
        var build = Corpus("exact");
        var verify = VerifyReport.Compiled("build/_build.csproj", []).With(new BuildStart { Outcome = StartOutcome.Started, NotChecked = "`Docker` is not here." });

        var result = Parse(Tools(build, new FakeMigrate(this, verify)).CompileDiagnostics());

        Assert.Equal("clean", result.GetProperty("status").GetString());
        Assert.Equal("""{"outcome":"started","notChecked":"`Docker` is not here."}""", result.GetProperty("start").GetRawText());

        WriteReport(VerifyJson(OfThisBuild(verify)));
        Assert.Equal("The build compiles and lists its targets. Not all was checked: `Docker` is not here.", VerifyStatusOf(build).GetProperty("note").GetString());
    }

    [Fact]
    public void A_Build_That_Was_Not_Started_Is_Not_Verified()
    {
        var build = Corpus("exact");
        var verify = VerifyReport.Compiled("build/_build.csproj", []).With(BuildStart.NotVerified("It was stopped."));

        var result = Parse(Tools(build, new FakeMigrate(this, verify)).CompileDiagnostics());

        Assert.Equal("start-not-verified", result.GetProperty("status").GetString());
        Assert.Contains("This is not a pass", result.GetProperty("notVerified").GetString(), StringComparison.Ordinal);
        Assert.Equal("""{"outcome":"not-verified","reason":"It was stopped."}""", result.GetProperty("start").GetRawText());

        WriteReport(VerifyJson(OfThisBuild(verify)));
        Assert.Equal("The build compiles, but it is not known whether it starts: It was stopped.", VerifyStatusOf(build).GetProperty("note").GetString());
    }

    [Fact]
    public void The_Generated_Sources_Caveat_Is_Returned_When_The_Build_Has_Generators()
    {
        Corpus("exact");
        var upperBound = VerifyReport.Compiled("build/_build.csproj",
            [new VerifiedError("build/Build.cs", 3, 1, 3, 9, "CS8795", "Partial method must have an implementation part", null)],
            generatedSources: 2, generatedSourcesIncluded: false);

        var result = Parse(Tools(new FakeBuild(), new FakeMigrate(this, upperBound)).CompileDiagnostics());

        Assert.Equal(2, result.GetProperty("generatedSources").GetInt32());
        Assert.False(result.GetProperty("generatedSourcesIncluded").GetBoolean());

        var included = Parse(Tools(new FakeBuild(), new FakeMigrate(this, upperBound with { GeneratedSourcesIncluded = true })).CompileDiagnostics());
        Assert.True(included.GetProperty("generatedSourcesIncluded").GetBoolean());
    }

    [Fact]
    public void A_Status_This_Version_Does_Not_Know_Is_Not_A_Pass()
    {
        Corpus("exact");
        var later = VerifyReport.Compiled("build/_build.csproj", []) with { Status = "a-status-of-a-later-version" };
        var migrate = new FakeMigrate(this, later);
        Assert.Equal(MigrateExitCodes.NotVerified, migrate.Exit);

        var result = Parse(Tools(new FakeBuild(), migrate).CompileDiagnostics());

        Assert.Equal("a-status-of-a-later-version", result.GetProperty("status").GetString());
        Assert.Contains("treated as not verified", result.GetProperty("notVerified").GetString(), StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ the tool did not produce a result

    [Fact]
    public void When_Tamp_Migrate_Never_Ran_The_Result_On_Disk_Is_Not_Reported_As_This_Runs()
    {
        Corpus("exact");
        // A clean verify result from some earlier run is in the report.
        WriteReport(VerifyJson(VerifyReport.Compiled("build/_build.csproj", [])));
        var migrate = new FakeMigrate(this, report: null)
        {
            Exit = 1, // `dotnet tool execute` itself failed
            Stdout = "tamp-migrate-stdout-sentinel\n",
            Stderr = "error NU1101: Unable to find package Tamp.Migrate in https://hunter2@feed/hunter2\nhunter2\n::add-mask::hunter2\n\n",
        };

        var text = Tools(new FakeBuild(), migrate).CompileDiagnostics();

        var result = Parse(text);
        Assert.Equal("not-run", result.GetProperty("status").GetString());
        Assert.False(result.GetProperty("complete").GetBoolean());
        var why = result.GetProperty("notVerified").GetString()!;
        Assert.Contains("could not be fetched or started", why, StringComparison.Ordinal);
        Assert.Contains($"Tamp.Migrate@{MigrateForwarder.PackageVersion}", why, StringComparison.Ordinal);
        Assert.Contains("NU1101: the package is in none of the configured package sources", why, StringComparison.Ordinal);
        // Which error it was, and none of the text.
        Assert.DoesNotContain("hunter2", text, StringComparison.Ordinal);
        Assert.DoesNotContain("sentinel", text, StringComparison.Ordinal);
        Assert.False(result.TryGetProperty("project", out _));
    }

    [Fact]
    public void A_Run_Stopped_At_Its_Time_Limit_Is_Not_Verified()
    {
        Corpus("exact");
        var migrate = new FakeMigrate(this, report: null) { TimedOut = true };

        var result = Parse(Tools(new FakeBuild(), migrate).CompileDiagnostics(timeoutSeconds: 60));

        Assert.Equal("not-run", result.GetProperty("status").GetString());
        var why = result.GetProperty("notVerified").GetString()!;
        Assert.Contains("did not finish within 60 s", why, StringComparison.Ordinal);
        Assert.Contains("this is not a pass", why, StringComparison.Ordinal);
        Assert.Contains("timeoutSeconds", why, StringComparison.Ordinal);
    }

    /// <summary>#319: the build's list of its targets was cut off, so there is no graph to compare, whatever the part that came says.</summary>
    [Fact]
    public void Parity_Is_Unavailable_When_The_List_Of_Targets_Was_Cut_Off()
    {
        Corpus("exact");
        using var build = new GuardedBuild();
        build.Compile("class Build : Tamp.TampBuild { static int Main(string[] args) => Execute<Build>(args); }", ["Tamp.Core"]);

        var parity = Parse(Tools(build.Invoker(cutOff: "run")).MigrationStatus()).GetProperty("parity");

        Assert.Equal("unavailable", parity.GetProperty("status").GetString());
        Assert.Contains("its output could not be read to the end", parity.GetProperty("reason").GetString(), StringComparison.Ordinal);
    }

    /// <summary>#319: exit code 0 and a clean report, but what the tool printed was not read to the end.</summary>
    [Fact]
    public void A_Run_Whose_Output_Was_Cut_Off_Is_Not_Verified()
    {
        Corpus("exact");
        var migrate = new FakeMigrate(this, VerifyReport.Compiled("build/_build.csproj", [])) { OutputIncomplete = true };

        var result = Parse(Tools(new FakeBuild(), migrate).CompileDiagnostics());

        Assert.Equal("not-run", result.GetProperty("status").GetString());
        var why = result.GetProperty("notVerified").GetString()!;
        Assert.Contains("ended with exit code 0, but its output could not be read to the end", why, StringComparison.Ordinal);
        Assert.Contains("this is not a pass", why, StringComparison.Ordinal);
    }

    [Fact]
    public void A_Run_That_Could_Not_Start_Is_Not_Verified()
    {
        Corpus("exact");
        var migrate = new FakeMigrate(this, report: null) { StartFailure = BuildProjectInvoker.DotnetNotFound };

        var result = Parse(Tools(new FakeBuild(), migrate).CompileDiagnostics());

        Assert.Equal("not-run", result.GetProperty("status").GetString());
        Assert.Contains("couldn't find dotnet", result.GetProperty("notVerified").GetString(), StringComparison.Ordinal);
    }

    /// <summary>The tool started (its banner is there) or died of something: not a missing SDK, and not the build's fault.</summary>
    [Theory]
    [InlineData(1, "tamp-migrate 1.22.0 (preview): assisted, not automatic.\n")]
    [InlineData(-532462766, "")]
    [InlineData(134, "")]
    public void A_Tool_That_Crashed_Is_Said_To_Have_Crashed(int exit, string stdout)
    {
        Corpus("exact");
        var migrate = new FakeMigrate(this, report: null)
        {
            Exit = exit,
            Stdout = stdout,
            Stderr = "Unhandled exception. System.InvalidOperationException: it fell over /home/someone\n   at Tamp.Migrate.Program.Run() in /home/someone/src/Program.cs:line 9\n",
        };

        var result = Parse(Tools(new FakeBuild(), migrate).CompileDiagnostics());

        Assert.Equal("not-run", result.GetProperty("status").GetString());
        var why = result.GetProperty("notVerified").GetString()!;
        Assert.Contains($"crashed (exit code {exit})", why, StringComparison.Ordinal);
        Assert.Contains("Unhandled exception: System.InvalidOperationException", why, StringComparison.Ordinal);
        Assert.DoesNotContain("SDK", why, StringComparison.Ordinal);
        Assert.DoesNotContain("someone", why, StringComparison.Ordinal);
    }

    [Fact]
    public void A_File_Outside_The_Repository_Is_Marked_And_Not_Located()
    {
        Corpus("exact");
        var elsewhere = Path.Combine(Path.GetTempPath(), "someone", "Shared.cs");
        var migrate = new FakeMigrate(this, VerifyReport.Compiled("build/_build.csproj", [new VerifiedError(elsewhere, 1, 1, 1, 2, "CS0103", "x", null)]));

        var text = Tools(new FakeBuild(), migrate).CompileDiagnostics();

        Assert.Equal("(outside the repository)", Parse(text).GetProperty("diagnostics")[0].GetProperty("file").GetString());
        Assert.DoesNotContain("someone", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(MigrateExitCodes.Usage)]
    [InlineData(MigrateExitCodes.DirtyTree)]
    [InlineData(MigrateExitCodes.Report)]
    public void A_Run_The_Tool_Refused_Is_Not_Verified_And_Says_What_The_Tool_Said(int exit)
    {
        Corpus("exact");
        WriteReport(VerifyJson(VerifyReport.Compiled("build/_build.csproj", [])));
        var migrate = new FakeMigrate(this, report: null) { Exit = exit, Stderr = "tamp-migrate: the working tree is not clean.\n  build/hunter2.cs\n" };

        var result = Parse(Tools(new FakeBuild(), migrate).CompileDiagnostics());

        Assert.Equal("not-run", result.GetProperty("status").GetString());
        Assert.Contains($"exit code {exit}", result.GetProperty("notVerified").GetString(), StringComparison.Ordinal);
        Assert.Contains("the working tree is not clean", result.GetProperty("notVerified").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", result.GetProperty("notVerified").GetString(), StringComparison.Ordinal); // only the tool's own messages
    }

    [Fact]
    public void A_Published_Tool_Without_Verify_Is_Said_To_Be_Older_Than_This_One()
    {
        Corpus("exact");
        var migrate = new FakeMigrate(this, report: null) { Exit = MigrateExitCodes.Usage, Stderr = "tamp-migrate: unknown or incomplete option '--verify'.\n" };

        var result = Parse(Tools(new FakeBuild(), migrate).CompileDiagnostics());

        Assert.Equal("not-run", result.GetProperty("status").GetString());
        var why = result.GetProperty("notVerified").GetString()!;
        Assert.Contains($"The published Tamp.Migrate {MigrateForwarder.PackageVersion} that was fetched is older than this tamp ({MigrateForwarder.CliVersion})", why, StringComparison.Ordinal);
    }

    [Fact]
    public void An_Exit_Code_That_Does_Not_Match_The_Report_Means_The_Report_Is_Not_This_Runs()
    {
        Corpus("exact");
        // The report says unflagged (exit 4); the run exited 0 without writing it.
        WriteReport(VerifyJson(TwoFlaggedOneUnflagged()));
        var migrate = new FakeMigrate(this, report: null) { Exit = MigrateExitCodes.Success };

        var result = Parse(Tools(new FakeBuild(), migrate).CompileDiagnostics());

        Assert.Equal("not-run", result.GetProperty("status").GetString());
        Assert.Contains("does not match the verify status 'unflagged'", result.GetProperty("notVerified").GetString(), StringComparison.Ordinal);
        Assert.Empty(result.GetProperty("diagnostics").EnumerateArray());
    }

    [Fact]
    public void A_Run_That_Left_No_Verify_Section_Has_No_Result()
    {
        Corpus("exact"); // the corpus report has no verify section
        var migrate = new FakeMigrate(this, report: null) { Exit = MigrateExitCodes.Success };

        var result = Parse(Tools(new FakeBuild(), migrate).CompileDiagnostics());

        Assert.Equal("not-run", result.GetProperty("status").GetString());
        Assert.Contains("has no verify section", result.GetProperty("notVerified").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Nothing_Tamp_Migrate_Printed_Is_In_A_Result()
    {
        Corpus("exact");
        var migrate = new FakeMigrate(this, TwoFlaggedOneUnflagged())
        {
            Stdout = "tamp-migrate 1.22.0 (preview): stdout-sentinel\n::add-mask::hunter2\n",
            Stderr = "  unflagged: stderr-sentinel\n",
        };

        var text = Tools(new FakeBuild(), migrate).CompileDiagnostics();

        Assert.Equal("unflagged", Parse(text).GetProperty("status").GetString());
        Assert.DoesNotContain("sentinel", text, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", text, StringComparison.Ordinal);
    }

    // ================================================================== where the tools work

    [Theory]
    [InlineData("build/Build.csproj", "build")]
    [InlineData("_build/_build.csproj", "_build")]
    [InlineData(".tamp/build/Build.csproj", ".tamp/build")]
    public void The_Repository_Root_Is_Above_The_Build_Folder_Tamp_Mcp_Located(string project, string buildDirectory)
    {
        var where = MigrationWorkspace.For(Path.Combine(_root, project.Replace('/', Path.DirectorySeparatorChar)));

        Assert.Equal(PhysicalPath.Of(_root), where.Root);
        Assert.Equal(buildDirectory, where.BuildDirectory);
    }

    // ================================================================== helpers

    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private MigrationTools Tools(IBuildInvoker build, IMigrateInvoker? migrate = null) =>
        new(MigrationWorkspace.For(Path.Combine(_root, "build", "_build.csproj")), build, migrate ?? new FakeMigrate(this, report: null));

    // A migrated build project: only the marker the migration leaves in it matters here.
    private const string MigratedProject = """
        <Project Sdk="Microsoft.NET.Sdk">

          <PropertyGroup>
            <OutputType>Exe</OutputType>
            <TargetFramework>net10.0</TargetFramework>
          </PropertyGroup>

          <!-- TAMP-MIGRATE(boilerplate.build-project): Review the rewritten build project. -->
          <ItemGroup>
            <PackageReference Include="Tamp.Core" Version="1.21.2" />
          </ItemGroup>

        </Project>

        """;

    /// <summary>Lays a corpus case out as a repository: the migrated build, its report, and a build that prints its catalog.</summary>
    private FakeBuild Corpus(string name)
    {
        var corpus = Path.Combine(AppContext.BaseDirectory, "corpus", "migrate", name, "tamp");
        var build = Directory.CreateDirectory(Path.Combine(_root, "build")).FullName;
        File.Copy(Path.Combine(corpus, "Build.cs.txt"), Path.Combine(build, "Build.cs"));
        File.WriteAllText(Path.Combine(build, "_build.csproj"), MigratedProject);
        File.Copy(Path.Combine(corpus, "tamp-migration.json"), Path.Combine(_root, "tamp-migration.json"));
        _corpusReport = File.ReadAllText(Path.Combine(corpus, "tamp-migration.json")).TrimEnd();
        return new FakeBuild { Catalog = File.ReadAllText(Path.Combine(corpus, "targets.json")) };
    }

    private string _corpusReport = "";

    // The corpus report with a verify section added, as `--verify` adds it (the whole report is written again each time).
    private void WriteReport(string verifyJson)
    {
        var path = Path.Combine(_root, "tamp-migration.json");
        Assert.EndsWith("}", _corpusReport, StringComparison.Ordinal);
        File.WriteAllText(path, _corpusReport[..^1].TrimEnd() + ",\n  \"verify\": " + verifyJson + "\n}");
    }

    // What Tamp.Migrate's report writer does with a VerifyReport: the same type (the linked contract file), the same options.
    private static readonly JsonSerializerOptions ReportJson = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static string VerifyJson(VerifyReport verify) => JsonSerializer.Serialize(verify, ReportJson);

    private static VerifyReport TwoFlaggedOneUnflagged() => VerifyReport.Compiled("build/_build.csproj",
    [
        new VerifiedError("build/Build.cs", 20, 9, 20, 12, "CS0103", "The name 'Log' does not exist in the current context", new FlaggedBy(FlaggedVia.Marker, "logging.serilog", "build/Build.cs", 19)),
        new VerifiedError("build/Build.cs", 31, 30, 31, 34, "CS1061", "'GitRepository' does not contain a definition for 'Tags'", new FlaggedBy(FlaggedVia.Declaration, "injection.git-repository", "build/Build.cs", 12)),
        new VerifiedError("build/Build.cs", 40, 13, 40, 31, "CS0103", "The name 'SharedBuildHelpers' does not exist in the current context", null),
    ]);

    private sealed class FakeBuild : IBuildInvoker
    {
        public int Exit { get; set; }
        public string Catalog { get; set; } = "";
        public string Stderr { get; set; } = "";
        public List<IReadOnlyList<string>> Calls { get; } = [];

        public (int ExitCode, string Stdout, string Stderr) Run(IReadOnlyList<string> args, CancellationToken cancel = default)
        {
            Calls.Add(args);
            return (Exit, Catalog, Stderr);
        }
    }

    /// <summary>
    /// Stands in for <c>tamp migrate nuke --dry-run --verify</c>: given a verify result it does what the tool does
    /// with one (writes it into the report at the root, exits with the code the status stands for); given none it
    /// writes nothing.
    /// </summary>
    private sealed class FakeMigrate : IMigrateInvoker
    {
        private readonly McpMigrationToolsTests _test;
        private readonly VerifyReport? _report;

        public FakeMigrate(McpMigrationToolsTests test, VerifyReport? report)
        {
            _test = test;
            _report = report;
            Exit = report?.ExitCode ?? 0;
        }

        public int Exit { get; init; }
        public string Stdout { get; init; } = "";
        public string Stderr { get; init; } = "";
        public bool TimedOut { get; init; }
        public string? StartFailure { get; init; }
        public bool OutputIncomplete { get; init; }
        public List<IReadOnlyList<string>> Calls { get; } = [];
        public TimeSpan Timeout { get; private set; }

        public MigrateRun Run(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken cancel = default)
        {
            Calls.Add(args);
            Timeout = timeout;
            if (_report is not null) _test.WriteReport(VerifyJson(_report));
            return new MigrateRun(Exit, Stdout, Stderr) { TimedOut = TimedOut, StartFailure = StartFailure, OutputIncomplete = OutputIncomplete };
        }
    }
}
