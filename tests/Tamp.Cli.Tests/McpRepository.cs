using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Tamp.Tests;
using Xunit;

namespace Tamp.Cli.Tests;

/// <summary>
/// A repository with a real build project, for tests that run the real <c>tamp mcp</c> on it and talk to it as a client
/// does. The build cannot print to the test (the server captures it), so it leaves files.
/// </summary>
public sealed class McpRepository : IDisposable
{
    private readonly TempDirectory _root = new();

    public McpRepository()
    {
        Directory.CreateDirectory(_root.File(".tamp"));
        Directory.CreateDirectory(_root.File("Tamp.Core"));
        Directory.CreateDirectory(_root.File("build"));
        File.WriteAllText(_root.File("Directory.Build.props"), "<Project />");
        File.WriteAllText(_root.File("Directory.Build.targets"), "<Project />");
        // BuildGuard wants a Tamp.Core in the package graph. There is no feed with this one, so a project stands in for it.
        File.WriteAllText(_root.File("Tamp.Core/Tamp.Core.csproj"), $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net{Environment.Version.Major}.0</TargetFramework><AssemblyName>StandIn</AssemblyName><PackageId>Tamp.Core</PackageId></PropertyGroup>
            </Project>
            """);
        File.WriteAllText(_root.File("build/Build.csproj"), $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net{Environment.Version.Major}.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <UseAppHost>false</UseAppHost>
                <UseSharedCompilation>false</UseSharedCompilation>
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="../Tamp.Core/Tamp.Core.csproj" />
                <Reference Include="{typeof(TampBuild).Assembly.Location}" />
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(_root.File("build/Build.cs"), """
            using Tamp;

            class Build : TampBuild
            {
                public static int Main(string[] args) => Execute<Build>(args);

                public Build()
                {
                    if (Environment.GetEnvironmentVariable("BREAK_THE_BUILD") is { } why) throw new NotSupportedException(why);
                }

                static void Leave(string file, string text = "")
                {
                    // Whole or not there at all: a test waits for it.
                    File.WriteAllText(RootDirectory / (file + ".tmp"), text);
                    File.Move(RootDirectory / (file + ".tmp"), RootDirectory / file, overwrite: true);
                }

                Target Hang => _ => _.Executes(async ct =>
                {
                    Leave("running", Environment.ProcessId.ToString());
                    await Task.Delay(TimeSpan.FromMinutes(10), ct); // longer than a test waits: it is stopped, or the test fails
                    Leave("ran-to-its-end");
                });

                Target Cleanup => _ => _.DependsOn(nameof(Hang)).AssuredAfterFailure().Executes(async ct =>
                {
                    Leave("cleaning-up");
                    // Long enough that something that kills the build, or signals it twice, does so before the end of this.
                    await Task.Delay(TimeSpan.FromSeconds(2), ct);
                    Leave("cleaned-up");
                });

                Target Greet => _ => _.Executes(() => new CommandPlan { Executable = "dotnet", Arguments = ["--version"] });

                Target Variables => _ => _.Executes(() =>
                    Leave("variables", $"sdks='{Environment.GetEnvironmentVariable("MSBuildSDKsPath")}' extensions='{Environment.GetEnvironmentVariable("MSBuildExtensionsPath")}'"));

                Target Publish => _ => _.Default().Capability(CapabilityTier.SideEffectful).Executes(() => Leave("published"));

                // Takes no notice of an interrupt.
                Target Stubborn => _ => _.Executes(() =>
                {
                    Leave("running", Environment.ProcessId.ToString());
                    Thread.Sleep(TimeSpan.FromMinutes(10));
                    Leave("ran-to-its-end");
                });
            }
            """);
    }

    public bool Left(string file) => File.Exists(_root.File(file));

    /// <summary>The process id the build left; -1 when there is none.</summary>
    public int BuildPid => Left("running") ? int.Parse(File.ReadAllText(_root.File("running")), System.Globalization.CultureInfo.InvariantCulture) : -1;

    /// <summary>Whether the build's process is gone, after some time for it to be. Left to itself, it runs for longer than that.</summary>
    public bool BuildIsGone()
    {
        try
        {
            using var build = Process.GetProcessById(BuildPid);
            return build.WaitForExit(HangWatch.Guard);
        }
        catch (ArgumentException) { return true; }
    }

    public string SdksOfTheBuild() => OlderSdkTests.Repository.SdksFor(_root.Path);

    public string Read(string file) => File.ReadAllText(_root.File(file));

    internal McpServerProcess Serve(params (string Name, string Value)[] environment) => new(_root.Path, environment);

    /// <summary>The server started in a directory of the repository that is not its root.</summary>
    internal McpServerProcess ServeInSubdirectory() => new(Directory.CreateDirectory(_root.File("src")).FullName, []);

    /// <summary>The server in a session, and so a process group, of its own; its pid is the group's id.</summary>
    internal McpServerProcess ServeInOwnGroup(params (string Name, string Value)[] environment) => new(_root.Path, environment, "/usr/bin/setsid");

    public void Dispose() => _root.Dispose();
}

/// <summary>The real <c>tamp mcp</c> in a process of its own, with a client's end of its pipes.</summary>
internal sealed class McpServerProcess : IDisposable
{
    private static readonly TimeSpan Limit = HangWatch.Guard;

    private readonly Process _process;
    private readonly HangWatch _watch = new();
    private readonly BlockingCollection<JsonNode> _messages = [];
    private readonly StringBuilder _stdout = new(), _stderr = new();
    private readonly Thread[] _readers;
    private int _id;

    public McpServerProcess(string directory, (string Name, string Value)[] environment, string? under = null)
    {
        // "Ignore Ctrl+C" is inherited, and whatever started the tests may have set it: then the build could not be interrupted.
        if (OperatingSystem.IsWindows()) Assert.True(SetConsoleCtrlHandler(0, false));

        string[] tamp = [Path.Combine(AppContext.BaseDirectory, "Tamp.Cli.dll"), "mcp"];
        var start = new ProcessStartInfo(under ?? "dotnet", under is null ? tamp : ["dotnet", .. tamp])
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var name in start.Environment.Keys.Where(k => k.StartsWith("MSBUILD", StringComparison.OrdinalIgnoreCase)).ToList())
            start.Environment.Remove(name); // `dotnet test` sets some for its own MSBuild
        start.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        foreach (var (name, value) in environment) start.Environment[name] = value;

        _process = Process.Start(start)!;
        // Threads and blocking reads, not the thread pool: see ProcessOutput.
        _readers =
        [
            Read(_process.StandardOutput, line =>
            {
                lock (_stdout) _stdout.AppendLine(line);
                _messages.Add(JsonNode.Parse(line)!); // anything else on standard output breaks the protocol, and this test
            }),
            Read(_process.StandardError, line => { lock (_stderr) _stderr.AppendLine(line); }),
        ];

        var hello = Answer(Request("initialize", new JsonObject
        {
            ["protocolVersion"] = "2025-06-18",
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = "test", ["version"] = "1" },
        }));
        Assert.True(hello["result"] is not null, Report);
        Send(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" });
    }

    public int Pid => _process.Id;

    public string Report
    {
        get
        {
            string stdout, stderr;
            lock (_stdout) stdout = _stdout.ToString();
            lock (_stderr) stderr = _stderr.ToString();
            return ProcessReport.Of(_process.HasExited ? _process.ExitCode : null, stdout, stderr, _watch.Elapsed);
        }
    }

    /// <summary>The same with the processes that are running, for when it took too long.</summary>
    private string HangReport => $"{Report}{Environment.NewLine}{_watch.Report(Pid)}";

    /// <summary>Send a tool call; its id.</summary>
    public int Call(string tool, params (string Name, string Value)[] arguments)
    {
        var given = new JsonObject();
        foreach (var (name, value) in arguments) given[name] = value;
        return Request("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = given });
    }

    /// <summary>Call a tool and wait for its answer: the text as JSON, and whether it is marked as an error.</summary>
    public (JsonElement Answer, bool IsError) Ask(string tool, params (string Name, string Value)[] arguments)
    {
        var result = Answer(Call(tool, arguments))["result"];
        Assert.True(result is not null, Report);
        using var document = JsonDocument.Parse((string)result["content"]![0]!["text"]!);
        return (document.RootElement.Clone(), (bool?)result["isError"] ?? false);
    }

    /// <summary>What a client sends when its user, or its time limit, gives up on a request.</summary>
    public void Cancel(int id) => Send(new JsonObject
    {
        ["jsonrpc"] = "2.0",
        ["method"] = "notifications/cancelled",
        ["params"] = new JsonObject { ["requestId"] = id, ["reason"] = "test" },
    });

    public JsonNode Answer(int id)
    {
        var waited = Stopwatch.StartNew();
        while (waited.Elapsed < Limit)
        {
            if (_messages.TryTake(out var message, TimeSpan.FromMilliseconds(200)))
            {
                if (message["id"] is JsonValue value && value.TryGetValue<int>(out var answered) && answered == id) return message;
            }
            else if (_process.HasExited) break;
        }
        Assert.Fail($"No answer to request {id}: {HangReport}");
        return null!;
    }

    /// <summary>The client goes away: end of the server's standard input.</summary>
    public void Disconnect() => _process.StandardInput.Close();

    public void Signal(int signal) => Assert.Equal(0, SysKill(Pid, signal));

    public void SignalGroup(int signal) => Assert.Equal(0, SysKill(-Pid, signal));

    /// <summary>Wait for something a tool call does before it answers.</summary>
    public void WaitUntil(Func<bool> done, string what, int? before = null)
    {
        var waited = Stopwatch.StartNew();
        while (!done())
        {
            if (before is { } call) Assert.False(_messages.Any(m => (int?)m["id"] == call), $"Answered and not {what}: {Report}");
            if (waited.Elapsed >= Limit) Assert.Fail($"Not {what}: {HangReport}");
            Thread.Sleep(20);
        }
    }

    public void WaitForEnd()
    {
        if (!_process.WaitForExit(Limit)) Assert.Fail($"The server did not end: {HangReport}");
    }

    private int Request(string method, JsonObject parameters)
    {
        Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = ++_id, ["method"] = method, ["params"] = parameters });
        return _id;
    }

    private void Send(JsonObject message)
    {
        _process.StandardInput.Write(message.ToJsonString() + "\n");
        _process.StandardInput.Flush();
    }

    private static Thread Read(StreamReader from, Action<string> line)
    {
        var reader = new Thread(() =>
        {
            try { while (from.ReadLine() is { } text) line(text); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException) { /* disposed of while it ran */ }
            catch (JsonException ex) { line($$"""{"notJson":{{JsonSerializer.Serialize(ex.Message)}}}"""); }
        }) { IsBackground = true };
        reader.Start();
        return reader;
    }

    public void Dispose()
    {
        try { _process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { /* it has ended */ }
        foreach (var reader in _readers) reader.Join(TimeSpan.FromSeconds(5));
        _process.Dispose();
    }

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int SysKill(int pid, int signal);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleCtrlHandler(nint handler, bool add);
}
