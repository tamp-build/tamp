using Xunit;

namespace Tamp.Migrate.Tests;

/// <summary>A test with a symbolic link to a file, which Windows makes only for an administrator or in developer mode. Skipped where it can't be made.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class FileLinkFactAttribute : FactAttribute
{
    private static readonly Lazy<string?> Problem = new(() =>
    {
        var directory = Directory.CreateTempSubdirectory("tamp-migrate-link-").FullName;
        try
        {
            var target = Path.Combine(directory, "target");
            File.WriteAllText(target, "");
            File.CreateSymbolicLink(Path.Combine(directory, "link"), target);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return $"This account can't create a symbolic link to a file: {ex.Message}"; }
        finally { Directory.Delete(directory, recursive: true); }
    });

    public FileLinkFactAttribute() => Skip = Problem.Value;
}
