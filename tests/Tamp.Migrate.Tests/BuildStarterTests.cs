using System.Collections;
using Tamp.Migrate.Verify;
using Xunit;

namespace Tamp.Migrate.Tests;

/// <summary>What is made of a run with <c>--list</c>, from canned output (tamp-build/tamp#281). Real runs are in <see cref="BuildStartTests"/>.</summary>
public sealed class BuildStarterTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "repo");

    private static BuildStart Read(int exit, string stderr, params (string Name, string Value)[] environment) =>
        BuildStarter.Read(exit, stderr.Replace("{root}", Root + Path.DirectorySeparatorChar, StringComparison.Ordinal), Root, new Hashtable(environment.ToDictionary(e => e.Name, e => e.Value)));

    private static string Message(string message, params (string, string)[] environment) =>
        Read(134, $"Unhandled exception. System.Exception: {message}\n   at Build..ctor()\n", environment).Message!;

    [Fact]
    public void Exit_Zero_Is_A_Start_Whatever_Was_Printed() =>
        Assert.Equal(new BuildStart { Outcome = StartOutcome.Started }, Read(0, "warning: Target 'X' is marked Internal\n"));

    [Theory]
    [InlineData("Unhandled exception. System.ArgumentException: Target 'A': DependsOn() expects … (Parameter 'target')\r\n   at Tamp.X()\r\n",
        "System.ArgumentException", "Target 'A': DependsOn() expects … (Parameter 'target')")]
    // What a constructor throws, and a static initializer: the wrapper says nothing.
    [InlineData("Unhandled exception. System.Reflection.TargetInvocationException: Exception has been thrown by the target of an invocation.\n ---> System.FormatException: bad\n   at Build..ctor()\n   --- End of inner exception stack trace ---\n", "System.FormatException", "bad")]
    [InlineData("Unhandled exception. System.Reflection.TargetInvocationException: x\n ---> System.TypeInitializationException: y\n ---> Acme.Outer+Nested: z\n ---> System.Exception: deeper\n", "Acme.Outer+Nested", "z")]
    // One that says something itself is the answer, and its message is one line.
    [InlineData("Unhandled exception. System.InvalidOperationException: first\nsecond\n ---> System.Exception: inner\n", "System.InvalidOperationException", "first")]
    [InlineData("Unhandled exception. Acme.Silent\n   at X()\n", "Acme.Silent", "")]
    // The last one: the build can print one of its own before.
    [InlineData("Unhandled exception. System.A: printed\nUnhandled exception. System.B: real\n", "System.B", "real")]
    public void An_Exception_Is_Named_With_Its_Message(string stderr, string type, string message)
    {
        var start = Read(134, stderr);

        Assert.Equal((StartOutcome.Failed, 134, type, message, null), (start.Outcome, start.ExitCode, start.ExceptionType, start.Message, start.Reason));
    }

    [Fact]
    public void What_Tamp_Catches_And_Prints_Is_An_InvalidOperationException()
    {
        var start = Read(1, "tamp: printed by the build\ntamp: Ambiguous component target 'X'.\n");

        Assert.Equal(("System.InvalidOperationException", "Ambiguous component target 'X'."), (start.ExceptionType, start.Message));
    }

    /// <summary>Anything else it printed can be anything: it is not repeated.</summary>
    [Theory]
    [InlineData(2, "tamp: hunter2\n")]
    [InlineData(1, "error: hunter2\n")]
    public void Without_An_Exception_Only_The_Exit_Code_Is_Said(int exit, string stderr)
    {
        var start = Read(exit, stderr);

        Assert.Equal((StartOutcome.Failed, null, null), (start.Outcome, start.ExceptionType, start.Message));
        Assert.StartsWith($"It exited with code {exit} and named no exception.", start.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", start.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void No_Value_Of_An_Environment_Variable_Is_In_A_Message()
    {
        Assert.Equal("from value '(value of KEY)': not a number", Message("from value 'hunter2': not a number", ("KEY", "hunter2"), ("OTHER", "x")));
        // The longest of the values that fit, and nothing is replaced in a replacement.
        Assert.Equal("(value of LONG) (value of SHORT)", Message("hunter2-and-more hunter2", ("SHORT", "hunter2"), ("LONG", "hunter2-and-more"), ("WORD", "value")));
        // Part of a connection string, and the first line of a key.
        Assert.Equal("login failed: (value of DB)", Message("login failed: correct-horse", ("DB", "Server=db;Password=correct-horse")));
        Assert.Equal("not a key: (value of PEM)", Message("not a key: -----BEGIN KEY-----\nMIIB", ("PEM", "-----BEGIN KEY-----\r\nMIIB\r\n")));
        Assert.Equal("401 from https://(withheld)@feed.example/v3", Message("401 from https://me:pw@feed.example/v3"));
    }

    [Fact]
    public void A_Message_Is_Relative_To_The_Repository_And_Not_Endless()
    {
        Assert.Equal("Could not find 'eng/x.json'.", Message("Could not find '{root}eng/x.json'.", ("WORKSPACE", Root)));
        Assert.Equal(601, Message(new string('x', 5000)).Length);
    }

    /// <summary>No time is left for the run, or for anything.</summary>
    [Fact]
    public void A_Compile_That_Used_Up_The_Time_Leaves_The_Start_Not_Verified()
    {
        var calls = 0;
        var start = new BuildStarter((_, _, _, _) =>
        {
            calls++;
            return new DotnetBuildCompiler.Finished(-1, "", "", TimedOut: true);
        }).Start(Root, Path.Combine(Root, "build", "_build.csproj"), TimeSpan.Zero);

        Assert.Equal((StartOutcome.NotVerified, 1), (start.Outcome, calls));
        Assert.Contains("--verify-timeout", start.Reason, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ <TargetFrameworks> (#346)

    // dotnet, as it answers for a project with these frameworks. The guard's own check fails here, which is after the point:
    // what it says of a real build is in BuildStartTests.
    private static (BuildStart Start, List<string> Calls) StartWith(string frameworks, int exit = 0)
    {
        var project = Path.Combine(Root, "build", "_build.csproj");
        var calls = new List<string>();
        var start = new BuildStarter((_, arguments, _, _) =>
        {
            calls.Add(string.Join(' ', arguments).Replace(project, "P", StringComparison.Ordinal));
            if (arguments[0] == "msbuild") return new(exit, $"{{\"Properties\":{{\"TargetFrameworks\":\"{frameworks}\",\"TargetFramework\":\"\"}}}}", "", TimedOut: false);
            return arguments.Contains("-f") ? new(1, "", $"{project} : error CS0103: x\n", TimedOut: false) : new(1, "", $"{project} : error MSB4057: The target \"ComputeRunArguments\" does not exist in the project.\n", TimedOut: false);
        }).Start(Root, project, TimeSpan.FromMinutes(1));
        return (start, calls);
    }

    [Theory]
    [InlineData("net10.0", "net10.0")]
    [InlineData(" net10.0 ; ", "net10.0")]
    [InlineData("net11.0;net10.0", "net11.0")]
    public void A_Project_With_TargetFrameworks_Is_Checked_For_The_First(string frameworks, string first)
    {
        var (start, calls) = StartWith(frameworks);

        Assert.Equal(["build", "msbuild", "build"], calls.Select(c => c.Split(' ')[0]));
        Assert.StartsWith($"build P -f {first} ", calls[2], StringComparison.Ordinal);
        Assert.Equal(StartOutcome.NotVerified, start.Outcome); // refused by the check, so not run
    }

    /// <summary>No answer, or none that is the name of a framework: as before, it is not run.</summary>
    [Theory]
    [InlineData("", 0)]
    [InlineData("net10.0", 1)]
    [InlineData("--property:X=1", 0)]
    public void Without_A_Framework_To_Name_It_Is_Not_Run(string frameworks, int exit)
    {
        var (start, calls) = StartWith(frameworks, exit);

        Assert.Equal(["build", "msbuild"], calls.Select(c => c.Split(' ')[0]));
        Assert.Equal(StartOutcome.NotVerified, start.Outcome);
        Assert.Contains("MSB4057", start.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_Dotnet_That_Can_Not_Be_Started_Leaves_The_Start_Not_Verified()
    {
        var start = new BuildStarter((_, _, _, _) => throw new System.ComponentModel.Win32Exception("hunter2")).Start(Root, Path.Combine(Root, "_build.csproj"), TimeSpan.FromMinutes(1));

        Assert.Equal((StartOutcome.NotVerified, "dotnet couldn't be started (Win32Exception), so the build was not started."), (start.Outcome, start.Reason));
    }
}
