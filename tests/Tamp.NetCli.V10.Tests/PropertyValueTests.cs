using System.Text.Json.Nodes;
using Xunit;

namespace Tamp.NetCli.V10.Tests;

/// <summary>
/// #271: MSBuild rejected <c>-p:NoWarn=A;B</c>. What a value turns into is MSBuild's decision, so the values here go
/// through the real <c>dotnet msbuild</c> (SDK 10 when it is installed, else the newest one) and are read back.
/// </summary>
public sealed class PropertyValueTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tamp-netcli10-props-" + Guid.NewGuid().ToString("N")[..8]);

    public PropertyValueTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    /// <summary>What the build script passes, what the project must see, and how many items <c>Include="$(P)"</c> makes of it.</summary>
    private static readonly (string Passed, string Seen, int Items)[] Values =
    [
        ("CS1591;CS1573", "CS1591;CS1573", 2),
        ("a,b", "a,b", 1),
        ("a;b,c;d e", "a;b,c;d e", 3),
        ("a=b", "a=b", 1),
        ("X=1;Y=2", "X=1;Y=2", 2),
        ("two words", "two words", 1),
        ("say \"hi\"", "say \"hi\"", 1),
        ("N=\"a b\";M", "N=\"a b\";M", 2),
        ("\"a\";\"b\"", "\"a\";\"b\"", 2),
        ("50%", "50%", 1),
        ("50%;a", "50%;a", 2),
        (@"C:\out dir\", @"C:\out dir\", 1),
        (@"a;C:\out dir\", @"a;C:\out dir\", 2),
        (@"a;C:\out\\", @"a;C:\out\\", 2),
        (@"\\server\x;b", @"\\server\x;b", 2),
        ("a;b\"", "a;b\"", 2),
        ("", "", 0),

        // Written to get around the bug, or to use MSBuild's own escapes: unchanged.
        ("A%3BB", "A;B", 1),
        ("A%3BB;C", "A;B;C", 2),
        ("a%2Cb", "a,b", 1),
        ("%2541", "%41", 1),
        ("\"A;B\"", "A;B", 2),
        ("A\";\"B", "A;B", 2),
        ("\"C:\\out dir\"", @"C:\out dir", 1),
    ];

    [Fact]
    public void A_Project_Sees_The_Value_The_Build_Script_Passed()
    {
        var plan = DotNet.Build(s =>
        {
            for (var i = 0; i < Values.Length; i++) s.SetProperty($"P{i}", Values[i].Passed);
        });

        var seen = Evaluate(plan);

        Assert.Equal(
            Values.Select(v => $"{v.Passed} -> {v.Seen} ({v.Items})"),
            Values.Select((v, i) => $"{v.Passed} -> {seen["Properties"]![$"P{i}"]} ({seen["Items"]![$"I{i}"]!.AsArray().Count})"));
    }

    [Fact]
    public void Every_Verb_Passes_Properties_The_Same_Way()
    {
        foreach (var plan in new[]
        {
            DotNet.Build(s => s.SetProperty("NoWarn", "A;B")),
            DotNet.Pack(s => s.SetProperty("NoWarn", "A;B")),
            DotNet.Publish(s => s.SetProperty("NoWarn", "A;B")),
            DotNet.Test(s => s.SetProperty("NoWarn", "A;B")),
        })
            Assert.Equal("-p:NoWarn=\"A;B\"", Assert.Single(plan.Arguments, a => a.StartsWith("-p:", StringComparison.Ordinal)));
    }


    private JsonNode Evaluate(CommandPlan build)
    {
        var items = string.Concat(Values.Select((_, i) => $"<I{i} Include=\"$(P{i})\" />"));
        File.WriteAllText(Path.Combine(_dir, "p.proj"), $"<Project><ItemGroup>{items}</ItemGroup><Target Name=\"Build\" /></Project>");
        var ownSdk = InstalledSdkMajors().Contains(10);
        if (ownSdk)
            File.WriteAllText(Path.Combine(_dir, "global.json"), """{"sdk":{"version":"10.0.100","rollForward":"latestFeature"}}""");

        var result = Dotnet(
        [
            "msbuild", "p.proj", "-nologo",
            .. build.Arguments.Where(a => a.StartsWith("-p:", StringComparison.Ordinal)),
            .. Values.SelectMany((_, i) => new[] { $"-getProperty:P{i}", $"-getItem:I{i}" }),
            "-getProperty:MSBuildToolsPath",
        ]);
        Assert.True(result.ExitCode == 0, result.StdoutText + result.StderrText);
        var seen = JsonNode.Parse(result.StdoutText)!;
        if (ownSdk) Assert.Contains("10.0.", Path.GetFileName(((string)seen["Properties"]!["MSBuildToolsPath"]!).TrimEnd('/', '\\')), StringComparison.Ordinal);
        return seen;
    }

    private HashSet<int> InstalledSdkMajors() =>
        [.. Dotnet(["--list-sdks"]).StdoutText.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => int.Parse(l.Split('.')[0]))];

    private CaptureResult Dotnet(IReadOnlyList<string> arguments) =>
        ProcessRunner.Capture(new CommandPlan { Executable = "dotnet", Arguments = arguments, WorkingDirectory = _dir });
}
