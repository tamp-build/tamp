using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Tamp.Migrate.Rewriting;

/// <summary>The public types of .NET itself, read from the runtime this tool runs on, and only when one is asked for.</summary>
internal static class FrameworkTypes
{
    private static readonly Lazy<CSharpCompilation> Framework = new(() =>
    {
        // The runtime's own directory: what else is on the list is this tool's.
        var paths = (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        var runtime = System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory();
        return CSharpCompilation.Create("Framework", references: paths.Where(p => p.StartsWith(runtime, StringComparison.OrdinalIgnoreCase)).Select(p => MetadataReference.CreateFromFile(p)));
    });

    public static IEnumerable<MetadataReference> References => Framework.Value.References;

    public static bool Has(string ns, string type) => (ns == "System" || ns.StartsWith("System.", StringComparison.Ordinal))
        && Framework.Value.GetTypesByMetadataName($"{ns}.{type}").Any(t => t.DeclaredAccessibility == Accessibility.Public);
}
