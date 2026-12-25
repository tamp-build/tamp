using Xunit;

namespace Tamp.Sarif.Tests;

/// <summary>Captured tool output; see <c>Samples/README.md</c> for how each file was made.</summary>
public static class Samples
{
    public static string OpenGrep => Read("opengrep-1.30.0.sarif");
    public static string Roslyn => Read("roslyn-errorlog.sarif");

    public static TheoryData<string> All => new() { "opengrep-1.30.0.sarif", "roslyn-errorlog.sarif", "trivy-0.70.0.sarif", "osv-scanner-2.3.8.sarif" };

    public static string Read(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Samples", name));
}
