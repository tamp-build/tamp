using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Tamp.Migrate.Verify;
using Tamp.NetCli.V10;
using Xunit;

namespace Tamp.Migrate.Tests;

/// <summary>
/// Compiles the C# files beside the project against the in-tree Tamp assemblies. Like the real compile plus
/// its probe, it reports the errors of every stage; with <see cref="Staged"/> it also stops where the real
/// compiler does. A build that compiles is started in this process, by <see cref="InProcessBuild"/>.
/// </summary>
internal sealed class InProcessCompiler : IBuildCompiler
{
    public int Calls { get; private set; }

    public int Starts { get; private set; }

    private CSharpCompilation? _compiled;

    /// <summary>The project it was last asked to compile.</summary>
    public string ProjectPath { get; private set; } = "";

    /// <summary>
    /// Stop at syntax errors, as csc does: it reports them and nothing else, and no generator runs, so the
    /// probe doesn't either and the list is partial.
    /// </summary>
    public bool Staged { get; init; }

    /// <summary>Report files under this directory, not under the project's: the physical path of a linked root.</summary>
    public string? Root { get; init; }

    /// <summary>How the compiler spells a path it reports.</summary>
    public Func<string, string> Rename { get; init; } = path => path;

    public CompileResult Compile(string projectPath, TimeSpan timeout)
    {
        Calls++;
        ProjectPath = projectPath;
        var directory = Root is null ? Path.GetDirectoryName(projectPath)! : Path.Combine(Root, "build");
        var trees = Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories)
            .OrderBy(f => f, StringComparer.Ordinal)
            .Select(f => CSharpSyntaxTree.ParseText(File.ReadAllText(f), new CSharpParseOptions(LanguageVersion.Latest), path: f));
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Concat([typeof(TampBuild).Assembly.Location, typeof(DotNet).Assembly.Location])
            .Select(p => MetadataReference.CreateFromFile(p));
        var compilation = CSharpCompilation.Create("Migrated", trees, references,
            new CSharpCompilationOptions(OutputKind.ConsoleApplication, nullableContextOptions: NullableContextOptions.Disable));

        var syntax = compilation.SyntaxTrees.SelectMany(t => t.GetDiagnostics()).Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        var stopped = Staged && syntax.Count > 0;
        var errors = (stopped ? syntax : compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error)).Select(d =>
        {
            if (!d.Location.IsInSource) return new CompilerError(null, 0, 0, 0, 0, d.Id, d.GetMessage(CultureInfo.InvariantCulture));
            var span = d.Location.GetLineSpan();
            return new CompilerError(Rename(span.Path), span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1,
                span.EndLinePosition.Line + 1, span.EndLinePosition.Character + 1, d.Id, d.GetMessage(CultureInfo.InvariantCulture));
        }).ToList();
        _compiled = compilation;
        return new CompileResult { Succeeded = errors.Count == 0, Errors = errors, Complete = !stopped };
    }

    public BuildStart Start(string root, string projectPath, TimeSpan timeout)
    {
        Starts++;
        var ran = InProcessBuild.Run(_compiled ?? throw new InvalidOperationException("nothing was compiled"), "--list");
        var listed = BuildStarter.Read(ran.Exit, ran.Stderr, root, new Dictionary<string, string>());
        if (listed.Outcome != StartOutcome.Started) return listed;
        ran = InProcessBuild.Run(_compiled, "--plan", "--format", "json");
        return BuildStarter.ReadPlan(ran.Exit, ran.Stderr, root, new Dictionary<string, string>());
    }
}

/// <summary>Runs a compiled build in this process, through <see cref="TampBuild.Execute{T}"/>: the graph is the one the Tamp runtime resolves.</summary>
internal static class InProcessBuild
{
    /// <summary>The console is the process's: whoever captures it holds this. Other tests may still write to it meanwhile.</summary>
    internal static readonly Lock ConsoleGate = new();

    /// <param name="compilation">The build. Its class is <c>Build</c>.</param>
    /// <param name="args">What it is run with.</param>
    /// <returns>As a process of its own would leave it: an exception nothing catches is on standard error, as the runtime writes it.</returns>
    public static (int Exit, string Stdout, string Stderr) Run(CSharpCompilation compilation, params string[] args)
    {
        var name = "InProcessBuild_" + Guid.NewGuid().ToString("N");
        var directory = Directory.CreateTempSubdirectory("tamp-in-process-").FullName;
        // On disk: the target catalog names the build's assembly by its path.
        var path = Path.Combine(directory, name + ".dll");
        var emitted = compilation.WithAssemblyName(name).Emit(path);
        Assert.True(emitted.Success, string.Join("\n", emitted.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));

        try
        {
            var (exit, stdout, stderr, loaded) = Load(name, path, args);
            // Its file can't be deleted while it is loaded, and it is until nothing refers to it any more.
            for (var i = 0; loaded.IsAlive && i < 10; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
            return (exit, stdout, stderr);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the assembly is still loaded, and in the OS temp directory */ }
        }
    }

    // A method of its own: what it refers to in the build is out of scope when it returns.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (int Exit, string Stdout, string Stderr, WeakReference Loaded) Load(string name, string path, string[] args)
    {
        var context = new AssemblyLoadContext(name, isCollectible: true);
        try
        {
            var build = context.LoadFromAssemblyPath(path).GetType("Build", throwOnError: true)!;
            var execute = typeof(TampBuild).GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Single(m => m is { Name: nameof(TampBuild.Execute), IsGenericMethodDefinition: true } && m.GetParameters() is [{ ParameterType: var p }] && p == typeof(string[]))
                .MakeGenericMethod(build);

            lock (ConsoleGate)
            {
                var (previousOut, previousError) = (Console.Out, Console.Error);
                var (stdout, stderr) = (new StringWriter(), new StringWriter());
                Console.SetOut(stdout);
                Console.SetError(stderr);
                int exit;
                try { exit = (int)execute.Invoke(null, [args])!; }
                catch (TargetInvocationException thrown)
                {
                    stderr.WriteLine($"Unhandled exception. {thrown.InnerException}");
                    exit = 134;
                }
                finally
                {
                    Console.SetOut(previousOut);
                    Console.SetError(previousError);
                }
                return (exit, stdout.ToString(), stderr.ToString(), new WeakReference(context));
            }
        }
        finally
        {
            context.Unload();
        }
    }
}
