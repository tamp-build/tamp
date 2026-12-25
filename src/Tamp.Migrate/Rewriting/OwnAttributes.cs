using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tamp.Migrate.Mapping;

namespace Tamp.Migrate.Rewriting;

/// <summary>
/// The attributes a build declares that extend one of NUKE's that inject a value: <c>class FeedAttribute : ParameterAttribute</c>
/// (#346). NUKE finds a member by the base class of its attribute and reads name, description and value through the attribute, so
/// such a class can change any of them. Tamp's attributes are sealed. One that changes nothing is written out as NUKE's where it
/// is used (<see cref="Inline"/>), and goes the way of any other from there; every other one is marked.
/// <para>So is one that extends another attribute of NUKE's, a CI generator or a build extension, and a class that is part of a
/// generated pipeline file (#352). Tamp has nothing in place of those.</para>
/// <para>And so is a tool wrapper: a class that extends <c>ToolTasks</c>, its settings classes, and the extension methods that
/// set those (#356). A wrapper for Tamp is written another way.</para>
/// <para>And a class that extends <c>Enumeration</c> (#360), but for the Configuration of NUKE's template, which Tamp has.</para>
/// </summary>
internal sealed class OwnAttributes
{
    private const string Suffix = "Attribute";

    // They say how the class may be used, or something to an IDE, and nothing to NUKE.
    private static readonly HashSet<string> WithoutEffect = new(StringComparer.Ordinal) { "AttributeUsage", "UsedImplicitly", "MeansImplicitUse", "PublicAPI" };

    private const string ToolNamespace = "Nuke.Common.Tools.";

    private readonly BuildIndex _build;
    private readonly MigrationMapping _mapping;
    private readonly Dictionary<string, MappingRule> _rules;
    private readonly MappingRule? _wrapper;
    private readonly Dictionary<ISymbol, string> _classes = new(SymbolEqualityComparer.Default);
    private readonly HashSet<ISymbol> _templates = new(SymbolEqualityComparer.Default);

    public OwnAttributes(MigrationMapping mapping, BuildIndex build)
    {
        _build = build;
        _mapping = mapping;
        _wrapper = mapping.Rules.FirstOrDefault(r => r is { MatchKind: "own_attribute", Extensions.Count: > 0 });
        _rules = mapping.Rules.Where(r => r.MatchKind == "own_attribute").SelectMany(r => r.Names, (r, n) => (r, n)).ToDictionary(x => x.n, x => x.r, StringComparer.Ordinal);
        if (!_rules.Keys.Any(n => build.Identifiers.Contains(n[(n.LastIndexOf('.') + 1)..])) && !build.Identifiers.Any(IsNamedLikeAToolClass)) return;
        foreach (var tree in build.Declarations.SyntaxTrees)
        {
            foreach (var cls in tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>().Where(c => c.BaseList is not null))
            {
                if (build.Typed.GetSemanticModel(tree).GetDeclaredSymbol(cls) is not { } symbol || _classes.ContainsKey(symbol) || NukeBase(symbol) is not { } nuke) continue;
                if (Syntax.HasTemplateConfigurationsShape(cls) && symbol.BaseType is { TypeKind: TypeKind.Error }) _templates.Add(symbol);
                else _classes[symbol] = nuke;
            }
        }
    }

    public bool Any => _classes.Count > 0;

    /// <summary>
    /// The class of the <c>nuke :setup</c> template, which Tamp's own Configuration takes the place of. It has the template's shape, and
    /// its base is NUKE's <c>Enumeration</c>: the build declares no such type there, and the name is NUKE's in full or by an import.
    /// </summary>
    public bool IsTemplateConfiguration(ITypeSymbol? type) => type is not null && _templates.Contains(type);

    /// <summary>The full name of NUKE's class that the class extends, itself or through others of the build's; null for any other type.</summary>
    public string? BaseOf(ITypeSymbol? type) => type is null ? null : _classes.GetValueOrDefault(type.OriginalDefinition);

    /// <summary>The rule for that class of NUKE's; null for a type that extends none.</summary>
    public MappingRule? RuleOf(ITypeSymbol? type) => BaseOf(type) is { } nuke ? RuleFor(nuke) : null;

    /// <summary>The rule for what a tool wrapper is made of.</summary>
    public MappingRule? Wrapper => _wrapper;

    /// <summary>A tool wrapper of the build's own, or one of its settings classes.</summary>
    public bool IsWrapper(ITypeSymbol? type) => _wrapper is not null && RuleOf(type) == _wrapper;

    /// <summary>
    /// The settings classes that a static class is there to set: each extension method in it is for one, <c>this AcmeSettings s</c>
    /// or <c>this T s</c> where T is one. Empty for any other class.
    /// </summary>
    public IReadOnlyList<string> SetBy(ClassDeclarationSyntax cls)
    {
        if (!Any || !cls.Modifiers.Any(SyntaxKind.StaticKeyword)) return [];
        var model = _build.Typed.GetSemanticModel(cls.SyntaxTree);
        var set = cls.Members.OfType<MethodDeclarationSyntax>().Select(m => model.GetDeclaredSymbol(m)).OfType<IMethodSymbol>().Where(m => m.IsExtensionMethod)
            .Select(m => m.Parameters[0].Type).Select(t => t is ITypeParameterSymbol of ? of.ConstraintTypes.FirstOrDefault(IsWrapper) : IsWrapper(t) ? t : null).ToList();
        return set.Contains(null) ? [] : set.Select(t => t!.Name).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>The expression is a value that the build declares as NUKE's delegate <c>Tool</c>: a member, a local or a parameter.</summary>
    public bool IsNukesTool(ExpressionSyntax expression)
    {
        var bound = _build.Typed.GetSemanticModel(expression.SyntaxTree).GetSymbolInfo(expression);
        return (bound.Symbol ?? bound.CandidateSymbols.FirstOrDefault())?.DeclaringSyntaxReferences.Select(r => r.GetSyntax()).Any(d => d switch
        {
            PropertyDeclarationSyntax p => IsTool(p.Type),
            ParameterSyntax p => IsTool(p.Type),
            VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax v } => IsTool(v.Type),
            _ => false,
        }) == true;
    }

    private bool IsTool(TypeSyntax? type)
    {
        const string ns = "Nuke.Common.Tooling";
        var name = type is NullableTypeSyntax nullable ? nullable.ElementType : type;
        return name is not null && _build.Typed.GetSemanticModel(name.SyntaxTree).GetTypeInfo(name).Type is null or { TypeKind: TypeKind.Error }
            && (Syntax.WithoutGlobal(name!.ToString()) == ns + ".Tool" || (name is IdentifierNameSyntax { Identifier.Text: "Tool" } && UsingsAt(name).Any(u => u is { Alias: null, Static: false } && u.Name == ns)));
    }

    // Listed in a rule, or a class of one of NUKE's tools: DockerTasks and DockerRunSettings of Nuke.Common.Tools.Docker.
    private MappingRule? RuleFor(string name)
    {
        if (_rules.TryGetValue(name, out var rule)) return rule;
        if (!name.StartsWith(ToolNamespace, StringComparison.Ordinal) || !IsNamedLikeAToolClass(name)) return null;
        var (ns, type) = (name[..name.LastIndexOf('.')], name[(name.LastIndexOf('.') + 1)..]);
        var tool = ns[(ns.LastIndexOf('.') + 1)..];
        return _mapping.IsNukeNamespace(ns) && (type.EndsWith("Tasks", StringComparison.Ordinal) ? type == tool + "Tasks" : type.StartsWith(tool, StringComparison.Ordinal)) ? _wrapper : null;
    }

    private static bool IsNamedLikeAToolClass(string name) => name.EndsWith("Tasks", StringComparison.Ordinal) || name.EndsWith("Settings", StringComparison.Ordinal)
        || name.EndsWith("SettingsBase", StringComparison.Ordinal) || name.EndsWith("OptionsBase", StringComparison.Ordinal);

    // A name that only another major of NUKE has is somebody else's: `Options` in a NUKE 8 build.
    private bool IsNukes(string name) => RuleFor(name) is not null
        && (_build.NukeMajor is not { } major || !_mapping.NukeNameMajors.TryGetValue(name, out var majors) || majors.Contains(major));

    /// <summary>The type an attribute names, as C# binds it with .NET referenced and NUKE not.</summary>
    public ITypeSymbol? TypeOf(AttributeSyntax attribute)
    {
        if (!Any) return null;
        var model = _build.Typed.GetSemanticModel(attribute.SyntaxTree);
        var symbol = model.GetSymbolInfo(attribute);
        return (symbol.Symbol ?? symbol.CandidateSymbols.FirstOrDefault())?.ContainingType ?? model.GetTypeInfo(attribute).Type;
    }

    private string? NukeBase(INamedTypeSymbol type)
    {
        for (var at = type; at is not null; at = at.BaseType)
        {
            if (at.BaseType is not { TypeKind: TypeKind.Error }) continue;
            return at.DeclaringSyntaxReferences.Select(r => r.GetSyntax()).OfType<ClassDeclarationSyntax>()
                .Select(c => c.BaseList?.Types.FirstOrDefault()?.Type).OfType<TypeSyntax>().Select(NukeName).FirstOrDefault(n => n is not null);
        }
        return null;
    }

    // The base as the rule has it: written in full, through an alias, or by its name where the namespace is imported.
    private string? NukeName(TypeSyntax type)
    {
        // `RequiresAttribute<DockerTasks>` is listed as RequiresAttribute.
        var written = type.ToString();
        if ((type is QualifiedNameSyntax qualified ? qualified.Right : type) is GenericNameSyntax { TypeArgumentList: var arguments }) written = written[..^arguments.ToString().Length];
        var name = Syntax.WithoutGlobal(written).Replace("::", ".", StringComparison.Ordinal);
        var usings = UsingsAt(type).ToList();
        var first = name.Split('.')[0];
        if (usings.Find(u => u.Alias == first) is { } alias) name = alias.Name + name[first.Length..];
        return name.Contains('.', StringComparison.Ordinal)
            ? IsNukes(name) ? name : null
            : usings.Where(u => u is { Alias: null, Static: false }).Select(u => $"{u.Name}.{name}").FirstOrDefault(IsNukes);
    }

    private IEnumerable<GlobalUsing> UsingsAt(SyntaxNode node) => node.Ancestors().SelectMany(n => Syntax.UsingsOf(n)).Where(u => u.Name is not null)
        .Select(u => new GlobalUsing(Syntax.WithoutGlobal(u.Name!.ToString()), u.StaticKeyword != default, u.Alias?.Name.Identifier.Text)).Concat(_build.GlobalUsings);

    // ---------------------------------------------------------------- written out

    // A class that only passes on what it is given: its one constructor's parameters, and what the base's gets of them.
    private sealed record Forwarder(ClassDeclarationSyntax Class, INamedTypeSymbol Symbol, ParameterListSyntax? Parameters, ArgumentListSyntax? ToBase)
    {
        public string Name => Class.Identifier.Text;
        public string Short => Name.EndsWith(Suffix, StringComparison.Ordinal) && Name.Length > Suffix.Length ? Name[..^Suffix.Length] : Name;
    }

    /// <summary>
    /// Writes NUKE's attribute in place of each of the build's own that adds nothing to it. All or none of its uses: the class
    /// goes afterwards. Null when there is no such class.
    /// </summary>
    /// <returns>The trees of the build, in their order, and the names of the classes that nothing uses any more.</returns>
    public (List<SyntaxTree> Trees, HashSet<string> Classes)? Inline(MigrationMapping mapping, IReadOnlyList<SyntaxTree> trees)
    {
        if (!Any || _build.Migrated) return null;
        // What Tamp has under the same name, or a rule turns into what it has.
        var known = mapping.Rules.Where(r => r.MatchKind == "attribute" && (r.RewriteKind is not null || r.Arguments.Count > 0)).SelectMany(r => r.Names).ToHashSet(StringComparer.Ordinal);
        var candidates = trees.Where(t => !_build.Outside.Contains(t)).SelectMany(t => t.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>())
            .Select(c => Read(c, known)).OfType<Forwarder>().ToDictionary(f => f.Name, StringComparer.Ordinal);
        var roots = trees.Select(t => t.GetRoot()).ToList();
        var inactive = roots.SelectMany(r => r.DescendantTrivia()).Where(t => t.IsKind(SyntaxKind.DisabledTextTrivia))
            .SelectMany(t => SyntaxFactory.ParseTokens(t.ToString())).Select(t => t.ValueText).ToHashSet(StringComparer.Ordinal);
        var attributes = roots.SelectMany(r => r.DescendantNodes().OfType<AttributeSyntax>()).ToList();

        // One that can't go keeps what it extends, so again until every one that is left can.
        var written = new Dictionary<AttributeSyntax, AttributeSyntax>();
        while (candidates.Values.Where(f => inactive.Contains(f.Name) || inactive.Contains(f.Short) || !ExtendsNukesOr(candidates, f) || IsNamedElsewhere(f, roots, candidates)
            || !Uses(f, attributes, candidates, mapping, written)).Select(f => f.Name).ToList() is { Count: > 0 } staying)
        {
            staying.ForEach(name => candidates.Remove(name));
            written.Clear();
        }
        if (candidates.Count == 0) return null;

        return (trees.Select((t, i) => written.Keys.Any(a => a.SyntaxTree == t)
            ? CSharpSyntaxTree.ParseText(roots[i].ReplaceNodes(written.Keys.Where(a => a.SyntaxTree == t), (a, _) => written[a]).ToFullString(), (CSharpParseOptions)t.Options, t.FilePath)
            : t).ToList(), candidates.Keys.ToHashSet(StringComparer.Ordinal));
    }

    private Forwarder? Read(ClassDeclarationSyntax cls, HashSet<string> known)
    {
        if (_build.Typed.GetSemanticModel(cls.SyntaxTree).GetDeclaredSymbol(cls) is not { } symbol || BaseOf(symbol) is not { } nuke || !known.Contains(Simple(nuke))) return null;
        if (cls.Parent is not (CompilationUnitSyntax or BaseNamespaceDeclarationSyntax) || cls.Modifiers.Any(SyntaxKind.PartialKeyword) || cls.TypeParameterList is not null
            || cls.BaseList is not { Types: [var extended] } || !cls.AttributeLists.SelectMany(l => l.Attributes).All(a => WithoutEffect.Contains(Syntax.AttributeName(a)))) return null;
        // A comment of the build's isn't thrown away, and what a directive is around is something else in another configuration.
        if (cls.DescendantTrivia().Any(t => Syntax.IsContent(t) && !t.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia) && !t.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia))) return null;
        // By its name it is found again, and NUKE's own name has to be free.
        if (_build.Declarations.SyntaxTrees.SelectMany(t => t.GetRoot().DescendantNodes().OfType<BaseTypeDeclarationSyntax>()).Count(t => t.Identifier.Text == cls.Identifier.Text) != 1
            || _build.DeclaredTypes.Contains(Simple(nuke) + Suffix) || _build.DeclaredAttributes.Contains(Simple(nuke))) return null;

        var toBase = (extended as PrimaryConstructorBaseTypeSyntax)?.ArgumentList;
        return cls.Members switch
        {
            [] => new Forwarder(cls, symbol, cls.ParameterList, toBase),
            [ConstructorDeclarationSyntax { Body.Statements.Count: 0, ExpressionBody: null } only] when cls.ParameterList is null && !only.Modifiers.Any(SyntaxKind.StaticKeyword)
                && only.Initializer is null or { ThisOrBaseKeyword.RawKind: (int)SyntaxKind.BaseKeyword } => new Forwarder(cls, symbol, only.ParameterList, only.Initializer?.ArgumentList),
            _ => null,
        };
    }

    // Not through a class of the build's that stays: what that one changes would be lost.
    private static bool ExtendsNukesOr(Dictionary<string, Forwarder> candidates, Forwarder f) => f.Symbol.BaseType is { } extended
        && (extended.TypeKind == TypeKind.Error || (candidates.TryGetValue(extended.Name, out var other) && SymbolEqualityComparer.Default.Equals(other.Symbol, extended)));

    // `typeof(FeedAttribute)`, `GetCustomAttribute<FeedAttribute>()`: anything but its own declaration, a use, and a class that goes too.
    private static bool IsNamedElsewhere(Forwarder f, List<SyntaxNode> roots, Dictionary<string, Forwarder> candidates) => roots.SelectMany(r => r.DescendantTokens(descendIntoTrivia: true))
        .Where(t => t.IsKind(SyntaxKind.IdentifierToken) && t.ValueText == f.Name).Any(t => t.Parent switch
        {
            ClassDeclarationSyntax or ConstructorDeclarationSyntax => false,
            SimpleNameSyntax { Parent: AttributeSyntax } => false,
            SimpleNameSyntax { Parent: QualifiedNameSyntax { Parent: AttributeSyntax } q } n when q.Right == n => false,
            SimpleNameSyntax n when n.FirstAncestorOrSelf<BaseTypeSyntax>() is { Parent.Parent: ClassDeclarationSyntax extending } => !candidates.ContainsKey(extending.Identifier.Text),
            _ => true,
        });

    private bool Uses(Forwarder f, List<AttributeSyntax> attributes, Dictionary<string, Forwarder> candidates, MigrationMapping mapping, Dictionary<AttributeSyntax, AttributeSyntax> written)
    {
        var nuke = Simple(BaseOf(f.Symbol)!);
        foreach (var use in attributes.Where(a => Syntax.AttributeName(a) == f.Short))
        {
            if (TypeOf(use) is not { TypeKind: not TypeKind.Error } type) return false;
            if (!SymbolEqualityComparer.Default.Equals(type, f.Symbol)) continue;
            if (_build.Outside.Contains(use.SyntaxTree) || Syntax.HasInnerContent(use) || !IsNukesAt(use, nuke, f, mapping) || WrittenOut(use, f, nuke, candidates) is not { } instead) return false;
            written[use] = instead;
        }
        return true;
    }

    // `[Parameter]` in this place is NUKE's, and Tamp's afterwards.
    private bool IsNukesAt(AttributeSyntax use, string nuke, Forwarder f, MigrationMapping mapping)
    {
        var usings = UsingsAt(use).ToList();
        if (usings.Exists(u => u.Alias == nuke || u.Alias == nuke + Suffix)) return false;
        var imported = usings.Where(u => u is { Alias: null, Static: false }).Select(u => u.Name).ToList();
        // Where the class is, the name was NUKE's with these imported; another package can have one of the same name.
        var beside = UsingsAt(f.Class).Select(u => u.Name).ToHashSet(StringComparer.Ordinal);
        return imported.Exists(mapping.Namespaces.ContainsKey) && imported.TrueForAll(ns => mapping.IsNukeNamespace(ns) || beside.Contains(ns) || _build.DeclaredNamespaces.Contains(ns)
            || (ns.Split('.')[0] == "System" && !FrameworkTypes.Has(ns, nuke + Suffix)));
    }

    // The arguments go through each constructor on the way to NUKE's; the properties that are set are NUKE's own.
    private static AttributeSyntax? WrittenOut(AttributeSyntax use, Forwarder f, string nuke, Dictionary<string, Forwarder> candidates)
    {
        var name = SyntaxFactory.IdentifierName(nuke);
        var all = use.ArgumentList?.Arguments.ToList() ?? [];
        var given = all.Where(a => a.NameEquals is null).Select(a => (Name: a.NameColon?.Name.Identifier.Text, Text: a.Expression.ToString())).ToList();
        var constructed = false;
        for (var at = f; at is not null; at = candidates.GetValueOrDefault(ComponentSyntax.SimpleName(at.Class.BaseList!.Types[0].Type) ?? ""))
        {
            constructed |= at.Parameters is not null || at.ToBase is not null;
            if (Passed(at, given) is not { } passed) return null;
            given = passed;
        }
        if (!constructed) return use.WithName(name.WithTriviaFrom(use.Name));
        if (use.ToString().Contains('\n', StringComparison.Ordinal)) return null; // the lines after it stay where they are
        while (given is [.., (_, "null")]) given.RemoveAt(given.Count - 1);
        var text = string.Join(", ", given.Select(g => g.Text).Concat(all.Where(a => a.NameEquals is not null).Select(a => a.ToString())));
        return SyntaxFactory.Attribute(name, text.Length == 0 ? null : SyntaxFactory.ParseAttributeArgumentList($"({text})")).WithTriviaFrom(use);
    }

    private static List<(string? Name, string Text)>? Passed(Forwarder f, List<(string? Name, string Text)> given)
    {
        var parameters = f.Parameters?.Parameters.ToList() ?? [];
        if (given.Count > parameters.Count || parameters.Exists(p => p.Modifiers.Count > 0 || p.AttributeLists.Count > 0)) return null;
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < given.Count; i++) values[given[i].Name ?? parameters[i].Identifier.Text] = given[i].Text;
        foreach (var p in parameters.Where(p => !values.ContainsKey(p.Identifier.Text)))
        {
            if (p.Default?.Value is not LiteralExpressionSyntax value) return null;
            values[p.Identifier.Text] = value.ToString();
        }
        var passed = new List<(string? Name, string Text)>();
        foreach (var argument in f.ToBase?.Arguments ?? default)
        {
            if (argument.NameColon is not null || !argument.RefKindKeyword.IsKind(SyntaxKind.None)) return null;
            if (argument.Expression is LiteralExpressionSyntax literal) passed.Add((null, literal.ToString()));
            else if (argument.Expression is IdentifierNameSyntax id && values.TryGetValue(id.Identifier.Text, out var value)) passed.Add((null, value));
            else return null;
        }
        return passed;
    }

    /// <summary><c>Nuke.Common.ParameterAttribute</c>: <c>Parameter</c>.</summary>
    public static string Simple(string attribute)
    {
        var name = attribute[(attribute.LastIndexOf('.') + 1)..];
        return name.EndsWith(Suffix, StringComparison.Ordinal) ? name[..^Suffix.Length] : name;
    }
}
