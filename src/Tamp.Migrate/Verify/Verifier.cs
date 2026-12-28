using Tamp.Migrate.Mapping;
using Tamp.Migrate.Rewriting;

namespace Tamp.Migrate.Verify;

/// <summary>
/// <c>--verify</c>: compile the migrated build project and say, for every compiler error, which
/// <c>TAMP-MIGRATE</c> marker accounts for it. The count of errors with no marker behind them is the
/// migration's contract metric ("flagged, never guessed"). A build that compiles is then started with <c>--list</c>:
/// one can compile, carry no marker and still fail on every run (tamp-build/tamp#281). Then with <c>--plan</c>, because one can
/// list its targets and still stop before any of them (#381).
/// </summary>
internal static class Verifier
{
    // The order `tamp` itself looks for a build project in (Tamp.Cli's BuildProjectLocator).
    private static readonly string[] ConventionalNames = ["Build.csproj", "_build.csproj", "build.csproj"];

    /// <param name="root">The repository root (absolute).</param>
    /// <param name="buildDirectory">The build project's directory, relative to the root.</param>
    /// <param name="sources">The build's C# files as they are on disk now; paths relative to the root.</param>
    /// <param name="compiler">Compiles the build project: <c>dotnet build</c>, or a stand-in under test.</param>
    /// <param name="mapping">For the names each rule is about: what a marker above a type or a target claims.</param>
    /// <param name="timeout">How long the compile and the start may take together.</param>
    public static VerifyReport Run(string root, string buildDirectory, IReadOnlyList<SourceFile> sources, IBuildCompiler compiler, MigrationMapping mapping, TimeSpan timeout)
    {
        var buildRoot = Path.Combine(root, buildDirectory);
        if (FindProject(buildRoot, out var problem) is not { } project)
            return VerifyReport.NotCompiled(buildDirectory, [problem]);

        var started = DateTime.UtcNow;
        var projectPath = Relative(root, project)!;
        var projectText = TextFile.Read(project);
        if (NukeReferences.InProject(projectText) is { } named) return StillNuke(projectPath, named);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var result = compiler.Compile(project, timeout);
        // The project doesn't say so itself: Directory.Build.props, a property, another project or package does.
        if (result.NukePackage is { } package) return StillNuke(projectPath, package);
        var notHashed = result.Inputs?.Where(i => !BuildInputs.Covers(root, buildDirectory, i) && !BuildInputs.Covers(root, buildDirectory, PhysicalPath.Of(i)))
            .Select(i => Shown(Relative(root, i))!).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(20).ToList();
        if (result.Succeeded)
            return VerifyReport.Compiled(projectPath, []).With(Start()) with { InputsNotHashed = notHashed };
        if (result.Errors.Count == 0)
        {
            var why = result.BuildErrors
                .Concat(result.Failures.SelectMany(f => SafeOutput.Explain(f, result.NuGetMessages)
                    .Select(text => $"{SafeOutput.ShownId(f.Id)}{(f.File is null ? "" : $" ({Shown(Relative(root, f.File))}{(f.Line > 0 ? $", line {f.Line}" : "")})")}: {text}")))
                .Distinct(StringComparer.Ordinal).ToList();
            return VerifyReport.NotCompiled(projectPath, why.Count > 0 ? why : ["The build failed without a compiler error."]);
        }

        var attributor = new ErrorAttributor(sources, new SourceFile(projectPath, projectText), RuleNames(mapping));
        var errors = result.Errors.Select(e => e with { File = Relative(root, e.File) });
        // Attributed by their text and place, and only then cut down to what can be repeated.
        var attributed = attributor.Attribute(errors).Select(e => e with
        {
            Id = SafeOutput.ShownId(e.Id),
            Message = SafeOutput.CompilerText(e.Id, e.Message, IsSource(root, e.File, started)),
            File = ShownIfThere(root, e.File),
        }).ToList();
        return VerifyReport.Compiled(projectPath, attributed, result.Complete, result.GeneratedSources, result.GeneratedSourcesIncluded) with { InputsNotHashed = notHashed };

        BuildStart Start()
        {
            var start = compiler.Start(root, project, timeout - clock.Elapsed);
            // It got no further than a tool that isn't here. Where the tool is, it stops at its solution.
            return start.HidesOthers && InjectedSolution.Problem(buildRoot, sources) is { } why
                ? new BuildStart { Outcome = StartOutcome.Failed, RunWith = "--plan", ExitCode = 1, Reason = BuildStarter.Safe(why, root, Environment.GetEnvironmentVariables()) }
                : start;
        }
    }

    private static VerifyReport StillNuke(string projectPath, string package) => VerifyReport.NotCompiled(projectPath,
    [
        $"{projectPath} still references {package} packages, and --verify never compiles a NUKE build. "
        + "Run the migration without --dry-run first; if it couldn't rewrite the reference (it may be in a props file or another project), convert it by hand.",
    ]);

    /// <summary>
    /// The names each rule is about, by rule id: what it matches (<c>match.names</c>) and what the rewrite turns
    /// that into, since the markers are read in the migrated source. <c>OnlyWhenStatic</c> is <c>OnlyWhen</c>
    /// there; <c>ProceedAfterFailure()</c> is <c>FailureMode(..)</c>; a member that was NUKE's
    /// <c>Configuration : Enumeration</c> is typed <c>Configuration</c>.
    /// </summary>
    internal static Func<string, RuleScope> RuleNames(MigrationMapping mapping)
    {
        var wrapper = mapping.Rules.FirstOrDefault(r => r is { MatchKind: "own_attribute", Extensions.Count: > 0 });
        var settings = wrapper is null ? null : wrapper.Members.Concat(wrapper.Extensions).ToHashSet(StringComparer.Ordinal);
        var claims = MarkerClaims.For(mapping);
        var names = mapping.Rules.ToDictionary(r => r.Id, r =>
        {
            var set = new HashSet<string>(r.Names, StringComparer.Ordinal);
            if (Renamed(r) is { } to) set.Add(to);
            if (r.Handler == "configuration-class") set.Add("Configuration");
            if (r.MatchKind == "outside_file") set.UnionWith(mapping.NamesOfNuke);
            if (r.MatchKind == "own_attribute") return new RuleScope([], NamesOnly: true) { Inherited = r.Members, Extensions = r.Extensions.Count > 0 ? r.Extensions : null, Bases = r.Names.Select(n => n[(n.LastIndexOf('.') + 1)..]).ToHashSet(StringComparer.Ordinal), ConvertsTo = r.ConvertsTo };
            if (r.MatchKind == "secret_use") return new RuleScope([], NamesOnly: true) { Secrets = true };
            if (r.MatchKind == "package_name") return new RuleScope([], NamesOnly: true);
            if (r.MatchKind == "ambiguous_type") return new RuleScope([], NamesOnly: true) { Ambiguous = true };
            if (r.MatchKind == "tool_call") return new RuleScope([], NamesOnly: true) { ToolCalls = true };
            return new RuleScope(set, NamesOnly: r.MatchKind is "nuke_name" or "nuke_tool" or "build_member") { Claims = claims(r.Id), OnSettings = r.MatchKind == "nuke_name" ? settings : null };
        }, StringComparer.Ordinal);
        return id => names.GetValueOrDefault(id) ?? RuleScope.None with { Claims = claims(id) };
    }

    /// <summary>The name that a rule's rewrite puts in place of the one it matches; null when there is none.</summary>
    internal static string? Renamed(MappingRule rule) => rule.RewriteTo is not { } to ? null
        : rule.RewriteKind == "rename" ? to
        : TemplateCall.Match(to) is { Success: true } call ? call.Groups["name"].Value : null;

    // "{receiver}.FailureMode(FailureMode.Continue)" -> FailureMode
    private static readonly System.Text.RegularExpressions.Regex TemplateCall = new(
        @"^\{receiver\}\.(?<name>\w+)\(", System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    /// <returns>The build project in <paramref name="buildRoot"/>, or null and why there isn't exactly one to pick.</returns>
    internal static string? FindProject(string buildRoot, out string problem)
    {
        problem = "";
        var projects = Directory.Exists(buildRoot) ? Directory.GetFiles(buildRoot, "*.csproj", SearchOption.TopDirectoryOnly) : [];
        foreach (var name in ConventionalNames)
            if (projects.FirstOrDefault(p => Path.GetFileName(p) == name) is { } conventional) return conventional;
        if (projects.Length == 1) return projects[0];
        problem = projects.Length == 0
            ? $"There is no build project (*.csproj) in {buildRoot}, so there is nothing to compile."
            : $"{buildRoot} has {projects.Length} projects and none is named Build.csproj or _build.csproj, so it isn't clear which one is the build.";
        return null;
    }

    // Under the root: relative, with forward slashes (the report's convention). Generated code: as given. A file outside
    // the repository: only that. The root is a physical path (Program resolves it), and so is what the compiler reports;
    // a file the build itself reaches through a link is resolved before it is given up on.
    internal static string? Relative(string root, string? path)
    {
        if (path is null || !Path.IsPathRooted(path)) return path;
        foreach (var candidate in new[] { path, PhysicalPath.Of(path) })
        {
            var relative = Path.GetRelativePath(root, candidate);
            if (!relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative)) return relative.Replace('\\', '/');
        }
        return VerifyReport.Outside;
    }

    // What a build writes to bin/ or obj/ can be named after anything: such a path is cut off there. So is the name a
    // generator gave its file.
    internal static string? Shown(string? file)
    {
        if (file is null) return null;
        if (file.StartsWith(DotnetBuildCompiler.GeneratedPrefix, StringComparison.Ordinal)) return DotnetBuildCompiler.GeneratedPrefix + "…";
        var parts = file.Split('/');
        var output = Array.FindIndex(parts, BuildInputs.IsOutputName);
        return output >= 0 && output < parts.Length - 1 ? string.Join('/', parts[..(output + 1)]) + "/…" : file;
    }

    // A path no file is at can be anything (CS2001).
    private static string? ShownIfThere(string root, string? file) =>
        file is null || file == VerifyReport.Outside || file.StartsWith(DotnetBuildCompiler.GeneratedPrefix, StringComparison.Ordinal) || File.Exists(Path.Combine(root, file)) ? Shown(file) : "(file not found)";

    // A file of the repository that was there before this compile and is not in an output folder.
    private static bool IsSource(string root, string? file, DateTime started) =>
        file is not null && file == Shown(file) && file != VerifyReport.Outside && Path.Combine(root, file) is var full
        && File.Exists(full) && File.GetLastWriteTimeUtc(full) <= started;
}
