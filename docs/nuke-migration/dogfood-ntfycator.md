---
title: "Dogfood: migrating NtfyCator's Nuke.Components build"
description: ADR 0021 delivery step 6, second run. A NUKE build made of components, taken from the rewriter's output to green by following the agent playbook, and whether the components mapping can lose the preview label.
---

# Dogfood: migrating NtfyCator's Nuke.Components build

The [NSwag dogfood](dogfood-nswag.md) measured the rewriter on a build that writes its targets out. This one ([#201](https://github.com/tamp-build/tamp/issues/201)) differs in two ways: the build is made of `Nuke.Components`, and it was **finished**, by following a draft of the [agent playbook](agent-playbook.md) until the build ran.

**Verdict: the components mapping should keep the preview label for now.** The build reached green and nothing the compiler rejects is unmarked any more. But the rewriter can still report a clean result for a build that cannot start. [Reasons and conditions](#verdict) are at the end.

> **Update, 1.22.0:** the conditions were met and the label is off. See the note under [Verdict](#verdict).

**Build:** [chA0s-Chris/NtfyCator](https://github.com/chA0s-Chris/NtfyCator) at `2daf376` (MIT), NUKE 9.0.4, one C# file of 142 lines. The class lists eight components: `IHazArtifacts`, `IHazSolution`, `IHazGitRepository`, `ICompile`, `ITest`, `IPack`, `IPublish` and `IReportCoverage`. It sets five settings hooks, overrides three component targets in three different ways, and calls DotNet and ReportGenerator tasks directly.

**Tool:** `Tamp.Migrate` and the Tamp packages built from `main` at `84c974e`, on Windows with the .NET 11 SDK. Nothing was pushed to the project or published.

```sh
git clone https://github.com/chA0s-Chris/NtfyCator.git && cd NtfyCator
git switch -c tamp 2daf376
tamp migrate nuke --verify
```

## The rewriter, over time

| | 1.21.2, as cloned | 1.21.2, usings moved¹ | after #221 and #223 | `main` `84c974e` |
|---|---|---|---|---|
| Sites: applied / assisted / manual / unmapped | 21 / 6 / 24 / 0 | 25 / 7 / 34 / 3 | 25 / 13 / 38 / 3 | 26 / 14 / 47 / 3 |
| Markers in `Build.cs` | 18 | 32 | 40 | 50 |
| Compiler errors | 59 | 48 | 42 | 38 |
| Under a marker | 26 | 31 | 37 | 37 |
| At a flagged declaration | 0 | 0 | 1 | 1 |
| **Unflagged** | **33** | **17** | **4** | **0** |

¹ The build declares its usings inside a file-scoped namespace, which 1.21.2 did not read. In this column the `namespace` line was moved below them, so that the components mapping could be measured at all.

How each column was obtained: the site counts of the 1.21.2 columns come from the reports 1.21.2 wrote (built from `2515e83`). `--verify` did not exist then, so their error counts are today's `--dry-run --verify` run on that output. A hand count at the time found the same totals and 32 and 16 unflagged; it tied `using Serilog;` to a marker that 1.21.2 kept in the report only. The third column is the tool built from `3c76c29`, the fourth from `84c974e`, both with `--verify` on a fresh clone.

As with NSwag, the total falls slowly and the unflagged count is the one that matters.

### What changed in the tool

| Found | Changed in |
|---|---|
| usings inside a namespace were not read ([#211](https://github.com/tamp-build/tamp/issues/211)) | [#221](https://github.com/tamp-build/tamp/pull/221) |
| NUKE's `ICompile` / `ITest` / `IPack` / `IRestore` were mapped to Tamp's bodiless interfaces ([#212](https://github.com/tamp-build/tamp/issues/212)); settings hooks and other missing members were not marked ([#213](https://github.com/tamp-build/tamp/issues/213)); defaulted `IHaz*` members were neither supplied nor marked ([#214](https://github.com/tamp-build/tamp/issues/214)) | [#223](https://github.com/tamp-build/tamp/pull/223) |
| `Before<IRestore>()` counted as applied ([#215](https://github.com/tamp-build/tamp/issues/215)); `INukeBuild` had no rule ([#216](https://github.com/tamp-build/tamp/issues/216)); seven constructs passed in silence ([#217](https://github.com/tamp-build/tamp/issues/217)); `Main` was left alone when the default target is a component's ([#218](https://github.com/tamp-build/tamp/issues/218)) | [#224](https://github.com/tamp-build/tamp/pull/224) |

### A second components build

[kthompson/glob](https://github.com/kthompson/glob) at `719a859` (NUKE 8.1.4, 13 components) was rewritten and verified with the same tool but not finished: 25 / 18 / 47 / 3 sites, 61 errors, 55 under a marker, **6 unflagged**. (With 1.21.2 a hand count found 74 and 16.) Three are the `[CI] readonly GitHubActions` field, two are NUKE's `ForEach` collection extension, one is `GitHubActions.RepositoryOwner`. None is about components, but zero on NtfyCator is not zero everywhere. All six have a marker since [#235](https://github.com/tamp-build/tamp/issues/235): 24 / 18 / 52 / 3 sites, 61 errors, 61 under a marker, 0 unflagged.

## From markers to green

Eighteen steps, one commit each, `--dry-run --verify` after each. Unflagged stayed at 0 throughout.

| After step | Errors | Markers in `Build.cs` |
|---|---|---|
| rewriter output | 38 | 50 |
| 1–2: supplied `IHaz*` members | 38 | 47 |
| 3–4: `CompileSettings`, `PublishSettings` | 36 | 43 |
| 5: `PackSettings` and `Pack` | 32 | 35 |
| 6: `TestSettings`, `TestProjects` | 28 | 27 |
| 7: `Publish` | 21 | 21 |
| 8: `ReportCoverage` | 11 | 10 |
| 9–10: default target, `Clean` | 8 | 6 |
| 11: unshipped components removed from the class | 5 | 5 |
| 12: NUKE and Serilog usings | **0** | 1 |
| 13–18: running it | 0 | **0** |

The build file grew from 142 to 166 lines. Compile, Test and Pack are restated in full, because Tamp's components have no settings hooks ([#219](https://github.com/tamp-build/tamp/issues/219)). `Publish` and `ReportCoverage` are written by hand, because those components are not shipped ([#220](https://github.com/tamp-build/tamp/issues/220)).

### What only running it showed

At step 12 the build compiled with no errors and one marker. It did not work. Each of these had passed `--verify`:

| Step | What happened | Marked? |
|---|---|---|
| 13 | `.DependsOn(((ITest)this).Test)` stopped every run at start-up, `--list` included. Tamp accepts only a plain name there | written by hand in this build; **no** when the original NUKE code has it, see below |
| 14 | `[NuGetPackage("ReportGenerator")]` failed: that package is not a .NET tool. `dotnet-reportgenerator-globaltool` is | the marker gives the wrong advice |
| 15 | The step that zips the coverage report ran before ReportGenerator. Tamp runs all of a target's code bodies before any plan its bodies return | **no** |
| 16 | `Produces(<absolute path>)` recorded no outputs, although the file was there | **no** |
| 18 | `--nuget-api-key`, which the release workflow passes, was rejected. The secret's environment variable had become `NU_GET_API_KEY` | **no** |

Steps 13, 15 and 16 were then reproduced on a minimal NUKE build. The rewriter kept all three shapes as *applied*, with no marker. `--verify` reported no compiler errors and exited 0, and `--list` threw. None of the five has an issue yet.

### Compared with NUKE

The original build was run at the same commit, beside the migrated one.

| | NUKE | Tamp |
|---|---|---|
| Targets | 7 | the same 7, plus a `Default` that the entry-point marker asks for |
| Dependencies and order | | the same |
| `ReportCoverage` (restore, compile, test, report) | 109 tests passed on net8.0 and on net9.0, 84.2 % line coverage | the same |
| `Pack`, with a throwaway signing key | 1 package, 256,802 bytes | 1 package, 256,813 bytes |

Differences that remain:

- Test always collects coverage. NUKE did so only when `ReportCoverage` was invoked, and Tamp does not expose the invoked targets.
- Test adds `--blame-crash`, a default of Tamp's `IDotNetTest`.
- `Publish` without a key fails after packing. NUKE checks requirements before it runs anything.

**Not done or not checked:** `Publish` was run only against an empty local folder with a made-up key. `Clean` was only viewed with `--plan`. Nothing was run on Linux. The two GitHub workflows still call `build.sh`, install .NET 9 only and pass the API key as an argument, so the project's CI would need editing before it could use this build.

## Where the playbook was wrong

The first draft was written before the build was touched. Its rule was: take one marker at a time from the top of the file, compile, compare the graph, repeat; done when there are no markers, the build compiles and the graph matches.

- **"From the top down" is backwards.** The first markers in the file are on usings and on the class, and they can only be resolved last. The unit of work is a target with all of its markers.
- **"Compare the graph each time" is impossible** until the build compiles, which was step 12 of 18.
- **"Compiles, no markers, graph matches" is not done.** Five defects came after it. The playbook now has a phase for running the build and comparing commands with NUKE's, which means recording NUKE's targets and commands first.
- **"The graph matches" cannot be met literally.** The entry-point marker asks for an extra target. With the parity check proposed in [#265](https://github.com/tamp-build/tamp/pull/265) (tried at `440fb0e`), this finished build reports `different`: NUKE's recorded graph has 4 targets because it cannot see what components bring in, against 8 in Tamp. The caveats in the result say so.
- **"Stop at `[Partition]`" was too broad.** `Partition.GetCurrent` does nothing unless the build is partitioned, and this one is not.
- **It said nothing about** settings that a dropped component made by itself (`IHazGitRepository` passed `RepositoryUrl` to build and pack), parameter and secret names, CI files, or running the rewriter a second time. A second rewrite of the finished build put three markers back on finished code.

### Trying the corrected playbook

The corrected playbook was then given to a second agent, with a fresh copy of the rewriter's output, the mapping reference and the command-line tools, and without the first solution. It reached the same result: no markers, no errors, the same targets, 109 tests on each framework, 84.2 % coverage, one package. It took ten edit-and-verify steps instead of eighteen, and nothing failed at run time after the first clean compile. The author of the corrections had already finished this same build, so this shows that the page can be followed, not that it covers other builds.

It also found mistakes, which are corrected in the published page:

- The page said `--plan` shows what a target would do. It lists targets and edges; `--dry-run` shows the commands, and only those of plans a body returns.
- It asked for too little from NUKE: the coverage and pack commands, the extra arguments components add on a CI server, and the parameters components bring.
- It did not say that each verify overwrites the tracked report, that Tamp's `RemoteUrl` is not always the `https` URL NUKE passes, or that a finished build still lists markers in the report of a dry run.
- The mapping reference's `ReportGenerator.Run(s => …)` lacked the `Tool` argument the wrapper needs. The table is corrected; the marker text in `mapping.yaml` still has the old form.

## Verdict

**Can the components mapping lose the preview label? Not yet.**

> **Since 1.22.0 it has.** The four conditions below are met: #279 (the component's target is converted or marked), #280 (chained `Executes` run in the order written from 1.22.0, and `Produces` takes an absolute path under the root), #281 (`--verify` starts the build) and #282 (the advice in the markers). What follows is the verdict as it was written.

What is good enough:

- Everything in this build that the compiler rejects is marked: from 33 unflagged errors to 0.
- The markers, the mapping reference and the playbook were enough to reach a build with the same targets, tests, coverage and package.

What is not:

1. **A clean `--verify` can mean a build that cannot start.** `.DependsOn(((ICompile)this).Compile)` and `.DependsOn(From<ICompile>().Compile)` are ordinary ways to name a component's target in NUKE. They are recorded as applied and break every run. This is the opposite of "flagged, never guessed", and it is specific to components builds.
2. **Two more conversions change behaviour without a marker**: the order of chained `Executes`, and `Produces` with an absolute path. (Neither does from 1.22.0 on: Tamp runs the bodies as written and accepts such a path, [#280](https://github.com/tamp-build/tamp/issues/280).)
3. **Some advice is wrong or missing**: which package a `PackageDownload` becomes, the `ReportGenerator.Run` call, and that parameter and secret names change.

Conditions for dropping the label:

- Item 1 is converted to `nameof(...)` or marked.
- Both cases of item 2 are converted, marked, or made to work in Tamp.Core.
- The check starts the build (`--list` is enough), so that "clean" includes "it starts". ([#281](https://github.com/tamp-build/tamp/issues/281). Done after this was written: with the call of step 13 put back in the finished build, `--verify` now exits 7 with the exception.)
- The advice in item 3 is corrected in the markers and the mapping reference.

[#219](https://github.com/tamp-build/tamp/issues/219) and [#220](https://github.com/tamp-build/tamp/issues/220) are not conditions. They decide how much a person or an agent has to write, and in this build that was most of the work: three plans restated and two targets written out. The gap is marked, so it is a cost and not a trap. If the label comes off without them, the documentation should say that a build which customises its components has them restated by hand.

These are two builds of about 140 lines, one finished and one only rewritten. They show that the approach works. They do not show how often it does.
