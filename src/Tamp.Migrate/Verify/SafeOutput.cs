using System.Text.RegularExpressions;

namespace Tamp.Migrate.Verify;

// Self-contained like VerifyReport.cs: `tamp mcp` in Tamp.Cli links it.

/// <summary>What may be repeated of a line a child process printed, in a report or to an agent.</summary>
internal static class SafeOutput
{
    // MSBuild's Exec task quotes the command it ran, arguments and all: MSB3073, and its siblings to MSB3079.
    private static readonly Regex ExecError = new(@"^MSB307\d$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    // Only the end of the whole sentence: digits anywhere else can be the command's own.
    private static readonly Regex ExitedWith = new(@"exited with code (?<code>-?\d+)\.?$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    // A feed address can carry a user name and token, or a signature in its query.
    private static readonly Regex UrlSecrets = new(@"(?<scheme>://)[^/\s@'""]+@|(?<=://[^\s?'""]*)\?[^\s'"")]+", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    /// <summary>
    /// A line written for a CI runner, not for a reader (<c>::add-mask::…</c>, <c>##vso[…]</c>). It can carry the very
    /// value that is being hidden, so it is dropped whole.
    /// </summary>
    public static bool IsRunnerCommand(string line)
    {
        var text = line.TrimStart();
        return text.StartsWith("::", StringComparison.Ordinal) || text.StartsWith("##", StringComparison.Ordinal)
            || text.Contains("::add-mask::", StringComparison.OrdinalIgnoreCase) || text.Contains("##vso[", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>One MSBuild error, as <c>ID: text</c>, without the text of a command it ran or the credentials in an address.</summary>
    public static string Error(string id, string text)
    {
        if (ExecError.IsMatch(id))
        {
            var code = ExitedWith.Match(text) is { Success: true } m ? $"exited with code {m.Groups["code"].Value}" : "failed";
            return $"{id}: a command the build runs {code} (the command is left out)";
        }
        return $"{id}: {WithoutUrlSecrets(text)}";
    }

    public static string WithoutUrlSecrets(string text) => UrlSecrets.Replace(text, "${scheme}");
}
