# Getting Started

Three commands from zero to running your first target.

## Prerequisites

- **The .NET 10 SDK or newer.** Tamp's first-party assemblies multi-target `net10.0;net11.0` as of Tamp 1.21.0 — .NET 11 shipped 2026-11-10 and .NET 8 and .NET 9 reached end of support the same day. The scaffolded `build/Build.csproj` targets `net10.0`, so SDK 10 is enough to run a Tamp build; you only need **SDK 11** if your *own* projects target `net11.0`. With only SDK 11 installed, the build runs on .NET 11, because `Build.csproj` has `<RollForward>Major</RollForward>`; Tamp 1.21.2 and earlier did not write that line, so [add it](#you-must-install-or-update-net) if yours is older. (See [ADR 0015](https://github.com/tamp-build/tamp/blob/main/docs/adr/0015-target-framework-strategy.md) for the rule.)
- **Still on `net8.0` or `net9.0`?** Pin Tamp **1.20.1**, the last line carrying `net8.0;net9.0;net10.0` assets. 1.21.0 has nothing your project can resolve and fails restore with NU1202 rather than falling back. Use 1.20.1 and not 1.20.0: it carries the SARIF absent-`level` fix ([tamp#166](https://github.com/tamp-build/tamp/issues/166)), which is security-relevant.
- `git` (for repository discovery — Tamp walks up looking for `.git` to find the project root).

## The three-line on-ramp

```bash
dotnet tool install -g dotnet-tamp        # one-time, on your machine
cd your-repo                              # any .NET solution layout
dotnet tamp init                          # scaffold build/Build.cs
dotnet tool restore && dotnet tamp Test   # restore the local tool, run the scaffolded Test target
```

That's it. The rest of this page writes `tamp …` for short. With the `dotnet-tamp` package from above, type `dotnet tamp …`; the bare `tamp` command comes with the package `Tamp.Cli`.

`tamp init` writes five files into the current directory:

| Path | Purpose |
|---|---|
| `build/Build.cs` | Build script (shape varies by template) with Clean / Restore / Compile / Test / Default targets |
| `build/Build.csproj` | Pins `Tamp.Core` and `Tamp.NetCli.V10` at the newest stable version on nuget.org, never older than the CLI that scaffolded you ([details](#tamp-init-reference)); independent of your repo's `Directory.*` files (see [below](#the-build-project-stands-apart-from-your-repos-msbuild-settings)) |
| `.config/dotnet-tools.json` | Registers `dotnet-tamp` as a local tool (only if absent — your existing manifest is preserved) |
| `tamp.sh` | POSIX entry-point shim that restores the tool manifest (a few tenths of a second when there is nothing to do), then forwards to `dotnet tamp` |
| `tamp.cmd` | Windows entry-point shim (same behavior as `tamp.sh`) |

The scaffold is **embedded in the CLI binary**, so `tamp init` works offline. It refuses to overwrite an existing `build/Build.cs` unless `--force` is passed; re-running it on a tamped repo without `--force` changes nothing and exits with code 73.

### Templates

Pick the shape that matches your repo. Default is `minimal`:

```bash
tamp init --template minimal      # Clean / Restore / Compile / Test (the default)
tamp init --template library      # minimal + typed Pack target with nupkg output dir
tamp init --template monorepo     # per-project Test fan-out + Ci aggregate + Pack
```

All three are embedded — no template-package install. Run `tamp init --list-templates` to enumerate.

## What you get — the scaffolded `Build.cs`

After `tamp init`, your `build/Build.cs` looks like:

```csharp
using Tamp;
using Tamp.NetCli.V10;

sealed class Build : TampBuild
{
    public static int Main(string[] args) => Execute<Build>(args);

    [Parameter("Build configuration")]
    Configuration Configuration = IsLocalBuild ? Configuration.Debug : Configuration.Release;

    [Solution] readonly Solution Solution = null!;

    static AbsolutePath Artifacts => RootDirectory / "artifacts";

    Target Clean => _ => _.Executes(() => CleanArtifacts());

    Target Restore => _ => _
        .Internal()
        .Executes(() => DotNet.Restore(s => s.SetProject(Solution.Path)));

    Target Compile => _ => _
        .DependsOn(Restore)
        .Executes(() => DotNet.Build(s => s
            .SetProject(Solution.Path)
            .SetConfiguration(Configuration)
            .SetNoRestore(true)));

    Target Test => _ => _
        .DependsOn(Compile)
        .Executes(() => DotNet.Test(s => s
            .SetProject(Solution.Path)
            .SetConfiguration(Configuration)
            .SetNoBuild(true)));

    Target Default => _ => _
        .Default()
        .DependsOn(Compile);
}
```

Five elements doing the work:

1. `class Build : TampBuild` — your build inherits the framework's entry point and statics.
2. `Execute<Build>(args)` — the framework's `Main` shim. Reflects over your class, builds the target graph, parses args, dispatches.
3. `[Parameter]` on `Configuration` — auto-bound from `--configuration <value>` on the CLI or the `CONFIGURATION` environment variable, with `IsLocalBuild ? Debug : Release` as the default.
4. `Target` properties — declarative target definitions. Every target is top-level by default in 1.1.0+; mark internal helpers with `.Internal()`. `.Default()` on a target makes it the no-args entry point (replaces the legacy "literally-named-Default" convention, which still works as a fallback).
5. `DotNet.Build(...)` — typed wrapper that returns a `CommandPlan` the runner dispatches.

## Running targets

```bash
dotnet tamp                       # runs Default → Compile (Debug locally, Release on CI)
dotnet tamp Test                  # the scaffolded test target
dotnet tamp Compile --configuration Release   # override the parameter
dotnet tamp Compile --dry-run     # print the dotnet build command, execute nothing
dotnet tamp --list                # show top-level targets
```

The output ends with a build summary table:

```
─── Build Summary ───
  Target    Status   Duration
  Restore   ✓ Done     632 ms
  Compile   ✓ Done     743 ms
                       ─────
  Total                1.4 s
```

## `tamp init` reference

```bash
tamp init                                 # default minimal template in cwd
tamp init --template library              # pick a non-default template
tamp init --template monorepo             # per-project Test fan-out
tamp init --settings-style init           # wrapper settings as object initialisers, not fluent setters
tamp init --solution path/to/Foo.slnx     # pick the solution; written into Build.cs
tamp init --tamp-version 1.21.2           # pin this Tamp version; skips the NuGet lookup
tamp init --dry-run                       # print would-write list; touch nothing
tamp init --force                         # overwrite build/Build.cs and build/Build.csproj; the other files stay
tamp init --list-templates                # list templates from registered sources
tamp init --help                          # full help
```

`--settings-style` picks the shape of every wrapper call in the generated `Build.cs`. Default is
`fluent`; both compile to the same `CommandPlan`:

```csharp
// --settings-style fluent  (default)
DotNet.Build(s => s.SetProject(Solution.Path).SetConfiguration(Configuration).SetNoRestore(true))

// --settings-style init
DotNet.Build(new DotNetBuildSettings { Project = Solution.Path, Configuration = Configuration, NoRestore = true })
```

Four more flags are **parsed but not yet implemented**, and `tamp init --help` labels them as such:
`--template-source <pkg>` and `--offline` and `--with-ci <vendor>` (slated 0.3.0 of the scaffold
surface), `--interactive` (0.4.0). Passing one is an error: `tamp init`
writes nothing and exits with code 80.

Which solution the build uses:

- **One solution**, at the repo root or anywhere below it: `Build.cs` gets a bare `[Solution]`, which finds it at run time. A single `.slnx` at the root wins over `.sln` files beside it and over solutions in subdirectories.
- **Several solutions**: `tamp init` stops, lists them, and asks for `--solution`.
- **`--solution <path>`**: the path is relative to your current directory, like any command-line path. `Build.cs` gets it relative to the repository root, `[Solution("src/a/A.slnx")]`, and the build finds it from whichever directory you run `dotnet tamp`. The file must exist.
- **No solution**: `Build.cs` gets a bare `[Solution]` and the output says that none was found.

If you run `tamp init` in a subdirectory of a repository and the solution is further down, `Build.cs` gets the path from the repository root, because that is where a bare `[Solution]` starts to search.

Versions in the generated `build/Build.csproj` are **pinned, never floating** — floating versions in build scripts have caused enough pain that we don't generate them. The pin is resolved at scaffold time: `tamp init` looks up the newest stable `Tamp.Core` on nuget.org and uses that, never anything older than the CLI doing the scaffolding. If NuGet can't be reached inside 5 seconds it falls back to the CLI's own version, so the on-ramp still works offline. `--tamp-version <x>` pins an explicit version and skips the lookup entirely; `TAMP_INIT_FEED_URL` points the lookup at a mirror. Set it to the mirror's flat-container base URL, the one that corresponds to `https://api.nuget.org/v3-flatcontainer/`, not to its `index.json`. It is for this lookup only: restoring the packages uses your `nuget.config`.

All three Tamp pins — `Tamp.Core`, `Tamp.NetCli.V10` and `dotnet-tamp` in the tool manifest — get the same version. To upgrade later, edit those references (there is no `tamp upgrade` yet).

### The build project stands apart from your repo's MSBuild settings

`build/Build.csproj` does not import your repository's `Directory.Build.props`, `Directory.Build.targets` or `Directory.Packages.props`. Those files describe the projects you ship; applied to the build script, they stop it from restoring or compiling (Central Package Management, an analyzer every project references, `TreatWarningsAsErrors` with a strict `AnalysisMode`, a `LangVersion`, `TargetFrameworks`).

- **The build project manages its own package versions**, also when the rest of the repository uses Central Package Management. `dotnet add build/Build.csproj package <id>` writes the version into `Build.csproj`.
- To share one of those files with the build project after all, remove its `<ImportDirectory…>false</…>` line at the top of `Build.csproj`.
- `nuget.config`, `global.json` and `.editorconfig` still apply. An `.editorconfig` that raises analyzer rules to `error` therefore applies to the code you add to `Build.cs`.

### "You must install or update .NET"

The build compiles and then stops with this message, exit code 150, if `build/Build.csproj` targets `net10.0` and only a newer .NET is installed. Add this to its `<PropertyGroup>`, as `tamp init` and `tamp migrate nuke` have done since the version after 1.21.2:

```xml
<RollForward>Major</RollForward>
```

Where .NET 10 is installed, the build still runs on it.

### What to ignore in git

Tamp writes logs and state to `.tamp/` when a feature needs it, for example `--capture-logs` or `tamp mcp`. Add `.tamp/` to `.gitignore`. `tamp.sh` and `tamp.cmd` from Tamp 1.21.2 or earlier also write `.config/.tamp-tools-restored`: ignore it too, or [replace the scripts](https://github.com/tamp-build/tamp/blob/main/CHANGELOG.md).

### A project at the root of the repository

An SDK-style C# project compiles every `.cs` file below its directory. If you have `App.csproj` at the root, beside `build/`, it compiles `build/Build.cs` too and stops building, with CS0246 for every Tamp type. `tamp init` finds such a project, in the directory that gets `build/` or in a parent directory up to the repository root, and prints what to add to it. It does not edit your projects:

```xml
<PropertyGroup>
  <DefaultItemExcludes>$(DefaultItemExcludes);build/**</DefaultItemExcludes>
</PropertyGroup>
```

`<Compile Remove="build/**" />` makes the project compile as well, but `build/bin` and `build/obj` stay among its other items, and `dotnet publish` of a web project then copies JSON files from them to the output. If your project turns off the default items and includes `**/*.cs` itself, `tamp init` does not notice, and you exclude `build/**` from that include.

### Template availability

All three embedded templates (`minimal`, `library`, `monorepo`) ship inside the CLI binary and need no network. They are the only ones `tamp init` knows: templates from NuGet packages are not implemented yet, and any other name after `--template` ends with exit code 78.

## Bootstrapping a non-empty project

`tamp init` works on existing repos that already have a `.slnx` / `.sln` solution. The probe finds your solution; the generated `Build.cs` references it via `[Solution]`. With several, pass `--solution`. If you already have a `build/Build.cs` — `tamp init` refuses to overwrite and tells you; `--force` overwrites.

For repos with a layout the probe doesn't understand, `tamp init` still scaffolds the Build.cs and you wire up the `[Solution]` / sub-build details by hand. There is **one probe today**, for .NET solutions (`DotnetSolutionProbe`): it looks for a single `.slnx` or `.sln`, at the root first and then below it. Yarn-workspace and Turborepo probes do not exist yet — the `monorepo` *template* fans `Test` out per project, but it does not detect a JS monorepo for you. Point `[Solution]` at the right place, or drop it (see below).

## What if I'm not building a .NET project?

Tamp's build script is .NET (that's the framework runtime), but **what it builds can be anything** — a pure-React app, a Python package, a Rust crate, a Helm chart, a polyrepo with one Yarn workspace and three Bicep modules. The `tamp init` minimal template happens to scaffold against a `.NET` solution because that's the common starter shape, but adopters with a different stack just remove the `[Solution]` field and the targets that use it from `Build.cs`, and use wrapper packages for whatever toolchain they have — `Tamp.Yarn.V4`, `Tamp.Bicep`, `Tamp.Docker.V27`, `Tamp.Playwright.V1`, anything from the [Module Catalog](Module-Catalog).

For multi-repo products, declare the logical project name + area on your build class so telemetry rolls up across components:

```csharp
[BuildProject("HoldFast", Area = "frontend")]    // language-agnostic; works for any stack
class Build : TampBuild { ... }
```

That surfaces on the diagnostic spans as `tamp.build.project.name="HoldFast"` and `tamp.build.project.area="frontend"`. Without the attribute, Tamp falls back to the `[Solution]` filename (when present) or the repo directory name — pick the attribute when neither is the right product identifier.

## Where next

- **[Build Script Authoring](Build-Script-Authoring)** — the full DSL surface: dependencies, ordering, triggers, conditionals, failure handlers.
- **[Parameter & Secret Injection](Parameter-And-Secret-Injection)** — `[Solution]`, `[GitRepository]`, `[NuGetPackage]`, `[Secret]`, `[BuildProject]`.
- **[Module Catalog](Module-Catalog)** — every wrapper Tamp ships and how its surface is shaped.
- **[Build Components](Build-Components)** — once the scaffolded targets start looking the same in every repo, stop copying them: `class Build : TampBuild, IDotNetTest, IDotNetPack` is a complete build script.
- **[Long-Running Services](Long-Running-Services)** — if a target needs a dev server, emulator or database running: `ManagedProcess`, readiness checks, and what Ctrl-C does.
- **[Agent Channel](Agent-Channel)** — the machine-readable side: `--events`, `--reporter=json` and `tamp mcp`.
- **[Pitfalls](Pitfalls)** — destructive Clean patterns, yarn berry recovery, BuildKit migration warnings. Worth a five-minute read before your first non-trivial build.
