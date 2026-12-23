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
        if (TargetName(target) is { } own)
        {
            // `DependsOn((Restore))`, `DependsOn(Restore!)`, `DependsOn(targets: Restore)`: the name, less what is around it.
            if (target == argument.Expression && argument.NameColon is null) return false;
            if (inv.ArgumentList.ContainsDirectives) return Unreadable(inv, rule, name, argument);
            Edit(argument, n => ByName((ArgumentSyntax)n, own));
            EdgeApplied(inv, rule, name);
            return true;
        }

        if (target is not MemberAccessExpressionSyntax { Name: IdentifierNameSyntax member } access || ComponentOf(access.Expression) is not { } type || inv.ArgumentList.ContainsDirectives)
            return Unreadable(inv, rule, name, argument);

        var reference = $"nameof({type}.{member})";
        var resolves = TargetOf(type, member.Identifier.Text, out var why);
        if (resolves == Resolves.No)
        {
            Mark(inv, rule.Id, Outcome.Manual,
                $"{name}({argument}) names {Named(type, member)}, and {why}. Tamp's {name} takes one target by its name as written, so this call stops every run at start-up: "
                + $"once that target is on the build class, write .{name}({member}).");
            return true;
        }

        Edit(argument, n =>
        {
            // The type as it is after the rewrite: a rule may have requalified it.
            var visited = Plain(((ArgumentSyntax)n).Expression) is MemberAccessExpressionSyntax ma ? ComponentSyntax.TypedAs(ma.Expression) : null;
            return ByName((ArgumentSyntax)n, $"nameof({(visited ?? type).WithoutTrivia()}.{member.Identifier.Text})");
        });
        if (resolves == Resolves.Yes) EdgeApplied(inv, rule, name);
        else
            Mark(inv, rule.Id, Outcome.Assisted, $"{name}({argument}) became {name}({reference}). {why}, so the name resolves only once a Tamp-side {type} declares that target.");
        return true;
    }

    private static string Named(TypeSyntax type, IdentifierNameSyntax member) => $"{type}.{member}";

    // In a migrated build an argument the rewrite can't read may be a string or an array of names, which Tamp takes.
    private bool Unreadable(InvocationExpressionSyntax inv, MappingRule rule, string name, ArgumentSyntax argument)
    {
        if (_build.IsMigrated(Tree) && !IsMarked(inv, rule.Id)) return false;
        var written = argument.ToString();
        written = written.Contains('\n', StringComparison.Ordinal) ? "..." : written;
        Mark(inv, rule.Id, Outcome.Manual,
            $"{name}({written}) names its target in a way the rewrite can't read. Tamp's {name} takes one target by its name as written, so an expression, a local or a parameter here "
            + $"compiles and stops every run at start-up: write .{name}(<Target>) for a target of the build class, or .{name}(nameof(<Component>.<Target>)) for a component's.");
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

    // `X` or `this.X`, where X is a target of the build class; null for anything else, a local called X included.
    // A name declared somewhere this file doesn't show (another part, a base class) is taken to be one.
    private static string? TargetName(ExpressionSyntax expression)
    {
        var id = expression as IdentifierNameSyntax
            ?? (expression is MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax, Name: IdentifierNameSyntax member } ? member : null);
        if (id is null) return null;
        var declared = ComponentSyntax.Member(expression, id.Identifier.Text);
        if (declared is not null && !ComponentSyntax.IsTarget(declared)) return null;
        // The nearest declaration of a bare name is the member itself, or it hides the member.
        if (expression == id && ComponentSyntax.Variable(id) is { } variable && (variable.Type is null || variable.Type != declared)) return null;
        return expression.WithoutTrivia().ToString();
    }

    // The interface (or class) a target is reached through: `(I)this`, `this as I`, `From<I>()`, or a local,
    // parameter or member declared as I. Null when the syntax doesn't say, or says it of something but this build.
    private static TypeSyntax? ComponentOf(ExpressionSyntax receiver)
    {
        receiver = Plain(receiver);
        if (receiver is IdentifierNameSyntax id && ComponentSyntax.Variable(id) is null) return null; // a type, or a name from elsewhere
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
        var type = ReceiverType(receiver);
        if (type is NullableTypeSyntax nullable) type = nullable.ElementType;
        return type is IdentifierNameSyntax or QualifiedNameSyntax or AliasQualifiedNameSyntax && !type.ToString().Any(char.IsWhiteSpace) ? type : null;
    }

    private enum Resolves
    {
        /// <summary><c>nameof(I.Target)</c> compiles in the migrated build, and is that target's name.</summary>
        Yes,

        /// <summary>It does if a Tamp-side I has the target, which can't be seen from here.</summary>
        Unknown,

        /// <summary>The migrated build has no such target.</summary>
        No,
    }

    // Whether the migrated build has a type of this name with that target. `nameof(I.Target)` finds an inherited
    // member too, so what I's bases declare counts.
    private Resolves TargetOf(TypeSyntax type, string target, out string? why)
    {
        why = null;
        var simple = ComponentSyntax.SimpleName(type)!;
        if (_build.Components.NukeName(type) is { } component)
        {
            var bases = Components.TampClosure(component).Select(Components.Interface).OfType<ComponentInterface>().ToList();
            if (bases.Any(i => i.Target == target)) return Resolves.Yes;
            if (bases.Count == 0)
            {
                why = $"{simple} has no Tamp counterpart (components.unshipped)";
                return Resolves.No;
            }
            why = $"Tamp's {simple} has {(bases.Any(i => i.Target is not null) ? "only " + string.Join(", ", bases.Select(i => i.Target).OfType<string>()) : "no target")}";
            return Resolves.Unknown;
        }
        if (!_build.DeclaredTypes.Contains(simple))
        {
            why = $"{type} is not declared in this build and is not a component Tamp ships";
            return Resolves.Unknown;
        }
        if (_build.Components.UnshippedTarget(simple, target) is { } unshipped)
        {
            why = $"{simple} had it from {unshipped}, which has no Tamp counterpart (components.unshipped)";
            return Resolves.No;
        }
        return Resolves.Yes;
    }
}
