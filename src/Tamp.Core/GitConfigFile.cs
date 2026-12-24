using System.Text;

namespace Tamp;

/// <summary>
/// Reads one git config file the way git does (<c>config.c</c>): escapes, quotes, comments, continued lines, and
/// names that ignore case except in the quoted part of a section header (#294).
/// </summary>
/// <remarks>
/// <c>[include]</c> is not followed and <c>url.*.insteadOf</c> is not applied: the entries are what this file says.
/// A file git rejects is rejected here too. The error gives the line number and not the line, which may hold a
/// remote's credentials.
/// </remarks>
internal sealed class GitConfigFile
{
    private readonly List<(string Name, string? Value)> _entries = [];
    private readonly string _path;
    private readonly string _text;
    private int _position;
    private int _line = 1;

    private GitConfigFile(string path, string text)
    {
        _path = path;
        _text = text;
    }

    /// <summary>The entries of <paramref name="path"/>; none when the file does not exist.</summary>
    public static GitConfigFile Read(AbsolutePath path)
    {
        var config = new GitConfigFile(path.Value, path.FileExists() ? path.ReadAllText().Replace("\r\n", "\n") : "");
        config.Parse();
        return config;
    }

    /// <summary>
    /// Every value of <paramref name="name"/> in file order, null where the entry has no <c>=</c>. The section and the
    /// key are lower case, as in <c>remote.origin.url</c>.
    /// </summary>
    public IEnumerable<string?> Values(string name)
        => _entries.Where(e => string.Equals(e.Name, name, StringComparison.Ordinal)).Select(e => e.Value);

    private void Parse()
    {
        var section = "";
        while (_position < _text.Length)
        {
            var c = Next();
            if (IsSpace(c)) continue;
            if (IsCommentStart(c)) SkipToEndOfLine();
            else if (c == '[') section = ReadSectionHeader();
            else if (char.IsAsciiLetter(c)) ReadEntry(section, c);
            else throw Bad();
        }
    }

    /// <summary><c>[core]</c>, <c>[remote "origin"]</c>, or the old <c>[remote.origin]</c>.</summary>
    private string ReadSectionHeader()
    {
        var name = new StringBuilder();
        while (true)
        {
            var c = NextOnLine();
            if (c == ']') return name.ToString();
            if (IsSpace(c))
            {
                ReadSubsection(name, c);
                return name.ToString();
            }
            if (!IsKeyCharacter(c) && c != '.') throw Bad();
            name.Append(char.ToLowerInvariant(c));
        }
    }

    private void ReadSubsection(StringBuilder name, char c)
    {
        while (IsSpace(c)) c = NextOnLine();
        if (c != '"') throw Bad();
        name.Append('.');
        while ((c = NextOnLine()) != '"')
            name.Append(c == '\\' ? NextOnLine() : c);
        if (NextOnLine() != ']') throw Bad();
    }

    private void ReadEntry(string section, char first)
    {
        var key = new StringBuilder().Append(char.ToLowerInvariant(first));
        var c = Next();
        for (; IsKeyCharacter(c); c = Next()) key.Append(char.ToLowerInvariant(c));
        while (c is ' ' or '\t') c = Next();
        if (c is not ('\n' or '=')) throw Bad();

        _entries.Add(($"{section}.{key}", c == '=' ? ReadValue() : null));
    }

    private string ReadValue()
    {
        var value = new StringBuilder();
        var keep = 0; // the length without the unquoted white space at the end
        var quoted = false;
        while (true)
        {
            var c = Next();
            if (c == '\n')
                return quoted ? throw Bad() : value.ToString(0, keep);
            if (!quoted && IsCommentStart(c))
            {
                SkipToEndOfLine();
                return value.ToString(0, keep);
            }
            if (!quoted && IsSpace(c))
            {
                if (value.Length > 0) value.Append(c);
                continue;
            }
            if (c == '"') quoted = !quoted;
            else if (c != '\\') value.Append(c);
            else if (ReadEscape() is { } escaped) value.Append(escaped);
            keep = value.Length;
        }
    }

    /// <summary>The character after a backslash, or null at the end of a line, which the next line continues.</summary>
    private char? ReadEscape() => Next() switch
    {
        '\n' => null,
        't' => '\t',
        'n' => '\n',
        'b' => '\b',
        '\\' => '\\',
        '"' => '"',
        _ => throw Bad(),
    };

    private void SkipToEndOfLine()
    {
        while (Next() != '\n') { /* to the end of the line */ }
    }

    /// <summary>The next character; the end of the file reads as the end of a line.</summary>
    private char Next()
    {
        var c = _position < _text.Length ? _text[_position] : '\n';
        _position++;
        if (c == '\n') _line++;
        return c;
    }

    private char NextOnLine() => Next() is var c and not '\n' ? c : throw Bad();

    // A line that ended where it should not is the one before the one we are on now.
    private InvalidOperationException Bad()
    {
        var line = _position > 0 && (_position > _text.Length || _text[_position - 1] == '\n') ? _line - 1 : _line;
        return new($"Line {line} of '{_path}' is not valid git config; git rejects the file too.");
    }

    private static bool IsSpace(char c) => c is ' ' or '\t' or '\r' or '\n';

    private static bool IsCommentStart(char c) => c is '#' or ';';

    private static bool IsKeyCharacter(char c) => char.IsAsciiLetterOrDigit(c) || c == '-';
}
