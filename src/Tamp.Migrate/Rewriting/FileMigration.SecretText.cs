using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Tamp.Migrate.Rewriting;

// The uses of a string that became a Secret which still compile, and no longer get its value (#375): `$"{Token}"`, `"a" + Token`,
// `Console.WriteLine(Token)`, `Token.Equals("x")`. Any other is a compile error, which the marker on the field is for.
internal sealed partial class FileMigration
{
    // Stands for a Secret, which has nothing to do with string either: a class of .NET's that is sealed, has no operator, and that no
    // overload takes. What still binds with it in the place of the field binds with a Secret.
    private static readonly ExpressionSyntax SomethingElse = SyntaxFactory.ParseExpression("default(global::System.WeakReference<object>)");

    private bool LosesItsValue(ExpressionSyntax use)
    {
        var at = use;
        while (Onward(at, use) is { } next) at = next;
        return at.Parent switch
        {
            BinaryExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceExpression } either => TypeWithout(either, use) is { SpecialType: SpecialType.System_Object },
            ArgumentSyntax { Parent: TupleExpressionSyntax } => true, // `(1, Token).Item2`
            ArgumentSyntax { Parent.Parent: ExpressionSyntax call } => BindsWithout(call, use) || IsLogged(call),
            CastExpressionSyntax cast => Typed.GetTypeInfo(cast.Type).Type is { SpecialType: SpecialType.System_Object } or { TypeKind: TypeKind.Dynamic },
            InterpolationSyntax or AnonymousObjectMemberDeclaratorSyntax or BinaryExpressionSyntax { RawKind: (int)SyntaxKind.IsExpression } => true,
            // Two secrets can't be added. They can be compared, and then differ whatever their values are.
            BinaryExpressionSyntax { RawKind: (int)SyntaxKind.AddExpression or (int)SyntaxKind.EqualsExpression or (int)SyntaxKind.NotEqualsExpression } both =>
                IsAnotherSecret(both.Left == at ? both.Right : both.Left) ? !both.IsKind(SyntaxKind.AddExpression) : BindsWithout(both, use),
            AssignmentExpressionSyntax { RawKind: (int)SyntaxKind.AddAssignmentExpression } added when added.Right == at => Typed.GetTypeInfo(added.Left).Type is { SpecialType: SpecialType.System_String },
            MemberAccessExpressionSyntax { Parent: InvocationExpressionSyntax called } member when called.Expression == member => BindsWithout(called, use),
            MemberAccessExpressionSyntax member => BindsWithout(member, use),
            ConditionalAccessExpressionSyntax access when access.Expression == at => TypeWithout(access, use) is not null,
            InitializerExpressionSyntax { Parent: ImplicitArrayCreationExpressionSyntax array } => TypeWithout(array, use) is not null,
            EqualsValueClauseSyntax { Parent.Parent: VariableDeclarationSyntax { Type.IsVar: true } } => at is LambdaExpressionSyntax || TypeWithout(at, use) is not null,
            _ => IsObject(at),
        };
    }

    // The expression that has the same value, so that what is done with that one counts; null when this is the last.
    private ExpressionSyntax? Onward(ExpressionSyntax at, ExpressionSyntax use) => at.Parent switch
    {
        ParenthesizedExpressionSyntax or PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression } => (ExpressionSyntax)at.Parent,
        ConditionalExpressionSyntax choice when choice.Condition != at => choice,
        // `Token ?? throw ..` is the Secret; `Token ?? "none"` doesn't compile.
        BinaryExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceExpression } either when TypeWithout(either, use) is { SpecialType: not SpecialType.System_Object } => either,
        LambdaExpressionSyntax lambda when !IsObject(at) => lambda,
        ArgumentSyntax { Parent: TupleExpressionSyntax { Parent: not MemberAccessExpressionSyntax } tuple } when !IsObject(at) => tuple,
        _ => null,
    };

    private bool IsObject(ExpressionSyntax value) => Typed.GetTypeInfo(value).ConvertedType is { SpecialType: SpecialType.System_Object } or { TypeKind: TypeKind.Dynamic };

    private bool BindsWithout(ExpressionSyntax whole, ExpressionSyntax use) =>
        Typed.GetSpeculativeSymbolInfo(use.SpanStart, whole.ReplaceNode(use, SomethingElse), SpeculativeBindingOption.BindAsExpression).Symbol is not null;

    private ITypeSymbol? TypeWithout(ExpressionSyntax whole, ExpressionSyntax use)
    {
        var type = Typed.GetSpeculativeTypeInfo(use.SpanStart, whole == use ? SomethingElse : whole.ReplaceNode(use, SomethingElse), SpeculativeBindingOption.BindAsExpression).Type;
        return type is null or { TypeKind: TypeKind.Error } or IArrayTypeSymbol { ElementType.TypeKind: TypeKind.Error } ? null : type;
    }

    // It is a secret of the build's too: a string only until this run is done.
    private bool IsAnotherSecret(ExpressionSyntax value) =>
        value.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().LastOrDefault() is { } id && Whole(id) == value && SecretField(id) is not null;

    // `Log.Information("{Token}", Token)`: Serilog isn't referenced here, and its methods take anything.
    private bool IsLogged(ExpressionSyntax call) =>
        call is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: "Log" } } } && _imports.Contains("Serilog") && Typed.GetSymbolInfo(call).Symbol is null;
}
