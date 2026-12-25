using System.Text.Json;

namespace Tamp.Migrate.Rewriting;

/// <summary>
/// The solution that NUKE's <c>.nuke/parameters.json</c> names, which <c>nuke :setup</c> writes there. It is the only value of
/// these files that the tool reads: NUKE defines it as a path. Any other can be a secret.
/// </summary>
/// <param name="path">The path from the root directory, with forward slashes; null when it isn't sure which solution NUKE had.</param>
/// <param name="why">Why there is no path.</param>
internal sealed class SolutionFile(string? path, string? why)
{
    public const string Key = "Solution";

    public string? Path { get; } = path;

    public string? Why { get; } = why;

    /// <summary>A member of the build has the path in its attribute.</summary>
    public bool Written { get; set; }

    /// <summary>A member of the build still takes whatever solution Tamp finds.</summary>
    public bool Left { get; set; }

    /// <param name="files">NUKE's parameters files.</param>
    /// <param name="exists">Whether a file, by its path from the root directory, is there.</param>
    /// <param name="sameRoot">Tamp's root directory is the one that has <c>.nuke/</c>.</param>
    public static SolutionFile Read(IReadOnlyList<(string Path, string Text)> files, Func<string, bool> exists, bool sameRoot)
    {
        string? found = null, why = null;
        foreach (var (path, text) in files)
        {
            if (ParametersJson.Parse(text) is not { } document) continue;
            using (document)
            {
                if (!document.RootElement.TryGetProperty(Key, out var value)) continue;
                if (path != ".nuke/parameters.json") return new(null, "a profile's file has it, so it depends on the profile of the run");
                if (value.ValueKind == JsonValueKind.String) found = value.GetString();
                else why = "the value isn't text, and NUKE had no solution then";
            }
        }
        if (found is null) return new(null, why);
        if (Relative(found, out why) is not { } relative) return new(null, why);
        if (!exists(relative)) return new(null, "the file that it names isn't there now. NUKE had no solution then, unless something makes the file first");
        return sameRoot ? new(relative, null) : new(null, "the root directory can be another one in Tamp. NUKE's has .nuke/, Tamp's is the nearest one above the build with .git, .tamp or a solution in it");
    }

    /// <summary>Whether a file or folder of this name makes its folder Tamp's root directory (TampBuild.LocateRootDirectory).</summary>
    public static bool MarksRoot(string name) => name is ".git" or ".tamp"
        || name.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether Tamp finds the root directory at the top of <paramref name="repositoryFiles"/>, and nothing nearer to the build.</summary>
    public static bool IsTampsRoot(IEnumerable<string> repositoryFiles, string buildDirectory)
    {
        var folders = repositoryFiles.Select(f => f.Replace('\\', '/')).Where(f => MarksRoot(f[(f.LastIndexOf('/') + 1)..])).Select(f => f[..(f.LastIndexOf('/') + 1)]).ToHashSet(StringComparer.Ordinal);
        var build = buildDirectory.Replace('\\', '/').Trim('/') + "/";
        return folders.Contains("") && !folders.Any(f => f.Length > 0 && build.StartsWith(f, StringComparison.Ordinal));
    }

    // NUKE 9.0.4 takes `src\\In.sln`, `./In.sln` and `src/../In.sln` from the root directory, as Tamp does.
    private static string? Relative(string path, out string? why)
    {
        why = null;
        var parts = new List<string>();
        var slashed = path.Replace('\\', '/');
        if (slashed.StartsWith('/') || slashed.Contains(':', StringComparison.Ordinal)) why = "the path is absolute, so it is right on one machine only";
        else if (!slashed.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) && !slashed.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)) why = "the value isn't the path of a .sln or .slnx file";
        if (why is not null) return null;
        foreach (var part in slashed.Split('/').Where(p => p is not ("" or ".")))
        {
            if (part != "..") parts.Add(part);
            else if (parts.Count > 0) parts.RemoveAt(parts.Count - 1);
            else
            {
                why = "the path leads out of the root directory";
                return null;
            }
        }
        return string.Join('/', parts);
    }
}

/// <summary>NUKE's parameters files, as leniently as NUKE reads them.</summary>
internal static class ParametersJson
{
    /// <summary>The document, when the text is a JSON object; null otherwise.</summary>
    public static JsonDocument? Parse(string text)
    {
        try
        {
            var document = JsonDocument.Parse(text, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            if (document.RootElement.ValueKind == JsonValueKind.Object) return document;
            document.Dispose();
        }
        catch (JsonException) { /* NUKE stops on such a file, so it gave no value */ }
        return null;
    }
}
