#!/usr/bin/env bash
#
# Tests for sast-scan.sh. Offline: opengrep is replaced by a stub that reproduces what 1.30.0 was measured to
# do (exit code, SARIF, JSON) in each situation, and curl by one that serves a made-up release. ci.yml runs
# this on Linux.
#
#   bash .github/scripts/sast-scan.tests.sh
#
# With OPENGREP_REAL=<path to an opengrep binary> the main outcomes are also checked against the real tool.
# That downloads the rules, so it needs network.
#
# tamp#291

set -uo pipefail

script="$(cd "$(dirname "$0")" && pwd)/sast-scan.sh"
tmp=$(mktemp -d)
failures=0

# check <name> <expected exit> [command...]: runs the script with the caller's OPENGREP_* and PATH. A completed
# scan must leave a non-empty opengrep.sarif, and an incomplete one must leave none and say so.
check() {
  local name=$1 want=$2
  shift 2
  local dir="$tmp/$name" got=0 problems=""
  mkdir -p "$dir"
  RUNNER_TEMP="$dir" bash "$script" "$dir/evidence" "$@" > "$dir/stdout" 2> "$dir/stderr" || got=$?
  [ "$got" -eq "$want" ] || problems="exit $got, expected $want"
  if [ "$want" -eq 0 ]; then
    [ -s "$dir/evidence/opengrep.sarif" ] || problems="$problems; no opengrep.sarif"
  else
    [ ! -e "$dir/evidence/opengrep.sarif" ] || problems="$problems; an incomplete scan left an opengrep.sarif"
    grep -q '^::error::SAST scan did not complete' "$dir/stdout" || problems="$problems; no error annotation"
  fi
  if [ -z "$problems" ]; then echo "ok    $name"; else echo "FAIL  $name: $problems"; failures=$((failures + 1)); fi
}

# stub <name> <body>: prints the path of a fake opengrep. The body writes to "$sarif" and "$json", the
# --output and --json-output arguments.
stub() {
  cat > "$tmp/$1.stub" <<EOF
#!/usr/bin/env bash
while [ \$# -gt 0 ]; do
  case "\$1" in --output) sarif=\$2;; --json-output=*) json=\${1#*=};; esac
  shift
done
$2
EOF
  chmod +x "$tmp/$1.stub"
  echo "$tmp/$1.stub"
}

sarif() {   # sarif <results json> <rules json> <notifications json>
  echo "echo '{\"version\":\"2.1.0\",\"runs\":[{\"invocations\":[{\"executionSuccessful\":true,\"toolExecutionNotifications\":$3}],\"results\":$1,\"tool\":{\"driver\":{\"name\":\"Opengrep OSS\",\"semanticVersion\":\"1.30.0\",\"rules\":$2}}}]}' > \"\$sarif\""
}
json() {   # json <scanned files json>
  echo "echo '{\"version\":\"1.30.0\",\"results\":[],\"errors\":[],\"paths\":{\"scanned\":$1}}' > \"\$json\""
}
rules='[{"id":"r"}]'
warning='[{"descriptor":{"id":"Syntax error"},"level":"warning","message":{"text":"Syntax error at line a.sh:1"}}]'
error='[{"descriptor":{"id":"SemgrepError"},"level":"error","message":{"text":"Invalid scanning root: ./nope"}}]'
scanned=$(json '["a.py"]')

clean=$(stub clean "$(sarif '[]' "$rules" '[]'); $scanned")
OPENGREP_BIN="$clean" check clean 0
OPENGREP_BIN="$(stub findings "$(sarif '[{"ruleId":"r"}]' "$rules" '[]'); $scanned")" check findings-do-not-fail 0
# A file it cannot parse completely is a warning, and exit 0. This repository has some.
OPENGREP_BIN="$(stub warnings "$(sarif '[]' "$rules" "$warning"); $scanned")" check warnings-do-not-fail 0
# The false clean: 0 results and executionSuccessful true, and only the exit code says that it failed.
OPENGREP_BIN="$(stub bad-config "$(sarif '[]' '[]' "$error"); $(json '[]'); exit 7")" check bad-rule-file 3
OPENGREP_BIN="$(stub missing-path "$(sarif '[]' '[]' "$error"); $(json '[]'); exit 2")" check missing-path 3
OPENGREP_BIN="$(stub clean-but-failed "$(sarif '[]' "$rules" '[]'); $scanned; exit 2")" check clean-report-but-failed 3
OPENGREP_BIN="$(stub no-network 'echo "Max retries exceeded with url: /c/auto" >&2; exit 2')" check rules-not-downloadable 3
OPENGREP_BIN="$(stub no-files "$(sarif '[]' "$rules" '[]'); $(json '[]')")" check no-files-scanned 3
OPENGREP_BIN="$(stub no-rules "$(sarif '[]' '[]' '[]'); $scanned")" check no-rules-ran 3
OPENGREP_BIN="$(stub error-exit-zero "$(sarif '[]' "$rules" "$error"); $scanned")" check error-reported 3
OPENGREP_BIN="$(stub no-report 'true')" check no-report 3
OPENGREP_BIN="$(stub empty-report ': > "$sarif"; : > "$json"')" check empty-report 3
OPENGREP_BIN="$(stub cut-short "echo '{\"runs\":[' > \"\$sarif\"; $scanned")" check report-cut-short 3
OPENGREP_BIN="$(stub no-runs "echo '{\"runs\":[]}' > \"\$sarif\"; $scanned")" check report-without-runs 3
OPENGREP_BIN="$(stub no-file-list "$(sarif '[]' "$rules" '[]')")" check no-file-list 3
OPENGREP_BIN="$tmp/no-such-binary" check missing-binary 3

# The scan run by a command, as the nightly does through its EvidenceSast target. This one behaves like the
# target: it finds opengrep on PATH, and writes to EVIDENCE_DIR.
target="$tmp/target.sh"
cat > "$target" <<'EOF'
#!/usr/bin/env bash
opengrep scan --output "$EVIDENCE_DIR/opengrep.sarif" "--json-output=$EVIDENCE_DIR/opengrep.json" || exit 1
EOF
OPENGREP_BIN="$clean" check command 0 bash "$target"
OPENGREP_BIN="$tmp/bad-config.stub" check command-bad-rule-file 3 bash "$target"
OPENGREP_BIN="$clean" check command-does-nothing 3 true

# The download, from a made-up release served by a fake curl.
release="$tmp/release"
mkdir -p "$release/v9.9.9" "$tmp/bin"
cp "$clean" "$release/v9.9.9/opengrep_manylinux_x86"
cat > "$tmp/bin/curl" <<EOF
#!/usr/bin/env bash
while [ \$# -gt 1 ]; do if [ "\$1" = -o ]; then out=\$2; shift; fi; shift; done
[ -e "\$RELEASE/\${1##*/download/}" ] || { echo "curl: (22) The requested URL returned error: 404" >&2; exit 22; }
cp "\$RELEASE/\${1##*/download/}" "\$out"
EOF
chmod +x "$tmp/bin/curl"
hash=$(sha256sum "$clean" | cut -d ' ' -f 1)

unset OPENGREP_BIN
export RELEASE="$release"
PATH="$tmp/bin:$PATH" OPENGREP_VERSION=9.9.9 OPENGREP_SHA256=$hash check download 0
PATH="$tmp/bin:$PATH" OPENGREP_VERSION=9.9.9 OPENGREP_SHA256=$hash check command-download 0 bash "$target"
PATH="$tmp/bin:$PATH" OPENGREP_VERSION=0.0.0 OPENGREP_SHA256=$hash check download-not-found 3
PATH="$tmp/bin:$PATH" OPENGREP_VERSION=9.9.9 OPENGREP_SHA256=$(printf '0%.0s' {1..64}) check download-wrong-checksum 3
PATH="$tmp/bin:$PATH" OPENGREP_VERSION=9.9.9 OPENGREP_SHA256='' check no-checksum 3
OPENGREP_VERSION='' OPENGREP_SHA256=$hash check no-version 3

if grep -q 'Max retries exceeded' "$tmp/rules-not-downloadable/stderr"; then
  echo "ok    opengrep's stderr reaches the log"
else
  echo "FAIL  opengrep's stderr reaches the log"; failures=$((failures + 1))
fi

if [ -n "${OPENGREP_REAL:-}" ]; then
  export OPENGREP_BIN="$OPENGREP_REAL"
  mkdir "$tmp/tree" "$tmp/tree-empty"
  printf 'import subprocess, sys\nsubprocess.call(sys.argv[1], shell=True)\neval(input())\n' > "$tmp/tree/a.py"
  cd "$tmp/tree" || exit 1
  check real-findings 0
  # The arguments the script does not use, to have the real tool fail and still write its report.
  real() { check "$1" 3 bash -c 'opengrep scan --sarif --output "$EVIDENCE_DIR/opengrep.sarif" "--json-output=$EVIDENCE_DIR/opengrep.json" "$@"' "$@"; }
  echo 'rules: [ {id: x' > "$tmp/broken.yml"
  real real-broken-rule-file --config "$tmp/broken.yml" .
  real real-missing-rule-file --config "$tmp/does-not-exist.yml" .
  real real-missing-path --config auto ./does-not-exist
  for name in real-broken-rule-file real-missing-rule-file real-missing-path; do
    if jq -e '.runs[0] | (.results | length) == 0 and .invocations[0].executionSuccessful' "$tmp/$name"/sast-scan.*/evidence/opengrep.sarif > /dev/null; then
      echo "ok    $name: opengrep itself wrote a clean-looking report"
    else
      echo "FAIL  $name: no clean-looking report, so this does not test the false clean"; failures=$((failures + 1))
    fi
  done
  HTTPS_PROXY=http://127.0.0.1:9 check real-rules-not-downloadable 3
  cd "$tmp/tree-empty" || exit 1
  check real-no-files 3
  if [ "$(jq '.runs[0].results | length' "$tmp/real-findings/evidence/opengrep.sarif")" -gt 0 ]; then
    echo "ok    the real scan reports the planted code"
  else
    echo "FAIL  the real scan found nothing"; failures=$((failures + 1))
  fi
fi

echo "$failures failed (scratch: $tmp)"
[ "$failures" -eq 0 ]
