# Tamp.DotNetCoverage.V18

Wrapper for Microsoft's [`dotnet-coverage`](https://learn.microsoft.com/dotnet/core/additional-tools/dotnet-coverage) tool, major version 18. It collects code coverage while another command runs, merges coverage files, and converts them to another format.

The namespace mirrors the package: `using Tamp.DotNetCoverage.V18;`. The package ships from the [`tamp`](https://github.com/tamp-build/tamp) repo.

## Verbs

```csharp
DotNetCoverage.Collect(tool, inner, s => …)   // dotnet-coverage collect: run a command and collect its coverage
DotNetCoverage.Merge(tool, s => …)            // dotnet-coverage merge: combine files, or convert one
```

`tool` is the `dotnet-coverage` executable. `[NuGetPackage]` installs it on first use:

```csharp
[NuGetPackage("dotnet-coverage", Version = "18.12.0")] readonly Tool Coverage = null!;
```

## DotNetCoverage.Collect

`inner` is the `CommandPlan` to run under coverage, usually `DotNet.Test(…)`. It keeps its arguments, environment, working directory, standard input and secrets.

Settings: `Output`, `OutputFormat`, `Settings` (coverage settings XML), `SessionId`, `IncludeFiles` (list; files to instrument), `LogFile`, `LogLevel`, `DisableConsoleOutput`, `NoLogo` (on by default), `WorkingDirectory`, `EnvironmentVariables`.

- Set coverage options on `Collect`, not on `inner`. All arguments of `inner` go to the inner command.
- An inner command that has a space in its path, and no arguments or only its own path as the argument, throws `InvalidOperationException`: `dotnet-coverage` would split it at the space.

- On Windows, the profiler of `dotnet-coverage` does not load from a path longer than 250 characters, also if long paths are enabled. `[NuGetPackage]` installs the tool below the repository, so with version 18.12.0 a repository path of more than 88 characters is too long. `dotnet-coverage` then writes an empty file and exits 0, and `Collect` fails with a message that names the path. Before 1.22.0, the target passed. Use a shorter path, or install the tool with `dotnet tool install --global dotnet-coverage` and set `UseSystemPath = true` on its `[NuGetPackage]`.

## DotNetCoverage.Merge

Settings: `Inputs` (at least one; `AddInput`, `AddInputs`), `Output`, `OutputFormat`, `RemoveInputFiles` (off by default), `LogFile`, `LogLevel`, `DisableConsoleOutput`, `NoLogo` (on by default), `WorkingDirectory`, `EnvironmentVariables`.

To convert a file, merge that one file with another `OutputFormat`.

## Output formats

| `CoverageFormat` | What you get |
|---|---|
| `Coverage` | Microsoft's binary `.coverage` format, for Visual Studio. The default. |
| `Xml` | Microsoft's XML format. |
| `Cobertura` | Cobertura XML. |

`dotnet-coverage` cannot write LCOV, so `CoverageFormat.Lcov` is obsolete and throws. For LCOV, convert a Cobertura report with `Tamp.ReportGenerator.V5`, or collect with `Tamp.Coverlet.V6`.

## Quick example

```csharp
using Tamp;
using Tamp.DotNetCoverage.V18;
using Tamp.NetCli.V10;

class Build : TampBuild
{
    public static int Main(string[] args) => Execute<Build>(args);

    [Solution] readonly Solution Solution = null!;
    [NuGetPackage("dotnet-coverage", Version = "18.12.0")] readonly Tool Coverage = null!;

    static AbsolutePath CoverageDir => RootDirectory / "artifacts" / "coverage";

    Target Compile => _ => _.Executes(() => DotNet.Build(s => s.SetProject(Solution.Path)));

    Target Test => _ => _
        .DependsOn(Compile)
        .Executes(() => DotNetCoverage.Collect(Coverage,
            DotNet.Test(s => s.SetProject(Solution.Path).SetNoBuild(true)),
            s => s.SetOutput(CoverageDir / "tests.coverage")));

    Target CoverageReport => _ => _
        .DependsOn(Test)
        .Executes(() => DotNetCoverage.Merge(Coverage, s => s
            .AddInput(CoverageDir / "tests.coverage")
            .SetOutput(CoverageDir / "coverage.cobertura.xml")
            .SetOutputFormat(CoverageFormat.Cobertura)));
}
```

For Sonar, give the scanner the Cobertura file in `sonar.cs.cobertura.reportsPaths`.

## See also

- [Module Catalog](Module-Catalog) — every module Tamp ships, with `Tamp.Coverlet.V6` and `Tamp.ReportGenerator.V5`
- [Tamp.NetCli](Tamp-NetCli) — the `dotnet` commands to collect coverage for

## Settings authoring style

Both verbs also accept a `new XxxSettings { ... }` object-init form. See [Build Script Authoring → Two authoring styles](Build-Script-Authoring#two-authoring-styles-for-wrapper-calls-120).
