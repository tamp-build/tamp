using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tamp.Migrate.Report;

namespace Tamp.Migrate.Rewriting;

// The build's own attributes that extend one of NUKE's (see OwnAttributes): the class goes when its uses were written out, and
// is marked, with everything that names it, when not. A marker starts with the names it is for, as `--verify` reads it.
internal sealed partial class FileMigration
{
    // A class whose uses are written out by now. Nothing in it is looked at.
    private bool IsWrittenOut(SyntaxNode node) => node is ClassDeclarationSyntax cls && _build.WrittenOut.Contains(cls.Identifier.Text);

    private void ExtendedAttributes()
    {
        if (_migrated || Rules("own_attribute").FirstOrDefault() is not { } rule) return;
        foreach (var cls in Root.DescendantNodes().OfType<ClassDeclarationSyntax>().Where(IsWrittenOut))
        {
            Edit(cls, _ => null);
            Site(cls, rule, Outcome.Applied, null);
        }
        if (!_build.OwnAttributes.Any) return;

        var found = new List<(SyntaxNode Node, string Shown)>();
        foreach (var node in Root.DescendantNodes(n => !IsWrittenOut(n)))
        {
            switch (node)
            {
                case ClassDeclarationSyntax cls when _build.OwnAttributes.BaseOf(Typed.GetDeclaredSymbol(cls)) is not null && !IsWrittenOut(cls):
                    Mark(cls, rule.Id, Outcome.Manual, $"{cls.Identifier.Text}: {rule.Marker}");
                    break;
                case AttributeSyntax a when _build.OwnAttributes.BaseOf(_build.OwnAttributes.TypeOf(a)) is not null:
                    found.Add((a, $"[{InOneLine(a.Name)}]"));
                    break;
                // `GetCustomAttribute<FeedAttribute>()`: it is no attribute any more.
                case SimpleNameSyntax name when name.FirstAncestorOrSelf<AttributeSyntax>() is null && name.FirstAncestorOrSelf<BaseTypeSyntax>() is null
                    && name.FirstAncestorOrSelf<UsingDirectiveSyntax>() is null && Typed.GetSymbolInfo(name).Symbol is INamedTypeSymbol type && _build.OwnAttributes.BaseOf(type) is not null:
                    found.Add((name, name.Identifier.Text));
                    break;
            }
        }
        foreach (var at in found.GroupBy(f => Anchor(f.Node)))
            Mark(at.First().Node, rule.Id, Outcome.Manual, $"{string.Join(", ", at.Select(f => f.Shown).Distinct(StringComparer.Ordinal))}: The build's own attribute, which extends one of NUKE's. "
                + "It injects nothing and is no attribute until its class is written for Tamp (the marker there says how). If one of Tamp's does the same, use that here.");
    }
}
