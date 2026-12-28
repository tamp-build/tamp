using Xunit;

namespace Tamp.Core.Tests;

public sealed class RedactingTextWriterTests
{
    private static (RedactingTextWriter Writer, StringWriter Sink, RedactionTable Table) Setup(params (string Name, string Value)[] secrets)
    {
        var sink = new StringWriter();
        var table = new RedactionTable();
        foreach (var (n, v) in secrets) table.Register(new Secret(n, v));
        var w = new RedactingTextWriter(sink, table);
        return (w, sink, table);
    }

    [Fact]
    public void WriteLine_Redacts_Single_Line()
    {
        var (w, sink, _) = Setup(("A", "secret"));
        w.WriteLine("Authorization: secret");
        w.Flush();
        Assert.Equal("Authorization: <Secret:A>" + Environment.NewLine, sink.ToString());
    }

    [Fact]
    public void Write_Buffers_Until_Newline_Then_Redacts()
    {
        var (w, sink, _) = Setup(("A", "secret"));
        // Stream the secret one character at a time across two writes; the
        // line buffer must hold both halves and redact when the newline
        // arrives.
        w.Write("Authorization: sec");
        w.Write("ret\n");
        Assert.Equal("Authorization: <Secret:A>" + Environment.NewLine, sink.ToString());
    }

    [Fact]
    public void Char_By_Char_Write_Redacts_Across_Boundary()
    {
        var (w, sink, _) = Setup(("A", "secret"));
        foreach (var ch in "Authorization: secret\n") w.Write(ch);
        Assert.Equal("Authorization: <Secret:A>" + Environment.NewLine, sink.ToString());
    }

    [Fact]
    public void Multiple_Lines_Each_Redacted_Independently()
    {
        var (w, sink, _) = Setup(("A", "alpha"));
        w.Write("alpha is here\nand alpha here too\n");
        var lines = sink.ToString().Split(Environment.NewLine);
        Assert.Equal("<Secret:A> is here", lines[0]);
        Assert.Equal("and <Secret:A> here too", lines[1]);
    }

    [Fact]
    public void Flush_Without_Newline_Still_Redacts_Buffered_Content()
    {
        var (w, sink, _) = Setup(("A", "secret"));
        w.Write("trailing secret");
        w.Flush();
        Assert.Equal("trailing <Secret:A>", sink.ToString());
    }

    [Fact]
    public void Empty_Table_Produces_Identical_Output()
    {
        var (w, sink, _) = Setup();
        w.WriteLine("nothing to redact");
        w.Flush();
        Assert.Equal("nothing to redact" + Environment.NewLine, sink.ToString());
    }

    [Fact]
    public void Late_Registration_Affects_Subsequent_Lines_Not_Already_Flushed_Ones()
    {
        var (w, sink, table) = Setup();
        w.WriteLine("alpha is unredacted");
        table.Register(new Secret("A", "alpha"));
        w.WriteLine("alpha is now redacted");
        w.Flush();
        var lines = sink.ToString().Split(Environment.NewLine);
        Assert.Equal("alpha is unredacted", lines[0]);
        Assert.Equal("<Secret:A> is now redacted", lines[1]);
    }

    [Fact]
    public void Constructor_Throws_On_Null_Inner()
    {
        Assert.Throws<ArgumentNullException>(() => new RedactingTextWriter(null!, new RedactionTable()));
    }

    [Fact]
    public void Constructor_Throws_On_Null_Table()
    {
        Assert.Throws<ArgumentNullException>(() => new RedactingTextWriter(TextWriter.Null, null!));
    }

    [Fact]
    public void Encoding_Mirrors_Inner_Writer()
    {
        var sink = new StringWriter();
        var w = new RedactingTextWriter(sink, new RedactionTable());
        Assert.Equal(sink.Encoding, w.Encoding);
    }

    [Fact]
    public void Dispose_Flushes_Buffer()
    {
        var sink = new StringWriter();
        var table = new RedactionTable();
        table.Register(new Secret("A", "secret"));
        using (var w = new RedactingTextWriter(sink, table))
        {
            w.Write("trailing secret");
        }
        Assert.Equal("trailing <Secret:A>", sink.ToString());
    }

    /// <summary>#332: on Windows, each line of a captured log ended in <c>\r\r\n</c>.</summary>
    [Fact]
    public void A_Windows_Line_End_Is_Not_Doubled()
    {
        var sink = new StringWriter { NewLine = "\r\n" };
        var w = new RedactingTextWriter(sink, new RedactionTable());

        w.Write("one\r\ntwo\r\n");
        w.WriteLine("three\r\nfour");
        foreach (var ch in "five\r\n") w.Write(ch);
        w.Write("six" + "\r");
        w.Write("\n\r\n");
        w.Write("50%\r100%\r\r\n"); // a progress line: only the end of the line is one

        Assert.Equal("one\r\ntwo\r\nthree\r\nfour\r\nfive\r\nsix\r\n\r\n50%\r100%\r\r\n", sink.ToString());
    }

    [Fact]
    public void Where_Lines_End_In_A_Line_Feed_A_Carriage_Return_Is_Kept()
    {
        var sink = new StringWriter { NewLine = "\n" };
        new RedactingTextWriter(sink, new RedactionTable()).Write("one\r\ntwo\n");
        Assert.Equal("one\r\ntwo\n", sink.ToString());
    }

    [Fact]
    public void A_Secret_That_Ends_In_A_Carriage_Return_Is_Still_Redacted()
    {
        var (w, sink, _) = Setup(("A", "secret\r"));
        sink.NewLine = "\r\n";
        w.Write("x secret\r\n");
        Assert.Equal("x <Secret:A>\r\n", sink.ToString());
    }

    [Fact]
    public void A_Value_With_A_Line_Break_At_The_End_Does_Not_Join_Two_Lines()
    {
        var (w, sink, _) = Setup(("A", "from-a-file\n"));
        w.Write("key: from-a-file\nnext\n");
        Assert.Equal(["key: <Secret:A>", "next", ""], sink.ToString().Split(Environment.NewLine));
    }

    [Fact]
    public void A_Multi_Line_Value_Written_At_Once_Leaves_None_Of_Its_Lines()
    {
        var (w, sink, _) = Setup(("A", "first-line\nab\ncd"));
        w.WriteLine("key: first-line\nab\ncd.");
        w.Write("again first-line\nab\ncd");
        w.Write("\n");
        Assert.Equal(["key: <Secret:A>.", "again <Secret:A>", ""], sink.ToString().Split(Environment.NewLine));
    }

    public static TheoryData<string, string, string> MultiLineWrites()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var way in new[] { "one Write", "one WriteLine", "line by line", "char by char" })
            foreach (var valueEnd in new[] { "\r\n", "\n" })
                foreach (var writerEnd in new[] { "\r\n", "\n" })
                    data.Add(way, valueEnd, writerEnd);
        return data;
    }

    /// <summary>The secret has CR LF line ends; what is written has these or LF, as a tool may have changed them.</summary>
    [Theory]
    [MemberData(nameof(MultiLineWrites))]
    public void A_Multi_Line_Secret_Is_Redacted_And_No_Line_End_Is_Doubled_Or_Lost(string way, string valueEnd, string writerEnd)
    {
        var (w, sink, _) = Setup(("A", "first-line\r\nsecond-line\r\nthird-line"));
        sink.NewLine = writerEnd;
        string[] lines = ["before", "first-line", "second-line", "third-line", "after"];
        var text = string.Join(valueEnd, lines);

        switch (way)
        {
            case "one Write": w.Write(text + valueEnd); break;
            case "one WriteLine": w.WriteLine(text); break;
            case "line by line": foreach (var line in lines) w.Write(line + valueEnd); break;
            default: foreach (var c in text + valueEnd) w.Write(c); break;
        }

        // Written at once, the value is one name; in parts, each line is one.
        string[] expected = way.StartsWith("one", StringComparison.Ordinal)
            ? ["before", "<Secret:A>", "after"]
            : ["before", "<Secret:A>", "<Secret:A>", "<Secret:A>", "after"];
        // A writer that ends lines in LF keeps the CR it is given.
        var end = writerEnd == "\r\n" ? "\r\n" : valueEnd;
        var last = way == "one WriteLine" ? writerEnd : end;
        Assert.Equal(string.Join(end, expected) + last, sink.ToString());
    }

    [Theory]
    [InlineData("\r\n")]
    [InlineData("\n")]
    public void A_Secret_That_Ends_In_A_Windows_Line_End_Keeps_It(string writerEnd)
    {
        var (w, sink, _) = Setup(("A", "first-line\r\nsecond-line\r\n"));
        sink.NewLine = writerEnd;
        w.Write("key: first-line\r\nsecond-line\r\nnext\r\n");
        Assert.Equal("key: <Secret:A>\r\nnext\r\n", sink.ToString());
    }
}
