using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Tamp.Migrate.Verify;

namespace Tamp.Migrate.Rewriting;

/// <summary>
/// What of a NUKE build the static extraction can vouch for. It starts from "nothing" and accepts what it
/// recognises: a type declared once in the build's source, NUKE's own <c>NukeBuild</c>, a class attribute NUKE ships, a
/// project file made of elements that can't add source. Everything else is a gap, whether or not it is known to matter.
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

    private readonly Dictionary<string, List<BaseTypeDeclarationSyntax>> _types;
    private readonly HashSet<string> _aliases;
    private readonly SortedSet<string> _gaps = new(StringComparer.Ordinal);
    private readonly SortedSet<string> _external = new(StringComparer.Ordinal);

    public GraphScope(IReadOnlyList<SyntaxNode> roots)
    {
        Types = roots.SelectMany(r => r.DescendantNodes().OfType<BaseTypeDeclarationSyntax>()).ToList();
        _types = Types.GroupBy(t => t.Identifier.Text, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        _aliases = roots.SelectMany(r => r.DescendantNodes().OfType<UsingDirectiveSyntax>())
            .Select(u => u.Alias?.Name.Identifier.Text).OfType<string>().ToHashSet(StringComparer.Ordinal);
        BuildClasses = Closure();
        if (BuildClasses.Count == 0) return;

        InBuild = BuildClasses.Concat(BuildClasses.SelectMany(Ancestors)).ToHashSet(StringComparer.Ordinal);
        foreach (var root in roots) ReadDirectives(root);
        foreach (var name in InBuild) ReadType(name);
        var leaves = BuildClasses.Where(c => !BuildClasses.Any(other => Derives(other, c))).Order(StringComparer.Ordinal).ToList();
        if (leaves.Count > 1)
            _gaps.Add($"The source has more than one build class ({string.Join(", ", leaves)}), and which one NUKE ran was not determined.");
    }

    public IReadOnlyList<BaseTypeDeclarationSyntax> Types { get; }

    /// <summary>Classes that are NUKE builds: they derive from its <c>NukeBuild</c>, directly or through classes in the source.</summary>
    public IReadOnlySet<string> BuildClasses { get; }

    /// <summary>The types a build class is made of. A target on an interface nothing implements is not in NUKE's graph.</summary>
    public IReadOnlySet<string> InBuild { get; } = new HashSet<string>();

    /// <summary>Base-list entries that are not declared in the source, on any of <see cref="InBuild"/>.</summary>
    public IReadOnlyCollection<string> External => _external;

    /// <summary>What else could not be established, as sentences.</summary>
    public IReadOnlyCollection<string> Gaps => _gaps;

    public bool IsAlias(string name) => _aliases.Contains(name);

    public bool Derives(string type, string from) => type != from && Ancestors(type).Contains(from);

    /// <summary>A member of the build that has the name and is not a target: naming it in an edge names something else.</summary>
    public bool IsOtherMember(string name) => InBuild.SelectMany(t => _types[t]).OfType<TypeDeclarationSyntax>().SelectMany(t => t.Members).Any(m => m switch
    {
        PropertyDeclarationSyntax p => p.Identifier.Text == name && !IsTarget(p.Type),
        FieldDeclarationSyntax f => f.Declaration.Variables.Any(v => v.Identifier.Text == name),
        MethodDeclarationSyntax x => x.Identifier.Text == name,
        _ => false,
    });

    public static bool IsTarget(TypeSyntax type) => type switch
    {
        IdentifierNameSyntax { Identifier.Text: "Target" } => true,
        QualifiedNameSyntax q => q.ToString() is "Nuke.Common.Target" or "global::Nuke.Common.Target",
        _ => false,
    };

    /// <summary>An extension method in the source that shadows none of NUKE's, but can be told from them only by its receiver.</summary>
    public bool DeclaresExtension(string method) => Types.OfType<ClassDeclarationSyntax>().SelectMany(t => t.Members.OfType<MethodDeclarationSyntax>())
        .Any(m => m.Identifier.Text == method && m.ParameterList.Parameters.FirstOrDefault() is { } first && first.Modifiers.Any(SyntaxKind.ThisKeyword));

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

    public HashSet<string> Ancestors(string type)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        var next = new Stack<string>([type]);
        while (next.TryPop(out var at))
            foreach (var b in Bases(at).Select(Local).OfType<string>())
                if (found.Add(b)) next.Push(b);
        return found;
    }

    private HashSet<string> Closure()
    {
        var found = _types.Keys.Where(t => Bases(t).Any(b => IsNukes(b, NukeBuild))).ToHashSet(StringComparer.Ordinal);
        while (_types.Keys.Any(t => !found.Contains(t) && _types[t][0] is ClassDeclarationSyntax && Bases(t).Select(Local).Any(b => b is not null && found.Contains(b)) && found.Add(t))) { }
        return found;
    }

    private IEnumerable<TypeSyntax> Bases(string type) => _types[type].SelectMany(t => t.BaseList?.Types.Select(b => b.Type) ?? []);

    // The one type of the source a base-list entry is, or null. A qualified, generic or aliased name could be another type.
    private string? Local(TypeSyntax type) =>
        type is IdentifierNameSyntax { Identifier.Text: var name } && !_aliases.Contains(name) && _types.ContainsKey(name) ? name : null;

    private bool IsNukes(TypeSyntax type, string name) => type switch
    {
        IdentifierNameSyntax id => id.Identifier.Text == name && !_types.ContainsKey(name) && !_aliases.Contains(name),
        QualifiedNameSyntax q => q.ToString() == "Nuke.Common." + name || q.ToString() == "global::Nuke.Common." + name,
        _ => false,
    };

    private void ReadType(string name)
    {
        var parts = _types[name];
        if (parts.Count > 1 && parts.Any(p => !p.Modifiers.Any(SyntaxKind.PartialKeyword)))
            _gaps.Add($"The source declares more than one type called {name}, and they were read as one.");
        foreach (var b in Bases(name))
            if (Local(b) is null && !IsNukes(b, NukeBuild) && !IsNukes(b, NukeBuildInterface)) _external.Add(b.ToString());
        foreach (var attribute in parts.SelectMany(p => p.AttributeLists).SelectMany(l => l.Attributes))
        {
            var written = attribute.Name is SimpleNameSyntax simple ? simple.Identifier.Text : attribute.Name.ToString().Split('.')[^1];
            var known = written.EndsWith("Attribute", StringComparison.Ordinal) ? written[..^"Attribute".Length] : written;
            if (!KnownClassAttributes.Contains(known) || _types.ContainsKey(known) || _types.ContainsKey(known + "Attribute") || _aliases.Contains(written))
                _gaps.Add($"{name} has the attribute [{written}], which could change the target graph.");
        }
        foreach (var p in parts.OfType<TypeDeclarationSyntax>().SelectMany(t => t.Members).OfType<PropertyDeclarationSyntax>())
            if (!IsTarget(p.Type) && p.Type.DescendantNodesAndSelf().OfType<SimpleNameSyntax>().Any(n => n.Identifier.Text == "Target" || _aliases.Contains(n.Identifier.Text)))
                _gaps.Add($"{name}.{p.Identifier.Text} is declared as {p.Type}, and whether that is a target was not determined.");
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
