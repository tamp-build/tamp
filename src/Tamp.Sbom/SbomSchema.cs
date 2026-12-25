using System.Text.Json.Serialization;

namespace Tamp.Sbom;

/// <summary>
/// Base of the CycloneDX records. A member of the input with no property here is held in
/// <see cref="AdditionalProperties"/> and written back unchanged, so reading and writing a BOM does not lose what its
/// producer wrote (tamp#252).
/// </summary>
public abstract record CycloneDxObject
{
    // Defaults of the records below are enforced in the accessors, not left to an initializer: before .NET 11,
    // System.Text.Json's source generator overwrites an initialized member with default(T) when the JSON does not have
    // it. An absent analysis.state then read as Resolved, the first enum member (tamp#166, tamp#253).

    private protected CycloneDxObject() { }

    /// <summary>Members of this object that have no property of their own, as raw JSON; null when there are none.</summary>
    /// <remarks>
    /// <c>set</c>, not <c>init</c>: System.Text.Json binds init-only members through a constructor, which extension
    /// data cannot do, and then fails for the whole document.
    /// </remarks>
    [JsonExtensionData]
    public Dictionary<string, System.Text.Json.JsonElement>? AdditionalProperties { get; set; }
}

/// <summary>
/// CycloneDX 1.6 BOM root object. The whole document deserialises to this.
/// </summary>
public sealed record CycloneDxBom : CycloneDxObject
{
    private readonly string? _bomFormat;

    public string BomFormat
    {
        get => _bomFormat ?? "CycloneDX";
        init => _bomFormat = value;
    }

    private readonly string? _specVersion;

    public string SpecVersion
    {
        get => _specVersion ?? "1.6";
        init => _specVersion = value;
    }

    /// <summary>RFC 4122 urn:uuid: identifier for this specific BOM instance.</summary>
    public string? SerialNumber { get; init; }

    /// <summary>BOM-document version (not the SBOM spec version). Increment when republishing the same SBOM with corrections.</summary>
    public int? Version { get; init; }

    public CycloneDxMetadata? Metadata { get; init; }
    public IReadOnlyList<CycloneDxComponent>? Components { get; init; }
    public IReadOnlyList<CycloneDxDependency>? Dependencies { get; init; }
    public IReadOnlyList<CycloneDxVulnerability>? Vulnerabilities { get; init; }
    public IReadOnlyList<CycloneDxProperty>? Properties { get; init; }
}

/// <summary>CycloneDX 1.6 metadata block. When/who/what produced this BOM.</summary>
public sealed record CycloneDxMetadata : CycloneDxObject
{
    public DateTimeOffset? Timestamp { get; init; }

    /// <summary>The root component (the thing being described).</summary>
    public CycloneDxComponent? Component { get; init; }

    public IReadOnlyList<CycloneDxProperty>? Properties { get; init; }
}

/// <summary>CycloneDX 1.6 component. Library, application, container, etc.</summary>
public sealed record CycloneDxComponent : CycloneDxObject
{
    [JsonPropertyName("bom-ref")]
    public string? BomRef { get; init; }

    private readonly string? _type;

    /// <summary>Component type. CycloneDX-defined values: application, framework, library, container, platform, operating-system, device, device-driver, firmware, file, machine-learning-model, data, cryptographic-asset.</summary>
    public string Type
    {
        get => _type ?? "library";
        init => _type = value;
    }

    private readonly string? _name;

    public string Name
    {
        get => _name ?? "";
        init => _name = value;
    }

    public string? Version { get; init; }
    public string? Group { get; init; }
    public string? Description { get; init; }
    public string? Scope { get; init; }

    /// <summary>Package URL (purl) — the canonical cross-ecosystem identifier.</summary>
    public string? Purl { get; init; }

    public IReadOnlyList<CycloneDxHash>? Hashes { get; init; }
    public IReadOnlyList<CycloneDxLicenseChoice>? Licenses { get; init; }
    public IReadOnlyList<CycloneDxComponent>? Components { get; init; }
    public IReadOnlyList<CycloneDxProperty>? Properties { get; init; }
}

/// <summary>CycloneDX 1.6 hash (algorithm + hex content). Algorithm is a free-form string per spec ("SHA-256", "SHA3-384", "BLAKE2b-256", ...).</summary>
public sealed record CycloneDxHash : CycloneDxObject
{
    private readonly string? _alg;

    public string Alg
    {
        get => _alg ?? "";
        init => _alg = value;
    }

    private readonly string? _content;

    public string Content
    {
        get => _content ?? "";
        init => _content = value;
    }
}

/// <summary>CycloneDX 1.6 license choice — either a structured license or a free-form SPDX expression.</summary>
public sealed record CycloneDxLicenseChoice : CycloneDxObject
{
    public CycloneDxLicense? License { get; init; }

    /// <summary>SPDX license expression (e.g., "MIT OR Apache-2.0"). Mutually exclusive with License.</summary>
    public string? Expression { get; init; }
}

/// <summary>CycloneDX 1.6 structured license.</summary>
public sealed record CycloneDxLicense : CycloneDxObject
{
    public string? Id { get; init; }
    public string? Name { get; init; }
    public string? Url { get; init; }
}

/// <summary>CycloneDX 1.6 dependency edge. The ref is the dependent; dependsOn lists what it depends on (by bom-ref).</summary>
public sealed record CycloneDxDependency : CycloneDxObject
{
    private readonly string? _ref;

    public string Ref
    {
        get => _ref ?? "";
        init => _ref = value;
    }

    public IReadOnlyList<string>? DependsOn { get; init; }
}

/// <summary>CycloneDX 1.6 vulnerability record. Carries the CVE/advisory plus inline VEX analysis.</summary>
public sealed record CycloneDxVulnerability : CycloneDxObject
{
    [JsonPropertyName("bom-ref")]
    public string? BomRef { get; init; }

    private readonly string? _id;

    /// <summary>Vulnerability identifier (CVE-YYYY-NNNN, GHSA-..., etc.). Empty when the BOM gives none.</summary>
    [JsonIgnore]
    public string Id
    {
        get => _id ?? "";
        init => _id = value;
    }

    /// <summary>What is read and written for <see cref="Id"/>, which CycloneDX does not require: absent stays absent.</summary>
    [JsonInclude]
    [JsonPropertyName("id")]
    internal string? IdRaw
    {
        get => _id;
        init => _id = value;
    }

    public CycloneDxVulnerabilitySource? Source { get; init; }
    public IReadOnlyList<CycloneDxVulnerabilityRating>? Ratings { get; init; }
    public IReadOnlyList<int>? Cwes { get; init; }
    public string? Description { get; init; }
    public string? Detail { get; init; }
    public string? Recommendation { get; init; }
    public IReadOnlyList<CycloneDxVulnerabilityAffects>? Affects { get; init; }

    /// <summary>VEX analysis: is this CVE actually exploitable in our build, and why/why-not.</summary>
    public CycloneDxVulnerabilityAnalysis? Analysis { get; init; }

    public DateTimeOffset? Created { get; init; }
    public DateTimeOffset? Published { get; init; }
    public DateTimeOffset? Updated { get; init; }
}

/// <summary>CycloneDX 1.6 vulnerability source (where the advisory came from).</summary>
public sealed record CycloneDxVulnerabilitySource : CycloneDxObject
{
    public string? Name { get; init; }
    public string? Url { get; init; }
}

/// <summary>CycloneDX 1.6 vulnerability rating. CVSS or scanner-specific severity.</summary>
public sealed record CycloneDxVulnerabilityRating : CycloneDxObject
{
    public CycloneDxVulnerabilitySource? Source { get; init; }
    public double? Score { get; init; }

    private readonly CycloneDxSeverity? _severity;

    /// <summary>The severity, or <see cref="CycloneDxSeverity.Unknown"/> when the rating has none.</summary>
    [JsonIgnore]
    public CycloneDxSeverity Severity
    {
        get => _severity ?? CycloneDxSeverity.Unknown;
        init => _severity = value;
    }

    /// <summary>The severity exactly as the BOM has it, or null when it has none. This is what is written.</summary>
    [JsonInclude]
    [JsonPropertyName("severity")]
    public CycloneDxSeverity? SeverityRaw
    {
        get => _severity;
        init => _severity = value;
    }

    /// <summary>Scoring method (e.g., "CVSSv31", "OWASP", "other").</summary>
    public string? Method { get; init; }

    /// <summary>Vector string (e.g., a CVSS vector).</summary>
    public string? Vector { get; init; }
}

/// <summary>CycloneDX 1.6 vulnerability affects entry. Which component (by bom-ref) is affected, and at which versions.</summary>
public sealed record CycloneDxVulnerabilityAffects : CycloneDxObject
{
    private readonly string? _ref;

    public string Ref
    {
        get => _ref ?? "";
        init => _ref = value;
    }

    public IReadOnlyList<CycloneDxVulnerabilityVersion>? Versions { get; init; }
}

/// <summary>CycloneDX 1.6 vulnerability version constraint.</summary>
public sealed record CycloneDxVulnerabilityVersion : CycloneDxObject
{
    public string? Version { get; init; }
    public string? Range { get; init; }
    public string? Status { get; init; }
}

/// <summary>CycloneDX 1.6 VEX analysis block. The exploitability decision for this vulnerability in this BOM's context.</summary>
public sealed record CycloneDxVulnerabilityAnalysis : CycloneDxObject
{
    private readonly CycloneDxVexState? _state;

    /// <summary>
    /// The decision, or <see cref="CycloneDxVexState.InTriage"/> when nobody has stated one. CycloneDX does not require
    /// a state; <see cref="StateRaw"/> tells the two apart.
    /// </summary>
    [JsonIgnore]
    public CycloneDxVexState State
    {
        get => _state ?? CycloneDxVexState.InTriage;
        init => _state = value;
    }

    /// <summary>The state exactly as the BOM has it, or null when it has none. This is what is written.</summary>
    [JsonInclude]
    [JsonPropertyName("state")]
    public CycloneDxVexState? StateRaw
    {
        get => _state;
        init => _state = value;
    }

    public CycloneDxVexJustification? Justification { get; init; }
    public IReadOnlyList<CycloneDxVexResponse>? Response { get; init; }
    public string? Detail { get; init; }
}

/// <summary>CycloneDX 1.6 generic name/value property bag.</summary>
public sealed record CycloneDxProperty : CycloneDxObject
{
    private readonly string? _name;

    public string Name
    {
        get => _name ?? "";
        init => _name = value;
    }

    public string? Value { get; init; }
}
