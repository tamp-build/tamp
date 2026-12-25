#!/usr/bin/env bash
#
# Tests for merge-coverage.sh. Offline: reportgenerator is replaced by a stub that notes its arguments. ci.yml runs this on
# Linux.
#
#   bash .github/scripts/merge-coverage.tests.sh
#
# tamp#373

set -uo pipefail

script="$(cd "$(dirname "$0")" && pwd)/merge-coverage.sh"
tmp=$(mktemp -d)
failures=0

mkdir -p "$tmp/bin" "$tmp/tamp/src/Tamp.Cli"
printf '#!/usr/bin/env bash\nprintf "%%s\\n" "$@" > "$ARGUMENTS"\nexit "${RG_EXIT:-0}"\n' > "$tmp/bin/reportgenerator"
chmod +x "$tmp/bin/reportgenerator"
touch "$tmp/tamp/src/Tamp.Cli/Program.cs"

# leg <case> <os> <path>: the coverage of one OS leg, with that source file.
leg() {
  mkdir -p "$tmp/$1/$2/guid"
  printf '<Files>\n  <File uid="1" fullPath="%s" />\n</Files>\n' "$3" > "$tmp/$1/$2/guid/coverage.opencover.xml"
}

# merge <case>: runs the script. Leaves stdout, the arguments of reportgenerator and the exit code.
merge() {
  got=0
  PATH="$tmp/bin:$PATH" ARGUMENTS="$tmp/$1/arguments" GITHUB_REPOSITORY=tamp-build/tamp GITHUB_WORKSPACE="$tmp/tamp" \
    bash "$script" "$tmp/$1" "$tmp/$1/out" "Cobertura;TextSummary" > "$tmp/$1/stdout" 2>&1 || got=$?
}

# paths <case>: the different source paths after the merge.
paths() { grep -rhoE 'fullPath="[^"]*"' "$tmp/$1" --include=coverage.opencover.xml | sort -u; }

# is <name> <expected> <actual>
is() {
  if [ "$2" = "$3" ]; then echo "ok    $1"; else printf 'FAIL  %s\n  expected: %s\n  actual:   %s\n' "$1" "$2" "$3"; failures=$((failures + 1)); fi
}

leg all ubuntu '/home/runner/work/tamp/tamp/src/Tamp.Cli/Program.cs'
leg all windows 'D:\a\tamp\tamp\src\Tamp.Cli\Program.cs'
leg all macos '/Users/runner/work/tamp/tamp/src/Tamp.Cli/Program.cs'
merge all
is "one file on three systems is one file" "fullPath=\"$tmp/tamp/src/Tamp.Cli/Program.cs\"" "$(paths all)"
is "nothing to warn about" "" "$(cat "$tmp/all/stdout")"
is "the arguments of reportgenerator" "-reports:$tmp/all/**/coverage.opencover.xml
-targetdir:$tmp/all/out
-reporttypes:Cobertura;TextSummary" "$(cat "$tmp/all/arguments")"

leg elsewhere ubuntu '/home/runner/work/tamp/tamp/src/Tamp.Cli/Program.cs'
leg elsewhere windows 'E:\other\src\Tamp.Cli\Program.cs'
merge elsewhere
is "a path from elsewhere does not fail the merge" 0 "$got"
is "a path from elsewhere is said" 1 "$(grep -c '^::warning::Coverage names 1 source file' "$tmp/elsewhere/stdout")"
is "a path from elsewhere is named" 1 "$(grep -cxF 'E:/other/src/Tamp.Cli/Program.cs' "$tmp/elsewhere/stdout")"

leg fails ubuntu '/home/runner/work/tamp/tamp/src/Tamp.Cli/Program.cs'
RG_EXIT=3 merge fails
is "a failed merge fails" 3 "$got"

if [ "$failures" -gt 0 ]; then echo "$failures failed (files in $tmp)"; exit 1; fi
