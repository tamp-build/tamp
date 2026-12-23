using System.Security.Cryptography;
using System.Text;

namespace Tamp.Migrate.Verify;

// Self-contained like VerifyReport.cs: `tamp mcp` in Tamp.Cli links it to compare the hash a verify run recorded.

/// <summary>
/// A hash of what a build is compiled from, so a verify result can be told from one of a different build. By
/// content: file times say nothing after a clone, and nothing about a file that was deleted.
/// </summary>
internal static class BuildInputs
{
    private static readonly string[] BuildFileExtensions = [".cs", ".csproj", ".props", ".targets"];

    private static readonly string[] InheritedFiles =
        ["Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", "Directory.Solution.props", "Directory.Solution.targets", "Directory.Build.rsp",
         "global.json", "nuget.config", "packages.lock.json", ".editorconfig", ".globalconfig"];

    /// <summary>
    /// The build directory's sources, projects, props and targets (<c>bin/</c> and <c>obj/</c> aside), and the files
    /// MSBuild, NuGet, the SDK and the compiler pick up from there up to <paramref name="root"/>. What else a build was
    /// compiled from is what <see cref="Covers"/> says no to. Line endings don't count, because git may change them in a clone.
    /// </summary>
    /// <returns>The hash, or null when a file could not be read.</returns>
    public static string? Hash(string root, string buildDirectory)
    {
        try
        {
            var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            var build = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(fullRoot, buildDirectory)));
            if (!Directory.Exists(build)) return null;

            var files = Directory.EnumerateFiles(build, "*", SearchOption.AllDirectories)
                .Select(f => (Name: "build/" + Path.GetRelativePath(build, f).Replace('\\', '/'), Path: f))
                .Where(f => BuildFileExtensions.Contains(Path.GetExtension(f.Path), StringComparer.OrdinalIgnoreCase) || IsInherited(f.Path))
                .Where(f => !IsOutput(f.Name))
                .ToList();
            var level = 0;
            for (var at = build; !at.Equals(fullRoot, StringComparison.OrdinalIgnoreCase) && Path.GetDirectoryName(at) is { } parent; at = parent)
            {
                level++;
                files.AddRange(Directory.EnumerateFiles(parent).Where(IsInherited).Select(f => (Name: $"up{level}/{Path.GetFileName(f)}", Path: f)));
            }

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var (name, path) in files.OrderBy(f => f.Name, StringComparer.Ordinal))
            {
                var content = Array.FindAll(File.ReadAllBytes(path), b => b != (byte)'\r');
                hash.AppendData(Encoding.UTF8.GetBytes($"{name}\n{content.Length}\n"));
                hash.AppendData(content);
            }
            return "sha256:" + Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Whether a change to the file would change the hash, or the file is the build's own output.</summary>
    /// <param name="root">The repository root.</param>
    /// <param name="buildDirectory">The build project's directory, relative to the root.</param>
    /// <param name="file">An absolute path.</param>
    public static bool Covers(string root, string buildDirectory, string file)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var build = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(fullRoot, buildDirectory)));
        if (IsUnder(build, file))
            return IsOutput(Path.GetRelativePath(build, file)) || BuildFileExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase) || IsInherited(file);
        var directory = Path.GetDirectoryName(Path.GetFullPath(file)) ?? "";
        return IsInherited(file) && IsUnder(fullRoot, file) && IsUnder(directory, build);
    }

    /// <summary>The path is in the directory, at any depth.</summary>
    public static bool IsUnder(string directory, string path)
    {
        var relative = Path.GetRelativePath(directory, path);
        return relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !Path.IsPathRooted(relative);
    }

    private static bool IsOutput(string relative) => relative.Split('/', '\\')
        .Any(part => part.Equals("bin", StringComparison.OrdinalIgnoreCase) || part.Equals("obj", StringComparison.OrdinalIgnoreCase));

    private static bool IsInherited(string path) => InheritedFiles.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase);
}
