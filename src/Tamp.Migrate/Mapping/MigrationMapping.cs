using YamlDotNet.Serialization;

namespace Tamp.Migrate.Mapping;

/// <summary>Confidence tier of a mapping row (ADR 0021).</summary>
public enum Tier
{
    /// <summary>Applied mechanically; no marker.</summary>
    Auto,
    /// <summary>Rewrite (if any) applied, and a marker left for a person to confirm.</summary>
    Assisted,
    /// <summary>No rewrite; marker only.</summary>
    Manual,
}

/// <summary>
/// A rule's <c>since</c>: Tamp behaviour its rewrite relies on that arrived in <paramref name="Version"/>. A
/// build pinned to an older Tamp gets the same rewrite under <paramref name="Marker"/> instead of "applied".
/// </summary>
/// <param name="Version">The Tamp version the behaviour arrived in.</param>
/// <param name="Names">The matched names this holds for; empty = all of the rule's.</param>
/// <param name="Marker">The marker text for a build pinned to an older Tamp.</param>
public sealed record RuleSince(string Version, IReadOnlyList<string> Names, string Marker);

/// <summary>One <c>rules[]</c> row of <c>mapping.yaml</c>.</summary>
public sealed record MappingRule(
    string Id,
    string Category,
    Tier Tier,
    string MatchKind,
    IReadOnlyList<string> Names,
    string? Receiver,
    string? Namespace,
    IReadOnlyList<string> Attributes,
    IReadOnlyList<string> Globs,
    string? RewriteKind,
    string? RewriteTo,
    string? Handler,
    string? Marker)
{
    /// <summary>
    /// <c>match.build_names</c>: the rule applies only in a build whose files name one of these identifiers
    /// (a rule that goes by a common member name, kept to builds that use the type it belongs to). Empty = any.
    /// </summary>
    public IReadOnlyList<string> BuildNames { get; init; } = [];

    /// <summary>
    /// <c>also_tamp</c>: what the rule matches is also something a finished Tamp build can contain, so in a
    /// migrated build it speaks only where its marker still is.
    /// </summary>
    public bool AlsoTamp { get; init; }

    /// <summary>
    /// <c>match.package</c>: what the rule matches is of a package that came with NUKE's. The rule isn't for a build that references
    /// that package itself; a <c>package_logger</c> rule is for no other.
    /// </summary>
    public string? Package { get; init; }

    /// <summary><c>match.arguments</c>: an attribute matches only when it sets one of these properties. Empty = any.</summary>
    public IReadOnlyList<string> Arguments { get; init; } = [];

    /// <summary><c>match.types</c>: for the rule about secrets, the types (full names) that NUKE made from text with a TypeConverter: a Secret in place of one says how to do that.</summary>
    public IReadOnlyList<string> Types { get; init; } = [];

    /// <summary><c>match.members</c>: what a class that extends one of <see cref="Names"/> has from it.</summary>
    public IReadOnlyList<string> Members { get; init; } = [];

    /// <summary><c>match.extensions</c>: for a rule about tool wrappers, NUKE's extension methods for what a wrapper is made of. Empty for any other.</summary>
    public IReadOnlyList<string> Extensions { get; init; } = [];

    /// <summary><c>match.converts_to</c>: what a value of the class turned into by itself (<c>string</c>). Null for any other rule.</summary>
    public string? ConvertsTo { get; init; }

    /// <summary><c>marker_at_use</c>: for a class of the build's own, what to say where it is used; <see cref="Marker"/> is for the class.</summary>
    public string? MarkerAtUse { get; init; }

    /// <summary><c>keys</c>: for the rule about the names in NUKE's parameters files, what to say of each of NUKE's own; <see cref="Marker"/> is for any other.</summary>
    public IReadOnlyDictionary<string, string> Keys { get; init; } = new Dictionary<string, string>();

    /// <summary><c>match.positional_over</c>: beside <see cref="Arguments"/>, an attribute with more positional arguments than this matches.</summary>
    public int? PositionalOver { get; init; }

    /// <summary><c>match.on: definition</c>: a call matches only on a target's definition (the <c>_</c> of a target and what is chained on it).</summary>
    public bool OnDefinition { get; init; }

    /// <summary>
    /// <c>in_interface</c>: what a matched name is written as inside an interface, which in Tamp has no build base to get it
    /// from, and in place of <c>NukeBuild.Name</c>.
    /// </summary>
    public IReadOnlyDictionary<string, string> InInterface { get; init; } = new Dictionary<string, string>();

    /// <summary><c>since</c>, when the rewrite relies on Tamp behaviour newer than the mapping's floor.</summary>
    public RuleSince? Since { get; init; }
}

/// <summary>One NUKE setting method of a tool family, and what it becomes.</summary>
public sealed record ToolSetting(string? To, string? Args, string? Template, Tier Tier);

/// <summary>One <c>tools.&lt;family&gt;</c> entry: a NUKE <c>XyzTasks</c> class and its Tamp wrapper.</summary>
public sealed record ToolFamily(
    string Key,
    string Id,
    string NukeClass,
    string NukeNamespace,
    string Package,
    IReadOnlyList<int> PackageMajors,
    string Namespace,
    string Facade,
    bool InTree,
    Tier Tier,
    IReadOnlyDictionary<string, (string To, Tier Tier)> Verbs,
    IReadOnlyDictionary<string, ToolSetting> Settings,
    string? Notes)
{
    /// <summary>The prefix NUKE puts on every verb of the class: <c>DotNetTasks</c> → <c>DotNet</c>.</summary>
    public string VerbPrefix => NukeClass[..^"Tasks".Length];

    /// <summary>The Tamp namespace for a package major (<c>Tamp.NetCli.V{N}</c> → <c>Tamp.NetCli.V10</c>).</summary>
    public string NamespaceFor(int? major) => Namespace.Replace("{N}", (major ?? DefaultMajor).ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);

    /// <summary>The package id for a package major.</summary>
    public string PackageFor(int? major) => Package.Replace("{N}", (major ?? DefaultMajor).ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);

    private int DefaultMajor => PackageMajors.Count > 0 ? PackageMajors.Max() : 0;
}

/// <summary>A <c>gaps:</c> entry: NUKE surface with no Tamp equivalent (or one reached differently).</summary>
public sealed record MappingGap(string Id, IReadOnlyList<string> NukeClasses, string Text);

/// <summary>One <c>nuke_names.&lt;namespace&gt;</c> entry: what the namespace has that no row covers.</summary>
/// <param name="CiHost">Its CI host class, which <c>injection.ci-host</c> speaks for.</param>
/// <param name="Types">Its types; a generic one as <c>Name`1</c>.</param>
/// <param name="Attributes">Its attributes, without <c>Attribute</c>.</param>
/// <param name="Classes">The static members of its classes, by class.</param>
public sealed record NukeNames(string? CiHost, IReadOnlySet<string> Types, IReadOnlySet<string> Attributes, IReadOnlyDictionary<string, IReadOnlySet<string>> Classes);

/// <summary>
/// One <c>packages.&lt;id&gt;</c> entry: a package NUKE builds download, and the .NET tool that provides the same program.
/// </summary>
/// <param name="Id">The package a <c>PackageDownload</c> names.</param>
/// <param name="Tool">The package <c>dotnet tool install</c> takes; the same id when it is one itself.</param>
/// <param name="Command">The command the tool installs, which <c>[NuGetPackage]</c> needs when it isn't the id.</param>
public sealed record PackagedTool(string Id, string Tool, string Command);

/// <summary>
/// The parsed <c>docs/nuke-migration/mapping.yaml</c> (schema 0.2). This is the single source of truth the
/// rewriter acts on; nothing here re-states a row of the table.
/// </summary>
public sealed class MigrationMapping
{
    private const string ResourceName = "Tamp.Migrate.mapping.yaml";

    public required string Version { get; init; }
    public required IReadOnlyList<MappingRule> Rules { get; init; }
    public required IReadOnlyList<ToolFamily> Tools { get; init; }
    public required IReadOnlyList<MappingGap> Gaps { get; init; }

    /// <summary>NUKE namespaces whose types the rules cover, mapped to the Tamp namespace that replaces them.</summary>
    public required IReadOnlyDictionary<string, string> Namespaces { get; init; }

    /// <summary>The namespaces NUKE's packages declare, mapped or not. <c>Nuke.Anything</c> can as well be the user's own.</summary>
    public IReadOnlySet<string> NukeNamespaces { get; init; } = new HashSet<string>();

    /// <summary>The names of NUKE's that no row covers, by namespace.</summary>
    public IReadOnlyDictionary<string, NukeNames> NukeNames { get; init; } = new Dictionary<string, NukeNames>();

    /// <summary>The majors of NUKE that have a name, by its full name, for the names that not all of them have.</summary>
    public IReadOnlyDictionary<string, IReadOnlySet<int>> NukeNameMajors { get; init; } = new Dictionary<string, IReadOnlySet<int>>();

    /// <summary>What to say about some of them, by class or type name.</summary>
    public IReadOnlyDictionary<string, string> NukeNameHints { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// Every name of NUKE's the mapping has, and Tamp's own: what a file that is still written for NUKE can name that is gone,
    /// or that it doesn't import from Tamp. An attribute is there without <c>Attribute</c>, a generic type without its arity.
    /// </summary>
    internal IReadOnlySet<string> NamesOfNuke => _namesOfNuke ??= Rules.SelectMany(r => r.Names)
        .Concat(Tools.SelectMany(t => t.Verbs.Keys.Append(t.NukeClass)))
        .Concat(Gaps.SelectMany(g => g.NukeClasses))
        .Concat(NukeNames.Values.SelectMany(n => (string?[])[n.CiHost, .. n.Types, .. n.Attributes, .. n.Classes.Keys, .. n.Classes.Values.SelectMany(m => m)]).OfType<string>())
        .Concat(typeof(TampBuild).Assembly.GetExportedTypes().Select(t => t.Name.EndsWith("Attribute", StringComparison.Ordinal) ? t.Name[..^"Attribute".Length] : t.Name))
        .Select(n => n.Split('`')[0]).ToHashSet(StringComparer.Ordinal);

    private HashSet<string>? _namesOfNuke;

    internal bool IsNukeNamespace(string name) => NukeNamespaces.Contains(name) || Namespaces.ContainsKey(name) || Tools.Any(t => t.NukeNamespace == name);

    /// <summary>The <c>Nuke.Components</c> interfaces and what a migrated build implements instead.</summary>
    public ComponentMapping Components { get; init; } = ComponentMapping.Empty;

    /// <summary>The packages a NUKE build downloads whose .NET tool is known.</summary>
    public IReadOnlyList<PackagedTool> Packages { get; init; } = [];

    public MappingRule Rule(string id) => Rules.FirstOrDefault(r => r.Id == id)
        ?? throw new InvalidOperationException($"mapping.yaml has no rule '{id}'.");

    /// <summary>The mapping this build of the tool embeds.</summary>
    public static MigrationMapping LoadEmbedded()
    {
        using var stream = typeof(MigrationMapping).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"embedded resource {ResourceName} is missing.");
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    }

    public static MigrationMapping Parse(string yaml)
    {
        var root = new DeserializerBuilder().Build().Deserialize<Dictionary<object, object>>(yaml)
            ?? throw new InvalidDataException("mapping.yaml is empty.");

        var version = Str(root, "version") ?? throw new InvalidDataException("mapping.yaml has no version.");
        if (version != "0.2")
            throw new InvalidDataException($"mapping.yaml schema {version} is not supported (expected 0.2).");

        return new MigrationMapping
        {
            Version = version,
            Rules = List(root, "rules").Select(o => ParseRule(Map(o))).ToList(),
            Tools = root.TryGetValue("tools", out var tools)
                ? Map(tools).Select(kv => ParseTool((string)kv.Key, Map(kv.Value))).ToList()
                : [],
            Gaps = root.TryGetValue("gaps", out var gaps)
                ? Map(gaps).Values.SelectMany(v => ((List<object>)v).Select(g => ParseGap(Map(g)))).ToList()
                : [],
            Namespaces = root.TryGetValue("namespaces", out var ns)
                ? Map(ns).ToDictionary(kv => (string)kv.Key, kv => (string)kv.Value, StringComparer.Ordinal)
                : new Dictionary<string, string>(),
            NukeNamespaces = Strings(root, "nuke_namespaces").ToHashSet(StringComparer.Ordinal),
            NukeNames = root.TryGetValue("nuke_names", out var names)
                ? Map(names).ToDictionary(kv => (string)kv.Key, kv => ParseNames(Map(kv.Value)), StringComparer.Ordinal)
                : new Dictionary<string, NukeNames>(),
            NukeNameMajors = root.TryGetValue("nuke_name_majors", out var majors)
                ? Map(majors).SelectMany(kv => ((List<object>)kv.Value).Select(n => ((string)n, (IReadOnlySet<int>)((string)kv.Key).Split(',').Select(int.Parse).ToHashSet())))
                    .ToDictionary(n => n.Item1, n => n.Item2, StringComparer.Ordinal)
                : new Dictionary<string, IReadOnlySet<int>>(),
            NukeNameHints = root.TryGetValue("nuke_name_hints", out var hints)
                ? Map(hints).ToDictionary(kv => (string)kv.Key, kv => (string)kv.Value, StringComparer.Ordinal)
                : new Dictionary<string, string>(),
            Packages = root.TryGetValue("packages", out var packages)
                ? Map(packages).Select(kv => Map(kv.Value) is var p
                    ? new PackagedTool((string)kv.Key, Str(p, "tool") ?? (string)kv.Key, Str(p, "command") ?? throw new InvalidDataException($"packages.{kv.Key}: needs a command."))
                    : null!).ToList()
                : [],
            Components = root.TryGetValue("components", out var components) ? ComponentMapping.Parse(Map(components)) : ComponentMapping.Empty,
        };
    }

    private static NukeNames ParseNames(Dictionary<object, object> n) => new(Str(n, "ci_host"), Set(n, "types"), Set(n, "attributes"),
        n.TryGetValue("classes", out var classes)
            ? Map(classes).Keys.Cast<string>().ToDictionary(c => c, c => Set(Map(classes), c), StringComparer.Ordinal)
            : new Dictionary<string, IReadOnlySet<string>>());

    private static IReadOnlySet<string> Set(Dictionary<object, object> d, string key) => Strings(d, key).ToHashSet(StringComparer.Ordinal);

    private static MappingRule ParseRule(Dictionary<object, object> r)
    {
        var match = Map(r["match"]);
        var rewrite = r.TryGetValue("rewrite", out var rw) ? Map(rw) : null;
        return new MappingRule(
            Id: Str(r, "id")!,
            Category: Str(r, "category")!,
            Tier: ParseTier(Str(r, "tier")),
            MatchKind: Str(match, "kind")!,
            Names: Strings(match, "names"),
            Receiver: Str(match, "receiver"),
            Namespace: Str(match, "namespace"),
            Attributes: Strings(match, "attributes"),
            Globs: Strings(match, "globs"),
            RewriteKind: rewrite is null ? null : Str(rewrite, "kind"),
            RewriteTo: rewrite is null ? null : Str(rewrite, "to"),
            Handler: rewrite is null ? null : Str(rewrite, "name"),
            Marker: Str(r, "marker"))
        {
            BuildNames = Strings(match, "build_names"),
            Package = Str(match, "package"),
            Arguments = Strings(match, "arguments"),
            Members = Strings(match, "members"),
            Types = Strings(match, "types"),
            Extensions = Strings(match, "extensions"),
            ConvertsTo = Str(match, "converts_to"),
            MarkerAtUse = Str(r, "marker_at_use"),
            Keys = r.TryGetValue("keys", out var keys) ? Map(keys).ToDictionary(kv => (string)kv.Key, kv => (string)kv.Value, StringComparer.Ordinal) : new Dictionary<string, string>(),
            PositionalOver = Str(match, "positional_over") is { } over ? int.Parse(over, System.Globalization.CultureInfo.InvariantCulture) : null,
            OnDefinition = Str(match, "on") switch
            {
                null => false,
                "definition" => true,
                var other => throw new InvalidDataException($"{Str(r, "id")}: match.on can't be '{other}'."),
            },
            InInterface = r.TryGetValue("in_interface", out var qualified)
                ? Map(qualified).ToDictionary(kv => (string)kv.Key, kv => (string)kv.Value, StringComparer.Ordinal)
                : new Dictionary<string, string>(),
            AlsoTamp = Str(r, "also_tamp") is { } also && bool.Parse(also),
            Since = r.TryGetValue("since", out var s) && Map(s) is var since
                ? new RuleSince(
                    Str(since, "version") ?? throw new InvalidDataException($"{Str(r, "id")}: since needs a version."),
                    Strings(since, "names"),
                    Str(since, "marker") ?? throw new InvalidDataException($"{Str(r, "id")}: since needs a marker."))
                : null,
        };
    }

    private static ToolFamily ParseTool(string key, Dictionary<object, object> t)
    {
        var tier = ParseTier(Str(t, "tier"));
        var verbs = new Dictionary<string, (string, Tier)>(StringComparer.Ordinal);
        foreach (var (nuke, value) in Map(t["verbs"]))
        {
            if (value is string to) verbs[(string)nuke] = (to, tier);
            else
            {
                var v = Map(value);
                verbs[(string)nuke] = (Str(v, "to")!, v.ContainsKey("tier") ? ParseTier(Str(v, "tier")) : tier);
            }
        }

        var settings = new Dictionary<string, ToolSetting>(StringComparer.Ordinal);
        if (t.TryGetValue("settings", out var s))
        {
            foreach (var (nuke, value) in Map(s))
            {
                var v = Map(value);
                settings[(string)nuke] = new ToolSetting(Str(v, "to"), Str(v, "args"), Str(v, "template"),
                    v.ContainsKey("tier") ? ParseTier(Str(v, "tier")) : tier);
            }
        }

        return new ToolFamily(
            Key: key,
            Id: Str(t, "id")!,
            NukeClass: Str(t, "nuke_class")!,
            NukeNamespace: Str(t, "nuke_namespace")!,
            Package: Str(t, "package")!,
            PackageMajors: Strings(t, "package_majors").Select(int.Parse).ToList(),
            Namespace: Str(t, "namespace")!,
            Facade: Str(t, "facade")!,
            InTree: Str(t, "in_tree") is { } inTree && bool.Parse(inTree),
            Tier: tier,
            Verbs: verbs,
            Settings: settings,
            Notes: Str(t, "notes"));
    }

    private static MappingGap ParseGap(Dictionary<object, object> g)
    {
        var text = Str(g, "workaround") is { } w ? "no Tamp wrapper; workaround: " + w
            : Str(g, "tamp") is { } tamp ? $"reached differently in Tamp: {tamp}" + (Str(g, "note") is { } n ? $" ({n})" : "")
            : Str(g, "note") ?? Str(g, "feature") ?? "";
        return new MappingGap(Str(g, "id")!, Strings(g, "nuke"), text);
    }

    private static Tier ParseTier(string? tier) => tier switch
    {
        "auto" => Tier.Auto,
        "assisted" => Tier.Assisted,
        "manual" => Tier.Manual,
        _ => throw new InvalidDataException($"unknown tier '{tier}'."),
    };

    private static Dictionary<object, object> Map(object o) =>
        o as Dictionary<object, object> ?? throw new InvalidDataException("expected a mapping in mapping.yaml.");

    private static List<object> List(Dictionary<object, object> d, string key) =>
        d.TryGetValue(key, out var v) && v is List<object> l ? l : [];

    private static string? Str(Dictionary<object, object> d, string key) =>
        d.TryGetValue(key, out var v) ? v as string : null;

    private static IReadOnlyList<string> Strings(Dictionary<object, object> d, string key) =>
        List(d, key).Select(o => (string)o).ToList();
}
