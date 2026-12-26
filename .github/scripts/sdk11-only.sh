#!/usr/bin/env bash
#
# What a user with only the .NET 11 SDK gets: `tamp init` and `tamp migrate nuke`, with the packages of this checkout.
# And a contributor: Tamp's own build (tamp#396).
#
#   sdk11-only.sh <work directory>
#
# Both write a net10.0 build project. Without <RollForward>Major</RollForward> it compiles on such a machine and does not
# start: "You must install or update .NET", exit 150 (tamp#240). The unit tests read the project; this runs it.
#
# The packages get a version that is not on nuget.org, and Tamp's packages are taken from this checkout only.
# Every check is made, whatever failed before it. Exit code 1 if any did. Needs a machine without .NET 10.
#
# tamp#332

set -uo pipefail

[ $# = 1 ] || { echo "usage: sdk11-only.sh <work directory>" >&2; exit 2; }
repo=$(cd "$(dirname "$0")/../.." && pwd)
mkdir -p "$1" || exit 1
work=$(cd "$1" && pwd)
[ -z "$(ls -A "$work")" ] || { echo "$work is not empty." >&2; exit 2; }

dotnet --list-sdks
dotnet --list-runtimes
if dotnet --list-runtimes | grep -q '^Microsoft\.NETCore\.App 10\.'; then
  echo "::error::.NET 10 is installed here, so this would prove nothing."
  exit 1
fi

export NUGET_PACKAGES=$work/packages DOTNET_CLI_HOME=$work/home
version=99.0.0-sdk11only
feed=$work/feed
failed=()

# check <what> <text the output must have> <command...>
check() {
  local what=$1 expected=$2 log="$work/logs/$((++n)).log" code
  shift 2
  echo "::group::$what: $*"
  "$@" > "$log" 2>&1; code=$?
  cat "$log"
  echo "::endgroup::"
  if [ $code = 0 ] && grep -qF -- "$expected" "$log"; then
    echo "ok    $what"
  else
    [ $code = 0 ] && echo "FAIL  $what: exit 0, but its output does not have: $expected" || echo "FAIL  $what: exit $code"
    echo "::error::$what (exit $code). See its group above."
    failed+=("$what")
  fi
}
n=0
mkdir -p "$work/logs" "$work/repos"

# ---- the packages

pack() { dotnet pack "$repo/$1" --configuration Release --output "$feed" "-p:Version=$version" --nologo -v quiet "${@:2}"; }
for project in Tamp.Core Tamp.NetCli.V10 Tamp.Cli Tamp.Migrate; do pack "src/$project/$project.csproj" || exit 1; done
pack src/Tamp.Cli/Tamp.Cli.csproj -p:CliFlavor=DotnetVerb || exit 1

cat > "$work/NuGet.config" <<XML
<configuration>
  <packageSources>
    <clear />
    <add key="checkout" value="$feed" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="checkout"><package pattern="Tamp.*" /><package pattern="dotnet-tamp" /></packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
XML

cd "$work/repos" || exit 1
dotnet tool install Tamp.Cli --version "$version" --tool-path "$work/tools" || exit 1
export PATH=$work/tools:$PATH

# ---- tamp init, each template

# A repository with one solution and a library for the .NET that is here.
library() {
  mkdir -p "$1/src/App" && git init -q "$1" && cd "$1" || return 1
  echo '<Solution><Project Path="src/App/App.csproj" /></Solution>' > App.slnx
  echo '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>' > src/App/App.csproj
  echo 'public class C { }' > src/App/C.cs
}

templates=$(tamp init --list-templates | awk '/^  [a-z]/ { print $1 }')
[ -n "$templates" ] || { echo "::error::tamp init --list-templates names no template."; failed+=("the list of templates"); }
for template in $templates; do
  library "$work/repos/init-$template" || exit 1
  target=Compile
  [ "$template" != minimal ] || target=Default
  check "init $template: scaffold" "build/Build.cs" tamp init --template "$template" --tamp-version "$version"
  check "init $template: --list" "$target" tamp --list
  check "init $template: $target" "$target" tamp "$target"
  check "init $template: ./tamp.sh $target" "$target" sh ./tamp.sh "$target"
done

# ---- tamp migrate nuke

library "$work/repos/migrated" || exit 1
mkdir -p build .nuke
echo '{ "Solution": "App.slnx" }' > .nuke/parameters.json
cat > build/_build.csproj <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <RootNamespace></RootNamespace>
    <NoWarn>CS0649;CS0169</NoWarn>
    <NukeRootDirectory>..</NukeRootDirectory>
    <NukeScriptDirectory>..</NukeScriptDirectory>
  </PropertyGroup>
  <ItemGroup><PackageReference Include="Nuke.Common" Version="9.0.4" /></ItemGroup>
</Project>
XML
cat > build/Build.cs <<'CS'
using Nuke.Common;
using Nuke.Common.ProjectModel;
using static Nuke.Common.Tools.DotNet.DotNetTasks;
using Nuke.Common.Tools.DotNet;

class Build : NukeBuild
{
    public static int Main() => Execute<Build>(x => x.Compile);

    [Solution] readonly Solution Solution;

    Target Compile => _ => _
        .Executes(() =>
        {
            DotNetBuild(s => s.SetProjectFile(Solution));
        });
}
CS
check "migrate: migrate and --verify" "compiles and starts" tamp migrate nuke --allow-dirty --verify
check "migrate: --list" "Compile" tamp --list
check "migrate: Compile" "Compile" tamp Compile

# ---- Tamp's own build

cd "$repo" || exit 1
check "Tamp's own build: --list" "Compile" dotnet run --project build/Build.csproj -- --list

echo
if [ ${#failed[@]} -gt 0 ]; then
  printf 'FAILED: %s\n' "${failed[@]}"
  exit 1
fi
echo "All $n checks passed with only the .NET 11 SDK."
