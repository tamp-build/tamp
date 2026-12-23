using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Tamp.Migrate.Verify;

// Self-contained like VerifyReport.cs (no Roslyn, nothing else from Tamp.Migrate): `tamp mcp` in Tamp.Cli links it.

/// <summary>
/// NUKE's own packages, by exact id. Another package or project may well be called <c>Nuke.Something</c>. Finding one
/// shows that a build is NUKE's; finding none does not show that it is not (see Tamp.Cli's BuildGuard).
/// </summary>
internal static class NukeReferences
{
    private static readonly HashSet<string> Packages = new(StringComparer.OrdinalIgnoreCase)
    {
        "Nuke.Build", "Nuke.Build.Shared", "Nuke.CodeGeneration", "Nuke.Common", "Nuke.Components", "Nuke.GlobalTool", "Nuke.MSBuildTasks",
        "Nuke.ProjectModel", "Nuke.SolutionModel", "Nuke.SourceGenerators", "Nuke.Tooling", "Nuke.Tooling.Generator", "Nuke.Utilities",
    };

    /// <summary>The id is one of NUKE's packages (<c>Nuke.Utilities.*</c> is a family) or the name one of its assemblies.</summary>
    public static bool IsNuke(string name) =>
        Packages.Contains(name) || name.StartsWith("Nuke.Utilities.", StringComparison.OrdinalIgnoreCase);

    /// <summary>The first NUKE package the project file itself names, or null; null also for a project that isn't XML.</summary>
    public static string? InProject(string projectText) => PackagesIn(projectText).FirstOrDefault(IsNuke);

    /// <summary>The packages a project, props or targets file references; none for one that isn't XML.</summary>
    public static IReadOnlyList<string> PackagesIn(string projectText)
    {
        try
        {
            return XDocument.Parse(projectText).Descendants()
                .Where(e => e.Name.LocalName is "PackageReference" or "GlobalPackageReference")
                .Select(e => e.Attribute("Include")?.Value).OfType<string>().ToList();
        }
        catch (XmlException) { return []; }
    }
}

/// <summary>
/// An entry of the log NuGet keeps in the assets file, without its text: that quotes the addresses of package sources, and
/// a credential can be in any part of one.
/// </summary>
/// <param name="Code"><c>NU1101</c>.</param>
/// <param name="Level">Lower case: <c>error</c>, <c>warning</c>; empty when the entry has none.</param>
/// <param name="Package">The package id the entry is about, when it names one.</param>
internal sealed record NuGetMessage(string Code, string Level, string? Package)
{
    private static readonly Regex KnownCode = new(@"^NU\d{4}$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
    private static readonly Regex PackageId = new(@"^\w+([_.-]\w+)*$", RegexOptions.CultureInvariant | RegexOptions.ECMAScript, TimeSpan.FromSeconds(2));

    public static NuGetMessage? Of(string code, string level, string package) => !KnownCode.IsMatch(code) ? null : new(
        code, level.ToLowerInvariant() is "error" or "warning" ? level.ToLowerInvariant() : "", package.Length <= 100 && PackageId.IsMatch(package) ? package : null);
}

/// <summary>
/// The packages and projects a build project resolves to, from the assets file of a restore that has just run:
/// whatever brings a package in (the project, <c>Directory.Build.props</c>, a property, another project, another
/// package), it is in there.
/// </summary>
/// <param name="Names">Package and project names in the resolved graph.</param>
/// <param name="Problem">Why it could not be resolved; null when it was.</param>
/// <param name="Messages">What NuGet recorded of the restore.</param>
internal sealed record ResolvedPackages(IReadOnlyList<string> Names, string? Problem = null, IReadOnlyList<NuGetMessage>? Messages = null)
{
    /// <summary>The NUKE package in the graph, or null.</summary>
    public string? Nuke => Names.FirstOrDefault(NukeReferences.IsNuke);

    /// <summary>
    /// The <c>dotnet</c> arguments: restore, then print where the assets file is. (<c>-restore</c> would not do:
    /// with <c>-getProperty</c> and no target it is ignored, without an error.)
    /// </summary>
    public static IReadOnlyList<string> Arguments(string project) =>
        ["msbuild", project, "-nologo", "-t:Restore", "-nodeReuse:false", "-getProperty:ProjectAssetsFile"];

    /// <summary>The assets file's path in the output of <see cref="Arguments"/>, or null when there is none.</summary>
    public static string? AssetsFile(string stdout, string projectDirectory)
    {
        var path = stdout.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
        try { return string.IsNullOrEmpty(path) ? null : Path.GetFullPath(path, projectDirectory); }
        catch (ArgumentException) { return null; }
    }

    public static ResolvedPackages Read(string? assetsFile)
    {
        if (string.IsNullOrEmpty(assetsFile)) return Unknown("the build project has no package assets file");
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(assetsFile));
            var root = document.RootElement;
            var messages = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("logs", out var logs) && logs.ValueKind == JsonValueKind.Array
                ? logs.EnumerateArray().Select(l => NuGetMessage.Of(Text(l, "code"), Text(l, "level"), Text(l, "libraryId"))).OfType<NuGetMessage>().ToList()
                : [];
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("libraries", out var libraries) || libraries.ValueKind != JsonValueKind.Object)
                return new ResolvedPackages([], "the build project's package assets file has no list of packages", messages);
            return new ResolvedPackages(libraries.EnumerateObject().Select(l => l.Name.Split('/')[0]).ToList(), Messages: messages);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            return Unknown("the build project's package assets file could not be read");
        }
    }

    public static ResolvedPackages Unknown(string problem) => new([], problem);

    private static string Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : "";
}
