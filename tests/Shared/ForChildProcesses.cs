using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Tamp.Tests;

/// <summary>
/// Tamp's assemblies for a process that a test starts. On Windows as they were built, from <c>src/*/bin</c>, and not from
/// beside the test assembly (#370). With coverage on, Coverlet changes those. A process that has loaded one writes its counts when it
/// exits, under a mutex whose name is the same for everything called <c>Tamp.*</c>, in every process on the machine. If its
/// owner is killed then, the processes that wait for it die with an <see cref="AbandonedMutexException"/>, and any test can
/// have started one of them.
/// </summary>
/// <remarks>
/// On Linux and macOS this has not been seen, and some code runs only in such a process there (<c>ChildSignals</c>). So there
/// it is the assembly beside the tests, whose coverage counts.
/// </remarks>
internal static class ForChildProcesses
{
    private static readonly ConcurrentDictionary<string, string> Found = new(StringComparer.Ordinal);

    /// <summary>The path of <paramref name="assembly"/> (<c>Tamp.Cli</c>) for the framework that the tests run on, with what it needs beside it.</summary>
    public static string File(string assembly) => Found.GetOrAdd(assembly, name =>
    {
        if (!OperatingSystem.IsWindows()) return Path.Combine(AppContext.BaseDirectory, name + ".dll");
        var pattern = typeof(ForChildProcesses).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "BuiltAssembly").Value!;
        var path = Path.GetFullPath(pattern.Replace("*", name, StringComparison.Ordinal));
        if (!System.IO.File.Exists(path)) throw new FileNotFoundException($"{name} has not been built: {path}", path);
        if (IsInstrumented(path)) throw new InvalidOperationException($"Coverlet has changed {path}. A process that a test starts must not load it (#370).");
        return path;
    });

    /// <summary>Whether Coverlet has put its counters into an assembly.</summary>
    public static bool IsInstrumented(string path)
    {
        using var file = new PEReader(System.IO.File.OpenRead(path));
        var metadata = file.GetMetadataReader();
        return metadata.TypeDefinitions.Any(t => metadata.StringComparer.StartsWith(metadata.GetTypeDefinition(t).Namespace, "Coverlet."));
    }
}
