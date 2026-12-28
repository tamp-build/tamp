---
title: "Dogfood: migrating NSwag's NUKE build"
description: ADR 0021 Phase 2 step 6. What `tamp migrate nuke` did to a real public NUKE build, what it got wrong, and what changed as a result.
---

# Dogfood: migrating NSwag's NUKE build

[ADR 0021](../adr/0021-nuke-to-tamp-migration.md)'s last delivery step is to migrate a real public NUKE build and write it up. This is the first run. It was done before `Tamp.Migrate` was made packable, and it shaped that release.

**Build:** [RicoSuter/NSwag](https://github.com/RicoSuter/NSwag) at `63daf8f`, `build/` only. It is NUKE 10.1 with five C# files: `Build.cs`, `Build.Pack.cs`, `Build.Publish.cs`, `Build.CI.GitHubActions.cs` (a custom CI-generation attribute) and the `nuke :setup` template `Configuration.cs`. It uses DotNet, Npm, NuGet, Chocolatey, GitVersion-style versioning, `[GitRepository]`, `[Secret]`, Serilog and the MSBuild locator.

**Method:**
1. `tamp-migrate nuke` on a clean checkout.
2. Compile the migrated `build/*.cs` in-process with Roslyn against the in-tree Tamp.Core, Tamp.NetCli.V10 and Tamp.Components. Nothing from NSwag's build ran.
3. Count the compiler errors, and separate the ones inside a statement or member that carries a `TAMP-MIGRATE` marker from the ones that don't.

An error under a marker is the tool working as designed: it flagged the site and left it for a person or the agent path. An **unflagged** error is a silent failure, where the tool produced broken code without saying so. That's the number that matters, because "flagged, never guessed" is the contract.

## Results

| | First run | After the fixes below |
|---|---|---|
| Sites: applied / assisted / manual / unmapped | 72 / 22 / 12 / 19 | 74 / 25 / 36 / 19 |
| Compiler errors | 124 | 118 |
| Errors under a marker | 62 | 63 |
| **Unflagged** | 62 | 55 |
| Unflagged outside `Build.CI.GitHubActions.cs` | **17** | **10** |

Raw error counts barely move, and that's expected. A marker flags code; it doesn't make it compile. The 16 fully qualified `Serilog.Log.*` calls, for example, went from unflagged to flagged and still don't compile.

`Build.CI.GitHubActions.cs` (45 unflagged errors) is NUKE CI generation, a subclass of NUKE's `GitHubActionsAttribute`. Tamp doesn't generate CI. The `boilerplate.ci-generation` marker on the `[CustomGitHubActions]` usage and the report both say to delete the file. A whole-file rule would flag every line in it, but that's one decision rather than 45, so it's left to the report.

Each of the 10 remaining unflagged errors depends on something flagged at its **declaration**:

| Errors | Cause | Where it's flagged |
|---|---|---|
| 6 | `Microsoft.Build` (`MSBuildLocator`, `ProjectCollection`) came in transitively through Nuke.Common | the rewritten `_build.csproj` (`boilerplate.build-project`) |
| 1 | `GitRepository.Tags` | the `[GitRepository]` field (`injection.git-repository`) |
| 1 | `RootDirectory / Configuration`: Tamp's `Configuration` is an enum | the `Configuration` member (`boilerplate.configuration-class`) |
| 1 | a `Secret` passed where a `string` is expected | the `[Secret]` field (`injection.secret`) |
| 1 | NUKE's `ForEach` collection extension | the kept `using Nuke.Common.Utilities.Collections` |

## The same count from `--verify`

The method above was done by hand. `tamp migrate nuke --verify` ([#198](https://github.com/tamp-build/tamp/issues/198)) now does it: it runs `dotnet build` on the migrated build project, collects the errors of every compiler stage, and ties each one to the marker that accounts for it.

```sh
git clone --filter=blob:none --no-checkout https://github.com/RicoSuter/NSwag.git && cd NSwag
git checkout 63daf8fcc3a25151b62eb4b326a1e8ea048a0d41
tamp migrate nuke --verify          # exit code 4: unflagged errors remain
```

| | By hand (above) | `--verify` |
|---|---|---|
| Sites: applied / assisted / manual / unmapped | 74 / 25 / 36 / 19 | 74 / 25 / 36 / 19 |
| Compiler errors | 118 | 118 |
| Errors under a marker | 63 | **59** |
| Not under a marker | 55 | 59 |
| of those, flagged at a declaration | 10, by reading each one | **7** |
| of those, **unflagged** | 45 (all in `Build.CI.GitHubActions.cs`) | **52** (45 there, 7 elsewhere) |

| File | Errors | Under a marker | At a flagged declaration | Unflagged |
|---|---|---|---|---|
| `build/Build.CI.GitHubActions.cs` | 48 | 3 | 0 | 45 |
| `build/Build.Pack.cs` | 13 | 9 | 2 | 2 |
| `build/Build.Publish.cs` | 22 | 19 | 1 | 2 |
| `build/Build.cs` | 35 | 28 | 4 | 3 |
| **Total** | **118** | **59** | **7** | **52** |

The total matches. The split differs by seven errors, all of which the hand count called flagged and `--verify` does not, and the difference is the point of the tool.

**Four that the hand count put under a marker.** The hand count asked whether an error sat anywhere inside a member that carries a marker. `Pack` and `Publish` are targets with a marker above them for one call in their fluent chain (`target_dsl.only-when`, `target_dsl.requires`), and that test let those markers take every error in the body of `Executes` with them. `--verify` gives such a marker the call it is about and nothing else (since [#364](https://github.com/tamp-build/tamp/issues/364) not what the call is given, either), so these four are on the list:

| Error | Where | Why nothing flags it |
|---|---|---|
| `NuGetPack` does not exist | `Build.Pack.cs:102` | a NUKE tool call with no mapping; only its `using static` is marked |
| `ChocolateyPush` does not exist | `Build.Publish.cs:51` | the same |
| `OutputType` has no `Std` | `Build.Publish.cs:72` | NUKE's `OutputType`; Tamp has a type of the same name |
| `ProjectOptions` could not be found | `Build.Pack.cs:52` | a `Microsoft.Build` type; see the next paragraph |

The first three are code the migration left broken without saying so at the site, which is what the metric exists to find. A marker on the target above them had been hiding them.

**Three of the ten "flagged at a declaration".** `--verify` ties seven of the ten to a marker: the four `using Microsoft.Build.*` directives go to the `boilerplate.build-project` marker, which the migrator now writes into `_build.csproj` as an XML comment so it is there to point at; `GitRepository.Tags`, `RootDirectory / Configuration` and the `Secret` used as a `string` go to the markers on the members they start from. The other three it reports as unflagged: `MSBuildLocator`, `ProjectCollection` and `ForEach`. The table above put them under "the csproj marker" and "the kept `using Nuke.Common.Utilities.Collections`", and a person reading the file would agree. But nothing in the source says which namespace a name that cannot be found used to come from, and the same inference would hide a real mapping gap (a NUKE extension method whose namespace was mapped and dropped looks exactly the same). `--verify` does not guess, so these stay on the list until the marker rules cover them or a person resolves them. `ProjectOptions` above is the same case. (`ForEach` has a rule since [#235](https://github.com/tamp-build/tamp/issues/235), which leaves 51 unflagged, 6 of them outside `Build.CI.GitHubActions.cs`.)

**After [#229](https://github.com/tamp-build/tamp/issues/229) and [#311](https://github.com/tamp-build/tamp/issues/311)**, which mark a NUKE name with no mapping where it is used, the same commit gives:

| | Before | After |
|---|---|---|
| Sites: applied / assisted / manual / unmapped | 74 / 27 / 46 / 17 | 74 / 27 / 48 / 35 |
| Compiler errors | 116 | 116 |
| Errors under a marker | 59 | 85 |
| At a flagged declaration | 6 | 9 |
| **Unflagged** | **51** | **22** |

("Before" is the last version without it; it differs from the table above by what other changes did since.) The four errors listed above are all accounted for: `NuGetPack`, `ChocolateyPush` and `OutputType.Std` have a marker at the line, and `ProjectOptions`, like `MSBuildLocator` and `ProjectCollection`, goes to the build project's marker, because the file imports `Microsoft.Build.*` and that package came with NUKE's. The 22 that are left are all in `Build.CI.GitHubActions.cs`. 17 are the uses of the build's own `[CustomGitHubActions]` and the properties they set. Five are in the class itself, which is marked now because it derives from NUKE's `GitHubActionsAttribute`: the call of the base constructor, the inherited `PublishArtifacts`, and the build's own step classes where NUKE's base type is gone. A marker accounts for the names it lists and for nothing that follows from them.

**After [#352](https://github.com/tamp-build/tamp/issues/352)**, which marks the build's own classes that extend NUKE's CI generation, and their uses, the same commit has no unflagged error: of 116, 107 are under a marker and 9 at a flagged declaration. The 22 are all in the first group. The file still doesn't compile, and still has to be deleted by hand once what its `GetJobs` changed is in the workflow files.

Two more things the tool's count makes visible:

- **A plain `dotnet build` of the migrated build shows 65 errors, not 118.** The compiler stops at declaration errors and never binds the method bodies. `--verify` counts every stage; the hand count did too, because it called Roslyn directly.
- **The 45 in `Build.CI.GitHubActions.cs` were unflagged at the site** (none is now, see above). The file had three markers, all on its `Nuke.*` usings. `boilerplate.ci-generation` matches NUKE's own `[GitHubActions]`, not this build's `[CustomGitHubActions]` subclass, so the sentence above about a marker on that usage described the intent, not what the tool emitted then. `boilerplate.own-ci-generator` is there now. The report still says to delete the file.

## What the run changed

The run found real gaps. Each fix below has tests (`tests/Tamp.Migrate.Tests`).

- **The `nuke :setup` `Configuration : Enumeration` class.** Every template build has it. Left as it was, it doesn't compile, and because it's declared in the build it hides Tamp's own `Configuration`. The new rule `boilerplate.configuration-class` (assisted) removes the Debug/Release template and deletes the file if that empties it. It then marks each `Configuration`-typed member, because Tamp's is an enum: write `.ToString()` where it was used as a string. A `Configuration` with other values, or any other `Enumeration`, is marked and kept.
- **Fully qualified `Serilog.Log.Information(..)`.** It accounted for 16 silent errors. A rule's receiver now matches on its last name.
- **NUKE settings types used directly.** In `DotNetBuildSettings BuildDefaults(DotNetBuildSettings s)`, the same class name exists in Tamp, so after the usings change it silently named Tamp's type, whose setters differ. These are now marked. The settings type names are derived from each tool family's verbs in `mapping.yaml`.
- **`Configure<T>` settings delegates** (`boilerplate.configure-delegate`) and **NUKE lifecycle hooks** such as `OnBuildInitialized` (`boilerplate.lifecycle-hooks`) are marked. Tamp has neither.
- **`Solution.AllProjects` → `Solution.Projects`** (auto). This needed a new `member` match kind, because member names were invisible to the existing kinds.
- **The `[GitRepository]` row was wrong.** It said Tamp has no injected `GitRepository`, but Tamp does: its own build uses one. It's now `assisted`: kept, with a marker listing the NUKE members that aren't there.
- **A rule bug:** an `assisted` rule that keeps an attribute as written recorded "applied" and left no marker. It now leaves one.
- **The build project** marker now warns that packages NUKE brought in transitively are gone.

## Not NUKE: Quartz.NET

[quartznet/quartznet](https://github.com/quartznet/quartznet) looked like a second candidate, but its build uses **Fallout**, a NUKE fork with its own `Fallout.*` namespaces. Nothing in it is recognised, and that's correct for a NUKE 8+ tool. The tool now warns when it finds no `NukeBuild` class and no `Nuke.*` usings, instead of reporting a near-empty run without comment.

## Verdict

The tool is good enough for a **preview**. On a real, non-trivial build it applied 74 mappings. By the hand count, everything it couldn't convert was flagged either at the site or at the declaration the site depends on; `--verify`, which is stricter about what a marker covers, found seven errors outside the CI-generation file that nothing flagged (listed above; all seven are flagged since #229). What's left is the long tail ADR 0021 assigns to the agent path: unconverted tool calls, unmapped NUKE APIs, CI generation. Before the tool loses the preview label:
- The `compile_diagnostics` / `migration_status` MCP tools and the agent playbook (delivery step 5), so that tail has a loop.
- A second dogfood build that uses `Nuke.Components`.

The third item this list had, a `--verify` option that runs this compile check and adds unflagged errors to the report, has shipped ([#198](https://github.com/tamp-build/tamp/issues/198)); see "The same count from `--verify`" above.
