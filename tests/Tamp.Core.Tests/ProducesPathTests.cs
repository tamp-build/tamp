using System.IO;
using Xunit;

namespace Tamp.Core.Tests;

/// <summary>
/// #280: what <c>Produces</c> records for an absolute path. Under the repository root it means the same as the
/// root-relative glob; outside the root nothing is recorded, and the build says so. #289: a relative path that leaves
/// the root is treated the same, and an existing directory stands for the files in it.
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

    [Theory]
    [InlineData("")]
    [InlineData("/")]
    public void A_Relative_Path_Out_Of_The_Root_Records_Nothing_And_Says_So(string prefix)
    {
        // #289: the same answer as for the absolute path. A sibling of the root, so it is on the same drive.
        using var sibling = new SiblingOfRoot();
        var glob = $"{prefix}../{sibling.Name}/*.zip";
        var (result, events, console) = Run([Spec("Zip", _ => _.Produces(glob).Executes(() => { }))], "Zip");

        Assert.Equal(0, result.ExitCode);
        Assert.Empty(Finished(events, "Zip").Outputs!);
        Assert.DoesNotContain(events, e => e.Type == BuildEventTypes.ArtifactProduced);
        Assert.Contains(glob, Assert.Single(OutsideRoot(events)).Message);
        Assert.Contains("outside the repository root", console);
    }

    [Fact]
    public void A_Slice_Fails_On_A_Relative_Path_Out_Of_The_Root_And_Says_Why()
    {
        using var sibling = new SiblingOfRoot();
        var (result, events, _) = RunSlice($"../{sibling.Name}/*.zip");
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("outside the repository root", Finished(events, "Zip").Reason);
    }

    [Fact]
    public void A_Relative_Path_That_Leaves_The_Root_And_Comes_Back_Records_The_Output()
    {
        var (_, events, _) = Run([Spec("Zip", _ => _.Produces($"../{TampBuild.RootDirectory.Name}/{_rel}/*.zip").Executes(() => { }))], "Zip");

        Assert.Equal($"{_rel}/a.zip", Assert.Single(Finished(events, "Zip").Outputs!).Path);
        Assert.Empty(OutsideRoot(events));
    }

    [Theory]
    [InlineData(false, "")]
    [InlineData(false, "/")]
    [InlineData(true, "")]
    public void An_Existing_Directory_Records_The_Files_In_It(bool absolute, string suffix)
    {
        ((_inside / "sub").EnsureDirectoryExists() / "b.txt").WriteAllText("nested");
        var (result, events, _) = Run([Spec("Zip", _ => _.Produces((absolute ? _inside.Value : _rel) + suffix).Executes(() => { }))], "Zip");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal([$"{_rel}/a.zip", $"{_rel}/sub/b.txt"], Finished(events, "Zip").Outputs!.Select(o => o.Path).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void A_Slice_Accepts_An_Existing_Directory_With_Files_And_Not_A_Missing_One()
    {
        Assert.Equal(0, RunSlice(_rel).Result.ExitCode);
        Assert.NotEqual(0, RunSlice(_rel + "-missing").Result.ExitCode);
    }

    [Theory]
    [InlineData(".")]
    [InlineData("")]
    public void The_Root_Itself_Is_Not_Expanded(string glob)
    {
        // Everything in the repository, .git included, is never what one target produced.
        Assert.Empty(ProducedPath.Find(glob, TampBuild.RootDirectory).Files);
    }

    private sealed class SiblingOfRoot : IDisposable
    {
        private readonly AbsolutePath _directory;
        public SiblingOfRoot()
        {
            _directory = (TampBuild.RootDirectory.Parent! / $"tamp-produces-{Guid.NewGuid():N}").EnsureDirectoryExists();
            (_directory / "a.zip").WriteAllText("outside");
        }
        public string Name => _directory.Name;
        public void Dispose() => _directory.DeleteDirectory();
    }

    private static (ExecutionResult Result, List<BuildEvent> Events, string Console) RunSlice(string produces)
        => Run(
            [
                Spec("Zip", _ => _.Produces(produces).Executes(() => { })),
                Spec("Upload", _ => _.DependsOn("Zip").Executes(() => { })),
            ],
            "Upload", runOnly: new HashSet<string> { "Upload" });
}
