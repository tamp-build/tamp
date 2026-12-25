namespace Tamp.Sarif;

/// <summary>
/// The key of every result of a log. A key selector sees no run, so it gets each result with what its run says about the
/// first location filled in (#343, #350).
/// </summary>
internal sealed class SarifResultKeys(Func<SarifResult, string> keySelector)
{
    private readonly record struct Item(SarifResult Result, SarifFilePlace? Place, string Tool, string Key);

    /// <summary>One key per result, by run and position.</summary>
    /// <remarks>
    /// The uri is left as the scanner wrote it at first. Most scanners give a base that has only a name, or none, so two
    /// of them that report one file can only be matched by that. Where this gives one key to places that are known to be
    /// different, the key is taken again with a uri that tells them apart. Only findings that would otherwise become one
    /// are compared, so where the rest of the log was scanned has no influence.
    /// </remarks>
    public List<string[]> Of(SarifLog log)
    {
        var runs = log.Runs.Select(ItemsOf).ToList();
        var mixed = runs.SelectMany(static items => items)
            .Where(static item => item.Place is not null)
            .GroupBy(static item => (item.Key, item.Place!.Uri))
            .Where(static group => HasSeveralPlaces(group))
            .Select(static group => group.Key)
            .ToHashSet();

        return [.. runs.Select(items => items.Select(item =>
            item.Place is { } place && mixed.Contains((item.Key, place.Uri))
                ? keySelector(WithUri(item.Result, place.DistinctUri))
                : item.Key).ToArray())];
    }

    private Item[] ItemsOf(SarifRun run, int runIndex)
    {
        var uris = new SarifArtifactUris(run);
        var names = new SarifLogicalNames(run);
        var tool = SarifDedup.ToolName(run);
        return [.. (run.Results ?? []).Select(result =>
        {
            var named = WithLogicalName(result, names, runIndex);
            var place = FileOf(result) is { } file ? uris.PlaceOf(file, runIndex) : null;
            if (place is not null) named = WithUri(named, place.Uri);
            return new Item(named, place, tool, keySelector(named));
        })];
    }

    private static bool HasSeveralPlaces(IEnumerable<Item> items)
    {
        var known = new HashSet<(SarifFilePlace Place, string Tool)>();
        foreach (var item in items)
        {
            var (place, tool) = (item.Place!, item.Tool);
            if (known.Contains((place, tool))) continue;
            if (known.Any(k => place.IsKnownToDifferFrom(k.Place, sameTool: k.Tool == tool))) return true;
            known.Add((place, tool));
        }

        return false;
    }

    private static SarifArtifactLocation? FileOf(SarifResult result) =>
        result.Locations is { Count: > 0 } locations ? locations[0]?.PhysicalLocation?.ArtifactLocation : null;

    private static SarifResult WithUri(SarifResult result, string uri)
    {
        var location = result.Locations![0];
        var file = location.PhysicalLocation!.ArtifactLocation!;
        return file.Uri == uri
            ? result
            : WithFirstLocation(result, location with { PhysicalLocation = location.PhysicalLocation with { ArtifactLocation = file with { Uri = uri } } });
    }

    private static SarifResult WithLogicalName(SarifResult result, SarifLogicalNames names, int runIndex)
    {
        if (result.Locations is not { Count: > 0 } || result.Locations[0] is not { LogicalLocations: { Count: > 0 } logicals } location
            || logicals[0] is not { } first)
            return result;

        var named = names.WithName(first, runIndex);
        return ReferenceEquals(named, first)
            ? result
            : WithFirstLocation(result, location with { LogicalLocations = [named, .. logicals.Skip(1)] });
    }

    private static SarifResult WithFirstLocation(SarifResult result, SarifLocation first) =>
        result with { Locations = [first, .. result.Locations!.Skip(1)] };
}
