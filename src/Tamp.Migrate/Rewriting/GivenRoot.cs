using System.Text.RegularExpressions;

namespace Tamp.Migrate.Rewriting;

/// <summary>
/// A root directory that is set where the build is started, with <c>--root</c> or <c>NUKE_ROOT</c> (#383). NUKE takes that before
/// <c>.nuke</c>, and Tamp has neither. It is text of a shell, so it is shown as it is written and never worked out.
/// <para>
/// NUKE 9.0.4 takes one dash too, in any case, and the variables <c>ROOT</c> and <c>NUKE_ROOT</c> in any case and with or without
/// underscores (#393). Those are common names, so they count only where this can't be another program's or a variable of the script.
/// </para>
/// </summary>
/// <param name="File">The script or CI file.</param>
/// <param name="Line">Its line, from 1.</param>
/// <param name="Written">The switch or the variable with what is given to it, and nothing else of the line, which can hold a secret.</param>
internal sealed partial record GivenRoot(string File, int Line, string Written)
{
    private const int Longest = 80;

    public const string InTamp = "NUKE takes its root directory from that, before .nuke. Tamp doesn't: it stops on such a switch, and ignores such a variable.";

    public string Text => $"{File} (line {Line}) has {Written}";

    public static IReadOnlyList<GivenRoot> Find(IEnumerable<string> repositoryFiles, Func<string, string?>? readFile, string buildDirectory)
    {
        var found = new List<GivenRoot>();
        foreach (var file in repositoryFiles.Select(f => f.Replace('\\', '/')).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            var ci = CiFile().IsMatch(file);
            if ((!ci && file is not ("build.sh" or "build.cmd" or "build.ps1")) || readFile?.Invoke(file) is not { } text) continue;
            var lines = text.Split('\n');
            var starts = !ci || lines.Any(l => !NotRun().IsMatch(l.Trim()) && (Starts().IsMatch(l) || Runs().IsMatch(l)));
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i].Trim();
                if (NotRun().IsMatch(line)) continue;
                // Other programs have a --root too. In a CI file it counts where the line starts the build.
                var option = Option().Match(line);
                var dashes = option.Groups["dashes"].Value;
                // `New-PSDrive -Root x`: one dash is NUKE's after its name, its script or the `--` of `dotnet run`.
                if (option.Success && (dashes.Length == 1 ? Starts().IsMatch(line[..option.Index]) || ToTheBuild().IsMatch(line[..option.Index]) : !ci || StartsBuild(line, buildDirectory)))
                    found.Add(new(file, i + 1, Shown(dashes + "root", " ", Value(line[(option.Index + option.Length)..], false))));
                var variable = Variable().Match(line);
                if (variable.Success && (variable.Groups["name"].Value == "NUKE_ROOT" || (starts && ReachesTheBuild(lines, i, variable, ci))))
                    found.Add(new(file, i + 1, Shown(variable.Groups["name"].Value, variable.Groups["sign"].Value == ":" ? ": " : "=", Value(line[(variable.Index + variable.Length)..], variable.Groups["sign"].Value == ":" || file.EndsWith(".cmd", StringComparison.Ordinal)))));
            }
        }
        return found;
    }

    /// <summary>What the marker on the build class says about them.</summary>
    public static string Said(IReadOnlyList<GivenRoot> given, RootFolders roots)
    {
        var places = string.Join("; ", given.Take(3).Select(g => g.Text)) + (given.Count > 3 ? $"; and {given.Count - 3} more, in the report" : "");
        if (roots.Differ) return $"That is without what starts the build: {places}. {InTamp} Where that is another folder, it is the one to get back, and NUKE read .nuke/parameters.json only there.";
        var tamp = roots.Tamp is null ? "There is none here" : $"Here that is {RootFolders.Name(roots.Tamp)}, because of {roots.Mark}";
        return $"RootDirectory can be another folder in Tamp. {places}. {InTamp} Its root is the nearest folder with .git, .tamp or a solution in it, from the build's folder upwards. {tamp}. "
            + "If NUKE's was another one, paths, globs, Produces and a [Solution] start in the wrong place now: write them from Tamp's root. NUKE then read .nuke/parameters.json only in that folder. A .tamp folder in NUKE's makes that the root only where it is above the build and nothing nearer marks a folder.";
    }

    private static string Shown(string name, string between, string value) => value.Length == 0 ? name : name + between + (value.Length > Longest ? value[..Longest] + "..." : value);

    // Whether a variable of the script or CI file is one of the environment, so that NUKE gets it. `ROOT=$(pwd)` alone is not.
    private static bool ReachesTheBuild(string[] lines, int at, Match variable, bool ci)
    {
        var line = lines[at].Trim();
        var before = line[..variable.Index];
        if (variable.Groups["sign"].Value == ":") return ci && InEnvironment(lines, at);
        if (Exported().IsMatch(before)) return true;
        // `ROOT=src ./build.sh`: for this command. `ROOT=src; export ROOT`: later.
        var rest = line[(variable.Index + variable.Length)..];
        if (Command().IsMatch(before) && (Starts().IsMatch(rest) || Runs().IsMatch(rest)) && !rest.Contains(';', StringComparison.Ordinal) && !rest.Contains('&', StringComparison.Ordinal)) return true;
        return Command().IsMatch(before) && lines.Skip(at).Any(l => Regex.IsMatch(l, $@"\bexport\s+([\w ]*\s)?{variable.Groups["name"].Value}(?![\w=])", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)));
    }

    // `ROOT: src` right below `env:`, or `variables:` as Azure Pipelines and GitLab call it.
    private static bool InEnvironment(string[] lines, int at)
    {
        static int Indent(string line) => line.Length - line.TrimStart().Length;
        for (var i = at - 1; i >= 0; i--)
            if (lines[i].Trim() is { Length: > 0 } above && above[0] != '#' && Indent(lines[i]) < Indent(lines[at]))
                return above is "env:" or "variables:" or "environment:" or "- env:";
        return false;
    }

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
    [GeneratedRegex(@"(?<![\w-])(?<quote>[""']?)(?<dashes>--?)root\k<quote>(?![\w=:""'-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Option();

    // Where it is set, not where it is read (`$NUKE_ROOT`, `%NUKE_ROOT%`).
    [GeneratedRegex(@"(?<![\w${%.-])(?<name>(NUKE_*)?ROOT)""?\s*(?<sign>[=:])(?!=)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Variable();

    [GeneratedRegex(@"(?<![\w-])(nuke|build\.(sh|cmd|ps1))(?![\w-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Starts();

    [GeneratedRegex(@"\bdotnet(\.exe)?""?\s+run\b|\brun\s+--project\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Runs();

    // The `--` after which `dotnet run` gives everything to the build.
    [GeneratedRegex(@"\brun\b.*\s--\s", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex ToTheBuild();

    // `export X=`, `set X=` of cmd, `$env:X =`.
    [GeneratedRegex(@"(\b(export|declare\s+-x|env)\s+(\w+=\S*\s+)*|\bset\s+""?|\$env:)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Exported();

    // Where a command of a shell starts, with other variables before this one.
    [GeneratedRegex(@"(^|[;&|(]\s*|\brun:\s*)(\w+=\S*\s+)*$", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Command();
}
