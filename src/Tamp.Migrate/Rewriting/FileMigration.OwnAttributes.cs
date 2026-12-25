using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tamp.Migrate.Mapping;
using Tamp.Migrate.Report;

namespace Tamp.Migrate.Rewriting;

// The build's own attributes, and what goes with one, that extend a class of NUKE's (see OwnAttributes): the class goes when its uses were written out, and
// is marked, with everything that names it, when not. A marker starts with the names it is for, as `--verify` reads it.
internal sealed partial class FileMigration
{
    // A class whose uses are written out by now. Nothing in it is looked at.
    private bool IsWrittenOut(SyntaxNode node) => node is ClassDeclarationSyntax cls && _build.WrittenOut.Contains(cls.Identifier.Text);

    private void ExtendedAttributes()
    {
        if (_migrated) return;
        foreach (var cls in Root.DescendantNodes().OfType<ClassDeclarationSyntax>().Where(IsWrittenOut))
        {
            Edit(cls, _ => null);
            Site(cls, Rules("own_attribute").First(r => r.Handler == "own-attribute"), Outcome.Applied, null);
        }
        if (!_build.OwnAttributes.Any) return;

        var own = _build.OwnAttributes;
        var found = new List<(SyntaxNode Node, string Shown, MappingRule Rule)>();
        foreach (var node in Root.DescendantNodes(n => !IsWrittenOut(n)))
        {
            switch (node)
            {
                case ClassDeclarationSyntax cls when own.RuleOf(Typed.GetDeclaredSymbol(cls)) is { } rule && !IsWrittenOut(cls):
                    Mark(cls, rule.Id, Outcome.Manual, $"{cls.Identifier.Text}: {rule.Marker}");
                    break;
                case AttributeSyntax a when own.RuleOf(own.TypeOf(a)) is { } rule:
                    found.Add((a, $"[{InOneLine(a.Name)}]", rule));
                    break;
                // `GetCustomAttribute<FeedAttribute>()`: it is no attribute any more. `steps.Add(new SetupStep())`: nor is that a step.
                case SimpleNameSyntax name when name.FirstAncestorOrSelf<AttributeSyntax>() is null && name.FirstAncestorOrSelf<BaseTypeSyntax>() is null
                    && name.FirstAncestorOrSelf<UsingDirectiveSyntax>() is null && Typed.GetSymbolInfo(name).Symbol is INamedTypeSymbol type && own.RuleOf(type) is { } rule:
                    found.Add((name, name.Identifier.Text, rule));
                    break;
            }
        }
        foreach (var at in found.GroupBy(f => (Anchor(f.Node), f.Rule)))
            Mark(at.First().Node, at.Key.Rule.Id, Outcome.Manual, $"{string.Join(", ", at.Select(f => f.Shown).Distinct(StringComparer.Ordinal))}: {at.Key.Rule.MarkerAtUse}");
    }

    // The class of NUKE's in `class MyActionsAttribute : GitHubActionsAttribute`: the marker on the class is about it.
    private bool IsExtendedByOwn(SimpleNameSyntax name) =>
        name.FirstAncestorOrSelf<BaseTypeSyntax>() is { Parent: BaseListSyntax { Parent: ClassDeclarationSyntax cls } bases } extended && bases.Types[0] == extended
        && (extended.Type is QualifiedNameSyntax qualified ? qualified.Right : extended.Type) == name && OwnRule(cls) is not null;

    // `[MyActions(InvokedTargets = ..)]`, and `InvokedTargets` in the class: the attribute's, not what the build class had.
    private bool IsOfAnAttribute(IdentifierNameSyntax id) => id.Parent is NameEqualsSyntax { Parent: AttributeArgumentSyntax }
        || (id.FirstAncestorOrSelf<ClassDeclarationSyntax>() is { } cls && OwnRule(cls)?.Members.Contains(id.Identifier.Text) == true);

    // The rule for a class that extends one of NUKE's. In a migrated build, whose usings of NUKE can be gone, its marker says so.
    private MappingRule? OwnRule(ClassDeclarationSyntax cls) => _build.OwnAttributes.RuleOf(Typed.GetDeclaredSymbol(cls))
        ?? Rules("own_attribute").FirstOrDefault(r => cls.GetLeadingTrivia().ToFullString().Contains($"{NukeMigrator.MarkerPrefix}({r.Id}): {cls.Identifier.Text}: ", StringComparison.Ordinal));
}
