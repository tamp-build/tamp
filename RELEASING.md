# Releasing Tamp

This file is the operator checklist for cutting a release of `tamp` (the
main repo). Satellite repos follow the same shape — their own
`Directory.Build.props` carries the central `<Version>` for that family.

## The version-of-truth rule

**`Directory.Build.props` is the single source of truth for the version
of every packable project in this repo.** No `<Version>` element lives
in any csproj. The release workflow's `-p:Version=$PACKAGE_VERSION`
override (driven by the git tag) still wins for tag-driven CI publishes,
but local builds, sibling-clone consumers, and ad-hoc packs all read
from `Directory.Build.props`.

That's the lesson from TAM-81: when csproj `<Version>` is stale, the
in-tree assembly disagrees with the published assembly, and cross-repo
consumers blow up at load time with a `FileNotFoundException` for the
"wrong" version.

## Release checklist

1. **Bump `Directory.Build.props`** to the version you're about to ship:
   ```xml
   <PropertyGroup Label="Tamp central version ...">
     <Version>1.0.1</Version>
   </PropertyGroup>
   ```

2. **Commit the bump** as its own commit on `main`:
   ```bash
   git add Directory.Build.props
   git commit -m "release: bump central version to 1.0.1"
   git push origin main
   ```

3. **Tag the commit** with the matching `v`-prefixed tag:
   ```bash
   git tag -a v1.0.1 -m "Tamp 1.0.1"
   git push origin v1.0.1
   ```

4. **Watch the release workflow** at
   https://github.com/tamp-build/tamp/actions/workflows/release.yml
   The tag push triggers `pack + push to nuget.org via OIDC`.

5. **Verify the packages actually landed** — a green workflow is not
   sufficient evidence. See [Verifying a release actually
   shipped](#verifying-a-release-actually-shipped).

6. **Update `CHANGELOG.md`** if you didn't already — every release gets
   a section. Move entries out of `[Unreleased]` into the new version
   header.

## What the tag actually triggers

The tag push is the whole trigger; everything below runs from it. Worth knowing
because several steps can refuse to publish, and each refusal means something
different.

1. **`findings-ingest` — advisory gate.** Builds, tests, and runs the security
   chain (SBOM, SCA, SAST, secrets), ingests the evidence into `tamp-findings`
   and reports the ship gate. **Advisory: reported, not enforced** — except the
   TruffleHog step, which fails on a *verified* secret.

2. **`publish` → "Wait for CI to pass on this commit."** The release refuses to
   publish unless the **CI** workflow has already completed successfully on this
   exact SHA. It polls for **10 minutes** and then fails.

   > **This is the step that bites.** If you tag a commit faster than CI starts,
   > or CI takes longer than 10 minutes, the release fails having published
   > nothing — the tag exists and nothing shipped. Let CI go green on `main`
   > *first*, then push the tag. If it times out, re-run the release workflow;
   > nothing needs undoing.

3. **Pack**, both CLI flavors (`Tamp.Cli` and `dotnet-tamp` from the same code),
   with `-p:Version=$PACKAGE_VERSION` from the tag.

4. **NuGet login (OIDC).** `NuGet/login` exchanges the job's `id-token` for a
   temporary nuget.org API key. See *Trusted publishing* below — this is the
   other step that fails hard.

5. **Push packages** to nuget.org.

6. **GitHub Release** for the tag, body extracted from that version's
   `CHANGELOG.md` section by
   [`.github/scripts/changelog-section.sh`](.github/scripts/changelog-section.sh),
   with the `.nupkg` files attached. Idempotent — it edits an existing Release,
   so re-runs and backfills are safe.

7. **Announce the version on issues** via
   [`.github/scripts/announce-release.sh`](.github/scripts/announce-release.sh).
   An issue is commented when **both** its number appears in the release notes
   **and** it carries the `awaiting-release` label. The intersection is
   deliberate: notes also cite issues for context, and claiming a version for
   work that did not ship is worse than a missing comment. **Never fails the
   release** — by that point the packages are public and irreversible.

   So: if you want an issue to get its "shipped in X" comment automatically,
   label it **`awaiting-release`** before the tag.

Permissions are scoped to the `publish` job alone: `contents: write` (create the
Release), `issues: write` (announce), `id-token: write` (OIDC). Keeping
`id-token` off the workflow level matters — a moved tag on an action in that job
would otherwise be handed the token that mints a nuget.org key.

## Trusted publishing (OIDC) — required before a repo can publish at all

**All pre-2026-08-17 nuget.org API keys expired on 2026-11-01**, and new keys cap
at 30 days. The org secret every satellite release used is dead. Publishing now
goes through [trusted
publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing): the
workflow presents a GitHub OIDC token and nuget.org returns a short-lived key.

What this means operationally:

- **One policy per repo**, created on the [Trusted
  Publishing](https://www.nuget.org/account/trustedpublishing) page. **nuget.org
  offers no API for creating one** — the web form is the only way in.
- **A repo with no policy fails at the `NuGet/login` step with a 401.** The pack
  succeeded, so the log looks healthy until that line. If a release "passed" but
  nothing appeared on nuget.org, check this first.
- **The repository field is not editable after creation.** A typo means deleting
  the policy and making a new one.
- **A new policy has a 7-day activation window** — it must be used inside that
  window or it needs re-creating.

Because that is a web form per repo and there are ~59 publishing satellites,
[`tools/nuget-trusted-publishing/`](tools/nuget-trusted-publishing/) drives it in
bulk over an already-signed-in Chrome; see its README. It never launches a
browser and never handles credentials.

## Verifying a release actually shipped

A green release workflow is **not** sufficient evidence, for the reasons above.
Check the package:

```bash
# flat container — usually within 1 min of a successful push
curl -s https://api.nuget.org/v3-flatcontainer/tamp.core/index.json | jq -r '.versions[-1]'
```

The search index lags 5–15 minutes, so a package can be live and still absent
from nuget.org's search. Read the flat container, not the search API, when you
want a yes/no answer.

When a release line changes TFMs, also confirm the **assets** rather than the
version — download the `.nupkg` and list `lib/`. A package can publish
successfully with the wrong target frameworks in it.

## Satellite repos

**~59 satellites publish to nuget.org**, each with its own
`Directory.Build.props` carrying its own central `<Version>`, releasing
independently of `tamp` core. The same checklist applies: bump, commit, tag
`v<version>`, push.

Satellites run the same release shape, which is why the scripts above are
dependency-free — they are copied verbatim into each satellite rather than
imported.

## Automating the version bump

Two options, neither taken yet:

- **Automate the bump as a post-tag CI step.** Adds a bot commit back to `main`,
  which means CI auth, merge-conflict handling and workflow complexity.
- **`GitVersion.MsBuild` integration.** Tamp already wraps GitVersion's CLI
  (`Tamp.GitVersion.V6`); wrapping the MSBuild integration too would let
  `<Version>` derive from git tags. Better, but a real package to design and
  ship.

The manual bump has not become enough friction to justify either.
