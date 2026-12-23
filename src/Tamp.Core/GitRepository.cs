using System.Text.RegularExpressions;

namespace Tamp;

/// <summary>
/// Read-only view of the consumer repository's git metadata. Reads
/// <c>.git/HEAD</c>, <c>.git/refs/...</c>, and <c>.git/config</c> directly
/// — no shelling out to <c>git</c>.
/// </summary>
/// <remarks>
/// Surface is intentionally narrow for v1: the things a build script
/// reads constantly (current branch, current commit SHA, origin URL) and
/// nothing else. Authoring or query-the-history operations belong to
/// <c>git</c> proper, invocable via a future <c>Tamp.Git</c> module.
/// <para>
/// A linked worktree (<c>git worktree add</c>) and a submodule, where <c>.git</c> is a file that names the
/// git directory, are repositories of their own: root, branch and commit are theirs, not those of the
/// checkout around them. <c>GIT_DIR</c> and <c>GIT_WORK_TREE</c> are not read, and a bare repository is not found.
/// </para>
/// </remarks>
public sealed class GitRepository
{
    private GitRepository(AbsolutePath root, string? branch, string commit, string? remoteUrl)
    {
        Root = root;
        Branch = branch;
        Commit = commit;
        RemoteUrl = remoteUrl;
    }

    /// <summary>Working-tree root (the directory containing <c>.git</c>).</summary>
    public AbsolutePath Root { get; }

    /// <summary>Current branch name, or null if HEAD is detached.</summary>
    public string? Branch { get; }

    /// <summary>40-char SHA-1 of the current commit.</summary>
    public string Commit { get; }

    /// <summary>Origin remote URL, or null if no <c>origin</c> remote is configured.</summary>
    public string? RemoteUrl { get; }

    public bool IsDetachedHead => Branch is null;

    /// <summary>
    /// Load by walking up from <paramref name="startDirectory"/> looking for
    /// a <c>.git</c> directory, or the <c>.git</c> file of a linked worktree or submodule. Throws if none is found.
    /// </summary>
    public static GitRepository Load(AbsolutePath startDirectory)
    {
        var root = LocateGitRoot(startDirectory.Value);
        if (root is null)
            throw new InvalidOperationException(
                $"No .git found above '{startDirectory}'.");

        var rootPath = AbsolutePath.Create(root);
        var gitDir = ResolveGitDirectory(rootPath / ".git");
        var commonDir = ResolveCommonDirectory(gitDir);

        var (branch, commit) = ReadHead(gitDir, commonDir);
        var remoteUrl = ReadOriginUrl(commonDir);

        return new GitRepository(rootPath, branch, commit, remoteUrl);
    }

    private static string? LocateGitRoot(string startDirectory)
    {
        var current = new DirectoryInfo(startDirectory);
        while (current is not null)
        {
            if (HasGit(current.FullName)) return current.FullName;
            current = current.Parent;
        }
        return null;
    }

    /// <summary>
    /// Is <paramref name="directory"/> the root of a git working tree? <c>.git</c> is a directory in an ordinary
    /// checkout and a file in a linked worktree or submodule (#244).
    /// </summary>
    internal static bool HasGit(string directory) => Path.Exists(Path.Combine(directory, ".git"));

    /// <summary><paramref name="dotGit"/> itself when it is a directory, else the directory its <c>gitdir:</c> line names.</summary>
    private static AbsolutePath ResolveGitDirectory(AbsolutePath dotGit)
    {
        if (dotGit.DirectoryExists()) return dotGit;

        const string prefix = "gitdir:";
        var content = dotGit.ReadAllText().Trim();
        if (!content.StartsWith(prefix, StringComparison.Ordinal) || content[prefix.Length..].Trim() is not { Length: > 0 } target)
            throw new InvalidOperationException($"'{dotGit}' is a file, but not one git writes: it has no 'gitdir: <path>'.");

        var gitDir = Resolve(dotGit.Parent!, target);
        if (!gitDir.DirectoryExists())
            throw new InvalidOperationException(
                $"'{dotGit}' says the git directory is '{gitDir}', which does not exist. A linked worktree or submodule " +
                "can only be read where the repository it belongs to is available at that path.");
        return gitDir;
    }

    /// <summary>
    /// Where refs and config are. A linked worktree has only its own HEAD, and a <c>commondir</c> file that names the
    /// repository's git directory; everywhere else it is <paramref name="gitDir"/>.
    /// </summary>
    private static AbsolutePath ResolveCommonDirectory(AbsolutePath gitDir)
    {
        var commonDir = gitDir / "commondir";
        return commonDir.FileExists() ? Resolve(gitDir, commonDir.ReadAllText().Trim()) : gitDir;
    }

    private static AbsolutePath Resolve(AbsolutePath from, string path)
        => AbsolutePath.Create(Path.GetFullPath(path, from.Value));

    private static (string? branch, string commit) ReadHead(AbsolutePath gitDir, AbsolutePath commonDir)
    {
        var headPath = gitDir / "HEAD";
        if (!headPath.FileExists())
            throw new InvalidOperationException($"No HEAD file in the git directory '{gitDir}'.");

        var head = headPath.ReadAllText().Trim();
        if (head.StartsWith("ref:", StringComparison.Ordinal))
        {
            var refPath = head["ref:".Length..].Trim();
            var branch = refPath.StartsWith("refs/heads/", StringComparison.Ordinal)
                ? refPath["refs/heads/".Length..]
                : refPath;
            var commit = ResolveRefSha(commonDir, refPath);
            return (branch, commit);
        }
        // Detached HEAD: HEAD itself contains the SHA.
        if (head.Length == 40 && head.All(IsHexDigit))
            return (null, head);

        // Fallback: try to interpret as a partial SHA — unlikely but harmless.
        return (null, head);
    }

    private static string ResolveRefSha(AbsolutePath gitDir, string refPath)
    {
        // Try loose ref file first.
        var loose = gitDir / refPath;
        if (loose.FileExists())
        {
            var s = loose.ReadAllText().Trim();
            if (s.Length == 40 && s.All(IsHexDigit)) return s;
        }
        // Fall back to packed-refs.
        var packed = gitDir / "packed-refs";
        if (packed.FileExists())
        {
            foreach (var raw in packed.ReadAllLines())
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#') || line.StartsWith('^')) continue;
                var space = line.IndexOf(' ');
                if (space < 0) continue;
                var sha = line[..space];
                var name = line[(space + 1)..];
                if (sha.Length == 40 && string.Equals(name, refPath, StringComparison.Ordinal))
                    return sha;
            }
        }
        throw new InvalidOperationException($"Could not resolve ref '{refPath}' in {gitDir}");
    }

    // `.*` then Trim, rather than `\s*(?<url>.+?)\s*$`: the lazy form re-tries `\s*$` at every
    // character and goes quadratic on a long whitespace run. This form is linear.
    private static readonly Regex RemoteUrlRegex = TampRegex.Create(@"^\s*url\s*=(?<url>.*)$");

    private static string? ReadOriginUrl(AbsolutePath gitDir)
    {
        var configPath = gitDir / "config";
        if (!configPath.FileExists()) return null;
        var inOriginSection = false;
        foreach (var raw in configPath.ReadAllLines())
        {
            var line = raw.TrimStart();
            if (line.StartsWith('['))
            {
                // Section header.
                inOriginSection = line.StartsWith("[remote \"origin\"]", StringComparison.Ordinal);
                continue;
            }
            if (!inOriginSection) continue;
            var m = TampRegex.Match(RemoteUrlRegex, line, $"a remote line of {configPath}");
            if (m.Success && m.Groups["url"].Value.Trim() is { Length: > 0 } url) return url;
        }
        return null;
    }

    private static bool IsHexDigit(char c)
        => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
}

/// <summary>
/// Auto-inject a <see cref="GitRepository"/> built from the consumer
/// repository's git metadata. In a linked worktree or submodule, that is the worktree's or submodule's own.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
public sealed class GitRepositoryAttribute : ValueInjectionAttribute
{
    public override object? GetValue(System.Reflection.MemberInfo member, Type memberType)
        => GitRepository.Load(TampBuild.RootDirectory);
}
