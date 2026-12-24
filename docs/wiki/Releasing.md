# Releasing

**For maintainers of `tamp` and the satellite repos · [ADR 0027](https://github.com/tamp-build/tamp/blob/main/docs/adr/0027-nuget-trusted-publishing.md)**

> **The runbook is [`RELEASING.md`](https://github.com/tamp-build/tamp/blob/main/RELEASING.md) in the main repo**,
> versioned with the workflows it describes. This page is the orientation: the shape of a release, what is different
> on a satellite, and where to look when one fails. For the full procedure, read that file.

---

## A release in one paragraph

Land the changes through PRs. Open a **release PR** that bumps `<Version>` in `Directory.Build.props` and promotes
`CHANGELOG.md`'s `[Unreleased]` entries into a `## [X.Y.Z]` section. Merge it once green. **Wait for CI to go green
on `main` for the merge commit**, then push an annotated tag, `vX.Y.Z`, with the message
`<name> X.Y.Z - <summary>`. The tag triggers `release.yml`, which packs, logs in to nuget.org and pushes. Then check
the packages actually arrived; a green workflow is not proof.

## Why "wait for CI first"

Every publishing repo's release refuses to publish until the **Ubuntu and Windows** CI jobs have passed on the tagged
commit, and gives up after **20 minutes**. Tag too early and the release waits for them. Tag a commit on which either
did not pass and it publishes nothing.

macOS is not part of this. It runs on a schedule and not on each commit
([tamp#296](https://github.com/tamp-build/tamp/issues/296)), and a release does not wait for a macOS job that has no
runner. A job that has *failed* in the newest CI run on the commit still blocks the release, whichever job it is.

## Authentication

There are no nuget.org API keys any more. Every repo publishes through **trusted publishing**: the workflow exchanges
GitHub's short-lived OIDC token for a one-hour nuget.org key, and that only works if a nuget.org policy matches the
repository, `release.yml` and the `release` environment. All 67 publishing repos were set up this way by
2026-11-20.

**A new satellite needs its policy before its first tag.** `RELEASING.md` has the exact policy fields and the
workflow shape.

## Satellites differ in two ways

- They publish with `dotnet tamp Push` from their own build.
- Only `tamp` and `tamp-spfx` create GitHub Releases and comment the shipped version on issues. Elsewhere a release
  publishes packages and nothing else.

## When a release fails

Search `RELEASING.md` for the exact text you are looking at; its failure table quotes each message from a real run.
The two you are most likely to meet:

- `Token exchange failed (HTTP 401)` … `No matching trust policy owned by user` — usually **the repo has no policy**,
  whatever the message suggests about the policy creator.
- `Timed out waiting for CI to complete on commit` — the CI gate gave up; nothing was published. Let CI finish, then
  re-run the release.

## Checking a release landed

Read the flat container, not nuget.org search:
`https://api.nuget.org/v3-flatcontainer/<id-in-lowercase>/index.json`. Packages from one push can appear minutes
apart, and an id nuget.org hasn't indexed yet returns a `BlobNotFound` 404 rather than JSON.
