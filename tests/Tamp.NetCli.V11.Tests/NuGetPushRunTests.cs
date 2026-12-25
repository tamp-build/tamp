using System.Net;
using System.Net.Sockets;
using System.Text;
using Tamp.Tests;
using Xunit;

namespace Tamp.NetCli.V11.Tests;

/// <summary>
/// #259: the keys go to <c>dotnet nuget push</c> in its environment. Whether it uses them is up to the SDK, so this pushes
/// with the real SDK 11 to a server that refuses a wrong key.
/// </summary>
public sealed class NuGetPushRunTests
{
    [Fact]
    public void The_Server_Gets_Both_Keys_And_The_Command_Line_Has_Neither()
    {
        using var dir = new TempDirectory();
        using var feed = new Feed("package-key", "symbol-key");
        File.WriteAllText(dir.File("global.json"), """{"sdk":{"version":"11.0.100","rollForward":"latestFeature"}}""");
        File.WriteAllText(dir.File("nuget.config"),
            $"""<configuration><packageSources><clear /><add key="feed" value="{feed.Url}index.json" allowInsecureConnections="true" /></packageSources></configuration>""");
        // The client does not open what it sends.
        File.WriteAllText(dir.File("a.1.0.0.nupkg"), "package");
        File.WriteAllText(dir.File("a.1.0.0.snupkg"), "symbols");

        var plan = DotNet.NuGetPush(s =>
        {
            s.EnvironmentVariables["NUGET_API_KEY"] = "not-this-one";
            s.SetPackagePath("a.1.0.0.nupkg").SetSource("feed").SetWorkingDirectory(dir.Path)
                .SetApiKey(new Secret("Key", "package-key")).SetSymbolApiKey(new Secret("SymbolKey", "symbol-key"));
        });
        var run = ChildRun.Of(plan);

        Assert.True(run.ExitCode == 0, run.Report);
        Assert.Equal(["/push package-key", "/symbols symbol-key"], feed.Pushes);
        Assert.DoesNotContain(plan.Arguments, a => a.Contains("-key", StringComparison.Ordinal));
    }

    /// <summary>A NuGet v3 feed that only takes pushes. Blocking calls on threads of its own, so it does not wait for the thread pool.</summary>
    private sealed class Feed : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly string _key, _symbolKey;
        private readonly List<string> _pushes = [];

        public Feed(string key, string symbolKey)
        {
            (_key, _symbolKey) = (key, symbolKey);
            _listener.Start();
            Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/";
            Start(Accept);
        }

        public string Url { get; }

        /// <summary>Path and key of each push, in order.</summary>
        public string[] Pushes { get { lock (_pushes) return [.. _pushes]; } }

        public void Dispose() => _listener.Stop();

        private static void Start(Action work) => new Thread(() =>
        {
            try { work(); }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or InvalidOperationException) { /* the client or the test is gone */ }
        }) { IsBackground = true }.Start();

        private void Accept()
        {
            while (true)
            {
                var client = _listener.AcceptTcpClient();
                Start(() => { using (client) Answer(client.GetStream()); });
            }
        }

        private void Answer(NetworkStream stream)
        {
            using var reader = new StreamReader(stream, Encoding.Latin1, false, 1024, leaveOpen: true);
            var request = reader.ReadLine()?.Split(' ');
            if (request is null) return;
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            while (reader.ReadLine() is { Length: > 0 } line)
                headers[line[..line.IndexOf(':')]] = line[(line.IndexOf(':') + 1)..].Trim();
            SkipBody(reader, headers);

            if (request[0] == "GET")
            {
                Send(stream, "200 OK", $$"""{"version":"3.0.0","resources":[{"@id":"{{Url}}push","@type":"PackagePublish/2.0.0"},{"@id":"{{Url}}symbols","@type":"SymbolPackagePublish/4.9.0"}]}""");
                return;
            }
            var path = request[1].TrimEnd('/');
            var key = headers.GetValueOrDefault("X-NuGet-ApiKey", "(none)");
            lock (_pushes) _pushes.Add($"{path} {key}");
            Send(stream, key == (path == "/push" ? _key : _symbolKey) ? "201 Created" : "401 Unauthorized", "");
        }

        private static void SkipBody(StreamReader reader, Dictionary<string, string> headers)
        {
            if (headers.TryGetValue("Content-Length", out var length)) { Skip(reader, int.Parse(length)); return; }
            if (!headers.ContainsKey("Transfer-Encoding")) return;
            int size;
            do
            {
                size = Convert.ToInt32(reader.ReadLine(), 16);
                Skip(reader, size);
                reader.ReadLine();
            }
            while (size > 0);
        }

        private static void Skip(StreamReader reader, int count)
        {
            while (count-- > 0) reader.Read();
        }

        private static void Send(NetworkStream stream, string status, string body) =>
            stream.Write(Encoding.Latin1.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"));
    }
}
