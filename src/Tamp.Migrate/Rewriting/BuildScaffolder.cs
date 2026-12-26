using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Tamp.Cli.Scaffold.Templates;
using Tamp.Migrate.Mapping;
using Tamp.Migrate.Report;

namespace Tamp.Migrate.Rewriting;

/// <summary>A file the migration writes or rewrites outside the build's C# sources.</summary>
/// <param name="Path">Repository-relative path.</param>
/// <param name="Text">The full content to write.</param>
/// <param name="Created">True when the file didn't exist before.</param>
/// <param name="Executable">True for the POSIX shim, which needs the execute bit.</param>
public sealed record GeneratedFile(string Path, string Text, bool Created, bool Executable = false)
{
    /// <summary>For an existing file that isn't the build project: what was changed in it. The run announces it.</summary>
    public string? Change { get; init; }
}

/// <summary>
/// The <c>file</c>-rule handlers (ADR 0021 Phase 2 step 4): <c>build-project</c> rewrites the NUKE build project
/// in place and leaves its marker in it as an XML comment, and <c>scaffold-bootstrap</c> writes
/// <c>tamp init</c>'s bootstrap (<see cref="BootstrapFiles"/>). Both are idempotent: a second run generates nothing.
/// </summary>
internal sealed class BuildScaffolder(
    MigrationMapping mapping, MigrationOptions options, IReadOnlyList<string> repositoryFiles, Func<string, string?> readFile,
    Func<string, bool>? linkedOut = null, IReadOnlyList<OutsideFile>? outside = null,
    IReadOnlyList<(string Key, List<string> Files)>? parameterKeys = null, IReadOnlyList<(string Path, HashSet<string> Names)>? parametersFiles = null)
{
    private static readonly string[] SupportedFrameworks = ["net10.0", "net11.0"];

    private readonly PackageVersions _versions = new(options.BuildDirectory, readFile, linkedOut);

    // A build project was migrated whose package versions are managed centrally.
    private bool _centralVersions;

    public List<GeneratedFile> Generated { get; } = [];
    public List<MigrationSite> Sites { get; } = [];
    public List<string> Warnings { get; } = [];

    /// <summary>The C# files outside the build directory that a build project has a marker for.</summary>
    public HashSet<string> OutsideMarked { get; } = new(StringComparer.Ordinal);

    /// <summary>What that marker says.</summary>
    public string OutsideText(OutsideFile file) => $"`{file.Path}` (through a link; {file.Where}) {ProjectUsings.SharedNote} {mapping.Rules.FirstOrDefault(r => r.Id == NukeMigrator.OutsideRule)?.Marker}";

    /// <summary>Text as an XML comment can have it.</summary>
    public static string InComment(string text)
    {
        while (text.Contains("--", StringComparison.Ordinal)) text = text.Replace("--", "- -", StringComparison.Ordinal);
        return text;
    }

    /// <param name="packages">The Tamp packages the converted C# needs (Tamp.Core is always added).</param>
    /// <param name="finished">The build's C# is migrated and has no marker left.</param>
    /// <param name="usings">Converts the project's own global usings.</param>
    /// <param name="usingsFiles">The build project and the Directory.Build files it takes in.</param>
    public void Run(HashSet<string> packages, ProjectUsings usings, IReadOnlyList<UsingsFile> usingsFiles, bool finished = false)
    {
        foreach (var file in usingsFiles.Where(f => f.From == UsingsFrom.Own)) OwnUsings(file, usings, packages);
        var shared = usingsFiles.Where(f => f.From is UsingsFrom.SharedProps or UsingsFrom.SharedTargets).ToList();
        foreach (var rule in mapping.Rules.Where(r => r.MatchKind == "file"))
        {
            // Every build project, but one site per bootstrap glob: `.nuke/**` would otherwise list .nuke/temp/*.
            var matched = (rule.Handler == "build-project"
                    ? repositoryFiles.Where(f => rule.Globs.Any(g => Glob.Matches(Retarget(g), f)))
                    : rule.Globs.Select(g => repositoryFiles.Where(f => Glob.Matches(Retarget(g), f)).Order(StringComparer.Ordinal).FirstOrDefault()))
                .OfType<string>()
                .Distinct(StringComparer.Ordinal)
                .OrderBy(f => f, StringComparer.Ordinal)
                .ToList();
            if (matched.Count == 0) continue;

            switch (rule.Handler)
            {
                case "build-project":
                    foreach (var project in matched) BuildProject(rule, project, packages, usings, shared, usingsFiles.Where(f => f.From != UsingsFrom.Project).ToList());
                    if (_centralVersions && _versions.OwnFile(TampVersion) is { } versions) Generated.Add(versions);
                    break;
                case "scaffold-bootstrap":
                    // A script someone has since pointed at Tamp is the build's own.
                    matched = matched.Where(f => !CallsTamp(f)).ToList();
                    if (matched.Count == 0) break;
                    Bootstrap();
                    if (finished && Generated.Count == 0 && !ProjectMarked())
                    {
                        // Nothing is left to migrate: the scripts are an errand, not markers to resolve.
                        Warnings.Add($"NUKE's own files are still here: {string.Join(", ", matched)}. The migrated build doesn't use them. "
                            + "Port any custom steps, check that CI no longer calls them, then delete them (and all of .nuke/)."
                            + (Valued() is { Count: > 0 } kept ? $" First make sure that no value is still needed of those in {string.Join(" and ", kept.Select(f => $"{f.Path} ({string.Join(", ", f.Names.Order(StringComparer.Ordinal))})"))}: Tamp doesn't read them." : ""));
                        break;
                    }
                    var values = Valued() is { Count: > 0 } files ? $" First move the values in {string.Join(" and ", files.Select(f => f.Path))} that the build needs: Tamp doesn't read them." : "";
                    foreach (var f in matched)
                        Sites.Add(new MigrationSite(f, 0, rule.Id, Outcome.Assisted, rule.Marker + values));
                    ParameterKeys();
                    break;
                case "lock-file":
                    // One without NUKE's packages has been made again.
                    foreach (var f in matched.Where(f => readFile(f)?.Contains("\"Nuke.", StringComparison.OrdinalIgnoreCase) == true))
                        Sites.Add(new MigrationSite(f, 0, rule.Id, Outcome.Assisted, rule.Marker));
                    break;
                default:
                    foreach (var f in matched)
                        Sites.Add(new MigrationSite(f, 0, rule.Id, Outcome.Manual, rule.Marker));
                    break;
            }
        }
    }

    // NUKE's parameters files that have a value for anything.
    private List<(string Path, HashSet<string> Names)> Valued() => (parametersFiles ?? []).Where(f => f.Names.Count > 0).ToList();

    // What such a file has a value for and no member of the source is for: NUKE's own settings, and a component's from a package.
    private void ParameterKeys()
    {
        if (mapping.Rules.FirstOrDefault(r => r.MatchKind == "parameters_key") is not { } rule) return;
        foreach (var (key, files) in parameterKeys ?? [])
        {
            var names = ParameterNames.Of(key, null);
            var marker = rule.Marker!;
            if (mapping.Rules.FirstOrDefault(r => r.Handler == "parameter-switch")?.Keys.ContainsKey(names.TampSwitch) == true)
                marker = marker.Replace("--{switch} or the environment variable {variable}", "the environment variable {variable} (--{switch} is a switch of Tamp's own)", StringComparison.Ordinal);
            var said = rule.Keys.GetValueOrDefault(key) ?? marker.Replace("{switch}", names.TampSwitch, StringComparison.Ordinal).Replace("{variable}", names.TampVariable, StringComparison.Ordinal);
            Sites.Add(new MigrationSite(files[0], 0, rule.Id, Outcome.Manual, $"{key} (in {string.Join(" and ", files)}): {said}"));
        }
    }

    // The mapping's globs say `build/`; the build project may live under --build-dir.
    private string Retarget(string glob) =>
        glob.StartsWith("build/", StringComparison.Ordinal) ? options.BuildDirectory.TrimEnd('/') + glob["build".Length..] : glob;

    private string TampVersion => options.TampVersion ?? ToolVersion.Current;

    // ------------------------------------------------------------------ build-project

    private void BuildProject(MappingRule rule, string path, HashSet<string> packages, ProjectUsings usings, IReadOnlyList<UsingsFile> shared, IReadOnlyList<UsingsFile> imported)
    {
        var text = readFile(path);
        if (text is null) return;
        XDocument doc;
        try { doc = XDocument.Parse(text, LoadOptions.PreserveWhitespace); }
        catch (System.Xml.XmlException ex)
        {
            Sites.Add(new MigrationSite(path, 0, rule.Id, Outcome.Manual, $"Couldn't parse the build project ({ex.Message}); convert it by hand."));
            return;
        }
        if (linkedOut?.Invoke(path) == true)
        {
            // It can serve another build, and there is nowhere else to reference Tamp's packages from.
            var said = $"{path} is reached through a link and is outside the build directory, so it was not changed. The migrated build needs a project that references Tamp's packages: replace the link with a copy and run the migration again on the build as it was, or convert it by hand.";
            Warnings.Add(said);
            Sites.Add(new MigrationSite(path, 0, rule.Id, Outcome.Manual, said));
            return;
        }
        ProjectText.WithoutNamespace(doc);
        var project = doc.Root!;
        var notes = new List<string>();
        var style = _versions.StyleOf(project);

        // NUKE's own properties (NukeRootDirectory, NukeScriptDirectory, NukeTelemetryVersion, ...).
        foreach (var p in project.Elements("PropertyGroup").Elements().Where(e => e.Name.LocalName.StartsWith("Nuke", StringComparison.Ordinal)).ToList())
            Remove(p);

        // Tamp.Core supports net10.0 / net11.0 (ADR 0015 — net8.0/net9.0 dropped at EOL 2026-11-10).
        const string why = "(Tamp.Core targets net10.0/net11.0)";
        foreach (var tfm in project.Elements("PropertyGroup").Elements().Where(IsFramework))
        {
            var supported = Supported(tfm);
            if (supported == tfm.Value.Trim()) continue;
            var written = $"{tfm.Name.LocalName} {tfm.Value.Trim()}";
            tfm.Value = supported;
            // A list of one is a single framework, and `dotnet run` and --verify want it said that way. Not beside another list, which goes before it.
            if (Frameworks(tfm).Length == 1 && !supported.Contains("$(", StringComparison.Ordinal)
                && Properties(imported.Select(f => ProjectUsings.Load(f.Text)?.Root).OfType<XElement>().Prepend(project)).All(p => p == tfm || !IsFramework(p)))
                tfm.Name = "TargetFramework";
            notes.Add($"{written} -> {(written.StartsWith(tfm.Name.LocalName + " ", StringComparison.Ordinal) ? "" : tfm.Name.LocalName + " ")}{supported} {why}");
        }
        if (Inherited(project, imported) is var (from, inheritedFramework) && Supported(inheritedFramework) is var instead && instead != inheritedFramework.Value.Trim())
        {
            var written = $"{inheritedFramework.Name.LocalName} {inheritedFramework.Value.Trim()}, from `{from.Path}`";
            if (from.Path.EndsWith(".targets", StringComparison.OrdinalIgnoreCase))
            {
                notes.Add($"nothing about {written}, which is read after this project: Tamp.Core needs net10.0 or net11.0 there");
            }
            else
            {
                AddProperties(project, null, new XElement(inheritedFramework.Name.LocalName, instead));
                notes.Add($"{written} -> {instead}, in this project {why}");
            }
        }

        foreach (var r in References(project).Where(r => Include(r).StartsWith("Nuke.", StringComparison.OrdinalIgnoreCase)).ToList())
            Remove(r);

        foreach (var d in project.Elements("ItemGroup").Elements("PackageDownload").ToList())
        {
            var version = (d.Attribute("Version")?.Value ?? "").Trim('[', ']');
            notes.Add($"PackageDownload {Include(d)} {version} -> {DownloadedTool(Include(d), version)}");
            Remove(d);
        }

        var usingMarkers = ProjectUsings.Apply(usings.Plan(project, packages));
        var inherited = usings.FromShared(project, shared, packages);
        var present = References(project).Select(Include).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var wanted = new[] { "Tamp.Core" }.Concat(packages.Order(StringComparer.Ordinal)).Where(p => !present.Contains(p)).ToList();
        if (wanted.Count > 0)
        {
            var group = References(project).FirstOrDefault()?.Parent ?? AddItemGroup(project);
            var childIndent = Indent(group) + "  ";
            foreach (var id in wanted)
                InsertLast(group, childIndent, PackageVersions.Reference(id, TampVersion, style));
        }
        var versioned = style == VersionStyle.Central ? _versions.InProject(project, wanted) : [];

        var unsaid = (outside ?? []).Where(o => !ProjectMarkers(project, NukeMigrator.OutsideRule).Any(m => Speaks(m, o))).Select(o => InComment(OutsideText(o))).ToList();
        if (inherited is null && ProjectText.Of(doc, text) == text)
        {
            if (unsaid.Count > 0)
            {
                var above = References(project).First().Parent!;
                foreach (var m in unsaid) AddMarker(above, NukeMigrator.OutsideRule, m);
                Generated.Add(new GeneratedFile(path, ProjectText.Of(doc, text), Created: false));
            }
            // Already migrated. Its marker is reported for as long as it is in the file, like any other.
            if (ProjectMarkers(project, rule.Id).FirstOrDefault() is { } left)
                Sites.Add(new MigrationSite(path, 0, rule.Id, Outcome.Assisted, left));
            UsingSites(path, project);
            return;
        }

        // The marker goes into the project, above its package references: a marker that lived only in the report
        // would be gone on the next run, and `--verify` ties an unresolved `using` of a package NUKE brought in
        // transitively to this one. `--` can't appear in an XML comment (a note may quote a version such as 1.0--rc).
        var marker = rule.Marker + (notes.Count > 0 ? " Changed: " + string.Join("; ", notes) + "." : "");
        if (style != VersionStyle.Own)
        {
            marker += " " + _versions.Note(style, versioned);
            if (_versions.Leftovers() is { } left && !_centralVersions) Warnings.Add($"{left} It is outside the build directory, so it was not changed.");
            _centralVersions = true;
        }
        marker = InComment(marker);
        // The usings' markers go below it: `--verify` takes the first one in the file for the project's.
        var references = References(project).First(r => Include(r).Equals("Tamp.Core", StringComparison.OrdinalIgnoreCase)).Parent!;
        if (!ProjectMarkers(project, rule.Id).Any())
        {
            AddMarker(references, rule.Id, marker);
            RollForward(project, imported);
        }
        foreach (var m in usingMarkers) AddMarker(references, UsingsRule, m);
        foreach (var m in unsaid) AddMarker(references, NukeMigrator.OutsideRule, m);
        if (versioned.Count > 0)
        {
            var group = new XElement("ItemGroup", new XText("\n" + Indent(references)));
            foreach (var id in versioned) InsertLast(group, Indent(references) + "  ", PackageVersions.Version(id, TampVersion));
            references.AddAfterSelf(new XText("\n\n" + Indent(references)), group);
        }
        if (inherited is not null)
        {
            TakeOut(references, inherited);
            Warnings.AddRange(inherited.Sources.Where(s => s.Linked).Select(s => $"{s.Path} is reached through a link and is outside the build directory, so it was not changed. {path} takes out what it imports of NUKE's."));
        }
        UsingSites(path, project);
        Generated.Add(new GeneratedFile(path, ProjectText.Of(doc, text), Created: false));
        Sites.Add(new MigrationSite(path, 0, rule.Id, Outcome.Assisted, marker));
    }

    // `dotnet run` starts a net10.0 program on .NET 10 only: where just a newer SDK is installed, the build would compile and not
    // start (#240). As `tamp init` writes it. A build that says something about rolling forward itself, here or in a file it
    // imports, keeps that; so does one for net11.0.
    private static void RollForward(XElement project, IReadOnlyList<UsingsFile> imported)
    {
        const string property = "RollForward";
        var others = imported.Select(f => ProjectUsings.Load(f.Text)?.Root).OfType<XElement>().ToList();
        if (Properties(others.Prepend(project)).Any(p => p.Name.LocalName == property)) return;
        var own = Properties([project]).Where(IsFramework).ToList();
        var targets = (own.Count > 0 ? own : Properties(others).Where(IsFramework)).Where(t => Frameworks(t).Contains(SupportedFrameworks[0], StringComparer.OrdinalIgnoreCase)).ToList();
        if (targets.Count == 0) return;
        AddProperties(project, own.Intersect(targets).LastOrDefault(Always), new XComment(" Run on a newer .NET where .NET 10 is not installed. "), new XElement(property, "Major"));
    }

    // Beside a property that is given, or the project's last, and in any case where no condition is.
    private static void AddProperties(XElement project, XElement? beside, params XNode[] added)
    {
        beside ??= project.Elements("PropertyGroup").Elements().LastOrDefault(Always);
        if (beside is null)
            project.AddFirst(new XText("\n  "), new XElement("PropertyGroup", OnLines("    "), new XText("\n  ")));
        else if (beside.PreviousNode is XText before && before.Value.Contains('\n', StringComparison.Ordinal))
            beside.AddAfterSelf(OnLines(Indent(beside)));
        else
            beside.AddAfterSelf(added.OfType<XElement>().ToArray<object>()); // a group on one line

        object[] OnLines(string indent) => added.SelectMany(a => new[] { new XText("\n" + indent), a }).ToArray<object>();
    }

    private static bool Always(XElement e) => e.Attribute("Condition") is null && e.Parent!.Attribute("Condition") is null && e.Parent.Parent == e.Document!.Root;

    private static IEnumerable<XElement> Properties(IEnumerable<XElement> roots) => roots.SelectMany(r => r.Descendants()).Where(e => e.Parent?.Name.LocalName == "PropertyGroup");

    private static bool IsFramework(XElement e) => e.Name.LocalName is "TargetFramework" or "TargetFrameworks";

    private static string[] Frameworks(XElement e) => e.Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    // The value with net10.0 for what Tamp.Core has no build for; the value itself when there is nothing of that in it. In a
    // list a property is left alone: what is in it isn't known.
    private static string Supported(XElement framework)
    {
        if (framework.Name.LocalName == "TargetFramework")
            return SupportedFrameworks.Contains(framework.Value.Trim(), StringComparer.OrdinalIgnoreCase) ? framework.Value.Trim() : SupportedFrameworks[0];
        var written = Frameworks(framework);
        var to = written.Select(f => f.Contains("$(", StringComparison.Ordinal) || SupportedFrameworks.Contains(f, StringComparer.OrdinalIgnoreCase) ? f : SupportedFrameworks[0]).ToList();
        return to.SequenceEqual(written) ? framework.Value.Trim() : string.Join(";", to.Distinct(StringComparer.OrdinalIgnoreCase));
    }

    // The framework a project that sets none has from a file it imports: from the nearest that sets one. A list goes before a
    // single one, as it does for NuGet. Null when a property is in it, because its value isn't known.
    private static (UsingsFile From, XElement Framework)? Inherited(XElement project, IReadOnlyList<UsingsFile> imported)
    {
        if (Properties([project]).Any(IsFramework)) return null;
        var set = imported.Select(f => (From: f, Set: ProjectUsings.Load(f.Text)?.Root is { } root ? Properties([root]).Where(IsFramework).ToList() : [])).ToList();
        foreach (var name in new[] { "TargetFrameworks", "TargetFramework" })
            if (set.Find(f => f.Set.Exists(p => p.Name.LocalName == name)) is { From: { } from } found && found.Set.Last(p => p.Name.LocalName == name) is var framework)
                return framework.Value.Contains("$(", StringComparison.Ordinal) ? null : (from, framework);
        return null;
    }

    private string UsingsRule => mapping.Rules.FirstOrDefault(r => r.Handler == "usings")?.Id ?? "boilerplate.usings";

    // A Directory.Build file in the build directory: its <Using> items, and not a character besides.
    private void OwnUsings(UsingsFile file, ProjectUsings usings, HashSet<string> packages)
    {
        if (ProjectUsings.Load(file.Text)?.Root is not { } root) return;
        var edits = usings.Plan(root, packages);
        var text = ProjectUsings.Apply(edits, file.Text, m => $"<!-- {NukeMigrator.MarkerPrefix}({UsingsRule}): {m} -->");
        if (edits.Count > 0)
            Generated.Add(new GeneratedFile(file.Path, text, Created: false) { Change = "its <Using> items of NUKE's namespaces, and nothing else in it" });
        UsingSites(file.Path, ProjectUsings.Load(text)!.Root!);
    }

    // After the package references: what the project takes out of the items it inherits, and what it uses instead.
    private void TakeOut(XElement references, ProjectUsings.Inherited inherited)
    {
        var ns = references.Name.Namespace;
        var indent = Indent(references);
        var nodes = new List<object>();
        foreach (var m in inherited.Markers) Line($" {NukeMigrator.MarkerPrefix}({UsingsRule}): {m} ");
        var items = new List<XElement>();
        if (inherited.Removed.Count > 0) items.Add(new XElement(ns + "Using", new XAttribute("Remove", string.Join(";", inherited.Removed))));
        items.AddRange(inherited.Included.Select(i => new XElement(ns + "Using", new XAttribute("Include", i.Name),
            i.Alias is { } alias ? new XAttribute("Alias", alias) : null, i.Condition.Length > 0 ? new XAttribute("Condition", i.Condition) : null)));
        if (items.Count > 0) Line(Group(items, indent));
        if (inherited.RemovedLate.Count > 0)
        {
            var from = inherited.LateFrom.All(f => f.EndsWith("Directory.Build.targets", StringComparison.OrdinalIgnoreCase)) ? "Directory.Build.targets" : string.Join(" and ", inherited.LateFrom);
            Line($" {from} is read after this {(from == "Directory.Build.targets" ? "project" : "point")}, so its items can only be taken out while the build runs. ");
            Line(new XElement(ns + "Target", new XAttribute("Name", "RemoveInheritedNukeUsings"), new XAttribute("BeforeTargets", "GenerateGlobalUsings"),
                new XText("\n" + indent + "  "), Group([new XElement(ns + "Using", new XAttribute("Remove", string.Join(";", inherited.RemovedLate)))], indent + "  "), new XText("\n" + indent)));
        }
        references.AddAfterSelf(nodes.ToArray());

        void Line(object node)
        {
            nodes.Add(new XText("\n" + indent));
            nodes.Add(node is string comment ? new XComment(comment.Replace("--", "- -", StringComparison.Ordinal)) : node);
        }

        XElement Group(IEnumerable<XElement> children, string at) =>
            new(ns + "ItemGroup", children.SelectMany(c => new object[] { new XText("\n" + at + "  "), c }), new XText("\n" + at));
    }

    // Reported for as long as they are in the file, like any other marker.
    private void UsingSites(string path, XElement project)
    {
        foreach (var marker in ProjectMarkers(project, NukeMigrator.OutsideRule))
        {
            Sites.Add(new MigrationSite(path, 0, NukeMigrator.OutsideRule, Outcome.Manual, marker));
            OutsideMarked.UnionWith((outside ?? []).Where(o => Speaks(marker, o)).Select(o => o.Path));
        }
        foreach (var marker in ProjectMarkers(project, UsingsRule)) Sites.Add(new MigrationSite(path, 0, UsingsRule,
            marker.Contains(ProjectUsings.SharedNote, StringComparison.Ordinal) ? Outcome.Assisted : Outcome.Unmapped, marker));
    }

    private static bool Speaks(string marker, OutsideFile file) => marker.StartsWith($"`{InComment(file.Path)}`", StringComparison.Ordinal);

    private static void AddMarker(XElement above, string id, string text) =>
        above.AddBeforeSelf(new XComment($" {NukeMigrator.MarkerPrefix}({id}): {text} "), new XText("\n" + Indent(above)));

    // [NuGetPackage] runs `dotnet tool install`, which takes only a .NET tool package. PackageDownload took any.
    private string DownloadedTool(string id, string version)
    {
        if (mapping.Packages.FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) is not { } known)
            return $"check whether {id} is a .NET tool package (nuget.org shows a `dotnet tool install` command for one). If it is, a {Field(id, null)} Tool field "
                + "(add ExecutableName when the command has another name); if not, look for the tool package of the same program";
        var command = known.Command.Equals(known.Tool, StringComparison.OrdinalIgnoreCase) ? null : known.Command;
        return known.Tool.Equals(id, StringComparison.OrdinalIgnoreCase)
            ? $"a {Field(known.Tool, command)} Tool field"
            : $"{id} is not a .NET tool package, so [NuGetPackage] can't install it; its tool package is {known.Tool}: a {Field(known.Tool, command)} Tool field (check that it has this version)";

        string Field(string package, string? executable) =>
            $"[NuGetPackage(\"{package}\", Version = \"{version}\"{(executable is null ? "" : $", ExecutableName = \"{executable}\"")})]";
    }

    private bool CallsTamp(string script) =>
        !script.StartsWith(".nuke/", StringComparison.Ordinal) && readFile(script) is { } text
        && System.Text.RegularExpressions.Regex.IsMatch(text, @"\btamp\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    // A build project that still carries a marker.
    private bool ProjectMarked() => mapping.Rules.Where(r => r.MatchKind == "file" && r.Handler == "build-project").SelectMany(r => r.Globs)
        .SelectMany(g => repositoryFiles.Where(f => Glob.Matches(Retarget(g), f)))
        .Any(f => readFile(f)?.Contains(NukeMigrator.MarkerPrefix + "(", StringComparison.Ordinal) == true);

    // The texts of the project's `<!-- TAMP-MIGRATE(<id>): ... -->` comments.
    private static IEnumerable<string> ProjectMarkers(XElement project, string id)
    {
        var prefix = $"{NukeMigrator.MarkerPrefix}({id}):";
        return project.DescendantNodes().OfType<XComment>()
            .Select(c => c.Value.Trim())
            .Where(v => v.StartsWith(prefix, StringComparison.Ordinal))
            .Select(v => v[prefix.Length..].Trim());
    }

    private static IEnumerable<XElement> References(XElement project) => project.Elements("ItemGroup").Elements("PackageReference");

    private static string Include(XElement e) => e.Attribute("Include")?.Value ?? e.Attribute("Update")?.Value ?? "";

    internal static void Remove(XElement e)
    {
        if (e.PreviousNode is XText ws && string.IsNullOrWhiteSpace(ws.Value)) ws.Remove();
        var parent = e.Parent;
        e.Remove();
        // An ItemGroup / PropertyGroup left with nothing but whitespace goes too.
        if (parent is not null && parent.Name.LocalName is "ItemGroup" or "PropertyGroup" && !parent.Elements().Any())
            Remove(parent);
    }

    private static XElement AddItemGroup(XElement project)
    {
        var group = new XElement("ItemGroup", new XText("\n  "));
        InsertLast(project, "  ", group);
        return group;
    }

    // Append a child on its own line, before the parent's closing-tag indentation.
    private static void InsertLast(XElement parent, string indent, XElement child)
    {
        if (parent.LastNode is XText closing && string.IsNullOrWhiteSpace(closing.Value))
            closing.AddBeforeSelf(new XText("\n" + indent), child);
        else
            parent.Add(new XText("\n" + indent), child, new XText("\n"));
    }

    // The whitespace before an element on its line: its indentation.
    internal static string Indent(XElement e) =>
        e.PreviousNode is XText t && t.Value.LastIndexOf('\n') is var i and >= 0 ? t.Value[(i + 1)..] : "";

    // ------------------------------------------------------------------ scaffold-bootstrap

    private void Bootstrap()
    {
        if (!repositoryFiles.Contains("tamp.sh")) Generated.Add(new GeneratedFile("tamp.sh", BootstrapFiles.TampSh(), Created: true, Executable: true));
        if (!repositoryFiles.Contains("tamp.cmd")) Generated.Add(new GeneratedFile("tamp.cmd", BootstrapFiles.TampCmd(), Created: true));

        const string manifest = ".config/dotnet-tools.json";
        var existing = repositoryFiles.Contains(manifest) ? readFile(manifest) : null;
        if (linkedOut?.Invoke(manifest) == true)
        {
            if (existing?.Contains("\"dotnet-tamp\"", StringComparison.Ordinal) == true) return;
            var text = $"{manifest} is reached through a link and is outside the repository, so it was not changed. Add dotnet-tamp {TampVersion} to it, or replace the link with a manifest of the repository's own.";
            Warnings.Add(text);
            Sites.Add(new MigrationSite(manifest, 0, "boilerplate.bootstrap-scripts", Outcome.Manual, text));
            return;
        }
        if (existing is null)
        {
            Generated.Add(new GeneratedFile(manifest, BootstrapFiles.ToolsJson(TampVersion), Created: true));
            return;
        }

        // NUKE builds usually already have a manifest (nuke.globaltool): add dotnet-tamp beside it.
        if (JsonNode.Parse(existing) is not JsonObject root) return;
        var tools = root["tools"] as JsonObject ?? (JsonObject)(root["tools"] = new JsonObject());
        if (tools.ContainsKey("dotnet-tamp")) return;
        tools["dotnet-tamp"] = new JsonObject { ["version"] = TampVersion, ["commands"] = new JsonArray("dotnet-tamp") };
        var json = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
        Generated.Add(new GeneratedFile(manifest, json.ReplaceLineEndings(TextFile.LineEnd(existing)), Created: false) { Change = "dotnet-tamp was added to the tool manifest" });
        if (tools.ContainsKey("nuke.globaltool"))
            Sites.Add(new MigrationSite(manifest, 0, "boilerplate.bootstrap-scripts", Outcome.Assisted,
                "dotnet-tamp was added to the tool manifest. Remove nuke.globaltool once NUKE's scripts are gone."));
    }
}

/// <summary>Glob matching for the mapping's <c>file</c> rules: <c>*</c> within a segment, <c>**</c> across segments.</summary>
internal static class Glob
{
    public static bool Matches(string glob, string path)
    {
        var pattern = string.Join(".*", glob.Split("**").Select(part =>
            string.Join("[^/]*", part.Split('*').Select(System.Text.RegularExpressions.Regex.Escape))));
        return System.Text.RegularExpressions.Regex.IsMatch(path.Replace('\\', '/'), "^" + pattern + "$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    }
}

/// <summary>This tool's package version, which is also the Tamp version it targets (one release train).</summary>
internal static class ToolVersion
{
    public static string Current
    {
        get
        {
            var info = typeof(ToolVersion).Assembly
                .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion;
            var v = info ?? typeof(ToolVersion).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
            var plus = v.IndexOf('+');
            return plus >= 0 ? v[..plus] : v;
        }
    }
}
