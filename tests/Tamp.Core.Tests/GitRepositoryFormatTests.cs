using Xunit;

namespace Tamp.Core.Tests;

/// <summary>
/// #294: what git writes that <see cref="GitRepository"/> did not read, or read wrongly. git made the repositories,
/// and what it answers is the expected value.
/// </summary>
public sealed class GitRepositoryFormatTests : RealGitTests
{
    // ------------------------------------------------------------------ remote URL

    /// <summary>git does the writing here, so the escapes and quotes are the ones found in real files.</summary>
    [Theory]
    [InlineData(@"C:\repos\x")]
    [InlineData(@"\\server\share\x.git")]
    [InlineData("https://example.com/a;b#c.git")]
    [InlineData(" leading and trailing ")]
    [InlineData("a\"b\tc\\d")]
    [InlineData("git@github.com:owner/repo.git")]
    public void A_Remote_Written_By_Git_Comes_Back_As_It_Was_Given(string url)
    {
        var path = CreateRepository("app");
        Git(path, "config", "remote.origin.url", url);

        Assert.Equal(url, Load(path).RemoteUrl);
        Assert.Equal(url, GitConfigUrl(path));
    }

    [Theory]
    [InlineData("[remote \"origin\"]\n\turl = \"https://e/a b;c#d\" ; comment\n")]
    [InlineData("[remote \"origin\"]\n\turl = https://e/a   b   # comment\n")]
    [InlineData("[remote \"origin\"]\n\turl = https://e/\\\nlong\n")]
    [InlineData("[remote \"origin\"]\n\turl = \"  lead \" x  \n")]
    [InlineData("[remote \"origin\"]\n\turl = half\" quoted \"\n")]
    [InlineData("[remote \"origin\"]\n\turl = https://e/no-line-end")]
    [InlineData("[remote \"origin\"]\n\turl = https://e/backslash-last\\")]
    [InlineData("[remote \"origin\"]\r\n\turl = https://e/crlf\r\n")]
    [InlineData("[remote \"origin\"] url = https://e/same-line\n")]
    [InlineData("[REMOTE \"origin\"]\n\tURL = https://e/case\n")]
    [InlineData("[remote.origin]\n\turl = https://e/dotted\n")]
    [InlineData("[remote \"or\\igin\"]\n\turl = https://e/escaped-name\n")]
    [InlineData("[remote \"Origin\"]\n\turl = https://e/another-remote\n")]
    [InlineData("[remote \"origin\"]\n\t; url = https://e/commented\n\tfetch = x\\\nurl = https://e/not-a-key\n\turl = https://e/real\n")]
    [InlineData("[remote \"origin\"]\n\turl = gh:o/r\n[url \"https://github.com/\"]\n\tinsteadOf = gh:\n")]
    public void A_Config_File_Is_Read_As_Git_Reads_It(string config)
    {
        var path = CreateRepository("app");
        WriteConfig(path, config);

        Assert.Equal(GitConfigUrl(path), Load(path).RemoteUrl);
    }

    [Fact]
    public void Of_Several_Urls_It_Is_The_One_Git_Fetches_From()
    {
        var path = CreateRepository("app");
        WriteConfig(path, "[remote \"origin\"]\n\turl = https://e/one\n\turl = https://e/two\n");

        Assert.Equal("https://e/one", Git(path, "remote", "get-url", "origin"));
        Assert.Equal("https://e/one", Load(path).RemoteUrl);
    }

    [GitFact(2, 46, "An empty URL that clears the list")]
    public void An_Empty_Url_Discards_Those_Before_It()
    {
        var path = CreateRepository("app");
        WriteConfig(path, "[remote \"origin\"]\n\turl = https://e/one\n\turl =\n\turl = https://e/three\n");

        Assert.Equal(Git(path, "remote", "get-url", "origin"), Load(path).RemoteUrl);
    }

    /// <summary>The message must not repeat the line: a remote URL can have a token in it.</summary>
    [Theory]
    [InlineData("[remote \"origin\"]\n\turl = https://user:hunter2@e/x\\q\n", 2)]
    [InlineData("[remote \"origin\"]\n\turl = \"https://user:hunter2@e/x\n", 2)]
    [InlineData("[remote \"origin\"]\n\turl https://user:hunter2@e/x\n", 2)]
    [InlineData("[remote \"origin\"]\n\t= https://user:hunter2@e/x\n", 2)]
    [InlineData("[remote \"origin\" ]\n\turl = https://user:hunter2@e/x\n", 1)]
    [InlineData("[remote origin]\n\turl = https://user:hunter2@e/x\n", 1)]
    [InlineData("[rem*te]\n\turl = https://user:hunter2@e/x\n", 1)]
    [InlineData("[remote\n\turl = https://user:hunter2@e/x\n", 1)]
    [InlineData("[remote \"origin\n\turl = https://user:hunter2@e/x\n", 1)]
    public void A_Config_File_Git_Rejects_Is_An_Error_With_The_Line_Number_And_Not_The_Line(string config, int line)
    {
        var path = CreateRepository("app");
        WriteConfig(path, config);
        Assert.NotEqual(0, TryGit(path, "config", "--get", "remote.origin.url").ExitCode);

        var ex = Assert.Throws<InvalidOperationException>(() => Load(path));

        Assert.StartsWith($"Line {line} of '{Path.Combine(path, ".git", "config")}'", ex.Message);
        Assert.DoesNotContain("hunter2", ex.ToString());
    }

    // ------------------------------------------------------------------ SHA-256

    [GitFact(2, 29, "--object-format=sha256")]
    public void A_Sha256_Repository_Has_A_Commit_Of_64_Digits()
    {
        var path = CreateRepository("app", "--object-format=sha256");
        var head = Git(path, "rev-parse", "HEAD");
        Assert.Equal(64, head.Length);

        AssertHead(path, "main", head);

        Git(path, "pack-refs", "--all");
        Assert.False(File.Exists(Path.Combine(path, ".git", "refs", "heads", "main")));
        AssertHead(path, "main", head);

        Git(path, "checkout", "-q", "--detach");
        AssertHead(path, null, head);
    }

    // ------------------------------------------------------------------ what can't be read

    [GitFact(2, 45, "--ref-format=reftable")]
    public void A_Reftable_Repository_Is_An_Error_That_Names_The_Format()
    {
        var path = CreateRepository("app", "--ref-format=reftable");
        AssertReftableError(path);

        Git(path, "checkout", "-q", "--detach");
        AssertReftableError(path);

        AssertReftableError(AddWorktree(path, "app-feature", "-b", "feature"));
    }

    [GitFact(2, 46, "git refs migrate")]
    public void A_Reftable_Repository_Loads_After_The_Conversion_The_Error_Suggests()
    {
        var path = CreateRepository("app", "--ref-format=reftable");
        Git(path, "refs", "migrate", "--ref-format=files");

        AssertHead(path, "main", Git(path, "rev-parse", "HEAD"));
    }

    [Fact]
    public void An_Object_Format_That_Is_Not_Known_Is_An_Error_That_Names_It()
    {
        var path = CreateRepository("app");
        WriteConfig(path, "[core]\n\trepositoryformatversion = 1\n[extensions]\n\tobjectformat = sha999\n");

        Assert.Contains("'sha999'", Assert.Throws<InvalidOperationException>(() => Load(path)).Message);
    }

    /// <summary>It used to be returned as the commit, whatever it was.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("abc1234")]
    [InlineData("not a commit")]
    [InlineData("8c6611fc5fa9861ddd7467d0ab497ab4022146f968fb61e49536284526df9037")] // SHA-256, in a SHA-1 repository
    public void A_Head_That_Is_Not_A_Commit_Id_Is_An_Error(string head)
    {
        var path = CreateRepository("app");
        var file = Path.Combine(path, ".git", "HEAD");
        File.WriteAllText(file, head + "\n");
        Assert.NotEqual(0, TryGit(path, "rev-parse", "--verify", "HEAD^{commit}").ExitCode);

        Assert.Contains(file, Assert.Throws<InvalidOperationException>(() => Load(path)).Message);
    }

    /// <summary>packed-refs still has the commit before, which used to be the answer.</summary>
    [Fact]
    public void A_Damaged_Branch_File_Is_An_Error_And_Not_The_Older_Packed_Commit()
    {
        var path = CreateRepository("app");
        Git(path, "pack-refs", "--all");
        Commit(path, "second");
        var branch = Path.Combine(path, ".git", "refs", "heads", "main");
        File.WriteAllText(branch, "");
        Assert.NotEqual(0, TryGit(path, "rev-parse", "--verify", "HEAD").ExitCode);

        Assert.Contains("'" + branch + "'", Assert.Throws<InvalidOperationException>(() => Load(path)).Message);
    }

    // ------------------------------------------------------------------ bare repositories and GIT_DIR

    /// <summary>One inside a checkout (a test fixture, a vendored mirror) used to give the commit of that checkout.</summary>
    [Fact]
    public void A_Bare_Repository_Is_An_Error_And_Not_The_Checkout_Around_It()
    {
        var outer = CreateRepository("outer");
        var bare = Path.Combine(outer, "fixtures", "app.git");
        Git(_scratch, "clone", "-q", "--bare", Url(CreateRepository("app")), Url(bare));
        Assert.NotEqual(Git(outer, "rev-parse", "HEAD"), Git(bare, "rev-parse", "HEAD"));

        foreach (var start in new[] { bare, Path.Combine(bare, "refs", "heads") })
        {
            var ex = Assert.Throws<InvalidOperationException>(() => Load(start));
            Assert.Contains($"'{bare}' is a git directory without a working tree", ex.Message);
        }
    }

    [Fact]
    public void A_Start_Inside_The_Git_Directory_Of_A_Checkout_Still_Finds_The_Checkout()
    {
        var path = CreateRepository("app");

        Assert.Equal(path, Load(Path.Combine(path, ".git", "refs")).Root.Value);
    }

    /// <summary>The error's advice is tried too: with the .git file, the same two directories are a repository.</summary>
    [Fact]
    public void A_Git_Directory_Named_Only_By_Git_Dir_Is_An_Error_That_Says_What_To_Do()
    {
        var gitDir = Path.Combine(CreateRepository("elsewhere"), ".git");
        var workingTree = Directory.CreateDirectory(Path.Combine(_scratch, "work")).FullName;
        GitRepository LoadWith(string? value)
            => GitRepository.Load(AbsolutePath.Create(workingTree), name => name == "GIT_DIR" ? value : null);

        var ex = Assert.Throws<InvalidOperationException>(() => LoadWith(gitDir));
        Assert.Contains($"GIT_DIR is set to '{gitDir}'", ex.Message);
        Assert.Contains("gitdir: ", ex.Message);
        Assert.DoesNotContain("GIT_DIR", Assert.Throws<InvalidOperationException>(() => LoadWith(null)).Message);

        File.WriteAllText(Path.Combine(workingTree, ".git"), $"gitdir: {gitDir}\n");
        Assert.Equal(Git(workingTree, "rev-parse", "HEAD"), LoadWith(gitDir).Commit);
    }

    // ------------------------------------------------------------------ helpers

    private static GitRepository Load(string directory) => GitRepository.Load(AbsolutePath.Create(directory));

    private static void WriteConfig(string repository, string content)
        => File.WriteAllText(Path.Combine(repository, ".git", "config"), content);

    // Not trimmed: white space is part of what is being compared. Exit code 1 is "not set".
    private static string? GitConfigUrl(string repository)
    {
        var (exitCode, value, stderr) = TryGit(repository, "config", "--null", "--get", "remote.origin.url");
        Assert.True(exitCode is 0 or 1, stderr);
        return exitCode == 0 ? value.TrimEnd('\0') : null;
    }

    private static void AssertHead(string repository, string? branch, string commit)
    {
        var repo = Load(repository);
        Assert.Equal(branch, repo.Branch);
        Assert.Equal(commit, repo.Commit);
    }

    private static void AssertReftableError(string workingTree)
    {
        Assert.NotEmpty(Git(workingTree, "rev-parse", "HEAD"));
        var ex = Assert.Throws<InvalidOperationException>(() => Load(workingTree));
        Assert.Contains("'reftable' format", ex.Message);
        Assert.Contains("git rev-parse HEAD", ex.Message);
    }
}
