namespace Tamp.Cli.Mcp;

/// <summary>
/// Real <see cref="IBuildInvoker"/>: shells to the located build project via
/// <c>dotnet run --project &lt;build&gt; -- …</c> (the same dispatch the CLI already uses), once <see cref="BuildGuard"/>
/// has compiled it and shown that it is a Tamp build,
/// capturing stdout/stderr so the MCP stdio channel stays clean. The build gets no standard input: ours is the
/// protocol's other half, and a build that read a line of it would take a request away from the server.
/// </summary>
internal sealed class BuildProjectInvoker : IBuildInvoker
{
    /// <summary>How long a build may take to list or plan its targets, compiling it included.</summary>
    internal static readonly TimeSpan ReadLimit = TimeSpan.FromMinutes(10);

    /// <summary>The exit code for a build that was not run, or not to its end; the reason is where standard error goes.</summary>
    internal const int NotRun = -1;

    private readonly string _buildProject;
    private readonly Func<string, IReadOnlyList<string>, TimeSpan, MigrateRun> _run;

    public BuildProjectInvoker(string buildProject) : this(buildProject, MigrateForwarder.CaptureProcess) { }

    internal BuildProjectInvoker(string buildProject, Func<string, IReadOnlyList<string>, TimeSpan, MigrateRun> run)
    {
        _buildProject = MigrationWorkspace.For(buildProject).Project; // with the links above the repository resolved
        _run = run;
    }

    internal const string DotnetNotFound =
        "couldn't find dotnet: not the running host, not under DOTNET_ROOT, and not on PATH "
        + "(entries that are relative or inside the working directory are not searched).";

    public (int ExitCode, string Stdout, string Stderr) Run(IReadOnlyList<string> args)
    {
        if (ExecutableLocator.Current.ResolveDotnet() is not { } dotnet)
            return (NotRun, string.Empty, DotnetNotFound);
        // Every tool that starts the build comes through here, so this is the one place it is checked.
        var built = _run(dotnet, BuildGuard.Arguments(_buildProject), ReadLimit);
        if (built.StartFailure is { } notStarted) return (NotRun, string.Empty, notStarted);
        if (built.TimedOut) return (NotRun, string.Empty, $"the build project did not compile within {ReadLimit.TotalMinutes:0} minutes and was stopped. Nothing was run.");
        if (built.OutputIncomplete) return (NotRun, string.Empty, $"the build project was compiled, but {MigrateRun.IncompleteOutput} Nothing was run.");
        if (BuildGuard.Problem(_buildProject, built.ExitCode, built.Stdout, built.Stderr) is { } refused)
            return (NotRun, string.Empty, RestoreDowngradeDiagnostic.TryDescribe(_buildProject, built.Stdout + "\n" + built.Stderr) is { } downgrade
                ? refused + Environment.NewLine + downgrade : refused); // #119

        // run_target runs the real thing, a deploy perhaps: how long that may take is the build's own business.
        var read = args.Contains("--list") || args.Contains("--plan");
        var limit = read ? ReadLimit : Timeout.InfiniteTimeSpan;
        // No launch profile: it can name another program to start.
        var run = _run(dotnet, ["run", "--no-build", "--no-launch-profile", "--project", _buildProject, "--", .. args], limit);
        if (run.StartFailure is { } unstarted) return (NotRun, string.Empty, unstarted);
        if (run.TimedOut)
            return (NotRun, string.Empty, $"the build project did not answer within {limit.TotalMinutes:0} minutes and was stopped.");
        if (run.OutputIncomplete)
        {
            var why = $"the build project ended with exit code {run.ExitCode}, but {MigrateRun.IncompleteOutput}";
            // A list or a plan is the output. A real run is over and done: its exit code stands (and its events are in a file),
            // or a deploy that succeeded would be taken for one that did not run.
            return read ? (NotRun, string.Empty, why) : (run.ExitCode, run.Stdout, $"{run.Stderr}{Environment.NewLine}tamp mcp: {why} This text may be cut short.");
        }

        return (run.ExitCode, run.Stdout, run.Stderr);
    }
}
