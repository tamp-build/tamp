namespace Tamp.Sarif;

/// <summary>Which file a location means, as far as its run says.</summary>
/// <param name="Uri">
/// The uri as the scanner wrote it; for a file in an archive (§3.24.3) that of the archive, <c>!</c>, and the path in there.
/// </param>
/// <param name="Path"><paramref name="Uri"/> with every base in front that the run gives a uri for, in one spelling.</param>
/// <param name="Root">The base id that <paramref name="Path"/> is relative to and that has no known uri; null when there is none.</param>
/// <param name="BaseId">The base id the scanner wrote (§3.4.4), or null.</param>
internal sealed record SarifFilePlace(string Uri, string Path, string? Root, string? BaseId)
{
    /// <summary>A uri that no other place has: the absolute one if it is known.</summary>
    public string DistinctUri => BaseId is null ? Uri : Root is null ? Path : $"({Root})/{Path}";

    public SarifFilePlace Inside(string path) => this with { Uri = $"{Uri}!{path}", Path = $"{Path}!{path}" };

    /// <summary>
    /// Two places with the same <see cref="Uri"/> are certainly not the same one. That a base is missing, or has only a
    /// name, does not show that: most scanners do not say where their base is.
    /// </summary>
    public bool IsKnownToDifferFrom(SarifFilePlace other, bool sameTool)
    {
        if (Path == other.Path && Root == other.Root) return false;

        // The names of the bases are a tool's own choice, so only names from one tool can be compared.
        if (sameTool && BaseId is not null && other.BaseId is not null && BaseId != other.BaseId) return true;

        return !IsEndOf(Path, other.Path) && !IsEndOf(other.Path, Path);
    }

    private static bool IsEndOf(string path, string whole) => whole == path || whole.EndsWith("/" + path, StringComparison.Ordinal);

    /// <summary>The place of a uri that may be relative to a base (§3.14.14).</summary>
    /// <param name="uri">The uri of the location.</param>
    /// <param name="baseId">Its <c>uriBaseId</c>.</param>
    /// <param name="findBase">The entry of an id in <c>originalUriBaseIds</c>: its uri, and the base that is relative to.</param>
    public static SarifFilePlace Resolve(string uri, string? baseId, Func<string, (string? Uri, string? BaseId)> findBase)
    {
        if (string.IsNullOrEmpty(baseId) || IsAbsolute(uri)) return new(uri, OneSpelling(uri), null, null);

        var path = uri;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var id = baseId; seen.Add(id);)
        {
            var (baseUri, next) = findBase(id);
            if (baseUri is null) return new(uri, OneSpelling(path), id, baseId);

            path = Join(baseUri, path);
            if (IsAbsolute(baseUri)) return new(uri, OneSpelling(path), null, baseId);
            if (next is null) return new(uri, OneSpelling(path), id, baseId);
            id = next;
        }

        return new(uri, OneSpelling(uri), baseId, baseId); // The bases form a loop, so they say nothing.
    }

    // A base SHALL end with a slash (§3.14.14); one that does not is still a directory.
    private static string Join(string baseUri, string path)
    {
        if (baseUri.StartsWith("./", StringComparison.Ordinal)) baseUri = baseUri[2..];
        return baseUri is "" or "." ? path : baseUri[^1] is '/' or '\\' ? baseUri + path : $"{baseUri}/{path}";
    }

    /// <summary>It has a scheme (RFC 3986 §3.1), or a drive letter, which some tools write without one.</summary>
    public static bool IsAbsolute(string uri)
    {
        var colon = uri.IndexOf(':');
        return colon > 0 && char.IsAsciiLetter(uri[0]) && uri.AsSpan(0, colon).IndexOfAnyExcept(SchemeCharacters) < 0;
    }

    private static readonly System.Buffers.SearchValues<char> SchemeCharacters =
        System.Buffers.SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+-.");

    /// <summary>
    /// Two spellings of one uri become the same text (§3.10.1): escaping, and the case of the scheme and of a drive letter.
    /// <c>..</c> is left, because a consumer SHALL NOT resolve it (§3.10.2). Only for comparing; it need not be a valid uri.
    /// </summary>
    private static string OneSpelling(string uri)
    {
        // An escaped slash is not a separator, so it stays escaped. So does the percent sign that says so.
        var text = System.Uri.UnescapeDataString(uri
            .Replace("%25", "%2525", StringComparison.Ordinal)
            .Replace("%2F", "%252F", StringComparison.OrdinalIgnoreCase)).Replace('\\', '/');
        if (!IsAbsolute(text)) return text;

        var colon = text.IndexOf(':');
        var rest = text[(colon + 1)..];
        if (colon == 1) return $"file:///{char.ToUpperInvariant(text[0])}:{rest}";

        var scheme = text[..colon].ToLowerInvariant();
        if (scheme != "file") return $"{scheme}:{rest}";

        if (rest.StartsWith("//localhost/", StringComparison.OrdinalIgnoreCase)) rest = rest["//localhost".Length..];
        else if (rest.StartsWith("///", StringComparison.Ordinal)) rest = rest[2..];
        if (rest is ['/', var drive, ':', ..] && char.IsAsciiLetter(drive)) rest = $"/{char.ToUpperInvariant(drive)}{rest[2..]}";
        return rest.StartsWith("//", StringComparison.Ordinal) ? $"file:{rest}" : $"file://{rest}";
    }
}
