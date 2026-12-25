namespace Tamp.Migrate.Rewriting;

/// <summary>
/// The root directory of the build, in NUKE and in Tamp (#382). NUKE's is the nearest folder with <c>.nuke</c>, Tamp's is the
/// nearest one above the build with <c>.git</c>, <c>.tamp</c> or a solution (TampBuild.LocateRootDirectory). Folders are
/// written from the root of the migration: "" for that one, "tools/x" below it, "../.." above it.
/// </summary>
/// <param name="Nuke">NUKE's; null when no folder has a <c>.nuke</c>, and then <c>--root</c> or <c>NUKE_ROOT</c> says it.</param>
/// <param name="Tamp">Tamp's; null when nothing marks one.</param>
/// <param name="Nearer">What marks a folder between the build and NUKE's root, and so takes Tamp there.</param>
/// <param name="Mark">What makes <paramref name="Tamp"/> the root.</param>
/// <param name="NukesIsMarked">Without <paramref name="Nearer"/>, the roots would be the same.</param>
internal sealed record RootFolders(string? Nuke, string? Tamp, IReadOnlyList<string> Nearer, string? Mark, bool NukesIsMarked)
{
    private const string NukeFolder = ".nuke";

    public bool Differ => Nuke is not null && Nuke != Tamp;

    /// <summary>Whether a name in a folder makes that folder Tamp's root directory.</summary>
    private static bool MarksRoot(string name) => name is ".git" or ".tamp"
        || name.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase);

    /// <param name="entries">The files and folders that can mark a root; any others don't matter.</param>
    /// <param name="buildDirectory">The build's folder. The search goes up from there.</param>
    public static RootFolders Find(IEnumerable<string> entries, string buildDirectory)
    {
        var marks = entries.Select(e => e.Replace('\\', '/')).Select(e => e.StartsWith(NukeFolder + "/", StringComparison.Ordinal) ? NukeFolder : e)
            .Select(e => (Folder: e.LastIndexOf('/') is >= 0 and var at ? e[..at] : "", Name: e[(e.LastIndexOf('/') + 1)..]))
            .Where(m => m.Name == NukeFolder || MarksRoot(m.Name)).Distinct().ToLookup(m => m.Folder, m => m.Name, StringComparer.Ordinal);

        var folders = Upwards(buildDirectory, marks.Select(m => m.Key)).ToList();
        List<string> At(string folder) => marks[folder].Where(MarksRoot).Order(StringComparer.Ordinal).ToList();
        var tamp = folders.Find(f => At(f).Count > 0);
        var nuke = folders.Find(f => marks[f].Contains(NukeFolder));
        var nearer = nuke is null ? [] : folders.TakeWhile(f => f != nuke).SelectMany(f => At(f).Select(name => $"{f}/{name}")).ToList();
        return new(nuke, tamp, nearer, tamp is null ? null : At(tamp)[0], nuke is not null && At(nuke).Count > 0);
    }

    // The folder and those above it, as far as there is anything known.
    private static IEnumerable<string> Upwards(string folder, IEnumerable<string> known)
    {
        var parts = folder.Replace('\\', '/').Split('/').Where(p => p is not ("" or ".")).ToList();
        for (; parts.Count > 0 && parts[^1] != ".."; parts.RemoveAt(parts.Count - 1)) yield return string.Join('/', parts);
        if (parts.Count == 0) yield return "";
        var highest = known.Where(k => k.StartsWith("..", StringComparison.Ordinal)).Select(k => k.Split('/').Length).DefaultIfEmpty(0).Max();
        for (var up = parts.Count == 0 ? 1 : parts.Count; up <= highest; up++) yield return string.Join('/', Enumerable.Repeat("..", up));
    }

    /// <summary>Both folders, and what makes them the same; only when they <see cref="Differ"/>.</summary>
    public string Text()
    {
        var said = Tamp is null
            ? "There is none, so the build stops where it needs the folder."
            : $"Here that is {Name(Tamp)}, because of {Mark}. Paths, globs, Produces and a [Solution] start there now.";
        return $"NUKE's root directory was {Name(Nuke!)}, which has {NukeFolder}. Tamp's is the nearest folder with .git, .tamp or a solution in it, from the build's folder upwards. {said} {Advice()}";
    }

    private string Advice()
    {
        const string create = "create a .tamp folder beside .nuke with a file in it and commit that file (git add -f .tamp/.gitkeep): git doesn't keep an empty folder, and a clone would have the other root again.";
        if (Nearer.Count == 0) return $"To get NUKE's back, {create}";
        var solutions = Nearer.Where(n => !n.EndsWith("/.git", StringComparison.Ordinal) && !n.EndsWith("/.tamp", StringComparison.Ordinal)).ToList();
        var text = solutions.Count == 0 ? "" : $"To get NUKE's back, move {string.Join(" and ", solutions)} beside .nuke and correct the paths in {(solutions.Count == 1 ? "it" : "them")}, or delete {(solutions.Count == 1 ? "it if nothing needs it" : "those that nothing needs")}. ";
        if (solutions.Count < Nearer.Count)
            text += $"{string.Join(" and ", Nearer.Except(solutions))} marks a nearer folder too: delete a .tamp that a run left there, and where the build is in a git repository of its own, write the paths from that one (RootDirectory.Parent). ";
        text += "A .tamp folder beside .nuke isn't enough, because the nearer folder wins.";
        return NukesIsMarked ? text : $"{text} If nothing else marks NUKE's folder then, also {create}";
    }

    internal static string Name(string folder) => folder.Length == 0 ? "the folder that was migrated" : folder.StartsWith("..", StringComparison.Ordinal) ? $"{folder} (seen from the folder that was migrated)" : folder;
}
