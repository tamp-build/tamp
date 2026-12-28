---
title: NUKE migration agent playbook
description: The loop an agent follows after `tamp migrate nuke` to take a migrated build to green, when to stop and ask, and what never to do.
---

# NUKE migration agent playbook

You are finishing a migration that `tamp migrate nuke` started. The rewriter converted what it could and left a `// TAMP-MIGRATE(<rule-id>): …` marker at what it could not. You need this page, the [mapping reference](mapping-reference.md) and the tools below. Read this page to the end before you edit anything.

**No markers and a `clean` verify is the halfway point, not the end.** `clean` covers two things: the build compiles, and it starts (it was run with `--list` and `--plan`, so Tamp could construct it, build its target graph and fill in its injected members). If `start.notChecked` is there, one of those members could not be filled in on this machine, such as a tool that isn't installed: no target runs until it is. It does not cover **what the targets do when they run**: neither runs any of them, and some code compiles, carries no marker and still does the wrong thing, or nothing. [Phase 3](#phase-3-run-it) is where you find it.

## Tools

| To learn | MCP (`tamp mcp`) | Command line |
|---|---|---|
| markers left | `migration_status` | search `build/` for `TAMP-MIGRATE(`, the `.csproj` included |
| compiler errors, which marker explains each, and whether a build without errors starts | `compile_diagnostics` | `tamp migrate nuke --dry-run --verify --allow-dirty` |
| Tamp's targets and edges | `migration_status` (parity), `list_targets` | `dotnet run --project build -- --list-tree`, or `--list --format=json` for every kind of edge |
| which targets a target pulls in | `plan` | `dotnet run --project build -- <Target> --plan` |
| the command lines it would run | | `dotnet run --project build -- <Target> --dry-run` |
| what a Tamp setter is called | | the package's XML docs, `~/.nuget/packages/<package>/<version>/lib/<tfm>/*.xml` |

`--dry-run` shows only plans a body **returns**, and not those of an async body (it prints `[not shown]` for one). A body that calls `ProcessRunner.Run(…)` prints nothing, so its commands can be checked only by running it.

If `compile_diagnostics` is missing, your Tamp predates it: use the command line.

`incomplete`, `not-compiled` and `start-not-verified` (exit code 5) are not a pass. For the first two, fix the syntax error or the restore first; for the third, `start.reason` says why the build was not started, or that it ran past the time limit. If the reason for either is that output could not be read to the end, run the check once more; if it comes back, something the build starts stays running and holds its output open. `does-not-start` (exit code 7) means that it compiles and every run of a target fails: `start` has the exception, or the reason, and it is yours to fix before anything else. If that is Tamp not finding the solution (none, or several below the root and none in it), give `[Solution]` the path. For a project with several `<TargetFrameworks>` the reason names the `--framework` it starts with: `tamp` passes none, so give the project a single `<TargetFramework>`. `not-run` says nothing about the build: the check itself could not be made, and `notVerified` says why.

## Phase 1: record what NUKE does

Do this before you edit. Afterwards there is nothing to compare with.

1. Commit the rewriter's output. `tamp-migration.md` is overwritten by every later run, so the committed copy is the only record of the first one.
2. In a **separate clone at the commit before the migration**, run NUKE's own `./build.sh --help` and save the target list with its dependencies. Read `Before`, `After` and `Triggers` from the source; the help does not show them. The recorded graph in `tamp-migration.json` does not include targets a component brought in, and those are often most of the build.
3. In that clone, run every target that is safe (restore, compile, test, coverage, pack) and save the command lines NUKE prints. They are the specification for your plans. NUKE's components add arguments on a CI server, so run test once more with `GITHUB_ACTIONS=true` (or your CI's variable). Save the parameter list too: components bring parameters, such as `IPublish`'s `--nuget-source`, that no marker mentions.
4. Search the CI files for `build.sh`, `build.cmd` and `nuke`. Write down every target, argument and environment variable they pass. The rewriter does not read CI files; it marks the parameters and secrets whose names change (`injection.parameter-name`, `injection.secret`) and the parameters Tamp doesn't bind at all (`injection.parameter-unbound`), and this list tells you which of those CI passes.

If the NUKE build no longer runs, say so in your report and read the graph from the source.

## Phase 2: resolve the markers

Work by **target, not top to bottom**. Markers on usings and on the class describe what the rest of the file still uses, so they are resolved last.

1. Members the build must supply: `components.haz-members`.
2. One target at a time, with every marker that belongs to it: its settings hook (`CompileSettings`, `PackSettings`, …), its override, the calls in its body.
3. Targets of components Tamp does not ship: `components.unshipped`.
4. The default target: `boilerplate.entrypoint-default`.
5. The class: remove the unshipped interfaces from the base list.
6. The usings, then the build project. A `boilerplate.outside-file` marker there is for a C# file that is somewhere else, through a link: the rewriter did not touch it, and other projects may use it. Convert it where it is only if they don't; otherwise put a copy in the build directory in place of the link.

For each step:

1. Find the rule id in the mapping reference and do what its row and the marker say.
2. Delete the marker once what it flags is settled. A marker that only asks you to confirm something is settled when you have checked it.
3. Compile. This rewrites `tamp-migration.md` and `.json`: commit `build/` only, and `git restore` those two. Errors should fall and unflagged errors must stay at 0. If a new unflagged error appears, fix it before you go on. A marker accounts for what it is about, not for everything in its statement: a wrong argument in a marked `Log.Information(...)` is unflagged.
4. Commit, with the rule id and the decision in the message.

The graph cannot be checked in this phase: Tamp has no graph to show until the build compiles. From the first compile without errors on, verify starts the build too. That runs the build class's constructor and field initializers, and no target.

### Components: restate the whole behaviour

Implementing `CommandPlan ICompile.CompilePlan()` (or `RestorePlan`, `TestPlan`, `PackPlan`) replaces the plan completely. Three sources go into it:

- what the marker says Tamp's `IDotNet*` plan sets;
- what the build's settings hook set;
- what NUKE's component set by itself. This is in NUKE's command line from phase 1, or in `https://github.com/nuke-build/nuke/blob/<nuke-version>/source/Nuke.Components/<Interface>.cs`.

The third is easy to miss. Read what `components.unshipped` says on the class: some of those interfaces have no target, only an effect on other targets. `IHazGitRepository` made NUKE pass `RepositoryUrl` to build and pack. Removing the interface without restating that changes the package and nothing else reports it. (NUKE passes the `https` form of the URL; Tamp's `GitRepository.RemoteUrl` is the remote as configured, which can be an ssh URL.)

If a setting has no setter in Tamp, pass the MSBuild property with `.SetProperty("Name", "value")`. Restore has no `SetProperty`.

### Traps that compile

The first two can be in code with no marker. The rewriter marks the second for a Tamp older than 1.22.0 (from then on it is no trap), and the first where the call itself shows a path outside the root; versions up to 1.21.2 marked neither, and no version reads an `#if` branch that isn't active (later versions print a warning and add a line to the report for one that names something of NUKE's). Search for them in every build. The rest carry a marker, or are mistakes made while resolving one.

| You see | What happens | Write |
|---|---|---|
| `.Produces(ArtifactsDirectory / "*.nupkg")` | up to Tamp.Core 1.21.2 an absolute path matches nothing: the target records no outputs. Later versions accept one under the root, and warn about one outside it | nothing on a later version; before that, a glob relative to the root: `.Produces("artifacts/*.nupkg")` |
| a command and code chained: `.Executes(() => DotNet.Pack(…)).Executes(() => { … })` | up to Tamp.Core 1.21.2 all code bodies of a target run **before** any returned plan, whatever order they are written in (marked `target_dsl.executes-order` with a `--tamp-version` below 1.22.0). Later versions run them as written, as NUKE does | nothing on a later version; before that, one body: `.Executes(() => { ProcessRunner.Run(DotNet.Pack(…)); … })`. Do this only where the order matters: `--dry-run` can no longer show the command |
| `DotNet.Build(…);` as a statement in a body | the command never runs (TAMP001) | return the plan, or `ProcessRunner.Run(…)` |
| `[NuGetPackage("X")]` for a NUKE `PackageDownload` | works only if `X` is a .NET tool package; `ReportGenerator` is not, `dotnet-reportgenerator-globaltool` is | the tool package, with `ExecutableName` if the command has another name (the build project's marker names it where it is known) |
| `.DependsOn(((ICompile)this).Compile)`, `.DependsOn(From<IPack>().Pack)`, or a local holding a target (also `Before`, `After`, `Triggers`, `TriggeredBy`) | every run stops at start-up: "expects a simple target reference". The rewriter converts or marks these; don't write new ones | `.DependsOn(nameof(ICompile.Compile))` |
| `[Secret]` for a NUKE secret parameter | it is read from the environment only, never from the command line; `NuGetApiKey` becomes `NU_GET_API_KEY` | `[Secret(EnvironmentVariable = "NUGET_API_KEY")]`, and change how CI passes it |
| `[Parameter]` with a name like `NuGetSource` | the option becomes `--nu-get-source`, the variable `NU_GET_SOURCE` | `[Parameter(Name = "nuget-source", EnvironmentVariable = "NUGET_SOURCE")]` |

## Phase 3: run it

1. Build the project and read the `TAMP…` warnings. `--verify` counts errors only.
2. `--list-tree`. It works if verify is `clean`. If verify says `does-not-start` with "expects a simple target reference", the message names the target and what to write.
3. Compare with the NUKE list from phase 1: every target, every dependency. Use `--list --format=json` for `Before`, `After` and `Triggers`.
4. Run the safe targets in dependency order and compare each command line with NUKE's (`--events build.ndjson` records them as `tool.invoked`). Every difference is either fixed or written down.
5. Check that what a target `Produces` shows up in `outputs` of its `target.finished` event.
6. Do **not** run targets that publish, deploy, sign with a real key or delete. Look at them with `--dry-run`, or read the body where it prints nothing. A NuGet push can be tested against an empty local folder as the source, with a made-up key.

Tamp writes `.tamp/` when it runs. Add it to `.gitignore`. If `boilerplate.root-directory` asks for a `.tamp` folder that marks the root, commit a file in it all the same: `git add -f .tamp/.gitkeep`. If `tamp.sh` mentions `.tamp-tools-restored` (1.21.2 and earlier), add `.config/.tamp-tools-restored` too.

### Reading parity

`migration_status` parity is evidence, not the goal, and `match` is not proof: it says that no difference was found and nothing unrecognised was met. NUKE's own list from phase 1 is the ground truth. `verify.freshness: current` says only that the inputs the tool records are unchanged, so run `compile_diagnostics` once more before you call the migration done. **For a build that uses components, a finished migration can report `different`**: component targets were never in NUKE's recorded graph, so `Restore`, `Compile` and `Test` are listed as `extra-in-tamp`, an edge that came from `.Inherit<T>()` is listed as extra, and so is the `Default` target the entry-point marker told you to add. `match-with-gaps` is not proof either: no difference was found, but something in the NUKE build was not recognised (a component, an extension method, any `#if`), and a target or edge that was lost there would not show. Read `caveats`, and settle each difference against NUKE's own list. Never remove a target or an edge just to make parity say `match`. Without the MCP tools, compare the two lists by hand.

On a finished build, `tamp migrate nuke --dry-run --verify` says that 0 files would change and lists no markers. It warns while NUKE's own scripts are still there. A file that would change, or a marker, is something of NUKE's you have not settled.

## Done when

- no marker is left, in the `.csproj` either;
- verify is `clean`, with no `start.notChecked` that you have not looked into: the build compiles and starts;
- every NUKE target exists with the same dependencies and order, and you can explain each extra one;
- the safe targets ran, and their commands match NUKE's or the difference is written down;
- your report lists the behaviour that changed, the targets you did not run, and what CI still needs.

## Stop and ask a human

Leave the marker in place, say what is missing, and carry on with the others.

- **A tool family with no Tamp wrapper** (mapping reference §8.1). Calling it through a `Tool` field or dropping it is the owner's decision. If the build had it switched off (`ReportToCodecov => false`), drop it and say so.
- **CI.** Generation attributes (`[GitHubActions]` and similar) and any workflow that calls NUKE's scripts. Propose the edit: the script name, the .NET 10 SDK, and secrets as environment variables.
- **`[Partition]`, if the build really is partitioned**: a `[Partition]` attribute, or `--partition` in CI. If neither exists, NUKE ran one partition with everything in it, and `Partition.GetCurrent(x)` is just `x`.
- **A release path you cannot reproduce exactly**: signing, versioning, what is pushed and where.
- **Deleting NUKE's leftovers** (`build.sh`, `build.cmd`, `build.ps1`, `.nuke/`). They are in the report (on a finished build, in a warning), not in a marker in the source. CI may still call them. `.nuke/parameters.json` and the files of its profiles can hold values that Tamp doesn't read: move those first (`injection.parameters-file`, `boilerplate.parameters-file`).

For other behaviour with no exact equivalent, choose the closest, say so in a comment at the code, and put it in your report. Two that come up often: Tamp does not expose which targets were invoked, so work that was conditional on `InvokedTargets` becomes unconditional or a parameter (prefer unconditional when it is cheap and harmless, so that the old command still gives the old result); and Tamp checks `Requires` when it reaches the target, where NUKE checks before anything runs.

## Never

- Never delete a marker without settling what it flags.
- Never make an error go away by deleting the call. A setting may be dropped only when you can show it had no effect in NUKE; say why in the commit.
- Never leave a placeholder that compiles (an empty target, a stub, a `#pragma`) where the original did something.
- Never run `tamp migrate nuke` **without `--dry-run`** once you have started. A second rewrite leaves alone what you have settled, but in a half-finished build it still rewrites the rest, and can remove usings from under their markers.
- Never publish, push or deploy to a real destination to test the build.
