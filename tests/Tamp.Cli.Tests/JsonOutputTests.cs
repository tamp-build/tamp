using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using Tamp.Tests;
using Xunit;

namespace Tamp.Cli.Tests;

/// <summary>#332: which part of what <c>dotnet run</c> prints is the build's JSON.</summary>
public sealed class JsonOutputTests
{
    private static readonly TimeSpan Limit = HangWatch.Guard;

    [Theory]
    [InlineData("", "{\r\n  \"a\": 1\r\n}\r\n")]
    [InlineData("", "{\n}\n")]
    [InlineData("", "{\"seq\":0}\n{\"seq\":1}\n")]
    [InlineData("a.cs(1,1): warning: x\r\n", "{\"no\":\"line end\"}")]
    [InlineData("a\n\n b {\n [\n[credentials] log in\n", "{\n}\nafter it\n")]
    [InlineData("{x}.txt : warning : a file with such a name\n", "{\"a\":1}\n")]
    [InlineData("{{\n{ a\n{", "")] // no JSON at all, and a brace at the very end
    [InlineData("error, without a line end", "")]
    [InlineData("h\u00e9 \u2717\n", "{\"\u00e9\":\"\u2717\"}\n")]
    public void The_Json_Begins_Where_A_Line_Is_A_Brace_Or_Starts_An_Object(string other, string json)
    {
        var printed = Encoding.UTF8.GetBytes(other + json);
        foreach (var size in new[] { 1, 2, 7, printed.Length }) // wherever the reads happen to divide it
        {
            using MemoryStream stdout = new(), stderr = new();
            new JsonOutput(new InPieces(printed, size), stdout, stderr).WaitForEnd();
            Assert.Equal((json, other), (Encoding.UTF8.GetString(stdout.ToArray()), Encoding.UTF8.GetString(stderr.ToArray())));
        }
    }

    /// <summary>An event is passed on when it is printed, and a prompt has no line end.</summary>
    [Fact]
    public void Nothing_Waits_For_What_Comes_Next()
    {
        var child = new AnonymousPipeServerStream(PipeDirection.Out);
        using var from = new AnonymousPipeClientStream(PipeDirection.In, child.ClientSafePipeHandle);
        using var closedFirst = child; // on Unix, `from` cannot be closed while it is read
        using Arrivals stdout = new(), stderr = new();
        _ = new JsonOutput(from, stdout, stderr);

        foreach (var (text, to) in new[] { ("Password: ", stderr), ("\n", stderr), ("{\"seq\":0}\n", stdout), ("{\"seq\":1", stdout) })
        {
            child.Write(Encoding.UTF8.GetBytes(text));
            to.WaitFor(text);
        }
    }

    /// <summary>A process that the build left behind has the pipe too, and may print for ever.</summary>
    [Fact]
    public void A_Process_Left_Behind_Does_Not_Keep_Tamp()
    {
        var child = new AnonymousPipeServerStream(PipeDirection.Out);
        using var from = new AnonymousPipeClientStream(PipeDirection.In, child.ClientSafePipeHandle);
        using var closedFirst = child; // on Unix, `from` cannot be closed while it is read
        using Arrivals stdout = new(), stderr = new();
        using var stop = new ManualResetEventSlim();
        var output = new JsonOutput(from, stdout, stderr);
        child.Write("{\"seq\":0}\n"u8);
        var leftBehind = new Thread(() => { while (!stop.Wait(TimeSpan.FromMilliseconds(200))) child.Write("{\"x\":0}\n"u8); }) { IsBackground = true };
        leftBehind.Start();

        var waiting = new Thread(output.WaitForEnd) { IsBackground = true };
        waiting.Start();
        var ended = waiting.Join(Limit);
        stop.Set();
        leftBehind.Join();

        Assert.True(ended, "It still waits.");
        stdout.WaitFor("{\"seq\":0}\n");
    }

    /// <summary>A full disk is an error, and the build is still read to its end so that it does not hang.</summary>
    [Fact]
    public void Output_That_Cannot_Be_Written_Is_An_Error()
    {
        var from = new InPieces(Encoding.UTF8.GetBytes("{\"seq\":0}\n{\"seq\":1}\n"), 5);
        var output = new JsonOutput(from, new Full(), Stream.Null);

        Assert.Equal("full", Assert.Throws<IOException>(output.WaitForEnd).Message);
        Assert.Equal(from.Length, from.Position);
    }

    private sealed class InPieces(byte[] bytes, int size) : MemoryStream(bytes)
    {
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, size));
    }

    private sealed class Full : MemoryStream
    {
        public override void Write(ReadOnlySpan<byte> buffer) => throw new IOException("full");
    }

    /// <summary>Hands out what has been written since the last look.</summary>
    private sealed class Arrivals : MemoryStream
    {
        private readonly StringBuilder _text = new();

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            lock (_text) _text.Append(Encoding.UTF8.GetString(buffer));
        }

        public void WaitFor(string text)
        {
            var waited = Stopwatch.StartNew();
            while (true)
            {
                lock (_text)
                    if (_text.ToString().StartsWith(text, StringComparison.Ordinal))
                    {
                        _text.Remove(0, text.Length);
                        return;
                    }
                Assert.True(waited.Elapsed < Limit, $"'{text}' was not passed on.");
                Thread.Sleep(5);
            }
        }
    }
}
