using System.Globalization;

namespace Tamp.Migrate.Mapping;

/// <summary>A member NUKE defaults on the interface and Tamp leaves abstract (ADR 0020, decision 2).</summary>
/// <param name="Type">The member's type, by simple name.</param>
/// <param name="Declaration">The declaration generated on a build class that has no such member.</param>
/// <param name="Was">NUKE's default.</param>
/// <param name="Note">What to check on the generated member.</param>
public sealed record SuppliedMember(string Type, string Declaration, string Was, string? Note);

/// <summary>A NUKE component member with no Tamp member.</summary>
/// <param name="Was">What the member did in NUKE.</param>
/// <param name="Advice">What to do instead; null = implement the interface's plan.</param>
public sealed record ComponentHook(string Was, string? Advice);

/// <summary>One <c>components.interfaces</c> entry: a <c>Nuke.Components</c> interface Tamp ships a counterpart for.</summary>
public sealed record ComponentInterface(
    string Name,
    string To,
    IReadOnlyList<string> Inherits,
    IReadOnlyList<string> TampInherits,
    IReadOnlyList<string> Members,
    string? Target,
    string? Plan,
    string? Call,
    string? Sets,
    IReadOnlyDictionary<string, SuppliedMember> Supply,
    IReadOnlyDictionary<string, ComponentHook> Hooks)
{
    /// <summary>True when a base-list entry is renamed: NUKE's interface carried a body Tamp ships separately.</summary>
    public bool HasBody => To != Name;
}

/// <summary>A hook of a component Tamp doesn't ship: it configured <paramref name="Call"/> (a phrase) in <paramref name="Target"/>.</summary>
public sealed record UnshippedHook(string Target, string Call);

/// <summary>One <c>components.unshipped</c> entry: what a <c>components.unshipped</c> interface inherits in NUKE.</summary>
public sealed record UnshippedComponent(string Name, IReadOnlyList<string> Inherits, IReadOnlyDictionary<string, UnshippedHook> Hooks)
{
    /// <summary>The targets it declares.</summary>
    public IReadOnlyList<string> Targets { get; init; } = [];

    /// <summary>
    /// What a build that implements it gets from it, in sentences: targets, parameters, injected members, and
    /// the settings it adds to other components' tool calls.
    /// </summary>
    public string? Contributes { get; init; }
}

/// <summary>
/// The <c>components</c> section of <c>mapping.yaml</c>: the <c>Nuke.Components</c> interfaces and what a migrated
/// build implements instead. The Tamp side is checked against the real interfaces by reflection in the tests.
/// </summary>
public sealed record ComponentMapping(
    string Package,
    string Namespace,
    string BodiesPackage,
    string BodiesNamespace,
    IReadOnlyList<int> BodiesMajors,
    IReadOnlyDictionary<int, string> BodiesSince,
    string BodiesTool,
    IReadOnlyList<ComponentInterface> Interfaces,
    IReadOnlyList<UnshippedComponent> Unshipped)
{
    /// <summary>No components section: the components rules have nothing to act on.</summary>
    public static ComponentMapping Empty { get; } = new("", "", "", "", [], new Dictionary<int, string>(), "", [], []);

    public ComponentInterface? Interface(string name) => Interfaces.FirstOrDefault(i => i.Name == name);

    public UnshippedComponent? UnshippedInterface(string name) => Unshipped.FirstOrDefault(u => u.Name == name);

    /// <summary>
    /// The major of the bodies package to reference: the one the wrapper family uses when a components package
    /// exists for it, otherwise the nearest that does (the lowest above it, else the highest).
    /// </summary>
    public int BodiesMajor(int wanted) =>
        BodiesMajors.Contains(wanted) ? wanted
        : BodiesMajors.Where(m => m > wanted).DefaultIfEmpty(BodiesMajors.DefaultIfEmpty(wanted).Max()).Min();

    /// <summary>
    /// The Tamp version the bodies package for <paramref name="major"/> first shipped in, when <paramref name="tampVersion"/>
    /// is older than it: a reference to the package at that version can't restore. Null otherwise.
    /// </summary>
    public string? BodiesMissingBefore(int major, string tampVersion) =>
        BodiesSince.TryGetValue(major, out var since)
        && Version.TryParse(since, out var first) && Version.TryParse(tampVersion.Split('-', '+')[0], out var used) && used < first
            ? since
            : null;

    public string BodiesPackageFor(int major) => BodiesPackage.Replace("{N}", major.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);

    public string BodiesNamespaceFor(int major) => BodiesNamespace.Replace("{N}", major.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);

    /// <summary>Every interface NUKE's <paramref name="name"/> is or inherits, shipped or not, itself first.</summary>
    public IReadOnlyList<string> NukeClosure(string name) => Closure(name, n =>
        Interface(n)?.Inherits ?? UnshippedInterface(n)?.Inherits ?? []);

    /// <summary>Every shipped interface Tamp's counterpart of <paramref name="name"/> is or inherits; empty for one Tamp doesn't ship.</summary>
    public IReadOnlyList<string> TampClosure(string name) =>
        Interface(name) is null ? [] : Closure(name, n => Interface(n)?.TampInherits ?? []);

    private static List<string> Closure(string name, Func<string, IReadOnlyList<string>> bases)
    {
        var seen = new List<string> { name };
        for (var i = 0; i < seen.Count; i++)
            foreach (var b in bases(seen[i]))
                if (!seen.Contains(b)) seen.Add(b);
        return seen;
    }

    internal static ComponentMapping Parse(Dictionary<object, object> c)
    {
        var bodies = Map(c["bodies"]);
        return new ComponentMapping(
            Package: Str(c, "package")!,
            Namespace: Str(c, "namespace")!,
            BodiesPackage: Str(bodies, "package")!,
            BodiesNamespace: Str(bodies, "namespace")!,
            BodiesMajors: Strings(bodies, "majors").Select(m => int.Parse(m, CultureInfo.InvariantCulture)).ToList(),
            BodiesSince: bodies.TryGetValue("since", out var since)
                ? Map(since).ToDictionary(kv => int.Parse((string)kv.Key, CultureInfo.InvariantCulture), kv => (string)kv.Value)
                : new Dictionary<int, string>(),
            BodiesTool: Str(bodies, "tool")!,
            Interfaces: Map(c["interfaces"]).Select(kv => ParseInterface((string)kv.Key, Map(kv.Value))).ToList(),
            Unshipped: c.TryGetValue("unshipped", out var u)
                ? Map(u).Select(kv => ParseUnshipped((string)kv.Key, Map(kv.Value))).ToList()
                : []);
    }

    private static ComponentInterface ParseInterface(string name, Dictionary<object, object> i)
    {
        var inherits = Strings(i, "inherits");
        return new ComponentInterface(
            Name: name,
            To: Str(i, "to")!,
            Inherits: inherits,
            TampInherits: i.ContainsKey("tamp_inherits") ? Strings(i, "tamp_inherits") : inherits,
            Members: Strings(i, "members"),
            Target: Str(i, "target"),
            Plan: Str(i, "plan"),
            Call: Str(i, "call"),
            Sets: Str(i, "sets"),
            Supply: Entries(i, "supply", m => new SuppliedMember(Str(m, "type")!, Str(m, "declaration")!, Str(m, "was")!, Str(m, "note"))),
            Hooks: Entries(i, "hooks", m => new ComponentHook(Str(m, "was")!, Str(m, "advice"))));
    }

    private static UnshippedComponent ParseUnshipped(string name, Dictionary<object, object> u) => new(
        name,
        Strings(u, "inherits"),
        Entries(u, "hooks", m => new UnshippedHook(Str(m, "target")!, Str(m, "call")!)))
    {
        Targets = Strings(u, "targets"),
        Contributes = Str(u, "contributes"),
    };

    private static Dictionary<string, T> Entries<T>(Dictionary<object, object> d, string key, Func<Dictionary<object, object>, T> parse) =>
        d.TryGetValue(key, out var v)
            ? Map(v).ToDictionary(kv => (string)kv.Key, kv => parse(Map(kv.Value)), StringComparer.Ordinal)
            : new Dictionary<string, T>(StringComparer.Ordinal);

    private static Dictionary<object, object> Map(object o) =>
        o as Dictionary<object, object> ?? throw new InvalidDataException("expected a mapping in mapping.yaml's components section.");

    private static string? Str(Dictionary<object, object> d, string key) =>
        d.TryGetValue(key, out var v) ? v as string : null;

    private static IReadOnlyList<string> Strings(Dictionary<object, object> d, string key) =>
        d.TryGetValue(key, out var v) && v is List<object> l ? l.Select(o => (string)o).ToList() : [];
}
