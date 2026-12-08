# Tamp.Go

Wrapper for the **`go` CLI** — the Go toolchain's build driver: `build`, `test`, `vet`, `run`, `install`, `list`, `generate`, `fmt`, `clean`, `env`, `version`, plus the `go mod` and `go work` sub-commands. Same shape and conventions as [`Tamp.Cargo`](https://github.com/tamp-build/tamp-cargo).

There is no `.V<N>` suffix on the package id: the `go` command honours the Go 1 compatibility promise, so there is no CLI major version to pin against (same rationale as `Tamp.Cargo` and `Tamp.Trivy`).

```csharp
using Tamp.Go;
```

Full reference lives in the satellite repo: <https://github.com/tamp-build/tamp-go>.

## Verbs

```csharp
Go.Build(tool, s => …)          // go build
Go.Test(tool, s => …)           // go test
Go.Vet(tool, s => …)            // go vet — the built-in static-analysis gate
Go.Run_(tool, s => …)           // go run   (note the trailing underscore)
Go.Install(tool, s => …)        // go install — to GOBIN
Go.List(tool, s => …)           // go list
Go.Generate(tool, s => …)       // go generate — //go:generate directives
Go.Fmt(tool, s => …)            // go fmt
Go.Clean(tool, s => …)          // go clean
Go.Env(tool, s => …)            // go env
Go.Version(tool, s => …)        // go version
Go.Mod.Tidy(tool, s => …)       // go mod tidy
Go.Mod.Download(tool, s => …)   // go mod download
Go.Mod.Verify(tool, s => …)     // go mod verify
Go.Work.Sync(tool, s => …)      // go work sync
Go.Raw(tool, "tool", "cover", "-func=coverage.out")   // escape hatch: go <args…>

Go.GetModulePath(goModPath)     // read-only go.mod helper → module path, or null
Go.GetGoDirective(goModPath)    // read-only go.mod helper → `go` directive, or null
```

Every verb returns a `CommandPlan`; the `configure` lambda is optional. `Build`, `Test`, `Vet`, `Run_`, `Install`, `List`, `Generate`, `Fmt` and `Clean` also have an overload that takes a settings object (`Go.Build(GoBin, new GoBuildSettings { Output = "out" })`); `Env`, `Version`, `Mod.*` and `Work.Sync` accept only the lambda form. `Go.Raw` requires at least one argument and throws `ArgumentException` otherwise.

`go` is resolved from PATH (install it from [go.dev/dl](https://go.dev/dl/) or a distro package):

```csharp
[FromPath("go")] readonly Tool GoBin = null!;
```

Common knobs on every settings class (from `GoSettingsBase`): `SetWorkingDirectory`, `SetEnvironmentVariable(name, value)`, and the cross-compile setters below. `Build`, `Test`, `Vet`, `Run_`, `Install` and `List` additionally share the Go build-flag set (from `GoBuildLikeSettingsBase`):

| Setter | Emits |
|---|---|
| `AddTag` / `AddTags` | `-tags a,b` (comma-joined) |
| `AddLdflag` / `AddGcflag` / `AddAsmflag` | `-ldflags` / `-gcflags` / `-asmflags`, each list space-joined into one argument |
| `SetTrimpath()` | `-trimpath` |
| `SetRace()` / `SetMsan()` / `SetAsan()` | `-race` / `-msan` / `-asan` |
| `SetCover()`, `SetCoverMode(m)`, `AddCoverPkg(p)` | `-cover`, `-covermode m`, `-coverpkg a,b` |
| `SetModMode(m)`, `SetReadonly()`, `SetVendor()` | `-mod=m`, `-mod=readonly`, `-mod=vendor` |
| `SetBuildMode(m)` | `-buildmode=m` |
| `SetParallelism(n)` | `-p n` |
| `SetVerbose()` / `SetPrintCommands()` | `-v` / `-x` |
| `AddPackage` / `AddPackages` / `AllPackages()` | trailing package patterns; `AllPackages()` adds `./...` |
| `SetVersionVariable(name, value)` / `StripDebugInfo()` | see [Version stamping](#version-stamping) |

`Generate`, `Fmt`, `Clean`, `Env`, `Version`, `Mod.*` and `Work.Sync` do **not** take the build-flag set — they carry only their own verb-specific setters (e.g. `GoCleanSettings.SetCache()` / `SetTestCache()` / `SetModCache()` / `SetFuzzCache()`, `GoModTidySettings.SetGo("1.23")`, `GoEnvSettings.SetJson().AddName("GOPATH")`).

**Working directory matters.** `go` finds the module it operates on by walking up from the current directory to a `go.mod`. Set `SetWorkingDirectory(...)` to the module root explicitly; when unset, the plan falls back to the `Tool`'s working directory.

## Cross-compiling

Go selects the target platform through **environment variables**, not a target-triple flag (contrast cargo's `--target`). The wrapper emits them into `CommandPlan.Environment`, never into the argument list:

| Setter | Environment variable |
|---|---|
| `SetGoos("linux")` | `GOOS=linux` |
| `SetGoarch("arm64")` | `GOARCH=arm64` |
| `SetPlatform("linux", "arm64")` | both of the above in one call |
| `SetGoarm("7")` | `GOARM=7` (only meaningful when `GOARCH=arm`) |
| `SetCgoEnabled(false)` / `SetCgoEnabled(true)` | `CGO_ENABLED=0` / `CGO_ENABLED=1` |

Anything left unset is not emitted, so the inherited environment (i.e. the host platform) applies. These values are layered on top of `SetEnvironmentVariable(...)` entries — if both set `GOOS`, the typed setter wins.

These setters live on the common base, so they apply to every verb, not just `Build` — e.g. `Go.Test(GoBin, s => s.SetPlatform("linux", "arm64"))` or `Go.Env(GoBin, s => s.SetGoos("windows"))`.

## Version stamping

Go modules have **no package-version field** — a module's version is its git tag, not a line in `go.mod`. So `Tamp.Go` deliberately ships **no `go.mod` version editor** (unlike `Tamp.Cargo`'s `Cargo.toml` editor). Build-time stamping uses linker `-X` flags instead:

```csharp
Go.Build(GoBin, s => s
    .SetVersionVariable("main.version", "1.4.0")
    .StripDebugInfo());
// → go build -ldflags "-X main.version=1.4.0 -s -w"
```

- `SetVersionVariable(importPathDotName, value)` appends `-X importPathDotName=value` to the ldflags list. Call it more than once to stamp several variables. An empty or whitespace name throws `ArgumentException`.
- `StripDebugInfo()` appends `-s` and `-w` (drop the symbol table and DWARF info).
- All ldflags — these helpers plus anything from `AddLdflag(...)` — are joined with spaces into a **single** `-ldflags` argument.
- Both helpers are available on every build-like verb (`Build`, `Test`, `Vet`, `Run_`, `Install`, `List`).

## `go.mod` helpers

`Go.GetModulePath(AbsolutePath)` and `Go.GetGoDirective(AbsolutePath)` are minimal, **read-only** parsers for discovery — deriving a module path, or the minimum language version for conditional build logic. They do not shell out to `go mod edit` and there is no writer.

- `GetModulePath` returns the `module` directive's value; it strips a trailing `//` comment and surrounding quotes (`module "example.com/foo"` → `example.com/foo`). It reads the block form (`module (` … `)`) too; before 0.2.1 that returned `null` ([tamp-go#4](https://github.com/tamp-build/tamp-go/issues/4)).
- `GetGoDirective` returns the `go` directive's value as written (`1.23`, `1.23.4`). It only matches when the token after `go` starts with a digit, so a module path like `example.com/go-thing` is never mistaken for it.
- Both return `null` when the file does not exist or the directive is absent, and throw `ArgumentNullException` for a null path.

## `go test` and `go run` specifics

`GoTestSettings` adds `SetRunFilter` (`-run`), `SetBenchFilter` (`-bench`), `SetBenchMem`, `SetCount` (`-count`), `SetShort`, `SetTimeout` (`-timeout`), `SetCoverProfile` (`-coverprofile`), `SetJson`, `SetFailFast`, `SetParallelTests` (`-parallel`), `SetShuffle` (`-shuffle=<v>`), `SetVetOff` (`-vet=off`), `SetCompileOnly` (`-c`) and `SetOutput` (`-o`).

Arguments for the **test binary** go through `AddExtraArg` / `AddExtraArgs`; they are emitted last, after the package patterns, behind an `-args` separator:

```csharp
Go.Test(GoBin, s => s.AddPackage("./pkg").AddExtraArgs("-test.v"));
// → go test ./pkg -args -test.v
```

`Go.Run_` works the same way for the program being run: `AddProgramArg` / `AddProgramArgs` are emitted after the package pattern (no separator).

## Not a SARIF producer

`Tamp.Go` wraps the Go toolchain's own commands. `go vet` has no SARIF output, so nothing here feeds the Tamp security pipeline directly. For scanning Go code, pair it with `tamp-osv-scanner` / `tamp-grype` (SCA on the module graph) and `tamp-syft` (SBOM); a `tamp-golangci-lint` satellite for lint SARIF is on the roadmap.

## Quick example — vet, then build two platforms with a stamped version

```csharp
[FromPath("go")] readonly Tool GoBin = null!;

[Parameter] readonly string Version = "0.0.0-dev";

AbsolutePath Module => RootDirectory / "src";
AbsolutePath Out => RootDirectory / "artifacts";

Target Restore => _ => _
    .Executes(() => Go.Mod.Download(GoBin, s => s.SetWorkingDirectory(Module)));

Target Vet => _ => _
    .DependsOn(nameof(Restore))
    .Executes(() => Go.Vet(GoBin, s => s
        .SetWorkingDirectory(Module)
        .SetReadonly()
        .AllPackages()));

Target Compile => _ => _
    .DependsOn(nameof(Vet))
    .Executes(() => new[]
    {
        BuildFor("linux", "amd64"),
        BuildFor("darwin", "arm64"),
    });

CommandPlan BuildFor(string goos, string goarch) =>
    Go.Build(GoBin, s => s
        .SetWorkingDirectory(Module)
        .SetPlatform(goos, goarch)                    // GOOS / GOARCH in the environment
        .SetCgoEnabled(false)                         // CGO_ENABLED=0 — static binary
        .SetTrimpath()
        .SetReadonly()                                // -mod=readonly
        .SetVersionVariable("main.version", Version)  // -ldflags "-X main.version=… -s -w"
        .StripDebugInfo()
        .SetOutput(Out / $"server-{goos}-{goarch}")
        .AddPackage("./cmd/server"));
```

## Install and targets

```bash
dotnet add package Tamp.Go
```

Tamp.Go 0.2.0 and later multi-target `net10.0;net11.0`. If your build script targets `net8.0` or `net9.0`, stay on 0.1.0.

## See also

- [Module Catalog](Module-Catalog)
- Satellite repo: <https://github.com/tamp-build/tamp-go>
