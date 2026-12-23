using System.Text.RegularExpressions;

namespace Tamp.Migrate.Verify;

// Self-contained like VerifyReport.cs: `tamp mcp` in Tamp.Cli links it.

/// <summary>An error a build printed. Only that there was one, and where: see <see cref="SafeOutput.FailuresIn"/>.</summary>
/// <param name="Id">Its id, or null when what stood there does not look like one.</param>
/// <param name="File">The file it names, as an absolute path, when that file exists.</param>
/// <param name="Line">The line in <paramref name="File"/>; 0 for none.</param>
internal sealed record BuildFailure(string? Id, string? File, int Line);

/// <summary>
/// What of a build's messages goes into a report or to an agent. It is decided by where a text comes from, not by what
/// it looks like, because anything can print a line that looks like an error:
/// <list type="bullet">
/// <item>the compiler's error log, for ids of the compiler and the analyzers that ship with the SDK;</item>
/// <item>NuGet's own record of a restore, in its assets file;</item>
/// <item>a sentence written here (<see cref="Explain"/>).</item>
/// </list>
/// Console output is only searched for error ids and the files they name; its text is never returned.
/// </summary>
internal static class SafeOutput
{
    /// <summary>In place of a text that is none of the above.</summary>
    public const string Withheld = "(message withheld: it is not the compiler's or NuGet's own. Run `dotnet build` on the build project to see it.)";

    // CS: the compiler. CA, IDE, SYSLIB: analyzers and generators in the SDK. TAMP: Tamp.Analyzers.
    private static readonly Regex CompilerId = new(@"^(CS|CA|IDE|SYSLIB|TAMP)\d{1,6}$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    // The compiler's own ids whose message quotes an exception from an analyzer or generator that is not its own.
    private static readonly HashSet<string> QuotesOthers = new(StringComparer.Ordinal) { "CS8032", "CS8784", "CS8785" };

    // Narrow, so that a value that happens to stand where an id belongs is not taken for one.
    private static readonly Regex Id = new(@"^[A-Z]{2,10}\d{1,6}$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    private static readonly Regex ErrorLine = new(@"^(?<where>.*?)(?<![\w.])error\s+(?<id>[^\s:]+)\s*:",
        RegexOptions.Multiline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));

    private static readonly Regex Where = new(@"^\s*(?:\d+>)?(?<file>.+?)(?:\((?<line>\d+)[^)]*\))?\s*:\s*$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    // A feed address can carry credentials anywhere in it: user info, query, and a token in the path.
    private static readonly Regex Url = new(@"(?<scheme>\b[a-z][a-z0-9+.-]*://)(?:[^/\s'""]*@)?(?<host>[^/\s'""?#@,;)]+)(?<rest>[^\s'"",;)]*)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));

    /// <summary>An error in the compiler's log: its text, or <see cref="Withheld"/> when the id is not the toolchain's.</summary>
    public static string CompilerText(string id, string text) => CompilerId.IsMatch(id) && !QuotesOthers.Contains(id) ? text : Withheld;

    /// <summary>The id as it can be shown: an analyzer or a generator can call an error anything.</summary>
    public static string ShownId(string? id) => id is not null && Id.IsMatch(id) ? id : "(id withheld)";

    /// <summary>
    /// The errors in what a build printed: ids and existing files. What followed the id is not kept, and neither is an id
    /// that doesn't look like one.
    /// </summary>
    /// <param name="output">Standard output and error.</param>
    /// <param name="directory">What a relative path in it is relative to.</param>
    public static IReadOnlyList<BuildFailure> FailuresIn(string output, string directory) =>
        ErrorLine.Matches(output.ReplaceLineEndings("\n")).Select(m =>
        {
            var id = m.Groups["id"].Value;
            var where = Where.Match(m.Groups["where"].Value);
            var file = where.Success ? Existing(where.Groups["file"].Value, directory) : null;
            return new BuildFailure(Id.IsMatch(id) ? id : null, file, file is not null && int.TryParse(where.Groups["line"].Value, out var line) ? line : 0);
        }).Distinct().Take(20).ToList();

    /// <summary>What can be said of a failure: NuGet's record of it, a fixed explanation of a well-known id, or that the text is withheld.</summary>
    public static IReadOnlyList<string> Explain(BuildFailure failure, IReadOnlyList<(string Code, string Text)> nuget)
    {
        if (failure.Id is { } id && id.StartsWith("NU", StringComparison.Ordinal))
        {
            var recorded = nuget.Where(m => m.Code == id).Select(m => HostsOnly(m.Text.ReplaceLineEndings(" "))).Distinct(StringComparer.Ordinal).ToList();
            if (recorded.Count > 0) return recorded;
        }
        return [failure.Id switch
        {
            "MSB1009" => "the project file does not exist.",
            "MSB3073" => "a command the build runs failed. The command and its output are not shown. Run `dotnet build` on the build project to see them.",
            "MSB4018" => "a build task failed with an exception. Run `dotnet build` on the build project to see it.",
            "MSB4019" => "a file the project imports was not found.",
            "MSB4025" => "a project file could not be loaded: it is not valid XML.",
            "MSB4057" => "a target the build asks for does not exist in the project.",
            "MSB4236" => "the SDK the project names was not found.",
            "NETSDK1004" => "the packages are not restored.",
            "NETSDK1005" => "the packages were restored for another target framework.",
            "NETSDK1045" => "the .NET SDK in use does not support the project's target framework. Install a newer SDK, or change global.json or the target framework.",
            _ => Withheld,
        }];
    }

    /// <summary>
    /// A line written for a CI runner, not for a reader (<c>::add-mask::…</c>, <c>##vso[…]</c>). Dropped from what the
    /// <c>dotnet</c> command line says of a tool it could not run.
    /// </summary>
    public static bool IsRunnerCommand(string line)
    {
        var text = line.TrimStart();
        return text.StartsWith("::", StringComparison.Ordinal) || text.StartsWith("##", StringComparison.Ordinal)
            || text.Contains("::add-mask::", StringComparison.OrdinalIgnoreCase) || text.Contains("##vso[", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Every address in the text cut down to its scheme and host.</summary>
    public static string HostsOnly(string text) => Url.Replace(text, m => m.Groups["scheme"].Value + m.Groups["host"].Value + (m.Groups["rest"].Value.Length > 1 ? "/…" : ""));

    private static string? Existing(string path, string directory)
    {
        try
        {
            var full = Path.GetFullPath(path.Trim(), directory);
            return File.Exists(full) ? full : null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return null; }
    }
}
