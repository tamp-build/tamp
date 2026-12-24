#!/usr/bin/env bash
#
# Scan the current directory with a pinned opengrep, and prove that the scan ran.
#
#   sast-scan.sh <evidence-dir> [command...]
#
# With a command, that command runs the scan instead of this script calling opengrep itself (the nightly
# scans through Tamp.OpenGrep). It finds opengrep on PATH and must write $EVIDENCE_DIR/opengrep.sarif and
# $EVIDENCE_DIR/opengrep.json. EVIDENCE_DIR is a temporary directory there, and the result is judged the same way.
#
# OPENGREP_VERSION and OPENGREP_SHA256 (required): the release to download, and the hash it must have.
# OPENGREP_BIN uses an existing binary instead; the tests set it. Needs jq, which GitHub's Linux runners have.
#
# Exit codes:
#   0  the scan completed. Findings do not fail it: they are in the evidence, and findings judges them
#   3  the scan did not complete: download, checksum, rules, arguments, crash, nothing scanned
#
# Writes <evidence-dir>/opengrep.sarif only when the scan completed, so no file means no scan.
#
# The SARIF cannot tell a clean scan from a failed one (measured on 1.30.0). With a broken rule file (exit 7),
# a rule that does not parse (2) or a path that does not exist (2), opengrep still writes a report with 0
# results and `executionSuccessful: true`. The exit code is not enough either: it is 0 with or without
# findings (1 with findings needs --error, which is not used here), but also 0 when it scanned no files at all,
# and only the JSON report lists the files. So: exit 0, AND rules, AND no error reported, AND files scanned.
#
# tamp#291

set -uo pipefail

evidence="${1:?usage: sast-scan.sh <evidence-dir> [command...]}"
shift

incomplete() {
  echo "::error::SAST scan did not complete: $1. No result is recorded; this is not a clean scan."
  exit 3
}

# Outside the scanned directory, so opengrep scans neither itself nor its own output.
work=$(mktemp -d "${RUNNER_TEMP:-${TMPDIR:-/tmp}}/sast-scan.XXXXXX") || incomplete "no temporary directory"
mkdir -p "$evidence" "$work/bin" "$work/evidence" || incomplete "cannot create $evidence"
opengrep="$work/bin/opengrep"

# Pinned version + HTTPS-only + SHA256 verify: never execute an unverified binary.
download() {
  curl --proto '=https' --tlsv1.2 -fsSL --retry 3 --retry-delay 2 -o "$opengrep" \
    "https://github.com/opengrep/opengrep/releases/download/v${OPENGREP_VERSION}/opengrep_manylinux_x86" \
    && echo "${OPENGREP_SHA256}  $opengrep" | sha256sum -c -
}

if [ -n "${OPENGREP_BIN:-}" ]; then
  cp "$OPENGREP_BIN" "$opengrep" || incomplete "cannot use $OPENGREP_BIN"
else
  [ -n "${OPENGREP_VERSION:-}" ] || incomplete "OPENGREP_VERSION is not set"
  [ -n "${OPENGREP_SHA256:-}" ] || incomplete "OPENGREP_SHA256 is not set"
  download || incomplete "opengrep $OPENGREP_VERSION download or checksum verification failed"
fi
chmod +x "$opengrep" || incomplete "cannot make opengrep executable"

sarif="$work/evidence/opengrep.sarif"
json="$work/evidence/opengrep.json"
code=0
if [ $# -gt 0 ]; then
  EVIDENCE_DIR="$work/evidence" PATH="$work/bin:$PATH" "$@" || code=$?
else
  "$opengrep" scan --config auto --sarif --output "$sarif" --json-output="$json" . || code=$?
fi
[ "$code" -eq 0 ] || incomplete "${1:-opengrep} exited $code"

# The same proof tools/findings-ingest asks for: a result list, the rules that ran, and no error.
rules=$(jq -er '.runs[0] | select(.results | type == "array") | .tool.driver.rules | length' "$sarif") \
  || incomplete "${1:-opengrep} exited 0 without a usable report"
[ "$rules" -gt 0 ] || incomplete "opengrep ran no rules"
problems=$(jq -r '[.runs[].invocations[]?.toolExecutionNotifications[]? | select(.level == "error")] | length' "$sarif") \
  || incomplete "${1:-opengrep} exited 0 without a usable report"
[ "$problems" -eq 0 ] || incomplete "opengrep reported $problems errors"
files=$(jq -er '.paths.scanned | length' "$json") || incomplete "${1:-opengrep} exited 0 without a list of scanned files"
[ "$files" -gt 0 ] || incomplete "opengrep scanned no files"

cp "$sarif" "$evidence/opengrep.sarif" || incomplete "cannot write to $evidence"
echo "SAST scan complete: $files files, $rules rules, $(jq '[.runs[].results[]] | length' "$sarif") results"
