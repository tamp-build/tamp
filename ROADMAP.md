# Tamp roadmap

What's planned, and in which release. This is a **living document** — it changes as releases ship
and priorities move. For what has already shipped, see [CHANGELOG.md](CHANGELOG.md).

Versioning follows [ADR 0022](docs/adr/0022-versioning-policy.md): **a minor is a planned feature
milestone you can pin** (the slots below are firm — routine bug fixes do not consume them); a
**patch** carries everything shipped between milestones, including the occasional breaking fix,
which is called out in a **Breaking** section of that patch's changelog entry. This is safe because
every consumer pins Tamp packages exactly (Central Package Management), so no release ever
auto-propagates — upgrades are always deliberate.

## Now

### 1.21.x — .NET 11 line *(current)*

`net10.0;net11.0` on every first-party assembly, `global.json` pinned to SDK 11.0.100. Fixes and
small additions land here as patches; see the [changelog](CHANGELOG.md) for each.

Adopters still on `net8.0` / `net9.0` stay on the **1.20.x** line — 1.21.0 carries no assets they can
resolve. 1.20.1 backports the SARIF absent-`level` fix ([#166](https://github.com/tamp-build/tamp/issues/166))
and is the floor worth pinning on that line.

**Open on this line:** nothing tracked. The documentation catch-up for the minors between 1.17 and
1.21 ([#144](https://github.com/tamp-build/tamp/issues/144),
[#145](https://github.com/tamp-build/tamp/issues/145)), the release runbook
([#146](https://github.com/tamp-build/tamp/issues/146), now [RELEASING.md](RELEASING.md)) and the
wall-clock-flaky cancellation test ([#153](https://github.com/tamp-build/tamp/issues/153)) all closed
in December. The latest patch is 1.21.2, which moves `Tamp.Migrate` to YamlDotNet 18.1.2
([#189](https://github.com/tamp-build/tamp/issues/189)).

## Next

### 1.22 — NUKE → Tamp migration, out of preview

`tamp migrate nuke` shipped as a **preview** in 1.19.0: it rewrites the build class and the build
project, and markers every site it will not touch. Taking it out of preview means closing the gap
inventory the first NSwag dogfood opened
([`docs/nuke-migration/dogfood-nswag.md`](docs/nuke-migration/dogfood-nswag.md)) and the agentic
guided migration ADR 0021 describes.

- Plan of record: [ADR 0021](docs/adr/0021-nuke-to-tamp-migration.md) · Tracking: epic
  [#58](https://github.com/tamp-build/tamp/issues/58)

The scope is settled as four pieces, tracked under the epic:

- [#198](https://github.com/tamp-build/tamp/issues/198) — `--verify`: compile the result and report
  **unflagged** errors, the "flagged, never guessed" contract metric.
- [#199](https://github.com/tamp-build/tamp/issues/199) — `tamp mcp` tools `compile_diagnostics` and
  `migration_status`, including the target-graph parity diff.
- [#200](https://github.com/tamp-build/tamp/issues/200) — the [agent playbook](docs/nuke-migration/agent-playbook.md).
- [#201](https://github.com/tamp-build/tamp/issues/201) — a second dogfood, on a `Nuke.Components` build:
  [`docs/nuke-migration/dogfood-ntfycator.md`](docs/nuke-migration/dogfood-ntfycator.md).

When all four land, the preview label comes off, subject to the conditions in the second dogfood's
[verdict](docs/nuke-migration/dogfood-ntfycator.md#verdict).

## Shipped milestones

For the full notes see the [changelog](CHANGELOG.md). Milestones, newest first:

| Minor | Shipped | What |
|---|---|---|
| **1.21.0** | 2026-11-20 | `net10.0;net11.0`; `Tamp.NetCli.V11` + `Tamp.Components.NetCli.V11`; SARIF absent-`level` reads as `Warning` on every TFM ([#166](https://github.com/tamp-build/tamp/issues/166)) |
| **1.20.0** | 2026-11-05 | Security pipeline staged collect → publish → enforce; `EnforceSecurityPolicy`; evidence receipt; SARIF dedup key selectors + `tamp.alsoReportedBy` |
| **1.19.0** | 2026-11-04 | `tamp migrate nuke` (preview); absolute-path command resolution; one shared regex match timeout |
| **1.18.0** | 2026-11-04 | Long-running services — build cancellation, `ManagedProcess`, `service.*` events ([#125](https://github.com/tamp-build/tamp/issues/125)) |
| **1.17.0** | 2026-09-28 | `Tamp.Components` ([ADR 0020](docs/adr/0020-tamp-components.md)); attestation evidence contract ([ADR 0023](docs/adr/0023-attestation-evidence-contract.md)). *(1.16 skipped — Components was complete and unreleased, bundled into 1.17 to avoid a redundant release push.)* |
| **1.15.0** | 2026-09-27 | Agent-first toolchain ([ADR 0019](docs/adr/0019-agent-first-toolchain.md)) — canonical `BuildEvent` stream, `tamp mcp`, typed results + remedies, capability tiers |
| **1.11.0** | 2026-05 | Security chain — SBOM → SAST → SCA → secrets → Dependency-Track / DefectDojo behind one import |

## Backlog *(planned, not yet scheduled to a minor)*

Real work with owners/ADRs, awaiting a slot:

- **Schema-driven wrapper generation** — bootstrap a tool wrapper from its `--help` output, AI-assisted
  ([ADR 0013](docs/adr/0013-schema-driven-wrappers.md)).
- **JetBrains Fleet extension** (`tamp-fleet`) — sibling to [Tamp for VS Code](https://github.com/tamp-build/tamp-vscode).
- **Community module template** — a scaffold for third-party satellites.

## Someday

- **2.0** — reserved for a deliberate, batched breaking re-architecture. No date. It exists so routine
  breaking fixes never need a major bump — they ride patches (per ADR 0022) and 2.0 stays clean for an
  intentional redesign.

---

*Slot contents are commitments to a **milestone**, not hard dates. A slot's number is firm once
listed here; its ship date is not. Questions about direction:
[#2](https://github.com/tamp-build/tamp/issues/2).*
