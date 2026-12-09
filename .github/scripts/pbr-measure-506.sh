#!/usr/bin/env bash
# TEMPORARY (#506): builds the benchmark at the step A branch and at step A merged with each item's
# branch, then runs before and after on this runner's GPU in ABBA order (before, after, after, before),
# twice, after a warm-up run, so a drift of the machine's speed over the job cancels out. Results go
# to results/.
set -uo pipefail

base=origin/pikibun/pbr-renderer-performance-address-506-a4714b595215
git config user.email "measure@invalid"
git config user.name "measure"
mkdir -p results w

{
  echo "## Host"
  sw_vers || true
  sysctl -n machdep.cpu.brand_string || true
  sysctl -n hw.ncpu hw.memsize || true
  system_profiler SPDisplaysDataType || true
  dotnet --version
} 2>&1 | tee results/host.txt

build() {
  local name=$1; shift
  git worktree add --detach "w/$name" "$base" >/dev/null 2>&1 || return 1
  for branch in "$@"; do
    git -C "w/$name" merge --no-edit "origin/$branch" >/dev/null || { echo "merge of $branch into $name failed"; return 1; }
  done
  echo "== build $name ($(git -C "w/$name" rev-parse --short HEAD))"
  dotnet build "w/$name/src/Rendering/Paradise.Rendering.Pbr.Benchmarks" -c Release -f net11.0 -p:ParadiseProfiling=true -v q -nologo \
    > "results/build-$name.log" 2>&1 || { echo "build $name failed"; tail -50 "results/build-$name.log"; return 1; }
}

seq=0
bench() {
  local name=$1 tag=$2; shift 2
  seq=$((seq + 1))
  local file
  file=$(printf 'results/%03d-%s-%s.md' "$seq" "$tag" "$name")
  echo "== run $seq $tag on $name: $*"
  dotnet "w/$name/src/Rendering/Paradise.Rendering.Pbr.Benchmarks/bin/Release/net11.0/Paradise.Rendering.Pbr.Benchmarks.dll" "$@" \
    > "$file" 2>&1
  echo "exit $?" >> "$file"
  cat "$file"
}

# ABBA twice: before, after, after, before, before, after, after, before.
abba() {
  local first=$1 second=$2 tag=$3; shift 3
  for round in 1 2; do
    bench "$first" "$tag" "$@"
    bench "$second" "$tag" "$@"
    bench "$second" "$tag" "$@"
    bench "$first" "$tag" "$@"
  done
}

build base || exit 1
build item1 pikibun/pbr-506-item1
build item2 pikibun/pbr-506-item2
build item8 pikibun/pbr-506-item8
build item7 pikibun/pbr-506-item7

common=(--instances 12500 --frames 60 --warmup 30 --only "CPU path" --passes true)

# Warm the machine up; this run is not used.
bench base warmup "${common[@]}" --frames 300

abba base item1 item1-offscreen "${common[@]}" --point-lights 4 --off-screen-lights 48
abba base item1 item1-inrange "${common[@]}" --point-lights 48
abba base item2 item2-shadows "${common[@]}" --with soft-shadows,contact-shadows --point-lights 16 --shadowed-lights 4
abba base item8 item8-noprime "${common[@]}" --depth-priming false
abba base item8 item8-prime "${common[@]}"

# Step B: the same build, with and without PackAndRegroup, ABBA.
for round in 1 2; do
  bench base stepB-plain "${common[@]}"
  bench base stepB-regroup "${common[@]}" --with regroup
  bench base stepB-regroup "${common[@]}" --with regroup
  bench base stepB-plain "${common[@]}"
done

abba base item7 item7-moving --instances 50000 --frames 60 --warmup 30 --only "GPU-driven" --moving 1000 --passes true
exit 0
