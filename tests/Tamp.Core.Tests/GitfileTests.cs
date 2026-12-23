using System.Diagnostics;
using Xunit;

namespace Tamp.Core.Tests;

/// <summary>
/// #244: in a linked worktree and in a submodule <c>.git</c> is a file that names the git directory. The repositories
/// here are made by git itself, so the layout is git's and what it answers is the expected value.
/// </summary>
public sealed class GitfileTests : IDisposable
{
    private const string Origin = "https://example.com/owner/app.git";

    private readonly string _scratch = Path.Combine(Path.GetTempPath(), "tamp-gitfile-" + Guid.NewGuid().ToString("N"));

    public GitfileTests() => Directory.CreateDirectory(_scratch);

    public void Dispose()
    {
        try
        {
            // Git's object files are read-only, which stops the delete on Windows.
            foreach (var file in Directory.EnumerateFiles(_scratch, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_scratch, recursive: true);
        }
        catch { }
    }

    /// <summary>Beside the main checkout there is nothing further up to find; inside it, the walk used to go on to it.</summary>
    [Theory]
    [InlineData("app-feature")]
    [InlineData("app/.claude/worktrees/feature")]
    public void Linked_Worktree_Is_Its_Own_Root_With_Its_Own_Branch_And_Commit(string location)
    {
        var main = CreateRepository("app");
        var worktree = AddWorktree(main, location, "-b", "feature/x");
        Commit(worktree, "only on the feature branch");
        Assert.True(File.Exists(Path.Combine(worktree, ".git")));

        var repo = AssertLoadsWhatGitSays(worktree);

        Assert.Equal("feature/x", repo.Branch);
        Assert.Equal(Origin, repo.RemoteUrl);
        Assert.NotEqual(GitRepository.Load(AbsolutePath.Create(main)).Commit, repo.Commit);
    }

    [Fact]
    public void Linked_Worktree_Reads_A_Packed_Branch_From_The_Shared_Git_Directory()
    {
        var main = CreateRepository("app");
        var worktree = AddWorktree(main, "app-feature", "-b", "feature");
        Git(main, "pack-refs", "--all");
        Assert.False(File.Exists(Path.Combine(main, ".git", "refs", "heads", "feature")));

        Assert.Equal("feature", AssertLoadsWhatGitSays(worktree).Branch);
    }

    [Fact]
    public void Linked_Worktree_With_A_Detached_Head_Has_No_Branch()
    {
        var main = CreateRepository("app");
        var first = Git(main, "rev-parse", "HEAD");
        Commit(main, "second");
        var worktree = AddWorktree(main, "app-detached", "--detach", first);

        var repo = AssertLoadsWhatGitSays(worktree);

        Assert.True(repo.IsDetachedHead);
        Assert.Equal(first, repo.Commit);
    }

    /// <summary>What git writes with <c>worktree.useRelativePaths</c> (git 2.48).</summary>
    [Fact]
    public void Linked_Worktree_With_A_Relative_Gitdir_Resolves_It_From_The_Directory_Of_The_File()
    {
        var main = CreateRepository("app");
        var worktree = AddWorktree(main, "app-feature", "-b", "feature");
        var gitfile = Path.Combine(worktree, ".git");
        File.SetAttributes(gitfile, FileAttributes.Normal); // git hides it on Windows
        File.WriteAllText(gitfile, "gitdir: ../app/.git/worktrees/app-feature\n");

        Assert.Equal("feature", AssertLoadsWhatGitSays(worktree).Branch);
    }

    [Fact]
    public void Linked_Worktree_Of_A_Bare_Repository_Loads()
    {
        var main = CreateRepository("app");
        Git(_scratch, "clone", "-q", "--bare", Url(main), "app.git");
        var worktree = AddWorktree(Path.Combine(_scratch, "app.git"), "app-feature", "-b", "feature");

        Assert.Equal("feature", AssertLoadsWhatGitSays(worktree).Branch);
    }

    [Fact]
    public void Submodule_Is_Its_Own_Root_With_Its_Own_Remote()
    {
        var library = CreateRepository("library");
        var super = CreateRepository("super");
        Git(super, "-c", "protocol.file.allow=always", "submodule", "--quiet", "add", Url(library), "libs/library");
        var submodule = Path.Combine(super, "libs", "library");
        Assert.StartsWith("gitdir: ../", File.ReadAllText(Path.Combine(submodule, ".git")));

        var onBranch = AssertLoadsWhatGitSays(submodule);
        Assert.Equal("main", onBranch.Branch);
        Assert.NotEqual(Origin, onBranch.RemoteUrl);

        // How `git submodule update` leaves it.
        Git(submodule, "checkout", "-q", "--detach");
        Assert.True(AssertLoadsWhatGitSays(submodule).IsDetachedHead);
    }

    [Fact]
    public void A_Git_File_That_Is_Not_A_Gitfile_Is_An_Error_And_Not_Skipped()
    {
        var main = CreateRepository("app");
        var nested = Directory.CreateDirectory(Path.Combine(main, "nested")).FullName;
        File.WriteAllText(Path.Combine(nested, ".git"), "something else\n");

        var ex = Assert.Throws<InvalidOperationException>(() => GitRepository.Load(AbsolutePath.Create(nested)));

        Assert.Contains(Path.Combine(nested, ".git"), ex.Message);
        Assert.Contains("gitdir:", ex.Message);
    }

    /// <summary>A worktree mounted into a container without its main checkout, or whose main checkout has moved.</summary>
    [Fact]
    public void A_Gitfile_That_Points_Nowhere_Says_Where_It_Points()
    {
        var worktree = Directory.CreateDirectory(Path.Combine(_scratch, "orphan")).FullName;
        File.WriteAllText(Path.Combine(worktree, ".git"), "gitdir: ../gone/.git/worktrees/orphan\n");

        Assert.Equal(worktree, TampBuild.LocateRootDirectory(worktree));
        var ex = Assert.Throws<InvalidOperationException>(() => GitRepository.Load(AbsolutePath.Create(worktree)));

        Assert.Contains(Path.Combine(_scratch, "gone", ".git", "worktrees", "orphan"), ex.Message);
    }

    // ------------------------------------------------------------------ helpers

    // From a subdirectory with no solution anywhere: the case where only .git can say where the root is.
    private static GitRepository AssertLoadsWhatGitSays(string workingTree)
    {
        var below = Directory.CreateDirectory(Path.Combine(workingTree, "build", "bin", "Debug")).FullName;

        Assert.Equal(workingTree, TampBuild.LocateRootDirectory(below));
        var repo = GitRepository.Load(AbsolutePath.Create(below));

        Assert.Equal(workingTree, repo.Root.Value);
        Assert.Equal(Git(workingTree, "rev-parse", "HEAD"), repo.Commit);
        Assert.Equal(Git(workingTree, "branch", "--show-current"), repo.Branch ?? "");
        Assert.Equal(Git(workingTree, "config", "remote.origin.url"), repo.RemoteUrl);
        return repo;
    }

    private string CreateRepository(string name)
    {
        var path = Directory.CreateDirectory(Path.Combine(_scratch, name)).FullName;
        Git(path, "init", "-q");
        Git(path, "symbolic-ref", "HEAD", "refs/heads/main");
        Git(path, "remote", "add", "origin", Origin);
        Commit(path, "first in " + name);
        return path;
    }

    // With forward slashes on Windows too: git config escapes a backslash.
    private static string Url(string path) => path.Replace('\\', '/');

    // git takes the options before the path and also after it, so the caller's arguments go last.
    private string AddWorktree(string repository, string location, params string[] args)
    {
        var path = Path.GetFullPath(Path.Combine(_scratch, location));
        Git(repository, ["worktree", "add", "-q", path, .. args]);
        return path;
    }

    private static void Commit(string workingTree, string message)
        => Git(workingTree, "commit", "-q", "--allow-empty", "-m", message);

    private static string Git(string workingDirectory, params string[] args)
    {
        var start = new ProcessStartInfo("git", args)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        // The tests may run from a git hook, and the machine's own settings (signing, hooks) must not matter.
        foreach (var name in start.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToList())
            start.Environment.Remove(name);
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        foreach (var who in new[] { "AUTHOR", "COMMITTER" })
        {
            start.Environment[$"GIT_{who}_NAME"] = "test";
            start.Environment[$"GIT_{who}_EMAIL"] = "test@example.com";
        }
        using var process = Process.Start(start)!;
        var stderr = process.StandardError.ReadToEndAsync();
        var stdout = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)}: {stderr.GetAwaiter().GetResult()}");
        return stdout.Trim();
    }
}
