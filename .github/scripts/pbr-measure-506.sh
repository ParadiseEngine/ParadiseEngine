#!/usr/bin/env bash
# TEMPORARY (#506): what each feature costs on this runner's GPU, for the items and audit candidates that
# need a GPU to decide on. One build (the step A branch); each feature run is paired with the plain scene
# in ABBA order (plain, feature, feature, plain), twice, after a warm-up run. Results go to results/.
set -uo pipefail

base=origin/pikibun/pbr-renderer-performance-address-506-a4714b595215
mkdir -p results w

{
  echo "## Host"
  sw_vers || true
  sysctl -n machdep.cpu.brand_string || true
  sysctl -n hw.ncpu hw.memsize || true
  dotnet --version
} 2>&1 | tee results/host.txt

git worktree add --detach w/base "$base" >/dev/null 2>&1 || exit 1
dotnet build w/base/src/Rendering/Paradise.Rendering.Pbr.Benchmarks -c Release -f net11.0 -p:ParadiseProfiling=true -v q -nologo \
  > results/build-base.log 2>&1 || { tail -50 results/build-base.log; exit 1; }

seq=0
bench() {
  local tag=$1; shift
  seq=$((seq + 1))
  local file
  file=$(printf 'results/%03d-%s.md' "$seq" "$tag")
  echo "== run $seq $tag: $*"
  dotnet w/base/src/Rendering/Paradise.Rendering.Pbr.Benchmarks/bin/Release/net11.0/Paradise.Rendering.Pbr.Benchmarks.dll "$@" > "$file" 2>&1
  echo "exit $?" >> "$file"
  cat "$file"
}

# abba <name> <reference args as one string> -- <feature args...>: the reference and the feature, ABBA, twice.
abba() {
  local name=$1 ref=$2; shift 2
  local -a refargs
  read -r -a refargs <<< "$ref"
  for round in 1 2; do
    bench "$name-ref" "${refargs[@]}"
    bench "$name-on" "$@"
    bench "$name-on" "$@"
    bench "$name-ref" "${refargs[@]}"
  done
}

c="--instances 12500 --frames 60 --warmup 30 --only CPU --passes true"
read -r -a common <<< "$c"

bench warmup "${common[@]}" --frames 300

# Item 5: what SSAO costs.
abba ssao "$c" "${common[@]}" --with ssao
# Item 6: GI tracing the whole volume each frame against 256 probes a frame, and GI off.
abba gi0 "$c" "${common[@]}" --with gi --gi-probes-per-frame 0
abba gi256 "$c --with gi --gi-probes-per-frame 0" "${common[@]}" --with gi --gi-probes-per-frame 256
# Audit: SSR, ray-traced AO, fog.
abba ssr "$c" "${common[@]}" --with ssr
abba rtao "$c" "${common[@]}" --with rtao
abba fog "$c" "${common[@]}" --with fog
# Audit: the post chain (TAA and bloom) at 720p and at 4K.
abba post720 "$c" "${common[@]}" --with taa,bloom
abba post4k "$c --size 3840x2160" "${common[@]}" --with taa,bloom --size 3840x2160
exit 0
