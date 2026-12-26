using System.Reflection;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Tamp.Migrate.Mapping;
using Tamp.Migrate.Verify;
using Xunit;

namespace Tamp.Migrate.Tests;

/// <summary>
/// The compile side of <c>--verify</c> (tamp-build/tamp#198), short of starting a build: the compiler's SARIF
/// log read from canned text, and the embedded probe generator run in process. The <c>dotnet build</c> process
/// itself is started in <see cref="VerifyBuildTests"/>, on a project that needs no package.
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

    // ------------------------------------------------------------------ the probe and the build's other generators

    private const string GeneratedPath = "/scratch/1/tamp-verify-generated/_build-net10.0/Some.Generator/Build.g.cs";

    private static (IReadOnlyList<Diagnostic> Reported, Compilation Output) Probe(string source, params (string Path, string Text)[] additional)
    {
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest), path: BuildCs);
        var compilation = CSharpCompilation.Create("Probed", [tree],
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator).Select(p => MetadataReference.CreateFromFile(p)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var probe = Assembly.Load(DotnetBuildCompiler.Probe());
        var generator = (IIncrementalGenerator)Activator.CreateInstance(probe.GetTypes().Single(t => typeof(IIncrementalGenerator).IsAssignableFrom(t)))!;
        CSharpGeneratorDriver
            .Create([generator.AsSourceGenerator()], additional.Select(a => (AdditionalText)new Text(a.Path, a.Text)), new CSharpParseOptions(LanguageVersion.Latest))
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var reported);
        return (reported, output);
    }

    private sealed class Text(string path, string text) : AdditionalText
    {
        public override string Path => path;
        public override Microsoft.CodeAnalysis.Text.SourceText GetText(CancellationToken cancellationToken = default) =>
            Microsoft.CodeAnalysis.Text.SourceText.From(text);
    }

    // What a build with a source generator of its own looks like before that generator has run.
    private const string HalfOfAPartial = "partial class Build\n{\n    private static partial int Pattern();\n    int Use() => Pattern();\n}\n";

    /// <summary>
    /// A generator is handed the compilation as it was before any generator ran, so the probe alone sees a
    /// partial method nobody implements. That error doesn't exist in the build.
    /// </summary>
    [Fact]
    public void Alone_The_Probe_Reports_What_Another_Generator_Would_Have_Completed()
    {
        var (reported, _) = Probe(HalfOfAPartial);

        Assert.StartsWith("CS8795: ", Assert.Single(reported, d => d.Id == SarifErrorLog.ProbeErrorId).GetMessage(), StringComparison.Ordinal);
        Assert.DoesNotContain(reported, d => d.Id == SarifErrorLog.ProbeGeneratedId);
    }

    [Fact]
    public void Given_The_Other_Generators_Output_The_Probe_Compiles_It_In_And_Says_So()
    {
        var (reported, output) = Probe(HalfOfAPartial,
            (GeneratedPath, "partial class Build\n{\n    private static partial int Pattern() => 1;\n}\n"),
            ("/repo/build/notes.cs", "this is not C#, and not generated: an additional file of the build's own"));

        Assert.DoesNotContain(reported, d => d.Id == SarifErrorLog.ProbeErrorId);
        Assert.Equal("1", Assert.Single(reported, d => d.Id == SarifErrorLog.ProbeGeneratedId).GetMessage());
        Assert.Single(output.SyntaxTrees); // compiled in for the count only: the build's own compilation is untouched
    }

    [Fact]
    public void An_Error_In_Generated_Code_Is_Located_In_The_Generated_File()
    {
        var (reported, _) = Probe(HalfOfAPartial,
            (GeneratedPath, "partial class Build\n{\n    private static partial int Pattern() => Missing;\n}\n"));

        var error = Assert.Single(reported, d => d.Id == SarifErrorLog.ProbeErrorId);
        Assert.StartsWith("CS0103: ", error.GetMessage(), StringComparison.Ordinal);
        Assert.Equal(GeneratedPath, error.Location.GetLineSpan().Path);
        Assert.Equal(2, error.Location.GetLineSpan().StartLinePosition.Line);
    }

    [Fact]
    public void The_Log_Says_How_Many_Generated_Files_Were_Compiled_In()
    {
        var log = SarifErrorLog.Read(Sarif(
            Result(SarifErrorLog.ProbeRanId, "note", "ran"),
            Result(SarifErrorLog.ProbeGeneratedId, "note", "3")));

        Assert.Equal(3, log.GeneratedIncluded);
        Assert.Equal(0, SarifErrorLog.Read(Sarif(Result(SarifErrorLog.ProbeRanId, "note", "ran"))).GeneratedIncluded);
    }

    // ------------------------------------------------------------------ the dotnet build invocation

    [Fact]
    public void The_Build_Is_Given_The_Targets_File_And_No_Compiler_Server()
    {
        var args = DotnetBuildCompiler.BuildArguments("/repo/build/_build.csproj", "/tmp/a,b;c/verify.targets", "/tmp/a,b;c/1/");

        Assert.Equal("build", args[0]);
        Assert.Equal("/repo/build/_build.csproj", args[1]);
        Assert.Contains("-p:UseSharedCompilation=false", args);
        Assert.Contains("-nodeReuse:false", args);
        // `,` and `;` would end the property's value on an MSBuild command line.
        Assert.Contains("-p:CustomAfterMicrosoftCommonTargets=/tmp/a%2Cb%3Bc/verify.targets", args);
        Assert.Contains("-p:TampVerifyOutput=/tmp/a%2Cb%3Bc/1/", args);
        Assert.DoesNotContain(args, a => a.StartsWith("-p:TampVerifyChainedTargets", StringComparison.Ordinal));
        Assert.DoesNotContain(args, a => a.StartsWith("-p:TampVerifyGenerated", StringComparison.Ordinal));
    }

    [Fact]
    public void The_Second_Pass_Is_Given_The_Repositorys_Own_Targets_And_The_First_Passs_Generated_Files()
    {
        var args = DotnetBuildCompiler.BuildArguments("/repo/build/_build.csproj", "/tmp/s/verify.targets", "/tmp/s/2/",
            chained: "/repo/eng/after.targets", generated: "/tmp/s/1/tamp-verify-generated/");

        Assert.Contains("-p:TampVerifyChainedTargets=/repo/eng/after.targets", args);
        Assert.Contains("-p:TampVerifyGenerated=/tmp/s/1/tamp-verify-generated/", args);
    }

    /// <summary>
    /// Everything the targets file sets, it sets in a target that runs just before the compile. Set at
    /// evaluation, a repository's Directory.Build.targets (evaluated later) would win: its own ErrorLog, and
    /// no log in the scratch directory.
    /// </summary>
    [Fact]
    public void The_Targets_File_Sets_The_Error_Log_And_Adds_The_Probe_Just_Before_The_Compile()
    {
        var project = XDocument.Parse(DotnetBuildCompiler.Targets).Root!;
        var target = Assert.Single(project.Elements("Target"));
        Assert.Equal("CoreCompile", target.Attribute("BeforeTargets")!.Value);
        Assert.Empty(project.Elements("PropertyGroup"));
        Assert.Empty(project.Elements("ItemGroup"));

        var errorLog = Assert.Single(target.Descendants("ErrorLog")).Value;
        Assert.StartsWith("$(TampVerifyOutput)", errorLog, StringComparison.Ordinal);
        Assert.EndsWith(".sarif,version=2.1", errorLog, StringComparison.Ordinal);
        Assert.Contains("$(MSBuildProjectName)", errorLog, StringComparison.Ordinal); // a referenced project doesn't overwrite the build's log
        Assert.Contains("$(TargetFramework)", errorLog, StringComparison.Ordinal);
        Assert.Equal("$(MSBuildThisFileDirectory)Tamp.Migrate.Probe.dll", Assert.Single(target.Descendants("Analyzer")).Attribute("Include")!.Value);

        // The compiler writes what the build's generators produce where the next pass, and the probe, find it.
        Assert.Equal("true", Assert.Single(target.Descendants("EmitCompilerGeneratedFiles")).Value);
        var generated = Assert.Single(target.Descendants("CompilerGeneratedFilesOutputPath")).Value;
        Assert.StartsWith($"$(TampVerifyOutput){DotnetBuildCompiler.GeneratedDirectory}/", generated, StringComparison.Ordinal);
        var handedBack = Assert.Single(target.Descendants("AdditionalFiles"));
        Assert.StartsWith("$(TampVerifyGenerated)$(MSBuildProjectName)-$(TargetFramework)/", handedBack.Attribute("Include")!.Value, StringComparison.Ordinal);
        Assert.Equal("'$(TampVerifyGenerated)' != ''", handedBack.Attribute("Condition")!.Value);
    }

    /// <summary>
    /// The property that brings the targets file in is global, so it replaces the repository's own value of
    /// it. That value is read first and imported from the targets file, on the same condition MSBuild imports
    /// it on (its default names a file that usually isn't there).
    /// </summary>
    [Fact]
    public void The_Repositorys_Own_Value_Of_The_Hook_Is_Imported_Not_Replaced()
    {
        var import = Assert.Single(XDocument.Parse(DotnetBuildCompiler.Targets).Root!.Elements("Import"));
        Assert.Equal("$(TampVerifyChainedTargets)", import.Attribute("Project")!.Value);
        Assert.Equal("'$(TampVerifyChainedTargets)' != '' and Exists('$(TampVerifyChainedTargets)')", import.Attribute("Condition")!.Value);

        Assert.Equal(["msbuild", "/repo/build/_build.csproj", "-nologo", "-getProperty:CustomAfterMicrosoftCommonTargets"],
            DotnetBuildCompiler.EvaluateArguments("/repo/build/_build.csproj"));

        var directory = Path.GetDirectoryName(BuildCs)!;
        var absolute = Path.Combine(directory, "eng", "after.targets");
        Assert.Null(DotnetBuildCompiler.ChainedTargets("", directory));
        Assert.Null(DotnetBuildCompiler.ChainedTargets("\r\n", directory));
        Assert.Equal(absolute, DotnetBuildCompiler.ChainedTargets(absolute + "\r\n", directory));
        Assert.Equal(absolute, DotnetBuildCompiler.ChainedTargets(Path.Combine("eng", "after.targets") + "\n", directory));
    }

    /// <summary>The probe's name for the directory and this tool's are two constants in two assemblies.</summary>
    [Fact]
    public void The_Probe_And_The_Tool_Agree_On_Their_Names()
    {
        var probe = Assembly.Load(DotnetBuildCompiler.Probe()).GetTypes().Single(t => typeof(IIncrementalGenerator).IsAssignableFrom(t));
        string Constant(string name) => (string)probe.GetField(name)!.GetRawConstantValue()!;

        Assert.Equal(DotnetBuildCompiler.GeneratedDirectory, Constant("GeneratedDirectory"));
        Assert.Equal(SarifErrorLog.ProbeRanId, Constant("RanId"));
        Assert.Equal(SarifErrorLog.ProbeErrorId, Constant("ErrorId"));
        Assert.Equal(SarifErrorLog.ProbeGeneratedId, Constant("GeneratedId"));
    }

    [Fact]
    public void A_Build_That_Failed_Before_Compiling_Says_Why()
    {
        // From NuGet's log: code, level and package. Neither its text nor the console's is used.
        const string console = """
            C:\repo\build\_build.csproj : error NU1102: something else [C:\repo\build\_build.csproj]
            C:\repo\build\_build.csproj : error NU1301: something else [C:\repo\build\_build.csproj]
            """;
        var why = Shown(console, new NuGetMessage("NU1102", "error", "Tamp.Core"), new NuGetMessage("NU1301", "error", null), new NuGetMessage("NU1903", "warning", "Other"));

        Assert.Equal(
        [
            "NU1102: error, package Tamp.Core: the package exists, but no version in the configured package sources satisfies the version asked for.",
            "NU1301: error: a package source could not be read: it is unreachable, does not exist, or refused the credentials. Its address is not shown.",
        ], why);
    }

    // A lock file of NUKE's, restored in locked mode: the way out is a new one, and locked mode stays on (#393).
    [Fact]
    public void A_Lock_File_Of_Other_Packages_Has_To_Be_Made_Again()
    {
        var why = Assert.Single(Shown("C:\\repo\\build\\_build.csproj : error NU1004: something else", new NuGetMessage("NU1004", "error", null)));
        Assert.EndsWith("If the packages of the project were changed, as the migration does, run `dotnet restore --force-evaluate` on it and commit the lock file.", why, StringComparison.Ordinal);
    }

    /// <summary>An assets file with everything in its log that could carry an address or a credential.</summary>
    [Fact]
    public void Of_NuGets_Log_Only_The_Code_The_Level_And_The_Package_Are_Read()
    {
        var directory = Directory.CreateTempSubdirectory("tamp-assets-").FullName;
        try
        {
            var assets = Path.Combine(directory, "project.assets.json");
            File.WriteAllText(assets, """
                {"libraries":{},"logs":[
                  {"code":"NU1301","level":"Error","message":"source hunter2","filePath":"hunter2","targetGraphs":["hunter2"]},
                  {"code":"NU1101","level":"Error","message":"hunter2","libraryId":"Acme.Build-X_1"},
                  {"code":"NU1101","level":"hunter2","message":"hunter2","libraryId":"user:hunter2@feed"},
                  {"code":"hunter2","level":"Error"}]}
                """);

            Assert.Equal([new NuGetMessage("NU1301", "error", null), new NuGetMessage("NU1101", "error", "Acme.Build-X_1"), new NuGetMessage("NU1101", "", null)],
                ResolvedPackages.Read(assets).Messages);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    // What a report shows of a build that failed before compiling.
    private static IReadOnlyList<string> Shown(string console, params NuGetMessage[] nuget)
    {
        var root = Directory.CreateTempSubdirectory("tamp-shown-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "build"));
            File.WriteAllText(Path.Combine(root, "build", "_build.csproj"), "<Project />\n");
            var text = console.Replace("{root}", root, StringComparison.Ordinal);
            return Verifier.Run(root, "build", [], new Fixed(DotnetBuildCompiler.Failed(text, 1, Path.Combine(root, "build"), nuget)), MigrationMapping.LoadEmbedded(), TimeSpan.FromMinutes(1)).BuildErrors;
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private sealed class Fixed(CompileResult result) : IBuildCompiler
    {
        public CompileResult Compile(string projectPath, TimeSpan timeout) => result;

        public BuildStart Start(string root, string projectPath, TimeSpan timeout) => throw new InvalidOperationException("not expected to start");
    }

    [Fact]
    public void A_Build_That_Failed_Without_Any_Error_Line_Says_So_And_Repeats_Nothing()
    {
        var why = DotnetBuildCompiler.Failed("MSBUILD : something went wrong\nBuild FAILED.\n", 134, ".", []).BuildErrors;

        Assert.StartsWith("dotnet build exited 134 with no compiler error in its log", Assert.Single(why), StringComparison.Ordinal);
        Assert.DoesNotContain("something went wrong", why[0], StringComparison.Ordinal);
    }

    /// <summary>Whatever a line on the console looks like, only its id and the file it names are taken from it.</summary>
    [Theory]
    [InlineData("  error AUTH401: hunter2 was rejected", "AUTH401: (message withheld")]
    [InlineData("Authorization: Bearer hunter2 error HTTP401: hunter2", "HTTP401: (message withheld")]
    [InlineData("error ACME1: hunter2", "ACME1: (message withheld")]
    [InlineData("error hunter2: denied", "(id withheld): (message withheld")]
    [InlineData("error CS0103: hunter2", "CS0103: (message withheld")] // printed, not in the compiler's log
    [InlineData("error NU1301: hunter2", "NU1301: a package source could not be read")]
    [InlineData("error NU9999: hunter2", "NU9999: NuGet could not restore")]
    [InlineData("error TS2304: Cannot find name 'hunter2'", "TS2304: (message withheld")]
    [InlineData("curl: (22) error E22: hunter2", "E22")]
    [InlineData("{root}/build/_build.csproj(9,5): error MSB3073: The command \"login --token hunter2\" exited with code 7. [x]", "MSB3073 (build/_build.csproj, line 9): a command the build runs failed. The command and its output are not shown.")]
    [InlineData("{root}/hunter2/missing.cs(9,5): error ACME2: x", "ACME2: (message withheld")] // no such file, so not a place
    [InlineData("  hunter2: error MSB4019: The imported project \"hunter2\" was not found", "MSB4019: a file the project imports was not found.")]
    [InlineData("{root}/build/_build.csproj : error NETSDK1045: hunter2", "NETSDK1045 (build/_build.csproj): the .NET SDK in use does not support")]
    [InlineData("multi\nerror X\nhunter2 : error ABC123: a\nhunter2\n", "ABC123: (message withheld")]
    [InlineData("::add-mask::hunter2\n::error file=x::error ABC1: hunter2", "(id withheld): (message withheld")]
    public void The_Text_Of_A_Line_On_The_Console_Is_Not_Returned(string console, string shown)
    {
        var why = string.Join("\n", Shown(console));

        Assert.DoesNotContain("hunter2", why, StringComparison.Ordinal);
        if (!shown.StartsWith("E22", StringComparison.Ordinal)) Assert.StartsWith(shown, why, StringComparison.Ordinal);
    }

    /// <summary>In the compiler's log too it is whose error it is that counts: any analyzer or generator can write there.</summary>
    [Theory]
    [InlineData("CS0103", true)]
    [InlineData("CA2000", true)]
    [InlineData("IDE0005", true)]
    [InlineData("SYSLIB1045", true)]
    [InlineData("TAMP001", true)]
    [InlineData("CS8785", false)] // quotes the exception of a generator
    [InlineData("ACME001", false)]
    [InlineData("CSX1", false)]
    [InlineData("cs0103", false)]
    [InlineData("CS0103 hunter2", false)]
    public void The_Text_Of_A_Compile_Error_Is_Returned_Only_For_The_Toolchains_Own(string id, bool shown)
    {
        Assert.Equal(shown ? "the text" : SafeOutput.Withheld, SafeOutput.CompilerText(id, "the text", inSource: true));
        Assert.Equal(SafeOutput.Withheld, SafeOutput.CompilerText(id, "the text", inSource: false));
        Assert.DoesNotContain("hunter2", SafeOutput.ShownId(id), StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ is it NUKE's?

    [Fact]
    public void The_Assets_File_Lists_Every_Package_However_It_Came_In()
    {
        var directory = Directory.CreateTempSubdirectory("tamp-assets-").FullName;
        try
        {
            var assets = Path.Combine(directory, "project.assets.json");
            File.WriteAllText(assets, """{"libraries":{"Acme.Build/2.0.0":{"type":"package"},"Nuke.Common/9.0.4":{"type":"package"}}}""");

            Assert.Equal(assets, ResolvedPackages.AssetsFile("warning: x\n" + assets + "\n", directory));
            Assert.Null(ResolvedPackages.AssetsFile("\n", directory));
            Assert.Equal("Nuke.Common", ResolvedPackages.Read(assets).Nuke);
            // No answer is not "no".
            Assert.NotNull(ResolvedPackages.Read(null).Problem);
            Assert.NotNull(ResolvedPackages.Read(assets + ".none").Problem);
            File.WriteAllText(assets, "{}");
            Assert.NotNull(ResolvedPackages.Read(assets).Problem);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    /// <summary>
    /// What a restore writes on Linux and macOS when a project is reached through a link: it succeeds, and that project's
    /// own references are not there (seen with SDK 11.0.101). Nothing else in the file says so.
    /// </summary>
    [Theory]
    [InlineData("real/build", "../Shared", null)]
    [InlineData("link/build", null, "_build.csproj")] // the build itself: its references are gone
    [InlineData("real/build", "../../link/Shared", "Shared.csproj")]
    public void Packages_Restored_Through_A_Link_Are_Not_Known_To_Be_All(string build, string? shared, string? linked)
    {
        var directory = PhysicalPath.Of(Directory.CreateTempSubdirectory("tamp-assets-").FullName);
        try
        {
            Directory.CreateDirectory(Path.Combine(directory, "real", "build"));
            Directory.CreateDirectory(Path.Combine(directory, "real", "Shared"));
            DirectoryLink.Create(Path.Combine(directory, "link"), Path.Combine(directory, "real"));
            var libraries = new Dictionary<string, object> { ["Tamp.Core/1.0.0"] = new { type = "package", path = "tamp.core/1.0.0" } };
            if (shared is not null) libraries["Shared/1.0.0"] = new { type = "project", path = shared + "/Shared.csproj", msbuildProject = shared + "/Shared.csproj" };
            var assets = Path.Combine(directory, "project.assets.json");
            File.WriteAllText(assets, System.Text.Json.JsonSerializer.Serialize(new
            {
                libraries,
                project = new { restore = new { projectPath = Path.Combine(directory, Path.Combine(build.Split('/')), "_build.csproj") } },
            }));

            var read = ResolvedPackages.Read(assets, linksLoseReferences: true);

            Assert.Equal(linked is not null, read.Linked);
            if (linked is null) Assert.Null(read.Problem);
            else Assert.StartsWith(linked + " is reached through a symbolic link", read.Problem, StringComparison.Ordinal);
            Assert.Contains("Tamp.Core", read.Names);
            Assert.False(ResolvedPackages.Read(assets, linksLoseReferences: false).Linked);
            Assert.Equal(linked is not null && !OperatingSystem.IsWindows(), ResolvedPackages.Read(assets).Linked);
        }
        finally
        {
            Directory.Delete(Path.Combine(directory, "link"));
            Directory.Delete(directory, recursive: true);
        }
    }
}
