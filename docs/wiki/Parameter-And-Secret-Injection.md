# Parameter & Secret Injection

How the framework gets values into your build class — three attribute families, each with a different role.

## `[Parameter]` — configuration

Non-sensitive values that vary per environment. Auto-bound from CLI args, environment variables, and the property's declared default.

```csharp
[Parameter("Build configuration")]
Configuration Configuration = IsLocalBuild ? Configuration.Debug : Configuration.Release;

[Parameter("Target environment", EnvironmentVariable = "DEPLOY_ENVIRONMENT")]
string Environment = "development";

[Parameter] int Verbosity { get; set; } = 1;
```

### Resolution order

1. **Command-line argument** wins. By default the member name maps to a **kebab-case** flag.
2. **Environment variable** if the CLI didn't supply one. Default mapping is **UPPER_SNAKE_CASE**. Override via `EnvironmentVariable = "..."`.
3. **Property default** — whatever you assigned in the declaration.

### Name → CLI flag → env var mapping (case rules)

The binder converts PascalCase / camelCase member names to kebab-case for CLI flags and UPPER_SNAKE_CASE for environment variables. **Flag matching is case-sensitive** — only the canonical kebab-case form binds.

| Member declaration | CLI flag | Env variable |
|---|---|---|
| `Configuration` | `--configuration` | `CONFIGURATION` |
| `MaxParallelism` | `--max-parallelism` | `MAX_PARALLELISM` |
| `DeployEnvironment` | `--deploy-environment` | `DEPLOY_ENVIRONMENT` |
| `RegistryUrl` | `--registry-url` | `REGISTRY_URL` |
| `IPv6Enabled` | `--i-pv6-enabled` | `I_PV6_ENABLED` |
| `awsRegion` (camelCase) | `--aws-region` | `AWS_REGION` |
| `my_Value` | `--my_value` | `MY_VALUE` |

**Single-word names lose no information** — `Configuration` becomes `--configuration` (lower-cased, no separator inserted). Multi-word names get hyphens (CLI) or underscores (env) at every camelCase boundary.

An underscore in the name is kept and separates by itself. Up to 1.21 a capital after one got a second separator (`--my_-value`, `MY__VALUE`); those spellings still work, and win if both are set.

**Case-sensitivity gotchas to know:**

- `--registry foo` ✅ binds `Registry` (canonical kebab-case lowercased)
- `--Registry foo` ❌ does NOT bind — the CLI parser is case-sensitive and `--Registry` doesn't match the registered flag name `registry`
- `--CONFIGURATION foo` ❌ does NOT bind for the same reason — only the kebab-case form is registered
- Environment variables on Windows: `Set CONFIGURATION=Release` (Windows env-vars are case-insensitive at lookup time, but the binder only checks the UPPER_SNAKE_CASE form via `Environment.GetEnvironmentVariable`)

If you want a different CLI shape — short flag, all-lowercase, etc. — override:

```csharp
[Parameter(Name = "env", EnvironmentVariable = "DEPLOY_ENV")]
string Environment = "dev";
// Now: --env prod  AND  DEPLOY_ENV=prod
//      --environment prod  ❌ does NOT bind (the override replaces the default)
```

Both space-separated (`--configuration Release`) and `=`-joined (`--configuration=Release`) forms work. Bare flags (`--quiet`) bind to `true`. When a flag is given twice, the last one counts.

### Type conversion

A parameter can have any of these types. Value types can be nullable too. Text is always read with the invariant culture: `1.5`, not `1,5`.

| Type | How the text is read |
|---|---|
| `string`, `object` | as it is |
| `bool` | see below |
| an enum | the name of a member, in any case |
| `byte` to `decimal`, `char`, `DateTime` | `Convert.ChangeType` |
| `AbsolutePath` | a relative path starts at the **working directory**, not at `RootDirectory` ([below](#paths)) |
| `Uri`, `Guid`, `TimeSpan`, `DateTimeOffset`, `DateOnly`, `TimeOnly`, `Version`, `CultureInfo`, `Half`, `Int128`, and any other type with a `[TypeConverter]` that takes text, such as a class of your own | its `TypeConverter` |
| a type with a public static `Parse(string)` or `Parse(string, IFormatProvider)` | that method, if there is no such converter |
| an array of any of these: `string[]`, `int[]`, `AbsolutePath[]` | [a list](#lists) |

`AbsolutePath`, arrays and everything read by a converter or `Parse` need Tamp.Core 1.22.0. Up to 1.21 a value for one of them stopped the build.

Any other type keeps its default until someone gives it a value, and then the build stops with an error that says what to declare instead. For `List<string>` and `IEnumerable<string>` that is an array. For `FileInfo`, `Dictionary<,>` or `string[][]` it is a `string` that you convert yourself.

A value that can't be read stops the build. The error names the parameter, its type and the text. So does an empty value (`--timeout=`) for anything but a string, a list of strings and a type whose own converter accepts it, and a flag with nothing after it (`--output`) for an `AbsolutePath` and any type read by a converter or `Parse`. An empty environment variable counts as not set.

For `bool`:

| Input | Result |
|---|---|
| `true`, `True`, `1` | `true` |
| `false`, `False`, `0` | `false` |
| anything else | error |

### Lists

An array takes every word after its flag, up to the next `--flag`:

```csharp
[Parameter] string[] Feeds = [];
```

| Written as | `Feeds` |
|---|---|
| `--feeds a b` | `a`, `b` |
| `--feeds "a b" c` | `a b`, `c` |
| `--feeds=a` | `a` |
| `--feeds` | empty |
| `--feeds a --feeds b` | `b`: the last flag counts, as for any other parameter |
| `FEEDS=a b` | `a b`, **one item** |
| nothing | the default |

- **Write targets before the list**: `tamp Compile --feeds a b`. In `tamp --feeds a Compile`, `Compile` is an item. When no target is named and one of the words after the first is the name of a target, the build stops and says so, rather than run the default target.
- `--feeds=a` takes one item only, so a target can follow it: `tamp --feeds=a Compile`.
- An environment variable is always one item, whatever is in it. Tamp splits at no character, because a path or a URL can contain any of them. To pass several, use the command line, or declare a `string` and split it.
- The flag of a list can't share its name with [one of Tamp's own](Build-Script-Authoring), such as `--skip`: that one takes one word.

### Paths

```csharp
[Parameter] AbsolutePath Output = RootDirectory / "artifacts";
```

`--output out` and `OUTPUT=out` are the folder `out` in the directory that the build was started in, as for any other command-line tool, and so that the paths a shell completes are right. `tamp` keeps that directory for the build. For a path from the root of the repository wherever the build is started, declare a `string` and write `RootDirectory / Output`.

### Override mappings

```csharp
[Parameter(Name = "env", EnvironmentVariable = "DEPLOY_ENV")]
string Environment = "dev";
// CLI:  --env prod
// Env:  DEPLOY_ENV=prod
```

## `[Secret]` — sensitive values

The decorated member's type must be `Secret`, not `string`, and not an array: give each value a `[Secret]` of its own. Never take one through a `[Parameter]`. The `Secret` class:

- `ToString()` always returns `<Secret:Name>` — never the value. This is what string interpolation, structured loggers, and most debugger displays call by default, so accidental "leaks" to those surfaces appear as `<Secret:Name>` rather than cleartext.
- The cleartext is reachable via `Reveal()`. **As of Tamp.Core 1.6.0 this method is `public`**, gated by the [TAMP004 Roslyn analyzer](Tamp-Analyzers#tamp004) which flags `Reveal()` calls outside an approved context (classes ending in `*Settings` / `*SettingsBase`, Tamp framework internals, test code).
- The value of every `[Secret]` member that has one when the run starts, what is typed at the prompt, and every secret in a `CommandPlan.Secrets` list, is auto-registered with the runner's redaction table; matching values are scrubbed from log output, dry-run rendering, and child-process stdout/stderr passed through Tamp's writer. [What it does not cover](Logging-And-Verbosity#secret-redaction), and why a whole file is a bad `[Secret]`.

> **Pre-1.6.0 history:** `Reveal()` was `internal`, gated by per-satellite `[InternalsVisibleTo]` entries in `Tamp.Core/AssemblyInfo.cs`. Every new satellite handling a service-principal secret / cert password / API key required a Tamp.Core minor bump and a nuget propagation wait before it could ship. The IVT gate was never load-bearing for security — the real masking lives in `ToString()` + `CommandPlan.Secrets`. 1.6.0 made `Reveal()` public + replaced the IVT gate with TAMP004; net-new satellites no longer need any Tamp.Core change.

```csharp
[Secret("Container registry password", EnvironmentVariable = "REGISTRY_PASSWORD")]
Secret RegistryPassword;
```

### Secret resolution order

Resolution happens in **two phases**. A secret that is still missing after both fails the build
when a target that `.Requires(...)` it is reached, not before the build starts
([when requirements are checked](Build-Script-Authoring#when-requirements-are-checked)).

**Bind (eager, once at startup):**

1. **Environment variable** — `EnvironmentVariable = "..."` on the attribute, or `UPPER_SNAKE_CASE`
   of the member name. This also covers every CI vendor's secret store transparently, because they
   all expose secrets as env vars (GitHub Actions, Azure DevOps, TeamCity).
2. **OS-native credential store** — consulted only when the env var is unset. macOS Keychain, the
   Linux Secret Service (libsecret), Windows Credential Manager.

**Prompt (lazy, when a target that `.Requires(...)` the secret is reached):**

3. **Interactive prompt**, when there is someone at a terminal ([below](#the-prompt)).

An explicit assignment in the build script wins over all three — a bound member is never overwritten.

> Both the keychain and the prompt leg are **implemented and on by default**
> ([ADR 0024](https://github.com/tamp-build/tamp/blob/main/docs/adr/0024-os-secret-store.md)).

#### The prompt

```
[tamp] Publish needs NuGet API key. Type it (hidden), or press Enter to go on without it (NU_GET_API_KEY):
```

A run asks when it reaches a target whose `Requires` does not hold and names a `[Secret]` member that has no value,
that is, only where the build would otherwise fail. What you type is not shown and is redacted from then on. With the
value entered, the requirement is checked again and the target runs. Enter alone fails the requirement, and Ctrl+C
cancels the build.

- **The requirement has to name the member**: `Requires(() => NuGetApiKey != null)`. Behind a property or a method
  (`Requires(() => HasKey)`) it is not recognised, and the target fails without a question.
- **The question comes when the target is reached**, after everything before it has run. To be asked first, put the
  requirement on a target that runs first ([how](Build-Script-Authoring#when-requirements-are-checked)).
- **Nobody is asked** when standard input or standard error is redirected, on a CI host, under the MCP server, with
  `--reporter=json` or `--enforce=agent`, and by `--dry-run` and `--plan`. The target then fails at once and names the
  variable to set: `secret 'NuGetApiKey' has no value: set the environment variable NU_GET_API_KEY`.

#### The OS credential store

Store a secret under the service name **`tamp`**, keyed by the same name the env-var leg would use:

```bash
# macOS
security add-generic-password -s tamp -a NUGET_API_KEY -w "<value>"

# Linux  (needs the libsecret-tools package)
echo "<value>" | secret-tool store --label="Tamp NUGET_API_KEY" service tamp account NUGET_API_KEY

# Windows
cmdkey /generic:tamp:NUGET_API_KEY /user:tamp /pass:<value>
```

This is the point of the leg: a secret in a keychain is encrypted at rest and access-controlled by
the OS, while a secret in an env var is neither, and `export NUGET_API_KEY=…` leaks into child
environments and shell history.

Notes worth having:

- **`/generic` matters on Windows.** It writes a `CRED_TYPE_GENERIC` entry, which is what Tamp reads
  via `CredReadW`. `cmdkey /add` is for domain credentials and will not round-trip. (`cmdkey` can
  write but not read; Tamp reads through the API directly.) A value another program stored as UTF-8
  is read too.
- **It fails soft.** A missing `secret-tool`, a locked keychain or no entry is not an error — it falls
  through to the next leg. That is deliberate, so a machine without `libsecret-tools` still builds.
- **No native dependency.** Tamp.Core shells out to the platform's own CLI on macOS and Linux rather
  than P/Invoking a crypto API, which is why this leg costs no package reference.

#### Turning a leg off

Both are attribute-level, and both default to `true`:

```csharp
[Secret("Deploy key", EnvironmentVariable = "DEPLOY_KEY",
        UseKeychain = false,            // resolve from env ONLY
        AllowInteractivePrompt = false)] // never prompt -- a CI run must not hang on stdin
Secret DeployKey;
```

`AllowInteractivePrompt = false` is the one to reach for on anything that has to come from CI: the
prompt only fires on an interactive TTY, but setting it false makes the intent explicit and turns a
missing value into a failed `Requires` that names the secret.

### Passing secrets to wrappers

Wrapper APIs that take secrets accept the typed `Secret` parameter directly:

```csharp
Docker.Login(s => s
    .SetServer("registry.example.com")
    .SetUsername("ci")
    .SetPassword(RegistryPassword));   // Secret, not string
```

Wrappers that accept secrets should prefer stdin or file-based passing where the underlying tool supports it (`docker login --password-stdin`, `gh auth login --with-token`, etc.) — keeps the secret out of the OS process table. `CommandPlan.StandardInput` is the framework primitive for that.

## Value-injection attributes

Auto-compute a value from the build context and inject it into a property. Distinct from `[Parameter]` — these don't read from CLI/env, they construct from the repository state.

### `[Solution]`

Loads the `.slnx` or `.sln` discovered at the repository root.

```csharp
[Solution] readonly Solution Solution;

// Now you can read:
Solution.Path           // AbsolutePath to the solution file
Solution.Name           // Solution display name
Solution.Projects       // IReadOnlyList<SolutionProject>
Solution.GetProject("MyApp")?.Path   // case-insensitive lookup
```

Override the discovery with an explicit path:

```csharp
[Solution(Path = "src/MySpecific.slnx")] readonly Solution Sln;
```

### `[GitRepository]`

Reads `.git/HEAD`, `.git/refs/heads/*`, and `.git/config` directly — no shell-out to `git`. Works on machines without git installed, as long as the working tree was cloned.

In a linked worktree (`git worktree add`) or a submodule, the values are the worktree's or submodule's own, not those of the checkout around it. The repository it belongs to must be there too: a worktree mounted alone into a container has no `HEAD` to read, and the error says which path is missing. If `build/` itself is a submodule shared between repositories, `[GitRepository]` describes the build scripts; for the product's branch and commit, declare `GitRepository Repo => GitRepository.Load(RootDirectory.Parent);` instead.

```csharp
[GitRepository] readonly GitRepository Git;

Git.Branch         // current branch name, null on detached HEAD
Git.Commit         // 40-char SHA (64 in a SHA-256 repository)
Git.RemoteUrl      // origin URL, as .git/config has it
Git.IsDetachedHead
Git.Root           // working-tree root (AbsolutePath)
```

`RemoteUrl` is null without an `origin`. An `[include]` in the config file is not followed, and `url.<base>.insteadOf` is not applied.

What it can't read stops the build with the reason, instead of giving a wrong commit:

| Repository | What to do |
|---|---|
| Refs in the reftable format (`git init --ref-format=reftable`) | Ask `git` (`git rev-parse HEAD`), or convert with `git refs migrate --ref-format=files` (git 2.46 or later) |
| Bare, so without a working tree | Build in a clone or a `git worktree add` of it |
| Git directory named only by `GIT_DIR` | Tamp does not read `GIT_DIR` or `GIT_WORK_TREE`. Write a file named `.git` at the root of the working tree with the line `gitdir: <path>` |

### `[NuGetPackage]`

Auto-resolves a .NET tool from NuGet. Decorated property must be `Tool`.

```csharp
[NuGetPackage("dotnet-sonarscanner", Version = "9.0.0")] readonly Tool SonarScanner;

// later:
Target SonarBegin => _ => _.Executes(() =>
    ProcessRunner.Execute(SonarScanner.Plan("begin", "/k:my-project")));
```

First use installs into a Tamp-managed cache at `TampBuild.TemporaryDirectory / "nuget-tools" / "{packageId}-{version}"`. Subsequent runs reuse the cache. An install that fails or is interrupted is tried again on the next run.

Three escape hatches for special cases:

| Property | When to use |
|---|---|
| `Version = "..."` | Pin the version. Default = latest stable (one network round-trip on first use). |
| `ExecutableName = "..."` | The installed binary name differs from the package id. |
| `LocalCachePath = "..."` | Skip install entirely; resolve from a pre-staged directory. For locked-down environments that can't reach nuget.org. |
| `UseSystemPath = true` | Legacy. Resolves against the OS PATH. Prefer `[FromPath]` (below) — it has the same intent with better naming and full Windows extension probing (`.cmd / .exe / .bat / .ps1`, not just `.exe`). |

### `[FromPath]` *(Tamp.Core 1.0.8+)*

Resolves a native executable from the OS `PATH`. The canonical way to inject non-NuGet tools (Docker, yarn, git, docker-compose, etc.).

```csharp
[FromPath("docker")] readonly Tool Docker = null!;
[FromPath("yarn")]   readonly Tool Yarn   = null!;
[FromPath("gh", Optional = true)] readonly Tool? Gh = null;
```

| Property | Default | Behavior |
|---|---|---|
| `Optional = false` | throws at injection time | Injects `null` when the executable can't be found; consumer can `Requires(() => tool != null)` or branch on it. |

On Windows, the resolver probes extensions in order: `.cmd`, `.exe`, `.bat`, `.ps1`, then the bare name. On POSIX, only the bare name. PATH-order is preserved (first hit wins). For inline use without an attribute: `Tool.FromPath("yarn")` (throws) or `Tool.TryFromPath("yarn")` (returns null).

### `[FromNodeModules]` *(Tamp.Core 1.0.8+)*

Resolves a tool installed under `<projectRoot>/node_modules/.bin/<name>` — the standard place workspace-local Node tools live (turbo, vite, vitest, tsc, eslint, etc.).

```csharp
[FromNodeModules("turbo")]   readonly Tool Turbo  = null!;
[FromNodeModules("vite")]    readonly Tool Vite   = null!;
[FromNodeModules("vitest", Optional = true)] readonly Tool? Vitest = null;
```

| Property | Default | Behavior |
|---|---|---|
| `ProjectRoot` | `TampBuild.RootDirectory` | Override for nested workspaces (e.g. `ProjectRoot = "frontend"`). Relative paths resolve against `RootDirectory`; absolute paths win as-is. |
| `Optional` | `false` | Same semantics as `[FromPath]`. |

**Important**: the binary doesn't exist until `yarn install` (or `npm install`) runs. Targets that consume the injected `Tool` must `DependsOn(nameof(YarnInstall))`:

```csharp
Target FrontendBuild => _ => _
    .DependsOn(nameof(YarnInstall))
    .Executes(() => Turbo.Run(Turbo, s => s.AddTask("build")));
```

On Windows, the resolver probes `.cmd` (the standard yarn-installed shim) before `.exe`. For inline use: `Tool.FromNodeModules("turbo", projectRoot)` / `Tool.TryFromNodeModules(...)`. The "not found" error message includes a `yarn install` hint.

## Building your own injection attribute

Subclass `ValueInjectionAttribute` and override `GetValue`. The framework discovers it automatically — same code path as `[Solution]` and `[GitRepository]`.

```csharp
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
public sealed class GitVersionAttribute : ValueInjectionAttribute
{
    public override object? GetValue(MemberInfo member, Type memberType)
    {
        // … resolve and return your value …
    }
}
```

This is the extensibility point for ecosystem authors who want to add `[NpmPackage]`, `[LatestNuGetVersion]`, `[GitVersion]`, `[Pulumi]`, etc. — drop a new package into the consumer's `Build.csproj` and the attribute Just Works.

## Resolution timing

ParameterBinder runs **once at the start of `Execute<T>(args)`**, in this order:

1. ValueInjection attributes (Solution, GitRepository, NuGetPackage, FromPath, FromNodeModules, custom)
2. `[Parameter]` bindings

Targets are then collected, the graph is built, and the executor takes over. Properties are stable for the lifetime of the build invocation.

`[Secret]` members are read from the environment and the OS credential store right after that. One that has no value is no error until a target that requires it is reached, so unrelated targets don't fail because an unrelated secret isn't available.

## Where next

- [Failure Handling](Failure-Handling) — `Requires` (hard precondition) vs `OnlyWhen` (silent skip)
- [Tooling Primitives](Tooling-Primitives) — `AbsolutePath`, `Verify`
- [Build Script Authoring](Build-Script-Authoring) — full target DSL surface
