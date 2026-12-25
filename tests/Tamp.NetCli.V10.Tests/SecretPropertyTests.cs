using Xunit;

namespace Tamp.NetCli.V10.Tests;

/// <summary><c>SetProperty</c> writes a value with a quote or a separator differently; as a secret it stays hidden.</summary>
public sealed class SecretPropertyTests
{
    [Theory]
    [InlineData("plain-probe-value")]
    [InlineData("tab\"by cat")]
    [InlineData("semi;colon\"by cat")]
    [InlineData("\"quoted;already by cat\"")]
    [InlineData("back;slash by cat\\")]
    [InlineData("50% by cat")]
    public void A_Secret_In_A_Property_Is_Redacted_On_A_Printed_Command_Line(string value)
    {
        var table = new RedactionTable();
        table.Register(new Secret("S", value));
        var printed = new StringWriter();

        var writer = new RedactingTextWriter(printed, table);
        ProcessRunner.Print(DotNet.Build(s => s.SetProperty("P", value)), "Build", null, writer);
        writer.Flush();

        Assert.Contains("<Secret:S>", printed.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("cat", printed.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("probe", printed.ToString(), StringComparison.Ordinal);
    }
}
