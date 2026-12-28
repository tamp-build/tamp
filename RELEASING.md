# Releasing Tamp

The operator runbook for cutting a release of `tamp` (this repo) and of the satellite repos, and for setting up a
new repo to publish. Everything here was read off the live workflows and the fleet on 2026-12-08; where a claim is
an inference rather than something observed, it says so.

How we authenticate to nuget.org, and why, is a decision rather than a procedure:
[ADR 0027](docs/adr/0027-nuget-trusted-publishing.md). This file is the procedure.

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

## Cutting a release

`main` is branch-protected: changes land through a pull request, green, merged by hand. That includes the version
bump, so a release is a PR followed by a tag.

1. **Land the changes** on `main` through their own PRs. If you want an issue to get its "Shipped in X" comment
   automatically, label it **`awaiting-release`** (see step 7 of [What the tag
   triggers](#what-the-tag-triggers)).

2. **Open a release PR** that does two things:
   - bumps `<Version>` in `Directory.Build.props`;
   - promotes the `[Unreleased]` entries in `CHANGELOG.md` into a new section,
     `## [X.Y.Z] - YYYY-MM-DD - <one-line title>`.

   **The CHANGELOG must be in the release commit, not added afterwards.** The release workflow builds the GitHub
   Release notes from that section *at tag time*. Check it extracts before you merge:

   ```bash
   bash .github/scripts/changelog-section.sh X.Y.Z CHANGELOG.md
   ```

   No section means a Release whose body reads "No changelog section was found for X.Y.Z".

3. **Merge the release PR** once it is green. Branch protection is `strict`, so if `main` moved underneath it,
   update the branch and let CI run again.

4. **Wait for CI to go green on `main` for the merge commit before tagging.** The release refuses to publish until
   CI has passed on the tagged commit, and gives up after **10 minutes** (see [What the tag
   triggers](#what-the-tag-triggers)). A macOS job that never gets a runner takes 15 minutes to be cancelled
   ([#176](https://github.com/tamp-build/tamp/issues/176)), so tagging straight after the merge can fail the release
   for a reason that has nothing to do with the code. Tagging an already-green commit makes the gate pass on its
   first look.

5. **Tag the merge commit** with an annotated tag and push it:

   ```bash
   git tag -a vX.Y.Z <merge-sha> -m "Tamp X.Y.Z - <one-line summary>"
   git push origin vX.Y.Z
   ```

   The convention in use is `v`-prefixed tags, and a message of `<name> X.Y.Z - <summary>`, where `<name>` is `Tamp`
   here and the repo name on a satellite (`tamp-pnpm 0.3.0 - .NET 11 in, .NET 8 and .NET 9 out`).

6. **Watch the release workflow** at
   https://github.com/tamp-build/tamp/actions/workflows/release.yml

7. **Verify the packages actually landed.** A green workflow is not sufficient evidence; see [Verifying a release
   actually shipped](#verifying-a-release-actually-shipped).

### Satellites

**67 repos publish to nuget.org: `tamp` and 66 satellites.** Each satellite carries its own `<Version>` in its own
`Directory.Build.props` and releases independently. The checklist above applies, with two differences:

- **Satellites pack and push through their own build.** The publish step is `dotnet tamp Push`, with
  `NUGET_API_KEY` set from the login step's output. All 67 publishing repos share the "Wait for CI to pass on this
  commit" gate, so step 4 matters everywhere.
- **Only `tamp` and `tamp-spfx` build GitHub Releases and announce versions on issues.** Every other satellite's
  release publishes packages and nothing else, so `awaiting-release` and the CHANGELOG-to-Release step don't apply
  there.

## What the tag triggers

This repo's `release.yml`, in order. Several steps can refuse to publish, and each refusal means something
different.

1. **`findings-ingest` — advisory gate.** Builds, tests, and runs the security chain (SBOM, SCA, SAST, secrets),
   ingests the evidence into `tamp-findings` and reports the ship gate. **Advisory: reported, not enforced** —
   except the TruffleHog step, which fails on a *verified* secret and when the scan did not complete (download,
   crash, nothing scanned). That turns this job red; `publish` still runs. After an incomplete scan the other
   evidence is ingested and no secrets result is recorded: read the step's log and re-run the job. The grype
   and opengrep steps work the same way: what they find is reported and never fails the job, but a scan that did
   not complete does.

2. **`publish` → "Wait for CI to pass on this commit."** The release refuses to publish unless the **CI** workflow
   has already completed successfully on this exact SHA. It polls for **10 minutes** and then fails.

   > **This is the step that bites.** If you tag a commit faster than CI starts, or CI takes longer than
   > 10 minutes, the release fails having published nothing: the tag exists and nothing shipped. Let CI go green
   > on `main` *first*, then push the tag. If it times out, re-run the release workflow; nothing needs undoing.

3. **Pack**, both CLI flavors (`Tamp.Cli` and `dotnet-tamp` from the same code), with `-p:Version=$PACKAGE_VERSION`
   from the tag.

4. **NuGet login (OIDC).** `NuGet/login` exchanges the job's `id-token` for a temporary nuget.org API key, valid for
   one hour. See [Trusted publishing](#trusted-publishing-oidc) — this is the other step that fails hard.

5. **Push packages** to nuget.org.

6. **GitHub Release** for the tag, body extracted from that version's `CHANGELOG.md` section by
   [`.github/scripts/changelog-section.sh`](.github/scripts/changelog-section.sh), with the `.nupkg` files attached.
   Idempotent — it edits an existing Release, so re-runs and backfills are safe. GitHub takes at most 125,000
   characters, so a longer section is cut at the end of a line by
   [`.github/scripts/release-body.sh`](.github/scripts/release-body.sh) and ends with a link to `CHANGELOG.md` at the
   tag ([#418](https://github.com/tamp-build/tamp/issues/418)).

7. **Announce the version on issues** via
   [`.github/scripts/announce-release.sh`](.github/scripts/announce-release.sh). An issue is commented when **both**
   its number appears in the release notes **and** it carries the `awaiting-release` label. The intersection is
   deliberate: notes also cite issues for context, and claiming a version for work that did not ship is worse than a
   missing comment. **Never fails the release** — by that point the packages are public and irreversible.

Permissions are scoped to the `publish` job alone: `contents: write` (create the Release), `issues: write`
(announce), `id-token: write` (OIDC). Keeping `id-token` off the workflow level matters — a moved tag on an action in
that job would otherwise be handed the token that mints a nuget.org key.

## Trusted publishing (OIDC)

**All pre-2026-08-17 nuget.org API keys expired on 2026-11-01**, new keys cap at 30 days, and the org secret every
release used to read (`tamp_nuget_api_key`) is dead. Every publishing repo now uses [trusted
publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing): the workflow presents a GitHub OIDC
token and nuget.org returns a short-lived key.

**The fleet conversion is complete.** Measured 2026-12-08: all 67 publishing repos authenticate with `NuGet/login`,
and every one of them has published successfully from a tag since 2026-11-01, which is only possible with a working
policy. All 67 pin the same commit, declare `environment: release`, keep `id-token` job-scoped and pass the same
`user`. [Checking where the fleet stands](#checking-where-the-fleet-stands) shows how to re-measure.

So this section is what you need **when a new repo starts publishing.**

### 1. The workflow

The publish job needs three things. [`tamp-mcpscanner@6cec290`](https://github.com/tamp-build/tamp-mcpscanner/commit/6cec290)
is the reference conversion.

```yaml
  publish:
    runs-on: ubuntu-latest
    environment: release            # the policy matches on this; omit it and the token will not match
    permissions:
      id-token: write               # this job only, never workflow-wide (Sonar githubactions:S8233)
      contents: read
    steps:
      # ...pack...
      - name: NuGet login (OIDC -> temp API key)
        uses: NuGet/login@8d196754b4036150537f80ac539e15c2f1028841 # v1.2.0
        id: nuget-login
        with:
          user: BrewingCoder        # the nuget.org username of the account that CREATED the policy
      - name: tamp Push
        env:
          NUGET_API_KEY: ${{ steps.nuget-login.outputs.NUGET_API_KEY }}
        run: dotnet tamp Push
```

- **Pin `NuGet/login` to a commit, not `v1`.** That step is handed the id-token, so a moved tag could mint a key for
  the reserved `Tamp.*` prefix (Sonar `githubactions:S7637`, high). `8d19675` is v1.2.0, the latest release as of
  2026-12-08.
- **`user` is the policy's creator, not its owner.** Policies are owned by the `Tamp` organization and created by a
  person; the workflow passes that person's nuget.org username.

### 2. The policy

Created on nuget.org's [Trusted Publishing](https://www.nuget.org/account/trustedpublishing) page. **nuget.org has no
API for this** — the web form is the only way in.
[`tools/nuget-trusted-publishing/`](tools/nuget-trusted-publishing/) fills that form over an already-signed-in Chrome
and checks each repo first; `node create.mjs --repos tamp-<new>` is the usual way in. The fields it sets:

| Field | Value | Note |
|---|---|---|
| Package owner | **`Tamp`** | the organization that holds the reserved prefix, not a personal account |
| Repository Owner | `tamp-build` | |
| Repository | the repo name, e.g. `tamp-yarn` | **not editable after creation** — a typo means deleting and re-creating |
| Workflow File | `release.yml` | file name only, not the `.github/workflows/` path |
| Environment | `release` | must match the publish job's `environment:` |
| Scope | **push new packages and package versions** | covers a brand-new package id as well as new versions; "versions only" fails a first publish |
| Package glob | `*` | **required** — the form rejects a policy without one |

**A new policy may start "temporarily active for 7 days"** (nuget.org says this usually happens with private repos).
The first successful publish makes it permanent. If no publish happens in the window it goes inactive, and you can
restart the window from the policy page, even after it has lapsed — it does **not** need re-creating.

### 3. First release

Cut it with the [checklist](#cutting-a-release), then [verify it](#verifying-a-release-actually-shipped). If the
policy is missing or wrong, the pack succeeds and the log looks healthy right up to the login step.

## When a release fails

Every message below is copied from a real failed run, so you can search for the text you are looking at.

| You see | What it means | What to do |
|---|---|---|
| `Token exchange failed (HTTP 401) at https://www.nuget.org/api/v2/token. Make sure you are using the username of the policy creator, not the policy owner: No matching trust policy owned by user 'BrewingCoder' was found.` | No policy matched this run. **Most often there is no policy for this repo at all** — that is what happened on `tamp-spfx` 2026-11-04, when the tag went out before the policy existed. The message's hint about creator vs owner is the *second* thing to check, not the first. | Create the policy (or check its fields against [the table](#2-the-policy)), then [recover the tag](#recovering-a-tag-that-published-nothing). |
| `Response status code does not indicate success: 403 (The specified API key has expired. Please create a new API key at https://www.nuget.org/account/apikeys.).` | The workflow is still reading a long-lived API key. Seen on `tamp-spfx-cli` 2026-11-01. | Don't replace the key; convert the repo ([Trusted publishing](#trusted-publishing-oidc)). |
| `At least one valid glob pattern or package must be specified` | Shown by the policy form, not a workflow: the policy has no package glob. | Set the glob to `*`. |
| `Timed out waiting for CI to complete on commit <sha> after 10 minutes.` | The release's CI gate gave up. Nothing was published. | Wait for CI to finish green, then re-run the release workflow. |
| `CI conclusion is '<conclusion>' on commit <sha>. Refusing to release.` | CI finished, not green. Nothing was published. | If CI failed for an infrastructure reason — a macOS job that never got a runner ([#176](https://github.com/tamp-build/tamp/issues/176)) — re-run CI, then re-run the release. If it failed on the code, fix forward with a new commit and a new version. |
| The workflow is green but the package isn't on nuget.org | Indexing lag, or a release that did not push. | See [Verifying a release actually shipped](#verifying-a-release-actually-shipped). |

### Recovering a tag that published nothing

A tag whose release failed **before pushing** has published nothing, so the version is still free. The path we have
used (`tamp-spfx` `v0.2.0`, 2026-11-04) is to fix the cause, then delete the tag on both sides and push it again **to
the same commit**:

```bash
git push origin :refs/tags/vX.Y.Z
git tag -d vX.Y.Z
git tag -a vX.Y.Z <same-sha> -m "<name> X.Y.Z - <summary>"
git push origin vX.Y.Z
```

Re-running the failed job instead should also work, because a re-run requests a fresh OIDC token, but we have not
exercised that path here.

**If any package from the release did reach nuget.org, do not re-tag** — that version is published and immutable.
Ship the fix as the next patch version.

## Verifying a release actually shipped

A green release workflow is **not** sufficient evidence. Check the package:

- **`Your package was pushed.`** in the push step's log is the authoritative signal that nuget.org accepted it.
- Then read the **flat container**, not the search API:

  ```bash
  curl -s https://api.nuget.org/v3-flatcontainer/tamp.core/index.json   # lowercase id
  ```

  The new version usually appears within a minute or two, but **unevenly**: packages from one push can land minutes
  apart (from the `v1.21.1` push, `Tamp.Migrate` appeared about three minutes after `Tamp.Core`). An id nuget.org
  has never indexed returns **HTTP 404 with a `BlobNotFound` XML body** rather than JSON — for a brand-new package
  that is "not indexed yet", not a failure. The search index lags 5–15 minutes, so a package can be live and still
  missing from nuget.org's search.
- **When a release line changes TFMs, check the assets, not the version.** Download the `.nupkg` and list `lib/`. A
  package can publish successfully with the wrong target frameworks in it.

## Checking where the fleet stands

Rather than a list that goes stale, a tool that answers it against the live org:

```bash
cd tools/nuget-trusted-publishing
GITHUB_TOKEN=$(gh auth token) node fleet-status.mjs
```

For every repo it reads `release.yml` and reports whether the repo publishes; whether it uses `NuGet/login` pinned to
a commit; whether it declares `environment: release`, keeps `id-token` job-scoped, and still references a nuget
API-key secret; whether it has the CI gate; and whether a tag release has succeeded since 2026-11-01, which proves a
working policy. It exits non-zero if any publishing repo has a configuration problem. On 2026-12-08 it reported
67 of 67 proven, 67 of 67 gated and no problems.

Two shortcuts that look right and aren't:

- **GitHub code search undercounts this org.** It indexes a fraction of the repos and returned 4 `release.yml` files
  where 67 exist. Use the contents API, which is what the tool does.
- **Grepping for `tamp_nuget_api_key` finds comments.** Three satellites name the dead secret in a comment explaining
  the migration. Look for `secrets.<name>`, which is what the tool does.

GitHub can't see nuget.org policies themselves; `node list.mjs` in the same directory lists them over a signed-in
browser.

## Automating the version bump

Two options, neither taken yet:

- **Automate the bump as a post-tag CI step.** Adds a bot commit back to `main`, which means CI auth, merge-conflict
  handling and workflow complexity.
- **`GitVersion.MsBuild` integration.** Tamp already wraps GitVersion's CLI (`Tamp.GitVersion.V6`); wrapping the
  MSBuild integration too would let `<Version>` derive from git tags. Better, but a real package to design and ship.

The manual bump has not become enough friction to justify either.
