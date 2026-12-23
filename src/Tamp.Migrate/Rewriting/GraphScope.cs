using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tamp.Migrate.Verify;

namespace Tamp.Migrate.Rewriting;

/// <summary>
/// What of a NUKE build the static extraction can vouch for. It starts from "nothing" and accepts what it
/// recognises: files MSBuild says are the ones compiled, a base type C#'s own lookup finds in them and nowhere else, NUKE's
/// own <c>NukeBuild</c>, a class attribute NUKE ships, a project file made of elements that can't add source. Everything
/// else is a gap, whether or not it is known to matter.
/// </summary>
internal sealed class GraphScope
{
    private const string NukeBuild = "NukeBuild";
    private const string NukeBuildInterface = "INukeBuild";

    // Class attributes that don't change the target graph. NUKE lets an attribute change it, so an unknown one is a gap.
    private static readonly HashSet<string> KnownClassAttributes = new(StringComparer.Ordinal)
    {
        "AppVeyor", "AppVeyorSecret", "ArgumentsFromParametersFile", "AzurePipelines", "BitbucketPipelines", "CheckBuildProjectConfigurations",
        "DotNetVerbosityMapping", "GitHubActions", "GitLab", "HandleSingleFileExecution", "HandleVisualStudioDebugging", "MSBuildVerbosityMapping",
        "NuGetVerbosityMapping", "ShutdownDotNetAfterServerBuild", "SpaceAutomation", "TeamCity", "TeamCityToken",
        "UnsetVisualStudioEnvironmentVariables", "VerbosityMapping",
        "ExcludeFromCodeCoverage", "PublicAPI", "SuppressMessage", "UsedImplicitly",
    };

    // Item types that can't add C# to the build. `Using` is one unless it declares an alias.
    private static readonly HashSet<string> KnownItems = new(StringComparer.Ordinal)
    {
        "Content", "EmbeddedResource", "Folder", "FrameworkReference", "GlobalPackageReference", "InternalsVisibleTo", "None",
        "PackageDownload", "PackageReference", "PackageVersion", "ProjectReference", "Reference", "Using",
    };

    // Properties that change which files are compiled.
    private static readonly HashSet<string> SourceProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "EnableDefaultItems", "EnableDefaultCompileItems", "DefaultItemExcludes", "DefaultItemExcludesInProjectFolder", "BuildProjectSdk",
    };

    // The interfaces of Nuke.Components 9.0.4 (and IHaz* of any name). One in the source can be a copy of NUKE's.
    private static readonly HashSet<string> NukeComponents = new(StringComparer.Ordinal)
    {
        "ICompile", "ICreateGitHubRelease", "IGlobalTool", "IPack", "IPublish", "IReportCoverage", "IReportDuplicates", "IReportIssues", "IRestore",
        "ISignPackages", "ITest",
    };

    private const int MaxListed = 5;

    // On these file systems a path can come back from MSBuild in another case than it was listed in.
    private static readonly StringComparer Paths = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly CSharpCompilation _compilation;
    private readonly Dictionary<INamedTypeSymbol, List<BaseTypeDeclarationSyntax>> _types = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<string, int> _names;
    private readonly HashSet<string> _aliases = [];
    private readonly SortedSet<string> _gaps = new(StringComparer.Ordinal);
    private readonly SortedSet<string> _external = new(StringComparer.Ordinal);

    /// <param name="compilation">
    /// The build's C# files with no references. It resolves nothing of NUKE's; what it does resolve, by C#'s own rules, is
    /// declared in the source.
    /// </param>
    public GraphScope(CSharpCompilation compilation)
    {
        _compilation = compilation;
        var roots = compilation.SyntaxTrees.Select(t => t.GetRoot()).ToList();
        Types = roots.SelectMany(r => r.DescendantNodes().OfType<BaseTypeDeclarationSyntax>()).ToList();
        foreach (var declaration in Types)
        {
            if (Declared(declaration) is not { } symbol) continue;
            if (!_types.TryGetValue(symbol, out var parts)) _types[symbol] = parts = [];
            parts.Add(declaration);
        }
        _names = _types.Keys.Select(t => t.Name).Concat(roots.SelectMany(r => r.DescendantNodes().OfType<DelegateDeclarationSyntax>()).Select(d => d.Identifier.ValueText))
            .GroupBy(n => n, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        _aliases = roots.SelectMany(r => r.DescendantNodes().OfType<UsingDirectiveSyntax>())
            .Select(u => u.Alias?.Name.Identifier.ValueText).OfType<string>().ToHashSet(StringComparer.Ordinal);
        BuildClasses = Closure();
        if (BuildClasses.Count == 0) return;

        InBuild = BuildClasses.Concat(BuildClasses.SelectMany(Ancestors)).ToHashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        foreach (var root in roots) ReadDirectives(root);
        foreach (var root in roots) ReadSyntaxErrors(root);
        foreach (var type in InBuild) ReadType(type);
        var leaves = BuildClasses.Where(c => !BuildClasses.Any(other => Derives(other, c))).Select(c => c.Name).Order(StringComparer.Ordinal).ToList();
        if (leaves.Count > 1)
            _gaps.Add($"The source has more than one build class ({string.Join(", ", leaves)}), and which one NUKE ran was not determined.");
        DefaultTargets = ReadDefaults(roots);
    }

    public IReadOnlyList<BaseTypeDeclarationSyntax> Types { get; }

    /// <summary>Classes that are NUKE builds: they derive from its <c>NukeBuild</c>, directly or through classes in the source.</summary>
    public IReadOnlySet<INamedTypeSymbol> BuildClasses { get; }

    /// <summary>The types a build class is made of. A target on an interface nothing implements is not in NUKE's graph.</summary>
    public IReadOnlySet<INamedTypeSymbol> InBuild { get; } = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);

    /// <summary>What NUKE runs when no target is named: the targets given to <c>Execute&lt;T&gt;</c>. Null when that could not be read.</summary>
    public IReadOnlyList<string>? DefaultTargets { get; }

    /// <summary>Base-list entries that are not declared in the source, on any of <see cref="InBuild"/>.</summary>
    public IReadOnlyCollection<string> External => _external;

    /// <summary>What else could not be established, as sentences.</summary>
    public IReadOnlyCollection<string> Gaps => _gaps;

    public INamedTypeSymbol? Declared(BaseTypeDeclarationSyntax type) => _compilation.GetSemanticModel(type.SyntaxTree).GetDeclaredSymbol(type) as INamedTypeSymbol;

    public bool Derives(INamedTypeSymbol type, INamedTypeSymbol from) => !Same(type, from) && Ancestors(type).Contains(from);

    /// <summary>A member of the build that has the name and is not a target: naming it in an edge names something else.</summary>
    public bool IsOtherMember(string name) => InBuild.SelectMany(t => _types[t]).OfType<TypeDeclarationSyntax>().SelectMany(t => t.Members).Any(m => m switch
    {
        PropertyDeclarationSyntax p => p.Identifier.ValueText == name && !IsTarget(p.Type),
        FieldDeclarationSyntax f => f.Declaration.Variables.Any(v => v.Identifier.ValueText == name),
        MethodDeclarationSyntax x => x.Identifier.ValueText == name,
        _ => false,
    });

    public static bool IsTarget(TypeSyntax type) => Name(type) is "Target" or "Nuke.Common.Target";

    /// <summary>An extension method in the source that shadows none of NUKE's, but can be told from them only by its receiver.</summary>
    public bool DeclaresExtension(string method) => Types.OfType<ClassDeclarationSyntax>().SelectMany(t => t.Members.OfType<MethodDeclarationSyntax>())
        .Any(m => m.Identifier.ValueText == method && m.ParameterList.Parameters.FirstOrDefault() is { } first && first.Modifiers.Any(SyntaxKind.ThisKeyword));

    /// <summary>Holds the files that were read against the ones MSBuild says the build project compiles.</summary>
    /// <param name="evaluated">MSBuild's answer; null when it was not asked.</param>
    public void ReadCompiled(ProjectEvaluation? evaluated)
    {
        const string soWhat = "so it is not known that the files that were read are the build's source";
        if (evaluated is null) _gaps.Add($"MSBuild was not asked which files the build project compiles, {soWhat}.");
        else if (evaluated.Problem is { } problem) _gaps.Add($"MSBuild did not say which files the build project compiles ({problem}), {soWhat}.");
        else
        {
            var read = _compilation.SyntaxTrees.Select(t => t.FilePath.Replace('\\', '/')).ToHashSet(Paths);
            var compiled = evaluated.Compiled.ToHashSet(Paths);
            if (Listed(compiled.Where(f => !read.Contains(f))) is { } unread) _gaps.Add($"The build project compiles files that were not read: {unread}.");
            if (Listed(read.Where(f => !compiled.Contains(f))) is { } unused) _gaps.Add($"Files were read that the build project does not compile: {unused}.");
        }
    }

    private static string? Listed(IEnumerable<string> files)
    {
        var all = files.Select(f => Verifier.Shown(f)!).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        return all.Count == 0 ? null : string.Join(", ", all.Take(MaxListed)) + (all.Count > MaxListed ? $" and {all.Count - MaxListed} more" : "");
    }

    /// <summary>
    /// What in the build project keeps the C# files under the build directory from being known to be the whole source.
    /// </summary>
    /// <param name="files">The build project and the props and targets files MSBuild adds to it: path and text.</param>
    public void ReadProject(IReadOnlyList<(string Path, string Text)> files)
    {
        if (!files.Any(f => f.Path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)))
            _gaps.Add("The NUKE build project was not read, so it is not known that these C# files are all of the build's source.");
        foreach (var (path, text) in files)
        {
            XElement project;
            try { project = XDocument.Parse(text).Root!; }
            catch (XmlException)
            {
                _gaps.Add($"{path} is not valid XML, so what it adds to the build's source is not known.");
                continue;
            }
            foreach (var e in project.Elements())
            {
                var unknown = e.Name.LocalName switch
                {
                    "PropertyGroup" => e.Elements().Where(p => SourceProperties.Contains(p.Name.LocalName)),
                    "ItemGroup" => e.Elements().Where(i => !KnownItems.Contains(i.Name.LocalName) || i.Attribute("Alias") is not null || i.Element(i.Name.Namespace + "Alias") is not null),
                    _ => [e],
                };
                foreach (var name in unknown.Select(u => u.Name.LocalName))
                    _gaps.Add($"{path} has a <{name}>, which can change what source the build is compiled from.");
            }
            if (project.Attribute("Sdk")?.Value is { } sdk && sdk != "Microsoft.NET.Sdk") _gaps.Add($"{path} uses the SDK {sdk}, which can add source to the build.");
        }

        // The other parts of a partial type can be generated, by whatever a package brings.
        if (!InBuild.SelectMany(t => _types[t]).Any(t => t.Modifiers.Any(SyntaxKind.PartialKeyword))) return;
        foreach (var package in files.SelectMany(f => NukeReferences.PackagesIn(f.Text)).Where(p => !NukeReferences.IsNuke(p)).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal))
            _gaps.Add($"The build class is partial and the build references {package}, which could generate another part of it.");
    }

    private HashSet<INamedTypeSymbol> Ancestors(INamedTypeSymbol type)
    {
        var found = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        var next = new Stack<INamedTypeSymbol>([type]);
        while (next.TryPop(out var at))
            foreach (var b in Bases(at).Select(Local).OfType<INamedTypeSymbol>())
                if (found.Add(b)) next.Push(b);
        return found;
    }

    private HashSet<INamedTypeSymbol> Closure()
    {
        var found = _types.Keys.Where(t => Bases(t).Any(b => IsNukes(b, NukeBuild))).ToHashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        while (_types.Keys.Any(t => !found.Contains(t) && t.TypeKind == TypeKind.Class && Bases(t).Select(Local).Any(b => b is not null && found.Contains(b)) && found.Add(t))) { }
        return found;
    }

    private static bool Same(ISymbol? a, ISymbol? b) => SymbolEqualityComparer.Default.Equals(a, b);

    private IEnumerable<TypeSyntax> Bases(INamedTypeSymbol type) => _types[type].SelectMany(t => t.BaseList?.Types.Select(b => b.Type) ?? []);

    private INamedTypeSymbol? Found(TypeSyntax type) =>
        _compilation.GetSemanticModel(type.SyntaxTree).GetSymbolInfo(type).Symbol is INamedTypeSymbol found && _types.ContainsKey(found) ? found : null;

    // The type of the source that C# finds for a base-list entry, or null. Not for a generic or an aliased name.
    private INamedTypeSymbol? Local(TypeSyntax type) => Name(type) is { } name && !_aliases.Contains(name.Split('.')[0]) ? Found(type) : null;

    private bool IsNukes(TypeSyntax type, string name) =>
        Found(type) is null && (Name(type) == "Nuke.Common." + name || (type is IdentifierNameSyntax && Name(type) == name && !_aliases.Contains(name)));

    // The name as C# reads it (@Target is Target), or null for anything but a plain, possibly qualified, name.
    private static string? Name(TypeSyntax type) => type switch
    {
        IdentifierNameSyntax id => id.Identifier.ValueText,
        QualifiedNameSyntax { Right: IdentifierNameSyntax right } q => Name(q.Left) is { } left ? $"{left}.{right.Identifier.ValueText}" : null,
        AliasQualifiedNameSyntax { Alias.Identifier.ValueText: "global", Name: IdentifierNameSyntax name } => name.Identifier.ValueText,
        _ => null,
    };

    // Why a base-list entry that was found in the source could still have been another type for NUKE's compiler, which
    // also saw the packages. Null when it could not.
    private string? Doubt(BaseTypeDeclarationSyntax declaration, TypeSyntax written, INamedTypeSymbol found)
    {
        if (NukeComponents.Contains(found.Name) || found.Name.StartsWith("IHaz", StringComparison.Ordinal)) return "NUKE has a component of that name";
        if (_names[found.Name] > 1) return "the source has more than one type of that name";
        if (written is not IdentifierNameSyntax) return null;
        // The scopes C# looks in, from the inside out. Any scope before the one it was found in could have it from a package.
        switch (declaration.Parent)
        {
            case CompilationUnitSyntax: return null;
            case BaseNamespaceDeclarationSyntax scope:
                var model = _compilation.GetSemanticModel(scope.SyntaxTree);
                if (Same(model.GetDeclaredSymbol(scope), found.ContainingNamespace)) return null;
                if (scope.Usings.Any(u => u.Alias is null && u.Name is { } name && Same(model.GetSymbolInfo(name).Symbol, found.ContainingNamespace))) return null;
                return $"a package could have one in {scope.Name}" + (scope.Usings.Count > 0 ? " or in a namespace used there" : "");
            default: return "the build class is nested in another type";
        }
    }

    private void ReadType(INamedTypeSymbol type)
    {
        var parts = _types[type];
        if (parts.Count > 1 && parts.Any(p => !p.Modifiers.Any(SyntaxKind.PartialKeyword)))
            _gaps.Add($"The source declares more than one type called {type.Name}, and they were read as one.");
        foreach (var part in parts)
        {
            foreach (var b in part.BaseList?.Types.Select(b => b.Type) ?? [])
            {
                if (Local(b) is { } local)
                {
                    if (Doubt(part, b, local) is { } doubt) _gaps.Add($"{type.Name} has the base {b}, which was taken for the type of that name in the source; {doubt}.");
                }
                else if (!IsNukes(b, NukeBuild) && !IsNukes(b, NukeBuildInterface)) _external.Add(b.ToString());
                else if (_names.ContainsKey(NukeBuild) || _names.ContainsKey(NukeBuildInterface))
                    _gaps.Add($"{type.Name} has the base {b}, which was taken for NUKE's; the source has a type of that name too.");
            }
        }
        foreach (var attribute in parts.SelectMany(p => p.AttributeLists).SelectMany(l => l.Attributes))
        {
            var written = attribute.Name is SimpleNameSyntax simple ? simple.Identifier.ValueText : attribute.Name.ToString().Split('.')[^1];
            var known = written.EndsWith("Attribute", StringComparison.Ordinal) ? written[..^"Attribute".Length] : written;
            if (!KnownClassAttributes.Contains(known) || _names.ContainsKey(known) || _names.ContainsKey(known + "Attribute") || _aliases.Contains(written))
                _gaps.Add($"{type.Name} has the attribute [{written}], which could change the target graph.");
        }
        var ownTarget = _names.ContainsKey("Target") || _aliases.Contains("Target");
        foreach (var p in parts.OfType<TypeDeclarationSyntax>().SelectMany(t => t.Members).OfType<PropertyDeclarationSyntax>())
            if (IsTarget(p.Type) ? ownTarget : p.Type.DescendantNodesAndSelf().OfType<SimpleNameSyntax>().Any(n => n.Identifier.ValueText == "Target" || _aliases.Contains(n.Identifier.ValueText)))
                _gaps.Add($"{type.Name}.{p.Identifier.ValueText} is declared as {p.Type}, and whether that is a target was not determined.");
    }

    // The one `Execute<Build>(x => x.Compile, …)` of the source.
    private List<string>? ReadDefaults(List<SyntaxNode> roots)
    {
        var calls = roots.SelectMany(r => r.DescendantNodes().OfType<InvocationExpressionSyntax>()).Where(i =>
            (i.Expression is MemberAccessExpressionSyntax member ? member.Name : i.Expression) is GenericNameSyntax { Identifier.ValueText: "Execute", TypeArgumentList.Arguments: [var build] }
            && Found(build) is { } type && BuildClasses.Contains(type)).ToList();
        var names = calls.Count != 1 ? [null]
            : calls[0].ArgumentList.Arguments.Select(a => a.Expression is LambdaExpressionSyntax lambda ? DefaultTarget.Read(lambda).Name?.TrimStart('@') : null).ToList();
        if (names.All(n => n is not null)) return names.OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        _gaps.Add("NUKE's default target was not determined: "
            + (calls.Count == 1 ? $"it is given as {calls[0].ArgumentList}." : $"the source has {(calls.Count == 0 ? "no call" : "several calls")} of Execute<T> for the build class."));
        return null;
    }

    // Syntax newer than this parser (an extension block, say) is an error to it, and what is in it is not read.
    private void ReadSyntaxErrors(SyntaxNode root)
    {
        var path = root.SyntaxTree.FilePath.Replace('\\', '/');
        if (root.SyntaxTree.GetDiagnostics().FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error) is { } error)
            _gaps.Add($"{path}:{error.Location.GetLineSpan().StartLinePosition.Line + 1} is not C# that this tool can read, so what the file declares may be incomplete.");
        else if (root.DescendantNodes().OfType<ConstructorDeclarationSyntax>().FirstOrDefault(c => c.Parent is BaseTypeDeclarationSyntax t && t.Identifier.ValueText != c.Identifier.ValueText) is { } block)
            _gaps.Add($"{path}:{block.GetLocation().GetLineSpan().StartLinePosition.Line + 1} is not C# that this tool can read, so what the file declares may be incomplete.");
    }

    // Which branch NUKE compiled depends on symbols the source doesn't have, so neither the text that was read nor the
    // text that was skipped can be vouched for, whatever is in it.
    private void ReadDirectives(SyntaxNode root)
    {
        var depth = 0;
        for (var d = root.GetFirstDirective(); d is not null; d = d.GetNextDirective())
        {
            if (d is IfDirectiveTriviaSyntax && depth++ == 0)
                _gaps.Add($"{root.SyntaxTree.FilePath.Replace('\\', '/')}:{d.GetLocation().GetLineSpan().StartLinePosition.Line + 1} is conditional ({d.ToString().Trim()}), and which branch NUKE compiled was not determined.");
            else if (d is EndIfDirectiveTriviaSyntax) depth--;
        }
    }
}
