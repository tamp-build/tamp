using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Tamp.Migrate.Verify;

// Is this build still NUKE's? Self-contained like VerifyReport.cs (no Roslyn, nothing else from Tamp.Migrate):
// `tamp mcp` in Tamp.Cli links it, because a NUKE build that is asked for `--list` runs its default target.

/// <summary>The cheap signs of a NUKE build, read from text. Neither is proof that a build is not one.</summary>
internal static class NukeReferences
{
    private const string PackagePrefix = "Nuke.";

    // Literals and comments first, so that a name inside one is consumed with it.
    private static readonly Regex NotCode = new(
        "\"\"\"[\\s\\S]*?\"\"\"|\\$?@\\$?\"(?:[^\"]|\"\")*\"|\"(?:\\\\.|[^\"\\\\\\r\\n])*\"|'(?:\\\\.|[^'\\\\\\r\\n])+'|//[^\\r\\n]*|/\\*[\\s\\S]*?\\*/",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    private static readonly Regex NukeBuildName = new(@"\bNukeBuild\b", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    public static bool IsNuke(string package) => package.StartsWith(PackagePrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>The project file itself names a <c>Nuke.*</c> package. False also for a project that isn't XML.</summary>
    public static bool InProject(string projectText)
    {
        try
        {
            return XDocument.Parse(projectText).Descendants()
                .Where(e => e.Name.LocalName == "PackageReference")
                .Any(e => IsNuke(e.Attribute("Include")?.Value ?? ""));
        }
        catch (XmlException) { return false; }
    }

    /// <summary>
    /// The C# names <c>NukeBuild</c> outside a comment or a literal: as a base type, through an alias, or in a
    /// disabled region. Migrated code that still does would not compile, so nothing is lost by not running it.
    /// </summary>
    public static bool InSource(string source)
    {
        try { return NukeBuildName.IsMatch(NotCode.Replace(source, " ")); }
        catch (RegexMatchTimeoutException) { return true; } // can't tell, and the caller is deciding whether to run it
    }
}

/// <summary>
/// The packages and projects a build project resolves to, from the assets file of a restore that has just run:
/// whatever brings a package in (the project, <c>Directory.Build.props</c>, a property, another project, another
/// package), it is in there.
/// </summary>
/// <param name="Names">Package and project names in the resolved graph.</param>
/// <param name="Problem">Why it could not be resolved; null when it was.</param>
internal sealed record ResolvedPackages(IReadOnlyList<string> Names, string? Problem = null)
{
    /// <summary>The <c>Nuke.*</c> package in the graph, or null.</summary>
    public string? Nuke => Names.FirstOrDefault(NukeReferences.IsNuke);

    /// <summary>
    /// The <c>dotnet</c> arguments: restore, then print where the assets file is. (<c>-restore</c> would not do:
    /// with <c>-getProperty</c> and no target it is ignored, without an error.)
    /// </summary>
    public static IReadOnlyList<string> Arguments(string project) =>
        ["msbuild", project, "-nologo", "-t:Restore", "-nodeReuse:false", "-getProperty:ProjectAssetsFile"];

    /// <summary>Reads the result of running <see cref="Arguments"/>. What the restore printed is never part of it.</summary>
    public static ResolvedPackages Read(int exitCode, string stdout, string projectDirectory)
    {
        if (exitCode != 0) return Unknown($"the build project's packages could not be restored (exit code {exitCode})");
        var path = stdout.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
        if (string.IsNullOrEmpty(path)) return Unknown("the build project has no package assets file");
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.GetFullPath(path, projectDirectory)));
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("libraries", out var libraries) || libraries.ValueKind != JsonValueKind.Object)
                return Unknown("the build project's package assets file has no list of packages");
            return new ResolvedPackages(libraries.EnumerateObject().Select(l => l.Name.Split('/')[0]).ToList());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            return Unknown("the build project's package assets file could not be read");
        }
    }

    public static ResolvedPackages Unknown(string problem) => new([], problem);
}
