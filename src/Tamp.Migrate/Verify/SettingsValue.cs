using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Tamp.Migrate.Verify;

/// <summary>
/// Whether an expression is a value of a tool's settings type, by what the build's code declares: <c>new DotNetBuildSettings()</c>,
/// a parameter, a local, a field, property or method of that type, and what the setters called on one of those give. Not known to
/// be one is not one: the setters of another object are nothing that a marker about this type speaks of.
/// </summary>
internal static class SettingsValue
{
    // Each gives the settings back.
    private static readonly Regex Setter = new("^(Set|Reset|Add|Remove|Clear|Enable|Disable|Toggle)[A-Z]", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    /// <summary>A setter called on a value of the type.</summary>
    public static bool IsSetterOn(InvocationExpressionSyntax call, string type) => call.Expression switch
    {
        MemberAccessExpressionSyntax access => Setter.IsMatch(access.Name.Identifier.Text) && Is(access.Expression, type),
        MemberBindingExpressionSyntax binding => Setter.IsMatch(binding.Name.Identifier.Text) && call.FirstAncestorOrSelf<ConditionalAccessExpressionSyntax>() is { } access && Is(access.Expression, type),
        _ => false,
    };

    private static bool Is(ExpressionSyntax value, string type) => value switch
    {
        ParenthesizedExpressionSyntax inner => Is(inner.Expression, type),
        PostfixUnaryExpressionSyntax inner => Is(inner.Operand, type),
        ConditionalExpressionSyntax choice => Is(choice.WhenTrue, type) && Is(choice.WhenFalse, type),
        CastExpressionSyntax cast => Names(cast.Type, type),
        ObjectCreationExpressionSyntax created => Names(created.Type, type),
        InvocationExpressionSyntax { Expression: SimpleNameSyntax or MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } } call => IsReturned(call, type),
        InvocationExpressionSyntax call => IsSetterOn(call, type),
        MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } member => IsMember(member, member.Name.Identifier.Text, type),
        IdentifierNameSyntax name => IsVariable(name, type) ?? IsMember(name, name.Identifier.Text, type),
        _ => false,
    };

    private static bool Names(TypeSyntax? written, string type) => written switch
    {
        NullableTypeSyntax nullable => Names(nullable.ElementType, type),
        QualifiedNameSyntax qualified => Names(qualified.Right, type),
        AliasQualifiedNameSyntax alias => Names(alias.Name, type),
        IdentifierNameSyntax name => name.Identifier.Text == type,
        _ => false,
    };

    // The parameter or local that the name is, the innermost one; null when it is neither.
    private static bool? IsVariable(IdentifierNameSyntax name, string type)
    {
        var text = name.Identifier.Text;
        foreach (var scope in name.Ancestors())
        {
            var parameters = scope switch
            {
                // The cast: as a SeparatedSyntaxList, whose Add gives a new list, this would be an empty one.
                SimpleLambdaExpressionSyntax lambda => (IReadOnlyList<ParameterSyntax>)[lambda.Parameter],
                ParenthesizedLambdaExpressionSyntax lambda => lambda.ParameterList.Parameters,
                AnonymousMethodExpressionSyntax { ParameterList: { } list } => list.Parameters,
                LocalFunctionStatementSyntax function => function.ParameterList.Parameters,
                BaseMethodDeclarationSyntax method => method.ParameterList.Parameters,
                _ => [],
            };
            for (var i = 0; i < parameters.Count; i++)
                if (parameters[i].Identifier.Text == text) return parameters[i].Type is { } written ? Names(written, type) : Names(GivenTo(scope, i), type);

            // One that is declared before the name: a `var` is what its value is, and that way this has an end.
            if (scope is BlockSyntax block && block.Statements.OfType<LocalDeclarationStatementSyntax>().SelectMany(s => s.Declaration.Variables).FirstOrDefault(v => v.Identifier.Text == text && v.Span.End <= name.SpanStart) is { } local)
                return local.Parent is VariableDeclarationSyntax { Type: var declared } && (declared.IsVar ? local.Initializer is { Value: var value } && Is(value, type) : Names(declared, type));
            if (scope is MemberDeclarationSyntax) return null;
        }
        return null;
    }

    // `Func<DotNetBuildSettings, DotNetBuildSettings> Common = s => ..`: the type argument for the lambda's parameter.
    private static TypeSyntax? GivenTo(SyntaxNode lambda, int parameter)
    {
        var declared = lambda.Parent switch
        {
            EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } } => declaration.Type,
            EqualsValueClauseSyntax { Parent: PropertyDeclarationSyntax property } => property.Type,
            ArrowExpressionClauseSyntax { Parent: PropertyDeclarationSyntax property } => property.Type,
            ArrowExpressionClauseSyntax { Parent: MethodDeclarationSyntax method } => method.ReturnType,
            _ => null,
        };
        return declared is GenericNameSyntax { TypeArgumentList.Arguments: var arguments } && parameter < arguments.Count ? arguments[parameter] : null;
    }

    private static bool IsMember(SyntaxNode at, string name, string type) => at.FirstAncestorOrSelf<TypeDeclarationSyntax>() is { } declaring && declaring.Members.Any(m => m switch
    {
        FieldDeclarationSyntax field => Names(field.Declaration.Type, type) && field.Declaration.Variables.Any(v => v.Identifier.Text == name),
        PropertyDeclarationSyntax property => property.Identifier.Text == name && Names(property.Type, type),
        _ => false,
    });

    private static bool IsReturned(InvocationExpressionSyntax call, string type)
    {
        var name = (call.Expression as SimpleNameSyntax ?? ((MemberAccessExpressionSyntax)call.Expression).Name).Identifier.Text;
        return (call.FirstAncestorOrSelf<TypeDeclarationSyntax>()?.Members.OfType<MethodDeclarationSyntax>().Any(m => m.Identifier.Text == name && Names(m.ReturnType, type)) ?? false)
            || call.Ancestors().OfType<BlockSyntax>().SelectMany(b => b.Statements.OfType<LocalFunctionStatementSyntax>()).Any(f => f.Identifier.Text == name && Names(f.ReturnType, type));
    }
}
