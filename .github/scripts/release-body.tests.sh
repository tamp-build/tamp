#!/usr/bin/env bash
#
# Tests for release-body.sh. Offline. ci.yml runs this on Linux.
#
#   bash .github/scripts/release-body.tests.sh
#
# tamp#418

set -uo pipefail

script="$(cd "$(dirname "$0")" && pwd)/release-body.sh"
tmp=$(mktemp -d)
failures=0
url=https://github.com/tamp-build/tamp/blob/v9.9.9/CHANGELOG.md

# is <name> <expected> <actual>
is() {
  if [ "$2" = "$3" ]; then echo "ok    $1"; else printf 'FAIL  %s\n  expected: %s\n  actual:   %s\n' "$1" "$2" "$3"; failures=$((failures + 1)); fi
}

# Short notes come out as they went in.
printf '### Fixed\n\n- **One thing** (#1).\n- Another — with a dash.\n' > "$tmp/short.md"
bash "$script" "$tmp/short.md" "$url" > "$tmp/short.out"
is "short notes: exit code" 0 $?
is "short notes: unchanged" "$(cksum < "$tmp/short.md")" "$(cksum < "$tmp/short.out")"

# Long notes: 400 lines of 100 bytes, against a limit of 10000.
for i in $(seq 1 400); do printf -- '- entry %03d %s\n' "$i" "$(printf 'x%.0s' $(seq 1 88))"; done > "$tmp/long.md"
bash "$script" "$tmp/long.md" "$url" 10000 > "$tmp/long.out"
is "long notes: exit code" 0 $?
size=$(wc -c < "$tmp/long.out")
is "long notes: within the limit" yes "$([ "$size" -le 10000 ] && echo yes || echo "no, $size bytes")"
is "long notes: most of the room is used" yes "$([ "$size" -gt 9800 ] && echo yes || echo "no, $size bytes")"
is "long notes: end with the link" "**These notes are longer than a GitHub Release holds, and stop here.** The whole of them is in [CHANGELOG.md]($url)." "$(tail -n 1 "$tmp/long.out")"
kept=$(grep -c '^- entry' "$tmp/long.out")
is "long notes: whole lines only, from the start" "$(head -n "$kept" "$tmp/long.md" | cksum)" "$(head -n "$kept" "$tmp/long.out" | cksum)"
is "long notes: the first line dropped is the next one" "- entry $(printf '%03d' $((kept + 1)))" "$(sed -n "$((kept + 1))p" "$tmp/long.md" | cut -c1-11)"

# Characters of several bytes are counted as bytes, so the result is never over the limit in characters.
for i in $(seq 1 400); do printf -- '- %s\n' "$(printf '—%.0s' $(seq 1 30))"; done > "$tmp/wide.md"
LC_ALL=C.UTF-8 bash "$script" "$tmp/wide.md" "$url" 10000 > "$tmp/wide.out"
size=$(wc -c < "$tmp/wide.out")
is "wide characters: within the limit in bytes" yes "$([ "$size" -le 10000 ] && echo yes || echo "no, $size bytes")"

# A first line that is longer than the limit leaves only the link.
printf '%s\n' "$(printf 'y%.0s' $(seq 1 20000))" > "$tmp/one.md"
bash "$script" "$tmp/one.md" "$url" 10000 > "$tmp/one.out"
is "one long line: only the closing is left" 4 "$(wc -l < "$tmp/one.out" | tr -d ' ')"

# Exactly at the limit is not cut.
head -c 10000 "$tmp/long.md" > "$tmp/exact.md"
bash "$script" "$tmp/exact.md" "$url" 10000 > "$tmp/exact.out"
is "exactly the limit: unchanged" "$(cksum < "$tmp/exact.md")" "$(cksum < "$tmp/exact.out")"

# Usage.
bash "$script" > /dev/null 2>&1
is "no arguments: exit code" 2 $?
bash "$script" "$tmp/none.md" "$url" > /dev/null 2>&1
is "no such file: exit code" 2 $?

echo
if [ "$failures" -eq 0 ]; then echo "all passed"; else echo "$failures failed"; exit 1; fi
