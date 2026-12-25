using System.Xml.Linq;

namespace Tamp.Migrate.Rewriting;

/// <summary>Where a build project's package references have their versions.</summary>
internal enum VersionStyle
{
    /// <summary>On the reference: <c>Version</c>.</summary>
    Own,

    /// <summary>In a <c>PackageVersion</c> item: Central Package Management.</summary>
    Central,

    /// <summary>On the reference, over the central one: <c>VersionOverride</c>.</summary>
    Override,
}

/// <summary>
/// The package versions of a build project under Central Package Management (tamp-build/tamp#285). The migrated project keeps
/// the way the NUKE project had them. When that is a <c>PackageVersion</c> item, Tamp's go where NUKE's were if that is a
/// file in the build directory. A <c>Directory.Packages.props</c> above it can serve other projects and is never written:
/// then they go into the build project, where NuGet reads them just the same.
/// <para>
/// The other ways to leave the shared file alone each break some repository: with <c>ManagePackageVersionsCentrally</c> off,
/// an analyzer that the repository references without a version fails the restore (NU1015, as in #272), and a repository can
/// forbid <c>VersionOverride</c> (NU1013).
/// </para>
/// </summary>
internal sealed class PackageVersions
{
    private const string Item = "PackageVersion";
    private const string Switch = "ManagePackageVersionsCentrally";

    private readonly List<PropsFile> _packages;
    private readonly List<PropsFile> _build;

    // The build directory's own file, when it has a version of a NUKE package that holds under any condition.
    private readonly PropsFile? _home;

    // What goes into it.
    private readonly SortedSet<string> _added = new(StringComparer.Ordinal);

    /// <param name="buildDirectory">The build project's directory, relative to the repository root.</param>
    /// <param name="readFile">Reads a repository-relative file; null when it doesn't exist.</param>
    /// <param name="linkedOut">Whether a link leads a path of the build directory out of it.</param>
    public PackageVersions(string buildDirectory, Func<string, string?> readFile, Func<string, bool>? linkedOut = null)
    {
        _packages = PropsFile.Imported(buildDirectory, "Directory.Packages.props", readFile, linkedOut).ToList();
        _build = PropsFile.Imported(buildDirectory, "Directory.Build.props", readFile, linkedOut)
            .Concat(PropsFile.Imported(buildDirectory, "Directory.Build.targets", readFile, linkedOut)).ToList();
        _home = _packages.Find(f => f.Own && Nukes(f.Root).Any(Always));
    }

    /// <summary>How the project has its versions, read before anything in it is changed: from its NUKE references, else from any.</summary>
    public VersionStyle StyleOf(XElement project)
    {
        var references = project.Elements("ItemGroup").Elements("PackageReference").ToList();
        if (references.Exists(IsNukes)) references.RemoveAll(r => !IsNukes(r));

        if (references.Count == 0)
        {
            // The last one MSBuild reads: the project's, then Directory.Packages.props, then Directory.Build.props.
            var central = _packages.Concat(_build).Select(f => f.Root).OfType<XElement>().Prepend(project).SelectMany(r => r.Descendants(Switch)).FirstOrDefault();
            return string.Equals(central?.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase) ? VersionStyle.Central : VersionStyle.Own;
        }
        if (references.Exists(r => Has(r, "Version"))) return VersionStyle.Own;
        if (references.TrueForAll(r => Has(r, "VersionOverride"))) return VersionStyle.Override;

        // A reference without a version restores only with a central one, wherever that was turned on, or with one from an Update item.
        return _build.Select(f => f.Root).OfType<XElement>().SelectMany(r => r.Descendants("PackageReference")).Any(r => r.Attribute("Update") is not null && Has(r, "Version"))
            ? VersionStyle.Own
            : VersionStyle.Central;
    }

    /// <summary>A reference to a Tamp package in that style.</summary>
    public static XElement Reference(string package, string version, VersionStyle style) => new("PackageReference", new XAttribute("Include", package), style switch
    {
        VersionStyle.Own => new XAttribute("Version", version),
        VersionStyle.Override => new XAttribute("VersionOverride", version),
        _ => null,
    });

    /// <summary>A central version.</summary>
    public static XElement Version(string package, string version) => new(Item, new XAttribute("Include", package), new XAttribute("Version", version));

    /// <summary>
    /// Takes the versions of NUKE's packages out of the project, and says which of the new packages need a version in it:
    /// those that no file has one for, unless the build directory's own file gets them.
    /// </summary>
    public List<string> InProject(XElement project, IReadOnlyList<string> packages)
    {
        foreach (var e in Nukes(project).ToList()) BuildScaffolder.Remove(e);
        var known = _packages.Select(f => f.Root).OfType<XElement>().Append(project)
            .SelectMany(r => r.Descendants(Item)).SelectMany(Names).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = packages.Where(p => !known.Contains(p)).ToList();
        if (_home is null) return missing;
        _added.UnionWith(missing);
        return [];
    }

    /// <summary>What to say in the build project's marker.</summary>
    /// <param name="style">How the project has its versions.</param>
    /// <param name="inProject">The packages that got theirs in the project.</param>
    public string Note(VersionStyle style, IReadOnlyList<string> inProject)
    {
        var text = "Package versions are managed centrally here. ";
        if (style == VersionStyle.Override) text += "The Tamp references have a VersionOverride, as NUKE's had.";
        else if (inProject.Count > 0) text += "The Tamp references have no version of their own: it is in the PackageVersion items in this project.";
        else text += $"The Tamp references have no version of their own: it is in {(_packages.Count == 0 ? "the repository's PackageVersion items" : $"`{(_home ?? _packages[0]).Path}`")}.";

        if (inProject.Count > 0 && _packages.Find(f => !f.Own) is { } shared)
            text += $" `{shared.Path}` {ProjectUsings.SharedNote} To keep them with the others, move them there (in both files, NuGet reports them as duplicates: NU1506).";
        return Leftovers() is { } left ? $"{text} {left}" : text;
    }

    /// <summary>The versions of NUKE's packages that stay behind in files other projects can use; null when there are none.</summary>
    public string? Leftovers()
    {
        var left = _packages.Where(f => !f.Own && Nukes(f.Root).Any())
            .Select(f => $"`{f.Path}` still has a PackageVersion for {string.Join(", ", Nukes(f.Root).SelectMany(Names).Distinct(StringComparer.OrdinalIgnoreCase))}: this build doesn't need it, so delete it there if no other project does.").ToList();
        return left.Count == 0 ? null : string.Join(" ", left);
    }

    /// <summary>The build directory's own file with Tamp's versions in place of NUKE's, and not a character besides. Null when it has none of NUKE's.</summary>
    public GeneratedFile? OwnFile(string version)
    {
        if (_packages.Find(f => f.Own) is not { } file) return null;
        var edits = new List<UsingEdit>();
        foreach (var e in Nukes(file.Root))
        {
            // All of Tamp's go where the first of NUKE's was that always holds.
            var here = Always(e) ? _added.Select(p => Version(p, version).ToString()).ToList() : [];
            if (here.Count > 0) _added.Clear();
            edits.Add(new UsingEdit(e, null, null, here));
        }
        return edits.Count == 0 ? null
            : new GeneratedFile(file.Path, ProjectUsings.Apply(edits, file.Text, m => m), Created: false) { Change = "its PackageVersion items of NUKE's packages, and nothing else in it" };
    }

    private static IEnumerable<XElement> Nukes(XElement? root) => root?.Descendants(Item).Where(IsNukes) ?? [];

    private static bool IsNukes(XElement e) => Names(e) is { Count: > 0 } names && names.TrueForAll(n => n.StartsWith("Nuke.", StringComparison.OrdinalIgnoreCase));

    private static List<string> Names(XElement e) =>
        (e.Attribute("Include") ?? e.Attribute("Update"))?.Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList() ?? [];

    private static bool Has(XElement e, string metadata) => e.Attribute(metadata) is not null || e.Element(metadata) is not null;

    // Under no condition, its own or that of what it is in.
    private static bool Always(XElement e) => e.AncestorsAndSelf().All(a => a.Attribute("Condition") is null && a.Name.LocalName is not ("When" or "Otherwise"));
}

/// <summary>A file MSBuild takes in for the build project by its name.</summary>
/// <param name="Path">Repository-relative path.</param>
/// <param name="Text">Its content.</param>
/// <param name="Own">It is in the build's own directory; one above that can serve other projects.</param>
/// <param name="Linked">It is there by its path only, through a link; so it isn't the build's own.</param>
internal sealed record PropsFile(string Path, string Text, bool Own, bool Linked = false)
{
    /// <summary>Its root element; null when it isn't XML.</summary>
    public XElement? Root { get; } = ProjectUsings.Load(Text)?.Root;

    /// <summary>The nearest file of that name from the build directory up, and the next one up for as long as the file imports it.</summary>
    public static IEnumerable<PropsFile> Imported(string buildDirectory, string name, Func<string, string?> readFile, Func<string, bool>? linkedOut = null)
    {
        var directory = buildDirectory.Trim('/');
        if (directory == ".") directory = "";
        for (var at = directory; ; at = at[..Math.Max(0, at.LastIndexOf('/'))])
        {
            var path = at.Length == 0 ? name : $"{at}/{name}";
            if (readFile(path) is { } text)
            {
                var linked = at == directory && linkedOut?.Invoke(path) == true;
                var file = new PropsFile(path, text, at == directory && !linked, linked);
                yield return file;
                if (file.Root?.Descendants().Any(e => e.Name.LocalName == "Import"
                    && e.Attribute("Project")?.Value.Contains(name, StringComparison.OrdinalIgnoreCase) == true) != true) yield break;
            }
            if (at.Length == 0) yield break;
        }
    }
}
