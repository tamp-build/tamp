---
title: NUKE migration agent playbook
description: The loop an agent follows after `tamp migrate nuke` to take a migrated build to green.
---

# NUKE migration agent playbook

You are finishing a migration that `tamp migrate nuke` started. The rewriter converted what it could and left a `// TAMP-MIGRATE(<rule-id>): …` marker at everything else. Your job is to resolve every marker. You need this page, the [mapping reference](mapping-reference.md), and a way to compile and list the build.

## Before you start

1. The rewriter has run and its output is committed. If not: `tamp migrate nuke --verify`, then commit.
2. Read `tamp-migration.md` once.
3. Commit after every step below, so each one can be reviewed and undone.

## The loop

1. **Status.** Call `migration_status` (or search `build/` for `TAMP-MIGRATE(`). No markers left: go to *Done when*.
2. **Pick one marker.** Take them from the top of the file down. If unflagged errors exist, take those first.
3. **Resolve it.** Find the rule id in the mapping reference, do what its row says, and delete the marker.
4. **Compile.** Call `compile_diagnostics` (or `tamp migrate nuke --dry-run --verify`). The unflagged count must stay 0. If it went up, your change broke something: fix it before the next marker.
5. **Check the graph.** `migration_status` reports parity; from the CLI, compare `tamp --list-tree` with NUKE's targets.
6. Commit. Repeat.

## Done when

- no marker is left,
- the build compiles,
- the target graph matches NUKE's.

## Stop and ask a human

- A tool family with no Tamp wrapper (mapping reference §8.1).
- CI generation (`[GitHubActions]` and similar).
- `[Partition]`.

## Never

- Never delete a marker without resolving what it flags.
- Never make an error go away by deleting the call that causes it.
