#!/usr/bin/env bash
#
# Merge the coverage of all OS legs into one report, with each source file in it once.
#
#   merge-coverage.sh <directory with the coverage.opencover.xml files> <output directory> <report types>
#
# Every leg reports its files where its own checkout was: D:\a\tamp\tamp\src\..., /home/runner/work/tamp/tamp/src/...
# ReportGenerator takes those for different files. Then every line counts once per OS, and code that runs on one OS only
# is half covered. So the paths are first made those of this checkout. Coverlet cannot do it: its deterministic report
# (/_/src/...) is not supported for opencover.
#
# The opencover files are changed in place. Needs reportgenerator on the PATH, and GITHUB_REPOSITORY and GITHUB_WORKSPACE.
#
# tamp#373

set -euo pipefail

in=$1 out=$2 types=$3
export REPO=${GITHUB_REPOSITORY#*/} ROOT=${GITHUB_WORKSPACE%/}

# A runner checks out to <work>/<repository>/<repository>.
find "$in" -name coverage.opencover.xml -exec perl -pi -e '
  s{\bfullPath="([^"]*)"}{ my $p = $1; $p =~ tr{\\}{/}; $p =~ s{^.*?/\Q$ENV{REPO}\E/\Q$ENV{REPO}\E/}{$ENV{ROOT}/}; "fullPath=\"$p\"" }ge
' {} +

# Say so when that did not work for a file: the totals are wrong then, and nothing else shows it.
unknown=$(find "$in" -name coverage.opencover.xml -exec perl -ne '
  while (/\bfullPath="([^"]*)"/g) { print "$1\n" unless -f $1 }
' {} + | sort -u)
if [ -n "$unknown" ]; then
  echo "::warning::Coverage names $(wc -l <<<"$unknown") source file(s) that are not in this checkout. They may be counted once per OS."
  head -20 <<<"$unknown"
fi

reportgenerator "-reports:$in/**/coverage.opencover.xml" "-targetdir:$out" "-reporttypes:$types"
