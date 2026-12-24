using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Tamp.Cli.Mcp;

namespace Tamp.Migrate.Verify;

/// <summary>
/// Starts a migrated build that compiles, with <c>--list</c> and nothing else (tamp-build/tamp#281): Tamp constructs the build
/// and its target graph, prints the targets and runs none. That does run the build class's constructor and field
/// initializers, which are the repository's own code. A build that can't be shown to be Tamp's is not started
/// (<see cref="BuildGuard"/>, the check <c>tamp mcp</c> makes): NUKE ignores <c>--list</c> and runs its default target.
/// </summary>
/// <param name="run">Runs <c>dotnet</c>: executable, arguments, working directory, time limit.</param>
internal sealed class BuildStarter(Func<string, IReadOnlyList<string>, string, TimeSpan, DotnetBuildCompiler.Finished> run)
{
    private const int MaxMessage = 600;

    // Shorter values are words and numbers that stand in any text: taking them out would garble it and protect nothing.
    private const int MinValue = 5;
    private const int MinPart = 8;

    /// <summary>As every <c>tamp mcp</c> tool starts a build: what was just compiled and checked, without a launch profile.</summary>
    internal static IReadOnlyList<string> Arguments(string project) => ["run", "--no-build", "--no-launch-profile", "--project", project, "--", "--list"];

    /// <param name="root">The repository root (absolute): where it is started, as <c>tamp</c> does.</param>
    /// <param name="project">The build project (absolute).</param>
    /// <param name="timeout">How long compiling and running it may take.</param>
    public BuildStart Start(string root, string project, TimeSpan timeout)
    {
        if (ExecutableLocator.Current.ResolveDotnet(root) is not { } dotnet) return BuildStart.NotVerified("dotnet wasn't found, so the build was not started.");
        var clock = Stopwatch.StartNew();
        try
        {
            var built = run(dotnet, BuildGuard.Arguments(project), root, timeout);
            if (built.TimedOut) return BuildStart.NotVerified($"The time limit was reached before the build could be started. {RaiseIt}");
            if (built.OutputIncomplete) return BuildStart.NotVerified($"Compiling the build to check it {built.CutOff}, so the build was not started.");
            if (BuildGuard.Problem(project, built.ExitCode, built.StandardOutput, built.StandardError) is { } refused) return BuildStart.NotVerified(refused);

            var ran = run(dotnet, Arguments(project), root, timeout - clock.Elapsed);
            return ran.TimedOut
                ? BuildStart.NotVerified($"Run with --list, the build did not end within the time limit and was stopped. Its constructor or a field initializer may be waiting for something. {RaiseIt}")
                : ran.OutputIncomplete ? BuildStart.NotVerified($"Run with --list, the build {ran.CutOff}.")
                : Read(ran.ExitCode, ran.StandardError, root, Environment.GetEnvironmentVariables());
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return BuildStart.NotVerified($"dotnet couldn't be started ({ex.GetType().Name}), so the build was not started.");
        }
    }

    private const string RaiseIt = "--verify-timeout <seconds> raises the limit.";

    // The runtime's own report of an exception nothing caught, and the ones inside it, outermost first.
    private static readonly Regex Thrown = new(@"^(?:Unhandled exception[.:]| --->)\s+(?<type>[A-Za-z_][\w.+`]*)(?::\s?(?<message>[^\r\n]*))?\r?$",
        RegexOptions.Multiline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));

    // Of these only what is inside says anything. `new T()` wraps what a constructor throws in the first.
    private static readonly HashSet<string> Wrappers = new(StringComparer.Ordinal)
    {
        "System.Reflection.TargetInvocationException", "System.TypeInitializationException", "System.AggregateException",
    };

    private static readonly Regex Credentials = new(@"(?<=://)[^/\s'""]*@", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    /// <summary>
    /// What a finished <c>--list</c> says. Of what the build printed only the exception that ended it is kept: its type, and the
    /// first line of its message without the values of the environment variables the build was given.
    /// </summary>
    internal static BuildStart Read(int exitCode, string stderr, string root, IDictionary environment)
    {
        if (exitCode == 0) return new BuildStart { Outcome = StartOutcome.Started };

        var (type, message) = Exception(exitCode, stderr);
        return new BuildStart
        {
            Outcome = StartOutcome.Failed,
            ExitCode = exitCode,
            ExceptionType = type,
            Message = message is null ? null : Safe(message, root, environment),
            Reason = type is not null ? null
                : $"It exited with code {exitCode.ToString(CultureInfo.InvariantCulture)} and named no exception. What it printed is not repeated here: run the build with --list to read it.",
        };
    }

    private static (string? Type, string? Message) Exception(int exitCode, string stderr)
    {
        // The last report: what comes before it the build printed itself.
        var start = stderr.LastIndexOf("Unhandled exception", StringComparison.Ordinal);
        if (start >= 0)
        {
            var chain = Thrown.Matches(stderr[start..]).ToList();
            if ((chain.Find(m => !Wrappers.Contains(m.Groups["type"].Value)) ?? chain.LastOrDefault()) is { } said)
                return (said.Groups["type"].Value, said.Groups["message"].Value.Trim());
        }
        // Execute<T> catches this one type, prints "tamp: <message>" and returns 1.
        var caught = stderr.ReplaceLineEndings("\n").Split('\n').LastOrDefault(l => l.StartsWith("tamp: ", StringComparison.Ordinal));
        return exitCode == 1 && caught is not null ? (typeof(InvalidOperationException).FullName, caught["tamp: ".Length..].Trim()) : (null, null);
    }

    // Paths relative to the repository, no values of environment variables, no credentials in an address, and not too long.
    private static string Safe(string message, string root, IDictionary environment)
    {
        var text = message.Replace(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, "", StringComparison.OrdinalIgnoreCase);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (DictionaryEntry variable in environment)
            foreach (var value in Values(variable.Value as string ?? ""))
                values.TryAdd(value, (string)variable.Key);
        // One pass, so that nothing is replaced in a replacement; the longest first, so that no part of a value is left.
        var present = values.Keys.Where(v => text.Contains(v, StringComparison.Ordinal)).OrderByDescending(v => v.Length).Select(Regex.Escape).ToList();
        if (present.Count > 0)
            text = Regex.Replace(text, string.Join('|', present), m => $"(value of {values[m.Value]})", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));
        text = Credentials.Replace(text, "(withheld)@");
        return text.Length <= MaxMessage ? text : text[..MaxMessage] + "…";
    }

    // A value, each of its lines, and the parts of a list or a connection string.
    private static IEnumerable<string> Values(string value) =>
        value.Split('\n').Append(value).Select(v => v.Trim()).Where(v => v.Length >= MinValue)
            .Concat(value.Split([';', ',', '&', '=', '|', '\n']).Select(v => v.Trim()).Where(v => v.Length >= MinPart));
}
