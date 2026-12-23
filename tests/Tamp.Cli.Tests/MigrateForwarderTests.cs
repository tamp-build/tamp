using Xunit;

namespace Tamp.Cli.Tests;

/// <summary><c>tamp migrate</c> forwards to Tamp.Migrate at the CLI's own version (ADR 0021).</summary>
public sealed class MigrateForwarderTests
{
    [Fact]
    public void Forwards_Everything_After_Migrate_To_The_Same_Version_Of_Tamp_Migrate()
    {
        var args = MigrateForwarder.Arguments("1.19.0", ["nuke", "--dry-run", "--root", "../repo"]);

        // SDK options before the package id: anything after it reaches the tool, not `dotnet tool execute`.
        Assert.Equal(["tool", "execute", "--allow-roll-forward", "Tamp.Migrate@1.19.0", "nuke", "--dry-run", "--root", "../repo"], args);
    }

    [Theory]
    // The tool ran and reported its own problem: 0 success, 2 usage, 3 a dirty working tree.
    [InlineData(0, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    // --verify (tamp-build/tamp#198): 4 unflagged compiler errors remain, 5 the migrated build couldn't be compiled.
    // Both are the tool's answer, and what CI or an agent loop gates on: not a dispatch failure.
    [InlineData(4, false)]
    [InlineData(5, false)]
    // `dotnet tool execute` itself failed (an SDK older than 10 doesn't have it), so the hint is the answer.
    [InlineData(1, true)]
    [InlineData(127, true)]
    public void The_Sdk_Hint_Is_Only_Printed_When_The_Tool_Never_Ran(int exitCode, bool expected)
        => Assert.Equal(expected, MigrateForwarder.DispatchFailed(exitCode));

    /// <summary>
    /// The codes are Tamp.Migrate's own file, linked into the CLI (no reference to Tamp.Migrate or Roslyn):
    /// one added there is known here. This pins what that file says today.
    /// </summary>
    [Fact]
    public void The_Tools_Exit_Codes_Are_Its_Own_List()
    {
        Assert.Equal([0, 2, 3, 4, 5], Tamp.Migrate.MigrateExitCodes.All.Order());
        Assert.Equal(4, Tamp.Migrate.MigrateExitCodes.UnflaggedErrors);
        Assert.Equal(5, Tamp.Migrate.MigrateExitCodes.VerifyNotCompiled);
        Assert.All(Tamp.Migrate.MigrateExitCodes.All, code => Assert.False(MigrateForwarder.DispatchFailed(code)));
    }

    [Fact]
    public void The_Cli_Still_Does_Not_Carry_Roslyn_Or_Tamp_Migrate()
    {
        var referenced = typeof(MigrateForwarder).Assembly.GetReferencedAssemblies().Select(a => a.Name).ToList();
        Assert.DoesNotContain("Tamp.Migrate", referenced);
        Assert.DoesNotContain(referenced, name => name!.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal));
    }

    [Fact]
    public void The_Version_Is_A_Package_Version_Without_Build_Metadata()
    {
        var v = MigrateForwarder.PackageVersion;
        Assert.DoesNotContain('+', v);
        Assert.Matches(@"^\d+\.\d+\.\d+", v);
    }
}
