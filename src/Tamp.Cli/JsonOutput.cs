namespace Tamp.Cli;

/// <summary>
/// Passes on the standard output of <c>dotnet run</c> when the build was asked for JSON (#332): to standard error until the
/// JSON begins, because that is what the compile printed, and from there on to standard output. The bytes are not changed,
/// and none waits for the end of its line.
/// </summary>
/// <remarks>
/// <para>
/// The JSON begins with the first line that is only <c>{</c> (<c>--list</c>, <c>--plan</c>) or starts with <c>{"</c>
/// (<c>--reporter json</c>). A <c>{</c> alone is not enough: a warning about a file named <c>{x}.txt</c> starts with it.
/// </para>
/// <para>
/// This, and not a compile of its own before <c>dotnet run --no-build</c>: that takes every such call one more
/// evaluation of the project (3.3 s instead of 1.3 s for <c>tamp --list --format json</c> on Tamp's own build).
/// </para>
/// </remarks>
internal sealed class JsonOutput
{
    // What the child printed is in the pipe when it has ended, and to read that takes no waiting. So once reads have waited
    // this long in all, they wait for a process that the child left behind and that holds the pipe open.
    private static readonly TimeSpan Look = TimeSpan.FromMilliseconds(50), LongEnough = TimeSpan.FromSeconds(2);

    private readonly Stream _from, _json, _other;
    private readonly Thread _thread;
    private volatile bool _reading; // not while it writes: whoever reads our output may be slow
    private IOException? _failed;

    private enum At { LineStart, Brace, InLine, Json }
    private At _at = At.LineStart;

    /// <param name="from">What the child prints.</param>
    /// <param name="json">Gets the JSON and what comes after it.</param>
    /// <param name="other">Gets what comes before.</param>
    public JsonOutput(Stream from, Stream json, Stream other)
    {
        (_from, _json, _other) = (from, json, other);
        // Blocking reads on a thread of its own, as in ProcessOutput, and in the background for the same reason.
        _thread = new Thread(Copy) { IsBackground = true, Name = "tamp: passes on a build's stdout" };
        _thread.Start();
    }

    /// <summary>The child has ended: wait until all it printed is passed on. Throws when that could not be written.</summary>
    public void WaitForEnd()
    {
        var waited = TimeSpan.Zero;
        while (waited < LongEnough && !_thread.Join(Look))
            if (_reading) waited += Look;
        if (Volatile.Read(ref _failed) is { } failed) throw failed;
    }

    private void Copy()
    {
        var buffer = new byte[16 * 1024];
        try
        {
            while (true)
            {
                _reading = true;
                var read = _from.Read(buffer, 0, buffer.Length);
                _reading = false;
                if (read <= 0) break;
                Pass(buffer.AsSpan(0, read));
            }
            if (_at == At.Brace) Write(_other, "{"u8);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { /* the pipe is gone: nothing more comes */ }
    }

    private void Pass(ReadOnlySpan<byte> bytes)
    {
        var start = 0;
        for (var i = 0; i < bytes.Length && _at != At.Json; i++)
        {
            var b = bytes[i];
            if (_at == At.Brace)
            {
                // The brace is held back until this byte says whose it is; `start` is after it.
                _at = b is (byte)'"' or (byte)'\r' or (byte)'\n' ? At.Json : At.InLine;
                Write(_at == At.Json ? _json : _other, "{"u8);
            }
            else if (_at == At.LineStart && b == (byte)'{')
            {
                Write(_other, bytes[start..i]);
                start = i + 1;
                _at = At.Brace;
            }
            else _at = b == (byte)'\n' ? At.LineStart : At.InLine;
        }
        Write(_at == At.Json ? _json : _other, bytes[start..]);
    }

    private void Write(Stream to, ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty || _failed is not null) return;
        try
        {
            to.Write(bytes);
            to.Flush();
        }
        catch (IOException ex) { Volatile.Write(ref _failed, ex); } // read on: the build must not wait for us
    }
}
