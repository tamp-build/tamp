using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Tamp.Tests;
using Xunit;

namespace Tamp.Core.Tests;

/// <summary>
/// #332: the three places in tools/findings-ingest that record a scan only when findings took its evidence
/// (<see cref="PostedReceiptsTests"/> has the helper they use). The real tool runs against a server that refuses one kind of
/// evidence. The tool is not in Tamp.slnx: a copy is built, away from the repository, because both frameworks' tests do so
/// at the same time.
/// </summary>
public sealed class FindingsIngestReceiptTests(FindingsIngestReceiptTests.IngestTool tool) : IClassFixture<FindingsIngestReceiptTests.IngestTool>
{
    [Theory]
    [InlineData(false, "Coverlet")]
    [InlineData(true)]
    public void Ingest_Records_Coverage_Only_If_It_Was_Accepted(bool refused, params string[] recorded)
    {
        using var root = new TempDirectory();
        File.WriteAllText(root.File("coverage.cobertura.xml"), "<coverage />");

        var (run, receipts) = Run("ingest", root, r => refused && r.Path == "/ingest/coverage/raw");

        Assert.True(receipts is not null && receipts.SequenceEqual(recorded), $"{Text(receipts)}: {run.Report}");
        Assert.True(run.Stdout.Contains("COVERAGE", StringComparison.Ordinal) != refused, run.Report);
    }

    [Theory]
    [InlineData("nothing", "SonarQube", "Roslyn")]
    [InlineData("SonarQube", "Roslyn")]
    [InlineData("Roslyn", "SonarQube")]
    public void Quality_Records_A_Scan_Only_If_Its_Findings_Were_Accepted(string refused, params string[] recorded)
    {
        using var root = new TempDirectory();
        Directory.CreateDirectory(root.File("sarif"));

        var (run, receipts) = Run("quality", root, r => r.Path == "/ingest/findings" && Scanner(r.Body) == refused);

        Assert.True(receipts is not null && receipts.SequenceEqual(recorded), $"{Text(receipts)}: {run.Report}");
        Assert.True((run.ExitCode == 0) == (refused == "nothing"), run.Report);
    }

    /// <summary>tamp-conformance#60: findings shows which Sonar server attested a verdict, so the tool must say.</summary>
    [Fact]
    public void Quality_Posts_The_Gate_Verdict_With_The_Server_And_Project_It_Came_From()
    {
        using var root = new TempDirectory();
        Directory.CreateDirectory(root.File("sarif"));

        var (run, requests) = Post("quality", root, _ => false);

        var gate = requests.SingleOrDefault(r => r.Path == "/ingest/quality-gate");
        Assert.True(gate is not null, run.Report);
        var body = Json(gate.Body);
        // The fake Sonar server is http://localhost:<port>, and the project key given to the tool is "p".
        Assert.True(body.TryGetProperty("source", out var source) && Regex.IsMatch(source.GetString() ?? "", @"^sonarqube:localhost:\d+:p$"), $"{gate.Body}: {run.Report}");
        Assert.True(body.GetProperty("status").GetString() == "pass", $"{gate.Body}: {run.Report}");
    }

    private (ChildRun Run, IReadOnlyList<string>? Receipts) Run(string command, TempDirectory root, Func<Request, bool> refuse)
    {
        var (run, requests) = Post(command, root, refuse);
        var body = requests.SingleOrDefault(r => r.Path == "/ingest/scan-runs")?.Body;
        return (run, body is null ? null : [.. Json(body).GetProperty("receipts").EnumerateArray().Select(r => r.GetProperty("scanner").ToString())]);
    }

    private (ChildRun Run, IReadOnlyList<Request> Requests) Post(string command, TempDirectory root, Func<Request, bool> refuse)
    {
        using var server = new Server(refuse);
        var run = ChildRun.Of("dotnet", [tool.Assembly, command], root.Path, new Dictionary<string, string>
        {
            ["FINDINGS_URL"] = server.Url, ["FINDINGS_TOKEN"] = "prj_test", ["TAMP_VERIFY"] = "0", ["TAMP_CONFORMANCE"] = "0",
            ["TAMP_COMMIT"] = "0123456789", ["TAMP_BRANCH"] = "main", ["TAMP_CLIENT"] = "c", ["TAMP_PROJECT"] = "p", ["TAMP_COMPONENT"] = "x", ["TAMP_VERSION"] = "1.0.0",
            ["REPO_ROOT"] = root.Path, ["EVIDENCE_DIR"] = root.Path, ["ROSLYN_SARIF_DIR"] = root.File("sarif"),
            ["SONAR_TOKEN"] = "test", ["SONAR_URL"] = server.Url, ["SONAR_PROJECT_KEY"] = "p", ["SONAR_BRANCH"] = "main",
        });
        return (run, server.Requests);
    }

    private static string? Scanner(string body) => Json(body).GetProperty("scanner").GetString();

    private static JsonElement Json(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static string Text(IReadOnlyList<string>? receipts) => receipts is null ? "no receipts were posted" : $"receipts [{string.Join(", ", receipts)}]";

    private sealed record Request(string Path, string Body);

    /// <summary>Findings and SonarCloud in one, on a thread of its own: 200 to everything but what it refuses with 400, which the tool does not try again.</summary>
    private sealed class Server : IDisposable
    {
        private readonly HttpListener _listener;
        private readonly List<Request> _requests = [];
        private readonly Func<Request, bool> _refuse;

        public Server(Func<Request, bool> refuse)
        {
            _refuse = refuse;
            (_listener, Url) = Listen();
            new Thread(Answer) { IsBackground = true }.Start();
        }

        public string Url { get; }

        public IReadOnlyList<Request> Requests { get { lock (_requests) return [.. _requests]; } }

        // HttpListener cannot choose a free port itself, and another process may take the one found here first.
        private static (HttpListener, string) Listen()
        {
            for (var attempt = 1; ; attempt++)
            {
                using var probe = new TcpListener(IPAddress.Loopback, 0);
                probe.Start();
                var url = $"http://localhost:{((IPEndPoint)probe.LocalEndpoint).Port}";
                probe.Stop();
                var listener = new HttpListener { Prefixes = { url + "/" } };
                try
                {
                    listener.Start();
                    return (listener, url);
                }
                catch (HttpListenerException) when (attempt < 10) { listener.Close(); }
            }
        }

        private void Answer()
        {
            try
            {
                while (true)
                {
                    var context = _listener.GetContext();
                    using var reader = new StreamReader(context.Request.InputStream);
                    var request = new Request(context.Request.Url!.AbsolutePath, reader.ReadToEnd());
                    lock (_requests) _requests.Add(request);
                    context.Response.StatusCode = _refuse(request) ? 400 : 200;
                    var answer = System.Text.Encoding.UTF8.GetBytes(Content(request.Path));
                    context.Response.Close(answer, willBlock: true);
                }
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException) { /* closed */ }
        }

        private static string Content(string path) => path switch
        {
            "/api/measures/component" => """{ "component": { "measures": [ { "metric": "alert_status", "value": "OK" } ] } }""",
            "/api/issues/search" => """{ "total": 0, "issues": [] }""",
            "/api/hotspots/search" => """{ "hotspots": [] }""",
            "/api/components/tree" => """{ "paging": { "total": 0 }, "components": [] }""",
            _ => "{}",
        };

        public void Dispose() => _listener.Close();
    }

    /// <summary>The tool, built from a copy of its source.</summary>
    public sealed class IngestTool : IDisposable
    {
        private readonly TempDirectory _dir = new();

        public IngestTool()
        {
            var source = typeof(FindingsIngestReceiptTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "FindingsIngestDirectory").Value!;
            foreach (var file in Directory.GetFiles(source)) File.Copy(file, _dir.File(Path.GetFileName(file)));
            var build = ChildRun.Of("dotnet", ["build", "-o", _dir.File("out"), "--nologo"], _dir.Path);
            Assert.True(build.ExitCode == 0, build.Report);
            Assembly = Path.Combine(_dir.File("out"), "tamp-findings-ingest.dll");
        }

        public string Assembly { get; }

        public void Dispose() => _dir.Dispose();
    }
}
