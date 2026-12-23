using System.Xml.Linq;
using Tamp.Migrate.Mapping;
using Tamp.Migrate.Rewriting;

namespace Tamp.Migrate.Verify;

/// <summary>
/// <c>--verify</c>: compile the migrated build project and say, for every compiler error, which
/// <c>TAMP-MIGRATE</c> marker accounts for it. The count of errors with no marker behind them is the
/// migration's contract metric ("flagged, never guessed").
/// </summary>
internal static class Verifier
{
    // The order `tamp` itself looks for a build project in (Tamp.Cli's BuildProjectLocator).
    private static readonly string[] ConventionalNames = ["Build.csproj", "_build.csproj", "build.csproj"];

    /// <param name="root">The repository root (absolute).</param>
    /// <param name="buildDirectory">The build project's directory, relative to the root.</param>
    /// <param name="sources">The build's C# files as they are on disk now; paths relative to the root.</param>
    /// <param name="compiler">Compiles the build project: <c>dotnet build</c>, or a stand-in under test.</param>
    /// <param name="mapping">For the names each rule is about: what a marker above a type or a target claims.</param>
    /// <param name="timeout">How long the compile may take.</param>
    public static VerifyReport Run(string root, string buildDirectory, IReadOnlyList<SourceFile> sources, IBuildCompiler compiler, MigrationMapping mapping, TimeSpan timeout)
    {
        var buildRoot = Path.Combine(root, buildDirectory);
        if (FindProject(buildRoot, out var problem) is not { } project)
            return VerifyReport.NotCompiled(buildDirectory, [problem]);

        var projectPath = Relative(root, project);
        var projectText = File.ReadAllText(project);
        if (ReferencesNuke(projectText))
            return VerifyReport.NotCompiled(projectPath,
            [
                $"{projectPath} still references Nuke.* packages, and --verify never compiles or restores a NUKE build. "
                + "Run the migration without --dry-run first; if it couldn't rewrite the project, convert it by hand.",
            ]);

        var result = compiler.Compile(project, timeout);
        if (result.Succeeded) return VerifyReport.Compiled(projectPath, []);
        if (result.Errors.Count == 0)
            return VerifyReport.NotCompiled(projectPath, result.BuildErrors.Count > 0 ? result.BuildErrors : ["The build failed without a compiler error."]);

        var attributor = new ErrorAttributor(sources, new SourceFile(projectPath, projectText), RuleNames(mapping));
        var errors = result.Errors.Select(e => e with { File = e.File is null ? null : Relative(root, e.File) });
        return VerifyReport.Compiled(projectPath, attributor.Attribute(errors), result.Complete, result.GeneratedSources, result.GeneratedSourcesIncluded);
    }

    /// <summary>
    /// The names each rule is about, by rule id: what it matches (<c>match.names</c>) and what the rewrite turns
    /// that into, since the markers are read in the migrated source. <c>OnlyWhenStatic</c> is <c>OnlyWhen</c>
    /// there; <c>ProceedAfterFailure()</c> is <c>FailureMode(..)</c>; a member that was NUKE's
    /// <c>Configuration : Enumeration</c> is typed <c>Configuration</c>.
    /// </summary>
    internal static Func<string, IReadOnlyCollection<string>> RuleNames(MigrationMapping mapping)
    {
        var names = mapping.Rules.ToDictionary(r => r.Id, r =>
        {
            var set = new HashSet<string>(r.Names, StringComparer.Ordinal);
            if (r.RewriteTo is { } to)
            {
                if (r.RewriteKind == "rename") set.Add(to);
                else if (TemplateCall.Match(to) is { Success: true } call) set.Add(call.Groups["name"].Value);
            }
            if (r.Handler == "configuration-class") set.Add("Configuration");
            return (IReadOnlyCollection<string>)set;
        }, StringComparer.Ordinal);
        return id => names.GetValueOrDefault(id) ?? [];
    }

    // "{receiver}.FailureMode(FailureMode.Continue)" -> FailureMode
    private static readonly System.Text.RegularExpressions.Regex TemplateCall = new(
        @"^\{receiver\}\.(?<name>\w+)\(", System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    /// <returns>The build project in <paramref name="buildRoot"/>, or null and why there isn't exactly one to pick.</returns>
    internal static string? FindProject(string buildRoot, out string problem)
    {
        problem = "";
        var projects = Directory.Exists(buildRoot) ? Directory.GetFiles(buildRoot, "*.csproj", SearchOption.TopDirectoryOnly) : [];
        foreach (var name in ConventionalNames)
            if (projects.FirstOrDefault(p => Path.GetFileName(p) == name) is { } conventional) return conventional;
        if (projects.Length == 1) return projects[0];
        problem = projects.Length == 0
            ? $"There is no build project (*.csproj) in {buildRoot}, so there is nothing to compile."
            : $"{buildRoot} has {projects.Length} projects and none is named Build.csproj or _build.csproj, so it isn't clear which one is the build.";
        return null;
    }

    // An unreadable project is left for the build to complain about.
    private static bool ReferencesNuke(string projectText)
    {
        try
        {
            return XDocument.Parse(projectText).Descendants()
                .Where(e => e.Name.LocalName == "PackageReference")
                .Any(e => (e.Attribute("Include")?.Value ?? "").StartsWith("Nuke.", StringComparison.OrdinalIgnoreCase));
        }
        catch (System.Xml.XmlException) { return false; }
    }

    // Under the root: relative, with forward slashes (the report's convention). Elsewhere (a referenced project
    // outside the repository, generated code): as given. The root is a physical path (Program resolves it), and
    // so is what the compiler reports; a file the build itself reaches through a link is resolved before it is
    // given up on.
    private static string Relative(string root, string path)
    {
        if (!Path.IsPathRooted(path)) return path;
        foreach (var candidate in new[] { path, PhysicalPath.Of(path) })
        {
            var relative = Path.GetRelativePath(root, candidate);
            if (!relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative)) return relative.Replace('\\', '/');
        }
        return path;
    }
}
