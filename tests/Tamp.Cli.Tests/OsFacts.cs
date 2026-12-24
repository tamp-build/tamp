using Xunit;

namespace Tamp.Cli.Tests;

/// <summary>A test that needs Unix signals.</summary>
public sealed class UnixFactAttribute : FactAttribute
{
    public UnixFactAttribute()
    {
        if (OperatingSystem.IsWindows()) Skip = "Unix signals; Windows has console control events, tested separately.";
    }
}

/// <summary>A test that needs a tool only Linux has with these options (<c>script</c> on a pipe, <c>setsid</c>).</summary>
public sealed class LinuxFactAttribute : FactAttribute
{
    public LinuxFactAttribute(params string[] tools)
    {
        if (!OperatingSystem.IsLinux()) Skip = "Uses the util-linux tools `script` and `setsid` to get a pseudo-terminal or a process group of its own.";
        else if (tools.FirstOrDefault(t => !File.Exists("/usr/bin/" + t)) is { } missing) Skip = $"/usr/bin/{missing} (util-linux) is not installed.";
    }
}

/// <summary>A test that needs Windows console control events.</summary>
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "Windows console control events.";
    }
}
