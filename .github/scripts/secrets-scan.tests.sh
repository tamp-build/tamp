#!/usr/bin/env bash
#
# Tests for secrets-scan.sh. Offline: trufflehog is replaced by a stub that reproduces what 3.97.9 was
# measured to do (exit code, stdout, stderr) in each situation. ci.yml runs this on Linux.
#
#   bash .github/scripts/secrets-scan.tests.sh
#
# With TRUFFLEHOG_REAL=<path to a trufflehog binary> the same outcomes are also checked against the real
# tool, on a clean tree, a tree with a random key, and a path that does not exist.
#
# tamp#270

set -uo pipefail

script="$(cd "$(dirname "$0")" && pwd)/secrets-scan.sh"
tmp=$(mktemp -d)
failures=0

finished() {   # finished <chunks> <verified>
  echo "echo '{\"level\":\"info-0\",\"msg\":\"finished scanning\",\"chunks\":$1,\"bytes\":9,\"verified_secrets\":$2,\"unverified_secrets\":0}' >&2"
}

# check <name> <expected exit> <expected scan output> <evidence expected: yes|no> <binary> [scan root]
check() {
  local name=$1 want=$2 scan=$3 evidence=$4 binary=$5 root=${6:-.}
  local dir="$tmp/$name" got=0 problems=""
  mkdir -p "$dir"
  GITHUB_OUTPUT="$dir/github-output" RUNNER_TEMP="$dir" TRUFFLEHOG_BIN="$binary" \
    bash "$script" "$dir/evidence" "$root" > "$dir/stdout" 2> "$dir/stderr" || got=$?
  [ "$got" -eq "$want" ] || problems="exit $got, expected $want"
  [ "$(tail -n 1 "$dir/github-output")" = "scan=$scan" ] || problems="$problems; wrong scan output"
  local file has
  for file in trufflehog.json trufflehog.scan.json; do
    has=no
    if [ -e "$dir/evidence/$file" ]; then has=yes; fi
    [ "$has" = "$evidence" ] || problems="$problems; $file present: $has, expected $evidence"
  done
  if [ -z "$problems" ]; then echo "ok    $name"; else echo "FAIL  $name: $problems"; failures=$((failures + 1)); fi
}

# stub <name> <body>: prints the path of a fake trufflehog
stub() {
  printf '#!/usr/bin/env bash\n%s\n' "$2" > "$tmp/$1.stub"
  chmod +x "$tmp/$1.stub"
  echo "$tmp/$1.stub"
}

check clean              0 complete   yes "$(stub clean "$(finished 5 0)")"
check unverified         0 complete   yes "$(stub unverified "echo '{\"Verified\":false}'; $(finished 5 0)")"
check verified           1 complete   yes "$(stub verified "echo '{\"Verified\":true}'; $(finished 5 1)")"
check verified-by-count  1 complete   yes "$(stub verified-by-count "echo '{\"verified\": true}'; $(finished 5 1)")"
check missing-binary     3 incomplete no  "$tmp/no-such-binary"
check bad-arguments      3 incomplete no  "$(stub bad-arguments "echo 'trufflehog: error: unknown long flag' >&2; exit 1")"
check crash-with-output  3 incomplete no  "$(stub crash-with-output "echo '{\"Verified\":false}'; echo panic >&2; exit 2")"
check stopped-exit-zero  3 incomplete no  "$(stub stopped-exit-zero "echo 'Received signal, shutting down.' >&2; exit 0")"
check scanned-nothing    3 incomplete no  "$(stub scanned-nothing "$(finished 0 0)")"

if grep -q 'unknown long flag' "$tmp/bad-arguments/stderr"; then
  echo "ok    stderr reaches the log"
else
  echo "FAIL  stderr reaches the log"; failures=$((failures + 1))
fi

if [ -n "${TRUFFLEHOG_REAL:-}" ]; then
  mkdir -p "$tmp/tree-clean" "$tmp/tree-planted"
  echo "nothing to see" > "$tmp/tree-clean/a.txt"
  # Random on every run: nobody's key, and no key-shaped literal is committed.
  random() { head -c 4000 /dev/urandom | tr -dc "$1" | head -c "$2"; }
  secret=$(random 'A-Za-z0-9' 40)
  printf 'aws_access_key_id = AKIA%s\naws_secret_access_key = %s\n' "$(random 'A-Z2-7' 16)" "$secret" \
    > "$tmp/tree-planted/creds.txt"
  check real-clean        0 complete   yes "$TRUFFLEHOG_REAL" "$tmp/tree-clean"
  check real-planted      0 complete   yes "$TRUFFLEHOG_REAL" "$tmp/tree-planted"
  check real-missing-path 3 incomplete no  "$TRUFFLEHOG_REAL" "$tmp/does-not-exist"
  if [ -s "$tmp/real-planted/evidence/trufflehog.json" ] && [ ! -s "$tmp/real-clean/evidence/trufflehog.json" ]; then
    echo "ok    the random key is in the results, and a clean scan's results are empty"
  else
    echo "FAIL  real results"; failures=$((failures + 1))
  fi
  if grep -qF "$secret" "$tmp/real-planted/stdout" "$tmp/real-planted/stderr"; then
    echo "FAIL  the random key was printed to the log"; failures=$((failures + 1))
  else
    echo "ok    the random key is not printed to the log"
  fi
fi

echo "$failures failed (scratch: $tmp)"
[ "$failures" -eq 0 ]
