#!/usr/bin/env bash
#
# Scan a directory for secrets with a pinned trufflehog, and prove that the scan ran.
#
#   secrets-scan.sh <evidence-dir> [directory-to-scan]      (default: the current directory)
#
# TRUFFLEHOG_VERSION (required) is downloaded and checked against the release's SHA256 list.
# TRUFFLEHOG_BIN uses an existing binary instead; the tests set it.
#
# Exit codes:
#   0  the scan completed and found no verified secret (unverified results are in the evidence)
#   1  the scan completed and found a VERIFIED secret
#   3  the scan did not complete: download, checksum, arguments, crash, scan error, nothing scanned
#
# Writes to <evidence-dir>, only when the scan completed:
#   trufflehog.json        trufflehog's results, one JSON object per line. EMPTY when nothing was found.
#   trufflehog.scan.json   trufflehog's own "finished scanning" summary. A clean scan and a scan that never
#                          happened both leave no results, so this file is what tells them apart. Readers
#                          (tools/findings-ingest) must not treat trufflehog.json as clean without it.
#
# In GitHub Actions the step output `scan` is `complete` or `incomplete`.
#
# trufflehog's exit code alone is not enough (measured on 3.97.9). It is 0 with or without results (183
# with results needs --fail, which is not used here), but also 0 for a path that does not exist unless
# --fail-on-scan-errors is given, 0 when no path is given at all, and 0 when a signal stops it. Bad
# arguments and fatal errors are 1. So: exit 0, AND the "finished scanning" line, AND something scanned.
#
# tamp#270

set -uo pipefail

evidence="${1:?usage: secrets-scan.sh <evidence-dir> [directory-to-scan]}"
root="${2:-.}"

output() { if [ -n "${GITHUB_OUTPUT:-}" ]; then echo "scan=$1" >> "$GITHUB_OUTPUT"; fi; }
incomplete() {
  echo "::error::secrets scan did not complete: $1. No result is recorded; this is not a clean scan."
  exit 3
}

output incomplete   # until proven otherwise; the last value written wins

# Outside the scanned directory, so trufflehog scans neither itself nor its own output.
work=$(mktemp -d "${RUNNER_TEMP:-${TMPDIR:-/tmp}}/secrets-scan.XXXXXX") || incomplete "no temporary directory"
mkdir -p "$evidence" || incomplete "cannot create $evidence"

# Pinned version + HTTPS-only + SHA256 verify: never execute an unverified binary. The tarball keeps its
# release file name because `sha256sum -c` looks the file up by the name in the checksums list.
download() {
  local base="https://github.com/trufflesecurity/trufflehog/releases/download/v${TRUFFLEHOG_VERSION}"
  local tarball="trufflehog_${TRUFFLEHOG_VERSION}_linux_amd64.tar.gz"
  local fetch=(curl --proto '=https' --tlsv1.2 -fsSL --retry 3 --retry-delay 2)
  cd "$work" \
    && "${fetch[@]}" -o "$tarball" "$base/$tarball" \
    && "${fetch[@]}" -o checksums.txt "$base/trufflehog_${TRUFFLEHOG_VERSION}_checksums.txt" \
    && grep " ${tarball}\$" checksums.txt | sha256sum -c - \
    && tar -xzf "$tarball" trufflehog
}

if [ -n "${TRUFFLEHOG_BIN:-}" ]; then
  trufflehog="$TRUFFLEHOG_BIN"
else
  [ -n "${TRUFFLEHOG_VERSION:-}" ] || incomplete "TRUFFLEHOG_VERSION is not set"
  (download) || incomplete "trufflehog $TRUFFLEHOG_VERSION download or checksum verification failed"
  trufflehog="$work/trufflehog"
fi

code=0
"$trufflehog" filesystem "$root" --json --no-update --fail-on-scan-errors \
  > "$work/results.json" 2> "$work/scan.log" || code=$?
# The log only. Results hold the raw secrets and must never be printed.
cat "$work/scan.log" >&2

[ "$code" -eq 0 ] || incomplete "trufflehog exited $code"
summary=$(grep '"msg":"finished scanning"' "$work/scan.log" | tail -n 1)
[ -n "$summary" ] || incomplete "trufflehog exited 0 without reporting that it finished"

field() { sed -nE "s/.*\"$1\":([0-9]+).*/\1/p" <<<"$summary"; }
chunks=$(field chunks)
reported=$(field verified_secrets)
[ "${chunks:-0}" -gt 0 ] || incomplete "trufflehog finished but scanned nothing"
[ -n "$reported" ] || incomplete "trufflehog's summary has no verified_secrets count"

cp "$work/results.json" "$evidence/trufflehog.json" || incomplete "cannot write to $evidence"
printf '%s\n' "$summary" > "$evidence/trufflehog.scan.json" || incomplete "cannot write to $evidence"
output complete

# Two independent signals, so a change in the result format cannot turn a verified secret into a clean scan.
if [ "$reported" -gt 0 ] || grep -q '"Verified":true' "$evidence/trufflehog.json"; then
  echo "::error::trufflehog found VERIFIED secrets"
  exit 1
fi
echo "secrets scan complete: $chunks chunks scanned, 0 verified, $(wc -l < "$evidence/trufflehog.json") unverified"
