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
/// checkout around them.
/// </para>
/// <para>
/// What it can't read is an error that says why, never a guess: a repository that stores its refs in the reftable
/// format, and a bare repository, which has no working tree. <c>GIT_DIR</c> and <c>GIT_WORK_TREE</c> are not
/// followed: the answer is about the directory asked for.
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

    /// <summary>Id of the current commit: 40 hexadecimal digits, or 64 in a repository created with <c>--object-format=sha256</c>.</summary>
    public string Commit { get; }

    /// <summary>
    /// Origin remote URL, or null if no <c>origin</c> remote is configured. The value in the repository's own config
    /// file, with quotes and escapes decoded; <c>[include]</c> and <c>url.*.insteadOf</c> are not applied.
    /// </summary>
    public string? RemoteUrl { get; }

    public bool IsDetachedHead => Branch is null;

    /// <summary>
    /// Load by walking up from <paramref name="startDirectory"/> looking for
    /// a <c>.git</c> directory, or the <c>.git</c> file of a linked worktree or submodule. Throws if none is found, or if
    /// the repository is in a format this type can't read.
    /// </summary>
    public static GitRepository Load(AbsolutePath startDirectory)
        => Load(startDirectory, Environment.GetEnvironmentVariable);

    internal static GitRepository Load(AbsolutePath startDirectory, Func<string, string?> getEnv)
    {
        var root = LocateGitRoot(startDirectory.Value);
        if (root is null)
            throw new InvalidOperationException(
                $"No .git found above '{startDirectory}'.{GitDirHint(getEnv("GIT_DIR"))}");

        var rootPath = AbsolutePath.Create(root);
        var gitDir = ResolveGitDirectory(rootPath / ".git");
        var commonDir = ResolveCommonDirectory(gitDir);

        var config = GitConfigFile.Read(commonDir / "config");
        var (branch, commit) = ReadHead(gitDir, commonDir, ReadFormat(config, commonDir));
        var remoteUrl = ReadOriginUrl(config);

        return new GitRepository(rootPath, branch, commit, remoteUrl);
    }

    private static string? LocateGitRoot(string startDirectory)
    {
        var current = new DirectoryInfo(startDirectory);
        while (current is not null)
        {
            if (HasGit(current.FullName)) return current.FullName;
            // Going on from here would find the checkout around it, and report that one's commit.
            if (current.Name != ".git" && IsGitDirectory(current.FullName))
                throw new InvalidOperationException(
                    $"'{current.FullName}' is a git directory without a working tree (a bare repository, for example), and " +
                    "[GitRepository] describes a working tree. Use a clone of it, or 'git worktree add'.");
            current = current.Parent;
        }
        return null;
    }

    /// <summary>The same three names git looks for.</summary>
    private static bool IsGitDirectory(string directory)
        => File.Exists(Path.Combine(directory, "HEAD"))
            && Directory.Exists(Path.Combine(directory, "objects"))
            && Directory.Exists(Path.Combine(directory, "refs"));

    private static string GitDirHint(string? gitDir) => string.IsNullOrEmpty(gitDir)
        ? ""
        : $" GIT_DIR is set to '{gitDir}', but Tamp does not read it. Put a file named .git at the root of the working tree, " +
          "with the line 'gitdir: <path of the git directory>'; git reads that file too.";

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

    /// <summary>
    /// The length of an object id in this repository: 40 for SHA-1, 64 for SHA-256. Throws for a format whose refs
    /// this type can't read, because a wrong commit is worse than none (#294).
    /// </summary>
    private static int ReadFormat(GitConfigFile config, AbsolutePath gitDir)
    {
        var refStorage = config.Values("extensions.refstorage").LastOrDefault() ?? "files";
        if (refStorage != "files")
            throw new InvalidOperationException(
                $"The repository '{gitDir}' stores its refs in the '{refStorage}' format, which [GitRepository] can't read, so the " +
                "current branch and commit are unknown. Ask git for them ('git rev-parse HEAD', 'git branch --show-current'), or " +
                "convert the repository with 'git refs migrate --ref-format=files' (git 2.46 or later).");

        var objectFormat = config.Values("extensions.objectformat").LastOrDefault() ?? "sha1";
        return objectFormat switch
        {
            "sha1" => 40,
            "sha256" => 64,
            _ => throw new InvalidOperationException(
                $"The repository '{gitDir}' uses the object format '{objectFormat}', which [GitRepository] does not know. " +
                "It knows 'sha1' and 'sha256'."),
        };
    }

    private static (string? branch, string commit) ReadHead(AbsolutePath gitDir, AbsolutePath commonDir, int idLength)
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
            var commit = ResolveRef(commonDir, refPath, idLength);
            return (branch, commit);
        }
        // Detached HEAD: HEAD itself contains the commit.
        return (null, ObjectId(head, idLength, headPath));
    }

    private static string ResolveRef(AbsolutePath gitDir, string refPath, int idLength)
    {
        // A loose ref wins over packed-refs, which may have an older commit. One that is damaged is an error, as in git.
        var loose = gitDir / refPath;
        if (loose.FileExists())
            return ObjectId(loose.ReadAllText().Trim(), idLength, loose);

        var packed = gitDir / "packed-refs";
        if (packed.FileExists())
        {
            foreach (var raw in packed.ReadAllLines())
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#') || line.StartsWith('^')) continue;
                var space = line.IndexOf(' ');
                if (space >= 0 && string.Equals(line[(space + 1)..], refPath, StringComparison.Ordinal))
                    return ObjectId(line[..space], idLength, packed);
            }
        }
        throw new InvalidOperationException($"Could not resolve ref '{refPath}' in {gitDir}");
    }

    private static string ObjectId(string value, int length, AbsolutePath source)
        => value.Length == length && value.All(char.IsAsciiHexDigit)
            ? value
            : throw new InvalidOperationException(
                $"'{source}' does not have a commit id of {length} hexadecimal digits where one is expected, so the current commit is unknown.");

    /// <summary>
    /// The URL git fetches from: the first one, where an empty value discards those before it. As written in the
    /// config, so <c>url.*.insteadOf</c> is not applied.
    /// </summary>
    private static string? ReadOriginUrl(GitConfigFile config)
        => config.Values("remote.origin.url").OfType<string>().Aggregate(
            (string?)null, (first, url) => url.Length == 0 ? null : first ?? url);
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
