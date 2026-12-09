# ADR 0028: Retire tamp-beacon; build status and statistics move to tamp-findings

* Status: Accepted
* Date: 2026-12-09
* Deciders: scott

> **The number 0028 is provisional** until it is confirmed against the YouTrack ADR list, as with
> [ADR 0027](0027-nuget-trusted-publishing.md).

## Context and Problem Statement

`tamp-beacon` was a self-hosted, single-container OpenTelemetry receiver and dashboard for the
[ADR 0018](0018-diagnostics-emission-contract.md) diagnostics contract: build, target and command spans, durations,
pass/fail history and Web Push alerts on failure. It shipped through 0.3.0.

Its functionality stayed narrow, and its only reporter was its own CI. Reporting to it was switched off on
2026-12-08, pending a rework. Meanwhile `tamp-findings` already records every build's security and quality evidence
against the same build identity (client, project, component, version, commit, branch, build id). That leaves two
dashboards keyed on the same build, one of them nearly unused.

The question is whether to rework beacon or retire it.

## Decision

**Retire `tamp-beacon`.** Build status and build statistics move into `tamp-findings`, which gains a build-run
record on each build: outcome, timings and per-target outcome and duration. Findings takes that data from Tamp's
canonical event stream (`--events` / `TAMP_EVENTS`, [ADR 0019](0019-agent-first-toolchain.md)) through a
`tamp-ingest-v1` endpoint, not from OTLP. The contract and implementation are tracked in those repositories.

## What does not change

* **Tamp emits exactly what it did.** ADR 0018 is plain OpenTelemetry. `Tamp.Telemetry` sends it to whatever
  `OTEL_EXPORTER_OTLP_ENDPOINT` names, and any OTLP backend (for example `tamp-observer`) can receive it. No
  assembly or satellite referenced beacon at runtime. The only references were documentation and comments, and
  they are updated with this ADR.
* **ADR 0019's projection design stands.** It describes the OTLP projection as "beacon-facing", which now means
  OTel-facing. The `#0c` projection is unchanged.

## Consequences

* The `tamp-build/tamp-beacon` repository is archived. Its ghcr.io images (last `0.3.0`) remain but get no updates.
* The lab deployment and its public route were removed. A `pg_dump` of its database was kept.
* Until findings ships its build history, failure alerts come from GitHub Actions' own notifications. Beacon's
  Web Push alerts have no replacement yet.
