using System.IO;
using System.Text.Json;
using Tamp;
using Tamp.Cli.Mcp;
using Tamp.Tests;
using Xunit;

namespace Tamp.Cli.Tests;

/// <summary>
/// Tests for the #22 MCP tool logic (<see cref="TampMcpTools"/>) with a fake build invoker —
/// no MCP transport, no real build. Covers catalog/describe/plan projection and the
/// run_target → get_result / get_log capture loop.
/// </summary>
public sealed class McpToolsTests
{
    private sealed class FakeInvoker : IBuildInvoker
    {
        public Func<IReadOnlyList<string>, (int, string, string)> Handler = _ => (0, "", "");
        public (int ExitCode, string Stdout, string Stderr) Run(IReadOnlyList<string> args, CancellationToken cancel = default) => Handler(args);
    }

    private const string Catalog = """
    {"tamp_version":"1.14.0","defaults":["Ci"],"targets":[
      {"name":"Restore","depends_on":[],"produces":[],"capability":"Safe"},
      {"name":"Push","depends_on":["Restore"],"produces":["artifacts/*.nupkg"],"capability":"SideEffectful"}
    ],"parameters":[]}
    """;

    [Fact]
    public void ListTargets_Returns_The_Catalog()
    {
        var tools = new TampMcpTools(new FakeInvoker { Handler = _ => (0, Catalog, "") });
        Assert.Contains("\"Push\"", tools.ListTargets());
    }

    [Fact]
    public void DescribeTarget_Finds_The_Target_And_Reports_Unknown()
    {
        var tools = new TampMcpTools(new FakeInvoker { Handler = _ => (0, Catalog, "") });
        var push = tools.DescribeTarget("Push");
        Assert.Contains("SideEffectful", push);
        Assert.Contains("artifacts/*.nupkg", push);
        Assert.Contains("error", tools.DescribeTarget("Nope"));
    }

    [Fact]
    public void RunTarget_Captures_Events_Then_GetResult_And_GetLog_Read_Them()
    {
        var inv = new FakeInvoker
        {
            Handler = args =>
            {
                // Emulate the build project writing the canonical stream to the --events file.
                var list = args.ToList();
                var ei = list.IndexOf("--events");
                if (ei >= 0 && ei + 1 < list.Count)
                {
                    File.WriteAllLines(list[ei + 1], new[]
                    {
                        BuildEventJson.Serialize(Ev(BuildEventTypes.ToolExited, "Push", new ToolExitedPayload { Tool = "dotnet", ExitCode = 0, DurationMs = 5 })),
                        BuildEventJson.Serialize(Ev(BuildEventTypes.TargetFinished, "Push", new TargetFinishedPayload { Target = "Push", Status = BuildEventStatus.Success })),
                    });
                }
                return (0, "", "");
            },
        };
        var tools = new TampMcpTools(inv);

        var summary = tools.RunTarget("Push", allowSideEffects: true);
        Assert.Contains("\"exitCode\":0", summary);

        var result = tools.GetResult("Push");
        Assert.Contains("target.finished", result);
        Assert.Contains("success", result);

        var log = tools.GetLog("Push");
        Assert.Contains("dotnet", log);
    }

    [Fact]
    public void GetResult_Without_A_Run_Reports_An_Error()
    {
        var tools = new TampMcpTools(new FakeInvoker());
        Assert.Contains("run_target first", ErrorOf(tools.GetResult("Push")), StringComparison.Ordinal);
    }

    /// <summary>A run_target that was cancelled has no reader for its answer. If the build was killed, this is where it is told (#358).</summary>
    [Fact]
    public void GetResult_After_A_Build_That_Was_Killed_Says_What_Became_Of_It()
    {
        var tools = new TampMcpTools(new FakeInvoker
        {
            Handler = args =>
            {
                File.WriteAllLines(args[args.ToList().IndexOf("--events") + 1],
                    [BuildEventJson.Serialize(Ev(BuildEventTypes.TargetStarted, "Pack", new TargetStartedPayload { Target = "Pack" }))]);
                return (137, "", "tamp mcp: it was killed.");
            },
        });
        tools.RunTarget("Push");

        foreach (var target in new[] { "Push", "Pack" }) // the one that was asked for, and the one it was at
        {
            var answer = tools.GetResult(target);
            Assert.True(TampMcpTools.IsError(answer));
            Assert.Contains($"no result for '{target}': the last run_target ended with exit code 137", ErrorOf(answer), StringComparison.Ordinal);
            using var document = JsonDocument.Parse(answer);
            Assert.Equal(137, document.RootElement.GetProperty("exitCode").GetInt32());
            Assert.Equal("tamp mcp: it was killed.", document.RootElement.GetProperty("stderr").GetString());
        }
        Assert.Contains("run_target first", ErrorOf(tools.GetResult("Deploy")), StringComparison.Ordinal);
    }

    [Fact]
    public void GetResult_After_A_Build_That_Was_Not_Run_Says_Why()
    {
        var tools = new TampMcpTools(new FakeInvoker { Handler = _ => (BuildProjectInvoker.NotRun, "", "It does not compile.") });
        tools.RunTarget("Push");

        Assert.Equal("no result for 'Push': the build was not run by the last run_target. It does not compile.", ErrorOf(tools.GetResult("Push")));
    }

    private static string ErrorOf(string answer)
    {
        using var document = JsonDocument.Parse(answer);
        return document.RootElement.GetProperty("error").GetString()!;
    }

    [Fact]
    public void RunTarget_Passes_CaptureLogs_And_GetLog_Reads_The_File()
    {
        // #23: run_target opts into --capture-logs; get_log prefers the full per-target log file
        // (addressed by target.finished.logPath) over the event tail.
        // The build's root is neither this assembly's nor the current directory (#242).
        using var root = new TempDirectory();
        var buildId = Guid.NewGuid().ToString("N");
        var rel = $".tamp/logs/{buildId}/Push.log";
        var full = root.File(rel);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, "COMPILER-OUTPUT-LINE-1\nCOMPILER-OUTPUT-LINE-2\n");

        var sawCaptureFlag = false;
        var inv = new FakeInvoker
        {
            Handler = args =>
            {
                var list = args.ToList();
                sawCaptureFlag = list.Contains("--capture-logs");
                var ei = list.IndexOf("--events");
                if (ei >= 0 && ei + 1 < list.Count)
                    File.WriteAllLines(list[ei + 1], new[]
                    {
                        BuildEventJson.Serialize(Ev(BuildEventTypes.BuildStarted, "Push",
                            new BuildStartedPayload { RequestedTargets = ["Push"], ExecutionClosure = ["Push"], Worktree = root.Path })),
                        BuildEventJson.Serialize(Ev(BuildEventTypes.TargetFinished, "Push",
                            new TargetFinishedPayload { Target = "Push", Status = BuildEventStatus.Success, LogPath = rel })),
                    });
                return (0, "", "");
            },
        };
        var tools = new TampMcpTools(inv);

        tools.RunTarget("Push", allowSideEffects: true);
        Assert.True(sawCaptureFlag);   // run_target requested log capture

        var log = tools.GetLog("Push");
        Assert.Contains("COMPILER-OUTPUT-LINE-1", log);   // the full file, not just the tail
        Assert.Contains(buildId, log);                    // logPath echoed
    }

    /// <summary>On the build's command line it would be an option: <c>--allow-side-effects</c> elevated the default target (#242).</summary>
    [Theory]
    [InlineData("--allow-side-effects")]
    [InlineData("--dry-run")]
    [InlineData("-h")]
    [InlineData("-")]
    [InlineData("/?")]
    public void A_Target_That_Would_Be_An_Option_Is_Refused_And_Nothing_Is_Started(string target)
    {
        var started = 0;
        var tools = new TampMcpTools(new FakeInvoker { Handler = _ => { started++; return (0, "", ""); } });

        foreach (var answer in new[] { tools.RunTarget(target), tools.RunTarget(target, allowSideEffects: true), tools.Plan(target) })
        {
            Assert.True(TampMcpTools.IsError(answer), answer);
            using var error = JsonDocument.Parse(answer);
            Assert.Contains($"'{target}'", error.RootElement.GetProperty("error").GetString(), StringComparison.Ordinal);
        }
        Assert.Equal(0, started);
    }

    // ------------------------------------------------------------------ a build that fails, or answers something else (#322)

    private static List<string> ReadTools(int exit, string stdout, string stderr)
    {
        var tools = new TampMcpTools(new FakeInvoker { Handler = _ => (exit, stdout, stderr) });
        return [tools.ListTargets(), tools.DescribeTarget("Push"), tools.Plan("Push")];
    }

    [Theory]
    [InlineData("")]
    [InlineData(Catalog)] // a list from a build that failed is not one to go by
    public void A_Build_That_Fails_Is_An_Error_With_Its_Exit_Code_And_Message(string stdout)
    {
        foreach (var answer in ReadTools(1, stdout, "tamp: Could not resolve ref 'refs/heads/main'\n"))
        {
            Assert.True(TampMcpTools.IsError(answer), answer);
            using var error = JsonDocument.Parse(answer);
            Assert.Contains("exit code 1 ", error.RootElement.GetProperty("error").GetString(), StringComparison.Ordinal);
            Assert.Equal(1, error.RootElement.GetProperty("exitCode").GetInt32());
            Assert.Equal("tamp: Could not resolve ref 'refs/heads/main'", error.RootElement.GetProperty("stderr").GetString());
            Assert.Equal(stdout.Length == 0 ? null : stdout.Trim(), error.RootElement.GetProperty("stdout").GetString());
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("Usage: build [target]")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("""{"name":"Push"}""")]
    [InlineData("""{"targets":"Push","order":"Push"}""")]
    [InlineData("""{"targets":["Push"],"order":["Push"]}""")]
    [InlineData("""{"targets":[{"name":1}],"order":[{"name":1}]}""")]
    [InlineData("""{"targets":[{"name":"\ud800"}],"order":[{"name":"\ud800"}]}""")]
    [InlineData("""{"targets":[{"name":"Push"}""")]
    public void An_Answer_That_Is_Not_The_Expected_Json_Is_An_Error(string stdout)
    {
        foreach (var answer in ReadTools(0, stdout, ""))
        {
            Assert.True(TampMcpTools.IsError(answer), answer);
            using var error = JsonDocument.Parse(answer);
            Assert.Contains("did not print the JSON", error.RootElement.GetProperty("error").GetString(), StringComparison.Ordinal);
            Assert.Equal(0, error.RootElement.GetProperty("exitCode").GetInt32());
            Assert.Equal(stdout.Length == 0 ? null : stdout, error.RootElement.GetProperty("stdout").GetString());
        }
    }

    /// <summary>A build's constructor or Main may print. What is returned is the JSON alone.</summary>
    [Fact]
    public void What_A_Build_Prints_Around_The_Json_Is_Left_Out()
    {
        const string both = """{"targets":[{"name":"Push"}],"order":[{"name":"Push"}]}""";

        var answers = ReadTools(0, "\uFEFFhello\n{ not json\n" + both + "\r\nbye \u001b[0m\n", "warning: something");

        Assert.Equal([both, """{"name":"Push"}""", both], answers);
    }

    [Fact]
    public void A_Long_Message_Is_Cut_In_The_Middle()
    {
        var stderr = "Unhandled exception. " + new string('x', 100_000) + "\ud83d\ude00 the last line";

        foreach (var answer in ReadTools(134, "", stderr))
        {
            using var error = JsonDocument.Parse(answer);
            var text = error.RootElement.GetProperty("stderr").GetString()!;
            Assert.StartsWith("Unhandled exception.", text, StringComparison.Ordinal);
            Assert.EndsWith("the last line", text, StringComparison.Ordinal);
            Assert.Contains($"[... {stderr.Length - TampMcpTools.ExcerptLength} characters left out ...]", text, StringComparison.Ordinal);
            Assert.InRange(text.Length, TampMcpTools.ExcerptLength, TampMcpTools.ExcerptLength + 100);
        }
    }

    /// <summary>On CI a build starts by telling the CI server the values to mask, on the output an error quotes.</summary>
    [Theory]
    [InlineData("::add-mask::purple-elephant")]
    [InlineData("##vso[task.setsecret]purple-elephant")]
    [InlineData("##vso[task.setvariable variable=TAMP_SECRET_x;issecret=true]purple-elephant")]
    public void An_Error_Does_Not_Quote_The_Values_To_Mask(string command)
    {
        foreach (var answer in ReadTools(1, $"before\r\n{command}\r\nafter", ""))
        {
            using var error = JsonDocument.Parse(answer);
            Assert.Equal("before\r\nafter", error.RootElement.GetProperty("stdout").GetString());
        }
    }

    /// <summary>The same for the other output, in the answers of run_target and of get_result after it (a build can end with -1, too).</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(BuildProjectInvoker.NotRun)]
    public void RunTarget_And_GetResult_Do_Not_Quote_The_Values_To_Mask(int exitCode)
    {
        var tools = new TampMcpTools(new FakeInvoker { Handler = _ => (exitCode, "", "before\n::add-mask::purple-elephant\nafter\n") });

        foreach (var answer in new[] { tools.RunTarget("Push"), tools.GetResult("Push") })
        {
            Assert.Contains("before\\nafter", answer, StringComparison.Ordinal);
            Assert.DoesNotContain("purple-elephant", answer, StringComparison.Ordinal);
        }
    }

    /// <summary>What a build that fails before its first event printed is the only trace of it.</summary>
    [Fact]
    public void RunTarget_Has_The_Output_Of_A_Build_That_Reported_Nothing()
    {
        static JsonElement Run(int exit) =>
            JsonDocument.Parse(new TampMcpTools(new FakeInvoker { Handler = _ => (exit, "no such region\n", "") }).RunTarget("Push")).RootElement;

        Assert.Equal("no such region", Run(3).GetProperty("stdout").GetString());
        Assert.Equal(JsonValueKind.Null, Run(0).GetProperty("stdout").ValueKind);
    }

    private static BuildEvent Ev(string type, string target, BuildEventPayload payload) => new()
    {
        Type = type, BuildId = "b", RunId = "r", TraceId = "b", SpanId = "0123456789abcdef",
        TargetId = target, WorkerId = "human:test", Seq = 0, Payload = payload,
    };
}
