namespace Tamp;

/// <summary>
/// The variables that <c>dotnet run</c> of SDK 11 sets for the build it starts, and that name the directories of its own
/// SDK. A <c>dotnet</c> of an older SDK that inherits them loads the newer SDK's targets and fails with MSB4062 (#336).
/// </summary>
/// <remarks>
/// <c>dotnet run</c> sets only what is not set already, and it leaves no sign of which it did. So the <c>tamp</c> command,
/// which still sees the user's environment, names what the user had set (<see cref="Record"/>), and the build removes a
/// variable that is not named and holds an SDK's own directory (<see cref="Restore()"/>).
/// Without <c>tamp</c> (<c>dotnet run --project build</c>) nobody can say whose such a value is: it is removed.
/// </remarks>
internal static class SdkVariables
{
    /// <summary>From <c>tamp</c> to the build it starts, and no further: the names that the user had set, with <c>;</c> between them.</summary>
    internal const string UserSet = "TAMP_USER_MSBUILD_VARIABLES";

    internal static readonly string[] Names = ["MSBuildSDKsPath", "MSBuildExtensionsPath"];

    /// <summary>Name the variables that are set in <paramref name="environment"/>, before <c>dotnet run</c> gets it.</summary>
    internal static void Record(IDictionary<string, string?> environment)
    {
        var set = Names.Where(name => environment.TryGetValue(name, out var value) && !string.IsNullOrEmpty(value)).ToList();
        if (set.Count > 0) environment[UserSet] = string.Join(';', set);
        else environment.Remove(UserSet); // one from an outer build says nothing about this one
    }

    /// <summary>
    /// Give this process, and so every process it starts, the user's values back: none, for what <c>dotnet run</c> set.
    /// To be called before the build does anything, so that what the build sets itself stays.
    /// </summary>
    internal static void Restore() => Restore(Environment.GetEnvironmentVariable, name => Environment.SetEnvironmentVariable(name, null));

    internal static void Restore(Func<string, string?> get, Action<string> remove)
    {
        var userSet = get(UserSet)?.Split(';') ?? [];
        foreach (var name in Names)
            if (get(name) is { Length: > 0 } value && !userSet.Contains(name) && IsOfAnSdk(value))
                remove(name);
        remove(UserSet);
    }

    // `<dotnet>/sdk/<version>`, or the `Sdks` directory in it.
    private static bool IsOfAnSdk(string path)
    {
        var directory = Path.TrimEndingDirectorySeparator(path);
        if (Path.GetFileName(directory) == "Sdks") directory = Path.GetDirectoryName(directory) ?? directory;
        return File.Exists(Path.Combine(directory, "dotnet.dll"));
    }
}
