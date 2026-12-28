using System.Diagnostics;
using Tamp.Tests;
using Xunit;

namespace Tamp.Core.Tests;

/// <summary>
/// The value of a bound <c>[Secret]</c> is hidden in everything a run writes, whether or not a command lists it. Each
/// test goes through <see cref="TampBuild.Execute{T}"/>, because that is where a secret is bound.
/// </summary>
[Collection(nameof(EnvironmentMutatingCollection))]
public sealed class SecretSinksTests : IDisposable
{
    private const string Variable = "TAMP_TEST_PROBE_SECRET";
    private const string Value = "purple-elephant-sings";

    /// <summary>Three lines, one of them too short to be hidden where it stands alone.</summary>
    private const string MultiLine = "first-line-of-the-probe\nsecond \"line\" 100%\nxy";

    private readonly Dictionary<string, string?> _savedEnvironment = [];
    private readonly TextWriter _savedOut = Console.Out;
    private readonly TextWriter _savedError = Console.Error;
    private readonly StringWriter _out = new();
    private readonly StringWriter _error = new();
    private readonly TempDirectory _dir = new();

    public SecretSinksTests()
    {
        // The tests themselves may run on a CI system.
        SetEnvironment("GITHUB_ACTIONS", null);
        SetEnvironment("TF_BUILD", null);
        SetEnvironment(Variable, Value);
        Console.SetOut(_out);
        Console.SetError(_error);
    }

    public void Dispose()
    {
        Console.SetOut(_savedOut);
        Console.SetError(_savedError);
        foreach (var (name, value) in _savedEnvironment) Environment.SetEnvironmentVariable(name, value);
        _dir.Dispose();
    }

    private void SetEnvironment(string name, string? value)
    {
        _savedEnvironment.TryAdd(name, Environment.GetEnvironmentVariable(name));
        Environment.SetEnvironmentVariable(name, value);
    }

    private sealed class ProbeReporter : IBuildReporter
    {
        public static readonly List<string> Seen = [];
        public static bool Throws;

        public void OnBuildStart(string buildId, IReadOnlyList<string> requestedTargets, IReadOnlyList<string> executionClosure) { }
        public void OnTargetStart(string name) { }
        public void OnTargetSucceeded(string name, TimeSpan duration) { }
        public void OnTargetFailed(TargetFailureDetail detail)
        {
            Seen.Add(detail.FailureReason);
            Seen.AddRange(detail.OutputTail);
            if (Throws) throw new InvalidOperationException($"could not post with {Environment.GetEnvironmentVariable(Variable)}");
        }
        public void OnTargetSkipped(string name, string reason) => Seen.Add(reason);
        public void OnTargetNotRun(string name, string reason) => Seen.Add(reason);
        public void OnBuildEnd(string status, string? firstFailedTarget, int exitCode, TimeSpan totalDuration) { }
    }

    private class ProbeBase : TampBuild
    {
        [Secret("inherited", EnvironmentVariable = "TAMP_TEST_NOT_SET", UseKeychain = false)]
        private readonly Secret Inherited = new("inherited", "orange-otter-naps");

        public Target ThrowInherited => _ => _.Executes(() => { Fail($"the server answered: {Inherited.Reveal()}, no"); });

        protected static bool Fail(string message) => throw new InvalidOperationException(message);
    }

    private sealed class ProbeBuild : ProbeBase
    {
        public const string ComputedValue = "silver-swan-drifts";

        public ProbeBuild()
        {
            if (Environment.GetEnvironmentVariable("TAMP_TEST_THROW_IN_CONSTRUCTOR") is not null)
                throw new InvalidOperationException($"no build with {Environment.GetEnvironmentVariable(Variable)}");
        }

        [Secret("computed", EnvironmentVariable = "TAMP_TEST_NOT_SET", UseKeychain = false)]
        private Secret Computed => new("computed", ComputedValue);

        [Secret("broken", EnvironmentVariable = "TAMP_TEST_NOT_SET", UseKeychain = false)]
        private Secret Broken => throw new NotSupportedException("not now");

        [Secret("short", EnvironmentVariable = "TAMP_TEST_SHORT_SECRET", UseKeychain = false)]
        private readonly Secret Short = null!;

        [Parameter("where to", EnvironmentVariable = "TAMP_TEST_URL")]
        public readonly string Url = "";

        [Parameter("how many", EnvironmentVariable = "TAMP_TEST_NUMBER")]
        public readonly int Number = 1;

        [Parameter("which", EnvironmentVariable = "TAMP_TEST_NUMBERS")]
        public readonly int[] Numbers = [];

        [Parameter("how long", EnvironmentVariable = "TAMP_TEST_LIMIT")]
        public readonly TimeSpan? Limit = null;

        [Parameter("no type to bind", EnvironmentVariable = "TAMP_TEST_FILE")]
        public readonly FileInfo? File = null;

        [Secret("probe", EnvironmentVariable = Variable, UseKeychain = false)]
        private readonly Secret Probe = null!;

        [Secret("assigned", EnvironmentVariable = "TAMP_TEST_NOT_SET", UseKeychain = false)]
        private readonly Secret Assigned = new("assigned", "green-giraffe-hums");

        [BuildReporter] public readonly IBuildReporter Reporter = new ProbeReporter();

        public Target Throw => _ => _.Executes(() => { Fail($"the server answered: {Probe.Reveal()}, no"); });

        public Target ThrowAssigned => _ => _.Executes(() => { Fail($"the server answered: {Assigned.Reveal()}, no"); });

        public Target ThrowAndContinue => _ => _.FailureMode(Tamp.FailureMode.Continue).Executes(() => { Fail($"the server answered: {Probe.Reveal()}, no"); });

        public Target Skip => _ => _.OnlyWhen(() => Fail(Probe.Reveal())).Executes(() => { });

        public Target Announce => _ => _.InputHash(() => $"v1|{Probe.Reveal()}").Executes(() =>
        {
            BuildEvents.Diagnostic("probe.rule", "warning", $"message {Probe.Reveal()}", $"{Probe.Reveal()}.cs", 1, $"hint {Probe.Reveal()}");
            BuildEvents.Artifact($"out/{Probe.Reveal()}.zip", hash: $"h {Probe.Reveal()}", kind: $"k {Probe.Reveal()}");
            BuildEvents.Conformance("0001", "0001-r1", "fail", "semantic", $"quote {Probe.Reveal()}", $"evidence {Probe.Reveal()}",
                controlRefs: [$"control {Probe.Reveal()}"]);
            BuildEvents.ServiceReady("probe", $"http://u:{Probe.Reveal()}@localhost/", statePath: $"state/{Probe.Reveal()}");
        });

        public Target Unlisted => _ => _.Executes(() => new CommandPlan
        {
            Executable = "dotnet",
            Arguments = ["--version", $"--key={Probe.Reveal()}"],
            WorkingDirectory = Path.GetTempPath(),
            Environment = new Dictionary<string, string> { ["PROBE_KEY"] = Probe.Reveal() },
        });

        public Target Imperative => _ => _.Executes(() => { ProcessRunner.Execute(Echo(Probe.Reveal())); });

        public Target UnbuildableCommand => _ => _.Executes(new Func<CommandPlan>(() => throw new InvalidOperationException($"no command for {Probe.Reveal()}")));

        public Target UnbuildableCommandOther => _ => _.Executes(new Func<CommandPlan>(() => throw new FormatException($"no command for {Probe.Reveal()}")));

        public Target Unmet => _ => _.Requires(() => Fail($"refused: {Probe.Reveal()}, no"))
            .Executes(new Func<CommandPlan>(() => throw new FormatException($"no command for {Probe.Reveal()}")));

        public Target ThrowComputed => _ => _.Executes(() => { Fail($"the server answered: {Computed.Reveal()}, no"); });

        public Target ImperativeError => _ => _.Executes(() => { ProcessRunner.Execute(EchoToError(Probe.Reveal())); });

        public Target ImperativeInDryRun => _ => _.Executes(() =>
        {
            ProcessRunner.Execute(Echo($"body {Probe.Reveal()}"));
            return Echo("the command itself");
        });

        public Target ServiceInDryRun => _ => _.Executes(() =>
        {
            using var service = ManagedProcess.StartAsync(Echo($"service {Probe.Reveal()}"), new ManagedProcessOptions { Kind = "probe" }).GetAwaiter().GetResult();
            service.WaitForExitAsync().GetAwaiter().GetResult();
            return Echo("the command itself");
        });

        public Target ListedInDryRun => _ => _.Executes(() =>
        {
            var fetched = new Secret("fetched", "yellow-yak-yodels");
            ProcessRunner.Execute(Echo($"listed {fetched.Reveal()}") with { Secrets = [fetched] });
            return Echo("the command itself");
        });

        public Target ConditionInDryRun => _ => _
            .OnlyWhen(() => ProcessRunner.Execute(Echo($"condition {Probe.Reveal()}"), null, null, null) == 0)
            .Executes(() => Echo("the command itself"));

        public Target ListsAnother => _ => _.Executes(() => new CommandPlan
        {
            Executable = "tool",
            Arguments = [$"--key={Probe.Reveal()}"],
            Environment = new Dictionary<string, string> { ["PROBE_KEY"] = Probe.Reveal() },
            Secrets = [Short],
        });

        public Target ListsThenThrows => _ => _.Executes(() => Late());

        private static IEnumerable<CommandPlan> Late()
        {
            var fetched = new Secret("fetched", "yellow-yak-yodels");
            yield return new CommandPlan { Executable = "tool", Arguments = [], Secrets = [fetched] };
            throw new FormatException($"no command for {fetched.Reveal()}");
        }

        public Target Described => _ => _.Description($"sends {Probe.Reveal()}").Produces($"out/{Probe.Reveal()}/x.txt").Executes(() => { });

        public Target Cached => _ => _.InputHash(() => $"v1|{Probe.Reveal()}").Executes(() => { });

        public Target Fails => _ => _.Executes(() => { Fail("first"); });

        public Target Handles => _ => _.OnFailureOf(nameof(Fails)).Executes(() => { Fail($"handler: {Probe.Reveal()}"); });
    }

    private sealed class UncollectableBuild : TampBuild
    {
        [Secret("probe", EnvironmentVariable = Variable, UseKeychain = false)]
        private readonly Secret Probe = null!;

        public Target Bad => throw new FormatException($"no target with {Probe.Reveal()}");
    }

    private static CommandPlan EchoToError(string text) => OperatingSystem.IsWindows()
        ? new CommandPlan { Executable = "cmd.exe", Arguments = ["/c", $"echo {text} 1>&2"] }
        : new CommandPlan { Executable = "sh", Arguments = ["-c", $"echo {text} 1>&2"] };

    private static CommandPlan Echo(string text) => OperatingSystem.IsWindows()
        ? new CommandPlan { Executable = "cmd.exe", Arguments = ["/c", "echo", text] }
        : new CommandPlan { Executable = "echo", Arguments = [text] };

    private string EventsFile => _dir.File("events.ndjson");

    private int Run(params string[] args)
    {
        ProbeReporter.Seen.Clear();
        ProbeReporter.Throws = false;
        return TampBuild.Execute<ProbeBuild>(args);
    }

    private string Everything() => string.Join("\n",
        [_out.ToString(), _error.ToString(), File.Exists(EventsFile) ? File.ReadAllText(EventsFile) : "", .. ProbeReporter.Seen]);

    /// <summary>A shorter secret the command lists must not break up the longer one it is part of.</summary>
    [Fact]
    public void A_Listed_Secret_Does_Not_Uncover_A_Longer_One_In_A_Dry_Run()
    {
        SetEnvironment("TAMP_TEST_SHORT_SECRET", "purple-elephant");

        Assert.Equal(0, Run("ListsAnother", "--dry-run"));

        Assert.Contains("$ tool --key=<Secret:probe>", _out.ToString(), StringComparison.Ordinal);
        Assert.Contains("  env: PROBE_KEY=<Secret:probe>", _out.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("sings", Everything(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ImperativeInDryRun")]
    [InlineData("ConditionInDryRun")]
    [InlineData("ServiceInDryRun")]
    [InlineData("ListedInDryRun")]
    public void The_Output_Of_A_Command_Target_Code_Runs_In_A_Dry_Run_Is_Redacted(string target)
    {
        Assert.Equal(0, Run(target, "--dry-run"));

        Assert.Matches("(body|condition|service) <Secret:probe>|listed <Secret:fetched>", _out.ToString());
        Assert.DoesNotContain("yellow-yak-yodels", Everything(), StringComparison.Ordinal);
        Assert.DoesNotContain(Value, Everything(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_Parameter_That_Does_Not_Bind_Is_Reported_Without_The_Secret_In_It()
    {
        SetEnvironment("TAMP_TEST_NUMBER", Value);

        Assert.Equal(1, Run("Announce"));

        Assert.Contains("'Number'", _error.ToString(), StringComparison.Ordinal);
        Assert.Contains("<Secret:probe>", _error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Value, Everything(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_Parameter_That_Does_Not_Bind_Is_Reported_Without_An_Assigned_Secret()
    {
        SetEnvironment("TAMP_TEST_NUMBER", "green-giraffe-hums");

        Assert.Equal(1, Run("Announce"));

        Assert.Contains("<Secret:assigned>", _error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("green-giraffe-hums", Everything(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Number", "--number", Value)]
    [InlineData("Numbers", "--numbers", "1", "x" + Value + "x")]
    [InlineData("Numbers", "--numbers=" + Value)]
    [InlineData("Limit", "--limit", "x" + Value + "x")]
    [InlineData("File", "--file", "C:/" + Value + "/x")]
    [InlineData("Number", "--number", "green-giraffe-hums")]
    [InlineData("Numbers", "--numbers", "1", "green-giraffe-hums")]
    public void A_Value_From_The_Command_Line_That_Does_Not_Bind_Is_Reported_Without_A_Secret(string parameter, params string[] args)
    {
        Assert.Equal(1, Run(["Announce", .. args]));

        Assert.Contains($"'{parameter}'", _error.ToString(), StringComparison.Ordinal);
        Assert.Contains("<Secret:", _error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Value, Everything(), StringComparison.Ordinal);
        Assert.DoesNotContain("green-giraffe-hums", Everything(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("TAMP_TEST_NUMBERS")]
    [InlineData("TAMP_TEST_LIMIT")]
    [InlineData("TAMP_TEST_FILE")]
    public void A_Value_From_The_Environment_That_Does_Not_Bind_Is_Reported_Without_A_Secret(string variable)
    {
        SetEnvironment(variable, $"x{Value}x");

        Assert.Equal(1, Run("Announce"));

        Assert.Contains("x<Secret:probe>x", _error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Value, Everything(), StringComparison.Ordinal);
    }

    private sealed class BothBuild : TampBuild
    {
        [Parameter] [Secret("both", EnvironmentVariable = "TAMP_TEST_NOT_SET", UseKeychain = false)]
        public readonly Secret? Token = null;

        [Parameter] public readonly Secret[]? Tokens = null;

        [Parameter] public readonly List<Secret>? TokenList = null;

        public Target Nothing => _ => _.Executes(() => { });
    }

    [Theory]
    [InlineData("'Token' (type Secret): No conversion", "--token", "red-robin-rests")]
    [InlineData("'Token' (type Secret): No conversion", "--token=red-robin-rests")]
    [InlineData("'Token' (type Secret): No conversion", "--token", "red-robin-rests", "--list")]
    [InlineData("'Token' (type Secret): --token has no value after it.", "--token")]
    [InlineData("'Tokens' (type Secret[]): No conversion", "--tokens", "red-robin-rests")]
    [InlineData("'TokenList' (type List<Secret>): No conversion", "--token-list", "red-robin-rests")]
    public void A_Parameter_Of_Type_Secret_Is_Reported_Without_Its_Value(string message, params string[] args)
    {
        Assert.Equal(1, TampBuild.Execute<BothBuild>(["Nothing", .. args]));

        Assert.Contains(message, _error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("red-robin-rests", Everything(), StringComparison.Ordinal);
    }

    [Fact]
    public void An_Exception_In_The_Constructor_Is_Redacted()
    {
        SetEnvironment("TAMP_TEST_THROW_IN_CONSTRUCTOR", "1");

        Assert.Equal(1, Run("Announce"));

        Assert.Contains("no build with <Secret:probe>", _error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Value, Everything(), StringComparison.Ordinal);
    }

    [Fact]
    public void An_Exception_While_Targets_Are_Collected_Is_Redacted()
    {
        Assert.Equal(1, TampBuild.Execute<UncollectableBuild>(["Bad"]));

        Assert.Contains("no target with <Secret:probe>", _error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Value, Everything(), StringComparison.Ordinal);
    }

    [Fact]
    public void An_Exception_That_Quotes_A_Secret_Registered_During_The_Run_Is_Redacted()
    {
        Assert.Equal(1, Run("ListsThenThrows", "--dry-run"));

        Assert.Contains("no command for <Secret:fetched>", _error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("yellow-yak-yodels", Everything(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--list")]
    [InlineData("--list-tree")]
    [InlineData("--help")]
    public void The_Printed_List_Of_Targets_Is_Redacted(string flag)
    {
        Assert.Equal(0, Run(flag));

        Assert.Contains("sends <Secret:probe>", _out.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Value, Everything(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(Value)]
    [InlineData("back\\sl\"ash")] // JSON escapes both
    [InlineData(MultiLine)]
    public void The_Json_List_Of_Targets_Is_Redacted(string value)
    {
        SetEnvironment(Variable, value);
        SetEnvironment("TAMP_TEST_URL", $"https://user:{value}@localhost/");

        Assert.Equal(0, Run("--list", "--format", "json"));

        using var list = System.Text.Json.JsonDocument.Parse(_out.ToString());
        var url = list.RootElement.GetProperty("parameters").EnumerateArray().Single(p => p.GetProperty("name").GetString() == "Url");
        Assert.Equal("https://user:<Secret:probe>@localhost/", url.GetProperty("default").GetString());
        var target = list.RootElement.GetProperty("targets").EnumerateArray().Single(t => t.GetProperty("name").GetString() == "Described");
        Assert.Equal("sends <Secret:probe>", target.GetProperty("description").GetString());
        Assert.Equal("out/<Secret:probe>/x.txt", target.GetProperty("produces")[0].GetString());
    }

    [Theory]
    [InlineData("Described", "--plan")]
    [InlineData("Described", "--plan", "--format", "json")]
    public void A_Printed_Plan_Has_No_Secret(params string[] args)
    {
        Assert.Equal(0, Run(args));
        Assert.DoesNotContain(Value, Everything(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ThrowComputed", "computed", ProbeBuild.ComputedValue)]
    [InlineData("ThrowInherited", "inherited", "orange-otter-naps")]
    public void A_Secret_Tamp_Cannot_Set_Is_Redacted(string target, string name, string value)
    {
        Assert.NotEqual(0, Run(target, "--events", EventsFile));

        Assert.Contains($"<Secret:{name}>", _out.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(value, Everything(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_Changed_Secret_Still_Changes_The_Input_Hash()
    {
        string Hash()
        {
            Assert.Equal(0, Run("Cached", "--events", EventsFile));
            return File.ReadLines(EventsFile).Select(l => BuildEventJson.Deserialize(l)!.Payload).OfType<TargetFinishedPayload>().Last().InputsHash!;
        }

        var first = Hash();
        Assert.Equal(first, Hash());
        SetEnvironment(Variable, "purple-elephant-hums");
        Assert.NotEqual(first, Hash());
        Assert.DoesNotContain("purple", Everything(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_Error_Output_Of_A_Command_Target_Code_Runs_Itself_Is_Redacted()
    {
        Assert.Equal(0, Run("ImperativeError"));

        Assert.Contains("<Secret:probe>", _error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Value, Everything(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_Exception_Of_A_Failure_Handler_Is_Redacted()
    {
        Assert.NotEqual(0, Run("Fails", "--events", EventsFile));

        Assert.Contains("handler: <Secret:probe>", _out.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Value, Everything(), StringComparison.Ordinal);
    }

    /// <summary>The records are what code gets that runs an <see cref="Executor"/> itself.</summary>
    [Theory]
    [InlineData(FailureMode.Fatal)]
    [InlineData(FailureMode.Continue)]
    public void The_Record_Of_A_Failed_Target_Is_Redacted(FailureMode mode)
    {
        var definition = new TargetDefinition();
        definition.FailureMode(mode).Executes(new Action(() => throw new InvalidOperationException($"no {Value}")));
        var executor = new Executor(new TargetGraph(new Dictionary<string, TargetSpec> { ["T"] = definition.Build("T") }), ExecutionMode.Run, TextWriter.Null);
        executor.RedactionTable.Register(new Secret("probe", Value));

        Assert.Equal("no <Secret:probe>", executor.Run("T").ExecutionRecords.Single().FailureReason);
    }

    private static Executor ExecutorFor(TargetDefinition definition, CapabilityMode capabilities = CapabilityMode.Off, IReadOnlySet<string>? runOnly = null)
        => new(new TargetGraph(new Dictionary<string, TargetSpec> { ["T"] = definition.Build("T") }), output: TextWriter.Null, capabilityMode: capabilities, runOnly: runOnly);

    /// <summary>What <paramref name="run"/> gives to spans and metrics. Other tests may add theirs.</summary>
    private static List<string> Telemetry(Action run)
    {
        var texts = new List<string>();
        void Add(string? text) { lock (texts) texts.Add(text ?? ""); }
        using var spans = new ActivityListener
        {
            ShouldListenTo = source => source.Name.StartsWith("Tamp.Build", StringComparison.Ordinal),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a =>
            {
                Add(a.DisplayName);
                Add(a.StatusDescription);
                foreach (var tag in a.TagObjects) Add($"{tag.Key}={tag.Value}");
            },
        };
        ActivitySource.AddActivityListener(spans);
        using var metrics = new System.Diagnostics.Metrics.MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name.StartsWith("Tamp", StringComparison.Ordinal)) listener.EnableMeasurementEvents(instrument);
            },
        };
        void Measured(string name, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            foreach (var tag in tags) Add($"{name}: {tag.Key}={tag.Value}");
        }
        metrics.SetMeasurementEventCallback<long>((instrument, _, tags, _) => Measured(instrument.Name, tags));
        metrics.SetMeasurementEventCallback<double>((instrument, _, tags, _) => Measured(instrument.Name, tags));
        metrics.Start();

        run();

        lock (texts) return [.. texts];
    }

    /// <summary>The command is the only one to know the secret, and it does not run.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_Path_Of_A_Blocked_Command_Is_Redacted_In_Records_And_Spans(bool returned)
    {
        var plan = new CommandPlan { Executable = $"/opt/{Value}/tool", Arguments = [], Secrets = [new Secret("probe", Value)] };
        var definition = new TargetDefinition();
        if (returned) definition.Executes(() => plan);
        else definition.Executes(() => { ProcessRunner.Execute(plan); });

        ExecutionResult? result = null;
        var telemetry = Telemetry(() => result = ExecutorFor(definition, CapabilityMode.Agent).Run("T"));

        var reason = result!.ExecutionRecords.Single().FailureReason!;
        Assert.Contains("'/opt/<Secret:probe>/tool'", reason, StringComparison.Ordinal);
        Assert.DoesNotContain(Value, reason, StringComparison.Ordinal);
        Assert.Contains(telemetry, t => t.Contains("'/opt/<Secret:probe>/tool'", StringComparison.Ordinal));
        Assert.DoesNotContain(telemetry, t => t.Contains(Value, StringComparison.Ordinal));
    }

    [Fact]
    public void The_Missing_Artifact_That_Stops_A_Slice_Is_Redacted_In_The_Record()
    {
        var definition = new TargetDefinition();
        definition.Produces($"out-{Guid.NewGuid():N}/{Value}/*.zip").Executes(() => { });
        var executor = ExecutorFor(definition, runOnly: new HashSet<string>());
        executor.RedactionTable.Register(new Secret("probe", Value));

        var reason = executor.Run("T").ExecutionRecords.Single().FailureReason!;

        Assert.Contains("fail-closed", reason, StringComparison.Ordinal);
        Assert.Contains("/<Secret:probe>/*.zip", reason, StringComparison.Ordinal);
        Assert.DoesNotContain(Value, reason, StringComparison.Ordinal);
    }

    [Fact]
    public void The_Condition_That_Skips_A_Target_Is_Redacted_In_Records_And_Spans()
    {
        var definition = new TargetDefinition();
        definition.OnlyWhen(() => Environment.GetEnvironmentVariable("TAMP_TEST_NOT_SET") == "purple-elephant-sings").Executes(() => { });
        var executor = ExecutorFor(definition);
        executor.RedactionTable.Register(new Secret("probe", Value));

        ExecutionResult? result = null;
        var telemetry = Telemetry(() => result = executor.Run("T"));

        Assert.Contains("<Secret:probe>", result!.ExecutionRecords.Single().FailureReason, StringComparison.Ordinal);
        Assert.Contains(telemetry, t => t.Contains("<Secret:probe>", StringComparison.Ordinal));
        Assert.DoesNotContain(telemetry, t => t.Contains(Value, StringComparison.Ordinal));
    }

    [Fact]
    public void The_Path_And_The_Directory_Of_A_Command_Are_Redacted_In_Spans_And_Metrics()
    {
        var directory = Directory.CreateDirectory(_dir.File(Value)).FullName;
        // The program has to be there, so its name is the other secret.
        var plan = Echo("hello") with { WorkingDirectory = directory };
        var definition = new TargetDefinition();
        definition.Executes(() => plan);
        var executor = ExecutorFor(definition);
        executor.RedactionTable.Register(new Secret("probe", Value));
        executor.RedactionTable.Register(new Secret("program", plan.Executable));

        var telemetry = Telemetry(() => Assert.Equal(0, executor.Run("T").ExitCode));

        Assert.Contains("command:<Secret:program>", telemetry);
        Assert.Contains("tamp.cmd.executable=<Secret:program>", telemetry);
        Assert.Contains(telemetry, t => t.StartsWith("tamp.cmd.working_directory=", StringComparison.Ordinal) && t.EndsWith("<Secret:probe>", StringComparison.Ordinal));
        Assert.Contains(telemetry, t => t.Contains(": tamp.cmd.executable=<Secret:program>", StringComparison.Ordinal));
        Assert.DoesNotContain(telemetry, t => t.Contains(Value, StringComparison.Ordinal));
    }

    /// <summary>The shape of a 2048-bit PEM key: 25 full lines and a short one. The text is no key.</summary>
    public static readonly string PemShape = "-----BEGIN PROBE-----\n"
        + string.Concat(Enumerable.Range(0, 25).Select(i => new string((char)('a' + i), 64) + "\n")) + "zz9=\n-----END PROBE-----\n";

    public static TheoryData<string> HiddenWellEnough() =>
    [
        Value,
        "ab\n",
        PemShape,
        PemShape.Replace("\n", "\r\n", StringComparison.Ordinal),
        "{\n  \"kind\": \"probe-account\",\n  \"n\":\n  [\n    1,\n    2\n  ],\n  \"text\": \"green-giraffe-hums\"\n}\n",
        "first-line-of-the-probe\nab12\ncd34",    // 8 letters and digits
    ];

    [Theory]
    [InlineData("ab12\ncd34\nef56\ngh78", "4 lines")]
    [InlineData("ab\ncd", "2 lines")]    // few characters, but nothing of the value is hidden
    [InlineData("{\nab\n}", "1 line")]
    [InlineData("first-line-of-the-probe\nab12\ncd34\n{\ne", "3 lines")]    // 9 letters and digits
    public void Lines_That_Stay_Visible_Are_Warned_About(string value, string count)
    {
        SetEnvironment(Variable, value);

        Assert.Equal(0, Run("Announce"));

        // The whole message, so that nothing of the value can be in it.
        Assert.Equal($"tamp: warning: secret 'probe' has {count} of fewer than 6 characters. Where such a line appears without the rest, it is not hidden.",
            _error.ToString().Split('\n').Single(l => l.Contains("warning", StringComparison.Ordinal)).TrimEnd('\r'));
    }

    [Theory]
    [MemberData(nameof(HiddenWellEnough))]
    public void A_Secret_That_Is_Hidden_Well_Enough_Is_Not_Warned_About(string value)
    {
        SetEnvironment(Variable, value);

        Assert.Equal(0, Run("Announce"));

        Assert.DoesNotContain("warning", _error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("GITHUB_ACTIONS", "::add-mask::")]
    [InlineData("TF_BUILD", "##vso[task.setsecret]")]
    public void On_Ci_Every_Secret_Member_With_A_Value_Is_Masked_At_The_Start(string ci, string command)
    {
        SetEnvironment(ci, "true");

        Assert.Equal(0, Run("Announce"));

        var lines = _out.ToString().Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();
        foreach (var value in new[] { Value, "green-giraffe-hums", ProbeBuild.ComputedValue, "orange-otter-naps" })
        {
            Assert.Single(lines, command + value);
            Assert.True(lines.IndexOf(command + value) < 6, value);
        }
        Assert.DoesNotContain(lines, l => l.Contains("TAMP_SECRET_assigned", StringComparison.Ordinal)); // a mask, no new variable
    }

    [Theory]
    [InlineData("Throw")]
    [InlineData("ThrowAndContinue")]
    public void An_Exception_Message_Is_Redacted_In_Console_Events_And_Reporters(string target)
    {
        Assert.NotEqual(0, Run(target, "--events", EventsFile));

        Assert.DoesNotContain(Value, _out.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Value, File.ReadAllText(EventsFile), StringComparison.Ordinal);
        Assert.Contains(ProbeReporter.Seen, s => s.Contains("the server answered: <Secret:probe>, no", StringComparison.Ordinal));
        Assert.DoesNotContain(Value, Everything(), StringComparison.Ordinal);

        var finished = File.ReadLines(EventsFile).Select(l => BuildEventJson.Deserialize(l)!.Payload).OfType<TargetFinishedPayload>().Single();
        Assert.Contains("<Secret:probe>", finished.Reason);
        Assert.Contains("<Secret:probe>", finished.Remedy!.Hint);
    }

    [Fact]
    public void An_Exception_Message_Is_Redacted_On_The_Json_Reporter()
    {
        Assert.NotEqual(0, Run("Throw", "--reporter=json"));

        Assert.Contains("the server answered:", _out.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Value, Everything(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_Reason_For_A_Skip_Is_Redacted()
    {
        Assert.Equal(0, Run("Skip", "--events", EventsFile));

        Assert.Contains(ProbeReporter.Seen, s => s.Contains("<Secret:probe>", StringComparison.Ordinal));
        Assert.DoesNotContain(Value, Everything(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Throw")]
    [InlineData("ThrowAndContinue")]
    public void Failure_And_Skip_Reasons_Are_Redacted_On_Spans(string target)
    {
        var spans = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name.StartsWith("Tamp.Build", StringComparison.Ordinal),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a => { lock (spans) spans.Add(a); },
        };
        ActivitySource.AddActivityListener(listener);

        Run(target);
        Run("Skip");

        lock (spans)
        {
            var text = spans.SelectMany(s => s.TagObjects.Select(t => $"{t.Key}={t.Value}").Append(s.StatusDescription ?? "")).ToList();
            Assert.Contains(text, t => t.Contains("the server answered:", StringComparison.Ordinal));
            Assert.DoesNotContain(text, t => t.Contains(Value, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void Events_A_Target_Emits_Are_Redacted()
    {
        Assert.Equal(0, Run("Announce", "--events", EventsFile));

        var events = File.ReadAllText(EventsFile);
        Assert.Contains("probe.rule", events, StringComparison.Ordinal);
        Assert.DoesNotContain(Value, events, StringComparison.Ordinal);
    }

    [Fact]
    public void A_Secret_No_Command_Lists_Is_Redacted_When_The_Command_Runs()
    {
        Run("Unlisted", "--events", EventsFile);

        Assert.Contains("--key=\\u003CSecret:probe\\u003E", File.ReadAllText(EventsFile), StringComparison.Ordinal);
        Assert.DoesNotContain(Value, Everything(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(Value)]
    [InlineData("tab\"by cat")]
    [InlineData("back\\sl\"ash\\")]
    [InlineData("back\\\"slash")]
    [InlineData("semi;colon,and 100%\"")]
    [InlineData(MultiLine)]
    public void A_Secret_No_Command_Lists_Is_Redacted_In_A_Dry_Run(string value)
    {
        SetEnvironment(Variable, value);

        Assert.Equal(0, Run("Unlisted", "--dry-run"));

        // The value is there twice, as an argument and in the environment, and nothing of it is left around the names.
        var lines = _out.ToString().Split('\n', StringSplitOptions.TrimEntries);
        Assert.Contains(lines, l => l.Trim('"').EndsWith("--key=<Secret:probe>", StringComparison.Ordinal));
        Assert.Contains("  env: PROBE_KEY=<Secret:probe>", _out.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("xy", lines);
    }

    [Fact]
    public void The_Output_Of_A_Command_Target_Code_Runs_Itself_Is_Redacted()
    {
        Assert.Equal(0, Run("Imperative"));

        Assert.Contains("<Secret:probe>", _out.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Value, Everything(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("UnbuildableCommand")]
    [InlineData("UnbuildableCommandOther")]
    public void The_Exception_That_Ends_A_Dry_Run_Is_Redacted(string target)
    {
        Assert.NotEqual(0, Run(target, "--dry-run"));

        Assert.Contains("no command for <Secret:probe>", _error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Value, Everything(), StringComparison.Ordinal);
    }

    /// <summary>A dry run lists the requirements that don't hold, and the commands that can't be built without them.</summary>
    [Theory]
    [InlineData(Value)]
    [InlineData(MultiLine)]
    public void The_Unmet_Requirements_Of_A_Dry_Run_Are_Redacted(string value)
    {
        SetEnvironment(Variable, value);

        Assert.Equal(0, Run("Unmet", "--dry-run"));

        Assert.Contains("refused: <Secret:probe>, no", _out.ToString(), StringComparison.Ordinal);
        Assert.Contains("no command for <Secret:probe>)", _out.ToString(), StringComparison.Ordinal);
        Assert.All(value.Split('\n'), line => Assert.DoesNotContain(line, Everything(), StringComparison.Ordinal));
    }

    [Fact]
    public void An_Unmet_Requirement_Is_Redacted_In_Console_Events_And_Reporters()
    {
        Assert.NotEqual(0, Run("Unmet", "--events", EventsFile));

        Assert.Contains(ProbeReporter.Seen, s => s.Contains("refused: <Secret:probe>, no", StringComparison.Ordinal));
        Assert.DoesNotContain(Value, Everything(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_Secret_The_Build_Script_Assigned_Is_Redacted()
    {
        Assert.NotEqual(0, Run("ThrowAssigned", "--events", EventsFile));

        Assert.Contains("<Secret:assigned>", _out.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("green-giraffe-hums", Everything(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_Exception_Of_A_Reporter_Is_Redacted()
    {
        ProbeReporter.Seen.Clear();
        ProbeReporter.Throws = true;

        TampBuild.Execute<ProbeBuild>(["Throw"]);

        Assert.Contains("could not post with <Secret:probe>", _error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Value, Everything(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("GITHUB_ACTIONS")]
    [InlineData("TF_BUILD")]
    public void On_Ci_A_Multi_Line_Secret_Is_Only_Written_In_Masking_Commands(string ci)
    {
        SetEnvironment(ci, "true");
        SetEnvironment(Variable, MultiLine);

        Assert.Equal(0, Run("Announce"));

        var lines = _out.ToString().Split('\n', StringSplitOptions.TrimEntries);
        Assert.Contains(lines, l => l is "::add-mask::first-line-of-the-probe" or "##vso[task.setsecret]first-line-of-the-probe");
        foreach (var part in MultiLine.Split('\n'))
            Assert.DoesNotContain(lines, l => l.Contains(part, StringComparison.Ordinal)
                && !l.StartsWith("::add-mask::", StringComparison.Ordinal) && !l.StartsWith("##vso[task.setsecret]", StringComparison.Ordinal));
        // The agent fails the step on a multi-line secret variable.
        Assert.DoesNotContain("issecret", _out.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("50%;a]b")]
    [InlineData("50%;a]b\n")]
    public void On_Azure_DevOps_A_Single_Line_Secret_Is_Still_Set_As_A_Secret_Variable(string value)
    {
        SetEnvironment("TF_BUILD", "true");
        SetEnvironment(Variable, value);

        Assert.Equal(0, Run("Announce"));

        Assert.Contains("##vso[task.setvariable variable=TAMP_SECRET_probe;issecret=true]50%AZP25%3Ba%5Db", _out.ToString(), StringComparison.Ordinal);
    }
}
