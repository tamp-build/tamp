# FAQ

## Why .NET only?

Tamp's value proposition is a small core that the .NET community can maintain forkably without one maintainer's bus factor sinking the ecosystem. Stretching to JVM / Python / Rust / Go would multiply the surface area we have to keep coherent, and there are competent build tools native to each of those. We focus on doing one thing well.

The README's "and beyond" framing in the original design doc is about expanding what Tamp can *drive* (the wrapper modules) — not about supporting build scripts in non-.NET languages.

## Why monorepo for the first-party modules?

Recorded in [ADR 0006](https://github.com/tamp-build/tamp/blob/main/docs/adr/0006-repo-layout-monorepo.md). Short version: Core API evolution is constant in the early life of the project, and atomically updating Core + first-party module consumers in one PR is dramatically easier than choreographing N-repo dances. Independent NuGet versions are still the contract; only the source layout is monorepo. We may revisit if first-party module count crosses ~20.

## Why not Bazel / Gradle / Make?

- **Bazel** does distributed-execution remote caching, hermetic builds, multi-language repositories. It's a different category of tool — when you need it, nothing else is enough; when you don't, it's vastly over-shaped. Tamp explicitly does NOT do remote execution or hermeticity guarantees.
- **Gradle** is JVM-focused; we ruled out cross-language footprint (above).
- **Make** is fine for small projects but lacks structured target dependencies, typed parameters, dry-run-by-construction, secret handling. The .NET ecosystem long since moved past it.

If your problem is "10K-engineer monorepo with cross-language polyglot builds," Tamp is the wrong tool. If your problem is ".NET project / library / SaaS / mod with pack/test/publish pipelines," Tamp fits.

## Why is `Tamp.Cli` a global tool but `Tamp.Core` is a library?

`Tamp.Core` is what your build script references directly — it's a normal NuGet library. `Tamp.Cli` is the launcher/router that finds your `build/Build.csproj` and forwards args to it. The launcher is convenience; the framework works fine with `dotnet run --project build -- ci`.

## Why two CLI packages — `Tamp.Cli` and `dotnet-tamp`?

Because the .NET ecosystem went two ways. NUKE ships a bare command (`nuke ci`); Cake ships the dotnet-verb form (`dotnet cake build.cake`). We ship both — same underlying code, different `<ToolCommandName>`. Pick whichever convention fits your habit.

## Is Tamp ready for production?

Yes. `Tamp.Core` 1.0 shipped 2026-05-10 and the API is stable; the `Tamp.*` NuGet prefix is reserved to the project. 50+ first-party satellites ship through Tamp's own dogfood Release pipeline (3-OS × multi-TFM matrix, refuses to publish if the commit's CI hasn't passed). Real consumer pipelines (HoldFast, the tamp.findings federal-readiness dashboard, the security chain itself) drive the framework end-to-end on each release.

The `Tamp.Core` line tracks SemVer strictly — minor / patch bumps are non-breaking; satellite-bumps for Core minors aren't required (see next FAQ entry).

## When Tamp.Core ships a new minor, do all 50+ satellites need to re-publish?

**No.** NuGet's `PackageReference` semantics interpret `Version="1.11.1"` as **`>= 1.11.1`**, not `== 1.11.1`. A satellite shipping its nupkg with `Tamp.Core` declared at `1.11.1` works fine against an adopter who has Tamp.Core `1.11.5` or `1.12.0` — the higher version wins at restore.

Satellites only need to bump their minimum when they want to *use* new Core API or when a new Roslyn analyzer rule starts catching code that previously compiled. A bare Core minor that doesn't add surface the satellite consumes is invisible to the satellite.

Pre-1.6.0 this was less true — satellites handling `Secret` values needed an `[InternalsVisibleTo]` entry in `Tamp.Core/AssemblyInfo.cs`, which forced a Core minor bump *and* a satellite-side min-version bump. **Tamp.Core 1.6.0 retired that pattern** by making `Secret.Reveal()` public + analyzer-gated via [TAMP004](Tamp-Analyzers#tamp004). The forced-sweep class is gone.

See the [Module Catalog → How satellites depend on Tamp.Core](Module-Catalog#how-satellites-depend-on-tampcore) for the full table including NuGet's npm-style range syntax (`[1.11.1,2.0.0)`, `1.11.*`, etc.) if you want to express tighter intent than bare min-version.

## How does Tamp handle secrets?

The `[Secret]` attribute and `Secret` type are the canonical mechanisms. The framework redacts registered values from any output that flows through the executor's logger, including child-process stdout/stderr. Wrappers that take secrets emit them via stdin (`docker login --password-stdin`) where the underlying tool supports it, keeping the value out of the OS process table. See [Parameter & Secret Injection](Parameter-And-Secret-Injection) for the full mechanism.

What Tamp does NOT cover:

- Output that bypasses the framework's writer (your code's `Console.Write` directly)
- The fundamental OS-level visibility of process arguments to the process table
- Crash dumps and core files

## Can I use Tamp to build a non-.NET project?

Yes. Tamp's core (target graph, executor, dispatch) doesn't know what's being built. The wrapper modules know specific tools — and you're not limited to the ones we ship. Anything you can spawn as a process, you can wrap or just shell out to from a target's `Executes` lambda.

That said, there are richer build tools for non-.NET ecosystems (Gradle for JVM, Cargo for Rust, etc.) and you'd usually be better served by those for the build itself, with Tamp as an outer orchestrator if you need one.

## What's the relationship to NUKE?

Tamp is an architectural rethink of the same problem space NUKE addresses. The target authoring DSL surface is intentionally similar (NUKE's syntax was good); the architecture underneath is what got rebuilt — small core, plugin-driven, independently-versioned wrappers, governance separated from the BDFL's calendar. See [Migrating from NUKE](Migrating-From-NUKE) for the concept-by-concept mapping.

## Does Tamp support locked-down environments?

Yes — multi-targeting every in-support release is the policy that exists for them. Federal contracts and
corporate VDIs pinned to an older SDK are a real consumer cohort, and [ADR 0015](https://github.com/tamp-build/tamp/blob/main/docs/adr/0015-target-framework-strategy.md)
commits to tracking Microsoft's support calendar exactly: a TFM is added the day a release ships and
dropped the day Microsoft ends its support.

**That rule has now fired.** .NET 11 shipped 2026-11-10, .NET 8 and .NET 9 reached end of support the same
day, so first-party assemblies multi-target **`net10.0;net11.0`** as of Tamp **1.21.0**.

If your fleet is still on `net8.0` or `net9.0`, **pin Tamp 1.20.1** — the last line carrying
`net8.0;net9.0;net10.0`. Restoring 1.21.0 there fails with NU1202 (no compatible assets) rather than
silently resolving something older, which is the honest failure. Pin 1.20.1 rather than 1.20.0: it carries
the SARIF absent-`level` fix ([tamp#166](https://github.com/tamp-build/tamp/issues/166)), where a finding
whose scanner omitted `level` was read as `None` — the *least* severe value — and written back into the
evidence file as `"level": "none"`. On a locked-down fleet that evidence is usually the point, so this is
not a patch to skip.

Note that which runtime a wrapper **runs on** and which CLI it **drives** are independent axes.
`Tamp.NetCli.V8` and `Tamp.NetCli.V9` were retargeted, not retired: their assemblies load on
`net10.0`/`net11.0` and still wrap the `dotnet 8` and `dotnet 9` CLIs, because locked-down environments keep
older SDKs installed for years past EOL.

For air-gapped scenarios where `dotnet tool install` can't reach nuget.org, the `[NuGetPackage]` attribute has a `LocalCachePath` escape hatch that resolves from a pre-staged tools directory.

## Why did you skip STS .NET versions in your earlier policy and then add them back?

Briefly forgot that real-world long-running projects deliberately adopt STS releases to surface early features. ADR 0015 records the corrected policy: track Microsoft's official .NET support calendar exactly, both LTS and STS. We add a TFM the day a release ships and drop it the day Microsoft EOLs it. No project-specific definition of "supported."

## How do I report a vulnerability?

Don't open a public GitHub issue. Either open a private GitHub Security Advisory or email `scott@gscottsingleton.com` with `[tamp security]` in the subject. Full policy in [SECURITY.md](https://github.com/tamp-build/tamp/blob/main/SECURITY.md).

## How do I contribute?

Read [CONTRIBUTING.md](https://github.com/tamp-build/tamp/blob/main/CONTRIBUTING.md). The short version: open an issue first for anything more involved than a typo, branch from main, run `dotnet test Tamp.slnx` before pushing, conventional-commit prefix on the message. ADRs ([`docs/adr/`](https://github.com/tamp-build/tamp/tree/main/docs/adr)) are the source of truth for any architectural area; read the relevant ADR before proposing a change to that area.

## Why is `tamp` 4 characters? Doesn't NuGet require longer prefixes?

NuGet's prefix-reservation guidance suggests "avoid prefixes shorter than four characters." `Tamp` is exactly four. The prefix-reservation request makes the project-specific case for it — it's a build framework's brand, not a generic English term, and we own all current `Tamp.*` matching packages already.

## Where does the name come from?

"Pack the build down tight." Tamping is what you do with gravel before you pour concrete on top of it — settle and consolidate the layer below before building higher. The framework's job is to be the well-tamped foundation under whatever you're shipping.
