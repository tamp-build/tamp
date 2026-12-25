using System.IO.Pipelines;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Tamp;
using Tamp.Cli.Mcp;
using Tamp.Tests;
using Xunit;

namespace Tamp.Cli.Tests;

/// <summary>
/// Live end-to-end smoke of the #22 <c>tamp mcp</c> surface: wires the real MCP SDK server
/// (<see cref="TampMcpToolset"/> registered via <c>AddMcpServer().WithTools</c>) to a real MCP
/// client over an in-memory duplex-stream transport — exercising tool discovery, argument
/// binding, and the JSON-RPC round-trip that the <see cref="TampMcpTools"/> unit tests skip.
/// A fake <see cref="IBuildInvoker"/> stands in for the build project (no subprocess, no Docker), and a fake
/// <see cref="IMigrateInvoker"/> for <c>tamp migrate</c> behind the two migration tools (#199).
/// </summary>
public sealed class McpServerSmokeTests
{
    // The SDK's own time limits (60 s, and 5 s for the first question) are not what is tested. The hang guard comes first.
    private static readonly TimeSpan Never = TimeSpan.FromHours(1);

    private const string Catalog = """
    {"tamp_version":"1.14.0","defaults":["Ci"],"targets":[
      {"name":"Restore","depends_on":[],"produces":[],"capability":"Safe"},
      {"name":"Push","depends_on":["Restore"],"produces":["artifacts/*.nupkg"],"capability":"SideEffectful"}
    ],"parameters":[]}
    """;

    private sealed class FakeInvoker : IBuildInvoker
    {
        public (int ExitCode, string Stdout, string Stderr) Run(IReadOnlyList<string> args, CancellationToken cancel = default)
            => args.Contains("--list") ? (0, Catalog, "") : (0, "", "");
    }

    /// <summary>Records what <c>compile_diagnostics</c> asked for; it never ran, so there is nothing to verify.</summary>
    private sealed class FakeMigrate : IMigrateInvoker
    {
        public List<IReadOnlyList<string>> Calls { get; } = [];

        public MigrateRun Run(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken cancel = default)
        {
            Calls.Add(args);
            return MigrateRun.NotStarted("no tamp migrate in this test");
        }
    }

    [Fact]
    public Task Client_Discovers_Tools_And_Calls_Them_Over_The_Mcp_Transport() => HangWatch.Within(DiscoverAndCall());

    private static async Task DiscoverAndCall()
    {
        // A repository with nothing in it but a marker: enough for migration_status to answer from.
        var repository = Directory.CreateTempSubdirectory("tamp-mcp-smoke-").FullName;
        Directory.CreateDirectory(Path.Combine(repository, "build"));
        File.WriteAllText(Path.Combine(repository, "build", "Build.cs"), "// TAMP-MIGRATE(logging.serilog): Serilog isn't referenced any more.\n");
        var migrate = new FakeMigrate();

        // ── Server: the same DI wiring tamp mcp uses, minus the stdio host. ──
        var services = new ServiceCollection();
        services.AddSingleton<IBuildInvoker>(new FakeInvoker());
        services.AddSingleton<TampMcpTools>();
        services.AddSingleton(MigrationWorkspace.For(Path.Combine(repository, "build", "Build.csproj")));
        services.AddSingleton<IMigrateInvoker>(migrate);
        services.AddSingleton<MigrationTools>();
        services.AddSingleton<TampMcpToolset>();
        services.AddMcpServer().WithTools<TampMcpToolset>();
        await using var sp = services.BuildServiceProvider();
        var serverOptions = sp.GetRequiredService<IOptions<McpServerOptions>>().Value;
        serverOptions.InitializationTimeout = Never;

        // Two unidirectional pipes form the duplex link between client and server.
        var clientToServer = new Pipe();
        var serverToClient = new Pipe();

        await using var serverTransport = new StreamServerTransport(
            clientToServer.Reader.AsStream(), serverToClient.Writer.AsStream(), "tamp-test", NullLoggerFactory.Instance);
        await using var server = McpServer.Create(serverTransport, serverOptions, NullLoggerFactory.Instance, sp);
        var serverTask = server.RunAsync();

        var clientTransport = new StreamClientTransport(
            clientToServer.Writer.AsStream(), serverToClient.Reader.AsStream(), NullLoggerFactory.Instance);
        var client = await McpClient.CreateAsync(clientTransport, new McpClientOptions { InitializationTimeout = Never, DiscoverProbeTimeout = Timeout.InfiniteTimeSpan });

        try
        {
            // Tool discovery: all six tamp tools are advertised over the wire.
            var tools = await client.ListToolsAsync();
            var names = tools.Select(t => t.Name).ToHashSet();
            Assert.Contains("list_targets", names);
            Assert.Contains("describe_target", names);
            Assert.Contains("plan", names);
            Assert.Contains("run_target", names);
            Assert.Contains("get_result", names);
            Assert.Contains("get_log", names);
            // #199: the migration loop's two tools, and each says in its description what it writes.
            Assert.Contains("compile_diagnostics", names);
            Assert.Contains("migration_status", names);
            Assert.Equal(8, names.Count);
            var compileDiagnostics = tools.Single(t => t.Name == "compile_diagnostics").Description;
            Assert.Contains("tamp-migration.json", compileDiagnostics, StringComparison.Ordinal);
            Assert.Contains("bin/ and obj/", compileDiagnostics, StringComparison.Ordinal);
            Assert.Contains("changes no source file", compileDiagnostics, StringComparison.Ordinal);
            Assert.Contains("executes that repository's MSBuild targets, analyzers and source generators", compileDiagnostics, StringComparison.Ordinal);
            var migrationStatus = tools.Single(t => t.Name == "migration_status").Description;
            Assert.Contains("restores, builds and runs the migrated build project", migrationStatus, StringComparison.Ordinal);
            // What a good answer does not prove, and where to look instead.
            Assert.Contains("not proof of equivalence: the ground truth is NUKE's own --help output", migrationStatus, StringComparison.Ordinal);
            Assert.Contains("compile_diagnostics is the authority", migrationStatus, StringComparison.Ordinal);

            // A no-arg call round-trips and returns the catalog JSON.
            var list = await client.CallToolAsync("list_targets",
                new Dictionary<string, object?>());
            Assert.Contains("\"Push\"", TextOf(list));

            // An argument-bound call round-trips and projects the one target.
            var describe = await client.CallToolAsync("describe_target",
                new Dictionary<string, object?> { ["name"] = "Push" });
            var describeText = TextOf(describe);
            Assert.Contains("SideEffectful", describeText);
            Assert.Contains("artifacts/*.nupkg", describeText);
            Assert.NotEqual(true, describe.IsError);

            // An error object is marked as one (#237), and the text is what it was. Neither tool asks for a cancellation token.
            var unknown = await client.CallToolAsync("describe_target",
                new Dictionary<string, object?> { ["name"] = "Nope" });
            Assert.True(unknown.IsError);
            Assert.StartsWith("{\"error\":\"unknown target", TextOf(unknown), StringComparison.Ordinal);
            Assert.All(tools, t => Assert.DoesNotContain("cancel\"", t.JsonSchema.GetRawText(), StringComparison.Ordinal));

            // migration_status with no arguments: its defaults bind, and it answers from the repository.
            var status = TextOf(await client.CallToolAsync("migration_status",
                new Dictionary<string, object?>()));
            using (var document = System.Text.Json.JsonDocument.Parse(status))
            {
                Assert.Equal(1, document.RootElement.GetProperty("markers").GetProperty("count").GetInt32());
                Assert.Equal("unavailable", document.RootElement.GetProperty("parity").GetProperty("status").GetString());
            }

            // compile_diagnostics with arguments: they bind, the forwarder is asked once, and "tamp migrate did
            // not run" comes back as a result (not-compiled), not as a failed tool call.
            var compiled = await client.CallToolAsync("compile_diagnostics",
                new Dictionary<string, object?> { ["unflaggedOnly"] = true, ["maxDiagnostics"] = 5, ["timeoutSeconds"] = 45 });
            Assert.NotEqual(true, compiled.IsError);
            using (var document = System.Text.Json.JsonDocument.Parse(TextOf(compiled)))
            {
                Assert.Equal("not-run", document.RootElement.GetProperty("status").GetString());
                Assert.True(document.RootElement.GetProperty("unflaggedOnly").GetBoolean());
            }
            var asked = Assert.Single(migrate.Calls);
            Assert.Equal(["nuke", "--dry-run", "--verify", "--verify-timeout", "45", "--root", Tamp.Migrate.Verify.PhysicalPath.Of(repository), "--build-dir", "build"], asked);
        }
        finally
        {
            await client.DisposeAsync();
            await clientToServer.Writer.CompleteAsync();
            await serverToClient.Writer.CompleteAsync();
            try { await serverTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* server winds down on transport close */ }
            try { Directory.Delete(repository, recursive: true); } catch (IOException) { /* the OS temp directory */ }
        }
    }

    private static string TextOf(CallToolResult result)
        => string.Concat(result.Content.OfType<TextContentBlock>().Select(b => b.Text));
}
