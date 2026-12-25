using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Tamp.Migrate.Rewriting;

/// <summary>
/// Finds the declaration of the target that <c>Execute&lt;T&gt;(x =&gt; x.Target)</c> runs: the one <c>T</c> has by C#'s own rules,
/// not any property of that name. An <c>override</c> or a <c>new</c> target hides its base's, and in Tamp <c>.Default()</c>
/// counts only on the declaration that is run.
/// </summary>
internal static class DefaultTargets
{
    /// <param name="Declaration">The property; null when there is none in the build's files.</param>
    /// <param name="Problem">With no declaration: why, when that is something else than there being none.</param>
    internal sealed record Found(PropertyDeclarationSyntax? Declaration, string? Problem = null);

    /// <summary>The declaration of <paramref name="target"/> that a build of type <paramref name="built"/> runs.</summary>
    public static Found Find(BuildIndex build, TypeSyntax built, DefaultTarget target)
    {
        var name = target.Name!;
        var model = build.Declarations.GetSemanticModel(built.SyntaxTree);
        if (model.GetTypeInfo(built).Type is not INamedTypeSymbol { TypeKind: TypeKind.Class } type) return ByName(build, name, built);
        return target.Cast is { } cast ? Through(model, cast, type, name) : new Found(InClass(type, name));
    }

    // The member that `x.Name` is on a value of the class: the most derived declaration.
    private static PropertyDeclarationSyntax? InClass(INamedTypeSymbol type, string name) =>
        Chain(type).SelectMany(t => t.GetMembers(name)).Select(Syntax).FirstOrDefault(p => p is not null);

    // `((I)x).Name`: what the class has for I's target, which can be its own property, an explicit one, or an interface's body.
    private static Found Through(SemanticModel model, TypeSyntax cast, INamedTypeSymbol type, string name)
    {
        var reached = model.GetTypeInfo(cast).Type as INamedTypeSymbol;
        if (reached is { TypeKind: TypeKind.Class }) return new Found(InClass(reached, name));
        if (reached is { TypeKind: TypeKind.Interface }
            && reached.AllInterfaces.Prepend(reached).SelectMany(i => i.GetMembers(name)).OfType<IPropertySymbol>().FirstOrDefault() is { } member)
            return type.FindImplementationForInterfaceMember(member) is { } implementation ? new Found(Syntax(implementation))
                : new Found(null, "more than one interface of the build has it");

        // An interface that isn't in the build's files, such as Nuke.Components' ICompile: only what the build puts in its place can be seen.
        if (InClass(type, name) is { } own) return new Found(own);
        var restated = Chain(type).SelectMany(t => Explicit(t, name, cast)).ToList();
        if (restated.Count == 0) restated = type.AllInterfaces.SelectMany(i => Explicit(i, name, cast)).ToList();
        return restated.Count > 1 ? new Found(null, "it is restated in more than one place") : new Found(restated.FirstOrDefault());
    }

    private static IEnumerable<PropertyDeclarationSyntax> Explicit(INamedTypeSymbol type, string name, TypeSyntax cast) =>
        type.DeclaringSyntaxReferences.Select(r => r.GetSyntax()).OfType<TypeDeclarationSyntax>().SelectMany(t => t.Members).OfType<PropertyDeclarationSyntax>()
            .Where(p => p.Identifier.Text == name && p.ExplicitInterfaceSpecifier is { } of && ComponentSyntax.SimpleName(of.Name) == ComponentSyntax.SimpleName(cast));

    // The class isn't one the files declare (a type parameter, a package's): the target goes by its name, if only one has it.
    private static Found ByName(BuildIndex build, string name, TypeSyntax built)
    {
        var all = build.Declarations.SyntaxTrees.SelectMany(t => t.GetRoot().DescendantNodes()).OfType<PropertyDeclarationSyntax>()
            .Where(p => p.Identifier.Text == name && ComponentSyntax.IsTarget(p.Type)).ToList();
        return all.Count > 1 ? new Found(null, $"the build has several targets of that name and the rewrite can't tell which one {built} runs") : new Found(all.FirstOrDefault());
    }

    private static IEnumerable<INamedTypeSymbol> Chain(INamedTypeSymbol type)
    {
        for (var at = type; at is not null; at = at.BaseType) yield return at;
    }

    private static PropertyDeclarationSyntax? Syntax(ISymbol symbol) =>
        symbol.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is PropertyDeclarationSyntax p && ComponentSyntax.IsTarget(p.Type) ? p : null;

    /// <summary>The expression to give <c>.Default()</c> in a target written <c>_ =&gt; ...</c>; null for any other form.</summary>
    public static ExpressionSyntax? Root(PropertyDeclarationSyntax target, out bool already)
    {
        already = target.DescendantNodes().OfType<AnonymousFunctionExpressionSyntax>().FirstOrDefault() is { } definition && HasDefault(definition);
        if (target.ExpressionBody?.Expression is not SimpleLambdaExpressionSyntax { ExpressionBody: { } body } lambda) return null;
        // `_ => base.Pack(_).Executes(...)` starts from a call that gives the definition back: `.Default()` goes on the end of it.
        return Rewriting.Syntax.ChainRoot(body) is IdentifierNameSyntax id && id.Identifier.Text == lambda.Parameter.Identifier.Text ? id
            : body is InvocationExpressionSyntax ? body : null;
    }

    // `.Default()` on the definition: called on the lambda's parameter, or on what the lambda gives back. Any other
    // `X.Default()` in it is a method of the build's own.
    private static bool HasDefault(AnonymousFunctionExpressionSyntax lambda)
    {
        var parameter = lambda switch
        {
            SimpleLambdaExpressionSyntax simple => simple.Parameter.Identifier.Text,
            ParenthesizedLambdaExpressionSyntax { ParameterList.Parameters: [var only] } => only.Identifier.Text,
            AnonymousMethodExpressionSyntax { ParameterList.Parameters: [var only] } => only.Identifier.Text,
            _ => null,
        };
        for (var at = lambda.ExpressionBody as InvocationExpressionSyntax; at is not null; at = Rewriting.Syntax.Receiver(at) as InvocationExpressionSyntax)
            if (IsDefault(at)) return true;
        return lambda.DescendantNodes(n => n == lambda || n is not AnonymousFunctionExpressionSyntax).OfType<InvocationExpressionSyntax>()
            .Any(i => IsDefault(i) && Rewriting.Syntax.ChainRoot(i) is IdentifierNameSyntax id && id.Identifier.Text == parameter);

        static bool IsDefault(InvocationExpressionSyntax i) => i is { Expression: MemberAccessExpressionSyntax { Name.Identifier.Text: "Default" }, ArgumentList.Arguments.Count: 0 };
    }
}
