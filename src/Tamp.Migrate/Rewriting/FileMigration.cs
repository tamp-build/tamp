using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tamp.Migrate.Mapping;
using Tamp.Migrate.Report;

namespace Tamp.Migrate.Rewriting;

/// <summary>
/// One file's migration. <see cref="Analyse"/> walks the original tree and records edits (keyed by original
/// node) and markers (keyed by the statement / member / using they sit above); <see cref="Apply"/> runs them
/// in one rewrite, then rebuilds the usings.
/// </summary>
internal sealed partial class FileMigration
{
    // Static BCL receivers whose methods share names with NUKE's path helpers (File.Copy, Directory.Move).
    // A syntactic rewrite can't see types, so a path rule never fires on these.
    private static readonly HashSet<string> BclReceivers = new(StringComparer.Ordinal)
    {
        "File", "Directory", "Path", "Console", "Array", "Enumerable", "Task", "Math", "Regex", "string", "String",
        "Environment", "Process", "Buffer", "Parallel", "Interlocked", "Volatile", "Activator",
    };

    private readonly MigrationMapping _mapping;
    private readonly MigrationOptions _options;
    private readonly string _path;
    private readonly BuildIndex _build;
    private readonly List<MigrationSite> _sites;
    private readonly Dictionary<SyntaxNode, List<Func<SyntaxNode, SyntaxNode?>>> _edits = [];
    private readonly Dictionary<SyntaxNode, List<(int Position, string Line)>> _markers = [];
    private readonly string _eol;

    // Of a file that a link leads out of the build directory to, and that is never written: whether it is itself. The
    // build's own files are migrated and it is still NUKE's.
    private readonly bool _migrated;

    // Every namespace this file imports, wherever the using sits (another file's `global using` and the project's
    // <Using> items too), and the names using aliases take in it: a `type` rule can be scoped to a namespace, and
    // never speaks for a name the file gave another meaning.
    private readonly List<GlobalUsing> _usings;
    private readonly HashSet<string> _imports;
    private readonly Dictionary<string, string> _aliasTargets = new(StringComparer.Ordinal);

    // `using static Nuke.Common.NukeBuild;`: RootDirectory and the like by their bare names, in any class.
    private readonly bool _nukeBuildStatic;

    // Constraints a `type_constraint` rule removes, by the declaration that owns the clause (one edit each):
    // the clause's index there, and the constraint's index in the clause.
    private readonly Dictionary<SyntaxNode, List<(int Clause, int Constraint)>> _constraintRemovals = [];

    // TAMP-MIGRATE comments that were in the file before this run, by position, with the rule ids they name;
    // and the ones this run arrived at again (the same rule, on the node the comment sits above).
    private readonly Dictionary<int, List<(string Id, string Text)>> _existingMarkers = [];
    private readonly HashSet<(int Position, string Id)> _rederived = [];

    private const string ExistingMarker = "tamp-migrate-existing-marker";
    private static readonly System.Text.RegularExpressions.Regex MarkerComment = new(
        NukeMigrator.MarkerPrefix + @"\((?<id>[^)\s]+)\)(?::[ \t]*(?<text>[^\r\n]*))?",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    // Tool families this file calls (by using static or qualified class), and the ones with a call left as-is.
    private readonly HashSet<ToolFamily> _familiesUsed = [];
    private readonly HashSet<ToolFamily> _familiesLeft = [];

    public FileMigration(MigrationMapping mapping, MigrationOptions options, string path, SyntaxTree tree, BuildIndex build, List<MigrationSite> sites)
    {
        _mapping = mapping;
        _options = options;
        _path = path;
        Tree = tree;
        _build = build;
        _migrated = build.Outside.Contains(tree) ? build.OutsideMigrated.Contains(tree) : build.Migrated;
        _sites = sites;
        var text = tree.GetText().ToString();
        _eol = TextFile.LineEnd(text);
        var usings = tree.GetRoot().DescendantNodes().OfType<UsingDirectiveSyntax>().ToList();
        // The file's own usings and the ones that reach every file; the file's own alias is the nearer one.
        _usings = usings.Where(u => u.Name is not null)
            .Select(u => new GlobalUsing(Syntax.WithoutGlobal(u.Name!.ToString()), u.StaticKeyword != default, u.Alias?.Name.Identifier.Text))
            .Concat(build.GlobalUsings).ToList();
        _imports = _usings.Where(u => u is { Alias: null, Static: false }).Select(u => u.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var u in _usings.Where(u => u.Alias is not null)) _aliasTargets.TryAdd(u.Alias!, u.Name);

        _nukeBuildStatic = _usings.Any(u => u.Static && u.Name == NukeBuildClass);

        foreach (var trivia in tree.GetRoot().DescendantTrivia())
        {
            if (!trivia.IsKind(SyntaxKind.SingleLineCommentTrivia) && !trivia.IsKind(SyntaxKind.MultiLineCommentTrivia)) continue;
            var found = MarkerComment.Matches(trivia.ToString())
                .Select(m => (m.Groups["id"].Value, m.Groups["text"].Value.Replace("*/", "", StringComparison.Ordinal).Trim())).ToList();
            if (found.Count > 0) _existingMarkers[trivia.SpanStart] = found;
        }
    }

    public SyntaxTree Tree { get; }

    /// <summary>The lines of the file with something the migration converts or marks (1-based).</summary>
    public IEnumerable<int> Lines => _edits.Keys.Concat(_markers.Keys).Concat(Root.DescendantNodes().OfType<UsingDirectiveSyntax>().Where(u => u.Name is { } name && _mapping.IsNukeNamespace(Syntax.WithoutGlobal(name.ToString()))))
        .Select(n => n.GetLocation().GetLineSpan().StartLinePosition.Line + 1).Distinct().Order();

    /// <summary>The Tamp packages this file's converted code needs (tool wrappers, Tamp.Components).</summary>
    public HashSet<string> Packages { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Markers an earlier run left in this file that this run did not arrive at again (the construct they
    /// mark was rewritten then), with their line in the file as <see cref="Apply"/> returns it. Set by Apply.
    /// </summary>
    public List<CarriedMarker> CarriedMarkers { get; } = [];

    /// <summary>The <c>Main</c> methods whose <c>Execute&lt;T&gt;(x =&gt; x.Target)</c> calls can be converted.</summary>
    public List<EntryPointCalls> EntryPoints { get; } = [];

    private CompilationUnitSyntax Root => (CompilationUnitSyntax)Tree.GetRoot();

    public void Analyse()
    {
        var usings = _usings.Where(u => u.Alias is null).ToList();
        var staticFamilies = usings.Where(u => u.Static)
            .Select(u => _mapping.Tools.FirstOrDefault(t => u.Name == $"{t.NukeNamespace}.{t.NukeClass}"))
            .OfType<ToolFamily>()
            .Distinct()
            .ToList();
        // Every family this file reaches, by `using static ..XyzTasks` or `using Nuke.Common.Tools.Xyz`.
        var families = staticFamilies
            .Concat(usings.Where(u => !u.Static).SelectMany(u => _mapping.Tools.Where(t => t.NukeNamespace == u.Name)))
            .Distinct()
            .ToList();

        _families = staticFamilies;
        foreach (var node in Root.DescendantNodes(n => !IsWrittenOut(n)))
        {
            switch (node)
            {
                case SimpleBaseTypeSyntax b: BaseType(b); break;
                case AttributeSyntax a: Attribute(a); break;
                case InvocationExpressionSyntax i: Invocation(i, staticFamilies, families); break;
                case IdentifierNameSyntax id: Identifier(id); TypeUse(id); SettingsType(id, families); AccessInFull(id); break;
                case GenericNameSyntax g: GenericIdentifier(g); break;
                case QualifiedNameSyntax q: QualifiedType(q); NameInFull(q); break;
                case MemberAccessExpressionSyntax ma: Member(ma); break;
                case MemberBindingExpressionSyntax mb: MemberBinding(mb); break;
                case SubpatternSyntax sp: MemberPattern(sp); break;
                case MethodDeclarationSyntax m: MemberDeclaration(m, m.Identifier.Text); break;
                case PropertyDeclarationSyntax p: MemberDeclaration(p, p.Identifier.Text); ConfigurationMember(p, p.Type); RedeclaredTarget(p); break;
                case FieldDeclarationSyntax f: ConfigurationMember(f, f.Declaration.Type); break;
                case TypeConstraintSyntax c: TypeConstraint(c); break;
            }
        }
        ExecuteCalls();
        ExecutesOrder();
        AnalyseComponents();
        ExtendedAttributes();
        ToolCalls();
        SecretUses();
        ParameterKeys();
        PackageNames();
        AmbiguousTypes();
        UnmappedNames();
        DropSuperseded();
        CommentsOfCutAttributes(); // last: it looks at what the other edits of the member left
    }

    // One marker per problem. Where the components pass has said, on an overridden component target, what its
    // Inherit call did and how to restate it, the general "Tamp has no Inherit" marker on the same member adds
    // nothing; that holds for the marker an earlier run left as well, so a second run adds nothing either.
    private void DropSuperseded()
    {
        var specific = _mapping.Rules.Where(r => r.Handler == "component-target-override").Select(r => $"{NukeMigrator.MarkerPrefix}({r.Id}): This target calls Inherit").ToList();
        var general = Rules("invocation").Where(r => r.Tier == Tier.Manual && r.Names.Contains("Inherit")).Select(r => r.Id).ToList();
        if (specific.Count == 0 || general.Count == 0) return;
        foreach (var (anchor, lines) in _markers)
        {
            var said = lines.Select(l => l.Line).Append(anchor.GetLeadingTrivia().ToFullString());
            if (!said.Any(text => specific.Any(s => text.Contains(s, StringComparison.Ordinal)))) continue;
            var span = anchor.GetLocation().GetLineSpan();
            foreach (var id in general)
            {
                if (lines.RemoveAll(l => l.Line.StartsWith($"// {NukeMigrator.MarkerPrefix}({id}):", StringComparison.Ordinal)) == 0) continue;
                _sites.RemoveAll(s => s.File == _path && s.RuleId == id
                    && s.Line > span.StartLinePosition.Line && s.Line <= span.EndLinePosition.Line + 1);
            }
        }
    }

    // ---------------------------------------------------------------- matchers

    private void BaseType(SimpleBaseTypeSyntax b)
    {
        var name = b.Type switch { QualifiedNameSyntax q => q.Right.Identifier.Text, SimpleNameSyntax s => s.Identifier.Text, _ => null };
        foreach (var rule in Rules("base_type").Where(r => r.Names.Contains(name!)))
        {
            if (rule.Handler == "configuration-class")
            {
                ConfigurationClass(b, rule);
                continue;
            }
            if (rule.RewriteKind == "handler") continue; // the components handlers: AnalyseComponents
            if (rule.RewriteKind == "rename")
                Edit(b.Type, n => SyntaxFactory.ParseTypeName(b.Type is QualifiedNameSyntax { Left: var left } ? $"{InTampNamespace(left)}.{rule.RewriteTo}" : rule.RewriteTo!).WithTriviaFrom(n));
            Site(b, rule, Outcome.Applied, null);
        }
    }

    private void Attribute(AttributeSyntax a)
    {
        var name = Syntax.AttributeName(a);
        var member = a.FirstAncestorOrSelf<MemberDeclarationSyntax>();
        var siblings = member?.AttributeLists.SelectMany(l => l.Attributes).Select(Syntax.AttributeName).ToList() ?? [];

        var filed = Rules("attribute").FirstOrDefault(r => r.Handler == "parameters-file" && r.Names.Contains(NukesName(a)));
        if (filed is not null && ExtendedName(a) is not null) ParametersFile(a, member, filed, needsText: false);
        if (IsBoundWithoutNuke(a)) return; // the build's own `[CI]`

        // A [Parameter] next to [Secret] is consumed by the secret-field handler.
        if (name == "Parameter" && siblings.Contains("Secret")) return;

        // A property only NUKE's attribute has. The rest of the attribute is still looked at, but not called applied.
        var arguments = Rules("attribute").Where(r => r.Arguments.Count > 0 && r.Names.Contains(name) && Sets(a, r) && (!_build.DeclaredAttributes.Contains(name) || IsMarked(a, r.Id))).ToList();
        foreach (var rule in arguments)
        {
            if (rule.Handler == "generated-projects") GeneratedProjects(a, rule);
            else Resolve(a, rule, rewritten: false);
        }

        var needsText = false;
        // Beside whatever else is said about the parameter: the type stays a problem when that is settled.
        if (Rules("attribute").FirstOrDefault(r => r.Handler == "parameter-type" && r.Names.Contains(name)) is { } typing) needsText = ParameterType(a, member, typing);
        if (filed is not null && ExtendedName(a) is null) ParametersFile(a, member, filed, needsText);
        if (name == "Parameter") TampsSwitch(a, member, needsText);

        if (Rules("attribute").FirstOrDefault(r => r.Handler == "parameter-unbound" && r.Names.Contains(name)) is { } binding && ParameterUnbound(a, member, binding) is { } unbound)
        {
            Mark(a, binding.Id, Outcome.Manual, unbound);
            return;
        }

        // What a parameter is called from outside is a site of its own when it changes: the attribute compiles as
        // written, so "applied" would be the last anyone hears of it.
        if (Rules("attribute").FirstOrDefault(r => r.Handler == "parameter-name" && r.Names.Contains(name)) is { } naming && ParameterRenamed(a, naming) is { } renamed)
        {
            Mark(a, naming.Id, Outcome.Assisted, renamed);
            return;
        }

        foreach (var rule in Rules("attribute").Where(r => r.Arguments.Count == 0 && r.Names.Contains(name) && IsNukes(a, r, name)))
        {
            if (arguments.Count > 0 && rule.Tier == Tier.Auto) continue;
            switch (rule.RewriteKind, rule.Handler)
            {
                case ("handler", "parameter-name" or "parameter-switch" or "parameter-unbound" or "parameter-type" or "parameters-file"):
                    break;
                case ("keep", _):
                    Resolve(a, rule); // auto: applied; assisted (valid as written, but check): marker
                    break;
                case ("rename", _):
                    Edit(a.Name, n => SyntaxFactory.IdentifierName(rule.RewriteTo!).WithTriviaFrom(n));
                    Resolve(a, rule);
                    break;
                case ("handler", "from-path"):
                    FromPath(a, rule);
                    break;
                case ("handler", "secret-field"):
                    SecretField(a, rule);
                    break;
                default:
                    Resolve(a, rule, rewritten: false);
                    break;
            }
        }
    }

    // `Nuke.Common.Tools.DotNet.DotNetTasks` in front of a call that ToolCall converted or marked.
    private readonly HashSet<ExpressionSyntax> _toolClassesInFull = [];

    private void Invocation(InvocationExpressionSyntax inv, List<ToolFamily> staticFamilies, List<ToolFamily> families)
    {
        if (inv.Expression is MemberBindingExpressionSyntax binding)
        {
            // `x?.Name(..)`: a rule that rewrites nothing can still say so. A rewrite would have to reshape the
            // conditional access, and a receiver can't be read off it.
            foreach (var rule in Rules("invocation").Where(r => r.RewriteKind is null && r.Receiver is null && r.Names.Contains(binding.Name.Identifier.Text) && IsNukes(inv, r, binding.Name.Identifier.Text) && Reaches(inv, r)))
                Resolve(inv, rule, rewritten: false);
            return;
        }

        var name = Syntax.InvokedName(inv);
        if (name is null || IsBoundWithoutNuke(inv)) return;
        var receiver = Syntax.Receiver(inv);
        var receiverName = (receiver as IdentifierNameSyntax)?.Identifier.Text;
        // `Serilog.Log.Information(..)` names the receiver `Log` too: match a rule's receiver on the last name.
        var receiverTail = receiver switch
        {
            IdentifierNameSyntax id => id.Identifier.Text,
            MemberAccessExpressionSyntax ma => ma.Name.Identifier.Text,
            _ => null,
        };

        // NUKE tool task: `DotNetBuild(..)` under `using static ..DotNetTasks`, `DotNetTasks.DotNetBuild(..)`, or that with
        // the class named in full, where a using of the family's says that Tamp's will be in scope.
        var family = receiverName is not null
            ? _mapping.Tools.FirstOrDefault(t => t.NukeClass == receiverName)
            : receiver is null ? staticFamilies.FirstOrDefault(t => t.Verbs.ContainsKey(name) || name.StartsWith(t.VerbPrefix, StringComparison.Ordinal))
            : families.FirstOrDefault(t => Syntax.WithoutGlobal(InOneLine(receiver)) == $"{t.NukeNamespace}.{t.NukeClass}" && IsNukesName($"{t.NukeNamespace}.{t.NukeClass}"));
        if (family is not null)
        {
            if (receiverName is null && receiver is not null) _toolClassesInFull.Add(receiver);
            ToolCall(inv, family, name);
            return;
        }

        if (receiverName is not null && _mapping.Gaps.Any(g => g.NukeClasses.Contains(receiverName))) return; // UnmappedNames

        if (receiver is null && inv.Expression is IdentifierNameSyntax field && _build.ToolFields.Contains(field.Identifier.Text))
        {
            foreach (var rule in Rules("field_invocation"))
            {
                if (rule.RewriteKind == "template" && !rule.RewriteTo!.Contains("{receiver}.", StringComparison.Ordinal))
                {
                    Resolve(inv, rule, rewritten: false);
                    continue;
                }
                if (rule.RewriteKind == "template")
                    Edit(inv, n => Template(rule.RewriteTo!, field.Identifier.Text, ArgsText((InvocationExpressionSyntax)n)).WithTriviaFrom(n));
                Resolve(inv, rule, rewritten: rule.RewriteKind == "template");
            }
            return;
        }

        // `Name<T>(..)`: a NUKE overload with type arguments (`Before<IRestore>()`). Its own rules first.
        var typeArguments = Syntax.InvokedTypeArguments(inv);
        // Something of another package's: only an extension of NUKE's for any type at all can still be meant (a rule with a namespace).
        var another = IsAnotherPackages(inv);
        if (typeArguments is not null && !another)
        {
            var generic = Rules("generic_invocation").Where(r => r.Names.Contains(name)).ToList();
            foreach (var rule in generic)
            {
                if (rule.Handler == "component-target") ComponentTarget(inv, rule, name, typeArguments);
                else Resolve(inv, rule, rewritten: false);
            }
            if (generic.Count > 0) return;
        }

        if (!another && typeArguments is null && (EdgeTarget(inv, name) || ProducesOutside(inv))) return;

        foreach (var rule in Rules("invocation").Where(r => r.Names.Contains(name) && IsNukes(inv, r, name)))
        {
            if (rule.Receiver is not null && rule.Receiver != receiverTail) continue;
            if (!Reaches(inv, rule)) continue;
            if (rule.Receiver is null && receiverName is not null && BclReceivers.Contains(receiverName)) continue;

            // An auto rule speaks for the call it names, which has no type arguments. `Name<T>(..)` is another
            // overload that Tamp's method of the same name may not have, so it is never applied by name.
            if (typeArguments is not null && rule.Tier == Tier.Auto)
            {
                Mark(inv, rule.Id, Outcome.Manual,
                    $"{name}{typeArguments} has type arguments; {rule.Id} covers the call without them, and no rule covers this form. Port it by hand.");
                continue;
            }

            switch (rule.RewriteKind)
            {
                case "keep":
                    if (!MarkedForOlderTamp(inv, rule, name)) Resolve(inv, rule, rewritten: true);
                    break;
                case "rename":
                    Edit(inv, n => Rename((InvocationExpressionSyntax)n, rule.RewriteTo!));
                    Resolve(inv, rule);
                    break;
                case "template" when receiver is not null || !rule.RewriteTo!.Contains("{receiver}", StringComparison.Ordinal):
                    Edit(inv, n =>
                    {
                        var visited = (InvocationExpressionSyntax)n;
                        var template = rule.RewriteTo!;
                        // Keep a fluent chain's line break: `{receiver}.` takes the original `\n    .` with it.
                        if (visited.Expression is MemberAccessExpressionSyntax vma)
                            template = template.Replace("{receiver}.", vma.Expression.WithoutLeadingTrivia().ToFullString() + vma.OperatorToken.ToFullString(), StringComparison.Ordinal);
                        var r = Syntax.Receiver(visited)?.ToString() ?? "";
                        return Template(template, r, ArgsText(visited)).WithTriviaFrom(n);
                    });
                    Resolve(inv, rule);
                    break;
                case "handler":
                    break; // EdgeTarget's neighbours: ProducesOutside, ExecutesOrder
                default:
                    Resolve(inv, rule, rewritten: false);
                    break;
            }
        }
    }

    private void Identifier(IdentifierNameSyntax id)
    {
        string? unknown = null;
        // Invoked names belong to the invocation rules; names inside usings, attribute names and qualified
        // names (namespaces) aren't the build's API surface. The first name of a qualified one is: `x is
        // GitProtocol.Ssh` reads as a type name, and names the enum all the same.
        if (id.Parent is InvocationExpressionSyntax inv && inv.Expression == id) return;
        if (id.Parent is MemberAccessExpressionSyntax ma && ma.Name == id
            && ma.Expression is not (ThisExpressionSyntax or BaseExpressionSyntax or IdentifierNameSyntax { Identifier.Text: "NukeBuild" }) && !IsProtectedOnBuild(ma, out unknown))
        {
            if (unknown is not null && Rules("identifier").FirstOrDefault(r => r.Names.Contains(id.Identifier.Text)) is { } of && (!_migrated || IsMarked(id, of.Id)))
                Mark(id, of.Id, Outcome.Manual, $"{ma} was left as written: {ma.Expression} derives from {unknown}, which isn't in the build's files, so it isn't known whether this is NUKE's or one that {unknown} declares. NUKE's is protected in Tamp: read it in the build class.");
            return;
        }
        if (id.Parent is MemberAccessExpressionSyntax { Parent: InvocationExpressionSyntax } ima && ima.Name == id) return;
        if (id.Parent is QualifiedNameSyntax qualified && qualified.Left != id) return;
        if (id.FirstAncestorOrSelf<UsingDirectiveSyntax>() is not null) return;
        if (id.Parent is AttributeSyntax || id.Parent.IsKind(SyntaxKind.GotoStatement)) return; // `goto X;` names a label
        if (id.Parent is SimpleBaseTypeSyntax && Rules("base_type").Any(r => r.Names.Contains(id.Identifier.Text))) return;
        if (id.Parent is TypeConstraintSyntax && Rules("type_constraint").Any(r => r.Names.Contains(id.Identifier.Text))) return;
        // `[Partition(2)] readonly Partition P;`: the attribute's rule already speaks for the declaration.
        if (id.Parent is VariableDeclarationSyntax or PropertyDeclarationSyntax
            && id.FirstAncestorOrSelf<MemberDeclarationSyntax>() is { } declared
            && declared.AttributeLists.SelectMany(l => l.Attributes).Any(a => Syntax.AttributeName(a) == id.Identifier.Text)
            && Rules("attribute").Any(r => r.Names.Contains(id.Identifier.Text)))
            return;

        foreach (var rule in Rules("identifier").Where(r => r.Names.Contains(id.Identifier.Text)))
        {
            if (IsOfAnAttribute(id)) continue;
            if (IsOwnComponentName(id, rule)) continue; // the build's own interface that shares a NUKE component's name
            if (!IsNukesByName(id, rule, id.Identifier.Text)) continue;
            if (rule.RewriteKind is null && !_migrated && IsBuildsOwn(id, rule)) continue;
            if (Qualified(id, rule))
            {
                Site(id, rule, Outcome.Applied, null);
                continue;
            }
            if (id.Parent is SimpleBaseTypeSyntax && UnshippedText(rule, id.Identifier.Text) is { } contributed)
            {
                Mark(id, rule.Id, Outcome.Manual, contributed);
                continue;
            }
            if (rule.RewriteKind == "rename")
                Edit(id, n => SyntaxFactory.IdentifierName(rule.RewriteTo!).WithTriviaFrom(n));
            Resolve(id, rule, rewritten: rule.RewriteKind is "keep" or "rename");
        }
    }

    // `x.AllProjects` (not invoked).
    private void Member(MemberAccessExpressionSyntax ma)
    {
        if (ma.Parent is InvocationExpressionSyntax inv && inv.Expression == ma) return;
        GeneratedProjectRead(ma, ma.Expression, ma.Name.Identifier.Text);
        foreach (var rule in MemberRules(ma.Name.Identifier.Text).Where(r => IsNukes(ma, r, ma.Name.Identifier.Text)))
        {
            if (rule.RewriteKind == "rename")
                Edit(ma, n => ((MemberAccessExpressionSyntax)n).WithName(SyntaxFactory.IdentifierName(rule.RewriteTo!).WithTriviaFrom(((MemberAccessExpressionSyntax)n).Name)));
            Resolve(ma, rule, rewritten: rule.RewriteKind is "keep" or "rename");
        }
    }

    // `x?.AllProjects` (not invoked).
    private void MemberBinding(MemberBindingExpressionSyntax mb)
    {
        if (mb.Parent is InvocationExpressionSyntax inv && inv.Expression == mb) return;
        if (mb.FirstAncestorOrSelf<ConditionalAccessExpressionSyntax>() is { } access) GeneratedProjectRead(mb, access.Expression, mb.Name.Identifier.Text);
        foreach (var rule in MemberRules(mb.Name.Identifier.Text).Where(r => IsNukes(mb, r, mb.Name.Identifier.Text)))
        {
            if (rule.RewriteKind == "rename")
                Edit(mb, n => ((MemberBindingExpressionSyntax)n).WithName(SyntaxFactory.IdentifierName(rule.RewriteTo!).WithTriviaFrom(((MemberBindingExpressionSyntax)n).Name)));
            Resolve(mb, rule, rewritten: rule.RewriteKind is "keep" or "rename");
        }
    }

    // `x is { Tags.Count: 0 }`: a member read by a property pattern. Marked only; no rule rewrites one.
    private void MemberPattern(SubpatternSyntax pattern)
    {
        var path = pattern.ExpressionColon?.Expression;
        while (path is MemberAccessExpressionSyntax ma) path = ma.Expression; // the later names are Member's
        if (path is not IdentifierNameSyntax read) return;
        foreach (var rule in MemberRules(read.Identifier.Text).Where(r => IsNukes(read, r, read.Identifier.Text))) Resolve(read, rule, rewritten: false);
    }

    // `member` also matches a declaration of the name (MemberDeclaration); `member_access` is the access only.
    private IEnumerable<MappingRule> MemberRules(string name) =>
        _mapping.Rules.Where(r => r.MatchKind is "member" or "member_access" && r.Names.Contains(name) && InBuild(r));

    // `IEnumerable<Project>`, `Project p`, `(Project)x`: a name where only a type can be. A local, field or
    // property that happens to have the name is not one, so a rename here can't reach it.
    private void TypeUse(IdentifierNameSyntax id)
    {
        if (id.Parent is QualifiedNameSyntax or AliasQualifiedNameSyntax || id.FirstAncestorOrSelf<UsingDirectiveSyntax>() is not null) return;
        if (!SyntaxFacts.IsInTypeOnlyContext(id) && !(id.Parent is ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax nameOf } && IsNameof(nameOf) && !Visible(id).Any())) return;
        var name = id.Identifier.Text;
        // The bare name is NUKE's only if nothing nearer claims it: a type the build declares (it wins over an
        // imported one), or a using alias, in this file or global.
        if (_build.DeclaredTypes.Contains(name) || _aliasTargets.ContainsKey(name)) return;
        foreach (var rule in Rules("type").Where(r => r.Names.Contains(name)))
        {
            if (IsBaseTypeRules(id, name)) continue;
            if (rule.Namespace is { } ns && !_imports.Contains(ns)) continue;
            if (rule.RewriteKind == "rename")
                Edit(id, n => SyntaxFactory.IdentifierName(rule.RewriteTo!).WithTriviaFrom(n));
            Resolve(id, rule, rewritten: rule.RewriteKind is "keep" or "rename");
        }
    }

    // `class Build : NukeBuild`: a base_type rule's, which a type rule for the name elsewhere leaves to it.
    private bool IsBaseTypeRules(TypeSyntax type, string name) => type.Parent is SimpleBaseTypeSyntax && Rules("base_type").Any(r => r.Names.Contains(name));

    // `Nuke.Common.ProjectModel.Project`, `global::Nuke.Common.ProjectModel.Project`: the type named in full.
    // It needs no using and can't be anything else, so it becomes the Tamp type named in full.
    private void QualifiedType(QualifiedNameSyntax q)
    {
        if (q.Parent is QualifiedNameSyntax || q.Right is not IdentifierNameSyntax right) return;
        if (q.FirstAncestorOrSelf<UsingDirectiveSyntax>() is not null) return;
        var left = q.Left.ToString();
        // `PM.Project` under `using PM = Nuke.Common.ProjectModel;` is the same type.
        var ns = q.Left is IdentifierNameSyntax alias && _aliasTargets.TryGetValue(alias.Identifier.Text, out var target) ? target : Syntax.WithoutGlobal(left);
        foreach (var rule in Rules("type").Where(r => r.Namespace == ns && r.Names.Contains(right.Identifier.Text)))
        {
            if (IsBaseTypeRules(q, right.Identifier.Text)) continue;
            if (rule.RewriteKind == "rename")
            {
                var to = _mapping.Namespaces.TryGetValue(rule.Namespace!, out var tamp) ? $"{tamp}.{rule.RewriteTo}" : rule.RewriteTo!;
                if (left.StartsWith("global::", StringComparison.Ordinal) && to.Contains('.', StringComparison.Ordinal)) to = "global::" + to;
                Edit(q, n => SyntaxFactory.ParseName(to).WithTriviaFrom(n));
            }
            Resolve(q, rule, rewritten: rule.RewriteKind is "keep" or "rename");
        }
    }

    // `where T : INukeBuild`.
    private void TypeConstraint(TypeConstraintSyntax constraint)
    {
        var name = constraint.Type switch { QualifiedNameSyntax q => q.Right.Identifier.Text, SimpleNameSyntax s => s.Identifier.Text, _ => null };
        if (name is null || constraint.Parent is not TypeParameterConstraintClauseSyntax clause || clause.Parent is not { } owner) return;
        foreach (var rule in Rules("type_constraint").Where(r => r.Names.Contains(name)))
        {
            if (rule.RewriteKind != "remove")
            {
                Resolve(constraint, rule, rewritten: rule.RewriteKind == "keep");
                continue;
            }

            var parameter = clause.Name.Identifier.Text;
            var written = $"where {parameter} : {name}";
            var index = Syntax.ConstraintClauses(owner).IndexOf(clause);
            // Removing it must not take anything else with it. A directive around or inside the clause means
            // another configuration compiles something else here; a comment inside it has nowhere to go.
            var kept =
                index < 0 ? "this declaration isn't one the rewrite edits"
                : clause.ContainsDirectives ? "a preprocessor directive sits around or inside the clause, and removing it could change what another configuration compiles"
                : Syntax.HasInnerContent(clause) ? "the clause has a comment inside it that removing it would lose"
                : null;
            if (kept is not null)
            {
                Mark(constraint, rule.Id, Outcome.Manual, $"`{written}` is left as written: {kept}. Tamp has no {name}; remove the constraint by hand.");
                continue;
            }

            if (!_constraintRemovals.TryGetValue(owner, out var removals))
            {
                var list = _constraintRemovals[owner] = removals = [];
                Edit(owner, n => WithoutConstraints(n, list));
            }
            removals.Add((index, clause.Constraints.IndexOf(constraint)));

            // Without the constraint, `T` is any type. That is all a returned `(T)(object)this` needs; anything
            // else the declaration does with T (a parameter, a local, a call that returns it, a receiver) may
            // have relied on what the constraint gave it, and the rewrite can't tell.
            if (UsesConstrained(owner, parameter))
                Mark(constraint, rule.Id, Outcome.Assisted,
                    $"Removed `{written}` (Tamp has no {name}). {parameter} is used here beyond a returned `({parameter})(object)this` cast, and what was reached through it "
                    + $"({name}'s members, such as RootDirectory or IsLocalBuild) no longer resolves on {parameter}: constrain {parameter} to a type that declares what is used, or take it from the build class.");
            else
                Resolve(constraint, rule, rewritten: true);
        }
    }

    // True when the declaration names its type parameter anywhere but: a `where` clause's own `T :`, the
    // return type of the method that declares it, and a `(T)x` cast or `new T()` that is the whole value returned.
    private static bool UsesConstrained(SyntaxNode owner, string parameter)
    {
        foreach (var id in owner.DescendantNodes().OfType<IdentifierNameSyntax>().Where(i => i.Identifier.Text == parameter))
        {
            if (id.Parent is TypeParameterConstraintClauseSyntax named && named.Name == id) continue;
            if (owner is MethodDeclarationSyntax method && method.ReturnType == id) continue;
            if (owner is LocalFunctionStatementSyntax function && function.ReturnType == id) continue;
            // `(T)x` or `new T()` that is the whole value returned: nothing in here reads from it.
            if (id.Parent is CastExpressionSyntax or ObjectCreationExpressionSyntax)
            {
                var value = id.Parent;
                while (value.Parent is ParenthesizedExpressionSyntax parenthesized) value = parenthesized;
                if (value.Parent is ArrowExpressionClauseSyntax or ReturnStatementSyntax) continue;
            }
            return true;
        }
        return false;
    }

    // The declaration without the constraints a rule removed. With several constraints in a clause the others
    // stay (`where T : class, INukeBuild` -> `where T : class`); a clause left with none goes, and the
    // comments that were around it stay.
    private static SyntaxNode WithoutConstraints(SyntaxNode owner, List<(int Clause, int Constraint)> removals)
    {
        // Last clause first: an earlier clause's trailing trivia then already holds what a later one left.
        foreach (var group in removals.GroupBy(r => r.Clause).OrderByDescending(g => g.Key))
        {
            var clause = Syntax.ConstraintClauses(owner)[group.Key];
            var constraints = clause.Constraints;
            foreach (var i in group.Select(r => r.Constraint).OrderByDescending(i => i)) constraints = constraints.RemoveAt(i);
            if (constraints.Count > 0)
            {
                owner = owner.ReplaceNode(clause, clause.WithConstraints(constraints).WithTrailingTrivia(clause.GetTrailingTrivia()));
                continue;
            }

            var before = clause.GetFirstToken().GetPreviousToken();
            var between = Joined(before.TrailingTrivia, clause.GetLeadingTrivia(), clause.GetTrailingTrivia());
            owner = owner.ReplaceToken(before, before.WithTrailingTrivia(between));
            owner = Syntax.WithConstraintClauses(owner, Syntax.ConstraintClauses(owner).RemoveAt(group.Key));
        }
        return owner;
    }

    // What a removed clause leaves between the token in front of it and the one after: of the two separators
    // it sat between, the one that followed it; and every comment that was around it, on the token in front.
    private static SyntaxTriviaList Joined(SyntaxTriviaList before, SyntaxTriviaList leading, SyntaxTriviaList trailing)
    {
        var head = before.Concat(leading).ToList();
        var indent = new List<SyntaxTrivia>(); // the space or indentation directly in front of `where`
        while (head.Count > 0 && head[^1].IsKind(SyntaxKind.WhitespaceTrivia))
        {
            indent.Insert(0, head[^1]);
            head.RemoveAt(head.Count - 1);
        }
        if (!head.Any(Syntax.IsContent)) return trailing;

        var ownLine = head[^1].IsKind(SyntaxKind.EndOfLineTrivia); // the comment in front ended its line
        if (trailing.Any(Syntax.IsContent))
        {
            // A comment after the clause too: it takes the clause's place on its line.
            if (ownLine) head.AddRange(indent);
            head.AddRange(ownLine ? trailing.SkipWhile(t => t.IsKind(SyntaxKind.WhitespaceTrivia)) : trailing);
        }
        else if (!ownLine)
        {
            head.AddRange(trailing);
        }
        else if (!trailing.Any(SyntaxKind.EndOfLineTrivia))
        {
            head.AddRange(indent); // what followed the clause on its line now starts that line
        }
        return SyntaxFactory.TriviaList(head);
    }

    // Whether a rule that goes by a name is looking at NUKE's construct. In a build that is still NUKE's it is, unless
    // C# binds the name without NUKE. In a migrated one the name no longer says so where the construct is Tamp's as well (a rule with
    // `also_tamp`: `Requires(() => X != null)`, `[GitRepository]`), or where this very name is bound to something the
    // build declares (its own `InvokedTargets` parameter, its own `ReportSummary()`): what decides is whether the
    // marker is still there. Taking it off is how a person says it is settled (#282).
    // Nor is it where the receiver is of a type that is known to be another package's (#346). A rule with a namespace is about an
    // extension for any type (`ForEach`), so there the type says nothing.
    private bool IsNukes(SyntaxNode node, MappingRule rule, string name) =>
        !IsBoundWithoutNuke(node) && (rule.Namespace is not null || !IsAnotherPackages(node)) && IsNukesByName(node, rule, name);

    // The same for a name, or a call of the build's own, that is looked at for what it holds or does: `Partition.GetCurrent(..)`
    // on a field of the build's, a helper that adds bodies to a target.
    private bool IsNukesByName(SyntaxNode node, MappingRule rule, string name) =>
        !_migrated || IsMarked(node, rule.Id) || !(rule.AlsoTamp || IsBuildsOwn(node, name));

    // A field `GitVersion` doesn't make `[GitVersion]` the build's own: an attribute is bound to a type, a type
    // reference too, and a call to a method.
    private bool IsBuildsOwn(SyntaxNode node, string name)
    {
        switch (node)
        {
            case AttributeSyntax: return _build.DeclaredAttributes.Contains(name);
            case InvocationExpressionSyntax { Expression: SimpleNameSyntax called }: return !Model.LookupSymbols(called.SpanStart, name: name).IsEmpty;
            case InvocationExpressionSyntax inv:
                return _build.Methods.TryGetValue(name, out var methods) && (methods.Any(m => m.IsExtension) || !IsDefinition(Syntax.Receiver(inv)));
            case IdentifierNameSyntax id:
                return SyntaxFacts.IsInTypeOnlyContext(id)
                    ? !Model.LookupNamespacesAndTypes(id.SpanStart, name: name).IsEmpty
                    : Visible(id).Any();
            default: return false;
        }
    }

    private static bool IsMarked(SyntaxNode node, string id) =>
        Anchor(node).GetLeadingTrivia().ToFullString().Contains($"{NukeMigrator.MarkerPrefix}({id})", StringComparison.Ordinal);

    // `.DependsOn<ICompile>(x => x.Compile)`, `.Before<IRestore>()`: NUKE's reference to a target that another
    // type declares, which is how a components build names an inherited target. Tamp's DependsOn / Before /
    // After / Triggers / TriggeredBy take targets or names and none is generic, so the lambda form becomes
    // the name and every other form is marked. A generic form is never kept as written.
    private void ComponentTarget(InvocationExpressionSyntax inv, MappingRule rule, string name, TypeArgumentListSyntax typeArguments)
    {
        // One simple type name: `nameof(Qualified.Name.Target)` would keep a NUKE namespace, and applied means it compiles.
        var type = typeArguments.Arguments is [IdentifierNameSyntax simple] ? simple.Identifier.Text : null;
        // What it is, when the name is an alias: `using Cp = Nuke.Components.ICompile;`.
        var named = type is null ? null : _build.Components.Unaliased(typeArguments.Arguments[0]);
        var isAlias = named is not null && named != typeArguments.Arguments[0];
        var component = !isAlias ? type : _build.Components.NukeName(typeArguments.Arguments[0]) ?? ComponentSyntax.SimpleName(named!);
        var declared = !isAlias ? type is not null && _build.DeclaredTypes.Contains(type)
            : Typed.GetSymbolInfo(typeArguments.Arguments[0]).Symbol is INamedTypeSymbol { TypeKind: not TypeKind.Error };
        var shown = isAlias ? $"{type} ({InOneLine(named!)})" : type;
        var arguments = inv.ArgumentList.Arguments;
        var targets = arguments.Select(a => Syntax.LambdaMember(a.Expression)).ToList();
        var byName = string.Join(", ", targets.Select(t => $"nameof({type}.{t})"));

        string? why =
            type is null
                ? $"{name}{typeArguments} isn't a form the mapping reads. Tamp's {name} takes targets or names and has no generic form: write .{name}(nameof(<Component>.<Target>))."
            : arguments.Count == 0
                ? $"NUKE's {name}<{type}>() is shorthand for the one target {type} declares. Tamp's {name} takes targets or names and has no generic form: write .{name}(nameof({type}.<Target>)) with that target's name."
            : targets.Any(t => t is null)
                ? $"{name}<{type}>(...) names its targets in a way the rewrite can't read (it expects `x => x.Target`). Tamp's {name} has no generic form: write .{name}(nameof({type}.<Target>))."
            : inv.ArgumentList.ContainsDirectives
                ? $"{name}<{type}>(...) has a preprocessor directive among its arguments, so it is left as written. Tamp's {name} has no generic form: write .{name}({byName}) for the targets each configuration names."
            // NUKE's parameter name isn't Tamp's. One named argument is just the argument; with several, the
            // names may be doing something (an order), so they are not second-guessed.
            : arguments.Count > 1 && arguments.Any(a => a.NameColon is not null)
                ? $"{name}<{type}>(...) passes its targets as named arguments, and Tamp's {name} names its parameter differently and has no generic form: write .{name}({byName})."
            : !declared && Rules("identifier").FirstOrDefault(r => r.Tier == Tier.Manual && r.Names.Contains(component!)) is { } unmapped
                ? $"{name}<{type}>(...) names a target of {shown}, which has no Tamp counterpart ({unmapped.Id}). Tamp's {name} has no generic form: once that target is on the build class, write .{name}({targets[0]})."
            : null;
        if (why is not null)
        {
            Mark(inv, rule.Id, Outcome.Manual, why);
            return;
        }

        Edit(inv, n =>
        {
            var visited = (InvocationExpressionSyntax)n;
            var generic = visited.Expression switch
            {
                MemberAccessExpressionSyntax { Name: GenericNameSyntax g } => g,
                GenericNameSyntax g => g,
                _ => null,
            };
            if (generic is null) return n;
            // The type as it is after the rewrite: a rule may have renamed it.
            var component = generic.TypeArgumentList.Arguments[0].WithoutTrivia().ToString();
            var plain = SyntaxFactory.IdentifierName(generic.Identifier.WithoutTrivia()).WithTriviaFrom(generic);
            ExpressionSyntax callee = visited.Expression is MemberAccessExpressionSyntax ma ? ma.WithName(plain) : plain;
            // The argument is replaced whole (its name too, when it had one): a comment inside it goes in front.
            var names = visited.ArgumentList.Arguments.Select((a, i) =>
                SyntaxFactory.Argument(SyntaxFactory.ParseExpression($"nameof({component}.{targets[i]})"))
                    .WithLeadingTrivia(a.GetLeadingTrivia().AddRange(Syntax.InnerComments(a)))
                    .WithTrailingTrivia(a.GetTrailingTrivia()));
            return visited.WithExpression(callee).WithArgumentList(visited.ArgumentList.WithArguments(
                SyntaxFactory.SeparatedList(names, visited.ArgumentList.Arguments.GetSeparators())));
        });

        // `nameof(I.Target)` compiles only if the migrated build has an `I` with that member: one of its own, or
        // a component Tamp ships under NUKE's name. Any other I (a NUKE-based package's) is not known to exist.
        var shipped = declared ? null : _mapping.Components.Interface(component!);
        var known = declared
            || (shipped is not null && targets.All(t => _mapping.Components.TampClosure(component!).Any(i => _mapping.Components.Interface(i)!.Members.Contains(t!))));
        // The output is the plain call, so a marker about it is the plain call's rule: a second run finds it there.
        var older = Rules("invocation").Where(r => r.Since is not null && r.Names.Contains(name)).Any(r => MarkedForOlderTamp(inv, r, name));
        if (!known)
            Mark(inv, rule.Id, Outcome.Assisted,
                $"{name}<{type}>(...) became {name}({byName}). "
                + (shipped is null ? $"{shown} is not declared in this build and is not a component Tamp ships" : $"Tamp's {shipped.Name} declares {string.Join(", ", shipped.Members)} only")
                + $", so the name resolves only once a Tamp-side {type} declares that target.");
        else if (!older)
            Site(inv, rule, Outcome.Applied, null);
    }

    // A member declared with a rule's name: NUKE's `protected override void OnBuildInitialized()`.
    private void MemberDeclaration(MemberDeclarationSyntax member, string name)
    {
        foreach (var rule in Rules("member").Where(r => r.Handler is null && r.Names.Contains(name)))
            Resolve(member, rule, rewritten: false);
    }

    // `Configure<DotNetPackSettings>`: an identifier rule matched on a generic name.
    private void GenericIdentifier(GenericNameSyntax g)
    {
        if (g.Parent is InvocationExpressionSyntax inv && inv.Expression == g) return;
        if (g.Parent is MemberAccessExpressionSyntax ma && ma.Name == g) return;
        if (IsComponentHookType(g)) return; // a component's settings hook: components.members says what to do
        foreach (var rule in Rules("identifier").Where(r => r.Names.Contains(g.Identifier.Text)))
            Resolve(g, rule, rewritten: false);
    }

    // `DotNetBuildSettings BuildDefaults(DotNetBuildSettings s)`: after the usings change, a NUKE settings type
    // name silently names Tamp's type of the same name, whose setters differ. Derived from each family's verbs.
    private void SettingsType(IdentifierNameSyntax id, IReadOnlyList<ToolFamily> families)
    {
        var name = id.Identifier.Text;
        if (!name.EndsWith("Settings", StringComparison.Ordinal)) return;
        if (id.Parent is MemberAccessExpressionSyntax ma && ma.Name == id) return;
        var family = families.FirstOrDefault(f => f.Verbs.ContainsKey(name[..^"Settings".Length]));
        if (family is null) return;
        Mark(id, family.Id, Outcome.Manual,
            $"{name} here was NUKE's settings type; it now names Tamp's {name}, whose setters differ. Check each setter used on it against {family.Id}'s settings, or inline them into the {family.Facade} call.");
    }

    // With the template Configuration removed, `Configuration` means Tamp's enum: flag where it's declared.
    private void ConfigurationMember(MemberDeclarationSyntax member, TypeSyntax type)
    {
        if (type is not IdentifierNameSyntax { Identifier.Text: "Configuration" }) return;
        // The one that this name means here: the build can have another Configuration, in another namespace. One that a link leads to stays.
        if (Typed.GetSymbolInfo(type).Symbol is not INamedTypeSymbol named || !_build.OwnAttributes.IsTemplateConfiguration(named)
            || named.DeclaringSyntaxReferences.All(r => _build.Outside.Contains(r.SyntaxTree))) return;
        if (member.FirstAncestorOrSelf<ClassDeclarationSyntax>() is { } cls && SymbolEqualityComparer.Default.Equals(Typed.GetDeclaredSymbol(cls), named)) return;
        var rule = _mapping.Rules.First(r => r.Handler == "configuration-class");
        Mark(member, rule.Id, Outcome.Assisted, TampsConfiguration(rule));
    }

    // The source of a project that the build references isn't read. An Enumeration in one can be what the class extended.
    private string TampsConfiguration(MappingRule rule) => rule.Marker + (_build.References.AnyProject
        ? " If Enumeration came from a project that this build references, it was not NUKE's: put your Configuration class back." : "");

    // ---------------------------------------------------------------- handlers

    // The `nuke :setup` template: `class Configuration : Enumeration` with static Debug/Release fields and an
    // implicit string conversion. Tamp has that type built in, and a build-declared one would hide it.
    private void ConfigurationClass(SimpleBaseTypeSyntax b, MappingRule rule)
    {
        if (b.FirstAncestorOrSelf<ClassDeclarationSyntax>() is not { } cls) return;
        var isTemplate = _build.OwnAttributes.IsTemplateConfiguration(Typed.GetDeclaredSymbol(cls));
        // An own_attribute rule marks it, with what uses it (ExtendedAttributes); or the Enumeration is the build's, or another project's.
        if (!isTemplate && (OwnRule(cls) is not null || !IsMarked(cls, rule.Id))) return;
        if (!isTemplate)
        {
            // Only a class that an earlier version of this tool marked.
            Mark(cls, rule.Id, Outcome.Manual, cls.Identifier.Text == "Configuration"
                ? "This Configuration has values beyond Debug/Release, so it isn't replaced by Tamp's built-in Configuration. Keep it as a string parameter, or as an enum named differently: a build-declared Configuration hides Tamp's."
                : "NUKE's Enumeration has no Tamp equivalent. Make this an enum, or a string with the allowed values checked in a target.");
            return;
        }
        // Removed, so the marker goes on the members typed Configuration (ConfigurationMember), not on the class.
        Edit(cls, _ => null);
        Site(cls, rule, Outcome.Assisted, TampsConfiguration(rule));
    }

    /// <summary>True when the migration removed every member of a file that had some (delete the file).</summary>
    public bool EmptiedByMigration { get; private set; }

    private void FromPath(AttributeSyntax a, MappingRule rule)
    {
        var explicitName = a.ArgumentList?.Arguments.FirstOrDefault()?.Expression as LiteralExpressionSyntax;
        var field = a.FirstAncestorOrSelf<FieldDeclarationSyntax>();
        var name = explicitName?.Token.ValueText
            ?? field?.Declaration.Variables.FirstOrDefault()?.Identifier.Text.ToLowerInvariant();
        if (name is null)
        {
            Mark(a, rule.Id, Outcome.Manual, $"[{Syntax.AttributeName(a)}] isn't on a field; write the [FromPath(\"...\")] Tool by hand.");
            return;
        }
        KeepComments(a);
        var literal = SyntaxFactory.Literal(name).Text;
        Edit(a, n => SyntaxFactory.ParseAttributeArgumentList($"({literal})") is var list
            ? SyntaxFactory.Attribute(SyntaxFactory.ParseName(InScope("FromPath")), list).WithTriviaFrom(n)
            : n);
        Resolve(a, rule);
    }

    private void SecretField(AttributeSyntax a, MappingRule rule)
    {
        // `[Secret] readonly Secret X`, with no [Parameter] beside it, is what Tamp's looks like. NUKE has no Secret type.
        var member = a.FirstAncestorOrSelf<MemberDeclarationSyntax>();
        var hasParameter = member?.AttributeLists.SelectMany(l => l.Attributes).Any(x => Syntax.AttributeName(x) == "Parameter") == true;
        var declared = member switch { FieldDeclarationSyntax f => f.Declaration.Type, PropertyDeclarationSyntax p => p.Type, _ => null };
        if (declared is not null && ComponentSyntax.SimpleName(declared) == "Secret" && !hasParameter && !IsMarked(a, rule.Id)) return;

        var names = SecretNames(member);
        if (member is not FieldDeclarationSyntax field)
        {
            // SecretBinder looks at the type of every [Secret] property that reflection finds on the build class, before it asks for a setter.
            var isSeen = member is PropertyDeclarationSyntax { Parent: not InterfaceDeclarationSyntax } && !member.Modifiers.Any(SyntaxKind.StaticKeyword) && Unbound(member)?.StartsWith("it is private", StringComparison.Ordinal) != true;
            var stops = isSeen && declared is not null && !IsTampsSecret(WithoutNullable(declared)) ? " Until then the build doesn't start: Tamp takes a [Secret] of type Secret only." : "";
            var typed = declared is not null && !IsText(WithoutNullable(declared)) && !IsTampsSecret(WithoutNullable(declared)) ? SecretOfType(WithoutNullable(declared), member!.AttributeLists, DeclaredNames(member).Select(n => (n, false))) : "";
            Mark(a, rule.Id, Outcome.Manual, $"Left as written, because it is not a field: declare it on the build class as `[Secret] readonly Secret X`.{stops} {rule.Marker!.Replace("The field is now a Secret: pass", "Then pass", StringComparison.Ordinal)}{typed}{names}");
            return;
        }

        var written = WithoutNullable(field.Declaration.Type);
        var needsType = !IsTampsSecret(written);
        // `int?` says that it may be missing, which a reference says without it. On `string?` it is about the project's nullable context.
        var nullable = field.Declaration.Type is NullableTypeSyntax && Typed.GetTypeInfo(written).Type is not { IsValueType: true };
        if (needsType && !IsText(written)) names = SecretOfType(written, field.AttributeLists, field.Declaration.Variables.Select(v => (v.Identifier.Text, v.Initializer is not null))) + names;
        if (needsType || hasParameter)
        {
            KeepComments(field);
            Edit(field, n =>
            {
                var f = (FieldDeclarationSyntax)n;
                var leading = f.GetLeadingTrivia();
                var lists = new List<AttributeListSyntax>();
                foreach (var list in f.AttributeLists)
                {
                    var attributes = list.Attributes;
                    while (attributes.FirstOrDefault(x => Syntax.AttributeName(x) == "Parameter") is { } parameter)
                        attributes = attributes.Remove(parameter);
                    if (attributes.Count > 0) lists.Add(list.WithAttributes(attributes));
                }
                if (lists.Count > 0) lists[0] = lists[0].WithLeadingTrivia(leading);
                var result = f.WithAttributeLists(SyntaxFactory.List(lists));
                if (needsType)
                    result = result.WithDeclaration(result.Declaration.WithType(
                        SyntaxFactory.ParseTypeName(InScope("Secret") + (nullable ? "?" : "")).WithTriviaFrom(result.Declaration.Type)));
                return lists.Count > 0 ? result : result.WithLeadingTrivia(leading);
            });
        }
        if (Unbound(field) is { } why) names = $" Tamp doesn't bind it here, because {why}: move it to the build class as an instance field.{names}";
        Mark(field, rule.Id, needsType || hasParameter ? Outcome.Assisted : Outcome.Manual, rule.Marker + names);
    }

    // The marker for a parameter Tamp doesn't bind at all; null for one it does.
    private string? ParameterUnbound(AttributeSyntax a, MemberDeclarationSyntax? member, MappingRule rule)
    {
        if (_migrated && !IsMarked(a, rule.Id)) return null;
        if (member is null || Unbound(member) is not { } why) return null;
        var text = new System.Text.StringBuilder($"Not bound, because {why}. {rule.Marker}");
        foreach (var name in DeclaredNames(member))
        {
            if (Names(a, name, out _) is not { } names) continue;
            text.Append(System.Globalization.CultureInfo.InvariantCulture, $" NUKE's names for {name} were --{names.NukeSwitch} and {names.NukeVariable}");
            text.Append(names.Differ ? $": keep them on the new member with [Parameter(..., Name = \"{names.NukeSwitch}\", EnvironmentVariable = \"{names.NukeVariable}\")]." : ", and are Tamp's for a member of that name.");
        }
        return text.ToString();
    }

    // Why Tamp doesn't see an injected member; null when it does. ParameterBinder and SecretBinder take the instance
    // fields and the properties with a setter, private ones included, that reflection finds on the build class: it
    // finds neither an interface's members, nor what is private in a base class.
    private string? Unbound(MemberDeclarationSyntax member)
    {
        if (member.Parent is InterfaceDeclarationSyntax) return "it is a member of an interface, and Tamp looks at the build class only";
        if (member.Modifiers.Any(m => m.IsKind(SyntaxKind.StaticKeyword) || m.IsKind(SyntaxKind.ConstKeyword))) return "it is static";
        var property = member as PropertyDeclarationSyntax;
        if (property?.ExplicitInterfaceSpecifier is not null) return "it is an explicit interface implementation";
        var setter = property?.AccessorList?.Accessors.FirstOrDefault(x => x.Keyword.IsKind(SyntaxKind.SetKeyword) || x.Keyword.IsKind(SyntaxKind.InitKeyword));
        if (property is not null && setter is null) return "it has no setter";
        if (member.Parent is not ClassDeclarationSyntax type || !(type.Modifiers.Any(SyntaxKind.AbstractKeyword) || _build.BaseNames.Contains(type.Identifier.Text))) return null;
        if (!member.Modifiers.Any(m => m.IsKind(SyntaxKind.PublicKeyword) || m.IsKind(SyntaxKind.ProtectedKeyword) || m.IsKind(SyntaxKind.InternalKeyword)))
            return "it is private in a base class, where Tamp doesn't see it from the build class";
        return setter?.Modifiers is [var only] && only.IsKind(SyntaxKind.PrivateKeyword) ? "its setter is private in a base class, where Tamp doesn't see it from the build class" : null;
    }

    // The marker for a parameter Tamp reads under another name than NUKE did; null when the names are the same, or
    // are settled: EnvironmentVariable is Tamp's own property, and in a migrated build the marker decides.
    private string? ParameterRenamed(AttributeSyntax a, MappingRule rule)
    {
        if (_migrated && !IsMarked(a, rule.Id)) return null;
        if (ParameterNames.Argument(a, "EnvironmentVariable").Set && !IsMarked(a, rule.Id)) return null;
        var lines = new List<string>();
        foreach (var member in DeclaredNames(a.FirstAncestorOrSelf<MemberDeclarationSyntax>()))
        {
            if (Names(a, member, out var computed) is not { } names)
            {
                lines.Add($"{member}: its name is computed ({computed}), so the two can't be compared here. NUKE took any spelling that is the same without dashes, in any case; Tamp takes the exact switch, and the variable {ParameterBinder.ToUpperSnakeCase(member)}.");
                continue;
            }
            if (!names.Differ) continue;
            var ask = new List<string>();
            var tamps = names.NukeSwitch != names.TampSwitch && SwitchOfTamp(names.NukeSwitch) is not null; // no Name gets it back
            if (names.NukeSwitch != names.TampSwitch && !tamps) ask.Add($"Name = \"{names.NukeSwitch}\"");
            if (names.NukeVariable != names.TampVariable) ask.Add($"EnvironmentVariable = \"{names.NukeVariable}\"");
            lines.Add((names.NukeSwitch == names.TampSwitch ? "" : $"NUKE's --{names.NukeSwitch} is --{names.TampSwitch} in Tamp{(tamps ? $", where --{names.NukeSwitch} is a switch of its own" : "")}. ")
                + (names.NukeVariable == names.TampVariable ? "" : $"NUKE's environment variable {names.NukeVariable} is {names.TampVariable} in Tamp. ")
                + (ask.Count == 0 ? "" : $"To keep NUKE's{(tamps ? " variable" : "")}, write [Parameter(..., {string.Join(", ", ask)})]."));
        }
        return lines.Count == 0 ? null : $"{string.Join(" ", lines.Select(l => l.TrimEnd()))} {rule.Marker}";
    }

    // What a secret's marker says about its name. Always something: the switch is gone whatever it was called.
    private string SecretNames(MemberDeclarationSyntax? member)
    {
        var attributes = member?.AttributeLists.SelectMany(l => l.Attributes).ToList() ?? [];
        var parameter = attributes.FirstOrDefault(x => Syntax.AttributeName(x) == "Parameter");
        var secret = attributes.FirstOrDefault(x => Syntax.AttributeName(x) == "Secret");
        var text = new System.Text.StringBuilder();
        foreach (var name in DeclaredNames(member))
        {
            // Without its [Parameter] the member has been rewritten, and what NUKE called it is in the marker it carries.
            var explicitly = secret is null ? default : ParameterNames.Argument(secret, "EnvironmentVariable");
            var names = parameter is null ? ParameterNames.Of(name, null) : Names(parameter, name, out _);
            var variable = explicitly.Value ?? ParameterBinder.ToUpperSnakeCase(name);
            text.Append(System.Globalization.CultureInfo.InvariantCulture, $" Its value comes from the environment variable {variable} (exactly that; else the OS keychain or a prompt), never from the command line");
            text.Append(names is null ? "." : $" (NUKE's --{names.NukeSwitch}).");
            if (names is not null && !explicitly.Set && names.NukeVariable != names.TampVariable)
                text.Append(System.Globalization.CultureInfo.InvariantCulture, $" NUKE's variable was {names.NukeVariable}: to keep it, write [Secret(..., EnvironmentVariable = \"{names.NukeVariable}\")].");
            // NUKE's `:secrets` puts it there, encrypted. The name of the file is all that is said of it.
            if (parameter is not null && names is not null && _build.ParametersFiles.Where(f => f.Names.Contains(names.NukeKey)).Select(f => f.Path).ToList() is { Count: > 0 } files)
                text.Append(System.Globalization.CultureInfo.InvariantCulture, $" {string.Join(" and ", files)} {(files.Count == 1 ? "has" : "have")} a value for {name}, which Tamp doesn't read: put the secret itself, not the encrypted text, in the variable {variable} or in the OS keychain (service tamp, account {variable}).");
        }
        return text.Length == 0 ? "" : text.Append(" The migration doesn't read CI files or scripts: update what passes this value.").ToString();
    }

    private static IEnumerable<string> DeclaredNames(MemberDeclarationSyntax? member) => member switch
    {
        FieldDeclarationSyntax f => f.Declaration.Variables.Select(v => v.Identifier.Text),
        PropertyDeclarationSyntax p => [p.Identifier.Text],
        _ => [],
    };

    // A [Parameter] member's names; null, with the expression, when the attribute gives its name as anything but a literal.
    private static ParameterNames? Names(AttributeSyntax parameter, string member, out string? computed)
    {
        computed = null;
        var (named, name) = ParameterNames.Argument(parameter, "Name");
        var prefixed = parameter.FirstAncestorOrSelf<TypeDeclarationSyntax>()?.AttributeLists.SelectMany(l => l.Attributes)
            .FirstOrDefault(x => Syntax.AttributeName(x) == "ParameterPrefix")?.ArgumentList?.Arguments.FirstOrDefault()?.Expression;
        string? prefix = prefixed switch
        {
            null => "",
            LiteralExpressionSyntax l when l.IsKind(SyntaxKind.StringLiteralExpression) => l.Token.ValueText,
            InvocationExpressionSyntax { ArgumentList.Arguments: [var of] } nameOf when IsNameof(nameOf) => of.Expression.ToString().Split('.')[^1],
            _ => null,
        };
        if (named && name is null) computed = "Name";
        if (prefix is null) computed = $"[ParameterPrefix({prefixed})]";
        return computed is null ? ParameterNames.Of(member, name, prefix!) : null;
    }

    private void ToolCall(InvocationExpressionSyntax inv, ToolFamily family, string verb)
    {
        _familiesUsed.Add(family);
        var major = _options.PackageMajor;

        if (!family.Verbs.TryGetValue(verb, out var to))
        {
            Leave(inv, family, Outcome.Unmapped,
                $"{family.Id} has no mapping for {verb}. Write it with the {family.PackageFor(major)} wrapper, or a [FromPath] Tool.");
            return;
        }

        var target = $"{family.Facade}.{to.To}";
        if (family.Tier != Tier.Auto)
        {
            Leave(inv, family, Outcome.Manual,
                $"{verb} -> {target} ({family.PackageFor(major)}). Add the package and port this call and its settings by hand; "
                + $"{family.Id}'s settings aren't mapped." + (family.Notes is { } n ? $" Note: {n}" : ""));
            return;
        }

        // The settings lambda: `s => s.SetA(..).SetB(..)`, every link mapped.
        var chain = new List<(string Name, ToolSetting Setting)>();
        if (inv.ArgumentList.Arguments.Count > 1)
        {
            Leave(inv, family, Outcome.Manual, $"{verb} with {inv.ArgumentList.Arguments.Count} arguments isn't a shape {family.Id} maps; port it by hand.");
            return;
        }
        if (inv.ArgumentList.Arguments.Count == 1)
        {
            var body = SettingsBody(inv);
            string? unmapped = null;
            if (body is null || !TryChain(body, family, chain, out unmapped))
            {
                var what = body is null
                    ? "its settings argument isn't a `s => s.Set..()` lambda"
                    : $"{unmapped} has no {family.Id} mapping";
                Leave(inv, family, Outcome.Unmapped, $"{verb} -> {target}: {what}. Port this call by hand.");
                return;
            }
        }

        // Where the call sits decides the shape: NUKE runs the tool on the call; Tamp's verb returns a CommandPlan.
        bool statement = inv.Parent is ExpressionStatementSyntax;
        bool returned = inv.Parent is LambdaExpressionSyntax { Parent: ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax executes } } }
            && Syntax.InvokedName(executes) == "Executes";
        if (!statement && !returned)
        {
            Leave(inv, family, Outcome.Manual,
                $"{verb}'s result is used here; {target} returns a CommandPlan. Return it from Executes, or run it with ProcessRunner.Run.");
            return;
        }

        var assisted = chain.Where(c => c.Setting.Tier != Tier.Auto).Select(c => c.Name).Reverse().ToList();
        if (to.Tier != Tier.Auto) assisted.Insert(0, verb);
        Edit(inv, n => RewriteToolCall((InvocationExpressionSyntax)n, family, to.To, statement));

        if (assisted.Count == 0) Site(inv, family.Id, Outcome.Applied, null);
        else
            Mark(inv, family.Id, Outcome.Assisted,
                $"Converted to {target}; confirm {string.Join(", ", assisted)}." + (family.Notes is { } n ? $" Note: {n}" : ""));

    }

    private static ExpressionSyntax? SettingsBody(InvocationExpressionSyntax inv)
    {
        var (param, body) = inv.ArgumentList.Arguments[0].Expression switch
        {
            SimpleLambdaExpressionSyntax s => (s.Parameter.Identifier.Text, s.ExpressionBody),
            ParenthesizedLambdaExpressionSyntax { ParameterList.Parameters.Count: 1 } p => (p.ParameterList.Parameters[0].Identifier.Text, p.ExpressionBody),
            _ => (null, null),
        };
        return body is not null && Syntax.ChainRoot(body) is IdentifierNameSyntax root && root.Identifier.Text == param ? body : null;
    }

    private static bool TryChain(ExpressionSyntax body, ToolFamily family, List<(string, ToolSetting)> chain, out string? unmapped)
    {
        unmapped = null;
        var e = body;
        while (e is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax ma })
        {
            var name = ma.Name.Identifier.Text;
            if (!family.Settings.TryGetValue(name, out var setting))
            {
                unmapped = name;
                return false;
            }
            chain.Add((name, setting));
            e = ma.Expression;
        }
        if (e is not IdentifierNameSyntax)
        {
            unmapped = e.ToString();
            return false;
        }
        return true;
    }

    private SyntaxNode RewriteToolCall(InvocationExpressionSyntax inv, ToolFamily family, string verb, bool statement)
    {
        var args = inv.ArgumentList;
        if (args.Arguments.Count == 1)
        {
            var lambda = (LambdaExpressionSyntax)args.Arguments[0].Expression;
            var body = RewriteSettings((ExpressionSyntax)lambda.Body, family);
            // `s => s` sets nothing. Tamp's verbs take an Action, and a name alone is no statement.
            var newLambda = body is IdentifierNameSyntax ? lambda.WithBody(SyntaxFactory.ParseStatement("{ }").WithTriviaFrom(body)) : lambda.WithBody(body);
            args = args.WithArguments(SyntaxFactory.SingletonSeparatedList(args.Arguments[0].WithExpression(newLambda)));
        }

        ExpressionSyntax call = SyntaxFactory.InvocationExpression(
            SyntaxFactory.MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression,
                SyntaxFactory.IdentifierName(family.Facade), SyntaxFactory.IdentifierName(verb)),
            args);
        if (statement)
            call = SyntaxFactory.InvocationExpression(
                SyntaxFactory.ParseExpression(InScope("ProcessRunner.Run")),
                SyntaxFactory.ArgumentList(SyntaxFactory.SingletonSeparatedList(SyntaxFactory.Argument(call))));
        return call.WithTriviaFrom(inv);
    }

    private static ExpressionSyntax RewriteSettings(ExpressionSyntax e, ToolFamily family)
    {
        if (e is not InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax ma } inv) return e;
        var inner = RewriteSettings(ma.Expression, family);
        var setting = family.Settings[ma.Name.Identifier.Text];
        string name;
        var args = inv.ArgumentList;
        if (setting.Template is { } template)
        {
            var open = template.IndexOf('(', StringComparison.Ordinal);
            name = template[..open];
            args = SyntaxFactory.ParseArgumentList(template[open..].Replace("{args}", ArgsText(inv), StringComparison.Ordinal))
                .WithTriviaFrom(inv.ArgumentList);
        }
        else
        {
            name = setting.To!;
            if (setting.Args is { } fixedArgs)
                args = SyntaxFactory.ParseArgumentList($"({fixedArgs})").WithTriviaFrom(inv.ArgumentList);
        }
        return inv
            .WithExpression(ma.WithExpression(inner).WithName(SyntaxFactory.IdentifierName(name).WithTriviaFrom(ma.Name)))
            .WithArgumentList(args);
    }

    private void Leave(SyntaxNode node, ToolFamily family, Outcome outcome, string marker)
    {
        _familiesLeft.Add(family);
        _build.FamiliesLeft.Add(family);
        Mark(node, family.Id, outcome, marker);
    }

    // ---------------------------------------------------------------- edits, markers, sites

    public void Edit(SyntaxNode original, Func<SyntaxNode, SyntaxNode?> edit)
    {
        if (!_edits.TryGetValue(original, out var list)) _edits[original] = list = [];
        list.Add(edit);
    }

    /// <summary>Record a site for a rule per its tier: auto = applied; otherwise a marker.</summary>
    private void Resolve(SyntaxNode node, MappingRule rule, bool rewritten = true, SyntaxNode? anchor = null)
    {
        if (rule.Tier == Tier.Auto && rewritten)
            Site(node, rule, Outcome.Applied, null);
        else
            Mark(anchor ?? node, rule.Id, rewritten ? Outcome.Assisted : Outcome.Manual, rule.Marker ?? $"{rule.Id}: not converted.");
    }

    public void Mark(SyntaxNode node, MappingRule rule, Outcome outcome, string text) => Mark(node, rule.Id, outcome, text);

    public void Mark(SyntaxNode node, string id, Outcome outcome, string text)
    {
        Site(node, id, outcome, text);
        var anchor = Anchor(node);
        var line = $"// {NukeMigrator.MarkerPrefix}({id}): {text}";
        if (anchor.GetLeadingTrivia().ToFullString().Contains($"{NukeMigrator.MarkerPrefix}({id})", StringComparison.Ordinal))
        {
            Rederived(anchor.GetLeadingTrivia(), id);
            return; // already marked by an earlier run
        }
        if (!_markers.TryGetValue(anchor, out var list)) _markers[anchor] = list = [];
        if (!list.Any(x => x.Line == line)) list.Add((node.SpanStart, line));
    }

    // An earlier run's marker that this run arrived at again: it is among this run's sites, not carried over.
    private void Rederived(SyntaxTriviaList trivia, string id)
    {
        foreach (var t in trivia)
        {
            if (_existingMarkers.TryGetValue(t.SpanStart, out var found) && found.Any(f => f.Id == id))
                _rederived.Add((t.SpanStart, id));
        }
    }

    // A rule whose rewrite relies on Tamp behaviour newer than the Tamp the build is pinned to
    // (--tamp-version): the rewrite is the same, and the site is marked rather than counted as applied.
    private bool MarkedForOlderTamp(SyntaxNode node, MappingRule rule, string name)
    {
        if (rule.Since is not { } since || !IsForOlderTamp(since)) return false;
        if (since.Names.Count > 0 && !since.Names.Contains(name)) return false;
        Mark(node, rule.Id, Outcome.Assisted, since.Marker);
        return true;
    }

    private bool IsForOlderTamp(RuleSince since)
    {
        return _options.TampVersion is { } pinned && TryVersion(pinned, out var has) && TryVersion(since.Version, out var needs) && has < needs;

        static bool TryVersion(string text, out Version version) =>
            Version.TryParse(text.Split('-', '+')[0], out version!);
    }

    private bool InBuild(MappingRule rule) =>
        (rule.BuildNames.Count == 0 || rule.BuildNames.Any(_build.Identifiers.Contains)) && (rule.Package is null || !_build.References.Has(rule.Package));

    public void Site(SyntaxNode node, MappingRule rule, Outcome outcome, string? marker) => Site(node, rule.Id, outcome, marker);

    private void Site(SyntaxNode node, string id, Outcome outcome, string? marker) =>
        _sites.Add(new MigrationSite(_path, node.GetLocation().GetLineSpan().StartLinePosition.Line + 1, id, outcome, marker));

    private static SyntaxNode Anchor(SyntaxNode node) =>
        node.AncestorsAndSelf().FirstOrDefault(n => n is (StatementSyntax and not BlockSyntax) or MemberDeclarationSyntax or UsingDirectiveSyntax or AttributeListSyntax { Parent: CompilationUnitSyntax })
        ?? node; // the last: `[assembly: X]`

    private IEnumerable<MappingRule> Rules(string kind) => _mapping.Rules.Where(r => r.MatchKind == kind && InBuild(r));

    // ---------------------------------------------------------------- apply

    public string Apply()
    {
        var rewritten = (CompilationUnitSyntax)new Applier(this).Visit(Root)!;
        rewritten = ComponentUpgradeUsings(Usings(rewritten));
        EmptiedByMigration = Root.Members.Count > 0 && rewritten.Members.Count == 0;
        var text = rewritten.ToFullString();

        // What an earlier run marked and this one found no site for: still in the file, so still reported.
        var written = rewritten.GetText().Lines;
        foreach (var trivia in rewritten.GetAnnotatedTrivia(ExistingMarker))
        {
            var position = int.Parse(trivia.GetAnnotations(ExistingMarker).First().Data!, System.Globalization.CultureInfo.InvariantCulture);
            var line = written.IndexOf(trivia.SpanStart) + 1;
            foreach (var (id, marker) in _existingMarkers[position])
            {
                if (!_rederived.Contains((position, id)))
                    CarriedMarkers.Add(new CarriedMarker(_path, line, id, marker));
            }
        }
        return text;
    }

    private sealed class Applier(FileMigration m) : CSharpSyntaxRewriter
    {
        public override SyntaxNode? Visit(SyntaxNode? node)
        {
            if (node is null) return null;
            var visited = base.Visit(node);
            if (visited is null) return null;
            if (m._edits.TryGetValue(node, out var edits))
            {
                foreach (var edit in edits)
                {
                    var next = edit(visited);
                    if (next is null) return null; // the edit removed the node
                    visited = next;
                }
            }
            if (m._markers.TryGetValue(node, out var lines))
                visited = m.WithMarkers(node, visited, lines.OrderBy(l => l.Position).Select(l => l.Line));
            return visited;
        }

        // An earlier run's marker is tagged with where it was, so Apply can say which are still in the output.
        public override SyntaxTrivia VisitTrivia(SyntaxTrivia trivia) =>
            m._existingMarkers.ContainsKey(trivia.SpanStart) && trivia.Kind() is SyntaxKind.SingleLineCommentTrivia or SyntaxKind.MultiLineCommentTrivia
                ? trivia.WithAdditionalAnnotations(new SyntaxAnnotation(ExistingMarker, trivia.SpanStart.ToString(System.Globalization.CultureInfo.InvariantCulture)))
                : base.VisitTrivia(trivia);
    }

    private SyntaxNode WithMarkers(SyntaxNode original, SyntaxNode node, IEnumerable<string> lines)
    {
        var leading = node.GetLeadingTrivia();
        var previous = original.GetFirstToken().GetPreviousToken();
        var startsLine = previous == default
            || previous.TrailingTrivia.Any(t => t.IsKind(SyntaxKind.EndOfLineTrivia))
            || leading.Any(t => t.IsKind(SyntaxKind.EndOfLineTrivia));

        var trivia = new List<SyntaxTrivia>();
        string indent;
        if (startsLine)
        {
            indent = leading.Count > 0 && leading[^1].IsKind(SyntaxKind.WhitespaceTrivia) ? leading[^1].ToString() : "";
            trivia.AddRange(indent.Length > 0 ? leading.Take(leading.Count - 1) : leading);
        }
        else
        {
            // `{ Call(); }` on one line: break the line so the marker sits above the statement it names
            // (and a second run finds it in that statement's leading trivia).
            var line = Tree.GetText().Lines.GetLineFromPosition(original.SpanStart).ToString();
            indent = line[..(line.Length - line.TrimStart().Length)];
            trivia.Add(SyntaxFactory.EndOfLine(_eol));
        }
        foreach (var line in lines)
        {
            if (indent.Length > 0) trivia.Add(SyntaxFactory.Whitespace(indent));
            trivia.Add(SyntaxFactory.Comment(line));
            trivia.Add(SyntaxFactory.EndOfLine(_eol));
        }
        if (indent.Length > 0) trivia.Add(SyntaxFactory.Whitespace(indent));
        return node.WithLeadingTrivia(trivia);
    }

    // ---------------------------------------------------------------- usings

    // Usings sit on the compilation unit or on a namespace declaration, file-scoped or block (#211). Each list
    // is rewritten where it is, so the Tamp usings land next to the file's other usings.
    private CompilationUnitSyntax Usings(CompilationUnitSyntax cu)
    {
        var usingsRule = _mapping.Rules.FirstOrDefault(r => r.MatchKind == "using" && r.Handler == "usings");
        if (usingsRule is null) return cu;

        // No edit adds or removes a namespace declaration, so the rewritten tree's lists pair with the
        // original's by position. (Were that ever untrue, the usings stay as they are and NukeMigrator's guard
        // reports each one.) Outermost first: a namespace doesn't repeat a using its enclosing scope has.
        var originals = Syntax.UsingContainers(Root).ToList();
        var containers = Syntax.UsingContainers(cu).ToList();
        if (containers.Count != originals.Count) return cu;
        var inScope = new Dictionary<SyntaxNode, HashSet<string>>();
        var rewritten = new Dictionary<SyntaxNode, (List<UsingDirectiveSyntax> Usings, SyntaxTriviaList Carried)>();
        for (var i = 0; i < containers.Count; i++)
        {
            var scope = new HashSet<string>(originals[i].Parent is { } parent ? inScope[parent] : [], StringComparer.Ordinal);
            if (Usings(Syntax.UsingsOf(containers[i]), Syntax.UsingsOf(originals[i]), usingsRule, scope) is { } r)
                rewritten[containers[i]] = r;
            inScope[originals[i]] = scope;
        }
        return rewritten.Count == 0
            ? cu
            : cu.ReplaceNodes(rewritten.Keys, (container, current) => Syntax.WithUsings(current, rewritten[container].Usings, rewritten[container].Carried, _eol));
    }

    // The global usings of a file come first (CS8915), and are a list of their own: what replaces one is global too, or
    // the other files of the build lose it (#234).
    private (List<UsingDirectiveSyntax> Usings, SyntaxTriviaList Carried)? Usings(
        SyntaxList<UsingDirectiveSyntax> usings, SyntaxList<UsingDirectiveSyntax> originals, MappingRule usingsRule, HashSet<string> inScope)
    {
        var globals = usings.TakeWhile(u => u.GlobalKeyword != default).Count();
        var global = globals == 0 ? null : UsingList(usings.Take(globals).ToList(), originals.Take(globals).ToList(), usingsRule, inScope, isGlobal: true);
        var plain = UsingList(usings.Skip(globals).ToList(), originals.Skip(globals).ToList(), usingsRule, inScope, isGlobal: false);
        if (global is null && plain is null) return null;

        var first = global?.Usings ?? [.. usings.Take(globals)];
        var rest = plain?.Usings ?? [.. usings.Skip(globals)];
        var carried = plain?.Carried ?? SyntaxTriviaList.Empty;
        if (global is { Carried: { Count: > 0 } left })
        {
            if (rest.Count > 0) rest[0] = rest[0].WithLeadingTrivia(Before(left, rest[0].GetLeadingTrivia()));
            else carried = Before(left, carried);
        }
        return ([.. first, .. rest], carried);
    }

    // One using list, after the rewrite (`usings`) and before it (`originals`). `inScope` holds the namespaces
    // the enclosing scopes import, and gains this list's own. Returns null when the list has no Nuke using;
    // otherwise the new list, and any comment from a dropped using that is left for the scope's first member.
    private (List<UsingDirectiveSyntax> Usings, SyntaxTriviaList Carried)? UsingList(
        List<UsingDirectiveSyntax> usings, List<UsingDirectiveSyntax> originals, MappingRule usingsRule, HashSet<string> inScope, bool isGlobal)
    {
        var componentsRule = _mapping.Rules.FirstOrDefault(r => r.MatchKind == "using" && r.Handler == "components-namespace");

        var major = _options.PackageMajor;
        var add = new SortedSet<string>(StringComparer.Ordinal);
        var result = new List<UsingDirectiveSyntax>();
        var carried = SyntaxTriviaList.Empty; // comments on dropped usings (a file header) move to the Tamp usings
        var insertAt = -1;
        UsingDirectiveSyntax? first = null;   // the first Nuke using: the Tamp usings go where it is
        var firstDropped = false;

        for (var i = 0; i < usings.Count; i++)
        {
            var u = usings[i];
            var original = originals[i];
            var name = u.Name is null ? null : Syntax.WithoutGlobal(u.Name.ToString());
            if (name is null || !IsNuke(name, usingsRule.Namespace!))
            {
                result.Add(u);
                continue;
            }
            if (insertAt < 0)
            {
                insertAt = result.Count;
                first = u;
            }
            var isStatic = u.StaticKeyword != default;
            var family = isStatic
                ? _mapping.Tools.FirstOrDefault(t => name == $"{t.NukeNamespace}.{t.NukeClass}")
                : _mapping.Tools.FirstOrDefault(t => name == t.NukeNamespace);

            if (family is not null && u.Alias is not null)
            {
                result.Add(MarkUsing(u, original, family.Id, Outcome.Manual,
                    $"An alias of {family.NukeClass}'s namespace. A call written through it isn't converted: port it to {family.Facade} ({family.PackageFor(major)}, `using {family.NamespaceFor(major)};`), then remove the alias."));
                continue;
            }

            if (family is not null)
            {
                var left = (isGlobal ? _build.FamiliesLeft : _familiesLeft).Contains(family);
                if (family.Tier == Tier.Auto)
                {
                    add.Add("Tamp");
                    add.Add(family.NamespaceFor(major));
                    Packages.Add(family.PackageFor(major));
                }
                if (family.Tier == Tier.Auto && !left)
                {
                    Site(original, usingsRule, Outcome.Applied, null);
                    Drop(u);
                }
                else
                {
                    var text = family.Tier == Tier.Auto
                        ? $"Kept while a {family.NukeClass} call in this {(isGlobal ? "build" : "file")} is unconverted; remove it once they're ported."
                        : $"Add {family.PackageFor(major)} and `using {family.NamespaceFor(major)};`, then remove this once its calls are ported.";
                    result.Add(MarkUsing(u, original, family.Id, Outcome.Manual, text));
                }
                continue;
            }

            // What it gave by its bare name is written out or marked where it is.
            if (isStatic && name == NukeBuildClass)
            {
                add.Add("Tamp");
                Site(original, usingsRule, Outcome.Applied, null);
                Drop(u);
                continue;
            }

            if (isStatic && _mapping.Gaps.FirstOrDefault(g => g.NukeClasses.Any(c => name.EndsWith("." + c, StringComparison.Ordinal))) is { } gap)
            {
                result.Add(MarkUsing(u, original, gap.Id, Outcome.Unmapped, gap.Text));
                continue;
            }

            if (!isStatic && componentsRule is not null && IsNuke(name, componentsRule.Namespace!))
            {
                var renamed = ComponentsUsing(u, name);
                add.Add("Tamp");
                Packages.Add("Tamp.Components");
                result.Add(MarkUsing(renamed, original, componentsRule.Id, Outcome.Assisted, BodiesVersion(componentsRule.Marker!)));
                if (name == componentsRule.Namespace && ComponentBodiesUsing(renamed, isGlobal, inScope) is { } bodies) result.Add(bodies);
                continue;
            }

            // `using NC = Nuke.Common;`, `using Sln = Nuke.Common.ProjectModel.Solution;`: the alias stays, and names Tamp's.
            // What else the file writes without a qualifier (a base class, a handler's output) needs `using Tamp;`.
            // One called Tamp already says that of the namespace, and can't of a type: `using Tamp = Tamp;` is no using.
            if (u.Alias is not null && (_mapping.Namespaces.GetValueOrDefault(name) ?? TampType(name)) is { } aliased)
            {
                if (u.Alias.Name.Identifier.Text == "Tamp")
                {
                    add.Add("Tamp");
                    if (aliased != "Tamp")
                    {
                        result.Add(MarkUsing(u, original, usingsRule.Id, Outcome.Manual, $"This alias hides Tamp's own namespace, so {aliased} can't be written through it: give the alias another name, here and where it is used, and point it at {aliased}."));
                        continue;
                    }
                    Site(original, usingsRule, Outcome.Applied, null);
                    Drop(u);
                    continue;
                }
                add.Add(aliased.Split('.')[0]);
                Site(original, usingsRule, Outcome.Applied, null);
                result.Add(u.WithName(SyntaxFactory.ParseName((u.Name!.ToString() == name ? "" : "global::") + aliased).WithTriviaFrom(u.Name!)));
                continue;
            }

            if (!isStatic && u.Alias is null && _mapping.Namespaces.TryGetValue(name, out var tamp))
            {
                add.Add(tamp);
                Site(original, usingsRule, Outcome.Applied, null);
                Drop(u);
                continue;
            }

            result.Add(MarkUsing(u, original, usingsRule.Id, Outcome.Unmapped,
                $"`{name}` has no Tamp mapping. Replace what this file uses from it, then remove the using."));
        }

        inScope.UnionWith(result.Where(u => u.StaticKeyword == default && u.Alias is null)
            .Select(u => u.Name?.ToString()).OfType<string>().Select(Syntax.WithoutGlobal));
        if (insertAt < 0) return null;

        // The Tamp usings take the place of the first Nuke using: its indentation (a block namespace), and its
        // blank lines too when it was dropped (the line between `namespace X;` and the usings). A comment on
        // it is in `carried`.
        var lead = first!.GetLeadingTrivia();
        var indent = lead.Count > 0 && lead[^1].IsKind(SyntaxKind.WhitespaceTrivia) ? SyntaxFactory.TriviaList(lead[^1]) : SyntaxTriviaList.Empty;
        var added = add.Where(inScope.Add)
            .Select((ns, n) => SyntaxFactory.ParseCompilationUnit($"{(isGlobal ? "global " : "")}using {ns};{_eol}", options: (CSharpParseOptions)Tree.Options).Usings[0].WithLeadingTrivia(n == 0 && firstDropped ? lead : indent))
            .ToList();
        result.InsertRange(insertAt, added);

        if (carried.Count > 0 && insertAt < result.Count)
        {
            result[insertAt] = result[insertAt].WithLeadingTrivia(Before(carried, result[insertAt].GetLeadingTrivia()));
            carried = SyntaxTriviaList.Empty;
        }
        return (result, carried);

        void Drop(UsingDirectiveSyntax u)
        {
            var trivia = u.GetLeadingTrivia();
            if (trivia.Any(x => !x.IsKind(SyntaxKind.WhitespaceTrivia) && !x.IsKind(SyntaxKind.EndOfLineTrivia)))
            {
                // Without the using's own indentation: what the comment lands on brings its own.
                carried = Before(carried, SyntaxFactory.TriviaList(trivia[^1].IsKind(SyntaxKind.WhitespaceTrivia) ? trivia.Take(trivia.Count - 1) : trivia));
            }
            else if (ReferenceEquals(u, first))
            {
                firstDropped = true;
            }
        }
    }

    private SyntaxTriviaList Before(SyntaxTriviaList first, SyntaxTriviaList second) => Syntax.Before(first, second, _eol);

    private UsingDirectiveSyntax MarkUsing(UsingDirectiveSyntax u, UsingDirectiveSyntax original, string id, Outcome outcome, string text)
    {
        Site(original, id, outcome, text);
        if (original.GetLeadingTrivia().ToFullString().Contains($"{NukeMigrator.MarkerPrefix}({id})", StringComparison.Ordinal))
        {
            Rederived(original.GetLeadingTrivia(), id);
            return u;
        }
        return (UsingDirectiveSyntax)WithMarkers(original, u, [$"// {NukeMigrator.MarkerPrefix}({id}): {text}"]);
    }

    private static bool IsNuke(string name, string ns) =>
        name == ns || name.StartsWith(ns + ".", StringComparison.Ordinal);

    private static string ArgsText(InvocationExpressionSyntax inv) =>
        string.Join(", ", inv.ArgumentList.Arguments.Select(a => a.ToString()));

    private static ExpressionSyntax Template(string template, string receiver, string args) =>
        SyntaxFactory.ParseExpression(template
            .Replace("{receiver}", receiver, StringComparison.Ordinal)
            .Replace("{args}", args, StringComparison.Ordinal));

    private static SyntaxNode Rename(InvocationExpressionSyntax inv, string to) => inv.Expression switch
    {
        MemberAccessExpressionSyntax ma => inv.WithExpression(ma.WithName(SyntaxFactory.IdentifierName(to).WithTriviaFrom(ma.Name))),
        IdentifierNameSyntax id => inv.WithExpression(SyntaxFactory.IdentifierName(to).WithTriviaFrom(id)),
        _ => inv,
    };
}
