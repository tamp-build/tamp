namespace Tamp.DotNetCoverage.V18;

/// <summary>
/// Output formats supported by <c>dotnet-coverage</c>.
/// </summary>
public enum CoverageFormat
{
    /// <summary>Microsoft binary coverage format (.coverage). Default. Opens in Visual Studio.</summary>
    Coverage,

    /// <summary>Microsoft XML coverage format.</summary>
    Xml,

    /// <summary>Cobertura XML format. The Sonar integration path.</summary>
    Cobertura,

    /// <summary>
    /// Not a format <c>dotnet-coverage</c> can write: using it throws. For LCOV, convert a Cobertura report with
    /// <c>Tamp.ReportGenerator.V5</c>, or collect with <c>Tamp.Coverlet.V6</c>.
    /// </summary>
    [Obsolete(CoverageFormatExtensions.NoLcov)]
    Lcov,
}

internal static class CoverageFormatExtensions
{
    internal const string NoLcov =
        "dotnet-coverage cannot write LCOV. Convert a Cobertura report with Tamp.ReportGenerator.V5, or collect with Tamp.Coverlet.V6.";

    public static string ToFlagValue(this CoverageFormat format) => format switch
    {
        CoverageFormat.Coverage => "coverage",
        CoverageFormat.Xml => "xml",
        CoverageFormat.Cobertura => "cobertura",
#pragma warning disable CS0618 // The member exists only so that old build scripts get this message.
        // `merge` refuses it, but `collect` exits 0 and writes a binary .coverage file under the name asked for.
        CoverageFormat.Lcov => throw new NotSupportedException(NoLcov),
#pragma warning restore CS0618
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unknown coverage format."),
    };
}
