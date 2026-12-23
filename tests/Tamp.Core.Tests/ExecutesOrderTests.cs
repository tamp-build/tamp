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
    public void Every_Kind_Of_Body_Runs_In_Declaration_Order()
    {
        Func<Task<CommandPlan>> asyncPlan = async () => { await Task.Yield(); return Command("async-plan"); };
        Func<Task> asyncCode = async () => { await Task.Yield(); Code("async-code"); };
        Func<IEnumerable<CommandPlan>> plans = () => [Command("plans-1"), Command("plans-2")];

        var result = Run("T", Spec("T", _ => _
            .Executes(asyncPlan)
            .Executes(() => Code("code-1"))
            .Executes(plans)
            .Executes(asyncCode)
            .Executes(() => Command("plan"))
            .Executes(() => Code("code-2"))));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["async-plan", "code-1", "plans-1", "plans-2", "async-code", "plan", "code-2"], Log());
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
