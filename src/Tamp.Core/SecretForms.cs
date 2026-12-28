namespace Tamp;

/// <summary>
/// The texts a secret can appear as in what Tamp writes. Output is written and masked line by line, and a value with a
/// quote in it is escaped on a printed command line and in an MSBuild property, so the value as it is does not always
/// match.
/// </summary>
internal static class SecretForms
{
    /// <summary>
    /// A line of a multi-line secret is hidden where it stands alone only from this length. Shorter lines, such as the
    /// braces of a JSON document, are also ordinary log text; hiding each of them would make the log unreadable. Six is
    /// also the most that the Azure Pipelines agent accepts as its own minimum (<c>MinSecretLengthLimit</c>).
    /// </summary>
    internal const int MinLineLength = 6;

    internal static bool IsMultiLine(string value) => value.AsSpan().ContainsAny('\r', '\n');

    /// <summary>
    /// The lines to hide of a value with line breaks, without the space around them. The only line of a value, as in one
    /// read from a file that ends with a line break, is the whole secret and counts whatever its length.
    /// </summary>
    internal static IReadOnlyList<string> Lines(string value)
    {
        var lines = value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines.Length <= 1 ? lines : lines.Where(l => l.Length >= MinLineLength).Distinct(StringComparer.Ordinal).ToArray();
    }

    /// <summary>The short lines of a secret may hold this many letters and digits together without a warning.</summary>
    internal const int MaxVisibleCharacters = 8;

    /// <summary>
    /// How many lines of <paramref name="value"/> stay visible where they stand alone, because they are too short to hide,
    /// if that is worth a warning; else 0. It is when these lines hold more than <see cref="MaxVisibleCharacters"/> letters
    /// and digits together, or when no line is long enough to hide. The short last line of a PEM key is not. Lines without
    /// a letter or a digit, such as a brace, do not count: they give nothing away.
    /// </summary>
    internal static int VisibleLinesToWarnAbout(string value)
    {
        var lines = value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length <= 1) return 0;
        var visible = lines.Where(l => l.Length < MinLineLength && l.Any(char.IsLetterOrDigit)).ToList();
        return visible.Sum(l => l.Count(char.IsLetterOrDigit)) > MaxVisibleCharacters || lines.All(l => l.Length < MinLineLength)
            ? visible.Count
            : 0;
    }

    /// <summary>
    /// A value of one line without the spaces around it, when it has some and is long enough to look for without them;
    /// else null. Tools often trim what they print.
    /// </summary>
    internal static string? Trimmed(string value)
        => value.Trim() is var trimmed && trimmed.Length != value.Length && trimmed.Length >= MinLineLength ? trimmed : null;

    /// <summary>Every text to look for when redacting <paramref name="value"/>.</summary>
    internal static IEnumerable<string> All(string value)
    {
        var whole = value.Trim('\r', '\n');
        if (whole != value) yield return value;
        foreach (var text in Texts(whole).Distinct(StringComparer.Ordinal))
        {
            yield return text;
            if (!text.Contains('"')) continue;
            yield return Printed(text);
            yield return text.Replace("\"", "%22", StringComparison.Ordinal);    // SetProperty of the DotNet settings
            var argument = InnerArgument(text);
            yield return argument;
            yield return Printed(argument);
        }
    }

    private static IEnumerable<string> Texts(string whole)
    {
        if (!IsMultiLine(whole)) return Trimmed(whole) is { } trimmed ? [whole, trimmed] : [whole];
        var unix = whole.Replace("\r\n", "\n", StringComparison.Ordinal);
        return [whole, unix, unix.Replace("\n", "\r\n", StringComparison.Ordinal), .. Lines(whole)];
    }

    /// <summary>As <see cref="ProcessRunner.Print"/> writes it.</summary>
    private static string Printed(string text) => text.Replace("\"", "\\\"", StringComparison.Ordinal);

    /// <summary>
    /// As <c>DotNetCoverage.Collect</c> passes it on: the backslashes before a quote are doubled. A test in
    /// Tamp.DotNetCoverage.V18.Tests holds the two together.
    /// </summary>
    private static string InnerArgument(string text)
    {
        var escaped = new System.Text.StringBuilder(text.Length + 8);
        var backslashes = 0;
        foreach (var c in text)
        {
            if (c == '"') escaped.Append('\\', backslashes + 1);
            backslashes = c == '\\' ? backslashes + 1 : 0;
            escaped.Append(c);
        }
        return escaped.ToString();
    }
}
