using Xunit;

namespace Tamp.Core.Tests;

/// <summary>A <c>[NuGetPackage]</c> install that fails or is interrupted is tried again (#247).</summary>
[Collection(nameof(EnvironmentMutatingCollection))]   // finds dotnet on PATH
public sealed class NuGetPackageInstallTests : IDisposable
{
    private readonly Tamp.Tests.TempDirectory _temp = new();

    private AbsolutePath Cache => AbsolutePath.Create(_temp.File("tool-1.0.0"));

    public void Dispose() => _temp.Dispose();

    private static void WriteTool(AbsolutePath dir)
    {
        (dir / ".store").EnsureDirectoryExists();
        (dir / "tool").WriteAllText("the tool");
    }

    private string[] Entries() => Directory.EnumerateFileSystemEntries(_temp.Path).Select(e => Path.GetFileName(e)!).ToArray();

    [Fact]
    public void A_Failed_Install_Is_Reported_Again_On_The_Next_Run()
    {
        // dotnet refuses this version before it asks any feed.
        var package = new NuGetPackageAttribute("tamp-test-" + Guid.NewGuid().ToString("N")) { Version = "not-a-version" };
        var member = typeof(NuGetPackageInstallTests).GetMembers()[0];

        var first = Assert.Throws<InvalidOperationException>(() => package.GetValue(member, typeof(Tool)));
        var second = Assert.Throws<InvalidOperationException>(() => package.GetValue(member, typeof(Tool)));

        Assert.Contains("`dotnet tool install` failed", first.Message);
        Assert.Contains("`dotnet tool install` failed", second.Message);
    }

    [Fact]
    public void A_Failed_Install_Leaves_Nothing_Behind()
    {
        Assert.Throws<InvalidOperationException>(() => NuGetPackageAttribute.EnsureInstalled(Cache, dir =>
        {
            (dir / ".store").EnsureDirectoryExists();
            throw new InvalidOperationException("no network");
        }));

        Assert.Empty(Entries());
    }

    [Fact]
    public void A_Directory_Left_By_An_Interrupted_Install_Is_Replaced()
    {
        (Cache / ".store" / "half").EnsureDirectoryExists();

        NuGetPackageAttribute.EnsureInstalled(Cache, WriteTool);

        Assert.Equal("the tool", (Cache / "tool").ReadAllText());
        Assert.False((Cache / ".store" / "half").DirectoryExists());
        Assert.Equal(["tool-1.0.0"], Entries());
    }

    [Fact]
    public void An_Installed_Tool_Is_Not_Installed_Again()
    {
        NuGetPackageAttribute.EnsureInstalled(Cache, WriteTool);
        NuGetPackageAttribute.EnsureInstalled(Cache, _ => Assert.Fail("installed twice"));
    }

    [Fact]
    public void A_Build_That_Finishes_Second_Uses_The_First_Ones_Install()
    {
        NuGetPackageAttribute.EnsureInstalled(Cache, dir =>
        {
            WriteTool(dir);
            WriteTool(Cache.EnsureDirectoryExists());
            (Cache / "tool").WriteAllText("the other build's");
        });

        Assert.Equal("the other build's", (Cache / "tool").ReadAllText());
        Assert.Equal(["tool-1.0.0"], Entries());
    }
}
