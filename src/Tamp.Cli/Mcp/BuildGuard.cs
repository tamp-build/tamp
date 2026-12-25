using System.Text.Json;
using Tamp.Migrate.Verify;

namespace Tamp.Cli.Mcp;

/// <summary>
/// Compiles the build project and says whether it may be run. Whatever starts the build goes through this one check: every
/// <c>tamp mcp</c> tool (<c>BuildProjectInvoker</c>), and <c>tamp migrate nuke --verify</c> (<c>BuildStarter</c>; Tamp.Migrate links
/// this file). Both also meet a NUKE <c>_build.csproj</c>, and NUKE
/// ignores arguments it doesn't know and runs its default target, so listing such a build's targets would run it.
/// <para>
/// A build is run only when it compiles, resolves <c>Tamp.Core</c> and no package of NUKE's, <c>dotnet run</c> would start the
/// assembly that was just compiled, and that assembly's entry point can be followed to <c>TampBuild.Execute&lt;T&gt;</c>
/// (<see cref="BuildEntryPoint"/>, which says what it does not look at). That no trace of NUKE was found is not enough.
/// This is against running the wrong build by mistake. It is no sandbox: compiling already runs the project's own targets.
/// </para>
/// </summary>
internal static class BuildGuard
{
    /// <summary>
    /// The <c>dotnet</c> arguments: build, then print the properties <c>dotnet run</c> goes by. With
    /// <c>-getProperty</c> the only thing on standard output is one JSON object, and errors go to standard error.
    /// </summary>
    /// <param name="project">The build project.</param>
    /// <param name="framework">For a project with <c>TargetFrameworks</c>: the one to build. Without it there is nothing to ask such a project.</param>
    public static IReadOnlyList<string> Arguments(string project, string? framework = null) =>
    [
        "build", project, .. framework is null ? [] : new[] { "-f", framework }, "-nologo", "-nodeReuse:false", "-t:Build;ComputeRunArguments",
        "-getProperty:TargetPath", "-getProperty:RunCommand", "-getProperty:RunArguments", "-getProperty:ProjectAssetsFile",
    ];

    /// <summary>The <c>dotnet</c> arguments that ask for the project's frameworks. Evaluation only: no target runs.</summary>
    public static IReadOnlyList<string> FrameworksArguments(string project) =>
        ["msbuild", project, "-nologo", "-nodeReuse:false", "-getProperty:TargetFrameworks", "-getProperty:TargetFramework"];

    /// <summary>
    /// True when a run of <see cref="Arguments"/> without a framework failed only because the project has a
    /// <c>TargetFrameworks</c>, be it a list of one: ComputeRunArguments is not there then, compile as it may (#346).
    /// </summary>
    public static bool HasNoSingleFramework(string project, int exitCode, string stdout, string stderr) =>
        exitCode != 0 && IsMissingTarget(SafeOutput.FailuresIn(stdout + "\n" + stderr, Path.GetDirectoryName(Path.GetFullPath(project))!));

    /// <summary>
    /// The entries of <c>TargetFrameworks</c> as the project has them, from what <see cref="FrameworksArguments"/> printed.
    /// None when the answer can't be read, or one of them is no name of a framework.
    /// </summary>
    public static IReadOnlyList<string> Frameworks(int exitCode, string stdout)
    {
        if (exitCode != 0) return [];
        var frameworks = (Properties(stdout).GetValueOrDefault("TargetFrameworks") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return frameworks.All(f => f.Length <= 60 && char.IsAsciiLetter(f[0]) && f.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')) ? frameworks : [];
    }

    /// <summary>Why a project with a real list can't be started the way <c>tamp</c> starts one, and what to do.</summary>
    public static string Several(IReadOnlyList<string> frameworks) =>
        $"the project lists several target frameworks ({string.Join(", ", frameworks)}), and `dotnet run`, which is how `tamp` starts a build, needs one. "
        + $"Give it a single <TargetFramework>, or start it with `dotnet run --framework {frameworks[0]}`";

    private static bool IsMissingTarget(IReadOnlyList<BuildFailure> failures) => failures.Count > 0 && failures.All(f => f.Id == "MSB4057");

    /// <param name="project">The build project.</param>
    /// <param name="exitCode">What the run of <see cref="Arguments"/> exited with.</param>
    /// <param name="stdout">Its standard output.</param>
    /// <param name="stderr">Its standard error.</param>
    /// <returns>Null when the build may be run (<c>dotnet run --no-build</c>); otherwise why not.</returns>
    public static string? Problem(string project, int exitCode, string stdout, string stderr)
    {
        var name = Path.GetFileName(project);
        var directory = Path.GetDirectoryName(Path.GetFullPath(project))!;
        var properties = Properties(stdout);

        // First, because it is the plainest answer, and a NUKE build that doesn't compile is still one.
        var packages = ResolvedPackages.Read(properties.GetValueOrDefault("ProjectAssetsFile") is { Length: > 0 } assets ? Path.GetFullPath(assets, directory) : null);
        if (packages.Nuke is { } nuke)
            return $"{name} resolves to the package {nuke}, so it is a NUKE build and was not run (NUKE would run its default target). Migrate it first: `tamp migrate nuke`.";
        if (exitCode != 0)
        {
            var failures = SafeOutput.FailuresIn(stdout + "\n" + stderr, directory);
            if (IsMissingTarget(failures))
                return $"{name} has no single assembly that `dotnet run` would start (error MSB4057, as for a project with several target frameworks), so it was not run. Give it a single <TargetFramework>.";
            return $"{name} does not compile, so it was not run.{Errors(failures)} Run `dotnet build` on it to see the messages.";
        }

        var why = properties.Count == 0 ? "the SDK's answer about it could not be read (something in the build may print to standard output)"
            : packages.Problem is { } unknown ? unknown
            : !packages.Names.Contains("Tamp.Core", StringComparer.OrdinalIgnoreCase) ? "it does not resolve to the package Tamp.Core"
            : properties.GetValueOrDefault("TargetPath") is not { Length: > 0 } target ? "it can't be told which assembly `dotnet run` would start (a project with several target frameworks has no single one)"
            : !Starts(Path.GetFullPath(target, directory), directory, properties) ? "`dotnet run` would start something other than the assembly it compiles to (RunCommand)"
            : BuildEntryPoint.Problem(Path.GetFullPath(target, directory), packages.Names);
        return why is null ? null : $"{name} could not be shown to be a Tamp build, so it was not run: {why}.";
    }

    // The apphost next to the assembly, or `dotnet exec <the assembly>`. Anything else was set by the project.
    private static bool Starts(string target, string directory, Dictionary<string, string> properties)
    {
        var command = properties.GetValueOrDefault("RunCommand") ?? "";
        if (command.Length == 0) return false;
        if (Path.GetFileNameWithoutExtension(command).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            return (properties.GetValueOrDefault("RunArguments") ?? "").Replace("\"", "", StringComparison.Ordinal).TrimStart()
                .StartsWith("exec " + target, StringComparison.OrdinalIgnoreCase);
        var host = Path.ChangeExtension(target, OperatingSystem.IsWindows() ? ".exe" : null);
        return Path.GetFullPath(command, directory).Equals(host, StringComparison.OrdinalIgnoreCase);
    }

    // Which errors, not what they say: see SafeOutput.
    private static string Errors(IReadOnlyList<BuildFailure> found)
    {
        var failures = found
            .Select(f => SafeOutput.ShownId(f.Id) + (f.File is null || f.File.Split('/', '\\').Any(BuildInputs.IsOutputName) ? "" : $" in {Path.GetFileName(f.File)}{(f.Line > 0 ? $" line {f.Line}" : "")}"))
            .Distinct(StringComparer.Ordinal).Take(10).ToList();
        return failures.Count == 0 ? "" : $" Errors: {string.Join(", ", failures)}.";
    }

    // Nothing but the one object: with anything else around it, it can't be told whose it is.
    private static Dictionary<string, string> Properties(string stdout)
    {
        try
        {
            using var document = JsonDocument.Parse(stdout);
            return document.RootElement.GetProperty("Properties").EnumerateObject()
                .Where(p => p.Value.ValueKind == JsonValueKind.String).ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException) { return []; }
    }
}
