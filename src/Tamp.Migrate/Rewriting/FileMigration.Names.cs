using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tamp.Migrate.Mapping;
using Tamp.Migrate.Report;

namespace Tamp.Migrate.Rewriting;

// Names written with their namespace (`Nuke.Common.IO.AbsolutePath`, `global::Nuke.Common.Parameter`, `NC.Solution` under
// `using NC = Nuke.Common;`). No using brings them, so the usings rewrite doesn't reach them.
internal sealed partial class FileMigration
{
    // NUKE's types that Tamp has under the same name and for the same use. Not every shared name is one: Tamp.Logger and
    // Tamp.LogLevel are other things than NUKE's.
    private static readonly HashSet<string> SameInTamp = new(StringComparer.Ordinal)
    {
        "AbsolutePath", "GitRepository", "GitRepositoryAttribute", "ITargetDefinition", "NuGetPackageAttribute", "ParameterAttribute",
        "SecretAttribute", "Solution", "SolutionAttribute", "Target", "Tool",
    };

    // What a qualifier names once an alias at its start is followed.
    private string Namespace(string written)
    {
        var name = Syntax.WithoutGlobal(written);
        if (name != written) return name;
        var first = name.Split('.')[0];
        return _aliasTargets.TryGetValue(first, out var target) ? target + name[first.Length..] : name;
    }

    // Tamp's type of the same name in the namespace NUKE's maps to, in full; null when there is none.
    private string? TampType(string nuke, bool attribute = false)
    {
        var dot = nuke.LastIndexOf('.');
        if (dot < 0 || !_mapping.Namespaces.TryGetValue(nuke[..dot], out var ns)) return null;
        var name = $"{ns}.{nuke[(dot + 1)..]}";
        return SameInTamp.Contains(nuke[(dot + 1)..]) || (attribute && SameInTamp.Contains(nuke[(dot + 1)..] + "Attribute")) ? name : null;
    }

    // How a qualifier is written in the migrated build. An alias of a mapped namespace keeps its name, and names Tamp's.
    private string InTampNamespace(NameSyntax qualifier)
    {
        var written = qualifier.WithoutTrivia().ToString();
        var tamp = _mapping.Namespaces.GetValueOrDefault(Namespace(written)) ?? "Tamp";
        if (qualifier is IdentifierNameSyntax && _aliasTargets.TryGetValue(written, out var target) && _mapping.Namespaces.ContainsKey(target)) return written;
        return (written == Syntax.WithoutGlobal(written) ? "" : "global::") + tamp;
    }

    // A type or an attribute, `Nuke.Common.X`: requalified where Tamp has an X, else marked by the rule that knows X, or
    // as a name with no counterpart.
    private void NameInFull(QualifiedNameSyntax q)
    {
        if (q.Parent is QualifiedNameSyntax or BaseNamespaceDeclarationSyntax || q.FirstAncestorOrSelf<UsingDirectiveSyntax>() is not null) return;
        var name = q.Right.Identifier.Text;
        var ns = Namespace(q.Left.ToString());
        if (!IsNukesName($"{ns}.{name}") || (ComponentRule("components-namespace")?.Namespace is { } components && IsNuke(ns, components))) return;
        if (Rules("type").Any(r => r.Namespace == ns && r.Names.Contains(name))) return; // QualifiedType's
        if (q.Parent is SimpleBaseTypeSyntax && Rules("base_type").Any(r => r.Names.Contains(name))) return;
        if (q.Parent is TypeConstraintSyntax && Rules("type_constraint").Any(r => r.Names.Contains(name))) return;

        if (q.Right is IdentifierNameSyntax && TampType($"{ns}.{name}", attribute: q.Parent is AttributeSyntax) is not null)
        {
            var to = InTampNamespace(q.Left);
            if (to != q.Left.WithoutTrivia().ToString()) Edit(q.Left, n => SyntaxFactory.ParseName(to).WithTriviaFrom(n));
            if (_mapping.Rules.FirstOrDefault(r => r.Handler == "usings") is { } usings) Site(q, usings, Outcome.Applied, null);
        }
        else if (q.Parent is AttributeSyntax attribute && Rules("attribute").Any(r => r.Names.Contains(Syntax.AttributeName(attribute))))
        {
            // The attribute's rule speaks for it.
        }
        else if (Rules("identifier").FirstOrDefault(r => r.Tier == Tier.Manual && r.Names.Contains(name)) is { } rule)
        {
            Resolve(q, rule, rewritten: false);
        }
        else
        {
            NoCounterpart(q);
        }
    }

    // `Nuke.Common.Logger.Info(..)`, `nameof(Nuke.Components.IPack.Pack)`: the same, in an expression, where the chain doesn't
    // say which part of it is the type.
    private void AccessInFull(IdentifierNameSyntax first)
    {
        var name = first.Identifier.Text;
        ExpressionSyntax start = first.Parent is AliasQualifiedNameSyntax { Alias.Identifier.Text: "global" } global ? global : first;
        if (start.Parent is not MemberAccessExpressionSyntax access || access.Expression != start) return;
        if (start == first && !_aliasTargets.ContainsKey(name) && name != "Nuke") return;
        if (!IsNukesName(Namespace(InOneLine(start.Ancestors().OfType<MemberAccessExpressionSyntax>().TakeWhile(m => m.Expression.Span.Start == start.Span.Start).Last())))) return;
        if (start == first && Model.LookupSymbols(first.SpanStart, name: name).Any(s => s is not (INamespaceSymbol or IAliasSymbol))) return;

        var components = _mapping.Components;
        var componentsNamespace = ComponentRule("components-namespace")?.Namespace;
        for (var part = access; ; part = (MemberAccessExpressionSyntax)part.Parent!)
        {
            var ns = Namespace(InOneLine(part.Expression));
            var type = part.Name.Identifier.Text;
            var shipped = ns == componentsNamespace && components.Interface(type) is not null;
            if (shipped || TampType($"{ns}.{type}") is not null)
            {
                var alias = part.Expression is IdentifierNameSyntax; // the alias itself is rewritten
                var to = (start == first ? "" : "global::") + (shipped ? components.Namespace : _mapping.Namespaces[ns]);
                if (!alias) Edit(part.Expression, n => SyntaxFactory.ParseExpression(to).WithTriviaFrom(n));
                if (shipped) Packages.Add(components.Package);
                if (_mapping.Rules.FirstOrDefault(r => r.Handler == "usings") is { } usings) Site(part, usings, Outcome.Applied, null);
                return;
            }
            if (part.Parent is MemberAccessExpressionSyntax next && next.Expression == part) continue;
            NoCounterpart(part);
            return;
        }
    }

    // A name in full whose namespace is one of NUKE's, and not one, or a type, that the build declares below it.
    private bool IsNukesName(string name)
    {
        var parts = name.Split('.');
        var of = 0;
        for (var n = 1; n < parts.Length; n++)
        {
            var ns = string.Join(".", parts[..n]);
            if (_mapping.IsNukeNamespace(ns)) of = n;
            if (_build.DeclaredNamespaces.Contains(ns) && (of < n || _build.DeclaredTypes.Contains(parts[n]))) return false;
        }
        return of > 0;
    }

    private static string InOneLine(SyntaxNode name) => string.Concat(name.ToString().Where(c => !char.IsWhiteSpace(c)));

    private void NoCounterpart(ExpressionSyntax name)
    {
        if (_mapping.Rules.FirstOrDefault(r => r.Handler == "usings") is not { } rule) return;
        Mark(name, rule.Id, Outcome.Unmapped, $"`{InOneLine(name)}` is NUKE's, named in full, and has no Tamp counterpart that the mapping knows: replace the reference.");
    }
}
