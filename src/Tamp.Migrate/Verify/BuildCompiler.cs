using System.Diagnostics;
using System.Text.Json;
using Tamp.Cli;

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

    /// <summary>When the build failed with no compiler error to show for it: why, in this tool's words.</summary>
    public IReadOnlyList<string> BuildErrors { get; init; } = [];

    /// <summary>And the errors it printed: ids and places, no text.</summary>
    public IReadOnlyList<BuildFailure> Failures { get; init; } = [];

    /// <summary>What NuGet recorded of the restore: the text for <see cref="Failures"/> that are its own.</summary>
    public IReadOnlyList<NuGetMessage> NuGetMessages { get; init; } = [];

    /// <summary>
    /// Every file the build was compiled from (sources, imports, references, analyzers, their configuration) apart from
    /// what is installed on the machine: the SDK, restored packages. Null when that is not known.
    /// </summary>
    public IReadOnlyList<string>? Inputs { get; init; }

    /// <summary>
    /// The <c>Nuke.*</c> package the project resolves to, however it is referenced; it was not compiled then. Null for
    /// a build that has none.
    /// </summary>
    public string? NukePackage { get; init; }

    /// <summary>Source files the build's own source generators produced. 0 for a build that uses none.</summary>
    public int GeneratedSources { get; init; }

    /// <summary>
    /// Whether <see cref="Errors"/> was computed with those files compiled in. False with a non-zero
    /// <see cref="GeneratedSources"/> means the list may hold errors that generated code resolves.
    /// </summary>
    public bool GeneratedSourcesIncluded { get; init; }
}

/// <summary>
/// Compiles a build project, and starts one that compiles. The seam between <c>--verify</c>'s attribution, which is pure,
/// and the processes: tests attribute canned or in-process diagnostics with no SDK and no network.
/// </summary>
internal interface IBuildCompiler
{
    /// <param name="projectPath">Absolute path of the build project.</param>
    /// <param name="timeout">How long the compile may take before it is stopped and reported as not verified.</param>
    CompileResult Compile(string projectPath, TimeSpan timeout);

    /// <summary>Runs the build with <c>--list</c>, if it can be shown to be a Tamp build.</summary>
    /// <param name="root">The repository root (absolute): where it is started.</param>
    /// <param name="projectPath">Absolute path of a build project that compiles.</param>
    /// <param name="timeout">What is left of the time limit.</param>
    BuildStart Start(string root, string projectPath, TimeSpan timeout);
}

/// <summary>
/// The real compile: <c>dotnet build</c> on the build project, with one targets file injected through
/// <c>CustomAfterMicrosoftCommonTargets</c> and nothing written into the repository. Just before the compile
/// that file sets <c>ErrorLog</c>, so the compiler writes its diagnostics as SARIF (file, span, id, message, no
/// console text to parse), and adds the <see cref="Probe"/> generator, which makes that log complete: csc
/// stops at declaration errors before it binds method bodies, and the probe reports every error at every stage.
/// When the build has source generators of its own, a second pass compiles their output in (see the probe).
/// </summary>
/// <param name="scratchRoot">Where the per-run scratch directory is made; the OS temp directory by default.</param>
/// <param name="run">Runs <c>dotnet</c>: executable, arguments, working directory, time limit. <see cref="Run(string, IReadOnlyList{string}, string, TimeSpan)"/> by default.</param>
internal sealed class DotnetBuildCompiler(string? scratchRoot = null, Func<string, IReadOnlyList<string>, string, TimeSpan, DotnetBuildCompiler.Finished>? run = null) : IBuildCompiler
{
    private readonly Func<string, IReadOnlyList<string>, string, TimeSpan, Finished> _run = run ?? Run;

    private const string ProbeResource = "Tamp.Migrate.Probe.dll";
    private const string ScratchPrefix = "tamp-migrate-verify-";

    // Tamp.Migrate.Probe's CompileErrorProbe.GeneratedDirectory: the probe recognises generated sources by it.
    internal const string GeneratedDirectory = "tamp-verify-generated";

    /// <summary>The path prefix an error in generated code is reported under: it has no file in the repository.</summary>
    internal const string GeneratedPrefix = "(generated)/";

    // Set by an outer `dotnet` (dotnet run, dotnet test, a build that shells out to this tool) for its own SDK.
    // Inherited, they point the build below at that SDK's MSBuild even when the repository's global.json picks another.
    private static readonly string[] InheritedMSBuildVariables = ["MSBuildSDKsPath", "MSBuildExtensionsPath", "MSBUILD_EXE_PATH"];

    public CompileResult Compile(string projectPath, TimeSpan timeout)
    {
        var projectDirectory = Path.GetDirectoryName(projectPath)!;
        if (ExecutableLocator.Current.ResolveDotnet(projectDirectory) is not { } dotnet)
            return NotBuilt("dotnet wasn't found (not the running host, not under DOTNET_ROOT, not on PATH), so the build project can't be compiled.");

        // Physical, so a path the compiler reports under it (generated code) compares equal to the one made here.
        var scratch = PhysicalPath.Of(scratchRoot is null
            ? Directory.CreateTempSubdirectory(ScratchPrefix).FullName
            : Directory.CreateDirectory(Path.Combine(scratchRoot, ScratchPrefix + Guid.NewGuid().ToString("N"))).FullName);
        var clock = Stopwatch.StartNew();
        try
        {
            var targets = Path.Combine(scratch, "verify.targets");
            File.WriteAllText(targets, Targets);
            File.WriteAllBytes(Path.Combine(scratch, ProbeResource), Probe());

            // Is it NUKE's? Only the resolved graph knows. When the restore fails there is no answer, and the build
            // below fails on the same restore and says why.
            var resolved = _run(dotnet, ResolvedPackages.Arguments(projectPath), projectDirectory, timeout - clock.Elapsed);
            if (NoAnswer(resolved, "The restore of the build project", timeout) is { } unresolved) return unresolved;
            var packages = ResolvedPackages.Read(ResolvedPackages.AssetsFile(resolved.StandardOutput, projectDirectory));
            if (packages.Nuke is { } nuke)
                return new CompileResult { Succeeded = false, Complete = false, NukePackage = nuke };
            if (packages.Linked) return NotBuilt($"It can't be told whether this is still a NUKE build, so it was not compiled: {packages.Problem}.");

            // The property that imports the targets file is global, so it replaces the repository's own value
            // of it. Read that first, and import it from the targets file.
            var evaluated = _run(dotnet, EvaluateArguments(projectPath), projectDirectory, timeout - clock.Elapsed);
            if (NoAnswer(evaluated, "The evaluation of the build project", timeout) is { } unevaluated) return unevaluated;
            // Without an answer the build below could be another one than the repository's: that value may be what doesn't evaluate.
            if (evaluated.ExitCode != 0) return NotEvaluated(evaluated);
            var chained = ChainedTargets(evaluated.StandardOutput, projectDirectory);

            // Every file the evaluated project is made of, each named on a line of its own.
            var whole = Path.Combine(scratch, "project.xml");
            var preprocessed = _run(dotnet, ["msbuild", projectPath, "-nologo", "-pp:" + whole], projectDirectory, timeout - clock.Elapsed);
            if (NoAnswer(preprocessed, "The evaluation of the build project", timeout) is { } unlisted) return unlisted;
            if (preprocessed.ExitCode != 0) return NotEvaluated(preprocessed);

            var first = Path.Combine(scratch, "1") + Path.DirectorySeparatorChar;
            var build = _run(dotnet, BuildArguments(projectPath, targets, first, chained), projectDirectory, timeout - clock.Elapsed);
            if (NoAnswer(build, "dotnet build", timeout) is { } unbuilt) return unbuilt;
            var inputs = Inputs(whole, first, dotnet, scratch);
            if (build.ExitCode == 0) return new CompileResult { Succeeded = true, Inputs = inputs };

            var logs = Logs(first);
            var generatedDirectory = Path.Combine(first, GeneratedDirectory) + Path.DirectorySeparatorChar;
            var generated = Directory.Exists(generatedDirectory)
                ? Directory.EnumerateFiles(generatedDirectory, "*.cs", SearchOption.AllDirectories).Count()
                : 0;
            var included = false;
            if (generated > 0)
            {
                // The probe saw the compilation before the build's other generators added to it. Compile again,
                // with what they wrote handed back for the probe to add.
                var second = Path.Combine(scratch, "2") + Path.DirectorySeparatorChar;
                var again = _run(dotnet, BuildArguments(projectPath, targets, second, chained, generatedDirectory), projectDirectory, timeout - clock.Elapsed);
                if (NoAnswer(again, "dotnet build, run a second time with the generated code,", timeout) is { } notAgain) return notAgain;
                var withGenerated = Logs(second);
                if (withGenerated.Any(l => l.GeneratedIncluded > 0))
                {
                    logs = withGenerated;
                    included = true;
                }
            }

            var (errors, complete) = SarifErrorLog.Merge(logs);
            return errors.Count > 0
                ? new CompileResult
                {
                    Succeeded = false,
                    Errors = errors.Select(e => InGenerated(e, generatedDirectory)).ToList(),
                    Complete = complete,
                    GeneratedSources = generated,
                    GeneratedSourcesIncluded = included,
                    Inputs = inputs,
                }
                : Failed(build.Output, build.ExitCode, projectDirectory, packages.Messages ?? []);

            CompileResult NotEvaluated(Finished run) => Failed(run.Output, run.ExitCode, projectDirectory, packages.Messages ?? [], "The evaluation of the build project");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return NotBuilt($"dotnet build couldn't be started ({ex.GetType().Name}).");
        }
        finally
        {
            Remove(scratch);
        }
    }

    public BuildStart Start(string root, string projectPath, TimeSpan timeout) => new BuildStarter(_run).Start(root, projectPath, timeout);

    // A scratch directory, so best effort; but a process that was just stopped can hold a file in it for a
    // moment longer, so not on the first refusal.
    private static void Remove(string scratch)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                Directory.Delete(scratch, recursive: true);
                return;
            }
            catch (DirectoryNotFoundException) { return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Thread.Sleep(100); }
        }
    }

    // Null unless both halves are there: the imports, from the preprocessed project, and at least one compile's list.
    private static List<string>? Inputs(string preprocessed, string output, string dotnet, string scratch)
    {
        if (!File.Exists(preprocessed) || !Directory.Exists(output)) return null;
        var lists = Directory.EnumerateFiles(output, "*.inputs").SelectMany(File.ReadAllLines).Select(l => l.Trim()).Where(l => l.Length > 1).ToList();
        if (lists.Count == 0) return null;

        var installed = lists.Where(l => l[0] == '=').Select(l => l[1..]).Where(Path.IsPathFullyQualified)
            .Append(Path.GetDirectoryName(PhysicalPath.Of(dotnet))!).Append(scratch).Select(PhysicalPath.Of).Distinct(StringComparer.Ordinal).ToList();
        var imports = File.ReadLines(preprocessed).Select(l => l.Trim()).Where(l => l.Length is > 1 and < 1000 && Path.IsPathFullyQualified(l) && File.Exists(l));
        // The SDK lists a .globalconfig for every directory above, there or not.
        return lists.Where(l => l[0] == '+').Select(l => l[1..]).Where(File.Exists).Concat(imports).Distinct(StringComparer.Ordinal)
            .Where(f => !installed.Any(i => BuildInputs.IsUnder(i, PhysicalPath.Of(f)))).ToList();
    }

    private static List<SarifErrorLog.Log> Logs(string directory) =>
        Directory.Exists(directory)
            ? Directory.EnumerateFiles(directory, "*.sarif").OrderBy(f => f, StringComparer.Ordinal).Select(f => SarifErrorLog.Read(File.ReadAllText(f))).ToList()
            : [];

    // An error in a generated file is located in the scratch directory, which is about to go.
    private static CompilerError InGenerated(CompilerError e, string generatedDirectory) =>
        e.File is { } file && file.StartsWith(generatedDirectory, StringComparison.OrdinalIgnoreCase)
            ? e with { File = GeneratedPrefix + file[generatedDirectory.Length..].Replace('\\', '/') }
            : e;

    /// <summary><c>dotnet msbuild</c>, evaluation only: the project's own value of the property the build below sets.</summary>
    internal static IReadOnlyList<string> EvaluateArguments(string projectPath) =>
        ["msbuild", projectPath, "-nologo", "-getProperty:CustomAfterMicrosoftCommonTargets"];

    /// <summary>
    /// The targets file the repository itself hooks in at the same place, as a path the verify targets can
    /// import; null when it sets none. (MSBuild's own default for the property names a file that usually doesn't
    /// exist; the import is conditional on it existing, as MSBuild's is.) A relative value is taken from the
    /// project's directory.
    /// </summary>
    internal static string? ChainedTargets(string evaluated, string projectDirectory)
    {
        var value = evaluated.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
        return string.IsNullOrEmpty(value) ? null : Path.GetFullPath(value, projectDirectory);
    }

    /// <summary>
    /// <c>dotnet build &lt;project&gt;</c> plus the injected targets. No compiler server: it would keep the probe
    /// assembly loaded, and locked, after this process has deleted its scratch directory. No MSBuild node reuse:
    /// a worker node that outlives the build keeps the output pipes this process is reading open.
    /// </summary>
    /// <param name="projectPath">The build project.</param>
    /// <param name="targetsPath">The <see cref="Targets"/> file, written beside the probe.</param>
    /// <param name="output">Where this pass's logs and generated sources go; ends with a separator.</param>
    /// <param name="chained">The repository's own <c>CustomAfterMicrosoftCommonTargets</c>, to import.</param>
    /// <param name="generated">A previous pass's generated sources, for the probe to compile in.</param>
    internal static IReadOnlyList<string> BuildArguments(string projectPath, string targetsPath, string output, string? chained = null, string? generated = null) =>
    [
        "build", projectPath, "-nologo", "-v:q", "-nodeReuse:false",
        "-p:UseSharedCompilation=false",
        "-p:CustomAfterMicrosoftCommonTargets=" + Escape(targetsPath),
        "-p:TampVerifyOutput=" + Escape(output),
        .. chained is null ? [] : new[] { "-p:TampVerifyChainedTargets=" + Escape(chained) },
        .. generated is null ? [] : new[] { "-p:TampVerifyGenerated=" + Escape(generated) },
    ];

    /// <summary>
    /// Imported at the end of Microsoft.Common.targets by every project of the build (the property is global, so
    /// it reaches project references too). Everything is set in a target that runs just before the compile,
    /// not at evaluation: a repository that sets <c>ErrorLog</c> or trims <c>@(Analyzer)</c> in its own
    /// Directory.Build.targets is evaluated after this file and would otherwise win. The log and the generated
    /// files are named per project and framework, so a multi-targeted build or a referenced project doesn't
    /// overwrite another's. (No trailing separator on the generated-files path: the compiler is handed it in
    /// quotes, and a backslash before the closing quote escapes it.)
    /// </summary>
    internal const string Targets = """
        <Project>
          <Import Project="$(TampVerifyChainedTargets)" Condition="'$(TampVerifyChainedTargets)' != '' and Exists('$(TampVerifyChainedTargets)')" />
          <Target Name="TampMigrateVerify" BeforeTargets="CoreCompile">
            <PropertyGroup>
              <ErrorLog>$(TampVerifyOutput)$(MSBuildProjectName)-$(TargetFramework)-$([System.Guid]::NewGuid().ToString('N')).sarif,version=2.1</ErrorLog>
              <EmitCompilerGeneratedFiles>true</EmitCompilerGeneratedFiles>
              <CompilerGeneratedFilesOutputPath>$(TampVerifyOutput)tamp-verify-generated/$(MSBuildProjectName)-$(TargetFramework)</CompilerGeneratedFilesOutputPath>
            </PropertyGroup>
            <!-- What this compile reads (+), and where the machine's own files are (=). -->
            <ItemGroup>
              <_TampVerifyInput Include="@(Compile->'+%(FullPath)');@(AdditionalFiles->'+%(FullPath)');@(EditorConfigFiles->'+%(FullPath)');@(GlobalAnalyzerConfigFiles->'+%(FullPath)');@(Analyzer->'+%(FullPath)');@(ReferencePathWithRefAssemblies->'+%(FullPath)');@(EmbeddedFiles->'+%(FullPath)')" />
              <_TampVerifyInstalled Include="$(NuGetPackageRoot);$(NuGetPackageFolders);$(NetCoreRoot);$(NetCoreTargetingPackRoot);$(MSBuildExtensionsPath);$(MSBuildUserExtensionsPath);$(MSBuildToolsPath)" />
              <_TampVerifyInput Include="@(_TampVerifyInstalled->'=%(FullPath)')" />
            </ItemGroup>
            <WriteLinesToFile File="$(TampVerifyOutput)$(MSBuildProjectName)-$(TargetFramework).inputs" Lines="@(_TampVerifyInput)" Overwrite="true" />
            <ItemGroup>
              <Analyzer Include="$(MSBuildThisFileDirectory)Tamp.Migrate.Probe.dll" />
              <AdditionalFiles Include="$(TampVerifyGenerated)$(MSBuildProjectName)-$(TargetFramework)/**/*.cs" Condition="'$(TampVerifyGenerated)' != ''" />
            </ItemGroup>
            <MakeDir Directories="$(CompilerGeneratedFilesOutputPath)" />
          </Target>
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

    /// <summary>What came of a process.</summary>
    /// <param name="ExitCode">Its exit code; meaningless when it timed out.</param>
    /// <param name="StandardOutput">Everything it wrote there, unless <see cref="OutputIncomplete"/>.</param>
    /// <param name="StandardError">Everything it wrote there, unless <see cref="OutputIncomplete"/>.</param>
    /// <param name="TimedOut">It ran past its time limit and was stopped.</param>
    internal sealed record Finished(int ExitCode, string StandardOutput, string StandardError, bool TimedOut)
    {
        /// <summary>
        /// Its output was not read to the end: what is here is only the part that was, possibly nothing. No verdict can
        /// come from such a run, whatever the exit code (#321).
        /// </summary>
        public bool OutputIncomplete { get; init; }

        /// <summary>What to say about <see cref="OutputIncomplete"/>, after what ended.</summary>
        public string CutOff =>
            $"ended with exit code {ExitCode}, but its output could not be read to the end within {ProcessOutput.AfterTheEnd.TotalSeconds:0} seconds after that (a process it started may still be running and hold the output open)";

        public string Output => StandardOutput + "\n" + StandardError;
    }

    // One process, run to its end or to the deadline. On the deadline the whole process tree goes:
    // MSBuild's worker nodes and the compiler are children, and would otherwise keep running (and keep this
    // process's pipes open). `slow` is told once when it is still running after a while.
    internal static Finished Run(string executable, IReadOnlyList<string> arguments, string workingDirectory, TimeSpan remaining) =>
        Run(executable, arguments, workingDirectory, remaining, slow: null);

    internal static Finished Run(string executable, IReadOnlyList<string> arguments, string workingDirectory, TimeSpan remaining, (TimeSpan After, Action Say)? slow) =>
        Run(executable, arguments, workingDirectory, remaining, slow, ProcessOutput.AfterTheEnd, stream => stream);

    /// <summary>The same with <paramref name="afterTheEnd"/> as the wait for the rest of the output, and each stream read <paramref name="through"/> something else (tests).</summary>
    internal static Finished Run(string executable, IReadOnlyList<string> arguments, string workingDirectory, TimeSpan remaining, (TimeSpan After, Action Say)? slow,
        TimeSpan afterTheEnd, Func<TextReader, TextReader> through)
    {
        if (remaining <= TimeSpan.Zero) return new Finished(-1, "", "", TimedOut: true);
        var psi = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workingDirectory, // the repository's global.json picks the SDK
            RedirectStandardInput = true, // closed below: the build must not read what this tool was given (an MCP stream, say)
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in arguments) psi.ArgumentList.Add(a);
        foreach (var name in InheritedMSBuildVariables) psi.Environment.Remove(name);
        psi.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en"; // what the compiler says is read: which member is missing from which type

        using var process = Process.Start(psi)!;
        process.StandardInput.Close();
        var output = new ProcessOutput(through(process.StandardOutput), through(process.StandardError));
        if (slow is { } notice && notice.After < remaining && !process.WaitForExit(notice.After))
        {
            notice.Say();
            remaining -= notice.After;
        }
        if (!process.WaitForExit(remaining))
        {
            try { process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { /* it ended on its own */ }
            process.WaitForExit();
            return new Finished(-1, "", "", TimedOut: true);
        }
        // The streams end when the last process holding them does. That is normally this one; a straggler it
        // left behind must not turn a build that finished into one that never returns.
        var complete = output.WaitForEnd(afterTheEnd);
        return new Finished(process.ExitCode, output.Stdout, output.Stderr, TimedOut: false) { OutputIncomplete = !complete };
    }

    private static CompileResult NotBuilt(string why) => new() { Succeeded = false, Complete = false, BuildErrors = [why] };

    // Why nothing can be concluded from a run; null when something can. For every run, also one whose output is not looked at:
    // what a run printed is known as a whole or the run is not used.
    private static CompileResult? NoAnswer(Finished run, string what, TimeSpan timeout) =>
        run.TimedOut ? TimedOut(timeout) : run.OutputIncomplete ? NotBuilt($"{what} {run.CutOff}. No error was counted.") : null;

    private static CompileResult TimedOut(TimeSpan timeout) => NotBuilt(
        $"dotnet build did not finish within {timeout.TotalSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)} s and was stopped (--verify-timeout <seconds> raises the limit).");

    /// <summary>
    /// A build that failed without a compiler error failed before compiling (restore, the SDK, MSBuild itself) or in a
    /// task of its own. Those aren't in the compiler's log, so this is the one place console text is read, and only for
    /// which errors there were (<see cref="SafeOutput"/>).
    /// </summary>
    internal static CompileResult Failed(string output, int exitCode, string projectDirectory, IReadOnlyList<NuGetMessage> nuget, string what = "dotnet build")
    {
        var failures = SafeOutput.FailuresIn(output, projectDirectory);
        return new CompileResult
        {
            Succeeded = false,
            Complete = false,
            Failures = failures,
            NuGetMessages = nuget,
            BuildErrors = failures.Count > 0 ? []
                : [$"{what} exited {exitCode} with no compiler error in its log and no error with an id in its output. Run `dotnet build` on the build project to see what it prints."],
        };
    }
}

/// <summary>Reads a compiler error log (<c>-errorlog</c>, SARIF 2.1) written during a verify build.</summary>
internal static class SarifErrorLog
{
    // Tamp.Migrate.Probe's ids (CompileErrorProbe.RanId / ErrorId / GeneratedId). That assembly targets
    // netstandard2.0 and loads into the compiler, not into this tool, so the ids are repeated here; a test
    // keeps them in step.
    internal const string ProbeRanId = "TAMPV000";
    internal const string ProbeErrorId = "TAMPV001";
    internal const string ProbeGeneratedId = "TAMPV002";

    /// <param name="Reported">What the compiler itself reported as an error: its current stage only, plus analyzers.</param>
    /// <param name="Probed">Every error of the compilation, relayed by the probe.</param>
    /// <param name="ProbeRan">The probe ran in this compile, so <paramref name="Probed"/> is the whole list.</param>
    /// <param name="GeneratedIncluded">How many generated source files of an earlier pass the probe compiled in.</param>
    internal sealed record Log(IReadOnlyList<CompilerError> Reported, IReadOnlyList<CompilerError> Probed, bool ProbeRan, int GeneratedIncluded = 0);

    public static Log Read(string sarif)
    {
        var reported = new List<CompilerError>();
        var probed = new List<CompilerError>();
        var ran = false;
        var generated = 0;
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
            else if (id == ProbeGeneratedId) generated += int.TryParse(message, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : 0;
            else if (id == ProbeErrorId)
            {
                // "<id>: <the compiler's message>"
                var colon = message.IndexOf(": ", StringComparison.Ordinal);
                if (colon > 0) probed.Add(new CompilerError(file, line, column, endLine, endColumn, message[..colon], message[(colon + 2)..]));
            }
            else if (Text(result, "level") == "error")
                reported.Add(new CompilerError(file, line, column, endLine, endColumn, id, message));
        }
        return new Log(reported, probed, ran, generated);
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
