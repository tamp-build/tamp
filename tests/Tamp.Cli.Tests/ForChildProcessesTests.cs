using Tamp.Tests;
using Xunit;

namespace Tamp.Cli.Tests;

/// <summary>What a test starts does not have Coverlet's counters, also when the tests run with coverage, as they do in CI (#370).</summary>
public sealed class ForChildProcessesTests
{
    [WindowsFact]
    public void A_Child_Process_Gets_The_Assembly_As_It_Was_Built()
    {
        foreach (var assembly in new[] { "Tamp.Cli", "Tamp.Core", "Tamp.NetCli.V10" })
        {
            var path = ForChildProcesses.File(assembly);
            Assert.False(ForChildProcesses.IsInstrumented(path));
            Assert.NotEqual(Path.Combine(AppContext.BaseDirectory, assembly + ".dll"), path);
        }
    }

    /// <summary>The check sees them where they are: in this process, if coverage is on.</summary>
    [Fact]
    public void An_Assembly_With_Counters_Is_Recognised()
    {
        var core = typeof(TampBuild).Assembly;
        var has = core.GetTypes().Any(t => t.Namespace?.StartsWith("Coverlet.", StringComparison.Ordinal) == true);

        Assert.Equal(has, ForChildProcesses.IsInstrumented(core.Location));
    }
}
