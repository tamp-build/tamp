# Tamp.NetCli

Wrapper for the `dotnet` SDK CLI. Four sibling packages — `Tamp.NetCli.V8`, `Tamp.NetCli.V9`, `Tamp.NetCli.V10`, `Tamp.NetCli.V11` — each pinned to its respective .NET major. Pick the package that matches the SDK version you're driving. The API is the same in all four, and so are the commands, except that V11 [passes NuGet API keys differently](#key-handling); the version pin in the package name is the consumer-facing contract per [ADR 0002](https://github.com/tamp-build/tamp/blob/main/docs/adr/0002-package-naming-convention.md).

The namespace mirrors the package: `using Tamp.NetCli.V10;`.

## Verbs

```csharp
DotNet.Restore(s => …)   // dotnet restore
DotNet.Build(s => …)     // dotnet build
DotNet.Test(s => …)      // dotnet test
DotNet.Pack(s => …)      // dotnet pack
DotNet.Publish(s => …)   // dotnet publish
```

Each takes an optional `Action<TSettings>` configurer and returns a `CommandPlan`. Calling with no configurer is permitted — produces `dotnet <verb>` with no arguments.

## Common knobs (every verb)

Inherited from `DotNetSettingsBase`:

| Setter | Effect |
|---|---|
| `SetProject(string?)` | The `.csproj` / `.sln` / directory the command targets. Null lets `dotnet` auto-discover. |
| `SetVerbosity(DotNetVerbosity)` | `Quiet` / `Minimal` / `Normal` / `Detailed` / `Diagnostic` → `--verbosity <level>`. |
| `SetWorkingDirectory(string?)` | Sets the spawned process's CWD. |
| `EnvironmentVariables[k] = v` | Per-invocation env vars on top of the inherited environment. |

Every plan automatically sets `DOTNET_NOLOGO=1` and `DOTNET_CLI_TELEMETRY_OPTOUT=1`.

## DotNet.Restore

```csharp
DotNet.Restore(s => s
    .SetProject("./src/MyApp.csproj")
    .SetUseLockFile(true)
    .SetLockedMode(true)                    // CI-friendly: fail if lock file is out of date
    .AddSource("https://api.nuget.org/v3/index.json")
    .SetForce(true));
```

Settings: `Project`, `NoCache`, `Force`, `Sources` (list, repeated as multiple `--source`), `PackagesDirectory`, `Runtime`, `ConfigFile`, `DisableParallel`, `ForceEvaluate`, `UseLockFile`, `LockedMode`, `LockFilePath`.

## DotNet.Build

```csharp
DotNet.Build(s => s
    .SetConfiguration(Configuration.Release)
    .SetNoRestore(true)                     // pair with explicit Restore target
    .SetFramework("net10.0")
    .SetProperty("Version", "1.2.3")
    .SetProperty("ContinuousIntegrationBuild", "true"));
```

Settings: `Project`, `Configuration`, `NoRestore`, `NoIncremental`, `NoDependencies`, `Output`, `Runtime`, `Framework`, `VersionSuffix`, plus arbitrary MSBuild properties via `SetProperty(name, value)` → emitted as `-p:Name=value` pairs.

Pass the plain value to `SetProperty`; Tamp quotes it for MSBuild where that is needed:

```csharp
.SetProperty("NoWarn", "CS1591;CS1573")                  // two warnings
.SetProperty("RuntimeIdentifiers", "win-x64;linux-x64")  // two runtime identifiers
```

`%XX` keeps its MSBuild meaning, an escaped character. A list written as `win-x64%3Blinux-x64` therefore arrives as **one** item that contains a semicolon, and a literal `%41` is written `%2541`. A value that you already put in double quotes yourself is passed on as it is, and MSBuild drops those quotes.

## DotNet.Test

```csharp
DotNet.Test(s => s
    .SetConfiguration(Configuration.Release)
    .SetNoBuild(true)
    .SetFilter("Category!=Integration")
    .AddLogger("trx;LogFileName=results.trx")
    .AddLogger("console;verbosity=normal")
    .SetResultsDirectory("./TestResults")
    .SetBlameHang(true)
    .SetBlameHangTimeout(TimeSpan.FromMinutes(5)));
```

Settings: `Project`, `Configuration`, `NoBuild`, `NoRestore`, `Filter`, `Loggers` (list, repeated), `ResultsDirectory`, `Settings`, `Runtime`, `Framework`, `BlameHang`, `BlameHangTimeout`, MSBuild properties.

## DotNet.Pack

```csharp
DotNet.Pack(s => s
    .SetConfiguration(Configuration.Release)
    .SetNoBuild(true)
    .SetOutput(ArtifactsDirectory)
    .SetVersionSuffix(Git.Commit[..7])
    .SetIncludeSymbols(true));
```

Settings: `Project`, `Configuration`, `NoBuild`, `NoRestore`, `NoDependencies`, `Output`, `VersionSuffix`, `IncludeSymbols`, `IncludeSource`, `Serviceable`, `Runtime`, MSBuild properties.

## DotNet.Publish

```csharp
DotNet.Publish(s => s
    .SetConfiguration(Configuration.Release)
    .SetOutput("./out")
    .SetRuntime("linux-x64")
    .SetSelfContained(true)                 // emits --self-contained or --no-self-contained
    .SetPublishSingleFile(true)
    .SetPublishTrimmed(true));
```

Settings: `Project`, `Configuration`, `NoBuild`, `NoRestore`, `NoDependencies`, `Output`, `Runtime`, `Framework`, `SelfContained` (nullable bool — null omits the flag), `PublishSingleFile`, `PublishTrimmed`, `PublishReadyToRun`, `VersionSuffix`, MSBuild properties.

## DotNet.NuGetPush

Publish a `.nupkg` (or a glob of them) to a NuGet feed. Wrapper-symmetric across local-dev and CI: the same target call works whether you're running `tamp push` from your laptop or the equivalent step in TeamCity / Azure DevOps / GitHub Actions. No need for vendor-specific publish plugins.

```csharp
[Secret("NuGet API key", EnvironmentVariable = "NUGET_API_KEY")]
Secret NuGetApiKey = null!;

Target Push => _ => _
    .DependsOn(nameof(Pack))
    .OnlyWhen(() => Git.Branch == "main")
    .Requires(() => NuGetApiKey != null)
    .Executes(() => Artifacts.GlobFiles("*.nupkg")
        .Select(p => DotNet.NuGetPush(s => s
            .SetPackagePath(p)
            .SetSource("https://api.nuget.org/v3/index.json")
            .SetApiKey(NuGetApiKey)
            .SetSkipDuplicate(true))));
```

Settings: `PackagePath` (required, supports globs like `artifacts/*.nupkg`), `Source` (defaults to nuget.org if unset), `ApiKey` (typed `Secret` — value is registered with the runner's redaction table so any echo in the log is scrubbed), `SymbolSource` and `SymbolApiKey` (Secret) for separate symbol feeds, `NoSymbols`, `SkipDuplicate` (recommended for CI re-runs — makes the push idempotent), `Timeout`, `DisableBuffering`, `NoServiceEndpoint`, `ForceEnglishOutput`.

### Key handling

| Package | How the keys reach `dotnet nuget push` |
|---|---|
| `Tamp.NetCli.V11` | In the environment of the child process: `NUGET_API_KEY` and `NUGET_SYMBOL_API_KEY`. They are not on the command line, so not in the OS process table. |
| `Tamp.NetCli.V8`, `V9`, `V10` | On the command line: `--api-key` and `--symbol-api-key`. They are visible in the OS process table while the push runs. |

The variables are read by every .NET 11 SDK, and by the .NET 10 SDK from 10.0.300. SDK 10.0.1xx and 10.0.2xx ignore them and push without a key, so V10 stays with the command line. For the same reason, **don't drive one of those SDKs with `Tamp.NetCli.V11`**, for example through a `global.json`: a feed that needs a key answers `401`, unless `NuGet.Config` has one.

A key from `SetApiKey` wins over a `NUGET_API_KEY` that is already set. In every package the key is redacted in what Tamp logs, `--dry-run` included.

For CI publishes, **prefer trusted publishing** over long-lived API keys. NuGet's [Trusted Publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing) on GitHub Actions uses OIDC to mint a 1-hour API key per workflow run — no secret in CI configuration, automatic rotation, scoped to a specific workflow file. The same `DotNet.NuGetPush` wrapper handles both modes; only the source of the API key differs.

A worked GitHub Actions release workflow using trusted publishing is in [this repo's `.github/workflows/release.yml`](https://github.com/tamp-build/tamp/blob/main/.github/workflows/release.yml).

## Recipes

### Standard restore → build → test → pack pipeline

```csharp
Target Restore => _ => _.Executes(() => DotNet.Restore());

Target Compile => _ => _
    .DependsOn(nameof(Restore))
    .Executes(() => DotNet.Build(s => s
        .SetConfiguration(Configuration)
        .SetNoRestore(true)));

Target Test => _ => _
    .DependsOn(nameof(Compile))
    .Executes(() => DotNet.Test(s => s
        .SetConfiguration(Configuration)
        .SetNoBuild(true)
        .AddLogger("trx;LogFileName=results.trx")));

Target Pack => _ => _
    .DependsOn(nameof(Test))
    .Executes(() => DotNet.Pack(s => s
        .SetConfiguration(Configuration)
        .SetNoBuild(true)
        .SetOutput(Artifacts)));
```

### Deterministic CI build with version from git

```csharp
[GitRepository] readonly GitRepository Git;

Target Compile => _ => _.Executes(() => DotNet.Build(s => s
    .SetConfiguration(Configuration.Release)
    .SetProperty("Version", "1.0.0")
    .SetProperty("VersionSuffix", $"ci.{Git.Commit[..7]}")
    .SetProperty("ContinuousIntegrationBuild", "true")
    .SetProperty("Deterministic", "true")));
```

### Multi-target test logger split

```csharp
Target Test => _ => _.Executes(() => DotNet.Test(s => s
    .SetNoBuild(true)
    .AddLogger("trx;LogFileName=test-results.trx")
    .AddLogger($"console;verbosity={(IsServerBuild ? "minimal" : "normal")}")));
```

## V8 / V9 / V10 / V11 differences

The wrapper surface is identical today. The one difference in what is run is how V11 passes NuGet API keys (see [Key handling](#key-handling)). Where the wrapped CLI surface diverges in the future (a new flag, a removed flag), the version-pinned packages will branch independently per [ADR 0002](https://github.com/tamp-build/tamp/blob/main/docs/adr/0002-package-naming-convention.md).

Pick the V matching your build script's `<TargetFramework>`. Mixing — e.g., a `net10.0` build script that uses `Tamp.NetCli.V8` to drive `dotnet 8` builds — is also fine; the wrapper just emits commands, it doesn't run them itself.

## See also

- [Module Catalog](Module-Catalog) — every module Tamp ships
- [Tamp.Docker](Tamp-Docker) — Docker CLI wrapper
- [Build Script Authoring](Build-Script-Authoring) — consumer side

## Settings authoring style

The example(s) above use the fluent `Set*`-chain shape. Every wrapper verb on this page also accepts a `new XxxSettings { ... }` object-init form. Both produce identical `CommandPlan`s; the fluent shape stays canonical in docs and the `tamp init` template. See [Build Script Authoring → Two authoring styles](Build-Script-Authoring#two-authoring-styles-for-wrapper-calls-120) for the side-by-side comparison.
