using System.Text;

namespace Tamp.Migrate;

/// <summary>
/// The text of a user's file, read and written in the encoding it is in: a rewrite is not to change the bytes of what it
/// leaves alone. The encoding is the one of its byte order mark; without one UTF-8 if the bytes are valid UTF-8, and else the
/// Western Windows code page, which is how the C# compiler goes on too.
/// </summary>
internal static class TextFile
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static string Read(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var encoding = Of(bytes);
        var mark = encoding.Preamble.Length;
        return encoding.GetString(bytes, mark, bytes.Length - mark);
    }

    /// <summary>Replaces the text of a file that exists and keeps its encoding, byte order mark included.</summary>
    public static void Replace(string path, string text)
    {
        var encoding = Of(File.ReadAllBytes(path));
        File.WriteAllBytes(path, [.. encoding.Preamble, .. encoding.GetBytes(text)]);
    }

    // The encoding, whose preamble is the mark the file has.
    private static Encoding Of(byte[] bytes)
    {
        // UTF-32's little-endian mark starts with UTF-16's.
        Encoding[] marked = [new UTF8Encoding(true), new UTF32Encoding(false, true), new UTF32Encoding(true, true), new UnicodeEncoding(false, true), new UnicodeEncoding(true, true)];
        if (Array.Find(marked, e => bytes.AsSpan().StartsWith(e.Preamble)) is { } found) return found;
        try
        {
            Utf8.GetCharCount(bytes);
            return Utf8;
        }
        catch (DecoderFallbackException)
        {
            return CodePagesEncodingProvider.Instance.GetEncoding(1252)!;
        }
    }
}
