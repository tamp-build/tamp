using System.Text.Json;

namespace Tamp.Sarif;

/// <summary>
/// The names in a run's <c>logicalLocations</c> (§3.14.17), for the logical locations that refer to an entry there by
/// <c>index</c> and leave out what it says (§3.33.3).
/// </summary>
internal sealed class SarifLogicalNames(SarifRun run)
{
    private Entry[]? _entries;

    private Entry[] Entries => _entries ??= run.ReadArray("logicalLocations", static e =>
        new Entry(e.Text("name"), e.Text("fullyQualifiedName"), e.Member("parentIndex").AsIndex()));

    /// <summary>
    /// The location with its full name. One that is known only by an index which leads to no name gets a name that is
    /// unique to run and index: the same index in another run is another place.
    /// </summary>
    public SarifLogicalLocation WithName(SarifLogicalLocation location, int runIndex)
    {
        if (!string.IsNullOrEmpty(location.FullyQualifiedName)) return location;

        var own = string.IsNullOrEmpty(location.Name) ? null : location.Name;
        var cached = At(location.Index);
        // They SHALL agree (§3.33.3). If they do not, the index is wrong or the name is; the name is what a person reads.
        if (own is not null && cached?.Name is { } name && name != own) return location;

        var entry = new Entry(own ?? cached?.Name, cached?.FullName, location.ParentIndex is >= 0 and var parent ? parent : cached?.Parent);
        if (own is not null && entry is { FullName: null, Parent: null }) return location;

        if (FullNameOf(entry) is { } fullName) return location with { Name = entry.Name, FullyQualifiedName = fullName };
        return location.Index is >= 0 and var index
            ? location with { FullyQualifiedName = $"(run {runIndex}, logical location {index})" }
            : location;
    }

    /// <summary>
    /// The fully qualified name, which for a top-level entry defaults to the name (§3.33.5). A nested one SHOULD have it;
    /// without it, the names of its parents tell it from others of the same name. Null when one of them has none.
    /// </summary>
    private string? FullNameOf(Entry entry)
    {
        var names = new List<string>();
        for (var current = entry; current is not null && names.Count <= Entries.Length; current = At(current.Parent))
        {
            if ((current.FullName ?? current.Name) is not { } name) return null;

            names.Insert(0, name);
            if (current.FullName is not null || current.Parent is null) return string.Join('/', names);
        }

        return null; // No such parent, or a loop.
    }

    private Entry? At(int? index) => index is >= 0 and var i && i < Entries.Length ? Entries[i] : null;

    private sealed record Entry(string? Name, string? FullName, int? Parent);
}
