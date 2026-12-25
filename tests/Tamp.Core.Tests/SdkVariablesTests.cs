using Tamp.Tests;
using Xunit;

namespace Tamp.Core.Tests;

/// <summary>#336: which of the variables that name an SDK's directories a build keeps.</summary>
public sealed class SdkVariablesTests : IDisposable
{
    private const string Sdks = "MSBuildSDKsPath", Extensions = "MSBuildExtensionsPath";

    private readonly TempDirectory _dotnet = new();
    private readonly string _sdk;

    public SdkVariablesTests()
    {
        _sdk = Directory.CreateDirectory(_dotnet.File("sdk/11.0.101")).FullName;
        File.WriteAllText(Path.Combine(_sdk, "dotnet.dll"), "");
    }

    public void Dispose() => _dotnet.Dispose();

    /// <summary>What a build has of <paramref name="atStart"/>, with what <c>dotnet run</c> adds to it, started by <c>tamp</c> or without it.</summary>
    private Dictionary<string, string?> InTheBuild(Dictionary<string, string?> atStart, bool tamp = true)
    {
        var environment = new Dictionary<string, string?>(atStart);
        if (tamp) SdkVariables.Record(environment);
        environment.TryAdd(Extensions, _sdk);
        environment.TryAdd(Sdks, Path.Combine(_sdk, "Sdks"));
        SdkVariables.Restore(environment.GetValueOrDefault, name => environment.Remove(name));
        return environment;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void What_Dotnet_Run_Set_Is_Removed(bool tamp) =>
        Assert.Equal(["OTHER"], InTheBuild(new() { ["OTHER"] = "1" }, tamp).Keys);

    [Fact]
    public void A_Trailing_Separator_Makes_No_Difference()
    {
        var environment = new Dictionary<string, string?> { [Extensions] = _sdk + Path.DirectorySeparatorChar, [Sdks] = Path.Combine(_sdk, "Sdks") + Path.DirectorySeparatorChar };
        SdkVariables.Restore(environment.GetValueOrDefault, name => environment.Remove(name));
        Assert.Empty(environment);
    }

    [Theory]
    [InlineData(Sdks)]
    [InlineData(Extensions)]
    public void What_The_User_Had_Set_Stays_Also_If_It_Is_An_Sdk(string name)
    {
        var value = name == Sdks ? Path.Combine(_sdk, "Sdks") : _sdk;
        Assert.Equal(new Dictionary<string, string?> { [name] = value }, InTheBuild(new() { [name] = value }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_Directory_That_Is_Not_An_Sdks_Stays(bool tamp)
    {
        var own = new Dictionary<string, string?> { [Sdks] = _dotnet.File("mine/Sdks"), [Extensions] = _dotnet.File("mine") };
        Assert.Equal(own, InTheBuild(own, tamp));
    }

    [Fact]
    public void An_Empty_Value_Is_Not_Taken_For_The_Users()
    {
        var environment = new Dictionary<string, string?> { [Sdks] = "" };
        SdkVariables.Record(environment);
        Assert.False(environment.ContainsKey(SdkVariables.UserSet));
    }

    [Fact]
    public void What_An_Outer_Tamp_Recorded_Does_Not_Count()
    {
        var environment = new Dictionary<string, string?> { [SdkVariables.UserSet] = Sdks };
        Assert.Empty(InTheBuild(environment));
    }
}
