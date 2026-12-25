using System;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis.Diagnostics;
using Tamp.Analyzers;
using Xunit;

namespace Tamp.Analyzers.Tests;

/// <summary>An IDE opens a rule's help link when its id is clicked, so the page has to be there (#247).</summary>
public sealed class HelpLinkTests
{
    private const string Main = "https://github.com/tamp-build/tamp/blob/main/";

    [Fact]
    public void Every_Rule_Links_To_A_Page_In_This_Repository_And_Is_In_The_Wiki()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Tamp.slnx"))) root = root.Parent;
        Assert.NotNull(root);

        var rules = typeof(UnobservedCommandPlanAnalyzer).Assembly.GetTypes()
            .Where(t => !t.IsAbstract && t.IsSubclassOf(typeof(DiagnosticAnalyzer)) && !t.IsSubclassOf(typeof(DiagnosticSuppressor)))
            .SelectMany(t => ((DiagnosticAnalyzer)Activator.CreateInstance(t)!).SupportedDiagnostics)
            .ToList();
        Assert.NotEmpty(rules);

        var wiki = File.ReadAllText(Path.Combine(root!.FullName, "docs", "wiki", "Tamp-Analyzers.md"));
        Assert.All(rules, rule =>
        {
            Assert.StartsWith(Main, rule.HelpLinkUri);
            var page = Path.Combine(root.FullName, rule.HelpLinkUri[Main.Length..]);
            Assert.True(File.Exists(page), $"{rule.Id}: {page} does not exist");
            Assert.StartsWith($"# {rule.Id} ", File.ReadAllText(page));
            Assert.Contains($"| [{rule.Id}](#{rule.Id.ToLowerInvariant()}) |", wiki);
            Assert.Contains($"## {rule.Id} ", wiki);
        });
    }
}
