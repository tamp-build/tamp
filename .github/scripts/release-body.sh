#!/usr/bin/env bash
#
# Print the body of a GitHub Release from a notes file, within the length GitHub takes.
#
#   release-body.sh <notes-file> <url-of-the-whole-notes> [limit-in-bytes]
#
# GitHub refuses a Release body over 125000 characters, and by then the release has pushed its
# packages. Notes within the limit are printed as they are. Longer notes are cut after the last line
# that fits and end with a link to the whole of them.
#
# The limit is counted in bytes, which are never fewer than characters, and leaves room for what the
# release workflow adds after this.
#
# tamp#418

set -uo pipefail

notes="${1:-}"
url="${2:-}"
limit="${3:-120000}"

if [[ -z "$notes" || -z "$url" ]]; then
  echo "usage: $0 <notes-file> <url-of-the-whole-notes> [limit-in-bytes]" >&2
  exit 2
fi

if [[ ! -f "$notes" ]]; then
  echo "release-body: no such file: $notes" >&2
  exit 2
fi

if [[ "$(wc -c < "$notes")" -le "$limit" ]]; then
  cat "$notes"
  exit 0
fi

closing="$(printf '\n---\n\n**These notes are longer than a GitHub Release holds, and stop here.** The whole of them is in [CHANGELOG.md](%s).' "$url")"

# Bytes, whatever the locale of the runner.
LC_ALL=C awk -v room="$((limit - ${#closing} - 1))" '
  { used += length($0) + 1 }
  used > room { exit }
  { print }
' "$notes"
printf '%s\n' "$closing"
