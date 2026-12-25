using FindingsIngest;
using Xunit;

namespace Tamp.Core.Tests;

/// <summary>
/// tamp#255: tools/findings-ingest must not record a scan as succeeded when findings refused its evidence.
/// The tool is not in Tamp.slnx, so the class is compiled into this project.
/// </summary>
public sealed class PostedReceiptsTests
{
    [Theory]
    [InlineData(200, true)]
    [InlineData(201, true)]
    [InlineData(400, false)]
    [InlineData(500, false)]
    [InlineData(0, false)]
    public void A_Receipt_Is_Kept_Only_If_Its_Evidence_Was_Accepted(int status, bool kept)
    {
        var receipts = new List<string>();

        receipts.AddIfAccepted(status, "coverage");

        Assert.Equal(kept ? ["coverage"] : [], receipts);
    }
}
