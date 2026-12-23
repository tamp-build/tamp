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
        ["Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", "Directory.Solution.props", "Directory.Solution.targets", "global.json", "nuget.config"];

    /// <summary>
    /// The build directory's sources, projects, props and targets (<c>bin/</c> and <c>obj/</c> aside), and the files
    /// MSBuild, NuGet and the SDK pick up from there up to <paramref name="root"/>. Not in it: a source or project
    /// elsewhere that the build references. Line endings don't count, because git may change them in a clone.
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
                .Where(f => !f.Name.Split('/').Any(part => part.Equals("bin", StringComparison.OrdinalIgnoreCase) || part.Equals("obj", StringComparison.OrdinalIgnoreCase)))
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

    private static bool IsInherited(string path) => InheritedFiles.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase);
}
