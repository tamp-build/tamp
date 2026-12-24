namespace Tamp;

/// <summary>
/// How a <see cref="ITargetDefinition.Produces"/> argument relates to the repository root (#280, #289). The matcher only
/// understands file globs relative to a directory: given an absolute one, or the name of a directory, it matches nothing
/// and reports nothing; given <c>../x/*.zip</c>, it matches files outside the root.
/// </summary>
internal static class ProducedPath
{
    private static readonly char[] Separators = ['/', '\\'];   // the matcher takes both, on every OS

    /// <summary>
    /// The files under <paramref name="root"/> that <paramref name="glob"/> stands for: those it matches, or everything
    /// in the directory it names. <c>LeavesRoot</c> is true when it points outside the root, where nothing is recorded.
    /// </summary>
    public static (IReadOnlyList<AbsolutePath> Files, bool LeavesRoot) Find(string glob, AbsolutePath root)
    {
        var pattern = Normalize(glob, root);
        var matched = root.GlobFiles(pattern);
        if (matched.Count == 0 && IsDirectoryBelow(pattern, root))
            matched = root.GlobFiles(pattern.TrimEnd(Separators) + "/**/*");

        var files = matched.Where(f => TryMakeRelative(f.Value, root, out _)).ToList();
        return (files, files.Count < matched.Count || (files.Count == 0 && IsOutside(glob, root)));
    }

    /// <summary>
    /// <paramref name="glob"/> relative to <paramref name="root"/> with forward slashes when it is an absolute path
    /// under it; otherwise <paramref name="glob"/> unchanged.
    /// </summary>
    public static string Normalize(string glob, AbsolutePath root)
        => TryMakeRelative(glob, root, out var relative) ? relative : glob;

    /// <summary>
    /// <see cref="Normalize"/> against <see cref="TampBuild.RootDirectory"/>, for a target being declared. Listing the
    /// targets works where no root can be located, so there the glob is kept as written.
    /// </summary>
    public static string NormalizeForCatalog(string glob)
    {
        if (!Path.IsPathFullyQualified(glob ?? string.Empty)) return glob!;
        try { return Normalize(glob!, TampBuild.RootDirectory); }
        catch (InvalidOperationException) { return glob!; }
    }

    /// <summary>
    /// Whether <paramref name="glob"/> points outside <paramref name="root"/>: an absolute path that is not under it, or a
    /// relative one that climbs out with <c>..</c>. On Linux and macOS this is also true of a root-relative glob written
    /// with a leading slash (<c>/artifacts/*.nupkg</c>), which the matcher accepts, so ask only about a glob that matched
    /// nothing.
    /// </summary>
    private static bool IsOutside(string glob, AbsolutePath root)
    {
        if (Path.IsPathFullyQualified(glob)) return !TryMakeRelative(glob, root, out _);

        var fixedPart = glob.Split(Separators, StringSplitOptions.RemoveEmptyEntries).TakeWhile(s => !s.Contains('*')).ToArray();
        return fixedPart.Contains("..") && !TryMakeRelative(FullPath(string.Join('/', fixedPart), root), root, out _);
    }

    // Not the root itself: everything in the repository, .git included, is never what one target produced.
    private static bool IsDirectoryBelow(string pattern, AbsolutePath root)
    {
        if (pattern.Contains('*') || pattern.Trim(Separators).Length == 0) return false;
        var path = FullPath(pattern, root);
        return TryMakeRelative(path, root, out var relative) && relative != "." && Directory.Exists(path);
    }

    private static string FullPath(string relative, AbsolutePath root)
        => Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(root.Value, relative.TrimStart(Separators).Replace('\\', '/'))));

    private static bool TryMakeRelative(string glob, AbsolutePath root, out string relative)
    {
        relative = glob;
        if (!Path.IsPathFullyQualified(glob)) return false;

        var candidate = Path.GetRelativePath(root.Value, glob).Replace(Path.DirectorySeparatorChar, '/');
        if (candidate == ".." || candidate.StartsWith("../", StringComparison.Ordinal) || Path.IsPathFullyQualified(candidate))
            return false;   // above the root, or (Windows) on another drive

        relative = candidate;
        return true;
    }
}
