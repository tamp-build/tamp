// Checks docs/wiki/Module-Catalog.md against what is actually published on
// nuget.org under the Tamp owner (tamp#144).
//
//   node tools/wiki/catalog-check.mjs [path/to/Module-Catalog.md]
//
// Fails (exit 1) when:
//   - a package published under the Tamp owner has no catalog row;
//   - a catalog row names a package nuget.org doesn't have;
//   - a package table row names more than one id (`A` / `.B` shorthand hides
//     the second id from anyone copying it);
//   - a row's version badge points at a different id than the row names.
//
// Versions are not checked: the catalog shows them with live shields.io
// badges, so there is nothing to go stale. Dependency-free; Node 18+.

import { readFile } from 'node:fs/promises';

const OWNER = 'Tamp';
const catalogPath = process.argv[2] ?? new URL('../../docs/wiki/Module-Catalog.md', import.meta.url);

async function getJson(url) {
  const res = await fetch(url);
  if (!res.ok) throw new Error(`GET ${url} -> HTTP ${res.status}`);
  return res.json();
}

async function publishedIds() {
  // Resolve the search endpoint from the service index rather than pinning a host.
  const index = await getJson('https://api.nuget.org/v3/index.json');
  const search = index.resources.find((r) => r['@type'].startsWith('SearchQueryService'));
  if (!search) throw new Error('nuget.org service index lists no SearchQueryService');
  const ids = new Set();
  for (let skip = 0; ; skip += 1000) {
    const page = await getJson(`${search['@id']}?q=owner:${OWNER}&take=1000&skip=${skip}&prerelease=true&semVerLevel=2.0.0`);
    for (const p of page.data) ids.add(p.id);
    if (page.data.length === 0 || ids.size >= page.totalHits) return ids;
  }
}

const ID = /`((?:Tamp\.[\w.]+)|dotnet-tamp)`/g;
const BADGE = /img\.shields\.io\/nuget\/v\/([\w.-]+)/g;

// Rows of every table whose header starts with "| Package |".
function catalogRows(markdown) {
  const rows = [];
  let inPackageTable = false;
  markdown.split(/\r?\n/).forEach((line, i) => {
    if (line.startsWith('| Package |')) { inPackageTable = true; return; }
    if (!line.startsWith('|')) { inPackageTable = false; return; }
    if (!inPackageTable || /^\|\s*-/.test(line)) return;
    const cells = line.split('|');
    rows.push({
      line: i + 1,
      ids: [...cells[1].matchAll(ID)].map((m) => m[1]),
      badges: [...line.matchAll(BADGE)].map((m) => m[1]),
    });
  });
  return rows;
}

const markdown = await readFile(catalogPath, 'utf8');
const rows = catalogRows(markdown);
const problems = [];
const listed = new Set();

for (const row of rows) {
  if (row.ids.length > 1) problems.push(`line ${row.line}: one package per row, found ${row.ids.join(', ')}`);
  for (const id of row.ids) listed.add(id);
  // Rows without an id (self-hosted servers) carry no badge.
  if (row.ids.length === 1 && row.badges.some((b) => b !== row.ids[0])) {
    problems.push(`line ${row.line}: badge is for ${row.badges.join(', ')} but the row is ${row.ids[0]}`);
  }
  if (row.ids.length === 1 && row.badges.length === 0) problems.push(`line ${row.line}: ${row.ids[0]} has no version badge`);
}

const published = await publishedIds();
const lower = (s) => new Set([...s].map((x) => x.toLowerCase()));
const listedLower = lower(listed);
const publishedLower = lower(published);
for (const id of [...published].sort((a, b) => a.localeCompare(b))) {
  if (!listedLower.has(id.toLowerCase())) problems.push(`published on nuget.org but not in the catalog: ${id}`);
}
for (const id of [...listed].sort((a, b) => a.localeCompare(b))) {
  if (!publishedLower.has(id.toLowerCase())) problems.push(`in the catalog but not published under ${OWNER}: ${id}`);
}

console.log(`${published.size} packages published under ${OWNER}; ${listed.size} catalog rows.`);
if (problems.length === 0) {
  console.log('Module-Catalog.md matches nuget.org.');
} else {
  for (const p of problems) console.log(`  - ${p}`);
  console.log(`${problems.length} problem(s).`);
  process.exitCode = 1;
}
