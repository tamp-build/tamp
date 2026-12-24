using System.Diagnostics;
using Xunit;

namespace Tamp.Migrate.Tests;

/// <summary>
/// A link to a directory, on any account: a symbolic link, or on Windows a junction, which needs no privilege. It stands in
/// for macOS, where every temporary directory is behind one (<c>/var</c> is <c>/private/var</c>).
/// </summary>
/// <remarks>A test that needs a link to a <em>file</em> uses <see cref="FileLinkFactAttribute"/>.</remarks>
internal static class DirectoryLink
{
    public static string Create(string link, string target)
    {
        if (!OperatingSystem.IsWindows()) return Directory.CreateSymbolicLink(link, target).FullName;
        using var made = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true })!;
        made.StandardOutput.ReadToEnd();
        made.WaitForExit();
        Assert.NotNull(new DirectoryInfo(link).LinkTarget);
        return link;
    }
}
