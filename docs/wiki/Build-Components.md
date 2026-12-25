# Build Components

**`Tamp.Components` 1.17.0+ · [ADR 0020](https://github.com/tamp-build/tamp/blob/main/docs/adr/0020-tamp-components.md)**

Reusable target *shapes* as interface mixins. Instead of hand-copying the same
`Restore → Compile → Test → Pack` chain into every repo, you implement interfaces and inherit the
chain:

```csharp
class Build : TampBuild, IDotNetTest, IDotNetPack
{
    public static int Main(string[] args) => Execute<Build>(args);

    [Solution] readonly Solution _sln = null!;

    public Solution Solution => _sln;
    public Configuration Configuration => IsLocalBuild ? Configuration.Debug : Configuration.Release;
    public AbsolutePath ArtifactsDirectory => RootDirectory / "artifacts";
}
```

That is a complete build script. It has `Restore`, `Compile`, `Test` and `Pack` targets, correctly
wired, with the `dotnet` command lines the Tamp fleet uses.

This is Tamp's answer to `Nuke.Components`, and the reason it exists is operational: around sixty
satellite repos were hand-copying the same five targets, so improving one of them meant sixty pull
requests. With components, it is a package bump. It also gives every tamp-built repo a **uniform,
agent-facing target topology** — `tamp mcp` finds a predictable `Compile` / `Test` / `Pack`
everywhere.

---

## The two layers

The split is deliberate: **shape and body are separate packages**, so the shape is tool-agnostic.

| Layer | Package | Holds |
|---|---|---|
| **Shape** | `Tamp.Components` | A target's name, description and dependency wiring, plus an abstract `*Plan()` method that returns a `CommandPlan`. No tool. |
| **Body** | `Tamp.Components.NetCli.V10` / `.V11` | The `dotnet` command lines that satisfy those `*Plan()` methods. |

So `ICompile` says *"there is a target called Compile, it depends on Restore, and it runs whatever
`CompilePlan()` returns"*. `IDotNetCompile` says *"`CompilePlan()` is `dotnet build`"*. A build with a
toolchain nobody has wrapped implements `CompilePlan()` itself and keeps the wiring for free.

> **Pick the body package that matches the SDK your build runs on.** The package does not select the SDK:
> both run the `dotnet` on your `PATH`, and a `global.json` decides which installed SDK that is. `V10` and
> `V11` say which SDK's command line the package is written for; today the two have the same bodies.
> `net11.0` projects need SDK 11, whichever package you use.

---

## The shapes

Four, chained by interface inheritance — so implementing `ITest` brings `Compile` and `Restore` with
it, and you never wire `DependsOn` yourself.

| Interface | Target | Depends on | Also requires |
|---|---|---|---|
| `IRestore` | `Restore` | — | `IHazSolution` |
| `ICompile` | `Compile` | `Restore` | `IRestore`, `IHazConfiguration` |
| `ITest` | `Test` | `Compile` | `ICompile` |
| `IPack` | `Pack` | `Compile` | `ICompile`, `IHazArtifacts` |

`Test` and `Pack` both hang off `Compile` and neither depends on the other, so they are independent
leaves — `tamp Test` does not pack, and the executor may run them in either order.

There is **no `ICi` aggregate component.** A `Ci` target is one line in your own build
(`Target Ci => _ => _.DependsOn(Test, Pack)`) and what belongs in it is repo-specific.

---

## The `IHaz*` injection contracts

A component needs values it cannot inject for itself — which solution, which configuration, where
artifacts go. It declares them as abstract interface properties, and your build satisfies them from
its own injected members. C#'s type system is the wiring; there is no service locator, and a missing
value is a compile error rather than a runtime one.

| Contract | Property | Satisfied from |
|---|---|---|
| `IHazSolution` | `Solution Solution { get; }` | an injected `[Solution]` member |
| `IHazConfiguration` | `Configuration Configuration { get; }` | usually a `[Parameter]` with a default |
| `IHazArtifacts` | `AbsolutePath ArtifactsDirectory { get; }` | wherever you put build output |

```csharp
[Solution] readonly Solution _sln = null!;
public Solution Solution => _sln;      // satisfies IHazSolution
```

The indirection (a private injected field, a public property) is what lets the attribute stay on a
field while the interface sees a property.

`IHazConfiguration` is typed as Tamp's `Configuration` enum. A build that needs a configuration
outside that enum overrides the affected target rather than fighting the contract.

---

## What the .NET bodies actually run

Worth knowing, because the components deliberately encode fleet convention rather than the bare
minimum — this is what lets a satellite delete its hand-rolled `Test` target instead of just
shortening it.

| Body | Command | Notes |
|---|---|---|
| `IDotNetRestore` | `dotnet restore` | on `Solution.Path` |
| `IDotNetCompile` | `dotnet build` | `--no-restore` — `Restore` ran as a dependency |
| `IDotNetTest` | `dotnet test` | `--no-build`, `--blame-crash`, a `trx` logger, the `XPlat Code Coverage` collector, results under `artifacts/test-results`, **and** `build/coverlet.runsettings` if that file exists |
| `IDotNetPack` | `dotnet pack` | `--no-build`, output to `ArtifactsDirectory`, **and** `-p:Version=$PACKAGE_VERSION` when that environment variable is set |

Two of those are conditional, and both degrade cleanly:

- **`build/coverlet.runsettings`** is picked up only if present. If you want Sonar to read the
  coverage, that file must be in **OpenCover** format — `sonar.cs.opencover.reportsPaths` cannot read
  Cobertura.
- **`PACKAGE_VERSION`** is the fleet's release convention: the tag drives the environment variable,
  which overrides the static csproj version at pack time. Unset locally, so a local `tamp Pack`
  produces the csproj version.

`--blame-crash` is there so a test-host crash names the test that was in flight instead of failing
the run anonymously.

---

## Overriding one target

Implementing an interface does not lock the target down. Two levels of escape, smallest first.

**Change the command, keep the wiring** — implement the `*Plan()` method yourself and don't take the
body interface:

```csharp
class Build : TampBuild, ITest, IDotNetCompile   // ITest's shape, but not IDotNetTest's body
{
    CommandPlan ITest.TestPlan() => DotNet.Test(s => s
        .SetProject(Solution.Path)
        .SetFilter("Category!=Integration"));
}
```

**Change the target entirely** — declare a `Target` property of the same name on your build. Yours
wins; the interface's default implementation is not used.

The explicit form, `Target IPack.Pack => _ => ...`, does the same: it is the body of the target `Pack`. If the class
also declares `Pack` itself, that one is used and the explicit one is not. When two interfaces both have a `Pack`, explicit
implementations don't settle which one is meant: declare `Pack` on the class.

---

## Gotchas

- **`TestResultsDir` is not a component member.** Some repos declare a path property of that name
  locally, which makes a snippet copied from one build fail with `CS0103` in another. The components
  hardcode `artifacts/test-results`; if you want it elsewhere, override `TestPlan()`.
- **Interface default implementations need the interface in scope.** `using Tamp.Components;` and
  `using Tamp.Components.NetCli.V10;` both, or the target properties silently aren't there.
- **The `IHaz*` properties must be `public`.** They implement interface members; a private property
  does not satisfy the contract and the error points at the class, not at the property.

---

## Where next

- **[Build Script Authoring](Build-Script-Authoring)** — the DSL the shapes are written in, for when
  you need a target the components don't cover.
- **[Module Catalog](Module-Catalog)** — the wrapper packages a custom `*Plan()` would call.
- [ADR 0020](https://github.com/tamp-build/tamp/blob/main/docs/adr/0020-tamp-components.md) — why
  mixins rather than base classes or a plugin registry.
