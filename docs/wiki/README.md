# docs/wiki — source of the GitHub wiki

Every page of the [Tamp wiki](https://github.com/tamp-build/tamp/wiki) lives here, one file per page, with the
wiki's own filenames (`Module-Catalog.md` is the page `Module-Catalog`). This file is the only one that isn't a page.

The wiki is a separate repo with no pull requests: a push to it is live at once. So **change pages by PR here**, and
after the PR merges, copy them across:

```bash
tools/wiki/sync.sh          # dry run: clone the wiki, apply docs/wiki at HEAD, show the diff
tools/wiki/sync.sh --push   # publish (from main only)
```

Nobody edits the wiki directly any more. A direct edit is overwritten by the next sync.

Links between pages are wiki-relative (`[Module Catalog](Module-Catalog)`), so they resolve on the wiki but not in
GitHub's file view or on the Pages site; `docs/_config.yml` keeps them out of the Pages build.

## The Module Catalog is checked nightly

[`tools/wiki/catalog-check.mjs`](../../tools/wiki/catalog-check.mjs) compares `Module-Catalog.md` with every package
published under the `Tamp` owner on nuget.org, through the
[`wiki-catalog`](../../.github/workflows/wiki-catalog.yml) workflow: nightly, and on any PR that touches the catalog. It
fails when a published package has no row, or a row names a package that isn't published.

Rules the check enforces:

- **One package id per row**, in backticks in the first column. `A` / `.B` shorthand hides the second id from anyone
  copying it, so the check rejects it.
- **A live version badge per row**, never a typed version:
  `[![<Id> on nuget.org](https://img.shields.io/nuget/v/<Id>?label=)](https://www.nuget.org/packages/<Id>)`.
  Versions move by family (the core line together, each satellite on its own), and a typed number is stale by the
  next release.
- Rows for things that aren't NuGet packages (the self-hosted servers) put `—` in the Version column.

Publishing a new satellite therefore means adding its catalog row, or the next nightly run fails.

## Writing a module page

A package gets a page when its catalog row stops being enough — a real settings surface, secret handling, or a
gotcha someone will hit. Name it `Tamp-<Name>.md` without the `.V<N>` suffix (`Tamp-Pnpm.md` for `Tamp.Pnpm.V12`), link
the catalog row's package name to it, and add it to `_Sidebar.md`.

Follow the shape of the existing pages ([Tamp-Yarn](Tamp-Yarn.md) is the plainest):

1. `# <PackageId>`, one paragraph on what it wraps and what the `.V<N>` pins, the `using` line, the satellite repo link.
2. `## Verbs` — a code block of the real entry points, one comment each.
3. The behaviour a user has to know: tool resolution, CI behaviour, where credentials go.
4. `## Quick example` — a realistic target using only APIs that exist. **Compile it against the published package**
   before merging.
5. `## See also` — the catalog, related pages, the satellite repo.
6. `## Settings authoring style` — only when every verb really has both the fluent `Set*` and the object-initializer
   form. Several packages don't; say what they have instead.

Write from the satellite's source, not its README: READMEs drift (several still list target frameworks the packages
dropped). Where they disagree, the page follows the source and the satellite gets an issue.

**Stub convention for packages without a page.** Don't write a stub page — an empty page is worse than none, because
it looks like a reference and isn't. Until a package has a real page, its catalog row is the entry and its Reference
column links the satellite repo, whose README is the interim reference.
