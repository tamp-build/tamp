/**
 * Where does the tamp-build fleet stand on nuget.org trusted publishing?  (tamp#146)
 *
 *   GITHUB_TOKEN=$(gh auth token) node fleet-status.mjs
 *
 * Reads every repo's .github/workflows/release.yml through the contents API and reports, per publishing repo:
 * whether it authenticates with NuGet/login pinned to a commit, declares `environment: release`, keeps id-token
 * job-scoped, still references a nuget API-key secret, and has the "Wait for CI" gate; and whether a tag-triggered
 * release has succeeded since the keys expired, which proves a working policy (GitHub cannot see the policies
 * themselves -- `node list.mjs` reads those from nuget.org).
 *
 * Deliberately NOT GitHub code search: it indexes only a fraction of this org and returned 4 release.yml files
 * where 67 exist. Comment-matching is avoided too: three satellites mention the dead secret's name in a comment.
 *
 * Exits 1 if any publishing repo has a configuration problem; a repo with no proving release yet is reported but
 * does not fail (a new satellite before its first tag). No dependencies; Node 18+.
 */

const ORG = 'tamp-build';
const KEYS_EXPIRED = '2026-11-01'; // every pre-2026-08-17 API key died on this date

if (!process.env.GITHUB_TOKEN) {
  console.error('Set GITHUB_TOKEN (e.g. GITHUB_TOKEN=$(gh auth token)); ~3 API calls per repo exceeds the anonymous limit.');
  process.exit(2);
}
const headers = { 'user-agent': 'tamp-fleet-status', authorization: 'Bearer ' + process.env.GITHUB_TOKEN };

async function gh(path, raw = false) {
  const res = await fetch('https://api.github.com/' + path, {
    headers: { ...headers, accept: raw ? 'application/vnd.github.raw' : 'application/vnd.github+json' },
  });
  if (res.status === 404) return null;
  if (!res.ok) throw new Error(`GitHub API ${res.status} for ${path}`);
  return raw ? res.text() : res.json();
}

async function repos() {
  const all = [];
  for (let page = 1; ; page++) {
    const batch = await gh(`orgs/${ORG}/repos?per_page=100&page=${page}`);
    if (!batch?.length) return all;
    all.push(...batch.filter((r) => !r.archived).map((r) => r.name));
  }
}

// The top-level `permissions:` block: the line at column 0 and the indented lines under it. Read line by line rather
// than with a multi-line regex, which needs a nested quantifier and backtracks badly (Sonar javascript:S5852).
function workflowPermissions(lines) {
  const start = lines.findIndex((l) => l.startsWith('permissions:'));
  if (start < 0) return [];
  const block = [lines[start]];
  for (const line of lines.slice(start + 1)) {
    if (line.trim() !== '' && !/^\s/.test(line)) break;
    block.push(line);
  }
  return block;
}

function inspect(yml) {
  const lines = yml.split(/\r?\n/);
  const login = yml.match(/NuGet\/login@(\S+)/);
  // Every `secrets.<name>` reference; the name is then tested on its own (Sonar javascript:S8786).
  const secretNames = [...yml.matchAll(/secrets\.(\w+)/g)].map((m) => m[1].toLowerCase());
  return {
    publishes: /dotnet nuget push|dotnet tamp Push|NuGet\/login@/.test(yml),
    loginRef: login ? login[1] : null,
    pinned: !!login && /^[0-9a-f]{40}$/.test(login[1]),
    environment: lines.some((l) => /^\s+environment:\s*release\b/.test(l)),
    // `write-all` grants id-token without naming it.
    idTokenWorkflowWide: workflowPermissions(lines).some((l) => l.includes('id-token') || l.includes('write-all')),
    apiKeySecret: secretNames.some((name) => name.includes('nuget')),
    ciGate: yml.includes('Wait for CI to pass on this commit'),
  };
}

async function provingRelease(repo) {
  // Filter on conclusion here, not with `status=success` in the query: the server-side filter silently dropped the
  // proving run for tamp-axe-core and tamp-trivy (both conclusion=success), reporting them as unproven.
  const runs = await gh(`repos/${ORG}/${repo}/actions/workflows/release.yml/runs?event=push&per_page=100`);
  const run = runs?.workflow_runs?.find(
    (r) => r.conclusion === 'success' && r.head_branch?.startsWith('v') && r.created_at >= KEYS_EXPIRED);
  return run ? `${run.head_branch} ${run.created_at.slice(0, 10)}` : null;
}

const rows = [];
const names = await repos();
await Promise.all(
  names.map(async (repo) => {
    const yml = await gh(`repos/${ORG}/${repo}/contents/.github/workflows/release.yml`, true);
    if (!yml) return rows.push({ repo, publishes: false });
    const facts = inspect(yml);
    if (!facts.publishes) return rows.push({ repo, publishes: false });
    const problems = [];
    if (!facts.loginRef) problems.push('no NuGet/login');
    else if (!facts.pinned) problems.push(`NuGet/login not pinned to a commit (@${facts.loginRef})`);
    if (facts.apiKeySecret) problems.push('references a nuget API-key secret');
    if (!facts.environment) problems.push('publish job has no `environment: release`');
    if (facts.idTokenWorkflowWide) problems.push('id-token granted workflow-wide');
    rows.push({ repo, publishes: true, ...facts, problems, proof: await provingRelease(repo) });
  }),
);

rows.sort((a, b) => a.repo.localeCompare(b.repo));
const pub = rows.filter((r) => r.publishes);
const refs = new Set(pub.map((r) => r.loginRef).filter(Boolean));

for (const r of pub) {
  const status = r.problems.length ? 'PROBLEM ' + r.problems.join('; ') : r.proof ? 'ok' : 'ok, no proving release yet';
  console.log(`${r.repo.padEnd(40)} ${(r.proof ?? '-').padEnd(20)} ${r.ciGate ? 'ci-gate' : 'NO ci-gate'}  ${status}`);
}
console.log(`
${names.length} repos; ${pub.length} publish to nuget.org; ${rows.length - pub.length} do not.
NuGet/login refs in use: ${[...refs].join(', ') || 'none'}
proven by a successful tag release since ${KEYS_EXPIRED}: ${pub.filter((r) => r.proof).length}/${pub.length}
with the "Wait for CI" gate: ${pub.filter((r) => r.ciGate).length}/${pub.length}
with a configuration problem: ${pub.filter((r) => r.problems.length).length}`);

process.exit(pub.some((r) => r.problems.length) ? 1 : 0);
