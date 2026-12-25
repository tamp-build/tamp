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
    private readonly Func<string, IReadOnlyList<string>, TimeSpan, StopRequest, MigrateRun> _run;

    public BuildProjectInvoker(string buildProject)
        : this(buildProject, (executable, arguments, limit, stop) => MigrateForwarder.CaptureProcess(executable, arguments, limit, stop)) { }

    internal BuildProjectInvoker(string buildProject, Func<string, IReadOnlyList<string>, TimeSpan, MigrateRun> run)
        : this(buildProject, (executable, arguments, limit, _) => run(executable, arguments, limit)) { }

    internal BuildProjectInvoker(string buildProject, Func<string, IReadOnlyList<string>, TimeSpan, StopRequest, MigrateRun> run)
    {
        _buildProject = MigrationWorkspace.For(buildProject).Project; // with the links above the repository resolved
        _run = run;
    }

    internal const string DotnetNotFound =
        "couldn't find dotnet: not the running host, not under DOTNET_ROOT, and not on PATH "
        + "(entries that are relative or inside the working directory are not searched).";

    /// <summary>
    /// How long a run that has to stop gets, from the interrupt to the kill. The build ends itself when its own grace
    /// period is over (the default, or TAMP_SHUTDOWN_TIMEOUT); the kill is for one that does not. Also the limit for sending
    /// the interrupt, which takes a process of its own on Windows.
    /// </summary>
    internal static TimeSpan StopGrace
    {
        get
        {
            TimeSpan own;
            try { own = TampBuild.ResolveShutdownTimeout([], Environment.GetEnvironmentVariable); }
            catch (InvalidOperationException) { own = BuildInterrupt.DefaultGracePeriod; } // the build says so itself
            return (own < LongestGrace ? own : LongestGrace) + BuildInterrupt.ForcedExitSlack + TimeSpan.FromSeconds(3);
        }
    }

    private static readonly TimeSpan LongestGrace = TimeSpan.FromHours(1);

    /// <summary>How long the server waits for a run that has to stop: for the interrupt and the grace period, and a little for the rest.</summary>
    internal static TimeSpan ServerStopLimit => StopGrace * (OperatingSystem.IsWindows() ? 2 : 1) + TimeSpan.FromSeconds(10);

    public (int ExitCode, string Stdout, string Stderr) Run(IReadOnlyList<string> args, CancellationToken cancel = default)
    {
        if (ExecutableLocator.Current.ResolveDotnet() is not { } dotnet)
            return (NotRun, string.Empty, DotnetNotFound);
        // Every tool that starts the build comes through here, so this is the one place it is checked.
        var built = _run(dotnet, BuildGuard.Arguments(_buildProject), ReadLimit, new StopRequest(cancel));
        if (Unfinished(built) is { } unfinished) return (NotRun, string.Empty, unfinished);
        string? framework = null;
        if (BuildGuard.HasNoSingleFramework(_buildProject, built.ExitCode, built.Stdout, built.Stderr))
        {
            var asked = _run(dotnet, BuildGuard.FrameworksArguments(_buildProject), ReadLimit, new StopRequest(cancel));
            if (Unfinished(asked) is { } notAsked) return (NotRun, string.Empty, notAsked);
            var frameworks = BuildGuard.Frameworks(asked.ExitCode, asked.Stdout);
            if (frameworks.Count > 1) return (NotRun, string.Empty, $"{Path.GetFileName(_buildProject)} was not run: {BuildGuard.Several(frameworks)}.");
            if (frameworks.Count == 1)
            {
                framework = frameworks[0];
                built = _run(dotnet, BuildGuard.Arguments(_buildProject, framework), ReadLimit, new StopRequest(cancel));
                if (Unfinished(built) is { } notBuilt) return (NotRun, string.Empty, notBuilt);
            }
        }
        if (BuildGuard.Problem(_buildProject, built.ExitCode, built.Stdout, built.Stderr) is { } refused)
            return (NotRun, string.Empty, RestoreDowngradeDiagnostic.TryDescribe(_buildProject, built.Stdout + "\n" + built.Stderr) is { } downgrade
                ? refused + Environment.NewLine + downgrade : refused); // #119

        // run_target runs the real thing, a deploy perhaps: how long that may take is the build's own business.
        var read = args.Contains("--list") || args.Contains("--plan");
        var limit = read ? ReadLimit : Timeout.InfiniteTimeSpan;
        // No launch profile: it can name another program to start.
        var run = _run(dotnet, ["run", "--no-build", "--no-launch-profile", "--project", _buildProject, .. framework is null ? [] : new[] { "--framework", framework }, "--", .. args], limit,
            new StopRequest(cancel, read ? TimeSpan.Zero : StopGrace)); // nothing to clean up after a list or a plan
        if (run.StartFailure is { } unstarted) return (NotRun, string.Empty, unstarted);
        if (run.TimedOut)
            return (NotRun, string.Empty, $"the build project did not answer within {limit.TotalMinutes:0} minutes and was stopped.");
        if (run.Stopped)
        {
            const string why = "the request was cancelled, or the server is stopping";
            return read ? (NotRun, string.Empty, $"{why}, so the build was stopped.") : (run.ExitCode, run.Stdout, $"{run.Stderr}{Environment.NewLine}tamp mcp: {why}"
                + (run.Interrupted, run.Killed) switch
                {
                    (true, false) => ", so the build was interrupted. It ended by itself.",
                    (true, true) => ", so the build was interrupted, and killed because it had not ended when its grace period was over. Its cleanup targets may not have run.",
                    (false, true) => ", so the build was to be interrupted. That could not be done, and it was killed. Its cleanup targets may not have run.",
                    (false, false) => ", but the build ended by itself before it was interrupted.",
                });
        }
        if (run.OutputIncomplete)
        {
            var why = $"the build project ended with exit code {run.ExitCode}, but {MigrateRun.IncompleteOutput}";
            // A list or a plan is the output. A real run is over and done: its exit code stands (and its events are in a file),
            // or a deploy that succeeded would be taken for one that did not run.
            return read ? (NotRun, string.Empty, why) : (run.ExitCode, run.Stdout, $"{run.Stderr}{Environment.NewLine}tamp mcp: {why} This text may be cut short.");
        }

        // A build can end with -1 itself. For a list or a plan that has to say so, or it would pass for one that was not run.
        if (read && run.ExitCode == NotRun)
            return (NotRun, string.Empty, $"the build ended with exit code {run.ExitCode}. {TampMcpTools.Excerpt(run.Stderr)}");
        return (run.ExitCode, run.Stdout, run.Stderr);

        static string? Unfinished(MigrateRun built) =>
            built.StartFailure is { } notStarted ? notStarted
            : built.Stopped ? "The request was cancelled, or the server is stopping: compiling the build project was stopped. Nothing was run."
            : built.TimedOut ? $"the build project did not compile within {ReadLimit.TotalMinutes:0} minutes and was stopped. Nothing was run."
            : built.OutputIncomplete ? $"the build project was compiled, but {MigrateRun.IncompleteOutput} Nothing was run." : null;
    }
}
