using System.Text.Json;

namespace Tamp.Sarif;

/// <summary>
/// What a run says about its files: <c>artifacts</c> (§3.14.15), for the locations that name their file by position in
/// that array (§3.4.5), and <c>originalUriBaseIds</c> (§3.14.14), for those with a relative uri.
/// </summary>
internal sealed class SarifArtifactUris(SarifRun run)
{
    private Artifact[]? _artifacts;

    private Artifact[] Artifacts => _artifacts ??= run.ReadArray("artifacts", Read);

    /// <summary>The uri of the location, or of the artifact it points at; null when neither names a file.</summary>
    /// <remarks>
    /// Null for a file inside another one, such as an archive, too: its uri is its path in there (§3.24.2).
    /// </remarks>
    public string? Of(SarifArtifactLocation? location)
    {
        if (location is null) return null;
        if (location.Uri.Length > 0) return location.Uri;

        return At(IndexOf(location)) is { Parent: null } artifact ? artifact.Uri : null;
    }

    /// <summary>
    /// The file the location means; null when it has neither a uri nor an index. Without a usable uri, the index still
    /// tells the files of one run apart. The same index in another run is another file.
    /// </summary>
    public SarifFilePlace? PlaceOf(SarifArtifactLocation location, int runIndex)
    {
        var own = location.Uri.Length > 0 ? location.Uri : null;
        if (own is not null && SarifFilePlace.IsAbsolute(own)) return Place(own, null);

        var index = IndexOf(location);
        var artifact = At(index);
        if (artifact?.Parent is not null) return InContainer(own, artifact) ?? Unnamed();

        if (own is not null) return Place(own, location.UriBaseId ?? (artifact?.Uri == own ? artifact.BaseId : null));
        if (artifact?.Uri is { } uri) return Place(uri, artifact.BaseId);
        return index is null ? null : Unnamed();

        SarifFilePlace Unnamed()
        {
            var name = $"(run {runIndex}, artifact {index})";
            return new(name, name, null, null);
        }
    }

    /// <summary>The position in the run's <c>artifacts</c>, or null when it is not set.</summary>
    public static int? IndexOf(SarifArtifactLocation location) =>
        location.AdditionalProperties is { } members && members.TryGetValue("index", out var index) ? index.AsIndex() : null;

    /// <summary>
    /// A nested artifact: the place of the outermost one, then the path in each. Two archives can both have the same path,
    /// so it is null when one of them has no name (§3.24.2 allows an offset instead) or does not exist.
    /// </summary>
    private SarifFilePlace? InContainer(string? own, Artifact nested)
    {
        var paths = new Stack<string>();
        for (var (artifact, uri) = (nested, own ?? nested.Uri); uri is not null; uri = artifact.Uri)
        {
            if (artifact.Parent is null) return paths.Aggregate(Place(uri, artifact.BaseId), static (place, path) => place.Inside(path));

            paths.Push(uri);
            if (paths.Count > Artifacts.Length || At(artifact.Parent) is not { } parent) return null; // A loop, or no such parent.
            artifact = parent;
        }

        return null;
    }

    private SarifFilePlace Place(string uri, string? baseId) => SarifFilePlace.Resolve(uri, baseId, FindBase);

    private (string? Uri, string? BaseId) FindBase(string id)
    {
        var entry = run.Member("originalUriBaseIds").Member(id);
        return (entry.Text("uri"), entry.Text("uriBaseId"));
    }

    private Artifact? At(int? index) => index is { } i && i < Artifacts.Length ? Artifacts[i] : null;

    private static Artifact Read(JsonElement artifact)
    {
        var location = artifact.Member("location");
        return new(location.Text("uri"), location.Text("uriBaseId"), artifact.Member("parentIndex").AsIndex());
    }

    private sealed record Artifact(string? Uri, string? BaseId, int? Parent);
}
