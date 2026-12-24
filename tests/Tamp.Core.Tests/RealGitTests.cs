using System.Diagnostics;
using Xunit;

namespace Tamp.Core.Tests;

/// <summary>Repositories made by the git on this machine, without its settings, in a directory of the test's own.</summary>
public abstract class RealGitTests : IDisposable
{
    protected const string Origin = "https://example.com/owner/app.git";

    protected readonly string _scratch = Path.Combine(Path.GetTempPath(), "tamp-real-git-" + Guid.NewGuid().ToString("N"));

    protected RealGitTests() => Directory.CreateDirectory(_scratch);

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

    protected string CreateRepository(string name, params string[] initOptions)
    {
        var path = Directory.CreateDirectory(Path.Combine(_scratch, name)).FullName;
        Git(path, ["init", "-q", .. initOptions]);
        Git(path, "symbolic-ref", "HEAD", "refs/heads/main");
        Git(path, "remote", "add", "origin", Origin);
        Commit(path, "first in " + name);
        return path;
    }

    // With forward slashes on Windows too: git config escapes a backslash.
    protected static string Url(string path) => path.Replace('\\', '/');

    // git takes the options before the path and also after it, so the caller's arguments go last.
    protected string AddWorktree(string repository, string location, params string[] args)
    {
        var path = Path.GetFullPath(Path.Combine(_scratch, location));
        Git(repository, ["worktree", "add", "-q", path, .. args]);
        return path;
    }

    protected static void Commit(string workingTree, string message)
        => Git(workingTree, "commit", "-q", "--allow-empty", "-m", message);

    protected static string Git(string workingDirectory, params string[] args)
    {
        var (exitCode, stdout, stderr) = TryGit(workingDirectory, args);
        Assert.True(exitCode == 0, $"git {string.Join(' ', args)}: {stderr}");
        return stdout.Trim();
    }

    /// <summary>For a command that may fail. The output is not trimmed.</summary>
    protected static (int ExitCode, string StdOut, string StdErr) TryGit(string workingDirectory, params string[] args)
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
        // git 3 plans other defaults; a test that wants another format says so with an option, which wins over these.
        start.Environment["GIT_DEFAULT_REF_FORMAT"] = "files";
        start.Environment["GIT_DEFAULT_HASH"] = "sha1";
        foreach (var who in new[] { "AUTHOR", "COMMITTER" })
        {
            start.Environment[$"GIT_{who}_NAME"] = "test";
            start.Environment[$"GIT_{who}_EMAIL"] = "test@example.com";
        }
        using var process = Process.Start(start)!;
        var stderr = process.StandardError.ReadToEndAsync();
        var stdout = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, stdout, stderr.GetAwaiter().GetResult());
    }
}

/// <summary>A test that needs a git feature, skipped with the reason where git is older than the feature.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class GitFactAttribute : FactAttribute
{
    private static readonly Lazy<Version> Installed = new(() =>
    {
        using var git = Process.Start(new ProcessStartInfo("git", "--version") { RedirectStandardOutput = true })!;
        // "git version 2.51.1.windows.1"
        var words = git.StandardOutput.ReadToEnd().Split(' ', StringSplitOptions.TrimEntries);
        var numbers = words[2].Split('.');
        return new Version(int.Parse(numbers[0]), int.Parse(numbers[1]));
    });

    public GitFactAttribute(int major, int minor, string feature)
    {
        if (Installed.Value < new Version(major, minor))
            Skip = $"{feature} needs git {major}.{minor}; this machine has {Installed.Value}.";
    }
}
