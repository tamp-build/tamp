---
title: NUKE → Tamp mapping reference
description: Canonical API mapping for migrating a NUKE build to Tamp. Consumed by humans, the `tamp migrate nuke` tool, and agent-guided migration.
---

# NUKE → Tamp mapping reference

The single source of truth for converting a NUKE `Build.cs` to Tamp ([ADR 0021](../adr/0021-nuke-to-tamp-migration.md)). It is **assisted, not automatic** — coverage is bounded by this table and by tool parity.

**Confidence tiers** (per row):

- **`auto`** — deterministic 1:1; a rewriter can apply it mechanically.
- **`assisted`** — mostly mechanical but needs light judgment (a renamed-with-different-semantics method, an optional arg).
- **`manual`** — no clean mapping; must be hand-resolved. The tool flags these with `// TAMP-MIGRATE:` and the agent/human resolves them.

> Scope: **NUKE 8+**. Every row here has a rule in [`mapping.yaml`](mapping.yaml) (schema 0.2), with a stable id that `tamp migrate nuke` reports and cites in its `// TAMP-MIGRATE(<id>):` markers. The Tamp side of every row backed by an in-tree package (Tamp.Core, Tamp.NetCli, Tamp.Components) is checked against the real API by `tests/Tamp.Migrate.Tests`; satellite wrappers' verbs are checked against their source by hand.

> **Not covered: code that isn't active.** The rewriter reads the code outside `#if` and in the branch that is compiled with `DEBUG` and `TRACE` defined, as `dotnet run` compiles a build project, and what the file itself `#define`s. Symbols from `<DefineConstants>` are not read. A construct in another branch is neither converted nor marked. The run prints a warning with the file and line of each such branch that names something of NUKE's, and lists it in the report (`boilerplate.inactive-code`); migrate it by hand.

To finish a build after the rewriter has run, follow the [agent playbook](agent-playbook.md).

---

## 1. Boilerplate & entrypoint

| NUKE | Tamp | Tier | Notes |
|------|------|------|-------|
| `class Build : NukeBuild` | `class Build : TampBuild` | auto | |
| `where T : NukeBuild`, `typeof(NukeBuild)`, `NukeBuild` as the type of a parameter, a field or a cast | the same with `TampBuild` | auto | `boilerplate.build-type`: anywhere but in a base list. Not if the build declares a `NukeBuild` itself. |
| `public static int Main() => Execute<Build>(x => x.Default);` | `public static int Main(string[] args) => Execute<Build>(args);` | auto | NUKE picks the default target via the `Execute` arg; Tamp designates it with `.Default()` on the target (see §4). It goes on the declaration that the build class runs: the `override` or `new` one, not the one it hides. A declaration that isn't `_ => _...` (a block body, a getter) is left, and `Main` gets the marker. `Main` is rewritten whether or not that target can be found: when it is inherited from a component (`x => ((ICompile)x).Compile`), or NUKE named several, one marker says where `.Default()` still has to go. What else `Main` does stays, and a `string[]` parameter it already has is used under its own name. An `Execute` call that can't be given the command line (outside `Main`, in a static local function, with `args` already taken) is marked instead, and so is one in a `Main` that changes its `args` or passes them to something that can: NUKE ignores the parameter and reads the command line of the process. Only an `Execute<T>` that is unqualified, or on `NukeBuild` or a build class, for a build class `T` is NUKE's; any other is left alone. An `Execute<T>` that the build declares itself takes the calls it has the parameters for, and those are left alone; a call that it only may take is marked. |
| `using Nuke.Common;` / `Nuke.Common.*` | `using Tamp;` (+ per-tool `using Tamp.NetCli.V10;` etc.) | assisted | Drop `Nuke.Common.*`; add the Tamp namespaces for the wrappers actually used. `Nuke.Common.Git` maps to `Tamp` (`GitRepository` lives there). A `global using` is replaced by a `global using`, and `<Using Include="Nuke.Common" />` in the build project, or in a `Directory.Build` file in the build directory, by an item. So is one in a file that these import by a path that can be read off it (a literal, `$(MSBuildThisFileDirectory)`, `$(MSBuildProjectDirectory)`); any other import is reported. A `Directory.Build` or imported file above that can serve other projects and is not changed: the build project gets a `<Using Remove>` for what it inherits, under a marker. The same goes for one that is in the build directory only through a link. Only namespaces NUKE has are touched (`nuke_namespaces` in the mapping), so `Nuke.MyCompany` stays. An alias of a mapped namespace keeps its name (`using NC = Tamp;`). A name written in full (`Nuke.Common.IO.AbsolutePath`) gets Tamp's namespace where Tamp has that type, and a marker where it doesn't. The marker says what the name is in Tamp when the mapping has it. `Nuke.Common.NukeBuild.RootDirectory` becomes `TampBuild.RootDirectory`, and a call of a tool class in full (`Nuke.Common.Tools.DotNet.DotNetTasks.DotNetBuild(...)`) is converted like a short one in a file that imports the class or its namespace. |
| `using static Nuke.Common.NukeBuild;` | `TampBuild.RootDirectory` … at each use outside the build class | auto | The import is dropped. `IsLocalBuild` and `IsServerBuild` are protected in Tamp, so outside the build class they are written out with `HostProfileBuilder`. |
| `<Using Include="Serilog" />` | — | manual | `boilerplate.usings`: removed under a comment, because Serilog came with NUKE's package. Kept if the project references a Serilog package itself (§5). |
| `Verbosity`, `IsFailing`, `IsSucceeding`, `ExitCode`, `ExecutionPlan` and other members of NUKE's build class | — | manual | `boilerplate.build-members`: marked where used, in a build class or an interface. |
| `TryGetValue(() => Feed)` in an interface | a member that the build class provides | manual | `boilerplate.try-get-value`: Tamp sets the members of the build class and has no lookup by expression. |
| any other name of NUKE's: `StartProcess`, `HttpDownloadFile`, `EnvironmentInfo.IsWin`, `Assert.True`, `OutputType.Std`, `IProcess`, `[LatestNuGetVersion]` | — | manual | `boilerplate.unmapped-name`: marked where used, with what to write instead where there is an answer. The names are listed in `nuke_names` in the mapping, by namespace; one counts only if the file imports the namespace and the build declares nothing of the name. Generic types are listed with their arity, and `nuke_name_majors` has the names that only some majors of NUKE have: where the build's version is known, the others don't count. For `--verify` the marker accounts for the names it starts with, where they stand, and for no other error. **Not covered:** an extension method with no row (`path.ZipTo(...)`), which the code alone doesn't tell from the build's own. |
| `build.sh` / `build.cmd` / `.nuke/` | `tamp.sh` / `tamp.cmd` (from `tamp init`) | assisted | Regenerate the bootstrap via `dotnet tamp init`; don't port NUKE's. |
| Other values in those files: `Target`, `Skip`, `Verbosity`, a component's parameter | `.Default()`, `--skip`, `--verbosity`, the build's own member | manual | `boilerplate.parameters-file`, in the report only. `NoLogo`, `Continue` and `Partition` are dropped. Move what is needed before you delete `.nuke/`. |
| `class Configuration : Enumeration` (Debug/Release, from `nuke :setup`) | Tamp's built-in `Configuration` | assisted | The template class is removed (and its file, if that leaves it empty); each `Configuration` member is marked, because Tamp's is an enum: write `Configuration.ToString()` where it was used as a string. Any other `Enumeration` is the next row's. A `Configuration` that extends an `Enumeration` of the build's own is not the template's, and stays as it is with everything that uses it. So does one whose `Enumeration` comes from another project, by an import or with its namespace. **Not covered:** the tool doesn't read the projects that the build references. If one of them declares an `Enumeration` without a namespace, and the file imports `Nuke.Common.Tooling`, the class looks just like the template's and is replaced. If your build has that, put your `Configuration` class back, or rename it before you migrate; where the build project has a `ProjectReference`, the marker says so too. |
| `using Acme;` and `Configuration.Debug`, where the build declares `Acme.Configuration` | `Acme.Configuration.Debug`, or `using Configuration = Acme.Configuration;` | manual | `boilerplate.own-configuration`: Tamp has a `Configuration` too, and with both imported the name alone is ambiguous (CS0104). The marker is about that error only. A member that is itself called `Configuration` can bring more errors with it (CS1061 at `Configuration.Debug`), which `--verify` reports as unflagged; they go with the ambiguity. |
| `class AcmeLevel : Enumeration`, `string s = AcmeLevel.High` | `enum AcmeLevel { High }`, or a static class of `const string` | manual | `boilerplate.own-enumeration`: any other class that extends NUKE's `Enumeration`. Marked on the class and where a value is used as text. An enum fits a `[Parameter]` and values that are only compared; its text is the member's name, where NUKE's was the `Value`. Constants fit what a program is passed. A `Configuration` with more values than Debug and Release needs another name, because it hides Tamp's. |
| `protected override void OnBuildInitialized()` and the other `OnBuild*` / `OnTarget*` hooks | — | manual | `TampBuild` has no lifecycle hooks: move the code into a target that runs first, or the constructor. |
| `Configure<DotNetPackSettings> X => _ => _...` | — | manual | Inline the setters into the `DotNet.X(s => ...)` call. A component's settings hook (`CompileSettings`, `PackSettings`, …) is §6.3 instead. |
| `build/_build.csproj` (`Nuke.Common`, `PackageDownload`) | the same project, referencing `Tamp.Core` + the wrappers used | assisted | `tamp migrate nuke` rewrites it in place. A build for `net10.0` gets `<RollForward>Major</RollForward>`, so that it also starts where only a newer .NET is installed, unless the project or a file it imports already sets that property. A framework that Tamp.Core has no build for (`net8.0`) becomes `net10.0`, also in a `TargetFrameworks`, where the others stay. If one is left, it is written as `TargetFramework`, which is what `--verify` and `dotnet run` start; a list of several has to be reduced to one by hand before `--verify` can pass. When the framework comes from a `Directory.Build.props`, that file is not changed: the build project gets a property of its own. A `PackageDownload` becomes a `[NuGetPackage("<id>", Version = "<v>")] Tool` field **only if the package is a .NET tool**: Tamp runs `dotnet tool install`, NUKE downloaded any package. The marker names the tool package where it is known (`packages:` in `mapping.yaml`; `ReportGenerator` → `dotnet-reportgenerator-globaltool`), with `ExecutableName` when the command isn't called like the package, and says to check otherwise. **Central Package Management:** the Tamp references get their version the way NUKE's had it. If that was a `<PackageVersion>`, Tamp's replace NUKE's in the build project or in a `Directory.Packages.props` in the build directory. One above that can serve other projects and is not changed: Tamp's `<PackageVersion>` items go into the build project, which NuGet accepts, and the marker says that you can move them and which of NUKE's are left there. With `VersionOverride`, or a build project that opted out, nothing moves. |
| `[UnsetVisualStudioEnvironmentVariables]` and other build-attributes | (drop) | manual | No Tamp equivalent; usually unnecessary. |
| `[GitHubActions(...)]` / `[AzurePipelines(...)]` / other CI-generation attributes | — | manual | Tamp doesn't generate CI configuration. Keep the existing pipeline file, point it at `./tamp.sh`, and delete the attribute. |
| `class MyActionsAttribute : GitHubActionsAttribute`, `[MyActions(...)]`; `class SetupStep : GitHubActionsStep` | — | manual | `boilerplate.own-ci-generator`: a class of the build's own that extends one of NUKE's CI generators, or a part of what one generates (a step, a job, a trigger). Marked on the class and on each use. What it changes (an overridden `GetConfiguration`, `GetJobs` or `Write`) is no longer applied to the pipeline file: keep the file as NUKE last wrote it, make such changes in it by hand, and delete the class. |
| `class HelloAttribute : BuildExtensionAttributeBase, IOnBuildCreated`, `[Hello]` | — | manual | `boilerplate.own-build-attribute`: an attribute of the build's own that extends any other of NUKE's (`ShutdownDotNetAfterServerBuild`, `VerbosityMapping`, `ParameterPrefix`, …; one that injects a value is `injection.own-attribute`, §2). Marked on the class and on each use. Tamp doesn't look for it and calls no hook: move what the build needs of it into a target or the constructor. |
| `class AcmeTasks : ToolTasks, IRequirePathTool`, `class AcmePushSettings : ToolOptions` (NUKE 8: `ToolSettings`), `static T SetFile<T>(this T o, …) where T : AcmePushSettings` | `[FromPath("acme")] readonly Tool Acme;` and `CommandPlan Push(string file) => Acme.Plan("push", file);` | manual | `boilerplate.own-tool`: a tool wrapper of the build's own. Marked on the class, its settings classes, the classes that set those, and each use; the marker names Tamp's package when the class extends one of NUKE's tools that Tamp has (`: DotNetTasks`). Nothing of it runs until it is rewritten. For a .NET tool the field is `[NuGetPackage("<id>")] readonly Tool`. Pass each argument as an element of its own, and put a `Secret` in the plan's `Secrets` too. |
| `static Tool Acme => ToolResolver.GetPathTool("acme")`, `Acme("push")` | `[FromPath("acme")] readonly Tool Acme;`, `Acme.Plan("push")` | manual | `injection.tool-call`: a call of a `Tool` that no attribute injects. NUKE's is a delegate that runs the program; `Plan` gives a `CommandPlan`, which the target returns or `ProcessRunner.Run` runs. |
| `static T Quiet<T>(this T s) where T : ToolOptions` | — | manual | `boilerplate.unmapped-name`: Tamp's settings have no common base class. Set it at each call, or on the `CommandPlan` the call returns. |
| `ReportSummary(_ => _.AddPair("Packages", count))` | — | manual | `TampBuild` has no `ReportSummary`. Write the values to the console, or drop the call. |
| `items.ForEach(x => …)` / `items.ForEachLazy(x => …)` | `foreach (var x in items) …` | manual | `boilerplate.for-each`: NUKE's extensions, marked in a file that imports `Nuke.Common.Utilities.Collections`. `List<T>` has a `ForEach` of its own and is left alone, and so are `Parallel.ForEach` and a `ForEach` that the build declares. |
| `InvokedTargets` / `SucceededTargets` / `FailedTargets` / `SkippedTargets` / `ScheduledTargets` / `RunningTargets` / `AbortedTargets` / `FinishedTargets` | — | manual | `TampBuild` doesn't expose which targets were invoked or how they ended. Decide from a `[Parameter]` or an `OnlyWhen` condition, or move the conditional work into its own target. |

## 2. Injection attributes

| NUKE | Tamp | Tier | Notes |
|------|------|------|-------|
| `[Parameter] readonly string Foo;` | `[Parameter] readonly string Foo;` | auto | Same attribute. When the names below come out the same (`Configuration`, `SkipTests`), nothing changes. |
| `[Parameter] string Feed => …;` on an interface, a static member, a property with no setter, a private member of a base class | `[Parameter] public string Feed { get; private set; }` on the build class | assisted | `injection.parameter-unbound`: marked. Tamp binds the instance fields and the properties with a setter that reflection finds on the build class. Any other `[Parameter]` keeps its default: its variable is ignored and its switch is an unknown argument. |
| `[Parameter] readonly AbsolutePath Output;`, `string[] Feeds;`, `Uri Feed;`, `Level Level;` where the class has a `[TypeConverter]` | `[Parameter] readonly string OutputText;` and a property that converts it | assisted | `injection.parameter-type`: marked. The build compiles and runs until a value is given; then it stops with "No conversion from string to ..". Below the table: which types. |
| `[Parameter] readonly string NuGetSource;` (`--nuget-source`, `NUGET_SOURCE`) | `[Parameter(Name = "nuget-source", EnvironmentVariable = "NUGET_SOURCE")] readonly string NuGetSource;` | assisted | `injection.parameter-name`: marked, with both names, when Tamp's differ. NUKE keeps known words whole (`NuGet`, `GitHub`, `GitLab`, `GitVersion`, `MSBuild`, `DotNet`, `ReSharper`, `AppVeyor`, `TeamCity`, `SignPath`, `JetBrains`) and splits only at an upper-case letter after a lower-case one; Tamp splits known words (`--nu-get-source`) and acronyms (`MyXMLFile` → `--my-xml-file`, NUKE `--my-xmlfile`). With `Name = "x"`, Tamp's switch is `--x` as written and its variable still goes by the member. NUKE ignores case and dashes in what it is given; Tamp doesn't. |
| `[Solution] readonly Solution Solution;` | `[Solution] readonly Solution Solution;` | auto | `Solution.Path` in both. |
| `[Solution(GenerateProjects = true)]`, `Solution.MyProject` | `[Solution]`, `Solution.GetProject("MyProject")` | assisted | `injection.solution-generated`: the argument is removed, and a read of a generated accessor is marked where it is written on the member (`Solution.MyProject`, `this.Solution?.MyProject`). One through another variable (`var s = Solution; s.MyProject`) is not found, and is a compiler error with no marker. |
| `[Parameter(List = …, Separator = …, ValueProviderType = …, ValueProviderMember = …)]`, `[Solution(SuppressBuildProjectCheck = true)]` | — | manual | `injection.attribute-arguments`: Tamp's attributes don't have these properties. A parameter is one value: split a string yourself, and check allowed values in a target. |
| `class FeedAttribute : ParameterAttribute { public FeedAttribute() : base("The feed") { } }`, `[Feed] readonly string Feed;` | `[Parameter("The feed")] readonly string Feed;` | assisted | `injection.own-attribute`: an attribute of the build's own that extends one of NUKE's injection attributes. One that changes nothing (an empty class, or one constructor that only hands literals and its own parameters to the base) is written out at each use and removed. Any other is marked, on the class and on each use: Tamp's attributes are sealed. Use one of them on the member, or extend `ValueInjectionAttribute` and override `GetValue(member, memberType)`, which reads no switch and no environment variable by itself. |
| `[Parameter] readonly string List;`, or another whose switch is one of Tamp's own (`--skip`, `--plan`, `--from`, `--format`, ...) | `[Parameter(Name = "list-value")] readonly string List;` | assisted | `injection.parameter-switch`. The switch keeps doing what it does in Tamp, and the parameter gets the text beside that: `--list x` lists the targets and runs nothing. Give it another name and pass that. The environment variable works as it is. |
| `[Parameter]` with a value in `.nuke/parameters.json` or `.nuke/parameters.<profile>.json` | a default in code, or the switch or the environment variable in what starts the build | assisted | `injection.parameters-file`. Tamp reads neither file, so without the value the parameter has its default. The marker names the files, the switch and the variable, and never the value. It also names a profile whose file has `null` for the parameter: those runs had the default in code. A secret has this in its own marker (`injection.secret`). |
| `[Solution]` whose path is in `.nuke/parameters.json` | `[Solution("<path>")]` | applied, or assisted | `injection.solution-file`. `nuke :setup` writes the path there. The tool writes it into a plain `[Solution]`, so the build keeps NUKE's solution. It adds a marker with the reason instead where a profile's file has the key too, the path isn't one of a `.sln` or `.slnx` file under the root directory, the file isn't there, Tamp's root directory is another folder, or the attribute has other arguments. Without a path, Tamp takes the first solution in the root directory, or else the only one below it. |
| `[Secret] [Parameter] readonly string Token;` | `[Secret] readonly Secret Token;` | assisted | Tamp models secrets as a distinct `Secret` type (ADR 0005), not a string; call sites use `Token` / `Token.Reveal()`. The value comes from the environment (then the OS keychain, then a prompt), **never from the command line**. The marker gives the exact variable, and NUKE's when it differs: `NuGetApiKey` is `NU_GET_API_KEY` in Tamp and `NUGET_API_KEY` in NUKE; `[Secret(EnvironmentVariable = "NUGET_API_KEY")]` keeps it. Where `.nuke/parameters.json` or a profile's file has a value for it, the marker says so: Tamp doesn't read these files, so put the secret in the variable or the keychain. Each use that compiles without the value (`$"{Token}"`, `"a" + Token`, `Console.WriteLine(Token)`, `Token.Equals("x")`) has the marker `injection.secret-use`. |
| `[Secret] [Parameter] readonly int Pin;`, or any type but `string` | `[Secret] readonly Secret Pin;` and `int.Parse(Pin.Reveal())` | assisted | `injection.secret`, and `injection.secret-use` on each use. The field becomes a `Secret` like a string one, and its marker says how to make the type from the value. Most uses are compile errors then. Those in text or as an `object` compile, and give `<Secret:Pin>`. A list (`string[]`) has no `Secret` form: Tamp hides a secret as a whole, so give each value a `[Secret]` of its own. |
| `[Secret] [Parameter] string Token { get; set; }` | `[Secret] readonly Secret Token;` on the build class | manual | `injection.secret`: a property is left as written, and the build doesn't start until it is changed. |
| `[PathVariable]` / `[PathExecutable] readonly Tool Git;` | `[FromPath("git")] readonly Tool Git;` | auto | Both resolve a tool from PATH into a `Tool`. |
| `Git("status --short")` (calling that field) | `Git.Plan("status", "--short")` | assisted | A NUKE `Tool` is a delegate that parses one argument string; a Tamp `Tool` builds a `CommandPlan` from one argument per element, which the target must return or run (TAMP001). |
| `[GitVersion] readonly GitVersion GitVersion;` | `Tamp.GitVersion.V6` wrapper | assisted | Add `Tamp.GitVersion.V6`; call its wrapper rather than an injected field. |
| `[GitRepository] readonly GitRepository Repo;` | `[GitRepository] readonly GitRepository Repo;` | assisted | Tamp's has `Branch`, `Commit`, `RemoteUrl`, `IsDetachedHead`; NUKE's `Tags`, `IsOnMainOrMasterBranch()`, `GetGitHubOwner()` aren't there (read them with git). |
| `GitRepository.Tags` / `Head` / `HttpsUrl` / `SshUrl` / `Identifier` / `Endpoint` / `Protocol` / `LocalDirectory` / `RemoteName` / `RemoteBranch` | `Root`, `Branch`, `Commit`, `RemoteUrl`, `IsDetachedHead` (nothing else) | manual | Marked at each use, in a build that names `GitRepository` anywhere. A member that the build declares itself, or .NET, is left alone. So is one of a value whose declared type is known to be another package's (`LibGit2Sharp.Repository r`). Where the type isn't written (`var x = client.Get()`) the name decides: delete a marker that isn't needed. |
| `GitRepository.IsOnMainOrMasterBranch()` and the other `IsOn…Branch()` extensions | — | manual | Compare `GitRepository.Branch` (null on a detached HEAD). |
| `GitRepository.FromLocalDirectory(dir)` / `FromUrl(url)` / `SetBranch(name)` | `GitRepository.Load(dir)` | manual | Tamp reads a repository from disk only. |
| `GitProtocol.Ssh` / `GitProtocol.Https` | — | manual | Look at `GitRepository.RemoteUrl`. |
| `Solution.AllProjects` | `Solution.Projects` | assisted | Every project, solution folders included. Renamed and marked: each element is a `SolutionProject`, not NUKE's `Project` (see `Project` below). |
| `Solution.GetProject("App")` | `Solution.GetProject("App")` | manual | The call exists (by display name; null when there is none) but returns a `SolutionProject`. Marked where the value comes from, because `var app = …; app.Directory` never writes the type. |
| `Solution.GetAllProjects("*.Tests")` | `Solution.Projects.Where(p => p.Name.EndsWith(".Tests"))` | manual | Tamp's `Solution` has `Projects` and `GetProject(name)`, no wildcard lookup: filter `Projects` by `Name`. |
| `Project` (the type, e.g. `IEnumerable<Project>`) | `SolutionProject` | assisted | Renamed where the name is a type and is NUKE's: `Nuke.Common.ProjectModel` is imported by the file or by a `global using` in any build file, no build file declares a `Project`, and no using alias gives the name another meaning. Written in full (`Nuke.Common.ProjectModel.Project`) it becomes `Tamp.SolutionProject`. `SolutionProject` has `Name`, `Path` (the project file) and `SolutionFolderPath`; NUKE's `Directory` is `Path.Parent`, and `GetProperty()`, `GetTargetFrameworks()` and the rest of the MSBuild model aren't there. NUKE's `Project` converted implicitly to `string` (its path); `SolutionProject` does not: pass `.Path`. |
| `IsLocalBuild` / `IsServerBuild` | `IsLocalBuild` / `IsServerBuild` | auto | Both exist on `TampBuild`. |
| `RootDirectory` / `TemporaryDirectory` / `IsLocalBuild` / `IsServerBuild` inside an interface, or as `NukeBuild.X` | `TampBuild.RootDirectory` / `TampBuild.TemporaryDirectory` / `(HostProfileBuilder.Build().Ci is null)` / `(HostProfileBuilder.Build().Ci is not null)` | auto | NUKE's interfaces get them from `INukeBuild`; Tamp's have no base. The last two are protected on `TampBuild`, so the expression behind them is written. A member the build declares under the name is left alone, and so is one of a class it derives from; if that class isn't in the build's files, `Build.IsLocalBuild` is marked instead of converted. |
| a C# file that a link in the build directory leads out of it to | — | manual | `boilerplate.outside-file`: read, never written, whatever kind of link. The marker is in the build project and gives the lines that are NUKE's. For `--verify` it accounts for NUKE's names that aren't found in that file, and for no other error there. A hard link can't be told from a file and is written. A link that leads nowhere is named on the console and in the report under this id, with no marker: there is nothing behind it to look at. |
| `Host is GitHubActions` / `GitHubActions.Instance` | `CiHost.Detect()` | assisted | Returns the detected CI host, or null for a local build. |
| `[CI] readonly GitHubActions GitHubActions;` | `GitHubActionsHost GitHubActions => CiHost.Detect() as GitHubActionsHost;` | manual | `injection.ci-host`: Tamp injects no CI host. Also marked where a build uses the class itself, as in `GitHubActions.Instance`. |
| `[NuGetPackage("ILRepack", "ILRepack.exe")] readonly Tool X;` | `[NuGetPackage("dotnet-ilrepack", Version = "…", ExecutableName = "ilrepack")] readonly Tool X;` | manual | `injection.nuget-package`: NUKE runs a file out of a package that the project downloads. Tamp installs a .NET tool with `dotnet tool install`, and its attribute has no file argument. |
| `GitHubActions.RepositoryOwner` / `EventPath` / `RefType` / `RunAttempt` / `ServerUrl` / `StepSummaryFile` / `JobId` / `GitHubEvent` / `PullRequestNumber` / `PullRequestAction` | `Environment.GetEnvironmentVariable("GITHUB_REPOSITORY_OWNER")` and so on | manual | `injection.ci-host-members`: not on `GitHubActionsHost`. Marked in a build that names `GitHubActions` anywhere. A member that the build declares itself, or .NET, is left alone, and so is one of a value whose declared type is known to be another package's; where the type isn't known, delete a marker that isn't needed. |

**Which parameter types Tamp makes from text:** `string`, `bool`, an enum, the numeric types from `byte` to `decimal`, `char`, `DateTime`, and each of the value types as nullable. NUKE used the type's `TypeConverter`, so it also made these, and each is marked (`injection.parameter-type`):

- `AbsolutePath`, `object`, `Uri`, `Guid`, `TimeSpan`, `DateTimeOffset`, `DateOnly`, `TimeOnly`, `Version`, `CultureInfo`, `Half`, `Int128`, `UInt128`, and `Color`, `Point`, `Size`, `SizeF` and `Rectangle` of `System.Drawing`.
- A class or struct of the build's own that has a `[TypeConverter]`. One that extends NUKE's `Enumeration` has its own marker (`boilerplate.own-enumeration`).
- An array of anything NUKE converts, also of what Tamp takes as a single value (`int[]`). NUKE took `--feeds a b` as two items; in Tamp a parameter is one value.

**Not marked:** a type that NUKE couldn't convert either, such as `List<string>`, `FileInfo` or a class without a converter. NUKE left such a parameter at its default without a word; Tamp stops when it is given a value. **Not covered:** a type from another project or a package. The tool doesn't read its source, so it can't tell an enum, which works, from a class, which doesn't.

## 3. Paths & filesystem (near 1:1 — mostly `auto`)

NUKE 8 names (`AbsolutePath` extension methods). Tamp's are instance methods on `AbsolutePath`.

| NUKE | Tamp | Tier | Notes |
|------|------|------|-------|
| `RootDirectory` / `TemporaryDirectory` | `RootDirectory` / `TemporaryDirectory` | auto | |
| `RootDirectory`, where the build is in a subfolder of a repository, or a solution is in the build's folder or between that and `.nuke` | `RootDirectory`, once the folder is marked | assisted | `boilerplate.root-directory`, once on the build class. NUKE's root is the folder with `.nuke`. Tamp's is the nearest one above the build with `.git`, `.tamp` or a solution. For a build in a subfolder, create `.tamp` beside `.nuke` and commit a file in it (`git add -f .tamp/.gitkeep`). A solution nearer to the build has to move beside `.nuke` or go. Tamp has no `--root` and no `NUKE_ROOT`. Where `build.sh`, `build.cmd`, `build.ps1` or a CI file (`.github/workflows`, or one in the root such as `azure-pipelines.yml`) sets one, the marker quotes it as written, also when the folders look the same. `-root`, `ROOT` and `NukeRoot` count too, where NUKE gets them. NUKE then read the `.nuke/parameters.json` of that folder only. |
| `build/packages.lock.json` with NUKE's packages | the same file, made again | assisted | `boilerplate.lock-file`, in the report. A restore in locked mode fails on the old file with `NU1004`, also where only CI is locked. Run `dotnet restore --force-evaluate` on the build project and commit the file. |
| `BuildProjectDirectory` / `BuildProjectFile` / `BuildAssemblyDirectory` / `BuildAssemblyFile` | — | manual | `paths.build-project`: write the build project's path from the root, and the assembly's from `AppContext.BaseDirectory`. |
| `AbsolutePath`, `dir / "sub" / "file.txt"` | `AbsolutePath`, `dir / "sub" / "file.txt"` | auto | |
| `path.GlobFiles(...)` / `GlobDirectories(...)` | `path.GlobFiles(...)` / `GlobDirectories(...)` | auto | |
| `path.CreateDirectory()` | `path.CreateDirectory()` | auto | |
| `path.CreateOrCleanDirectory()` | `path.DeleteDirectory().CreateDirectory()` | auto | `DeleteDirectory` is a no-op when the directory doesn't exist. |
| `path.DeleteDirectory()` / `DeleteFile()` | `path.DeleteDirectory()` / `DeleteFile()` | auto | |
| `paths.DeleteDirectories()` / `paths.DeleteFiles()` (on a collection) | `foreach (var p in paths) p.DeleteDirectory();` | manual | Tamp deletes one path at a time; there is no collection form. |
| `path.TouchFile()` | `path.Touch()` | auto | |
| `path.ReadAllText()` / `WriteAllText(...)` (and the `Lines` / `Bytes` variants) | the same | auto | |
| `path.Copy(target, policy)` / `Move(target, policy)` | `path.CopyTo(target, overwrite)` / `MoveTo(target, overwrite)` | assisted | NUKE's `ExistsPolicy` becomes a `bool overwrite` (default false). |
| `file.CopyToDirectory(dir, policy)` | `file.CopyToDirectory(dir, overwrite)` | assisted | Tamp's copies files only; `overwrite` defaults to true. |

## 4. Target DSL

| NUKE | Tamp | Tier | Notes |
|------|------|------|-------|
| `Target Foo => _ => _ …` | `Target Foo => _ => _ …` | auto | Identical property/lambda shape. |
| `.DependsOn(Bar)` | `.DependsOn(Bar)` | auto | Both take target refs (and `params`). |
| `.Before(X)` / `.After(X)` | `.Before(X)` / `.After(X)` | auto | |
| `.Triggers(X)` / `.TriggeredBy(X)` | `.Triggers(X)` / `.TriggeredBy(X)` | auto | The triggered target runs after the triggering one on Tamp 1.22.0 and later; before 1.22.0 `.Triggers` placed it by name, so with a `--tamp-version` below 1.22.0 each `.Triggers` is marked (assisted). |
| `.DependsOn(((ICompile)this).Compile)`, `.DependsOn((this as ICompile).Compile)`, `.DependsOn(From<ICompile>().Compile)`, `.DependsOn(c.Compile)` with `c` declared as `ICompile` (and `.Before` / `.After` / `.Triggers` / `.TriggeredBy`) | `.DependsOn(nameof(ICompile.Compile))` | auto | NUKE finds a target by its delegate. Tamp's one-target overloads read the name off the source text, so these compile and then stop **every** run at start-up. Any other single argument is **marked** unless the build itself declares a read-only property of type `Target` by that name, in the class, a base class or an interface of its own (a local, parameter or field that holds a target, `a ? B : C` and a method call are all marked), and so is a target of a component Tamp doesn't ship. A call with **several** targets stays as written: Tamp finds those by their delegates too. |
| `.DependsOn<ICompile>(x => x.Compile)` (and `.Before<T>` / `.After<T>` / `.Triggers<T>` / `.TriggeredBy<T>`) | `.DependsOn(nameof(ICompile.Compile))` | auto | Tamp's five methods take targets or names and none is generic, so a generic form is never kept as written. The bare form (`.Before<IRestore>()`, NUKE's shorthand for the one target `IRestore` declares), arguments that aren't `x => x.Target`, several named arguments, a preprocessor directive among the arguments, and a NUKE component `Tamp.Components` doesn't ship are **marked** and left as written. A `T` that is neither declared in the build nor a shipped component with that target (a NUKE-based package's) is rewritten and marked: the name has to exist first. |
| `.Inherit<ICompile>()` / `.Inherit(X)` | — | manual | Tamp has no `Inherit`: a target declared on the build class replaces a component's target of the same name outright. Restate what the inherited target did. |
| `.Base()` | `base.<Target>(_)` | manual | `target_dsl.base`: in NUKE it began from the target this one overrides in the base class. |
| `.When(cond, _ => _ …)` | `_ => cond ? _ … : _ …` | manual | `target_dsl.when`: Tamp's definition has no `When`. `OnlyWhen` makes the whole target conditional. |
| `.DependsOnContext<T>()` | — | manual | `target_dsl.depends-on-context`: set up and clean up in the target's body, or in targets of their own. |
| `new Target Zip => …` in an interface that inherits a `Zip` | `Target IBase.Zip => …`, or `[OverridesComponent] public Target Zip` on the build class | assisted | `target_dsl.redeclared-target`: marked and left as written. NUKE runs the derived one; Tamp stops with "Ambiguous component target". It compiles, so the compiler says nothing, and a build that is already Tamp's is marked for it too. |
| default target (via `Execute<Build>(x => x.Default)`) | `.Default()` on the target | auto | Move the designation onto the target. |
| `.Executes(() => { … })` | `.Executes(() => { … })` | auto | Body carries over; NUKE-API calls inside still need mapping. |
| `.Executes(() => DotNetBuild(…)).Executes(() => { … })` | the same | auto | Bodies run in the order they are written, as in NUKE, on Tamp 1.22.0 and later. Before 1.22.0 all plain code of a target ran first, then its async code, then the commands its bodies return. So with a `--tamp-version` below 1.22.0 a target where the two orders differ is marked, `target_dsl.executes-order` (assisted), and left as written; bodies that a method of the build adds (`Added(_).Executes(…)`) count where it is called. If the order matters there, use one body (`.Executes(() => { ProcessRunner.Run(DotNet.Build(…)); … })`), or two targets with an edge ([#280](https://github.com/tamp-build/tamp/issues/280)). |
| `.Description("...")` | `.Description("...")` | auto | |
| `.Produces("artifacts/*.nupkg")` | `.Produces("artifacts/*.nupkg")` | auto | Tamp uses this for typed outputs + fail-closed slices. One glob per call. An absolute path under the root is accepted; one that is plainly outside it (`RootDirectory.Parent / …`) is marked, `target_dsl.produces-outside-root`, because Tamp records nothing for it. |
| `.Consumes(X)` | `.DependsOn(X)` (+ `.Produces` on X) | assisted | ⚠ Tamp's own `Consumes(Resource, ConsumeMode)` is a concurrency resource, not an artifact dependency, so the call can't be kept by name. |
| `.OnlyWhenStatic(() => cond)` / `.OnlyWhenDynamic(...)` | `.OnlyWhen(() => cond)` | assisted | Tamp has one `OnlyWhen`; static/dynamic distinction collapses. |
| `.Requires(() => Foo)` | `.Requires(() => Foo != null)` | assisted | NUKE's form means "Foo is set"; Tamp's `Requires` takes a bool. |
| `.Unlisted()` | `.Internal()` | assisted | `Internal` also blocks invoking the target directly; `Unlisted` only hid it. |
| `.AssuredAfterFailure()` | `.AssuredAfterFailure()` | auto | |
| `.ProceedAfterFailure()` | `.FailureMode(FailureMode.Continue)` | assisted | ⚠ Tamp's `Continue` runs remaining work but still **fails the build** (#4) — matches "proceed but report", not "swallow". |
| `[Partition]` / partitioned parallelism | — | manual | **No Tamp equivalent.** Flag; run serially or redesign. |
| `Partition.GetCurrent(projects)` (the member may be declared by a component: NUKE's `ITest`) | — | manual | Same: no Tamp equivalent, and Tamp's `ITest` declares no `Partition` member. |
| `.WhenSkipped(...)` / `.DependentFor(...)` / `.TryDependsOn(...)` / `.TryBefore(...)` / `.TryAfter(...)` / `.TryTriggers(...)` / `.TryTriggeredBy(...)` / `.TryDependentFor(...)` | — | manual | Restate with `DependsOn` / `Before` / `After` / `TriggeredBy`. |

## 5. Logging

Tamp has no logger for build code: it captures each target's console output (and shows the tail when a target fails).

| NUKE (Serilog) | Tamp | Tier | Notes |
|------|------|------|-------|
| `Log.Information("Built {Project}", p)` / `Log.Debug` / `Log.Verbose` | `Console.WriteLine($"Built {p}")` | assisted | Rewrite the message template as an interpolated string. |
| `Log.Warning(...)` / `Log.Error(...)` / `Log.Fatal(...)` | `Console.Error.WriteLine(...)` | assisted | |
| `Log.Write(LogEventLevel.Error, ...)`, `Log.Logger`, `Log.ForContext(...)`, `ILogger`, `LoggerConfiguration`, any other name of Serilog's | `Console.WriteLine(...)` / `Console.Error.WriteLine(...)`, or Serilog by a reference of the build's own | manual | `logging.serilog-names`: the marker is for the names it gives, and for no other error in the statement. |

**A build that references Serilog itself** needs none of this: its calls compile as they are, and are not marked. But NUKE set `Log.Logger`, and Tamp doesn't, so nothing that is logged gets printed. If the build logs through `Log` and never sets the logger, its class has one marker (`logging.serilog-logger`). Reference `Serilog.Sinks.Console` and set the logger in the build's constructor:

```csharp
public Build() => Log.Logger = new LoggerConfiguration().WriteTo.Console().CreateLogger();
```

Not in `Main`: `--verify` doesn't run a build whose `Main` does more than call `Execute`, and exits with `5`.

- **What counts as a reference:** a `PackageReference` or `GlobalPackageReference` whose `Include` is `Serilog` or starts with `Serilog.`, in the build project, in the `Directory.Build` files it takes in, or in a file that one of those imports by a path the tool can read. A condition on it is not evaluated: it counts. A `PackageVersion` alone doesn't, and neither does a package that only brings Serilog with it.
- **What counts as set:** `Log.Logger = ...` anywhere in the build's source, also under a condition or in a target that doesn't run. Setting it from the logger that is there (`Log.Logger = Log.ForContext(...)`) doesn't count.

## 6. Components (per [ADR 0020](../adr/0020-tamp-components.md))

`Tamp.Components` keeps NUKE's interface names but not NUKE's surface. Three differences decide every row below; the `components` section of [`mapping.yaml`](mapping.yaml) carries them per interface, and `tests/Tamp.Migrate.Tests` checks that section against the real interfaces by reflection.

1. **The `dotnet` bodies are separate interfaces.** NUKE's `IRestore` / `ICompile` / `ITest` / `IPack` run `dotnet`. Tamp's interfaces of the same name are abstract shapes: a target and a `*Plan()` the build must supply. The bodies are `IDotNetRestore` / `IDotNetCompile` / `IDotNetTest` / `IDotNetPack` in `Tamp.Components.NetCli.V{N}`.
2. **The `IHaz*` members are abstract.** NUKE defaults `Solution`, `Configuration` and `ArtifactsDirectory` on the interface; in Tamp the build class declares them (ADR 0020, decision 2).
3. **There are no settings hooks.** Tamp's shapes declare the target and the plan, nothing else. `CompileSettings`, `TestProjects`, `PackagesDirectory` and the rest have no Tamp member; the customisation point is the `*Plan()` itself, or the whole target.

### 6.1 Interfaces

| NUKE | Tamp | Tier | Rule | Notes |
|------|------|------|------|-------|
| `using Nuke.Components;` | `using Tamp.Components;` and, when a body interface is named in the file, `using Tamp.Components.NetCli.V{N};` beside it (inside a namespace when that is where the usings are) | assisted | `components.interfaces` | Packages `Tamp.Components` and `Tamp.Components.NetCli.V{N}` are added to the build project. `{N}` follows `--package-major` (default 10); the bodies ship for 10 and 11, so any other major gets the nearest one and the marker says so. `Tamp.Components.NetCli.V10` first shipped in Tamp 1.17.0 and `V11` in 1.21.0: with an older `--tamp-version` the reference can't restore, and the `components.dotnet-bodies` marker says that too. An alias (`using NC = Nuke.Components;`) is kept. |
| `Nuke.Components.ICompile` written out (a base list, a cast) | `Tamp.Components.NetCli.V{N}.IDotNetCompile` in a base list, `Tamp.Components.I…` elsewhere | assisted / auto | `components.dotnet-bodies` / `components.interfaces` | An interface Tamp doesn't ship is marked where it is named (`components.unshipped`); a name the mapping doesn't know is marked `manual` under `components.interfaces`. |
| `IRestore` in a base list | `IDotNetRestore` | assisted | `components.dotnet-bodies` | Runs `dotnet restore` on the solution. |
| `ICompile` in a base list | `IDotNetCompile` | assisted | `components.dotnet-bodies` | Runs `dotnet build` on the solution with the configuration and `--no-restore`. NUKE's also ran `dotnet publish` per `PublishConfigurations`; Tamp's doesn't. |
| `ITest` in a base list | `IDotNetTest` (plus `IHazArtifacts`, see below) | assisted | `components.dotnet-bodies` | Runs `dotnet test` **once, on the solution**, with `--no-build`, `--blame-crash`, a trx logger and the XPlat Code Coverage collector, into `artifacts/test-results` under the root directory. NUKE's ran it once per `TestProjects` entry. |
| `IPack` in a base list | `IDotNetPack` | assisted | `components.dotnet-bodies` | Runs `dotnet pack` on the solution with `--no-build`, into `ArtifactsDirectory` (NUKE's wrote to `ArtifactsDirectory / "packages"`), with `Version` from `PACKAGE_VERSION` when set. |
| `IHazSolution`, `IHazConfiguration`, `IHazArtifacts` | the same names | assisted | `components.haz-members` | The members are abstract: §6.2. |
| `IPublish`, `IReportCoverage`, `IReportIssues`, `IReportDuplicates`, `IHazReports`, `ISignPackages`, `ICreateGitHubRelease`, `IGlobalTool`, `IHazGitVersion`, `IHazGitRepository`, `IHazChangelog`, `IHazNerdbankGitVersioning`, `IHazTwitterCredentials` | — | manual | `components.unshipped` | Not in `Tamp.Components`: restate on the build class what the build used of it. In the base list, the marker says what that was, inherited parts included: targets, parameters, injected members, and the settings it added to **other** components' commands. Those last go without a compile error: `IHazGitRepository` has no target, and made NUKE pass `RepositoryUrl` to build and pack. Every interface `Nuke.Components` declares is either in the rows above or in this one. |

Only base-list entries are renamed. An explicit implementation (`Target IPack.Pack`), a cast (`((IPack)this).Pack`) and `From<IPack>().Pack` keep `IPack`: in Tamp that is the shape that declares the member.

The type keeps implementing what it implemented in NUKE. Where NUKE's inheritance brought in a shipped interface that Tamp's doesn't, it is added to the base list and the marker says why: NUKE's `ITest` inherits `IHazArtifacts` and Tamp's doesn't, so `ITest` alone becomes `IDotNetTest, IHazArtifacts`; a build that lists only `IPublish` (`IPublish : IPack, ITest` in NUKE) keeps `IDotNetTest, IDotNetPack`. The same goes for an interface of the build's own: `interface ICoverage : ITest` becomes `interface ICoverage : IDotNetTest, IHazArtifacts`, and a class that implements `ICoverage` gets everything through it.

**A type the build declares is the build's own.** A build that vendors its components (its own `interface ITest : ICompile`, its own `IHazGitVersion`) keeps them as written: a name the build declares is not renamed, its NUKE namesake's inheritance and hooks are not applied to it, and `components.unshipped` does not fire on it. Types are told apart by their full names, so two `Build` classes in different namespaces, or a nested one, are each handled on their own.

**A build an earlier version migrated.** 1.19 – 1.21 turned the using into `using Tamp.Components;` and left the base list alone, which leaves one `CS0535` per abstract member. Run on such a build (recognised by the marker those versions wrote on the using), this version does the rest: the base list, the bodies using and package, and the `IHaz*` members, and it replaces the old marker with the current one. An interface whose `*Plan()` the class already implements explicitly is not renamed. See *Limits* below for what that pass can't know.

### 6.2 Members the build must declare

When a build class implements one of these, directly, through another component, or through an interface or base class of its own, and nothing supplies the member, the declaration is generated under an assisted `components.haz-members` marker that says it reproduces NUKE's default. The member is supplied, and the build left alone, when the class or a base class of the build's own declares it (a public property of that type, or an explicit implementation), or when an interface of the build's own that the class implements, however indirectly, overrides the default (`Configuration IHazConfiguration.Configuration => Configuration.Release;`): a member generated on the class would silently take that override's place.

| Member | NUKE's default | Generated |
|--------|----------------|-----------|
| `IHazSolution.Solution` | the injected solution | `[Solution] public Solution Solution { get; private set; } = null!;`, with the path that `.nuke/parameters.json` has (`injection.solution-file`) |
| `IHazConfiguration.Configuration` | a parameter: `Debug` locally, `Release` on a server | `[Parameter] public Configuration Configuration { get; private set; } = IsLocalBuild ? Configuration.Debug : Configuration.Release;` |
| `IHazArtifacts.ArtifactsDirectory` | `RootDirectory / "artifacts"` | `public AbsolutePath ArtifactsDirectory => RootDirectory / "artifacts";` |

A build that has the member in a form that can't implement the interface (the `nuke :setup` shape: `[Solution] readonly Solution Solution;`, a private property) gets an explicit implementation that forwards to it, `Solution IHazSolution.Solution => Solution;`, and the marker asks you to confirm: NUKE's components read the interface's default, not the build's member. A member of a base class counts only when the build class can name it: when it is private there, the default is generated on the build class and the marker says the base class's member could not be reached. A member of that name with another type is marked `manual` and nothing is generated. A type declared without a body (`class Build : NukeBuild, ICompile;`) has nowhere to put a member, so the declarations to add are given in `manual` markers on the type.

With those three members a plain `class Build : NukeBuild, ICompile, ITest, IPack { }` compiles after migration.

### 6.3 Members Tamp's interfaces don't have

Marked `manual`, rule `components.members`, at the member: where the build declares one (explicitly as `T I.X`, or as a public `X` on a class that implements `I`) and where it reads one through the interface by name:

- `From<I>().X`, `((I)this).X`, `(this as I).X`, `(this as I)?.X`;
- `p.X` where `p` is a local, parameter, field, property or pattern variable whose declaration says it is an `I` (`IPack p = this;`, `var p = (IPack)this;`, `if (this is IPack p)`);
- `nameof(I.X)`;
- a bare `X`, or `this.X`, inside an interface of the build's own that extends `I` and doesn't declare an `X` itself.

The migrator knows the types the build itself declares, and no others. A read through a value whose type the code doesn't spell out (`dynamic`, a call into a package) is found by the member's name alone, if a component the build implements has that member. Such a marker says so: delete it if the value isn't the component. The marker names the NUKE member, says what Tamp's interface declares, and says where the customisation goes.

| NUKE member | Where it goes in Tamp |
|-------------|-----------------------|
| `IRestore`: `RestoreSettings`, `RestoreSettingsBase`, `IgnoreFailedSources` | Implement `CommandPlan IRestore.RestorePlan()` on the build class and return `DotNet.Restore(s => ...)`. |
| `ICompile`: `CompileSettings`, `CompileSettingsBase` | Implement `CommandPlan ICompile.CompilePlan()` and return `DotNet.Build(s => ...)`. |
| `ICompile`: `PublishSettings`, `PublishSettingsBase`, `PublishConfigurations`, `PublishDegreeOfParallelism` | Nowhere on the component: Tamp's `Compile` doesn't publish. Add a target that depends on `Compile` and returns `DotNet.Publish(s => ...)` plans. |
| `ITest`: `TestSettings`, `TestSettingsBase`, `TestProjectSettings`, `TestProjectSettingsBase` | Implement `CommandPlan ITest.TestPlan()` and return `DotNet.Test(s => ...)`. |
| `ITest`: `TestProjects`, `TestDegreeOfParallelism` | `TestPlan()` returns one plan. For one project, implement it; for several, declare `[OverridesComponent] public Target Test` and return a plan per project. |
| `ITest`: `TestResultDirectory` | Not a member: `IDotNetTest` writes to `artifacts/test-results` under the root directory. Read that path, or set another in `TestPlan()`. |
| `ITest`: `ReportTestResults`, `ReportTestCount` | Nowhere: Tamp has no CI test-result publishing or build summary. |
| `IPack`: `PackSettings`, `PackSettingsBase` | Implement `CommandPlan IPack.PackPlan()` and return `DotNet.Pack(s => ...)`. |
| `IPack`: `PackagesDirectory` | Not a member: `IDotNetPack` writes to `ArtifactsDirectory`. Read that, or set the output in `PackPlan()`. |
| `IPublish`: `PushSettings`, `PackagePushSettings`; `IReportCoverage`: `ReportGeneratorSettings`, `CodecovSettings`; `IReportIssues`: `InspectCodeSettings` | The component isn't shipped: write its target on the build class and put the settings in that target's call. |

Implementing a `*Plan()` on the build class replaces the `IDotNet*` plan whole, so the marker lists what that plan sets and has to be restated. A `Configure<T>` that is one of these hooks gets this advice and not the `boilerplate.configure-delegate` one (§1): there is no `DotNet.X(...)` call in the build to inline it into.

### 6.4 Target overrides

| NUKE | Tamp | Tier | Rule | Notes |
|------|------|------|------|-------|
| `Target IPack.Pack => _ => _ ...` (a component's target reimplemented) | `[OverridesComponent] public Target Pack => _ => _ ...` | assisted | `components.target-override` | Tamp uses class-precedence override: a `Target` of the same name on the build class replaces the component's, dependencies included. `[OverridesComponent]` records that it is deliberate (analyzer TAMP007 warns without it). A public `Target Pack` on a class that implements `IPack` gets the attribute. The attribute goes on the line of the modifiers; attributes and comments already on the member stay where they are. |
| `Target IPack.Pack => _ => _.Inherit<IPack>() ...` | — (left as written) | manual | `components.target-override` | NUKE's `Inherit` starts from the component's own target and adds to it. Tamp has no `Inherit`, and an override replaces the whole target, so the rewrite above would drop what `Inherit` kept. The marker says to restate what Tamp's target declares (its `DependsOn`, and `.Executes(((IPack)this).PackPlan)`), add the build's own part, and declare it as `[OverridesComponent] public Target Pack`. |

### 6.5 Limits

- **A read through a value of unstated type is marked by name.** See §6.3: it can be a member of a type from a package. A type that the build declares is seen, also through `t.Item2` or `.First()`.
- **Once the build no longer names `Nuke.Components`, a member is not marked for its name alone.** On a later run the migrator marks an explicit `T I.X`, a read through the interface, and a member that still carries its `components.members` marker. A public `PackagesDirectory` whose marker you deleted is yours, and stays unmarked.
- **A build 1.19 – 1.21 migrated is upgraded once, as if it were still NUKE's.** The pass that recognises the old marker can't tell a build nobody touched from one whose owner finished it by hand and left that marker in place. In the second case it may add `IHazArtifacts` to a class that lists `ITest`, and mark a public member named like a hook; both arrive under markers, and neither comes back once resolved, because the old marker is replaced.
- **Most members of `INukeBuild` are not in reach inside an interface.** NUKE's `IHaz*` interfaces inherit it. `RootDirectory`, `TemporaryDirectory`, `IsLocalBuild` and `IsServerBuild` are rewritten to something that works there (§2); the instance members, such as `Verbosity` or `Host`, are not.

### 6.6 `INukeBuild`

NUKE's components all inherit `INukeBuild`; Tamp's share no base interface, so the name has nothing to become.

| NUKE | Tamp | Tier | Rule | Notes |
|------|------|------|------|-------|
| `T From<T>() where T : INukeBuild => (T)(object)this;` | `T From<T>() => (T)(object)this;` | auto | `components.nuke-build-constraint` | Tamp's components share no base interface, so the constraint is dropped (with several constraints, only `INukeBuild`); comments around it stay. **Assisted** when the declaration uses `T` for anything but a returned `(T)(object)this` or `new T()`: `INukeBuild`'s members no longer resolve on `T`. **Marked** and left as written when a preprocessor directive sits around the clause, or a comment inside it. |
| `INukeBuild` anywhere else (`interface IMyComponent : INukeBuild`, `(INukeBuild)this`) | — | manual | `components.nuke-build` | Remove it; a component that needs something from the build declares it as an abstract member the build class provides (the `IHaz*` pattern). |

## 7. Tool tasks — DotNet (the template for every tool family)

NUKE `DotNetTasks.DotNetXyz(s => s.…)` → Tamp `DotNet.Xyz(s => s.…)` (from `Tamp.NetCli.V{N}`). The **verb** maps 1:1; the **settings methods** are the per-call surface:

| NUKE | Tamp | Tier |
|------|------|------|
| `DotNetTasks.DotNetRestore(s => …)` | `DotNet.Restore(s => …)` | auto |
| `DotNetTasks.DotNetBuild(s => …)` | `DotNet.Build(s => …)` | auto |
| `DotNetTasks.DotNetTest(s => …)` | `DotNet.Test(s => …)` | auto |
| `DotNetTasks.DotNetPack(s => …)` | `DotNet.Pack(s => …)` | auto |
| `DotNetTasks.DotNetPublish(s => …)` | `DotNet.Publish(s => …)` | auto |
| `DotNetTasks.DotNetNuGetPush(s => …)` | `DotNet.NuGetPush(s => …)` | auto |
| `DotNetTasks.DotNetClean(s => …)` / `DotNetFormat(s => …)` | `DotNet.Clean(s => …)` / `DotNet.Format(s => …)` | auto |

Settings method renames (the common ones):

| NUKE setting | Tamp setting | Tier |
|------|------|------|
| `.SetProjectFile(x)` | `.SetProject(x)` (a `Solution` converts to its path, as in NUKE) | auto |
| `.SetConfiguration(x)` | `.SetConfiguration(x)` | auto |
| `.SetNoRestore(true)` / `.EnableNoRestore()` | `.SetNoRestore(true)` | auto |
| `.SetNoBuild(true)` / `.EnableNoBuild()` | `.SetNoBuild(true)` | auto |
| `.SetOutputDirectory(x)` / `.SetOutput(x)` | `.SetOutput(x)` | auto |
| `.SetFramework(x)` | `.SetFramework(x)` | auto |
| `.SetVerbosity(DotNetVerbosity.minimal)` | `.SetVerbosity(DotNetVerbosity.Minimal)` | assisted |
| `.AddLoggers("trx")` | `.AddLogger("trx")` | assisted |
| `.SetProperty("K","V")` / `.AddProperty(...)` | `.SetProperty("K","V")` | auto |
| `.SetVersion(v)` / `.SetAssemblyVersion(v)` / `.SetFileVersion(v)` / `.SetInformationalVersion(v)` | `.SetProperty("Version", v)` (etc.) | auto |
| `.SetFilter` / `.SetResultsDirectory` / `.SetRuntime` / `.SetVersionSuffix` | the same | auto |
| `.EnableSelfContained()` / `.EnablePublishSingleFile()` / `.EnablePublishTrimmed()` / `.EnablePublishReadyToRun()` / `.EnableIncludeSymbols()` / `.EnableSkipDuplicate()` / `.EnableNoLogo()` | `.Set{X}(true)` | auto |
| `.SetTargetPath(x)` (NuGet push) | `.SetPackagePath(x)` | auto |
| `.SetDataCollector("XPlat Code Coverage")` | `.AddDataCollector(...)` | auto |
| `.SetSource(x)` / `.SetApiKey(x)` | `.SetSource(x)` / `.SetApiKey(x)` | assisted |

> NUKE's `Enable{X}()`/`Disable{X}()` boolean pairs generally map to Tamp's `Set{X}(bool)`.

**How to read the rest of §7:** NUKE codegens every tool as `{Tool}Tasks.{Tool}{Verb}(s => s.Set…)`; Tamp exposes `{Tool}.{Verb}(s => s.Set…)` from `Tamp.{Family}`. Verb rows below are **verified against Tamp's wrapper source**; the NUKE side follows that regular convention. Verb rows are `assisted` by default (the verb maps 1:1 but settings method names/args differ per call — apply the `Set*`/`Enable*` convention and verify), and gaps are marked `manual`.

### 7.2 Docker (`Tamp.Docker.V27`)

NUKE `DockerTasks.Docker{Verb}` → `Docker.{Verb}`. Verified Tamp verbs: `Build` `Buildx.Build` `LegacyBuild` `Run` `Pull` `Push` `Tag` `Login` `Logout` `Ps` `Ls` `Inspect` `Logs` `Exec` `Start` `Stop` `Restart` `Kill` `Pause` `Unpause` `Rm` `Prune` `Create` `Version` `Bake`, plus Compose: `Up` `Down` `Config` `Use`.

| NUKE | Tamp | Tier | Notes |
|------|------|------|-------|
| `DockerTasks.DockerBuild(s => …)` | `Docker.Build(s => …)` | assisted | BuildKit is `Docker.Buildx.Build`; the classic backend is `Docker.LegacyBuild`. |
| `DockerTasks.DockerRun/Push/Pull/Tag/Login/…` | `Docker.Run/Push/Pull/Tag/Login/…` | assisted | 1:1 verbs. |
| `DockerTasks.DockerComposeUp/Down` | `Docker.Up/Down` (Compose surface) | assisted | Lifecycle compose verbs are fluent-only. |

### 7.3 EF Core (`Tamp.EFCore.V{N}`)

NUKE `EntityFrameworkTasks.EntityFramework{Verb}` → `EFCore.{Verb}` (async; `RunAsync`/`RunAndThrowOnFailureAsync`). Verified Tamp verbs: `MigrationsAdd` `MigrationsRemove` `MigrationsList` `MigrationsScript` `MigrationsBundle` `MigrationsHasPendingModelChanges` `DatabaseUpdate` `DatabaseDrop` `DbContextInfo` `DbContextList` `DbContextScaffold` `DbContextScript` `DbContextOptimize`.

| NUKE | Tamp | Tier |
|------|------|------|
| `EntityFrameworkMigrationsAdd(s => …)` | `EFCore.MigrationsAdd(s => …)` | assisted |
| `EntityFrameworkDatabaseUpdate(s => …)` | `EFCore.DatabaseUpdate(s => …)` | assisted |
| `EntityFrameworkMigrationsScript(s => …)` | `EFCore.MigrationsScript(s => …)` | assisted |

### 7.4 Coverlet (`Tamp.Coverlet.V6`)

NUKE runs coverage via `DotNetTest(... .SetDataCollector("XPlat Code Coverage"))` or `CoverletTasks.Coverlet`. Tamp integrates coverage as an **extension on the dotnet-test settings**:

| NUKE | Tamp | Tier |
|------|------|------|
| `DotNetTest(s => s.SetDataCollector("XPlat Code Coverage"))` | `DotNet.Test(s => s.WithCoverlet(c => …))` | assisted |

### 7.5 ReportGenerator (`Tamp.ReportGenerator.V5`)

| NUKE | Tamp | Tier |
|------|------|------|
| `ReportGeneratorTasks.ReportGenerator(s => …)` | `ReportGenerator.Run(tool, s => …)` | assisted |

### 7.6 SonarScanner (`Tamp.SonarScanner.V10` / `Cli.V6`)

| NUKE | Tamp | Tier | Notes |
|------|------|------|-------|
| `SonarScannerTasks.SonarScannerBegin(s => …)` | `Sonar.Begin(s => …)` | assisted | Wrap the build between Begin/End. |
| `SonarScannerTasks.SonarScannerEnd(s => …)` | `Sonar.End(s => …)` | assisted | |

### 7.7 GitVersion (`Tamp.GitVersion.V6`)

| NUKE | Tamp | Tier | Notes |
|------|------|------|-------|
| `[GitVersion] readonly GitVersion Gv;` | `GitVersion.Run(s => …)` | assisted | NUKE prefers the injected attribute; Tamp calls the wrapper and reads its result. |
| `GitVersionTasks.GitVersion(s => …)` | `GitVersion.Run(s => …)` | assisted | |

### 7.8 npm (`Tamp.Npm.V10`)

NUKE `NpmTasks.Npm{Verb}` → `Npm.{Verb}`. Verified Tamp verbs: `Install` `Ci` `Run` `Publish` `Audit` `SetVersion` `Raw`.

| NUKE | Tamp | Tier |
|------|------|------|
| `NpmTasks.NpmInstall/NpmCi/NpmRun/NpmPublish(s => …)` | `Npm.Install/Ci/Run/Publish(s => …)` | assisted |

### 7.9 Yarn (`Tamp.Yarn.V4`)

Verified Tamp verbs: `Install` `Run` `Exec` `Dlx` `Pack` `Publish` `Dedupe` `Focus` `Foreach` `List` `TagAdd` `TagRemove` `Whoami` `Raw`.

| NUKE | Tamp | Tier |
|------|------|------|
| `YarnTasks.YarnInstall/YarnRun(s => …)` | `Yarn.Install/Run(s => …)` | assisted |

### 7.10 Helm (`Tamp.Helm.V3`)

Verified Tamp verbs: `Lint` `Package` `Push` `Template` `Upgrade`.

| NUKE | Tamp | Tier | Notes |
|------|------|------|-------|
| `HelmTasks.HelmLint/HelmPackage/HelmUpgrade(s => …)` | `Helm.Lint/Package/Upgrade(s => …)` | assisted | NUKE verbs beyond these (`HelmInstall`, etc.) → `manual` (no Tamp verb yet). |

### 7.11 Kubernetes / kubectl (`Tamp.Kubectl`)

NUKE `KubernetesTasks.Kubernetes{Verb}` → `Kubectl.{Verb}`. Verified Tamp verbs: `Apply` `Delete` `Get` `Describe` `Logs` `Exec` `Scale` `PortForward` `RolloutRestart` `RolloutStatus` `RolloutUndo`.

| NUKE | Tamp | Tier |
|------|------|------|
| `KubernetesTasks.KubernetesApply/Delete/Get(s => …)` | `Kubectl.Apply/Delete/Get(s => …)` | assisted |

### 7.12 MSBuild — classic (`Tamp.MSBuildClassic`)

Verified Tamp verbs: `Build` `Clean` `Restore` (classic `msbuild.exe`, not `dotnet build`).

| NUKE | Tamp | Tier | Notes |
|------|------|------|-------|
| `MSBuildTasks.MSBuild(s => s.SetTargets("Build"))` | `MSBuildClassic.Build(s => …)` | assisted | For SDK-style projects prefer `DotNet.Build` (§7.1); use classic only for full-framework/`.sln` needing `msbuild.exe`. |

### 7.13 Azure CLI (`Tamp.AzureCli.V2`)

Verified Tamp verbs: `Login` `Logout` `Show` `List` `Create` `Delete` `Set` `Rest` `GetAccessToken` `GetAccessTokenAsSecret` `Version` `Raw`.

| NUKE | Tamp | Tier | Notes |
|------|------|------|-------|
| `AzureTasks.AzureCli(...)` / raw `az` | `AzureCli.Raw(...)` / typed verbs above | assisted | Tamp exposes typed verbs plus `Raw` for arbitrary `az` invocations. |

## 8. Coverage gaps — what Tamp can't convert (be up front)

The sections above are what Tamp *has*. This section is the honest inverse: **NUKE surface with no Tamp equivalent.** A migration must surface these to the adopter before it starts — they are the parts the tooling flags `manual` and cannot auto-convert. This list doubles as the **wrapper backlog** (priority = how often a real NUKE build hits it).

> Scoped against NUKE's `Nuke.Common.Tools.*` set; **validate against the current NUKE release** when the tooling is built (NUKE's tool list moves). "No wrapper" = no `Tamp.{Family}` package today; the workaround is always a raw `ProcessRunner.Execute` / `[FromPath("x")] Tool` call, or write the wrapper.

### 8.1 NUKE tools with **no Tamp wrapper** (can't auto-convert → `manual`)

| NUKE tool | Tamp status | Migration workaround | Backlog priority |
|-----------|-------------|----------------------|------------------|
| `PowerShellTasks` / `PowerShell` / `Pwsh` | none | `[FromPath("pwsh")] Tool` / `ProcessRunner` | **high** (common glue) |
| `GitTasks` (generic `git` CLI) | none (Tamp has `gh`, not raw `git`) | `[FromPath("git")] Tool`; some facts via `Tamp.GitHubCli.V2` | **high** |
| `PaketTasks` (F# package manager) | none | raw `Tool` | med (F# shops) |
| `GitReleaseManagerTasks` | none | raw `Tool` / `gh` release | med |
| ReSharper CLT: `InspectCodeTasks` / `CleanupCodeTasks` / `dupFinder` | none (Tamp has Sonar/OpenGrep/analyzers) | raw `Tool`, or lean on `Tamp.SonarScanner` | med |
| `DotCoverTasks` (JetBrains coverage) | none (Tamp has Coverlet + DotNetCoverage) | reshape onto `Tamp.Coverlet.V6` | low |
| `ChocolateyTasks` | none | raw `Tool` | low |
| `InnoSetupTasks` | none (Tamp has MSIX / MS Store) | raw `Tool` | low |
| `ILRepackTasks` / `ILMergeTasks` | none | raw `Tool` | low |
| `OctopusDeployTasks` | none | raw `Tool` / az/gh deploy | low |
| `CodecovTasks` / `CoverallsNetTasks` (coverage upload) | none (Tamp ingests via `tamp-findings`) | reshape to `Tamp.Ingest.V1`, or raw `Tool` | low |
| `SlackTasks` notifications | none (Tamp ships **Telegram**; Slack/Discord are `IBuildReporter` siblings, not yet published) | custom `IBuildReporter`, or raw webhook | med (notifications are common) |
| `AzureKeyVaultTasks` | partial (Tamp has `Secret` + `OsSecretStore` + `Tamp.AzureCli.V2`) | reshape onto Secret injection / `AzureCli` | med |

A call to one of these is marked where it is written, with the gap's id (`gap.chocolatey`). So is any other NUKE tool the mapping has no row for, by name or through `using static`, and its settings types: `boilerplate.unmapped-tool`.

### 8.2 NUKE tools **covered differently** (convertible, but reshape — not 1:1)

| NUKE | Tamp equivalent | Note |
|------|-----------------|------|
| `Xunit2Tasks` / `NUnitTasks` / `MSTestTasks` / `VSTestTasks` (console runners) | `DotNet.Test(...)` | Tamp runs tests through `dotnet test`, not per-framework console runners. Reshape the invocation. |
| `NuGetTasks` (classic `nuget.exe` pack/push/restore) | `DotNet.Pack` / `DotNet.NuGetPush` / `DotNet.Restore` | Use the SDK path unless you specifically need `nuget.exe`. |
| `MSBuildTasks` (SDK-style projects) | `DotNet.Build` (§7.1) | Prefer `DotNet.Build`; `Tamp.MSBuildClassic` (§7.12) only for full-framework/`msbuild.exe`. |

### 8.3 NUKE **framework features** Tamp lacks (not tools)

| NUKE feature | Tamp status | Migration guidance |
|--------------|-------------|--------------------|
| `Nuke.Components` (interface-mixin targets) | **partly covered** — `Tamp.Components` + `Tamp.Components.NetCli.V{N}` (ADR 0020, 1.17) | The four core targets and the three `IHaz*` contracts map (§6.1, §6.2). NUKE's settings hooks have no Tamp member and are marked (§6.3); the other components are written out. |
| CI-configuration generation (`[GitHubActions]` etc.) | none | Keep the existing pipeline file and point it at `./tamp.sh` (§1). |
| `[Partition]` / partitioned parallelism | **no equivalent** | `manual` — run serially, or shard outside Tamp. The single biggest hard gap. |
| `[GitRepository]` injection | **covered** — `[GitRepository]` (`Branch`, `Commit`, `RemoteUrl`) | NUKE's richer members (`Tags`, `IsOnMainOrMasterBranch()`) aren't there; read them with `git` (§2). |
| Serilog-based `Log.*` | per-target captured console output | Rewrite as `Console.WriteLine` (§5). |
| `nuke :setup` interactive wizard | `tamp init` (non-interactive scaffold) | Re-scaffold; don't port the bootstrap. |
| ReSharper / Rider IDE plugin | VS Code extension (Fleet planned) | Different IDE surface; not a build-file concern. |

## 9. Custom code / catch-all

- **NUKE verbs beyond a Tamp wrapper's surface** — e.g. a Docker/Helm/kubectl verb Tamp hasn't added → `manual` (raw call, or extend the wrapper).
- **Arbitrary custom C# in `Executes` bodies** — carries over unchanged *except* calls into NUKE APIs (covered above); anything not in this table is `manual`.

---

*This reference is the durable asset ([ADR 0021](../adr/0021-nuke-to-tamp-migration.md)); the tooling (`tamp migrate nuke` + agent-guided migration) applies its machine-readable projection, [`mapping.yaml`](mapping.yaml). §8 is the honest coverage boundary — a migration reports these gaps up front rather than failing on them mid-convert. Change a row here and its rule in `mapping.yaml` together.*
