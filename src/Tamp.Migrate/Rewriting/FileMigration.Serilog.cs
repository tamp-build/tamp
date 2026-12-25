using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tamp.Migrate.Mapping;
using Tamp.Migrate.Report;

namespace Tamp.Migrate.Rewriting;

// Serilog came with NUKE's package and doesn't come with Tamp's (#363). In a build that has no reference to it of its own, each name
// of Serilog's is a compiler error, and is marked. In one that has, everything compiles; but NUKE set `Log.Logger`, Tamp doesn't, and
// what is logged goes nowhere until the build sets it: that is one marker for the build (NukeMigrator.UnsetLogger).
internal sealed partial class FileMigration
{
    // A name of the package's as written: `Log` in `Log.Write(..)`, whose full name is Serilog.Log.Write. An alias is no error where it is used.
    private sealed record PackageName(SimpleNameSyntax Name, SyntaxNode Whole, string Full, string Shown, bool ByAlias);

    private void PackageNames()
    {
        if (_migrated) return;
        foreach (var rule in Rules("package_name"))
        {
            var found = NamesOf(rule).Where(n => !n.ByAlias && !IsRewrittenCall(n.Whole, rule)
                && !(n.Name.FirstAncestorOrSelf<AttributeSyntax>() is { Name: SimpleNameSyntax attribute } && attribute != n.Name && UnmappedAttribute(attribute) is not null)); // `[LogLevelPattern(LogEventLevel.Warning, ..)]`: the attribute's marker has it
            foreach (var at in found.GroupBy(n => Anchor(n.Name)))
                Mark(at.First().Name, rule.Id, Outcome.Manual, $"{string.Join(", ", at.Select(n => n.Shown).Distinct(StringComparer.Ordinal))}: {rule.Marker}");
        }
    }

    // `Log.Information(..)`: an invocation rule of the same package has the call.
    private bool IsRewrittenCall(SyntaxNode name, MappingRule rule) => name is MemberAccessExpressionSyntax { Parent: InvocationExpressionSyntax call } access && call.Expression == access
        && Rules("invocation").Any(r => r.Package == rule.Package && r.Names.Contains(access.Name.Identifier.Text) && Syntax.Receiver(call)?.ToString().Split('.')[^1] == r.Receiver);

    private IEnumerable<PackageName> NamesOf(MappingRule rule)
    {
        var package = rule.Package!;
        foreach (var name in Root.DescendantNodes(n => !IsWrittenOut(n) && n is not UsingDirectiveSyntax).OfType<SimpleNameSyntax>())
        {
            var text = name.Identifier.Text;
            var inFull = name.Parent is AliasQualifiedNameSyntax { Alias.Identifier.RawKind: (int)SyntaxKind.GlobalKeyword } global && global.Name == name ? global : null;
            if (!IsReference(name) || name.Parent is MemberBindingExpressionSyntax || (name.Parent is AliasQualifiedNameSyntax && inFull is null)
                || (name.Parent is MemberAccessExpressionSyntax { Name: var member } && member == name) || (name.Parent is QualifiedNameSyntax { Right: var right } && right == name)) continue;

            // The whole of `Serilog.Events.LogEventLevel.Warning`, from its first name.
            SyntaxNode whole = inFull ?? (SyntaxNode)name;
            var rest = "";
            while (true)
            {
                var next = whole.Parent switch
                {
                    MemberAccessExpressionSyntax access when access.Expression == whole => access.Name,
                    QualifiedNameSyntax qualified when qualified.Left == whole => qualified.Right,
                    _ => null,
                };
                if (next is null) break;
                rest += "." + next.Identifier.Text;
                whole = whole.Parent!;
            }

            if (inFull is null && _aliasTargets.TryGetValue(text, out var target))
            {
                if (target == package || target.StartsWith(package + ".", StringComparison.Ordinal)) yield return new(name, whole, target + rest, text, ByAlias: true);
                continue;
            }
            if (inFull is null && (IsTheBuilds(name) || Typed.GetSymbolInfo(name).Symbol is not null)) continue;
            if (text == package)
            {
                if (rest.Length > 0 && !_build.DeclaredNamespaces.Any(n => n.Split('.')[0] == package)) yield return new(name, whole, text + rest, text, ByAlias: false);
                continue;
            }
            var type = name.Parent is AttributeSyntax && !text.EndsWith("Attribute", StringComparison.Ordinal) ? text + "Attribute" : text;
            if (IsATypesPlace(name) && rule.Names.FirstOrDefault(n => n.EndsWith("." + type, StringComparison.Ordinal) && _imports.Contains(n[..^(type.Length + 1)])) is { } full)
            {
                yield return new(name, whole, full + rest, name.Parent is AttributeSyntax ? $"[{name}]" : name.Parent is MemberAccessExpressionSyntax of ? $"{text}.{of.Name.Identifier.Text}" : text, ByAlias: false);
            }
            // `Write(..)` under `using static Serilog.Log`.
            else if (name.Parent is not AttributeSyntax && rule.Members.FirstOrDefault(m => m.EndsWith("." + text, StringComparison.Ordinal) && _usings.Any(u => u.Static && u.Name == m[..^(text.Length + 1)])) is { } imported)
            {
                yield return new(name, whole, imported + rest, name.Parent is MemberAccessExpressionSyntax of ? $"{text}.{of.Name.Identifier.Text}" : text, ByAlias: false);
            }
        }
    }

    // Where a bare name can be a type's: not a value that is passed or read.
    private static bool IsATypesPlace(SimpleNameSyntax name) => SyntaxFacts.IsInTypeOnlyContext(name)
        || name.Parent is AttributeSyntax or QualifiedNameSyntax or MemberAccessExpressionSyntax or ConstantPatternSyntax or BinaryExpressionSyntax { RawKind: (int)SyntaxKind.IsExpression or (int)SyntaxKind.AsExpression }
            or ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: "nameof" } } };

    /// <summary>The file logs through the package's static logger, by any of its names.</summary>
    public bool UsesLogger(MappingRule names, string logger) => NamesOf(names).Any(n => IsOf(n.Full, logger));

    /// <summary>
    /// The file sets the logger to one of its own. A logger made from the one that is there (<c>Log.Logger = Log.ForContext(..)</c>)
    /// logs where that one does, which is nowhere.
    /// </summary>
    public bool SetsLogger(MappingRule names, string logger)
    {
        var found = NamesOf(names).Where(n => IsOf(n.Full, logger)).ToList();
        return found.Any(n => n.Full == logger + ".Logger" && n.Whole.Parent is AssignmentExpressionSyntax { RawKind: (int)SyntaxKind.SimpleAssignmentExpression } set && set.Left == n.Whole
            && !found.Exists(from => set.Right.Span.Contains(from.Name.Span)));
    }

    private static bool IsOf(string name, string logger) => name == logger || name.StartsWith(logger + ".", StringComparison.Ordinal);

    // ---------------------------------------------------------------- an own Configuration beside Tamp's

    // `Configuration` that the build declares in a namespace this file imports. `using Tamp;` is written where a using of NUKE's is, and
    // with both imported in the same place the name is ambiguous (CS0104).
    private void AmbiguousTypes()
    {
        if (_migrated) return;
        foreach (var rule in Rules("ambiguous_type"))
        {
            var uses = Root.DescendantNodes(n => !IsWrittenOut(n) && n is not UsingDirectiveSyntax).OfType<IdentifierNameSyntax>()
                .Where(id => rule.Names.Contains(id.Identifier.Text) && id.Parent is not (AliasQualifiedNameSyntax or QualifiedNameSyntax) && !(id.Parent is MemberAccessExpressionSyntax { Name: var member } && member == id))
                .Select(id => (Id: id, Type: Typed.GetSymbolInfo(id).Symbol as INamedTypeSymbol)).Where(u => u.Type is not null && IsAmbiguous(u.Id, u.Type));
            foreach (var at in uses.GroupBy(u => Anchor(u.Id)))
                Mark(at.First().Id, rule.Id, Outcome.Manual, $"{at.First().Id.Identifier.Text}: {rule.Marker!.Replace("{type}", at.First().Type!.ToDisplayString(), StringComparison.Ordinal)}");
        }
    }

    private bool IsAmbiguous(IdentifierNameSyntax id, INamedTypeSymbol type)
    {
        if (type is not { ContainingType: null, ContainingNamespace: { IsGlobalNamespace: false } declared } || type.Name != id.Identifier.Text || Typed.GetAliasInfo(id) is not null || _aliasTargets.ContainsKey(type.Name) || _build.OwnAttributes.IsTemplateConfiguration(type)) return false;
        var ns = declared.ToDisplayString();
        foreach (var scope in id.Ancestors())
        {
            if (scope is BaseNamespaceDeclarationSyntax around && Typed.GetDeclaredSymbol(around) is INamespaceSymbol at)
            {
                for (var outer = at; outer is { IsGlobalNamespace: false }; outer = outer.ContainingNamespace)
                    if (SymbolEqualityComparer.Default.Equals(outer, declared)) return false; // written in its namespace, that is nearer
            }
            if (scope is not (BaseNamespaceDeclarationSyntax or CompilationUnitSyntax)) continue;
            var imports = Syntax.UsingsOf(scope).Where(u => u.Alias is null && u.StaticKeyword == default && u.Name is not null).Select(u => Syntax.WithoutGlobal(u.Name!.ToString()))
                .Concat(scope is CompilationUnitSyntax ? _build.GlobalUsings.Where(u => u is { Alias: null, Static: false }).Select(u => u.Name) : []).ToList();
            if (imports.Contains(ns)) return imports.Exists(i => _mapping.Namespaces.GetValueOrDefault(i) == "Tamp");
            if (imports.Exists(i => _mapping.Namespaces.GetValueOrDefault(i) == "Tamp")) return false; // Tamp's is nearer
        }
        return false;
    }
}
