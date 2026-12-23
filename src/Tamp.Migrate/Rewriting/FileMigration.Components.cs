using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tamp.Migrate.Mapping;
using Tamp.Migrate.Report;

namespace Tamp.Migrate.Rewriting;

// The components handlers (ADR 0020; mapping.yaml's `components` section and the components.* rules).
// Tamp.Components keeps NUKE's interface names but not NUKE's surface: the dotnet bodies are separate
// IDotNet* interfaces, the IHaz* members are abstract, and the settings hooks don't exist. These handlers
// rewrite what has a Tamp counterpart and mark, at the member, what has none.
internal sealed partial class FileMigration
{
    // This file's base lists name a bodies interface, so it needs the bodies package and its using.
    private bool _componentBodies;

    private ComponentMapping Components => _mapping.Components;

    private MappingRule? ComponentRule(string handler) => _mapping.Rules.FirstOrDefault(r => r.Handler == handler);

    private MappingRule? ComponentMembersRule => _mapping.Rules.FirstOrDefault(r => r.MatchKind == "component_member" && r.Handler is null);

    // The wrapper family's major (--package-major, else its newest), or the nearest one with a components package.
    private int WantedBodiesMajor => _options.PackageMajor
        ?? _mapping.Tools.FirstOrDefault(t => t.Key == Components.BodiesTool)?.PackageMajors.DefaultIfEmpty(0).Max()
        ?? 0;

    private int BodiesMajor => Components.BodiesMajor(WantedBodiesMajor);

    private string BodiesVersion(string text) =>
        text.Replace("{N}", BodiesMajor.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);

    private void AnalyseComponents()
    {
        if (!_build.Components.Active) return;
        foreach (var node in Root.DescendantNodes())
        {
            switch (node)
            {
                case TypeDeclarationSyntax t: ComponentType(t); break;
                case PropertyDeclarationSyntax or MethodDeclarationSyntax or FieldDeclarationSyntax: ComponentDeclaration((MemberDeclarationSyntax)node); break;
                case MemberAccessExpressionSyntax ma: ComponentAccess(ma, ma.Expression, ma.Name.Identifier.Text); break;
                case ConditionalAccessExpressionSyntax ca
                    when ca.WhenNotNull.DescendantNodesAndSelf().OfType<MemberBindingExpressionSyntax>().FirstOrDefault() is { } binding:
                    ComponentAccess(ca, ca.Expression, binding.Name.Identifier.Text);
                    break;
            }
        }
    }

    // ---------------------------------------------------------------- the base list, and the IHaz* members

    private void ComponentType(TypeDeclarationSyntax type)
    {
        if (!_build.Components.Migrating) return;
        var plan = _build.Components.Plan(type);
        var bodies = ComponentRule("component-bodies");
        var renames = bodies is null || type.BaseList is null ? [] : type.BaseList.Types
            .Select(b => (Base: b, Interface: Components.Interface(ComponentSyntax.SimpleName(b.Type) ?? "")))
            .Where(x => x.Interface is { HasBody: true })
            .ToList();
        var appends = bodies is null || plan is null ? [] : plan.Appends;

        if (bodies is not null && (renames.Count > 0 || appends.Count > 0))
        {
            var text = new StringBuilder();
            if (renames.Count > 0)
                text.Append(string.Join(", ", renames.Select(r => r.Interface!.Name))).Append(" -> ")
                    .Append(string.Join(", ", renames.Select(r => r.Interface!.To))).Append(" (").Append(Components.BodiesPackageFor(BodiesMajor)).Append("). ")
                    .Append(bodies.Marker);
            if (appends.Count > 0)
                text.Append(text.Length > 0 ? " " : "").Append("Added ").Append(string.Join(", ", appends.Select(a => a.To))).Append(": ").Append(plan!.AppendReason);
            if (BodiesMajor != WantedBodiesMajor && (renames.Count > 0 || appends.Any(a => a.HasBody)))
                text.Append(" Tamp.Components.NetCli has no V").Append(WantedBodiesMajor).Append(": V").Append(BodiesMajor)
                    .Append(" is referenced, and its bodies run dotnet through ").Append(BodiesVersion("Tamp.NetCli.V{N}")).Append('.');

            foreach (var (b, iface) in renames)
            {
                Edit(b.Type, n => SyntaxFactory.IdentifierName(iface!.To).WithTriviaFrom(n));
                Mark(b, bodies.Id, Outcome.Assisted, text.ToString());
            }
            if (appends.Count > 0)
            {
                Edit(type.BaseList!, n => ComponentSyntax.AppendBases((BaseListSyntax)n, appends.Select(a => a.To)));
                Mark(type.BaseList!, bodies.Id, Outcome.Assisted, text.ToString());
            }
            _componentBodies |= renames.Count > 0 || appends.Any(a => a.HasBody);
        }

        var contracts = ComponentRule("component-contracts");
        if (contracts is null || plan is null) return;
        var generated = new List<(string Marker, string Declaration)>();
        foreach (var s in plan.Supplies.Where(s => s.Existing is null || s.TypeMatches))
        {
            var member = $"{s.Interface.Name}.{s.Member}";
            var (text, declaration) = s.Existing is null
                ? ($"{contracts.Marker} Generated to reproduce NUKE's default: {s.Data.Was}." + (s.Data.Note is { } note ? " " + note : ""),
                   s.Data.Declaration)
                : ($"{contracts.Marker} This build's own {s.Member} can't implement {member} (it is a field, or not public), so this forwards to it. NUKE's components didn't read the build's member, they read the interface's default ({s.Data.Was}): confirm they should read this one.",
                   $"{s.Data.Type} {member} => {s.Member};");
            if (type.OpenBraceToken.IsMissing || type.OpenBraceToken.IsKind(SyntaxKind.None))
            {
                Mark(type, contracts.Id, Outcome.Manual, $"{contracts.Marker} Declare {member}: `{declaration}`");
                continue;
            }
            generated.Add((text, declaration));
            Site(type, contracts.Id, Outcome.Assisted, text);
        }
        if (generated.Count > 0)
            Edit(type, n => InsertMembers(type, (TypeDeclarationSyntax)n, contracts.Id, generated));
    }

    // New members go first in the type's body, each under its marker.
    private SyntaxNode InsertMembers(TypeDeclarationSyntax original, TypeDeclarationSyntax type, string ruleId, List<(string Marker, string Declaration)> items)
    {
        var typeIndent = IndentOf(original);
        var indent = original.Members.Count > 0 ? IndentOf(original.Members[0]) : typeIndent + "    ";
        var source = new StringBuilder("class _").Append(_eol).Append('{').Append(_eol);
        foreach (var (marker, declaration) in items)
            source.Append(indent).Append("// ").Append(NukeMigrator.MarkerPrefix).Append('(').Append(ruleId).Append("): ").Append(marker).Append(_eol)
                .Append(indent).Append(declaration).Append(_eol).Append(_eol);
        var members = ((TypeDeclarationSyntax)SyntaxFactory.ParseCompilationUnit(source.Append('}').ToString(), options: (CSharpParseOptions)Tree.Options).Members[0])
            .Members.ToList();

        // A blank line between members is the next one's leading trivia; restore it between the last new member
        // and the first existing one.
        if (original.Members.Count > 0)
            members[^1] = members[^1].WithTrailingTrivia(members[^1].GetTrailingTrivia().Add(SyntaxFactory.EndOfLine(_eol)));

        // `class Build : NukeBuild, ICompile { }`: give the braces their own lines.
        if (!original.OpenBraceToken.TrailingTrivia.Any(t => t.IsKind(SyntaxKind.EndOfLineTrivia)))
        {
            type = type.WithOpenBraceToken(type.OpenBraceToken.WithTrailingTrivia(SyntaxFactory.EndOfLine(_eol)));
            if (original.Members.Count == 0 && !original.CloseBraceToken.LeadingTrivia.Any(t => t.IsKind(SyntaxKind.EndOfLineTrivia)))
                type = type.WithCloseBraceToken(type.CloseBraceToken.WithLeadingTrivia(SyntaxFactory.TriviaList(SyntaxFactory.Whitespace(typeIndent))));
        }
        return type.WithMembers(type.Members.InsertRange(0, members));
    }

    private string IndentOf(SyntaxNode node)
    {
        var line = Tree.GetText().Lines.GetLineFromPosition(node.SpanStart).ToString();
        return line[..(line.Length - line.TrimStart().Length)];
    }

    // ---------------------------------------------------------------- members the build declares

    private void ComponentDeclaration(MemberDeclarationSyntax member)
    {
        // A member named like an IHaz* member, of another type: nothing can be forwarded to it.
        if (_build.Components.Mismatch(member) is { } s && ComponentRule("component-contracts") is { } contracts)
            Mark(member, contracts.Id, Outcome.Manual,
                $"{contracts.Marker} This {s.Member} can't implement {s.Interface.Name}.{s.Member}, which is a {s.Data.Type}. "
                + $"Add `{s.Data.Type} {s.Interface.Name}.{s.Member} => ...;` to the build class (NUKE's default: {s.Data.Was}).");

        if (ComponentHook(member) is { } text && ComponentMembersRule is { } members)
        {
            Mark(member, members.Id, Outcome.Manual, text);
            return;
        }

        if (_build.Components.Migrating
            && member is PropertyDeclarationSyntax { Parent: ClassDeclarationSyntax owner } p && ComponentSyntax.IsTarget(p.Type)
            && ComponentRule("component-target-override") is { } rule)
        {
            var name = p.Identifier.Text;
            var overridden = p.ExplicitInterfaceSpecifier is { } e
                ? Components.Interface(ComponentSyntax.SimpleName(e.Name) ?? "") is { } i && i.Target == name
                : p.Modifiers.Any(SyntaxKind.PublicKeyword) && !p.Modifiers.Any(SyntaxKind.StaticKeyword)
                  && _build.Components.Implemented(owner.Identifier.Text).Any(n => Components.Interface(n)?.Target == name);
            if (!overridden || p.AttributeLists.SelectMany(l => l.Attributes).Any(a => Syntax.AttributeName(a) == "OverridesComponent")) return;
            // `Target IPack.Pack` beside a member of the class's own called Pack: there is no name to give it.
            if (p.ExplicitInterfaceSpecifier is not null && _build.Components.Declares(owner.Identifier.Text, name, p))
            {
                Mark(p, rule.Id, Outcome.Manual, $"{rule.Marker} This class has another member named {name}, so the override can't take that name: merge the two.");
                return;
            }
            Edit(p, n => ComponentSyntax.AsClassOverride((PropertyDeclarationSyntax)n));
            Mark(p, rule.Id, Outcome.Assisted, rule.Marker!);
        }
    }

    /// <summary>
    /// The marker for a member that implemented a NUKE component member Tamp's interface doesn't have: an explicit
    /// <c>T I.X</c>, or a public <c>X</c> on a class that implements I. Null when the member isn't one.
    /// </summary>
    private string? ComponentHook(MemberDeclarationSyntax member)
    {
        if (!_build.Components.Active) return null;
        var (name, explicitInterface, modifiers) = member switch
        {
            PropertyDeclarationSyntax p => (p.Identifier.Text, p.ExplicitInterfaceSpecifier, p.Modifiers),
            MethodDeclarationSyntax m => (m.Identifier.Text, m.ExplicitInterfaceSpecifier, m.Modifiers),
            _ => (null, null, default),
        };
        if (name is null) return null;

        if (explicitInterface is not null)
        {
            var named = ComponentSyntax.SimpleName(explicitInterface.Name) ?? "";
            if (Components.Interface(named) is { } shipped)
                return shipped.Members.Contains(name) ? null : MemberText(shipped, name);
            return Components.UnshippedInterface(named) is { } unshipped && unshipped.Hooks.TryGetValue(name, out var hook)
                ? UnshippedHookText(unshipped, name, hook)
                : null;
        }

        // Implicitly: only a public instance member implements an interface member.
        if (member.Parent is not ClassDeclarationSyntax owner
            || !modifiers.Any(SyntaxKind.PublicKeyword) || modifiers.Any(SyntaxKind.StaticKeyword))
            return null;
        foreach (var implemented in _build.Components.Implemented(owner.Identifier.Text))
        {
            if (Components.Interface(implemented) is { } shipped && shipped.Hooks.ContainsKey(name))
                return MemberText(shipped, name);
            if (Components.UnshippedInterface(implemented) is { } unshipped && unshipped.Hooks.TryGetValue(name, out var hook))
                return UnshippedHookText(unshipped, name, hook);
        }
        return null;
    }

    // `Configure<DotNetBuildSettings> CompileSettings`: the component's hook, not a delegate of the build's own,
    // so boilerplate.configure-delegate's "inline it into the DotNet.X call" doesn't apply.
    private bool IsComponentHookType(GenericNameSyntax g) =>
        g.Parent is PropertyDeclarationSyntax p && p.Type == g && ComponentMembersRule is not null && ComponentHook(p) is not null;

    // ---------------------------------------------------------------- members the build reaches

    // `From<I>().X`, `((I)this).X`, `(this as I).X`, `(this as I)?.X`.
    private void ComponentAccess(SyntaxNode site, ExpressionSyntax receiver, string member)
    {
        if (ComponentMembersRule is not { } rule) return;
        var type = receiver switch
        {
            InvocationExpressionSyntax { ArgumentList.Arguments.Count: 0 } inv => inv.Expression switch
            {
                GenericNameSyntax { Identifier.Text: "From", TypeArgumentList.Arguments: [var t] } => t,
                MemberAccessExpressionSyntax { Name: GenericNameSyntax { Identifier.Text: "From", TypeArgumentList.Arguments: [var t] } } => t,
                _ => null,
            },
            ParenthesizedExpressionSyntax { Expression: CastExpressionSyntax cast } => cast.Type,
            ParenthesizedExpressionSyntax { Expression: BinaryExpressionSyntax asCast } when asCast.IsKind(SyntaxKind.AsExpression) => asCast.Right as TypeSyntax,
            _ => null,
        };
        if (type is null || Components.Interface(ComponentSyntax.SimpleName(type) ?? "") is not { } named) return;

        var tamp = Components.TampClosure(named.Name);
        if (tamp.Any(n => Components.Interface(n)!.Members.Contains(member))) return;

        // The member is another NUKE interface's: a hook, or a member of an interface Tamp's doesn't inherit.
        foreach (var inherited in Components.NukeClosure(named.Name).Select(Components.Interface).OfType<ComponentInterface>())
        {
            if (inherited.Hooks.ContainsKey(member))
            {
                Mark(site, rule.Id, Outcome.Manual, MemberText(inherited, member));
                return;
            }
            if (inherited.Members.Contains(member))
            {
                Mark(site, rule.Id, Outcome.Manual,
                    $"NUKE's {named.Name} inherits {inherited.Name} and Tamp's doesn't, so {member} isn't reachable through {named.Name}: write (({inherited.Name})this).{member}.");
                return;
            }
        }
        // Not a member the mapping knows from either side. System.Object's are nobody's to flag.
        if (member is "ToString" or "GetHashCode" or "Equals" or "GetType") return;
        Mark(site, rule.Id, Outcome.Manual,
            $"{named.Name}.{member} isn't a member of Tamp's {named.Name}, which declares {Declares(named)}. "
            + "If it was one of NUKE's, it has no Tamp counterpart; if it is an extension method of the build's own, nothing changes.");
    }

    private static string Declares(ComponentInterface i) => string.Join(" and ", i.Members.Select(m => m == i.Plan ? m + "()" : m));

    private string MemberText(ComponentInterface i, string member)
    {
        var text = $"NUKE's {i.Name}.{member} has no Tamp member: Tamp's {i.Name} declares {Declares(i)}.";
        if (!i.Hooks.TryGetValue(member, out var hook)) return text;
        var advice = hook.Advice ?? (i.Plan is null ? null :
            $"To keep it, implement `CommandPlan {i.Name}.{i.Plan}()` on the build class and return {i.Call}(s => ...) with those settings; "
            + $"that replaces {i.To}'s plan, so restate what it sets ({i.Sets}).");
        return $"{text} {hook.Was}" + (advice is null ? "" : " " + advice);
    }

    private static string UnshippedHookText(UnshippedComponent u, string member, UnshippedHook hook) =>
        $"NUKE's {u.Name}.{member} configured {u.Name}'s {hook.Target} target, and Tamp.Components doesn't ship {u.Name}. "
        + $"Write {hook.Target} on the build class and put these settings in {hook.Call}.";

    // ---------------------------------------------------------------- usings and packages

    // The bodies using sits under the components using it goes with; ComponentUsings covers a file with neither.
    private UsingDirectiveSyntax? ComponentBodiesUsing() => _componentBodies
        ? SyntaxFactory.ParseCompilationUnit($"using {Components.BodiesNamespaceFor(BodiesMajor)};{_eol}").Usings[0]
        : null;

    private void ComponentUsings(SortedSet<string> add)
    {
        if (!_componentBodies) return;
        add.Add(Components.Namespace);
        add.Add(Components.BodiesNamespaceFor(BodiesMajor));
        Packages.Add(Components.Package);
        Packages.Add(Components.BodiesPackageFor(BodiesMajor));
    }
}

/// <summary>
/// What the build's types implement from <c>Nuke.Components</c>, gathered before any file is rewritten: a partial
/// class spans files, and a component reaches a class through its base class or an interface of the build's own.
/// </summary>
internal sealed class ComponentIndex
{
    private readonly ComponentMapping _components;
    private readonly Dictionary<string, BuildType> _types = new(StringComparer.Ordinal);
    private readonly Dictionary<TypeDeclarationSyntax, ClassPlan> _plans = [];
    private readonly Dictionary<MemberDeclarationSyntax, Supply> _mismatches = [];

    private ComponentIndex(ComponentMapping components) => _components = components;

    /// <summary>
    /// The component names in the build are NUKE's: it imports <c>Nuke.Components</c>, or an earlier run left a
    /// components marker in it. A build that was never NUKE's, or whose markers are all resolved, is left alone.
    /// </summary>
    public bool Active { get; private init; }

    /// <summary>
    /// The build still imports <c>Nuke.Components</c>, so its base lists are rewritten and its <c>IHaz*</c> members
    /// generated. On a later run only the marking is repeated (to the same text, so nothing is added).
    /// </summary>
    public bool Migrating { get; private init; }

    public static ComponentIndex Create(MigrationMapping mapping, IEnumerable<SyntaxTree> trees)
    {
        var ns = mapping.Rules.FirstOrDefault(r => r.Handler == "components-namespace")?.Namespace;
        var roots = trees.Select(t => t.GetRoot()).ToList();
        var known = ns is not null && mapping.Components.Interfaces.Count > 0;
        var migrating = known && roots.SelectMany(r => r.DescendantNodes().OfType<UsingDirectiveSyntax>())
            .Any(u => u.Name?.ToString() is { } name && (name == ns || name.StartsWith(ns + ".", StringComparison.Ordinal)));
        var markers = mapping.Rules.Where(r => r.Category == "components")
            .Select(r => $"{NukeMigrator.MarkerPrefix}({r.Id})").ToList();
        var index = new ComponentIndex(mapping.Components)
        {
            Migrating = migrating,
            Active = migrating || (known && roots.SelectMany(r => r.DescendantTrivia())
                .Where(t => t.IsKind(SyntaxKind.SingleLineCommentTrivia))
                .Select(t => t.ToString())
                .Any(c => markers.Any(m => c.Contains(m, StringComparison.Ordinal)))),
        };
        if (!index.Active) return index;

        foreach (var type in roots.SelectMany(r => r.DescendantNodes().OfType<TypeDeclarationSyntax>()))
        {
            if (!index._types.TryGetValue(type.Identifier.Text, out var facts))
                index._types[type.Identifier.Text] = facts = new BuildType(type is InterfaceDeclarationSyntax, mapping.Components);
            facts.Parts.Add(type);
        }
        if (!index.Migrating) return index;
        foreach (var (name, facts) in index._types.Where(t => !t.Value.IsInterface))
            index.PlanClass(name, facts);
        return index;
    }

    /// <summary>
    /// Every <c>Nuke.Components</c> interface the type implements, shipped or not: its base list, NUKE's interface
    /// inheritance, and the build's own base classes and interfaces.
    /// </summary>
    public IReadOnlyList<string> Implemented(string type) => Implemented(type, includeBaseClasses: true, []);

    /// <summary>The type, in any of its parts, declares a member of that name other than <paramref name="except"/>.</summary>
    public bool Declares(string type, string member, MemberDeclarationSyntax except) =>
        _types.TryGetValue(type, out var facts) && facts.Parts.SelectMany(p => p.Members).Any(m => m != except && m switch
        {
            PropertyDeclarationSyntax p => p.ExplicitInterfaceSpecifier is null && p.Identifier.Text == member,
            MethodDeclarationSyntax method => method.ExplicitInterfaceSpecifier is null && method.Identifier.Text == member,
            FieldDeclarationSyntax f => f.Declaration.Variables.Any(v => v.Identifier.Text == member),
            _ => false,
        });

    /// <summary>What to add to this declaration: set on the part of a class that first lists a component.</summary>
    public ClassPlan? Plan(TypeDeclarationSyntax part) => _plans.GetValueOrDefault(part);

    /// <summary>Set when the member is named like an <c>IHaz*</c> member its class must supply, but has another type.</summary>
    public Supply? Mismatch(MemberDeclarationSyntax member) => _mismatches.GetValueOrDefault(member);

    private List<string> Implemented(string type, bool includeBaseClasses, HashSet<string> visiting)
    {
        var result = new List<string>();
        if (!_types.TryGetValue(type, out var facts) || !visiting.Add(type)) return result;
        foreach (var b in facts.Bases)
        {
            var names = _components.Interface(b) is not null || _components.UnshippedInterface(b) is not null
                ? _components.NukeClosure(b)
                : _types.TryGetValue(b, out var declared) && (declared.IsInterface || includeBaseClasses)
                    ? Implemented(b, includeBaseClasses: true, visiting)
                    : [];
            result.AddRange(names.Where(n => !result.Contains(n)));
        }
        visiting.Remove(type);
        return result;
    }

    // What the type implements in Tamp once its base list is rewritten: the Tamp closure of each shipped entry.
    private List<string> ImplementedInTamp(string type, HashSet<string> visiting)
    {
        var result = new List<string>();
        if (!_types.TryGetValue(type, out var facts) || !visiting.Add(type)) return result;
        foreach (var b in facts.Bases)
        {
            var names = _components.Interface(b) is not null ? _components.TampClosure(b)
                : _types.TryGetValue(b, out var declared) && declared.IsInterface ? ImplementedInTamp(b, visiting)
                : [];
            result.AddRange(names.Where(n => !result.Contains(n)));
        }
        visiting.Remove(type);
        return result;
    }

    private void PlanClass(string name, BuildType facts)
    {
        // A base class of the build's own supplies what it implements itself.
        var inherited = facts.Bases
            .Where(b => _types.TryGetValue(b, out var t) && !t.IsInterface)
            .SelectMany(b => Implemented(b))
            .ToHashSet(StringComparer.Ordinal);
        var implemented = Implemented(name, includeBaseClasses: false, []);
        var required = _components.Interfaces.Where(i => implemented.Contains(i.Name) && !inherited.Contains(i.Name)).ToList();
        if (required.Count == 0) return;
        var home = facts.Parts.FirstOrDefault(p => p.BaseList is not null && p.BaseList.Types.Any(b =>
            ComponentSyntax.SimpleName(b.Type) is { } n
            && (_components.Interface(n) is not null || _components.UnshippedInterface(n) is not null || (_types.TryGetValue(n, out var t) && t.IsInterface))));
        if (home is null) return;

        // Shipped interfaces the class reached only through NUKE's inheritance: ITest's IHazArtifacts, or
        // everything behind an unshipped IPublish. Add the ones no other added interface brings with it.
        var inTamp = ImplementedInTamp(name, []);
        var missing = required.Where(i => !inTamp.Contains(i.Name)).ToList();
        var appends = missing.Where(i => !missing.Any(o => o != i && _components.TampClosure(o.Name).Contains(i.Name))).ToList();

        var supplies = new List<Supply>();
        foreach (var i in required)
            foreach (var (member, data) in i.Supply)
                if (Supplied(facts, i, member, data) is { } supply) supplies.Add(supply);
        foreach (var s in supplies.Where(s => s.Existing is not null && !s.TypeMatches))
            _mismatches[s.Existing!] = s;

        _plans[home] = new ClassPlan(appends, appends.Count == 0 ? "" : AppendReason(facts, appends), supplies);
    }

    private string AppendReason(BuildType facts, List<ComponentInterface> appends)
    {
        var reasons = new List<string>();
        foreach (var b in facts.Bases)
        {
            var brought = appends.Where(a => _components.NukeClosure(b).Skip(1).Contains(a.Name)
                || (_types.TryGetValue(b, out var t) && t.IsInterface && Implemented(b).Contains(a.Name))).Select(a => a.Name).ToList();
            if (brought.Count == 0) continue;
            reasons.Add(_components.Interface(b) is not null
                ? $"NUKE's {b} inherits {string.Join(" and ", brought)} and Tamp's doesn't"
                : _components.UnshippedInterface(b) is not null
                    ? $"NUKE's {b} inherits {string.Join(" and ", brought)}, and Tamp.Components doesn't ship {b}"
                    : $"{b} brought in {string.Join(" and ", brought)}");
        }
        return string.Join("; ", reasons) + ". The class implemented them in NUKE, so it still does.";
    }

    // Null when the class already has a member that implements the interface member.
    private Supply? Supplied(BuildType facts, ComponentInterface i, string member, SuppliedMember data)
    {
        (MemberDeclarationSyntax Member, bool TypeMatches)? candidate = null;
        foreach (var m in Members(facts, []))
        {
            switch (m)
            {
                case PropertyDeclarationSyntax p when p.Identifier.Text == member:
                    var matches = ComponentSyntax.SimpleName(p.Type) == data.Type;
                    if (p.ExplicitInterfaceSpecifier is { } e)
                    {
                        if (ComponentSyntax.SimpleName(e.Name) == i.Name) return null;
                        continue;
                    }
                    if (matches && p.Modifiers.Any(SyntaxKind.PublicKeyword) && !p.Modifiers.Any(SyntaxKind.StaticKeyword)) return null;
                    candidate ??= (p, matches);
                    break;
                case FieldDeclarationSyntax f when f.Declaration.Variables.Any(v => v.Identifier.Text == member):
                    candidate ??= (f, ComponentSyntax.SimpleName(f.Declaration.Type) == data.Type);
                    break;
                case MethodDeclarationSyntax method when method.Identifier.Text == member && method.ExplicitInterfaceSpecifier is null:
                    candidate ??= (method, false);
                    break;
            }
        }
        return new Supply(i, member, data, candidate?.Member, candidate?.TypeMatches ?? false);
    }

    // The class's members and those of the build's own base classes.
    private IEnumerable<MemberDeclarationSyntax> Members(BuildType facts, HashSet<BuildType> visiting)
    {
        if (!visiting.Add(facts)) yield break;
        foreach (var m in facts.Parts.SelectMany(p => p.Members)) yield return m;
        foreach (var b in facts.Bases)
            if (_types.TryGetValue(b, out var t) && !t.IsInterface)
                foreach (var m in Members(t, visiting)) yield return m;
    }

    private sealed class BuildType(bool isInterface, ComponentMapping components)
    {
        public bool IsInterface { get; } = isInterface;
        public List<TypeDeclarationSyntax> Parts { get; } = [];

        // By NUKE name: on a build an earlier run rewrote, IDotNetCompile is what ICompile became.
        public IEnumerable<string> Bases => Parts.Where(p => p.BaseList is not null)
            .SelectMany(p => p.BaseList!.Types).Select(b => ComponentSyntax.SimpleName(b.Type)).OfType<string>()
            .Select(n => components.Interfaces.FirstOrDefault(i => i.HasBody && i.To == n)?.Name ?? n);
    }
}

/// <summary>What a class declaration gains: base-list entries, and the <c>IHaz*</c> members it must supply.</summary>
/// <param name="Appends">Shipped interfaces to add to the base list.</param>
/// <param name="AppendReason">Why, as a sentence.</param>
/// <param name="Supplies">The <c>IHaz*</c> members the class doesn't implement yet.</param>
internal sealed record ClassPlan(IReadOnlyList<ComponentInterface> Appends, string AppendReason, IReadOnlyList<Supply> Supplies);

/// <summary>An abstract <c>IHaz*</c> member a class must supply.</summary>
/// <param name="Interface">The interface that declares it.</param>
/// <param name="Member">Its name.</param>
/// <param name="Data">Its mapping entry: the type, the declaration to generate, NUKE's default.</param>
/// <param name="Existing">The class's own member of that name, which can't implement the interface member; null when it has none.</param>
/// <param name="TypeMatches">The existing member has the interface member's type, so an explicit implementation can forward to it.</param>
internal sealed record Supply(ComponentInterface Interface, string Member, SuppliedMember Data, MemberDeclarationSyntax? Existing, bool TypeMatches);

/// <summary>Syntactic helpers for the components handlers.</summary>
internal static class ComponentSyntax
{
    /// <summary>The rightmost simple name of a type: <c>ICompile</c> in <c>Nuke.Components.ICompile</c>.</summary>
    public static string? SimpleName(TypeSyntax type) => type switch
    {
        QualifiedNameSyntax q => q.Right.Identifier.Text,
        AliasQualifiedNameSyntax a => a.Name.Identifier.Text,
        SimpleNameSyntax s => s.Identifier.Text,
        NullableTypeSyntax n => SimpleName(n.ElementType),
        _ => null,
    };

    public static bool IsTarget(TypeSyntax type) => type is IdentifierNameSyntax { Identifier.Text: "Target" };

    /// <summary><c>A, B</c> → <c>A, B, C</c>, keeping whatever followed <c>B</c> (the line break before the body) after <c>C</c>.</summary>
    public static BaseListSyntax AppendBases(BaseListSyntax list, IEnumerable<string> names)
    {
        var types = list.Types;
        var trailing = types[^1].GetTrailingTrivia();
        types = types.Replace(types[^1], types[^1].WithoutTrailingTrivia());
        foreach (var name in names)
            types = types.Add(SyntaxFactory.SimpleBaseType(SyntaxFactory.IdentifierName(name)).WithLeadingTrivia(SyntaxFactory.Space));
        return list.WithTypes(types.Replace(types[^1], types[^1].WithTrailingTrivia(trailing)));
    }

    /// <summary><c>Target IPack.Pack =&gt; …</c> or <c>public Target Pack =&gt; …</c> → <c>[OverridesComponent] public Target Pack =&gt; …</c>.</summary>
    public static PropertyDeclarationSyntax AsClassOverride(PropertyDeclarationSyntax property)
    {
        var leading = property.GetLeadingTrivia();
        property = property.WithoutLeadingTrivia();
        if (property.ExplicitInterfaceSpecifier is not null)
            property = property.WithExplicitInterfaceSpecifier(null);
        if (!property.Modifiers.Any(SyntaxKind.PublicKeyword))
            property = property.WithModifiers(property.Modifiers.Insert(0, SyntaxFactory.Token(SyntaxKind.PublicKeyword).WithTrailingTrivia(SyntaxFactory.Space)));
        var attribute = SyntaxFactory.AttributeList(SyntaxFactory.SingletonSeparatedList(
            SyntaxFactory.Attribute(SyntaxFactory.IdentifierName("OverridesComponent")))).WithTrailingTrivia(SyntaxFactory.Space);
        return property.WithAttributeLists(property.AttributeLists.Insert(0, attribute)).WithLeadingTrivia(leading);
    }
}
