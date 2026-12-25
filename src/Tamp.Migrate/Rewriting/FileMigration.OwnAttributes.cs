using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tamp.Migrate.Mapping;
using Tamp.Migrate.Report;

namespace Tamp.Migrate.Rewriting;

// The build's own attributes, and what goes with one, and tool wrappers, that extend a class of NUKE's (see OwnAttributes): the class goes when its uses were written out, and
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
        // One marker is enough for all of a wrapper's class: what is in it names the others in every line.
        var wrappers = Root.DescendantNodes().OfType<ClassDeclarationSyntax>().Where(c => own.IsWrapper(Typed.GetDeclaredSymbol(c)) || own.SetBy(c).Count > 0).ToHashSet();
        bool InWrapper(SyntaxNode node) => wrappers.Count > 0 && node.Ancestors().OfType<ClassDeclarationSyntax>().Any(wrappers.Contains);
        var found = new List<(SyntaxNode Node, string Shown, MappingRule Rule)>();
        foreach (var node in Root.DescendantNodes(n => !IsWrittenOut(n)))
        {
            switch (node)
            {
                case ClassDeclarationSyntax cls when own.RuleOf(Typed.GetDeclaredSymbol(cls)) is { } rule && !IsWrittenOut(cls):
                    var first = rule == own.Wrapper ? TampsWrapper(cls)
                        : rule.ConvertsTo is not null && cls.Identifier.Text == "Configuration" && !Syntax.HasTemplateConfigurationsShape(cls) ? "It has values beyond Debug/Release, so Tamp's built-in Configuration isn't put in its place; give it another name, as here it hides that. " : "";
                    Mark(cls, rule.Id, Outcome.Manual, $"{cls.Identifier.Text}: {first}{rule.Marker}");
                    break;
                case ClassDeclarationSyntax setters when wrappers.Contains(setters):
                    Mark(setters, own.Wrapper!.Id, Outcome.Manual, $"{string.Join(", ", own.SetBy(setters).Prepend(setters.Identifier.Text))}: {own.Wrapper.Marker}");
                    break;
                case AttributeSyntax a when own.RuleOf(own.TypeOf(a)) is { } rule:
                    found.Add((a, $"[{InOneLine(a.Name)}]", rule));
                    break;
                // `GetCustomAttribute<FeedAttribute>()`: it is no attribute any more. `steps.Add(new SetupStep())`: nor is that a step.
                case SimpleNameSyntax name when name.FirstAncestorOrSelf<AttributeSyntax>() is null && name.FirstAncestorOrSelf<BaseTypeSyntax>() is null
                    && name.FirstAncestorOrSelf<UsingDirectiveSyntax>() is null && Typed.GetSymbolInfo(name).Symbol is INamedTypeSymbol type && own.RuleOf(type) is { ConvertsTo: null } rule:
                    if (rule != own.Wrapper || !InWrapper(name)) found.Add((name, name.Identifier.Text, rule));
                    break;
                case SimpleNameSyntax name when !InWrapper(name) && WrapperUsed(name) is { } wrapper:
                    found.Add((name, wrapper, own.Wrapper!));
                    break;
            }
        }
        foreach (var value in Root.DescendantNodes(n => !IsWrittenOut(n)).OfType<ExpressionSyntax>())
        {
            if (own.RuleOf(Typed.GetTypeInfo(value).Type) is { ConvertsTo: not null } rule && IsConverted(value, Typed.GetTypeInfo(value).Type!, InWrapper(value)))
                found.Add((value, Typed.GetTypeInfo(value).Type!.Name, rule));
        }
        foreach (var at in found.GroupBy(f => (Anchor(f.Node), f.Rule)))
            Mark(at.First().Node, at.Key.Rule.Id, Outcome.Manual, $"{string.Join(", ", at.Select(f => f.Shown).Distinct(StringComparer.Ordinal))}: {at.Key.Rule.MarkerAtUse}");
    }

    // A use of a wrapper that doesn't write its name: `AcmePush(..)` under `using static AcmeTasks`, a method that takes its settings
    // (`Push(s => s.SetFile(..))`), and what a value of its type had from NUKE (`settings.SetProcessWorkingDirectory(..)`).
    private string? WrapperUsed(SimpleNameSyntax name)
    {
        var own = _build.OwnAttributes;
        if (own.Wrapper is not { } rule || name.FirstAncestorOrSelf<UsingDirectiveSyntax>() is not null || name.FirstAncestorOrSelf<AttributeSyntax>() is not null) return null;
        var access = name.Parent as MemberAccessExpressionSyntax;
        if (access?.Name == name && (rule.Members.Contains(name.Identifier.Text) || rule.Extensions.Contains(name.Identifier.Text))
            && Typed.GetTypeInfo(access.Expression).Type is { } type && own.IsWrapper(type)) return type.Name;
        var bound = Typed.GetSymbolInfo(name);
        foreach (var symbol in bound.Symbol is { } only ? [only] : bound.CandidateSymbols)
        {
            if (access?.Name != name && symbol.IsStatic && own.IsWrapper(symbol.ContainingType)) return symbol.ContainingType.Name;
            if (symbol is IMethodSymbol method && method.Parameters.FirstOrDefault(p => own.IsWrapper(p.Type)) is { } settings) return settings.Type.Name;
        }
        return null;
    }

    // A value of an own Enumeration that becomes something else, its text: `string s = Level`, `Take(Level)`, `$"{Level}"`, `"a" + Level`.
    private bool IsConverted(ExpressionSyntax value, ITypeSymbol type, bool inWrapper)
    {
        var own = _build.OwnAttributes;
        bool IsOwn(ITypeSymbol? t) => own.RuleOf(t)?.ConvertsTo is not null;
        if (value.Parent is MemberAccessExpressionSyntax { Name: var member } && member == value) return false; // `High` of `AcmeLevel.High`, which is the value
        if (Typed.GetSymbolInfo(value).Symbol is ITypeSymbol || value.FirstAncestorOrSelf<AttributeSyntax>() is not null) return false;
        if (value.Ancestors().OfType<ClassDeclarationSyntax>().Any(c => IsOwn(Typed.GetDeclaredSymbol(c)))) return false; // the marker on it has them
        switch (value.Parent)
        {
            // `Level ?? Level.High` is a value too, and that is what is converted.
            case ParenthesizedExpressionSyntax or ConditionalExpressionSyntax or PostfixUnaryExpressionSyntax or BinaryExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceExpression }
                when IsOwn(Typed.GetTypeInfo(value.Parent).Type): return false;
            case InterpolationSyntax: return true;
            case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.AddExpression }: return true;
            case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.EqualsExpression or (int)SyntaxKind.NotEqualsExpression } compared:
                return Typed.GetTypeInfo(compared.Left == value ? compared.Right : compared.Left).Type is { SpecialType: SpecialType.System_String };
            case MemberAccessExpressionSyntax access when access.Expression == value: return access.Name.Identifier.Text == "ToString";
            case CastExpressionSyntax cast: return Typed.GetTypeInfo(cast.Type).Type is { SpecialType: SpecialType.System_String or SpecialType.System_Object };
            case ArgumentSyntax { Parent.Parent: { } call } argument:
                var bound = Typed.GetSymbolInfo(call);
                var takes = (bound.Symbol is { } only ? [only] : bound.CandidateSymbols.ToArray()).Select(s => ParameterFor(s, argument)).OfType<ITypeSymbol>().ToList();
                if (takes.Count > 0) return !takes.Exists(t => IsOwn(t) || t is ITypeParameterSymbol);
                // A setter of NUKE's or of a lambda's parameter: only its name is known.
                return !inWrapper && !(call is InvocationExpressionSyntax inv && Syntax.InvokedName(inv) is { } name && _build.Declarations.SyntaxTrees.SelectMany(t => t.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>())
                    .Any(m => m.Identifier.Text == name && m.ParameterList.Parameters.Any(p => p.Type is not null && ComponentSyntax.SimpleName(p.Type) == type.Name)));
            default:
                return Typed.GetTypeInfo(value).ConvertedType is { TypeKind: not TypeKind.Error } to && !IsOwn(to);
        }
    }

    private static ITypeSymbol? ParameterFor(ISymbol called, ArgumentSyntax argument)
    {
        var parameters = called switch { IMethodSymbol m => m.Parameters, IPropertySymbol p => p.Parameters, _ => [] };
        if (parameters.IsEmpty || argument.Parent is not BaseArgumentListSyntax list) return null;
        var parameter = argument.NameColon is { Name.Identifier.Text: var named } ? parameters.FirstOrDefault(p => p.Name == named) : parameters[Math.Min(list.Arguments.IndexOf(argument), parameters.Length - 1)];
        return parameter is { IsParams: true, Type: IArrayTypeSymbol array } ? array.ElementType : parameter?.OriginalDefinition.Type is ITypeParameterSymbol open && called is IMethodSymbol { IsGenericMethod: true } ? open : parameter?.Type;
    }

    // `Acme("push")` on a `Tool` that isn't injected by an attribute: `static Tool Acme => ToolResolver.GetPathTool("acme")`, a local, a parameter.
    private void ToolCalls()
    {
        if (_migrated || Rules("tool_call").FirstOrDefault() is not { } rule) return;
        var calls = Root.DescendantNodes(n => !IsWrittenOut(n)).OfType<InvocationExpressionSyntax>()
            .Where(i => i.Expression is SimpleNameSyntax name ? !_build.ToolFields.Contains(name.Identifier.Text) : i.Expression is MemberAccessExpressionSyntax)
            .Where(i => _build.OwnAttributes.IsNukesTool(i.Expression)).ToList();
        foreach (var at in calls.GroupBy(Anchor))
            Mark(at.First(), rule.Id, Outcome.Manual, $"{string.Join(", ", at.Select(i => Syntax.InvokedName(i)).Distinct(StringComparer.Ordinal))}: {rule.Marker}");
    }

    // The mapping knows the tool: the class extends NUKE's for it, or has the name that has in NUKE.
    private string TampsWrapper(ClassDeclarationSyntax cls) =>
        _build.OwnAttributes.BaseOf(Typed.GetDeclaredSymbol(cls)) is { } nuke
        && _mapping.Tools.FirstOrDefault(t => nuke.StartsWith(t.NukeNamespace + ".", StringComparison.Ordinal) || cls.Identifier.Text == t.NukeClass) is { } family
            ? $"For what NUKE's {family.NukeClass} did, Tamp has {family.Facade} ({family.PackageFor(_options.PackageMajor)}). " : "";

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
