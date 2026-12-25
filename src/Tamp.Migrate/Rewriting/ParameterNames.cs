using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Tamp.Migrate.Rewriting;

/// <summary>
/// What a <c>[Parameter]</c> or <c>[Secret]</c> member is called from outside the build, in NUKE and in Tamp. The
/// same member can get two different names, and what passes the value (a CI file, a script) is nothing the
/// migration reads.
/// <para>
/// NUKE (8.0.0, 9.0.4 and 10.1.0; <c>ParameterService</c>, <c>ArgumentParser</c>, <c>String.KnownWords</c>): the
/// name is <c>[ParameterPrefix]</c> + (<c>Name</c>, else the member's). The switch it documents is that name split
/// at each upper-case letter after a lower-case one, with a list of known words kept whole, joined with dashes. It
/// accepts any spelling that is the same without dashes, in any case; an environment variable, any that is the
/// same in letters and digits.
/// </para>
/// <para>
/// Tamp (<see cref="ParameterBinder"/>, <c>SecretBinder</c>): the switch is <c>Name</c> as written, else the
/// member's name in kebab-case, and the variable is <c>EnvironmentVariable</c>, else the <em>member's</em> name in
/// UPPER_SNAKE_CASE (<c>Name</c> has no part in it). No other spelling is accepted, and a secret has no switch.
/// </para>
/// </summary>
internal sealed record ParameterNames(string NukeSwitch, string NukeVariable, string TampSwitch, string TampVariable)
{
    private static readonly string[] KnownWords =
        ["DotNet", "GitHub", "GitVersion", "MSBuild", "NuGet", "ReSharper", "AppVeyor", "TeamCity", "GitLab", "SignPath", "JetBrains"];

    /// <summary>What it is called in NUKE's <c>.nuke/parameters.json</c>, to the letter.</summary>
    public string NukeKey { get; private init; } = "";

    /// <summary>The names of a member; <paramref name="name"/> is its attribute's <c>Name</c>, null when it has none.</summary>
    public static ParameterNames Of(string member, string? name, string prefix = "")
    {
        // A Name that is already dashed is the documented switch as it stands: NUKE takes the dashes out to compare.
        var nuke = prefix.Length == 0 && name?.Contains('-', StringComparison.Ordinal) == true ? name.ToLowerInvariant() : NukeDashed(prefix + (name ?? member));
        return new(
            nuke,
            nuke.Replace('-', '_').ToUpperInvariant(),
            name ?? ParameterBinder.ToKebabCase(member),
            ParameterBinder.ToUpperSnakeCase(member)) { NukeKey = prefix + (name ?? member) };
    }

    /// <summary>True when what NUKE documents for the switch, or the matching variable, isn't what Tamp reads.</summary>
    public bool Differ => NukeSwitch != TampSwitch || NukeVariable != TampVariable;

    /// <summary>NUKE's <c>name.SplitCamelHumpsWithKnownWords().JoinDash().ToLowerInvariant()</c>, step for step.</summary>
    public static string NukeDashed(string name)
    {
        var result = new System.Text.StringBuilder(name.Length + 4);
        var hadLower = false;
        var wordEnd = 0; // the last character of the known word being passed over
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            var split = hadLower && char.IsUpper(c);
            hadLower = char.IsLower(c) && !split;
            var words = i < wordEnd ? [] : KnownWords.Where(w => name.IndexOf(w, wordEnd, StringComparison.InvariantCultureIgnoreCase) == i).ToList();
            if (words.Count > 0)
            {
                wordEnd = words.Max(w => i + w.Length - 1);
                split = i > 0;
            }
            else split &= i > wordEnd;
            if (split) result.Append('-');
            result.Append(char.ToLowerInvariant(c));
        }
        return result.ToString();
    }

    /// <summary>
    /// An attribute's named argument (<c>Name = "x"</c>). <c>Set</c> is false when it isn't there or is null;
    /// <c>Value</c> is null when it is set to something other than a string literal.
    /// </summary>
    public static (bool Set, string? Value) Argument(AttributeSyntax attribute, string name)
    {
        var argument = attribute.ArgumentList?.Arguments.FirstOrDefault(a => a.NameEquals?.Name.Identifier.Text == name);
        if (argument is null || argument.Expression.IsKind(SyntaxKind.NullLiteralExpression)) return (false, null);
        return (true, argument.Expression is LiteralExpressionSyntax literal && literal.IsKind(SyntaxKind.StringLiteralExpression) ? literal.Token.ValueText : null);
    }
}
