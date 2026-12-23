using System.Text.Json;
using Tamp.Migrate.Verify;

namespace Tamp.Cli.Mcp;

/// <summary>
/// Compiles the build project and says whether it may be run. Every <c>tamp mcp</c> tool that starts the build goes
/// through this one check (<see cref="BuildProjectInvoker"/>): <c>tamp mcp</c> also locates a NUKE <c>_build.csproj</c>, and NUKE
/// ignores arguments it doesn't know and runs its default target, so listing such a build's targets would run it.
/// <para>
/// A build is run only on proof that it is Tamp's: it compiles, it resolves <c>Tamp.Core</c> and no package of NUKE's, <c>dotnet
/// run</c> would start the assembly that was just compiled, and that assembly's entry point goes to Tamp and nowhere else
/// (<see cref="BuildEntryPoint"/>). That no trace of NUKE was found is not proof.
/// </para>
/// </summary>
internal static class BuildGuard
{
    /// <summary>
    /// The <c>dotnet</c> arguments: build, then print the properties <c>dotnet run</c> goes by. With
    /// <c>-getProperty</c> the only thing on standard output is one JSON object, and errors go to standard error.
    /// </summary>
    public static IReadOnlyList<string> Arguments(string project) =>
    [
        "build", project, "-nologo", "-nodeReuse:false", "-t:Build;ComputeRunArguments",
        "-getProperty:TargetPath", "-getProperty:RunCommand", "-getProperty:RunArguments", "-getProperty:ProjectAssetsFile",
    ];

    /// <param name="project">The build project.</param>
    /// <param name="run">What <see cref="Arguments"/> gave.</param>
    /// <returns>Null when the build may be run (<c>dotnet run --no-build</c>); otherwise why not.</returns>
    public static string? Problem(string project, MigrateRun run)
    {
        var name = Path.GetFileName(project);
        var directory = Path.GetDirectoryName(Path.GetFullPath(project))!;
        var properties = Properties(run.Stdout);

        // First, because it is the plainest answer, and a NUKE build that doesn't compile is still one.
        var packages = ResolvedPackages.Read(properties.GetValueOrDefault("ProjectAssetsFile") is { Length: > 0 } assets ? Path.GetFullPath(assets, directory) : null);
        if (packages.Nuke is { } nuke)
            return $"{name} resolves to the package {nuke}, so it is a NUKE build and was not run (NUKE would run its default target). Migrate it first: `tamp migrate nuke`.";
        if (run.ExitCode != 0) return $"{name} does not compile, so it was not run.{Errors(run, directory)} Run `dotnet build` on it to see the messages.";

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
    private static string Errors(MigrateRun run, string directory)
    {
        var failures = SafeOutput.FailuresIn(run.Stdout + "\n" + run.Stderr, directory)
            .Select(f => SafeOutput.ShownId(f.Id) + (f.File is null ? "" : $" in {Path.GetFileName(f.File)}{(f.Line > 0 ? $" line {f.Line}" : "")}"))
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
