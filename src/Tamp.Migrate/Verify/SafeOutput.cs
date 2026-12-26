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
/// it looks like, because anything can print a line that looks like an error. A text is one of two things:
/// <list type="bullet">
/// <item>a message in the compiler's error log, with an id of the compiler or of an analyzer in the SDK, about an ordinary
/// source file of the repository (<see cref="CompilerText"/>);</item>
/// <item>a sentence written here (<see cref="Explain"/>), for an error id found in the output or in NuGet's log.</item>
/// </list>
/// This keeps out what a build happens to print. It is no defence against a repository that wants to get a value out: an
/// analyzer in it can write anything to the compiler's log under one of the compiler's ids.
/// </summary>
internal static class SafeOutput
{
    /// <summary>In place of a text that is neither.</summary>
    public const string Withheld = "(message withheld: only the toolchain's own messages about the repository's source files are returned. Run `dotnet build` on the build project to see it.)";

    // CS: the compiler. CA, IDE, SYSLIB: analyzers and generators in the SDK. TAMP: Tamp.Analyzers.
    private static readonly Regex CompilerId = new(@"^(CS|CA|IDE|SYSLIB|TAMP)\d{1,6}$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    // The compiler's own ids whose message quotes an exception from an analyzer or generator that is not its own.
    private static readonly HashSet<string> QuotesOthers = new(StringComparer.Ordinal) { "CS8032", "CS8784", "CS8785" };

    // Narrow, so that a value that happens to stand where an id belongs is not taken for one.
    private static readonly Regex Id = new(@"^[A-Z]{2,10}\d{1,6}$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    private static readonly Regex ErrorLine = new(@"^(?<where>.*?)(?<![\w.])error\s+(?<id>[^\s:]+)\s*:",
        RegexOptions.Multiline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));

    private static readonly Regex Where = new(@"^\s*(?:\d+>)?(?<file>.+?)(?:\((?<line>\d+)[^)]*\))?\s*:\s*$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    /// <summary>A message in the compiler's log: its text, or <see cref="Withheld"/>.</summary>
    /// <param name="id">The id, which has to be one of the toolchain's.</param>
    /// <param name="text">The message.</param>
    /// <param name="inSource">
    /// It is about an ordinary source file. A message about a generated file quotes what was generated, and one about no
    /// file quotes a property of the project; both can come from the environment.
    /// </param>
    public static string CompilerText(string id, string text, bool inSource) =>
        inSource && CompilerId.IsMatch(id) && !QuotesOthers.Contains(id) ? text : Withheld;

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

    /// <summary>
    /// What can be said of a failure: a fixed explanation of a well-known id, or that the text is withheld. For one of
    /// NuGet's, once for every package its log names.
    /// </summary>
    public static IReadOnlyList<string> Explain(BuildFailure failure, IReadOnlyList<NuGetMessage> nuget)
    {
        var fixedText = failure.Id is null ? Withheld
            : Explanations.TryGetValue(failure.Id, out var known) ? known
            : failure.Id.StartsWith("NU", StringComparison.Ordinal) ? "NuGet could not restore the packages. Run `dotnet restore` on the build project to see why."
            : Withheld;
        var recorded = nuget.Where(m => m.Code == failure.Id)
            .Select(m => string.Join(", ", new[] { m.Level, m.Package is null ? "" : "package " + m.Package }.Where(p => p.Length > 0)))
            .Select(about => about.Length > 0 ? $"{about}: {fixedText}" : fixedText).Distinct(StringComparer.Ordinal).ToList();
        return recorded.Count > 0 ? recorded : [fixedText];
    }

    private static readonly Dictionary<string, string> Explanations = new(StringComparer.Ordinal)
    {
        ["MSB1009"] = "the project file does not exist.",
        ["MSB3073"] = "a command the build runs failed. The command and its output are not shown. Run `dotnet build` on the build project to see them.",
        ["MSB3202"] = "a project it references was not found.",
        ["MSB4018"] = "a build task failed with an exception. Run `dotnet build` on the build project to see it.",
        ["MSB4019"] = "a file the project imports was not found.",
        ["MSB4025"] = "a project file could not be loaded: it is not valid XML.",
        ["MSB4036"] = "a task the build uses was not found.",
        ["MSB4057"] = "a target the build asks for does not exist in the project.",
        ["MSB4236"] = "the SDK the project names was not found.",
        ["NETSDK1004"] = "the packages are not restored.",
        ["NETSDK1005"] = "the packages were restored for another target framework.",
        ["NETSDK1045"] = "the .NET SDK in use does not support the project's target framework. Install a newer SDK, or change global.json or the target framework.",
        ["NU1004"] = "packages.lock.json does not match the project, and the restore runs in locked mode. If the packages of the project were changed, as the migration does, run `dotnet restore --force-evaluate` on it and commit the lock file.",
        ["NU1008"] = "versions are managed centrally (Directory.Packages.props), and a PackageReference has a Version of its own.",
        ["NU1010"] = "versions are managed centrally, and a PackageReference has no PackageVersion in Directory.Packages.props.",
        ["NU1013"] = "versions are managed centrally, and the repository doesn't allow the VersionOverride a PackageReference has.",
        ["NU1015"] = "a PackageReference has no version.",
        ["NU1100"] = "a package could not be resolved for the project's target framework.",
        ["NU1101"] = "the package is in none of the configured package sources. Check its id, and the sources in nuget.config.",
        ["NU1102"] = "the package exists, but no version in the configured package sources satisfies the version asked for.",
        ["NU1103"] = "only prerelease versions of the package satisfy the version asked for.",
        ["NU1105"] = "a referenced project could not be read.",
        ["NU1107"] = "two packages need versions of the same package that exclude each other.",
        ["NU1108"] = "the package depends on itself, possibly through a project of the same name.",
        ["NU1109"] = "versions are managed centrally for transitive packages too, and a package needs a higher version than the PackageVersion there is. Raise that PackageVersion, or set CentralPackageTransitivePinningEnabled to false in the build project.",
        ["NU1201"] = "a referenced project does not support the project's target framework.",
        ["NU1202"] = "the package does not support the project's target framework.",
        ["NU1301"] = "a package source could not be read: it is unreachable, does not exist, or refused the credentials. Its address is not shown.",
        ["NU1302"] = "a package source uses http, which NuGet refuses unless it is allowed in nuget.config.",
        ["NU1403"] = "a downloaded package does not match its hash in packages.lock.json.",
        ["NU1506"] = "versions are managed centrally, and a package has more than one PackageVersion.",
        ["NU1507"] = "versions are managed centrally and there is more than one package source without a source mapping.",
        ["NU1603"] = "the version asked for was not found, and another one was used.",
        ["NU1605"] = "a package is downgraded: something needs a higher version of it than the project asks for.",
        ["NU1608"] = "a package is outside the version range that another package allows.",
        ["NU1900"] = "the list of known vulnerabilities could not be read from a package source.",
        ["NU1901"] = "the package has a known vulnerability of low severity.",
        ["NU1902"] = "the package has a known vulnerability of moderate severity.",
        ["NU1903"] = "the package has a known vulnerability of high severity.",
        ["NU1904"] = "the package has a known vulnerability of critical severity.",
    };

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
