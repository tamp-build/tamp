using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Tamp.Scaffold;

namespace Tamp.Cli.Scaffold.Probes;

/// <summary>
/// Finds the one .NET solution of a repository: at its root (preferring <c>.slnx</c>
/// per ADR 0006 — .NET 10 uses SLNX, not SLN), else below it, with the search
/// <c>[Solution]</c> does at run time. If there is exactly one, it becomes
/// <see cref="ScaffoldContext.Solution"/>. With none the slot stays empty and the CLI says so.
/// With several it stays empty too, and the CLI asks for <c>--solution</c> (#273).
/// </summary>
public sealed class DotnetSolutionProbe : IRepoProbe
{
    /// <summary>Probe-data key: the solutions to choose from, one path per line, when there are several.</summary>
    internal const string CandidatesKey = "dotnet.solution.candidates";

    // A repository can hold hundreds (test assets); the message needs a few.
    private const int MaxCandidates = 10;

    public void Probe(AbsolutePath repoRoot, ScaffoldContextBuilder ctx)
    {
        var root = repoRoot.Value;

        // .slnx first (modern). .sln second (back-compat for repos that haven't migrated).
        var slnx = Directory.GetFiles(root, "*.slnx", SearchOption.TopDirectoryOnly);
        var sln  = Directory.GetFiles(root, "*.sln",  SearchOption.TopDirectoryOnly);

        if (slnx.Length + sln.Length == 0)
        {
            var below = SolutionAttribute.FindInSubtree(repoRoot).Take(MaxCandidates).Select(p => p.Value).ToList();
            if (below.Count == 1) { ctx.Solution = AbsolutePath.Create(below[0]); return; }
            slnx = [.. below.Where(p => p.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase))];
            sln = [.. below.Except(slnx)];
        }
        // Single .slnx at the root wins outright. If zero .slnx but a single .sln, use that.
        // Anything else (multi-slnx, multi-sln, or mixed) — leave the slot null.
        else if (slnx.Length == 1 || (slnx.Length == 0 && sln.Length == 1))
        {
            ctx.Solution = AbsolutePath.Create(slnx.Concat(sln).First());
            return;
        }

        // Diagnostics for the user via ProbeData — the CLI surfaces these.
        if (slnx.Length + sln.Length > 0)
        {
            ctx.Set("dotnet.solution.detection", $"multiple-solutions ({slnx.Length} .slnx, {sln.Length} .sln)");
            IEnumerable<string> candidates = slnx.Concat(sln).Order(StringComparer.Ordinal).Take(MaxCandidates);
            ctx.Set(CandidatesKey, string.Join('\n', candidates));
        }
        else
            ctx.Set("dotnet.solution.detection", "no-solution-found");
    }
}
