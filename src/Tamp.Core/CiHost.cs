namespace Tamp;

/// <summary>
/// Typed adapter for a CI vendor — read-only metadata plus write
/// operations (log groups, error/warning markers, set-variable). The
/// abstract base defines the common surface; concrete subclasses
/// implement each vendor's command syntax.
/// </summary>
/// <remarks>
/// Output goes directly to the supplied writer (default
/// <see cref="Console.Out"/>) — these messages are produced for the
/// CI server's log parser, not for the executor's logger, so they
/// bypass the redaction layer: what a build script passes to these
/// methods is written as it is. On GitHub Actions and Azure DevOps the
/// CI server masks the value of every <c>[Secret]</c> member that has
/// one when a run starts, because the run tells it to. A secret that
/// gets its value later is not masked by the CI server.
/// </remarks>
public abstract class CiHost
{
    protected CiHost(TextWriter? writer = null)
    {
        Writer = writer ?? Console.Out;
    }

    /// <summary>The vendor enum value matching <see cref="HostProfile.Ci"/>.</summary>
    public abstract CiVendor Vendor { get; }

    /// <summary>Output sink for CI command lines.</summary>
    protected TextWriter Writer { get; }

    /// <summary>Open a collapsible log group.</summary>
    public abstract void OpenGroup(string name);

    /// <summary>Close the most-recently-opened group.</summary>
    public abstract void CloseGroup();

    /// <summary>Emit a CI-visible warning line.</summary>
    public abstract void LogWarning(string message);

    /// <summary>Emit a CI-visible error line. Most vendors mark the build with this.</summary>
    public abstract void LogError(string message);

    /// <summary>
    /// Set a variable visible to subsequent CI steps. Each vendor's
    /// scoping rules apply.
    /// </summary>
    public abstract void SetVariable(string name, string value);

    /// <summary>
    /// Detect the active CI vendor from environment variables and return
    /// the matching <see cref="CiHost"/>, or null if not in a recognized
    /// CI environment.
    /// </summary>
    public static CiHost? Detect(Func<string, string?>? getEnv = null, TextWriter? writer = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;
        var vendor = HostProfileBuilder.DetectCiVendor(getEnv);
        return vendor switch
        {
            CiVendor.GitHubActions => new GitHubActionsHost(getEnv, writer),
            CiVendor.AzureDevOps => new AzureDevOpsHost(getEnv, writer),
            CiVendor.TeamCity => new TeamCityHost(getEnv, writer),
            _ => null,
        };
    }
}

/// <summary>
/// GitHub Actions CI host. Workflow commands per
/// <c>https://docs.github.com/actions/learn-github-actions/workflow-commands-for-github-actions</c>.
/// </summary>
public sealed class GitHubActionsHost : CiHost
{
    private readonly Func<string, string?> _env;

    public GitHubActionsHost(Func<string, string?>? getEnv = null, TextWriter? writer = null)
        : base(writer)
    {
        _env = getEnv ?? Environment.GetEnvironmentVariable;
    }

    public override CiVendor Vendor => CiVendor.GitHubActions;

    public string? Workflow => _env("GITHUB_WORKFLOW");
    public string? RunId => _env("GITHUB_RUN_ID");
    public string? RunNumber => _env("GITHUB_RUN_NUMBER");
    public string? Job => _env("GITHUB_JOB");
    public string? Actor => _env("GITHUB_ACTOR");
    public string? Repository => _env("GITHUB_REPOSITORY");
    public string? Sha => _env("GITHUB_SHA");
    public string? Ref => _env("GITHUB_REF");
    public string? RefName => _env("GITHUB_REF_NAME");
    public string? HeadRef => _env("GITHUB_HEAD_REF");
    public string? BaseRef => _env("GITHUB_BASE_REF");
    public string? EventName => _env("GITHUB_EVENT_NAME");
    public string? Workspace => _env("GITHUB_WORKSPACE");
    public string? RunnerOs => _env("RUNNER_OS");

    /// <summary>True when this run is for a pull request (event-name "pull_request" or "pull_request_target").</summary>
    public bool IsPullRequest => EventName is "pull_request" or "pull_request_target";

    public override void OpenGroup(string name) => Writer.WriteLine($"::group::{name}");
    public override void CloseGroup() => Writer.WriteLine("::endgroup::");
    public override void LogWarning(string message) => Writer.WriteLine($"::warning::{Escape(message)}");
    public override void LogError(string message) => Writer.WriteLine($"::error::{Escape(message)}");

    /// <summary>
    /// On GitHub Actions, "set variable for next steps" writes to the
    /// special <c>GITHUB_ENV</c> file that the runner sources after this
    /// step.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// <c>GITHUB_ENV</c> is not set. The runner sets it for every step; a
    /// container the step starts itself has it only if it is passed on.
    /// </exception>
    public override void SetVariable(string name, string value)
    {
        // No way round a missing file: the runner fails a step that prints the old ::set-env command (#247).
        var envFile = _env("GITHUB_ENV");
        if (string.IsNullOrEmpty(envFile))
            throw new InvalidOperationException(
                $"Cannot set the variable '{name}' for later steps: GITHUB_ENV is not set. The GitHub Actions runner sets it for every step; " +
                "if the build runs in a container that the step starts, pass the variable and mount the file it names.");

        // Use the multiline-safe heredoc-like form so values with
        // newlines round-trip correctly.
        var marker = "TAMP_EOF_" + Guid.NewGuid().ToString("N");
        File.AppendAllText(envFile, $"{name}<<{marker}\n{value}\n{marker}\n");
    }

    /// <summary>
    /// Append a markdown summary block to the job's run summary
    /// (<c>GITHUB_STEP_SUMMARY</c>). No-op if the env var is unset.
    /// </summary>
    public void AppendStepSummary(string markdown)
    {
        var summaryFile = _env("GITHUB_STEP_SUMMARY");
        if (string.IsNullOrEmpty(summaryFile)) return;
        File.AppendAllText(summaryFile, markdown.EndsWith('\n') ? markdown : markdown + "\n");
    }

    /// <summary>Tell GitHub Actions to mask <paramref name="value"/> in subsequent log output.</summary>
    /// <remarks>
    /// The runner masks each line of a value with several lines, however short. So Tamp sends such a value one line at a
    /// time and leaves out lines of fewer than six characters: a mask for <c>{</c> would hide every brace in the log. A longer line
    /// that is ordinary text (<c>kind: Config</c>) is masked wherever it appears.
    /// </remarks>
    public void MaskValue(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        foreach (var text in SecretForms.IsMultiLine(value) ? SecretForms.Lines(value) : [value])
            Writer.WriteLine($"::add-mask::{Escape(text)}");
    }

    private static string Escape(string s)
        => s.Replace("%", "%25").Replace("\n", "%0A").Replace("\r", "%0D");
}

/// <summary>
/// Azure DevOps Pipelines CI host. Logging commands per
/// <c>https://learn.microsoft.com/azure/devops/pipelines/scripts/logging-commands</c>.
/// </summary>
public sealed class AzureDevOpsHost : CiHost
{
    private readonly Func<string, string?> _env;

    public AzureDevOpsHost(Func<string, string?>? getEnv = null, TextWriter? writer = null)
        : base(writer)
    {
        _env = getEnv ?? Environment.GetEnvironmentVariable;
    }

    public override CiVendor Vendor => CiVendor.AzureDevOps;

    public string? BuildId => _env("BUILD_BUILDID");
    public string? BuildNumber => _env("BUILD_BUILDNUMBER");
    public string? DefinitionName => _env("BUILD_DEFINITIONNAME");
    public string? Reason => _env("BUILD_REASON");
    public string? RepositoryName => _env("BUILD_REPOSITORY_NAME");
    public string? RepositoryUri => _env("BUILD_REPOSITORY_URI");
    public string? SourceBranch => _env("BUILD_SOURCEBRANCH");
    public string? SourceBranchName => _env("BUILD_SOURCEBRANCHNAME");
    public string? SourceVersion => _env("BUILD_SOURCEVERSION");
    public string? SourcesDirectory => _env("BUILD_SOURCESDIRECTORY");
    public string? ArtifactStagingDirectory => _env("BUILD_ARTIFACTSTAGINGDIRECTORY");
    public string? AgentName => _env("AGENT_NAME");
    public string? AgentOs => _env("AGENT_OS");
    public string? CollectionUri => _env("SYSTEM_TEAMFOUNDATIONCOLLECTIONURI");
    public string? TeamProject => _env("SYSTEM_TEAMPROJECT");
    public string? PullRequestId => _env("SYSTEM_PULLREQUEST_PULLREQUESTID");
    public string? PullRequestTargetBranch => _env("SYSTEM_PULLREQUEST_TARGETBRANCH");

    /// <summary>The identity that requested (triggered) the build — the CI actor for attribution (#19).</summary>
    public string? RequestedFor => _env("BUILD_REQUESTEDFOR");

    public bool IsPullRequest => !string.IsNullOrEmpty(PullRequestId);

    public override void OpenGroup(string name) => Writer.WriteLine($"##[group]{name}");
    public override void CloseGroup() => Writer.WriteLine("##[endgroup]");
    public override void LogWarning(string message) => Writer.WriteLine($"##vso[task.logissue type=warning]{Escape(message)}");
    public override void LogError(string message) => Writer.WriteLine($"##vso[task.logissue type=error]{Escape(message)}");

    public override void SetVariable(string name, string value)
        => Writer.WriteLine($"##vso[task.setvariable variable={name}]{value}");

    /// <summary>Set a variable AND mark it as secret (redacted in logs by ADO itself).</summary>
    /// <remarks>
    /// Line breaks at the end of <paramref name="value"/> are dropped. The agent does not accept a secret variable with
    /// line breaks inside (on Windows: CR LF): it fails the step with "Secrets cannot contain multiple lines", unless
    /// the pipeline sets <c>SYSTEM_UNSAFEALLOWMULTILINESECRET</c>. Every value is masked in the log first, also one that
    /// the agent then refuses: whole, and line by line. Lines of fewer than six characters are not masked on their own, and
    /// a longer line that is ordinary text (<c>kind: Config</c>) is masked wherever it appears.
    /// </remarks>
    public void SetSecretVariable(string name, string value)
    {
        value = value?.TrimEnd('\r', '\n') ?? "";
        // By itself first: an agent that may not set the variable does not mask its value either.
        MaskValue(value);
        // The agent refuses the last command for such a value, and prints it as it was written.
        if (SecretForms.IsMultiLine(value)) Writer.WriteLine($"##vso[task.setsecret]{Escape(Escape(value))}");
        Writer.WriteLine($"##vso[task.setvariable variable={Escape(name)};issecret=true]{Escape(value)}");
    }

    /// <summary>
    /// Mask <paramref name="value"/> in the log without setting a variable, each of its lines too: the agent masks only
    /// the exact text it is given.
    /// </summary>
    internal void MaskValue(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        // The lines first: with system.debug the agent prints every command after it has carried it out.
        if (SecretForms.IsMultiLine(value))
            foreach (var line in SecretForms.Lines(value)) Writer.WriteLine($"##vso[task.setsecret]{Escape(line)}");
        else if (SecretForms.Trimmed(value) is { } trimmed)
            Writer.WriteLine($"##vso[task.setsecret]{Escape(trimmed)}");
        Writer.WriteLine($"##vso[task.setsecret]{Escape(value)}");
    }

    /// <summary>Override the build number for this run.</summary>
    public void UpdateBuildNumber(string newNumber)
        => Writer.WriteLine($"##vso[build.updatebuildnumber]{newNumber}");

    /// <summary>
    /// Publish a file or directory as a build artifact named after it. See
    /// <see cref="UploadArtifact(string, string)"/>.
    /// </summary>
    /// <param name="path">Absolute path of the file or directory.</param>
    public void UploadArtifact(string path)
    {
        if (path is null) throw new ArgumentNullException(nameof(path));
        var trimmed = path.TrimEnd('/', '\\');
        UploadArtifact(path, trimmed[(trimmed.LastIndexOfAny(['/', '\\']) + 1)..]);
    }

    /// <summary>
    /// Publish a file or directory as the build artifact
    /// <paramref name="artifactName"/>. Azure Pipelines does this for builds
    /// and YAML pipelines, not for classic releases.
    /// </summary>
    /// <param name="path">Absolute path of the file or directory.</param>
    /// <param name="artifactName">Name of the artifact on the run.</param>
    public void UploadArtifact(string path, string artifactName)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("The path must not be empty.", nameof(path));
        if (string.IsNullOrWhiteSpace(artifactName)) throw new ArgumentException("The artifact needs a name.", nameof(artifactName));
        var name = Escape(artifactName);
        Writer.WriteLine($"##vso[artifact.upload containerfolder={name};artifactname={name}]{Escape(path)}");
    }

    /// <summary>
    /// Escape a value for a logging command, as the agent undoes it:
    /// <c>https://learn.microsoft.com/azure/devops/pipelines/scripts/logging-commands#special-characters-in-values</c>.
    /// </summary>
    private static string Escape(string s)
        => s.Replace("%", "%AZP25").Replace(";", "%3B").Replace("\r", "%0D").Replace("\n", "%0A").Replace("]", "%5D");
}

/// <summary>
/// TeamCity CI host. Service messages per
/// <c>https://www.jetbrains.com/help/teamcity/service-messages.html</c>.
/// </summary>
public sealed class TeamCityHost : CiHost
{
    private readonly Func<string, string?> _env;

    public TeamCityHost(Func<string, string?>? getEnv = null, TextWriter? writer = null)
        : base(writer)
    {
        _env = getEnv ?? Environment.GetEnvironmentVariable;
    }

    public override CiVendor Vendor => CiVendor.TeamCity;

    public string? Version => _env("TEAMCITY_VERSION");
    public string? ProjectName => _env("TEAMCITY_PROJECT_NAME");
    public string? BuildConfigurationName => _env("TEAMCITY_BUILDCONF_NAME");
    public string? BuildNumber => _env("BUILD_NUMBER");
    public string? VcsNumber => _env("BUILD_VCS_NUMBER");

    /// <summary>Path to the .properties file containing all build properties (typed values, secrets, etc.).</summary>
    public string? BuildPropertiesFile => _env("TEAMCITY_BUILD_PROPERTIES_FILE");

    public override void OpenGroup(string name)
        => Writer.WriteLine($"##teamcity[blockOpened name='{Escape(name)}']");

    public override void CloseGroup()
        => Writer.WriteLine("##teamcity[blockClosed name='']");

    public override void LogWarning(string message)
        => Writer.WriteLine($"##teamcity[message text='{Escape(message)}' status='WARNING']");

    public override void LogError(string message)
        => Writer.WriteLine($"##teamcity[message text='{Escape(message)}' status='ERROR']");

    public override void SetVariable(string name, string value)
        => Writer.WriteLine($"##teamcity[setParameter name='{Escape(name)}' value='{Escape(value)}']");

    /// <summary>Override the build number for this run.</summary>
    public void UpdateBuildNumber(string newNumber)
        => Writer.WriteLine($"##teamcity[buildNumber '{Escape(newNumber)}']");

    /// <summary>Publish a file or directory as a build artifact.</summary>
    public void PublishArtifact(string path)
        => Writer.WriteLine($"##teamcity[publishArtifacts '{Escape(path)}']");

    /// <summary>Mark the build as failed with a problem description.</summary>
    public void ReportBuildProblem(string description)
        => Writer.WriteLine($"##teamcity[buildProblem description='{Escape(description)}']");

    /// <summary>
    /// Escape a string for inclusion in a TeamCity service message
    /// per <c>https://www.jetbrains.com/help/teamcity/service-messages.html#Escaped+values</c>.
    /// </summary>
    private static string Escape(string s)
    {
        // TeamCity escape rules: | → ||, ' → |', \n → |n, \r → |r, [ → |[, ] → |]
        var sb = new System.Text.StringBuilder(s.Length);
        foreach (var c in s)
        {
            switch (c)
            {
                case '|': sb.Append("||"); break;
                case '\'': sb.Append("|'"); break;
                case '\n': sb.Append("|n"); break;
                case '\r': sb.Append("|r"); break;
                case '[': sb.Append("|["); break;
                case ']': sb.Append("|]"); break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }
}
