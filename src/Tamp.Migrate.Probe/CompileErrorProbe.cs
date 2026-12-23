using Microsoft.CodeAnalysis;

namespace Tamp.Migrate.Probe;

/// <summary>
/// Reports every compiler error of the compilation it runs in, as an informational diagnostic that carries
/// the original id, message and location.
///
/// Why a generator: the command-line compiler reports in stages. It prints syntax errors and stops; then
/// declaration errors (unresolved usings, base types, member signatures) and stops; only then does it bind
/// method bodies. A migrated build has declaration errors, so a plain <c>dotnet build</c> shows a fraction of
/// what is wrong (NSwag: 65 of 118), and the rest appears one layer at a time. Generators run after parsing
/// and before the declaration gate, with the whole <see cref="Compilation"/> in hand, and
/// <see cref="Compilation.GetDiagnostics(System.Threading.CancellationToken)"/> has no stages.
///
/// The diagnostics are <see cref="DiagnosticSeverity.Info"/>: they reach the compiler's error log
/// (<c>-errorlog</c>, SARIF) and never change whether the build passes.
/// </summary>
[Generator]
public sealed class CompileErrorProbe : IIncrementalGenerator
{
    /// <summary>Reported once per compile: the probe ran, so the relayed list is the complete one.</summary>
    public const string RanId = "TAMPV000";

    /// <summary>One per compiler error. The message is <c>&lt;id&gt;: &lt;the compiler's message&gt;</c>.</summary>
    public const string ErrorId = "TAMPV001";

    private static readonly DiagnosticDescriptor Ran = new(
        RanId, "Compile probe ran", "tamp migrate --verify: every compiler error of this compilation follows as " + ErrorId,
        "Tamp.Migrate", DiagnosticSeverity.Info, isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor Error = new(
        ErrorId, "Compiler error (any stage)", "{0}: {1}",
        "Tamp.Migrate", DiagnosticSeverity.Info, isEnabledByDefault: true);

    public void Initialize(IncrementalGeneratorInitializationContext context) =>
        context.RegisterSourceOutput(context.CompilationProvider, static (output, compilation) =>
        {
            output.ReportDiagnostic(Diagnostic.Create(Ran, Location.None));
            foreach (var d in compilation.GetDiagnostics(output.CancellationToken))
            {
                // Effective severity: a warning the project promotes (TreatWarningsAsErrors) fails its build too.
                if (d.Severity != DiagnosticSeverity.Error) continue;
                var where = d.Location.IsInSource ? d.Location : Location.None;
                output.ReportDiagnostic(Diagnostic.Create(Error, where, d.Id, d.GetMessage()));
            }
        });
}
