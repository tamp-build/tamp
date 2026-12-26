using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tamp.Migrate.Mapping;
using Tamp.Migrate.Report;

namespace Tamp.Migrate.Rewriting;

// A [Parameter] that NUKE gave a value and Tamp can't (#366). NUKE converts with the type's TypeConverter, and takes an array of
// anything it converts; ParameterBinder knows strings, bools, enums and .NET's IConvertible types. It compiles and starts, and stops
// when somebody gives a value.
internal sealed partial class FileMigration
{
    // Who makes a value of the type from text. Unknown: a type whose source isn't read (another project's, a package's).
    private enum ReadBy { Tamp, OnlyNuke, Neither, Unknown }

    // True when it is one, marked now or before.
    private bool ParameterType(AttributeSyntax a, MemberDeclarationSyntax? member, MappingRule rule)
    {
        if (_migrated && !IsMarked(a, rule.Id)) return false;
        if (member switch { FieldDeclarationSyntax f => f.Declaration.Type, PropertyDeclarationSyntax p => p.Type, _ => null } is not { } written) return false;
        var type = written is NullableTypeSyntax nullable ? nullable.ElementType : written;
        var element = type is ArrayTypeSyntax { RankSpecifiers: [{ Rank: 1 }] } array ? array.ElementType : null;
        if (element is null ? Reads(type, rule) != ReadBy.OnlyNuke : Reads(element, rule) == ReadBy.Neither) return false;

        foreach (var name in DeclaredNames(member))
        {
            var text = name + "Text";
            var nukes = Names(a, name, out _);
            var names = nukes is null ? "" : $"(Name = \"{FreeSwitch(nukes)}\", EnvironmentVariable = \"{nukes.NukeVariable}\")";
            var how = element is not null ? Split(a, nukes is null ? ".." : FreeSwitch(nukes), text)
                : type.ToString() is "object" ? "convert that where it is used."
                : $"make {name} a property with its default where {text} is null, and else " + (ComponentSyntax.SimpleName(type) == "AbsolutePath"
                    ? $"{InScope("AbsolutePath")}.Create({text})."
                    : $"({type}) System.ComponentModel.TypeDescriptor.GetConverter(typeof({type})).ConvertFromInvariantString({text}), which is what NUKE did."
                        + (Typed.GetTypeInfo(type).Type is { DeclaringSyntaxReferences.IsEmpty: false } ? " If its values are a fixed set of names, make it an enum instead: Tamp reads those." : ""));
            Mark(a, rule.Id, Outcome.Assisted, $"{name}: {rule.Marker!.Replace("{type}", type.ToString(), StringComparison.Ordinal)} Take the text, [Parameter{names}] readonly string {text}, and {how}");
        }
        return true;
    }

    // `--feeds a b` was a list of two; Tamp takes one value.
    private static string Split(AttributeSyntax a, string option, string text)
    {
        var (set, separator) = ParameterNames.Argument(a, "Separator");
        if (set && separator is not { Length: 1 }) return $"split it where {text} is used, at the Separator that the attribute gives.";
        return $"split it: {text}?.Split('{(separator is "'" or "\\" ? "\\" : "")}{separator ?? " "}')."
            + (separator is null ? $" Give a list as one value in quotes, \"a b\": NUKE also took several (--{option} a b), and Tamp takes the second for a target. From the environment, NUKE took the whole value as one item." : "");
    }

    private ReadBy Reads(TypeSyntax written, MappingRule rule)
    {
        var type = Typed.GetTypeInfo(written).Type;
        if (written is NullableTypeSyntax { ElementType: var inner }) return Reads(inner, rule);
        if (type is null or { TypeKind: TypeKind.Error })
        {
            var name = Syntax.WithoutGlobal(written.ToString());
            if (_aliasTargets.TryGetValue(name, out var target)) name = target;
            return rule.Types.Any(t => t == name || (t.EndsWith("." + name, StringComparison.Ordinal) && _imports.Contains(t[..^(name.Length + 1)]))) ? ReadBy.OnlyNuke : ReadBy.Unknown;
        }
        if (type.TypeKind == TypeKind.Enum || (type.SpecialType != SpecialType.None && type.AllInterfaces.Any(i => i.ToDisplayString() == "System.IConvertible"))) return ReadBy.Tamp;
        if (type is not INamedTypeSymbol) return ReadBy.Neither;
        if (type.DeclaringSyntaxReferences.IsEmpty)
            return rule.Types.Contains($"{type.ContainingNamespace.ToDisplayString()}.{type.MetadataName}") && type.ContainingType is null ? ReadBy.OnlyNuke : ReadBy.Neither;

        // Tamp's enum takes the place of the template's Configuration, and the marker on any other Enumeration says to make it an enum.
        if (_build.OwnAttributes.IsTemplateConfiguration(type) || _build.OwnAttributes.BaseOf(type) is not null) return ReadBy.Tamp;
        for (var at = type; at is { DeclaringSyntaxReferences.IsEmpty: false }; at = at.BaseType)
            if (at.GetAttributes().Any(x => x.AttributeClass?.ToDisplayString() == "System.ComponentModel.TypeConverterAttribute")) return ReadBy.OnlyNuke;
        return ReadBy.Neither;
    }
}
