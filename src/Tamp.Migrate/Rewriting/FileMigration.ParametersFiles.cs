using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tamp.Migrate.Mapping;
using Tamp.Migrate.Report;

namespace Tamp.Migrate.Rewriting;

// The members that .nuke/parameters.json, or the file of a profile, has a value for (#377). NUKE takes it when no switch and no
// variable gives one; Tamp doesn't read these files, and the build compiles, starts and runs with the default in code. Only the
// names in a file are known here: a value can be a token that somebody put in the wrong place. The one exception is `Solution`,
// which is a path by NUKE's own definition (SolutionFile).
internal sealed partial class FileMigration
{
    private const string DefaultParameters = ".nuke/parameters.json";

    // What the attribute is to NUKE: `Parameter` also for a class of the build's own that extends NUKE's.
    private string NukesName(AttributeSyntax a) => ExtendedName(a) ?? Syntax.AttributeName(a);

    private string? ExtendedName(AttributeSyntax a) => _build.OwnAttributes.BaseOf(_build.OwnAttributes.TypeOf(a)) is { } nuke ? OwnAttributes.Simple(nuke) : null;

    // The files' names that a member of this file is for.
    private void ParameterKeys()
    {
        if (_build.ParametersFiles.Count == 0) return;
        foreach (var a in Root.DescendantNodes().OfType<AttributeSyntax>().Where(a => NukesName(a) is "Parameter" or "Solution" or "Secret"))
            foreach (var name in DeclaredNames(a.FirstAncestorOrSelf<MemberDeclarationSyntax>()))
                if (Names(a, name, out _) is { } names) _build.ParameterKeys.Add(names.NukeKey);
    }

    private void ParametersFile(AttributeSyntax a, MemberDeclarationSyntax? member, MappingRule rule)
    {
        if (_build.ParametersFiles.Count == 0) return;
        var isSolution = NukesName(a) == "Solution";
        if (isSolution && SolutionSettled(a, member, rule)) return;
        if (_migrated && !IsMarked(a, rule.Id)) return;
        foreach (var name in DeclaredNames(member))
        {
            if (Names(a, name, out _) is not { } names) continue;
            var files = _build.ParametersFiles.Where(f => f.Names.Contains(names.NukeKey)).Select(f => f.Path).ToList();
            if (files.Count == 0) continue;
            var said = $"{name}: {rule.Marker!.Replace("{files}", string.Join(" and ", files), StringComparison.Ordinal)}{Hidden(names)}";
            Mark(a, rule.Id, Outcome.Assisted, said + (isSolution ? $" Not written in: {WhyNoPath(a, member!, names)}." : Instead(a, member!, names, files)));
        }
    }

    // `null` in the file of a profile is no value, and takes away the one of a file that NUKE read before it.
    private string Hidden(ParameterNames names)
    {
        var nulls = _build.ParametersFiles.Where(f => f.Path != DefaultParameters && f.Nulls.Contains(names.NukeKey)).Select(f => f.Path).ToList();
        return nulls.Count == 0 ? "" : $" In a run with the profile {string.Join(" or ", nulls.Select(ProfileOf))} it had that default in NUKE too: {string.Join(" and ", nulls)} {(nulls.Count == 1 ? "has" : "have")} null for it, which hides the value of a file read before.";
    }

    private static string ProfileOf(string path) => path[".nuke/parameters.".Length..^".json".Length];

    // The attribute has a path, or gets the one in NUKE's file.
    private bool SolutionSettled(AttributeSyntax a, MemberDeclarationSyntax? member, MappingRule rule)
    {
        // `[Solution("App.sln")]` is that one, whatever a file says.
        if (a.ArgumentList?.Arguments.Any(x => x.NameEquals is null && !x.Expression.IsKind(SyntaxKind.NullLiteralExpression)) == true)
        {
            if (DeclaredNames(member).Contains(SolutionFile.Key)) _build.Solution.Written = true;
            return true;
        }
        if (_migrated || SolutionPath(a, member) is not { } path)
        {
            _build.Solution.Left = true;
            return false;
        }
        Edit(a, n => ((AttributeSyntax)n).WithArgumentList(SyntaxFactory.ParseAttributeArgumentList($"({SyntaxFactory.Literal(path)})")));
        Site(a, rule, Outcome.Applied, null);
        _build.Solution.Written = true;
        return true;
    }

    // What to write in a plain `[Solution]` whose solution is the one that NUKE's file names; null when that isn't sure.
    private string? SolutionPath(AttributeSyntax a, MemberDeclarationSyntax? member) =>
        DeclaredNames(member).FirstOrDefault() is { } name && Names(a, name, out _) is { } names && WhyNoPath(a, member!, names) is null ? _build.Solution.Path : null;

    private string? WhyNoPath(AttributeSyntax a, MemberDeclarationSyntax member, ParameterNames names)
    {
        if (names.NukeKey != SolutionFile.Key) return $"of the values in these files only the one named {SolutionFile.Key} is read";
        if (ExtendedName(a) is not null) return "the attribute is the build's own (injection.own-attribute)";
        if (a.ArgumentList is { Arguments.Count: > 0 }) return "the attribute has other arguments";
        if (DeclaredNames(member).Skip(1).Any()) return "the attribute is for several fields";
        if (Unbound(member) is not null) return "Tamp doesn't set this member. Declare it on the build class, as a field or as a property with a setter";
        return _build.Solution.Why;
    }

    // The member that is generated for a component such as IHazSolution is NUKE's `[Solution]` too, by the same file.
    private (string Declaration, string Text) SuppliedSolution(string declaration)
    {
        const string attribute = "[Solution]";
        var files = _build.ParametersFiles.Where(f => f.Names.Contains(SolutionFile.Key)).Select(f => f.Path).ToList();
        if (files.Count == 0 || !declaration.Contains(attribute, StringComparison.Ordinal)) return (declaration, "");
        _build.ParameterKeys.Add(SolutionFile.Key);
        if (_build.Solution.Path is { } path)
        {
            _build.Solution.Written = true;
            return (declaration.Replace(attribute, $"[Solution({SyntaxFactory.Literal(path)})]", StringComparison.Ordinal), $" The path is the one in {DefaultParameters}.");
        }
        _build.Solution.Left = true;
        var rule = Rules("attribute").First(r => r.Handler == "parameters-file" && r.Names.Contains("Solution"));
        return (declaration, $" {rule.Marker!.Replace("{files}", string.Join(" and ", files), StringComparison.Ordinal)} Not written in: {_build.Solution.Why}.");
    }

    // Where the value goes, with the names that Tamp reads and what has to be done first for them to work.
    private string Instead(AttributeSyntax a, MemberDeclarationSyntax member, ParameterNames names, List<string> files)
    {
        var profiles = string.Join(" or ", files.Where(f => f != DefaultParameters).Select(ProfileOf));
        var pass = SwitchOfTamp(names.TampSwitch) is null ? $"with --{names.TampSwitch} or the environment variable {names.TampVariable}"
            : $"with the environment variable {names.TampVariable} (--{names.TampSwitch} is a switch of Tamp's own: injection.parameter-switch)";
        var text = files.Contains(DefaultParameters) ? $" To keep the value, make it the default in code (not if it is a secret), or pass it {pass} in what starts the build." : "";
        if (profiles.Length > 0) text += $" Only runs with the profile {profiles} had the value of that file: pass it in those{(text.Length == 0 ? $", {pass}" : "")}.";
        if (ExtendedName(a) is not null) text += " That needs [Parameter] in place of the build's own attribute first (injection.own-attribute).";
        else if (Unbound(member) is not null) text += " That needs the parameter on the build class first (injection.parameter-unbound).";
        else if (names.Differ) text += " These are the names as the code has them (injection.parameter-name).";
        // The file can have a list for it, and NUKE took the variable as one item too.
        if (member is FieldDeclarationSyntax { Declaration.Type: ArrayTypeSyntax } or PropertyDeclarationSyntax { Type: ArrayTypeSyntax }) text += " It is a list: the switch takes several words, an item each, and the variable is one item.";
        return text;
    }
}
