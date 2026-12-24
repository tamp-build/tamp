using System.Diagnostics;
using Xunit;

namespace Tamp.Cli.Tests;

/// <summary>#305: which processes a Ctrl+C sent to <c>tamp</c> alone is passed on to, and whether there is a build yet.</summary>
public sealed class ProcessTableTests
{
    private const int Dotnet = 10;
    private static readonly ProcessEntry Run = new(Dotnet, 1, 5, "dotnet run --project build/Build.csproj -- Ci");

    [Theory]
    [InlineData("42 (dotnet) S 7 5 5 34816 5 4194304 1 2", 42, 7, 5)]
    [InlineData("42 (a) b (c d) R 7 5 5 0", 42, 7, 5)]
    public void Reads_A_Stat_Line(string stat, int pid, int parent, int group) =>
        Assert.Equal(new ProcessEntry(pid, parent, group, ""), ProcessTable.ParseStat(stat));

    [Theory]
    [InlineData("")]
    [InlineData("42 (dotnet")]
    [InlineData("42 (dotnet) S 7")]
    [InlineData("x (dotnet) S 7 5")]
    public void A_Line_That_Is_No_Stat_Line_Is_Left_Out(string stat) => Assert.Null(ProcessTable.ParseStat(stat));

    [Fact]
    public void Reads_The_Output_Of_Ps() => Assert.Equal(
        [new ProcessEntry(1, 0, 1, "/sbin/launchd"), new ProcessEntry(4210, 77, 4210, "dotnet run --project a b"), new ProcessEntry(9, 1, 9, "")],
        ProcessTable.ParsePs("    1     0     1 /sbin/launchd\n 4210    77  4210 dotnet run --project a b\n    9     1     9\nnot a row\n"));

    [Fact]
    public void The_Tree_Is_The_Descendants_In_The_Same_Group()
    {
        ProcessEntry[] table =
        [
            new(12, 11, 5, "a tool of the build"),
            Run,
            new(11, Dotnet, 5, "build/bin/Build Ci"),
            new(13, Dotnet, 13, "a server that left the group"),
            new(14, 13, 5, "its child"),
            new(15, 1, 5, "somebody else's process in the group"),
        ];
        Assert.Equal([Dotnet, 11, 12], ProcessTable.SameGroupTree(table, Dotnet));
    }

    [Fact]
    public void Without_A_Table_The_Tree_Is_The_Process_Itself() => Assert.Equal([Dotnet], ProcessTable.SameGroupTree([], Dotnet));

    [Theory]
    [InlineData("/repo/build/bin/Debug/net10.0/Build Ci", true)]
    [InlineData("dotnet exec /repo/build/bin/Debug/net10.0/Build.dll Ci", true)]
    [InlineData("/usr/share/dotnet/sdk/11.0.101/MSBuild /nologo /nodemode:8", false)]
    [InlineData("dotnet /usr/share/dotnet/sdk/10.0.100/MSBuild.dll /noautoresponse /nologo /nodemode:1 /nodeReuse:false", false)]
    [InlineData("/usr/bin/sh -c . /tmp/MSBuildTempLd1WqE/tmpf839c1e8.exec.cmd", false)]
    [InlineData("/usr/share/dotnet/sdk/11.0.101/Roslyn/bincore/csc /noconfig @/tmp/x.rsp", false)]
    [InlineData("", false)]          // it is ending
    [InlineData("<defunct>", false)] // the same, as ps puts it
    public void A_Child_That_Works_On_The_Compile_Is_Not_The_Program(string command, bool started) =>
        Assert.Equal(started, ProcessTable.HasStartedProgram([Run, new(11, Dotnet, 5, command)], Dotnet));

    [Fact]
    public void Without_The_Process_In_The_Table_It_Cannot_Be_Told() =>
        Assert.Null(ProcessTable.HasStartedProgram([new(11, Dotnet, 5, "Build")], Dotnet));

    [UnixFact]
    public void The_Real_Table_Has_A_Child_Process_With_Its_Parent()
    {
        using var child = Process.Start(new ProcessStartInfo("/bin/cat") { RedirectStandardInput = true, RedirectStandardOutput = true })!;
        try
        {
            var table = ProcessTable.Read();
            var self = Assert.Single(table, p => p.Pid == Environment.ProcessId);
            Assert.Equal(new ProcessEntry(child.Id, self.Pid, self.Group, "/bin/cat"), Assert.Single(table, p => p.Pid == child.Id) with { Command = "/bin/cat" });
            Assert.Contains(child.Id, ProcessTable.SameGroupTree(table, self.Pid));
            Assert.True(ProcessTable.HasStartedProgram(table, self.Pid));
        }
        finally { child.Kill(); }
    }
}
