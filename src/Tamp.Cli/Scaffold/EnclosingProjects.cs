using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Extensions.FileSystemGlobbing;

namespace Tamp.Cli.Scaffold;

/// <summary>
/// Finds the C# projects that would compile the scaffolded <c>build/Build.cs</c> as their own code (#284): an SDK-style
/// project compiles every <c>.cs</c> file below its directory, and nothing in <c>build/</c> can prevent that.
/// </summary>
/// <remarks>
/// It reads the project file and does not evaluate it, so <c>Condition</c>s and values set in other imports are not
/// seen. The result is advice, never a reason to refuse.
/// </remarks>
internal static class EnclosingProjects
{
    /// <summary>A project that picks up <c>build/</c>, and the element that stops it.</summary>
    internal sealed record Finding(string ProjectPath, string BuildCs, XElement Fix);

    /// <summary>
    /// The projects in <paramref name="directory"/>, where <c>build/</c> goes, and in its parents up to
    /// <paramref name="repositoryRoot"/>.
    /// </summary>
    internal static List<Finding> ThatCompileTheBuild(AbsolutePath directory, AbsolutePath repositoryRoot)
    {
        var findings = new List<Finding>();
        for (var current = directory; current is not null; current = current.Parent)
        {
            var build = Path.GetRelativePath(current.Value, Path.Combine(directory.Value, "build")).Replace('\\', '/');
            foreach (var project in Directory.GetFiles(current.Value, "*.csproj").Order(StringComparer.Ordinal))
                if (Compiles(project, build + "/Build.cs"))
                    findings.Add(new Finding(project, build + "/Build.cs", Fix(build)));
            if (Path.GetRelativePath(repositoryRoot.Value, current.Value) == ".") break;
        }
        return findings;
    }

    // Not <Compile Remove>: that leaves build/bin and build/obj in the project's None items, and in a web project in
    // its Content, which `dotnet publish` copies.
    private static XElement Fix(string build) => new("PropertyGroup",
        new XElement("DefaultItemExcludes", $"$(DefaultItemExcludes);{build}/**"));

    private static bool Compiles(string projectPath, string buildCs)
    {
        if (Load(projectPath) is not { } project || !IsSdkStyle(project)) return false;

        var props = Load(FindAbove(projectPath, "Directory.Build.props"));
        var targets = Load(FindAbove(projectPath, "Directory.Build.targets"));

        // The last one set wins, as in MSBuild.
        foreach (var name in new[] { "EnableDefaultItems", "EnableDefaultCompileItems" })
            if (new[] { props, project, targets }.SelectMany(f => Elements(f, name)).LastOrDefault() is { } value
                && value.Value.Trim().Equals("false", StringComparison.OrdinalIgnoreCase))
                return false;

        var excludes = new[] { props, project, targets }
            .SelectMany(f => Elements(f, "DefaultItemExcludes").Concat(Elements(f, "DefaultItemExcludesInProjectFolder")))
            .Select(e => e.Value)
            // A Remove in Directory.Build.props runs before the SDK adds the files, and removes nothing.
            .Concat(new[] { project, targets }.SelectMany(f => Elements(f, "Compile")).Select(e => e.Attribute("Remove")?.Value ?? ""));
        return !excludes.SelectMany(e => e.Split(';')).Any(pattern => Matches(pattern, buildCs));
    }

    private static bool Matches(string pattern, string path)
    {
        pattern = pattern.Trim().Replace('\\', '/').Replace("$(MSBuildProjectDirectory)/", "").Replace("$(MSBuildThisFileDirectory)", "");
        if (pattern.StartsWith("./", StringComparison.Ordinal)) pattern = pattern[2..];
        return pattern.Length > 0 && !pattern.Contains("$(", StringComparison.Ordinal)
            && new Matcher(StringComparison.OrdinalIgnoreCase).AddInclude(pattern).Match(path).HasMatches;
    }

    private static bool IsSdkStyle(XElement project) => project.Attribute("Sdk") is not null
        || Elements(project, "Sdk").Any() || Elements(project, "Import").Any(i => i.Attribute("Sdk") is not null);

    // By local name: a project may still carry the old MSBuild namespace.
    private static IEnumerable<XElement> Elements(XElement? file, string name)
        => file?.Descendants().Where(e => e.Name.LocalName == name) ?? [];

    private static string? FindAbove(string projectPath, string fileName)
    {
        for (var d = Path.GetDirectoryName(projectPath); d is not null; d = Path.GetDirectoryName(d))
            if (File.Exists(Path.Combine(d, fileName))) return Path.Combine(d, fileName);
        return null;
    }

    private static XElement? Load(string? path)
    {
        try { return path is null ? null : XDocument.Load(path).Root; }
        catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException) { return null; }
    }
}
