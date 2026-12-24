using System.Text.Json;

namespace Tamp.Migrate.Verify;

/// <summary>
/// What MSBuild says a build project is compiled from: its evaluated <c>Compile</c> items. MSBuild follows what a reader of
/// the project's text would have to know about: <c>Directory.Build.targets</c> above the repository, a <c>.csproj.user</c>
/// file, a redirected import, a folder called <c>bin</c>. Evaluating runs no target and restores nothing (it does run the
/// property functions the project uses), so what a target adds during the build is not in the answer.
/// </summary>
internal sealed record ProjectEvaluation
{
    /// <summary>Why there is no answer; null when there is one.</summary>
    public string? Problem { get; init; }

    /// <summary>The files, relative to the repository root (<see cref="VerifyReport.Outside"/> for one outside it).</summary>
    public IReadOnlyList<string> Compiled { get; init; } = [];

    /// <summary>The files MSBuild imports by convention, wherever the project says they are: path and text.</summary>
    public IReadOnlyList<(string Path, string Text)> Imports { get; init; } = [];

    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static readonly string[] ImportProperties = ["DirectoryBuildPropsPath", "DirectoryBuildTargetsPath", "DirectoryPackagesPropsPath"];

    /// <summary><c>dotnet msbuild</c>, evaluation only. The answer is one JSON object on standard output.</summary>
    internal static IReadOnlyList<string> Arguments(string project) =>
        ["msbuild", project, "-nologo", "-nodeReuse:false", "-getItem:Compile", "-getProperty:TargetFrameworks", .. ImportProperties.Select(p => "-getProperty:" + p)];

    /// <summary>Asks MSBuild.</summary>
    /// <param name="root">The repository root.</param>
    /// <param name="project">The build project (absolute).</param>
    public static ProjectEvaluation Of(string root, string project) => Of(root, project, Patience, Console.Error);

    // After `patience`, `say` gets a line on what is being waited for.
    internal static ProjectEvaluation Of(string root, string project, TimeSpan patience, TextWriter say,
        Func<string, IReadOnlyList<string>, string, TimeSpan, (TimeSpan After, Action Say)?, DotnetBuildCompiler.Finished>? start = null)
    {
        var directory = Path.GetDirectoryName(project)!;
        if (ExecutableLocator.Current.ResolveDotnet(directory) is not { } dotnet) return new ProjectEvaluation { Problem = "dotnet wasn't found" };
        try
        {
            var run = (start ?? DotnetBuildCompiler.Run)(dotnet, Arguments(project), directory, Limit, (patience, () => say.WriteLine(
                $"tamp-migrate: waiting for `dotnet msbuild` to say which files {Path.GetFileName(project)} compiles (it is stopped after {Limit.TotalMinutes:0} minutes, and the run goes on without the answer).")));
            return run.TimedOut ? new ProjectEvaluation { Problem = "it did not answer in time" }
                : run.OutputIncomplete ? new ProjectEvaluation { Problem = "its answer could not be read to the end" }
                : run.ExitCode != 0 ? new ProjectEvaluation { Problem = $"dotnet msbuild exited {run.ExitCode}" }
                : Read(run.StandardOutput, root, project);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return new ProjectEvaluation { Problem = "dotnet couldn't be started" }; }
    }

    internal static ProjectEvaluation Read(string answer, string root, string project)
    {
        try
        {
            using var document = JsonDocument.Parse(answer);
            var properties = document.RootElement.GetProperty("Properties");
            if (properties.GetProperty("TargetFrameworks").GetString() is { Length: > 0 }) return new ProjectEvaluation { Problem = "the project has several target frameworks, and each can compile other files" };
            var directory = Path.GetDirectoryName(project)!;
            return new ProjectEvaluation
            {
                Compiled = document.RootElement.GetProperty("Items").GetProperty("Compile").EnumerateArray()
                    .Select(i => Verifier.Relative(root, i.GetProperty("FullPath").GetString()!)!).ToList(),
                Imports = ImportProperties.Select(p => properties.GetProperty(p).GetString()).Append(project + ".user")
                    .Where(p => !string.IsNullOrEmpty(p)).Select(p => Path.GetFullPath(p!, directory)).Where(File.Exists)
                    .Select(p => (Verifier.Shown(Verifier.Relative(root, p))!, File.ReadAllText(p))).ToList(),
            };
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException or NullReferenceException or IOException or UnauthorizedAccessException)
        {
            return new ProjectEvaluation { Problem = "its answer could not be read" };
        }
    }
}
