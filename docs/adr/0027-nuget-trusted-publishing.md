# ADR 0027: Publish to nuget.org through trusted publishing (OIDC)

* Status: Proposed
* Date: 2026-12-08
* Deciders: scott
* Tracking: [#146](https://github.com/tamp-build/tamp/issues/146)

> Retroactive record, like [ADR 0024](0024-os-secret-store.md). The fleet moved to trusted publishing in November
> 2026 under deadline, and the decision lives only in commit messages and in [`RELEASING.md`](../../RELEASING.md),
> which is a procedure. This records what was decided and why. **The number 0027 is provisional** until it is
> confirmed against the YouTrack ADR list.

## Context and Problem Statement

Every `Tamp.*` package is published to nuget.org under a **reserved prefix**: only the `Tamp` organization can push
`Tamp.*` ids, so whoever holds a credential that pushes as `Tamp` can publish code that every adopter restores as
trusted. 67 repos publish (`tamp` and 66 satellites, [ADR 0026](0026-satellite-repositories-for-wrappers.md)).

Until November 2026 they all read one long-lived API key from an org secret, `tamp_nuget_api_key`. **Every
nuget.org API key created before 2026-08-17 expired on 2026-11-01**, that one included, and every release failed:

```
error: Response status code does not indicate success: 403 (The specified API key has expired. Please create a new API key at https://www.nuget.org/account/apikeys.).
```

The question is how 67 repos authenticate to nuget.org from now on.

## Decision Drivers

* **The credential guards a reserved prefix.** A leaked or misused key publishes as `Tamp`. The less there is to
  leak, and the shorter it lives, the better.
* **Nothing that expires on a calendar.** Replacement API keys cap at **30 days**; across 67 repos that is a standing
  rotation chore with a fleet-wide outage every time it slips, which is the failure that just happened.
* **Per-repo blast radius.** One shared secret means one compromise publishes from anywhere.
* **Uniform and checkable.** With 67 repos, the setup has to be identical everywhere and verifiable by tooling rather
  than by reading each workflow.

## Considered Options

1. **Replace the org secret with a new 30-day key.** Restores publishing today; reintroduces the outage on a 30-day
   clock, and keeps one shared credential for every repo.
2. **A key per repo.** Shrinks the blast radius, multiplies the rotation chore by 67.
3. **nuget.org trusted publishing (chosen).** Each publish presents GitHub's short-lived OIDC token, which nuget.org
   exchanges for a single API key valid for **one hour**, if and only if the token matches a policy for that exact
   repository, workflow file and environment. No stored secret exists to leak or expire.

## Decision

**Every repo that publishes to nuget.org authenticates through trusted publishing, with this configuration:**

1. **One nuget.org policy per repository**, owned by the `Tamp` organization: repository owner `tamp-build`, the
   repository's own name, workflow file `release.yml`, environment `release`, scope "push new packages and package
   versions", package glob `*`.
2. **The publish job declares `environment: release`**, so the token's environment claim matches the policy.
3. **`id-token: write` is granted on the publish job only**, never workflow-wide (Sonar `githubactions:S8233`), so no
   other job can mint a token.
4. **`NuGet/login` is pinned to a full commit SHA**, not a tag (Sonar `githubactions:S7637`, high). It is the step
   handed the token; a moved tag on it could mint a key for the `Tamp.*` prefix. The pin is uniform across the
   fleet and moves deliberately, all repos together.
5. **No workflow references a long-lived nuget.org API-key secret.**

How to set up and operate this is in [`RELEASING.md`](../../RELEASING.md#trusted-publishing-oidc). Points 2–5 are
checked fleet-wide by
[`tools/nuget-trusted-publishing/fleet-status.mjs`](../../tools/nuget-trusted-publishing/fleet-status.mjs), which
exits non-zero on any deviation.

## Consequences

* **Good:** nothing to rotate and nothing that expires. The 2026-11-01 outage cannot recur in this form.
* **Good:** a credential is usable from one repository, one workflow and one environment, for one hour.
* **Good:** the configuration is uniform and machine-checked. Measured 2026-12-08: all 67 publishing repos comply,
  and each has published successfully from a tag since 2026-11-01.
* **Bad:** **nuget.org offers no API for creating policies.** Each repo needs the web form, which is why
  `tools/nuget-trusted-publishing/create.mjs` drives it over a signed-in browser.
* **Bad:** **a policy's repository cannot be edited.** A typo means deleting and re-creating it.
* **Bad:** publishing is tied to the account that created the policies. The workflow passes that account's nuget.org
  username (`user:`), and a mismatch fails the token exchange with a message that is easy to misread (see the
  failure table in `RELEASING.md`).
* **Neutral:** a missing or wrong policy fails *after* a successful pack, so the failure appears late in a log that
  looks healthy until then.

## Notes

* nuget.org documentation: <https://learn.microsoft.com/nuget/nuget-org/trusted-publishing>.
* `NuGet/login` v1.2.0 is commit `8d196754b4036150537f80ac539e15c2f1028841`, the latest release as of 2026-12-08.
* The conversion itself: 57 satellites first published this way on 2026-11-20, in the .NET 11 rollover; the
  reference conversion is [`tamp-mcpscanner@6cec290`](https://github.com/tamp-build/tamp-mcpscanner/commit/6cec290).
