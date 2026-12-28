using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tamp.Migrate.Mapping;
using Tamp.Migrate.Report;

namespace Tamp.Migrate.Rewriting;

// A [Secret] of another type than string (#369). NUKE made the type from the text; Tamp takes a Secret and nothing else, and a build
// with any other type doesn't start. The field becomes a Secret, and each use is marked: some are compile errors then, and others
// (`$"{Pin}"`, an argument that takes an object) compile and get the name of the secret in place of its value.
internal sealed partial class FileMigration
{
    private static bool IsText(TypeSyntax type) => type.ToString() is "string" or "String" or "System.String" or "global::System.String";

    private bool IsTampsSecret(TypeSyntax type) => ComponentSyntax.SimpleName(type) == "Secret" && Typed.GetTypeInfo(type).Type is null or { TypeKind: TypeKind.Error };

    private static TypeSyntax WithoutNullable(TypeSyntax type) => type is NullableTypeSyntax nullable ? nullable.ElementType : type;

    // What the marker on the field says beside what it says for a string.
    private string SecretOfType(TypeSyntax type, SyntaxList<AttributeListSyntax> attributes, IEnumerable<(string Name, bool HasDefault)> members)
    {
        var text = new System.Text.StringBuilder();
        foreach (var (name, hasDefault) in members)
        {
            text.Append(System.Globalization.CultureInfo.InvariantCulture, $" NUKE had {name} as {type}: {FromSecret(type, name, attributes)} Without a value, {name} is null.");
            // Not what it is: that can be the secret itself, and this text also goes to the report and the console.
            if (hasDefault) text.Append(System.Globalization.CultureInfo.InvariantCulture, $" Its default is no Secret: take it out here, and use it where {name} is null.");
        }
        return text.ToString();
    }

    private string FromSecret(TypeSyntax type, string name, SyntaxList<AttributeListSyntax> attributes)
    {
        var value = $"{name}.Reveal()";
        if (type is not ArrayTypeSyntax { RankSpecifiers: [{ Rank: 1 }] } array)
            return Conversion(type, value) is { } one ? $"where that is needed, write {one}." : $"NUKE couldn't make that from text either, so write the conversion of {value} where it is needed.";

        var parameter = attributes.SelectMany(l => l.Attributes).FirstOrDefault(x => Syntax.AttributeName(x) == "Parameter");
        var (set, separator) = parameter is null ? default : ParameterNames.Argument(parameter, "Separator");
        var at = set && separator is not { Length: 1 } ? "the attribute's Separator" : SymbolDisplay.FormatLiteral((separator ?? " ")[0], quote: true);
        var each = IsText(array.ElementType) ? "" : Conversion(array.ElementType, "x") is { } item ? $".Select(x => {item}).ToArray()" : ", and convert each part";
        return $"a Secret is one value, and Tamp hides it only as a whole. Give each value a [Secret] of its own; or, where the list is needed, write {value}.Split({at}){each}, and print no part of it.";
    }

    // The expression that makes a value of the type from text, as NUKE did; null when NUKE couldn't.
    private string? Conversion(TypeSyntax written, string text)
    {
        var type = WithoutNullable(written);
        if (IsText(type) || type.ToString() is "object") return text;
        if (Rules("attribute").FirstOrDefault(r => r.Handler == "secret-field") is not { } known) return null;
        var symbol = Typed.GetTypeInfo(type).Type;
        if (symbol is { SpecialType: >= SpecialType.System_SByte and <= SpecialType.System_UInt64 or SpecialType.System_Boolean }) return $"{type}.Parse({text})";
        return Makes(type, known) switch
        {
            MadeBy.Nothing => null,
            // An enum. An Enumeration of the build's own too: its marker says to make it an enum.
            MadeBy.DotNet when symbol is { SpecialType: SpecialType.None } => $"System.Enum.Parse<{type}>({text}, true)",
            MadeBy.Converter when symbol is null or { TypeKind: TypeKind.Error } => $"{InScope("AbsolutePath")}.Create({text})",
            _ => $"({type}) System.ComponentModel.TypeDescriptor.GetConverter(typeof({type})).ConvertFromInvariantString({text})",
        };
    }

    // What makes a value of the type from text. Unknown: a type whose source isn't read (another project's, a package's).
    private enum MadeBy { DotNet, Converter, Nothing, Unknown }

    private MadeBy Makes(TypeSyntax written, MappingRule rule)
    {
        var type = Typed.GetTypeInfo(written).Type;
        if (type is null or { TypeKind: TypeKind.Error })
        {
            var name = Syntax.WithoutGlobal(written.ToString());
            if (_aliasTargets.TryGetValue(name, out var target)) name = target;
            return rule.Types.Any(t => t == name || (t.EndsWith("." + name, StringComparison.Ordinal) && _imports.Contains(t[..^(name.Length + 1)]))) ? MadeBy.Converter : MadeBy.Unknown;
        }
        if (type.TypeKind == TypeKind.Enum || (type.SpecialType != SpecialType.None && type.AllInterfaces.Any(i => i.ToDisplayString() == "System.IConvertible"))) return MadeBy.DotNet;
        if (type is not INamedTypeSymbol) return MadeBy.Nothing;
        if (type.DeclaringSyntaxReferences.IsEmpty)
            return rule.Types.Contains($"{type.ContainingNamespace.ToDisplayString()}.{type.MetadataName}") && type.ContainingType is null ? MadeBy.Converter : MadeBy.Nothing;

        // Tamp's enum takes the place of the template's Configuration, and the marker on any other Enumeration says to make it an enum.
        if (_build.OwnAttributes.IsTemplateConfiguration(type) || _build.OwnAttributes.BaseOf(type) is not null) return MadeBy.DotNet;
        for (var at = type; at is { DeclaringSyntaxReferences.IsEmpty: false }; at = at.BaseType)
            if (at.GetAttributes().Any(x => x.AttributeClass?.ToDisplayString() == "System.ComponentModel.TypeConverterAttribute")) return MadeBy.Converter;
        return MadeBy.Nothing;
    }

    private void SecretUses()
    {
        // Also in a migrated build: one the tool left as an int before it knew better. Once it is a Secret nothing here is about it.
        if (Rules("secret_use").FirstOrDefault() is not { } rule) return;
        var found = new List<(IdentifierNameSyntax Node, string Name, bool Text)>();
        foreach (var id in Root.DescendantNodes(n => !IsWrittenOut(n)).OfType<IdentifierNameSyntax>())
        {
            if (!_build.SecretFields.Contains(id.Identifier.Text) || IsNullCheck(id) || SecretField(id) is not { } field) continue;
            // Of a string, only those that nothing else tells about.
            var text = field.Type.SpecialType == SpecialType.System_String;
            if (!text || LosesItsValue(Whole(id))) found.Add((id, id.Identifier.Text, text));
        }

        foreach (var at in found.GroupBy(f => (Anchor(f.Node), f.Name, f.Text)))
        {
            var assigned = at.Any(f => Whole(f.Node).Parent is AssignmentExpressionSyntax to && to.Left == Whole(f.Node));
            Mark(at.First().Node, rule.Id, Outcome.Assisted, $"{at.Key.Name}: {(at.Key.Text ? rule.MarkerAtUse : rule.Marker)}"
                + (assigned ? $" To set it, assign a new {InScope("Secret")}(\"{at.Key.Name}\", text)." : ""));
        }
    }

    // The [Secret] field of the build that this names, when this run makes it a Secret; else null.
    private IFieldSymbol? SecretField(IdentifierNameSyntax id) =>
        Typed.GetSymbolInfo(id).Symbol is IFieldSymbol { DeclaringSyntaxReferences: [var declared] } field && !_build.Outside.Contains(declared.SyntaxTree)
        && !(field.Type is { TypeKind: TypeKind.Error, Name: "Secret" })
        && field.GetAttributes().Any(a => a.AttributeClass is { TypeKind: TypeKind.Error, Name: "Secret" or "SecretAttribute" }) ? field : null;

    // `this.Pin` for `Pin`.
    private static ExpressionSyntax Whole(IdentifierNameSyntax id) => id.Parent is MemberAccessExpressionSyntax access && access.Name == id ? access : id;

    // `Pin != null`, `Pin is null`, `nameof(Pin)`: as right for a Secret. `Requires(() => Pin)` has a marker that says what to write.
    private static bool IsNullCheck(IdentifierNameSyntax id)
    {
        var whole = Whole(id);
        return whole.Parent switch
        {
            BinaryExpressionSyntax { RawKind: (int)SyntaxKind.EqualsExpression or (int)SyntaxKind.NotEqualsExpression } compared =>
                (compared.Left == whole ? compared.Right : compared.Left).IsKind(SyntaxKind.NullLiteralExpression),
            IsPatternExpressionSyntax { Pattern: ConstantPatternSyntax { Expression.RawKind: (int)SyntaxKind.NullLiteralExpression }
                or UnaryPatternSyntax { Pattern: ConstantPatternSyntax { Expression.RawKind: (int)SyntaxKind.NullLiteralExpression } } } => true,
            ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: "nameof" } } } => true,
            LambdaExpressionSyntax { Parent: ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax call } } => Syntax.InvokedName(call) == "Requires",
            _ => false,
        };
    }
}
