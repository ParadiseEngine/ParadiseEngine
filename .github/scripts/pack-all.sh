#!/usr/bin/env bash
# Packs every packable project at one version into one directory, and checks what a release
# relies on: every package has a README row, every packable project produced a package, the
# source generators ship inside their runtime packages, and meshoptimizer ships only in the tooling.
#
# Usage: pack-all.sh <version> <output-directory>   (CONFIGURATION defaults to Release)
set -euo pipefail

version="$1"
output="$2"
configuration="${CONFIGURATION:-Release}"

mkdir -p "$output"
output=$(cd "$output" && pwd)
solution=ParadiseEngine.pack.slnx
queries=$(mktemp)
trap 'rm -f "$solution" "$queries"' EXIT

# Every project MSBuild reports as packable, so a new library cannot be forgotten. Tests,
# benchmarks, samples and generators opt out with IsPackable=false. Source generators ship
# inside Paradise.BT, Paradise.ECS and Paradise.Authoring (analyzers/dotnet/cs); Paradise.Cli
# packs as a dotnet tool (PackAsTool). Each query starts its own MSBuild, so they run in parallel.
query() {
  dotnet msbuild "$1" -getProperty:IsPackable -getProperty:PackageId \
    | jq -r --arg project "$1" 'select(.Properties.IsPackable == "true") | "\($project)\t\(.Properties.PackageId)"'
}
export -f query
git ls-files 'src/*.csproj' | xargs -P "$(nproc)" -I{} bash -c 'query "$1"' _ {} | sort > "$queries"
projects=()
ids=()
while IFS=$'\t' read -r project id; do
  projects+=("$project")
  ids+=("$id")
done < "$queries"
echo "Packing ${#projects[@]} projects: ${ids[*]}"

# A package nobody can find is a package nobody uses: each one needs a README row.
missing=0
for id in "${ids[@]}"; do
  if ! grep -qF "[$id](" README.md; then
    echo "::error::$id is packable but has no row in README.md"
    missing=1
  fi
done
[[ $missing -eq 0 ]] || exit 1

# One pack of a solution holding these projects: MSBuild restores once and builds the shared
# dependencies once, in parallel, where a pack per project re-checked them 45 times over. The
# solution also takes in what they reference (sln add's default): a project outside it would build
# in its default Debug configuration, and the generators ship from bin/Release. Pack skips those
# that are not packable. PackageOutputPath, not -o, which a solution build does not take.
dotnet new sln --format slnx --name "${solution%.slnx}" --force
dotnet sln "$solution" add --in-root "${projects[@]}"
dotnet pack "$solution" \
  -c "$configuration" \
  -p:PackageOutputPath="$output/" \
  -p:ContinuousIntegrationBuild=true \
  -p:Version="$version"

count=$(ls "$output"/*.nupkg | wc -l)
if [[ "$count" -ne "${#projects[@]}" ]]; then
  echo "::error::Expected ${#projects[@]} packages, found $count"
  exit 1
fi

# The generators must travel inside their runtime packages, or consumers silently get no codegen.
for pair in Paradise.ECS:Paradise.ECS.Generators Paradise.BT:Paradise.BT.Generators Paradise.Authoring:Paradise.Authoring.Generators; do
  package="$output/${pair%%:*}.$version.nupkg"
  if ! unzip -l "$package" | grep -q "analyzers/dotnet/cs/${pair##*:}.dll"; then
    echo "::error::${pair%%:*} does not ship ${pair##*:}"
    exit 1
  fi
done

# The cooker's native library must reach every host that builds assets, both as a package reference and in the
# dotnet tool, and no other package: a game that ships the rest ships none of it.
for package in "$output"/*."$version".nupkg; do
  id=$(basename "$package" ".$version.nupkg")
  shipped=$(unzip -Z1 "$package" | { grep -oE 'runtimes/[^/]+/native/[^/]*meshoptimizer[.][a-z]+$' || true; } | sort -u | wc -l)
  expected=0
  case "$id" in
    Paradise.Assets.Pipeline | Paradise.Cli) expected=$(git ls-files 'third_party/meshoptimizer/*/*meshoptimizer.*' | wc -l) ;;
  esac
  if [[ "$shipped" -ne "$expected" ]]; then
    echo "::error::$id ships $shipped meshoptimizer libraries, not $expected"
    exit 1
  fi
done
