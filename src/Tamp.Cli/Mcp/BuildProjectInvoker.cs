namespace Tamp.Cli.Mcp;

/// <summary>
/// Real <see cref="IBuildInvoker"/>: shells to the located build project via
/// <c>dotnet run --project &lt;build&gt; -- …</c> (the same dispatch the CLI already uses),
/// capturing stdout/stderr so the MCP stdio channel stays clean. The build gets no standard input: ours is the
/// protocol's other half, and a build that read a line of it would take a request away from the server.
/// </summary>
internal sealed class BuildProjectInvoker : IBuildInvoker
{
    /// <summary>How long a build may take to list or plan its targets, compiling it included.</summary>
    internal static readonly TimeSpan ReadLimit = TimeSpan.FromMinutes(10);

    private readonly string _buildProject;
    private readonly Func<string, IReadOnlyList<string>, TimeSpan, MigrateRun> _run;

    public BuildProjectInvoker(string buildProject) : this(buildProject, MigrateForwarder.CaptureProcess) { }

    internal BuildProjectInvoker(string buildProject, Func<string, IReadOnlyList<string>, TimeSpan, MigrateRun> run)
    {
        _buildProject = buildProject;
        _run = run;
    }

    internal const string DotnetNotFound =
        "couldn't find dotnet: not the running host, not under DOTNET_ROOT, and not on PATH "
        + "(entries that are relative or inside the working directory are not searched).";

    public (int ExitCode, string Stdout, string Stderr) Run(IReadOnlyList<string> args)
    {
        if (ExecutableLocator.Current.ResolveDotnet() is not { } dotnet)
            return (-1, string.Empty, DotnetNotFound);
        // run_target runs the real thing, a deploy perhaps: how long that may take is the build's own business.
        var limit = args.Contains("--list") || args.Contains("--plan") ? ReadLimit : Timeout.InfiniteTimeSpan;
        var run = _run(dotnet, ["run", "--project", _buildProject, "--", .. args], limit);
        if (run.StartFailure is { } why) return (-1, string.Empty, why);
        if (run.TimedOut)
            return (-1, string.Empty, $"the build project did not answer within {limit.TotalMinutes:0} minutes and was stopped.");

        var stderrText = run.Stderr;
        if (run.ExitCode != 0
            && RestoreDowngradeDiagnostic.TryDescribe(_buildProject, run.Stdout + "\n" + stderrText) is { } diagnostic)
            stderrText += Environment.NewLine + diagnostic + Environment.NewLine;   // #119
        return (run.ExitCode, run.Stdout, stderrText);
    }
}
