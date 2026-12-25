namespace Tamp.DotNetCoverage.V18;

/// <summary>
/// Wrapper for Microsoft's <c>dotnet-coverage</c> tool, major
/// version 18. Two verbs are surfaced: <c>Collect</c> wraps a child
/// command with coverage collection, and <c>Merge</c> combines
/// (and optionally converts the format of) collected coverage files.
/// </summary>
/// <remarks>
/// Resolve the tool via <see cref="NuGetPackageAttribute"/>:
/// <code>
/// [NuGetPackage("dotnet-coverage", Version = "18.12.0")] readonly Tool Coverage;
/// </code>
/// or hand-construct from a known path. The tool is published as a
/// .NET global tool — the <c>[NuGetPackage]</c> attribute installs and
/// caches it on first use.
/// <para>
/// Sonar integration recipe: Collect into binary <c>.coverage</c>,
/// Merge with <c>OutputFormat = Cobertura</c> to convert, then point
/// <c>SonarScanner</c>'s <c>sonar.cs.cobertura.reportsPaths</c> at the
/// resulting cobertura XML.
/// </para>
/// </remarks>
public static class DotNetCoverage
{
    /// <summary>
    /// Run <paramref name="inner"/> under <c>dotnet-coverage collect</c>.
    /// The wrapped command's executable, arguments, working directory,
    /// environment, and registered secrets are preserved; output flags
    /// for the coverage tool are layered on top.
    /// </summary>
    /// <remarks>
    /// The wrapped command follows a <c>--</c>, so it gets all of its arguments, also those that
    /// <c>dotnet-coverage</c> knows itself (<c>--settings</c>, <c>--output</c>, <c>--nologo</c>). In the plan, a double
    /// quote in one of them, and a backslash at its end, is escaped for <c>dotnet-coverage</c>.
    /// <para>
    /// On Windows, <c>dotnet-coverage</c> collects nothing and exits 0 when it is installed at a path that is too long for
    /// its profiler. The run of the plan then fails, with a message that says so.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// <paramref name="inner"/> has a space in its executable, and either no arguments or a single one that is the same text
    /// as the executable. <c>dotnet-coverage</c> cannot start that.
    /// </exception>
    public static CommandPlan Collect(Tool tool, CommandPlan inner, Action<DotNetCoverageCollectSettings>? configure = null)
    {
        if (tool is null) throw new ArgumentNullException(nameof(tool));
        if (inner is null) throw new ArgumentNullException(nameof(inner));
        var s = new DotNetCoverageCollectSettings();
        configure?.Invoke(s);
        return BuildCollectPlan(tool, inner, s);
    }

    /// <summary>
    /// Object-init equivalent of <see cref="Collect(Tool, CommandPlan, Action{DotNetCoverageCollectSettings}?)"/>
    /// (TAM-161). Both shapes produce identical CommandPlans.
    /// </summary>
    public static CommandPlan Collect(Tool tool, CommandPlan inner, DotNetCoverageCollectSettings settings)
    {
        if (tool is null) throw new ArgumentNullException(nameof(tool));
        if (inner is null) throw new ArgumentNullException(nameof(inner));
        if (settings is null) throw new ArgumentNullException(nameof(settings));
        return BuildCollectPlan(tool, inner, settings);
    }

    private static CommandPlan BuildCollectPlan(Tool tool, CommandPlan inner, DotNetCoverageCollectSettings s)
    {
        var args = new List<string> { "collect" };
        if (!string.IsNullOrEmpty(s.SessionId)) { args.Add("--session-id"); args.Add(s.SessionId!); }
        if (!string.IsNullOrEmpty(s.Settings)) { args.Add("--settings"); args.Add(s.Settings!); }
        foreach (var f in s.IncludeFiles) { args.Add("--include-files"); args.Add(f); }
        if (!string.IsNullOrEmpty(s.Output)) { args.Add("--output"); args.Add(s.Output!); }
        if (s.OutputFormat is { } fmt) { args.Add("--output-format"); args.Add(fmt.ToFlagValue()); }
        if (!string.IsNullOrEmpty(s.LogFile)) { args.Add("--log-file"); args.Add(s.LogFile!); }
        if (s.LogLevel is { } ll) { args.Add("--log-level"); args.Add(ll.ToString()); }
        if (s.DisableConsoleOutput) args.Add("--disable-console-output");
        if (s.NoLogo) args.Add("--nologo");

        // With no arguments, dotnet-coverage splits the command at its first space and starts what is before it. It does the
        // same with a single argument that is the same text as the command, and loses that argument (#332).
        var repeatsExecutable = inner.Arguments.Count == 1 && inner.Arguments[0] == inner.Executable && EscapeInnerArgument(inner.Executable) == inner.Executable;
        if ((inner.Arguments.Count == 0 || repeatsExecutable) && inner.Executable.Contains(' '))
            throw new InvalidOperationException(
                $"DotNetCoverage.Collect cannot run '{inner.Executable}' {(repeatsExecutable ? "with its own path as the only argument" : "without arguments")}: " +
                "dotnet-coverage would take the part before the first space for the program. " +
                $"Give the command {(repeatsExecutable ? "another" : "an")} argument, or a path without a space.");

        // Without the separator, dotnet-coverage takes every inner argument it knows itself, such as --settings,
        // --output or --nologo, and the inner command never sees it (#258).
        args.Add("--");
        if (repeatsExecutable)
            args.Add($"{inner.Executable} \"{inner.Arguments[0]}\""); // the command line that dotnet-coverage splits
        else
        {
            args.Add(inner.Executable);
            foreach (var a in inner.Arguments) args.Add(EscapeInnerArgument(a));
        }

        // Inner plan's environment + working directory + secrets propagate.
        // The collect wrapper layers its own env vars on top of the inner's.
        var env = new Dictionary<string, string>(inner.Environment);
        foreach (var (k, v) in s.EnvironmentVariables) env[k] = v;

        var directory = s.WorkingDirectory ?? inner.WorkingDirectory ?? tool.WorkingDirectory;
        var output = Path.GetFullPath(Path.Combine(directory ?? "", string.IsNullOrEmpty(s.Output) ? DefaultOutput(s.OutputFormat) : s.Output));
        return new CommandPlan
        {
            Executable = tool.Executable.Value,
            Arguments = args,
            Environment = env,
            WorkingDirectory = directory,
            Secrets = WithEscapedForms(inner.Secrets),
            StandardInput = inner.StandardInput,
            ProblemAfterSuccess = OperatingSystem.IsWindows() ? () => ProfilerPath.Problem(tool.Executable.Value, output) : null,
        };
    }

    private static string DefaultOutput(CoverageFormat? format) => format switch
    {
        CoverageFormat.Cobertura => "output.cobertura.xml",
        CoverageFormat.Xml => "output.xml",
        _ => "output.coverage",
    };

    /// <summary>
    /// dotnet-coverage puts each inner argument between double quotes and joins them to one command line, without
    /// escaping what is in them. So a quote, and a backslash before a quote or at the end, is escaped here (#263).
    /// .NET splits that command line by the same rules on every OS.
    /// </summary>
    private static string EscapeInnerArgument(string argument)
    {
        var trailingBackslashes = argument.Length - argument.TrimEnd('\\').Length;
        return EscapeQuotes(argument) + new string('\\', trailingBackslashes);
    }

    private static string EscapeQuotes(string value)
    {
        if (!value.Contains('"')) return value;
        var escaped = new System.Text.StringBuilder(value.Length + 8);
        var backslashes = 0;
        foreach (var c in value)
        {
            if (c == '"') escaped.Append('\\', backslashes + 1);
            backslashes = c == '\\' ? backslashes + 1 : 0;
            escaped.Append(c);
        }
        return escaped.ToString();
    }

    /// <summary>Redaction looks for the literal value, so a secret that changes when it is escaped is registered in both forms.</summary>
    private static IReadOnlyList<Secret> WithEscapedForms(IReadOnlyList<Secret> secrets)
    {
        var escaped = secrets.Where(s => s.Reveal().Contains('"')).Select(s => s.Derive(EscapeQuotes)).ToList();
        return escaped.Count == 0 ? secrets : [.. secrets, .. escaped];
    }

    /// <summary>
    /// Merge multiple coverage reports into one, optionally converting
    /// the output format. Doubles as the format-conversion path:
    /// <c>dotnet-coverage</c> doesn't have a separate <c>convert</c>
    /// verb; pass a single input + a different <see cref="DotNetCoverageMergeSettings.OutputFormat"/>
    /// to convert.
    /// </summary>
    public static CommandPlan Merge(Tool tool, Action<DotNetCoverageMergeSettings> configure)
    {
        if (tool is null) throw new ArgumentNullException(nameof(tool));
        if (configure is null) throw new ArgumentNullException(nameof(configure));
        var s = new DotNetCoverageMergeSettings();
        configure(s);
        return BuildMergePlan(tool, s);
    }

    /// <summary>
    /// Object-init equivalent of <see cref="Merge(Tool, Action{DotNetCoverageMergeSettings})"/>
    /// (TAM-161). Both shapes produce identical CommandPlans.
    /// </summary>
    public static CommandPlan Merge(Tool tool, DotNetCoverageMergeSettings settings)
    {
        if (tool is null) throw new ArgumentNullException(nameof(tool));
        if (settings is null) throw new ArgumentNullException(nameof(settings));
        return BuildMergePlan(tool, settings);
    }

    private static CommandPlan BuildMergePlan(Tool tool, DotNetCoverageMergeSettings s)
    {
        if (s.Inputs.Count == 0)
            throw new InvalidOperationException("DotNetCoverage.Merge requires at least one input file.");

        var args = new List<string> { "merge" };
        if (!string.IsNullOrEmpty(s.Output)) { args.Add("--output"); args.Add(s.Output!); }
        if (s.OutputFormat is { } fmt) { args.Add("--output-format"); args.Add(fmt.ToFlagValue()); }
        if (s.RemoveInputFiles) args.Add("--remove-input-files");
        if (!string.IsNullOrEmpty(s.LogFile)) { args.Add("--log-file"); args.Add(s.LogFile!); }
        if (s.LogLevel is { } ll) { args.Add("--log-level"); args.Add(ll.ToString()); }
        if (s.DisableConsoleOutput) args.Add("--disable-console-output");
        if (s.NoLogo) args.Add("--nologo");
        // Inputs are positional, last.
        foreach (var input in s.Inputs) args.Add(input);

        return new CommandPlan
        {
            Executable = tool.Executable.Value,
            Arguments = args,
            Environment = new Dictionary<string, string>(s.EnvironmentVariables),
            WorkingDirectory = s.WorkingDirectory ?? tool.WorkingDirectory,
        };
    }
}
