# Changelog

All notable changes to Tamp are documented in this file.

The format follows [Keep a Changelog 1.1.0](https://keepachangelog.com/en/1.1.0/), and the project follows [Semantic Versioning 2.0.0](https://semver.org/) per [ADR 0008](docs/adr/) (forthcoming) once we cut a non-pre-release version.

Pre-1.0 versions may break public API freely between minor versions; the `0.x` line is intentionally a stabilization run.

## [Unreleased]

## [1.22.0] - 2026-12-28 - NUKE migration out of preview, `Executes` in the order written, a `[Secret]` hidden in everything a run writes

`tamp migrate nuke` is out of preview. The rest of this release is what it took to get there, the fixes that came out of the December audit of the whole code base, and three changes to read before you upgrade.

**Read before upgrading:**

- **The `Executes` bodies of a target run in the order written** ([#280](https://github.com/tamp-build/tamp/issues/280)). A target that mixes plain code with returned commands can run in another order than in 1.21. See **Changed**.
- **A `[Secret]` is hidden in everything a run writes**, not only in the output of a command that lists it. Text that used to show a secret's value now shows `<Secret:name>`. See **Security**, which also says what is still not hidden.
- **Security scans report more.** A scan that failed is no longer recorded as "completed, 0 findings", OpenGrep findings carry their rule's severity, suppressed findings are no longer counted as active, and a vulnerability nobody has assessed is no longer written as resolved. A gate that passed on 1.21 can fail on 1.22 for a finding that was always there.

**New:**

- **NUKE migration:** `tamp migrate nuke --verify` compiles the migrated build, starts it, and reports every compiler error that no marker accounts for. `tamp mcp` has `compile_diagnostics` and `migration_status`. The [agent playbook](docs/nuke-migration/agent-playbook.md) takes a build from the rewriter's output to green; it was written from two real builds ([NSwag](docs/nuke-migration/dogfood-nswag.md), [NtfyCator](docs/nuke-migration/dogfood-ntfycator.md)). A build that customises the targets of `Nuke.Components` still has those restated by hand.
- **`[Parameter]`** can be a path, a list, or any type made from text ([#366](https://github.com/tamp-build/tamp/issues/366)).
- **A machine with only the .NET 11 SDK** runs a build from `tamp init` or `tamp migrate nuke`, and a build on SDK 11 can drive an older SDK.

### Security

- **On GitHub Actions and Azure DevOps, a secret with several lines was printed in the CI log.** At the start of a run, Tamp tells the CI server to mask the value of a `[Secret]`. It wrote the value as it is into a command that ends at the end of the line. So the first line of a private key, a service-account JSON or a kubeconfig was masked, and every other line was printed as plain text. This happened with every version since 1.0.1, without any call in the build script. It also happened in `GitHubActionsHost.MaskValue` and `AzureDevOpsHost.SetSecretVariable`, in every version. Now the lines are masked one by one, and none is printed.

  - **If a `[Secret]` with several lines was set in a CI run, treat it as known to everyone who can read the logs: replace it, and delete the old logs.** Values with one line were not printed by this, not even with a line break at the end.
  - A value with one line that contains text such as `%0A` or, on Azure DevOps, `%3B` was masked in the wrong form, so the CI server did not hide it. This works now.
  - A `[Secret]` that the build script assigns or computes itself is now masked on the CI server, too.
  - **Azure DevOps:** a secret with several lines no longer sets the variable `TAMP_SECRET_<name>`, which held only its first line. `SetSecretVariable` with such a value now usually fails the step, because the agent refuses it ("Secrets cannot contain multiple lines"). Before, the variable silently got the first line.

- **A `[Secret]` was hidden only after a command had listed it in `Secrets`, and not everywhere.** Now the value of every `[Secret]` member that has one when the run starts is hidden in all of the places below, and so is one that is typed at the prompt. **If your build uses a secret in its own code** (an HTTP call, `Reveal()` in an argument), check old logs, event files, and the folders `.tamp/logs` and `.tamp/cache` (the file `input-hashes.json`) for the value. Delete them, and replace the secret if you find it. These could contain it:

  - the message of an exception that a target throws, for example one that quotes a request: in the event stream (`--events`, `--reporter=json`), in what `[BuildReporter]` reporters send, in trace spans and in `ExecutionRecords`, even when the console showed it hidden;
  - a command that uses the value without listing the secret: in the log, the events, `--dry-run` and `--capture-logs`;
  - the path and the working directory of a command: in trace spans and metrics. The path of a command that agent enforcement blocks: also in `ExecutionRecords`;
  - the reason why `--from` stops at a missing artifact, and the condition that skips a target: in `ExecutionRecords`, the condition also in trace spans;
  - the output of a command that a target starts itself with `ProcessRunner.Execute` or `Run`, without a writer of its own, also in a dry run;
  - the message about a parameter that does not bind, the exception that ends a build before it starts or a `--dry-run`, and an exception from a reporter;
  - the default of a parameter, and the description, the tags and the `Produces` of a target: in `--list`, `--list --format json`, `--help` and `list_targets` of `tamp mcp`;
  - what a target passes to `BuildEvents.Diagnostic`, `Artifact`, `Conformance` and `ServiceReady`;
  - the text an `InputHash` returns, in the events and in `.tamp/cache/input-hashes.json`. If it contains a secret, a SHA-256 hash of it is written now, so a new value still counts as a change;
  - the answers of `tamp mcp`, when it runs on a CI server and a build fails early, or writes the masking commands to standard error.

- **A secret with a double quote in it was printed by `--dry-run`**, even if the command listed it. The quote is printed as `\"`, and `SetProperty` writes it as `%22`; Tamp looked only for the value as it is. These forms are now hidden, and so is the one `DotNetCoverage.Collect` writes. If you have such a secret and printed commands with it, replace it.

- **What you may notice, and what is still not hidden:**

  - You see `<Secret:name>` in more places. If the value of a `[Secret]` is a common word, as in a test setup, that word is hidden wherever it appears.
  - **Every line of a secret with several lines counts as secret.** With a kubeconfig or a `.env` file as `[Secret]`, ordinary lines such as `kind: Config`, `users:` or `NODE_ENV=production` are hidden everywhere in the log, by Tamp and by the CI server. Put only the token or the password into a `[Secret]` where you can.
  - Lines of fewer than six characters are not hidden where they stand alone, because a mask for `{` would hide every brace in the log. The run now prints a warning on standard error if these lines hold more than eight letters or digits together, or if no line of the secret is long enough to be hidden.
  - **On Windows, a secret with non-ASCII characters such as `é` can still reach the log in clear** when the console is not set to UTF-8: Tamp does not recognise it in the output of a tool that prints UTF-8, and the mask command for the CI server contains `?` or another byte instead of the character. Run `chcp 65001` in the same script before the build, or use a secret with ASCII characters only.
  - The hash that is written for an `InputHash` text with a secret in it lets someone find a short or guessable secret by trying values. Do not build an input hash from a secret, and do not publish `.tamp/cache/input-hashes.json` or put it in a cache that others can read.
  - A `[Secret]` that gets its value while a target runs is not hidden until a command lists it. This and the other limits are in the [documentation](docs/wiki/Logging-And-Verbosity.md#secret-redaction).
  - An exception that quotes a secret and would have crashed the build process now ends it with exit code 1 and a message.
  - A secret that is only spaces is no longer registered: it replaced the spaces in the log.

### Changed

- **The `Executes` bodies of a target now run in the order they are written** ([#280](https://github.com/tamp-build/tamp/issues/280)), as the documentation always said and as NUKE does. Before, all code ran first, then async code, then the commands that bodies return. So `.Executes(() => DotNet.Publish(...)).Executes(() => ZipOutput())` made the zip before there was any output. Now a body, and every command it returns, finishes before the next body starts. The same goes for `OnFailureOf` handlers.

  **If your build has a target with more than one `Executes`, and one that returns a command or is async comes before one that is plain code, that target now runs in another order.** The same goes for a body that returns a command before an async one that is only code, and for an async body that returns a command before one that returns it directly. Targets with one `Executes`, or whose bodies are all of one kind, run as before.

  - If you relied on the old order, for example with code that creates a folder for a command above it, move that `Executes` above the command.
  - Code below a command no longer runs when the command fails or is blocked. It used to run first, so it always ran. Set `FailureMode.Continue` on the target if it must run after a failure, or put cleanup in a target with `AssuredAfterFailure()`.
  - If you put `ProcessRunner.Run(...)` into a code body only to get the right order, you can return the command again, and `--dry-run` shows it.
  - `--dry-run` lists commands in the new order as well. Its `[not shown]` line for an async body is now at the place of that body, not at the end of the target. Where an unmet `Requires` keeps one command from being built, the commands of the bodies after it are listed too.

- **The migrated build project now carries its `boilerplate.build-project` marker as an XML comment** above its package references, where before the marker existed only in the report. `--verify` ties an unresolved `using` of a package NUKE brought in transitively to it, and it is reported on every run until the comment is deleted. Deleting it is how the marker is resolved; it is not written back.

### Added

- **A `[Parameter]` can be a path, a list, or any type that can be made from text** ([#366](https://github.com/tamp-build/tamp/issues/366)). Until now only strings, bools, numbers, `DateTime` and enums worked. A build with a parameter of another type compiled and ran, and stopped with "No conversion from string to .." as soon as somebody gave it a value. Builds migrated from NUKE were affected most: NUKE takes all of these.

  - **`AbsolutePath`**. A relative path starts at the directory the build was started in.
  - **Arrays**, such as `string[]`, `int[]` and `AbsolutePath[]`. `--feeds a b` gives two items: a list takes every word up to the next `--flag`, so write targets before it (`tamp Compile --feeds a b`). The environment variable gives one item, and is not split.
  - **`Uri`, `Guid`, `TimeSpan`, `DateTimeOffset`, `DateOnly`, `TimeOnly`, `Version`, `CultureInfo`** and every other type with a `TypeConverter`, also a class of your own. A type with a public static `Parse(string)` works too.
  - For a type that still can't be used, such as `List<string>` or `FileInfo`, the error now says what to declare instead.
  - Nothing changes for parameters that worked before. `tamp migrate nuke` leaves parameters of these types as they are. If you changed one to a `string` for Tamp, you can change it back.

- **`Tamp.Core` has a README on nuget.org** ([#225](https://github.com/tamp-build/tamp/issues/225), [#405](https://github.com/tamp-build/tamp/pull/405) by [Murphyvon](https://github.com/Murphyvon)). The package page showed nothing below the description. It now has a short first build for .NET 10 and .NET 11, and says that a folder outside a Git repository needs a `.tamp` directory. Tamp's other packages that #225 lists still have no README.

- **Docs: an agent playbook for finishing a NUKE migration, and a second dogfood** ([#200](https://github.com/tamp-build/tamp/issues/200), [#201](https://github.com/tamp-build/tamp/issues/201), part of [#58](https://github.com/tamp-build/tamp/issues/58)). The [playbook](docs/nuke-migration/agent-playbook.md) is what to do after `tamp migrate nuke`: what to record from NUKE first, the order to resolve markers in, what to run, and when to stop and ask. The [write-up](docs/nuke-migration/dogfood-ntfycator.md) follows a `Nuke.Components` build to green and says what is missing before the preview label can come off.

- **`tamp mcp` has two read tools for a NUKE migration: `compile_diagnostics` and `migration_status`** ([#199](https://github.com/tamp-build/tamp/issues/199), part of [#58](https://github.com/tamp-build/tamp/issues/58)). An agent can now resolve a marker, compile, and check parity in a loop. Neither tool changes a source file. The JSON is documented in [`docs/agent-first.md`](docs/agent-first.md#the-nuke-migration-loop).

  - **`compile_diagnostics`** runs `tamp migrate nuke --dry-run --verify` and returns the compiler errors, each with the marker that accounts for it or none. It writes `tamp-migration.json` / `.md` and the build's `bin/` and `obj/`. A build that could not be verified, a timeout included, says so and is not reported as a pass. When the check itself could not be made (the tool could not be fetched, or crashed), the status is `not-run`.
  - **`migration_status`** returns the markers still in the source, the last verify result and whether the inputs it records are unchanged since, and the graph-parity diff: per target, what is missing in Tamp, extra in Tamp, or has different edges, and a changed default target. `match` means that no difference was found and nothing unrecognised was met; it is not proof of equivalence, so check against NUKE's own `--help` output. With anything unrecognised the status is `match-with-gaps`. It starts the build under the same check as the other tools.
  - **The text of an error is returned only for a compiler error in a source file of the repository**, there and in `tamp-migration.json` / `.md`. Of any other error the id and the place are, with a fixed explanation for well-known NuGet, MSBuild and SDK errors. Run `dotnet build` to read the rest.
  - **These checks are against accidents, not against a repository that sets out to deceive**: compiling a build project executes its MSBuild targets, analyzers and generators. [`docs/agent-first.md`](docs/agent-first.md#what-these-checks-are-for) says what each one does not cover.
  - **`tamp migrate nuke` stops with exit code `6`** when `tamp-migration.json` can't be read, or when it or `tamp-migration.md` can't be replaced. Both are checked before anything is changed. If a write fails later all the same, of a report or of a build file, the exit code is `6` too, the reports are put back as they were, and the message names the build files that had already been changed.
  - **An unfinished `tamp-migration.*.tmp` that a stopped run left behind** no longer counts as an uncommitted change, and a later run removes it.

- **`tamp-migration.json` records the NUKE target graph** (`nukeGraph`, and a table in `tamp-migration.md`): every target with its `DependsOn`, `DependentFor`, `Before`, `After`, `Triggers` and `TriggeredBy` edges, and the default target, read from the source before the rewrite. It is the graph of the class given to `Execute<T>`, with the targets NUKE's `--help` lists, and the default target is the one in `.nuke/parameters.json` when that sets one. To know which files are the build's source, `tamp migrate nuke` now asks MSBuild to evaluate the NUKE build project (`dotnet msbuild -getItem:Compile`, which runs no target). Later runs on the migrated build keep it. A report written by an earlier version has none; run `tamp migrate nuke --dry-run` on the commit before the migration to get it.

- **`tamp migrate nuke --verify` compiles the migrated build and reports the errors no marker accounts for** ([#198](https://github.com/tamp-build/tamp/issues/198), part of [#58](https://github.com/tamp-build/tamp/issues/58)). After the rewrite it runs `dotnet build` on the build project and adds a `verify` section to `tamp-migration.json` and `tamp-migration.md`: every compiler error, each tied to the `// TAMP-MIGRATE(rule-id)` marker that accounts for it, or to none. The count of errors with no marker behind them (**unflagged**) is the migration's contract metric, "flagged, never guessed".

  An error is flagged in one of three ways, each drawn to under-claim, because a marker that claims too much hides a broken line:

  - **In place:** it starts in the code a marker sits on. A marker above a statement has that statement, not the statements nested in it (the header of a `foreach`, not its body). A marker above a member has the member, not the block bodies of the lambdas in it: above a target, the fluent chain and not what `Executes(() => { … })` runs. Where the marker's rule names a call found in the member (`OnlyWhen`), it has that call and its arguments only. A marker above a type has the attributes and base-list entries its rule names, and nothing else of the type.
  - **At a declaration:** the failing expression is, or hangs off, a member of the same type whose declaration carries a marker that is about the declaration (`GitRepository.Tags` under the marker on the `[GitRepository]` field). Only the start of the receiver chain counts, never an argument, and never a member of another class with the same name.
  - **At the build project:** it is on a non-NUKE `using` that no longer resolves, and the build project carries its marker.

  Nothing else is inferred: a name that cannot be found is not attributed to a kept `using`.

  **Exit codes:** `0` only when the build was compiled, the error list is the whole list, and no error in it is unflagged. `4` when unflagged errors remain. `5` when the build could not be verified: it did not compile at all (no build project, a failed restore, the time limit), or the compiler stopped early and the part of the list it reported has no unflagged error in it. A build without errors is also started: `7` when it does not start, `5` when that could not be told ([#281](https://github.com/tamp-build/tamp/issues/281)). `tamp migrate` passes them through; it no longer mistakes them for a failed `dotnet tool execute`.

  **Every compiler stage is counted.** `csc` stops at declaration errors and never binds method bodies, so a plain `dotnet build` of a freshly migrated build under-reports (65 of 118 errors on the NSwag dogfood). `--verify` hands the compile a small source generator that relays the compilation's full error list through the compiler's SARIF `ErrorLog`. A syntax error still stops the compiler before generators run; the report then says its list is partial (status `incomplete`, exit `5`, unless an unflagged error is already in it).

  **A build with source generators of its own is compiled twice.** A generator cannot see what the other generators of the compile produce, so on its own the relay would report code that a generator completes (a `[GeneratedRegex]` partial method) as broken. The first pass has the compiler write the generated files out; the second hands them back to be compiled in. The report says which happened (`generatedSources`, `generatedSourcesIncluded`), and when the files could not be compiled in it says the counts are an upper bound.

  **The compile does not replace the repository's own build hooks and leaves nothing behind.** The targets file is injected with `CustomAfterMicrosoftCommonTargets`; a value the repository sets for that property is read first and imported. The error log and the generator are set just before the compile, so an `ErrorLog` in `Directory.Build.targets` does not win. Nothing is written into the repository beyond the build's own `bin/` and `obj/`. The compile has 15 minutes (`--verify-timeout <seconds>`); past that the process tree is stopped and the result is exit `5`. A `--root` behind a symbolic link is resolved first, since the compiler reports physical paths.

  **`--dry-run --verify` re-checks a build that is already migrated**: it rewrites nothing, compiles the build as it stands and reads the markers that are in the source now. `--verify` does not compile a NUKE build: a project that resolves a `Nuke.*` package, itself or through a props file, a property or another project, is refused with exit code `5`. The migration report is written before the compile starts and again after it, so a verify that fails leaves the report of the rewrite in place.

  On [NSwag's build](docs/nuke-migration/dogfood-nswag.md): 118 errors, 59 under a marker, 7 flagged at a declaration, 52 unflagged (45 of them in the CI-generation file). The hand count had the same 118.

### Fixed

- **`tamp migrate nuke --verify` no longer passes an error that no marker speaks of** ([#364](https://github.com/tamp-build/tamp/issues/364)). A marker above a statement or a member claimed every compiler error in it, whatever the marker was about. `Log.Information("{A}", Missing.Name)` has a marker for `Log`, so the missing `Missing` was counted as flagged and `--verify` exited with `0`.

  - **Some builds that got exit code `0` now get `4`.** Each of them has an error that no marker says anything about, and the report lists it. Nothing in the migrated code is different; the error was there before.
  - A marker now claims the errors that its own rule leaves behind: the call, name, member or attribute it is about, an argument that Tamp's method takes in another form, a setter that a tool's settings type has with other parameters, and a value whose type is another one now. [ADR 0021](docs/adr/0021-nuke-to-tamp-migration.md) has the details.
  - A marker you wrote yourself, with an id that the mapping doesn't have, claims the names that its text starts with (`Shared.Announce, Other: ...`). One that names nothing claims nothing.
  - A name of NUKE's in the arguments of a call that has a marker, as in `files.ForEach(EnsureCleanDirectory)`, now has a marker of its own. The marker for `ForEach` says what to do with `.ForEach(DeleteDirectory)`.
  - The build is compiled with English compiler messages, whatever the language of the machine, because some of this goes by what they say.

- **`[Solution]` loads the same solution on every machine** ([#385](https://github.com/tamp-build/tamp/issues/385)). With several solutions in the root and no path on the attribute, Tamp takes the first one. That was the first the file system listed, which on Linux is in no particular order: a build could load `Client.sln` on Windows and `Server.sln` on a Linux runner.

  - The first is now the first by file name, with letter case ignored, and a `.slnx` still comes before a `.sln`. That is the order Windows lists them in on an NTFS drive. **A build on Linux or macOS can load another solution than before**: to be sure of one, give the path, `[Solution("Server.sln")]`.
  - On Windows the choice can change in two cases: when the names are told apart only by one of the few letters whose upper case .NET and NTFS disagree on (`µ` is the realistic one), and on a drive that is not NTFS. Give the path where it matters.
  - The solutions in the "found multiple solution files" message, and those that `tamp init` lists, are in the same order everywhere too.

- **`tamp migrate nuke` marks a build's own tool wrappers** ([#356](https://github.com/tamp-build/tamp/issues/356)).

  - A class of the build's own that extends NUKE's `ToolTasks` left compiler errors with no marker, and so did its settings classes (`ToolOptions`, or `ToolSettings` in NUKE 8), the extension methods that set those, and calls such as `AcmeTasks.AcmePush(s => s.SetFile("x"))`. `--verify` exited with `4`. The classes and each use now have a marker (`boilerplate.own-tool`).
  - Nothing of such a wrapper runs until you rewrite it: use Tamp's package for the tool if there is one, or declare the program as a `[FromPath]` or `[NuGetPackage]` `Tool` and write methods that return a `CommandPlan`. The marker says how.

- **`tamp migrate nuke` marks what goes with such a wrapper** ([#360](https://github.com/tamp-build/tamp/issues/360)). Each of these left errors with no marker, and `--verify` exited with `4`:

  - A class of the build's own that extends NUKE's `Enumeration`, and each place that uses a value of it as text (`boilerplate.own-enumeration`). Make it an enum, or a static class of `const string` fields. The text of an enum is the member's name, where NUKE's was the `Value`. The `Configuration` of NUKE's template is still replaced with Tamp's.
  - A call of a `Tool` that came from `ToolResolver` (`injection.tool-call`): write `Acme.Plan("push")`.
  - A method for the settings of any tool (`where T : ToolOptions`), and Serilog's levels in `[LogLevelPattern]` and `[DefaultLogLevel]`. The markers that were there now say what to do instead.

- **`tamp migrate nuke` no longer deletes a `Configuration` class of the build's own** ([#363](https://github.com/tamp-build/tamp/issues/363)). A class `Configuration : Enumeration` with only `Debug` and `Release` was taken for the one that `nuke :setup` writes, and replaced with Tamp's, also when `Enumeration` was a class of the build itself.

  - `--verify` could still exit with `0`: a build that only printed the value, or passed it on, compiled with Tamp's `Configuration` and gave another text. **If you migrated such a build with an earlier version**, put the class back.
  - Such a class now stays as it is, with everything that uses it. Where Tamp needs its own type, as in `SetConfiguration(Configuration.Debug)`, the compiler says so: write `Tamp.Configuration.Debug`.
  - Where the build project references another project, the marker for the replaced class now says to put it back if its `Enumeration` came from there.
  - A `Configuration` of the build's own that is imported from a namespace is ambiguous with Tamp's. That error now has a marker (`boilerplate.own-configuration`).

- **`tamp migrate nuke` says when a build's Serilog output is lost, and marks the rest of Serilog's names** ([#363](https://github.com/tamp-build/tamp/issues/363)).

  - NUKE set Serilog's `Log.Logger`; Tamp doesn't. A build with a reference to Serilog of its own compiled, `--verify` exited with `0`, and nothing it logged was printed. Such a build now has one marker on its class (`logging.serilog-logger`), in place of one at each call. **If you migrated such a build with an earlier version**, add `Log.Logger = new LoggerConfiguration().WriteTo.Console().CreateLogger();` to its constructor, and a reference to `Serilog.Sinks.Console`.
  - In a build without such a reference, only calls such as `Log.Information("...")` were marked. `Log.Write`, `Log.Logger`, `ILogger`, `LogEventLevel` and Serilog's other names were left as errors with no marker, and `--verify` exited with `4`. They now have one (`logging.serilog-names`).

- **`tamp migrate nuke` makes a `[Secret]` of any type a `Secret`** ([#369](https://github.com/tamp-build/tamp/issues/369)). A `[Parameter] [Secret] readonly int Pin` kept its type under a marker that said "The field is now a Secret", and the migrated build didn't start.

  - The field is a `Secret` now, and its marker says how to make the type from it (`int.Parse(Pin.Reveal())`). Each use has a marker of its own (`injection.secret-use`), because some uses still compile and then get `<Secret:Pin>` in place of the value.
  - For a `[Secret]` property, which is left as written, the marker no longer says that it is a `Secret`. It says that the build doesn't start until the property is changed.

- **`tamp migrate nuke --verify` no longer passes a build that stops before its first target because of its `[Solution]`** ([#381](https://github.com/tamp-build/tamp/issues/381)). With several solutions below the root and none in it, with none at all, or with a path that isn't there, it said "compiles and starts" and exited with `0`.

  - Such a build now exits with `7` (`does-not-start`), and the report has Tamp's message. Give the attribute the path: `[Solution("src/App.sln")]`.
  - The check ran the build with `--list`, which passes over injected members that can't be filled in. It now runs it with `--plan` as well, which runs no target either.
  - A build with another injected member that can't be filled in, such as a `[FromPath]` tool that isn't on this machine, still exits with `0`. The summary, the report and `compile_diagnostics` (`start.notChecked`) now name the member.

- **`tamp migrate nuke` says where a secret's value no longer arrives** ([#375](https://github.com/tamp-build/tamp/issues/375)). In both cases `--verify` exits with `0`, as before:

  - A `string` secret used in text or as an `object`, such as `$"{Token}"` or `Token.Equals("x")`, compiles and gets `<Secret:Token>` instead of the value. Each statement with such a use now has a marker (`injection.secret-use`). Write `.Reveal()` where the value is needed.
  - NUKE reads secrets from `.nuke/parameters.json` and the files of its profiles. Tamp doesn't, so such a secret had no value after the migration. The marker on the field now names the file, and says where to put the secret. The tool doesn't decrypt or show the value.
  - **If you migrated a build with an earlier version**, a second run doesn't add these markers. Look at the uses of each secret yourself.

- **`tamp migrate nuke`: the root directory that a script gives, and lock files** ([#393](https://github.com/tamp-build/tamp/issues/393)).

  - **`[Solution]`:** where `--root` or `NUKE_ROOT` is given, NUKE reads the `.nuke/parameters.json` in that folder only. The tool no longer writes the solution's path from the migrated folder into `[Solution]` then. `injection.solution-file` says why. Tamp then takes the first solution in the root folder. Where there is none and several are below it, the build stops until you write the path, and `--verify` exits with `7` where it was `0`.
  - **More spellings are found:** `-root`, and the variables `ROOT` and `NukeRoot`. They count only where NUKE gets them, such as `export ROOT=..` or `$env:ROOT = ..`, and not for a variable of the script.
  - **`packages.lock.json`** of the build project still has NUKE's packages after the migration, and a restore in locked mode fails with `NU1004`, sometimes only in CI. The report now says so (`boilerplate.lock-file`): run `dotnet restore --force-evaluate` and commit the file. `--verify` says the same.
  - **`goto case X;`** with a name that only NUKE had: the compiler's second error for it, that control falls through, is now under the marker too, and `--verify` no longer exits with `4` for it.

- **`tamp migrate nuke`: four smaller gaps** ([#383](https://github.com/tamp-build/tamp/issues/383)).

  - **A parameter named like a switch of Tamp's own**, such as `[Parameter] readonly string List;`, now has a marker (`injection.parameter-switch`). `--list x` lists the targets and runs nothing, and `--skip x` skips a target. The marker says what the switch does and which other `Name` to give the parameter. The other markers no longer advise that switch.
  - **`null` in the file of a NUKE profile** hides the value of the default file. `injection.parameters-file` now names the profile: its runs had the default in code.
  - **A label named like a member of NUKE's build class** (`Continue:` and `goto Continue;`) no longer gets a marker.
  - **A root directory from `--root` or `NUKE_ROOT`** in `build.sh`, `build.cmd`, `build.ps1` or a CI file is now in the report and in the marker on the build class (`boilerplate.root-directory`), as it is written there. Tamp has neither of the two. The CI files are those in `.github/workflows` and the usual ones in the root folder, such as `azure-pipelines.yml`.
  - None of this changes the exit code of `--verify` for a build that compiled with NUKE. **If you migrated a build with an earlier version**, a second run doesn't add the markers. Look for parameters with the name of a switch in `tamp --help`, and for `--root` in what starts the build.

- **`tamp migrate nuke` says when `RootDirectory` is another folder in Tamp** ([#382](https://github.com/tamp-build/tamp/issues/382)). NUKE's root is the folder with `.nuke`. Tamp's is the nearest folder above the build with `.git`, `.tamp` or a solution. They differ for a build in a subfolder of a repository, and where a solution is in the build's folder or between that and `.nuke`. Every path from `RootDirectory` was then another one, and `--verify` exited with `0`.

  - The build class now has one marker (`boilerplate.root-directory`) with both folders and what to do. It doesn't change the exit code of `--verify`.
  - **If you migrated a build with an earlier version**, print `RootDirectory` and compare it with the folder that has `.nuke`. A second run doesn't add the marker.

- **`tamp migrate nuke` says when a value in `.nuke/parameters.json` is lost** ([#377](https://github.com/tamp-build/tamp/issues/377)). NUKE reads parameters from this file and from `.nuke/parameters.<profile>.json`. Tamp doesn't, so such a parameter had only its default after the migration. Nothing said so, and the report said to delete `.nuke/`.

  - Each parameter with a value there now has a marker (`injection.parameters-file`). It names the file, and the switch and the environment variable that Tamp reads.
  - `nuke :setup` writes the path of the solution into this file. The tool now writes it into `[Solution]`, as in `[Solution("src/App.sln")]`: without it, Tamp could load another solution. Where the path can't be used, for example because a profile has another one, a marker says why (`injection.solution-file`).
  - The report lists the other names in these files (`boilerplate.parameters-file`), such as `Skip` and `Verbosity`, with what Tamp has for each. It says to move the values before you delete `.nuke/`. Except for the path of the solution, no value is read or shown.
  - `--verify` still exits with `0`. **If you migrated a build with an earlier version**, check these files before you delete them: a second run says that they have values, but doesn't add the markers.

- **`tamp mcp` on Windows: a build that is stopped gets its whole grace period on a busy machine too** ([#358](https://github.com/tamp-build/tamp/issues/358)). When a `run_target` was cancelled, or the client went away, `tamp mcp` had 5 seconds to send Ctrl+C to the build, through a second process. If that process took longer to start, the build was killed at once and its cleanup targets did not run.

  - The grace period now begins when Ctrl+C has been sent. Sending it may take as long as the grace period does (15 seconds by default). Only after that is the build killed without it. So on Windows a stop can take up to twice as long as before, if the build does not react.
  - `run_target` said "interrupted, and killed" for a build that was never interrupted. It now says that this could not be done.
  - After a build was killed, `get_result` answered "run_target first". It now gives the exit code of that run and what it said, on every OS. The same goes for a run that ended without a result for the target for another reason, such as a build that does not compile.
  - Nothing to do after upgrading. Linux and macOS, and `tamp <target>` in a terminal, were not affected by the missing grace period.

- **`tamp migrate nuke` marks a build's own CI generators and build attributes** ([#352](https://github.com/tamp-build/tamp/issues/352)).

  - A class of the build's own that extends one of NUKE's CI generators (`class MyActionsAttribute : GitHubActionsAttribute`), or a step, job or trigger of one, left compiler errors with no marker, and `--verify` exited with `4`. The class and each use now have one (`boilerplate.own-ci-generator`). Tamp doesn't generate CI configuration, so what the class changed, such as an overridden `GetJobs`, is no longer applied: keep the pipeline file NUKE wrote and make such changes there.
  - The same goes for a class that extends any other attribute of NUKE's, such as `BuildExtensionAttributeBase` with `IOnBuildCreated`, or `ShutdownDotNetAfterServerBuildAttribute` (`boilerplate.own-build-attribute`). Tamp calls no such hook: move what the build needs into a target or the constructor.
  - For a build project with one entry in `<TargetFrameworks>`, the report said that it has several target frameworks and that its source is therefore not known for certain. The project is now evaluated for that one framework, so a comparison of the target graphs is no longer held up by this.

- **Merging SARIF keeps findings whose file is given by `index` only** ([#343](https://github.com/tamp-build/tamp/issues/343)). A scanner may write a location as a position in the run's `artifacts`, without a `uri`. `SarifMerge.CombineDistinct` and `SarifDedup.Distinct` took all such files for the same one, so of two findings with the same rule, line and column in different files, only one was left. They now look up the file. `SarifDiagnostics.Map`, which left out the location of such a finding, does the same.

  **If you merge the SARIF of a scanner that writes locations this way**, expect more findings after upgrading, in `sast.sarif` and in what is sent to DefectDojo. They were there before and were not counted. OpenGrep and Roslyn, the two that `SecurityScan` merges by default, write the `uri` and are not affected.

- **Merging SARIF keeps findings in different directories, archives and logical locations apart** ([#350](https://github.com/tamp-build/tamp/issues/350)). `SarifMerge.CombineDistinct` and `SarifDedup.Distinct` took these for one finding if rule, line and column were the same, and dropped all but one:

  - **The same relative path below two roots.** Trivy run in `api/` and in `web/` writes `Dockerfile` for both, and says in `originalUriBaseIds` where each one is. They are now two files where the runs show that they are in different places, or where one tool uses two `uriBaseId`s. Scanners that give no base, or only its name as OpenGrep and Semgrep do, still match the others.
  - **Logical locations given by `index` only**, into the run's `logicalLocations`. The name is now looked up.
  - **The same path in two archives**, where the location has the `index` of the nested artifact.

  **If you merge such reports**, expect more findings after upgrading. They were there before and were not counted. `sast.sarif` with OpenGrep and Roslyn, the default of `SecurityScan`, does not change. **If you merge reports of one repository from checkouts at different paths** (two CI machines, or a container and its host), a finding in both is now counted twice when the scanner writes `originalUriBaseIds`. Remove that member from the runs before merging to match them again.

- **Azure DevOps: `UploadArtifact` publishes an artifact, and long messages arrive whole** ([#247](https://github.com/tamp-build/tamp/issues/247)).

  - `AzureDevOpsHost.UploadArtifact(path)` only attached the file to the log of the task. It now publishes a build artifact named after the file or directory; the new `UploadArtifact(path, artifactName)` lets you choose the name. **If you call it**, new artifacts appear on your runs, and the files are no longer in the log download. In a classic release, Azure Pipelines refuses the command.
  - `LogWarning` and `LogError` with a message of several lines showed only the first line in the issue. The whole message is now there, and `%0A` or `%5D` as text in it stays as it is.

- **GitHub Actions: `SetVariable` says so when `GITHUB_ENV` is missing** ([#247](https://github.com/tamp-build/tamp/issues/247)). It printed the old `::set-env` command, which the runner refuses and fails the step for. It now throws an exception that names the cause. This can only happen where `GITHUB_ENV` does not arrive, such as in a container that a step starts itself.

- **`AssertNotStale` and `CheckStaleness` no longer fail at random** ([#247](https://github.com/tamp-build/tamp/issues/247)) with "git rev-list returned non-numeric output: ''". The answer of git was sometimes taken before it had been read: on Linux in 7 of 100 calls in a test, and always when the build kept the thread pool busy.

- **`[NuGetPackage]` recovers from a failed install** ([#247](https://github.com/tamp-build/tamp/issues/247)). When `dotnet tool install` failed or was interrupted once, every later run stopped with "Could not locate executable … Set ExecutableName explicitly", until you deleted the directory below `.tamp/temp/nuget-tools`. The install is now tried again, also where such a directory is left from before. Two builds that install the same tool at once no longer disturb each other.

- **`--plan` shows what `--skip` and `--skip-deps` leave out** ([#317](https://github.com/tamp-build/tamp/issues/317)). It listed those targets as if a run would start them. They are now marked `[skipped]` with the reason, as in `--dry-run`, and have the `skipped` field in `--plan --format json`.

- **Windows: a secret that another program stored as UTF-8 is read correctly** ([#247](https://github.com/tamp-build/tamp/issues/247)). If it had an even number of characters, the build got Chinese characters instead of the value, and the login failed. Values stored with `cmdkey` were not affected. The one exception: a value in UTF-16 that has no ASCII character, but whose bytes all happen to be printable ASCII, is now read as UTF-8. That takes a value of only a few Chinese, Japanese or Korean characters; put such a value in the environment variable.

- **`[Solution]` reads a `.slnx` with backslashes in project paths on Linux and macOS** ([#247](https://github.com/tamp-build/tamp/issues/247)). `src\Foo\Foo.csproj` became a project named `src\Foo\Foo` with a path that does not exist. `.sln` files were not affected.

- **The help links of the analyzer rules TAMP002 to TAMP007 lead somewhere** ([#247](https://github.com/tamp-build/tamp/issues/247)). The six pages did not exist. They are now in [docs/analyzers](https://github.com/tamp-build/tamp/tree/main/docs/analyzers), and the link of the version you have installed works too.

- **A build on SDK 11 can use an older .NET SDK** ([#336](https://github.com/tamp-build/tamp/issues/336)). `DotNet.Build` from `Tamp.NetCli.V8`, `V9` or `V10`, where a `global.json` selects that SDK, failed with `MSB4062` or `MSB4061`. `dotnet run` of SDK 11, which starts the build, points `MSBuildSDKsPath` and `MSBuildExtensionsPath` at its own directories, and every command of the build inherited them. The build now removes them when it starts. Builds that run on SDK 10 were not affected.

  - **If you set the two variables to `""` in your targets** to get around this, you can remove that.
  - Values that you set yourself, in the shell or for a command, are kept. This needs the new version of the `tamp` tool, too: with an older one, or with `dotnet run --project build`, a value from the shell that names the directory of an installed SDK is removed. Set it in the `EnvironmentVariables` of the command then.

- **`DotNetCoverage.Collect` fails when it could not collect anything because of a long path on Windows** ([#337](https://github.com/tamp-build/tamp/issues/337)). If `dotnet-coverage` is installed at a path that is too long for its profiler, it writes an empty file and exits 0. With `[NuGetPackage]` this happens when the path of the repository has more than about 88 characters. The target passed without coverage.

  **If a target now fails with "collected nothing"**, its coverage was empty before, too. Use a shorter path for the repository, or install the tool with `dotnet tool install --global dotnet-coverage` and set `UseSystemPath = true` on its `[NuGetPackage]`.

- **DefectDojo and Dependency-Track now get everything the scanners wrote** ([#252](https://github.com/tamp-build/tamp/issues/252)). `SecurityPush` read each file and sent what `Tamp.Sarif` and `Tamp.Sbom` had a property for. The rest was missing on the server, while the files in `artifacts/security/` had it: rule `help`, fixes, code flows and related locations of findings; supplier, publisher, authors, `cpe`, copyright, external references and `metadata.tools` of an SBOM. `sast.sarif` had lost the same on disk.

  - **The CVE and Trivy reports** are sent as they are on disk.
  - **`sast.sarif` and the SBOM**: both packages now keep members they do not know, in the new `AdditionalProperties` of each record, and write them back. This also applies to your own code that uses `SarifReader`, `SarifMerge` or `SbomReader`.
  - Most of a SARIF `invocation` (command line, environment, account) is still left out of `sast.sarif`, on purpose. **If you replaced osv-scanner or Trivy** with a scanner that writes invocations, they now reach DefectDojo in its file. [What is sent](https://github.com/tamp-build/tamp/blob/main/docs/security-chain.md#what-is-sent).
  - **In DefectDojo**, a finding with code flows gets a longer description, and may then be taken for a new finding while the old one is closed. OpenGrep, Roslyn, Trivy and osv-scanner do not write them as this pipeline runs them.

- **A vulnerability nobody has assessed is no longer written as resolved** ([#253](https://github.com/tamp-build/tamp/issues/253)). In a CycloneDX BOM, `analysis.state` is optional. On .NET 10, `SbomReader` read an analysis without it as `Resolved`, and `SbomWriter` and the upload to Dependency-Track then said `"state": "resolved"`. On .NET 11 it became `in_triage`. Now `State` is `InTriage` on both, and no state is written that was not there. The new `StateRaw` is null when there is none. The severity of a rating (`SeverityRaw`) and the `id` of a vulnerability are treated the same.

  - **If your build writes BOMs with VEX data through `SbomWriter` on .NET 10**, check those files, and whatever read them, for vulnerabilities marked resolved that nobody resolved. The SBOMs that dotnet-CycloneDX and Syft make have no such data, and Dependency-Track 4 does not take it from an uploaded SBOM.
  - `new CycloneDxVulnerabilityAnalysis()` without a `State` is now written without one, too. Set `State` if you want `in_triage`.
  - `BomFormat`, `SpecVersion`, `Type`, `Name` and the other texts with a default were null on .NET 10 when the JSON did not have them. They now have the default on both.

- **The recipe for the Roslyn security scan also scanned test projects** ([#255](https://github.com/tamp-build/tamp/issues/255)). `ErrorLog` was set in `Directory.Build.props`, where MSBuild does not know yet that a project is a test project. **If you copied it from Tamp's repository**, move the `PropertyGroup` with `ErrorLog` to `Directory.Build.targets`. Findings in test projects then disappear from the SAST report, and DefectDojo closes them.

- **`tamp mcp`: `get_log` finds the captured log, and a target that starts with `-` is refused** ([#242](https://github.com/tamp-build/tamp/issues/242)).

  - `get_log` looked for the log below the directory where the `tamp` tool is installed, or else below the current directory. When the server was started in a subdirectory of the repository, it answered that there was no captured log although the file was there. It now looks below the root that the build reports.
  - A `target` value that starts with `-` was taken for an option. `run_target` with the target `--allow-side-effects` ran the default target with side effects allowed, although `allowSideEffects` was false. `run_target` and `plan` now refuse such a value, and `/?`, with an error that names it, and start nothing. If you passed options this way, that no longer works; to permit side effects, set `allowSideEffects`.

- **`DotNetCoverage.Collect` passes the inner command its arguments unchanged** ([#258](https://github.com/tamp-build/tamp/issues/258), [#263](https://github.com/tamp-build/tamp/issues/263)). `dotnet-coverage` took every inner argument that is also an option of its own. `Collect(tool, DotNet.Test(s => s.SetSettings("x.runsettings")))` ran the tests without the runsettings file and used it as coverage settings; an inner `--output` became the coverage file, or stopped the run when both were set; `--nologo` and a second `--` disappeared. The inner command now follows a `--`.

  - **Quotes and trailing backslashes arrive too.** `SetProperty("NoWarn", "A;B")` inside `Collect` failed with `MSB1006`, and `SetResultsDirectory(@"C:\out\")` ran into the next argument. In logs and `--dry-run` you see these with extra backslashes, as `dotnet-coverage` needs them.
  - **If you passed coverage options as inner arguments**, for example an `--output` meant for `dotnet-coverage`, set them on `Collect` itself (`SetOutput`, `SetSettings`).
  - An inner command with a space in its path and no arguments now fails with a message that says why. `dotnet-coverage` splits it at the space, so `C:\Program Files\…` could not start. If you used that to pass `"dotnet test"` as the executable, put `test` in the arguments.

- **`CoverageFormat.Lcov` is refused** ([#263](https://github.com/tamp-build/tamp/issues/263)). `dotnet-coverage` cannot write LCOV: `Merge` failed, and `Collect` succeeded but **wrote a binary `.coverage` file under the name you gave**. Both now throw, and the member is marked obsolete, which is a compiler warning. For LCOV, convert a Cobertura report with `Tamp.ReportGenerator.V5`, or collect with `Tamp.Coverlet.V6`.

- **`Tamp.NetCli.V11` no longer puts NuGet API keys on the command line** ([#259](https://github.com/tamp-build/tamp/issues/259)). `DotNet.NuGetPush` passed them as `--api-key` and `--symbol-api-key`, where other users of the machine and process audit logs can see them. They are now in the environment of the `dotnet` process, as `NUGET_API_KEY` and `NUGET_SYMBOL_API_KEY`, and still redacted in logs. `--dry-run` shows them, redacted, under `env:`.

  **If you use `Tamp.NetCli.V11` with an SDK 10.0.1xx or 10.0.2xx**, for example because of a `global.json`, change to `Tamp.NetCli.V10`: those SDKs ignore the variables, and the push fails with `401`, or uses a key from `NuGet.Config` if there is one. `V8`, `V9` and `V10` are unchanged. [Details](https://github.com/tamp-build/tamp/blob/main/docs/wiki/Tamp-NetCli.md#key-handling).

- **`tamp` no longer writes a line of its own to standard output** ([#238](https://github.com/tamp-build/tamp/issues/238)). Every build started with `tamp: dispatching to …/Build.csproj`, so `tamp --list --format json | jq .` and `tamp Ci --reporter json` failed on the first line. The line is now written to standard error, and only if that is a terminal. In CI logs and in captured output it is gone.

  **If a script skips the first line of what `tamp` prints**, remove that. A warning from compiling the build project can still come before the JSON, because `dotnet run` prints it to standard output: fix the warning, or compile first with `dotnet build build`.

- **`tamp migrate` works on its first run in CI, and `--help` and `--version` are its own** ([#239](https://github.com/tamp-build/tamp/issues/239)).

  - With an SDK 10.0.1xx or 10.0.2xx and nobody to answer, the first run stopped with "Tool package download needs confirmation". `tamp` now confirms the download itself if its input or output is redirected or `CI` is set. At a terminal, those SDKs still ask.
  - `tamp migrate --help` printed the help of `dotnet tool execute`, and `--version` was an error. All arguments now reach the migration tool.
  - Any failure was blamed on the SDK: "needs the .NET 10 SDK", also on that SDK, for example without a network. This is now said only on an older SDK. The advice there, to install `Tamp.Migrate` with the older SDK, never worked and is gone. If a `global.json` chooses the older SDK, run `tamp migrate nuke --root <repository>` from a directory outside the repository.

- **A build from `tamp init` runs where only the .NET 11 SDK is installed** ([#240](https://github.com/tamp-build/tamp/issues/240)). `build/Build.csproj` targets `net10.0`, so on such a machine it compiled and then stopped with "You must install or update .NET to run this application", exit code 150. `tamp init` now adds `<RollForward>Major</RollForward>`. Where .NET 10 is installed, the build still runs on it. **Existing repositories are not changed**: add that line to the `<PropertyGroup>` with `<TargetFramework>` in `build/Build.csproj`.

- **A build from `tamp migrate nuke` runs where only the .NET 11 SDK is installed** ([#332](https://github.com/tamp-build/tamp/issues/332)). It stopped there like one from `tamp init`, with exit code 150. The migration now adds `<RollForward>Major</RollForward>` to a build project for `net10.0`, also when it had an older framework before. It adds nothing if the project, or a file it imports, sets `RollForward`, or if the build is for `net11.0`. **A build that you migrated with an earlier version is not changed**, also not by another run: add the line to the `<PropertyGroup>` with `<TargetFramework>` in the build project.

- **`tamp migrate nuke --help` prints the help** ([#332](https://github.com/tamp-build/tamp/issues/332)). `--help`, `-h` and `--version` were unknown options after `nuke`, exit code 2. They now work there as they do without `nuke`, and nothing is migrated.

- **`tamp migrate nuke` handles attributes of your own that extend one of NUKE's** ([#346](https://github.com/tamp-build/tamp/issues/346)). `class FeedAttribute : ParameterAttribute` left compiler errors that nothing in the build explained, because Tamp's attributes are sealed. The same went for your own `[Solution]`, `[Secret]`, `[GitRepository]`, `[NuGetPackage]`, `[PathVariable]` and the other attributes with which NUKE sets a member.

  - An attribute that changes nothing, or only passes a text on, is replaced where you use it: `[Feed]` becomes `[Parameter("The feed")]`, and the class is removed.
  - Any other gets a marker, on the class and on each use, that says what Tamp has instead. **If you migrated such a build with an earlier version**, change it by hand: extend `ValueInjectionAttribute` for a value that is computed.

- **`tamp migrate nuke --verify` and `tamp mcp` with `<TargetFrameworks>`** ([#346](https://github.com/tamp-build/tamp/issues/346)). A build project with that property, even with one entry, was never started: `--verify` ended with exit code 5, and the tools of `tamp mcp` refused it.

  - One entry is now started like a `<TargetFramework>`.
  - **With several entries, `--verify` now exits with 7 if the build compiles.** The message names the `--framework` that `dotnet run` needs. `tamp` does not pass one, so use a single `<TargetFramework>` in the build project. `tamp mcp` still refuses such a project, and says the same.

- **`tamp migrate nuke` no longer marks or rewrites members of another package's types** ([#346](https://github.com/tamp-build/tamp/issues/346)). `repo.Tags`, with `repo` a `Repository` of LibGit2Sharp, got a marker that said Tamp's `GitRepository` has no `Tags`. Where the type of the value is written in the code and is not NUKE's, such a member is now left alone. If the type can't be told, as in `var x = client.Get()`, the marker is still there.

- **`tamp migrate nuke --verify` no longer passes a build that it compiled without part of the repository's settings** ([#326](https://github.com/tamp-build/tamp/issues/326)). `--verify` is new in this version (see Added), so this affects only builds of `main`. If MSBuild could not evaluate the build project, for example because a file named in `CustomAfterMicrosoftCommonTargets` imports one that is missing, verify compiled without those targets. A source file that they add was then not compiled, and its errors were not reported: exit code 0 was possible. This is now "not verified", exit code 5, with MSBuild's error.

- **`tamp migrate nuke`: a build with an `Execute<T>` of its own, and `global::Build.IsLocalBuild`** ([#311](https://github.com/tamp-build/tamp/issues/311)). Both did not compile after the migration, and nothing in the build said why.
  - If the build class declared a method `Execute<T>`, every `Execute<Build>(x => x.Compile)` was taken for a call of it, and stayed as it was. It is now converted when your method can't take that call, left alone when it can, and marked when the files don't say.
  - `IsLocalBuild` and `IsServerBuild` were converted on `Build` outside the build class, and not on `global::Build`, `My.Namespace.Build` or an alias. They are now.

- **`tamp migrate nuke` keeps two more kinds of file as they are** ([#311](https://github.com/tamp-build/tamp/issues/311)). In a file with a UTF-8 byte order mark and some bytes that are not UTF-8, each of those bytes was replaced by the character U+FFFD, also in lines the migration did not change. **If you migrated such a file, compare it with the version before the migration.** In a file whose lines end with CR only, the added lines ended with LF.

- **`tamp migrate nuke` leaves alone what is yours and only has the name of something of NUKE's** ([#311](https://github.com/tamp-build/tamp/issues/311)). A method such as `DeleteDirectory` or `CreateOrCleanDirectory` on a class of your own, or a property `AllProjects`, was rewritten, and the build no longer compiled. A `JobId` or `ServerUrl` of your own, your own `ForEach`, `When` or `[CI]`, `Parallel.ForEach`, and a member read through `.First()` or `t.Item2` got a marker that asked for work where there was none. All of these now stay as written, without a marker.

- **`tamp migrate nuke` converts `NukeBuild` where it is used as a type** ([#311](https://github.com/tamp-build/tamp/issues/311)). `where T : NukeBuild`, `typeof(NukeBuild)` or a parameter of that type did not compile after the migration, and nothing in the build said why. They become `TampBuild`. In an `Execute<T>` wrapper of your own, the call to NUKE's is marked.

- **`tamp migrate nuke`: names written in full, and components by an alias** ([#311](https://github.com/tamp-build/tamp/issues/311)). The marker on `Nuke.Common.Tools.DotNet.DotNetTasks.DotNetBuild` or `Nuke.Common.NukeBuild` said that Tamp has no counterpart. It now names the counterpart, and `Nuke.Common.NukeBuild.RootDirectory` is converted. A target reference such as `DependsOn<Cp>(x => x.Compile)`, with `Cp` an alias of `ICompile`, is converted too; its marker said that Tamp does not ship that component.

- **`tamp migrate nuke`: build projects that did not restore after the migration** ([#311](https://github.com/tamp-build/tamp/issues/311)).

  - With `xmlns="http://schemas.microsoft.com/developer/msbuild/2003"`, the project kept `Nuke.Common` and got an `<ItemGroup xmlns="">` that MSBuild refuses. It is now migrated like any other. **If an earlier version left that in your project**, run the migration again.
  - An old framework in `TargetFrameworks`, or in a `Directory.Build.props`, stayed. In a list it is now replaced. For one from a `Directory.Build.props`, the build project gets a property of its own, and the shared file is not changed. `RollForward` is added in these cases too.

- **`tamp migrate nuke` changes nothing when it can't write every file** ([#311](https://github.com/tamp-build/tamp/issues/311)). A read-only file stopped it part-way, with some files migrated and others not. It now checks first, names every file that is in the way, and exits with code 6 as before.

- **`tamp migrate nuke` no longer loses comments and stray bytes** ([#311](https://github.com/tamp-build/tamp/issues/311)). A comment among the arguments of an attribute that the migration changes is now kept, on a line above the member. In a UTF-16 file, a last byte that is not part of a character stays.

- **`tamp migrate nuke` marks a redeclared target in a finished build too** ([#311](https://github.com/tamp-build/tamp/issues/311)). A build that is already Tamp's and has a `new Target Zip` in an interface that inherits a `Zip` does not start. A run on it said nothing.

- **`migration_status` counts the targets of a generic base class of your own** ([#300](https://github.com/tamp-build/tamp/issues/300)). For `class Build : BuildBase<Build>`, it said that the comparison with NUKE's targets was incomplete because `BuildBase` is not in the source, although it is. `migration_status` is new in this version (see Added), so this concerns you only if you built Tamp from `main`.

- **`tamp migrate nuke` works with a link in the build directory that leads nowhere** ([#311](https://github.com/tamp-build/tamp/issues/311)). It stopped with an unhandled exception and migrated nothing. The rest is now migrated, and the console and the report name the link. If what it led to is code of the build, restore it first and migrate then.

- **`tamp.sh` and `tamp.cmd` restore the tool manifest on every run** ([#242](https://github.com/tamp-build/tamp/issues/242)). They restored once and left a file, `.config/.tamp-tools-restored`. After that, a new `dotnet-tamp` version in `.config/dotnet-tools.json`, another user, or WSL beside Windows on the same checkout got `Run "dotnet tool restore"`. Restoring again takes a few tenths of a second and no network. Its report no longer goes to standard output.

  **Existing scripts are not changed.** To get the new ones, delete `tamp.sh`, `tamp.cmd` and `.config/.tamp-tools-restored`, run `tamp init` in an empty directory and copy the two scripts from there.

- **Smaller fixes to the `tamp` command** ([#242](https://github.com/tamp-build/tamp/issues/242)):

  - `tamp init` checks for every file in the way before it writes one. It could write `build/Build.cs` and then refuse because of `build/Build.csproj`.
  - `tamp init <directory>` with a directory that does not exist, and an invalid address in `TAMP_INIT_FEED_URL`, ended in an unhandled exception. The first is now an error with exit code 64, the second a note, and the version of the CLI is used.
  - `tamp --help` is about the command you installed, `tamp` or `dotnet tamp`, with its own package name. It said that `-v` means verbose; that is `--verbose`.
  - **`tamp --version` prints the package's version**: `tamp 1.21.2`, not `tamp 1.21.2.0`.
  - When a package needs a newer Tamp (NU1605), the message names the Tamp packages your build project references. It always said `Tamp.NetCli.V10`.

- **`--enforce=agent` also covers failure handlers and commands a target starts itself** ([#245](https://github.com/tamp-build/tamp/issues/245)). Without `--allow-side-effects`, side-effectful work is denied. Two kinds were not: the `OnFailureOf` handlers of a failed target, which also ran when that target had itself been denied, and commands that a target's code started with `ProcessRunner.Execute`, `Run` or `Capture`, or with `ManagedProcess`. They are now denied like a command the target returns, with a `gate.evaluated` event. `tamp mcp`'s `run_target` uses the same enforcement. Without `--enforce=agent` nothing changes.

  - **If a target now stops with `BLOCKED`**, it was running a command that publishes, deploys or uses a secret. Pass `--allow-side-effects` (`allowSideEffects` in `run_target`) if that is intended.
  - In target code the denied call throws the new `CapabilityDeniedException`. `BuildEvents.ToolInvoked` throws it too, so call it before you start a process, not after.
  - **Work that is not a command**, such as an HTTP client or an SDK, is still covered only by `.Capability(CapabilityTier.SideEffectful)` on the target. Check that your failure handlers have it. [What the gate covers](https://github.com/tamp-build/tamp/blob/main/docs/agent-first.md#capability-tiers--correct-by-default).

- **A component target implemented explicitly is one target, not two** ([#312](https://github.com/tamp-build/tamp/issues/312)). A build class with `Target IPack.Pack => ...` got `Pack` and a second target with the interface's full name, such as `Tamp.Components.IPack.Pack`. `--list` showed both, and one build could run the same body twice: when one target depended on each, or as a failure handler. With `.Default()` on it the build did not start at all. Now there is only `Pack`. **If you used the long name**, on the command line or in `DependsOn("...")`, write `Pack`.

- **`tamp mcp` says so when the build fails** ([#322](https://github.com/tamp-build/tamp/issues/322), [#237](https://github.com/tamp-build/tamp/issues/237)). `list_targets`, `describe_target` and `plan` ignored the build's exit code. `plan` for a target that does not exist, or for a build that fails before it prints anything, answered with an empty text and no error. They now return an error object with the exit code and what the build wrote to standard error, cut in the middle when it is long.

  - **Output that is not the expected JSON is an error too.** Text a build prints before or after the JSON is now left out; it used to be returned with it.
  - **Every answer that is an error object is now marked `isError: true`** in the MCP result. Its text is still `{"error": …}`.
  - `run_target` has a new field `stdout`: what the build printed, when it failed without reporting a single event. Otherwise null.
  - Nothing to do after upgrading. [Details](https://github.com/tamp-build/tamp/blob/main/docs/agent-first.md#when-the-build-fails).

- **`tamp mcp` stops a build that nobody waits for any more** ([#237](https://github.com/tamp-build/tamp/issues/237), [#317](https://github.com/tamp-build/tamp/issues/317)). When the client cancelled a `run_target` or went away, or the server was told to stop, the build went on to its end unseen, and a retry started a second one beside it. It is now interrupted as with Ctrl+C: cleanup targets run, and the build is killed only if it does not end 5 seconds after its grace period.

  **Many clients cancel a tool call when their own time limit is over.** A long `run_target`, a deploy perhaps, that used to go on unseen after that is now interrupted. If yours take that long, raise the client's limit. A script that starts `run_target` and closes the server's input without waiting for the answer now has to wait. [Details](https://github.com/tamp-build/tamp/blob/main/docs/agent-first.md#cancelling-a-run).

- **`tamp mcp` no longer takes output it could not finish reading for the whole answer** ([#319](https://github.com/tamp-build/tamp/issues/319)). When a build or `tamp migrate` had ended but its output was not read to the end within 30 seconds, the tools went on with the part they had, possibly nothing: `list_targets` and `plan` returned a cut-off or empty text with no error. This could happen on a very busy machine, or when something the build started kept the output open.

  - The output is now read independently of how busy `tamp` is.
  - If it still can't be read to the end, `list_targets`, `describe_target`, `plan`, `migration_status` and `compile_diagnostics` return an error that says so. `run_target` keeps the build's exit code and status and adds a note to `stderr`.
  - Nothing to do after upgrading. If you now get this error every time, something your build project starts stays running with the output open.

- **`tamp migrate nuke --verify` no longer takes output it could not finish reading for the whole answer** ([#321](https://github.com/tamp-build/tamp/issues/321)). `--verify` is new in this version (see Added), so this concerns you only if you built Tamp from `main`. When a step of the check had ended but its output was not read within 30 seconds, as could happen on a very busy machine, the check went on as if the step had printed nothing. It could then compile a build that is still NUKE's, or leave out a targets file the repository adds with `CustomAfterMicrosoftCommonTargets`, count the wrong errors, and even exit `0`.

  - The output is now read independently of how busy the tool is.
  - If it still can't be read to the end, the exit code is `5`, status `not-compiled` or `start-not-verified`, and the report says why. If you get this every time, something your build starts stays running with the output open.
  - The check for uncommitted changes before a migration does the same: it refuses with exit code `3`, where it could wait for ever.

- **Ctrl+C through the `tamp` command waits for the build to clean up** ([#305](https://github.com/tamp-build/tamp/issues/305)). `tamp` ended at once, before the build it had started. What the build printed after that, its cleanup targets included, was lost or appeared after the prompt, the exit code was the signal's and not the build's, and on a Linux terminal the build could be forced to exit without cleanup. Now `tamp` stays until the build has ended and exits with the build's exit code; a second Ctrl+C still forces the exit. This applies to Linux, macOS and Windows (there also to Ctrl+Break), and to `tamp migrate`. A build started with `dotnet run --project build` was not affected.

  - **SIGINT or SIGTERM sent to `tamp` alone**, as some CI runners and supervisors do, used to leave the build running. It is now passed on, up to a second later.
  - **On Linux and macOS, a signal while the build project is still compiling** stops it before any target runs, with exit code 130 or 143.
  - **`timeout 600 tamp Ci` still forces the exit without cleanup**, because `dotnet run` makes two signals of the one. Use `timeout --foreground 600 tamp Ci`. [Details](https://github.com/tamp-build/tamp/blob/main/docs/agent-first.md#interrupts-ctrlc-sigterm-sighup).

- **`--plan` respects `--from`** ([#305](https://github.com/tamp-build/tamp/issues/305)). It listed the targets upstream of the slice as if they would run. They are now marked `[skipped]`, as in `--dry-run`, and have a `skipped` field with the reason in `--plan --format json`. Without `--from` the output is unchanged.

- **`[GitRepository]` reads `RemoteUrl` as git does, works in SHA-256 repositories, and says why when it can't read one** ([#294](https://github.com/tamp-build/tamp/issues/294)). An ordinary clone from an `https` or `ssh` URL is not affected.

  - **`RemoteUrl`** was the raw text of `.git/config`: a remote at `C:\repos\x` came back as `C:\\repos\\x`, and quotes and comments after the value were included. It is now what `git config` prints. **If you un-doubled the backslashes yourself, remove that**: on a UNC path (`\\server\share`) it now removes one too many.
  - **SHA-256 repositories** (`git init --object-format=sha256`) failed with "Could not resolve ref" on a branch. They now load, and `Commit` has 64 digits there.
  - **Reftable repositories** (`git init --ref-format=reftable`) still can't be read, but the error now names the format and what to do. It was "Could not resolve ref 'refs/heads/.invalid'".
  - **A bare repository inside a checkout** gave the branch and commit **of the checkout around it**. It is now an error, because `[GitRepository]` describes a working tree.
  - **A damaged `HEAD` or branch file** is now an error. `Commit` used to be whatever text `HEAD` had, or an older commit from `packed-refs`.
  - **A `.git/config` that git itself rejects** is now an error with the line number; it used to be read as far as possible.
  - `GIT_DIR` is still not read. If it is set and no `.git` is found, the error says so and how to get the same result with a `.git` file.

- **A missing `[Secret]` is now asked for on the terminal** ([#289](https://github.com/tamp-build/tamp/issues/289)). The documentation said so, but nothing ever asked: the target just failed. Now, when a run reaches a target whose `Requires` does not hold and names a `[Secret]` without a value, as in `Requires(() => NuGetApiKey != null)`, it asks for it. What you type is not shown, and is redacted from then on. Enter alone fails the target as before; Ctrl+C cancels the build. [Details](https://github.com/tamp-build/tamp/wiki/Parameter-And-Secret-Injection#the-prompt).

  **You are asked only where the build used to fail**, and only at a terminal: never on a CI host, with standard input or standard error redirected, under `tamp mcp`, with `--reporter=json` or `--enforce=agent`, or by `--dry-run` and `--plan`. There the target fails at once, as before, and the message now also names the environment variable to set. **If you start `tamp` from a tool that gives it a terminal but has nobody at it**, the build now waits at that point instead of failing: redirect standard input, or set `AllowInteractivePrompt = false` on the secret.

- **`--dry-run` respects `--from`, and says when it cannot show a command** ([#289](https://github.com/tamp-build/tamp/issues/289)). With `--from`, it printed the commands of upstream targets that the run would not start. They are now listed as skipped, with a note if the run would stop there on a missing artifact. A target whose commands come from an async `Executes` body printed nothing at all; it now gets a `[not shown]` line. The body is still not run, because it may do real work before it returns its command.

- **`Produces("../x/*.zip")` is treated like the absolute path** ([#289](https://github.com/tamp-build/tamp/issues/289)). An absolute path outside the repository root is not recorded and gives a warning, but a relative one that led to the same files was recorded as `../x/…`. Now neither is. **If you have such a declaration**, the file disappears from the target's `outputs`, and a `--from` slice that has the target upstream fails. Write the file under the root, or remove the declaration.

- **`Produces("dir")` records the files in the directory** ([#289](https://github.com/tamp-build/tamp/issues/289)), as `Produces("dir/")` always did. It used to match nothing, without a warning, and a `--from` slice failed on it although the directory was there. Every file in it is now read to compute its hash.

- **A `[Parameter]` or `[Secret]` name with an underscore before a capital no longer gets a doubled separator** ([#289](https://github.com/tamp-build/tamp/issues/289)). `my_Value` was the switch `--my_-value` and the variable `MY__VALUE`; it is now `--my_value` and `MY_VALUE`. The old spellings still work, and win if both are set. **If a variable with the new name is already set for something else**, the build now reads it: give the member an explicit `EnvironmentVariable`.

  `--list --format json` could also name a variable the build does not read, `NU_GET_APIKEY` for `NuGetAPIKey`. It now shows the right one, `NU_GET_API_KEY`.

- **`tamp migrate nuke --verify` no longer reports a build that cannot start as clean** ([#281](https://github.com/tamp-build/tamp/issues/281)). `--verify` is new in this version (see Added), so this concerns you only if you built Tamp from `main`. It only compiled the migrated build. Some builds compile and then stop on every run, for example with `.DependsOn(((ITest)this).Test)`, and those got "no compiler errors" and exit code `0`. A build without compiler errors is now also run with `--list`, which builds the target graph and runs no target.

  - **It does not start: new exit code `7`**, status `does-not-start`. The report has the type and message of the exception, in the `verify.start` section of `tamp-migration.json`. Values of environment variables are taken out of the message.
  - **It could not be told: exit code `5`**, status `start-not-verified`. The build did not finish within `--verify-timeout`, which the compile and the start share, or it could not be shown to be a Tamp build and was not started.
  - `compile_diagnostics` returns the same as `start`, and has the two new statuses.

  **Starting the build runs its constructor and field initializers.** A build whose `Main` does more than `Execute<Build>(args)`, or that has several target frameworks, may not be recognised as Tamp's and then gives `5`; the report says why. `clean` still says nothing about what the targets do when they run.

- **`tamp mcp` no longer starts a build whose `Main` ignores its arguments** ([#281](https://github.com/tamp-build/tamp/issues/281)). With `static int Main() => Execute<Build>(["Pack"])`, `list_targets` ran `Pack`. The tools now refuse such a build and say why: write `Main(string[] args) => Execute<Build>(args)`.

- **Ctrl+C no longer waits for a process that a tool left running** ([#295](https://github.com/tamp-build/tamp/issues/295)). If a tool had started a process in the background that still held the tool's output open, cancelling the build killed the tool and then waited for that other process, until it ended or the forced exit came 12 seconds after Ctrl+C. If it came to the forced exit, cleanup targets did not run. On all systems the build now goes on 2 seconds after the kill at the latest, and the log says that the tool's `output is still open`: a process it started may still be running, and Tamp cannot stop it.

  On Windows, cancelling now also kills the direct children of a tool that has already exited. On Linux and macOS they cannot be found once the tool is gone.

  The same goes for a service started with `ManagedProcess`: Ctrl+C could block for 15 seconds if the service had just exited by itself, and `StartAsync` could hang when a service exited before it was ready and left a process behind. Stopping a service that cannot be killed now takes `ShutdownTimeout`, not twice that.

- **Two interrupts that arrive together are now a first and a second one** ([#316](https://github.com/tamp-build/tamp/issues/316)). If a second Ctrl+C, SIGTERM or SIGHUP came while Tamp was still handling the first, both could count as the first: `received; stopping` was printed twice, and the second did not force the exit. Now it does, and the exit code is always that of the first signal.

- **A process that cannot be killed is now reported, and no longer breaks the forced exit** ([#295](https://github.com/tamp-build/tamp/issues/295)). If the system refused to end one process of a tool's tree, the forced exit (second Ctrl+C, or the grace period running out) could crash before it had stopped the other tools and recorded the end of the build. A refused kill was otherwise silent. The log now has a line that starts with `tamp: could not stop all of the process tree of pid`.

- **`tamp migrate nuke` keeps `global` on a `global using`** ([#234](https://github.com/tamp-build/tamp/issues/234)). `global using Nuke.Common;` became `using Tamp;`, so only the file that had it still saw the namespace, and every other file of the build stopped compiling with no marker to say why. It becomes `global using Tamp;` now. A build whose NUKE namespaces are `<Using Include="Nuke.Common" />` items in the project or a `Directory.Build` file had the same problem, because those were not read at all. In the build project, and in a `Directory.Build` file in the build directory, they are converted too, and one with no Tamp counterpart is removed under a comment that names it.

  A `Directory.Build` file above the build directory is never changed, because other projects can use it. The build project gets a `<Using Remove="..." />` for the NUKE items it inherits from there, with a comment that says so. The run now names each file it changes besides the build's C# and its project, on the console and in the report (`otherChangedFiles`).

  Also converted: `using global::Nuke.Common;`, an alias of a NUKE namespace (`using NC = Nuke.Common;` becomes `using NC = Tamp;`) and names written in full (`Nuke.Common.IO.AbsolutePath`). A full name that Tamp has no counterpart for is marked.

  **If you migrated such a build with an earlier version**, add `global` to `using Tamp;` and the wrapper usings in that file.

- **`tamp migrate nuke`: more constructs converted, or marked where they were passed in silence** ([#235](https://github.com/tamp-build/tamp/issues/235)).

  Converted:

  - `Main` with other statements around `Execute`, with a `string[]` parameter of its own, or in another class than the build. An `Execute` call that can't be given the command line is marked. So is one in a `Main` that changes its `args`: NUKE never looked at them, and Tamp would run something else.
  - `RootDirectory`, `TemporaryDirectory`, `IsLocalBuild` and `IsServerBuild` inside an interface.
  - A component named through a `using` alias in the base list gets its `IDotNet*` body.

  Marked:

  - `[Solution(GenerateProjects = true)]` and each use of a generated project accessor that is written on the member itself (`Solution.MyProject`, `this.Solution?.MyProject`). This was counted as applied. A use through another variable (`var s = Solution; s.MyProject`) is not found: the compiler reports that one.
  - `[Parameter]` properties that only NUKE has (`List`, `Separator`, `ValueProviderType`, `ValueProviderMember`), and `SuppressBuildProjectCheck` on `[Solution]`.
  - `[CI]` fields, and members of `GitHubActions` that Tamp's host doesn't have, such as `RepositoryOwner`.
  - `.When(...)`, `.Base()` and `.DependsOnContext<T>()` on a target; `ForEach` and `ForEachLazy` on a sequence; `BuildProjectDirectory` and its siblings.
  - `new Target X` in an interface that inherits an `X`. It compiles, and then Tamp stops every run with "Ambiguous component target".
  - A component member read through a value whose type the code doesn't state.
  - With a `--tamp-version` below 1.22.0, a target whose bodies run in another order than NUKE's when one of them is added by a helper method.

  A member of your own named like one of NUKE's (`FailedTargets`, for example) no longer gets a marker. An `#if` branch that isn't active is still not migrated, but a warning now gives its file and line. A run on a finished build says that it is already migrated instead of asking whether it is a NUKE 8+ build.

  **If you have already migrated**, search the build for `new Target` in an interface: that is the one the compiler does not report.

- **`tamp migrate nuke`: the default target is kept when a derived build class overrides it** ([#311](https://github.com/tamp-build/tamp/issues/311)). For `Execute<Build>(x => x.Pack)`, `.Default()` was put on the first `Pack` found, which could be the one of a base class that `Build` overrides or redeclares with `new`, or one of another class. When the target's body called a `Default()` of your own (`Settings.Default()`), it was not put anywhere. The result compiled, and then a run with no target said "No target specified" where NUKE ran `Pack`. It now goes on the declaration the build runs. If that has a form the rewrite can't add to (a block body, a getter), `Main` gets a marker. **If you have already migrated such a build**, run it once with no target.

- **`tamp migrate nuke` no longer changes a file that a link leads out of the build directory to** ([#311](https://github.com/tamp-build/tamp/issues/311)). A `.cs` file behind a directory link or junction in `build/`, or one that is a symbolic link itself, was rewritten where it really is: in `src/common`, or outside the repository, where other projects can use it. So was a linked `Directory.Build.props` or `Directory.Packages.props`. Nothing said so. Such a file is now read and never written. The run names it on the console, and it is in the report and in a marker in the build project (`boilerplate.outside-file` for C#), with the lines that are still NUKE's. `Directory.Build` files and their like are handled as if they were above the build directory: the build project takes out what it inherits. A linked build project is reported and left alone, and so is a `.config/dotnet-tools.json` that is outside the repository. **If you have already migrated a build with such links**, look at `git status`, and at what the links lead to.

- **`tamp migrate nuke` keeps the encoding of the files it changes** ([#311](https://github.com/tamp-build/tamp/issues/311)). A Latin-1 file lost every character outside ASCII with no warning, a UTF-16 file was written back as UTF-8, and a byte order mark could be removed. In the build project, only what the migration changes is written anew; the quotes and line breaks of the rest stay. **If you have already migrated a build that was not UTF-8**, look for `\uFFFD` in its files and restore those lines from git.

- **`tamp migrate nuke` marks a NUKE name it has no mapping for where the name is used** ([#229](https://github.com/tamp-build/tamp/issues/229), [#311](https://github.com/tamp-build/tamp/issues/311)). Only the `using` got a marker, so the compiler error further down had none. On the NSwag build, 51 unflagged errors are now 22.

  Now marked:

  - A tool with no Tamp wrapper: `NuGetPack(...)`, `ChocolateyTasks.ChocolateyPush(...)`, `SignTool(...)`, and its settings types.
  - The rest of NUKE's own classes, types and attributes: `StartProcess`, `HttpDownloadFile`, `EnvironmentInfo.IsWin`, `Assert.True`, `OutputType.Std`, `IProcess`, `[LatestNuGetVersion]` and so on. A name your build declares itself is not marked. Nor is one that the build's version of NUKE doesn't have, or that has another number of type parameters: `Options.Create(...)` in a NUKE 8 build, or `IOptions<T>`, is another library's.
  - `GitHubActions.Instance` and the other CI host classes, and a class derived from `GitHubActionsAttribute`.
  - `[NuGetPackage("id", "file.exe")]`: Tamp's attribute installs a .NET tool and has no file argument.
  - Members of NUKE's build class such as `Verbosity`, `IsFailing` and `ExitCode`, and `TryGetValue` in an interface.
  - A `<Using Include="Serilog" />` item, unless the project references Serilog itself.

  Now converted:

  - `using static Nuke.Common.NukeBuild;`, `Build.IsLocalBuild` read from another class, and `nameof(IsLocalBuild)` in an interface. An `IsLocalBuild` that your build class, or a class it derives from, declares is left alone. If one of those classes isn't in the build's files, the use is marked.
  - `<Using>` items in a file that the build project, or a `Directory.Build` file, imports by name. A file outside the build directory is not changed, as with `Directory.Build` files. An import whose path can't be read off it (`$(MyDir)/x.props`) is reported.
  - `DotNetBuild(s => s)`, an alias that is itself named `Tamp`, a file without usings that needs Tamp's names, and a comment before a `using` that was joined with the `#pragma` after it.

  For `--verify`, one of these markers accounts for the names it lists, where they stand under it. Any other error in the same line, or at another use of the same field, stays unflagged.

  An `#if DEBUG` branch is now the active one, because that is how a build project is compiled; it used to be the `#else`. The other branch is still not migrated, and is now listed in the report as well as in a warning. A project or `Directory.Build` file that isn't valid XML is named in a warning. Before, it was skipped without a word.

- **`tamp migrate nuke` works in a repository that uses Central Package Management** ([#285](https://github.com/tamp-build/tamp/issues/285)). The migrated build project always had `Version=` on its Tamp references, so if the NUKE project took its versions from `Directory.Packages.props`, or used `VersionOverride`, the restore failed with NU1008. The Tamp references now get their version the way NUKE's had it. A build project that had opted out, or a repository without central versions, was not affected and gives the same result as before.

  A `Directory.Packages.props` above the build directory is never changed, because other projects can use it. The Tamp `<PackageVersion>` items go into the build project instead, and the comment there says that you can move them. NUKE's own entries stay in the shared file. They do no harm, and the run names them so that you can delete them. In a `Directory.Packages.props` in the build directory, Tamp's replace NUKE's.

  With `CentralPackageTransitivePinningEnabled`, the restore can still fail, with NU1109, if the repository pins an older version of a package that Tamp needs. `--verify` says so and what to do.

  **If you migrated such a build with an earlier version**, remove `Version` from the `Tamp.*` references in the build project and add an `<ItemGroup>` to it with a `<PackageVersion Include="..." Version="..." />` for each.

- **A push to DefectDojo or Dependency-Track that fails is now in the receipt** ([#288](https://github.com/tamp-build/tamp/issues/288)). When a server answered with an error or could not be reached, `SecurityPush` failed and the build was red, but `security-receipt.json` had no entry for that server and said `"reliable": true`, and `SecurityGate` passed. The publication is now listed as `failed`, or as `incomplete` when part of it arrived, with the reason; `reliable` is `false` and `SecurityGate` fails too. [What each case looks like](https://github.com/tamp-build/tamp/blob/main/docs/security-chain.md#a-push-that-failed).

  One failure no longer stops the rest: if Dependency-Track is down, DefectDojo still gets its reports, and if DefectDojo refuses one report the others are still sent. `SecurityPush` fails at the end and names everything that was not sent. With a server that does not answer, it can therefore take up to 100 seconds per report instead of 100 seconds in all.

  **If you archived receipts**, one with `"reliable": true` from a build whose `SecurityPush` failed does not show that the findings were published. In the receipt, the `defectdojo` entry now also names the reports that were sent.

- **`SecurityScanOpenGrep` works in a repository without `src`, `tests` or `build`** ([#271](https://github.com/tamp-build/tamp/issues/271)). The three are the default list of directories to scan, and OpenGrep exits `2` and scans nothing when one of them does not exist, so the scan always failed in such a repository. The default is now those that exist. If none does, OpenGrep is not started and the scan is reported as `not_run`, which still fails `SecurityGate`: set `SecurityScanTargetDirectories`, or remove the scan from `SecurityExpectedScans`.

  A list you set yourself is not filtered. A missing entry still fails the scan, now with a message that names it.

- **`SetProperty` accepts a value with `;` or `,`** ([#271](https://github.com/tamp-build/tamp/issues/271)). `SetProperty("NoWarn", "CS1591;CS1573")` was passed as `-p:NoWarn=CS1591;CS1573`, which MSBuild rejects with `MSB1006: Property is not valid`. The value is now quoted for MSBuild and arrives as a list. Affects `Build`, `Test`, `Pack` and `Publish` in `Tamp.NetCli.V8`, `V9`, `V10` and `V11`.

  **If you wrote `A%3BB` or `"\"A;B\""` to get around this**, nothing changes: both are passed on as before. Consider the plain `A;B` instead of `A%3BB`, though: MSBuild does not split a list at an escaped semicolon, so `RuntimeIdentifiers` written as `win-x64%3Blinux-x64` is one runtime identifier, not two.

  Double quotes inside a value now also arrive (`say "hi"` used to become `say hi`). A value that is in quotes as a whole still loses them, because that is how quoting was done by hand.

- **A security scan that failed is no longer recorded as "completed, 0 findings"** ([#269](https://github.com/tamp-build/tamp/issues/269)). The pipeline judged a scan by the file it found on disk. osv-scanner without network exits `127` but still writes an empty, valid `cve.sarif`, so the receipt, the build log and the metrics said the scan was clean, `SecurityGate` passed, and the empty report was sent to DefectDojo, **which closes every open finding that is missing from a new report**. A scan that never started was reported with the file an earlier build had left behind. The build itself did fail in both cases, because the scan's target failed. All scans and the SBOM were affected, not only osv-scanner.

  An output is now a result only if the target that writes it succeeded in the same build. Otherwise the scan is `failed` (new) or `not_run`, has no findings count, is not sent to DefectDojo or Dependency-Track, and fails `SecurityGate`. If only one of OpenGrep and Roslyn worked, the SAST report is sent without closing old findings. If `Sbom` fails, `SecurityScanCveSbom` fails too instead of scanning an old SBOM. [What each case looks like](https://github.com/tamp-build/tamp/blob/main/docs/security-chain.md#a-failed-scan-is-not-a-clean-one).

  **After upgrading:**

  - **Check DefectDojo** for findings closed on a day a scan failed. The next good scan should reopen them.
  - If you alert on `tamp.security.scan.status` being `not_run`, add `failed`: a crashed scan used to be `not_run` or `completed`.
  - If you run the chain in several `tamp` calls (`--skip-deps`, `--skip`, `--from`), the later calls now report the earlier calls' scans as `not_run` and `SecurityGate` fails. Run the chain in one call.
  - If you added your own scan to `SecurityExpectedScans`, set `ProducedBy = nameof(YourTarget)` on it, so that its failure is seen. A file that no target of the build writes is now `not_run`.
  - In `security-receipt.json`, `totalFindings` and `totalSuppressed` are `null` when no scan has a result.

  New API: `SecurityEvidenceStatus.Failed`, `SecurityEvidenceSummary.FailedScans`, `SecurityScanSource.ProducedBy`, and in `Tamp.Core` `BuildRun.OutcomeOf(target)`, which tells an `AssuredAfterFailure` target how an earlier target ended.

- **OpenGrep findings are now graded by their rule's severity, not all as `warning`** ([#248](https://github.com/tamp-build/tamp/issues/248)). OpenGrep and Semgrep write severity on the rule and never on the result. Tamp read only the result, so every such finding counted as `warning`, and a policy of "fail on any `error`" could not fire on one. The security counts, the receipt, `FindingsAtOrAbove`, the `tamp.security.scan.findings_count` metric and `SarifDiagnostics` now use the level the SARIF specification defines, whichever scanner wrote the file.

  **Your security gate may start failing after you upgrade**, on `ERROR` findings that were there all along. A gate on `warning` may also start passing, because `INFO` rules now count as `note`. Look at `security-receipt.json` after the first run.

  If you read SARIF yourself: `SarifResult.Level` is unchanged and still says `warning` when the result has no level, because a result cannot see its rule. Use the new `run.EffectiveLevel(result)` to grade findings. `run.FindRule(result)` returns the rule.

- **Suppressed findings are no longer counted or re-published as active** ([#249](https://github.com/tamp-build/tamp/issues/249)). A finding silenced with `#pragma warning disable`, `[SuppressMessage]` or `// nosemgrep` is marked as suppressed in the scanner's SARIF. Tamp dropped the mark when it read the file, so the finding was counted, could fail your gate, and reached DefectDojo as a new active finding on every run. The mark is now kept in `sast.sarif` and in what is sent to DefectDojo, and suppressed findings are left out of the counts, the metric and `SarifDiagnostics`.

  **Finding counts may drop after you upgrade, and a gate that was failing may pass.** The number left out is shown per scanner as `suppressed` in the receipt and the build log (`SecurityScanReport.Suppressed`, `SecurityEvidenceSummary.TotalSuppressed`), so a policy can still limit it. A suppression with status `underReview` or `rejected` does not hide a finding. When `SarifMerge.CombineDistinct` finds a suppressed and an active copy of one finding, it keeps the active one.

  Reading a SARIF file and writing it back now also keeps `kind`, `ruleIndex`, `rule`, `tool.extensions`, rule configuration overrides, and all of a rule's `defaultConfiguration`.

- **`SecurityScanCveSbom` no longer fails the build when osv-scanner finds a vulnerability** ([#250](https://github.com/tamp-build/tamp/issues/250)). osv-scanner exits `1` when the scan worked and found something, and the pipeline treated that as a crash, so a repository with one known CVE in a dependency could never go green, whatever its `EnforceSecurityPolicy` said. The target now succeeds on exit `0` and `1`. Any other exit code (bad arguments, unreadable SBOM, no network) still fails it.

  **If you relied on that failure to block known CVEs, the build now goes green unless you say otherwise.** Override `EnforceSecurityPolicy` and throw when the `osvscanner` scan has findings. osv-scanner reports every vulnerability at SARIF level `warning`, whatever its CVSS score, so a policy on `FindingsAtOrAbove("error")` does not see them ([example](https://github.com/tamp-build/tamp/blob/main/docs/security-chain.md#writing-a-policy)). The findings are still in `cve.sarif`, the receipt, the metrics and DefectDojo.

  The SBOM is now passed with `--lockfile` instead of `--sbom`, which osv-scanner has deprecated. If you override `SecuritySbomFile`, nothing changes: both flags have the same file-name rule.

- **A command can declare which exit codes mean success**: `CommandPlan.SuccessExitCodes`, default `[0]`. Returned plans, failure handlers and `ProcessRunner.Run` honour it, for tools that report a result through their exit code ([#250](https://github.com/tamp-build/tamp/issues/250)).

- **`dotnet format` with two or more `--include`, `--exclude`, `--diagnostics` or `--exclude-diagnostics` entries now applies all of them** ([#256](https://github.com/tamp-build/tamp/issues/256)). `AddInclude("src/").AddInclude("tests/")` was passed to the tool as the single path `src/ tests/`, which matches no file. **With two or more includes and `SetVerifyNoChanges()`, the formatting gate passed whatever the code looked like.** Two diagnostic ids matched no diagnostic in the same way, and two excludes excluded nothing. One entry always worked. Affects `Format`, `FormatWhitespace`, `FormatStyle` and `FormatAnalyzers` in `Tamp.NetCli.V8`, `V9`, `V10` and `V11`.

  **After upgrading, a formatting gate that was silently green may start failing on real violations.** Run the same target once without `SetVerifyNoChanges()` to fix them, and commit the result.

- **`tamp init --template library` and `--template monorepo` scaffold a build that compiles** ([#236](https://github.com/tamp-build/tamp/issues/236)). In both settings styles the generated `build/Build.cs` called members that do not exist, so no target could run: `dotnet tamp` stopped at CS1061 (or CS0117 with `--settings-style init`). `--template minimal`, the default, was not affected. The `Pack` target now sets `Output`, and the monorepo `Test` target runs each project of the solution whose name ends in `.Tests`.

  **If you scaffolded one of these templates and have not fixed it by hand**, re-run `tamp init` with the same flags plus `--force` from the new CLI (it overwrites `build/Build.cs` and `build/Build.csproj`), or edit `build/Build.cs`: `.SetOutputDirectory(NupkgOut)` becomes `.SetOutput(NupkgOut)`, `OutputDirectory = NupkgOut` becomes `Output = NupkgOut`, and `Solution.GlobFiles("**/*.Tests.csproj")` becomes `Solution.Projects.Where(p => p.Name.EndsWith(".Tests")).Select(p => p.Path)`.

- **`tamp init` now works in a repository that uses Central Package Management** ([#272](https://github.com/tamp-build/tamp/issues/272)). The scaffolded `build/Build.csproj` failed to restore with NU1008, for every template, so `dotnet tamp` stopped before the first target. The same happened, with other errors, when the repository's `Directory.Build.props` or `.targets` added an analyzer to every project, turned on `TreatWarningsAsErrors` with a strict `AnalysisMode`, or set `LangVersion` or `TargetFrameworks`. The scaffolded project no longer reads `Directory.Build.props`, `Directory.Build.targets` or `Directory.Packages.props`: its package versions are its own. `nuget.config`, `global.json` and `.editorconfig` still apply, and the scaffolded code passes with every .NET analyzer rule set to `error`.

  Nothing changes for a build you already have. **If yours fails with NU1008**, change `<Project Sdk="Microsoft.NET.Sdk">` to `<Project>` and copy the first `<PropertyGroup>` and the two `<Import>` lines from a new scaffold ([what they do](https://github.com/tamp-build/tamp/wiki/Getting-Started#the-build-project-stands-apart-from-your-repos-msbuild-settings)), or re-run `tamp init --force`, which also overwrites `build/Build.cs`. **If you scaffold a new build and relied on it inheriting a setting** from one of the three files, remove the matching `<ImportDirectory…>false</…>` line from `build/Build.csproj`.

- **`tamp init --solution <path>` now uses the path** ([#273](https://github.com/tamp-build/tamp/issues/273)). It was accepted and ignored: `Build.cs` always got a bare `[Solution]`, so in a repository with, say, `a/A.slnx` and `b/B.slnx` the build failed on its first run with "found multiple solution files". `Build.cs` now gets `[Solution("a/A.slnx")]`, relative to the repository root. A path that is not an existing `.slnx` or `.sln` file is an error.

  **`tamp init` without `--solution` now stops with exit code 64 in a repository with several solutions**, and lists them. It used to succeed and leave you a build that failed, or, with several at the root, one that silently took the first. A single `.slnx` at the root still wins, whatever else there is. If a script runs `tamp init` in such a repository, add the flag.

  A build you already have does not change. If it fails with "found multiple solution files", write the path into its `[Solution]` attribute by hand.

  Templates outside this repository can read the path from the new `ScaffoldContext.SolutionAttributePath`.

- **A target pulled in by `Triggers` now runs after the target that triggers it** ([#231](https://github.com/tamp-build/tamp/issues/231)). `Publish.Triggers(Announce)` put `Announce` in the plan but gave it no ordering edge, so the two ran in name order: `Announce` first. `Announce.TriggeredBy(Publish)`, which the docs call the same thing, has always ordered correctly; the two spellings now produce the same plan.

  **If you use `Triggers`, check `tamp <target> --plan` after upgrading**: a triggered target whose name sorts before its trigger moves to after it. That is the order the method was documented to give, and the order NUKE gives.

  A cycle that runs through a `Triggers` edge is now reported when the build starts, as one through `TriggeredBy` already was. A build that says both `A.DependsOn(B)` and `A.Triggers(B)` used to run `B` then `A`; it now fails with `Cycle detected in target graph`, because `B` cannot run both before and after `A`. Drop one of the two.

- **`Produces` with an absolute path under the repository root now records the output** ([#280](https://github.com/tamp-build/tamp/issues/280)). `.Produces(ArtifactsDirectory / "*.zip")`, the usual form in a build migrated from NUKE, matched nothing: `target.finished` had empty `outputs`, no `artifact.produced` was sent, and `--from` failed because the artifact was "missing" although it was on disk. It now means the same as the root-relative glob, and `--list --format json` lists it as one. Relative globs are not affected.

  An absolute path **outside** the root is still not recorded, but no longer in silence: the target succeeds with a warning on the console and a `diagnostic.emitted` event (`tamp.produces.outside_root`), and `--from` says why it fails. If you see the warning, write the file under the root or remove the declaration.

- **`--dry-run` lists the `Requires` conditions that are not met** ([#283](https://github.com/tamp-build/tamp/issues/283)), all of them at once and only for targets that would run. It used to say nothing about them, or to stop with an exception when a command was built from the missing value; now it shows the rest of the plan and exits `0`. `--dry-run` therefore evaluates your `Requires` conditions, as it already did `OnlyWhen`.

  **A run has not changed**: `Requires` is still checked when its target is reached, so a missing parameter can still fail the build after earlier targets have run. The documentation now says so, and shows how to [make a requirement fail first](https://github.com/tamp-build/tamp/wiki/Build-Script-Authoring#when-requirements-are-checked).

- **`tamp migrate nuke`: a dependency on a component's target no longer breaks the migrated build at start-up** ([#279](https://github.com/tamp-build/tamp/issues/279)). `.DependsOn(((ICompile)this).Compile)` and `.DependsOn(From<ICompile>().Compile)` were left as written and counted as applied. They compile, and then every run stopped at start-up, `--list` included. They now become `.DependsOn(nameof(ICompile.Compile))`, also with `as` or through a variable declared as the component, and in `Before`, `After`, `Triggers` and `TriggeredBy`. A single target written any other way that Tamp can't read (a local, parameter or field holding the target, a condition, a method call) gets a marker. **If you migrated with an earlier version and the build stops with "expects a simple target reference"**, run the migrator again, or write the `nameof` form.

  The error itself now names the target that has the problem and, for a component's target, what to write. What `Tamp.Core` accepts has not changed.

- **`tamp migrate nuke` marks a `Produces` that is plainly outside the repository root** ([#280](https://github.com/tamp-build/tamp/issues/280)), because Tamp records nothing for it. With a `--tamp-version` below 1.22.0 it also marks a target whose bodies that Tamp runs in another order than NUKE did (`target_dsl.executes-order`); from 1.22.0 on the order is NUKE's (see "Changed" below). **If you migrated a build with an earlier version**, look at the `Produces` calls yourself.
- **`tamp migrate nuke`: markers that were wrong or missing** ([#282](https://github.com/tamp-build/tamp/issues/282)).

  - **A `[Parameter]` that Tamp doesn't bind is marked.** Tamp ignores one on an interface, a static one, one without a setter, and a private one in a base class: its switch is an unknown argument and its variable has no effect. The marker says to declare it on the build class.
  - **Parameters and secrets whose names change are marked, with both names.** NUKE reads `NuGetSource` from `--nuget-source` or `NUGET_SOURCE`; Tamp from `--nu-get-source` or `NU_GET_SOURCE`, and a secret never from the command line. Nothing said so, and CI failed or went without the value. **If you have already migrated**, check every parameter with `NuGet`, `GitHub`, `MSBuild`, `DotNet` or an acronym in its name, or an explicit `Name`; `[Parameter(Name = "nuget-source", EnvironmentVariable = "NUGET_SOURCE")]` keeps NUKE's names.
  - A `PackageDownload` is no longer said to become `[NuGetPackage("<same id>")]`, which fails for a package that isn't a .NET tool. The marker names the tool package where it is known (`ReportGenerator` is `dotnet-reportgenerator-globaltool`) and otherwise says to check.
  - The marker for a component Tamp doesn't ship says what the build got from it. `IHazGitRepository`, for one, has no target but put the repository URL in your assemblies and packages.
  - The marker text for ReportGenerator shows the tool argument that `ReportGenerator.Run` needs.
  - A `[Secret]` declared as `String` or `string?` is converted too. One that is a property, which the migrator leaves alone, is no longer said to have been converted.
  - **Running the migrator on a finished build changes nothing and reports no markers.** It put markers back on `[GitRepository]`, `[Secret]` and `.Requires(() => X != null)`. In a build with nothing of NUKE's left, a construct that is Tamp's as well is now reported only while its marker is still there. NUKE's leftover scripts are a warning instead of markers.

- **A build in a linked git worktree or a submodule now uses its own root, branch and commit** ([#244](https://github.com/tamp-build/tamp/issues/244)). There `.git` is a file, and Tamp only looked for a directory, so it went on to a parent. In a worktree inside the main checkout, `[GitRepository]` reported **the main checkout's branch and commit**, so versions and tags could name the wrong commit; in one beside it, the build stopped with "No .git directory found". `RootDirectory` was wrong in the same way when the worktree had no solution file at its root, and with it `artifacts/`, `.tamp/`, `Produces` and a `[Solution("a/A.slnx")]` written by `tamp init`. An ordinary clone is not affected.

  **If your build runs inside a submodule and has no solution file at the submodule's root**, `RootDirectory` is now the submodule and no longer the repository around it. That is what you want when your whole project is checked out as a submodule.

  **You have to act if only a shared `build/` folder is the submodule.** `RootDirectory` is then `build/` itself: `artifacts/` and `.tamp/` go under it, and `[GitRepository]` gives the branch and commit of the build scripts, not of your product, so a version taken from it names the wrong commit. Write `[Solution("../App.slnx")]`, use `RootDirectory.Parent` where you used `RootDirectory`, and replace `[GitRepository]` with `GitRepository.Load(RootDirectory.Parent)`.

  A worktree whose main repository is not there (one mounted alone into a container, for example) has no commit to read: `[GitRepository]` fails and names the missing path.

- **`tamp init` says what to do when a project beside `build/` would compile `build/Build.cs`** ([#284](https://github.com/tamp-build/tamp/issues/284)). In a repository with a project file at its root, that project takes in every `.cs` file below it, so after `tamp init` your own code stopped compiling with CS0246 and nothing said why. `tamp init` still scaffolds the build and exits `0`, and now ends with a warning that names the project and the lines to add. It does not edit the project.

  **If this has already happened to you**, add `<DefaultItemExcludes>$(DefaultItemExcludes);build/**</DefaultItemExcludes>` to a `<PropertyGroup>` of the project at the root. If you used `<Compile Remove="build/**" />` in a web project, change it to this: with `Remove`, `dotnet publish` copies files from `build/bin` and `build/obj` to the output.

- **A build started by `tamp mcp` no longer reads the server's own input** ([#237](https://github.com/tamp-build/tamp/issues/237)). `list_targets`, `plan` and `run_target` start the build project with no standard input, so it can't take a protocol message away from the server. Listing and planning are stopped after 10 minutes; `run_target` has no limit.

- **`tamp mcp` refuses to start a build that it can't follow to `TampBuild.Execute<T>`** ([#199](https://github.com/tamp-build/tamp/issues/199)). `list_targets`, `describe_target`, `plan` and `run_target` used to start whatever build project was found, and a NUKE build ignores Tamp's arguments and runs its default target. They now compile the project first and check it: it resolves `Tamp.Core` and none of NUKE's packages, and its `Main` can be followed to `TampBuild.Execute<T>` through code the check can read. Otherwise nothing is run and the reason is returned: as `{"error": …}`, or in `stderr` from `run_target`. **What changes for an existing Tamp build:**
  - A `Main`, or a static constructor of the class it is in, that uses anything but a short list of everyday .NET types and `Tamp.*` is refused, and the message names what it uses. `Stopwatch` and `AppContext.SetSwitch` are not on the list, for example. Move that code into a target.
  - A build project with several target frameworks is refused. Give it one.
  - On Linux and macOS, a build project that is, or references, a project reached through a symbolic link inside the repository is refused: NuGet leaves out what such a project references. Reference it by its real path. A link above the repository is fine.
  - A build class whose base class is in a DLL is still run, as long as that base derives from `TampBuild`.
  - The build is started without a launch profile (`launchSettings.json`), and its compile messages are no longer in `run_target`'s `stderr`, only the error ids and places.

- **`tamp --list --format json` prints only JSON, also when the build project has a compiler warning** ([#332](https://github.com/tamp-build/tamp/issues/332)). The warnings came first on standard output, so `jq` and other programs could not read it. With `--reporter json`, or `--format json` and one of `--list`, `--list-tree` and `--plan`, everything before the first line of the JSON now goes to standard error: the messages of the compiler, errors too, and what the build's own `Main` prints. Other calls do not change. This is in the `tamp` command; `dotnet run --project build -- --list --format json` still mixes them.

- **Windows: lines in captured logs no longer end in a doubled carriage return** ([#332](https://github.com/tamp-build/tamp/issues/332)). Files in `.tamp/logs`, and build output that goes to a file or a pipe, had `\r\r\n` at the end of each line. They now have `\r\n`.

- **`tamp init` with a reserved flag no longer promises an old version** ([#332](https://github.com/tamp-build/tamp/issues/332)). For `--template-source`, `--offline`, `--with-ci` and `--interactive`, the message and `--help` named version 0.3.0 or 0.4.0. They now say that the flag is not implemented. The exit code is still 80, and nothing is written.

- **`DotNetCoverage.Collect` passes on a single argument that is the same as the executable** ([#332](https://github.com/tamp-build/tamp/issues/332)). `dotnet-coverage` started such a command without the argument. If the path of the executable has a space in it, too, `Collect` now throws and says why: `dotnet-coverage` cannot start that.

- **`Tamp.Sarif`: a location without a `uri` stays without one, and a merge keeps the properties of the logs** ([#332](https://github.com/tamp-build/tamp/issues/332)).

  - A location that points at a file with only an `index` was written back with an added `"uri": ""`. `Uri` still reads as an empty string there; the new `UriRaw` is null.
  - `SarifMerge` dropped the property bag of a log itself, outside its runs. It is now in the result. Of a property that several logs have, the first log's value is kept, and `tags` are united. **In `sast.sarif`**, which goes to DefectDojo, such properties now appear if a scanner writes them.


- **`tamp migrate nuke` now reads usings declared inside a namespace** ([#211](https://github.com/tamp-build/tamp/issues/211)). A build file whose usings follow a file-scoped `namespace X;`, or sit inside `namespace X { }`, was barely migrated. The rewriter read the compilation unit's usings only, and namespace-level usings live on the namespace declaration, so no `using Nuke.*` was dropped, renamed or marked, `using Tamp;` was never added, no tool call was converted (`DotNetPack(...)` was not even marked), and the build project referenced `Tamp.Core` alone. Rules that match on a name still fired, so the run reported its applied sites and exited 0. Found by the second dogfood ([#201](https://github.com/tamp-build/tamp/issues/201)), where this one bug accounted for every unflagged compiler error of the build as cloned; two of the four shortlisted builds use this layout.

  Usings are now read from every namespace declaration as well as the compilation unit, and the Tamp usings are written where the Nuke ones were: after the `namespace X;` line, or indented inside the block. A namespace does not repeat a using its file already has. The three layouts produce the same conversions, the same report and the same package references.

  **An unmarked `using Nuke.*` left in a migrated file is now a warning and a report entry.** After the rewrite each file is read again, wherever its usings sit. A Nuke using with no `TAMP-MIGRATE` marker above it prints `tamp-migrate: warning: <file>:<line>: ...` and is recorded as an `unmapped` site of `boilerplate.usings`, so it appears under "Markers to resolve" in `tamp-migration.md`. The line number is the migrated file's. The exit code is unchanged. `MigrationResult.Warnings` carries the same text for callers of the library.

- **`tamp-migrate nuke` now migrates a `Nuke.Components` build to the surface `Tamp.Components` actually has** ([#212](https://github.com/tamp-build/tamp/issues/212), [#214](https://github.com/tamp-build/tamp/issues/214)). The mapping treated NUKE's `IRestore` / `ICompile` / `ITest` / `IPack` as 1:1 with Tamp's interfaces of the same name. They are not: NUKE's carry the `dotnet` bodies, while Tamp's are abstract shapes (a target and a `*Plan()`) whose bodies are `IDotNetRestore` / `IDotNetCompile` / `IDotNetTest` / `IDotNetPack` in `Tamp.Components.NetCli.V{N}`; and NUKE defaults `IHazSolution.Solution`, `IHazConfiguration.Configuration` and `IHazArtifacts.ArtifactsDirectory` on the interface, where Tamp leaves them abstract ([ADR 0020](docs/adr/0020-tamp-components.md)). A migrated components build therefore failed with one unflagged `CS0535` per interface. Now a base-list entry becomes the `IDotNet*` interface (rule `components.dotnet-bodies`), the build project gains `Tamp.Components.NetCli.V{N}` and its `using` (`{N}` follows `--package-major`; the bodies ship for 10 and 11, and any other major gets the nearest one, said in the marker), and each `IHaz*` member nothing supplies is generated under an assisted marker that says it reproduces NUKE's default (rule `components.haz-members`). A build that declares the member is left alone, and so is one where an interface of the build's own overrides the default (`Configuration IHazConfiguration.Configuration => Configuration.Release;`), which a generated member would silently replace; one that has it as a private field, the `nuke :setup` shape, gets an explicit implementation that forwards to it, unless the field is private to a base class the build can't reach into, in which case the default is generated and the marker says so. `Tamp.Components.NetCli.V10` first shipped in 1.17.0 and `V11` in 1.21.0: asked for with an older `--tamp-version`, the marker says the reference will not restore. A plain `class Build : NukeBuild, ICompile, ITest, IPack { }` now compiles after migration, and the tests compile it against the in-tree projects.

  The type keeps implementing what it implemented in NUKE: where NUKE's inheritance brought in an interface Tamp's doesn't (`ITest : IHazArtifacts`, or `IPack` and `ITest` behind an unshipped `IPublish`), it is added to the base list and the marker says why, for a class and for an interface of the build's own (`interface ICoverage : ITest` becomes `interface ICoverage : IDotNetTest, IHazArtifacts`). Explicit implementations, casts and `From<I>()` keep the NUKE name, which in Tamp names the shape that declares the member. A written-out `Nuke.Components.ICompile` is requalified, and an alias for the namespace is kept. `IHazReports`, `ICreateGitHubRelease` and `IGlobalTool` join the components Tamp doesn't ship (`components.unshipped`): they were unflagged `CS0246` errors.

  **A type the build declares under a component's name is the build's own.** A build that vendors its components, or simply has its own `interface ITest : ICompile`, keeps them as written: they are not renamed, NUKE's inheritance and hooks are not applied to them, and `components.unshipped` no longer fires on them. Types are told apart by their full names, so two `Build` classes in different namespaces each get their members.

- **`tamp-migrate nuke` marks NUKE component members that have no Tamp member, where the build uses them** ([#213](https://github.com/tamp-build/tamp/issues/213)). Tamp's component interfaces declare a target and a `*Plan()` and nothing else, so `CompileSettings`, `PackSettings`, `TestSettings`, `PublishSettings`, `TestProjects`, `PackagesDirectory`, `TestResultDirectory` and the rest of NUKE's hooks have nowhere to land. They used to migrate unmarked (`ITest.TestProjects` failed with `CS0539`), or, for a `Configure<T>` hook, with advice to inline the setters into a `DotNet.X(...)` call the build doesn't contain. The new manual rule `components.members` marks each one at the member: an explicit `T I.X`, a public `X` on a class that implements `I`, and a read through the interface by name: `From<I>().X`, `((I)this).X`, `(this as I).X`, `p.X` where `p` is declared as an `I` (`IPack p = this;`, `var p = (IPack)this;`, a parameter, a field, a pattern variable), `nameof(I.X)`, and a bare `X` inside an interface of the build's own that extends `I`. The marker names the NUKE member, says what Tamp's interface declares, and names the `*Plan()` to implement (with what the `IDotNet*` plan it replaces sets), or says that the member has no counterpart at all (`PublishSettings`: Tamp's `Compile` does not publish). A reimplemented component target, `Target IPack.Pack => ...`, becomes `[OverridesComponent] public Target Pack => ...` (rule `components.target-override`), which is how Tamp overrides a component target. One whose body calls `.Inherit<I>()` is left as written under a manual marker: Tamp has no `Inherit`, and the override would replace what `Inherit` kept.

  **A build that 1.19 – 1.21 migrated is finished by this version.** Those versions turned the using into `using Tamp.Components;` and left the base list naming Tamp's abstract shapes, one unflagged `CS0535` per member. Run again on such a build (recognised by the marker they wrote on the using), `tamp-migrate nuke` now rewrites the base list, adds the bodies using and package and the `IHaz*` members, and replaces the old marker with the current one.

  **Limits.** Reads are found by syntax: one through a value whose type the code doesn't spell out (`var p = Self(); p.PackagesDirectory`) gets no marker, and the `components.interfaces` marker now says so. Once a build no longer names `Nuke.Components`, a later run marks only what is unambiguous (an explicit `T I.X`, a read through the interface, a member that still carries its marker): a public `PackagesDirectory` whose marker you resolved and deleted is your own member and stays unmarked. The upgrade of a 1.19 – 1.21 build can't tell an untouched build from one finished by hand with the old marker left in place; on the second it may add `IHazArtifacts` beside `ITest` and mark a public member named like a hook, once, under markers. `global using Nuke.Components;` loses `global`, as every using the migrator writes does, so a build that relies on global usings doesn't compile afterwards and nothing flags it: that is a limit of the usings rewrite, not of this mapping.

  [`docs/nuke-migration/mapping-reference.md`](docs/nuke-migration/mapping-reference.md) §6 is rewritten to match: it no longer calls the components mapping near-1:1.

- **`tamp migrate nuke` no longer records a generic `DependsOn<T>` / `Before<T>` / `After<T>` / `Triggers<T>` / `TriggeredBy<T>` as applied** ([#215](https://github.com/tamp-build/tamp/issues/215)). The rules that keep `.Before(X)` as written matched on the method name alone, so `.Before<IRestore>()` and `.DependsOn<ICompile>(x => x.Compile)` were counted as applied and left as they were. Tamp's five methods take targets or names and none is generic, so those lines did not compile (CS0308), under a report that said they were done. `.DependsOn<ICompile>(x => x.Compile)` is now rewritten to `.DependsOn(nameof(ICompile.Compile))` (new auto rule `target_dsl.component-target`, the same for the other four); the name resolves to the class's own target when it overrides the component's. The bare form (`.Before<IRestore>()`, NUKE's shorthand for the one target `IRestore` declares), arguments that are not `x => x.Target`, and a component `Tamp.Components` does not ship are marked and left as written. More generally, no auto rule applies to a call with type arguments any more: `Name<T>(...)` is marked unless a `generic_invocation` rule covers it. `.Inherit(...)`, in every form, is marked by the new manual rule `target_dsl.inherit`.

- **`tamp migrate nuke` now handles `INukeBuild`** ([#216](https://github.com/tamp-build/tamp/issues/216)). `where T : INukeBuild`, as on the `From<T>()` helper every `Nuke.Components` build declares, loses the constraint (`components.nuke-build-constraint`, auto; with several constraints only `INukeBuild` goes). Where the declaration uses `T` for more than the returned cast, the site is assisted and marked. Every other use of `INukeBuild` is marked (`components.nuke-build`, manual). Both were unflagged CS0246 errors before.

- **`tamp migrate nuke` marks seven constructs it used to pass in silence** ([#217](https://github.com/tamp-build/tamp/issues/217)). Each was checked against `Tamp.Core`, and only one has a counterpart to rewrite to:
  - `paths.DeleteDirectories()` / `DeleteFiles()` on a collection: marked (`paths.delete-many`); Tamp deletes one path at a time.
  - `ReportSummary(...)`: marked (`boilerplate.report-summary`).
  - `Partition` used without being declared, as when NUKE's `ITest` declares it: marked (`target_dsl.partition-use`). A declared `[Partition]` member still gets its one marker.
  - `Project`, the type: renamed to `SolutionProject` and marked (`injection.project`, assisted), only where the name is a type and is NUKE's: not in a build that declares its own `Project` or gives the name to an alias, and also when the import is a `global using` in another file. `Solution.GetAllProjects(glob)`: marked (`injection.solution-get-all-projects`); Tamp's `Solution` has no wildcard lookup.
  - `InvokedTargets`, `SucceededTargets` and the six other target lists of `NukeBuild`: marked (`boilerplate.target-lists`).
  - `using Nuke.Common.Git;` now maps to `Tamp`, where `GitRepository` lives, instead of being marked as unmapped. The members Tamp's `GitRepository` lacks are marked where they are used (`injection.git-repository-members`, `-branch-tests`, `-factory`, and `injection.git-protocol`).
  - `Solution.GetProject(...)` is marked and `Solution.AllProjects` is now assisted: both give `SolutionProject`s, which have no `Directory` and no MSBuild members.

- **`tamp migrate nuke` always rewrites `Main`** ([#218](https://github.com/tamp-build/tamp/issues/218)). When the default target could not be found on the build class, most often because it is inherited from a component (`Execute<Build>(x => ((ICompile)x).Compile)`), the whole entry point was left as NUKE wrote it under one marker, although the signature and the `Execute` call do not depend on the target. `Main` now becomes `Main(string[] args) => Execute<Build>(args)` in every case, and the one marker that remains is about `.Default()` alone: it names the component and the target to depend on. The same holds when NUKE named several default targets, and when the lambda is not `x => x.Target`, which used to leave `Main` untouched with no marker at all.

- **A second `tamp migrate nuke` run reports the markers the first one left.** An assisted rewrite, or the rewritten `Main`, leaves nothing for its rule to match again, so a second run dropped its marker from the report and could say "No `TAMP-MIGRATE` markers were left" with one still in the source. Such markers are now listed under "Markers from an earlier run" in `tamp-migration.md`, and as `carriedMarkers` in `tamp-migration.json`, with file, line and rule. A first run's report is unchanged.

  The mapping schema gains four `match` kinds for these rules (`generic_invocation`, `type`, `type_constraint` and `member_access`), `match.build_names`, and `since`, for a rewrite that relies on behaviour a given Tamp version introduced.

### Documentation

- The README and the ROADMAP are current again: `Tamp.Core` 1.21.2, the ROADMAP's "open on this line" no longer lists four issues closed in December, and the README's diagnostics paragraph no longer says the ADR-0018 telemetry feeds the retired `tamp-beacon`.

- **`tamp-beacon` is retired** ([ADR 0028](docs/adr/0028-retire-tamp-beacon.md)). The README, wiki, security-chain notes and four source comments no longer point at it. Nothing in Tamp ever depended on beacon at runtime: ADR-0018 telemetry is plain OpenTelemetry and goes to whatever OTLP endpoint `OTEL_EXPORTER_OTLP_ENDPOINT` names. Build status and build statistics are moving into `tamp-findings`.

- **Documentation that contradicted the code is corrected** ([#241](https://github.com/tamp-build/tamp/issues/241), [#254](https://github.com/tamp-build/tamp/issues/254), [#262](https://github.com/tamp-build/tamp/issues/262)). If you followed the old text, check these:

  - **README build script:** `Test` and `Pack` did not pass the configuration, so the build failed on CI and with `--configuration Release`. Add `.SetConfiguration(Configuration)` to both.
  - **`TAMP_DT_ANALYSIS_TIMEOUT`, `TAMP_OPENGREP_RULES` and `TAMP_OPENGREP_BASELINE`** never had an effect. Remove them. For other OpenGrep rules, override `SecurityScanOpenGrep`.
  - **`TAMP_INIT_FEED_URL`** needs the flat-container base URL of the mirror, not its `index.json`.
  - **`dotnet clean`** without a configuration removes the `Debug` output only, not that of all configurations.
  - **Cobertura files for Sonar** go in `sonar.cs.cobertura.reportsPaths`, not in `sonar.coverageReportPaths`.

  New: a wiki page for `Tamp.DotNetCoverage.V18`, and how to [drive the .NET 8 or .NET 9 SDK](https://github.com/tamp-build/tamp/blob/main/docs/wiki/Tamp-NetCli.md#driving-the-net-8-or-net-9-sdk).

## [1.21.2] - 2026-12-22 - YamlDotNet 18.1.2 (GHSA-r5w3-c3gf-w53h)

### Security

- **`Tamp.Migrate` now depends on YamlDotNet 18.1.2** (was 18.1.0) ([#189](https://github.com/tamp-build/tamp/issues/189)). YamlDotNet below 18.1.2 is affected by [GHSA-r5w3-c3gf-w53h](https://github.com/advisories/GHSA-r5w3-c3gf-w53h), a high-severity stack exhaustion through recursive node hashing. `Tamp.Migrate` passes that dependency on to its consumers, so anyone referencing `Tamp.Migrate` 1.21.1 or earlier should take 1.21.2. NuGet audit began reporting the advisory on 2026-12-22, which turned this repository's restore into an `NU1903` error. No other package and no API changed.

## [1.21.1] - 2026-12-03 - `tamp init` scaffolds a build project with nullable and implicit usings on

### Fixed

- **`tamp init` now generates a `build/Build.csproj` with `<Nullable>enable</Nullable>` and `<ImplicitUsings>enable</ImplicitUsings>`** ([#174](https://github.com/tamp-build/tamp/issues/174)). The generated `Build.cs` is written nullable-style (`null!` on injected members) but the project it shipped in had no nullable context, so the first `?` an adopter added produced CS8632, and the first unqualified `Environment` / `DateTime` / `InvalidOperationException` produced CS0103 or CS0246. All three templates (`minimal`, `library`, `monorepo`) share the one csproj renderer and all get the fix. The gap was invisible inside this repo because Tamp's own build project inherits both properties from `Directory.Build.props`.

  **Existing scaffolded repos are deliberately not touched.** `Build.csproj` is written with `WriteMode.Create`, so this only affects new `tamp init` runs. A repo scaffolded before 1.21.1 that wants the same behaviour adds the two lines to `build/Build.csproj` by hand; nothing else changes.

- `tamp init`'s "build/Build.cs already exists" refusal is written synchronously with `CancellationToken.None`, so a cancelled `init` can no longer truncate the explanation of why it refused ([#169](https://github.com/tamp-build/tamp/pull/169)). Same message, same exit code.

## [1.21.0] - 2026-11-20 - .NET 11 in, .NET 8 and .NET 9 out — and the SARIF default-severity bug the move exposed

### Changed

- **Every first-party assembly now multi-targets `net10.0;net11.0`** ([ADR 0015](docs/adr/0015-target-framework-strategy.md)). .NET 11 shipped on 2026-11-10; .NET 8 and .NET 9 reached end of support the same day. ADR 0015's rule is to add a TFM the day a release ships and drop one the day Microsoft ends its support, so this is that rule firing for the first time rather than a judgement call.

  `global.json` pins SDK **11.0.100**. That pin is load-bearing: SDK 10 cannot target `net11.0`, and `rollForward: latestFeature` will not cross a major version, so an environment without SDK 11 fails the build outright instead of quietly producing net10-only packages.

  **If you target `net8.0` or `net9.0`, stay on 1.20.0** — 1.21.0 carries no assets your project can resolve, and restoring it fails with NU1202 rather than falling back. Please read the next entry before you do: 1.20.0 is also the last release carrying a SARIF severity bug, and it is a security-relevant one.

- **`Tamp.NetCli.V8` and `Tamp.NetCli.V9` are retargeted, not retired.** Their assemblies now load on `net10.0` / `net11.0`, and they still wrap the `dotnet 8` and `dotnet 9` CLIs exactly as before. Which runtime a wrapper *runs on* and which CLI it *drives* are independent axes (ADR 0015), and locked-down environments keep older SDKs installed for years past EOL. Nothing about these packages' purpose changed.

- **`SARIF`: an absent `level` now reads as `Warning` on every target framework, instead of `None` on some of them** ([#166](https://github.com/tamp-build/tamp/issues/166)). This is a **behaviour change with security consequences**, and the reason it surfaced now is worth stating.

  `Tamp.Sarif`'s schema records are records with non-nullable properties carrying initializers — `SarifLevel Level { get; init; } = SarifLevel.Warning`, and eleven others. A property initializer like that is only honoured if the deserializer leaves absent JSON members alone. **.NET 11's `System.Text.Json` source generator leaves them alone. Every earlier runtime overwrites the member with `default(T)`.** `default(SarifLevel)` is `None`.

  So on net8, net9 and net10 — every runtime Tamp has ever shipped on — a SARIF result whose scanner omitted `level` was read as `SarifLevel.None`, the *least* severe value, where the declared default was `Warning`. Omitting it is legal: SARIF 2.1.0 §3.27.10 defers to the rule's `defaultConfiguration`, which itself defaults to `warning`. And because the value then round-tripped, Tamp **wrote `"level": "none"` back into the evidence file** — a finding of unknown severity recorded as benign. `SecurityPipelineMetrics.LevelToTag` tags the metric a gate reads from that value, so such a finding sat below any "warning and above" threshold. The other initialized properties could come back null the same way; `log.Runs[0]` on a log with no `runs` member threw a `NullReferenceException`.

  Fixed by enforcing each declared default in the accessor rather than trusting the runtime: readonly backing fields with coercing `init` accessors. Deliberate choices inside that fix —

  - Coercion is **null-only**, not `IsNullOrEmpty`. `SarifMerge.Combine` picks the first non-empty `Version` / `Schema` across logs, which requires `new SarifLog { Version = "" }` to stay expressible.
  - `Level` keeps a nullable **`LevelRaw`** companion (`[JsonPropertyName("level")]`) so an explicit `"level": "none"` stays `None` and an absent one stays absent on write. Defaulting on read must not become asserting on write.
  - `SarifLog.Schema` **lost its initializer entirely**; `SarifWriter` now stamps `SarifLog.CanonicalSchema` on any log that has none. A property default would have been clobbered on read by every pre-net11 runtime, which is the whole bug — and `SarifMerge` needs "no schema" to survive a parse as null.

  Nine regression tests in `SarifDefaultsTests.cs` pin this, and they run per-TFM: revert the source fix and they fail on net10 and pass on net11, which is how the cause was confirmed rather than inferred.

### Added

- **`Tamp.NetCli.V11`** — wrapper for the .NET 11 SDK CLI, starting at its own version per [ADR 0002](docs/adr/0002-package-naming-convention.md). Same surface as `Tamp.NetCli.V10`.

- **`Tamp.Components.NetCli.V11`** — concrete `dotnet` bodies for the `Tamp.Components` target shapes ([ADR 0020](docs/adr/0020-tamp-components.md)) driving the `dotnet 11` CLI. ADR 0015 only commits to the `NetCli.V{N}` package, but a consumer whose build script targets `net11.0` and composes via `Tamp.Components` needs this one: `Tamp.Components.NetCli.V10` drives SDK 10, which cannot build `net11.0` projects at all.

- **`SarifLog.CanonicalSchema`** — the SARIF 2.1.0 schema URI every log Tamp writes carries, exposed so consumers can assert on it instead of hardcoding the string.

- **The shipped version is announced on an issue when its release is published** ([#164](https://github.com/tamp-build/tamp/issues/164)). `CONTRIBUTING.md` required every closing comment to name its release, but an issue closed *before* the release is cut can only promise one — and the promise is what gets forgotten. #151 and #155 were both closed with "I will comment the version when it is cut", both shipped in 1.20.0, and neither got the comment. The link existed in one direction only: from the release notes to the issue, never back.

  `release.yml` now runs [`.github/scripts/announce-release.sh`](.github/scripts/announce-release.sh) after creating the Release. An issue is announced when **both** its number appears in the release notes **and** it carries the new `awaiting-release` label. The intersection is deliberate: notes also cite issues for context ("tracked in #162", "see the epic #58"), so announcing on every cited issue would claim a version for work that did not ship — a false statement, which is worse than a missing comment. Announcing on every labelled issue would be wrong the other way, for a fix merged after the tag. A missing comment is recoverable and the label keeps it visible; a wrong one is not.

  Never fails a release: by that point the packages are public and irreversible, so a problem announcing is a warning and nothing more. The script is dependency-free so it copies into the satellites.

  The publish job gains `issues: write`, scoped to that job alone.

  **#151 and #155 have been backfilled with 1.20.0.**

## [1.20.0] - 2026-11-05 - Security staging, SARIF dedup identity, and release notes that reach people

### Added
- **Corroboration between two tools is recorded instead of discarded** ([#156](https://github.com/tamp-build/tamp/issues/156)). `SarifDedup.Distinct` collapses duplicates *across* runs, so a finding two tools both reported was kept on whichever run came first in input order and the other tool's run showed nothing for it — with no record that it concurred. Agreement between two independent scanners is a signal, and a finding both tools see is worth triaging differently from one only one tool sees.

  The surviving result now carries **`tamp.alsoReportedBy`** (`SarifDedup.AlsoReportedByProperty`), a JSON array of the other tools' driver names in input order. Counts do not move — still one result per finding, which is what makes `CombineDistinct` useful; use `SarifMerge.Combine` when a consumer needs a result per reporting tool instead.

  The property is written only when a **different** tool's copy was dropped, so the multi-TFM Roslyn case the helper exists for adds nothing: "roslyn also reported this roslyn finding" is noise, not a second opinion. An uncorroborated finding gets no property at all, which is the distinction worth having. A run whose tool has no driver name is recorded as `(unnamed tool)` rather than silently omitted.

  The property name is public contract from here. Implementation note: the `JsonElement` is built with `Utf8JsonWriter` rather than `JsonSerializer.SerializeToElement`, because `Tamp.Sarif` is source-generation-only to stay AOT- and trimming-friendly and the reflection-based serialiser throws without a type-info resolver.

- **`SarifDedup.Distinct(log, keySelector)` and `SarifMerge.CombineDistinct(logs, keySelector)`** ([#155](https://github.com/tamp-build/tamp/issues/155)) — a key seam, so a caller with package-level findings is not forced to choose between full dedup and none. `SarifDedup.ComputeKey` is promoted to public **`SarifDedup.DefaultKey`** so a selector can compose onto it rather than reimplement it, which is what callers usually want: `$"{SarifDedup.DefaultKey(r)}|{purl}"`.

  No built-in "package key" is offered, deliberately: where component identity lives is producer-specific, and a built-in would have to guess.

  **Producer fingerprints are deliberately not the default key**, even though SARIF nominates `fingerprints` / `partialFingerprints` as a result's identity — a fingerprint is only as good as the producer. grype 0.112.0's `primaryLocationLineHash` identifies the package-version rather than the finding, with 35 distinct advisories against one package version sharing a fingerprint, so the same 299 results carry just **62** distinct fingerprints. Preferring them would turn a 10% collapse into a 79% one. There is a test pinning that.



- **An enforcement stage, after publication rather than before it** ([#151](https://github.com/tamp-build/tamp/issues/151)). Both publishing targets depended on the scan targets, so the natural way to add a gate — failing a scan on findings — skipped `SecurityPush` and `SecurityMetrics`, and therefore the SBOM push, the SARIF upload and the metrics, **in exactly the runs where findings existed**. Evidence arrived reliably when there was nothing to report and unreliably when there was.

  `tamp Security` is now three ordered stages: **collect** (`SecurityCollect`) → **publish** (`SecurityMetrics` + `SecurityPush`, unconditional) → **enforce** (`SecurityGate`). Every stage from collect onward is `AssuredAfterFailure()`, so failing the gate costs no evidence and one scanner crashing does not suppress the others' output.

- **`EnforceSecurityPolicy(SecurityEvidenceSummary)`** — the policy seam, called by `SecurityGate` after both publishing targets. Default implementation does nothing: a severity threshold is the adopter's decision, not core's. The summary carries per-scanner counts, `FindingsAtOrAbove(level)`, the SBOM, publication outcomes and `ReliabilityProblems`.

- **An evidence receipt** at `artifacts/security/security-receipt.json` (`SecurityReceiptFile`), written **before** the gate throws — the run where evidence matters most is the run where something went wrong. `findings` is `null`, not `0`, for a scan with no result, so a reader cannot mistake "no result" for "found nothing". A green publishing job is weak evidence that a consumer accepted anything, since most ingestion is asynchronous; the receipt is what gives a *missing* report a single meaning.

- **`SecurityExpectedScans`** — the scans the pipeline expects, which is what turns "did this scan run?" into an answerable question. An adopter who deliberately drops a scanner removes it here, stating that the surface is not covered rather than leaving a silent gap. The merged `sast.sarif` is deliberately not in the set: it derives from the OpenGrep and Roslyn outputs, and counting it too would double every SAST finding.

- **`SecurityPublicationStatus`** distinguishes `NotConfigured` (credentials unset — still a green outcome, as before) from `Completed`, `Incomplete` and `Failed`. An unsettled Dependency-Track analysis is now `Incomplete` and fails the gate rather than passing as a successful push.

### Changed
- **`SecurityGate` fails by default when the evidence cannot be relied on** — an expected scan that did not run, an unreadable output, an absent or empty SBOM, or a publication that was attempted and did not land. This is evidence integrity, not severity policy.

  **This is the one behavioural change that can fail a build that used to pass.** A scanner that is not installed previously produced a skipped target, zero findings and a green build. Three ways to go green again, the first two being the honest ones: install the scanner; remove it from `SecurityExpectedScans`; or set `SecurityRequireReliableEvidence` to `false`, which keeps the receipt and the `status` metrics so the gap stays visible even though it no longer blocks. Tamp's own CI is unaffected — nothing in it invokes the aggregate `Security` target.

  An SBOM that parsed but holds zero components counts as unreliable: every SCA result derived from it is *vacuously* clean, which is the most convincing kind of false negative.

- **Roslyn findings emit one status point per scan rather than one per file.** The Roslyn leg writes one SARIF per (project, TFM); those are now read as a single scan, so a corrupt file among them makes the whole scan `Unreadable` rather than silently understating the surface by an unmeasurable amount. Findings totals and tag keys are unchanged — they are still summed across files, not deduplicated.

### Fixed
- **`SarifMerge.CombineDistinct` no longer documented as the general multi-tool path** ([#155](https://github.com/tamp-build/tamp/issues/155)). It was described as "the common path when stitching together SARIF from sources that re-analyse the same source per TFM (Roslyn) or scan overlapping directories (multi-tool pipelines)", and the dedup key — `(ruleId, URI, line, column, logical fullyQualifiedName)` — has no component or version term of its own. A dependency scanner reports the advisory as `ruleId`, the lockfile as the URI, the same line for every result and the affected version only in the message text, so **distinct affected versions of one package collapsed into a single result**: the defect fixed in [tamp-grype#6](https://github.com/tamp-build/tamp-grype/issues/6), re-introduced by anyone following the documentation. Measured on grype 0.112.0's native SARIF, 299 results collapse to **268**.

  The guidance is now a condition rather than a category, because the key already has a slot for component identity: `CombineDistinct` is safe when the producer puts it in `logicalLocations.fullyQualifiedName`, and not when the producer puts the *path* there or omits logical locations. `Tamp.Grype` 0.2.0 puts the purl there, and the same document passes through 299 → 299.

  Also documents the attribution effect: duplicates are collapsed *across* runs, so a finding two tools both reported is attributed to whichever run came first in input order. Every run survives, so "which tools ran" stays answerable; "which tools found this" does not. The class summary previously read as a stronger guarantee than `CombineDistinct` gives. The behavioural fix ships alongside — see [#156](https://github.com/tamp-build/tamp/issues/156) under Added.

  No live misuse existed in the fleet: the only callers are the OpenGrep + per-TFM Roslyn merge in `SecurityPipelineBuild.SecurityScan`, which is exactly the case the helper was built for. That call site now carries a comment saying why it is correct there, and why the CVE and Trivy SARIFs must not be added to it.



- **A skipped security scan no longer reports as a clean one** ([#151](https://github.com/tamp-build/tamp/issues/151)). `SecurityPipelineMetrics.EmitFindingsFromSarif` returned `0` when the SARIF did not exist, and `EmitComponentsFromBom` did the same for a missing BOM, so `tamp.security.scan.findings_count` emitted the same observation — nothing — for *"this scanner ran and found nothing"* and *"this scanner never ran"*. An unsettled Dependency-Track analysis likewise logged a line and let `SecurityPush` go green. In all three places an **unknown** outcome was reported as a **good** one, which is the failure direction a security control must never take.

  Evidence now carries its own reliability instead of having it inferred from a count: `SecurityEvidenceStatus` is `NotRun`, `Unreadable` or `Completed`, and only the last makes a count of zero mean "looked and found nothing". New readers `ReadSarifScan`, `ReadSarifScanDirectory`, `ReadScan` and `ReadBom` return a `SecurityScanReport` / `SecuritySbomReport` saying *why* there is no result. `EmitFindingsFromSarif` and `EmitComponentsFromBom` keep their signatures and now emit the status too, so existing callers get the fix without a change.

  Two new counters carry the signal `findings_count` structurally cannot: **`tamp.security.scan.status`** and **`tamp.security.sbom.status`**, tagged by tool/producer and `status`. A clean scan emits no findings point, so absence of `findings_count` was never evidence of anything — **alert on `status="not_run"`**. Counts from an unreliable read are deliberately not emitted at all.

## [1.19.0] — 2026-11-04 — `tamp migrate nuke` (preview); PATH, regex and reliability hardening

### Added
- **`tamp migrate nuke`, preview.** `Tamp.Migrate` is now packable, and `tamp migrate …` runs it at the CLI's own version through `dotnet tool execute` (.NET 10 SDK; on older SDKs, install it with `dotnet tool install -g Tamp.Migrate`). Beyond the C# rewrite, it now rewrites the NUKE build project in place: `Nuke.*` references and properties go, and `Tamp.Core` plus the wrapper packages the build uses are added. It writes `tamp init`'s bootstrap (`tamp.sh`, `tamp.cmd`, and `dotnet-tamp` in the tool manifest, from the same source as `tamp init`), and refuses to run on a dirty git working tree (`--allow-dirty` overrides). A first dogfood on NSwag's NUKE build ([`docs/nuke-migration/dogfood-nswag.md`](docs/nuke-migration/dogfood-nswag.md)) found and fixed these silent failures:
  - the template `Configuration` class
  - qualified `Serilog.Log` calls
  - NUKE settings types that silently resolve to Tamp's
  - `Configure<T>` and lifecycle hooks
  - `Solution.AllProjects`, via a new `member` match kind
  - a wrong `[GitRepository]` row
- **`Solution` converts to its path** wherever a `string` is expected, as `AbsolutePath` already does and as NUKE's `Solution` does, so `DotNet.Build(s => s.SetProject(Solution))` compiles. It also makes the migrator's `auto` row `SetProjectFile(Solution)` → `SetProject(Solution)` correct as written. Before, the converted build didn't compile when the argument was a `Solution`.
- **`Tamp.Migrate`: the NUKE → Tamp rewriter** ([#131](https://github.com/tamp-build/tamp/issues/131), ADR 0021 Phase 2a). A separate dotnet tool, `tamp-migrate nuke [--root] [--build-dir] [--dry-run] [--package-major]`, so Roslyn stays out of the `tamp` tool every CI run installs (the packaging ADR 0021 settled). It parses the NUKE build with no restore and no compile, and applies the `auto` rows of the embedded `mapping.yaml`. No rule is hardcoded: base class, `Main` → `Execute<T>(args)` plus `.Default()` on the target (across partial files), usings (from a new `namespaces:` table), injection attributes, path helpers, the target DSL, and `DotNetTasks.*` → `DotNet.*` with every setting rewritten per the mapping. A call that ran a tool becomes `ProcessRunner.Run(DotNet.X(..))` in a statement, or the returned plan in `Executes(() => ..)`. Every other recognised site gets a `// TAMP-MIGRATE(<rule-id>): <what to do>` marker and is left alone, including unmapped verbs and settings, tool results that are used, families that aren't `auto`, and known gaps. `tamp-migration.json` / `.md` count each site as applied, assisted, manual or unmapped. A second run changes nothing.

### Changed
- **NUKE migration mapping, schema 0.2** ([#58](https://github.com/tamp-build/tamp/issues/58), Phase 2 step 1). `docs/nuke-migration/mapping.yaml` is now what `tamp migrate nuke` will apply. Every rule has a stable `id`, a `match` and `rewrite` from a closed vocabulary, a `marker` for anything not `auto`, and `verify`: the Tamp symbols it relies on. The new `tests/Tamp.Migrate.Tests` checks those symbols against Tamp.Core, Tamp.NetCli and Tamp.Components by reflection. That check corrected six rows of the reference:
  - `CreateOrCleanDirectory` maps to `DeleteDirectory().CreateDirectory()`, and `Copy` / `Move` map to `CopyTo` / `MoveTo`. `CopyFile`, `MoveFile` and `CreateOrCleanDirectory` don't exist in Tamp.
  - Serilog `Log.*` maps to console output, which Tamp captures per target. Build code has no `Log`.
  - NUKE's `.Consumes(Target)` can't be kept by name: Tamp's `Consumes` is a concurrency resource.
  - Calling a `[PathExecutable]` tool becomes `Tool.Plan(...)`.
  - `IsServerBuild` maps 1:1.
  - Components are covered (shipped in 1.17).
  
  New rows: CI-generation attributes, `.Unlisted()` → `.Internal()`, `.Description`, unmapped DSL calls, unshipped components, and more DotNet settings. Scope is NUKE 8+. ADR 0021 is accepted, with the Phase 2 design. The migration moves to 1.19 on the roadmap.



- **Sonar new-code reliability findings cleared** ([#132](https://github.com/tamp-build/tamp/issues/132)): ~45 sync-over-async call sites in `tools/findings-ingest` (S6966), the self-build script moved into a named namespace (S3903), and a test without an assertion (S2699). `PollingTests` now runs on a virtual `TimeProvider` ([#142](https://github.com/tamp-build/tamp/issues/142)), so its assertions no longer depend on how fast the machine is; `Polling.Until` takes the clock internally.

### Fixed
- **`tamp migrate` no longer suggests installing the .NET 10 SDK when the migration itself declined to run.** The forwarder printed its "`dotnet tool execute` needs the .NET 10 SDK; install `Tamp.Migrate` instead" hint on any non-zero exit, so a refusal on a dirty working tree came back with correct advice followed by irrelevant advice. The hint is now printed only for an exit code `Tamp.Migrate` does not produce itself, i.e. only when `dotnet tool execute` never got the tool running.

### Security
- **Every OS command Tamp launches is resolved to an absolute path first** ([#133](https://github.com/tamp-build/tamp/issues/133), Sonar S4036). `git`, `dotnet`, macOS `security` and Linux `secret-tool` went through the OS's own lookup, which on Windows searches the working directory before `PATH` and on every OS treats a relative or empty `PATH` entry as the current directory — so a planted `git.exe` in a checkout could be handed a secret. The new `ExecutableLocator` walks `PATH` itself, refuses relative entries and anything inside the current or the launch working directory, and prefers a known location where one exists (`/usr/bin/security`; the running `dotnet` host, then `DOTNET_ROOT`, so a repo-local SDK still works). `[FromPath]` tools keep the lenient walk: a tool the build deliberately puts on `PATH` under its own tree is a deliberate choice.
- **Tamp.Core's regexes run under one shared match timeout** ([#134](https://github.com/tamp-build/tamp/issues/134), Sonar S6444). `TampRegex` holds the single timeout and surfaces a hit as an `InvalidDataException` naming what was being parsed — never as "no match", which would silently drop a project from a solution or lose a remote URL. The `.git/config` remote-URL pattern was also rewritten off a lazy `.+?` followed by `\s*$`, which re-tried at every character and went quadratic on a long whitespace run.
- **CI and Release pin every external action to a commit SHA**, and `id-token: write` is scoped to the publish job alone ([#135](https://github.com/tamp-build/tamp/issues/135), Sonar S7637/S8233). A moved tag on an action in the publish job would otherwise have handed a third party the OIDC token that mints a nuget.org key. Dependabot now watches the pinned SHAs.

## [1.18.0] — 2026-11-04 — Long-running services: build cancellation, ManagedProcess, service.* events

### Added

- **`RepositoryPath` — one implementation of "express this scanner location relative to the source root"** ([tamp-syft#11](https://github.com/tamp-build/tamp-syft/issues/11), [tamp-grype#9](https://github.com/tamp-build/tamp-grype/issues/9)). `Tamp.Syft`'s `GitLabSbom` and `Tamp.Grype`'s `GrypeSarif` had each grown a private copy of this logic, and the copies had already diverged three ways — one handled `//` UNC prefixes and the other did not, one returned null for an unrooted path while the other returned it unchanged, one treated the root itself as unrooted — while both carried the same bug. Every future reporting wrapper needs exactly this function and would otherwise produce a fourth variant.

  **The bug:** a source root of `/` normalized to the empty string, which then read as "no root supplied" and rejected every absolute location. That made the one root value which correctly describes a scanner's virtual-filesystem output the one value that could not be used — syft records a lockfile at the root of the scanned tree as `/pnpm-lock.yaml`, already repository-relative but for the leading slash. `NormalizeRoot("/")` now yields `"/"`, and `Relativize("/pnpm-lock.yaml", "/")` yields `pnpm-lock.yaml`.

  **Mechanism here, policy at the call site.** `Relativize` answers one question — relative to that root, or not under it at all — and returns `null` for the second case. What to do about an unrooted location differs legitimately between wrappers: an SBOM profiler omits the property rather than emit a path GitLab cannot anchor, while a SARIF writer keeps the awkward absolute path because losing the only location a human has for a vulnerability is worse. Both are right, and neither belongs in core.

  Also fixes a defect neither issue mentioned: a root joined to a path by concatenation (`/src/repo//go.mod`) relativized to `/go.mod` — still absolute, which is precisely what must never reach a report. Redundant separators and `.` segments are collapsed, while `..` is deliberately **not** resolved, since resolving it would let a location escape the root it was just checked against. There is a test asserting that whatever `Relativize` returns is never absolute, across every root and location shape.

- **Every release now creates a GitHub Release, and every package points at its notes** ([#159](https://github.com/tamp-build/tamp/issues/159)). A release used to produce a NuGet package and a bare git tag, leaving two of the three places a human looks for "what changed" empty: the newest GitHub Release in this repo was **1.15.2** from 2026-09-27 while 1.19.0 was live on nuget.org, and `PackageReleaseNotes` was set nowhere, so the Release Notes section was blank for every package. `release.yml` had no `gh release` step — the three Releases that existed were made by hand and the habit lapsed for 15 consecutive tags, which is why this is automated rather than documented.

  `release.yml` now creates (or edits, so re-runs and backfills are idempotent) the Release for the pushed tag, with the body taken from that version's `CHANGELOG.md` section and the `.nupkg` files attached as assets. `CHANGELOG.md` stays the single source of truth; both surfaces are derived from it and cannot drift. The extraction lives in [`.github/scripts/changelog-section.sh`](.github/scripts/changelog-section.sh), dependency-free so it can be copied verbatim into the satellites, and it handles all four heading shapes in use across the org — bracketed or bare, em dash or hyphen, with or without a title.

  `PackageReleaseNotes` carries links rather than the text: embedded notes freeze at pack time and cannot be corrected, while a link always resolves to the current wording. **Deliberately no `#anchor`** — GitHub derives a heading anchor from the whole heading text, date and title included, so an anchor built from the version alone does not resolve and one built from the full heading would change every release. The release-tag URL is deterministic from the version and lands on that version's notes, so it supplies the per-version precision instead.

  The publish job's `contents` permission moves from `read` to `write`, scoped to that job alone, because creating a Release requires it.

  **Backfilled**: 49 GitHub Releases across 10 repos, so the Releases tab now matches nuget.org everywhere. Four tags (`v1.17.0`, `v1.17.4`, `v1.17.5`, and tamp-conformance `v0.1.1`) have **no `CHANGELOG.md` section at all** — the entries were never written. Their Releases say so plainly and link the commit range rather than reconstructing notes that would be guesswork.

- **Build-wide cancellation and orderly interrupts** ([#125](https://github.com/tamp-build/tamp/issues/125), part 1). `tamp` now handles Ctrl+C, SIGTERM and SIGHUP itself instead of being killed mid-build:
  - The first signal cancels the new **`TampBuild.BuildCancellation`** token (also passed to the new `Executes(async ct => ...)` overloads) and **`ProcessRunner` kills the running tool's whole process tree** and starts nothing new.
  - The running target finishes with the new status **`cancelled`** (`reason: "signal: SIGINT"`; no remedy, no failure handlers), later targets are `not_run`, and `AssuredAfterFailure` cleanup targets still run with a fresh token that cancels when the shutdown grace period ends (default 10 s, `--shutdown-timeout <seconds>` / `TAMP_SHUTDOWN_TIMEOUT`).
  - `build.finished` reports `status: "cancelled"`, `reason` and a `cancelled` count, and **the exit code is `128 + signal` on every OS** (130 SIGINT, 143 SIGTERM, 129 SIGHUP).
  - A second signal, or the grace period running out, forces the exit after killing child process trees.
  - Also: `ProcessCancelledException`, `ExecutionResult.InterruptSignal`, `IBuildReporter.OnTargetCancelled` (defaults to `OnTargetNotRun`), the `tamp mcp` run summary's `status` / `reason`, and the `cancelled` ADR-0018 outcome. Additive; the event schema stays `1.0`.
- **`service.ready` / `service.stopped` events for long-running services** ([#124](https://github.com/tamp-build/tamp/issues/124)). A target that starts a dev server, emulator or other long-running process can now say when it is usable (`kind`, `url`, optional `port`, `pid`, `processStartTime`, `readinessProbe`, `statePath`) and when and why it stopped (`reason`: `requested` | `signal` | `exited` | `timeout`, plus optional `pid`, `exitCode`, `durationMs`). The reason lets consumers tell a deliberate shutdown from a failure: a killed service reports a non-zero `tool.exited` code even when nothing went wrong. Emitted with `BuildEvents.ServiceReady(...)` / `BuildEvents.ServiceStopped(...)`, which can share the service's `tool.invoked` command span; `url` and `readinessProbe` are scrubbed through the redaction table. Additive: the schema version stays `1.0`. See [docs/agent-first.md](docs/agent-first.md#long-running-services).
- **`ManagedProcess`**: a long-running child process for targets that start a dev server, emulator or similar ([#125](https://github.com/tamp-build/tamp/issues/125), part 2). `ManagedProcess.StartAsync(plan, options)` emits `tool.invoked`, waits for a `Readiness` check (`Http` with optional loopback self-signed TLS, `Tcp`, `OutputMatches`, `When`), then `service.ready`, all on one command span parented to the starting target. Disposing it kills the whole process tree (optionally SIGTERM first on Unix) and records `service.stopped` (`requested`) and `tool.exited`; the stop is idempotent and safe across threads. An early exit throws with the output tail (`exited`), a readiness timeout throws `TimeoutException` (`timeout`), and an exit on its own after ready is recorded at once (`exited`). The executor stops managed processes on an interrupt (`signal`), kills them on a forced exit, and stops any still running when the build ends, so a service can serve later targets but never outlives the build.

### Changed

- Event sinks are now written under a lock, so an event emitted off the build thread (a forced exit) can't interleave with the main loop's.

## [1.17.6] — 2026-11-02 — `tamp init` scaffolds current Tamp; Windows shim fix

### Fixed

- **`tamp init`'s `tamp.cmd` no longer prints a stray `'m' is not recognized` error on Windows** ([#120](https://github.com/tamp-build/tamp/issues/120)). The shim's C# raw string carried the line endings of whatever checkout the CLI was compiled from (LF on the ubuntu release runner) and the first `rem` line held a UTF-8 em dash; under console code page 437, cmd.exe misreads an LF-only batch file containing a multi-byte character and runs a fragment of a later line. The shim is now always emitted with CRLF line endings, whatever OS built the CLI, and is pure ASCII. `tamp.sh` is likewise pinned to LF. The `%~dp0` trailing-backslash trim (not the cause) was dropped and paths now join directly onto `%~dp0`, which always ends in `\`. **Existing repos keep their broken copy:** the shim is written with `SkipIfExists`, so delete `tamp.cmd` and re-run `tamp init` (or convert it to CRLF and replace the em dash by hand) to pick up the fix.
- **`tamp init` scaffolds the newest released Tamp, not the CLI's own version.** `init` used to pin `Tamp.Core`, `Tamp.NetCli.V10` and the `dotnet-tamp` local tool to the running CLI's version, so a 1.17.3 CLI produced a 1.17.3 build project. Adding a satellite built against a newer core (`Tamp.Heft.V1` 0.1.0 requires `Tamp.Core >= 1.17.5`) then failed restore with NU1605 and nothing said why. `init` now looks up the newest stable `Tamp.Core` on the NuGet v3 flat-container feed (nuget.org by default; `TAMP_INIT_FEED_URL` points it at a mirror) with a 5 s cap, never picks a version older than the CLI, and pins all three to it. It prints the version and where it came from, and suggests `dotnet tool update -g dotnet-tamp` when the CLI is older than the scaffold. Offline, on timeout or on a bad response it falls back to the CLI's version with a one-line note; `init` never fails because the feed is unreachable. New `--tamp-version <x>` pins a version explicitly and skips the lookup. ([#119](https://github.com/tamp-build/tamp/issues/119))
- **Actionable message when a satellite needs a newer Tamp.Core.** When dispatch to the build project (`tamp <target>`, and `tamp mcp` runs) fails and restore reported NU1605 on a `Tamp.*` package, the CLI now says which package needs which version, what `build/Build.csproj` pins, and to raise `Tamp.Core`, `Tamp.NetCli.V10` and the `dotnet-tamp` tool pin together. It reads NuGet's own log from `obj/project.assets.json`, so the raw NuGet output is still shown above it. ([#119](https://github.com/tamp-build/tamp/issues/119))

## [1.17.3] — 2026-09-29 — TAMP004 approves Tamp.Http

### Changed

- **TAMP004 approves the `Tamp.Http` namespace.** `Secret.Reveal()` inside `Tamp.Http` no longer trips the `SecretRevealOutsideApprovedContextAnalyzer`. Tamp.Http is foundational egress infrastructure — its credential types (`BasicCredential`/`BearerCredential`/`CustomHeaderCredential`) must reveal a `Secret` to build the `Authorization` header, exactly the legitimate wire-egress role already approved for `Tamp.NetCli.V*`. Surfaced when the Components Phase 4 fleet migration bumped tamp-http's `Tamp.Core` (activating the analyzer) flagged its own credential classes. Peer framework-internal; now approved alongside `Tamp.Cli`/`Tamp.NetCli.V*`/`Tamp.Core`.

## [1.17.2] — 2026-09-29 — Fleet-ready component Test/Pack + ADR reconciliations

Unblocks the [Tamp.Components](docs/adr/0020-tamp-components.md) satellite-migration wave (epic [#57](https://github.com/tamp-build/tamp/issues/57) Phase 4) by making the `NetCli.V10` component bodies match what every satellite actually does, plus records three architectural decisions the `tamp-conformance` reverse-examination dogfood surfaced.

### Changed

- **`Tamp.Components.NetCli.V10` Test/Pack bodies match the fleet convention (ADR 0020 Phase 4 enabler).** `IDotNetTest` now collects coverage the way every satellite hand-rolls it — a `trx` logger + the `XPlat Code Coverage` collector, results under `artifacts/test-results`, and (when a `build/coverlet.runsettings` exists) that runsettings file — on top of the existing `--no-build`/`--blame-crash`. `IDotNetPack` now honors the `PACKAGE_VERSION` environment variable (the tag-driven release version), passing it as the `Version` MSBuild property. This closes the gap that blocked the satellite-migration wave: the component defaults previously did plain solution-wide test/pack, so adopting them would have dropped coverage (breaking SonarCloud) and the tag-driven version (breaking releases). With this, a satellite composes `class Build : TampBuild, IDotNetTest, IDotNetPack` and drops its bespoke Test/Pack targets. No public API change; degrades cleanly when no runsettings / `PACKAGE_VERSION` is present.

### Docs

- **ADR 0024 — OS-native credential store** as a null-tolerant leg of the `SecretBinder` chain (macOS `security` / Linux `secret-tool` / Windows Credential Manager); the store/binding side of ADR 0005's `Secret` type. ([#87](https://github.com/tamp-build/tamp/issues/87))
- **ADR 0025 — `Tamp.Security.Pipeline`** — a curated one-import supply-chain bundle (SBOM + CVE + SAST + config scan, env-gated push), every step overridable. ([#87](https://github.com/tamp-build/tamp/issues/87))
- **ADR 0005 amended (TAM-196): `Secret.Reveal()` is public, gated by TAMP004.** Reconciled the ADR/code drift the `tamp-conformance` dogfood flagged ([tamp#82](https://github.com/tamp-build/tamp/issues/82)): ADR 0005 still described `Reveal()` as `internal`/IVT-gated, but it became `public` + TAMP004-analyzer-gated in 1.6.0. Added an amendment section documenting the rationale and fixed the stale class-doc on `Secret`. No behavior change.

## [1.17.1] — 2026-09-28 — Zero-Trust overlay on the conformance evidence contract

Additive extension to the [attestation evidence contract](docs/adr/0023-attestation-evidence-contract.md) shipped in 1.17.0 — a patch, not a milestone (per [ADR 0022](docs/adr/0022-versioning-policy.md); the 1.18 slot stays reserved for the NUKE→Tamp migration). Lets a `conformance.evaluated` verdict carry the Zero-Trust / mandate overlay of the rule that produced it, so downstream `tamp-findings` can score ZTMM maturity and reconcile binary mandates directly from the evidence without re-joining to the rule-set.

### Added

- **Zero-Trust overlay on `conformance.evaluated`.** `ConformanceEvaluatedPayload` gains four optional, nullable fields — `ztPillar` / `ztFunction` / `ztStage` (the CISA ZTMM maturity trio) and `mandateId` (a binary operational mandate, e.g. `mfa`) — emitted via `BuildEvents.Conformance(...)`. A maturity verdict sets the trio; a mandate verdict sets `mandateId` instead; a plain control verdict sets neither (existing behavior). Fully **additive** — schema stays `1.0`, null fields are dropped on the wire, and existing consumers are unaffected. The ADR-conformance satellite (`tamp-conformance`) carries the same vocabulary on its rules, so the rule overlay and the emitted-verdict overlay are one consistent set that round-trips through generation-push and ingest.

**1.16 was skipped** — Components was complete but unreleased, so it bundles into 1.17 alongside the attestation evidence contract rather than forcing a redundant release push (per [ADR 0022](docs/adr/0022-versioning-policy.md); the migration tooling that had held 1.17 moves to 1.18).

The 1.17 line pairs **[Tamp.Components](docs/adr/0020-tamp-components.md)** — reusable targets via interface mixins ([epic #57](https://github.com/tamp-build/tamp/issues/57)) — with the **[attestation evidence contract](docs/adr/0023-attestation-evidence-contract.md)** — the additive `BuildEvent` surface downstream `tamp-findings` ingests as compliance evidence.

### Added

- **Attestation evidence contract (ADR 0023).** New `conformance.evaluated` `BuildEvent` for ADR-conformance evidence, carrying a four-valued `ConformanceVerdict` (`pass`/`fail`/`unknown`/`error` — matching the downstream `tamp-findings` model, where "the check never ran" is `unknown` and blocks, not a silent pass), the structured reason (`adrQuote` + `codeEvidence`), a reusable `Provenance` sub-record (`commitSha`/`rulesSha`/`method`/`modelId`/`verifyVerdict`) that lets a non-deterministic (LLM-produced) verdict be frozen as reproducible evidence, and optional `controlRefs` (control mapping, e.g. `CM-6`/`SA-15`). Emitted via `BuildEvents.Conformance(...)`. Fully **additive** — schema stays `1.0`; existing consumers are unaffected. The ADR-conformance review tooling that produces these events lives in a separate satellite; `diagnostic.emitted` enrichment (provenance/controls on other evidence sources) is a deliberate follow-up.

- **Interface target discovery (Phase 1, load-bearing).** `TampBuild.CollectTargets` now also walks the build's interfaces and collects `Target`-typed **default interface members**, so a build can compose targets from component interfaces: `class Build : TampBuild, ICompile, ITest, IPack`. A same-named `Target` on the build class (or a base class) **overrides** the component's (class-precedence); two *different* interfaces contributing the same target name with no class override is a **fail-closed** error naming both; and component target lambdas join the method map so a component can `.DependsOn(...)` another component's target by reference. Fully **additive** — a build implementing no component interface behaves exactly as before.
- **`Tamp.Components` package (Phase 2).** Tool-agnostic contracts: the `IHaz*` injection interfaces (`IHazSolution` / `IHazConfiguration` / `IHazArtifacts`) a build satisfies from its injected members, and the target-shape interfaces `IRestore` / `ICompile` / `ITest` / `IPack` that define target names + dependency wiring (Restore → Compile → { Test, Pack }) while leaving the tool call abstract — a `*Plan()` member that returns a `CommandPlan`, which the executor dispatches declaratively (fails the target on a non-zero exit; emits `tool.invoked`/`tool.exited`). Depends only on `Tamp.Core`.
- **`Tamp.Components.NetCli.V10` package (Phase 3).** The concrete `dotnet` bodies: `IDotNetRestore` / `IDotNetCompile` / `IDotNetTest` / `IDotNetPack` provide the Restore/Compile/Test/Pack `CommandPlan`s via the .NET 10 CLI (`Tamp.NetCli.V10`), reading the build's `IHaz*` values and bundling current best practice (`--no-restore`/`--no-build` chaining, `--blame-crash` on test). Compose a standard .NET build with `class Build : TampBuild, IDotNetTest, IDotNetPack`. (Converting a satellite's `Build.cs` onto it lands with the satellite migration wave once 1.16 publishes.)
- **`[OverridesComponent]` + TAMP007 analyzer (Phase 1b).** Declaring a build-class `Target` that shadows a same-named component target is the override (class-precedence), but it silently replaces the component's — so **TAMP007** warns unless the property is marked `[OverridesComponent]` (records intent) — a collision with a component is never silent. Quiet for normal targets, explicit interface implementations, and the component DIMs themselves.

## [1.15.2] — 2026-09-27 — Secret-derivation helper + public worker identity

Second adopter-friction patch (per [ADR 0022](docs/adr/0022-versioning-policy.md); 1.16 stays reserved for Tamp.Components).

### Added

- **`Secret.Derive(transform, name?)`** — produce a *derived secret* (the transmitted form of a secret: a base64 basic-auth header, a signed URL, a hashed token) so a wrapper can register **both** the raw and the transformed literal. Redaction matches values literally, so registering only the raw secret leaves a transformed form unredacted; `Secrets = new[] { pat, pat.Derive(BuildAuthHeader) }` scrubs either. The transform runs inside the framework boundary, so the call site never `Reveal()`s the raw value. Systemic fix for the "registered the raw secret but transmitted a transformed one" gap that recurs in encoding wrappers (e.g. [tamp-ado-git#5](https://github.com/tamp-build/tamp-ado-git/issues/5)).
- **`TampBuild.WorkerId` + `TampBuild.WorkerActor`** — consumer target code can now read the resolved worker id (same value the event stream stamps, precedence `TAMP_WORKER_ID` → CI actor → git author → `human:<login>`) and its `(Id, Kind)` split (`"agent:pool/3"` → `("pool/3","agent")`; bare ⇒ `human`). A hand-rolled ingest can send `actor {id,kind}` without re-deriving core's precedence (which risks drift). ([#77](https://github.com/tamp-build/tamp/issues/77))

## [1.15.1] — 2026-09-27 — Adopter-friction hardening

The first wave of real 1.15 agent-first adoption (two dogfood adopters) surfaced a batch of friction;
this release clears it. Per the new versioning policy ([ADR 0022](docs/adr/0022-versioning-policy.md))
this ships as a **patch** even though it contains breaking changes — a minor is a *planned feature
milestone* ([roadmap](ROADMAP.md); 1.16 is Tamp.Components), and adopter-driven fixes ride patches
instead of consuming it. Safe because every consumer pins Tamp packages exactly (no auto-propagation);
upgrades are deliberate.

### Breaking

- **`--reporter=json` now emits the canonical event stream, not the legacy flat shape.** The stdout machine channel is now the **same ADR-0019 envelope** as `--events` (`schemaVersion` / `type` / `buildId` / `runId` / `traceId` / `spanId` / `workerId` / `seq` / `payload.$type`), human console fully suppressed (framework decorations *and* target-body `Console` writes redirected off the stream). The pre-1.15 `JsonBuildReporter` shape (`{"event":"build.start","build_id":…}`, vocabulary `build.start` / `target.end`) and its public class are **removed** — one schema across both channels; `--reporter=json` and `--events <file>` compose. Migrate to the canonical vocabulary (`build.started` / `target.started` / `target.finished` / `build.finished`; target status `success|failure|skipped|not_run`; build status `succeeded|failed`). No first-party consumer used the flat shape ([Tamp for VS Code](https://github.com/tamp-build/tamp-vscode) reads `--list --format=json`, unchanged). ([#68](https://github.com/tamp-build/tamp/issues/68))
- **Argument parsing fails closed.** An **unrecognized `--flag`** (neither a framework flag nor a declared `[Parameter]`) is now a **hard error before any target runs**, instead of being silently ignored while the default graph runs — a typo like `--captures-logs` no longer runs side-effectful default work. A **misspelled/invalid `--enforce` value now errors** (e.g. `--enforce=agnet`) rather than silently leaving enforcement **Off**: a safety flag must not fail open. If you passed extra unknown flags deliberately, declare them as `[Parameter]`s or drop them. ([#70](https://github.com/tamp-build/tamp/issues/70))

### Added

- **`--help` / `-h`** — prints usage (the recognized flags) plus the callable target list and runs nothing. Previously there was no help flag, and passing one silently ran the default target graph. ([#70](https://github.com/tamp-build/tamp/issues/70))
- **`--verify-redaction`** — a self-test that proves the `--capture-logs` secret-redaction guarantee on disk: it writes a unique sentinel `Secret` through the same `RedactingTextWriter` the per-target log uses, to a real file, and shows the value replaced by its `<Secret:name>` placeholder (PASS/FAIL). The guarantee was previously unobservable — secrets pass as command-line arguments and never reach captured child output, so a clean log proved nothing. Docs note the literal-match caveat (a base64/url-encoded secret is a different, unregistered string and isn't redacted). ([#72](https://github.com/tamp-build/tamp/issues/72))
- **Zero-`Produces` coverage advisory** — a build that runs ≥1 target but declares no `Produces` anywhere emits a build-level `diagnostic.emitted` (`ruleId: tamp.produces.none`, level `note`) on the event stream — visible to an attestation consumer, quiet on the human console — so an adoption that records zero artifacts doesn't look healthy with nil attestation value. Audit coverage with `tamp --list --format json`. ([#63](https://github.com/tamp-build/tamp/issues/63))

### Fixed

- **`tamp mcp` guidance for consumer builds.** Running a consumer build exe with an `mcp` (or `init`) argument no longer prints the banner and runs the default target graph — it errors with a pointer to the supported entrypoint: `mcp`/`init` are verbs of the **global `tamp` tool** (run `tamp mcp` from the repo; it locates and drives your build). The build exe intentionally does not host the MCP server, which would pull the MCP SDK + Hosting into `Tamp.Core` and onto every satellite. Documented the entrypoint and the capability/`Requires*` fluent API (`.Capability(...)`, `.RequiresNetwork()`, `.RequiresDocker()`, `.RequiresAdmin()`) in `docs/agent-first.md`. ([#71](https://github.com/tamp-build/tamp/issues/71))
- **Imperative tool dispatch is now visible on the canonical stream.** A bare `ProcessRunner.Execute(plan)` from inside an `Executes(Action)` body — or a failure handler — previously emitted only an ADR-0018 span, so the tool invocation (and any non-zero exit on it) was absent from `--events`. It now emits `tool.invoked` / `tool.exited` (secret-scrubbed argv, one shared command span parented to the target), matching declarative dispatch. When a target finishes green *despite* a non-zero tool exit whose code was dropped, the executor emits a `tamp.tool.nonzero_ignored` note. New `ProcessRunner.Run(plan)` throws `ProcessExecutionException` on non-zero so an imperative body can fail the target in one line. ([#66](https://github.com/tamp-build/tamp/issues/66))

### Documentation

- **Reading the build outcome + `Produces` semantics** — `docs/agent-first.md` gains an exit-code section (tamp returns the first failed target's code; the pipe/backgrounding footgun; key automation off `build.finished.exitCode`) and documents `Produces` glob semantics (worktree-relative; a zero-match glob is a *missing artifact* that fail-closes `--from`, inert on a normal run), also on the `ITargetDefinition.Produces` XML doc. Confirms the `Fatal` exit path was always correct — the reported exit-0-on-failure was pipe loss, not a defect. ([#62](https://github.com/tamp-build/tamp/issues/62), [#64](https://github.com/tamp-build/tamp/issues/64))

## [1.15.0] — 2026-09-27 — Agent-first toolchain

The headline of this cycle is the **agent-first toolchain** ([ADR 0019](docs/adr/0019-agent-first-toolchain.md), epic [#7](https://github.com/tamp-build/tamp/issues/7)): Tamp now emits a canonical **machine output channel** and exposes an MCP **control surface**, so a coding agent is a first-class parallel worker rather than something screen-scraping the CLI. The guiding rule is *structure first, text second* — the human console is one **projection** of a single canonical event stream, never a separate code path. Everything here is **additive and opt-in**; the human console stays the default and every existing consumer (the 60+ satellites, `tamp-beacon`, `tamp-findings`) keeps working untouched. See [`docs/agent-first.md`](docs/agent-first.md).

### Added

- **Canonical event stream (`BuildEvent`)** — every build fact (build/target lifecycle, tool invoke/exit, diagnostics, artifacts, gates, secret-access) is emitted once as a typed event; the `IBuildReporter` console and the ADR-0018 OpenTelemetry spans/meters are projections of it, not parallel emitters. ([#8](https://github.com/tamp-build/tamp/pull/28), [#10](https://github.com/tamp-build/tamp/pull/32))
- **Agent NDJSON channel** — `--events <path>` / `TAMP_EVENTS` writes the newline-delimited event firehose to its own sink (additive, LF/UTF-8, flush-per-line); `--reporter=json` gives quiet stdout NDJSON with the banner suppressed. ([#9](https://github.com/tamp-build/tamp/pull/29))
- **Event vocabulary** — `tool.invoked` / `tool.exited`, `secret.access.requested` (name + capability, never the value), `diagnostic.emitted`, `artifact.produced`, `gate.evaluated`; argv is redaction-scrubbed. ([#11](https://github.com/tamp-build/tamp/pull/30))
- **Typed target results** — `target.finished` carries `outputs` (path + `sha256` + kind + size, from `Produces` globs), `inputsHash`, and on failure a `remedy { class, reproduce, hint }` — a command that re-runs *just* that failure. Plus the `BuildEvents` ambient emitter for target/helper code, and SARIF → `diagnostic.emitted` mapping. ([#12](https://github.com/tamp-build/tamp/pull/35), [#13](https://github.com/tamp-build/tamp/pull/34))
- **`tamp mcp` — MCP control surface** — runs Tamp as a Model Context Protocol server (stdio) exposing `list_targets` / `describe_target` / `plan` / `run_target` / `get_result` / `get_log`; plus introspection JSON (`--list` now reports `produces` + `capability`, and `--plan --format json`). ([#22](https://github.com/tamp-build/tamp/pull/40), [#39](https://github.com/tamp-build/tamp/pull/39))
- **Capability tiers** — targets/commands carry `Safe` / `Grey` / `SideEffectful` (revealing a `Secret` implies side-effectful); `--enforce=agent` denies side effects by default (elevate with `--allow-side-effects`), each decision emitted as `gate.evaluated`. Off by default — humans unaffected. ([#20](https://github.com/tamp-build/tamp/pull/37), [#21](https://github.com/tamp-build/tamp/pull/38))
- **Slice-running** — `--from <target>` / `--downstream` runs a target plus its transitive dependents, treating upstream as satisfied and **failing closed** when a declared upstream `Produces` artifact is missing. ([#15](https://github.com/tamp-build/tamp/pull/41))
- **In-target `--rule` filter** — scope a target to specific diagnostic rule ids; integrated into `remedy.reproduce` so a failure's reproduce command is rule-scoped when it can be inferred. ([#16](https://github.com/tamp-build/tamp/pull/42))
- **Would-skip cache advisory** — `--cache-advice` / `TAMP_CACHE_ADVICE` reports `target.finished.wouldSkip` when a target's declared inputs are unchanged (advisory only — it never actually skips; the migration primitive toward cache-aware execution). ([#17](https://github.com/tamp-build/tamp/pull/43))
- **Agent economics** — an always-on compact `FAILED (N):` summary (each failure with its reproduce command), plus opt-in `--capture-logs` / `TAMP_CAPTURE_LOGS` addressable per-target logs teed to a **redacted** `.tamp/logs/<buildId>/<target>.log` (secrets never hit disk), surfaced as `target.finished.logPath` and read lazily by MCP `get_log`. ([#23](https://github.com/tamp-build/tamp/pull/44))
- **Worker identity / attribution** — every event and artifact carries a resolved `workerId` (`TAMP_WORKER_ID` → CI actor → git author → `human:<login>`; agent ids look like `agent:pool/3`). Flows onto the ingest wire as `actor { id, kind }` ([`tamp-ingest-v1`](https://github.com/tamp-build/tamp-ingest-v1) v1.3) and is persisted by `tamp-findings`. ([#19](https://github.com/tamp-build/tamp/pull/45))
- **`DotNetTestSettings.BlameCrash` / `BlameCrashDumpType`** (`--blame-crash` / `--blame-crash-dump-type mini|full`) across `Tamp.NetCli.V8/V9/V10` — names the in-flight test when the test host process crashes. ([#5](https://github.com/tamp-build/tamp/pull/49))
- **XML documentation files now ship in the packages** — `dotnet pack` includes `lib/**/*.xml` next to each assembly, so consumers get IntelliSense and parameter docs. ([#3](https://github.com/tamp-build/tamp/pull/50))

### Changed

- **`FailureMode.Continue` no longer masks failure.** A target whose plan fails under `Continue` still runs its remaining plans and does not abort the build — but it is now recorded **Failed** and the process **exits non-zero**, instead of reporting `Done` with exit 0. This is a behavior change: a failing test suite under `Continue` previously produced a green CI run. Opt back into the old shared/soft behavior by dropping the target or gating it with `OnlyWhen`. ([#4](https://github.com/tamp-build/tamp/pull/48))
- **`Scratch()` directories now live under the worktree** (`.tamp/temp`) rather than the OS temp root, so parallel worktrees don't share scratch and cleanup is worktree-local. ([#14](https://github.com/tamp-build/tamp/pull/36))

### Fixed

- **Secret leak on failure** — `target.finished.OutputTail` (and the `IBuildReporter.OnTargetFailed` tail) captured raw child output; the failure tail is now redacted before it reaches any sink. ([#11](https://github.com/tamp-build/tamp/pull/30))
- **`ProcessRunner` stdout/stderr race** — concurrent stdout+stderr `DataReceived` writes are now serialized per line, closing a shared-buffer race in the redaction path. ([#31](https://github.com/tamp-build/tamp/pull/33))

### Dependencies

- **SourceLink.GitHub `8.0.0` → `10.0.401`** — clears advisory NU1902 (`Microsoft.Build.Tasks.Git`); fanned across all satellites. ([#26](https://github.com/tamp-build/tamp/pull/26))

## [1.14.0] — 2026-08-21 — Tamp.Sarif: dynamic-analysis fields

### Added

- **TAM-279 — SARIF members that carry a dynamic scan's payload.** `Tamp.Sarif`'s model was minimal enough that a DAST log arrived stripped to rule + severity + message + URI. New optional members on the existing records:
  - `result.webRequest` / `result.webResponse` (`SarifWebRequest` / `SarifWebResponse`) — protocol, version, method, target, headers, parameters, body, status code, reason phrase. The HTTP exchange is the single most actionable thing a dynamic scanner emits and had nowhere to land.
  - `result.properties` and `reportingDescriptor.properties` (`SarifPropertyBag`) — `tags` is modelled explicitly; every other member is preserved through `[JsonExtensionData]` so tool-specific payloads (a scanner's attack string, a confidence rating) survive a read/write round trip instead of being dropped.
  - `region.snippet` (`SarifArtifactContent`) plus `byteOffset` / `byteLength`.
  - `run.taxonomies`, `toolComponent.taxa`, `reportingDescriptor.relationships`, `result.taxa` (`SarifReportingDescriptorReference`, `SarifToolComponentReference`, `SarifReportingDescriptorRelationship`) — CWE classification, by either the rule-relationship or the direct result-taxa route.
  - `result.partialFingerprints` / `result.fingerprints`.
- 13 tests (`SarifDastFieldsTests`) against a fragment shaped like real ZAP output, covering parse, extension-data preservation, and full-document round trip.

### Notes

- **Two of these help static analysis too.** `region.snippet` has been a known gap — downstream mappers hardcode `Snippet = null` and cite this model, which weakens cross-build dedup for every SARIF scanner. And `reportingDescriptor.properties` carries the `tags` array Trivy uses to separate vulnerability / misconfiguration / secret findings under one tool name; consumers have been inferring that from rule-id prefixes.
- **Dedup semantics are unchanged.** Adopting `partialFingerprints` as the identity would alter collapsing behaviour for every tool that emits them (CodeQL does) — a separate, opt-in decision. A test pins the current key composition.
- **`SarifPropertyBag.AdditionalProperties` is `set`, not `init`**, unlike every other member in the schema. System.Text.Json binds init-only members through the record's deserialisation constructor, and an extension-data property cannot bind to a constructor parameter — it throws at serializer-configuration time and takes down parsing of the entire log. Documented at the property.
- Every new member is optional; a static scanner's log still round-trips byte-identically, which is asserted.


## [1.13.0] — 2026-05-25 — Tamp.Security.Pipeline metrics emission

### Added

- **TAM-274 / TAM-275 — Security-pipeline OTel metrics.** New `SecurityPipelineMetrics` static class with its own meter (`Tamp.Security.Pipeline`, separate from the framework-level `Tamp.Build` meter per ADR-0018) carrying two counters:
  - `tamp.security.scan.findings_count` — Counter<long>, unit `{findings}`. Tagged by `tool` (opengrep / roslyn / trivy / osvscanner / axecore / eslint / ...) and `severity` (none / note / warning / error per the SARIF level vocabulary). Emitted per (tool, severity) bucket after each scan.
  - `tamp.security.sbom.components_count` — Counter<long>, unit `{components}`. Tagged by `producer` (cyclonedx / syft / ...) and `type` (library / application / framework / container / operating-system / device / firmware / file / data / machine-learning-model / cryptographic-asset / platform / device-driver — CycloneDX component-type vocabulary; unknown values pass through verbatim).
- **`SecurityPipelineMetrics.EmitFindingsFromSarif(path, toolTag)`** — read a SARIF 2.1.0 file, group results by level, increment the counter per bucket. Missing files no-op silently; malformed files no-op with a stderr warning. Adopters who don't use the new `SecurityMetrics` target can call this directly from custom Targets.
- **`SecurityPipelineMetrics.EmitComponentsFromBom(path, producerTag)`** — same shape for the BOM.
- **`SecurityMetrics` Target** on `SecurityPipelineBuild` — depends on `Sbom` + every `SecurityScan*` target, reads the produced SARIF + BOM files, and emits all metrics in one pass. Added to the `Security` aggregate's `DependsOn` so it runs as part of `dotnet tamp Security`.
- **`SecurityMetricsToolTagForRoslynSarif`** + **`SecurityMetricsProducerTagForSbom`** virtual properties on `SecurityPipelineBuild` — override when an adopter has swapped the upstream tool (e.g. set the producer tag to `"syft"` when the `Sbom` target was overridden to use `Tamp.Syft`).
- New `tests/Tamp.Security.Pipeline.Tests/` project with 21 tests covering missing-file no-op, malformed-file warn-and-skip, multi-run aggregation, all severity / component-type buckets, custom-type passthrough, blank-type default fallback to `library`, and the public meter / counter name contract.

### Consumer note

The metrics flow through any OTel pipeline that subscribes to the `Tamp.Security.Pipeline` meter (or wildcard `Tamp.*`). First-party consumer: tamp.findings dashboard counter rings (per the tamp-ingest-v1 spec). tamp-beacon receives them transparently as part of its standard ADR-0018-compatible pipeline.

## [1.12.0] — 2026-05-25 — Hybrid split refactor: Wave 1+2 security wrappers move out to satellite repos

The Wave 1+2 supply-chain security wrappers shipped from this monorepo at 1.11.x. Per the satellite-per-tool precedent established by `tamp-sonar` / `tamp-adjacent-container` / `tamp-azure-app-service` / etc., each wrapper's release cadence should track its wrapped tool independently of the framework's core release cycle. TAM-254 splits the six Wave 1+2 wrappers out into their own satellite repos. Adopters see no break — package IDs and version lines continue uninterrupted.

### Moved (TAM-254)

| Package | Was | Now ships from | First satellite release |
|---|---|---|---|
| `Tamp.CycloneDx.V6` | `tamp` / `src/Tamp.CycloneDx.V6` | [`tamp-build/tamp-cyclonedx`](https://github.com/tamp-build/tamp-cyclonedx) | 1.11.2 |
| `Tamp.OpenGrep` | `tamp` / `src/Tamp.OpenGrep` | [`tamp-build/tamp-opengrep`](https://github.com/tamp-build/tamp-opengrep) | 1.11.2 |
| `Tamp.OsvScanner.V2` | `tamp` / `src/Tamp.OsvScanner.V2` | [`tamp-build/tamp-osv-scanner`](https://github.com/tamp-build/tamp-osv-scanner) | 1.11.2 |
| `Tamp.Trivy` | `tamp` / `src/Tamp.Trivy` | [`tamp-build/tamp-trivy`](https://github.com/tamp-build/tamp-trivy) | 1.11.2 |
| `Tamp.DependencyTrack.V1` | `tamp` / `src/Tamp.DependencyTrack.V1` | [`tamp-build/tamp-dependency-track`](https://github.com/tamp-build/tamp-dependency-track) | 1.11.2 |
| `Tamp.DefectDojo.V2` | `tamp` / `src/Tamp.DefectDojo.V2` | [`tamp-build/tamp-defectdojo`](https://github.com/tamp-build/tamp-defectdojo) | 1.11.2 |

Source + tests + csproj surface copied verbatim at the 1.11.1 sha; satellite csprojs migrated from local `ProjectReference` to the standard `TampCoreMode={project|package}` conditional pattern. Each satellite's dogfood Release workflow (3-OS × multi-TFM matrix, `tamp Push` to nuget.org after CI green) is wired identically to the existing satellite pattern.

### Changed in this repo

- **`Tamp.Security.Pipeline`** — the six in-tree `ProjectReference`s for the moved packages are now `PackageReference`s pinned via `Directory.Packages.props` (`Tamp.CycloneDx.V6 1.11.2`, `Tamp.OpenGrep 1.11.2`, etc.). Adopters consume the meta-package the same way; under the hood it now pulls the wrappers transitively from their satellites.
- **`build/Build.csproj`** — same flip. The dogfood `Security` target now exercises the wrappers via `PackageReference`, matching how external adopters consume them.
- **`Tamp.slnx`** — dropped the six `src/` and six `tests/` projects (and the leftover empty `Tamp.Syft.V1` stub dirs that survived the 1.11.1 reconcile).

### Why split now

Three pressures:

1. **Tool release cadences ≠ framework release cadence.** A `trivy` patch or an `osv-scanner` CLI surface tweak shouldn't require a Tamp.Core minor + a wave-coordinated re-release of every monorepo package. Each satellite ships on its tool's clock.
2. **Adopter pinning.** Adopters who want to pin `Tamp.Trivy` to a specific minor while continuing to take Tamp.Core minors had no clean lever inside the monorepo. Independent NuGet versions per satellite resolve this.
3. **Convention drift cost.** The Wave 1+2 packages were the only first-party wrappers still inside the monorepo. Every other satellite (50+) ships from its own repo. Bringing the security chain in line removes a special case from the architecture.

### Stays in this repo (deliberate)

- **`Tamp.Core` / `Tamp.Cli` / `dotnet-tamp` / `Tamp.NetCli.V{8,9,10}` / `Tamp.DotNetCoverage.V18` / `Tamp.Analyzers`** — the framework.
- **`Tamp.Sarif` / `Tamp.Sbom`** — typed contract packages. Every security-chain producer + sink references one or both; keeping them in the framework repo lets contract evolution land atomically.
- **`Tamp.Security.Pipeline`** — the meta-package that orchestrates the chain. It composes the satellite wrappers via `PackageReference`; its `SecurityPipelineBuild` base class is itself the cross-wrapper composition surface.

### Adopter impact

Zero break. Package IDs, namespaces, public APIs, and version lines are unchanged. Existing `<PackageReference Include="Tamp.CycloneDx.V6" Version="1.11.1" />` resolves transparently to the new satellite-published `1.11.2` on the next restore (NuGet's default min-version semantics).

## [1.11.1] — 2026-05-18 — Naming reconcile: drop duplicate `Tamp.Syft.V1`, rename `Tamp.OpenGrep.V1` → `Tamp.OpenGrep`

A cross-org review after 1.11.0 surfaced that two of the eleven new packages collided with the established satellite conventions:

### Removed

- **`Tamp.Syft.V1`** — duplicate of `Tamp.Syft` already shipping from the `tamp-build/tamp-syft` satellite repo at `0.1.0`. The satellite implementation is strictly better-designed (Tool-resolution via `[FromPath]`, five verbs — Scan/Convert/Attest/Version/CatalogerList — vs. one, object-init + fluent settings styles, 401-line test surface). `Tamp.Syft.V1 1.11.0` stays resolvable on nuget.org but should be deprecated with a pointer to `Tamp.Syft`.

### Changed

- **`Tamp.OpenGrep.V1` → `Tamp.OpenGrep`** — renamed to drop the `.V1` suffix per ADR 0002. OpenGrep was forked at 1.x with no prior 0.x line to break compatibility against, so the pin was over-cautious. Matches the org convention of unpinned names for tools where the major-line is expected to stay stable (cf. Tamp.Trivy, Tamp.Syft, Tamp.Grype, Tamp.Cargo, Tamp.Yarn). `Tamp.OpenGrep.V1 1.11.0` stays resolvable on nuget.org; adopters should switch to `Tamp.OpenGrep 1.11.1` and the V1 package should be deprecated.

### Notes — adopter migration

```diff
- <PackageReference Include="Tamp.OpenGrep.V1" Version="1.11.0" />
+ <PackageReference Include="Tamp.OpenGrep" Version="1.11.1" />

- using Tamp.OpenGrep.V1;
+ using Tamp.OpenGrep;
```

`Tamp.Security.Pipeline 1.11.1` already pulls the renamed `Tamp.OpenGrep`, so adopters who consume only the meta-package get the rename transparently when they update.

The remaining six wrapper-package migrations to their own satellite repos (TAM-256..261 — `Tamp.Trivy` → tamp-trivy, etc.) are tracked separately under TAM-254 and will land in subsequent releases.

## [1.11.0] — 2026-05-18 — Wave 1+2+3 security & compliance chain (TAM-234 / TAM-235 / TAM-236)

End-to-end SBOM → SAST → SCA → secrets/misconfig → DT/DD push chain across eleven new satellites + one one-import meta-package. Validated live against local Dependency-Track 4.14.2 + DefectDojo docker-compose stacks producing four distinct DefectDojo tests (SAST 505 findings + 3× SCA/secrets 0 findings on the Tamp tree) in ~40 s end-to-end. See [`docs/security-chain.md`](docs/security-chain.md) for the adopter recipe.

### Added — Wave 1 contract packages

- **`Tamp.Sarif`** (TAM-237) — SARIF 2.1.0 typed record set (`SarifLog`, `SarifRun`, `SarifResult`, `SarifLevel` with lowercase converter, `$schema` mapping, source-gen `JsonSerializerContext`), `SarifReader` / `SarifWriter` / `SarifMerge` static APIs, `IFindingSource` interface. 24 tests with JSON-equality round-trip.
- **`Tamp.Sbom`** (TAM-238) — CycloneDX 1.6 / 1.7 typed record set with first-class inline VEX (`CycloneDxVexState` / `CycloneDxVexJustification` / `CycloneDxVexResponse` as snake_case enums; `CycloneDxSeverity` lowercase; `bom-ref` hyphen preservation), `SbomReader` / `SbomWriter`, `ISbomSource` / `ISbomSink` interfaces. 36 tests including a real dotnet-CycloneDX-shaped doc with inline VEX.

### Added — Wave 1 wrappers

- **`Tamp.CycloneDx.V6`** (TAM-239) — `dotnet-CycloneDX 6.x` wrapper. Pinned to `.V6` because the 5→6 boundary renamed `--json` to `--output-format Json`, dropped `--include-xml` / `--exclude-transitive` / `--set-serial-number`, and the spec-version default shifted to 1.7.
- **`Tamp.OpenGrep.V1`** (TAM-240) — `opengrep 1.x` SAST wrapper. SARIF output by default; chose OpenGrep over Semgrep for license stability (multi-vendor governance, no Pro tier paywalling rules).
- **`Tamp.DependencyTrack.V1`** (TAM-241) — REST client for Dependency-Track v4.x. `UploadBomAsync` → `WaitForAnalysisCompleteAsync` (uses `Tamp.Polling.Until`) → `ExportFindingsAsync` (raw FPF passthrough — no SARIF normalisation in the middle, preserves DT-specific VEX-suppression rationale).
- **`Tamp.DefectDojo.V2`** (TAM-242) — REST client for DefectDojo API v2. `ImportScanAsync` / `ReimportScanAsync` + `ImportSarifAsync` / `ReimportSarifAsync` convenience overloads. Auth via `Token` scheme (not Bearer). **First-push idempotency** via `DefectDojoImportOptions.ProductName / EngagementName / TestTitle / AutoCreateContext` (default true) so reimport-scan works from build #1 without pre-creating tests.
- **`Tamp.Core.Polling.Until`** (TAM-243) — generic poll-until-condition helper. First consumer is DT's analysis wait; same shape fits Azure deployments + NuGet propagation. Bool return on timeout, propagates cancellation + condition exceptions, uses `Backoff` for wait strategy.
- **Roslyn analyzer SARIF leg** (TAM-248) — opt-in `SonarAnalyzer.CSharp` + `Roslynator.Analyzers` + built-in `Microsoft.CodeAnalysis.NetAnalyzers` activated by `/p:IncludeSecurityAnalyzers=true`; per-(project, TFM) SARIF via MSBuild's `<ErrorLog>`. Adds ~1400 findings on a clean tree that pattern-only SAST can't produce.
- **`Tamp.Sarif.SarifDedup` + `SarifMerge.CombineDistinct`** (TAM-249) — collapse duplicate results by `(ruleId, uri, startLine, startColumn)` preserving first-occurrence's run-of-origin. Drops multi-TFM finding triplication from 2.85x to 1.00x dup factor.

### Added — Wave 2 wrappers

- **`Tamp.OsvScanner.V2`** (TAM-250) — `osv-scanner 2.x scan source` wrapper. Cross-ecosystem SCA reading CycloneDX SBOM or per-language lockfiles, querying OSV.dev (npm / PyPI / Cargo / Go / Maven / NuGet / Packagist / Pub). SARIF default; also supports CycloneDX 1.4/1.5, SPDX 2.3, JSON, markdown, HTML, gh-annotations. Air-gap flags (`--offline` / `--offline-vulnerabilities` / `--download-offline-databases`).
- **`Tamp.Trivy`** (TAM-251) — single satellite, three subcommands: `ScanImage` (container OS-package + lockfile vulns), `ScanConfig` (IaC misconfig: Terraform / Kubernetes / Dockerfile / CloudFormation / Helm / Ansible), `ScanFilesystem` (source-tree secrets + misconfig + lockfile vulns). Shared `TrivyScanSettingsBase`. Unpinned name — pre-1.0 with stable CLI surface per ADR 0002.
- **`Tamp.Syft.V1`** (TAM-252) — universal SBOM producer via Anchore syft 1.x. Three subcommands: `ScanDirectory` (multi-ecosystem cataloger sweep), `ScanImage` (registry / docker / podman / OCI archive / OCI dir / Singularity), `ScanArchive` (single jar / war / zip / tar). Multi-output `-o format=file` support; ten output formats covered.

### Added — Wave 3

- **`Tamp.Security.Pipeline`** (TAM-253) — one-import meta-package. Abstract `SecurityPipelineBuild : TampBuild` pre-defines every Sbom / SecurityScanOpenGrep / SecurityScanRoslyn / SecurityScan / SecurityScanCveSbom / SecurityScanTrivy / SecurityPush / Security target. Adopter overrides only `SecurityProductName` + `SecuritySolutionPath` (both `abstract`); every target is `virtual` so individuals can be overridden. Reads `TAMP_DT_URL/API_KEY/PROJECT_UUID` and `TAMP_DD_URL/TOKEN/ENGAGEMENT_ID` env vars; producer half runs unconditionally, DT/DD push legs no-op cleanly when env vars are unset.

### Added — Docs

- **[`docs/security-chain.md`](docs/security-chain.md)** (TAM-246) — Wave 1+2+3 narrative, Quick adoption recipe for `SecurityPipelineBuild`, manual-wiring escape-hatch, locked decisions table (OpenGrep over Semgrep, CycloneDX over SPDX, FPF raw passthrough, reimport-after-first, polling over webhooks).
- **[`docs/security-env-vars.md`](docs/security-env-vars.md)** (TAM-243) — `TAMP_<TOOL>_<FIELD>` env-var contract; single source of truth across the `Tamp.Security.*` family.

### Changed

- `Directory.Build.props` gains a conditional analyzer pack (SonarAnalyzer.CSharp + Roslynator.Analyzers, scoped to non-test projects) and `<ErrorLog>` setting that activate only under `/p:IncludeSecurityAnalyzers=true`. Default Compile / Test / Pack / Ci builds are unchanged.
- `build/Build.cs` dogfooded — inherits `SecurityPipelineBuild` instead of defining the security targets inline (−165 lines).

## [1.10.0] — pending — adopter `IBuildReporter` plug-in via `[BuildReporter]` + per-target output-tail capture (TAM-230 foundation)

### Added

- **`[BuildReporter]` attribute** — marks `IBuildReporter`-typed fields/properties on a `TampBuild` for inclusion in the build's event-sink fan-out. The framework collects every marked member after parameter binding, composes them with the CLI-selected default reporter (Noop / Json), and dispatches every executor event to all of them via the new `CompositeBuildReporter`. Adopter satellites (Tamp.Telegram, Tamp.Slack, Tamp.Discord, custom) now plug into the build lifecycle without a Tamp.Core fork or a global static. Null-valued members are silently skipped so "only when configured" reporters work naturally.
- **`CompositeBuildReporter`** — fans events to N inner reporters in registration order; isolates failures so a misbehaving reporter doesn't starve the rest (the offending reporter's type name is written to `Console.Error`).
- **`TargetFailureDetail` record** — replaces the positional `(string name, TimeSpan duration, string failureReason)` parameter triple on `IBuildReporter.OnTargetFailed`. Carries the same three fields plus a new `OutputTail` capturing the last N lines (default 50) of the failing target's merged stdout+stderr. Wrapping the contract in a record makes future failure-context additions purely additive.
- **`TargetOutputBuffer` + `CapturingTextWriter`** (internal) — per-target ring buffer + `TextWriter` wrapper. The Executor instantiates one per target around its `CommandPlan` execution loop, so the failure payload's `OutputTail` is populated automatically for every failure path (exit-nonzero, action threw, requires-failed). 16 new tests across `CompositeBuildReporterTests`, `TargetOutputBufferTests`, `CollectBuildReportersTests`.

### Changed

- **`IBuildReporter.OnTargetFailed` signature** — was `(string name, TimeSpan duration, string failureReason)`; now `(TargetFailureDetail detail)`. Breaking change for implementers (signature) but additive in spirit (every field that was passed before is still on the record, plus the new `OutputTail`). The two in-tree implementers (`NoopBuildReporter`, `JsonBuildReporter`) are updated; the NDJSON event shape on the wire gains an `output_tail` field for failure events.

## [1.9.0] — 2026-05-13 — `--skip` / `--skip-deps` CLI flags + reflection-bound field warning suppressor + structured `--format=json` + NDJSON `--reporter=json`

### Added — `--list --format=json` (TAM-139)

Structured catalog output for the existing `--list` / `--list-tree` modes.
Required by VS Code (TAM-141..149) and Fleet (TAM-150..158) extensions; also
useful for CI log mining and third-party tooling.

```bash
dotnet tamp --list --format=json | jq '.targets[] | select(.depends_on | length > 0)'
```

JSON shape covers everything the IDE extensions need to render target trees,
parameter forms, and capability badges without parsing human-readable text:
`tamp_version`, `build_assembly`, `defaults`, `targets[]` (with `description`,
`phase`, `depends_on`, `order_after`/`order_before`, `triggers`, `triggered_by`,
`on_failure_of`, `requires_network`/`requires_docker`/`requires_admin`,
`tool_requirements`, `failure_mode`, `idempotent`, `timeout_ms`), and
`parameters[]` (with `name`, `type`, `description`, `default`, `env_var`).
14 new tests in `TargetCatalogJsonTests`.

### Added — `--reporter=json` NDJSON build event stream (TAM-140)

```bash
dotnet tamp Compile --reporter=json | jq -c 'select(.event=="target.end")'
```

New `IBuildReporter` abstraction with the existing text emit + a new
`JsonBuildReporter` that writes one NDJSON event per line. Events:
`build.start`, `target.start`, `target.end` (status = succeeded | failed),
`target.skipped`, `target.not_run`, `build.end`. Stdout in JSON mode contains
only NDJSON — the ASCII banner is suppressed and the framework's `==>` text
decorations are routed to `TextWriter.Null`.

Same `tamp.build.id` GUID emitted in `build.start` will flow into the OTLP
exporter spans once Tamp.Telemetry (TAM-129) lands — single ID across reporter
and telemetry. 15 new tests in `BuildReporterTests`.

### Added — `--skip <target>` / `--skip-deps` CLI flags (TAM-207)

### Added — `--skip <target>` / `--skip-deps` CLI flags (TAM-207)

DasBook canary friction batch #3 #10 (2026-05-13). NUKE has `--skip <target>`;
Tamp didn't. Adopters who wanted to bypass a specific upstream dependency
during debugging had to invoke a target lower in the chain — awkward.

- **`--skip <target>`** — treat the named target as already-satisfied. Its
  `Executes` block does NOT run; the target is recorded as `Skipped` with
  reason `skipped by --skip`. Dependents still execute normally. Flag is
  repeatable: `--skip A --skip B`. Inline-equals form supported too:
  `--skip=StampVersion`.

  ```bash
  dotnet tamp PackMsix --skip StampVersion
  ```

  Typo protection: if the named target doesn't exist in the build, the CLI
  errors with `tamp: --skip target 'XYZ' is not a known target.` and exits 2.

- **`--skip-deps`** — boolean. Treat every target in the execution order
  that is NOT one of the explicitly-named roots as Skipped. Useful for
  "I know what I'm doing, just retry this one target" debugging loops.

  ```bash
  dotnet tamp PackMsix --skip-deps
  ```

  Without an explicit target, `--skip-deps` errors (`--skip-deps requires
  an explicit target name.`) — skip-around-deps is meaningless if there's
  nothing to skip around.

### Added — TAMP005 analyzer: `[FromPath]` field-name shadowing (TAM-200)

DasBook canary friction batch #3 #3 (2026-05-13). The natural idiom
`[FromPath("cargo")] readonly Tool Cargo` shadows the static `Tamp.Cargo.Cargo`
facade when both are in scope — `Cargo.Build(Cargo, ...)` fails compile with
the confusing `Tool does not contain a definition for Build` error.

- **`Tamp.Analyzers.FromPathFieldShadowingAnalyzer`** — Roslyn analyzer that
  fires when a field decorated with `[FromPath]` or `[FromNodeModules]` has
  a name that shadows a public static class in any imported namespace.

  Suggested rename: `<Name>Bin` / `<Name>Tool` / `<Name>Cli` / `<Name>Exe`.
  The analyzer short-circuits silently for fields that already use one of
  these suffixes — no false positives on the canonical fix.

  Skips:
  - `using static X.Y.Z;` — brings members in, not the type
  - `using Foo = X.Y.Z;` — alias-resolution is handled differently
  - Non-static classes (instance members can't be called as `Name.Verb()`)
  - Internal accessibility (can't be the `using` target cross-assembly)

  14 new tests in `FromPathFieldShadowingAnalyzerTests` covering Cargo /
  Tauri shadowing detection, suggested-rename convention recognition, no-
  false-positives on un-imported satellite namespaces / non-static
  classes / internal accessibility, and special using forms (static / alias).

### Added — TAMP1001 / TAMP1002 diagnostic suppressors (TAM-206)

DasBook canary friction batch #3 #9 (2026-05-13). The adopter idiom
`[FromPath("cargo")] readonly Tool CargoBin = null!;` triggers
`CS0414: The field is assigned but its value is never used` when the field
is bound by Tamp's reflection binder but never explicitly read by adopter
code — a common case after bypassing one wrapper (e.g. `Tauri.Build`) for
another (`Cargo.Build`).

- **`Tamp.Analyzers.ReflectionBoundFieldWarningSuppressor`** — Roslyn
  `DiagnosticSuppressor` that silences:
  - **CS0414** (TAMP1001) — "field is assigned but never used"
  - **IDE0051** (TAMP1002) — "remove unused private member"

  Fires only on fields decorated with any of `[FromPath]`,
  `[FromNodeModules]`, `[Parameter]`, `[Secret]` (with or without the
  `Attribute` suffix; namespace-qualified forms recognized too).

  Ships bundled inside `Tamp.Core.nupkg` — adopters get the suppression
  automatically on upgrade; no separate package, no analyzer settings to
  configure.

### Tests

- **12 new tests** in `SkipTargetTests` — parsing (`--skip`, `--skip=X`,
  `--skip-deps`, multiple `--skip`, missing-value error), executor behavior
  (skip records as Skipped with correct reason; dependents still run;
  multi-skip; skipping the root; --skip-deps with single + multiple roots;
  default empty config preserves existing behavior).
- **25 new tests** in `ReflectionBoundFieldWarningSuppressorTests` — attribute
  recognition (short names, full names with `Attribute` suffix, namespace-
  qualified, with constructor arguments, mixed attribute lists, case
  sensitivity); control cases (no attributes, unrelated attributes, partial
  name match); SuppressionDescriptors are correctly configured.
- Total Tamp.Core.Tests: 659 (was 647). Total Tamp.Analyzers.Tests: 58 (was 33).
  All green across net8 / net9 / net10.

## [1.8.0] — 2026-05-13 — OS temp-path factories + build-scoped scratch dirs (TAM-202)

### Added

DasBook canary feedback was: adopters coming from NUKE expect FS operations
on `AbsolutePath` (path.CreateDirectory(), path.WriteText(), etc.). Most of
that surface was already on the type — we mirrored NUKE's idiom early — but
two real gaps remained: temp-path factories and lifecycle-managed scratch
directories.

**`AbsolutePath` — new static factories**

- **`AbsolutePath.GetTempDirectoryRoot()`** — host OS's temp root as an
  `AbsolutePath`. Non-creating; useful when composing temp paths manually.

- **`AbsolutePath.CreateTempDirectory(string? namePrefix = null)`** — creates
  a uniquely-named subdirectory under the OS temp root, returns the path.
  Default prefix `tamp`; explicit prefix makes post-mortem grepping of
  `/tmp` straightforward.

- **`AbsolutePath.CreateTempFile(string? extension = null)`** — creates a
  uniquely-named empty file under the OS temp root. Leading dot on the
  extension is optional (`".pfx"` and `"pfx"` produce the same result).

These are non-tracked — caller manages cleanup. For build scripts use
`TampBuild.Scratch(...)` instead, which tracks the directory and deletes
it at end of build.

**`TampBuild` — build-scoped scratch lifecycle**

- **`protected AbsolutePath Scratch(string? namePrefix = null)`** — allocate
  a temp directory tied to the build instance's lifetime. Auto-deleted at
  end of `Execute<T>` on every exit path (success, target failure,
  `InvalidOperationException`).

  ```csharp
  class Build : TampBuild
  {
      Target StageMsix => _ => _
          .Executes(() =>
          {
              var staging = Scratch("msix-staging");
              // Build the MSIX layout under `staging`; auto-cleaned at exit.
              Msix.SetAppxManifestVersion(staging / "AppxManifest.xml", Version);
          });
  }
  ```

- **`TAMP_KEEP_SCRATCH=1`** env override — set to preserve scratch dirs
  after the build exits. Accepts any non-empty value except `0` /
  `false` (case-insensitive). Useful for post-mortem inspection. Without
  it, every build cleans up its own `/tmp` debris.

**`AbsolutePath` — new convenience methods**

- **`CreateDirectory()`** — NUKE-style alias for `EnsureDirectoryExists()`.
  Idempotent, returns this for chaining.
- **`EnsureParentDirectoryExists()`** — ensures the parent dir exists.
  Returns this for chaining. Idiomatic before writing a file whose
  containing dir may not exist.
- **`Touch()`** — create an empty file if missing, update mtime if present.
  Parent dir is created as needed.
- **`AppendAllText(string)`** — append to file (create if missing).
- **`SizeBytes()`** — file size in bytes. Throws `FileNotFoundException`
  if the path isn't a file.
- **`CopyToDirectory(AbsolutePath dir, bool overwrite = true)`** —
  file-into-directory copy preserving the filename. Distinct from
  `CopyTo(...)` which treats its arg as the full destination path.

### Notes

- Additive surface only — no breaking changes. Adopters on 1.7.0 upgrade
  without code edits.
- `TampBuild.TemporaryDirectory` (the shared `<repo>/.tamp/temp` location)
  is unchanged; `Scratch(...)` is for per-allocation isolation and
  automatic cleanup, which `TemporaryDirectory` doesn't provide.
- Tests: 30 new unit tests in `AbsolutePathTests` + 12 new in
  `TampBuildScratchTests` (concurrency, env-override variants, idempotence,
  cleanup-with-content, dir-as-source rejection, missing-parent creation).
  Total Tamp.Core.Tests count: 647 → all passing across net8/net9/net10.

## [1.7.0] — 2026-05-13 — `WrapperSettingsBase` inheritance helper (TAM-197)

### Added

- **`public abstract class WrapperSettingsBase`** in `Tamp.Core` — optional base
  class for satellite wrapper settings classes that handle `Secret` values.
  Exposes a `protected static string Reveal(Secret)` helper. Inheritance from
  this base is now an additional approved context for the
  [TAMP004](https://github.com/tamp-build/tamp/wiki/Tamp-Analyzers#tamp004)
  analyzer.

  Discovery benefit: new contributors see "what's the canonical way to reveal
  a secret for a CommandPlan?" in the type system rather than only in analyzer
  documentation. Adopters can derive arbitrarily-named classes (not just
  `*Settings` / `*SettingsBase`) and still pass TAMP004 via the inheritance
  heuristic.

- **TAMP004 analyzer** extended to walk the inheritance chain — any class
  deriving (directly or transitively) from `Tamp.WrapperSettingsBase` is
  treated as approved regardless of its class name. Pure additive change; the
  existing `*Settings` / `*SettingsBase` name heuristic still works for
  non-deriving classes.

  4 new analyzer tests cover the inheritance path: direct inheritance with a
  non-`*Settings`-suffixed name, transitive inheritance through a mid-layer,
  and the negative case where an impostor `FakeBase` outside the `Tamp`
  namespace doesn't auto-approve a derived class.

### Migration

- **No retrofit required.** Existing satellites continue to work via the
  `*Settings` / `*SettingsBase` name heuristic. New satellites can opt in to
  `WrapperSettingsBase` inheritance if they prefer type-system-level
  blessing over the name heuristic.

- Pre-1.7.0 satellites that want stronger discipline can migrate at their own
  cadence. The migration is a single base-class change in the `*SettingsBase`
  file (`public abstract class FooSettingsBase : Tamp.WrapperSettingsBase`)
  + replacing `secret.Reveal()` call sites with `Reveal(secret)`.

## [1.6.0] — 2026-05-13 — kill the IVT-bump-per-satellite churn (TAM-196)

### Changed

- **`Secret.Reveal()` is now `public`** (was `internal`). The `[InternalsVisibleTo]`
  gate had become friction without protection — any IVT-listed assembly could already
  leak the value, and the real masking primitives (`Secret.ToString()` returning
  `<Secret:Name>`, the `CommandPlan.Secrets` collection for process-trace masking,
  and runner-side env-var masking) keep working regardless of `Reveal()`'s
  visibility.

  Every new satellite that handled a service-principal client secret / API key /
  cert password used to require a Tamp.Core minor bump + nuget propagation wait +
  satellite version-constraint update. Across the DasBook + Strata + HoldFast
  onboarding wave that was killing velocity. This change ends it.

  Visibility widening is non-breaking in C# — existing satellites continue to
  compile and run unchanged. Net-new satellites just call `secret.Reveal()`
  without needing to be added to any list anywhere.

### Added

- **TAMP004 Roslyn analyzer** — flags `Secret.Reveal()` calls outside an approved
  context. Approved contexts:
  - Classes whose name ends in `Settings` or `SettingsBase` (the canonical
    Tamp wrapper-settings shape every satellite uses)
  - Tamp framework internals: `Tamp.Core`, `Tamp.Cli`, `Tamp.NetCli.V*`
  - Test code: classes ending in `Tests`, or namespaces containing `.Tests`

  Catches the typical accidental-leak shape: `Logger.LogInformation("token={}",
  secret.Reveal())` from a build script or random helper class. `Secret.ToString()`
  would have masked the value; `Reveal()` defeats the masking.

  Bundled inside `Tamp.Core.nupkg` at `analyzers/dotnet/cs/` (same pattern as
  TAMP001 / TAMP002 / TAMP003) — adopters get it automatically with no extra
  PackageReference.

- 13 unit tests cover the approved-context heuristics + the negative cases that
  should fire.

### Removed (kind of)

- Stopped adding net-new satellites to `Tamp.Core/AssemblyInfo.cs`'s
  `[InternalsVisibleTo]` list. Existing entries are retained — they were there
  for non-Reveal internal surfaces too, and removing them mid-flight is a
  separate audit task. Going forward, no new satellite needs to be added.

### Migration

- **Adopters:** none needed. `Secret.Reveal()` going public is non-breaking; the
  TAMP004 analyzer warns rather than errors by default.
- **Satellite authors:** call `secret.Reveal()` from inside your `*Settings.cs` or
  `*SettingsBase.cs` classes; the analyzer recognizes the shape. If you're
  calling `Reveal()` from elsewhere, you'll get a TAMP004 warning pointing you
  at the recommended pattern (route the value through a `*Settings` class building
  a `CommandPlan`, or use `secret.ToString()` for diagnostic / logging
  purposes).
- **Follow-up:** TAM-197 layers a `WrapperSettingsBase` in Tamp.Core on top of
  this, replacing the analyzer heuristic with type-system-level enforcement.
  Backlogged until current canary-onboarding wave (DasBook + Strata + HoldFast)
  completes.

## [1.5.2] — 2026-05-13 — grant `InternalsVisibleTo` to `Tamp.Sccache`

### Added

- `InternalsVisibleTo("Tamp.Sccache")` so the new compile-cache satellite can
  `Reveal()` Azure connection strings and Redis passwords when emitting the
  backend env vars (`SCCACHE_AZURE_CONNECTION_STRING`, `SCCACHE_REDIS_PASSWORD`).
  Tamp.Sccache 0.1.0 declares a minimum Tamp.Core dependency of `[1.5.2,)`.

## [1.5.1] — 2026-05-13 — grant `InternalsVisibleTo` to `Tamp.MicrosoftStoreCli`

### Added

- `InternalsVisibleTo("Tamp.MicrosoftStoreCli")` so the new satellite can `Reveal()`
  Partner Center service-principal client secrets and certificate passwords when
  building the `msstore reconfigure` command line. No public API surface change in
  this package; pure access grant. Tamp.MicrosoftStoreCli 0.1.0 declares a minimum
  Tamp.Core dependency of `[1.5.1,)` for this reason.

## [1.5.0] — 2026-05-13 — async Executes overloads + TAMP002/TAMP003 analyzers + TAMP001.md doc

### Added

- **Three async `Executes(...)` overloads** on `ITargetDefinition` (TAM-181). Targets can
  now use `async () => await ...` lambdas directly without the `.GetAwaiter().GetResult()`
  bridge ceremony. The framework awaits the returned Task synchronously at the target
  boundary inside the Executor.

  ```csharp
  ITargetDefinition Executes(Func<Task> asyncAction);
  ITargetDefinition Executes(Func<Task<CommandPlan>> asyncPlanFactory);
  ITargetDefinition Executes(Func<Task<IEnumerable<CommandPlan>>> asyncPlanFactory);
  ```

  Surfaced during Strata's PR #226 adoption sweep where `async () => await mgmt.GetConfigReferencesAsync()`
  matched the existing `Executes(Action)` overload and silently no-op'd (state machine became
  `async void`, control returned to Tamp before the await completed). The natural shape now
  binds to `Func<Task>` and behaves correctly.

- **TAMP002 — `TampBuild subclass missing Execute<T>(args) dispatch in Main`** (TAM-179).
  Severity: Error. Fires when the compilation contains a class derived from `Tamp.TampBuild`
  but the assembly's `Main(string[])` method doesn't call `Execute` on a TampBuild-derived
  type. Catches the regression pattern that bit `tamp-ado-git` during the 2026-05-13 wave
  (default empty `Program.cs` Main + missing `build/Build.cs`) — `dotnet tamp Ci` failed
  with CS5001 at Release-pipeline time even though the satellite's slnx CI passed. Scoped
  strictly-to-Main for v0.1 per strata-scott's design vote (b); the call-graph-walk
  refinement (accepting `Execute` in a method Main delegates to) lands when an adopter
  hits it.

- **TAMP003 — `async lambda passed to Executes(Action) becomes async void`** (TAM-182).
  Severity: Warning. Fires at compile time when an async lambda binds to `Executes(Action)`
  rather than `Executes(Func<Task>)` AND the lambda body contains at least one `await`.
  Doubles as a soft adoption signal for the 1.5.0 overloads — adopters who haven't bumped
  Tamp.Core still get a build-time signal that the shape is wrong.

### Docs

- **`docs/analyzers/TAMP001.md`** — help-page target for the `HelpLinkUri` referenced
  by the TAMP001 diagnostic since 1.4.2. Patch authored by strata-scott from the
  adopter-who-just-hit-it perspective; structure trap → why → fix (three patterns) →
  suppression → why this matters. Resolves the 404 from earlier in the wave.

## [1.4.2] — 2026-05-13 — TAMP001 analyzer bundled in Tamp.Core (TAM-175 part a)

### Added

- **`Tamp.Analyzers` ships bundled inside the Tamp.Core nupkg** at `analyzers/dotnet/cs/`.
  Adopters who reference Tamp.Core get the analyzer automatically — no separate package
  install. Disable per-project via `<NoWarn>$(NoWarn);TAMP001</NoWarn>` if needed.

- **TAMP001 — `CommandPlan value is unobserved`** — warns at compile time when a method
  invocation that returns `CommandPlan` (or `IEnumerable<CommandPlan>`) appears as a
  statement expression inside an `Executes(Action)` lambda body. Catches the silent-no-op
  footgun from TAM-175 at compile time rather than at "why did my target report Done in
  6ms with no output?" time. 7 unit tests cover the rule's positive + negative cases.

  Wrong shape that fires TAMP001:
  ```csharp
  Target Build => _ => _.Executes(() => { DotNet.Restore(); DotNet.Build(); });
  //                                       ^^^^^^^^^^^^^^^^^   ^^^^^^^^^^^^^^^
  //                              TAMP001 fires on both — both plans are constructed and dropped.
  ```
  Right shape:
  ```csharp
  Target Build => _ => _.Executes(() => new[] { DotNet.Restore(), DotNet.Build() });
  ```

## [1.4.1] — 2026-05-13 — InternalsVisibleTo additions + Executes(Action) doc warning (TAM-175 part c)

### Added

- **`InternalsVisibleTo` for the new tamp-build satellites** so they can consume `Secret.Reveal()` for command-line construction:
  `Tamp.AdjacentContainer`, `Tamp.AdoGit`, `Tamp.Npm.V10`, `Tamp.AzureAppService`,
  `Tamp.PostgresFlex`, `Tamp.Kudu`. (Pre-existing satellites unchanged.)

### Changed — docs

- **`ITargetDefinition.Executes(...)` XML docs** now call out the three overloads explicitly and warn about the silent-no-op footgun on `Executes(Action)` when the lambda body contains unobserved `CommandPlan` return values. Reference: TAM-175 part c. The companion Roslyn analyzer (TAMP001) is filed separately and lands in a follow-up.

  Wrong shape (silent no-op):
  ```csharp
  Target Build => _ => _.Executes(() => { DotNet.Restore(...); DotNet.Build(...); });
  ```
  Right shape:
  ```csharp
  Target Build => _ => _.Executes(() => new[] { DotNet.Restore(...), DotNet.Build(...) });
  ```

### Notes

- Surfaced during the Strata Tamp adoption (STRATA-426 cutover). strata-scott hit the
  `Executes(Action)` footgun in PR #226; one of the new packages from tonight's wave
  exercises the `Secret.Reveal()` pattern that motivated the `InternalsVisibleTo` adds.

## [1.4.0] — 2026-05-12 — `tamp init` scaffolder + diagnostics emission contract (additive)

### Added — diagnostics emission via `System.Diagnostics.ActivitySource` (ADR 0018)

Tamp.Core now emits native OTel-compatible activity spans + meter signals from build execution, with **zero new dependencies** — uses only the .NET BCL. Same pattern ASP.NET Core uses; adopters wire up OpenTelemetry (or any other backend) by subscribing to the source names. The `Tamp.Otel` satellite (forthcoming) is a sub-100-line convenience that calls `AddSource("Tamp.Build.*")`; in-house pipelines can subscribe directly.

**Three activity sources** (consumers subscribe to any subset):
- `Tamp.Build` — root span per build invocation
- `Tamp.Build.Targets` — one span per executed target
- `Tamp.Build.Commands` — one span per `CommandPlan` dispatched

**One meter** (`Tamp.Build`) — counters for builds/targets/commands executed, histograms for durations, peak memory, GC allocations.

**Tags emitted include** (full taxonomy in ADR 0018):
- **Build span:** target plan, exit code, outcome, host facets (os/arch/cpu/memory), .NET runtime, CI vendor detection, outcome counts (succeeded/failed/skipped/not_run), failure pointer, high-res `duration_ns`, peak working set, failure-handler list.
- **Target span:** name, phase, status, deps, failure mode, duration_ns, start/end working-set RSS, GC allocations + gen0/gen1/gen2 collection counts, CPU time, action/command counts, attempt number (retry-mode reserved).
- **Command span:** executable, args count (never the args themselves — secret-leak surface), working dir, exit code, source target, duration_ns, child-process peak/private/virtual memory, child CPU times (user/system/total), thread/handle counts, stdout/stderr byte counts, had-stdin/had-secrets flags.

**Activity events:** `tamp.build.summary` snapshot event on the root span.

**Polyrepo project identification:** new `[BuildProject(Name=..., Area=...)]` attribute on the build class — **language-agnostic; pure-JS, Python, Rust, or mixed-stack builds use it identically to .NET builds**. Designed for products spread across multiple repos (HoldFast frontend / backend / infra; Strata api / functions / spa) — surfaces as `tamp.build.project.name` / `tamp.build.project.area` tags on the root span. Fallback chain when the attribute is absent: `[Solution]` filename if the build script happens to declare one (.NET-only sweetener; silently skipped otherwise) → repo directory name (works for any stack) → `"unknown"`. The recovery path is itself a tag (`tamp.build.project.name_source = attribute / solution / repodirectory / default`) so consumers can tell which fallback fired. Tamp does NOT require a .slnx / .sln to function — the build script itself is .NET (that's the framework's runtime), but what it builds can be anything (Yarn workspaces, Python packages, Rust crates, Helm charts, raw shell). The `Tamp.Otel` satellite maps the resulting tags to `service.name` / `service.namespace` OTel resource attributes at subscription time.

**Stability contract:** source names, span operation names, tag keys, and outcome vocabulary are pinned by ADR 0018 and verified by unit tests (`TampDiagnosticsEmissionTests`, `BuildProjectInfoTests`). Renaming or removing any tag is a breaking change requiring an ADR amendment. Additions are non-breaking and welcome.

**Zero-overhead when nothing subscribes:** `ActivitySource.StartActivity` returns null with no listeners; all tag-setters are null-guarded.

**Privacy by construction:** `plan.Arguments` content, env-var values, and stdin content never become tag values. Counts and metadata only.

### Added — Wave 10 (bootstrapping epic, v0.1.0 scope)

- **`tamp init`** — `Tamp.Cli` / `dotnet-tamp` gain a new top-level `init` subcommand that scaffolds a Tamp build into the current directory. Three files land:
  - `build/Build.cs` — minimal Build script using the 1.3.0 surface (`.Default()`, `.Internal()`, `CleanArtifacts()`, target-typed `DependsOn`)
  - `build/Build.csproj` — pins `Tamp.Core` and `Tamp.NetCli.V10` at the CLI's own version
  - `.config/dotnet-tools.json` — registers `dotnet-tamp` as a local tool (only if absent — existing tool manifests are preserved)

  Works offline by construction; the minimal template is embedded in the CLI binary. The federal / locked-down-environment on-ramp keeps working.

  ```
  cd your-empty-repo
  dotnet tool install -g dotnet-tamp
  dotnet tamp init
  dotnet tool restore && dotnet tamp Test
  ```

- **Solution detection** — `DotnetSolutionProbe` finds a single `.slnx` (or `.sln`) at the repo root and reports the detection result. Zero / multiple solution layouts surface via a probe-diagnostic message and the generated `Build.cs` falls back to `[Solution]` auto-discovery.

- **Idempotency** — `tamp init` refuses to overwrite an existing `build/Build.cs`. `--force` reserved for 0.2.0.

- **Flags** (v0.1.0): `--solution <path>`, `--dry-run`, `--list-templates`, `--help`.

- **Reserved flags** (parsed with helpful errors; implementations land in later versions): `--template <name>` (0.2.0), `--template-source <pkg>` (0.2.0), `--offline` (0.2.0), `--force` (0.2.0), `--with-ci <vendor>` (0.3.0), `--interactive` (0.4.0).

### Extension architecture (forward-looking, v0.2.0+)

The scaffolding stack is structured around two abstractions so future expansion is additive, not a refactor:

- **`IScaffoldTemplate`** — declares its `Name`, `Description`, and `MinimumTampCoreVersion`. Future templates implement this without touching the `init` command.
- **`IScaffoldTemplateSource`** — pluggable provider of templates. v0.1.0 ships:
  - `EmbeddedTemplateSource` (real) — the minimal template baked into the CLI binary, offline-capable.
  - `NuGetTemplateSource` (stub; throws with a clean "lands in 0.2.0" message) — the slot reserved for the NuGet-distributed template channel. When the implementation lands, `Tamp.Templates.Fullstack` / `Tamp.Templates.AspNet` / community packages become available via `tamp init --template <name>`. CLI registers sources in priority order (embedded first → offline on-ramp guarantee preserved).
- **`IRepoProbe`** — discovers facts about the working dir, contributes to `ScaffoldContext`. v0.1.0 ships `DotnetSolutionProbe`; future probes (`YarnWorkspaceProbe`, `DockerfileProbe`, `HelmChartProbe`) layer in additively.
- **Drift protection** — every template declares `MinimumTampCoreVersion`; CLI refuses on mismatch with an upgrade message. Template version skew across the ecosystem is bounded.

### Documentation

- Wiki **[Getting-Started](https://github.com/tamp-build/tamp/wiki/Getting-Started)** rewritten around `tamp init` as the three-line on-ramp.
- **`docs/sketches/tamp-init-v0.1.0.md`** captures the v0.1.0 scope ceiling, the extension architecture, and the v0.2.0 preview.

[1.4.0]: https://github.com/tamp-build/tamp/releases/tag/v1.4.0

## [1.3.0] — 2026-05-12 — `params Target[]` overloads + HoldFast cutover surface (additive)

### Added — TAM-162

- **`params Target[]` overloads on lifecycle dependency methods** — `DependsOn`, `After`, `Before`, `Triggers`, `TriggeredBy`, `OnFailureOf`. Resolves HoldFast's friction #14 from the 1.2.0 refactor. User writes:

  ```csharp
  Target Ci => _ => _
      .Default()
      .DependsOn(Test, Publish, FrontendBuild, DockerBuildBackend);
  ```

  Names resolve via a `Method → property-name` map the framework builds during target collection (the same reflection pass that registers targets). NUKE's approach — delegate equality via `MethodInfo` is stable across property-getter invocations because the lambda body compiles to a single method.

  Single-arg overloads (`DependsOn(Restore)`) keep using `[CallerArgumentExpression]` for source-identifier capture. The `params string[]` overloads stay for dynamic name composition. All three forms produce byte-equal `TargetSpec.Dependencies` lists.

  10 new tests in `CallerArgExprDependsOnTests` cover varargs for each of the 6 lifecycle methods, the 4-arg HoldFast-shape case, plus null-target and unmapped-delegate guards.

### Companion satellite ships in this wave

- **`Tamp.Helm.V3` 0.1.0** — new satellite. Verbs: `Upgrade`, `Template`, `Lint`, `Package`, `Push`. Both fluent `(Tool, Action<TSettings>)` and object-init `(Tool, TSettings)` overloads from day-1. Settings spec per HoldFast's cutover ask covers the full `helm upgrade --install` surface (Chart, Release, Namespace, Version, Wait, Timeout, CreateNamespace, Atomic, AddValuesFile, SetValue, AddValues, Force, ReuseValues, ResetValues, WaitForJobs, HistoryMax, Description). `Push.SetPlainHttp(bool)` for in-cluster `localhost:32000`-style registries. `Package.SetSign(true)` requires a `Secret` passphrase (Helm v3 has no `--passphrase-file`; the wrapper attaches it to `CommandPlan.Secrets` for redaction and documents the gpg-agent / loopback-pinentry CI setup).

- **`Tamp.Http` 0.1.1** — adds `HttpProbe.WaitForHealthy(url, timeout, ...)` static helper for post-deploy smoke targets. Optional params: `interval` (default 2s), `headers`, `isHealthy` async predicate (for body-content checks), `HttpClient` (for self-signed certs / proxies), `CancellationToken`. Transient errors (`HttpRequestException`, per-request `HttpClient` timeout) are treated as retryable. `TimeoutException` on budget exhaustion includes last status, attempt count, last transport error.

### Documentation

- **Wiki Pitfalls page** — new. Covers the CleanArtifacts blast-radius pattern (HoldFast's friction #12 headliner), yarn berry post-disaster recovery (`rm -rf node_modules .yarn/install-state.gz`), and BuildKit migration warnings (`SecretsUsedInArgOrEnv` informational lint).
- **`Build-Script-Authoring` → Common idioms section** — image-tag idiom, fan-out target with `params Target[]`, post-deploy smoke probe with `HttpProbe.WaitForHealthy`.
- **`Tamp-Docker` page** — Docker.Push insecure-registry / multi-tag / `[Secret]`-credential idioms sections, buildx-warnings migration callout.

[1.3.0]: https://github.com/tamp-build/tamp/releases/tag/v1.3.0

## [1.2.0] — 2026-05-11 — Object-init overloads + ADR backfill (additive)

### Added — TAM-161

- **Object-init overloads** on every `Tamp.NetCli.V8/V9/V10` wrapper method that accepts settings: `Restore`, `Build`, `Clean`, `Test`, `Pack`, `Publish`, `NuGetPush`, `Format`, `FormatWhitespace`, `FormatStyle`, `FormatAnalyzers`. Both authoring styles are supported:

  ```csharp
  // Fluent (canonical in docs and `tamp init` templates):
  DotNet.Build(s => s.SetProject(Solution.Path).SetConfiguration(Configuration));

  // Object-init (alternative):
  DotNet.Build(new() { Project = Solution.Path, Configuration = Configuration });
  ```

  Both produce byte-equal CommandPlans. NUKE migrants stay in the fluent paradigm; new adopters who prefer C# object-initializer syntax get a matching shape.

### Satellite fanout — coordinated with this release

The 1.2.0 cut also lands object-init overloads across every first-party satellite that exposes verb wrappers (17 satellites; 6 satellites are typed-client/orchestrator shape and N/A). Tool-bound wrappers (`(Tool, Action<TSettings>)`) gain `(Tool, TSettings)` siblings — same pattern, preserves tool resolution. Each satellite cuts its own patch bump alongside this release; see each satellite's CHANGELOG for verb counts. Adopters who pin satellites get the new shape on next restore.

Surface summary (overload counts per satellite with verb wrappers):

| Satellite | New overloads | Version |
|---|---|---|
| `Tamp.Docker.V27` | 27 (top-level + Compose + Buildx) | 0.3.0 → 0.3.1 |
| `Tamp.EFCore.V8/V9/V10` | 13 × 3 = 39 | 0.2.0 → 0.2.1 |
| `Tamp.AzureCli.V2` | 15 (top-level + Group + Account + Bicep) | 0.1.0 → 0.1.1 |
| `Tamp.CodeQL.V2` | 14 (Database + GitHub + Resolve + Pack + Query + top-level) | 0.1.0 → 0.1.1 |
| `Tamp.Yarn.V4` | 13 (top-level + Workspaces + Npm) | 0.1.0 → 0.1.1 |
| `Tamp.GitHubCli.V2` | 10 (Pr + Issue + Release + Api) | 0.1.0 → 0.1.1 |
| `Tamp.Turbo.V2` | 9 | 0.2.0 → 0.2.1 |
| `Tamp.Vite.V5` | 9 (Vite + Vitest) | 0.1.0 → 0.1.1 |
| `Tamp.Playwright.V1` | 9 | 0.1.0 → 0.1.1 |
| `Tamp.Bicep` | 5 | 0.1.0 → 0.1.1 |
| `Tamp.AzureFunctionsCoreTools.V4` | 5 (`Func.*`) | 0.1.0 → 0.1.1 |
| `Tamp.TruffleHog.V3` | 4 | 0.1.0 → 0.1.1 |
| `Tamp.GraphQLCodegen.V5` | 2 | 0.1.0 → 0.1.1 |
| `Tamp.AzureStaticWebApps.V2` | 2 (`Swa.*`) | 0.1.0 → 0.1.1 |
| `Tamp.SonarScanner.V10` | 2 (Begin + End) | 0.3.0 → 0.3.1 |
| `Tamp.GitVersion.V6` | 1 | 0.1.0 → 0.1.1 |
| `Tamp.ReportGenerator.V5` | 1 | 0.1.0 → 0.1.1 |

N/A (typed-client/orchestrator shape — no `CommandPlan`-returning verb wrappers): `Tamp.Http`, `Tamp.Coverlet.V6`, `Tamp.AdoRest.V7`, `Tamp.AdoServiceConnection.V1`, `Tamp.ServiceBus.V7`, `Tamp.Testcontainers.V4`.

### Documentation backfill

- **9 ADRs written** (TAM-9 through TAM-20): ADR 0003 (build scripts are .NET console projects), 0004 (CommandPlan as universal wrapper output), 0005 (Secret as a distinct type), 0008 (SemVer policy), 0010 (HostProfile built once at startup), 0011 (Target authoring via fluent property DSL), 0012 (declarative resource consumption), 0013 (schema-driven wrapper generation), 0014 (shell strategy: pwsh-only when shell is required). All under `docs/adr/`.
- **README + `docs/index.md` refresh** — version table reflects every shipped satellite; status line current; new-surface highlights from 1.1.0 + 1.2.0 (`.Default()`, `.Internal()`, `CleanArtifacts()`, `[FromPath]`, `[FromNodeModules]`, `[CallerArgumentExpression]` overloads, object-init overloads).
- **Wiki refresh** — Build-Script-Authoring + Module-Catalog + per-wrapper pages reflect the 1.1.0+ shape (no `.TopLevel()`, no `nameof()`, examples lead with the modern surface).

[1.2.0]: https://github.com/tamp-build/tamp/releases/tag/v1.2.0

## [1.1.0] — 2026-05-11 — Build.cs concision pass (BREAKING)

### Breaking — `.TopLevel()` default inverted

- **Targets are listable + callable by default.** `.TopLevel()` is now a no-op marked `[Obsolete]` for back-compat.
- **`.Internal()` is the new opt-out.** Internal targets are hidden from `--list` AND non-callable from CLI. Direct invocation fails with a friendly error listing dependent targets.

**Migration**:

| Before (1.0.x) | After (1.1.0) |
|---|---|
| `Target Pack => _ => _.TopLevel().Executes(...);` | `Target Pack => _ => _.Executes(...);` (TopLevel was the default-explicit marker; now implicit) |
| `Target _Helper => _ => _.Executes(...);` (was hidden via "no TopLevel anywhere") | `Target _Helper => _ => _.Internal().Executes(...);` (explicit opt-out) |

The `.TopLevel()` call sites still compile (no-op + obsolete warning). The TAMP001 Roslyn analyzer (forthcoming, separate package) will offer a code-fix to delete them.

`.Internal()` and `.Default()` are mutually exclusive — declaring both throws at startup. Internal targets with no incoming dependency edges emit a stranded-internal warning ("will never run") but the build continues.

### Added — kill `nameof()`

- **`[CallerArgumentExpression]` overloads** on `DependsOn`, `After`, `Before`, `Triggers`, `TriggeredBy`, `OnFailureOf`. User writes `.DependsOn(Restore)`; the C# 11+ compiler injects `"Restore"` as the captured-expression string. No `nameof()`, no Expression trees, zero runtime overhead.
- Existing string overloads remain — `.DependsOn("Restore")` and `.DependsOn(nameof(Restore))` still compile and work.
- Validator normalizes the captured expression (strips leading `this.`) and rejects complex expressions (`Restore ?? Compile`, method calls) with helpful error messages.
- IntelliSense filters to `Target`-typed members of the build class when the user types `_.DependsOn(`. Significantly better discovery than `nameof()` which surfaced every member.

### Added — `.Default()` decorator

- Any target can opt into being the default invocation target via `.Default()`, regardless of its name. Replaces the convention-based "target literally named `Default` or `Ci`" fallback as the canonical mechanism.
- At most one target may be marked default per build (across partial-class files too — reflection collects them uniformly). Multiple defaults throw at startup with all names listed.
- Name-based `Default`/`Ci` fallback preserved for back-compat when nothing is marked.

### Reference

Concision impact on the canonical Compile target:

```csharp
// 1.0.x (7 lines):
Target Compile => _ => _
    .TopLevel()
    .DependsOn(nameof(Restore))
    .Executes(() => DotNet.Build(s => s.SetProject(Solution.Path).SetConfiguration(Configuration)));

// 1.1.0 (5 lines):
Target Compile => _ => _
    .DependsOn(Restore)
    .Executes(() => DotNet.Build(s => s.SetProject(Solution.Path).SetConfiguration(Configuration)));
```

Total: 561 Tamp.Core tests green (up from 525) across net8/9/10.

[1.1.0]: https://github.com/tamp-build/tamp/releases/tag/v1.1.0

## [1.0.10] — 2026-05-11

### Added — HoldFast trial wave 6 (TAM-127, Critical)

- **`TampBuild.CleanArtifacts()` helper.** Replaces the unsafe `RootDirectory.GlobDirectories("**/bin", "**/obj")` pattern previously documented as the recommended `Clean` shape. The helper iterates `Solution.Projects` (typed contract) and deletes only each project's `bin/` and `obj/` directories plus the conventional `artifacts/` root. NEVER globs the repo tree.
  - **Self-deletion guard built in**: skips the project whose entry assembly is currently executing (detected via `Assembly.GetEntryAssembly().Location`). No `build/`-exclusion boilerplate required.
  - **Solution resolution**: when called without arguments, reflects over the build instance for a `[Solution]`-injected `Solution` field or property and uses it.
  - **Idempotent**: re-runs are safe.
  - Canonical usage:
    ```csharp
    class Build : TampBuild
    {
        [Solution] readonly Solution Solution = null!;
        Target Clean => _ => _.Executes(() => CleanArtifacts());
    }
    ```

### Background

HoldFast trial friction #12 demonstrated catastrophic blast radius on the `**/bin` glob pattern previously documented in TAM-118: 531 tracked files deleted in 14 seconds on the real HoldFast monorepo. The pattern matched `node_modules/*/bin/`, tracked SDK source dirs (Ruby `bin/console`, Node `bin/clean-dist.sh`), and Playwright-fixture-bearing `tests/**/bin/Debug/.playwright/`. The fix at the framework level — not just the docs — closes the foot-gun for every adopter.

[1.0.10]: https://github.com/tamp-build/tamp/releases/tag/v1.0.10

## [1.0.9] — 2026-05-11

### Added — HoldFast trial wave 2 (Tamp.NetCli.V8 / V9 / V10)

- **`DotNet.Clean()` verb (TAM-112).** Wraps `dotnet clean` across all three NetCli majors. Settings cover the standard knobs: Project (positional), Configuration, Framework, Runtime, Output, NoLogo, Verbosity. Closes the wrapper-completeness gap holdfast hit when porting their Clean target.
- **TRX overwrite mitigation for solution-mode `dotnet test` (TAM-111).** When `SetProject` targets a `.sln`/`.slnx` AND a TRX logger string carries a static `LogFileName=foo.trx`, the wrapper rewrites it to `LogFilePrefix=foo` so VSTest auto-disambiguates the output per assembly. Previously, solution-mode runs against multiple test projects overwrote the same TRX once per project — only the LAST assembly's results survived (holdfast saw 1,152 of 3,172 tests in the final file). Default-on for the friendlier shape; opt out via `SetAutoExpandTrxForSolution(false)` to preserve literal logger strings. Non-TRX loggers, TRX loggers without `LogFileName`, and `.csproj` projects pass through unchanged.

### Notes

- Tamp.Core itself is unchanged from 1.0.8 — the version bump is a Directory.Build.props artifact of TAM-81's monolithic-version convention. Consumers of Tamp.Core alone can stay on 1.0.8.

[1.0.9]: https://github.com/tamp-build/tamp/releases/tag/v1.0.9

## [1.0.8] — 2026-05-11

### Added — HoldFast trial wave 1 (TAM-108, 109, 113, 115, 116)

- **`[FromPath("name")]` attribute + `Tool.FromPath()` / `Tool.TryFromPath()` factories (TAM-115).** Resolve native executables on `PATH` with Windows extension probing (`.cmd / .exe / .bat / .ps1 / no-ext`). `Optional = true` injects null when missing instead of throwing. Closes the Yarn / Turbo / Docker / git native-tool gap — previously every consumer hand-rolled 25 lines of `ResolveOnPath` boilerplate.
- **`[FromNodeModules("name")]` attribute + `Tool.FromNodeModules()` / `Tool.TryFromNodeModules()` factories (TAM-116).** Resolve tools installed as workspace devDeps under `<projectRoot>/node_modules/.bin/<name>`. On Windows probes the `.cmd` shim first. `ProjectRoot` defaults to `TampBuild.RootDirectory`; override for nested workspaces. Pair with a `Yarn.Install`-DependsOn so the resolution runs after install. Error message includes a `yarn install` hint when the binary isn't present.
- **`[Solution]` positional ctor (TAM-109).** `[Solution("src/dotnet/Foo.slnx")]` now compiles and matches `[Solution(Path = "src/dotnet/Foo.slnx")]`. Friction-#3 DWIM-fix.
- **`[Solution]` subtree discovery (TAM-108).** When no `.slnx`/`.sln` lives at `RootDirectory`, walks the subtree (skipping `node_modules`, `bin`, `obj`, `.git`, `artifacts`, `.vs`, `.idea`, `TestResults`). A single subtree match auto-resolves; multiple matches throw a helpful error listing candidates and pointing at `[Solution("...")]` as the fix. Monorepo-friendly.

### Fixed

- **`AbsolutePath.GlobDirectories("**/bin")` returning 0 hits (TAM-113).** The underlying `Microsoft.Extensions.FileSystemGlobbing.Matcher` is file-oriented — `**/bin` returned nothing because no FILE was literally named `bin`. Rewrote to walk every directory and test each relative path against the matcher. `"**/bin"`, `"**/obj"`, `"*/bin"` (top-level only), and overlapping-pattern dedupe all behave as a build-script consumer would expect.

[1.0.8]: https://github.com/tamp-build/tamp/releases/tag/v1.0.8

## [1.0.7] — 2026-05-11

### Added

- **Stale-branch pre-PR gate (TAM-105).** New `GitRepository.AssertNotStale(maxCommitsBehind, baseRef, fetch)` extension method that fetches the comparison ref and counts commits ahead via `git rev-list --count`. Throws `StaleBranchException` with a structured `StaleBranchReport` (BaseRef / CommitsBehind / MaxAllowed / IsStale / FetchPerformed). Companion `CheckStaleness` overload returns the report without throwing.
  - Default threshold: 20 commits behind `origin/main`.
  - Tunable per-call: thresholds (including 0 for strict-mode "ANY commits behind"), base ref (`origin/master`, `upstream/develop`, etc.), fetch opt-out, timeout.
  - Pluggable `IGitRunner` seam (internal) so tests don't shell out — 21 new tests cover threshold boundaries, fetch parsing, error propagation (fetch failure, rev-list failure, non-numeric output), and argument guards.
  - Background: GitHub / ADO's three-way auto-merge can succeed mechanically against a branch that's far behind, resurrecting deleted files or replaying old logic against a new schema. The gate forces conflicts to surface locally before push.

[1.0.7]: https://github.com/tamp-build/tamp/releases/tag/v1.0.7

## [1.0.6] — 2026-05-11

### Added

- `InternalsVisibleTo` entry for `Tamp.ServiceBus.V7`. The original pre-load (1.0.4) speculatively granted V8, but `Azure.Messaging.ServiceBus` is still on major 7.x — and the Tamp convention is "V tracks SDK major" (see `Tamp.AzureCli.V2`, `Tamp.AzureStaticWebApps.V2`). V8 stays in place for the future SDK bump.

[1.0.6]: https://github.com/tamp-build/tamp/releases/tag/v1.0.6

### Ecosystem

- **`Tamp.*` NuGet prefix reserved** to the `Tamp` account on nuget.org (confirmed by NuGet support 2026-05-10). All future `Tamp.*` packages publish with the verified-publisher checkmark; only the `Tamp` account can claim package IDs under the prefix.
- **HoldFast wrapper sprint shipped** — TAM-85 through TAM-92. Seven new satellite packages live on nuget.org: `Tamp.Yarn.V4`, `Tamp.Turbo.V2`, `Tamp.GraphQLCodegen.V5`, `Tamp.Vite.V5` (Vite + Vitest), `Tamp.Playwright.V1`, `Tamp.TruffleHog.V3`, `Tamp.CodeQL.V2`. `Tamp.Docker.V27` extended with `compose` + `buildx` sub-facades in 0.2.0 (TAM-87).
- **Strata adoption roadmap landed in TAM project** — TAM-94 through TAM-106 cover Azure / ADO / IaC / testing wrappers requested by Strata-Scott. Tier 1 (blockers): `Tamp.AzureCli.V2`, `Tamp.AzureStaticWebApps.V2`, `Tamp.Bicep`, `Tamp.AdoRest.V7`. Naming: full-word `Azure*` prefix for the Azure family (matches Microsoft SDK convention).

## [1.0.5] — 2026-05-11

### Added

- `InternalsVisibleTo` entry for `Tamp.Http` — the new foundation library for HTTP-API wrappers (TAM-97 and beyond). Downstream library-mode wrappers (`Tamp.AdoRest.V7`, future `Tamp.GitHubApi`, `Tamp.YouTrackApi`, `Tamp.JiraApi`) subclass `TampApiClient` from Tamp.Http and don't need direct Tamp.Core IVT — only Tamp.Http does the `Secret.Reveal()` for auth-header construction.

[1.0.5]: https://github.com/tamp-build/tamp/releases/tag/v1.0.5

## [1.0.4] — 2026-05-11

### Added

- `InternalsVisibleTo` entries pre-loaded for the Strata-roadmap wrapper assemblies (TAM-94 through TAM-103): `Tamp.AzureCli.V2`, `Tamp.AzureStaticWebApps.V2`, `Tamp.Bicep`, `Tamp.AdoRest.V7`, `Tamp.AdoServiceConnection.V1`, `Tamp.AzureFunctionsCoreTools.V4`, `Tamp.Coverlet.V6`, `Tamp.Testcontainers.V4`, `Tamp.ServiceBus.V8`. Same pre-loading pattern used for 1.0.3 — avoids a cascade of patch bumps as the wrappers ship.

[1.0.4]: https://github.com/tamp-build/tamp/releases/tag/v1.0.4

## [1.0.3] — 2026-05-10

### Added

- `InternalsVisibleTo` entries for all 7 HoldFast satellite assemblies (`Tamp.Yarn.V4`, `Tamp.Turbo.V2`, `Tamp.Vite.V5`, `Tamp.GraphQLCodegen.V5`, `Tamp.Playwright.V1`, `Tamp.TruffleHog.V3`, `Tamp.CodeQL.V2`) so their settings classes can call `Secret.Reveal()` for stdin/argv emission. Added preemptively at 1.0.3 ahead of the wrapper roll-out to avoid a cascade of patch bumps.

[1.0.3]: https://github.com/tamp-build/tamp/releases/tag/v1.0.3

## [1.0.2] — 2026-05-10

### Added

- **OS keychain leg** for `[Secret]` resolution (TAM-83). `SecretBinder.Bind` consults the host's native secret store after the env-var leg, before interactive prompt. Backends:
  - **macOS**: `security find-generic-password` CLI.
  - **Linux**: `secret-tool lookup` (libsecret).
  - **Windows**: P/Invoke to `Advapi32.CredReadW`.
  - Service / target name fixed at `tamp`; account is the resolved env-var name.
  - Live keychain validated end-to-end via the macOS `security` CLI.
  - 7 new tests (447 → 454 in `Tamp.Core.Tests`).
  - Opt out per-secret with `[Secret(UseKeychain = false)]` (default `true`). Env still wins over keychain when both are present.
- **CI status gate** in `release.yml` plus a templated `ci.yml` rolled out to the 6 satellite repos. Tag-driven release polls `gh run list --workflow CI --commit $SHA` for up to 10 minutes; refuses to pack + publish if CI conclusion isn't `success`. Skipped on `workflow_dispatch` (manual land-grab path).
- **Branch protection** on `main` requires all three `build & test (<os>)` status checks before merge. Applied across all 7 tamp-build repos.

### Fixed

- **TAM-84** — two `Tamp.DotNetCoverage.V18` tests previously failing on `windows-latest` (`Collect_Executable_Is_The_Tool_Path`, `Merge_AddInputs_Accepts_AbsolutePath_Sequence`). Both had hardcoded forward-slash path assertions that didn't survive `AbsolutePath`'s `Path.GetFullPath` normalization on Windows. Now compare through the same `AbsolutePath.Value` they emit.

[Unreleased]: https://github.com/tamp-build/tamp/compare/v1.0.5...HEAD
[1.0.2]: https://github.com/tamp-build/tamp/releases/tag/v1.0.2

## [1.0.1] — 2026-05-10

### Added

- **`SecretBinder`** wires `[Secret]`-annotated members to the env-var resolution chain promised by `SecretAttribute`'s docstring (TAM-78). Resolution order: explicit assignment in the build script > `EnvironmentVariable` override > `UPPER_SNAKE_CASE` of member name. `Secret.Name` is sourced from the attribute's `Description` (or explicit `Name` override) so the redaction label is human-readable.
- **Interactive prompt leg** via `SecretBinder.EnsureResolved` (TAM-79). When a `[Secret]` field is still null at .Requires() time AND a TTY is attached AND the attribute's `AllowInteractivePrompt` is true (default), the runner can prompt for the value. Opt out per-secret with `[Secret(AllowInteractivePrompt = false)]` for CI-only secrets that must never block on input.
- **CI vendor masking** integration (TAM-79). When a `Secret` resolves under GitHub Actions, Tamp emits `::add-mask::<value>` so the runner scrubs the value from subsequent log lines (defense in depth beyond Tamp's in-process `RedactingTextWriter`). Azure DevOps gets `##vso[task.setvariable variable=...;issecret=true]<value>`. Other vendors fall back to in-process redaction only.
- Tamp main's own `Sonar` target now uses `[Secret] readonly Secret SonarToken` (was a manual `Environment.GetEnvironmentVariable` workaround). The pattern propagates to all satellite repos in the same release.

### Changed

- `SecretAttribute` gains an `AllowInteractivePrompt` property (default `true`).

[1.0.1]: https://github.com/tamp-build/tamp/releases/tag/v1.0.1

## [1.0.0] — 2026-05-10

First v1 release. Core API is now stable; satellite repos can pin against it via PackageReference.

### Published from this repo

- `Tamp.Core` — small core: target executor, parameter binding, `Secret` type with redaction table, host detection, `CommandPlan`, `ProcessRunner`, multi-edge target graph (`DependsOn` / `Before` / `After` / `Triggers` / `TriggeredBy` / `OnFailureOf` / `OnlyWhen` / `Requires` / `AssuredAfterFailure`), `AbsolutePath`, `Solution` + `GitRepository` models, `Tool` + `[NuGetPackage]`, `CiHost` adapters (GitHub Actions, Azure DevOps, TeamCity), `Logger` + verbosity controls.
- `Tamp.Cli` — global tool, bare-command flavor (`tamp <target>`).
- `dotnet-tamp` — global tool, dotnet-verb flavor (`dotnet tamp <target>`). Dispatches via `BuildProjectLocator` walking up from CWD looking for `build/Build.csproj`.
- `Tamp.NetCli.V8` / `V9` / `V10` — wrappers for the .NET 8 / 9 / 10 SDK CLIs. Verbs: `Restore`, `Build`, `Test`, `Pack`, `Publish`, `NuGetPush`, `Format` / `FormatWhitespace` / `FormatStyle` / `FormatAnalyzers`. `dotnet test` accepts `AddDataCollector("Code Coverage")` for cross-platform coverage; the underlying `dotnet-coverage collect` profiler-attach path is broken on macOS arm64 (Hardened Runtime strips `CORECLR_PROFILER`), the data-collector path works everywhere.
- `Tamp.DotNetCoverage.V18` — wrapper for Microsoft's `dotnet-coverage` tool (Collect + Merge verbs; Cobertura output for downstream tools).

### Moved to satellite repos

Per the satellite-repo convention (third-party tools with their own release cadence don't belong in `tamp` main), these packages now ship from their own repos under the `tamp-build` org:

| Package | Now at |
|---|---|
| `Tamp.Docker.V27` | [`tamp-build/tamp-docker`](https://github.com/tamp-build/tamp-docker) |
| `Tamp.SonarScanner.V10` + `Tamp.SonarScannerCli.V6` | [`tamp-build/tamp-sonar`](https://github.com/tamp-build/tamp-sonar) |
| `Tamp.EFCore.V8` / `V9` / `V10` | [`tamp-build/tamp-ef`](https://github.com/tamp-build/tamp-ef) |
| `Tamp.GitVersion.V6` | [`tamp-build/tamp-gitversion`](https://github.com/tamp-build/tamp-gitversion) |
| `Tamp.ReportGenerator.V5` | [`tamp-build/tamp-reportgenerator`](https://github.com/tamp-build/tamp-reportgenerator) |
| `Tamp.GitHubCli.V2` | [`tamp-build/tamp-gh`](https://github.com/tamp-build/tamp-gh) |

Package IDs are unchanged; future releases come from the satellite repos via the same OIDC trusted publishing or org-secret-driven release flow. `Tamp.Core`'s `[InternalsVisibleTo]` list still grants the satellite packages access to `Secret.Reveal()`.

### Validated end-to-end through the dogfood pipeline

`Tamp.GitVersion.V6 0.1.0` and `Tamp.GitHubCli.V2 0.1.0` were both released by **Tamp itself** — `dotnet tamp Ci` + `dotnet tamp Push` running in their satellite repos' GitHub Actions, against the `tamp_nuget_api_key` org secret. First proof that the framework can ship the framework's own ecosystem.

The dogfood loop also surfaced TAM-78 (the `[Secret]` resolver gap above) as a real find — exactly the kind of bug that only shows up under real-tool execution.

## [0.0.1-alpha] — 2026-05-10

Initial pre-launch placeholder publish to nuget.org. The seven first-party package names are claimed under the `tamp` org as squat-protection ahead of the prefix reservation review. Functionality at this version is the v0 walking skeleton + Tier 1 + Tier 2 surface, not a stable consumer release.

### Published

- `Tamp.Core` — small core: target executor, parameter binding, secret + redaction, host detection, CommandPlan, ProcessRunner, multi-edge target graph (DependsOn / Before / After / Triggers / TriggeredBy / OnFailureOf / OnlyWhen / Requires / AssuredAfterFailure), AbsolutePath, Solution + GitRepository models, Tool + `[NuGetPackage]`, CiHost adapters (GitHub Actions, Azure DevOps, TeamCity), Logger + verbosity controls.
- `Tamp.Cli` — global tool, bare-command flavor (`tamp <target>`).
- `dotnet-tamp` — global tool, dotnet-verb flavor (`dotnet tamp <target>`).
- `Tamp.NetCli.V8` / `V9` / `V10` — wrappers for the .NET 8 / 9 / 10 SDK CLIs (restore, build, test, pack, publish).
- `Tamp.Docker.V27` — wrapper for the Docker 27.x CLI (login with `--password-stdin`, logout, build, tag, push, pull).

### Architecture

The architectural decisions captured before and during this run are recorded as ADRs in [`docs/adr/`](docs/adr/):

- ADR 0001 — Small core, plugin-driven architecture
- ADR 0002 — Package naming convention
- ADR 0006 — Repository layout: monorepo for core and first-party modules
- ADR 0007 — License (MIT)
- ADR 0009 — Governance and namespace policy
- ADR 0015 — Target framework strategy (multi-target net8/net9/net10, follow Microsoft support calendar)

[1.0.0]: https://github.com/tamp-build/tamp/releases/tag/v1.0.0
[0.0.1-alpha]: https://github.com/tamp-build/tamp/releases/tag/v0.0.1-alpha
