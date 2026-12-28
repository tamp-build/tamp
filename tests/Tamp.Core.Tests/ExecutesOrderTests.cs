using System.IO;
using System.Runtime.InteropServices;
using Xunit;

namespace Tamp.Core.Tests;

/// <summary>
/// #280: chained <c>Executes</c> bodies run in the order they are declared, whether a body is code or
/// returns commands. Every step, command or code, appends its name to one file, so the file is the order.
/// </summary>
public sealed class ExecutesOrderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"tamp-order-{Guid.NewGuid():N}");

    public ExecutesOrderTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { /* best effort */ }
    }

    private void Code(string name) => File.AppendAllText(Path.Combine(_dir, "log.txt"), name + "\n");

    private CommandPlan Command(string name, int exitCode = 0)
        => RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? new CommandPlan { Executable = "cmd.exe", Arguments = ["/c", $"echo {name}>>log.txt& exit {exitCode}"], WorkingDirectory = _dir }
            : new CommandPlan { Executable = "/bin/sh", Arguments = ["-c", $"echo {name}>>log.txt; exit {exitCode}"], WorkingDirectory = _dir };

    private string[] Log()
    {
        var file = Path.Combine(_dir, "log.txt");
        return File.Exists(file) ? File.ReadAllLines(file).Select(l => l.Trim()).ToArray() : [];
    }

    private static TargetSpec Spec(string name, Target target)
        => ((TargetDefinition)target(new TargetDefinition())).Build(name);

    private Target Add(Target soFar, string kind, string name)
    {
        Func<Task> asyncCode = async () => { await Task.Yield(); Code(name); };
        Func<Task<CommandPlan>> asyncCommand = async () => { await Task.Yield(); return Command(name); };
        return _ => kind switch
        {
            "code" => soFar(_).Executes(() => Code(name)),
            "async-code" => soFar(_).Executes(asyncCode),
            "command" => soFar(_).Executes(() => Command(name)),
            "async-command" => soFar(_).Executes(asyncCommand),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
        };
    }

    private static readonly string[] Kinds = ["code", "async-code", "command", "async-command"];

    private static ExecutionResult Run(string root, params TargetSpec[] specs)
        => new Executor(new TargetGraph(specs.ToDictionary(s => s.Name, StringComparer.Ordinal)), output: TextWriter.Null).Run(root);

    [Fact]
    public void Code_After_A_Returned_Command_Runs_After_The_Command()
    {
        var result = Run("T", Spec("T", _ => _
            .Executes(() => Command("report"))
            .Executes(() => Code("zip"))));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["report", "zip"], Log());
    }

    [Fact]
    public void A_Returned_Command_After_Code_Runs_After_The_Code()
    {
        var result = Run("T", Spec("T", _ => _
            .Executes(() => Code("prepare"))
            .Executes(() => Command("use"))));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["prepare", "use"], Log());
    }

    [Fact]
    public void Every_Kind_Of_Body_Runs_Before_And_After_Every_Other()
    {
        Target target = _ => _;
        var written = new List<string>();
        foreach (var (first, second) in Kinds.SelectMany(a => Kinds.Select(b => (a, b))))
            foreach (var kind in new[] { first, second })
            {
                written.Add($"{written.Count}-{kind}");
                target = Add(target, kind, written[^1]);
            }

        var result = Run("T", Spec("T", target));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(written, Log());
    }

    [Theory]
    [InlineData("code")]
    [InlineData("async-code")]
    [InlineData("command")]
    [InlineData("async-command")]
    public void A_Single_Body_Runs_Once(string kind)
    {
        var result = Run("T", Spec("T", Add(_ => _, kind, "only")));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["only"], Log());
    }

    [Fact]
    public void Every_Kind_Of_Body_Runs_In_Declaration_Order()
    {
        Func<Task<CommandPlan>> asyncPlan = async () => { await Task.Yield(); return Command("async-plan"); };
        Func<Task> asyncCode = async () => { await Task.Yield(); Code("async-code"); };
        Func<IEnumerable<CommandPlan>> plans = () => [Command("plans-1"), Command("plans-2")];
        Func<Task<IEnumerable<CommandPlan>>> asyncPlans = async () => { await Task.Yield(); return [Command("async-plans-1"), Command("async-plans-2")]; };
        Func<CancellationToken, Task> cancellable = async ct => { await Task.Yield(); Code("cancellable"); };

        var result = Run("T", Spec("T", _ => _
            .Executes(asyncPlan)
            .Executes(() => Code("code-1"))
            .Executes(plans)
            .Executes(asyncCode)
            .Executes(asyncPlans)
            .Executes(cancellable)
            .Executes(() => Command("plan"))
            .Executes(() => Code("code-2"))));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["async-plan", "code-1", "plans-1", "plans-2", "async-code", "async-plans-1", "async-plans-2", "cancellable", "plan", "code-2"], Log());
    }

    [Fact]
    public void A_Failed_Command_Stops_The_Bodies_After_It()
    {
        var result = Run("T", Spec("T", _ => _
            .Executes(() => Command("fails", exitCode: 3))
            .Executes(() => Code("after"))));

        Assert.Equal(3, result.ExitCode);
        Assert.Equal(["fails"], Log());
    }

    [Fact]
    public void Under_Continue_The_Bodies_After_A_Failed_Command_Run_And_The_Target_Still_Fails()
    {
        var result = Run("T", Spec("T", _ => _
            .FailureMode(FailureMode.Continue)
            .Executes(() => Command("fails", exitCode: 3))
            .Executes(() => Code("after"))));

        Assert.Equal(3, result.ExitCode);
        Assert.Equal(["fails", "after"], Log());
    }

    [Theory]
    [InlineData(false, FailureMode.Fatal)]
    [InlineData(true, FailureMode.Fatal)]
    [InlineData(false, FailureMode.Continue)]
    [InlineData(true, FailureMode.Continue)]
    public void Nothing_Runs_After_A_Body_That_Throws(bool isAsync, FailureMode mode)
    {
        Action throws = () => throw new InvalidOperationException("boom");
        Func<Task> throwsLater = async () => { await Task.Yield(); throw new InvalidOperationException("boom"); };

        var result = Run("T", Spec("T", _ =>
        {
            _.FailureMode(mode).Executes(() => Command("before"));
            if (isAsync) _.Executes(throwsLater); else _.Executes(throws);
            return _.Executes(() => Command("after-command")).Executes(() => Code("after-code"));
        }));

        Assert.Equal(1, result.ExitCode);
        Assert.Equal("boom", Assert.Single(result.ExecutionRecords).FailureReason);
        Assert.Equal(["before"], Log());
    }

    [Theory]
    [InlineData(FailureMode.Fatal)]
    [InlineData(FailureMode.Continue)]
    public void Nothing_Runs_After_A_Blocked_Command(FailureMode mode)
    {
        var spec = Spec("T", _ => _
            .FailureMode(mode)
            .Executes(() => Code("before"))
            .Executes(() => Command("blocked") with { RequiredCapability = CapabilityTier.SideEffectful })
            .Executes(() => Code("after-code"))
            .Executes(() => Command("after-command")));

        var result = Enforced(spec);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(TargetStatus.Failed, Assert.Single(result.ExecutionRecords).Status);
        Assert.Equal(["before"], Log());
    }

    [Fact]
    public void Nothing_Runs_After_A_Blocked_Command_Of_A_Failure_Handler()
    {
        Enforced(
            Spec("T", _ => _.Executes(void () => throw new InvalidOperationException("boom"))),
            Spec("Handler", _ => _
                .OnFailureOf("T")
                .Executes(() => Command("collect"))
                .Executes(() => Command("blocked") with { RequiredCapability = CapabilityTier.SideEffectful })
                .Executes(() => Code("after"))));

        Assert.Equal(["collect"], Log());
    }

    private static ExecutionResult Enforced(params TargetSpec[] specs) =>
        new Executor(new TargetGraph(specs.ToDictionary(s => s.Name, StringComparer.Ordinal)), output: TextWriter.Null, capabilityMode: CapabilityMode.Agent)
            .Run(specs[0].Name);

    /// <summary>A secret a command lists is hidden from then on, so in what the code below the command says too.</summary>
    [Fact]
    public void Code_After_A_Command_Can_Not_Show_The_Secret_The_Command_Listed()
    {
        const string value = "purple-elephant-sings";
        var console = new StringWriter();
        var spec = Spec("T", _ => _
            .Executes(() => Command("login") with { Secrets = [new Secret("Token", value)] })
            .Executes(void () => throw new InvalidOperationException($"the server refused {value}")));

        var result = new Executor(new TargetGraph(new Dictionary<string, TargetSpec> { ["T"] = spec }), output: console).Run("T");

        Assert.Equal("the server refused <Secret:Token>", Assert.Single(result.ExecutionRecords).FailureReason);
        Assert.Contains("the server refused <Secret:Token>", console.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(value, console.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_Dry_Run_Lists_The_Commands_In_The_Order_Of_A_Run_And_Runs_Nothing()
    {
        Target target = _ => _;
        foreach (var (kind, i) in new[] { "async-command", "command", "code", "command", "async-command", "async-command", "async-code", "command" }.Select((k, i) => (k, i)))
            target = Add(target, kind, $"step-{i}");
        var graph = new TargetGraph(new Dictionary<string, TargetSpec> { ["T"] = Spec("T", target) });
        var console = new StringWriter();

        var dry = new Executor(graph, ExecutionMode.DryRun, console).Run("T");

        Assert.Empty(Log());
        Assert.Equal(3, dry.CommandPlansPrinted);
        // Each command, and each line about commands that a dry run can't show, where a run has them.
        string[] expected = ["1 async body", "echo step-1", "echo step-3", "2 async bodies", "echo step-7"];
        var at = expected.Select(e => console.ToString().IndexOf(e, StringComparison.Ordinal)).ToArray();
        Assert.True(at.All(i => i >= 0) && at.SequenceEqual(at.Order()), console.ToString());

        new Executor(graph, output: TextWriter.Null).Run("T");
        Assert.Equal(Enumerable.Range(0, 8).Select(i => $"step-{i}"), Log());
    }

    [Fact]
    public void A_Dry_Run_Lists_The_Bodies_After_One_That_An_Unmet_Requirement_Stops()
    {
        var console = new StringWriter();
        var spec = Spec("T", _ => _
            .Requires(() => false)
            .Executes(() => Command("first"))
            .Executes(CommandPlan () => throw new InvalidOperationException("no version"))
            .Executes(() => Command("last")));

        var result = new Executor(new TargetGraph(new Dictionary<string, TargetSpec> { ["T"] = spec }), ExecutionMode.DryRun, console).Run("T");

        Assert.Equal((0, 2), (result.ExitCode, result.CommandPlansPrinted));
        var at = new[] { "echo first", "a command could not be built", "echo last" }.Select(e => console.ToString().IndexOf(e, StringComparison.Ordinal)).ToArray();
        Assert.True(at.All(i => i >= 0) && at.SequenceEqual(at.Order()), console.ToString());
    }

    [Fact]
    public void A_Plan_Lists_The_Target_And_Asks_No_Body()
    {
        var console = new StringWriter();
        var spec = Spec("T", _ => _.Executes(() => { Code("asked"); return Command("command"); }).Executes(() => Code("code")));

        var result = new Executor(new TargetGraph(new Dictionary<string, TargetSpec> { ["T"] = spec }), ExecutionMode.Plan, console).Run("T");

        Assert.Equal(0, result.ExitCode);
        Assert.Empty(Log());
        Assert.Contains("Plan for 'T' (1 target)", console.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void In_A_Failure_Handler_The_Next_Body_Runs_After_A_Failed_Command()
    {
        var result = Run("T",
            Spec("T", _ => _.Executes(void () => throw new InvalidOperationException("boom"))),
            Spec("Handler", _ => _
                .OnFailureOf("T")
                .Executes(() => new[] { Command("collect", exitCode: 3), Command("same-body") })
                .Executes(() => Code("send"))));

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(["collect", "send"], Log());
    }

    [Fact]
    public void A_Failure_Handler_Runs_Its_Bodies_In_Declaration_Order()
    {
        var result = Run("T",
            Spec("T", _ => _.Executes(void () => throw new InvalidOperationException("boom"))),
            Spec("Handler", _ => _
                .OnFailureOf("T")
                .Executes(() => Command("collect"))
                .Executes(() => Code("send"))));

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(["collect", "send"], Log());
    }

    [Fact]
    public void A_Spec_Built_By_Hand_Has_No_Declaration_Order_And_Runs_Code_First()
    {
        // TargetSpec is public and has one list per kind of body; without the fluent chain nothing says how they
        // interleave, so the order such a spec always had is kept.
        var byHand = new TargetSpec { Name = "T", PlanFactories = [() => [Command("plan")]], Actions = [() => Code("code")] };
        Run("T", byHand);
        Assert.Equal(["code", "plan"], Log());
    }

    [Fact]
    public void A_Body_Added_To_A_Copied_Spec_Is_Not_Lost()
    {
        var spec = Spec("T", _ => _.Executes(() => Command("plan")));
        Run("T", spec with { Actions = [() => Code("added")] });
        Assert.Equal(["added", "plan"], Log());
    }
}
