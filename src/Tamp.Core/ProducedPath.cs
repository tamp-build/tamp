namespace Tamp;

/// <summary>
/// How a <see cref="ITargetDefinition.Produces"/> argument relates to the repository root (#280). The matcher only
/// understands globs relative to a directory: given an absolute one it matches nothing and reports nothing.
/// </summary>
internal static class ProducedPath
{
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
    /// Whether <paramref name="glob"/> is an absolute path that is not under <paramref name="root"/>. On Linux and macOS
    /// this is also true of a root-relative glob written with a leading slash (<c>/artifacts/*.nupkg</c>), which the
    /// matcher accepts, so ask only about a glob that matched nothing.
    /// </summary>
    public static bool IsOutside(string glob, AbsolutePath root)
        => Path.IsPathFullyQualified(glob) && !TryMakeRelative(glob, root, out _);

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
