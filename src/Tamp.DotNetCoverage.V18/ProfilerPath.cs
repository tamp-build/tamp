using System.Runtime.InteropServices;

namespace Tamp.DotNetCoverage.V18;

/// <summary>
/// On Windows, the .NET runtime does not load dotnet-coverage's profiler from a path that is too long. The command then
/// runs without it, the coverage file is empty, and dotnet-coverage exits 0 (#337).
/// </summary>
internal static class ProfilerPath
{
    /// <summary>
    /// Measured with dotnet-coverage 18.6.2 and 18.12.0 on .NET 10 and 11, with long paths enabled in Windows: 250
    /// characters work and 251 do not. It is less than MAX_PATH because dotnet-coverage puts <c>\\?\</c> before the path.
    /// </summary>
    internal const int Longest = 250;

    /// <summary>
    /// What to say about a run that exited 0; null if nothing is wrong with it. An empty file alone is not wrong: a command
    /// that starts no .NET program leaves one too. It is when the profiler could not have been loaded.
    /// </summary>
    internal static string? Problem(string tool, string output)
    {
        if (!IsEmpty(output) || Find(tool) is not { } profiler || profiler.Length <= Longest) return null;
        return $"dotnet-coverage exited 0 but collected nothing: '{output}' is empty. Windows cannot load its profiler from a path longer than " +
            $"{Longest} characters, and '{profiler}' has {profiler.Length}. Move the repository to a path that is shorter by at least {profiler.Length - Longest} character(s). " +
            "Or install the tool outside of the repository (dotnet tool install --global dotnet-coverage) and set UseSystemPath = true on its [NuGetPackage].";
    }

    /// <summary>Whether dotnet-coverage wrote a file with no module in it: the bare header of its binary format, or an XML root with nothing in it.</summary>
    internal static bool IsEmpty(string output)
    {
        const int binaryHeader = 10, moreThanAnEmptyReport = 1024;
        try
        {
            if (new FileInfo(output) is not { Exists: true, Length: < moreThanAnEmptyReport } file) return false;
            if (file.Length <= binaryHeader) return true;
            var text = File.ReadAllText(output);
            return text.Contains("<packages />", StringComparison.Ordinal) || text.Contains("<results />", StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    // `dotnet tool install` puts the package in .store, beside the executable.
    private static string? Find(string tool)
    {
        var store = Path.Combine(Path.GetDirectoryName(tool) ?? "", ".store", "dotnet-coverage");
        var name = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "MicrosoftInstrumentationEngine_arm64.dll" : "MicrosoftInstrumentationEngine_x64.dll";
        try
        {
            return Directory.Exists(store) ? Directory.EnumerateFiles(store, name, SearchOption.AllDirectories).FirstOrDefault() : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
