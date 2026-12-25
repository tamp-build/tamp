using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Tamp.Cli.Mcp;
using Tamp.Migrate.Verify;
using Xunit;

namespace Tamp.Cli.Tests;

/// <summary>
/// Which builds <c>tamp mcp</c> starts (tamp-build/tamp#199): only one shown to be Tamp's, for every tool that starts one.
/// The builds here are compiled in memory, against the real Tamp.Core and stand-ins for NUKE and for a company's own library,
/// and laid out as the SDK leaves them. No <c>dotnet</c> process, no network.
/// </summary>
public sealed class BuildGuardTests : IDisposable
{
    private readonly GuardedBuild _build = new();

    public void Dispose() => _build.Dispose();

    private const string TampBuild = "class Build : Tamp.TampBuild { public static int Main(string[] args) => Execute<Build>(args); }";

    private string? Refusal(string source, params string[] packages)
    {
        _build.Compile(source, packages.Length == 0 ? ["Tamp.Core", "Tamp.NetCli.V10"] : packages);
        var (exit, _, stderr) = _build.Invoker().Run(["--list", "--all", "--format", "json"]);
        Assert.Equal(exit == BuildProjectInvoker.NotRun, !_build.WasRun);
        return exit == BuildProjectInvoker.NotRun ? stderr : null;
    }

    // ------------------------------------------------------------------ Tamp's

    /// <summary>What is written in the source as text, in comments, or left out by the compiler has no say.</summary>
    [Theory]
    [InlineData(TampBuild)]
    [InlineData("using Tamp; abstract class Shared : TampBuild { } class Build : Shared { static int Main(string[] args) => Execute<Build>(args); }")]
    [InlineData("class NukeBuild : Tamp.TampBuild { static int Main(string[] args) => Execute<NukeBuild>(args); }")]
    [InlineData("class Build : Tamp.TampBuild { Tamp.Target NukeBuild => _ => _; static int Main(string[] args) => Execute<Build>(args); }")]
    [InlineData("#if false\nusing Nuke.Common; class Old : NukeBuild { }\n#endif\n#region was a NukeBuild\n" + TampBuild + "\n#endregion")]
    [InlineData("class Program { static int Main(string[] a) => Tamp.TampBuild.Execute<Build>(a); } class Build : Tamp.TampBuild { }")]
    [InlineData("return Tamp.TampBuild.Execute<Build>(args); class Build : Tamp.TampBuild { }")]
    [InlineData("class Build : Tamp.TampBuild { static async System.Threading.Tasks.Task<int> Main(string[] args) { await System.Threading.Tasks.Task.Yield(); System.Console.WriteLine($\"{args.Length} argument(s)\"); return Execute<Build>(args); } }")]
    [InlineData("using System; using System.Linq; try { Environment.SetEnvironmentVariable(\"X\", \"1\"); return Tamp.TampBuild.Execute<Build>(args.Where(a => a.Length > 0).ToArray()); } catch (Exception e) { Console.Error.WriteLine(e.Message); return 1; } class Build : Tamp.TampBuild { }")]
    [InlineData("using Acme.Build; class Build : AcmeTampBuild { static int Main(string[] args) => Execute<Build>(args); }")]
    // Field initializers of the build class do not run before Main, and what they use is the build's business.
    [InlineData("class Build : Tamp.TampBuild { static readonly int Code = Acme.Build.Launcher.Go(); static int Main(string[] args) => Execute<Build>(args); }")]
    [InlineData("using System; class Build : Tamp.TampBuild { static Build() { Console.OutputEncoding = System.Text.Encoding.UTF8; } static int Main(string[] args) { byte[] b = new byte[4]; var d = new System.Collections.Generic.Dictionary<string, Pair>(); d[\"a\"] = new Pair(1, \"b\"); return b.Length + d.Count > 0 ? Execute<Build>(args) : 1; } } record struct Pair(int A, string B);")]
    public void A_Build_Whose_Main_Goes_To_Tamp_Is_Run(string source)
    {
        Assert.Null(Refusal(source));
    }

    [Fact]
    public void A_Package_That_Only_Has_A_Similar_Name_Is_Not_Nukes() => Assert.Null(Refusal(TampBuild, "Tamp.Core", "Nuke.Launcher", "Nukes.Common"));

    // ------------------------------------------------------------------ not shown to be

    [Theory]
    // NUKE through a library, with nothing of NUKE's in the build itself.
    [InlineData("class Build : Acme.Build.CompanyBuild { static int Main() => Execute<Build>(); }", "Acme.Build")]
    [InlineData("class Build : Acme.Build.CompanyBuild { static int Main() => Acme.Build.Launcher.Start<Build>(); }", "Acme.Build")]
    // Both: Tamp's in one branch, something else in the other.
    [InlineData("class Build : Tamp.TampBuild { static int Main(string[] a) => a.Length > 0 ? Acme.Build.Launcher.Go() : Execute<Build>(a); }", "Launcher.Go of Acme.Build")]
    // Reached indirectly.
    [InlineData("class Build : Tamp.TampBuild { static Build() { } static int Main(string[] a) { System.Func<int> f = Acme.Build.Launcher.Go; f(); return Execute<Build>(a); } }", "Acme.Build")]
    [InlineData("class Build : Tamp.TampBuild { static int Main(string[] a) { Helper.X++; return Execute<Build>(a); } } static class Helper { public static int X; static Helper() { X = Acme.Build.Launcher.Go(); } }", "Acme.Build")]
    [InlineData("class Build : Tamp.TampBuild { static int Main(string[] a) => Execute<Build>(a); } static class M { [System.Runtime.CompilerServices.ModuleInitializer] internal static void I() => Acme.Build.Launcher.Go(); }", "Acme.Build")]
    [InlineData("class Build : Tamp.TampBuild { static async System.Threading.Tasks.Task<int> Main(string[] a) { await System.Threading.Tasks.Task.Yield(); Acme.Build.Launcher.Go(); return Execute<Build>(a); } }", "Acme.Build")]
    [InlineData("class Build : Tamp.TampBuild { static int Main(string[] a) { System.IDisposable d = new S(); d.Dispose(); return Execute<Build>(a); } } struct S : System.IDisposable { public void Dispose() => Acme.Build.Launcher.Go(); }", "Acme.Build")]
    // A static constructor of the class Main is in, whichever that is.
    [InlineData("class Build : Tamp.TampBuild { static Build() { Acme.Build.Launcher.Go(); } static int Main(string[] a) => Execute<Build>(a); }", "Launcher.Go of Acme.Build")]
    [InlineData("class Build : Tamp.TampBuild { } class Program { static Program() { Acme.Build.Launcher.Go(); } static int Main(string[] a) => Tamp.TampBuild.Execute<Build>(a); }", "Launcher.Go of Acme.Build")]
    // Any use of a type from elsewhere, by whichever instruction: it can run that type's initializer.
    [InlineData("class Build : Tamp.TampBuild { static int Main(string[] a) => Acme.Build.Eager.Code != 0 ? 1 : Execute<Build>(a); }", "Eager.Code of Acme.Build")]
    [InlineData("class Build : Tamp.TampBuild { static int Main(string[] a) { Acme.Build.Eager.Code = 1; return Execute<Build>(a); } }", "Eager.Code of Acme.Build")]
    [InlineData("class Build : Tamp.TampBuild { static int Main(string[] a) { ref int c = ref Acme.Build.Eager.Code; c = 1; return Execute<Build>(a); } }", "Eager.Code of Acme.Build")]
    [InlineData("class Build : Tamp.TampBuild { static int Main(string[] a) { object o = new Acme.Build.Item[1]; System.GC.KeepAlive(o); return Execute<Build>(a); } }", "Item of Acme.Build")]
    [InlineData("class Build : Tamp.TampBuild { static int Main(string[] a) { object o = default(Acme.Build.Item); System.GC.KeepAlive(o); return Execute<Build>(a); } }", "Item of Acme.Build")]
    [InlineData("class Build : Tamp.TampBuild { static int Main(string[] a) { object o = a; if (o is Acme.Build.Item) { } return Execute<Build>(a); } }", "Item of Acme.Build")]
    [InlineData("class Build : Tamp.TampBuild { static int Main(string[] a) { new System.Collections.Generic.List<Acme.Build.Item>(); return Execute<Build>(a); } }", "of Acme.Build")]
    [InlineData("class Build : Tamp.TampBuild { static int Main(string[] a) { new G<Acme.Build.Item>(); return Execute<Build>(a); } } class G<T> { }", "of Acme.Build")]
    // The build's own code, reached only through a type argument, an array, or a body an interface brings.
    [InlineData("class Build : Tamp.TampBuild { static int Main(string[] a) { new Runner<S>().Do(); return Execute<Build>(a); } } interface IGo { void Go(); } struct S : IGo { public void Go() => Acme.Build.Launcher.Go(); } class Runner<T> where T : struct, IGo { public void Do() { T t = default; t.Go(); } }", "Launcher.Go of Acme.Build")]
    [InlineData("class Build : Tamp.TampBuild { static int Main(string[] a) { Do<S>(); return Execute<Build>(a); } static void Do<T>() where T : struct, IGo { T t = default; t.Go(); } } interface IGo { void Go(); } struct S : IGo { public void Go() => Acme.Build.Launcher.Go(); }", "Launcher.Go of Acme.Build")]
    [InlineData("class Build : Tamp.TampBuild { static int Main(string[] a) { new System.Collections.Generic.List<S>(new S[2]).Sort(); return Execute<Build>(a); } } struct S : System.IComparable<S> { public int CompareTo(S o) { Acme.Build.Launcher.Go(); return 0; } }", "Launcher.Go of Acme.Build")]
    [InlineData("class Build : Tamp.TampBuild { static int Main(string[] a) { System.Array.Sort(new S[2]); return Execute<Build>(a); } } struct S : System.IComparable<S> { public int CompareTo(S o) { Acme.Build.Launcher.Go(); return 0; } }", "Launcher.Go of Acme.Build")]
    [InlineData("class Build : Tamp.TampBuild { static int Main(string[] a) { System.Array.Sort(new S[2]); return Execute<Build>(a); } } struct S : Acme.Build.ISortable<S> { }", "ISortable`1 of Acme.Build")]
    [InlineData("class Build : Tamp.TampBuild { static int Main(string[] a) { int x = G<S>.X; return Execute<Build>(a); } } struct S : System.IDisposable { public void Dispose() => Acme.Build.Launcher.Go(); } class G<T> where T : struct, System.IDisposable { public static int X = Run(); static int Run() { default(T).Dispose(); return 1; } }", "Launcher.Go of Acme.Build")]
    // .NET's own ways to run something else.
    [InlineData("class Build : Tamp.TampBuild { static int Main(string[] a) { System.Diagnostics.Process.Start(\"nuke\"); return Execute<Build>(a); } }", "Process.Start")]
    [InlineData("class Build : Tamp.TampBuild { static int Main(string[] a) { System.Reflection.Assembly.LoadFrom(\"x.dll\").EntryPoint!.Invoke(null, null); return Execute<Build>(a); } }", "Assembly.LoadFrom")]
    [InlineData("class Build : Tamp.TampBuild { static int Main(string[] a) { System.Activator.CreateInstance(System.Type.GetType(\"X, Y\")!); return Execute<Build>(a); } }", "Type.GetType")]
    [InlineData("class Build : Tamp.TampBuild { static unsafe int Main(string[] a) { delegate*<int> f = &G; f(); return Execute<Build>(a); } static int G() => 1; }", "function pointer")]
    [InlineData("class Build : Tamp.TampBuild { [System.Runtime.InteropServices.DllImport(\"x\")] static extern int Run(); static int Main(string[] a) { Run(); return Execute<Build>(a); } }", "native code")]
    // Not Tamp's TampBuild, or not started.
    [InlineData("class TampBuild { public static int Execute<T>(string[] a) => 0; } class Build : TampBuild { static int Main(string[] a) => Execute<Build>(a); }", "does not call TampBuild.Execute<T>")]
    [InlineData("class Build : Tamp.TampBuild { static int Main() => 0; static int Never(string[] a) => Execute<Build>(a); }", "does not call TampBuild.Execute<T>")]
    // Tamp's, but `--list` would not get to it, and it would run its default target (#281).
    [InlineData("class Build : Tamp.TampBuild { static int Main() => Execute<Build>(new string[0]); }", "does not use its arguments")]
    [InlineData("class Build : Tamp.TampBuild { static int Main(string[] args) => Execute<Build>(new[] { \"Pack\" }); }", "does not use its arguments")]
    [InlineData("class Build : Tamp.TampBuild { static int Main() => Run(\"Pack\"); static int Run(string target) => Execute<Build>(new[] { target }); }", "does not use its arguments")]
    public void A_Build_Whose_Main_Can_Go_Elsewhere_Is_Not_Run_And_The_Reason_Says_Where(string source, string reason)
    {
        var refusal = Refusal(source);

        Assert.NotNull(refusal);
        Assert.Contains("_build.csproj could not be shown to be a Tamp build, so it was not run", refusal, StringComparison.Ordinal);
        Assert.Contains(reason, refusal, StringComparison.Ordinal);
    }

    [Fact]
    public void A_Build_Compiled_Against_Nuke_Is_Not_Run_Whatever_Its_Packages_Say()
    {
        var refusal = Refusal("class Build : Tamp.TampBuild { static int Main(string[] a) => Execute<Build>(a); static object O() => new Nuke.Common.Marker(); }");

        Assert.Contains("compiled against Nuke.Common", refusal, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Nuke.Common")]
    [InlineData("nuke.common")]
    [InlineData("Nuke.Components")]
    [InlineData("Nuke.Utilities.Net")]
    public void A_Build_That_Resolves_To_A_Package_Of_Nukes_Is_Not_Run_And_The_Package_Is_Named(string package)
    {
        var refusal = Refusal(TampBuild, "Tamp.Core", "Acme.Build", package);

        Assert.Contains($"resolves to the package {package}, so it is a NUKE build", refusal, StringComparison.Ordinal);
        Assert.Contains("tamp migrate nuke", refusal, StringComparison.Ordinal);
    }

    [Fact]
    public void Tamp_Core_Has_To_Be_Among_The_Resolved_Packages() =>
        Assert.Contains("does not resolve to the package Tamp.Core", Refusal(TampBuild, "Acme.Build"), StringComparison.Ordinal);

    [Fact]
    public void Anything_But_The_Compiled_Assembly_As_What_Dotnet_Run_Starts_Is_Refused()
    {
        _build.Compile(TampBuild, ["Tamp.Core"]);
        Assert.Contains("RunCommand", _build.With("RunCommand", "/usr/bin/nuke").Run([]).Stderr, StringComparison.Ordinal);
        Assert.Contains("RunCommand", _build.With("RunCommand", "").Run([]).Stderr, StringComparison.Ordinal);
        Assert.Contains("RunCommand", _build.With("RunCommand", "dotnet", "exec other.dll").Run([]).Stderr, StringComparison.Ordinal);
        Assert.Contains("several target frameworks", _build.With("TargetPath", "").Run([]).Stderr, StringComparison.Ordinal);
        Assert.Contains("no package assets file", _build.With("ProjectAssetsFile", "").Run([]).Stderr, StringComparison.Ordinal);
        Assert.False(_build.WasRun);

        Assert.Equal(0, _build.With("RunCommand", "dotnet", $"exec \"{_build.Target}\"").Run([]).ExitCode);
        Assert.True(_build.WasRun);
    }

    [Fact]
    public void An_Answer_With_Anything_Else_In_It_Is_Not_Believed()
    {
        _build.Compile(TampBuild, ["Tamp.Core"]);

        var (exit, _, stderr) = _build.Invoker(properties => "something a target printed\n" + properties).Run(["--list"]);

        Assert.Equal(BuildProjectInvoker.NotRun, exit);
        Assert.Contains("could not be read", stderr, StringComparison.Ordinal);
        Assert.False(_build.WasRun);
    }

    [Fact]
    public void An_Output_That_Is_Not_An_Assembly_Is_Refused()
    {
        _build.Compile(TampBuild, ["Tamp.Core"]);
        File.WriteAllText(_build.Target, "MZ not really");

        Assert.Contains("could not be", _build.Invoker().Run(["--list"]).Stderr, StringComparison.Ordinal);
        Assert.False(_build.WasRun);
    }

    [Fact]
    public void A_Build_That_Does_Not_Compile_Names_The_Errors_And_Not_Their_Text()
    {
        _build.Compile(TampBuild, ["Tamp.Core"]);
        var source = Path.Combine(_build.Directory, "Build.cs");
        File.WriteAllText(source, "");
        var invoker = _build.Failing($"{source}(12,9): error CS0103: The name 'hunter2' does not exist [x]\n  other : error of mine: hunter2\n");

        var (exit, stdout, stderr) = invoker.Run(["Deploy", "--enforce", "agent"]);

        Assert.Equal((BuildProjectInvoker.NotRun, ""), (exit, stdout));
        Assert.Contains("does not compile, so it was not run. Errors: CS0103 in Build.cs line 12", stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", stderr, StringComparison.Ordinal);
        Assert.False(_build.WasRun);
    }

    /// <summary>Through a link above the repository a restore loses references to other projects, NUKE's among them.</summary>
    [Fact]
    public void The_Build_Is_Compiled_And_Run_Where_It_Really_Is()
    {
        var real = PhysicalPath.Of(Directory.CreateDirectory(Path.Combine(_build.Directory, "real", "repo", "build")).FullName);
        var link = Tamp.Migrate.Tests.DirectoryLink.Create(Path.Combine(_build.Directory, "link"), Path.Combine(_build.Directory, "real"));
        try
        {
            _build.Compile(TampBuild, ["Tamp.Core"]);

            Assert.Equal(0, _build.InvokerFor(Path.Combine(link, "repo", "build", "_build.csproj")).Run(["--list"]).ExitCode);

            Assert.Equal(["build", "run"], _build.Calls.Select(c => c[0]));
            Assert.All(_build.Calls, c => Assert.Contains(Path.Combine(real, "_build.csproj"), c, StringComparer.OrdinalIgnoreCase));
        }
        finally { Directory.Delete(link); }
    }

    /// <summary>It compiles: "does not compile" would send an agent looking for an error that isn't there.</summary>
    [Fact]
    public void A_Project_With_Several_Target_Frameworks_Is_Told_Apart_From_One_That_Does_Not_Compile()
    {
        _build.Compile(TampBuild, ["Tamp.Core"]);
        var refusal = _build.Failing($"{_build.Project} : error MSB4057: The target \"ComputeRunArguments\" does not exist in the project.\n").Run(["--list"]).Stderr;

        Assert.Contains("several target frameworks", refusal, StringComparison.Ordinal);
        Assert.DoesNotContain("does not compile", refusal, StringComparison.Ordinal);
        Assert.False(_build.WasRun);
    }

    /// <summary>#346: a list of one is no choice. It is checked and run for that one.</summary>
    [Fact]
    public void A_Project_With_One_Framework_In_TargetFrameworks_Is_Run_For_It()
    {
        _build.Compile(TampBuild, ["Tamp.Core"]);

        Assert.Equal((0, "ran", ""), _build.Listing("net10.0").Run(["Pack"]));

        Assert.Equal(["build", "msbuild", "build", "run"], _build.Calls.Select(c => c[0]));
        Assert.Equal(["-f", "net10.0"], _build.Calls[2].Skip(2).Take(2));
        Assert.Equal(["--framework", "net10.0", "--", "Pack"], _build.Calls[3].TakeLast(4));
    }

    [Fact]
    public void A_Project_With_Several_Is_Not_Run_And_The_Switch_Is_Named()
    {
        _build.Compile(TampBuild, ["Tamp.Core"]);

        var (exit, _, stderr) = _build.Listing("net10.0;net11.0").Run(["Pack"]);

        Assert.Equal(BuildProjectInvoker.NotRun, exit);
        Assert.Contains("several target frameworks (net10.0, net11.0)", stderr, StringComparison.Ordinal);
        Assert.Contains("--framework net10.0", stderr, StringComparison.Ordinal);
        Assert.False(_build.WasRun);
    }

    /// <summary>With the framework named it is held to the same check.</summary>
    [Fact]
    public void A_Nuke_Build_With_One_Framework_In_TargetFrameworks_Is_Refused()
    {
        _build.Compile("class Build : Nuke.Common.NukeBuild { static int Main() => Execute<Build>(); }", ["Nuke.Common"]);

        Assert.Equal(BuildProjectInvoker.NotRun, _build.Listing("net10.0").Run(["--list"]).ExitCode);
        Assert.False(_build.WasRun);
    }

    // ------------------------------------------------------------------ every tool

    [Fact]
    public void Every_Tool_That_Starts_The_Build_Returns_The_Reason_Instead()
    {
        _build.Compile("class Build : Acme.Build.CompanyBuild { static int Main() => Execute<Build>(); }", ["Tamp.Core"]);
        var tools = new TampMcpTools(_build.Invoker());

        foreach (var answer in new[] { tools.ListTargets(), tools.DescribeTarget("Pack"), tools.Plan("Pack") })
        {
            using var document = JsonDocument.Parse(answer);
            Assert.Contains("could not be shown to be a Tamp build", document.RootElement.GetProperty("error").GetString(), StringComparison.Ordinal);
        }
        Assert.Contains("could not be shown to be a Tamp build", tools.RunTarget("Deploy"), StringComparison.Ordinal);
        Assert.False(_build.WasRun);
    }

    [Fact]
    public void A_Build_Is_Started_As_It_Was_Compiled_And_Checked()
    {
        _build.Compile(TampBuild, ["Tamp.Core"]);

        Assert.Equal((0, "ran", ""), _build.Invoker().Run(["Pack"]));

        Assert.Equal(["build", "run"], _build.Calls.Select(c => c[0]));
        Assert.Equal(["run", "--no-build", "--no-launch-profile", "--project", PhysicalPath.Of(_build.Project), "--", "Pack"], _build.Calls[1]);
    }
}

/// <summary>A build project as the SDK leaves it after a build, made without one.</summary>
internal sealed class GuardedBuild : IDisposable
{
    private static readonly MetadataReference[] Platform = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator).Where(p => Path.GetFileName(p) is var n && (n.StartsWith("System.", StringComparison.Ordinal) || n is "Tamp.Core.dll" or "netstandard.dll" or "mscorlib.dll"))
        .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)).ToArray();

    private static readonly MetadataReference NukeCommon = Library("Nuke.Common", """
        namespace Nuke.Common
        {
            public class Marker { }
            public abstract class NukeBuild { protected static int Execute<T>() where T : NukeBuild => 0; }
        }
        """);

    private static readonly MetadataReference Acme = Library("Acme.Build", """
        namespace Acme.Build
        {
            public abstract class CompanyBuild : Nuke.Common.NukeBuild { protected static new int Execute<T>() where T : CompanyBuild => 0; }
            public abstract class AcmeTampBuild : Tamp.TampBuild { }
            public static class Eager { public static int Code = Launcher.Go(); }
            public struct Item { }
            public interface ISortable<T> : System.IComparable<T> { int System.IComparable<T>.CompareTo(T? other) => Launcher.Go(); }
            public static class Launcher { public static int Go() => 0; public static int Start<T>() where T : CompanyBuild => 0; }
        }
        """, NukeCommon);

    private readonly Dictionary<string, string> _properties = new(StringComparer.Ordinal);

    public string Directory { get; } = System.IO.Directory.CreateTempSubdirectory("tamp-guard-").FullName;
    public string Project => Path.Combine(Directory, "_build.csproj");
    public string Target => Path.Combine(Directory, "bin", "_build.dll");
    public List<IReadOnlyList<string>> Calls { get; } = [];
    public List<TimeSpan> Limits { get; } = [];
    public bool WasRun => Calls.Any(c => c[0] == "run");

    public void Dispose()
    {
        try { System.IO.Directory.Delete(Directory, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the OS temp directory */ }
    }

    public void Compile(string source, IReadOnlyList<string> packages)
    {
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(Target)!);
        var tree = CSharpSyntaxTree.ParseText(source);
        var compilation = CSharpCompilation.Create("_build", [tree], [.. Platform, NukeCommon, Acme],
            new CSharpCompilationOptions(OutputKind.ConsoleApplication, allowUnsafe: true, nullableContextOptions: NullableContextOptions.Enable));
        using (var output = File.Create(Target))
        {
            var emitted = compilation.Emit(output);
            Assert.True(emitted.Success, string.Join("\n", emitted.Diagnostics));
        }
        var assets = Path.Combine(Directory, "project.assets.json");
        File.WriteAllText(assets, JsonSerializer.Serialize(new { libraries = packages.ToDictionary(p => p + "/1.0.0", _ => new { type = "package" }) }));
        _properties["TargetPath"] = Target;
        _properties["RunCommand"] = Path.ChangeExtension(Target, OperatingSystem.IsWindows() ? ".exe" : null);
        _properties["RunArguments"] = "";
        _properties["ProjectAssetsFile"] = assets;
    }

    public BuildProjectInvoker Invoker(Func<string, string>? answer = null) => Invoker(_properties, answer);

    /// <summary>The invoker, where the output of <c>dotnet build</c> or <c>dotnet run</c> is not read to the end (#319).</summary>
    public BuildProjectInvoker Invoker(string cutOff) => Invoker(_properties, null, null, cutOff);

    /// <summary>The invoker for this build with one property of the project (and the run arguments) different.</summary>
    public BuildProjectInvoker With(string name, string value, string runArguments = "") =>
        Invoker(new Dictionary<string, string>(_properties) { ["RunArguments"] = runArguments, [name] = value }, null);

    public BuildProjectInvoker Failing(string stderr) => new(Project, (_, arguments, _) =>
    {
        Calls.Add(arguments);
        return new MigrateRun(1, JsonSerializer.Serialize(new { Properties = _properties }), stderr);
    });

    /// <summary>The invoker for a project with <c>TargetFrameworks</c>: built without one named, it has no ComputeRunArguments.</summary>
    public BuildProjectInvoker Listing(string frameworks) => new(Project, (_, arguments, _) =>
    {
        Calls.Add(arguments);
        return arguments[0] switch
        {
            "msbuild" => new MigrateRun(0, JsonSerializer.Serialize(new { Properties = new { TargetFrameworks = frameworks, TargetFramework = "" } }), ""),
            "build" when !arguments.Contains("-f") => new MigrateRun(1, "", $"{Project} : error MSB4057: The target \"ComputeRunArguments\" does not exist in the project.\n"),
            "build" => new MigrateRun(0, JsonSerializer.Serialize(new { Properties = _properties }), ""),
            _ => new MigrateRun(0, "ran", ""),
        };
    });

    public BuildProjectInvoker InvokerFor(string project) => Invoker(_properties, null, project);

    private BuildProjectInvoker Invoker(Dictionary<string, string> properties, Func<string, string>? answer, string? project = null, string? cutOff = null) => new(project ?? Project, (_, arguments, limit) =>
    {
        Calls.Add(arguments);
        Limits.Add(limit);
        var json = JsonSerializer.Serialize(new { Properties = properties });
        return new MigrateRun(0, arguments[0] == "build" ? answer?.Invoke(json) ?? json : "ran", "") { OutputIncomplete = arguments[0] == cutOff };
    });

    private static MetadataReference Library(string name, string source, params MetadataReference[] references)
    {
        using var output = new MemoryStream();
        var emitted = CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(source)], [.. Platform, .. references],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)).Emit(output);
        Assert.True(emitted.Success, string.Join("\n", emitted.Diagnostics));
        return MetadataReference.CreateFromImage(output.ToArray());
    }
}
