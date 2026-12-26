using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tamp.Migrate.Mapping;
using Tamp.Migrate.Report;
using Tamp.Migrate.Verify;

namespace Tamp.Migrate.Rewriting;

/// <summary>A source file of the build: a path (relative to the repository root) and its text.</summary>
public sealed record SourceFile(string Path, string Text);

/// <summary>Knobs for a migration run.</summary>
/// <param name="PackageMajor">Major for <c>{N}</c>-versioned wrappers (<c>Tamp.NetCli.V{N}</c>); default: the newest the mapping lists.</param>
/// <param name="TampVersion">Version for the Tamp package references; default: this tool's own (one release train).</param>
/// <param name="BuildDirectory">The NUKE build project's directory, relative to the repository root.</param>
public sealed record MigrationOptions(int? PackageMajor = null, string? TampVersion = null, string BuildDirectory = "build");

/// <summary>The rewritten files (same order as the input), the other files the migration writes, and the coverage report.</summary>
public sealed record MigrationResult(IReadOnlyList<SourceFile> Files, IReadOnlyList<GeneratedFile> Generated, MigrationReport Report)
{
    /// <summary>Build files the migration leaves empty (e.g. the template <c>Configuration.cs</c>): delete them.</summary>
    public IReadOnlyList<string> Deleted { get; init; } = [];

    /// <summary>
    /// Things to say outside the report's markers: what the run could not vouch for (an unmarked <c>using Nuke.*</c>
    /// left in a file, which is also a site), and NUKE's own scripts still beside a finished build (which is not).
    /// </summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>The build named Tamp and nothing of NUKE's before this run: an earlier one migrated it.</summary>
    public bool AlreadyMigrated { get; init; }
}

/// <summary>
/// The <c>tamp migrate nuke</c> rewriter (ADR 0021, Phase 2). Syntactic only: it parses the NUKE build with
/// no restore and no compilation, applies the <c>auto</c>-tier rows of <see cref="MigrationMapping"/>, leaves
/// a <c>// TAMP-MIGRATE(&lt;id&gt;): …</c> marker at every other recognised site, and reports each site.
/// Running it on its own output changes nothing.
/// </summary>
public sealed class NukeMigrator
{
    /// <summary>The marker prefix every site the rewriter won't finish carries.</summary>
    public const string MarkerPrefix = "TAMP-MIGRATE";

    /// <summary>The id of the marker, in the build project, for a C# file that is outside the build directory.</summary>
    internal const string OutsideRule = "boilerplate.outside-file";

    // `dotnet build` and `dotnet run` compile the Debug configuration, which defines these: of an #if on one of them, the
    // branch that is read is the one that is compiled.
    internal static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Latest, preprocessorSymbols: ["DEBUG", "TRACE"]);

    private readonly MigrationMapping _mapping;
    private readonly MigrationOptions _options;

    /// <summary>
    /// Whether a link leads a path out of the build directory (or, for a file beside it, out of the repository). Such a file is
    /// read and never written, as a file above the build directory is. Null: there are no links.
    /// </summary>
    internal Func<string, bool>? LinkedOut { get; init; }

    /// <summary>
    /// What can mark a root directory, in the build's folder and in every one above it, by its path from the root of the
    /// migration. Null to take it from the repository's files.
    /// </summary>
    internal IReadOnlyList<string>? RootMarks { get; init; }

    /// <summary>The links in the build directory that lead nowhere: what they gave the build was not among the files.</summary>
    internal IReadOnlyList<string> LeadNowhere { get; init; } = [];

    /// <summary>Asks MSBuild what the build project compiles, for the recorded graph. Without it the graph has a gap that says so.</summary>
    internal Func<ProjectEvaluation>? Evaluate { get; init; }

    public NukeMigrator(MigrationMapping mapping, MigrationOptions? options = null)
    {
        _mapping = mapping;
        _options = options ?? new MigrationOptions();
        var unsupported = mapping.Rules.Where(r => !IsSupported(r)).Select(r => r.Id).ToList();
        if (unsupported.Count > 0)
            throw new NotSupportedException(
                "mapping.yaml has rules this version of Tamp.Migrate can't apply: " + string.Join(", ", unsupported));
    }

    /// <summary>
    /// Which (match, rewrite) shapes the engine implements. A row added to mapping.yaml in one of these
    /// shapes takes effect with no code change; anything else fails here rather than being skipped.
    /// </summary>
    internal static bool IsSupported(MappingRule r) => (r.MatchKind, r.RewriteKind, r.Handler) switch
    {
        ("base_type", "rename" or "keep", _) => true,
        ("base_type", "handler", "configuration-class" or "component-bodies" or "component-contracts") => true,
        ("attribute", null or "keep" or "rename", _) => true,
        ("attribute", "handler", "secret-field" or "from-path" or "parameter-name" or "parameter-switch" or "parameter-unbound" or "parameter-type" or "parameters-file" or "generated-projects") => true,
        ("invocation", null or "keep" or "rename" or "template", _) => true,
        ("invocation", "handler", "executes-order" or "produces-outside-root") => true,
        ("generic_invocation", null, _) => true,
        ("generic_invocation", "handler", "component-target") => true,
        ("identifier", null or "keep" or "rename", _) => true,
        ("type", null or "keep" or "rename", _) => true,
        ("type_constraint", null or "remove", _) => true,
        ("member", null or "keep" or "rename", _) => true,
        ("member", "handler", "redeclared-target") => true,
        ("component_member", null, _) => true,
        ("component_member", "handler", "component-target-override") => true,
        ("member_access", null or "keep" or "rename", _) => true,
        ("using", "handler", "usings" or "components-namespace") => true,
        ("entrypoint", "handler", "entrypoint-default") => true,
        ("field_invocation", null or "template", _) => true,
        ("file", null or "handler", _) => true,
        ("parameters_key", null, _) => r.Keys.Count > 0,
        ("root_directory", null, _) => true,
        ("own_attribute", "handler", "own-attribute") => r.MarkerAtUse is not null,
        ("own_attribute" or "secret_use", null, _) => r.MarkerAtUse is not null,
        ("package_name" or "package_logger", null, _) => r.Package is not null,
        ("ambiguous_type" or "tool_call" or "build_member" or "nuke_name" or "nuke_tool" or "inactive_code" or "outside_file", null, _) => true,
        _ => false,
    };

    /// <param name="files">The build's C# files.</param>
    /// <param name="repositoryFiles">Repository-relative paths, for the <c>file</c> rules (build project, bootstrap scripts).</param>
    /// <param name="readFile">Reads a repository-relative file the <c>file</c> rules rewrite; null when it doesn't exist.</param>
    public MigrationResult Migrate(IReadOnlyList<SourceFile> files, IEnumerable<string>? repositoryFiles = null, Func<string, string?>? readFile = null)
    {
        var sites = new List<MigrationSite>();
        var trees = files.Select(f => CSharpSyntaxTree.ParseText(f.Text, ParseOptions, f.Path)).ToList();
        var projects = ProjectFiles(repositoryFiles, readFile);
        var unread = new List<UnreadFile>();
        var usingsFiles = ProjectUsings.Files(_options.BuildDirectory, repositoryFiles, readFile, unread, LinkedOut);
        var outside = trees.Where((_, i) => LinkedOut?.Invoke(files[i].Path) == true).ToHashSet();
        var references = ProjectUsings.References(usingsFiles);
        var build = BuildIndex.Create(_mapping, trees, ProjectUsings.Read(usingsFiles), outside, NukeMajor(projects), references);
        if (build.OwnAttributes.Inline(_mapping, trees) is { } written) // no file outside is among what changed
        {
            trees = written.Trees;
            build = BuildIndex.Create(_mapping, trees, ProjectUsings.Read(usingsFiles), outside, NukeMajor(projects), references);
            build.WrittenOut = written.Classes;
        }
        var parametersFiles = ParametersFiles(repositoryFiles, readFile);
        var roots = RootFolders.Find(RootMarks ?? repositoryFiles ?? [], _options.BuildDirectory);
        var given = GivenRoot.Find(repositoryFiles ?? [], readFile, _options.BuildDirectory);
        build.ParametersFiles = parametersFiles.Select(f => (f.Path, ParametersIn(f.Text, withValue: true), ParametersIn(f.Text, withValue: false))).ToList();
        build.Solution = SolutionFile.Read(parametersFiles, path => readFile?.Invoke(path) is not null, roots, given.Count > 0);
        var outsideSites = outside.ToDictionary(t => t, _ => new List<MigrationSite>());
        var migrations = trees.Select((t, i) => new FileMigration(_mapping, _options, files[i].Path, t, build, outsideSites.GetValueOrDefault(t) ?? sites)).ToList();

        foreach (var m in migrations) m.Analyse();
        EntryPoint(migrations, build);
        UnsetLogger(migrations, build);
        OtherRoot(migrations, build, roots, given);
        if (_mapping.Rules.FirstOrDefault(r => r.MatchKind == "root_directory") is { } rooted && !build.Migrated)
            sites.AddRange(given.Select(g => new MigrationSite(g.File, g.Line, rooted.Id, Outcome.Assisted, $"{g.Text}. {GivenRoot.InTamp}")));

        var output = new List<SourceFile>();
        var deleted = new List<string>();
        var changed = new List<string>();
        var warnings = new List<string>();
        var carried = new List<CarriedMarker>();
        var left = new List<OutsideFile>();
        for (var i = 0; i < files.Count; i++)
        {
            var text = migrations[i].Apply();
            if (outsideSites.TryGetValue(trees[i], out var own))
            {
                if (text != files[i].Text)
                {
                    left.Add(new OutsideFile(files[i].Path, migrations[i].Lines.ToList()));
                    output.Add(files[i]);
                    continue;
                }
                sites.AddRange(own); // nothing in it to convert
            }
            if (migrations[i].EmptiedByMigration) deleted.Add(files[i].Path);
            else carried.AddRange(migrations[i].CarriedMarkers);
            if (text != files[i].Text) changed.Add(files[i].Path);
            output.Add(new SourceFile(files[i].Path, text));
            UnmarkedUsings(files[i].Path, text, sites, warnings);
            if (!build.Migrated) InactiveCode(files[i].Path, trees[i], sites, warnings);
        }

        var generated = new List<GeneratedFile>();
        if (repositoryFiles is not null)
        {
            var scaffolder = new BuildScaffolder(_mapping, _options, repositoryFiles.Select(f => f.Replace('\\', '/')).ToList(), readFile ?? (_ => null), LinkedOut, left, UnclaimedKeys(build), StillToMove(build));
            // Finished in code: a migrated build with no marker left, whether found again or carried over.
            var usings = new ProjectUsings(_mapping, _options, build, build.BodiesNeeded ? migrations[0].BodiesNamespace : null,
                serilog: !build.Migrated && !references.Has("Serilog"));
            scaffolder.Run(migrations.SelectMany(m => m.Packages).ToHashSet(StringComparer.Ordinal), usings, usingsFiles,
                finished: build.Migrated && carried.Count == 0 && left.Count == 0 && !sites.Any(s => s.Marker is not null));
            warnings.AddRange(scaffolder.Warnings);
            generated = scaffolder.Generated;
            sites.AddRange(scaffolder.Sites);
            sites.AddRange(left.Where(f => !scaffolder.OutsideMarked.Contains(f.Path)).Select(f => new MigrationSite(f.Path, f.Lines.FirstOrDefault(), OutsideRule, Outcome.Manual, scaffolder.OutsideText(f))));
            Unread(unread.Where(f => f.Malformed || !build.Migrated), usingsFiles, sites, warnings);
        }

        warnings.AddRange(left.Select(f => $"{f.Path} is reached through a link and is outside the build directory, so it was not changed. It has code of NUKE's ({f.Where}): convert it by hand."));

        foreach (var link in LeadNowhere)
        {
            var text = $"{link} is a link that leads nowhere, so what the build has through it was not looked at. "
                + (build.Migrated ? "Restore what it leads to, or remove the link." : "If that is code of the build, restore it and run the migration again on the build as it was. Otherwise remove the link.");
            warnings.Add(text);
            if (!build.Migrated) sites.Add(new MigrationSite(link, 0, OutsideRule, Outcome.Manual, text));
        }

        var ordered = sites.OrderBy(s => s.File, StringComparer.Ordinal).ThenBy(s => s.Line).ThenBy(s => s.RuleId, StringComparer.Ordinal).ToList();
        return new MigrationResult(output, generated, new MigrationReport
        {
            MappingVersion = _mapping.Version,
            Files = files.Select(f => f.Path).ToList(),
            ChangedFiles = changed.Concat(generated.Select(g => g.Path)).ToList(),
            Sites = ordered,
            CarriedMarkers = carried.OrderBy(c => c.File, StringComparer.Ordinal).ThenBy(c => c.Line).ThenBy(c => c.RuleId, StringComparer.Ordinal).ToList(),
            OtherChangedFiles = generated.Where(g => g.Change is not null).Select(g => new OtherChange(g.Path, g.Change!)).ToList(),
            // What is still NUKE's of a migrated build is somebody else's file: not the graph the build had.
            NukeGraph = build.Migrated && outside.Count > 0 ? null : TargetGraphExtractor.Extract(build.Declarations, projects, ParametersFiles(repositoryFiles, readFile), Evaluate),
        }) { Deleted = deleted, Warnings = warnings, AlreadyMigrated = build.Migrated };
    }

    // The major of NUKE's packages, where the project files agree on one: from 8 to 10, the ones the mapping was made from.
    private static int? NukeMajor(List<(string Path, string Text)> projects)
    {
        var majors = projects.Select(p => ProjectUsings.Load(p.Text)?.Root).OfType<System.Xml.Linq.XElement>().SelectMany(r => r.Descendants())
            .Where(e => e.Name.LocalName is "PackageReference" or "PackageVersion" && (e.Attribute("Include") ?? e.Attribute("Update"))?.Value.Trim() is { } id
                && (id.Equals("Nuke.Common", StringComparison.OrdinalIgnoreCase) || id.Equals("Nuke.Components", StringComparison.OrdinalIgnoreCase)))
            .SelectMany(e => new[] { "Version", "VersionOverride" }.Select(n => e.Attribute(n)?.Value ?? e.Element(e.Name.Namespace + n)?.Value).OfType<string>())
            .Select(v => int.TryParse(v.Trim(' ', '[', '(').Split('.')[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var major) ? major : (int?)null).Distinct().ToList();
        return majors is [{ } only] ? Math.Clamp(only, 8, 10) : null;
    }

    // A project file, or an import, whose <Using> items the migration never saw.
    private void Unread(IEnumerable<UnreadFile> unread, List<UsingsFile> usingsFiles, List<MigrationSite> sites, List<string> warnings)
    {
        foreach (var file in unread)
        {
            var text = file.Malformed ? $"{file.Path} was skipped: {file.Why}. Nothing in it was converted. Correct it and run the migration again on the build as it was, or convert it by hand."
                : $"{file.Path}: {file.Why}. If that file has <Using> items of NUKE's namespaces, or references NUKE's packages, convert it by hand.";
            warnings.Add(text);
            // The build project's own row says that it couldn't be parsed.
            if (file.Malformed && usingsFiles.Exists(f => f.Path == file.Path && f.From == UsingsFrom.Project)) continue;
            sites.Add(new MigrationSite(file.Path, 0, _mapping.Rules.FirstOrDefault(r => r.Handler == "usings")?.Id ?? "boilerplate.usings", Outcome.Manual, text));
        }
    }

    // Where NUKE reads parameter values from, the targets to run among them.
    private static List<(string Path, string Text)> ParametersFiles(IEnumerable<string>? repositoryFiles, Func<string, string?>? readFile) =>
        (repositoryFiles ?? []).Select(f => f.Replace('\\', '/')).Where(f => f.StartsWith(".nuke/parameters.", StringComparison.Ordinal) && f.EndsWith(".json", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).Select(f => (Path: f, Text: readFile?.Invoke(f))).Where(f => f.Text is not null).Select(f => (f.Path, f.Text!)).ToList();

    // The names in NUKE's parameters files that no member of the source has, each with the files that have it.
    private static List<(string Key, List<string> Files)> UnclaimedKeys(BuildIndex build) =>
        build.ParametersFiles.SelectMany(f => f.Names.Select(n => (Name: n, f.Path))).Where(k => !build.ParameterKeys.Contains(k.Name))
            .GroupBy(k => k.Name, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => (g.Key, g.Select(k => k.Path).ToList())).ToList();

    // The files without the solution, when the source names it itself.
    private static List<(string Path, HashSet<string> Names)> StillToMove(BuildIndex build) => build.Solution is { Written: true, Left: false }
        ? build.ParametersFiles.Select(f => (f.Path, f.Names.Where(n => n != SolutionFile.Key).ToHashSet(StringComparer.Ordinal))).ToList() : build.ParametersFiles.Select(f => (f.Path, f.Names)).ToList();

    // The names that such a file has a value for, or null. What the values are is nobody's business here: a secret's is among them.
    private static HashSet<string> ParametersIn(string text, bool withValue)
    {
        using var document = ParametersJson.Parse(text);
        return document is null ? [] : document.RootElement.EnumerateObject()
            .Where(p => (p.Value.ValueKind != System.Text.Json.JsonValueKind.Null) == withValue && !p.Name.StartsWith('$')).Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
    }

    // The build project, and what MSBuild adds to it from its directory up to the root.
    private List<(string Path, string Text)> ProjectFiles(IEnumerable<string>? repositoryFiles, Func<string, string?>? readFile)
    {
        if (readFile is null) return [];
        var build = _options.BuildDirectory.Trim('/');
        var paths = (repositoryFiles ?? []).Select(f => f.Replace('\\', '/'))
            .Where(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) && f[..Math.Max(0, f.LastIndexOf('/'))] == build).ToList();
        for (var at = build; ; at = at[..Math.Max(0, at.LastIndexOf('/'))])
        {
            foreach (var name in new[] { "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props" })
                paths.Add(at.Length == 0 ? name : $"{at}/{name}");
            if (at.Length == 0) break;
        }
        return paths.Distinct(StringComparer.Ordinal).Select(p => (Path: p, Text: readFile(p))).Where(f => f.Text is not null).Select(f => (f.Path, f.Text!)).ToList();
    }

    // The guard behind #211: every `using Nuke.*` the migration leaves must carry a marker. One that doesn't
    // was never read by the usings rewrite, and then what depends on it (the tool calls, `using Tamp;`, the
    // package references) may not have been converted either, with the run still reporting success. Reads the
    // text that will be written, wherever its usings sit, rather than trusting the rewrite's own bookkeeping.
    private void UnmarkedUsings(string path, string text, List<MigrationSite> sites, List<string> warnings)
    {
        var rule = _mapping.Rules.FirstOrDefault(r => r.MatchKind == "using" && r.Handler == "usings");
        var ns = rule?.Namespace ?? "Nuke";
        foreach (var u in CSharpSyntaxTree.ParseText(text, ParseOptions, path).GetRoot().DescendantNodes().OfType<UsingDirectiveSyntax>())
        {
            var name = Syntax.WithoutGlobal(u.Name?.ToString() ?? "");
            if (name != ns && !name.StartsWith(ns + ".", StringComparison.Ordinal)) continue;
            if (u.GetLeadingTrivia().ToFullString().Contains(MarkerPrefix + "(", StringComparison.Ordinal)) continue;

            var line = u.GetLocation().GetLineSpan().StartLinePosition.Line + 1; // in the migrated file
            sites.Add(new MigrationSite(path, line, rule?.Id ?? "boilerplate.usings", Outcome.Unmapped,
                $"`{u.ToString().Trim()}` was left in place with no marker: the usings rewrite did not read it. What this file uses from it may be unconverted and unmarked; check the file by hand, then remove the using."));
            warnings.Add($"{path}:{line}: `{u.ToString().Trim()}` was left in place with no {MarkerPrefix} marker; what this file uses from it may be unconverted and unmarked.");
        }
    }

    // The parser drops the code of a branch that isn't compiled: it is neither converted nor marked. Said for each such
    // branch that has a name in it the mapping knows, while the build is still NUKE's.
    private void InactiveCode(string path, SyntaxTree tree, List<MigrationSite> sites, List<string> warnings)
    {
        var known = _mapping.Rules.SelectMany(r => r.Names).Append("Execute").ToHashSet(StringComparer.Ordinal);
        var rule = _mapping.Rules.FirstOrDefault(r => r.MatchKind == "inactive_code");
        foreach (var trivia in tree.GetRoot().DescendantTrivia().Where(t => t.IsKind(SyntaxKind.DisabledTextTrivia)))
        {
            var names = SyntaxFactory.ParseTokens(trivia.ToString()).Where(t => t.IsKind(SyntaxKind.IdentifierToken)).Select(t => t.ValueText);
            if (!names.Any(n => n == "Nuke" || known.Contains(n) || _mapping.Tools.Any(t => n == t.NukeClass || t.Verbs.ContainsKey(n)))) continue;
            var line = trivia.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            if (rule is not null) sites.Add(new MigrationSite(path, line, rule.Id, Outcome.Manual, rule.Marker));
            warnings.Add($"{path}:{line}: this #if branch isn't active, so what it has of NUKE's was neither converted nor marked. Migrate it by hand.");
        }
    }

    // A build with a reference to Serilog of its own compiles as it is. But NUKE set `Log.Logger`; where nothing in the build does,
    // what it logs goes nowhere. One marker for the build, on its class.
    private void UnsetLogger(List<FileMigration> migrations, BuildIndex build)
    {
        if (build.Migrated) return;
        foreach (var rule in _mapping.Rules.Where(r => r.MatchKind == "package_logger" && build.References.Has(r.Package!)))
        {
            var (logger, sink) = (rule.Names[0], "Serilog.Sinks.Console");
            if (_mapping.Rules.FirstOrDefault(r => r.MatchKind == "package_name" && r.Package == rule.Package) is not { } names
                || !migrations.Exists(m => m.UsesLogger(names, logger)) || migrations.Exists(m => m.SetsLogger(names, logger))) continue;
            var classes = Classes(migrations, build);
            var at = BuildClasses(classes, build).Concat(classes.OrderByDescending(c => HasMain(c.Class))).FirstOrDefault();
            at.File?.Mark(at.Class, rule, Outcome.Assisted, rule.Marker + (build.References.Packages.Contains(sink) ? "" : $" WriteTo.Console is in the package {sink}: reference that too."));
        }
    }

    private static List<(FileMigration File, ClassDeclarationSyntax Class)> Classes(List<FileMigration> migrations, BuildIndex build) =>
        migrations.Where(m => !build.Outside.Contains(m.Tree)).SelectMany(m => m.Tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>(), (m, cls) => (File: m, Class: cls)).ToList();

    private static bool HasMain(ClassDeclarationSyntax cls) => cls.Members.OfType<MethodDeclarationSyntax>().Any(m => m.Identifier.Text == "Main" && m.Modifiers.Any(SyntaxKind.StaticKeyword));

    // The one that is run comes first.
    private static IEnumerable<(FileMigration File, ClassDeclarationSyntax Class)> BuildClasses(List<(FileMigration File, ClassDeclarationSyntax Class)> classes, BuildIndex build) =>
        classes.Where(c => build.IsBuildClass(c.Class.Identifier.Text)).OrderByDescending(c => HasMain(c.Class)).ThenByDescending(c => c.Class.BaseList is not null);

    // `RootDirectory` compiles and runs, and is another folder: said once, for the whole build.
    private void OtherRoot(List<FileMigration> migrations, BuildIndex build, RootFolders roots, IReadOnlyList<GivenRoot> given)
    {
        if (build.Migrated || (!roots.Differ && given.Count == 0) || _mapping.Rules.FirstOrDefault(r => r.MatchKind == "root_directory") is not { } rule) return;
        var at = BuildClasses(Classes(migrations, build), build).FirstOrDefault();
        at.File?.Mark(at.Class, rule, Outcome.Assisted, (roots.Differ ? $"{rule.Marker} {roots.Text()}{(given.Count == 0 ? "" : " ")}" : "") + (given.Count == 0 ? "" : GivenRoot.Said(given, roots)));
    }

    // `Main() => Execute<Build>(x => x.Compile)` -> `Main(string[] args) => Execute<Build>(args)` plus
    // `.Default()` on Compile, which may live in another (partial) file. What else Main does stays as it is.
    private void EntryPoint(List<FileMigration> migrations, BuildIndex build)
    {
        var rule = _mapping.Rules.FirstOrDefault(r => r.MatchKind == "entrypoint");
        if (rule is null) return;
        var given = new HashSet<ExpressionSyntax>();
        foreach (var m in migrations.Where(m => !build.Migrated || !build.Outside.Contains(m.Tree)))
        {
            foreach (var entry in m.EntryPoints)
            {
                // Main's signature and the Execute call don't depend on finding the default target, and NUKE's
                // form doesn't compile against Tamp: always rewritten (#218). Only `.Default()` can be left over.
                foreach (var (call, _) in entry.Calls) m.Edit(call, n => WithArguments((InvocationExpressionSyntax)n, entry.Arguments));
                if (entry.AddParameter)
                    m.Edit(entry.Main, n => ((MethodDeclarationSyntax)n).WithParameterList(
                        SyntaxFactory.ParseParameterList($"(string[] {entry.Arguments})").WithTriviaFrom(((MethodDeclarationSyntax)n).ParameterList)));
                m.Site(entry.Main, rule, Outcome.Applied, null);

                if (DefaultProblem(entry, build, out var roots) is { } problem) m.Mark(entry.Main, rule, Outcome.Manual, problem);
                else foreach (var root in roots.Where(given.Add))
                    migrations.Single(x => x.Tree == root.SyntaxTree).Edit(root, n => AddDefault((ExpressionSyntax)n));
            }
        }
    }

    // Why the target NUKE runs by default can't be given `.Default()`; null when it can, or when NUKE had none. `roots` is
    // what to give it: one expression for each class that is run.
    private static string? DefaultProblem(EntryPointCalls entry, BuildIndex build, out List<ExpressionSyntax> roots)
    {
        roots = [];
        var defaults = entry.Calls[0].Defaults;
        if (entry.Calls.Any(c => !c.Defaults.Select(d => d.Lambda).SequenceEqual(defaults.Select(d => d.Lambda))))
            return $"Main calls Execute with different default targets ({string.Join(" / ", entry.Calls.Select(c => c.Defaults.Count == 0 ? "none" : string.Join(", ", c.Defaults.Select(d => d.Name ?? d.Lambda))))}); "
                + "Tamp has one, whichever call runs. Mark one target .Default(), and pass the other's name to Execute where it is meant: Execute<T>([\"<Target>\"]).";
        if (defaults.Count > 1)
            return $"NUKE named several default targets ({string.Join(", ", defaults.Select(d => d.Name ?? d.Lambda))}); Tamp has one. Mark one target .Default(), or add a target that DependsOn the others.";
        if (defaults is not [var (name, component, lambda, _)]) return null;
        if (name is null) return $"NUKE's default target was given as `{lambda}`, which the rewrite can't read as a target. Add .Default() to that target.";
        foreach (var built in entry.Calls.Select(c => Syntax.InvokedTypeArguments(c.Call)!.Arguments[0]))
        {
            var (declaration, problem) = DefaultTargets.Find(build, built, defaults[0]);
            if (declaration is null && problem is null)
                return component is null
                    ? $"Default target '{name}' wasn't found in the build; add .Default() to it."
                    : $"Default target '{name}' is inherited from the component {component}, so the build has no declaration to put .Default() on. Add a target marked .Default() that DependsOn(nameof({component}.{name})).";
            if (declaration is null) return $"Default target '{name}' could not be told: {problem}. Add .Default() to the declaration of it that {built} runs.";
            if (DefaultTargets.Root(declaration, out var already) is { } root)
            {
                if (!already && build.Outside.Contains(root.SyntaxTree)) return $"Default target '{name}' is declared in {root.SyntaxTree.FilePath}, which is outside the build directory and was not changed. Add .Default() to it there.";
                if (!already) roots.Add(root);
            }
            else if (!already)
            {
                return $"Default target '{name}' is declared on {(declaration.Parent as TypeDeclarationSyntax)?.Identifier.Text} in a form the rewrite doesn't add to (not `_ => _...`). Without .Default() a run that names no target fails: "
                    + "call .Default() on the definition there, on that declaration and not on one it overrides or hides.";
            }
        }
        return null;
    }

    private static SyntaxNode AddDefault(ExpressionSyntax root) =>
        SyntaxFactory.InvocationExpression(
                SyntaxFactory.MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression,
                    root.WithoutTrivia(), SyntaxFactory.IdentifierName("Default")))
            .WithTriviaFrom(root);

    // `Execute<T>(x => x.Target)` -> `Execute<T>(args)`; a comment among the arguments goes in front of the new one.
    private static InvocationExpressionSyntax WithArguments(InvocationExpressionSyntax call, string arguments)
    {
        var argument = SyntaxFactory.Argument(SyntaxFactory.IdentifierName(arguments)).WithLeadingTrivia(Syntax.InnerComments(call.ArgumentList));
        call = call.WithArgumentList(call.ArgumentList.WithArguments(SyntaxFactory.SingletonSeparatedList(argument))
            .WithOpenParenToken(SyntaxFactory.Token(SyntaxKind.OpenParenToken).WithLeadingTrivia(call.ArgumentList.GetLeadingTrivia()))
            .WithCloseParenToken(SyntaxFactory.Token(SyntaxKind.CloseParenToken).WithTrailingTrivia(call.ArgumentList.GetTrailingTrivia())));
        return call.Expression is MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: "NukeBuild" } nuke }
            ? call.ReplaceNode(nuke, SyntaxFactory.IdentifierName(nameof(TampBuild)).WithTriviaFrom(nuke))
            : call;
    }
}

/// <summary>A C# file of the build that is somewhere else, through a link, with code the migration would have converted on these lines.</summary>
internal sealed record OutsideFile(string Path, IReadOnlyList<int> Lines)
{
    /// <summary><c>line 3</c>, <c>lines 1, 3, 4 and 12 more</c>.</summary>
    public string Where => Lines.Count switch
    {
        0 => "its usings", // the file gets them another way
        1 => $"line {Lines[0]}",
        <= Shown => $"lines {string.Join(", ", Lines)}",
        _ => $"lines {string.Join(", ", Lines.Take(Shown))} and {Lines.Count - Shown} more",
    };

    private const int Shown = 10;
}

/// <summary>NUKE's <c>Execute&lt;T&gt;</c> calls in one <c>Main</c>, all of which can be given the command line.</summary>
/// <param name="Main">The method.</param>
/// <param name="Calls">The calls, each with the default targets it names.</param>
/// <param name="Arguments">Main's <c>string[]</c> parameter.</param>
/// <param name="AddParameter">Main has no parameter yet.</param>
internal sealed record EntryPointCalls(MethodDeclarationSyntax Main, List<(InvocationExpressionSyntax Call, List<DefaultTarget> Defaults)> Calls, string Arguments, bool AddParameter);

/// <summary>
/// One default target of NUKE's <c>Execute&lt;T&gt;(x =&gt; x.Target)</c>. <paramref name="Name"/> is null when the
/// lambda isn't a member of its parameter; <paramref name="Component"/> is <c>ICompile</c> in
/// <c>x =&gt; ((ICompile)x).Compile</c>, the interface an inherited target is reached through, and <paramref name="Cast"/> that type.
/// </summary>
internal sealed record DefaultTarget(string? Name, string? Component, string Lambda, TypeSyntax? Cast = null)
{
    public static DefaultTarget Read(LambdaExpressionSyntax lambda)
    {
        var parameter = lambda switch
        {
            SimpleLambdaExpressionSyntax s => s.Parameter.Identifier.Text,
            ParenthesizedLambdaExpressionSyntax { ParameterList.Parameters: [var only] } => only.Identifier.Text,
            _ => null,
        };
        if (parameter is null || lambda.ExpressionBody is not MemberAccessExpressionSyntax { Name: IdentifierNameSyntax member } body)
            return new(null, null, lambda.ToString());

        var receiver = body.Expression;
        while (receiver is ParenthesizedExpressionSyntax p) receiver = p.Expression;
        var (inner, component) = receiver switch
        {
            CastExpressionSyntax c => (c.Expression, c.Type),
            BinaryExpressionSyntax b when b.IsKind(SyntaxKind.AsExpression) => (b.Left, b.Right as TypeSyntax),
            _ => (receiver, null),
        };
        return inner is IdentifierNameSyntax x && x.Identifier.Text == parameter
            ? new(member.Identifier.Text, component?.ToString(), lambda.ToString(), component)
            : new(null, null, lambda.ToString());
    }
}

/// <summary>Facts about the whole build gathered before any file is rewritten (partial classes span files).</summary>
internal sealed class BuildIndex
{
    /// <summary>Fields carrying a <c>field_invocation</c> rule's attributes (NUKE <c>Tool</c> delegates).</summary>
    public required HashSet<string> ToolFields { get; init; }

    /// <summary>The attributes the build declares that extend one of NUKE's, and the classes that go with one.</summary>
    public OwnAttributes OwnAttributes { get; private set; } = null!;

    /// <summary>The names of those that every use was rewritten of, to what they stood for: the classes go.</summary>
    public IReadOnlySet<string> WrittenOut { get; set; } = new HashSet<string>();

    /// <summary>What the build's types implement from <c>Nuke.Components</c> (ADR 0020).</summary>
    public required ComponentIndex Components { get; init; }

    /// <summary>Names of the types the build's own files declare (classes, records, interfaces, enums, delegates).</summary>
    public required HashSet<string> DeclaredTypes { get; init; }

    /// <summary>What is imported in every file: by a <c>global using</c> in any of them, or a <c>&lt;Using&gt;</c> item of the project.</summary>
    public required IReadOnlyList<GlobalUsing> GlobalUsings { get; init; }

    /// <summary>Tool families with a call left as it was, in any file: a using that serves every file stays while there is one.</summary>
    public HashSet<ToolFamily> FamiliesLeft { get; } = [];

    /// <summary>Some file names a component's <c>IDotNet*</c> body by its simple name.</summary>
    public bool BodiesNeeded { get; set; }

    /// <summary>Every identifier any build file writes: what a rule's <c>build_names</c> is checked against.</summary>
    public required HashSet<string> Identifiers { get; init; }

    /// <summary>
    /// The build has been through a migration: a file names Tamp, and nothing of NUKE's is left in any file but
    /// usings a marker is on. Decided for the whole build, because one file can get NUKE from another (a global
    /// using, the other part of a partial class).
    /// </summary>
    public required bool Migrated { get; init; }

    /// <summary>The files that a link leads out of the build directory to. They are read, and never written.</summary>
    public required IReadOnlySet<SyntaxTree> Outside { get; init; }

    /// <summary>Those of them that are migrated, each for itself.</summary>
    public required IReadOnlySet<SyntaxTree> OutsideMigrated { get; init; }

    /// <summary>What the build project references.</summary>
    public required ProjectReferences References { get; init; }

    /// <summary>The major version of NUKE the build references; null when it can't be read, or is gone.</summary>
    public required int? NukeMajor { get; init; }

    /// <summary>
    /// The build's files as a compilation without references. It resolves nothing of NUKE's, and what it does
    /// resolve, by C#'s own scoping, is what the build declares.
    /// </summary>
    public required CSharpCompilation Declarations { get; init; }

    /// <summary>NUKE's <c>.nuke/parameters.json</c> and those of its profiles, each with the names it has a value for.</summary>
    public IReadOnlyList<(string Path, HashSet<string> Names, HashSet<string> Nulls)> ParametersFiles { get; set; } = [];

    /// <summary>The solution that they name.</summary>
    public SolutionFile Solution { get; set; } = new(null, null);

    /// <summary>The names in <see cref="ParametersFiles"/> that a member of the source is for.</summary>
    public HashSet<string> ParameterKeys { get; } = new(StringComparer.Ordinal);

    /// <summary>The names of the fields with a <c>[Secret]</c>.</summary>
    public IReadOnlySet<string> SecretFields => _secretFields ??= Declarations.SyntaxTrees.SelectMany(t => t.GetRoot().DescendantNodes().OfType<FieldDeclarationSyntax>())
        .Where(f => f.AttributeLists.SelectMany(l => l.Attributes).Any(a => Syntax.AttributeName(a) == "Secret")).SelectMany(f => f.Declaration.Variables).Select(v => v.Identifier.Text).ToHashSet(StringComparer.Ordinal);

    private IReadOnlySet<string>? _secretFields;

    /// <summary>
    /// <see cref="Declarations"/> with .NET referenced and the project's global usings in it, and still nothing of NUKE's: what
    /// it binds is not NUKE's. Made when it is first asked for.
    /// </summary>
    public CSharpCompilation Typed => _typed ??= Declarations.AddReferences(FrameworkTypes.References)
        .AddSyntaxTrees(CSharpSyntaxTree.ParseText(string.Concat(UsingItems.Select(u => $"global using {(u.Static ? "static " : "")}{(u.Alias is null ? "" : u.Alias + " = ")}global::{u.Name};\n")
            .Prepend(ImplicitUsings)), Declarations.SyntaxTrees.FirstOrDefault()?.Options as CSharpParseOptions));

    private CSharpCompilation? _typed;

    // What ImplicitUsings adds. In a build that doesn't set it, code that needs one of them doesn't compile.
    private const string ImplicitUsings = """
        global using global::System;
        global using global::System.Collections.Generic;
        global using global::System.IO;
        global using global::System.Linq;
        global using global::System.Net.Http;
        global using global::System.Threading;
        global using global::System.Threading.Tasks;

        """;

    /// <summary>Those of <see cref="GlobalUsings"/> that are items of the project.</summary>
    public required IReadOnlyList<GlobalUsing> UsingItems { get; init; }

    /// <summary>The methods and local functions the build declares, by name.</summary>
    public required Dictionary<string, List<DeclaredMethod>> Methods { get; init; }

    /// <summary>The namespaces the build's own files declare, in full.</summary>
    public required HashSet<string> DeclaredNamespaces { get; init; }

    /// <summary>The first name in the base list of each class the build declares, by class name; null when it has none.</summary>
    public required Dictionary<string, HashSet<string>> FirstBases { get; init; }

    /// <summary>What the build's methods add to a target's definition, themselves and through each other; filled in as it is asked for.</summary>
    public Dictionary<SyntaxNode, object> AddedKinds { get; } = [];

    /// <summary>
    /// A class of the build that is a NUKE (or by now a Tamp) build: it derives from one, through classes the build declares. One whose
    /// base is a package's counts when it has a target.
    /// </summary>
    public bool IsBuildClass(string name)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var next = new Queue<string>([name]);
        while (next.TryDequeue(out var at))
        {
            if (at is "NukeBuild" or nameof(TampBuild)) return true;
            if (seen.Add(at) && FirstBases.TryGetValue(at, out var bases))
                foreach (var b in bases) next.Enqueue(b);
        }
        return FirstBases.TryGetValue(name, out var own) && own.Count > 0 && DeclaresTarget.Contains(name);
    }

    /// <summary>The types that declare a property of type <c>Target</c>.</summary>
    public required HashSet<string> DeclaresTarget { get; init; }

    /// <summary>Names of the attribute types the build declares, without <c>Attribute</c>.</summary>
    public required HashSet<string> DeclaredAttributes { get; init; }

    /// <summary>Simple names in the base lists of the build's classes.</summary>
    public required HashSet<string> BaseNames { get; init; }

    // `NukeBuild` in a base list, or a using of a Nuke namespace that no marker is on.
    private static bool NamesNuke(SyntaxNode root, MigrationMapping mapping)
    {
        var bases = mapping.Rules.Where(r => r.MatchKind == "base_type" && r.RewriteKind == "rename").SelectMany(r => r.Names).ToHashSet(StringComparer.Ordinal);
        return root.DescendantNodes().Any(n => n switch
        {
            SimpleBaseTypeSyntax b => ComponentSyntax.SimpleName(b.Type) is { } name && bases.Contains(name),
            UsingDirectiveSyntax { Name: { } name } u => In(name, "Nuke") && !u.GetLeadingTrivia().ToFullString().Contains(NukeMigrator.MarkerPrefix + "(", StringComparison.Ordinal),
            _ => false,
        });
    }

    // `TampBuild` in a base list, or a using of a Tamp namespace that isn't one the build itself declares.
    private static bool NamesTamp(SyntaxNode root, HashSet<string> namespaces) => root.DescendantNodes().Any(n => n switch
    {
        SimpleBaseTypeSyntax b => ComponentSyntax.SimpleName(b.Type) == nameof(TampBuild),
        UsingDirectiveSyntax { Name: { } name } => In(name, "Tamp") && !namespaces.Contains(Syntax.WithoutGlobal(name.ToString())),
        _ => false,
    });

    private static bool In(NameSyntax name, string ns) =>
        Syntax.WithoutGlobal(name.ToString()) is var text && (text == ns || text.StartsWith(ns + ".", StringComparison.Ordinal));

    public static BuildIndex Create(MigrationMapping mapping, IEnumerable<SyntaxTree> trees, IReadOnlyList<GlobalUsing> projectUsings, IReadOnlySet<SyntaxTree>? outside = null, int? nukeMajor = null, ProjectReferences? references = null)
    {
        trees = trees.ToList();
        outside ??= new HashSet<SyntaxTree>();
        var toolAttributes = mapping.Rules.Where(r => r.MatchKind == "field_invocation")
            .SelectMany(r => r.Attributes).ToHashSet(StringComparer.Ordinal);
        var fields = new HashSet<string>(StringComparer.Ordinal);
        var declared = new HashSet<string>(StringComparer.Ordinal);
        var globalUsings = projectUsings.ToList();
        var identifiers = new HashSet<string>(StringComparer.Ordinal);
        var methods = new Dictionary<string, List<DeclaredMethod>>(StringComparer.Ordinal);
        var attributes = new HashSet<string>(StringComparer.Ordinal);
        var baseNames = new HashSet<string>(StringComparer.Ordinal);
        var namespaces = new HashSet<string>(StringComparer.Ordinal);
        var firstBases = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var withTarget = new HashSet<string>(StringComparer.Ordinal);

        foreach (var root in trees.Select(t => t.GetRoot()))
        {
            identifiers.UnionWith(root.DescendantTokens().Where(t => t.IsKind(SyntaxKind.IdentifierToken)).Select(t => t.ValueText));
            foreach (var node in root.DescendantNodes())
            {
                switch (node)
                {
                    case BaseTypeDeclarationSyntax type:
                        declared.Add(type.Identifier.Text);
                        if (type is not ClassDeclarationSyntax) break;
                        var bases = type.BaseList?.Types.Select(b => ComponentSyntax.SimpleName(b.Type)).OfType<string>().ToList() ?? [];
                        baseNames.UnionWith(bases);
                        if (!firstBases.TryGetValue(type.Identifier.Text, out var first)) firstBases[type.Identifier.Text] = first = new(StringComparer.Ordinal);
                        if (bases.Count > 0) first.Add(bases[0]);
                        if (type.Identifier.Text.EndsWith("Attribute", StringComparison.Ordinal)) attributes.Add(type.Identifier.Text[..^"Attribute".Length]);
                        if (bases.Any(b => b.EndsWith("Attribute", StringComparison.Ordinal))) attributes.Add(type.Identifier.Text);
                        break;
                    case BaseNamespaceDeclarationSyntax ns: namespaces.Add(string.Join(".", ns.AncestorsAndSelf().OfType<BaseNamespaceDeclarationSyntax>().Reverse().Select(n => n.Name.ToString()))); break;
                    case MethodDeclarationSyntax method: Method(method, method.Identifier.Text, method.ReturnType, method.ParameterList); break;
                    case LocalFunctionStatementSyntax function: Method(function, function.Identifier.Text, function.ReturnType, function.ParameterList); break;
                    case DelegateDeclarationSyntax @delegate: declared.Add(@delegate.Identifier.Text); break;
                    case UsingDirectiveSyntax { GlobalKeyword.RawKind: not 0, Name: { } name } u:
                        globalUsings.Add(new GlobalUsing(Syntax.WithoutGlobal(name.ToString()), u.StaticKeyword != default, u.Alias?.Name.Identifier.Text));
                        break;
                }
            }

            foreach (var p in root.DescendantNodes().OfType<PropertyDeclarationSyntax>())
            {
                if (!ComponentSyntax.IsTarget(p.Type)) continue;
                if (p.Parent is TypeDeclarationSyntax owner) withTarget.Add(owner.Identifier.Text);
            }

            foreach (var f in root.DescendantNodes().OfType<FieldDeclarationSyntax>())
            {
                if (!f.AttributeLists.SelectMany(l => l.Attributes).Any(a => toolAttributes.Contains(Syntax.AttributeName(a)))) continue;
                foreach (var v in f.Declaration.Variables) fields.Add(v.Identifier.Text);
            }
        }

        var index = new BuildIndex
        {
            ToolFields = fields,
            Components = ComponentIndex.Create(mapping, trees, projectUsings),
            Migrated = !trees.Any(t => !outside.Contains(t) && NamesNuke(t.GetRoot(), mapping)) && trees.Any(t => !outside.Contains(t) && NamesTamp(t.GetRoot(), namespaces)),
            Outside = outside, NukeMajor = nukeMajor, References = references ?? ProjectReferences.None,
            OutsideMigrated = outside.Where(t => !NamesNuke(t.GetRoot(), mapping) && NamesTamp(t.GetRoot(), namespaces)).ToHashSet(),
            Declarations = CSharpCompilation.Create("Declarations", trees, options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)),
            Methods = methods, DeclaredNamespaces = namespaces, FirstBases = firstBases, DeclaresTarget = withTarget, DeclaredAttributes = attributes, BaseNames = baseNames,
            DeclaredTypes = declared, GlobalUsings = globalUsings, UsingItems = projectUsings, Identifiers = identifiers,
        };
        index.OwnAttributes = new OwnAttributes(mapping, index);
        // `[GitExe] readonly Tool Git;` where GitExeAttribute extends NUKE's [PathVariable]: called like any other.
        if (index.OwnAttributes.Any)
            foreach (var f in trees.SelectMany(t => t.GetRoot().DescendantNodes().OfType<FieldDeclarationSyntax>())
                .Where(f => f.AttributeLists.SelectMany(l => l.Attributes).Any(a => index.OwnAttributes.BaseOf(index.OwnAttributes.TypeOf(a)) is { } nuke && toolAttributes.Contains(OwnAttributes.Simple(nuke)))))
                fields.UnionWith(f.Declaration.Variables.Select(v => v.Identifier.Text));
        return index;

        void Method(SyntaxNode declaration, string name, TypeSyntax returns, ParameterListSyntax parameters)
        {
            if (!methods.TryGetValue(name, out var list)) methods[name] = list = [];
            list.Add(new DeclaredMethod(declaration, returns, parameters.Parameters, parameters.Parameters.FirstOrDefault()?.Modifiers.Any(SyntaxKind.ThisKeyword) == true));
        }
    }
}

/// <summary>A method the build declares, as written.</summary>
internal sealed record DeclaredMethod(SyntaxNode Declaration, TypeSyntax Returns, SeparatedSyntaxList<ParameterSyntax> Parameters, bool IsExtension);

/// <summary>Small syntactic helpers.</summary>
internal static class Syntax
{
    /// <summary>The innermost receiver of a fluent chain: <c>_</c> in <c>_.A().B()</c>.</summary>
    public static ExpressionSyntax ChainRoot(ExpressionSyntax e)
    {
        while (true)
        {
            switch (e)
            {
                case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax ma }: e = ma.Expression; break;
                case MemberAccessExpressionSyntax ma: e = ma.Expression; break;
                default: return e;
            }
        }
    }

    /// <summary>
    /// The nodes that hold using directives: the compilation unit, then every namespace declaration under it
    /// (file-scoped or block), outermost first.
    /// </summary>
    public static IEnumerable<SyntaxNode> UsingContainers(CompilationUnitSyntax root) =>
        root.DescendantNodesAndSelf(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax)
            .Where(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax);

    /// <summary>The using directives declared directly on a <see cref="UsingContainers"/> node.</summary>
    public static SyntaxList<UsingDirectiveSyntax> UsingsOf(SyntaxNode container) => container switch
    {
        CompilationUnitSyntax cu => cu.Usings,
        BaseNamespaceDeclarationSyntax ns => ns.Usings,
        _ => default,
    };

    /// <summary>Replace a <see cref="UsingContainers"/> node's usings; <paramref name="carried"/> goes above its first member.</summary>
    public static SyntaxNode WithUsings(SyntaxNode container, IEnumerable<UsingDirectiveSyntax> usings, SyntaxTriviaList carried, string eol)
    {
        MemberDeclarationSyntax Carry(MemberDeclarationSyntax m) => m.WithLeadingTrivia(Before(carried, m.GetLeadingTrivia(), eol));
        var carry = carried.Count > 0;
        return container switch
        {
            CompilationUnitSyntax cu => (carry && cu.Members.Count > 0 ? cu.WithMembers(cu.Members.Replace(cu.Members[0], Carry(cu.Members[0]))) : cu)
                .WithUsings(SyntaxFactory.List(usings)),
            BaseNamespaceDeclarationSyntax ns => (carry && ns.Members.Count > 0 ? ns.WithMembers(ns.Members.Replace(ns.Members[0], Carry(ns.Members[0]))) : ns)
                .WithUsings(SyntaxFactory.List(usings)),
            _ => container,
        };
    }

    /// <summary>Trivia in front of other trivia. A directive has to start its line, so what comes before one ends its own.</summary>
    public static SyntaxTriviaList Before(SyntaxTriviaList first, SyntaxTriviaList second, string eol)
    {
        var ended = first.Count == 0 || first[^1].IsKind(SyntaxKind.EndOfLineTrivia) || first[^1].IsDirective;
        return (ended || !second.FirstOrDefault(t => !t.IsKind(SyntaxKind.WhitespaceTrivia)).IsDirective ? first : first.Add(SyntaxFactory.EndOfLine(eol))).AddRange(second);
    }

    /// <summary>The simple name an invocation calls: <c>Name</c> in <c>x.Name(..)</c>, <c>Name(..)</c> or <c>Name&lt;T&gt;(..)</c>.</summary>
    public static string? InvokedName(InvocationExpressionSyntax inv) => inv.Expression switch
    {
        MemberAccessExpressionSyntax ma => ma.Name.Identifier.Text,
        SimpleNameSyntax n => n.Identifier.Text,
        _ => null,
    };

    /// <summary>The type arguments of a generic call, <c>&lt;T&gt;</c> in <c>x.Name&lt;T&gt;(..)</c>; null when it has none.</summary>
    public static TypeArgumentListSyntax? InvokedTypeArguments(InvocationExpressionSyntax inv) => inv.Expression switch
    {
        MemberAccessExpressionSyntax { Name: GenericNameSyntax g } => g.TypeArgumentList,
        GenericNameSyntax g => g.TypeArgumentList,
        _ => null,
    };

    /// <summary><c>Member</c> in the lambda <c>x =&gt; x.Member</c>; null for any other expression.</summary>
    public static string? LambdaMember(ExpressionSyntax e)
    {
        var (parameter, body) = e switch
        {
            SimpleLambdaExpressionSyntax s => (s.Parameter.Identifier.Text, s.ExpressionBody),
            ParenthesizedLambdaExpressionSyntax { ParameterList.Parameters.Count: 1 } p => (p.ParameterList.Parameters[0].Identifier.Text, p.ExpressionBody),
            _ => (null, null),
        };
        return body is MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax x, Name: IdentifierNameSyntax member } && x.Identifier.Text == parameter
            ? member.Identifier.Text
            : null;
    }

    /// <summary>A name without a leading <c>global::</c>.</summary>
    public static string WithoutGlobal(string name) =>
        name.StartsWith("global::", StringComparison.Ordinal) ? name["global::".Length..] : name;

    /// <summary>True for trivia that is neither whitespace nor a line break: a comment, a directive.</summary>
    public static bool IsContent(SyntaxTrivia trivia) =>
        !trivia.IsKind(SyntaxKind.WhitespaceTrivia) && !trivia.IsKind(SyntaxKind.EndOfLineTrivia);

    /// <summary>
    /// The comments inside a node (not its own leading and trailing trivia), each with the whitespace that
    /// followed it: what a rewrite that replaces the node whole has to put back.
    /// </summary>
    public static SyntaxTriviaList InnerComments(SyntaxNode node)
    {
        var first = node.GetFirstToken();
        var last = node.GetLastToken();
        var kept = new List<SyntaxTrivia>();
        foreach (var token in node.DescendantTokens())
        {
            if (token != first) Take(token.LeadingTrivia);
            if (token != last) Take(token.TrailingTrivia);
        }
        return SyntaxFactory.TriviaList(kept);

        void Take(SyntaxTriviaList list)
        {
            var from = 0;
            while (from < list.Count && !IsContent(list[from])) from++;
            // After a comment that ended its line, the indentation of what follows is kept too.
            if (from == list.Count && kept.Count > 0 && kept[^1].IsKind(SyntaxKind.EndOfLineTrivia))
                from = list.Count > 0 && list[^1].IsKind(SyntaxKind.WhitespaceTrivia) ? list.Count - 1 : list.Count;
            kept.AddRange(list.Skip(from));
        }
    }

    /// <summary>True when the node has a comment or directive anywhere but in front of it or after it.</summary>
    public static bool HasInnerContent(SyntaxNode node) => InnerComments(node).Count > 0;

    /// <summary>The <c>where</c> clauses of a declaration that can have them; none for any other node.</summary>
    public static SyntaxList<TypeParameterConstraintClauseSyntax> ConstraintClauses(SyntaxNode owner) => owner switch
    {
        TypeDeclarationSyntax t => t.ConstraintClauses,
        MethodDeclarationSyntax m => m.ConstraintClauses,
        LocalFunctionStatementSyntax f => f.ConstraintClauses,
        DelegateDeclarationSyntax d => d.ConstraintClauses,
        _ => default,
    };

    public static SyntaxNode WithConstraintClauses(SyntaxNode owner, SyntaxList<TypeParameterConstraintClauseSyntax> clauses) => owner switch
    {
        TypeDeclarationSyntax t => t.WithConstraintClauses(clauses),
        MethodDeclarationSyntax m => m.WithConstraintClauses(clauses),
        LocalFunctionStatementSyntax f => f.WithConstraintClauses(clauses),
        DelegateDeclarationSyntax d => d.WithConstraintClauses(clauses),
        _ => owner,
    };

    /// <summary>The receiver of <c>x.Name(..)</c>, or null for an unqualified call.</summary>
    public static ExpressionSyntax? Receiver(InvocationExpressionSyntax inv) =>
        inv.Expression is MemberAccessExpressionSyntax ma ? ma.Expression : null;

    /// <summary>
    /// Written like the <c>nuke :setup</c> template's: <c>class Configuration : Enumeration</c> holding only static Debug/Release
    /// fields and conversion operators. Whose Enumeration that is, <see cref="OwnAttributes.IsTemplateConfiguration"/> says.
    /// </summary>
    public static bool HasTemplateConfigurationsShape(ClassDeclarationSyntax cls) =>
        cls.Identifier.Text == "Configuration"
        && cls.BaseList?.Types.Any(t => t.Type.ToString() is "Enumeration" or "Nuke.Common.Tooling.Enumeration") == true
        && cls.Members.OfType<FieldDeclarationSyntax>().SelectMany(f => f.Declaration.Variables).Any()
        && cls.Members.All(m => m switch
        {
            FieldDeclarationSyntax f => f.Modifiers.Any(SyntaxKind.StaticKeyword)
                && f.Declaration.Variables.All(v => v.Identifier.Text is "Debug" or "Release"),
            ConversionOperatorDeclarationSyntax => true,
            _ => false,
        });

    /// <summary>An attribute's simple name without the <c>Attribute</c> suffix.</summary>
    public static string AttributeName(AttributeSyntax a)
    {
        var name = a.Name switch
        {
            QualifiedNameSyntax q => q.Right.Identifier.Text,
            AliasQualifiedNameSyntax q => q.Name.Identifier.Text,
            SimpleNameSyntax s => s.Identifier.Text,
            _ => a.Name.ToString(),
        };
        return name.EndsWith("Attribute", StringComparison.Ordinal) && name.Length > "Attribute".Length
            ? name[..^"Attribute".Length]
            : name;
    }
}
