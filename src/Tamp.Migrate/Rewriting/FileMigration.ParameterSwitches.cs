using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tamp.Migrate.Mapping;
using Tamp.Migrate.Report;

namespace Tamp.Migrate.Rewriting;

// A [Parameter] whose switch is one of Tamp's own, as in `[Parameter] readonly string List;` (#383). Tamp gives the text to both:
// the switch does what it does, and the parameter gets a value, also when only the switch was meant.
internal sealed partial class FileMigration
{
    private MappingRule? SwitchRule => Rules("attribute").FirstOrDefault(r => r.Handler == "parameter-switch");

    // What Tamp's own switch of this name does; null when Tamp has none. Tamp compares to the letter.
    private string? SwitchOfTamp(string name) => SwitchRule?.Keys.GetValueOrDefault(name);

    // NUKE's switch for the parameter, or one like it that Tamp doesn't have itself.
    private string FreeSwitch(ParameterNames names) => SwitchOfTamp(names.NukeSwitch) is null ? names.NukeSwitch : names.NukeSwitch + "-value";

    private void TampsSwitch(AttributeSyntax a, MemberDeclarationSyntax? member)
    {
        if (SwitchRule is not { } rule || (_migrated && !IsMarked(a, rule.Id))) return;
        foreach (var name in DeclaredNames(member))
        {
            if (Names(a, name, out _) is not { } names || SwitchOfTamp(names.TampSwitch) is not { } does) continue;
            var text = rule.Marker!.Replace("{switch}", names.TampSwitch, StringComparison.Ordinal).Replace("{does}", does, StringComparison.Ordinal)
                .Replace("{variable}", names.TampVariable, StringComparison.Ordinal).Replace("{free}", FreeSwitch(names), StringComparison.Ordinal);
            var type = member switch { FieldDeclarationSyntax f => f.Declaration.Type, PropertyDeclarationSyntax p => p.Type, _ => null };
            if (type?.ToString().TrimEnd('?') is { } written and not ("string" or "String" or "System.String"))
                text += $" Until then, a text that Tamp can't make a {written} of stops the build, also where only Tamp's switch was meant"
                    + (type is ArrayTypeSyntax ? "." : written is "bool" ? "; the text is \"true\" when nothing follows the switch." : ", and so does the switch with nothing after it.")
                    + (names.TampSwitch is "list" or "plan" or "format" ? " tamp migrate --verify starts the build with this one." : "");
            if (Unbound(member!) is not null) text += " All of this is once the parameter is on the build class (injection.parameter-unbound).";
            Mark(a, rule.Id, Outcome.Assisted, $"{name}: {text}");
        }
    }
}
