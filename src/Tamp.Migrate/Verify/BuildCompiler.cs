using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Tamp.Migrate.Verify;

/// <summary>
/// One compiler error as the compiler located it. <c>File</c> is an absolute path, or null when the error has
/// no source location. Lines and columns are 1-based and <c>EndColumn</c> is exclusive; all 0 with no location.
/// </summary>
internal sealed record CompilerError(string? File, int Line, int Column, int EndLine, int EndColumn, string Id, string Message);

/// <summary>What compiling a build project produced.</summary>
internal sealed record CompileResult
{
    /// <summary>The build exited 0: the project compiles.</summary>
    public required bool Succeeded { get; init; }

    /// <summary>The compiler's errors. Empty when <see cref="Succeeded"/>, and when the build failed before compiling.</summary>
    public IReadOnlyList<CompilerError> Errors { get; init; } = [];

    /// <summary>False when <see cref="Errors"/> is only what the compiler reported before it stopped early.</summary>
    public bool Complete { get; init; } = true;

    /// <summary>When the build failed with no compiler error to show for it: what it said instead.</summary>
    public IReadOnlyList<string> BuildErrors { get; init; } = [];
}

/// <summary>
/// Compiles a build project. The seam between <c>--verify</c>'s attribution, which is pure, and the process
/// that produces the errors: tests attribute canned or in-process diagnostics with no SDK and no network.
/// </summary>
internal interface IBuildCompiler
{
    /// <param name="projectPath">Absolute path of the build project.</param>
    CompileResult Compile(string projectPath);
}

/// <summary>
/// The real compile: <c>dotnet build</c> on the build project, with two things injected through
/// <c>CustomAfterMicrosoftCommonTargets</c> and nothing written into the repository. <c>ErrorLog</c> makes the
/// compiler write its diagnostics as SARIF (file, span, id, message, no console text to parse), one log per
/// project and target framework. The <see cref="Probe"/> generator makes that log complete: csc stops at
/// declaration errors before it binds method bodies, and the probe reports every error at every stage.
/// </summary>
internal sealed class DotnetBuildCompiler : IBuildCompiler
{
    private const string ProbeResource = "Tamp.Migrate.Probe.dll";

    // Set by an outer `dotnet` (dotnet run, dotnet test, a build that shells out to this tool) for its own SDK.
    // Inherited, they point the build below at that SDK's MSBuild even when the repository's global.json picks another.
    private static readonly string[] InheritedMSBuildVariables = ["MSBuildSDKsPath", "MSBuildExtensionsPath", "MSBUILD_EXE_PATH"];

    public CompileResult Compile(string projectPath)
    {
        var projectDirectory = Path.GetDirectoryName(projectPath)!;
        if (ExecutableLocator.Current.ResolveDotnet(projectDirectory) is not { } dotnet)
            return NotBuilt("dotnet wasn't found (not the running host, not under DOTNET_ROOT, not on PATH), so the build project can't be compiled.");

        var scratch = Directory.CreateTempSubdirectory("tamp-migrate-verify-").FullName;
        try
        {
            var targets = Path.Combine(scratch, "verify.targets");
            File.WriteAllText(targets, Targets);
            File.WriteAllBytes(Path.Combine(scratch, ProbeResource), Probe());

            var psi = new ProcessStartInfo(dotnet)
            {
                WorkingDirectory = projectDirectory, // the repository's global.json picks the SDK
                RedirectStandardInput = true, // closed below: the build must not read what this tool was given (an MCP stream, say)
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var a in Arguments(projectPath, targets)) psi.ArgumentList.Add(a);
            foreach (var name in InheritedMSBuildVariables) psi.Environment.Remove(name);

            int exitCode;
            string output;
            try
            {
                using var process = Process.Start(psi)!;
                process.StandardInput.Close();
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                process.WaitForExit();
                exitCode = process.ExitCode;
                output = stdout.GetAwaiter().GetResult() + "\n" + stderr.GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                return NotBuilt($"dotnet build couldn't be started ({ex.Message}).");
            }

            if (exitCode == 0) return new CompileResult { Succeeded = true };

            var logs = Directory.EnumerateFiles(scratch, "*.sarif").OrderBy(f => f, StringComparer.Ordinal).Select(File.ReadAllText);
            var (errors, complete) = SarifErrorLog.Merge(logs.Select(SarifErrorLog.Read));
            return errors.Count > 0
                ? new CompileResult { Succeeded = false, Errors = errors, Complete = complete }
                : new CompileResult { Succeeded = false, Complete = false, BuildErrors = BuildErrors(output, exitCode) };
        }
        finally
        {
            try { Directory.Delete(scratch, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the OS temp directory; best effort */ }
        }
    }

    /// <summary>
    /// <c>dotnet build &lt;project&gt;</c> plus the injected targets. No compiler server: it would keep the probe
    /// assembly loaded, and locked, after this process has deleted its scratch directory. No MSBuild node reuse:
    /// a worker node that outlives the build keeps the output pipes this process is reading open.
    /// </summary>
    internal static IReadOnlyList<string> Arguments(string projectPath, string targetsPath) =>
    [
        "build", projectPath, "-nologo", "-v:q", "-nodeReuse:false",
        "-p:UseSharedCompilation=false", "-p:CustomAfterMicrosoftCommonTargets=" + Escape(targetsPath),
    ];

    /// <summary>
    /// Imported at the end of Microsoft.Common.targets by every project of the build (the property is global, so
    /// it reaches project references too). The log name is per project and framework, so a multi-targeted build
    /// or a referenced project doesn't overwrite another's log.
    /// </summary>
    internal const string Targets = """
        <Project>
          <PropertyGroup>
            <ErrorLog>$(MSBuildThisFileDirectory)$(MSBuildProjectName)-$(TargetFramework)-$([System.Guid]::NewGuid().ToString('N')).sarif,version=2.1</ErrorLog>
          </PropertyGroup>
          <ItemGroup>
            <Analyzer Include="$(MSBuildThisFileDirectory)Tamp.Migrate.Probe.dll" />
          </ItemGroup>
        </Project>

        """;

    /// <summary>The embedded probe generator (src/Tamp.Migrate.Probe), as bytes to write beside the targets file.</summary>
    internal static byte[] Probe()
    {
        using var stream = typeof(DotnetBuildCompiler).Assembly.GetManifestResourceStream(ProbeResource)
            ?? throw new InvalidOperationException($"{ProbeResource} isn't embedded in Tamp.Migrate.");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    // MSBuild reads `;` and `,` in a -p: value as separators between properties, and `%XX` as an escape.
    private static string Escape(string value) =>
        value.Replace("%", "%25", StringComparison.Ordinal).Replace(";", "%3B", StringComparison.Ordinal).Replace(",", "%2C", StringComparison.Ordinal);

    private static CompileResult NotBuilt(string why) => new() { Succeeded = false, Complete = false, BuildErrors = [why] };

    private static readonly Regex ErrorLine = new(@"(?<![\w.])error\s+(?<id>[A-Za-z]+\d+)\s*:\s*(?<text>.*?)(?:\s+\[[^\]]+\])?$",
        RegexOptions.Multiline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    /// <summary>
    /// A build that failed without a compiler error failed before compiling: restore (NU1101), the SDK
    /// (NETSDK1045), MSBuild itself. Those aren't in the compiler's log, so this is the one place console text is
    /// read, and only to tell the person why nothing was counted.
    /// </summary>
    internal static IReadOnlyList<string> BuildErrors(string output, int exitCode)
    {
        var lines = ErrorLine.Matches(output.ReplaceLineEndings("\n"))
            .Select(m => $"{m.Groups["id"].Value}: {m.Groups["text"].Value.Trim()}")
            .Distinct(StringComparer.Ordinal)
            .Take(20)
            .ToList();
        if (lines.Count > 0) return lines;
        var tail = output.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).TakeLast(5);
        return [$"dotnet build exited {exitCode} with no compiler error in its log.", .. tail];
    }
}

/// <summary>Reads a compiler error log (<c>-errorlog</c>, SARIF 2.1) written during a verify build.</summary>
internal static class SarifErrorLog
{
    // Tamp.Migrate.Probe's ids (CompileErrorProbe.RanId / ErrorId). That assembly targets netstandard2.0 and
    // loads into the compiler, not into this tool, so the ids are repeated here; a test keeps them in step.
    internal const string ProbeRanId = "TAMPV000";
    internal const string ProbeErrorId = "TAMPV001";

    /// <param name="Reported">What the compiler itself reported as an error: its current stage only, plus analyzers.</param>
    /// <param name="Probed">Every error of the compilation, relayed by the probe.</param>
    /// <param name="ProbeRan">The probe ran in this compile, so <paramref name="Probed"/> is the whole list.</param>
    internal sealed record Log(IReadOnlyList<CompilerError> Reported, IReadOnlyList<CompilerError> Probed, bool ProbeRan);

    public static Log Read(string sarif)
    {
        var reported = new List<CompilerError>();
        var probed = new List<CompilerError>();
        var ran = false;
        JsonDocument document;
        try { document = JsonDocument.Parse(sarif); }
        catch (JsonException) { return new Log(reported, probed, ran); } // a compiler killed mid-write: no errors from this log
        using var _ = document;

        foreach (var result in Array(document.RootElement, "runs").SelectMany(r => Array(r, "results")))
        {
            var id = Text(result, "ruleId") ?? "";
            var message = Text(Object(result, "message"), "text") ?? "";
            var (file, line, column, endLine, endColumn) = Location(result);

            if (id == ProbeRanId) ran = true;
            else if (id == ProbeErrorId)
            {
                // "<id>: <the compiler's message>"
                var colon = message.IndexOf(": ", StringComparison.Ordinal);
                if (colon > 0) probed.Add(new CompilerError(file, line, column, endLine, endColumn, message[..colon], message[(colon + 2)..]));
            }
            else if (Text(result, "level") == "error")
                reported.Add(new CompilerError(file, line, column, endLine, endColumn, id, message));
        }
        return new Log(reported, probed, ran);
    }

    /// <summary>
    /// One list for the whole build. Where the probe ran its list is the complete one; anything the compiler
    /// reported that the probe didn't see (an analyzer's error) is added. A log with errors and no probe (a
    /// syntax error stops the compiler before generators run) makes the result incomplete.
    /// </summary>
    public static (IReadOnlyList<CompilerError> Errors, bool Complete) Merge(IEnumerable<Log> logs)
    {
        var errors = new List<CompilerError>();
        var seen = new HashSet<CompilerError>();
        var complete = true;
        foreach (var log in logs)
        {
            if (!log.ProbeRan && log.Reported.Count > 0) complete = false;
            foreach (var e in log.Probed.Concat(log.Reported))
                if (seen.Add(e)) errors.Add(e);
        }
        return (errors, complete);
    }

    private static (string? File, int Line, int Column, int EndLine, int EndColumn) Location(JsonElement result)
    {
        var physical = Array(result, "locations").Select(l => Object(l, "physicalLocation")).FirstOrDefault(p => p.ValueKind == JsonValueKind.Object);
        if (Text(Object(physical, "artifactLocation"), "uri") is not { } uri) return (null, 0, 0, 0, 0);

        var file = Uri.TryCreate(uri, UriKind.Absolute, out var parsed) && parsed.IsFile ? Path.GetFullPath(parsed.LocalPath) : uri;
        var region = Object(physical, "region");
        var line = Number(region, "startLine");
        var column = Number(region, "startColumn");
        return (file, line, column, Number(region, "endLine", line), Number(region, "endColumn", column));
    }

    private static IEnumerable<JsonElement> Array(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Array ? p.EnumerateArray() : [];

    // All four answer "not there" for an element that isn't an object: a log is read as far as it makes sense.
    private static JsonElement Object(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Object ? p : default;

    private static string? Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static int Number(JsonElement e, string name, int fallback = 0) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var n) ? n : fallback;
}
