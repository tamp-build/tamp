using Xunit;

namespace Tamp.Core.Tests;

public sealed class RedactionTableTests
{
    [Fact]
    public void Empty_Table_Passes_Strings_Through()
    {
        var t = new RedactionTable();
        Assert.Equal("hello world", t.Redact("hello world"));
    }

    [Fact]
    public void Registered_Value_Is_Replaced_By_Placeholder()
    {
        var t = new RedactionTable();
        t.Register(new Secret("ApiKey", "verysecret"));
        Assert.Equal("Authorization: <Secret:ApiKey>", t.Redact("Authorization: verysecret"));
    }

    [Fact]
    public void Register_Empty_Value_Is_Noop()
    {
        var t = new RedactionTable();
        t.Register(new Secret("Empty", string.Empty));
        Assert.Equal(0, t.Count);
        Assert.Equal("hello", t.Redact("hello"));
    }

    [Fact]
    public void Multiple_Occurrences_Are_All_Redacted()
    {
        var t = new RedactionTable();
        t.Register(new Secret("X", "abc"));
        Assert.Equal("<Secret:X>def<Secret:X>", t.Redact("abcdefabc"));
    }

    [Fact]
    public void Long_Match_Wins_Over_Short_Match_When_One_Is_Substring_Of_Another()
    {
        var t = new RedactionTable();
        t.Register(new Secret("Short", "abc"));
        t.Register(new Secret("Long", "abcdef"));
        // The long secret's value contains the short secret's value, so the
        // table sorts longest-first and replaces the long match before the
        // short one can steal a substring.
        Assert.Equal("<Secret:Long>", t.Redact("abcdef"));
    }

    [Fact]
    public void Re_Registering_Same_Value_Keeps_First_Placeholder()
    {
        var t = new RedactionTable();
        t.Register(new Secret("First", "value"));
        t.Register(new Secret("Second", "value"));  // Same value, different name.
        Assert.Equal("<Secret:First>", t.Redact("value"));
    }

    [Fact]
    public void RegisterAll_Pulls_From_CommandPlan()
    {
        var plan = new CommandPlan
        {
            Executable = "tool",
            Arguments = [],
            Secrets = [new Secret("A", "alpha"), new Secret("B", "beta")],
        };
        var t = new RedactionTable();
        t.RegisterAll(plan);
        Assert.Equal(2, t.Count);
        Assert.Contains("<Secret:A>", t.Redact("alpha"));
        Assert.Contains("<Secret:B>", t.Redact("beta"));
    }

    [Fact]
    public void Null_Input_Returns_Empty()
    {
        var t = new RedactionTable();
        Assert.Equal(string.Empty, t.Redact(null));
    }

    [Fact]
    public void Concurrent_Registrations_Do_Not_Lose_Entries()
    {
        var t = new RedactionTable();
        Parallel.For(0, 100, i => t.Register(new Secret($"Name{i}", $"value{i}")));
        Assert.Equal(100, t.Count);
        for (var i = 0; i < 100; i++)
            Assert.Equal($"<Secret:Name{i}>", t.Redact($"value{i}"));
    }

    [Fact]
    public void Register_Throws_On_Null_Secret()
    {
        var t = new RedactionTable();
        Assert.Throws<ArgumentNullException>(() => t.Register(null!));
    }

    [Theory]
    [InlineData("say \"cheese\"", "x \"say \\\"cheese\\\"\" y", "x \"<Secret:S>\" y")] // on a printed command line
    [InlineData("say \"cheese\"", "-p:P=say %22cheese%22", "-p:P=<Secret:S>")]                // in an MSBuild property
    [InlineData("from-a-file\n", "key=from-a-file.", "key=<Secret:S>.")]
    [InlineData("ab\n", "key=ab.", "key=<Secret:S>.")]
    public void The_Forms_Tamp_Writes_A_Value_In_Are_Redacted(string value, string text, string expected)
    {
        var t = new RedactionTable();
        t.Register(new Secret("S", value));
        Assert.Equal(expected, t.Redact(text));
        Assert.Equal(1, t.Count);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void Each_Line_Of_A_Multi_Line_Value_Is_Redacted(string lineBreak)
    {
        var t = new RedactionTable();
        t.Register(new Secret("S", string.Join(lineBreak, "{", "  \"probe\": 1,", "last-line", "}")));
        Assert.Equal("  <Secret:S>", t.Redact("  \"probe\": 1,"));
        Assert.Equal("<Secret:S>", t.Redact("\\\"probe\\\": 1,"));
        Assert.Equal("a <Secret:S> b", t.Redact("a last-line b"));
        Assert.Equal("if (x) { }", t.Redact("if (x) { }")); // too short to tell from ordinary text
    }

    [Theory]
    [InlineData("  spaced-value ", "<spaced-value>", "<<Secret:S>>")]
    [InlineData(" ab ", "table", "table")] // without the spaces it is too short to tell from ordinary text
    [InlineData("first-line\nab\nlast-line", "k: first-line\r\nab\r\nlast-line.", "k: <Secret:S>.")]
    [InlineData("first-line\r\nab\r\nlast-line", "k: first-line\nab\nlast-line.", "k: <Secret:S>.")]
    public void Outer_Spaces_And_The_Kind_Of_Line_Break_Do_Not_Matter(string value, string text, string expected)
    {
        var t = new RedactionTable();
        t.Register(new Secret("S", value));
        Assert.Equal(expected, t.Redact(text));
    }

    [Fact]
    public void Combined_Tables_Prefer_The_Longest_Value_Of_All()
    {
        var one = new RedactionTable();
        one.Register(new Secret("Short", "purple-elephant"));
        var other = new RedactionTable();
        other.Register(new Secret("Long", "purple-elephant-sings"));
        Assert.Equal("<Secret:Long>", RedactionTable.Combine(one, null, other).Redact("purple-elephant-sings"));
    }
}
