using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tamp.Migrate.Mapping;
using Tamp.Migrate.Report;
using Tamp.Migrate.Verify;

namespace Tamp.Migrate.Rewriting;

// Names of NUKE's that no row converts or marks: `nuke_names`, the tool classes `tools` doesn't have, and the members the
// build class had. Each is a compiler error in the migrated build (or, where Tamp has the name too, something else), so
// each is marked where it is used. A name counts only where it is imported and the build declares nothing of the name: had
// another package declared it as well, the NUKE build would not have compiled.
internal sealed partial class FileMigration
{
    private const string ToolNamespace = "Nuke.Common.Tools.";

    // What one name is about: the marker's id, what follows the name in it, and the rule when it is one.
    private sealed record Unmapped(string Id, string Text, MappingRule? Rule = null);

    private void UnmappedNames()
    {
        var found = new List<(SimpleNameSyntax Name, string Shown, Unmapped What)>();
        foreach (var name in Root.DescendantNodes(n => !IsWrittenOut(n)).OfType<SimpleNameSyntax>())
        {
            if (name.FirstAncestorOrSelf<UsingDirectiveSyntax>() is not null || !IsReference(name)) continue;
            if (name.Parent is AttributeSyntax attribute)
            {
                if (UnmappedAttribute(name) is { } what && !_build.DeclaredAttributes.Contains(Syntax.AttributeName(attribute))) found.Add((name, $"[{name}]", what));
            }
            else if (OnToolClass(name) is { } member)
            {
                found.Add((name, $"{name}.{((MemberAccessExpressionSyntax)name.Parent!).Name.Identifier.Text}", member));
            }
            else if (UnmappedName(name) is { } what && !InMarkedCall(name, what.Id))
            {
                found.Add((name, name.Parent is MemberAccessExpressionSyntax access && access.Expression == name && what.Rule?.MatchKind != "build_member"
                    ? $"{name.Identifier.Text}.{access.Name.Identifier.Text}" : name.Identifier.Text, what));
            }
        }

        // One marker for a statement or member, with every name in it.
        foreach (var group in found.GroupBy(f => (Anchor(f.Name), f.What)))
        {
            var (_, what) = group.Key;
            var first = group.First().Name;
            if (what.Rule is { } rule && rule.MatchKind != "nuke_name") Resolve(first, rule, rewritten: false);
            else Mark(first, what.Id, Outcome.Unmapped, $"{string.Join(", ", group.Select(f => f.Shown).Distinct(StringComparer.Ordinal))}: {what.Text}");
        }
    }

    // `ChocolateyTasks.ChocolateyPush(..)`: whatever it is that the class has.
    private Unmapped? OnToolClass(SimpleNameSyntax name)
    {
        var type = name.Identifier.Text;
        if (!type.EndsWith("Tasks", StringComparison.Ordinal) || name.Parent is not MemberAccessExpressionSyntax access || access.Expression != name || IsTheBuilds(name)) return null;
        if (access.Parent is InvocationExpressionSyntax call && call.Expression == access && IsMapped(type)) return null; // ToolCall's
        var gap = _mapping.Gaps.Any(g => g.NukeClasses.Contains(type));
        return gap || _imports.Any(ns => ToolClass(ns) == type) ? ForTool(type) : null;
    }

    private Unmapped? UnmappedName(SimpleNameSyntax name)
    {
        var text = name.Identifier.Text;
        var access = name.Parent as MemberAccessExpressionSyntax;
        if (access?.Name == name)
            return BuildMember(name, access);
        if (name.Parent is QualifiedNameSyntax qualified && qualified.Left != name || name.Parent is AliasQualifiedNameSyntax or MemberBindingExpressionSyntax) return null;
        if (IsTheBuilds(name) || IsExtendedByOwn(name)) return null;

        foreach (var (ns, type) in _usings.Where(u => u is { Static: true, Alias: null } && u.Name.Contains('.', StringComparison.Ordinal))
            .Select(u => (u.Name[..u.Name.LastIndexOf('.')], u.Name[(u.Name.LastIndexOf('.') + 1)..])))
        {
            if ((Members(ns, type)?.Contains(text) == true && InThisNuke(name, ns, type)) || (ToolClass(ns) == type && text.StartsWith(type[..^"Tasks".Length], StringComparison.Ordinal) && !IsMapped(type))) return For(ns, type);
        }

        var isType = SyntaxFacts.IsInTypeOnlyContext(name) || name.Parent is QualifiedNameSyntax;
        foreach (var ns in _imports)
        {
            if (access is not null && name is IdentifierNameSyntax && Members(ns, text)?.Contains(access.Name.Identifier.Text) == true && IsNukes(name, ns, text)) return For(ns, text);
            if (!isType && access is null && name.Parent is not (ConstantPatternSyntax or BinaryExpressionSyntax { RawKind: (int)SyntaxKind.IsExpression or (int)SyntaxKind.AsExpression })) continue;
            if (_mapping.NukeNames.TryGetValue(ns, out var names))
            {
                if (names.CiHost == text && name is IdentifierNameSyntax) return CiHost(name);
                if (names.Types.Contains(WithArity(name)) && IsNukes(name, ns, text)) return SpokenFor(name) ? null : For(ns, text);
            }
            if (name is IdentifierNameSyntax && ToolClass(ns) is { } tool && !IsMapped(tool) && text.StartsWith(tool[..^"Tasks".Length], StringComparison.Ordinal) && text.EndsWith("Settings", StringComparison.Ordinal)) return ForTool(tool);
        }
        return isType ? AttributeClass(text) : BuildMember(name, null);
    }

    // In the arguments of a call whose marker claims this name too: `.WhenSkipped(DependencyBehavior.Skip)`, or a tool
    // call left as written, for a name of the same tool.
    private bool InMarkedCall(SimpleNameSyntax name, string id) => name.Ancestors().TakeWhile(n => n is not (StatementSyntax or MemberDeclarationSyntax)).OfType<InvocationExpressionSyntax>()
        .Any(i => i.ArgumentList.Span.Contains(name.Span) && Syntax.InvokedName(i) is { } called
            && (Rules("invocation").Any(r => r.Id == MarkerClaims.SaysItsArgument && MarkerClaims.ArgumentsSaid.Contains(name.Identifier.Text) && r.Names.Contains(called) && Says(Anchor(i), r.Id))
                || (_mapping.Tools.Any(t => t.Id == id && called.StartsWith(t.NukeClass[..^"Tasks".Length], StringComparison.Ordinal)) && Says(Anchor(i), id))));

    // `class MyActionsAttribute : GitHubActionsAttribute`: an attribute of NUKE's, by the name of its class.
    private Unmapped? AttributeClass(string text)
    {
        const string suffix = "Attribute";
        if (!text.EndsWith(suffix, StringComparison.Ordinal)) return null;
        var name = text[..^suffix.Length];
        if (_imports.FirstOrDefault(ns => _mapping.NukeNames.TryGetValue(ns, out var names) && names.Attributes.Contains(name)) is { } ns) return For(ns, name);
        return _imports.Any(_mapping.IsNukeNamespace) && Rules("attribute").FirstOrDefault(r => r.Tier == Tier.Manual && !r.AlsoTamp && r.Arguments.Count == 0 && r.Names.Contains(name)) is { } rule
            ? new Unmapped(rule.Id, "", rule) : null;
    }

    private Unmapped? UnmappedAttribute(SimpleNameSyntax name)
    {
        var text = Syntax.AttributeName((AttributeSyntax)name.Parent!);
        return _imports.FirstOrDefault(ns => _mapping.NukeNames.TryGetValue(ns, out var names) && names.Attributes.Contains(text) && IsNukes(name, ns, text + "Attribute")) is { } found ? For(found, text) : null;
    }

    // `Verbosity`, `this.IsFailing`, `TryGetValue(() => X)`: a member of NUKE's build class, in one or in an interface.
    private Unmapped? BuildMember(SimpleNameSyntax name, MemberAccessExpressionSyntax? access)
    {
        var text = name.Identifier.Text;
        if (Rules("build_member").FirstOrDefault(r => r.Names.Contains(text)) is not { } rule) return null;
        var inBuild = InBuildClass(name) || name.FirstAncestorOrSelf<TypeDeclarationSyntax>() is InterfaceDeclarationSyntax;
        if (access is null ? !(inBuild || _nukeBuildStatic)
            : access.Expression is not (ThisExpressionSyntax or BaseExpressionSyntax) && !(access.Expression is IdentifierNameSyntax { Identifier.Text: var type } && type is "NukeBuild" or "INukeBuild")) return null;
        if (name is IdentifierNameSyntax id && Visible(id).Any()) return null;
        var called = (access ?? (ExpressionSyntax)name).Parent as InvocationExpressionSyntax;
        if (called?.Expression != (access ?? (ExpressionSyntax)name)) called = null;
        if (called is null ? text == "TryGetValue" : !called.ArgumentList.Arguments.All(a => a.Expression is LambdaExpressionSyntax) || text != "TryGetValue") return null;
        return !_migrated || IsMarked(name, rule.Id) ? new Unmapped(rule.Id, "", rule) : null;
    }

    // `GitHubActions.Instance`, `GitHubActions host = ..`. `[CI] GitHubActions X` and `Host is GitHubActions` have a marker that says it.
    private Unmapped? CiHost(SimpleNameSyntax name)
    {
        if (Rules("attribute").FirstOrDefault(r => r.Names.Contains("CI")) is not { } rule || SpokenFor(name)) return null;
        return Rules("identifier").Any(r => r.Names.Contains("Host") && Says(Anchor(name), r.Id)) ? null : new Unmapped(rule.Id, "", rule);
    }

    // In an attribute that has a marker, or the type of a member with one: `[GitVersion] readonly GitVersion V`.
    private bool SpokenFor(SyntaxNode name)
    {
        if (name.FirstAncestorOrSelf<AttributeSyntax>() is { } attribute) return Spoken(attribute);
        return name.FirstAncestorOrSelf<MemberDeclarationSyntax>() is BaseFieldDeclarationSyntax or PropertyDeclarationSyntax
            && name.FirstAncestorOrSelf<MemberDeclarationSyntax>() is { } member
            && member.AttributeLists.SelectMany(l => l.Attributes).Any(Spoken)
            && (member switch { BaseFieldDeclarationSyntax f => (SyntaxNode)f.Declaration.Type, PropertyDeclarationSyntax p => p.Type, _ => member }).Span.Contains(name.Span);

        bool Spoken(AttributeSyntax a) => Rules("attribute").Any(r => r.Tier != Tier.Auto && r.Arguments.Count == 0 && r.Names.Contains(Syntax.AttributeName(a)) && Says(Anchor(a), r.Id));
    }

    // A marker of the rule is on the node, from this run or an earlier one.
    private bool Says(SyntaxNode anchor, string id) => IsMarked(anchor, id)
        || (_markers.TryGetValue(anchor, out var lines) && lines.Any(l => l.Line.StartsWith($"// {NukeMigrator.MarkerPrefix}({id}):", StringComparison.Ordinal)));

    // Something of the build's has the name where it is written.
    private bool IsTheBuilds(SimpleNameSyntax name) => _build.DeclaredTypes.Contains(name.Identifier.Text) || _aliasTargets.ContainsKey(name.Identifier.Text)
        || !Model.LookupSymbols(name.SpanStart, name: name.Identifier.Text).IsEmpty;

    // `LookupTable`2`: how a generic type is listed. `IOptions<string>` isn't NUKE's IOptions.
    private static string WithArity(SimpleNameSyntax name) => name is GenericNameSyntax generic ? $"{name.Identifier.Text}`{generic.TypeArgumentList.Arguments.Count}" : name.Identifier.Text;

    private bool IsNukes(SimpleNameSyntax name, string ns, string type) => InThisNuke(name, ns, type) && !HiddenByFramework(name, ns, type);

    // The build's major of NUKE has the type. Not known, all that some major has count; but in a migrated build, whose
    // reference to NUKE is gone, what is left has its marker from the run that read it.
    private bool InThisNuke(SimpleNameSyntax name, string ns, string type) => !_mapping.NukeNameMajors.TryGetValue($"{ns}.{type}", out var majors)
        || (_build.NukeMajor is { } major ? majors.Contains(major) : !_migrated || IsNamedByMarker(name));

    private static bool IsNamedByMarker(SimpleNameSyntax name) => Anchor(name).GetLeadingTrivia().ToFullString().Split('\n').Any(line =>
        line.Contains($"{NukeMigrator.MarkerPrefix}(", StringComparison.Ordinal) && line.Split(": ") is [_, var named, ..]
        && named.Split(", ").Any(n => n.TrimStart('[').TrimEnd(']').Split('.')[0] == name.Identifier.Text));

    // An import of a namespace declaration around the name is nearer than one of the file: `[Required]` where that is
    // System.ComponentModel.DataAnnotations. What a package's namespace has isn't known here, so that hides nothing.
    private static bool HiddenByFramework(SimpleNameSyntax name, string ns, string type)
    {
        foreach (var scope in name.Ancestors().OfType<BaseNamespaceDeclarationSyntax>())
        {
            var imports = Syntax.UsingsOf(scope).Where(u => u.Alias is null && u.StaticKeyword == default && u.Name is not null).Select(u => Syntax.WithoutGlobal(u.Name!.ToString())).ToList();
            if (imports.Contains(ns)) return false;
            if (imports.Exists(i => FrameworkTypes.Has(i, type))) return true;
        }
        return false;
    }

    private IReadOnlySet<string>? Members(string ns, string type) => _mapping.NukeNames.TryGetValue(ns, out var names) ? names.Classes.GetValueOrDefault(type) : null;

    // `Nuke.Common.Tools.Chocolatey` has ChocolateyTasks, and so every other.
    private string? ToolClass(string ns) => ns.StartsWith(ToolNamespace, StringComparison.Ordinal) && _mapping.IsNukeNamespace(ns) ? ns[(ns.LastIndexOf('.') + 1)..] + "Tasks" : null;

    private bool IsMapped(string toolClass) => _mapping.Tools.Any(t => t.NukeClass == toolClass);

    private Unmapped? For(string ns, string name)
    {
        if (ToolClass(ns) is { } tool) return ForTool(tool);
        return Rules("nuke_name").FirstOrDefault() is { } rule
            ? new Unmapped(rule.Id, _mapping.NukeNameHints.TryGetValue(name, out var hint) ? $"NUKE's, with no Tamp counterpart. {hint}." : rule.Marker! + ".", rule) : null;
    }

    private Unmapped? ForTool(string toolClass)
    {
        if (_mapping.Gaps.FirstOrDefault(g => g.NukeClasses.Contains(toolClass)) is { } gap) return new Unmapped(gap.Id, gap.Text);
        if (_mapping.Tools.FirstOrDefault(t => t.NukeClass == toolClass) is { } family)
            return new Unmapped(family.Id, $"NUKE's, with no counterpart that the mapping knows. Write what it was for with {family.Facade} ({family.PackageFor(_options.PackageMajor)}), or a [FromPath] Tool.");
        return Rules("nuke_tool").FirstOrDefault() is { } rule ? new Unmapped(rule.Id, rule.Marker! + ".") : null;
    }
}
