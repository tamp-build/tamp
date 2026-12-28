using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tamp.Migrate.Mapping;
using Tamp.Migrate.Report;

namespace Tamp.Migrate.Rewriting;

// Target edges: the calls that name another target (`DependsOn`, `Before`, `After`, `Triggers`, `TriggeredBy`).
//
// NUKE's take `params Target[]` and find each target by its delegate, so any expression that evaluates to a
// target will do. Tamp's overload for one target reads its name off the argument as written
// ([CallerArgumentExpression]): `X` or `this.X`. Anything else compiles, and stops every run at start-up. Tamp's
// overload for several targets goes by the delegates, as NUKE does, so those calls stay as they are.
internal sealed partial class FileMigration
{
    /// <summary>
    /// A call with one argument that isn't a name Tamp reads. Rewritten to the name when the syntax gives it, else
    /// marked. False when the call is fine as written, and its own rule speaks for it.
    /// </summary>
    private bool EdgeTarget(InvocationExpressionSyntax inv, string name)
    {
        if (Rules("generic_invocation").FirstOrDefault(r => r.Handler == "component-target" && r.Names.Contains(name)) is not { } rule) return false;
        if (inv.ArgumentList.Arguments is not [var argument]) return false;

        var target = Plain(argument.Expression);
        if (target is LiteralExpressionSyntax or InterpolatedStringExpressionSyntax || IsNameof(target)) return false; // by name: Tamp's own form
        var access = target as MemberAccessExpressionSyntax;
        var member = (access?.Name as IdentifierNameSyntax)?.Identifier.Text;
        var type = member is null || inv.ArgumentList.ContainsDirectives ? null : ComponentOf(access!.Expression);
        string? why = null;
        var resolves = type is null ? Resolves.No : TargetOf(type, member!, target, out why);

        // `DateTime.Now.Before(tomorrow)` is somebody's extension method. A component's target can only be
        // meant for a definition, so that is read whatever the call is on.
        if (!IsDefinition(Syntax.Receiver(inv)) && resolves != Resolves.Yes) return false;

        if (type is null)
        {
            if (!IsTargetName(target, out var hidden)) return Unreadable(inv, rule, name, argument, hidden);
            // `DependsOn((Restore))`, `DependsOn(Restore!)`, `DependsOn(targets: Restore)`: the name, less what is around it.
            if (target == argument.Expression && argument.NameColon is null) return false;
            if (inv.ArgumentList.ContainsDirectives) return Unreadable(inv, rule, name, argument, null);
            Edit(argument, n => ByName((ArgumentSyntax)n, target.WithoutTrivia().ToString()));
            EdgeApplied(inv, rule, name);
            return true;
        }

        var reference = $"nameof({InTamp(type)}.{member})";
        if (resolves == Resolves.No)
        {
            Mark(inv, rule.Id, Outcome.Manual,
                $"{name}({argument}) names {type}.{member}, and {why}. Tamp's {name} takes one target by its name as written, so this call stops every run at start-up: "
                + $"once that target is on the build class, write .{name}({member}).");
            return true;
        }

        Edit(argument, n => ByName((ArgumentSyntax)n, reference));
        if (resolves == Resolves.Yes) EdgeApplied(inv, rule, name);
        else
            Mark(inv, rule.Id, Outcome.Assisted, $"{name}({argument}) became {name}({reference}). {why}, so check that the migrated build has this target: a name it doesn't have stops every run at start-up.");
        return true;
    }

    // In a migrated build an argument the rewrite can't read may be a string or an array of names, which Tamp takes.
    private bool Unreadable(InvocationExpressionSyntax inv, MappingRule rule, string name, ArgumentSyntax argument, string? why)
    {
        if (_migrated && !IsMarked(inv, rule.Id)) return false;
        var written = argument.ToString();
        written = written.Contains('\n', StringComparison.Ordinal) ? "..." : written;
        Mark(inv, rule.Id, Outcome.Manual,
            $"{name}({written}) names its target in a way the rewrite can't read{(why is null ? "" : $": {why}")}. Tamp's {name} takes one target by its name as written, so an expression, or a local, parameter or field "
            + $"that holds a target, stops every run at start-up or names another target: write .{name}(<Target>) for a target of the build class, or .{name}(nameof(<Component>.<Target>)) for a component's.");
        return true;
    }

    // The output is the plain call, so a marker about it is the plain call's rule: a second run finds it there.
    private void EdgeApplied(InvocationExpressionSyntax inv, MappingRule rule, string name)
    {
        if (!Rules("invocation").Where(r => r.Since is not null && r.Names.Contains(name)).Any(r => MarkedForOlderTamp(inv, r, name)))
            Site(inv, rule, Outcome.Applied, null);
    }

    private static ArgumentSyntax ByName(ArgumentSyntax argument, string name) =>
        SyntaxFactory.Argument(SyntaxFactory.ParseExpression(name))
            .WithLeadingTrivia(argument.GetLeadingTrivia().AddRange(Syntax.InnerComments(argument)))
            .WithTrailingTrivia(argument.GetTrailingTrivia());

    // An expression without what changes nothing about its value: parentheses and `!`.
    private static ExpressionSyntax Plain(ExpressionSyntax expression) => expression switch
    {
        ParenthesizedExpressionSyntax p => Plain(p.Expression),
        PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression } s => Plain(s.Operand),
        _ => expression,
    };

    private static bool IsNameof(ExpressionSyntax expression) =>
        expression is InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: "nameof" } };

    // `X` or `this.X`, where X is a target: what the name is bound to, by C#'s own scoping, is a property of type
    // Target without a setter. A local, a parameter or a field holds a target under a name that isn't the
    // target's, and may even hide one of that name.
    private bool IsTargetName(ExpressionSyntax expression, out string? why)
    {
        why = null;
        if (Named(expression) is not { } symbols) return false;
        var name = expression is MemberAccessExpressionSyntax ma ? ma.Name.ToString() : expression.ToString();
        if (symbols.Count > 0)
        {
            if (symbols.All(s => s is IPropertySymbol { IsStatic: false, SetMethod: null } && Declaration(s).Type is { } type && IsNamed(type, "Target"))) return true;
            why = $"{name} is {symbols[0] switch
            {
                ILocalSymbol => "a local variable",
                IParameterSymbol => "a parameter",
                IFieldSymbol => "a field",
                IPropertySymbol => "a property, but not a read-only one of type Target",
                _ => "not a target",
            }}";
            return false;
        }
        // Inside an interface of the build's own that extends a component: the component's target.
        if (expression.FirstAncestorOrSelf<TypeDeclarationSyntax>() is { } owner && _build.Components.TargetOf(owner, name) is { Found: true }) return true;
        why = $"no target {name} that the rewrite can see is declared in the build";
        return false;
    }

    // What `X` or `this.X` is bound to among what the build declares: nothing of NUKE's is referenced, so an empty
    // list is a name from elsewhere. Null when the expression is neither form.
    private IReadOnlyList<ISymbol>? Named(ExpressionSyntax expression)
    {
        switch (expression)
        {
            case IdentifierNameSyntax id:
                return ModelOf(id).LookupSymbols(id.SpanStart, name: id.Identifier.Text);
            case MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax, Name: IdentifierNameSyntax member }
                when expression.FirstAncestorOrSelf<TypeDeclarationSyntax>() is { } type && ModelOf(type).GetDeclaredSymbol(type) is { } container:
                return ModelOf(expression).LookupSymbols(expression.SpanStart, container, member.Identifier.Text);
            default:
                return null;
        }
    }

    private SemanticModel Model => _model ??= _build.Declarations.GetSemanticModel(Tree);
    private SemanticModel? _model;

    // A helper method of the build's may be in another file.
    private SemanticModel ModelOf(SyntaxNode node) => node.SyntaxTree == Tree ? Model : _build.Declarations.GetSemanticModel(node.SyntaxTree);

    // How the source declares a symbol: the type as written (`var` gives none), and the value it starts with.
    private static (TypeSyntax? Type, ExpressionSyntax? Value) Declaration(ISymbol symbol) =>
        symbol.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() switch
        {
            VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax d } v => (d.Type.IsVar ? null : d.Type, v.Initializer?.Value),
            ParameterSyntax p => (p.Type, null),
            PropertyDeclarationSyntax p => (p.Type, p.ExpressionBody?.Expression),
            SingleVariableDesignationSyntax { Parent: DeclarationPatternSyntax pattern } => (pattern.Type, null),
            SingleVariableDesignationSyntax { Parent: DeclarationExpressionSyntax { Type.IsVar: false } declared } => (declared.Type, null),
            ForEachStatementSyntax { Type.IsVar: false } each => (each.Type, null),
            _ => (null, null),
        };

    private static bool IsNamed(TypeSyntax? type, string name) => type is not null && ComponentSyntax.SimpleName(type) == name;

    // Whether an expression is a target's definition, the thing NUKE's and Tamp's DSL methods are called on: the `_`
    // of a target, anything declared as ITargetDefinition, and what a chain of calls on one returns.
    private bool IsDefinition(ExpressionSyntax? expression)
    {
        switch (expression is null ? null : Plain(expression))
        {
            case IdentifierNameSyntax id:
                return ModelOf(id).LookupSymbols(id.SpanStart, name: id.Identifier.Text) is [var symbol] && IsDefinition(symbol);
            case InvocationExpressionSyntax inv:
                if (Syntax.Receiver(inv) is { } receiver && IsDefinition(receiver)) return true;
                return Syntax.InvokedName(inv) is { } name && _build.Methods.TryGetValue(name, out var methods)
                    && methods.Any(m => IsNamed(m.Returns, "ITargetDefinition")
                        || (m.Returns is IdentifierNameSyntax && inv.ArgumentList.Arguments.Any(a => IsDefinition(a.Expression))));
            case AssignmentExpressionSyntax assignment: return IsDefinition(assignment.Right);
            case ConditionalExpressionSyntax either: return IsDefinition(either.WhenTrue) || IsDefinition(either.WhenFalse);
            case CastExpressionSyntax cast: return IsNamed(cast.Type, "ITargetDefinition");
            default: return false;
        }
    }

    private bool IsDefinition(ISymbol symbol)
    {
        var (type, value) = Declaration(symbol);
        if (type is not null) return IsNamed(type, "ITargetDefinition");
        if (symbol is ILocalSymbol) return IsDefinition(value);
        return symbol is IParameterSymbol
            && symbol.DeclaringSyntaxReferences[0].GetSyntax().FirstAncestorOrSelf<LambdaExpressionSyntax>() is { } lambda && DefinesTarget(lambda);
    }

    // `_ => ...` where a Target is expected, or where a method that takes a definition's configuration expects one.
    private bool DefinesTarget(ExpressionSyntax lambda)
    {
        switch (lambda.Parent)
        {
            case ParenthesizedExpressionSyntax or ConditionalExpressionSyntax: return DefinesTarget((ExpressionSyntax)lambda.Parent);
            case CastExpressionSyntax cast: return IsNamed(cast.Type, "Target");
            case AssignmentExpressionSyntax { Left: var left } when Named(left) is [var assigned]: return IsNamed(Declaration(assigned).Type, "Target");
            case EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declared } }: return IsNamed(declared.Type, "Target");
            case ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax inv } }:
                return IsDefinition(Syntax.Receiver(inv))
                    || (Syntax.InvokedName(inv) is { } name && _build.Methods.TryGetValue(name, out var methods)
                        && methods.Any(m => m.Parameters.Any(p => IsNamed(p.Type, "Target") || p.Type?.ToString().Contains("ITargetDefinition", StringComparison.Ordinal) == true)));
            case ArrowExpressionClauseSyntax or ReturnStatementSyntax or EqualsValueClauseSyntax:
                var owner = lambda.Ancestors().FirstOrDefault(a => a is MemberDeclarationSyntax or LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax);
                return IsNamed(owner switch { PropertyDeclarationSyntax p => p.Type, MethodDeclarationSyntax m => m.ReturnType, LocalFunctionStatementSyntax f => f.ReturnType, _ => null }, "Target");
            default: return false;
        }
    }

    // The interface (or class) a target is reached through: `(I)this`, `this as I`, `From<I>()`, or a local,
    // parameter or member of this file declared as I. Null when the syntax doesn't say, or says it of something
    // but this build.
    private TypeSyntax? ComponentOf(ExpressionSyntax receiver)
    {
        receiver = Plain(receiver);
        TypeSyntax? type;
        if (Named(receiver) is { } symbols)
        {
            if (symbols is not [var symbol] || symbol.DeclaringSyntaxReferences.All(r => r.SyntaxTree != Tree)) return null;
            var (declared, value) = Declaration(symbol);
            type = declared ?? (value is null ? null : ComponentSyntax.TypedAs(value));
        }
        else
        {
            var converted = receiver switch
            {
                CastExpressionSyntax cast => cast.Expression,
                BinaryExpressionSyntax asCast when asCast.IsKind(SyntaxKind.AsExpression) => asCast.Left,
                _ => null,
            };
            while (converted is not null and not ThisExpressionSyntax)
            {
                if (Plain(converted) is var inner && inner != converted) converted = inner;
                else if (converted is CastExpressionSyntax cast) converted = cast.Expression;
                else return null;
            }
            type = ComponentSyntax.TypedAs(receiver);
        }
        if (type is NullableTypeSyntax nullable) type = nullable.ElementType;
        return type is IdentifierNameSyntax or QualifiedNameSyntax or AliasQualifiedNameSyntax && !type.ToString().Any(c => char.IsWhiteSpace(c) || c == '<') ? type : null;
    }

    // The type's name in the migrated build: `Nuke.Components.ICompile` is Tamp's by then, wherever it is written.
    private string InTamp(TypeSyntax type) =>
        type is QualifiedNameSyntax { Left: var left, Right: var right } && _build.Components.IsNukeNamespace(left) && Components.Interface(right.Identifier.Text) is not null
            ? $"{(left.ToString().StartsWith("global::", StringComparison.Ordinal) ? "global::" : "")}{Components.Namespace}.{right}"
            : type.WithoutTrivia().ToString();

    private enum Resolves
    {
        /// <summary><c>nameof(I.Target)</c> compiles in the migrated build, and is that target's name.</summary>
        Yes,

        /// <summary>It does if a Tamp-side I has the target, which can't be seen from here.</summary>
        Unknown,

        /// <summary>The migrated build has no such target.</summary>
        No,
    }

    // Whether the migrated build has a type of this name with that target, and a class with the type. `nameof(I.Target)`
    // finds an inherited member too, so what I's bases declare counts.
    private Resolves TargetOf(TypeSyntax type, string target, SyntaxNode at, out string? why)
    {
        why = null;
        var index = _build.Components;
        var named = index.Unaliased(type);
        var name = named == type ? $"{type}" : $"{type} ({named})";
        var part = at.FirstAncestorOrSelf<TypeDeclarationSyntax>();
        if (index.NukeName(named) is { } component)
        {
            var bases = Components.TampClosure(component).Select(Components.Interface).OfType<ComponentInterface>().ToList();
            if (bases.Count == 0)
            {
                why = $"{(named == type ? component : name)} has no Tamp counterpart (components.unshipped)";
                return Resolves.No;
            }
            if (bases.All(i => i.Target != target))
            {
                why = $"Tamp's {component} has {(bases.Any(i => i.Target is not null) ? "only " + string.Join(", ", bases.Select(i => i.Target).OfType<string>()) : "no target")}";
                return Resolves.Unknown;
            }
        }
        else if (part is null || index.TargetOf(part, named, target) is not { } declared)
        {
            why = $"{name} is not declared in this build and is not a component Tamp ships";
            return Resolves.Unknown;
        }
        else if (!declared.Found)
        {
            why = declared.Unshipped is { } unshipped
                ? $"{name} had it from {unshipped}, which has no Tamp counterpart (components.unshipped)"
                : $"{name} has no target {target} that the rewrite can see";
            return declared.Unshipped is null ? Resolves.Unknown : Resolves.No;
        }
        if (part is not null && index.HasImplementation(part, named)) return Resolves.Yes;
        why = $"No class of this build that the rewrite can see has {name}";
        return Resolves.Unknown;
    }

    // ---------------------------------------------------------------- what a target runs, and what it produces

    // Before 1.22.0 Tamp ran a target's bodies by kind, not as written: code, then async code, then the commands that
    // bodies return, then the ones async bodies return (tamp-build/tamp#280).
    private enum Body { Code, AsyncCode, Commands, AsyncCommands }

    private List<ToolFamily> _families = [];

    // One marker for a target whose bodies run in another order than NUKE's, which is the order they are written in.
    // Only for a build pinned to a Tamp that does so.
    private void ExecutesOrder()
    {
        if (Rules("invocation").FirstOrDefault(r => r.Handler == "executes-order") is not { Since: { } since } rule || !IsForOlderTamp(since)) return;
        foreach (var target in Root.DescendantNodes().OfType<MemberDeclarationSyntax>().Where(m => m is not (TypeDeclarationSyntax or BaseNamespaceDeclarationSyntax)))
        {
            var bodies = AddedBodies(target).OrderBy(b => b.At).ToList();
            var moved = bodies.FirstOrDefault(b => bodies.Any(later => later.At > b.At && later.Kind < b.Kind && !Exclusive(b.Call, later.Call)));
            if (moved.Call is not null && IsNukesByName(moved.Call, rule, "Executes")) Resolve(moved.Call, rule, rewritten: false);
        }
    }

    // The bodies a member gives a target, each with the call in it that adds it: `Executes`, or a method of the build's
    // that takes a definition and returns one. That method's bodies are all at the call: their own order is its marker's.
    private IEnumerable<(InvocationExpressionSyntax Call, int At, Body Kind)> AddedBodies(SyntaxNode member)
    {
        foreach (var inv in member.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (Syntax.InvokedName(inv) == "Executes" && IsDefinition(Syntax.Receiver(inv)))
            {
                foreach (var a in inv.ArgumentList.Arguments) yield return (inv, a.SpanStart, Kind(a.Expression));
            }
            else
            {
                foreach (var kind in Helpers(inv).SelectMany(KindsOf).Distinct()) yield return (inv, inv.ArgumentList.SpanStart, kind);
            }
        }
    }

    // The build's methods a call can be to, when it gives a definition back. Overloads aren't told apart.
    private IEnumerable<SyntaxNode> Helpers(InvocationExpressionSyntax inv) =>
        Syntax.InvokedName(inv) is { } name && _build.Methods.TryGetValue(name, out var methods) && IsDefinition(inv)
            ? methods.Where(m => IsNamed(m.Returns, "ITargetDefinition")).Select(m => m.Declaration) : [];

    // The kinds of body a method adds, itself or through the methods it calls. Each method is read once for the whole
    // build: helpers that call each other are many paths and few methods.
    private IEnumerable<Body> KindsOf(SyntaxNode method)
    {
        var reached = new HashSet<SyntaxNode> { method };
        var next = new Queue<SyntaxNode>(reached);
        var kinds = new HashSet<Body>();
        while (next.TryDequeue(out var at))
        {
            var (own, calls) = OwnKinds(at);
            kinds.UnionWith(own);
            foreach (var call in calls.Where(reached.Add)) next.Enqueue(call);
        }
        return kinds;
    }

    private (List<Body> Own, List<SyntaxNode> Calls) OwnKinds(SyntaxNode method)
    {
        if (_build.AddedKinds.TryGetValue(method, out var known)) return ((List<Body>, List<SyntaxNode>))known;
        var calls = method.DescendantNodes().OfType<InvocationExpressionSyntax>().ToList();
        var own = calls.Where(c => Syntax.InvokedName(c) == "Executes" && IsDefinition(Syntax.Receiver(c)))
            .SelectMany(c => c.ArgumentList.Arguments).Select(a => Kind(a.Expression)).Distinct().ToList();
        var result = (own, calls.Where(c => Syntax.InvokedName(c) != "Executes").SelectMany(Helpers).Distinct().ToList());
        _build.AddedKinds[method] = result;
        return result;
    }

    // At most one of the two calls is made: they are in different branches, or the first one returns.
    private static bool Exclusive(InvocationExpressionSyntax first, InvocationExpressionSyntax second)
    {
        if (first.Ancestors().OfType<ReturnStatementSyntax>().FirstOrDefault() is { } returns && !returns.Span.Contains(second.Span)
            && returns.Ancestors().FirstOrDefault(IsFunction) == second.Ancestors().FirstOrDefault(IsFunction)) return true;
        var shared = first.Ancestors().First(a => a.Span.Contains(second.Span));
        SyntaxNode Under(SyntaxNode call) => call.AncestorsAndSelf().First(a => a.Parent == shared);
        return shared switch
        {
            IfStatementSyntax or SwitchStatementSyntax or SwitchExpressionSyntax => true,
            ConditionalExpressionSyntax either => Under(first) != either.Condition,
            _ => false,
        };

        static bool IsFunction(SyntaxNode n) => n is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or MemberDeclarationSyntax;
    }

    private Body Kind(ExpressionSyntax body)
    {
        switch (Plain(body))
        {
            case CastExpressionSyntax cast: return Kind(cast.Expression);
            case AnonymousFunctionExpressionSyntax function:
                var results = function.ExpressionBody is { } only ? [only]
                    : function.Block!.DescendantNodes(n => n is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax))
                        .OfType<ReturnStatementSyntax>().Select(r => r.Expression).OfType<ExpressionSyntax>().ToList();
                var kind = results.Select(Result).DefaultIfEmpty(Body.Code).Max();
                return function.AsyncKeyword == default ? kind : kind >= Body.Commands ? Body.AsyncCommands : Body.AsyncCode;
            case IdentifierNameSyntax or MemberAccessExpressionSyntax: // a method group
                return Returned(Plain(body) is MemberAccessExpressionSyntax ma ? ma.Name.Identifier.Text : body.ToString());
            default: return Body.Code;
        }
    }

    // What a body's result makes it. A NUKE tool call that is the result is, or once ported will be, a command.
    private Body Result(ExpressionSyntax result)
    {
        switch (Plain(result))
        {
            case AwaitExpressionSyntax awaited: return Result(awaited.Expression) >= Body.Commands ? Body.Commands : Body.Code;
            case ConditionalExpressionSyntax either: return (Body)Math.Max((int)Result(either.WhenTrue), (int)Result(either.WhenFalse));
            case ImplicitArrayCreationExpressionSyntax array: return array.Initializer.Expressions.Select(Result).DefaultIfEmpty(Body.Code).Max();
            case ArrayCreationExpressionSyntax { Initializer: { } items }: return items.Expressions.Select(Result).DefaultIfEmpty(Body.Code).Max();
            case InvocationExpressionSyntax inv when Syntax.InvokedName(inv) is { } name:
                var receiver = (Syntax.Receiver(inv) as IdentifierNameSyntax)?.Identifier.Text;
                if (receiver is null && Syntax.Receiver(inv) is null)
                {
                    if (_build.ToolFields.Contains(name) || _families.Any(f => f.Verbs.ContainsKey(name) || name.StartsWith(f.VerbPrefix, StringComparison.Ordinal))) return Body.Commands;
                }
                else if (receiver is not null && (_mapping.Tools.Any(t => t.NukeClass == receiver || t.Facade == receiver) || (name == "Plan" && _build.ToolFields.Contains(receiver)))) return Body.Commands;
                if (name is "Select" or "SelectMany" && inv.ArgumentList.Arguments is [{ Expression: LambdaExpressionSyntax each }]) return Kind(each);
                if (receiver == "Task") return Body.AsyncCode;
                return Returned(name);
            default: return Body.Code;
        }
    }

    private Body Returned(string method)
    {
        if (!_build.Methods.TryGetValue(method, out var methods)) return method.EndsWith("Async", StringComparison.Ordinal) ? Body.AsyncCode : Body.Code;
        var types = methods.Select(m => m.Returns.ToString()).ToList();
        var commands = types.Any(t => t.Contains(nameof(CommandPlan), StringComparison.Ordinal));
        return types.Any(t => t.Contains("Task", StringComparison.Ordinal)) ? commands ? Body.AsyncCommands : Body.AsyncCode : commands ? Body.Commands : Body.Code;
    }

    // `.Produces(RootDirectory.Parent / "out" / "*.zip")`: Tamp records an output by its path under the root, so it
    // records nothing for one that isn't. Only what the call itself shows; a path kept in a property isn't followed.
    private bool ProducesOutside(InvocationExpressionSyntax inv)
    {
        if (Rules("invocation").FirstOrDefault(r => r.Handler == "produces-outside-root" && r.Names.Contains(Syntax.InvokedName(inv)!)) is not { } rule) return false;
        if (!inv.ArgumentList.Arguments.Any(a => Outside(a.Expression)) || !IsNukes(inv, rule, "Produces")) return false;
        Resolve(inv, rule);
        return true;

        static bool Outside(ExpressionSyntax path)
        {
            // The segments, first to last: `root / "a" / "b"`.
            var segments = new List<ExpressionSyntax>();
            for (path = Plain(path); path is BinaryExpressionSyntax slash && slash.IsKind(SyntaxKind.DivideExpression); path = Plain(slash.Left)) segments.Insert(0, Plain(slash.Right));
            if (path is CastExpressionSyntax cast) path = Plain(cast.Expression);
            if (path.ToString() is "RootDirectory.Parent" or "Path.GetTempPath()" or "System.IO.Path.GetTempPath()") return true;
            if (path.ToString() != "RootDirectory") return false;
            var depth = 0;
            foreach (var segment in segments)
            {
                if (segment is not LiteralExpressionSyntax literal) return false;
                foreach (var step in literal.Token.ValueText.Split('/', '\\'))
                {
                    if (step == "..") depth--;
                    else if (step is not ("" or ".")) depth++;
                    if (depth < 0) return true;
                }
            }
            return false;
        }
    }
}
