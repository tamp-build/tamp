using System.Security.Cryptography;
using System.Text;

namespace Tamp.Migrate.Verify;

// Self-contained like VerifyReport.cs: `tamp mcp` in Tamp.Cli links it to compare the hash a verify run recorded.

/// <summary>
/// A hash of the files a build is recorded as made of, so a verify result can be told from one of a different build. By
/// content: file times say nothing after a clone, and nothing about a file that was deleted.
/// <para>
/// Recorded: every file under the build directory except each project's own <c>bin/</c> and <c>obj/</c>, and
/// <see cref="InheritedFiles"/> in every directory above it, up to the root of the file system, as MSBuild, NuGet, the SDK
/// and the compiler look for them. Not recorded: anything else that is on the machine (the SDK, restored packages, a
/// user's own configuration, environment variables), and any other file a target of the build reads.
/// </para>
/// </summary>
internal static class BuildInputs
{
    private static readonly string[] InheritedFiles =
        ["Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", "Directory.Solution.props", "Directory.Solution.targets", "Directory.Build.rsp",
         "global.json", "nuget.config", "packages.lock.json", ".editorconfig", ".globalconfig"];

    /// <summary>The hash. Line endings don't count, because git may change them in a clone; which files there are does.</summary>
    /// <returns>Null when a file could not be read.</returns>
    public static string? Hash(string root, string buildDirectory)
    {
        try
        {
            var build = BuildRoot(root, buildDirectory);
            if (!Directory.Exists(build)) return null;

            // With the build at the root of the repository the report is among its files, and changes with every run.
            var files = Files(build, out var nowhere).Where(f => !(Path.GetDirectoryName(f) == build && Path.GetFileName(f).StartsWith("tamp-migration.", StringComparison.Ordinal)))
                .Select(f => (Name: "build/" + Path.GetRelativePath(build, f).Replace('\\', '/'), Path: f)).ToList();
            var level = 0;
            for (var at = Path.GetDirectoryName(build); at is not null; at = Path.GetDirectoryName(at))
            {
                level++;
                files.AddRange(Inherited(at).Select(f => (Name: $"up{level}/{Path.GetFileName(f)}", Path: f)));
            }

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var (name, path) in files.OrderBy(f => f.Name, StringComparer.Ordinal))
            {
                var content = Array.FindAll(File.ReadAllBytes(path), b => b != (byte)'\r');
                hash.AppendData(Encoding.UTF8.GetBytes($"{name}\n{content.Length}\n"));
                hash.AppendData(content);
            }
            foreach (var link in nowhere.Select(l => Path.GetRelativePath(build, l).Replace('\\', '/')).Order(StringComparer.Ordinal))
                hash.AppendData(Encoding.UTF8.GetBytes($"build/{link}\nleads nowhere\n"));
            return "sha256:" + Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// The files under a build directory, apart from what a build writes: <c>bin/</c> and <c>obj/</c> beside a project
    /// file (or at the top). A folder of that name anywhere else is source, and the SDK compiles what is in it.
    /// </summary>
    public static IReadOnlyList<string> Files(string buildRoot) => Files(buildRoot, out _);

    /// <inheritdoc cref="Files(string)"/>
    /// <param name="buildRoot">The build directory.</param>
    /// <param name="nowhere">The links in it that lead nowhere, to a file or a directory. There is nothing to read behind one, and it is not among the files.</param>
    public static IReadOnlyList<string> Files(string buildRoot, out IReadOnlyList<string> nowhere)
    {
        var found = new List<string>();
        var dangling = new List<string>();
        nowhere = dangling;
        var next = new Stack<string>([buildRoot]);
        while (next.TryPop(out var directory))
        {
            foreach (var file in Directory.EnumerateFiles(directory)) (LeadsNowhere(new FileInfo(file)) ? dangling : found).Add(file);
            var hasProject = directory == buildRoot || Directory.EnumerateFiles(directory, "*.*proj").Any();
            foreach (var child in new DirectoryInfo(directory).EnumerateDirectories())
            {
                if (child.Name == ".git" || (hasProject && IsOutputName(child.Name))) continue;
                if (LeadsNowhere(child))
                {
                    dangling.Add(child.FullName);
                    continue;
                }
                // A link back to a directory this one is in would never end.
                if (child.LinkTarget is not null && child.ResolveLinkTarget(returnFinalTarget: true) is { } target && IsUnder(target.FullName, directory)) continue;
                next.Push(child.FullName);
            }
        }
        return found;
    }

    /// <summary>A link whose target isn't there, or that leads back to itself.</summary>
    public static bool LeadsNowhere(FileSystemInfo entry)
    {
        try { return entry.LinkTarget is not null && entry.ResolveLinkTarget(returnFinalTarget: true) is not { Exists: true }; }
        catch (IOException) { return true; }
    }

    /// <summary>Whether a change to the file would change the hash, or the file is the build's own output.</summary>
    /// <param name="root">The repository root.</param>
    /// <param name="buildDirectory">The build project's directory, relative to the root.</param>
    /// <param name="file">An absolute path.</param>
    public static bool Covers(string root, string buildDirectory, string file)
    {
        var build = BuildRoot(root, buildDirectory);
        return IsUnder(build, file)
            || (InheritedFiles.Contains(Path.GetFileName(file), StringComparer.OrdinalIgnoreCase) && IsUnder(Path.GetDirectoryName(Path.GetFullPath(file)) ?? "", build));
    }

    /// <summary>The name of a folder a build writes to.</summary>
    public static bool IsOutputName(string name) => name.Equals("bin", StringComparison.OrdinalIgnoreCase) || name.Equals("obj", StringComparison.OrdinalIgnoreCase);

    /// <summary>The path is in the directory, at any depth.</summary>
    public static bool IsUnder(string directory, string path)
    {
        var relative = Path.GetRelativePath(directory, path);
        return relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !Path.IsPathRooted(relative);
    }

    private static string BuildRoot(string root, string buildDirectory) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(Path.GetFullPath(root), buildDirectory)));

    private static List<string> Inherited(string directory)
    {
        try { return Directory.EnumerateFiles(directory).Where(f => InheritedFiles.Contains(Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)).ToList(); }
        // A directory above the repository that this account may not list can still be one the tools find a file in.
        catch (UnauthorizedAccessException) { return InheritedFiles.Select(n => Path.Combine(directory, n)).Where(File.Exists).ToList(); }
    }
}
