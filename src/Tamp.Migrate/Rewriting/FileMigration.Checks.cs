using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tamp.Migrate.Mapping;
using Tamp.Migrate.Report;

namespace Tamp.Migrate.Rewriting;

// Constructs that look like Tamp's and aren't, or that only their surroundings tell apart (#235).
internal sealed partial class FileMigration
{
    // The public names of Tamp's Solution: what `Solution.X` can be without NUKE's generated accessors.
    private static readonly HashSet<string> SolutionMembers = typeof(Solution).GetMembers().Select(m => m.Name).ToHashSet(StringComparer.Ordinal);

    // `Name = value` in an attribute.
    private static AttributeArgumentSyntax? Property(AttributeSyntax a, string name) =>
        a.ArgumentList?.Arguments.FirstOrDefault(x => x.NameEquals?.Name.Identifier.Text == name);

    // What a rule asks of a call besides its name: that it is on a target's definition; that the extension's namespace is imported.
    private bool Reaches(InvocationExpressionSyntax inv, MappingRule rule)
    {
        if (rule.OnDefinition && !IsDefinition(Syntax.Receiver(inv))) return false;
        return rule.Namespace is not { } ns || (_imports.Contains(ns) && !IsList(Syntax.Receiver(inv)));
    }

    // A value with methods of its own that hide an extension's: `List<T>.ForEach`.
    private bool IsList(ExpressionSyntax? receiver) => receiver is not null
        && ((Plain(receiver) is InvocationExpressionSyntax made && Syntax.InvokedName(made) == "ToList")
            || Model.GetTypeInfo(receiver).Type?.Name is "List" or "ImmutableList"
            || (Plain(receiver) is ObjectCreationExpressionSyntax created && ComponentSyntax.SimpleName(created.Type) == "List"));

    // The name is bound to something the build declares, unless that something is of NUKE's type of the name (`Partition Partition`).
    private bool IsBuildsOwn(IdentifierNameSyntax id, MappingRule rule)
    {
        if (id.Parent is MemberAccessExpressionSyntax { Expression: BaseExpressionSyntax or IdentifierNameSyntax { Identifier.Text: "NukeBuild" } } access && access.Name == id) return false;
        if (!IsBuildsOwn(id, id.Identifier.Text)) return false;
        return SyntaxFacts.IsInTypeOnlyContext(id)
            || !Visible(id).Any(s => Declaration(s).Type is { } type && ComponentSyntax.SimpleName(type) is { } name && rule.Names.Contains(name));
    }

    // What a name can be bound to where it is written. After `this.` and `base.` that is a member: a local of the same name
    // is not in the way of it.
    private IEnumerable<ISymbol> Visible(IdentifierNameSyntax id)
    {
        var name = id.Identifier.Text;
        if (id.Parent is not MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax or BaseExpressionSyntax } access || access.Name != id)
            return Model.LookupSymbols(id.SpanStart, name: name);
        var type = id.FirstAncestorOrSelf<TypeDeclarationSyntax>() is { } declaration ? Model.GetDeclaredSymbol(declaration) as INamedTypeSymbol : null;
        if (access.Expression is BaseExpressionSyntax) type = type?.BaseType;
        return type is null ? [] : Model.LookupSymbols(id.SpanStart, container: type, name: name);
    }

    // `RootDirectory` in an interface: NUKE's came from INukeBuild, and Tamp's interfaces have no base (#235). A member the
    // build declares under the name is the build's.
    private bool Qualified(IdentifierNameSyntax id, MappingRule rule)
    {
        if (!rule.InInterface.TryGetValue(id.Identifier.Text, out var to)) return false;
        var access = id.Parent as MemberAccessExpressionSyntax;
        if (access is not null && access.Name != id) access = null;
        if (access?.Expression is BaseExpressionSyntax) return false;
        if (access?.Expression is not IdentifierNameSyntax) // else NukeBuild.X: Identifier takes no other
        {
            if (id.FirstAncestorOrSelf<TypeDeclarationSyntax>() is not InterfaceDeclarationSyntax || IsBuildsOwn(id, id.Identifier.Text)) return false;
            if (id.Parent is NameColonSyntax or NameEqualsSyntax or AssignmentExpressionSyntax { Parent: InitializerExpressionSyntax }) return false;
        }
        Edit(access ?? (SyntaxNode)id, n => SyntaxFactory.ParseExpression(to).WithTriviaFrom(n));
        return true;
    }

    // `[Solution(GenerateProjects = true)]`: the argument goes, and so does what it generated.
    private void GeneratedProjects(AttributeSyntax a, MappingRule rule)
    {
        var on = Property(a, "GenerateProjects")!.Expression is not LiteralExpressionSyntax { RawKind: (int)SyntaxKind.FalseLiteralExpression };
        Edit(a, n =>
        {
            var attribute = (AttributeSyntax)n;
            var kept = attribute.ArgumentList!.Arguments.Remove(Property(attribute, "GenerateProjects")!);
            return attribute.WithArgumentList(kept.Count == 0 ? null : attribute.ArgumentList.WithArguments(kept));
        });
        if (on) Resolve(a, rule);
        else Site(a, rule, Outcome.Applied, null);
    }

    // `Solution.MyProject` where NUKE generated `MyProject`.
    private void GeneratedProjectRead(SyntaxNode site, ExpressionSyntax receiver, string name)
    {
        if (SolutionMembers.Contains(name) || MemberRules(name).Any()) return;
        if (Rules("attribute").FirstOrDefault(r => r.Handler == "generated-projects") is not { } rule) return;
        if (Named(Plain(receiver)) is not [var symbol]) return;
        var declared = symbol.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax().FirstAncestorOrSelf<MemberDeclarationSyntax>();
        if (declared?.AttributeLists.SelectMany(l => l.Attributes).Any(a => rule.Names.Contains(Syntax.AttributeName(a))
            && Property(a, "GenerateProjects") is { Expression: not LiteralExpressionSyntax { RawKind: (int)SyntaxKind.FalseLiteralExpression } }) != true) return;
        Mark(site, rule.Id, Outcome.Manual, $"NUKE generated {symbol.Name}.{name} from the solution; Tamp's Solution has no such member. For a project, write {symbol.Name}.GetProject(\"<name>\"), "
            + "with its name in the solution file (NUKE wrote _ for the characters a C# name can't have). It returns a SolutionProject (Name, Path, SolutionFolderPath), or null.");
    }

    // `interface IB : IA { new Target Zip => ...; }` with IA.Zip.
    private void RedeclaredTarget(PropertyDeclarationSyntax p)
    {
        if (!ComponentSyntax.IsTarget(p.Type) || p.ExplicitInterfaceSpecifier is not null || p.Parent is not InterfaceDeclarationSyntax owner) return;
        if (Rules("member").FirstOrDefault(r => r.Handler == "redeclared-target") is not { } rule || (_build.Migrated && !IsMarked(p, rule.Id))) return;
        if (_build.Components.RedeclaresTarget(owner, p.Identifier.Text)) Resolve(p, rule);
    }

    // ---------------------------------------------------------------- Execute<T>

    // NUKE's `Execute<T>(x => x.Target)` calls. Those in a `Main` that can take the command line are converted
    // (NukeMigrator.EntryPoint); any other is marked, because it doesn't compile against Tamp's Execute<T>(string[]).
    private void ExecuteCalls()
    {
        if (_mapping.Rules.FirstOrDefault(r => r.MatchKind == "entrypoint") is not { } rule) return;
        foreach (var group in Root.DescendantNodes().OfType<InvocationExpressionSyntax>().Where(IsNukesExecute).GroupBy(c => c.FirstAncestorOrSelf<MemberDeclarationSyntax>()))
        {
            var calls = group.ToList();
            var main = group.Key is MethodDeclarationSyntax { Identifier.Text: "Main" } m && m.Modifiers.Any(SyntaxKind.StaticKeyword) ? m : null;
            var parameter = main?.ParameterList.Parameters is [{ Type: ArrayTypeSyntax array } only] && array.ToString() is "string[]" or "String[]" ? only.Identifier.Text : null;
            var arguments = parameter ?? "args";
            var why =
                main is null ? "This isn't in Main, so the command line isn't at hand here"
                : main.ParameterList.Parameters.Count > 0 && parameter is null ? "Main has parameters other than one string[]"
                : calls.Any(c => c.ArgumentList.Arguments.Any(a => a.Expression is not LambdaExpressionSyntax)) ? "The default target isn't given as a lambda, so the rewrite can't read it"
                : calls.Any(c => c.ArgumentList.ContainsDirectives) ? "There is a preprocessor directive among its arguments"
                : calls.Any(c => c.Ancestors().TakeWhile(x => x != main).Any(x => x is LocalFunctionStatementSyntax f && f.Modifiers.Any(SyntaxKind.StaticKeyword)
                    || x is AnonymousFunctionExpressionSyntax l && l.Modifiers.Any(SyntaxKind.StaticKeyword))) ? "It is in a static function inside Main, which can't use Main's parameter"
                : parameter is not null && Written(main, parameter, []) ? $"Main changes {parameter}, or passes it to something that can. NUKE never looked at it and took the command line of the process, "
                    + $"so passing it here could run another target. Keep a copy from before the change (var commandLine = {parameter}.ToArray(); as the first statement) and pass that"
                : Taken(main, arguments, parameter is null) ? $"Main already uses the name {arguments} for something else"
                : null;
            if (why is not null)
                Mark(group.Key ?? (SyntaxNode)calls[0], rule, Outcome.Manual,
                    $"{why}. Tamp's Execute<T> takes the command line: pass Main's string[] parameter to it, Execute<T>(args), and mark the target NUKE ran by default .Default().");
            else
                EntryPoints.Add(new EntryPointCalls(main!, calls.Select(c => (c, c.ArgumentList.Arguments.Select(a => DefaultTarget.Read((LambdaExpressionSyntax)a.Expression)).ToList())).ToList(), arguments, parameter is null));
        }

        static bool Taken(MethodDeclarationSyntax main, string name, bool added) => added
            ? main.DescendantTokens().Any(t => t.IsKind(SyntaxKind.IdentifierToken) && t.ValueText == name)
            : ((SyntaxNode?)main.Body ?? main.ExpressionBody)!.DescendantNodes().OfType<ParameterSyntax>().Any(p => p.Identifier.Text == name);
    }

    // Is the array that `name` holds in this code, or the variable itself, changed there? Followed into the build's own
    // methods and into a variable that is the same array.
    private bool Written(SyntaxNode scope, string name, HashSet<(SyntaxNode, string)> seen)
    {
        if (!seen.Add((scope, name))) return false;
        return scope.DescendantNodes().OfType<IdentifierNameSyntax>().Any(id => id.Identifier.Text == name
            && !(id.Parent is MemberAccessExpressionSyntax of && of.Name == id) && id.Parent is not (NameColonSyntax or NameEqualsSyntax) && Changes(id));

        bool Changes(ExpressionSyntax use)
        {
            var element = false;
            while (true)
            {
                if (use.Parent is ParenthesizedExpressionSyntax or PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression }) use = (ExpressionSyntax)use.Parent;
                else if (use.Parent is ElementAccessExpressionSyntax at && at.Expression == use) (use, element) = (at, true);
                else break;
            }
            switch (use.Parent)
            {
                case AssignmentExpressionSyntax a when a.Left == use: return true;
                case AssignmentExpressionSyntax { Left: IdentifierNameSyntax same } when !element: return Written(scope, same.Identifier.Text, seen);
                case EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax same } when !element: return Written(scope, same.Identifier.Text, seen);
                case RefExpressionSyntax: return true;
                case ArgumentSyntax { Parent: TupleExpressionSyntax tuple }: return tuple.Ancestors().OfType<AssignmentExpressionSyntax>().Any(a => a.Left.Span.Contains(tuple.Span));
                case ArgumentSyntax argument when argument.RefKindKeyword.RawKind is (int)SyntaxKind.RefKeyword or (int)SyntaxKind.OutKeyword: return true;
                case ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax call } list } argument when !element:
                    return PassedOn(call, argument, list.Arguments.IndexOf(argument));
                case MemberAccessExpressionSyntax { Parent: InvocationExpressionSyntax call } member when !element && member.Expression == use:
                    return member.Name.Identifier.Text is "AsSpan" or "AsMemory" || Into(member.Name.Identifier.Text, m => m.IsExtension ? 0 : -1);
                default: return false;
            }
        }

        bool PassedOn(InvocationExpressionSyntax call, ArgumentSyntax argument, int index) => Syntax.InvokedName(call) switch
        {
            "Copy" or "ConstrainedCopy" when IsArray(call) => index > 0,
            "Sort" or "Reverse" or "Clear" or "Fill" when IsArray(call) => true,
            "CopyTo" or "Shuffle" or "AsSpan" or "AsMemory" => true,
            { } called => Into(called, m => argument.NameColon is { } named ? m.Parameters.IndexOf(p => p.Identifier.Text == named.Name.Identifier.Text)
                : index + (m.IsExtension && Syntax.Receiver(call) is { } receiver && !_build.DeclaredTypes.Contains(receiver.ToString()) ? 1 : 0)),
            _ => false,
        };

        bool Into(string method, Func<DeclaredMethod, int> parameter) => _build.Methods.TryGetValue(method, out var methods)
            && methods.Any(m => parameter(m) is >= 0 and var i && i < m.Parameters.Count && Written(m.Declaration, m.Parameters[i].Identifier.Text, seen));

        static bool IsArray(InvocationExpressionSyntax call) => Syntax.Receiver(call)?.ToString() is "Array" or "System.Array";
    }

    // Unqualified, or on NukeBuild or a build class; and for a build class. Any other `Execute<T>` is the user's or a library's.
    private bool IsNukesExecute(InvocationExpressionSyntax inv)
    {
        if (Syntax.InvokedName(inv) != "Execute" || Syntax.InvokedTypeArguments(inv)?.Arguments is not [var built] || !IsBuild(built, inv)) return false;
        var receiver = Syntax.Receiver(inv);
        if (receiver is null ? IsBuildsOwn(inv, "Execute")
            : !(receiver is IdentifierNameSyntax or MemberAccessExpressionSyntax && _build.IsBuildClass(receiver.ToString().Split('.')[^1]))) return false;
        var arguments = inv.ArgumentList.Arguments;
        if (arguments.All(a => a.Expression is LambdaExpressionSyntax)) return true;
        // Anything but Main's own array: in a NUKE build it can only be an expression that yields a target.
        return !_build.Migrated && !(arguments is [{ Expression: var passed }] && Named(passed) is [var symbol] && Declaration(symbol).Type is ArrayTypeSyntax);
    }

    // A build class, or a type parameter that has to be one.
    private bool IsBuild(TypeSyntax type, SyntaxNode at)
    {
        if (ComponentSyntax.SimpleName(type) is not { } name) return false;
        var constraint = at.Ancestors().SelectMany(a => a switch
        {
            MethodDeclarationSyntax m => m.ConstraintClauses,
            LocalFunctionStatementSyntax f => f.ConstraintClauses,
            TypeDeclarationSyntax t => t.ConstraintClauses,
            _ => default,
        }).FirstOrDefault(c => c.Name.Identifier.Text == name);
        return constraint is null ? _build.IsBuildClass(name)
            : constraint.Constraints.OfType<TypeConstraintSyntax>().Any(c => ComponentSyntax.SimpleName(c.Type) is { } required && _build.IsBuildClass(required));
    }
}
