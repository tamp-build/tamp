using System.IO;
using Xunit;

namespace Tamp.Core.Tests;

/// <summary>
/// #280: what <c>Produces</c> records for an absolute path. Under the repository root it means the same as the
/// root-relative glob; outside the root nothing is recorded, and the build says so.
/// </summary>
public sealed class ProducesPathTests : IDisposable
{
    private sealed class CapturingSink : IBuildEventSink
    {
        public readonly List<BuildEvent> Events = new();
        public void Emit(BuildEvent e) => Events.Add(e);
    }

    private readonly string _rel = $".tamp/temp/produces-{Guid.NewGuid():N}";
    private readonly AbsolutePath _inside;
    private readonly AbsolutePath _outside = AbsolutePath.CreateTempDirectory("tamp-produces");

    public ProducesPathTests()
    {
        _inside = (TampBuild.RootDirectory / _rel).EnsureDirectoryExists();
        (_inside / "a.zip").WriteAllText("inside");
        (_outside / "a.zip").WriteAllText("outside");
    }

    public void Dispose()
    {
        try { _inside.DeleteDirectory(); _outside.DeleteDirectory(); } catch (IOException) { /* best effort */ }
    }

    private static TargetSpec Spec(string name, Target target)
        => ((TargetDefinition)target(new TargetDefinition())).Build(name);

    private static (ExecutionResult Result, List<BuildEvent> Events, string Console) Run(TargetSpec[] specs, string root, IReadOnlySet<string>? runOnly = null)
    {
        var sink = new CapturingSink();
        var console = new StringWriter();
        var graph = new TargetGraph(specs.ToDictionary(s => s.Name, StringComparer.Ordinal));
        var result = new Executor(graph, output: console, eventSink: sink, runOnly: runOnly).Run(root);
        return (result, sink.Events, console.ToString());
    }

    private static TargetFinishedPayload Finished(List<BuildEvent> events, string target)
        => (TargetFinishedPayload)events.Single(e => e.Type == BuildEventTypes.TargetFinished && e.TargetId == target).Payload;

    private static List<DiagnosticEmittedPayload> OutsideRoot(List<BuildEvent> events)
        => events.Select(e => e.Payload).OfType<DiagnosticEmittedPayload>().Where(d => d.RuleId == "tamp.produces.outside_root").ToList();

    [Theory]
    [InlineData("a.zip")]
    [InlineData("*.zip")]
    [InlineData("**/*.zip")]
    public void An_Absolute_Path_Under_The_Root_Records_The_Root_Relative_Output(string pattern)
    {
        var (_, events, _) = Run([Spec("Zip", _ => _.Produces(_inside / pattern).Executes(() => { }))], "Zip");

        Assert.Equal($"{_rel}/a.zip", Assert.Single(Finished(events, "Zip").Outputs!).Path);
        Assert.Equal($"{_rel}/a.zip", ((ArtifactProducedPayload)events.Single(e => e.Type == BuildEventTypes.ArtifactProduced).Payload).Path);
        Assert.Empty(OutsideRoot(events));
    }

    [Fact]
    public void The_Catalog_Lists_An_Absolute_Path_Under_The_Root_As_Root_Relative()
        => Assert.Equal([$"{_rel}/*.zip"], Spec("Zip", _ => _.Produces(_inside / "*.zip")).ProducedGlobs);

    [Theory]
    [InlineData("")]
    [InlineData("/")]   // a leading slash has always been read as "from the root of the repository"
    public void A_Relative_Glob_Still_Records_The_Output(string prefix)
    {
        var (_, events, _) = Run([Spec("Zip", _ => _.Produces($"{prefix}{_rel}/*.zip").Executes(() => { }))], "Zip");

        Assert.Equal($"{_rel}/a.zip", Assert.Single(Finished(events, "Zip").Outputs!).Path);
        Assert.Empty(OutsideRoot(events));
    }

    [Fact]
    public void A_Path_Outside_The_Root_Records_Nothing_And_Says_So()
    {
        var (result, events, console) = Run([Spec("Zip", _ => _.Produces(_outside / "*.zip").Executes(() => { }))], "Zip");

        Assert.Equal(0, result.ExitCode);   // the target did its work; only the record is missing
        Assert.Empty(Finished(events, "Zip").Outputs!);
        var diagnostic = Assert.Single(OutsideRoot(events));
        Assert.Equal("warning", diagnostic.Level);
        Assert.Contains((_outside / "*.zip").Value, diagnostic.Message);
        Assert.Contains("outside the repository root", console);
    }

    [Fact]
    public void A_Slice_Accepts_An_Absolute_Path_Under_The_Root_That_Exists()
    {
        var (result, _, _) = RunSlice(_inside / "*.zip");
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public void A_Slice_Fails_On_A_Path_Outside_The_Root_And_Says_Why()
    {
        var (result, events, _) = RunSlice(_outside / "*.zip");
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("outside the repository root", Finished(events, "Zip").Reason);
    }

    private static (ExecutionResult Result, List<BuildEvent> Events, string Console) RunSlice(string produces)
        => Run(
            [
                Spec("Zip", _ => _.Produces(produces).Executes(() => { })),
                Spec("Upload", _ => _.DependsOn("Zip").Executes(() => { })),
            ],
            "Upload", runOnly: new HashSet<string> { "Upload" });
}
