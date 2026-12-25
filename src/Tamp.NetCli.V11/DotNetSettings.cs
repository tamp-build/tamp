namespace Tamp.NetCli.V11;

/// <summary>
/// Verbosity levels accepted by the .NET 11 SDK <c>--verbosity</c> flag.
/// </summary>
public enum DotNetVerbosity
{
    Quiet,
    Minimal,
    Normal,
    Detailed,
    Diagnostic,
}

/// <summary>
/// Common base for the per-command settings classes in this module.
/// Holds the shared knobs (project path, verbosity, environment) and
/// provides helpers for building the argument list.
/// </summary>
public abstract class DotNetSettingsBase
{
    /// <summary>
    /// Path to the project, solution, or directory the command targets.
    /// Null lets <c>dotnet</c> auto-discover from the current directory.
    /// </summary>
    public string? Project { get; set; }

    public DotNetVerbosity? Verbosity { get; set; }

    public string? WorkingDirectory { get; set; }

    /// <summary>
    /// Additional environment variables to set on the spawned process.
    /// </summary>
    public Dictionary<string, string> EnvironmentVariables { get; } = new();

    /// <summary>
    /// Subclasses build the per-verb argument list here, starting with
    /// the verb itself.
    /// </summary>
    protected abstract IEnumerable<string> BuildVerbArguments();

    /// <summary>
    /// Subclasses override when their plan should declare typed Secrets so
    /// the runner's redaction table covers their values in any logged
    /// output. Default: no secrets.
    /// </summary>
    protected virtual IReadOnlyList<Secret> BuildSecrets() => Array.Empty<Secret>();

    /// <summary>
    /// Variables a verb itself needs in the child's environment. They win over <see cref="EnvironmentVariables"/>.
    /// </summary>
    private protected virtual void AddVerbEnvironment(Dictionary<string, string> environment) { }

    public CommandPlan ToCommandPlan()
    {
        var args = new List<string>(BuildVerbArguments());
        AddCommonArguments(args);
        var env = new Dictionary<string, string>(EnvironmentVariables)
        {
            ["DOTNET_NOLOGO"] = "1",
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
        };
        AddVerbEnvironment(env);
        return new CommandPlan
        {
            Executable = "dotnet",
            Arguments = args,
            Environment = env,
            WorkingDirectory = WorkingDirectory,
            Secrets = BuildSecrets(),
        };
    }

    private void AddCommonArguments(List<string> args)
    {
        if (Verbosity is { } v)
        {
            args.Add("--verbosity");
            args.Add(VerbosityFlag(v));
        }
    }

    private static string VerbosityFlag(DotNetVerbosity v) => v switch
    {
        DotNetVerbosity.Quiet => "quiet",
        DotNetVerbosity.Minimal => "minimal",
        DotNetVerbosity.Normal => "normal",
        DotNetVerbosity.Detailed => "detailed",
        DotNetVerbosity.Diagnostic => "diagnostic",
        _ => throw new ArgumentOutOfRangeException(nameof(v), v, "Unknown verbosity."),
    };

    protected static string? ConfigurationToken(Configuration? c) => c switch
    {
        Configuration.Debug => "Debug",
        Configuration.Release => "Release",
        null => null,
        _ => throw new ArgumentOutOfRangeException(nameof(c), c, "Unknown configuration."),
    };

    /// <summary>
    /// The command-line switch for one MSBuild property, quoted so that MSBuild reads back
    /// <paramref name="value"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// MSBuild splits a <c>-p:</c> switch at every <c>;</c> and <c>,</c> outside double quotes, and drops the
    /// quotes. So a value with a separator is quoted, and a literal quote is written as <c>%22</c>. The quotes are
    /// for MSBuild, not for a shell: Tamp starts the process without one, on every OS.
    /// </para>
    /// <para>
    /// Quoted and not escaped as <c>%3B</c>, because MSBuild does not split a property at an escaped semicolon: with
    /// <c>RuntimeIdentifiers=win-x64%3Blinux-x64</c> a project sees one runtime identifier, not two.
    /// </para>
    /// <para>
    /// <c>%XX</c> stays the MSBuild escape it has always been here, so a caller who wrote <c>A%3BB</c> gets what they
    /// got before; a literal <c>%41</c> is written <c>%2541</c>. A value the caller already put in quotes is passed on
    /// unchanged for the same reason.
    /// </para>
    /// </remarks>
    private protected static string PropertySwitch(string name, string? value) => $"-p:{name}={QuotePropertyValue(value ?? "")}";

    private static string QuotePropertyValue(string value)
    {
        var hasQuote = value.Contains('"');
        var hasSeparator = value.AsSpan().ContainsAny(';', ',');
        if (!hasQuote && !hasSeparator) return value;

        var wrapped = value.Length > 1 && value[0] == '"' && value[^1] == '"';
        if (hasQuote && (wrapped || hasSeparator) && !HasSeparatorOutsideQuotes(value)) return value;

        value = value.Replace("\"", "%22", StringComparison.Ordinal);
        if (!hasSeparator) return value;

        // A backslash before the closing quote would escape it.
        var trailingBackslashes = value.Length - value.TrimEnd('\\').Length;
        return $"\"{value}{new string('\\', trailingBackslashes)}\"";
    }

    private static bool HasSeparatorOutsideQuotes(string value)
    {
        var inQuotes = false;
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '"' && (i == 0 || value[i - 1] != '\\')) inQuotes = !inQuotes;
            else if (!inQuotes && value[i] is ';' or ',') return true;
        }
        return false;
    }
}
