using System.Text.Json;

namespace FindingsIngest;

/// <summary>What the SBOM in a directory proves.</summary>
internal enum SbomState
{
    /// <summary>No SBOM: its step failed or never started.</summary>
    Missing,

    /// <summary>An SBOM that lists nothing, or is not an SBOM.</summary>
    Incomplete,

    /// <summary>The SBOM lists components.</summary>
    Complete,
}

/// <summary>
/// Decides whether <c>sbom.cdx.json</c> may be recorded (tamp#291). CycloneDX for .NET exits 0 and writes an
/// SBOM with an empty component list when it finds no packages. Every repository that uses this tool has
/// packages, so that means the SBOM step failed. Recorded, it would read as a build with no dependencies and,
/// after a CVE scan of nothing, no CVEs.
/// </summary>
internal static class SbomFileEvidence
{
    public const string SbomFile = "sbom.cdx.json";

    public static (SbomState State, string Detail) Read(string evidenceDir)
    {
        var path = Path.Combine(evidenceDir, SbomFile);
        if (!File.Exists(path)) return (SbomState.Missing, $"missing {path}");
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var components = doc.RootElement.GetProperty("components").GetArrayLength();
            return components == 0
                ? (SbomState.Incomplete, $"{path} lists no components, so the SBOM step did not work")
                : (SbomState.Complete, $"{components} components");
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return (SbomState.Incomplete, $"{path} is not a CycloneDX SBOM ({ex.Message})");
        }
    }
}
