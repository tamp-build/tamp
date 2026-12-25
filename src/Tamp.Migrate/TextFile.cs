using System.Buffers.Binary;
using System.Text;

namespace Tamp.Migrate;

/// <summary>
/// The text of a user's file, read and written in the encoding it is in: a rewrite is not to change the bytes of what it
/// leaves alone. The encoding is the one of its byte order mark; without one UTF-8 if the bytes are valid UTF-8, and else the
/// Western Windows code page, which is how the C# compiler goes on too.
/// <para>
/// A file can have UTF-8's mark and bytes that aren't UTF-8. Each of those stands in the text as a character that the file
/// has no other use for, and is that byte again when the text is written. In UTF-16 half a character pair stays what it is,
/// and the bytes at the end that are no whole character are not in the text and stay in the file.
/// </para>
/// </summary>
internal static class TextFile
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static string Read(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var encoding = Of(bytes);
        var content = bytes.AsSpan(encoding.Preamble.Length);
        content = content[..^Rest(encoding, content)];
        return StandIn(encoding, content) is { } standIn ? Decode(content, standIn)
            : encoding is UnicodeEncoding ? Units(encoding, content) : encoding.GetString(content);
    }

    /// <summary>The text as the compiler has it, for the places it reports: what isn't valid is U+FFFD, which can be fewer characters than bytes.</summary>
    public static string ReadAsCompiled(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var encoding = Of(bytes);
        return encoding.GetString(bytes.AsSpan(encoding.Preamble.Length));
    }

    /// <summary>Replaces the text of a file that exists and keeps its encoding, byte order mark included.</summary>
    /// <param name="path">The file.</param>
    /// <param name="text">What <see cref="Read"/> gave for it, changed.</param>
    public static void Replace(string path, string text)
    {
        var bytes = File.ReadAllBytes(path);
        var encoding = Of(bytes);
        var content = bytes.AsSpan(encoding.Preamble.Length);
        var written = StandIn(encoding, content) is { } first ? Encode(text, first) : encoding is UnicodeEncoding ? Units(encoding, text) : encoding.GetBytes(text);
        // Not File.WriteAllBytes: Windows refuses that for a hidden file.
        using var file = new FileStream(path, FileMode.Truncate, FileAccess.Write, FileShare.Read);
        file.Write([.. encoding.Preamble, .. written, .. content[^Rest(encoding, content)..]]);
    }

    // How many bytes at the end are no whole character.
    private static int Rest(Encoding encoding, ReadOnlySpan<byte> content) => content.Length % (encoding is UnicodeEncoding ? 2 : encoding is UTF32Encoding ? 4 : 1);

    // UTF-16, unit for unit. Its Encoding makes U+FFFD of a surrogate without the other.
    private static string Units(Encoding encoding, ReadOnlySpan<byte> content)
    {
        var text = new char[content.Length / 2];
        for (var i = 0; i < text.Length; i++)
            text[i] = (char)(IsBigEndian(encoding) ? BinaryPrimitives.ReadUInt16BigEndian(content[(2 * i)..]) : BinaryPrimitives.ReadUInt16LittleEndian(content[(2 * i)..]));
        return new string(text);
    }

    private static byte[] Units(Encoding encoding, string text)
    {
        var bytes = new byte[text.Length * 2];
        for (var i = 0; i < text.Length; i++)
        {
            if (IsBigEndian(encoding)) BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(2 * i), text[i]);
            else BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(2 * i), text[i]);
        }
        return bytes;
    }

    private static bool IsBigEndian(Encoding encoding) => encoding.Preamble[0] == 0xFE;

    /// <summary>What a line of the text ends with; for a text with several, CRLF before LF before CR.</summary>
    public static string LineEnd(string text) => text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : text.Contains('\n') || !text.Contains('\r') ? "\n" : "\r";

    /// <summary>Where the line after the line end at <paramref name="at"/> starts.</summary>
    public static int NextLine(string text, int at) => at + (text[at] == '\r' && at + 1 < text.Length && text[at + 1] == '\n' ? 2 : 1);

    // The encoding, whose preamble is the mark the file has.
    private static Encoding Of(byte[] bytes)
    {
        // UTF-32's little-endian mark starts with UTF-16's.
        Encoding[] marked = [new UTF8Encoding(true), new UTF32Encoding(false, true), new UTF32Encoding(true, true), new UnicodeEncoding(false, true), new UnicodeEncoding(true, true)];
        if (Array.Find(marked, e => bytes.AsSpan().StartsWith(e.Preamble)) is { } found) return found;
        return IsUtf8(bytes) ? Utf8 : CodePagesEncodingProvider.Instance.GetEncoding(1252)!;
    }

    private static bool IsUtf8(ReadOnlySpan<byte> bytes) => System.Text.Unicode.Utf8.IsValid(bytes);

    // ---------------------------------------------------------------- bytes that aren't UTF-8 in a file marked as UTF-8

    // A byte that isn't part of valid UTF-8 is 0x80 or more.
    private const int StandIns = 0x80;

    // The first of the characters that stand for the bytes 0x80 to 0xFF; null when the file has no need of them. For private
    // use, and all of them XML's: a project file is parsed with them in it. Both Read and Replace find the same ones, from the file.
    private static char? StandIn(Encoding encoding, ReadOnlySpan<byte> content)
    {
        if (encoding is not UTF8Encoding || IsUtf8(content)) return null;
        var used = encoding.GetString(content).Select(c => c / StandIns).ToHashSet();
        // Below private use there are the surrogates; the blocks before those are only for a file that has a character of every other.
        for (var block = 0xF8FF / StandIns; block > 0; block--)
            if (block is < 0xD800 / StandIns or >= 0xE000 / StandIns && !used.Contains(block)) return (char)(block * StandIns);
        return null;
    }

    private static string Decode(ReadOnlySpan<byte> bytes, char standIn)
    {
        var text = new StringBuilder(bytes.Length);
        Span<char> character = stackalloc char[2];
        while (!bytes.IsEmpty)
        {
            var valid = Rune.DecodeFromUtf8(bytes, out var rune, out var length) == System.Buffers.OperationStatus.Done;
            if (valid) text.Append(character[..rune.EncodeToUtf16(character)]);
            else foreach (var b in bytes[..length]) text.Append((char)(standIn + b - StandIns));
            bytes = bytes[length..];
        }
        return text.ToString();
    }

    private static byte[] Encode(string text, char standIn)
    {
        var bytes = new List<byte>(text.Length);
        var from = 0;
        for (var i = 0; i <= text.Length; i++)
        {
            var stands = i < text.Length && text[i] >= standIn && text[i] < standIn + StandIns;
            if (!stands && i < text.Length) continue;
            bytes.AddRange(Utf8.GetBytes(text[from..i]));
            if (stands) bytes.Add((byte)(text[i] - standIn + StandIns));
            from = i + 1;
        }
        return [.. bytes];
    }
}
