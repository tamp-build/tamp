using System;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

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
/// What a generator can't see is the output of the other generators of the build: each is handed the
/// compilation as it was before any of them ran, so code that a generator completes (a
/// <c>[GeneratedRegex]</c> partial method) looks broken from here. The verify build therefore runs twice when
/// it finds such output: the first pass has the compiler write the generated files out, the second hands them
/// back as additional files under a directory named <see cref="GeneratedDirectory"/>, and the probe adds them
/// to the compilation before it asks for the errors.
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

    /// <summary>Reported when generated sources of an earlier pass were compiled in. The message is their count.</summary>
    public const string GeneratedId = "TAMPV002";

    /// <summary>The directory name that marks an additional file as another generator's output.</summary>
    public const string GeneratedDirectory = "tamp-verify-generated";

    private static readonly DiagnosticDescriptor Ran = new(
        RanId, "Compile probe ran", "tamp migrate --verify: every compiler error of this compilation follows as " + ErrorId,
        "Tamp.Migrate", DiagnosticSeverity.Info, isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor Error = new(
        ErrorId, "Compiler error (any stage)", "{0}: {1}",
        "Tamp.Migrate", DiagnosticSeverity.Info, isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor Generated = new(
        GeneratedId, "Generated sources compiled in", "{0}",
        "Tamp.Migrate", DiagnosticSeverity.Info, isEnabledByDefault: true);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var generated = context.AdditionalTextsProvider.Where(static text => IsGenerated(text.Path)).Collect();
        context.RegisterSourceOutput(context.CompilationProvider.Combine(generated), static (output, input) =>
        {
            var (compilation, generated) = input;
            output.ReportDiagnostic(Diagnostic.Create(Ran, Location.None));

            var added = ImmutableHashSet<SyntaxTree>.Empty;
            if (!generated.IsEmpty && compilation.SyntaxTrees.FirstOrDefault()?.Options is CSharpParseOptions options)
            {
                var trees = generated
                    .Select(text => (text.Path, Source: text.GetText(output.CancellationToken)))
                    .Where(file => file.Source is not null)
                    .Select(file => CSharpSyntaxTree.ParseText(file.Source!, options, file.Path, output.CancellationToken))
                    .ToList();
                compilation = compilation.AddSyntaxTrees(trees);
                added = trees.ToImmutableHashSet();
                output.ReportDiagnostic(Diagnostic.Create(Generated, Location.None, trees.Count));
            }

            foreach (var d in compilation.GetDiagnostics(output.CancellationToken))
            {
                // Effective severity: a warning the project promotes (TreatWarningsAsErrors) fails its build too.
                if (d.Severity != DiagnosticSeverity.Error) continue;
                output.ReportDiagnostic(Diagnostic.Create(Error, Where(d.Location, added), d.Id, d.GetMessage()));
            }
        });
    }

    private static bool IsGenerated(string path) =>
        path.Replace('\\', '/').IndexOf("/" + GeneratedDirectory + "/", StringComparison.Ordinal) >= 0;

    // An error in a tree this probe added is not in a tree of the compilation being built, so it is reported
    // by path and span rather than by tree.
    private static Location Where(Location location, ImmutableHashSet<SyntaxTree> added)
    {
        if (!location.IsInSource) return Location.None;
        if (!added.Contains(location.SourceTree!)) return location;
        var span = location.GetLineSpan();
        return Location.Create(span.Path, location.SourceSpan, span.Span);
    }
}
