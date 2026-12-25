using System.Text;

namespace Tamp;

/// <summary>
/// A <see cref="TextWriter"/> that scrubs every write through a
/// <see cref="RedactionTable"/> before passing it to an inner writer.
/// Wrap any logger output, child-process passthrough writer, or dry-run
/// destination in this to ensure registered secret values never appear
/// downstream verbatim.
/// </summary>
/// <remarks>
/// Redaction is applied per-line for stream APIs. Partial-line writes are
/// buffered until a newline arrives so a secret that lands across two
/// <see cref="Write(char)"/> calls still redacts correctly. A secret of
/// several lines is replaced as a whole when it arrives in one write, and
/// line by line otherwise (see <see cref="RedactionTable"/>).
/// A line ends the way the inner writer ends lines: <c>\n</c> becomes its
/// <see cref="TextWriter.NewLine"/>, and so does <c>\r\n</c> when that is <c>\r\n</c>.
/// </remarks>
public sealed class RedactingTextWriter : TextWriter
{
    private readonly TextWriter _inner;
    private readonly RedactionTable _table;

    /// <summary>What this writer looks for.</summary>
    internal RedactionTable Table => _table;
    private readonly StringBuilder _lineBuffer = new();

    public RedactingTextWriter(TextWriter inner, RedactionTable table)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _table = table ?? throw new ArgumentNullException(nameof(table));
    }

    public override System.Text.Encoding Encoding => _inner.Encoding;

    public override void Write(char value)
    {
        if (value == '\n')
        {
            FlushLineBuffer(appendNewline: true);
        }
        else
        {
            _lineBuffer.Append(value);
        }
    }

    public override void Write(string? value)
    {
        if (value is null) return;
        if (value.Contains('\n'))
        {
            value = _table.RedactMultiLine(_lineBuffer.Append(value).ToString());
            _lineBuffer.Clear();
        }

        var span = value.AsSpan();
        while (!span.IsEmpty)
        {
            var nl = span.IndexOf('\n');
            if (nl < 0)
            {
                _lineBuffer.Append(span);
                break;
            }
            _lineBuffer.Append(span[..nl]);
            FlushLineBuffer(appendNewline: true);
            span = span[(nl + 1)..];
        }
    }

    public override void WriteLine(string? value) => Write(value + "\n");

    public override void WriteLine() => Write('\n');

    public override void Flush()
    {
        if (_lineBuffer.Length > 0) FlushLineBuffer(appendNewline: false);
        _inner.Flush();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) Flush();
        base.Dispose(disposing);
    }

    private void FlushLineBuffer(bool appendNewline)
    {
        var line = _lineBuffer.ToString();
        _lineBuffer.Clear();
        var redacted = _table.Redact(line);
        // The '\r' of a "\r\n" is still at the end here, and the inner writer adds its own (#332). Only after redacting:
        // a secret could end with it.
        if (appendNewline && redacted.EndsWith('\r') && _inner.NewLine == "\r\n") redacted = redacted[..^1];
        if (appendNewline) _inner.WriteLine(redacted);
        else _inner.Write(redacted);
    }
}
