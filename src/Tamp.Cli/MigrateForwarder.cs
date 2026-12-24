using System.Diagnostics;
using System.Reflection;

namespace Tamp.Cli;

/// <summary>
/// <c>tamp migrate &lt;source&gt; …</c> (ADR 0021): runs the <c>Tamp.Migrate</c> tool at this CLI's own version
/// through <c>dotnet tool execute</c>, so the <c>tamp</c> tool every CI run installs doesn't carry Roslyn for a
/// one-off job. Everything after <c>migrate</c> is passed through unchanged.
/// </summary>
internal static class MigrateForwarder
{
    internal const string PackageId = "Tamp.Migrate";
    private const int ExitDispatchFailed = 3;

    /// <summary>
    /// Whether a <c>dotnet tool execute</c> exit code means the tool itself never ran. Tamp.Migrate's own codes
    /// (<see cref="Tamp.Migrate.MigrateExitCodes"/>: success, usage, a dirty working tree, and <c>--verify</c>'s
    /// unflagged errors / could not be verified) mean it ran and has already said what it found, so the "needs the
    /// .NET 10 SDK" hint below would be noise under a correct message. That file is the tool's own, linked into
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

        var psi = new ProcessStartInfo(dotnet) { UseShellExecute = false };
        foreach (var a in Arguments(PackageVersion, args)) psi.ArgumentList.Add(a);

        try
        {
            if (ForegroundProcess.Run(psi) is not { } tool)
            {
                Console.Error.WriteLine("tamp: failed to start dotnet.");
                return ExitDispatchFailed;
            }
            if (DispatchFailed(tool))
            {
                Console.Error.WriteLine();
                Console.Error.WriteLine($"tamp: `tamp migrate` runs {PackageId} {PackageVersion} with `dotnet tool execute`, which needs the .NET 10 SDK.");
                Console.Error.WriteLine($"  On an older SDK, install it instead: dotnet tool install -g {PackageId} --version {PackageVersion}");
                Console.Error.WriteLine("  and run: tamp-migrate " + string.Join(' ', args));
            }
            return tool.ExitCode;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"tamp: couldn't run {PackageId}: {ex.Message}");
            return ExitDispatchFailed;
        }
    }

    /// <summary>This tool's own version, with the commit it was built from when that is recorded.</summary>
    internal static string CliVersion =>
        System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(MigrateForwarder).Assembly)?.InformationalVersion ?? PackageVersion;

    /// <summary>
    /// The same dispatch for a caller that must not share its console with the tool: <c>tamp mcp</c>, whose
    /// standard output is the MCP transport. The tool gets no standard input (ours is the transport's other
    /// half) and everything it prints is captured, never written through. Past <paramref name="timeout"/> the
    /// process tree is stopped.
    /// </summary>
    public static MigrateRun Capture(IReadOnlyList<string> args, TimeSpan timeout) => CaptureWith(CaptureProcess, args, timeout);

    internal static MigrateRun CaptureWith(Func<string, IReadOnlyList<string>, TimeSpan, MigrateRun> run, IReadOnlyList<string> args, TimeSpan timeout) =>
        ExecutableLocator.Current.ResolveDotnet() is { } dotnet
            ? run(dotnet, Arguments(PackageVersion, args, confirmed: true), timeout)
            : MigrateRun.NotStarted(Mcp.BuildProjectInvoker.DotnetNotFound);

    /// <summary><see cref="Capture"/> for a given executable and its whole argument list.</summary>
    internal static MigrateRun CaptureProcess(string executable, IReadOnlyList<string> arguments, TimeSpan timeout) =>
        CaptureProcess(executable, arguments, timeout, ProcessOutput.AfterTheEnd, stream => stream);

    /// <summary>The same with <paramref name="afterTheEnd"/> as the wait for the rest of the output, and each stream read <paramref name="through"/> something else (tests).</summary>
    internal static MigrateRun CaptureProcess(string executable, IReadOnlyList<string> arguments, TimeSpan timeout, TimeSpan afterTheEnd, Func<TextReader, TextReader> through)
    {
        var psi = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in arguments) psi.ArgumentList.Add(a);

        try
        {
            using var process = Process.Start(psi);
            if (process is null) return MigrateRun.NotStarted($"failed to start {Path.GetFileName(executable)}.");
            process.StandardInput.Close();
            var output = new ProcessOutput(through(process.StandardOutput), through(process.StandardError));
            var timedOut = !process.WaitForExit(timeout);
            if (timedOut)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { /* it ended on its own */ }
            }
            var complete = output.WaitForEnd(afterTheEnd);
            return new MigrateRun(timedOut ? -1 : process.ExitCode, output.Stdout, output.Stderr) { TimedOut = timedOut, OutputIncomplete = !complete };
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return MigrateRun.NotStarted($"couldn't run {Path.GetFileName(executable)}: {ex.Message}");
        }
    }

    /// <summary>
    /// The <c>dotnet</c> arguments: <c>tool execute --allow-roll-forward Tamp.Migrate@&lt;v&gt; &lt;args…&gt;</c>.
    /// SDK options go before the package id; everything after it goes to the tool unchanged.
    /// </summary>
    /// <param name="version">The version of Tamp.Migrate to run.</param>
    /// <param name="args">The tool's own arguments.</param>
    /// <param name="confirmed">
    /// Pass <c>--yes</c>. The .NET 10 SDK asks before it downloads a package, and with nobody to answer it exits 1.
    /// A person at a console is still asked.
    /// </param>
    internal static IReadOnlyList<string> Arguments(string version, IReadOnlyList<string> args, bool confirmed = false) =>
        ["tool", "execute", .. confirmed ? new[] { "--yes" } : [], "--allow-roll-forward", $"{PackageId}@{version}", .. args];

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

/// <summary>What a captured <c>tamp migrate</c> run did (<see cref="MigrateForwarder.Capture"/>).</summary>
/// <param name="ExitCode">The process's exit code; meaningless when it timed out or never started.</param>
/// <param name="Stdout">Everything it wrote to standard output, unless <see cref="OutputIncomplete"/>.</param>
/// <param name="Stderr">Everything it wrote to standard error, unless <see cref="OutputIncomplete"/>.</param>
internal sealed record MigrateRun(int ExitCode, string Stdout, string Stderr)
{
    /// <summary>It ran past its time limit and was stopped.</summary>
    public bool TimedOut { get; init; }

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
