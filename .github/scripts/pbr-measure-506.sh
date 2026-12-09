#!/usr/bin/env bash
# TEMPORARY (#506): builds the benchmark at the step A branch and at step A merged with each item's
# branch, then runs before and after interleaved on this runner's GPU. Results go to results/.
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

bench() {
  local name=$1 tag=$2; shift 2
  echo "== run $tag on $name: $*"
  dotnet "w/$name/src/Rendering/Paradise.Rendering.Pbr.Benchmarks/bin/Release/net11.0/Paradise.Rendering.Pbr.Benchmarks.dll" "$@" \
    > "results/$tag-$name.md" 2>&1
  echo "exit $?" >> "results/$tag-$name.md"
  cat "results/$tag-$name.md"
}

# before then after, twice
pair() {
  local item=$1 tag=$2; shift 2
  for round in 1 2; do
    bench base "$tag-r$round" "$@"
    bench "$item" "$tag-r$round" "$@"
  done
}

build base || exit 1
build item1 pikibun/pbr-506-item1
build item2 pikibun/pbr-506-item2
build item8 pikibun/pbr-506-item8
build item4 pikibun/pbr-506-item4
build item9 pikibun/pbr-506-item9
build item7 pikibun/pbr-506-item7
build validate pikibun/pbr-506-validate-geometry

common=(--instances 12500 --frames 60 --warmup 30 --only "CPU path" --passes true --repeat 2)

# Step B: PackAndRegroup with and without occlusion (the "CPU path, occlusion" row), on the base build.
for round in 1 2; do
  bench base "stepB-plain-r$round" "${common[@]}"
  bench base "stepB-regroup-r$round" "${common[@]}" --with regroup
done

pair item1 item1-offscreen "${common[@]}" --point-lights 4 --off-screen-lights 48
pair item1 item1-inrange "${common[@]}" --point-lights 48
pair item2 item2-shadows "${common[@]}" --with soft-shadows,contact-shadows --point-lights 16 --shadowed-lights 4
pair item8 item8-noprime "${common[@]}" --depth-priming false
pair item8 item8-prime "${common[@]}"
pair item1 item1-all "${common[@]}" --with all --point-lights 16 --shadowed-lights 2
pair item4 item4-points "${common[@]}" --point-lights 4 --shadowed-lights 4
pair item9 item9-plain "${common[@]}"
pair validate validate-plain "${common[@]}"
pair item7 item7-moving --instances 50000 --frames 60 --warmup 30 --only "GPU-driven, multi-draw" --moving 1000 --passes true --repeat 2
exit 0
