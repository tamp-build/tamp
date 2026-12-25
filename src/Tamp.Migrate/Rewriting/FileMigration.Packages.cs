using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Tamp.Migrate.Rewriting;

// A member of a type from another package (#346). No package is referenced here, so C# can't bind `repo.Tags`; but where `repo` is
// declared as LibGit2Sharp's Repository, the name of that type says enough: NUKE has none of the name.
internal sealed partial class FileMigration
{
    // NUKE's types that no row of the mapping names, a variable of which can be in a build. (Its static classes can't be a value's type.)
    private static readonly HashSet<string> OtherNukeTypes = new(StringComparer.Ordinal)
    {
        "ITargetDefinition", "Configuration", "InstalledPackage", "DotNetVerbosity", "HttpResponseException", "InMemorySink", "IHostTheme",
    };

    /// <summary>The call or the read is on a value whose declared type is known not to be NUKE's.</summary>
    private bool IsAnotherPackages(SyntaxNode node)
    {
        if (node is IdentifierNameSyntax { Parent: ExpressionColonSyntax or NameColonSyntax } read && read.FirstAncestorOrSelf<RecursivePatternSyntax>() is { } pattern)
            return IsAnotherPackages(Typed.GetTypeInfo(pattern).ConvertedType);
        var receiver = node switch
        {
            InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax called } => called.Expression,
            InvocationExpressionSyntax { Expression: MemberBindingExpressionSyntax } => Accessed(node),
            MemberAccessExpressionSyntax access => access.Expression,
            MemberBindingExpressionSyntax => Accessed(node),
            _ => null,
        };
        if (receiver is null) return false;
        // A value, not `Log` in `Log.Information(..)`: that reads as a type nobody knows as well.
        var plain = Plain(receiver);
        return (plain is BaseObjectCreationExpressionSyntax or CastExpressionSyntax
                || Typed.GetSymbolInfo(plain).Symbol is ILocalSymbol or IParameterSymbol or IFieldSymbol or IPropertySymbol or IMethodSymbol or IRangeVariableSymbol)
            && IsAnotherPackages(Typed.GetTypeInfo(plain).Type);
    }

    // `x` in `x?.Name`: the conditional access that the binding is on the right of.
    private static ExpressionSyntax? Accessed(SyntaxNode binding) =>
        binding.Ancestors().OfType<ConditionalAccessExpressionSyntax>().FirstOrDefault(c => c.WhenNotNull.Span.Contains(binding.Span))?.Expression;

    private bool IsAnotherPackages(ITypeSymbol? type)
    {
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T, TypeArguments: [var of] }) type = of;
        if (type is not INamedTypeSymbol { TypeKind: TypeKind.Error, Name.Length: > 0 } named) return false;

        // Written with its namespace. A name that starts with an alias is as good as the alias.
        if (named.ContainingSymbol is INamespaceSymbol { IsGlobalNamespace: false } or INamedTypeSymbol)
        {
            var first = named.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat).Split('.')[0];
            return first is not ("Nuke" or "Tamp" or "") && !_aliasTargets.ContainsKey(first) && !_build.DeclaredNamespaces.Any(n => n.Split('.')[0] == first);
        }
        // By its name alone: one that NUKE doesn't have, in a file that imports something it can come from.
        return !IsNameOfNukeOrTamp(named.Name) && _imports.Any(IsAnotherPackagesNamespace) && !_imports.Any(IsPerhapsBuiltOnNuke);
    }

    private bool IsNameOfNukeOrTamp(string name) => OtherNukeTypes.Contains(name) || _mapping.NamesOfNuke.Contains(name)
        || (_mapping.Tools.Any(t => name.StartsWith(t.VerbPrefix, StringComparison.Ordinal)) && name.EndsWith("Settings", StringComparison.Ordinal));

    private bool IsAnotherPackagesNamespace(string ns) => ns.Split('.')[0] is not ("Nuke" or "Tamp" or "System")
        && !_build.DeclaredNamespaces.Any(n => n == ns || n.StartsWith(ns + ".", StringComparison.Ordinal));

    // `Acme.Nuke.Components`: a type of such a package can derive from one of NUKE's, and have its members.
    private bool IsPerhapsBuiltOnNuke(string ns) => !_mapping.IsNukeNamespace(ns) && ns.Split('.').Any(part => part.StartsWith("Nuke", StringComparison.Ordinal));
}
