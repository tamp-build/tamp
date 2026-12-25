using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tamp.Migrate.Mapping;

namespace Tamp.Migrate.Rewriting;

// What C# itself says about a name, with .NET referenced and NUKE not: a member it can bind is one the build declares, or
// .NET's, and a rule that goes by the name alone says nothing about it (#311). What it can't bind may be NUKE's.
internal sealed partial class FileMigration
{
    private SemanticModel Typed => _typed ??= _build.Typed.GetSemanticModel(Tree);
    private SemanticModel? _typed;

    /// <summary>A call, a member read or an attribute that is bound without NUKE, so it isn't NUKE's.</summary>
    private bool IsBoundWithoutNuke(SyntaxNode node)
    {
        if (node is not (InvocationExpressionSyntax or MemberAccessExpressionSyntax or MemberBindingExpressionSyntax or IdentifierNameSyntax or AttributeSyntax)) return false;
        if (Typed.GetSymbolInfo(node).Symbol is not { ContainingType: { TypeKind: not TypeKind.Error } type } symbol)
            return node is InvocationExpressionSyntax call && IsNearerExtension(call);
        type = type.OriginalDefinition;
        var ours = type.Locations.Any(l => l.IsInSource);
        // An attribute of the build's own that extends NUKE's does what NUKE's does.
        if (node is AttributeSyntax) return ours && !NukeIsNearer(node, type) && !ExtendsUnknown(type);
        if (!ours) return true;
        if (NukeIsNearer(node, type)) return false;
        // With NUKE's extension imported beside it, one for any type at all is the worse match of the two.
        return symbol is not IMethodSymbol { ReducedFrom: { } extension } || Encloses(node, type) || extension.Parameters[0].Type is not (ITypeParameterSymbol or { SpecialType: SpecialType.System_Object });
    }

    private static bool ExtendsUnknown(INamedTypeSymbol type)
    {
        for (var at = type.BaseType; at is not null; at = at.BaseType)
            if (at.TypeKind == TypeKind.Error) return true;
        return false;
    }

    // A namespace declaration around the node imports one of NUKE's, and is nearer than where the build declares the type: C#
    // looks there first, and whether NUKE has something of the name isn't known here. For each declaration, from the inside:
    // the types of its namespace, what it imports, and then the namespaces its name goes through (A of `namespace A.B`).
    private bool NukeIsNearer(SyntaxNode node, INamedTypeSymbol type)
    {
        foreach (var scope in node.Ancestors().OfType<BaseNamespaceDeclarationSyntax>())
        {
            if (Typed.GetDeclaredSymbol(scope) is not INamespaceSymbol ns) return false;
            var isIts = SymbolEqualityComparer.Default.Equals(ns, type.ContainingNamespace);
            if (!isIts && scope.Usings.Any(u => u.Name is { } name && Namespace(name.ToString()).Split('.')[0] == "Nuke")) return true;
            var outer = scope.Parent is BaseNamespaceDeclarationSyntax parent ? Typed.GetDeclaredSymbol(parent) as INamespaceSymbol : null;
            if (isIts || (IsOrIsIn(ns, type.ContainingNamespace) && outer is not null && !IsOrIsIn(outer, type.ContainingNamespace))) return false;
        }
        return false;
    }

    // The type is declared in a namespace around the node, which C# searches before what the file imports.
    private bool Encloses(SyntaxNode node, INamedTypeSymbol type) => type.ContainingNamespace.IsGlobalNamespace
        || node.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Any(scope => Typed.GetDeclaredSymbol(scope) is INamespaceSymbol ns && IsOrIsIn(ns, type.ContainingNamespace));

    private static bool IsOrIsIn(INamespaceSymbol at, INamespaceSymbol ns)
    {
        for (var n = at; n is not null; n = n.ContainingNamespace)
            if (SymbolEqualityComparer.Default.Equals(n, ns)) return true;
        return false;
    }

    // `definition.When(..)`, `Solution.AllProjects.ForEach(..)`: the receiver is NUKE's, so C# binds nothing. An extension
    // method of the build's own in a namespace around the call is found before an imported one, if the call fits it.
    private bool IsNearerExtension(InvocationExpressionSyntax call)
    {
        if (Syntax.InvokedName(call) is not { } name || Syntax.Receiver(call) is not { } receiver || !_build.Methods.TryGetValue(name, out var methods)) return false;
        return methods.Any(m => m.IsExtension && m.Declaration.Parent is ClassDeclarationSyntax declaring
            && ModelOf(declaring).GetDeclaredSymbol(declaring) is { } type
            && _build.Typed.GetTypeByMetadataName(type.ToDisplayString()) is { } typed && Encloses(call, typed) && !NukeIsNearer(call, typed)
            && Fits(m));

        bool Fits(DeclaredMethod method)
        {
            var arguments = call.ArgumentList.Arguments;
            var parameters = method.Parameters.Skip(1).ToList();
            if (arguments.Any(a => a.NameColon is not null) || arguments.Count > parameters.Count || parameters.Skip(arguments.Count).Any(p => p.Default is null)) return false;
            var generic = (method.Declaration as MethodDeclarationSyntax)?.TypeParameterList?.Parameters.Select(p => p.Identifier.Text).ToList() ?? [];
            var on = method.Parameters[0].Type switch
            {
                IdentifierNameSyntax id when generic.Contains(id.Identifier.Text) => (method.Declaration as MethodDeclarationSyntax)!.ConstraintClauses.All(c => c.Name.Identifier.Text != id.Identifier.Text),
                { } type when ComponentSyntax.SimpleName(type) == "ITargetDefinition" => IsDefinition(receiver),
                GenericNameSyntax { Identifier.Text: "IEnumerable", TypeArgumentList.Arguments: [IdentifierNameSyntax of] } => generic.Contains(of.Identifier.Text) && name is "ForEach" or "ForEachLazy",
                _ => false,
            };
            return on && arguments.Zip(parameters).All(x => Lambda(x.First.Expression) is not { } given || Takes(x.Second.Type) == given);
        }

        static int? Lambda(ExpressionSyntax argument) => argument switch
        {
            SimpleLambdaExpressionSyntax => 1,
            ParenthesizedLambdaExpressionSyntax p => p.ParameterList.Parameters.Count,
            _ => null,
        };

        static int? Takes(TypeSyntax? type) => type switch
        {
            GenericNameSyntax { Identifier.Text: "Action", TypeArgumentList.Arguments.Count: var n } => n,
            GenericNameSyntax { Identifier.Text: "Func", TypeArgumentList.Arguments.Count: var n } => n - 1,
            QualifiedNameSyntax q => Takes(q.Right),
            _ => null,
        };
    }
}
