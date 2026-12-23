using System.Reflection;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Tamp.Migrate.Verify;
using Xunit;

namespace Tamp.Migrate.Tests;

/// <summary>
/// The compile side of <c>--verify</c> (tamp-build/tamp#198), short of starting a build: the compiler's SARIF
/// log read from canned text, and the embedded probe generator run in process. The <c>dotnet build</c> process
/// itself is not started here (it would restore Tamp packages from the network); see the PR for the manual runs.
/// </summary>
public sealed class VerifyCompilerTests
{
    // An absolute path that is valid on the platform the test runs on, and its file URI as the compiler writes it.
    private static readonly string BuildCs = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "repo", "build", "Build.cs"));
    private static readonly string BuildCsUri = new Uri(BuildCs).AbsoluteUri;

    private static string Sarif(params object[] results) => JsonSerializer.Serialize(new
    {
        version = "2.1.0",
        runs = new[] { new { results, tool = new { driver = new { name = "Microsoft (R) Visual C# Compiler" } } } },
    });

    private static object Result(string ruleId, string level, string message, string? uri = null, int line = 0, int column = 0, int endLine = 0, int endColumn = 0) =>
        uri is null
            ? new { ruleId, level, message = new { text = message } }
            : new
            {
                ruleId,
                level,
                message = new { text = message },
                locations = new[]
                {
                    new { physicalLocation = new { artifactLocation = new { uri }, region = new { startLine = line, startColumn = column, endLine, endColumn } } },
                },
            };

    // ------------------------------------------------------------------ the error log

    [Fact]
    public void Errors_Are_Read_With_Their_File_And_Span_And_Warnings_Are_Not()
    {
        var log = SarifErrorLog.Read(Sarif(
            Result("CS0246", "error", "The type or namespace name 'Nuke' could not be found", BuildCsUri, 3, 7, 3, 11),
            Result("CS0168", "warning", "The variable 'x' is declared but never used", BuildCsUri, 9, 13, 9, 14),
            Result("CS5001", "error", "Program does not contain a static 'Main' method suitable for an entry point")));

        Assert.False(log.ProbeRan);
        Assert.Empty(log.Probed);
        Assert.Equal(
        [
            new CompilerError(BuildCs, 3, 7, 3, 11, "CS0246", "The type or namespace name 'Nuke' could not be found"),
            new CompilerError(null, 0, 0, 0, 0, "CS5001", "Program does not contain a static 'Main' method suitable for an entry point"),
        ], log.Reported);
    }

    [Fact]
    public void The_Probes_Notes_Are_The_Errors_Of_Every_Stage()
    {
        var log = SarifErrorLog.Read(Sarif(
            Result(SarifErrorLog.ProbeRanId, "note", "tamp-migrate verify probe ran"),
            Result(SarifErrorLog.ProbeErrorId, "note", "CS0246: The type or namespace name 'Nuke' could not be found", BuildCsUri, 3, 7, 3, 11),
            Result(SarifErrorLog.ProbeErrorId, "note", "CS0103: The name 'Log' does not exist in the current context", BuildCsUri, 20, 13, 20, 16),
            Result("CS0246", "error", "The type or namespace name 'Nuke' could not be found", BuildCsUri, 3, 7, 3, 11)));

        Assert.True(log.ProbeRan);
        Assert.Equal(["CS0246", "CS0103"], log.Probed.Select(e => e.Id));
        // The message keeps its own colons: only the "<id>: " the probe put in front is taken off.
        Assert.Equal("The name 'Log' does not exist in the current context", log.Probed[1].Message);

        // csc reported one error (it stopped at the declaration stage); the build has two.
        var (errors, complete) = SarifErrorLog.Merge([log]);
        Assert.True(complete);
        Assert.Equal(
        [
            new CompilerError(BuildCs, 3, 7, 3, 11, "CS0246", "The type or namespace name 'Nuke' could not be found"),
            new CompilerError(BuildCs, 20, 13, 20, 16, "CS0103", "The name 'Log' does not exist in the current context"),
        ], errors);
    }

    [Fact]
    public void Errors_Without_The_Probe_Are_Kept_And_Marked_Incomplete()
    {
        // A syntax error: the compiler stops before generators run, so there is no sentinel and no relay.
        var syntax = SarifErrorLog.Read(Sarif(Result("CS1002", "error", "; expected", BuildCsUri, 5, 20, 5, 20)));

        var (errors, complete) = SarifErrorLog.Merge([syntax]);

        Assert.False(complete);
        Assert.Equal("CS1002", Assert.Single(errors).Id);
    }

    [Fact]
    public void Logs_Of_Several_Projects_Or_Frameworks_Merge_Without_Duplicates()
    {
        var net10 = SarifErrorLog.Read(Sarif(
            Result(SarifErrorLog.ProbeRanId, "note", "ran"),
            Result(SarifErrorLog.ProbeErrorId, "note", "CS0103: The name 'Log' does not exist in the current context", BuildCsUri, 20, 13, 20, 16)));
        var net11 = SarifErrorLog.Read(Sarif(
            Result(SarifErrorLog.ProbeRanId, "note", "ran"),
            Result(SarifErrorLog.ProbeErrorId, "note", "CS0103: The name 'Log' does not exist in the current context", BuildCsUri, 20, 13, 20, 16),
            Result("TAMP004", "error", "An analyzer's error the probe can't see", BuildCsUri, 30, 1, 30, 5)));
        var clean = SarifErrorLog.Read(Sarif(Result(SarifErrorLog.ProbeRanId, "note", "ran")));

        var (errors, complete) = SarifErrorLog.Merge([net10, net11, clean]);

        Assert.True(complete);
        Assert.Equal(["CS0103", "TAMP004"], errors.Select(e => e.Id));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{\"runs\":[{\"results\":[{\"ruleId\":\"CS0103\",\"level\":\"err")] // the compiler was killed mid-write
    [InlineData("{\"version\":\"2.1.0\"}")]
    [InlineData("[]")]
    public void A_Log_That_Is_Not_A_Whole_Sarif_Document_Has_No_Errors(string text)
    {
        var log = SarifErrorLog.Read(text);
        Assert.Empty(log.Reported);
        Assert.Empty(log.Probed);
        Assert.False(log.ProbeRan);
    }

    // ------------------------------------------------------------------ the probe

    /// <summary>
    /// The probe as it ships: the bytes embedded in Tamp.Migrate.dll, loaded and run as a generator. On source
    /// with a declaration-stage error and a method-body error, csc alone reports only the first (it never binds
    /// the body); the probe relays both.
    /// </summary>
    [Fact]
    public void The_Embedded_Probe_Relays_Errors_From_Every_Compiler_Stage()
    {
        var tree = CSharpSyntaxTree.ParseText(
            "class Build : NoSuchBase\n{\n    void Run() => NoSuchName.Call();\n}\n",
            new CSharpParseOptions(LanguageVersion.Latest), path: BuildCs);
        var platform = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
        var compilation = CSharpCompilation.Create("Probed", [tree], platform.Select(p => MetadataReference.CreateFromFile(p)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var probe = Assembly.Load(DotnetBuildCompiler.Probe());
        var generator = (IIncrementalGenerator)Activator.CreateInstance(
            Assert.Single(probe.GetTypes(), t => typeof(IIncrementalGenerator).IsAssignableFrom(t)))!;
        CSharpGeneratorDriver.Create(generator).RunGeneratorsAndUpdateCompilation(compilation, out _, out var reported);

        // Notes, not errors or warnings: the probe must not change what the build it watches does.
        Assert.All(reported, d => Assert.Equal(DiagnosticSeverity.Info, d.Severity));
        Assert.Single(reported, d => d.Id == SarifErrorLog.ProbeRanId);

        var relayed = reported.Where(d => d.Id == SarifErrorLog.ProbeErrorId).ToList();
        Assert.Equal(2, relayed.Count);
        var declaration = Assert.Single(relayed, d => d.GetMessage().StartsWith("CS0246: ", StringComparison.Ordinal));
        var body = Assert.Single(relayed, d => d.GetMessage().StartsWith("CS0103: ", StringComparison.Ordinal));
        // At the original error's place, so the log's span is the compiler's.
        Assert.Equal(0, declaration.Location.GetLineSpan().StartLinePosition.Line);
        Assert.Equal(2, body.Location.GetLineSpan().StartLinePosition.Line);
        Assert.Equal(BuildCs, body.Location.GetLineSpan().Path);
    }

    [Fact]
    public void The_Probe_Says_It_Ran_On_A_Clean_Compilation()
    {
        var compilation = CSharpCompilation.Create("Clean", [CSharpSyntaxTree.ParseText("class C { }")],
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Select(p => MetadataReference.CreateFromFile(p)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var probe = Assembly.Load(DotnetBuildCompiler.Probe());
        var generator = (IIncrementalGenerator)Activator.CreateInstance(probe.GetTypes().Single(t => typeof(IIncrementalGenerator).IsAssignableFrom(t)))!;

        CSharpGeneratorDriver.Create(generator).RunGeneratorsAndUpdateCompilation(compilation, out var output, out var reported);

        Assert.Equal(SarifErrorLog.ProbeRanId, Assert.Single(reported).Id);
        Assert.Single(output.SyntaxTrees); // it adds no source
    }

    // ------------------------------------------------------------------ the dotnet build invocation

    [Fact]
    public void The_Build_Is_Given_The_Targets_File_And_No_Compiler_Server()
    {
        var args = DotnetBuildCompiler.Arguments("/repo/build/_build.csproj", "/tmp/a,b;c/verify.targets");

        Assert.Equal("build", args[0]);
        Assert.Equal("/repo/build/_build.csproj", args[1]);
        Assert.Contains("-p:UseSharedCompilation=false", args);
        Assert.Contains("-nodeReuse:false", args);
        // `,` and `;` would end the property's value on an MSBuild command line.
        Assert.Contains("-p:CustomAfterMicrosoftCommonTargets=/tmp/a%2Cb%3Bc/verify.targets", args);
    }

    [Fact]
    public void The_Targets_File_Sets_The_Error_Log_And_Adds_The_Probe()
    {
        var project = XDocument.Parse(DotnetBuildCompiler.Targets).Root!;

        var errorLog = Assert.Single(project.Descendants("ErrorLog")).Value;
        Assert.StartsWith("$(MSBuildThisFileDirectory)", errorLog, StringComparison.Ordinal);
        Assert.EndsWith(".sarif,version=2.1", errorLog, StringComparison.Ordinal);
        Assert.Contains("$(MSBuildProjectName)", errorLog, StringComparison.Ordinal); // a referenced project doesn't overwrite the build's log
        Assert.Contains("$(TargetFramework)", errorLog, StringComparison.Ordinal);
        Assert.Equal("$(MSBuildThisFileDirectory)Tamp.Migrate.Probe.dll", Assert.Single(project.Descendants("Analyzer")).Attribute("Include")!.Value);
    }

    [Fact]
    public void A_Build_That_Failed_Before_Compiling_Says_Why()
    {
        var output = """
            C:\repo\build\_build.csproj : error NU1102: Unable to find package Tamp.Core with version (>= 99.0.0) [C:\repo\build\_build.csproj]
            C:\repo\build\_build.csproj : error NU1102:   - Found 48 version(s) in nuget.org [ Nearest version: 1.21.2 ] [C:\repo\build\_build.csproj]
            C:\repo\build\_build.csproj : error NU1102: Unable to find package Tamp.Core with version (>= 99.0.0) [C:\repo\build\_build.csproj]
            """;

        var why = DotnetBuildCompiler.BuildErrors(output, 1);

        Assert.Equal("NU1102: Unable to find package Tamp.Core with version (>= 99.0.0)", why[0]);
        Assert.Equal(2, why.Count); // the repeated line once
    }

    [Fact]
    public void A_Build_That_Failed_Without_Any_Error_Line_Shows_Its_Last_Words()
    {
        var why = DotnetBuildCompiler.BuildErrors("MSBUILD : something went wrong\nBuild FAILED.\n", 134);

        Assert.Equal("dotnet build exited 134 with no compiler error in its log.", why[0]);
        Assert.Contains("Build FAILED.", why);
    }
}
