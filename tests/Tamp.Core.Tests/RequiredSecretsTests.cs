using System.IO;
using Xunit;

namespace Tamp.Core.Tests;

/// <summary>
/// #289: a run that reaches a target whose <c>Requires</c> names a missing <c>[Secret]</c> asks for it when there is
/// someone to ask, and otherwise fails with the variable to set. What is typed never shows up anywhere.
/// </summary>
[Collection(nameof(ConsoleCaptureCollection))]
public sealed class RequiredSecretsTests
{
    private const string Typed = "s3cr3t-Value-0123456789";

#pragma warning disable CS0649 // assigned by reflection
    private sealed class PublishBuild : TampBuild
    {
        [Secret("Feed key")] public Secret? FeedKey;
        [Secret("CI only", AllowInteractivePrompt = false)] public Secret? CiKey;
        [Secret(EnvironmentVariable = "SIGN_PIN")] public Secret? Pin;

        public Target Publish => _ => _.Requires(() => FeedKey != null).Executes(() => { });
    }
#pragma warning restore CS0649

    private sealed class CapturingSink : IBuildEventSink
    {
        public readonly List<BuildEvent> Events = new();
        public void Emit(BuildEvent e) => Events.Add(e);
    }

    /// <summary>A terminal: the keys someone presses, and what they see.</summary>
    private sealed class Terminal(string keys)
    {
        private readonly Queue<char> _keys = new(keys);
        public readonly StringWriter Screen = new();
        public Action? OnKeysUsedUp;

        public SecretPrompt Prompt => new(Screen, () =>
        {
            if (_keys.Count == 0)
            {
                OnKeysUsedUp?.Invoke();
                Thread.Sleep(Timeout.Infinite);   // nobody types any more; the reading thread is a background one
            }
            var c = _keys.Dequeue();
            return new ConsoleKeyInfo(c, c switch { '\r' => ConsoleKey.Enter, '\b' => ConsoleKey.Backspace, _ => ConsoleKey.None }, false, false, false);
        });
    }

    private static TargetSpec Spec(string name, Target target)
        => ((TargetDefinition)target(new TargetDefinition())).Build(name);

    private static (ExecutionResult Result, string Console, List<BuildEvent> Events) Run(
        TampBuild build, Terminal? terminal, string root, TargetSpec[] specs, ExecutionMode mode = ExecutionMode.Run)
    {
        var console = new StringWriter();
        var sink = new CapturingSink();
        var graph = new TargetGraph(specs.ToDictionary(s => s.Name, StringComparer.Ordinal));
        var executor = new Executor(graph, mode, console, eventSink: sink) { RequiredSecrets = new RequiredSecrets(build, terminal?.Prompt) };
        return (executor.Run(root), console.ToString(), sink.Events);
    }

    [Fact]
    public void A_Missing_Secret_Is_Asked_For_And_The_Target_Runs()
    {
        var build = new PublishBuild();
        var terminal = new Terminal(Typed + "xy\b\b\r");
        string? seen = null;
        var (result, console, _) = Run(build, terminal, "Publish",
            [Spec("Publish", _ => _.Requires(() => build.FeedKey != null).Executes(() => { seen = build.FeedKey!.Reveal(); }))]);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(Typed, seen);
        Assert.Equal("Feed key", build.FeedKey!.Name);
        Assert.Contains("Publish needs Feed key", terminal.Screen.ToString());
        Assert.Contains("FEED_KEY", terminal.Screen.ToString());
        Assert.DoesNotContain("s3c", terminal.Screen.ToString());
        Assert.DoesNotContain("s3c", console);
    }

    [Fact]
    public void An_Entered_Secret_Is_Redacted_From_The_First_Line_On()
    {
        // The predicate quotes the value in its exception: neither the console nor the event stream may show it.
        var build = new PublishBuild();
        var (result, console, events) = Run(build, new Terminal(Typed + "\r"), "Publish",
            [Spec("Publish", _ => _.Requires(() => build.FeedKey != null && Parse(build.FeedKey.Reveal())).Executes(() => { }))]);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("<Secret:Feed key>", console);
        Assert.DoesNotContain(Typed, console);
        var reason = ((TargetFinishedPayload)events.Single(e => e.Type == BuildEventTypes.TargetFinished).Payload).Reason;
        Assert.Contains("<Secret:Feed key>", reason);
        Assert.DoesNotContain(Typed, reason);

        static bool Parse(string value) => throw new FormatException($"'{value}' is not a key");
    }

    [Fact]
    public void Each_Secret_A_Requirement_Names_Is_Asked_For()
    {
        var build = new PublishBuild();
        var (result, _, _) = Run(build, new Terminal("one\rtwo\r"), "Publish",
            [Spec("Publish", _ => _.Requires(() => build.FeedKey != null && build.Pin != null).Executes(() => { }))]);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("one", build.FeedKey!.Reveal());
        Assert.Equal("two", build.Pin!.Reveal());
    }

    [Fact]
    public void Nothing_Is_Asked_Once_The_Requirement_Holds()
    {
        var build = new PublishBuild();
        var terminal = new Terminal("one\r");
        var (result, _, _) = Run(build, terminal, "Publish",
            [
                Spec("NoSecretNeeded", _ => _.Requires(() => build.Pin == null).Executes(() => { })),
                Spec("Publish", _ => _.DependsOn("NoSecretNeeded").Requires(() => build.FeedKey != null || build.Pin != null).Executes(() => { })),
            ]);

        Assert.Equal(0, result.ExitCode);
        Assert.Null(build.Pin);
        Assert.DoesNotContain("Pin", terminal.Screen.ToString());
    }

    [Theory]
    [InlineData(ExecutionMode.DryRun)]
    [InlineData(ExecutionMode.Plan)]
    public void A_Dry_Run_And_A_Plan_Do_Not_Ask(ExecutionMode mode)
    {
        var build = new PublishBuild();
        var terminal = new Terminal(Typed + "\r");
        var (result, _, _) = Run(build, terminal, "Publish",
            [Spec("Publish", _ => _.Requires(() => build.FeedKey != null).Executes(() => { }))], mode);

        Assert.Equal(0, result.ExitCode);
        Assert.Empty(terminal.Screen.ToString());
        Assert.Null(build.FeedKey);
    }

    [Theory]
    [InlineData("nobody to ask")]
    [InlineData("Enter alone")]
    [InlineData("blanks")]
    public void Without_An_Answer_The_Failure_Names_The_Variable(string how)
    {
        var build = new PublishBuild();
        var terminal = how switch { "nobody to ask" => null, "blanks" => new Terminal("  \r"), _ => new Terminal("\r") };
        var (result, console, _) = Run(build, terminal, "Publish",
            [Spec("Publish", _ => _.Requires(() => build.FeedKey != null).Executes(() => { }))]);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("REQUIRES failed: () => build.FeedKey != null (secret 'FeedKey' has no value: set the environment variable FEED_KEY)", console);
    }

    [Fact]
    public void A_Secret_That_Opted_Out_Is_Not_Asked_For()
    {
        var build = new PublishBuild();
        var terminal = new Terminal(Typed + "\r");
        var (result, console, _) = Run(build, terminal, "Publish",
            [Spec("Publish", _ => _.Requires(() => build.CiKey != null).Executes(() => { }))]);

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(terminal.Screen.ToString());
        Assert.Contains("set the environment variable CI_KEY", console);
    }

    [Fact]
    public void A_Requirement_That_Names_No_Missing_Secret_Fails_As_Before()
    {
        var build = new PublishBuild { FeedKey = new Secret("Feed key", "set") };
        string? myFeedKeyFile = null;   // contains the name of a secret, and isn't one
        var terminal = new Terminal(Typed + "\r");
        var (_, console, _) = Run(build, terminal, "Publish",
            [Spec("Publish", _ => _.Requires(() => build.FeedKey == null || myFeedKeyFile != null).Executes(() => { }))]);

        Assert.Empty(terminal.Screen.ToString());
        Assert.DoesNotContain("has no value", console);
    }

    [Fact]
    public void Ctrl_C_During_The_Question_Cancels_The_Build_And_Cleanup_Still_Runs()
    {
        var build = new PublishBuild();
        var cleaned = false;
        var terminal = new Terminal(Typed[..5]);
        BuildInterrupt? interrupt = null;
        terminal.OnKeysUsedUp = () => interrupt!.RequestInterrupt("SIGINT", 2);
        var (result, console, _) = Run(build, terminal, "Cleanup",
            [
                Spec("First", _ => _.Executes(() => { interrupt = BuildInterrupt.Active; })),
                Spec("Publish", _ => _.DependsOn("First").Requires(() => build.FeedKey != null).Executes(() => { })),
                Spec("Cleanup", _ => _.DependsOn("Publish").AssuredAfterFailure().Executes(() => { cleaned = true; })),
            ]);

        Assert.Equal(130, result.ExitCode);
        Assert.Null(result.FailedTarget);
        Assert.Equal(TargetStatus.NotRun, result.ExecutionRecords.Single(r => r.Name == "Publish").Status);
        Assert.True(cleaned);
        Assert.DoesNotContain("REQUIRES failed", console);
    }

    [Theory]
    [InlineData(false, false, false, false, CapabilityMode.Off, true)]
    [InlineData(true, false, false, false, CapabilityMode.Off, false)]    // `< /dev/null`, a pipe, the MCP server
    [InlineData(false, true, false, false, CapabilityMode.Off, false)]    // nobody would see the question
    [InlineData(false, false, true, false, CapabilityMode.Off, false)]    // some CI runners allocate a terminal
    [InlineData(false, false, false, true, CapabilityMode.Off, false)]    // --reporter=json
    [InlineData(false, false, false, false, CapabilityMode.Agent, false)] // --enforce=agent
    public void It_Asks_Only_A_Person_At_A_Terminal(bool input, bool error, bool ci, bool json, CapabilityMode mode, bool expected)
        => Assert.Equal(expected, SecretPrompt.CanAsk(input, error, ci, json, mode));

    [Fact]
    public void A_Tamp_Run_With_Nobody_To_Ask_Fails_With_The_Variable_To_Set()
    {
        var stdout = new StringWriter();
        var previous = Console.Out;
        Console.SetOut(stdout);
        int exit;
        // Agent mode, so that this doesn't wait for input when the tests themselves are started from a terminal.
        try { exit = TampBuild.Execute<PublishBuild>(["Publish", "--enforce=agent"]); }
        finally { Console.SetOut(previous); }

        Assert.Equal(1, exit);
        Assert.Contains("set the environment variable FEED_KEY", stdout.ToString());
    }
}
