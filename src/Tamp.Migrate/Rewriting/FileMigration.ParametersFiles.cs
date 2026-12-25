using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tamp.Migrate.Mapping;
using Tamp.Migrate.Report;

namespace Tamp.Migrate.Rewriting;

// The members that .nuke/parameters.json, or the file of a profile, has a value for (#377). NUKE takes it when no switch and no
// variable gives one; Tamp doesn't read these files, and the build compiles, starts and runs with the default in code. Only the
// names in a file are known here: a value can be a token that somebody put in the wrong place.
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

    private void ParametersFile(AttributeSyntax a, MemberDeclarationSyntax? member, MappingRule rule, bool needsText)
    {
        if (_build.ParametersFiles.Count == 0 || (_migrated && !IsMarked(a, rule.Id))) return;
        var isSolution = NukesName(a) == "Solution";
        // `[Solution("App.sln")]` is that one, whatever a file says.
        if (isSolution && a.ArgumentList?.Arguments.Any(x => x.NameEquals is null && !x.Expression.IsKind(SyntaxKind.NullLiteralExpression)) == true) return;
        foreach (var name in DeclaredNames(member))
        {
            if (Names(a, name, out _) is not { } names) continue;
            var files = _build.ParametersFiles.Where(f => f.Names.Contains(names.NukeKey)).Select(f => f.Path).ToList();
            if (files.Count == 0) continue;
            var said = $"{name}: {rule.Marker!.Replace("{files}", string.Join(" and ", files), StringComparison.Ordinal)}";
            Mark(a, rule.Id, Outcome.Assisted, isSolution ? said : said + Instead(a, member!, names, files, needsText));
        }
    }

    // Where the value goes, with the names that Tamp reads and what has to be done first for them to work.
    private string Instead(AttributeSyntax a, MemberDeclarationSyntax member, ParameterNames names, List<string> files, bool needsText)
    {
        var profiles = string.Join(" or ", files.Where(f => f != DefaultParameters).Select(f => f[".nuke/parameters.".Length..^".json".Length]));
        var pass = $"with --{names.TampSwitch} or the environment variable {names.TampVariable}";
        var text = files.Contains(DefaultParameters) ? $" To keep the value, make it the default in code (not if it is a secret), or pass it {pass} in what starts the build." : "";
        if (profiles.Length > 0) text += $" Only runs with the profile {profiles} had the value of that file: pass it in those{(text.Length == 0 ? $", {pass}" : "")}.";
        if (ExtendedName(a) is not null) text += " That needs [Parameter] in place of the build's own attribute first (injection.own-attribute).";
        else if (Unbound(member) is not null) text += " That needs the parameter on the build class first (injection.parameter-unbound).";
        else if (names.Differ) text += " These are the names as the code has them (injection.parameter-name).";
        if (needsText) text += " The switch and the variable work once it takes text (injection.parameter-type).";
        return text;
    }
}
