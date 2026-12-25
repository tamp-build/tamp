using System.Security;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Tamp.Migrate.Mapping;

namespace Tamp.Migrate.Rewriting;

/// <summary>A using that reaches every file of the build. <paramref name="Name"/> is without <c>global::</c>.</summary>
internal sealed record GlobalUsing(string Name, bool Static, string? Alias);

/// <summary>Where the build project gets a <c>&lt;Using&gt;</c> item from.</summary>
internal enum UsingsFrom
{
    /// <summary>The build project.</summary>
    Project,

    /// <summary>A <c>Directory.Build</c> or imported file in the build's own directory.</summary>
    Own,

    /// <summary>A <c>Directory.Build.props</c> above it, which other projects can take in too. Read before the project.</summary>
    SharedProps,

    /// <summary>The same, <c>Directory.Build.targets</c> or a file the project itself imports. Read after the project's first items.</summary>
    SharedTargets,
}

/// <summary>A file the build project's <c>&lt;Using&gt;</c> items are in. <paramref name="Linked"/>: a link leads out of the build directory to it.</summary>
internal sealed record UsingsFile(string Path, string Text, UsingsFrom From, bool Linked = false);

/// <summary>What the build project references, itself or through the MSBuild files it takes in.</summary>
internal sealed record ProjectReferences(IReadOnlySet<string> Packages, bool AnyProject)
{
    public static readonly ProjectReferences None = new(new HashSet<string>(), false);

    /// <summary>The package, or one named after it: <c>Serilog.Sinks.File</c> brings Serilog.</summary>
    public bool Has(string package) => Packages.Any(id => id.Equals(package, StringComparison.OrdinalIgnoreCase) || id.StartsWith(package + ".", StringComparison.OrdinalIgnoreCase));
}

/// <summary>A file, or an import in one, that could not be read. <paramref name="Malformed"/>: it isn't XML.</summary>
internal sealed record UnreadFile(string Path, string Why, bool Malformed);

/// <summary>What changes about one item. <paramref name="Include"/> is null when it goes; <paramref name="Sibling"/> is a second item's.</summary>
internal sealed record UsingEdit(XElement Item, string? Include, string? Sibling, IReadOnlyList<string> Markers);

/// <summary>
/// The <c>&lt;Using Include="Nuke.Common" /&gt;</c> items of the build project and the MSBuild files it takes in: global
/// usings that no C# file shows. Those in the build's own directory are rewritten where they are; one with no Tamp
/// counterpart goes, and leaves a marker, because kept it would be a compiler error in a generated file. A file above
/// that directory can serve other projects, so it is never written: the build project takes its items out for itself.
/// Only namespaces NUKE has are touched, and none that the build declares.
/// </summary>
/// <param name="mapping">The mapping: its namespaces, tool families and components.</param>
/// <param name="options">The package major the wrappers are referenced at.</param>
/// <param name="build">The build: the tool families with a call the rewrite left, and the names it declares.</param>
/// <param name="bodies">The namespace of the component bodies, when some file names one.</param>
/// <param name="serilog">The build has Serilog from NUKE's package alone, so its namespaces go with it.</param>
internal sealed class ProjectUsings(MigrationMapping mapping, MigrationOptions options, BuildIndex build, string? bodies, bool serilog = false)
{
    private const string Serilog = "Serilog";

    // The unconditional and conditional items there are after the migration: a duplicate is one under the same conditions.
    private readonly HashSet<(string Name, string Condition)> _present = [];

    // ---------------------------------------------------------------- which files

    /// <summary>
    /// The build project(s) and the Directory.Build files MSBuild takes in for them: the nearest one, and the next one up
    /// for as long as the file imports it. Then what any of those imports by a path that can be read off it. One that
    /// leads out of the build directory through a link (<paramref name="linkedOut"/>) is not the build's to change.
    /// </summary>
    public static List<UsingsFile> Files(string buildDirectory, IEnumerable<string>? repositoryFiles, Func<string, string?>? readFile, List<UnreadFile>? unread = null, Func<string, bool>? linkedOut = null)
    {
        if (readFile is null) return [];
        var directory = buildDirectory.Trim('/');
        if (directory == ".") directory = "";
        var files = (repositoryFiles ?? []).Select(f => f.Replace('\\', '/'))
            .Where(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) && Parent(f) == directory)
            .Select(f => (Path: f, Text: readFile(f))).Where(f => f.Text is not null)
            .Select(f => new UsingsFile(f.Path, f.Text!, UsingsFrom.Project)).ToList();
        foreach (var (name, shared) in new[] { ("Directory.Build.props", UsingsFrom.SharedProps), ("Directory.Build.targets", UsingsFrom.SharedTargets) })
        {
            files.AddRange(PropsFile.Imported(directory, name, readFile, linkedOut).Select(f => new UsingsFile(f.Path, f.Text, f.Own ? UsingsFrom.Own : shared, f.Linked)));
        }
        for (var i = 0; i < files.Count; i++) // it grows: an imported file has imports too
        {
            var file = files[i];
            if (Load(file.Text, out var malformed)?.Root is not { } root)
            {
                unread?.Add(new UnreadFile(file.Path, $"it isn't valid XML ({malformed})", Malformed: true));
                continue;
            }
            foreach (var import in root.Descendants().Where(e => e.Name.LocalName == "Import" && e.Attribute("Sdk") is null))
            {
                var written = import.Attribute("Project")?.Value.Trim() ?? "";
                if (written.Length == 0 || ByName(written)) continue;
                if (Resolved(written, Parent(file.Path), directory) is not { } path)
                {
                    unread?.Add(new UnreadFile(file.Path, $"it imports `{written}`, a path the migration can't follow", Malformed: false));
                    continue;
                }
                if (files.Exists(f => f.Path.Equals(path, StringComparison.OrdinalIgnoreCase)) || readFile(path) is not { } text) continue;
                var inBuild = directory.Length == 0 || path.StartsWith(directory + "/", StringComparison.OrdinalIgnoreCase);
                var linked = inBuild && linkedOut?.Invoke(path) == true;
                files.Add(new UsingsFile(path, text, inBuild && !linked ? UsingsFrom.Own : file.From == UsingsFrom.SharedProps ? UsingsFrom.SharedProps : UsingsFrom.SharedTargets, linked));
            }
        }
        return files;

        // The files found above, and the SDK's.
        static bool ByName(string written) => new[] { "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", "$(MSBuildExtensionsPath", "$(MSBuildToolsPath", "$(MSBuildSDKsPath", "$(VSToolsPath" }
            .Any(n => written.Contains(n, StringComparison.OrdinalIgnoreCase));

        static string Parent(string path) => path[..Math.Max(0, path.LastIndexOf('/'))];
    }

    /// <summary>The global usings a set of files gives the build, those its project takes out left aside.</summary>
    public static List<GlobalUsing> Read(IReadOnlyList<UsingsFile> files)
    {
        var removed = files.Where(f => f.From == UsingsFrom.Project).Select(f => Load(f.Text)?.Root).OfType<XElement>().SelectMany(Removed).ToHashSet(StringComparer.Ordinal);
        return files.SelectMany(f => Load(f.Text)?.Root is not { } root ? [] : Items(root)
            .SelectMany(e => Names(e).Where(n => f.From == UsingsFrom.Project || !removed.Contains(n)).Select(n => new GlobalUsing(n, IsStatic(e), Metadata(e, "Alias"))))).ToList();
    }

    // The repository-relative path of an import; null when a property or a wildcard is in it, or it leaves the repository.
    private static string? Resolved(string written, string importing, string buildDirectory)
    {
        var path = written.Replace('\\', '/').Replace("$(MSBuildThisFileDirectory)", "", StringComparison.OrdinalIgnoreCase).TrimStart('/');
        var from = importing;
        const string project = "$(MSBuildProjectDirectory)";
        if (path.StartsWith(project, StringComparison.OrdinalIgnoreCase)) (path, from) = (path[project.Length..], buildDirectory);
        else if (path.Length > 0 && written[0] is '/' or '\\') return null;
        if (path.IndexOfAny(['$', '@', '%', '*', '?', ':', ';']) >= 0) return null;
        var parts = new List<string>();
        foreach (var part in $"{from}/{path}".Split('/', StringSplitOptions.RemoveEmptyEntries).Where(p => p != "."))
        {
            if (part != "..") parts.Add(part);
            else if (parts.Count == 0) return null;
            else parts.RemoveAt(parts.Count - 1);
        }
        return string.Join("/", parts);
    }

    /// <summary>What the files reference, whatever the condition on a reference is.</summary>
    public static ProjectReferences References(IEnumerable<UsingsFile> files)
    {
        var items = files.Select(f => Load(f.Text)?.Root).OfType<XElement>().SelectMany(r => r.Descendants())
            .Select(e => (Kind: e.Name.LocalName, Include: e.Attribute("Include")?.Value ?? "")).Where(e => e.Include.Trim().Length > 0).ToList();
        return new(items.Where(e => e.Kind is "PackageReference" or "GlobalPackageReference").SelectMany(e => e.Include.Split(';')).Select(id => id.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase),
            items.Exists(e => e.Kind == "ProjectReference"));
    }

    public static XDocument? Load(string text) => Load(text, out _);

    private static XDocument? Load(string text, out string? problem)
    {
        problem = null;
        try
        {
            var document = XDocument.Parse(text, LoadOptions.PreserveWhitespace | LoadOptions.SetLineInfo);
            ProjectText.WithoutNamespace(document);
            return document;
        }
        catch (XmlException ex) // the build doesn't load either: MSBuild says so
        {
            problem = $"line {ex.LineNumber}";
            return null;
        }
    }

    // ---------------------------------------------------------------- what changes

    /// <summary>The changes to the items under <paramref name="root"/>. Adds the packages they need.</summary>
    public List<UsingEdit> Plan(XElement root, HashSet<string> packages)
    {
        var edits = new List<UsingEdit>();
        foreach (var e in Items(root).Where(e => !IsStatic(e) && Metadata(e, "Alias") is null))
            foreach (var n in Names(e).Where(n => !Goes(n, IsStatic(e)))) _present.Add((n, Condition(e)));

        foreach (var e in Items(root).ToList())
        {
            var names = Names(e).ToList();
            var isStatic = IsStatic(e);
            var alias = Metadata(e, "Alias");
            var markers = new List<string>();
            var to = names.Where(n => Goes(n, isStatic) || IsNukes(n, isStatic)).SelectMany(n => Tamp(n, isStatic, alias, packages, markers)).Distinct(StringComparer.Ordinal)
                .Where(n => alias is not null || _present.Add((n, Condition(e)))).ToList();
            var others = names.Where(n => !Goes(n, isStatic)).ToList();
            if (others.Count == names.Count && to.Count == 0) continue;

            if (others.Count > 0 && isStatic)
                edits.Add(new UsingEdit(e, string.Join(";", others), to.Count > 0 ? string.Join(";", to) : null, markers));
            else
                edits.Add(new UsingEdit(e, others.Count + to.Count == 0 ? null : string.Join(";", others.Concat(to)), null, markers));
        }
        return edits;
    }

    /// <summary>Makes the changes in the document.</summary>
    /// <returns>The texts of the markers to leave.</returns>
    public static List<string> Apply(IReadOnlyList<UsingEdit> edits)
    {
        foreach (var (e, include, sibling, _) in edits)
        {
            if (include is null)
            {
                BuildScaffolder.Remove(e);
                continue;
            }
            if (sibling is not null) e.AddAfterSelf(new XText("\n" + BuildScaffolder.Indent(e)), Item(e, sibling));
            var isStatic = IsStatic(e) && sibling is null && !Names(e).Intersect(include.Split(';')).Any();
            e.SetAttributeValue("Include", include);
            if (!isStatic) continue;
            e.SetAttributeValue("Static", null);
            e.Element(e.Name.Namespace + "Static")?.Remove();
        }
        return edits.SelectMany(e => e.Markers).ToList();
    }

    /// <summary>
    /// Makes the changes in the text, and none to the rest of it: quotes, attribute layout, line ends. A marker goes where the
    /// item is.
    /// </summary>
    public static string Apply(IReadOnlyList<UsingEdit> edits, string text, Func<string, string> marker)
    {
        var eol = TextFile.LineEnd(text);
        foreach (var edit in edits.Select(e => (Edit: e, Span: Span(e.Item, text))).OrderByDescending(e => e.Span.Start))
        {
            var ((item, include, sibling, markers), (start, end)) = edit;
            var lineStart = start == 0 ? 0 : text.LastIndexOfAny(['\r', '\n'], start - 1) + 1;
            var indent = text[lineStart..start];
            var ownLine = string.IsNullOrWhiteSpace(indent);
            var separator = ownLine ? eol + indent : "";
            var parts = markers.Select(marker).ToList();
            if (include is not null) parts.Add(Rewritten(item, text[start..end], include, sibling is null));
            if (sibling is not null) parts.Add(Item(item, sibling).ToString(SaveOptions.DisableFormatting));
            if (parts.Count == 0 && ownLine)
            {
                // The whole line, when there is nothing else on it.
                var next = text.IndexOfAny(['\r', '\n'], end);
                if (next >= 0 && string.IsNullOrWhiteSpace(text[end..next])) (start, end) = (lineStart, TextFile.NextLine(text, next));
            }
            text = text[..start] + string.Join(separator, parts) + text[end..];
        }
        return text;
    }

    /// <summary>
    /// What a build project needs instead of the items it takes in from files above it, which stay as they are: the names to
    /// remove, those of them that come from a file read after the project, the items to include with their conditions, and
    /// what to say. Null when there is nothing left to do.
    /// </summary>
    public Inherited? FromShared(XElement project, IReadOnlyList<UsingsFile> shared, HashSet<string> packages)
    {
        var removed = Removed(project).ToHashSet(StringComparer.Ordinal);
        var result = new Inherited([], [], [], [], [], []);
        var sources = result.Sources;
        foreach (var file in shared)
        {
            if (Load(file.Text)?.Root is not { } root) continue;
            var found = false;
            foreach (var e in Items(root))
            {
                var alias = Metadata(e, "Alias");
                foreach (var n in Names(e).Where(n => !removed.Contains(n) && IsNukes(n, IsStatic(e))))
                {
                    // Conditions are read after every property is set, so they say the same in the project; but for one on
                    // the file it is in. A needless using does no harm, so that one is dropped.
                    var condition = Condition(e).Contains("MSBuildThisFile", StringComparison.OrdinalIgnoreCase) ? "" : Condition(e);
                    var goes = Goes(n, IsStatic(e));
                    if (goes)
                    {
                        found = true;
                        var list = file.From == UsingsFrom.SharedTargets ? result.RemovedLate : result.Removed;
                        if (!list.Contains(n)) list.Add(n);
                        if (file.From == UsingsFrom.SharedTargets && !result.LateFrom.Contains(file.Path)) result.LateFrom.Add(file.Path);
                    }
                    foreach (var to in Tamp(n, IsStatic(e), alias, packages, result.Markers).ToList())
                    {
                        if (alias is null && !_present.Add((to, condition))) continue;
                        if (!goes && alias is not null) continue; // its name is taken by the item that stays
                        found = true;
                        result.Included.Add((to, alias, condition));
                    }
                }
            }
            if (found) sources.Add(file);
        }
        if (sources.Count == 0) return null;
        var taken = result.Removed.Concat(result.RemovedLate).Distinct(StringComparer.Ordinal).Select(n => $"`{n}`").ToList();
        result.Markers.Insert(0, $"{string.Join(" and ", sources.Select(s => $"`{s.Path}`"))} {SharedNote} "
            + (taken.Count > 0 ? $"It imports {string.Join(", ", taken)} for every file; this project removes them for itself below, and adds what replaces them. " : "What it imports has a Tamp counterpart, which is added below. ")
            + "If no other project needs NUKE's, delete the items there and what removes them here.");
        return result;
    }

    /// <summary>What the marker of a file that was left alone says, whatever file it is.</summary>
    public const string SharedNote = "is outside the build directory, so other projects can use it too, and it was not changed.";

    /// <summary>See <see cref="FromShared"/>.</summary>
    internal sealed record Inherited(List<string> Removed, List<string> RemovedLate, List<(string Name, string? Alias, string Condition)> Included, List<string> Markers, List<string> LateFrom, List<UsingsFile> Sources);

    // ---------------------------------------------------------------- names

    // NUKE's own: a namespace it has, or for `using static` a class in one.
    private bool IsNukes(string name, bool isStatic)
    {
        if (!isStatic) return IsNamespace(name);
        var dot = name.LastIndexOf('.');
        return dot > 0 && IsNamespace(name[..dot]) && !build.DeclaredTypes.Contains(name[(dot + 1)..]);
    }

    private bool IsNamespace(string name) => mapping.IsNukeNamespace(name) || IsSerilog(name);

    private bool IsSerilog(string name) => serilog && (name == Serilog || name.StartsWith(Serilog + ".", StringComparison.Ordinal));

    // NUKE's, and gone with NUKE: the build doesn't declare it as well.
    private bool Goes(string name, bool isStatic) => IsNukes(name, isStatic) && !build.DeclaredNamespaces.Contains(name);

    // What one NUKE namespace, or static class, becomes. Nothing, with a marker, when there is no telling.
    private IEnumerable<string> Tamp(string name, bool isStatic, string? alias, HashSet<string> packages, List<string> markers)
    {
        var major = options.PackageMajor;
        var family = mapping.Tools.FirstOrDefault(t => name == (isStatic ? $"{t.NukeNamespace}.{t.NukeClass}" : t.NukeNamespace));
        if (family is not null && alias is null)
        {
            if (family.Tier != Tier.Auto || build.FamiliesLeft.Contains(family))
                markers.Add($"`{name}` was imported for every file of the build here, and is gone. Its calls that are not converted are marked where they are; "
                    + $"port them to {family.Facade} ({family.PackageFor(major)}, `{family.NamespaceFor(major)}`).");
            if (family.Tier != Tier.Auto) return [];
            packages.Add(family.PackageFor(major));
            return [family.NamespaceFor(major)];
        }

        // What they gave by their bare names is written out, or marked, where it is used.
        if (isStatic && name == "Nuke.Common.NukeBuild") return ["Tamp"];
        if (IsSerilog(name))
        {
            markers.Add($"`{name}` was imported for every file of the build here. Serilog came with NUKE's package and doesn't come with Tamp's, so the item is gone; the calls to Log are marked where they are. To keep Serilog, reference its package here, put the item back, and set Log.Logger in the build's constructor: NUKE set it, Tamp doesn't.");
            return [];
        }

        var components = mapping.Rules.FirstOrDefault(r => r.Handler == "components-namespace")?.Namespace;
        if (!isStatic && name == components)
        {
            packages.Add(mapping.Components.Package);
            return bodies is null || alias is not null ? [mapping.Components.Namespace] : [mapping.Components.Namespace, bodies];
        }
        if (!isStatic && mapping.Namespaces.TryGetValue(name, out var tamp)) return alias == tamp ? [] : [tamp]; // `using Tamp = Tamp;`: the name is the namespace's without it

        if (Goes(name, isStatic))
            markers.Add($"`{name}` was imported for every file of the build here{(alias is null ? "" : $" as {alias}")}, and has no Tamp mapping, so it is gone. Replace what the build uses from it.");
        return [];
    }

    // ---------------------------------------------------------------- items

    private static IEnumerable<XElement> Items(XElement root) => root.Descendants().Where(e => e.Name.LocalName == "Using" && e.Attribute("Include") is not null);

    // What a project takes out whatever the configuration.
    private static IEnumerable<string> Removed(XElement project) => project.Descendants()
        .Where(e => e.Name.LocalName == "Using" && e.Attribute("Remove") is not null && Condition(e).Length == 0).SelectMany(e => Split(e.Attribute("Remove")!.Value));

    private static IEnumerable<string> Names(XElement e) => Split(e.Attribute("Include")!.Value);

    private static IEnumerable<string> Split(string names) => names.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Syntax.WithoutGlobal);

    // The item's own condition and those of what it is in.
    private static string Condition(XElement e)
    {
        var all = e.AncestorsAndSelf().Select(a => a.Attribute("Condition")?.Value.Trim()).Where(c => !string.IsNullOrEmpty(c)).ToList();
        return all.Count == 1 ? all[0]! : string.Join(" And ", all.Select(c => $"({c})"));
    }

    private static string? Metadata(XElement e, string name) => e.Attribute(name)?.Value ?? e.Element(e.Name.Namespace + name)?.Value.Trim();

    private static bool IsStatic(XElement e) => string.Equals(Metadata(e, "Static"), "true", StringComparison.OrdinalIgnoreCase);

    // A second item beside `e`, under the same condition.
    private static XElement Item(XElement e, string include) =>
        new(e.Name.LocalName, new XAttribute("Include", include), e.Attribute("Condition") is { } condition ? new XAttribute(condition) : null);

    // ---------------------------------------------------------------- text

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(2);

    // The item as it is written, with another Include and, when it is no longer a static one, without that.
    private static string Rewritten(XElement e, string written, string include, bool only)
    {
        var instance = only && IsStatic(e) && !Names(e).Intersect(include.Split(';')).Any();
        var tag = TagEnd(written, 0);
        var head = Regex.Replace(written[..tag], """(\sInclude\s*=\s*)("[^"]*"|'[^']*')""",
            m => m.Groups[1].Value + m.Groups[2].Value[0] + SecurityElement.Escape(include) + m.Groups[2].Value[0], RegexOptions.CultureInvariant, Limit);
        var rest = written[tag..];
        if (instance)
        {
            head = Regex.Replace(head, """\sStatic\s*=\s*("[^"]*"|'[^']*')""", "", RegexOptions.CultureInvariant, Limit);
            rest = Regex.Replace(rest, """\s*<Static>[^<]*</Static>""", "", RegexOptions.CultureInvariant, Limit);
        }
        return head + rest;
    }

    // Where an element is in the text it was read from.
    private static (int Start, int End) Span(XElement e, string text)
    {
        var info = (IXmlLineInfo)e;
        var line = 0;
        for (var i = 1; i < info.LineNumber; i++)
        {
            line = TextFile.NextLine(text, text.IndexOfAny(['\r', '\n'], line));
        }
        var start = line + info.LinePosition - 2; // it names the character after the `<`, counted from 1
        var end = TagEnd(text, start);
        if (text[end - 2] == '/') return (start, end);
        var closing = Regex.Match(text[end..], $@"</{Regex.Escape(e.Name.LocalName)}\s*>", RegexOptions.CultureInvariant, Limit);
        return (start, end + closing.Index + closing.Length);
    }

    // Past the `>` of the tag that starts at `start`; one in a quoted value isn't it.
    private static int TagEnd(string text, int start)
    {
        var quote = '\0';
        for (var i = start; ; i++)
        {
            var c = text[i];
            if (quote != '\0') quote = c == quote ? '\0' : quote;
            else if (c is '"' or '\'') quote = c;
            else if (c == '>') return i + 1;
        }
    }
}
