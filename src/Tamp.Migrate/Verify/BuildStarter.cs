using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Tamp.Cli.Mcp;

namespace Tamp.Migrate.Verify;

/// <summary>
/// Starts a migrated build that compiles, with <c>--list</c> (tamp-build/tamp#281): Tamp constructs the build
/// and its target graph, prints the targets and runs none. That does run the build class's constructor and field
/// initializers, which are the repository's own code. If that works, it is started once more, with <c>--plan --format json</c>
/// (#381): it does the same, prints an order and runs none either. But <c>--list</c> passes over an injected member that can't be
/// filled in (<c>[Solution]</c>, <c>[FromPath]</c>), and this stops at it, as every run of a target does. A build that can't be shown to be Tamp's is not started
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
    /// <param name="project">The build project.</param>
    /// <param name="framework">Only to find out what a project with <c>TargetFrameworks</c> needs: <c>tamp</c> passes none.</param>
    internal static IReadOnlyList<string> Arguments(string project, string? framework = null) =>
        ["run", "--no-build", "--no-launch-profile", "--project", project, .. framework is null ? [] : new[] { "--framework", framework }, "--", "--list"];

    /// <summary>The second start. JSON, because Tamp then returns before it makes anything that could run a target.</summary>
    internal static IReadOnlyList<string> PlanArguments(string project) => [.. Arguments(project).SkipLast(1), "--plan", "--format", "json"];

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
            if (Unfinished(built, "Compiling the build to check it") is { } unfinished) return unfinished;
            IReadOnlyList<string> frameworks = [];
            if (BuildGuard.HasNoSingleFramework(project, built.ExitCode, built.StandardOutput, built.StandardError))
            {
                var asked = run(dotnet, BuildGuard.FrameworksArguments(project), root, timeout - clock.Elapsed);
                if (Unfinished(asked, "Asking the project for its target frameworks") is { } notAsked) return notAsked;
                frameworks = BuildGuard.Frameworks(asked.ExitCode, asked.StandardOutput);
                if (frameworks.Count > 0)
                {
                    built = run(dotnet, BuildGuard.Arguments(project, frameworks[0]), root, timeout - clock.Elapsed);
                    if (Unfinished(built, "Compiling the build to check it") is { } notBuilt) return notBuilt;
                }
            }
            if (BuildGuard.Problem(project, built.ExitCode, built.StandardOutput, built.StandardError) is { } refused) return BuildStart.NotVerified(refused);

            // Several: only the first was checked, so without --framework it is not run, whichever `dotnet run` might pick.
            if (frameworks.Count > 1)
                return List(frameworks[0]) is { Outcome: not StartOutcome.Started } failed ? failed : CannotStart(null,
                    $"With `--framework {frameworks[0]}` it starts, and without it does not: {BuildGuard.Several(frameworks)}.");

            var start = List(null);
            if (start.Outcome == StartOutcome.Started) return Plan();
            // A list of one: an SDK before 10.0.200 refuses it all the same, and says so in words of its own.
            if (frameworks.Count == 0 || start is not { Outcome: StartOutcome.Failed, ExceptionType: null }) return start;
            return List(frameworks[0]) is { Outcome: not StartOutcome.Started } same ? same : CannotStart(start.ExitCode,
                $"With `--framework {frameworks[0]}` it starts, and without it `dotnet run`, which is how `tamp` starts a build, exited with code {start.ExitCode?.ToString(CultureInfo.InvariantCulture)}: "
                + $"some SDKs take a <TargetFrameworks> of one for several. Make it <TargetFramework>{frameworks[0]}</TargetFramework>.");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return BuildStart.NotVerified($"dotnet couldn't be started ({ex.GetType().Name}), so the build was not started.");
        }

        BuildStart List(string? framework)
        {
            var ran = run(dotnet, Arguments(project, framework), root, timeout - clock.Elapsed);
            return ran.TimedOut
                ? BuildStart.NotVerified($"Run with --list, the build did not end within the time limit and was stopped. Its constructor or a field initializer may be waiting for something. {RaiseIt}")
                : ran.OutputIncomplete ? BuildStart.NotVerified($"Run with --list, the build {ran.CutOff}.")
                : Read(ran.ExitCode, ran.StandardError, root, Environment.GetEnvironmentVariables());
        }

        BuildStart Plan()
        {
            var ran = run(dotnet, PlanArguments(project), root, timeout - clock.Elapsed);
            return ran.TimedOut
                ? BuildStart.NotVerified($"Run with --list, the build lists its targets. Run with --plan, which fills in its injected members too, it did not end within the time limit and was stopped. {RaiseIt}")
                : ran.OutputIncomplete ? BuildStart.NotVerified($"Run with --plan, the build {ran.CutOff}.")
                : ReadPlan(ran.ExitCode, ran.StandardError, root, Environment.GetEnvironmentVariables());
        }

        static BuildStart? Unfinished(DotnetBuildCompiler.Finished run, string what) =>
            run.TimedOut ? BuildStart.NotVerified($"The time limit was reached before the build could be started. {RaiseIt}")
            : run.OutputIncomplete ? BuildStart.NotVerified($"{what} {run.CutOff}, so the build was not started.") : null;

        static BuildStart CannotStart(int? exitCode, string reason) => new() { Outcome = StartOutcome.Failed, ExitCode = exitCode, Reason = reason };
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

    // Tamp's own text (ParameterBinder), and the lines that [Solution] adds to it: the files it found, and what to do.
    private static readonly Regex NotFilled = new(
        @"^tamp: (?<message>Failed to inject value into '(?<member>\w+)' via \[(?<attribute>\w+)\]: [^\r\n]*(?:\r?\n(?:  |Set Path explicitly)[^\r\n]*)*)",
        RegexOptions.Multiline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));

    /// <summary>
    /// What a finished <c>--plan</c> says of a build that lists its targets. A <c>[Solution]</c> that can't be filled in is a
    /// matter of the repository's files: no target runs, here or elsewhere. Any other member can depend on the machine (a tool
    /// that isn't installed), so that is said, and the build counts as started, as it did before.
    /// </summary>
    internal static BuildStart ReadPlan(int exitCode, string stderr, string root, IDictionary environment)
    {
        var started = new BuildStart { Outcome = StartOutcome.Started };
        // 2 is Tamp's own "nothing to do": no default target. It says so after it has filled in the members.
        if (exitCode is 0 or 2) return started;
        if (exitCode == 1 && NotFilled.Matches(stderr).LastOrDefault() is { } said)
        {
            var (member, attribute) = (said.Groups["member"].Value, said.Groups["attribute"].Value);
            if (attribute == nameof(SolutionAttribute))
                return new BuildStart
                {
                    Outcome = StartOutcome.Failed,
                    RunWith = "--plan",
                    ExitCode = exitCode,
                    ExceptionType = typeof(InvalidOperationException).FullName,
                    Message = Safe(OneLine(said.Groups["message"].Value), root, environment),
                };
            // Its message can hold what a tool printed.
            return started with
            {
                HidesOthers = true,
                NotChecked = $"`{member}` ([{(attribute.EndsWith("Attribute", StringComparison.Ordinal) ? attribute[..^"Attribute".Length] : attribute)}]) could not be filled in on this machine, "
                    + "and until it can, no target runs here. Whether the injected members after it can be was not checked. Run the build with --plan to read why.",
            };
        }
        return started with { NotChecked = $"Run with --plan, which runs no target either, it exited with code {exitCode.ToString(CultureInfo.InvariantCulture)}, so it was not checked whether its injected members can be filled in. Run the build with --plan to read why." };
    }

    // "under <root>:\n  a.sln\n  b.sln\nSet Path ..." -> "under <root>: a.sln; b.sln; Set Path ..."
    internal static string OneLine(string message) =>
        string.Join("; ", message.ReplaceLineEndings("\n").Split('\n').Select(l => l.Trim())).Replace(":; ", ": ", StringComparison.Ordinal);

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
    internal static string Safe(string message, string root, IDictionary environment)
    {
        var top = Path.TrimEndingDirectorySeparator(root);
        var text = message.Replace(top + Path.DirectorySeparatorChar, "", StringComparison.OrdinalIgnoreCase);
        text = Regex.Replace(text, Regex.Escape(top) + @"(?=[\s:,;'""]|\.?(?:\s|$))", "the repository root", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));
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
