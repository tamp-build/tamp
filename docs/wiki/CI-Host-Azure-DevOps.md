# CI Host: Azure DevOps

`AzureDevOpsHost` resolves automatically when `TF_BUILD=True` (the canonical Azure DevOps Pipelines marker). Inherits the common `CiHost` surface ([CI Host Integrations](CI-Host-Integrations)) and adds ADO-specific properties and commands.

## Detection

```csharp
if (CiHost is AzureDevOpsHost ado)
{
    // ADO Pipelines specifics
}
```

## Read-only properties

| Property | Env var |
|---|---|
| `BuildId` | `BUILD_BUILDID` |
| `BuildNumber` | `BUILD_BUILDNUMBER` |
| `DefinitionName` | `BUILD_DEFINITIONNAME` |
| `Reason` | `BUILD_REASON` (Manual / IndividualCI / BatchedCI / Schedule / PullRequest) |
| `RepositoryName` | `BUILD_REPOSITORY_NAME` |
| `RepositoryUri` | `BUILD_REPOSITORY_URI` |
| `SourceBranch` | `BUILD_SOURCEBRANCH` |
| `SourceBranchName` | `BUILD_SOURCEBRANCHNAME` |
| `SourceVersion` | `BUILD_SOURCEVERSION` (commit SHA) |
| `SourcesDirectory` | `BUILD_SOURCESDIRECTORY` |
| `ArtifactStagingDirectory` | `BUILD_ARTIFACTSTAGINGDIRECTORY` |
| `AgentName` | `AGENT_NAME` |
| `AgentOs` | `AGENT_OS` |
| `CollectionUri` | `SYSTEM_TEAMFOUNDATIONCOLLECTIONURI` |
| `TeamProject` | `SYSTEM_TEAMPROJECT` |
| `PullRequestId` | `SYSTEM_PULLREQUEST_PULLREQUESTID` |
| `PullRequestTargetBranch` | `SYSTEM_PULLREQUEST_TARGETBRANCH` |

Derived helper:

```csharp
ado.IsPullRequest    // true when SYSTEM_PULLREQUEST_PULLREQUESTID is non-empty
```

## Emit commands

```csharp
ado.OpenGroup("Build");              // ##[group]Build
ado.CloseGroup();                    // ##[endgroup]
ado.LogWarning("careful");           // ##vso[task.logissue type=warning]careful
ado.LogError("oops");                // ##vso[task.logissue type=error]oops
ado.SetVariable("MyVar", "value");   // ##vso[task.setvariable variable=MyVar]value
```

`LogError` marks the run with the issue (visible in the build summary). Multiple errors aggregate. Messages may have several lines and any characters: both methods write the [escape sequences](https://learn.microsoft.com/azure/devops/pipelines/scripts/logging-commands#special-characters-in-values) the agent decodes. If your pipeline sets `DECODE_PERCENTS` to `false`, a `%` shows as `%AZP25`.

## ADO-specific extras

```csharp
ado.SetSecretVariable("Token", value);   // marked as secret; ADO redacts in logs
ado.UpdateBuildNumber("1.2.3-rc.1");     // overrides the auto-assigned build number
ado.UploadArtifact("/path/to/app.zip");         // publishes the artifact "app.zip" on the run
ado.UploadArtifact("/path/to/out", "packages");  // a file or a directory, under a name you choose
```

`UploadArtifact` needs an absolute path. Azure Pipelines supports it in builds and YAML pipelines, not in classic releases.

`SetSecretVariable` adds `;issecret=true` to the `task.setvariable` command. Subsequent steps that reference `$(Token)` will receive the value, but it's redacted from logs by ADO itself.

The agent does not accept a secret variable with line breaks inside (on Windows, only CR LF counts as one). It fails the step with "Secrets cannot contain multiple lines", unless the pipeline sets the variable `SYSTEM_UNSAFEALLOWMULTILINESECRET`. `SetSecretVariable` masks every value in the log before it sets the variable, a value of several lines also line by line. Lines of fewer than six characters are not masked on their own; every longer line is, also an ordinary phrase such as `kind: Config` ([why it matters](Logging-And-Verbosity#secret-redaction)). Store a multi-line secret as a secure file, or encode it as base64.

You don't have to call this for a `[Secret]` member: when a run starts, it masks the value of every one that has a value, however it got it. The variable `TAMP_SECRET_<name>` is set only for a value of one line that comes from the environment. A member that a target sets later is not masked; call `SetSecretVariable` for it.

## Recipes

### Override the build number from git

```csharp
Target ResolveBuildNumber => _ => _.Executes(() =>
{
    var bn = $"1.0.0-{Git.Branch}-{Git.Commit[..7]}";
    if (CiHost is AzureDevOpsHost ado) ado.UpdateBuildNumber(bn);
    BuildNumber = bn;
});
```

### Upload artifacts after pack

```csharp
Target UploadArtifacts => _ => _
    .DependsOn(nameof(Pack))
    .Executes(() =>
    {
        if (CiHost is not AzureDevOpsHost ado) return;
        ado.UploadArtifact(Artifacts.Value, "packages");   // the whole directory, as one artifact
    });
```

(For first-class artifact upload that also works in non-ADO contexts, prefer the `actions/upload-artifact`-equivalent in the pipeline YAML; this command is the inline fallback.)

### Pass a typed secret to a downstream step

```csharp
Target ProvisionToken => _ => _.Executes(() =>
{
    var token = ResolveTokenFromKeyVault();    // returns a Secret
    if (CiHost is AzureDevOpsHost ado)
        ado.SetSecretVariable("DownstreamToken", token.Reveal());
});
```

`Secret.Reveal` is internal-only — the wrapper for that secret type, not the build script, makes the call. In a real script you'd use a wrapper that takes a `Secret` and emits the right commands; for now `SetSecretVariable` takes a `string` for parity with the underlying ADO command.

## See also

- [CI Host Integrations](CI-Host-Integrations)
- [GitHub Actions](CI-Host-GitHub-Actions)
- [TeamCity](CI-Host-TeamCity)
