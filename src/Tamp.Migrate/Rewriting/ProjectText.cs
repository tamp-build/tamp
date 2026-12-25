using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Tamp.Migrate.Rewriting;

/// <summary>
/// A changed project file as text. Writing an <see cref="XDocument"/> out normalises all of it (quotes, the space in a tag,
/// attributes on lines of their own), so what the change didn't touch is copied from the original.
/// </summary>
internal static class ProjectText
{
    // A comment, CDATA section, processing instruction, tag, or the text between two of them.
    private static readonly Regex Piece = new("""<!--.*?-->|<!\[CDATA\[.*?\]\]>|<\?.*?\?>|<(?:"[^"]*"|'[^']*'|[^"'>])*>|[^<]+""",
        RegexOptions.CultureInvariant | RegexOptions.Singleline, TimeSpan.FromSeconds(5));

    public static string Of(XDocument changed, string original)
    {
        // Its declaration isn't part of what a document writes, and neither is the space around it.
        var start = original.TrimStart().StartsWith("<?xml", StringComparison.Ordinal) ? original.IndexOf("?>", StringComparison.Ordinal) + 2 : 0;
        while (start < original.Length && char.IsWhiteSpace(original[start])) start++;
        var end = original.TrimEnd().Length;

        var written = Pieces(original[start..end]);
        var before = Pieces(Write(XDocument.Parse(original, LoadOptions.PreserveWhitespace)));
        var after = Pieces(Write(changed));
        var eol = original.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        // Piece for piece the same document; a document type with a subset is the one thing that isn't, and then it is written as new.
        var kept = written.Count == before.Count ? Kept(before, after) : new int[after.Count].Select(_ => -1).ToArray();
        return original[..start] + string.Concat(after.Select((p, i) => kept[i] >= 0 ? written[kept[i]] : p.ReplaceLineEndings(eol))) + original[end..];
    }

    private static string Write(XDocument document) => document.ToString(SaveOptions.DisableFormatting).Trim();

    private static List<string> Pieces(string text)
    {
        var pieces = Piece.Matches(text).Select(m => m.Value).ToList();
        return pieces.Sum(p => p.Length) == text.Length ? pieces : [text]; // never less than the text
    }

    // For each piece after, the one before that it is; -1 for a new one. The longest common subsequence.
    private static int[] Kept(List<string> before, List<string> after)
    {
        var length = new int[before.Count + 1, after.Count + 1];
        for (var i = before.Count - 1; i >= 0; i--)
            for (var j = after.Count - 1; j >= 0; j--)
                length[i, j] = before[i] == after[j] ? length[i + 1, j + 1] + 1 : Math.Max(length[i + 1, j], length[i, j + 1]);

        var kept = new int[after.Count];
        for (int i = 0, j = 0; j < after.Count;)
        {
            if (i < before.Count && before[i] == after[j]) kept[j++] = i++;
            else if (i < before.Count && length[i + 1, j] >= length[i, j + 1]) i++;
            else kept[j++] = -1;
        }
        return kept;
    }
}
