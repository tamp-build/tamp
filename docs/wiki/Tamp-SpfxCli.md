# Tamp.SpfxCli

Wrapper for the **SharePoint Framework CLI**, [`@microsoft/spfx-cli`](https://www.npmjs.com/package/@microsoft/spfx-cli) (command `spfx`). It is the template-based scaffolder that replaces the Yeoman generator. The wrapper provides typed `spfx create` and `spfx list-templates` for machine-controlled pipelines: template sources pinned to a commit, the CLI's environment-variable behaviours locked down, a reader for the CLI's own provenance log, and a policy that checks the scaffold is the one you asked for. The package has no `.V<N>` suffix. The CLI is pre-1.0 and changing quickly; the wrapper was verified against **0.1.0-pre.3**.

```csharp
using Tamp.SpfxCli;
```

Full reference: <https://github.com/tamp-build/tamp-spfx-cli>.

## Which SPFx package?

- **Tamp.SpfxCli** (this page) only *creates* solutions and components.
- **[Tamp.Spfx](Tamp-Spfx)** builds, tests, packages and gates the `.sppkg` once the solution exists. The two packages are deliberately separate.
- **[Tamp.Heft.V1](Tamp-Heft)** is the Heft layer `Tamp.Spfx` runs on.

## Verbs

```csharp
SpfxCli.Create(s => …)                  // spfx create --template … --library-name … --component-name … --package-manager none
SpfxCli.ListTemplates(s => …)           // spfx list-templates (a human-readable table)
SpfxCli.Raw(toolDirectory, args…)       // escape hatch: no validation, inherited environment

new SpfxScaffoldPolicy { … }.Evaluate(solutionDir)  // was this the scaffold you asked for?
SpfxScaffoldLog.TryRead(solutionDir)                // typed reader for .spfx-scaffold.jsonl
SpfxTemplateCatalog.Load(templatesDir)              // a vendored template source, read as --local-source reads it
SpfxCliResolver.IsAvailable(toolDirectory)          // pre-flight: is the CLI installed?
```

`Create` and `ListTemplates` also take a pre-built `SpfxCreateSettings` / `SpfxListTemplatesSettings`.

## Settings worth knowing

| Applies to | Setters |
|---|---|
| Process | `SetWorkingDirectory`, `SetToolDirectory`, `SetEnvironmentVariable`, `SetBinary`, `AddArgument` |
| Template sources | `SetTemplateCommit`, `SetTemplateUrl`, `SetSpfxVersion`, `AddLocalSource`, `AddRemoteSource`, `SetRequirePinnedTemplates` |
| GitHub token | `SetGitHubToken` (a `Secret`), `AddGitHubTokenHost` |
| Test-only | `SetDeterministicIds` |
| `Create` | `SetTemplate`, `SetLibraryName`, `SetComponentName` (all three required), `SetComponentAlias`, `SetComponentDescription`, `SetSolutionName`, `SetTargetDirectory`, `SetPackageManager` |

`ToolDirectory` is where the CLI is looked up. It defaults to `WorkingDirectory`, then the current directory. It is separate from `WorkingDirectory` because `create` scaffolds into a folder that has no `node_modules` yet.

## What the wrapper locks down

The CLI changes behaviour based on three environment variables that a build machine can pass to a scaffold without anyone noticing. The wrapper sets each one explicitly on the child process:

| Variable | What the bare CLI does when it's inherited | Wrapper |
|---|---|---|
| `SPFX_CI_MODE` | `1` stamps the fixed solution id `22222222-2222-2222-2222-222222222222` and derives component ids from the alias. Two solutions with that id overwrite each other in an app catalog. | Forced to `0`. `SetDeterministicIds()` sets `1`, for template golden-file tests only. |
| `SPFX_TEMPLATE_REPO_URL` | Silently replaces the default template repository. | Cleared. Only `TemplateUrl` changes the source. |
| `GITHUB_TOKEN` | Sent to **every** template source host. | Cleared unless `SetGitHubToken(secret)` is given. The token goes through the environment, never `argv`, and is registered for redaction. It is refused if any source is on a host outside `GitHubTokenHosts` (default `github.com`; `AddGitHubTokenHost` for GitHub Enterprise). |

`SpfxCli.Raw(...)` leaves the environment exactly as inherited, so none of this applies to it.

## Template sources and pinning

By default the CLI downloads templates from a **moving branch** of [SharePoint/spfx](https://github.com/SharePoint/spfx) every time it runs. For a reproducible scaffold, pin the source:

| Option | Setting | Pinned |
|---|---|---|
| A commit of the GitHub source | `SetTemplateCommit(sha)`, a 40-character SHA, emitted as `--template-url <repo>/tree/<sha>` | yes |
| A vendored, reviewed copy | `AddLocalSource("<checkout>/templates")`; `create` then doesn't contact the GitHub source | yes |
| A branch | `SetSpfxVersion("1.22")` or `SetSpfxVersion("next")` (a `version/<value>` branch) | no |
| An extra repository | `AddRemoteSource("https://github.com/<org>/<repo>/tree/<sha>")` | only with `/tree/<sha>` |

`SetRequirePinnedTemplates()` makes the right-hand column a hard check. The wrapper also refuses combinations the CLI would resolve silently against you:

- `TemplateCommit` together with `SpfxVersion`, because `--spfx-version` would win;
- `TemplateCommit` with a `TemplateUrl` that already names `/tree/<ref>`;
- `create` with local sources together with any GitHub setting (`TemplateUrl`, `TemplateCommit`, `SpfxVersion`), because the CLI would ignore the GitHub settings.

Template and remote-source URLs must have the form `https://<host>/<owner>/<repo>[/tree/<ref>]`. `list-templates` always consults the GitHub source.

According to the satellite README, the GitHub source treats every `template.json` anywhere in the repository as a template, so SharePoint/spfx's own test fixture is offered as a template named `test`. A local source reads only the immediate folders you point it at. Before scaffolding from a vendored source, `SpfxTemplateCatalog.Load(dir)` reads it the same way (each immediate, non-dot subfolder with a `template.json`). `Find(name)` returns one template, and `RequiringNewerEngine(cliVersion)` lists templates whose `minimumEngineVersion` is above the CLI's version. The `SemVer` type orders pre-releases correctly (`0.1.0-pre.3` < `0.1.0-pre.10` < `0.1.0`).

## Behaviour to know about

**`--package-manager` is always emitted, `none` by default.** The satellite README notes that the CLI's install step runs `npm install`, not `npm ci`, so it resolves against the registry rather than a reviewed lockfile. On a build machine, run your `npm ci` as its own step. `SetPackageManager(SpfxPackageManager.Npm)` (or `Pnpm`, `Yarn`) opts in.

**Adding to an existing solution.** When `TargetDirectory` already holds a scaffolded solution, `create` adds the component to it and merges the shared config files. Without a target directory, the CLI writes to `<cwd>/<solution name>`.

**The CLI is resolved, never downloaded.** The resolver tries these in order:

1. `@microsoft/spfx-cli` in `node_modules` at `ToolDirectory` or any parent, run as `node <package bin>`. This is the recommended setup: a tool directory with an exact version in its `package.json` and a lockfile.
2. Failing that, a local `node_modules/.bin` shim.
3. A global install found next to `spfx` on `PATH`, also run through `node`.
4. The `spfx` shim itself.

There is no `npx` fallback. If nothing is found, building the plan throws.

**Node.** The satellite README states the CLI requires Node `>=22.14 <23` or `>=24.12 <25`.

## The scaffold log and policy

`spfx create` keeps a JSONL provenance log, `.spfx-scaffold.jsonl`, in the solution root. `SpfxScaffoldLog.TryRead(dir)` (or `Parse(text)`) reads it into typed events grouped into `Sessions`. Events this version doesn't model are kept as `SpfxUnrecognizedEvent`, and malformed lines go to `ReadProblems` instead of throwing. Three behaviours matter on a build machine:

- **Only successful runs are recorded.** A failed `create` leaves no session, even if it already wrote files. Set `SpfxScaffoldPolicy.StartedAfter` to the time just before the run; if the newest session is older, the run failed.
- **Adding a component re-renders with a fresh solution id that is thrown away.** `OriginalSolutionId` gives the first session's id. `config/package-solution.json` is the authority.
- **Preserved files.** When a file already exists with different content and the CLI has no merge helper for it, the existing file is kept and the template's version is dropped. Each one is listed in the session's `PreservedFiles`.

`new SpfxScaffoldPolicy { … }.Evaluate(solutionDirectory)` checks the most recent session:

| Rule | Checks | Default |
|---|---|---|
| SPFXCLI001 | No log, or no session in it | error |
| SPFXCLI002 | Unparseable log lines | error |
| SPFXCLI003 | Event kinds this reader doesn't model | note |
| SPFXCLI004 | Newest session started before `StartedAfter`: the run failed | error |
| SPFXCLI005 | Newest session rendered no template | error |
| SPFXCLI010–014 | `ExpectedCliVersion`, `ExpectedTemplate`, `ExpectedTemplateVersion`, `ExpectedSpfxVersion` (exact, or a `1.22`-style prefix), `ExpectedComponentAlias` | error |
| SPFXCLI020 | The solution has the deterministic fake id | error (`AllowDeterministicSolutionId`) |
| SPFXCLI030 | A file kept its existing content instead of the template's | warning (`PreservedFileSeverity`) |
| SPFXCLI031 | Package-manager install failed | error |

`ThrowIfFailed()` throws `SpfxScaffoldPolicyException` listing the errors. Each finding carries a stable `Subject` (`file:README.md`, `template:version`, …) for evidence.

## Quick example

A pinned scaffold, verified against the CLI's own log:

```csharp
AbsolutePath Tool => RootDirectory / "tools" / "spfx-cli";   // package.json + lockfile pinning @microsoft/spfx-cli
AbsolutePath Web => RootDirectory / "web";
const string TemplateCommit = "5753ddac6c261c5023d9218cd9bbac7640d403b7";  // a reviewed SharePoint/spfx commit
DateTimeOffset started;

Target Scaffold => _ => _.Executes(() =>
{
    started = DateTimeOffset.UtcNow;
    return SpfxCli.Create(s => s
        .SetToolDirectory(Tool)
        .SetRequirePinnedTemplates()          // refuse any template source that follows a branch
        .SetTemplateCommit(TemplateCommit)
        .SetTemplate("webpart-react")
        .SetLibraryName("contoso-intranet")
        .SetComponentName("News Rollup")
        .SetTargetDirectory(Web));            // --package-manager none: run npm ci yourself
});

Target VerifyScaffold => _ => _
    .DependsOn(nameof(Scaffold))
    .Executes(() =>
        new SpfxScaffoldPolicy
        {
            StartedAfter = started,           // the CLI records only successful runs
            ExpectedCliVersion = "0.1.0-pre.3",
            ExpectedTemplate = "webpart-react",
            ExpectedSpfxVersion = "1.22",
        }.Evaluate(Web).ThrowIfFailed());
```

From here the solution is built with [Tamp.Spfx](Tamp-Spfx).

## See also

- [Module Catalog](Module-Catalog)
- [Tamp.Spfx](Tamp-Spfx): building, packaging and gating the scaffolded solution
- [Tamp.Heft.V1](Tamp-Heft): the Heft layer underneath Tamp.Spfx
- [Parameter & Secret Injection](Parameter-And-Secret-Injection): for the `Secret` passed to `SetGitHubToken`
- Satellite repo: <https://github.com/tamp-build/tamp-spfx-cli>

## Settings authoring style

The example(s) above use the fluent `Set*`-chain shape. Every wrapper verb on this page also accepts a `new XxxSettings { ... }` object-init form. Both produce identical `CommandPlan`s; the fluent shape stays canonical in docs and the `tamp init` template. See [Build Script Authoring → Two authoring styles](Build-Script-Authoring#two-authoring-styles-for-wrapper-calls-120) for the side-by-side comparison.
