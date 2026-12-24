namespace Tamp.Migrate.Verify;

/// <summary>A path with every symbolic link in it resolved: the path the operating system reports back.</summary>
internal static class PhysicalPath
{
    /// <summary>
    /// The compiler reports files by their physical path, so a repository reached through a link
    /// (<c>/tmp/link/repo</c>, or macOS's <c>/var</c>, which is <c>/private/var</c>) has to be named the same way
    /// here or no error would be found in the build's files. A path that can't be resolved is returned as given.
    /// </summary>
    public static string Of(string path) => Resolved(path) ?? Path.GetFullPath(path);

    /// <summary>
    /// Whether what a path leads to, through every link in it, is in a directory (a physical path). A path that can't be
    /// resolved isn't known to be: this is what decides whether a file may be written.
    /// </summary>
    public static bool IsIn(string directory, string path) => Resolved(path) is { } real && BuildInputs.IsUnder(directory, real);

    private static string? Resolved(string path) => Of(Path.GetFullPath(path), hops: 0);

    /// <summary>There is a link somewhere in the path.</summary>
    public static bool IsLinked(string path) =>
        !Path.TrimEndingDirectorySeparator(Of(path)).Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)),
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static string? Of(string full, int hops)
    {
        try
        {
            var root = Path.GetPathRoot(full) ?? "";
            var current = root;
            var parts = full[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < parts.Length; i++)
            {
                current = Path.Combine(current, parts[i]);
                FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
                if (info.LinkTarget is null) continue;
                if (hops >= 40 || info.ResolveLinkTarget(returnFinalTarget: true) is not { } target) return null;
                // The target can itself sit behind a link further up: resolve it, and what is left, from the top.
                return Of(Path.Combine([target.FullName, .. parts[(i + 1)..]]), hops + 1);
            }
            return current.Length == 0 ? full : current;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }
}
