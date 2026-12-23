namespace Tamp.Sarif;

public sealed partial record SarifRun
{
    /// <summary>
    /// The severity of <paramref name="result"/> under SARIF 2.1.0 §3.27.10. This is the one to
    /// count, gate and report on: many tools, OpenGrep and Semgrep among them, write severity only
    /// on the rule, and <see cref="SarifResult.Level"/> cannot see the rule.
    /// </summary>
    /// <remarks>
    /// In order: the result's own <c>level</c>; <see cref="SarifLevel.None"/> when <c>kind</c> is
    /// anything but <c>fail</c>; the level in a matching <c>ruleConfigurationOverrides</c> entry of
    /// the result's invocation; the rule's <c>defaultConfiguration.level</c>; and
    /// <see cref="SarifLevel.Warning"/> when none of those says anything.
    /// </remarks>
    /// <param name="result">A result of this run. Its rule is looked up in this run's tool.</param>
    /// <exception cref="ArgumentNullException"><paramref name="result"/> is null.</exception>
    public SarifLevel EffectiveLevel(SarifResult result)
    {
        if (result is null) throw new ArgumentNullException(nameof(result));

        if (result.LevelRaw is { } own) return own;
        if (result.Kind is { } kind && !string.Equals(kind, "fail", StringComparison.OrdinalIgnoreCase))
            return SarifLevel.None;

        if (FindRule(result) is not { } rule) return SarifLevel.Warning;
        return OverriddenLevel(result, rule)
            ?? rule.DefaultConfiguration?.LevelRaw
            ?? SarifLevel.Warning;
    }

    /// <summary>
    /// The metadata of the rule <paramref name="result"/> violates, from the driver or from an
    /// extension, or null when the log does not carry it.
    /// </summary>
    /// <remarks>
    /// The lookup is the one in SARIF 2.1.0 §3.52.3: by index, or by guid, in the component the
    /// result names (the driver when it names none). When that finds nothing it falls back to the
    /// rule id. The specification does not ask for that fallback, but OpenGrep and Semgrep write
    /// only a <c>ruleId</c>, and without it their severities could not be read at all. A
    /// hierarchical id such as <c>CA5350/md5</c> matches the rule <c>CA5350</c> (§3.27.5).
    /// </remarks>
    /// <param name="result">A result of this run.</param>
    /// <exception cref="ArgumentNullException"><paramref name="result"/> is null.</exception>
    public SarifRule? FindRule(SarifResult result)
    {
        if (result is null) throw new ArgumentNullException(nameof(result));

        return FindRule(
            result.Rule?.ToolComponent,
            result.Rule?.Index is >= 0 and var index ? index : result.RuleIndex,
            result.Rule?.Guid,
            result.Rule?.Id ?? result.RuleId);
    }

    private SarifRule? FindRule(SarifToolComponentReference? componentReference, int? index, string? guid, string? id)
    {
        var component = FindComponent(componentReference);

        if (component?.Rules is { } rules)
        {
            if (index is >= 0 and var i && i < rules.Count) return rules[i];
            if (guid is not null && rules.FirstOrDefault(r => SameGuid(r?.Guid, guid)) is { } byGuid) return byGuid;
        }

        // By id: the named component first, then everything else the tool declares.
        SarifToolComponent?[] candidates = [component, Tool.Driver, .. Tool.Extensions ?? []];
        for (var candidateId = id; !string.IsNullOrEmpty(candidateId); candidateId = ParentId(candidateId))
        {
            foreach (var candidate in candidates)
            {
                if (candidate?.Rules?.FirstOrDefault(r => string.Equals(r?.Id, candidateId, StringComparison.Ordinal)) is { } byId)
                    return byId;
            }
        }

        return null;
    }

    /// <summary>toolComponent lookup, §3.54.2. Null when the reference points at nothing.</summary>
    private SarifToolComponent? FindComponent(SarifToolComponentReference? reference)
    {
        if (reference?.Index is >= 0 and var index)
            return Tool.Extensions is { } extensions && index < extensions.Count ? extensions[index] : null;
        if (reference?.Guid is not { } guid || SameGuid(Tool.Driver.Guid, guid)) return Tool.Driver;
        return Tool.Extensions?.FirstOrDefault(e => SameGuid(e?.Guid, guid));
    }

    /// <summary>The level set for <paramref name="rule"/> by the result's invocation, if any.</summary>
    private SarifLevel? OverriddenLevel(SarifResult result, SarifRule rule)
    {
        if (Invocations is not { Count: > 0 } invocations) return null;

        // §3.48.6: with a single invocation, an absent index means that one.
        var index = result.Provenance?.InvocationIndex ?? (invocations.Count == 1 ? 0 : -1);
        if (index < 0 || index >= invocations.Count) return null;

        // Compared by reference, not value: two rules of one tool may be equal in content.
        return invocations[index]?.RuleConfigurationOverrides?
            .FirstOrDefault(o => o?.Descriptor is { } d
                && ReferenceEquals(FindRule(d.ToolComponent, d.Index, d.Guid, d.Id), rule))?
            .Configuration?.LevelRaw;
    }

    private static bool SameGuid(string? left, string right)
        => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    /// <summary>"a/b/c" → "a/b"; null at the top.</summary>
    private static string? ParentId(string id)
        => id.LastIndexOf('/') is > 0 and var slash ? id[..slash] : null;
}
