using System.Text.RegularExpressions;

namespace Tamp.Migrate.Rewriting;

/// <summary>
/// A root directory that is set where the build is started, with <c>--root</c> or <c>NUKE_ROOT</c> (#383). NUKE takes that before
/// <c>.nuke</c>, and Tamp has neither. It is text of a shell, so it is shown as it is written and never worked out.
/// </summary>
/// <param name="File">The script or CI file.</param>
/// <param name="Line">Its line, from 1.</param>
/// <param name="Written">The switch or the variable with what is given to it, and nothing else of the line, which can hold a secret.</param>
internal sealed partial record GivenRoot(string File, int Line, string Written)
{
    private const int Longest = 80;

    public const string InTamp = "NUKE takes its root directory from that, before .nuke. Tamp doesn't: it stops on --root, and ignores NUKE_ROOT.";

    public string Text => $"{File} (line {Line}) has {Written}";

    public static IReadOnlyList<GivenRoot> Find(IEnumerable<string> repositoryFiles, Func<string, string?>? readFile, string buildDirectory)
    {
        var found = new List<GivenRoot>();
        foreach (var file in repositoryFiles.Select(f => f.Replace('\\', '/')).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            var ci = CiFile().IsMatch(file);
            if ((!ci && file is not ("build.sh" or "build.cmd" or "build.ps1")) || readFile?.Invoke(file) is not { } text) continue;
            var lines = text.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i].Trim();
                if (NotRun().IsMatch(line)) continue;
                // Other programs have a --root too. In a CI file it counts where the line starts the build.
                var option = Option().Match(line);
                if (option.Success && (!ci || StartsBuild(line, buildDirectory))) found.Add(new(file, i + 1, Shown("--root", " ", Value(line[(option.Index + option.Length)..], false))));
                var variable = Variable().Match(line);
                if (variable.Success) found.Add(new(file, i + 1, Shown("NUKE_ROOT", variable.Groups["sign"].Value == ":" ? ": " : "=", Value(line[(variable.Index + variable.Length)..], variable.Groups["sign"].Value == ":" || file.EndsWith(".cmd", StringComparison.Ordinal)))));
            }
        }
        return found;
    }

    /// <summary>What the marker on the build class says about them.</summary>
    public static string Said(IReadOnlyList<GivenRoot> given, RootFolders roots)
    {
        var places = string.Join("; ", given.Take(3).Select(g => g.Text)) + (given.Count > 3 ? $"; and {given.Count - 3} more, in the report" : "");
        if (roots.Differ) return $"That is without what starts the build: {places}. {InTamp} Where that is another folder, it is the one to get back.";
        var tamp = roots.Tamp is null ? "There is none here" : $"Here that is {RootFolders.Name(roots.Tamp)}, because of {roots.Mark}";
        return $"RootDirectory can be another folder in Tamp. {places}. {InTamp} Its root is the nearest folder with .git, .tamp or a solution in it, from the build's folder upwards. {tamp}. "
            + "If NUKE's was another one, paths, globs, Produces and a [Solution] start in the wrong place now: write them from Tamp's root. A .tamp folder in NUKE's makes that the root only where it is above the build and nothing nearer marks a folder.";
    }

    private static string Shown(string name, string between, string value) => value.Length == 0 ? name : name + between + (value.Length > Longest ? value[..Longest] + "..." : value);

    private static bool StartsBuild(string line, string buildDirectory) => Starts().IsMatch(line)
        || (buildDirectory.Trim('/', '.') is { Length: > 0 } folder && Regex.IsMatch(line, $@"(?<![\w-]){Regex.Escape(folder)}(?![\w-])", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)));

    // One word of a shell, with what is in quotes or brackets in one piece: `"$(dirname "$0")/src"`, `${{ github.workspace }}/x`.
    private static string Value(string rest, bool withSpaces)
    {
        var text = rest.TrimStart(' ', '\t', ',');
        var open = new Stack<char>();
        var (first, cut) = (0, text.Length); // where the outermost quote or bracket opened
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (open.Count == 0) first = i;
            if (open.Count > 0 && c == open.Peek()) open.Pop();
            else if (c == '\'' ? open.Count == 0 : c == '"') open.Push(c);
            else if (c is '(' or '{' && (open.Count == 0 || open.Peek() != '\'')) open.Push(c == '(' ? ')' : '}');
            else if (open.Count == 0 && (c is ')' or '&' or '|' or ';' or ',' or '}' || (withSpaces ? c == '#' && i > 0 && text[i - 1] == ' ' : char.IsWhiteSpace(c)))) return Clean(text[..i]);
        }
        if (open.Count > 0) cut = first; // it closes one from before: `sh 'nuke --root src'`
        return Clean(text[..cut]);
    }

    // `--root` with nothing after it is followed by the next switch, or by the quote that closes it.
    private static string Clean(string value) => value.Trim() is var text && text.StartsWith("--", StringComparison.Ordinal) ? "" : new string(text.Where(c => !char.IsControl(c)).ToArray());

    [GeneratedRegex(@"^(\.github/workflows/[^/]+\.ya?ml|azure-pipelines[^/]*\.ya?ml|\.gitlab-ci\.ya?ml|\.?appveyor\.ya?ml|\.travis\.yml|bitbucket-pipelines\.yml|Jenkinsfile)$", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex CiFile();

    // A comment, or a text that is printed.
    [GeneratedRegex(@"^(#|::|//|@?(rem|echo|write-host|write-output)\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex NotRun();

    // NUKE doesn't take `--root=x`. A quote after it is its own: `"--root", "src"`.
    [GeneratedRegex(@"(?<![\w-])(""--root""|'--root'|--root)(?![\w=""'-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Option();

    // Where it is set, not where it is read (`$NUKE_ROOT`, `%NUKE_ROOT%`).
    [GeneratedRegex(@"(?<![\w${%])(?<name>NUKE_ROOT)""?\s*(?<sign>[=:])(?!=)", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Variable();

    [GeneratedRegex(@"(?<![\w-])(nuke|build\.(sh|cmd|ps1))(?![\w-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Starts();
}
