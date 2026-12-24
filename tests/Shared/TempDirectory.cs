namespace Tamp.Tests;

/// <summary>
/// A directory of a test's own, removed with everything in it afterwards. A test puts every file it makes in one: a file
/// directly in the machine's temp directory stays when a test is stopped, and a solution there makes that whole directory
/// look like a build root to every build and test below it (tamp-build/tamp#285).
/// </summary>
internal sealed class TempDirectory : IDisposable
{
    /// <summary>Its full path.</summary>
    public string Path { get; } = Directory.CreateTempSubdirectory("tamp-tests-").FullName;

    /// <summary>The path of a file in it, which is not created.</summary>
    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* something still has a file in it open */ }
    }
}
