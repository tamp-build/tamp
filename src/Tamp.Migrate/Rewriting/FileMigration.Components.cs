using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tamp.Migrate.Mapping;
using Tamp.Migrate.Report;

namespace Tamp.Migrate.Rewriting;

// The components handlers (ADR 0020; mapping.yaml's `components` section and the components.* rules).
// Tamp.Components keeps NUKE's interface names but not NUKE's surface: the dotnet bodies are separate
// IDotNet* interfaces, the IHaz* members are abstract, and the settings hooks don't exist. These handlers
// rewrite what has a Tamp counterpart and mark, at the member, what has none. What the build's types
// implement is worked out once, across files, by ComponentIndex.
internal sealed partial class FileMigration
{
    // A body interface is named by its simple name in this file, so the file needs the bodies using.
    private bool _componentBodies;

    private void NeedsBodies() => _build.BodiesNeeded = _componentBodies = true;

    // Qualified base-list entries a rename replaced whole: the qualifier rewrite leaves them alone.
    private readonly HashSet<SyntaxNode> _componentRenamed = [];

    private (int Major, string? Note)? _bodies;

    private ComponentMapping Components => _mapping.Components;

    private MappingRule? ComponentRule(string handler) => _mapping.Rules.FirstOrDefault(r => r.Handler == handler);

    private MappingRule? ComponentMembersRule => _mapping.Rules.FirstOrDefault(r => r.MatchKind == "component_member" && r.Handler is null);

    // The bodies package to reference: the wrapper family's major (--package-major, else its newest) when a
    // components package exists for it at --tamp-version, otherwise the nearest that does, with a note.
    private (int Major, string? Note) Bodies => _bodies ??= ResolveBodies();

    private (int Major, string? Note) ResolveBodies()
    {
        var wanted = _options.PackageMajor
            ?? _mapping.Tools.FirstOrDefault(t => t.Key == Components.BodiesTool)?.PackageMajors.DefaultIfEmpty(0).Max()
            ?? 0;
        var major = Components.BodiesMajor(wanted);
        var note = new StringBuilder();
        if (major != wanted)
            note.Append(System.Globalization.CultureInfo.InvariantCulture,
                $" Tamp.Components.NetCli has no V{wanted}: V{major} is referenced, and its bodies run dotnet through Tamp.NetCli.V{major}.");
        var version = _options.TampVersion ?? ToolVersion.Current;
        if (Components.BodiesMissingBefore(major, version) is { } since)
            note.Append(System.Globalization.CultureInfo.InvariantCulture,
                $" {Components.BodiesPackageFor(major)} first shipped in Tamp {since}, and this migration references Tamp {version}: no such package version exists, so the build project will not restore. Migrate with --tamp-version {since} or later, or with a --package-major whose components package that version has.");
        return (major, note.Length == 0 ? null : note.ToString());
    }

    /// <summary>The namespace of the <c>IDotNet*</c> bodies this migration uses.</summary>
    public string BodiesNamespace => Components.BodiesNamespaceFor(Bodies.Major);

    private string BodiesVersion(string text) =>
        text.Replace("{N}", Bodies.Major.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);

    private void AnalyseComponents()
    {
        if (!_build.Components.Active) return;
        foreach (var node in Root.DescendantNodes())
        {
            switch (node)
            {
                case TypeDeclarationSyntax t: ComponentType(t); break;
                case PropertyDeclarationSyntax or MethodDeclarationSyntax or FieldDeclarationSyntax: ComponentDeclaration((MemberDeclarationSyntax)node); break;
                case MemberAccessExpressionSyntax ma: ComponentRead(ma, ma.Expression, ma.Name.Identifier.Text); break;
                case ConditionalAccessExpressionSyntax ca
                    when ca.WhenNotNull.DescendantNodesAndSelf().OfType<MemberBindingExpressionSyntax>().FirstOrDefault() is { } binding:
                    ComponentRead(ca, ca.Expression, binding.Name.Identifier.Text);
                    break;
                case QualifiedNameSyntax q: ComponentQualifiedName(q); break;
                case IdentifierNameSyntax id: ComponentInheritedRead(id, id.Identifier.Text); break;
            }
        }
    }

    // ---------------------------------------------------------------- the base list, and the IHaz* members

    private void ComponentType(TypeDeclarationSyntax type)
    {
        var index = _build.Components;
        if (!index.Migrating) return;
        // `using Pub = Nuke.Components.IPublish;`: the identifier rules see `Pub`.
        foreach (var b in type.BaseList?.Types ?? default)
            if (index.Unaliased(b.Type) != b.Type && index.NukeName(b.Type) is { } hidden && Components.Interface(hidden) is null
                && Rules("identifier").FirstOrDefault(r => r.Names.Contains(hidden)) is { } rule)
                Mark(b, rule.Id, Outcome.Manual, UnshippedText(rule, hidden) ?? rule.Marker!);
        var plan = index.Plan(type);
        var bodies = ComponentRule("component-bodies");
        var renames = bodies is null || type.BaseList is null ? [] : type.BaseList.Types
            .Select(b => (Base: b, Interface: Components.Interface(index.NukeName(b.Type) ?? "")))
            .Where(x => x.Interface is { HasBody: true } i && ComponentSyntax.SimpleName(index.Unaliased(x.Base.Type)) == i.Name
                && !index.ImplementsPlan(type, i)) // a build that wrote the plan itself needs no body
            .ToList();
        var appends = bodies is null || plan is null ? [] : plan.Appends;

        if (bodies is not null && (renames.Count > 0 || appends.Count > 0))
        {
            var needsBodies = renames.Count > 0 || appends.Any(a => a.HasBody);
            var text = new StringBuilder();
            if (renames.Count > 0)
                text.Append(string.Join(", ", renames.Select(r => r.Interface!.Name))).Append(" -> ")
                    .Append(string.Join(", ", renames.Select(r => r.Interface!.To))).Append(" (").Append(Components.BodiesPackageFor(Bodies.Major)).Append("). ")
                    .Append(bodies.Marker);
            if (appends.Count > 0)
                text.Append(text.Length > 0 ? " " : "").Append("Added ").Append(string.Join(", ", appends.Select(a => a.To))).Append(": ").Append(plan!.AppendReason);
            if (needsBodies) text.Append(Bodies.Note);

            foreach (var (b, iface) in renames)
            {
                // A qualified entry has no using to lean on, nor has an alias, so it gets the body's full name.
                var qualified = b.Type is not IdentifierNameSyntax || index.Unaliased(b.Type) != b.Type;
                Edit(b.Type, n => (qualified
                    ? SyntaxFactory.ParseTypeName($"{BodiesNamespace}.{iface!.To}")
                    : SyntaxFactory.IdentifierName(iface!.To)).WithTriviaFrom(n));
                if (qualified) _componentRenamed.Add(b.Type);
                else NeedsBodies();
                Mark(b, bodies.Id, Outcome.Assisted, text.ToString());
            }
            if (appends.Count > 0)
            {
                var imported = index.Imports(Tree);
                var names = appends.Select(a => imported ? a.To : $"{(a.HasBody ? BodiesNamespace : Components.Namespace)}.{a.To}").ToList();
                Edit(type.BaseList!, n => ComponentSyntax.AppendBases((BaseListSyntax)n, names));
                Mark(type.BaseList!, bodies.Id, Outcome.Assisted, text.ToString());
                if (imported && appends.Any(a => a.HasBody)) NeedsBodies();
            }
            Packages.Add(Components.Package);
            if (needsBodies) Packages.Add(Components.BodiesPackageFor(Bodies.Major));
        }

        var contracts = ComponentRule("component-contracts");
        if (contracts is null || plan is null) return;
        var generated = new List<(string Marker, string Declaration)>();
        foreach (var s in plan.Supplies.Where(s => s.Existing is null || s.TypeMatches))
        {
            var member = $"{s.Interface.Name}.{s.Member}";
            string text, declaration;
            if (s.Existing is not null)
            {
                text = $"{contracts.Marker} This build's own {s.Member} can't implement {member} (it is a field, or not public), so this forwards to it. NUKE's components didn't read the build's member, they read the interface's default ({s.Data.Was}): confirm they should read this one.";
                declaration = $"{s.Data.Type} {member} => {s.Member};";
            }
            else
            {
                text = $"{contracts.Marker} Generated to reproduce NUKE's default: {s.Data.Was}."
                    + (s.Unreachable is null ? "" : $" {s.Unreachable} declares a member named {s.Member} too, but it is private there, so this can't forward to it; NUKE's components read the interface's default, as this does.")
                    + (s.Data.Note is { } note ? " " + note : "");
                declaration = s.Data.Declaration;
            }
            if (type.OpenBraceToken.IsMissing || type.OpenBraceToken.IsKind(SyntaxKind.None))
            {
                Mark(type, contracts.Id, Outcome.Manual, $"{contracts.Marker} Declare {member}: `{declaration}`");
                continue;
            }
            generated.Add((text, declaration));
            Site(type, contracts.Id, Outcome.Assisted, text);
        }
        if (generated.Count > 0)
            Edit(type, n => InsertMembers(type, (TypeDeclarationSyntax)n, contracts.Id, generated));
    }

    // New members go first in the type's body, each under its marker.
    private SyntaxNode InsertMembers(TypeDeclarationSyntax original, TypeDeclarationSyntax type, string ruleId, List<(string Marker, string Declaration)> items)
    {
        // `class Build : NukeBuild, ICompile { }` and `{ Target Clean => _ => _; }`: the body opens on the
        // class's own line, so there is no member line to copy the indentation from.
        var inline = !original.OpenBraceToken.TrailingTrivia.Any(t => t.IsKind(SyntaxKind.EndOfLineTrivia));
        var typeIndent = IndentOf(original);
        var indent = original.Members.Count > 0 && !inline ? IndentOf(original.Members[0]) : typeIndent + "    ";
        var source = new StringBuilder("class _").Append(_eol).Append('{').Append(_eol);
        foreach (var (marker, declaration) in items)
            source.Append(indent).Append("// ").Append(NukeMigrator.MarkerPrefix).Append('(').Append(ruleId).Append("): ").Append(marker).Append(_eol)
                .Append(indent).Append(declaration).Append(_eol).Append(_eol);
        var members = ((TypeDeclarationSyntax)SyntaxFactory.ParseCompilationUnit(source.Append('}').ToString(), options: (CSharpParseOptions)Tree.Options).Members[0])
            .Members.ToList();

        // A blank line between members is the next one's leading trivia; restore it between the last new member
        // and the first existing one.
        if (original.Members.Count > 0)
            members[^1] = members[^1].WithTrailingTrivia(members[^1].GetTrailingTrivia().Add(SyntaxFactory.EndOfLine(_eol)));

        if (inline)
        {
            // Break the line after the brace, keeping whatever followed it there (a comment).
            var kept = type.OpenBraceToken.TrailingTrivia.Reverse().SkipWhile(t => t.IsKind(SyntaxKind.WhitespaceTrivia)).Reverse();
            type = type.WithOpenBraceToken(type.OpenBraceToken.WithTrailingTrivia(kept.Append(SyntaxFactory.EndOfLine(_eol))));
            var closes = !original.CloseBraceToken.LeadingTrivia.Any(t => t.IsKind(SyntaxKind.EndOfLineTrivia))
                && (original.Members.Count == 0 || !original.Members[^1].GetTrailingTrivia().Any(t => t.IsKind(SyntaxKind.EndOfLineTrivia)));
            if (type.Members.Count > 0)
            {
                type = type.WithMembers(type.Members.Replace(type.Members[0], type.Members[0].WithLeadingTrivia(SyntaxFactory.Whitespace(indent))));
                if (closes)
                {
                    var last = type.Members[^1];
                    var trailing = last.GetTrailingTrivia().Reverse().SkipWhile(t => t.IsKind(SyntaxKind.WhitespaceTrivia)).Reverse();
                    type = type.WithMembers(type.Members.Replace(last, last.WithTrailingTrivia(trailing.Append(SyntaxFactory.EndOfLine(_eol)))));
                }
            }
            if (closes)
                type = type.WithCloseBraceToken(type.CloseBraceToken.WithLeadingTrivia(SyntaxFactory.TriviaList(SyntaxFactory.Whitespace(typeIndent))));
        }
        return type.WithMembers(type.Members.InsertRange(0, members));
    }

    private string IndentOf(SyntaxNode node)
    {
        var line = Tree.GetText().Lines.GetLineFromPosition(node.SpanStart).ToString();
        return line[..(line.Length - line.TrimStart().Length)];
    }

    // `Nuke.Components.IHazArtifacts`, in a base list or a cast: the namespace is gone after the usings change.
    private void ComponentQualifiedName(QualifiedNameSyntax q)
    {
        var index = _build.Components;
        if (!index.Migrating || _componentRenamed.Contains(q)) return;
        if (q.Parent is QualifiedNameSyntax or BaseNamespaceDeclarationSyntax || q.FirstAncestorOrSelf<UsingDirectiveSyntax>() is not null) return;
        if (q.Right is not IdentifierNameSyntax right || !index.IsNukeNamespace(q.Left)) return;
        if (ComponentRule("components-namespace") is not { } rule) return;

        var name = right.Identifier.Text;
        if (Components.Interface(name) is not null)
        {
            var global = q.Left.ToString().StartsWith("global::", StringComparison.Ordinal) ? "global::" : "";
            Edit(q.Left, n => SyntaxFactory.ParseName(global + Components.Namespace).WithTriviaFrom(n));
            Packages.Add(Components.Package);
            Site(q, rule.Id, Outcome.Applied, null);
        }
        else if (_mapping.Rules.FirstOrDefault(r => r.MatchKind == "identifier" && r.Category == rule.Category && r.Names.Contains(name)) is { } unshipped)
        {
            // The identifier rules skip the right side of a qualified name.
            Mark(q, unshipped.Id, Outcome.Manual, (q.Parent is SimpleBaseTypeSyntax ? UnshippedText(unshipped, name) : null) ?? unshipped.Marker!);
        }
        else
        {
            Mark(q, rule.Id, Outcome.Manual, $"`{q}` has no counterpart in Tamp.Components that the mapping knows: replace the reference.");
        }
    }

    // ---------------------------------------------------------------- members the build declares

    private void ComponentDeclaration(MemberDeclarationSyntax member)
    {
        var index = _build.Components;

        // A member named like an IHaz* member, of another type: nothing can be forwarded to it.
        if (index.Mismatch(member) is { } s && ComponentRule("component-contracts") is { } contracts)
            Mark(member, contracts.Id, Outcome.Manual,
                $"{contracts.Marker} This {s.Member} can't implement {s.Interface.Name}.{s.Member}, which is a {s.Data.Type}. "
                + $"Add `{s.Data.Type} {s.Interface.Name}.{s.Member} => ...;` to the build class (NUKE's default: {s.Data.Was}).");

        if (ComponentHook(member) is { } text && ComponentMembersRule is { } members)
        {
            Mark(member, members.Id, Outcome.Manual, text);
            return;
        }

        if (index.Migrating
            && member is PropertyDeclarationSyntax { Parent: ClassDeclarationSyntax owner } p && ComponentSyntax.IsTarget(p.Type)
            && ComponentRule("component-target-override") is { } rule)
        {
            var name = p.Identifier.Text;
            var component = p.ExplicitInterfaceSpecifier is { } e
                ? Components.Interface(index.NukeName(e.Name) ?? "") is { } i && i.Target == name ? i : null
                : p.Modifiers.Any(SyntaxKind.PublicKeyword) && !p.Modifiers.Any(SyntaxKind.StaticKeyword)
                    ? index.Implemented(owner).Select(Components.Interface).FirstOrDefault(i => i?.Target == name)
                    : null;
            if (component is null || p.AttributeLists.SelectMany(l => l.Attributes).Any(a => Syntax.AttributeName(a) == "OverridesComponent")) return;

            // `.Inherit<IPack>()` started from the component's own target and added to it. Nothing in Tamp does
            // that, so saying "it replaces the target, as it did in NUKE" would be false: leave it to a person.
            if (p.DescendantNodes().OfType<InvocationExpressionSyntax>().Any(inv => Syntax.InvokedName(inv) == "Inherit"))
            {
                Mark(p, rule.Id, Outcome.Manual,
                    $"This target calls Inherit, which in NUKE started from {component.Name}.{name}'s own definition and added to it. Tamp has no Inherit: "
                    + $"a Target named {name} on the build class replaces the component's whole target, dependencies included (class precedence, ADR 0020). "
                    + $"Restate what Tamp's {component.Name}.{name} declares (its DependsOn, and `.Executes((({component.Name})this).{component.Plan})`), add this target's own part, "
                    + $"and declare it as `[OverridesComponent] public Target {name}`.");
                return;
            }
            // `Target IPack.Pack` beside a member of the class's own called Pack: there is no name to give it.
            if (p.ExplicitInterfaceSpecifier is not null && index.Declares(owner, name, p))
            {
                Mark(p, rule.Id, Outcome.Manual, $"{rule.Marker} This class has another member named {name}, so the override can't take that name: merge the two.");
                return;
            }
            Edit(p, n => ComponentSyntax.AsClassOverride((PropertyDeclarationSyntax)n));
            Mark(p, rule.Id, Outcome.Assisted, rule.Marker!);
        }
    }

    /// <summary>
    /// The marker for a member that implemented a NUKE component member Tamp's interface doesn't have: an explicit
    /// <c>T I.X</c>, or a public <c>X</c> on a class that implements I. Null when the member isn't one.
    /// </summary>
    private string? ComponentHook(MemberDeclarationSyntax member)
    {
        var index = _build.Components;
        if (!index.Active) return null;
        var (name, explicitInterface, modifiers) = member switch
        {
            PropertyDeclarationSyntax p => (p.Identifier.Text, p.ExplicitInterfaceSpecifier, p.Modifiers),
            MethodDeclarationSyntax m => (m.Identifier.Text, m.ExplicitInterfaceSpecifier, m.Modifiers),
            _ => (null, null, default),
        };
        if (name is null) return null;

        if (explicitInterface is not null)
        {
            var named = index.NukeName(explicitInterface.Name) ?? "";
            if (Components.Interface(named) is { } shipped)
                return shipped.Members.Contains(name) ? null : MemberText(shipped, name);
            return Components.UnshippedInterface(named) is { } unshipped && unshipped.Hooks.TryGetValue(name, out var hook)
                ? UnshippedHookText(unshipped, name, hook)
                : null;
        }

        // Implicitly: only a public instance member implements an interface member. And only while the build is
        // still NUKE's does the name say so: in a build someone has since resolved, a public PackagesDirectory
        // is the build's own, so there the member counts only while it still carries the marker.
        if (member.Parent is not ClassDeclarationSyntax owner
            || !modifiers.Any(SyntaxKind.PublicKeyword) || modifiers.Any(SyntaxKind.StaticKeyword))
            return null;
        if (!index.Migrating && (ComponentMembersRule is not { } rule
            || !member.GetLeadingTrivia().ToFullString().Contains($"{NukeMigrator.MarkerPrefix}({rule.Id})", StringComparison.Ordinal)))
            return null;
        return HookText(index.Implemented(owner), name);
    }

    // The first interface among `implemented` (NUKE names) that has `member` as a hook.
    private string? HookText(IReadOnlyList<string> implemented, string member)
    {
        foreach (var name in implemented)
        {
            if (Components.Interface(name) is { } shipped && shipped.Hooks.ContainsKey(member))
                return MemberText(shipped, member);
            if (Components.UnshippedInterface(name) is { } unshipped && unshipped.Hooks.TryGetValue(member, out var hook))
                return UnshippedHookText(unshipped, member, hook);
        }
        return null;
    }

    // What a component Tamp doesn't ship brought to the build, by itself and through the unshipped ones it
    // inherits: dropping it from the base list drops all of that, and only a missing target shows. Said
    // there, once; its other uses get the rule's text. Null for a rule, or a component, the mapping has nothing to say about.
    private string? UnshippedText(MappingRule rule, string name)
    {
        if (ComponentRule("components-namespace") is not { } components || rule.Category != components.Category) return null;
        if (Components.UnshippedInterface(name)?.Contributes is not { } own) return null;
        var text = new StringBuilder($"{rule.Marker} {name}: {own}");
        foreach (var inherited in Components.NukeClosure(name).Skip(1).Select(Components.UnshippedInterface))
            if (inherited?.Contributes is { } more)
                text.Append(System.Globalization.CultureInfo.InvariantCulture, $" It inherited {inherited.Name}: {more}");
        return text.ToString();
    }

    // `class Build : NukeBuild, IHazGitVersion` where the build declares IHazGitVersion itself (vendored components).
    private bool IsOwnComponentName(IdentifierNameSyntax id, MappingRule rule) =>
        ComponentRule("components-namespace") is { } components && rule.Category == components.Category
        && _build.Components.DeclaredByBuild(id.Identifier.Text);

    // `Configure<DotNetBuildSettings> CompileSettings`: the component's hook, not a delegate of the build's own,
    // so boilerplate.configure-delegate's "inline it into the DotNet.X call" doesn't apply.
    private bool IsComponentHookType(GenericNameSyntax g) =>
        g.Parent is PropertyDeclarationSyntax p && p.Type == g && ComponentMembersRule is not null && ComponentHook(p) is not null;

    // ---------------------------------------------------------------- members the build reaches

    // `From<I>().X`, `((I)this).X`, `(this as I).X`, `(this as I)?.X`, `p.X` where p is a local, parameter or
    // member declared as I, `nameof(I.X)`; and `this.X` inside an interface that extends a component.
    private void ComponentRead(SyntaxNode site, ExpressionSyntax receiver, string member)
    {
        if (ComponentMembersRule is not { } rule) return;
        if (receiver is ThisExpressionSyntax)
        {
            ComponentInheritedRead(site, member);
            return;
        }
        var stated = ReceiverType(receiver);
        var inferred = stated is null ? InferredType(receiver) : null;
        if ((stated ?? inferred) is not { } type)
        {
            if (inferred is null && stated is null) UnstatedRead(site, receiver, member, rule);
            return;
        }
        if (Components.Interface(_build.Components.NukeName(type) ?? "") is not { } named) return;

        var tamp = Components.TampClosure(named.Name);
        if (tamp.Any(n => Components.Interface(n)!.Members.Contains(member))) return;

        // The member is another NUKE interface's: a hook, or a member of an interface Tamp's doesn't inherit.
        foreach (var inherited in Components.NukeClosure(named.Name).Select(Components.Interface).OfType<ComponentInterface>())
        {
            if (inherited.Hooks.ContainsKey(member))
            {
                Mark(site, rule.Id, Outcome.Manual, MemberText(inherited, member));
                return;
            }
            if (inherited.Members.Contains(member))
            {
                Mark(site, rule.Id, Outcome.Manual,
                    $"NUKE's {named.Name} inherits {inherited.Name} and Tamp's doesn't, so {member} isn't reachable through {named.Name}: write (({inherited.Name})this).{member}.");
                return;
            }
        }
        // Not a member the mapping knows from either side. System.Object's are nobody's to flag.
        if (member is "ToString" or "GetHashCode" or "Equals" or "GetType") return;
        Mark(site, rule.Id, Outcome.Manual,
            $"{named.Name}.{member} isn't a member of Tamp's {named.Name}, which declares {Declares(named)}. "
            + "If it was one of NUKE's, it has no Tamp counterpart; if it is an extension method of the build's own, nothing changes.");
    }

    // The type of a value the syntax around it doesn't state, as far as the build's own declarations and .NET's give it:
    // `var p = Self(); p.X` with `IPack Self()`. NUKE's types aren't there, but the name is.
    private TypeSyntax? InferredType(ExpressionSyntax receiver) =>
        Typed.GetTypeInfo(receiver).Type is { Name.Length: > 0 } type and not { TypeKind: TypeKind.Dynamic } && SyntaxFacts.IsValidIdentifier(type.Name) && type.Name != "var"
            ? SyntaxFactory.IdentifierName(type.Name) : null;

    // A member that only a NUKE component has, by its name, read through a value whose type nothing says.
    private void UnstatedRead(SyntaxNode site, ExpressionSyntax receiver, string member, MappingRule rule)
    {
        if (!_build.Components.Migrating && !IsMarked(site, rule.Id)) return;
        if (HookText(_build.Components.ImplementedAnywhere, member) is not { } text) return;
        Mark(site, rule.Id, Outcome.Manual, $"{text} The type of `{receiver.ToString().ReplaceLineEndings(" ")}` can't be read from the code here: if it isn't the component, delete this marker.");
    }

    // A component member read by its bare name: only an interface that extends the component can do that
    // (`interface ICoverage : ITest { AbsolutePath Results => TestResultDirectory; }`).
    private void ComponentInheritedRead(SyntaxNode site, string member)
    {
        if (ComponentMembersRule is not { } rule) return;
        if (site is IdentifierNameSyntax id)
        {
            // Bare names only: a name after a dot is ComponentRead's, and type and label positions aren't reads.
            if (id.Parent is MemberAccessExpressionSyntax ma && ma.Name == id) return;
            if (id.Parent is MemberBindingExpressionSyntax or QualifiedNameSyntax or AliasQualifiedNameSyntax or NameColonSyntax or NameEqualsSyntax
                or ExplicitInterfaceSpecifierSyntax or TypeArgumentListSyntax or BaseTypeSyntax)
                return;
        }
        if (site.FirstAncestorOrSelf<TypeDeclarationSyntax>() is not InterfaceDeclarationSyntax owner) return;
        var index = _build.Components;
        if (HookText(index.Implemented(owner), member) is not { } text) return;
        if (index.DeclaresOrInherits(owner, member)) return;           // the interface's own member of that name
        if (site is IdentifierNameSyntax name && ComponentSyntax.Variable(name) is not null) return; // a local or parameter
        Mark(site, rule.Id, Outcome.Manual, text);
    }

    // The type a receiver is declared as, where the syntax says so.
    private static TypeSyntax? ReceiverType(ExpressionSyntax receiver) => receiver switch
    {
        IdentifierNameSyntax id => ComponentSyntax.Variable(id) is { } variable ? variable.Type : id, // else a type name: nameof(ITest.X)
        MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax, Name: IdentifierNameSyntax name } => ComponentSyntax.Member(receiver, name.Identifier.Text),
        _ => ComponentSyntax.TypedAs(receiver),
    };

    private static string Declares(ComponentInterface i) => string.Join(" and ", i.Members.Select(m => m == i.Plan ? m + "()" : m));

    private string MemberText(ComponentInterface i, string member)
    {
        var text = $"NUKE's {i.Name}.{member} has no Tamp member: Tamp's {i.Name} declares {Declares(i)}.";
        if (!i.Hooks.TryGetValue(member, out var hook)) return text;
        var advice = hook.Advice ?? (i.Plan is null ? null :
            $"To keep it, implement `CommandPlan {i.Name}.{i.Plan}()` on the build class and return {i.Call}(s => ...) with those settings; "
            + $"that replaces {i.To}'s plan, so restate what it sets ({i.Sets}).");
        return $"{text} {hook.Was}" + (advice is null ? "" : " " + advice);
    }

    private static string UnshippedHookText(UnshippedComponent u, string member, UnshippedHook hook) =>
        $"NUKE's {u.Name}.{member} configured {u.Name}'s {hook.Target} target, and Tamp.Components doesn't ship {u.Name}. "
        + $"Write {hook.Target} on the build class and put these settings in {hook.Call}.";

    // ---------------------------------------------------------------- usings

    // The bodies using sits under the components using it goes with. A global using serves every file, so it
    // gets the bodies using when any file needs one.
    private UsingDirectiveSyntax? ComponentBodiesUsing(UsingDirectiveSyntax beside, bool wasGlobal, HashSet<string> inScope)
    {
        if (beside.Alias is not null || beside.StaticKeyword != default) return null;
        var needed = wasGlobal ? _build.BodiesNeeded : _componentBodies;
        if (!needed || !inScope.Add(BodiesNamespace)) return null;
        var lead = beside.GetLeadingTrivia();
        var indent = lead.Count > 0 && lead[^1].IsKind(SyntaxKind.WhitespaceTrivia) ? SyntaxFactory.TriviaList(lead[^1]) : SyntaxTriviaList.Empty;
        return beside.WithName(SyntaxFactory.ParseName(BodiesNamespace).WithTriviaFrom(beside.Name!)).WithLeadingTrivia(indent);
    }

    // `using Nuke.Components;` -> `using Tamp.Components;`, keeping an alias (`using NC = ...`), `global` and `global::`.
    private static UsingDirectiveSyntax ComponentsUsing(UsingDirectiveSyntax u, string name) =>
        u.WithName(SyntaxFactory.ParseName((u.Name!.ToString() == name ? "" : "global::") + "Tamp" + name["Nuke".Length..]).WithTriviaFrom(u.Name!));

    // A build 1.19 - 1.21 migrated: `using Tamp.Components;` under the marker those versions wrote, the base
    // list still naming the shapes. The analysis above treated it as a components build; here its using gets
    // this version's marker (so the next run sees a migrated build) and the bodies using beside it.
    private CompilationUnitSyntax ComponentUpgradeUsings(CompilationUnitSyntax cu)
    {
        var index = _build.Components;
        if (!index.Legacy || ComponentRule("components-namespace") is not { } rule) return cu;
        var originals = Root.DescendantNodes(n => n is not TypeDeclarationSyntax).OfType<UsingDirectiveSyntax>().Where(index.IsLegacyUsing).ToList();
        var current = cu.DescendantNodes(n => n is not TypeDeclarationSyntax).OfType<UsingDirectiveSyntax>().Where(index.IsLegacyUsing).ToList();
        if (originals.Count == 0 || originals.Count != current.Count) return cu;

        var text = BodiesVersion(rule.Marker!);
        foreach (var original in originals) Site(original, rule.Id, Outcome.Assisted, text);
        var marker = $"{NukeMigrator.MarkerPrefix}({rule.Id})";
        var annotation = new SyntaxAnnotation();
        cu = cu.ReplaceNodes(current, (_, u) => u
            .WithLeadingTrivia(u.GetLeadingTrivia().Select(t =>
                t.IsKind(SyntaxKind.SingleLineCommentTrivia) && t.ToString().Contains(marker, StringComparison.Ordinal)
                    ? SyntaxFactory.Comment($"// {marker}: {text}")
                    : t))
            .WithAdditionalAnnotations(annotation));

        foreach (var container in Syntax.UsingContainers(cu).Reverse().ToList())
        {
            // Each replacement makes a new tree; going last to first keeps the earlier containers where they were.
            var live = Syntax.UsingContainers(cu).First(c => c.SpanStart == container.SpanStart && c.RawKind == container.RawKind);
            var usings = Syntax.UsingsOf(live);
            var upgraded = usings.FirstOrDefault(u => u.HasAnnotation(annotation));
            if (upgraded is null) continue;
            if (!(upgraded.GlobalKeyword == default ? _componentBodies : _build.BodiesNeeded) || usings.Any(u => u.Name?.ToString() == BodiesNamespace)) continue;
            var lead = upgraded.GetLeadingTrivia();
            var indent = lead.Count > 0 && lead[^1].IsKind(SyntaxKind.WhitespaceTrivia) ? SyntaxFactory.TriviaList(lead[^1]) : SyntaxTriviaList.Empty;
            var bodies = upgraded.WithoutAnnotations(annotation)
                .WithName(SyntaxFactory.ParseName(BodiesNamespace).WithTriviaFrom(upgraded.Name!)).WithLeadingTrivia(indent);
            cu = cu.ReplaceNode(live, Syntax.WithUsings(live, usings.Insert(usings.IndexOf(upgraded) + 1, bodies), SyntaxTriviaList.Empty, _eol));
        }
        return cu;
    }
}

/// <summary>
/// What the build's types implement from <c>Nuke.Components</c>, gathered before any file is rewritten: a partial
/// class spans files, and a component reaches a class through its base class or an interface of the build's own.
/// A name the build declares itself is the build's, whatever NUKE calls its own interface of that name.
/// </summary>
internal sealed class ComponentIndex
{
    // What 1.19 - 1.21 wrote above `using Tamp.Components;`.
    private const string LegacyMarkerText = "interfaces mirror NUKE's but their members differ";

    private readonly ComponentMapping _components;
    private readonly string _nukeNamespace;
    private readonly string _bodiesPrefix;
    private readonly string _legacyMarker;
    private readonly Dictionary<string, BuildType> _types = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<BuildType>> _bySimpleName = new(StringComparer.Ordinal);
    private readonly Dictionary<TypeDeclarationSyntax, BuildType> _byPart = [];
    private readonly Dictionary<SyntaxTree, HashSet<string>> _aliases = [];
    private readonly HashSet<SyntaxTree> _importing = [];
    private readonly Dictionary<(SyntaxTree? File, string Alias), TypeSyntax> _typeAliases = [];
    private readonly Dictionary<TypeDeclarationSyntax, TypePlan> _plans = [];
    private readonly Dictionary<MemberDeclarationSyntax, Supply> _mismatches = [];
    private readonly HashSet<string> _globalAliases = new(StringComparer.Ordinal);
    private IReadOnlyList<string>? _implementedAnywhere;
    private bool _importedGlobally;

    private ComponentIndex(ComponentMapping components, string nukeNamespace, string interfacesRuleId)
    {
        _components = components;
        _nukeNamespace = nukeNamespace;
        _bodiesPrefix = components.BodiesNamespace.Split("{N}")[0];
        _legacyMarker = $"{NukeMigrator.MarkerPrefix}({interfacesRuleId})";
    }

    /// <summary>
    /// The component names in the build are NUKE's: it is being migrated, or an earlier run left one of the
    /// components handlers' own markers in it. A build that was never NUKE's, or whose markers are all resolved,
    /// is left alone; so is one whose only components marker is on a name it declares itself (vendored components).
    /// </summary>
    public bool Active { get; private set; }

    /// <summary>
    /// The build still names <c>Nuke.Components</c>, or is one 1.19 - 1.21 migrated (<see cref="Legacy"/>): its
    /// base lists are rewritten and its <c>IHaz*</c> members generated. On a later run only what is unambiguous
    /// is marked again (to the same text, so nothing is added).
    /// </summary>
    public bool Migrating { get; private set; }

    /// <summary>The build was migrated by a version that kept NUKE's interface names in the base list.</summary>
    public bool Legacy { get; private set; }

    /// <summary>Every component some type of the build implements, by NUKE name.</summary>
    public IReadOnlyList<string> ImplementedAnywhere =>
        _implementedAnywhere ??= _types.Values.SelectMany(t => NukeSet(t, includeBaseClasses: true, [])).Distinct().ToList();

    public static ComponentIndex Create(MigrationMapping mapping, IEnumerable<SyntaxTree> trees, IReadOnlyList<GlobalUsing> projectUsings)
    {
        var rule = mapping.Rules.FirstOrDefault(r => r.Handler == "components-namespace");
        var index = new ComponentIndex(mapping.Components, rule?.Namespace ?? "", rule?.Id ?? "");
        if (rule?.Namespace is null || mapping.Components.Interfaces.Count == 0) return index;
        var roots = trees.Select(t => t.GetRoot()).ToList();

        // The markers the components handlers write. components.unshipped is not one: it is an identifier rule,
        // and fires on a build that merely declares an interface of that name.
        var markers = mapping.Rules
            .Where(r => r.Category == rule.Category && (r.Handler is not null || r.MatchKind == "component_member"))
            .Select(r => $"{NukeMigrator.MarkerPrefix}({r.Id})").ToList();
        var marked = false;
        foreach (var root in roots)
        {
            var aliases = index._aliases[root.SyntaxTree] = new HashSet<string>(StringComparer.Ordinal);
            foreach (var u in root.DescendantNodes(n => n is not TypeDeclarationSyntax).OfType<UsingDirectiveSyntax>())
            {
                if (u is { Alias: { } alias, Name: { } aliased } && !index.IsComponentsNamespace(aliased.ToString()))
                    index._typeAliases[(u.GlobalKeyword == default ? root.SyntaxTree : null, alias.Name.Identifier.Text)] = aliased;
                if (u.Name is null || u.StaticKeyword != default) continue;
                var name = StripGlobal(u.Name.ToString());
                // `using Pk = Nuke.Components.IPack;`
                index.Migrating |= u.Alias is not null && name.StartsWith(index._nukeNamespace + ".", StringComparison.Ordinal);
                if (!index.IsComponentsNamespace(name)) continue;
                var nuke = name == index._nukeNamespace;
                var legacy = index.IsLegacyUsing(u);
                index.Migrating |= nuke || legacy;
                index.Legacy |= legacy;
                if (u.Alias is not null) (u.GlobalKeyword == default ? aliases : index._globalAliases).Add(u.Alias.Name.Identifier.Text);
                else if (nuke || name == mapping.Components.Namespace)
                {
                    index._importing.Add(root.SyntaxTree);
                    index._importedGlobally |= u.GlobalKeyword != default;
                }
            }
            // `class Build : NukeBuild, Nuke.Components.ICompile` with no using at all.
            index.Migrating |= root.DescendantNodes().OfType<QualifiedNameSyntax>().Any(q => q.Parent is not QualifiedNameSyntax && index.IsNukeNamespace(q.Left));
            marked |= root.DescendantTrivia().Any(t => t.IsKind(SyntaxKind.SingleLineCommentTrivia)
                && t.ToString() is var comment && markers.Any(m => comment.Contains(m, StringComparison.Ordinal)));
        }
        foreach (var u in projectUsings.Where(u => !u.Static && index.IsComponentsNamespace(u.Name)))
        {
            index.Migrating |= u.Name == index._nukeNamespace;
            if (u.Alias is not null) index._globalAliases.Add(u.Alias);
            else index._importedGlobally |= u.Name == index._nukeNamespace || u.Name == mapping.Components.Namespace;
        }
        index.Active = index.Migrating || marked;

        foreach (var part in roots.SelectMany(r => r.DescendantNodes().OfType<TypeDeclarationSyntax>()))
        {
            var key = ComponentSyntax.QualifiedName(part);
            if (!index._types.TryGetValue(key, out var type))
            {
                index._types[key] = type = new BuildType(key, part.Identifier.Text, part is InterfaceDeclarationSyntax);
                if (!index._bySimpleName.TryGetValue(type.Name, out var named)) index._bySimpleName[type.Name] = named = [];
                named.Add(type);
            }
            type.Parts.Add(part);
            index._byPart[part] = type;
        }
        if (!index.Active) return index;
        foreach (var type in index._types.Values)
            foreach (var part in type.Parts.Where(p => p.BaseList is not null))
                foreach (var b in part.BaseList!.Types)
                    type.Bases.Add(index.NukeName(b.Type) is { } component ? new BaseRef(part, component, null) : new BaseRef(part, null, index.Own(part, b.Type)));

        if (!index.Migrating) return index;
        foreach (var type in index._types.Values)
            index.PlanType(type);
        return index;
    }

    /// <summary>The build declares a type of this simple name, so the name isn't NUKE's.</summary>
    public bool DeclaredByBuild(string simpleName) => _bySimpleName.ContainsKey(simpleName);

    /// <summary>The type, in any of its parts, implements the interface's <c>*Plan()</c> explicitly.</summary>
    public bool ImplementsPlan(TypeDeclarationSyntax part, ComponentInterface i) =>
        i.Plan is not null && _byPart.TryGetValue(part, out var type)
        && type.Parts.SelectMany(p => p.Members).OfType<MethodDeclarationSyntax>()
            .Any(m => m.Identifier.Text == i.Plan && m.ExplicitInterfaceSpecifier is { } e && NukeName(e.Name) == i.Name);

    /// <summary>The file can name a component by its simple name: it imports the namespace, or a global using does.</summary>
    public bool Imports(SyntaxTree tree) => _importedGlobally || _importing.Contains(tree);

    /// <summary><c>Nuke.Components</c>, written out as a qualifier (with or without <c>global::</c>).</summary>
    public bool IsNukeNamespace(NameSyntax qualifier) => StripGlobal(qualifier.ToString()) == _nukeNamespace;

    /// <summary><c>using Tamp.Components;</c> under the marker 1.19 - 1.21 wrote.</summary>
    public bool IsLegacyUsing(UsingDirectiveSyntax u) =>
        u.Name?.ToString() == _components.Namespace && u.StaticKeyword == default
        && u.GetLeadingTrivia().Any(t => t.IsKind(SyntaxKind.SingleLineCommentTrivia)
            && t.ToString() is var comment
            && comment.Contains(_legacyMarker, StringComparison.Ordinal) && comment.Contains(LegacyMarkerText, StringComparison.Ordinal));

    /// <summary>
    /// The <c>Nuke.Components</c> interface a type reference names, by its NUKE name (<c>IDotNetCompile</c>, on a
    /// build already rewritten, is what <c>ICompile</c> became). Null for anything else, and for a simple name
    /// the build declares a type of: that one is the build's own.
    /// </summary>
    public string? NukeName(TypeSyntax type)
    {
        string simple;
        string? qualifier;
        switch (Unaliased(type))
        {
            case NullableTypeSyntax n: return NukeName(n.ElementType);
            case IdentifierNameSyntax id: (simple, qualifier) = (id.Identifier.Text, null); break;
            case QualifiedNameSyntax { Right: IdentifierNameSyntax right } q: (simple, qualifier) = (right.Identifier.Text, StripGlobal(q.Left.ToString())); break;
            case AliasQualifiedNameSyntax { Name: IdentifierNameSyntax name } a when a.Alias.Identifier.Text != "global":
                (simple, qualifier) = (name.Identifier.Text, a.Alias.Identifier.Text);
                break;
            default: return null;
        }
        var nuke = _components.Interfaces.FirstOrDefault(i => i.HasBody && i.To == simple)?.Name ?? simple;
        if (_components.Interface(nuke) is null && _components.UnshippedInterface(nuke) is null) return null;
        if (qualifier is null) return _bySimpleName.ContainsKey(simple) ? null : nuke;
        return IsComponentsNamespace(qualifier) || (_aliases.TryGetValue(type.SyntaxTree, out var aliases) && aliases.Contains(qualifier)) || _globalAliases.Contains(qualifier) ? nuke : null;
    }

    /// <summary>
    /// Every <c>Nuke.Components</c> interface the type implements, shipped or not, by NUKE name: its base list,
    /// NUKE's interface inheritance, and the build's own base classes and interfaces.
    /// </summary>
    public IReadOnlyList<string> Implemented(TypeDeclarationSyntax part) =>
        _byPart.TryGetValue(part, out var type) ? NukeSet(type, includeBaseClasses: true, []) : [];

    /// <summary>The type, in any of its parts, declares a member of that name other than <paramref name="except"/>.</summary>
    public bool Declares(TypeDeclarationSyntax part, string member, MemberDeclarationSyntax? except = null) =>
        _byPart.TryGetValue(part, out var type) && Declares(type, member, except);

    /// <summary>As <see cref="Declares(TypeDeclarationSyntax, string, MemberDeclarationSyntax?)"/>, or an interface of the build's own that it extends does.</summary>
    public bool DeclaresOrInherits(TypeDeclarationSyntax part, string member) =>
        _byPart.TryGetValue(part, out var type) && (Declares(type, member, null) || OwnInterfaces(type, []).Any(o => Declares(o, member, null)));

    /// <summary>What a name is once a <c>using X = ...;</c> of its file, or a global one, is followed.</summary>
    public TypeSyntax Unaliased(TypeSyntax type) =>
        type is IdentifierNameSyntax id && !_bySimpleName.ContainsKey(id.Identifier.Text)
            && (_typeAliases.GetValueOrDefault((type.SyntaxTree, id.Identifier.Text)) ?? _typeAliases.GetValueOrDefault((null, id.Identifier.Text))) is { } aliased
            ? aliased : type;

    /// <summary>
    /// Whether a type of the build's own has a target, declared or inherited; when it doesn't, the component Tamp
    /// doesn't ship that it had it from in NUKE. Null when the build declares no such type.
    /// </summary>
    public (bool Found, string? Unshipped)? TargetOf(TypeDeclarationSyntax from, TypeSyntax type, string target) =>
        Own(from, type) is { } own ? TargetOf(own, target) : null;

    public (bool Found, string? Unshipped)? TargetOf(TypeDeclarationSyntax part, string target) =>
        _byPart.TryGetValue(part, out var type) ? TargetOf(type, target) : null;

    /// <summary>Some class of the build is the type, derives from it or implements it.</summary>
    public bool HasImplementation(TypeDeclarationSyntax from, TypeSyntax type)
    {
        var component = NukeName(type);
        var own = component is null ? Own(from, type) : null;
        return _types.Values.Where(t => !t.IsInterface).Select(Reach)
            .Any(r => component is not null ? r.Components.Contains(component) : own is not null && r.Own.Contains(own));
    }

    private (bool, string?) TargetOf(BuildType type, string target)
    {
        var (own, components) = Reach(type);
        return (own.Any(o => DeclaresTarget(o, target)) || components.Any(c => _components.Interface(c)?.Target == target),
            components.FirstOrDefault(c => _components.UnshippedInterface(c)?.Targets.Contains(target) == true));
    }

    // The build's own types a type is made of, itself included, and the components (by NUKE name). Read off the base
    // lists, so also for a build that is not being migrated (whose Bases are not filled in).
    private (HashSet<BuildType> Own, HashSet<string> Components) Reach(BuildType type)
    {
        var own = new HashSet<BuildType>();
        var components = new HashSet<string>(StringComparer.Ordinal);
        var next = new Stack<BuildType>([type]);
        while (next.TryPop(out var t))
        {
            if (!own.Add(t)) continue;
            foreach (var part in t.Parts.Where(p => p.BaseList is not null))
                foreach (var b in part.BaseList!.Types.Select(b => Unaliased(b.Type)))
                {
                    if (NukeName(b) is { } component) components.UnionWith(_components.NukeClosure(component));
                    else if (Own(part, b) is { } inherited) next.Push(inherited);
                }
        }
        return (own, components);
    }

    /// <summary>
    /// An interface of the build's own declares a target under the name of one it inherits, and a class that implements it
    /// has no target of that name itself. NUKE runs the derived one; Tamp calls the two ambiguous and doesn't start.
    /// </summary>
    public bool RedeclaresTarget(TypeDeclarationSyntax part, string target)
    {
        if (!_byPart.TryGetValue(part, out var type) || !type.IsInterface) return false;
        var (own, components) = Reach(type);
        if (!own.Any(o => o != type && DeclaresTarget(o, target)) && !components.Any(c => _components.Interface(c)?.Target == target)) return false;
        var classes = _types.Values.Where(t => !t.IsInterface).Select(t => Reach(t).Own).Where(o => o.Contains(type)).ToList();
        return classes.Count == 0 || classes.Any(c => !c.Any(o => !o.IsInterface && DeclaresTarget(o, target)));
    }

    private static bool DeclaresTarget(BuildType type, string target) => type.Parts.SelectMany(p => p.Members).OfType<PropertyDeclarationSyntax>()
        .Any(p => p.ExplicitInterfaceSpecifier is null && p.Identifier.Text == target && ComponentSyntax.SimpleName(p.Type) == "Target");

    /// <summary>What to add to this declaration: set on the part of a type that first lists a component.</summary>
    public TypePlan? Plan(TypeDeclarationSyntax part) => _plans.GetValueOrDefault(part);

    /// <summary>Set when the member is named like an <c>IHaz*</c> member its class must supply, but has another type.</summary>
    public Supply? Mismatch(MemberDeclarationSyntax member) => _mismatches.GetValueOrDefault(member);

    private static string StripGlobal(string name) => name.StartsWith("global::", StringComparison.Ordinal) ? name["global::".Length..] : name;

    private bool IsComponentsNamespace(string name) =>
        StripGlobal(name) is var plain && (plain == _nukeNamespace || plain == _components.Namespace || (_bodiesPrefix.Length > 0 && plain.StartsWith(_bodiesPrefix, StringComparison.Ordinal)));

    private static bool Declares(BuildType type, string member, MemberDeclarationSyntax? except) =>
        type.Parts.SelectMany(p => p.Members).Any(m => m != except && m switch
        {
            PropertyDeclarationSyntax p => p.ExplicitInterfaceSpecifier is null && p.Identifier.Text == member,
            MethodDeclarationSyntax method => method.ExplicitInterfaceSpecifier is null && method.Identifier.Text == member,
            FieldDeclarationSyntax f => f.Declaration.Variables.Any(v => v.Identifier.Text == member),
            _ => false,
        });

    // The build's own type a base-list entry names: by the scopes around the declaration, innermost first,
    // then by simple name wherever it is declared.
    private BuildType? Own(TypeDeclarationSyntax from, TypeSyntax type)
    {
        var text = StripGlobal(type.ToString());
        if (text.Any(char.IsWhiteSpace) || text.Contains('<', StringComparison.Ordinal)) return null;
        for (var scope = ComponentSyntax.QualifiedName(from); ;)
        {
            var dot = scope.LastIndexOf('.');
            scope = dot < 0 ? "" : scope[..dot];
            if (_types.TryGetValue(scope.Length == 0 ? text : $"{scope}.{text}", out var found)) return found;
            if (scope.Length == 0) break;
        }
        return ComponentSyntax.SimpleName(type) is { } simple && _bySimpleName.TryGetValue(simple, out var named) ? named[0] : null;
    }

    private List<string> NukeSet(BuildType type, bool includeBaseClasses, HashSet<BuildType> visiting)
    {
        var result = new List<string>();
        if (!visiting.Add(type)) return result;
        foreach (var b in type.Bases)
        {
            IReadOnlyList<string> names = b.Component is not null ? _components.NukeClosure(b.Component)
                : b.Own is { } own && (own.IsInterface || includeBaseClasses) ? NukeSet(own, includeBaseClasses: true, visiting)
                : [];
            result.AddRange(names.Where(n => !result.Contains(n)));
        }
        visiting.Remove(type);
        return result;
    }

    // The build's own interfaces the type implements: its own, theirs, and its base classes'.
    private List<BuildType> OwnInterfaces(BuildType type, HashSet<BuildType> visiting)
    {
        var result = new List<BuildType>();
        if (!visiting.Add(type)) return result;
        foreach (var own in type.Bases.Select(b => b.Own).OfType<BuildType>())
        {
            if (own.IsInterface && !result.Contains(own)) result.Add(own);
            result.AddRange(OwnInterfaces(own, visiting).Where(o => !result.Contains(o)));
        }
        return result;
    }

    private void PlanType(BuildType type)
    {
        // A base class of the build's own supplies, and lists, what it implements itself.
        var inherited = type.IsInterface ? [] : type.Bases
            .Where(b => b.Own is { IsInterface: false })
            .SelectMany(b => NukeSet(b.Own!, includeBaseClasses: true, []))
            .ToHashSet(StringComparer.Ordinal);
        var implemented = NukeSet(type, includeBaseClasses: false, []);
        var required = _components.Interfaces.Where(i => implemented.Contains(i.Name) && !inherited.Contains(i.Name)).ToList();
        if (required.Count == 0) return;
        var home = type.Bases.FirstOrDefault(b => b.Component is not null || b.Own is { IsInterface: true })?.Part;
        if (home is null) return;

        // Shipped interfaces the type reached only through NUKE's inheritance: ITest's IHazArtifacts, or
        // everything behind an unshipped IPublish. Add the ones no other added interface brings with it. An
        // interface of the build's own gets the same treatment, so it brings everything it did in NUKE.
        var inTamp = type.Bases.SelectMany(b =>
                b.Component is not null ? _components.TampClosure(b.Component)
                : b.Own is { IsInterface: true } own ? NukeSet(own, includeBaseClasses: true, []).Where(n => _components.Interface(n) is not null)
                : [])
            .ToHashSet(StringComparer.Ordinal);
        var missing = required.Where(i => !inTamp.Contains(i.Name)).ToList();
        var appends = missing.Where(i => !missing.Any(o => o != i && _components.TampClosure(o.Name).Contains(i.Name))).ToList();

        var supplies = new List<Supply>();
        if (!type.IsInterface)
        {
            foreach (var i in required)
                foreach (var (member, data) in i.Supply)
                    if (Supplied(type, i, member, data) is { } supply) supplies.Add(supply);
            foreach (var s in supplies.Where(s => s.Existing is not null && !s.TypeMatches))
                _mismatches[s.Existing!] = s;
        }
        if (appends.Count == 0 && supplies.Count == 0) return;
        _plans[home] = new TypePlan(appends, appends.Count == 0 ? "" : AppendReason(type, appends), supplies);
    }

    private string AppendReason(BuildType type, List<ComponentInterface> appends)
    {
        var reasons = new List<string>();
        foreach (var b in type.Bases.Select(b => b.Component).OfType<string>().Distinct())
        {
            var brought = appends.Where(a => _components.NukeClosure(b).Skip(1).Contains(a.Name)).Select(a => a.Name).ToList();
            if (brought.Count == 0) continue;
            reasons.Add(_components.Interface(b) is not null
                ? $"NUKE's {b} inherits {string.Join(" and ", brought)} and Tamp's doesn't"
                : $"NUKE's {b} inherits {string.Join(" and ", brought)}, and Tamp.Components doesn't ship {b}");
        }
        return string.Join("; ", reasons) + $". The {(type.IsInterface ? "interface brought them" : "class implemented them")} in NUKE, so it still does.";
    }

    // Null when something already implements the interface member for the class.
    private Supply? Supplied(BuildType type, ComponentInterface i, string member, SuppliedMember data)
    {
        // An interface of the build's own that overrides the default (`Configuration IHazConfiguration.Configuration
        // => Configuration.Release;`): generating a member on the class would silently take its place.
        if (OwnInterfaces(type, []).SelectMany(o => o.Parts).SelectMany(p => p.Members).OfType<PropertyDeclarationSyntax>()
            .Any(p => p.Identifier.Text == member && p.ExplicitInterfaceSpecifier is { } e && NukeName(e.Name) == i.Name))
            return null;

        (MemberDeclarationSyntax Member, bool TypeMatches)? candidate = null;
        string? unreachable = null;
        foreach (var (m, owner) in Members(type, []))
        {
            // A base class's member counts only if the derived class can name it.
            var reachable = owner == type || ComponentSyntax.Modifiers(m).Any(t => t.IsKind(SyntaxKind.PublicKeyword) || t.IsKind(SyntaxKind.ProtectedKeyword) || t.IsKind(SyntaxKind.InternalKeyword));
            switch (m)
            {
                case PropertyDeclarationSyntax p when p.Identifier.Text == member:
                    if (p.ExplicitInterfaceSpecifier is { } e)
                    {
                        if (NukeName(e.Name) == i.Name) return null;
                        continue;
                    }
                    var matches = ComponentSyntax.SimpleName(p.Type) == data.Type;
                    if (matches && p.Modifiers.Any(SyntaxKind.PublicKeyword) && !p.Modifiers.Any(SyntaxKind.StaticKeyword)) return null;
                    if (reachable) candidate ??= (p, matches);
                    else unreachable ??= owner.Name;
                    break;
                case FieldDeclarationSyntax f when f.Declaration.Variables.Any(v => v.Identifier.Text == member):
                    if (reachable) candidate ??= (f, ComponentSyntax.SimpleName(f.Declaration.Type) == data.Type);
                    else unreachable ??= owner.Name;
                    break;
                case MethodDeclarationSyntax method when method.Identifier.Text == member && method.ExplicitInterfaceSpecifier is null && reachable:
                    candidate ??= (method, false);
                    break;
            }
        }
        return new Supply(i, member, data, candidate?.Member, candidate?.TypeMatches ?? false, candidate is null ? unreachable : null);
    }

    // The class's members and those of the build's own base classes, nearest first.
    private static IEnumerable<(MemberDeclarationSyntax Member, BuildType Owner)> Members(BuildType type, HashSet<BuildType> visiting)
    {
        if (!visiting.Add(type)) yield break;
        foreach (var m in type.Parts.SelectMany(p => p.Members)) yield return (m, type);
        foreach (var b in type.Bases)
            if (b.Own is { IsInterface: false } own)
                foreach (var m in Members(own, visiting)) yield return m;
    }

    private sealed class BuildType(string key, string name, bool isInterface)
    {
        public string Key { get; } = key;
        public string Name { get; } = name;
        public bool IsInterface { get; } = isInterface;
        public List<TypeDeclarationSyntax> Parts { get; } = [];
        public List<BaseRef> Bases { get; } = [];
    }

    // A base-list entry: a Nuke.Components interface (by NUKE name), a type of the build's own, or neither.
    private sealed record BaseRef(TypeDeclarationSyntax Part, string? Component, BuildType? Own);
}

/// <summary>What a type declaration gains: base-list entries, and the <c>IHaz*</c> members it must supply.</summary>
/// <param name="Appends">Shipped interfaces to add to the base list.</param>
/// <param name="AppendReason">Why, as a sentence.</param>
/// <param name="Supplies">The <c>IHaz*</c> members a class doesn't implement yet.</param>
internal sealed record TypePlan(IReadOnlyList<ComponentInterface> Appends, string AppendReason, IReadOnlyList<Supply> Supplies);

/// <summary>An abstract <c>IHaz*</c> member a class must supply.</summary>
/// <param name="Interface">The interface that declares it.</param>
/// <param name="Member">Its name.</param>
/// <param name="Data">Its mapping entry: the type, the declaration to generate, NUKE's default.</param>
/// <param name="Existing">The class's own member of that name, which can't implement the interface member; null when it has none it can name.</param>
/// <param name="TypeMatches">The existing member has the interface member's type, so an explicit implementation can forward to it.</param>
/// <param name="Unreachable">A base class that has a member of that name the class can't name (it is private there); null otherwise.</param>
internal sealed record Supply(ComponentInterface Interface, string Member, SuppliedMember Data, MemberDeclarationSyntax? Existing, bool TypeMatches, string? Unreachable);

/// <summary>Syntactic helpers for the components handlers.</summary>
internal static class ComponentSyntax
{
    /// <summary>The rightmost simple name of a type: <c>ICompile</c> in <c>Nuke.Components.ICompile</c>.</summary>
    public static string? SimpleName(TypeSyntax type) => type switch
    {
        QualifiedNameSyntax q => q.Right.Identifier.Text,
        AliasQualifiedNameSyntax a => a.Name.Identifier.Text,
        SimpleNameSyntax s => s.Identifier.Text,
        NullableTypeSyntax n => SimpleName(n.ElementType),
        _ => null,
    };

    public static bool IsTarget(TypeSyntax type) => SimpleName(type) == "Target";

    public static SyntaxTokenList Modifiers(MemberDeclarationSyntax member) => member.Modifiers;

    /// <summary>A declaration's name with its namespaces and containing types: <c>My.Build.Outer.Inner</c>.</summary>
    public static string QualifiedName(TypeDeclarationSyntax type)
    {
        var names = new List<string>();
        for (SyntaxNode? n = type; n is not null; n = n.Parent)
        {
            switch (n)
            {
                case TypeDeclarationSyntax t:
                    names.Add(t.TypeParameterList is { Parameters.Count: > 0 and var arity } ? $"{t.Identifier.Text}`{arity}" : t.Identifier.Text);
                    break;
                case BaseNamespaceDeclarationSyntax ns:
                    names.Add(ns.Name.ToString());
                    break;
            }
        }
        names.Reverse();
        return string.Join(".", names);
    }

    /// <summary>The type an expression is converted to on its face: <c>(I)x</c>, <c>x as I</c>, <c>From&lt;I&gt;()</c>.</summary>
    public static TypeSyntax? TypedAs(ExpressionSyntax expression) => expression switch
    {
        ParenthesizedExpressionSyntax p => TypedAs(p.Expression),
        PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression } s => TypedAs(s.Operand),
        CastExpressionSyntax cast => cast.Type,
        BinaryExpressionSyntax asCast when asCast.IsKind(SyntaxKind.AsExpression) => asCast.Right as TypeSyntax,
        InvocationExpressionSyntax { ArgumentList.Arguments.Count: 0 } inv => inv.Expression switch
        {
            GenericNameSyntax { Identifier.Text: "From", TypeArgumentList.Arguments: [var t] } => t,
            MemberAccessExpressionSyntax { Name: GenericNameSyntax { Identifier.Text: "From", TypeArgumentList.Arguments: [var t] } } => t,
            _ => null,
        },
        _ => null,
    };

    /// <summary>
    /// The local, parameter or member of the enclosing type that a bare name refers to, nearest first, with its
    /// declared type where the syntax gives one (<c>IPack p = this</c>, <c>var p = (IPack)this</c>, a typed
    /// parameter, the <c>x</c> of <c>DependsOn&lt;IPack&gt;(x =&gt; ...)</c>). Null when no such declaration is in
    /// sight, which leaves the name to be a type's.
    /// </summary>
    public static (TypeSyntax? Type, bool Found)? Variable(IdentifierNameSyntax id)
    {
        var name = id.Identifier.Text;
        SyntaxNode from = id;
        MemberDeclarationSyntax? member = null;
        for (var n = id.Parent; n is not null; from = n, n = n.Parent)
        {
            switch (n)
            {
                case MemberDeclarationSyntax m and not BaseTypeDeclarationSyntax:
                    member ??= m;
                    if (m is BaseMethodDeclarationSyntax method && method.ParameterList.Parameters.FirstOrDefault(p => p.Identifier.Text == name) is { } declared)
                        return (declared.Type, true);
                    break;
                case BlockSyntax block:
                {
                    var before = from.SpanStart;
                    var found = block.Statements.TakeWhile(s => s.SpanStart < before).OfType<LocalDeclarationStatementSyntax>()
                        .SelectMany(s => s.Declaration.Variables.Select(v => (s.Declaration, Variable: v)))
                        .FirstOrDefault(x => x.Variable.Identifier.Text == name);
                    if (found.Variable is not null)
                        return (found.Declaration.Type.IsVar ? found.Variable.Initializer is { } init ? TypedAs(init.Value) : null : found.Declaration.Type, true);
                    break;
                }
                case SimpleLambdaExpressionSyntax lambda when lambda.Parameter.Identifier.Text == name:
                    return (lambda.Parameter.Type ?? LambdaSubject(lambda), true);
                case ParenthesizedLambdaExpressionSyntax lambda when lambda.ParameterList.Parameters.FirstOrDefault(p => p.Identifier.Text == name) is { } parameter:
                    return (parameter.Type ?? (lambda.ParameterList.Parameters.Count == 1 ? LambdaSubject(lambda) : null), true);
                case LocalFunctionStatementSyntax local when local.ParameterList.Parameters.FirstOrDefault(p => p.Identifier.Text == name) is { } parameter:
                    return (parameter.Type, true);
                case ForEachStatementSyntax each when each.Identifier.Text == name:
                    return (each.Type.IsVar ? null : each.Type, true);
                case TypeDeclarationSyntax:
                    // `if (this is IPack p)`, `out IPack p`: declared somewhere in the member, in a pattern.
                    if (member?.DescendantNodes().OfType<SingleVariableDesignationSyntax>().FirstOrDefault(d => d.Identifier.Text == name) is { } designation)
                        return (designation.Parent switch
                        {
                            DeclarationPatternSyntax pattern => pattern.Type,
                            DeclarationExpressionSyntax { Type.IsVar: false } declaration => declaration.Type,
                            _ => null,
                        }, true);
                    return Member(n, name) is { } type ? (type, true) : null;
            }
        }
        return null;
    }

    /// <summary>The declared type of the property or field of that name on the type around <paramref name="from"/>; null when it has none.</summary>
    public static TypeSyntax? Member(SyntaxNode from, string name)
    {
        foreach (var member in from.FirstAncestorOrSelf<TypeDeclarationSyntax>()?.Members ?? default)
        {
            if (member is PropertyDeclarationSyntax p && p.ExplicitInterfaceSpecifier is null && p.Identifier.Text == name) return p.Type;
            if (member is FieldDeclarationSyntax f && f.Declaration.Variables.Any(v => v.Identifier.Text == name)) return f.Declaration.Type;
        }
        return null;
    }

    // `DependsOn<IPack>(x => x.Pack)`: the one type argument of the call a lambda is passed to.
    private static TypeSyntax? LambdaSubject(LambdaExpressionSyntax lambda) =>
        lambda.Parent is ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax inv } }
            ? inv.Expression switch
            {
                GenericNameSyntax { TypeArgumentList.Arguments: [var t] } => t,
                MemberAccessExpressionSyntax { Name: GenericNameSyntax { TypeArgumentList.Arguments: [var t] } } => t,
                _ => null,
            }
            : null;

    /// <summary><c>A, B</c> → <c>A, B, C</c>, keeping whatever followed <c>B</c> (the line break before the body) after <c>C</c>.</summary>
    public static BaseListSyntax AppendBases(BaseListSyntax list, IEnumerable<string> names)
    {
        var types = list.Types;
        var trailing = types[^1].GetTrailingTrivia();
        types = types.Replace(types[^1], types[^1].WithoutTrailingTrivia());
        foreach (var name in names)
            types = types.Add(SyntaxFactory.SimpleBaseType(SyntaxFactory.ParseTypeName(name)).WithLeadingTrivia(SyntaxFactory.Space));
        return list.WithTypes(types.Replace(types[^1], types[^1].WithTrailingTrivia(trailing)));
    }

    /// <summary>
    /// <c>Target IPack.Pack =&gt; …</c> or <c>public Target Pack =&gt; …</c> → <c>[OverridesComponent] public Target Pack =&gt; …</c>.
    /// The attribute goes on the line of the modifiers; attributes already there stay as written, above it.
    /// </summary>
    public static PropertyDeclarationSyntax AsClassOverride(PropertyDeclarationSyntax property)
    {
        // Whatever led the first token after the attributes (the indentation; with no attributes, the comments
        // too) now leads the new attribute.
        var first = property.Modifiers.Count > 0 ? property.Modifiers[0] : property.Type.GetFirstToken();
        var lead = first.LeadingTrivia;
        property = property.ReplaceToken(first, first.WithLeadingTrivia(SyntaxTriviaList.Empty));
        if (property.ExplicitInterfaceSpecifier is not null)
            property = property.WithExplicitInterfaceSpecifier(null);
        if (!property.Modifiers.Any(SyntaxKind.PublicKeyword))
            property = property.WithModifiers(property.Modifiers.Insert(0, SyntaxFactory.Token(SyntaxKind.PublicKeyword).WithTrailingTrivia(SyntaxFactory.Space)));
        var attribute = SyntaxFactory.AttributeList(SyntaxFactory.SingletonSeparatedList(
            SyntaxFactory.Attribute(SyntaxFactory.IdentifierName("OverridesComponent")))).WithLeadingTrivia(lead).WithTrailingTrivia(SyntaxFactory.Space);
        return property.WithAttributeLists(property.AttributeLists.Add(attribute));
    }
}
