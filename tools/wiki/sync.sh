#!/usr/bin/env bash
# Copies docs/wiki/ (as committed) into the GitHub wiki repo (tamp#144).
#
#   tools/wiki/sync.sh            # clone the wiki, apply, commit locally, show the diff — no push
#   tools/wiki/sync.sh --push     # ... and push it live
#
# The wiki repo has no pull requests: a push to it is live immediately. So pages
# are changed by PR into docs/wiki/ here, and this script is the mechanical copy
# after the PR merges. Run it from an up-to-date main.
#
# It copies the committed tree at HEAD, not the working copy, so what goes live
# is exactly what was reviewed. Pages that exist in the wiki but not in
# docs/wiki/ are reported, never deleted.
set -euo pipefail

push=false
case "${1:-}" in
  --push) push=true ;;
  "") ;;
  *) echo "usage: $0 [--push]" >&2; exit 2 ;;
esac

repo_root=$(git rev-parse --show-toplevel)
cd "$repo_root"

if ! git diff --quiet HEAD -- docs/wiki || [[ -n "$(git ls-files --others --exclude-standard docs/wiki)" ]]; then
  echo "docs/wiki has uncommitted changes; sync copies HEAD, so commit (and merge) them first." >&2
  exit 1
fi

sha=$(git rev-parse --short HEAD)
branch=$(git rev-parse --abbrev-ref HEAD)
if [[ "$branch" != "main" ]]; then
  echo "warning: on '$branch', not main — pages that haven't merged would go live." >&2
  $push && { echo "refusing to --push from a branch other than main." >&2; exit 1; }
fi

work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

git clone --quiet https://github.com/tamp-build/tamp.wiki.git "$work/wiki"
git archive HEAD docs/wiki | tar -x -C "$work"

# README.md is this directory's own notes, not a wiki page.
find "$work/docs/wiki" -maxdepth 1 -name '*.md' ! -name 'README.md' -exec cp {} "$work/wiki/" \;

for page in "$work"/wiki/*.md; do
  name=$(basename "$page")
  [[ -f "$work/docs/wiki/$name" ]] || echo "note: $name is in the wiki but not in docs/wiki/ (left alone)"
done

cd "$work/wiki"
git add -A
if git diff --cached --quiet; then
  echo "The wiki already matches docs/wiki at $sha."
  exit 0
fi

git diff --cached --stat
git commit --quiet -m "Sync from tamp@$sha (docs/wiki)"
if $push; then
  git push --quiet origin HEAD
  echo "Pushed: the wiki now matches docs/wiki at $sha."
else
  echo "Committed locally only (dry run). Re-run with --push to publish."
fi
