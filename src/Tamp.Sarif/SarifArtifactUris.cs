using System.Text.Json;

namespace Tamp.Sarif;

/// <summary>
/// The uris of a run's <c>artifacts</c> (§3.14.15), for the locations that name their file by position in that array
/// and not by uri (§3.4.5).
/// </summary>
internal sealed class SarifArtifactUris(SarifRun run)
{
    private string?[]? _uris;

    /// <summary>The uri of the location, or of the artifact it points at; null when neither names a file.</summary>
    public string? Of(SarifArtifactLocation? location)
    {
        if (location is null) return null;
        if (location.Uri.Length > 0) return location.Uri;

        _uris ??= Read(run);
        return IndexOf(location) is { } index && index < _uris.Length ? _uris[index] : null;
    }

    /// <summary>The position in the run's <c>artifacts</c>, or null when it is not set. -1 means the same (§3.7.4).</summary>
    public static int? IndexOf(SarifArtifactLocation location) => Index(location.AdditionalProperties, "index");

    private static int? Index(Dictionary<string, JsonElement>? members, string name) =>
        members is not null && members.TryGetValue(name, out var value) ? Index(value) : null;

    private static int? Index(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var index) && index >= 0 ? index : null;

    private static string?[] Read(SarifRun run) =>
        run.AdditionalProperties is { } members && members.TryGetValue("artifacts", out var artifacts) && artifacts.ValueKind == JsonValueKind.Array
            ? [.. artifacts.EnumerateArray().Select(Uri)]
            : [];

    private static string? Uri(JsonElement artifact)
    {
        if (artifact.ValueKind != JsonValueKind.Object) return null;

        // The uri of a file inside another one, such as an archive, is its path in there (§3.24.2). Two archives can both have it.
        if (artifact.TryGetProperty("parentIndex", out var parent) && Index(parent) is not null) return null;

        return artifact.TryGetProperty("location", out var location) && location.ValueKind == JsonValueKind.Object
            && location.TryGetProperty("uri", out var uri) && uri.ValueKind == JsonValueKind.String
            && uri.GetString() is { Length: > 0 } text
                ? text
                : null;
    }
}
