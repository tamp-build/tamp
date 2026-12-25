using System.Diagnostics;
using System.Reflection;

namespace Tamp.Cli;

/// <summary>
/// <c>tamp migrate &lt;source&gt; …</c> (ADR 0021): runs the <c>Tamp.Migrate</c> tool at this CLI's own version
/// through <c>dotnet tool execute</c>, so the <c>tamp</c> tool every CI run installs doesn't carry Roslyn for a
/// one-off job. Everything after <c>migrate</c> is the tool's, <c>--help</c> and <c>--version</c> too.
/// </summary>
internal static class MigrateForwarder
{
    internal const string PackageId = "Tamp.Migrate";
    private const int ExitDispatchFailed = 3;

    /// <summary>
    /// Whether a <c>dotnet tool execute</c> exit code means the tool itself never ran. Tamp.Migrate's own codes
    /// (<see cref="Tamp.Migrate.MigrateExitCodes"/>: success, usage, a dirty working tree, and <c>--verify</c>'s
    /// unflagged errors / could not be verified) mean it ran and has already said what it found, so
    /// <see cref="WhyItDidNotRun"/> would be noise under a correct message. That file is the tool's own, linked into
    /// this project, so a code added there is recognised here without a second edit.
    /// </summary>
    internal static bool DispatchFailed(int exitCode) => !Tamp.Migrate.MigrateExitCodes.All.Contains(exitCode);

    /// <summary>The same for a finished run: one that was interrupted has not failed for want of an SDK, whatever its exit code.</summary>
    internal static bool DispatchFailed(ForegroundProcess.Outcome tool) => !tool.Interrupted && DispatchFailed(tool.ExitCode);

    public static int Run(IReadOnlyList<string> args)
    {
        if (ExecutableLocator.Current.ResolveDotnet() is not { } dotnet)
        {
            Console.Error.WriteLine($"tamp: {Mcp.BuildProjectInvoker.DotnetNotFound}");
            return ExitDispatchFailed;
        }

        try
        {
            if (ForegroundProcess.Run(StartInfo(dotnet, args)) is not { } tool)
            {
                Console.Error.WriteLine("tamp: failed to start dotnet.");
                return ExitDispatchFailed;
            }
            if (DispatchFailed(tool))
            {
                Console.Error.WriteLine();
                Console.Error.WriteLine(WhyItDidNotRun(tool.ExitCode, SdkVersion(dotnet)));
            }
            return tool.ExitCode;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"tamp: couldn't run {PackageId}: {ex.Message}");
            return ExitDispatchFailed;
        }
    }

    /// <summary>The run on this process's own console, or on what it has instead of one.</summary>
    internal static ProcessStartInfo StartInfo(string dotnet, IReadOnlyList<string> args) =>
        new(dotnet, Arguments(PackageVersion, args, confirmed: NobodyToAsk)) { UseShellExecute = false };

    /// <summary>
    /// Whether nobody would see or answer the question the SDK may ask before the download (<see cref="Arguments"/>). In
    /// that case the SDK does not ask, and exits 1.
    /// </summary>
    private static bool NobodyToAsk =>
        Console.IsOutputRedirected || Console.IsInputRedirected || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI"));

    /// <summary>The SDK that <c>dotnet</c> uses in this directory, which global.json may have chosen; null when there is none.</summary>
    private static string? SdkVersion(string dotnet) =>
        CaptureProcess(dotnet, ["--version"], TimeSpan.FromSeconds(30)) is { ExitCode: 0 } run ? run.Stdout.Trim() : null;

    /// <summary>
    /// What to add to the message <c>dotnet tool execute</c> has printed. An SDK before 10 does not have the command, and
    /// cannot install the tool either: the package has no files for its framework.
    /// </summary>
    internal static string WhyItDidNotRun(int exitCode, string? sdkVersion) =>
        int.TryParse(sdkVersion?.Split('.')[0], out var major) && major < 10
            ? $"""
              tamp: `tamp migrate` runs {PackageId} {PackageVersion} with `dotnet tool execute`, which needs the .NET 10 SDK or newer. The SDK used here is {sdkVersion}.
                If a newer one is installed too, a global.json chose this one. Then run it from a directory outside the repository:
                tamp migrate nuke --root <the repository>
              """
            : $"tamp: {PackageId} {PackageVersion} could not be downloaded or started (`dotnet tool execute` exited {exitCode}), or it crashed. The message above says why.";

    /// <summary>This tool's own version, with the commit it was built from when that is recorded.</summary>
    internal static string CliVersion =>
        System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(MigrateForwarder).Assembly)?.InformationalVersion ?? PackageVersion;

    /// <summary>
    /// The same dispatch for a caller that must not share its console with the tool: <c>tamp mcp</c>, whose
    /// standard output is the MCP transport. The tool gets no standard input (ours is the transport's other
    /// half) and everything it prints is captured, never written through. Past <paramref name="timeout"/> the
    /// process tree is stopped, and so it is when <paramref name="cancel"/> is.
    /// </summary>
    public static MigrateRun Capture(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken cancel = default) =>
        CaptureWith((executable, arguments, limit) => CaptureProcess(executable, arguments, limit, new StopRequest(cancel)), args, timeout);

    internal static MigrateRun CaptureWith(Func<string, IReadOnlyList<string>, TimeSpan, MigrateRun> run, IReadOnlyList<string> args, TimeSpan timeout) =>
        ExecutableLocator.Current.ResolveDotnet() is { } dotnet
            ? run(dotnet, Arguments(PackageVersion, args, confirmed: true), timeout)
            : MigrateRun.NotStarted(Mcp.BuildProjectInvoker.DotnetNotFound);

    /// <summary><see cref="Capture"/> for a given executable and its whole argument list.</summary>
    internal static MigrateRun CaptureProcess(string executable, IReadOnlyList<string> arguments, TimeSpan timeout, StopRequest stop = default) =>
        CaptureProcess(executable, arguments, timeout, ProcessOutput.AfterTheEnd, stream => stream, stop);

    /// <summary>
    /// The same with <paramref name="afterTheEnd"/> as the wait for the rest of the output, each stream read <paramref name="through"/>
    /// something else, and <paramref name="interrupt"/> in place of the real one (tests).
    /// </summary>
    internal static MigrateRun CaptureProcess(string executable, IReadOnlyList<string> arguments, TimeSpan timeout, TimeSpan afterTheEnd, Func<TextReader, TextReader> through, StopRequest stop = default,
        Func<Process, TimeSpan, bool>? interrupt = null)
    {
        if (stop.Token.IsCancellationRequested) return MigrateRun.NotStarted("The request was cancelled, or the server is stopping. Nothing was run.");
        var psi = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in arguments) psi.ArgumentList.Add(a);
        SdkVariables.Record(psi.Environment); // for a build, which `tamp mcp` starts this way

        // A signal to this process while the child runs is the child's too, if it is one that gets time to clean up.
        using var signals = stop.Grace > TimeSpan.Zero && !OperatingSystem.IsWindows() ? new ChildSignals(once: true) : null;
        try
        {
            using var process = Process.Start(psi);
            if (process is null) return MigrateRun.NotStarted($"failed to start {Path.GetFileName(executable)}.");
            signals?.Attach(process);
            process.StandardInput.Close();
            var output = new ProcessOutput(through(process.StandardOutput), through(process.StandardError));
            var ending = WaitForExit(process, timeout, stop, interrupt ?? ((child, limit) => Interrupt(child, limit, signals)));
            signals?.Detach();
            // Nobody waits for the answer of a process that was told to stop.
            var stopped = ending is not (Ending.Ended or Ending.TimedOut);
            var killed = ending is Ending.KilledAfterItsGrace or Ending.Killed;
            var complete = output.WaitForEnd(stopped && afterTheEnd > AfterAStop ? AfterAStop : afterTheEnd);
            var exitCode = ending switch
            {
                Ending.TimedOut => -1,
                _ when killed => KilledExitCode,
                _ => signals?.ExitCode(process.ExitCode) ?? process.ExitCode,
            };
            return new MigrateRun(exitCode, output.Stdout, output.Stderr)
            {
                TimedOut = ending is Ending.TimedOut,
                Stopped = stopped,
                Interrupted = ending is Ending.Interrupted or Ending.KilledAfterItsGrace,
                Killed = killed,
                OutputIncomplete = !complete,
            };
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return MigrateRun.NotStarted($"couldn't run {Path.GetFileName(executable)}: {ex.Message}");
        }
        finally { signals?.Detach(); }
    }

    /// <summary>128 + SIGKILL, on Windows too: there a killed process has -1, which is also "not run" here.</summary>
    internal const int KilledExitCode = 137;

    private static readonly TimeSpan AfterAStop = TimeSpan.FromSeconds(2);

    // How long it may take to notice that a process has to stop. Its end is noticed at once.
    private static readonly TimeSpan Look = TimeSpan.FromMilliseconds(100);

    /// <summary>How a captured process ended. The last four are for one that was asked to stop.</summary>
    internal enum Ending
    {
        Ended,
        TimedOut,
        /// <summary>It was interrupted and ended by itself.</summary>
        Interrupted,
        /// <summary>It was interrupted, had its whole grace period, and was killed.</summary>
        KilledAfterItsGrace,
        /// <summary>It was killed without an interrupt: it was to get none, or none could be sent.</summary>
        Killed,
        /// <summary>It ended by itself before it was interrupted or killed.</summary>
        EndedFirst,
    }

    /// <summary>Wait for the end of <paramref name="process"/>, and see to it when it has to end sooner.</summary>
    private static Ending WaitForExit(Process process, TimeSpan timeout, StopRequest stop, Func<Process, TimeSpan, bool> interrupt)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var left = timeout == Timeout.InfiniteTimeSpan ? Look : timeout - clock.Elapsed;
            if (process.WaitForExit(left < TimeSpan.Zero ? TimeSpan.Zero : left < Look ? left : Look)) return Ending.Ended;
            if (stop.Token.IsCancellationRequested) return Stop(stop.Grace, limit => interrupt(process, limit), process.WaitForExit, () => KillTree(process));
            if (timeout != Timeout.InfiniteTimeSpan && clock.Elapsed >= timeout)
            {
                KillTree(process);
                return Ending.TimedOut;
            }
        }
    }

    /// <summary>
    /// The steps of a stop. The grace period begins when the interrupt has been sent, so the time that takes is not taken from
    /// it (#358). It may take as long as the grace period again, and then the process is killed.
    /// </summary>
    /// <param name="grace">Zero: kill it at once.</param>
    /// <param name="interrupt">Sends the interrupt within a limit; whether it did.</param>
    /// <param name="ended">Waits for the end of the process, for a time.</param>
    /// <param name="kill">Kills it; false when it had ended.</param>
    internal static Ending Stop(TimeSpan grace, Func<TimeSpan, bool> interrupt, Func<TimeSpan, bool> ended, Func<bool> kill)
    {
        if (grace <= TimeSpan.Zero) return kill() ? Ending.Killed : Ending.EndedFirst;
        if (interrupt(grace)) return ended(grace) || !kill() ? Ending.Interrupted : Ending.KilledAfterItsGrace;
        // Its console may be gone because it is ending just now.
        return ended(Look) || !kill() ? Ending.EndedFirst : Ending.Killed;
    }

    private static bool Interrupt(Process process, TimeSpan limit, ChildSignals? signals)
    {
        if (signals is null) return ConsoleInterrupt.Send(process, limit);
        signals.Interrupt();
        return true;
    }

    // False when it ended on its own just before.
    private static bool KillTree(Process process)
    {
        if (process.HasExited) return false;
        try { process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException or AggregateException) { /* it ended on its own, or a part of it is out of reach */ }
        process.WaitForExit(AfterAStop);
        return true;
    }

    /// <summary>
    /// The <c>dotnet</c> arguments: <c>tool execute --allow-roll-forward Tamp.Migrate@&lt;v&gt; -- &lt;args…&gt;</c>.
    /// Without the <c>--</c>, <c>dotnet tool execute</c> takes every option it knows for its own, such as
    /// <c>--help</c>, <c>--version</c> and <c>-v</c>, wherever it is (#239).
    /// </summary>
    /// <param name="version">The version of Tamp.Migrate to run.</param>
    /// <param name="args">The tool's own arguments.</param>
    /// <param name="confirmed">
    /// Pass <c>--yes</c>. The first .NET 10 SDKs (10.0.1xx, 10.0.2xx) ask before they download a package, and with nobody
    /// to answer they exit 1. A person at a console is still asked. Newer SDKs never ask, and accept the option.
    /// </param>
    internal static IReadOnlyList<string> Arguments(string version, IReadOnlyList<string> args, bool confirmed = false) =>
        ["tool", "execute", .. confirmed ? new[] { "--yes" } : [], "--allow-roll-forward", $"{PackageId}@{version}",
         // Whoever has typed the separator, which was the way around #239, needs no second one.
         .. args is ["--", ..] ? [] : new[] { "--" }, .. args];

    /// <summary>This CLI's package version: Tamp.Migrate ships on the same release train.</summary>
    internal static string PackageVersion
    {
        get
        {
            var info = typeof(MigrateForwarder).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? typeof(MigrateForwarder).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
            var plus = info.IndexOf('+');
            return plus >= 0 ? info[..plus] : info;
        }
    }
}

/// <summary>When a captured process has to end before it is done, and how.</summary>
/// <param name="Token">Cancelled when it has to.</param>
/// <param name="Grace">
/// How long it gets to clean up after it was interrupted, before its process tree is killed. Sending the interrupt may take
/// as long again (Windows), and does not count. Zero: the tree is killed at once, which will do for something that has
/// nothing to clean up.
/// </param>
internal readonly record struct StopRequest(CancellationToken Token, TimeSpan Grace = default);

/// <summary>What a captured <c>tamp migrate</c> run did (<see cref="MigrateForwarder.Capture"/>).</summary>
/// <param name="ExitCode">The process's exit code; meaningless when it timed out or never started.</param>
/// <param name="Stdout">Everything it wrote to standard output, unless <see cref="OutputIncomplete"/>.</param>
/// <param name="Stderr">Everything it wrote to standard error, unless <see cref="OutputIncomplete"/>.</param>
internal sealed record MigrateRun(int ExitCode, string Stdout, string Stderr)
{
    /// <summary>It ran past its time limit and was stopped.</summary>
    public bool TimedOut { get; init; }

    /// <summary>It was stopped before its end because of its <see cref="StopRequest"/>.</summary>
    public bool Stopped { get; init; }

    /// <summary><see cref="Stopped"/>, and it was interrupted. If it is not <see cref="Killed"/> too, it ended by itself after that.</summary>
    public bool Interrupted { get; init; }

    /// <summary><see cref="Stopped"/>, and its process tree was killed: after its grace period if it was <see cref="Interrupted"/>, else without one.</summary>
    public bool Killed { get; init; }

    /// <summary>
    /// Its output was not read to the end: what is here is only the part that was, possibly nothing. Whoever asked the
    /// process a question has no answer, whatever the exit code.
    /// </summary>
    public bool OutputIncomplete { get; init; }

    /// <summary>What to say about <see cref="OutputIncomplete"/>.</summary>
    internal static string IncompleteOutput =>
        $"its output could not be read to the end within {ProcessOutput.AfterTheEnd.TotalSeconds:0} seconds after it ended. A process it started may still be running and hold the output open.";

    /// <summary>Why the process could not be started at all; null when it was.</summary>
    public string? StartFailure { get; init; }

    public static MigrateRun NotStarted(string why) => new(-1, "", "") { StartFailure = why };
}
