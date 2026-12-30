#!/usr/bin/env bash
# Rebuilds libktx (KTX-Software 4.4.2, the release the vendored osx-arm64 dylib and Ktx2.NET's
# struct layouts match) as a static wasm32 archive for browser apps, in one of two variants:
#
#   legacy    browser-wasm/ktx.a              Emscripten 3.1.56, legacy exception instructions:
#             NativeAOT-LLVM apps, and net10.0 apps on the wasm-tools-net10 workload
#   standard  browser-wasm-standard-eh/ktx.a  Emscripten 6.0.2, standard exception instructions:
#             net11.0 apps on the wasm-tools workload
#
# An archive must use the exception instructions of the app that links it: a module that holds both
# kinds links without a warning, and then no browser compiles it. Emscripten's own default is still
# legacy; .NET 11's targets pass WASM_LEGACY_EXCEPTIONS=0. So each variant is compiled by the
# workload's own emscripten pack, with the flags its targets link with, rather than by a separate
# emsdk. buildTransitive/Paradise.Assets.Textures.targets chooses between them. There is no
# -pthread because both target single-threaded browser-wasm (atomics require shared memory).
#
# Named ktx.a, not libktx.a: the browser-wasm pinvoke table is keyed by the native file's name,
# which must equal the [DllImport("ktx")] module name Ktx2.NET uses.
#
# Usage: third_party/ktx/build-browser-wasm.sh legacy|standard [output-file]
# Needs git, cmake, ninja and the workload named above, in $DOTNET_ROOT or the dotnet on PATH.
# The same pack gives the same bytes; name an output file to compare with the committed archive.
set -euo pipefail

KTX_TAG=v4.4.2
variant=${1:-}
# Each must name the emscripten its workload links with (the workload's manifest names exactly one
# Microsoft.NET.Runtime.Emscripten.<version> pack); bump it with the workload.
case "$variant" in
    legacy)
        emscripten=3.1.56 workload=wasm-tools-net10 directory=browser-wasm
        flags="-fwasm-exceptions" ;;
    standard)
        emscripten=6.0.2 workload=wasm-tools directory=browser-wasm-standard-eh
        flags="-fwasm-exceptions -sWASM_LEGACY_EXCEPTIONS=0" ;;
    *)
        echo "usage: $0 legacy|standard [output-file]" >&2
        exit 2 ;;
esac
EMSCRIPTEN_PACK_PREFIX=Microsoft.NET.Runtime.Emscripten.$emscripten

repo_root=$(cd "$(dirname "$0")/../.." && pwd)
output=${2:-"$repo_root/third_party/ktx/$directory/ktx.a"}
mkdir -p "$(dirname "$output")"
output="$(cd "$(dirname "$output")" && pwd)/$(basename "$output")"

dotnet_root=${DOTNET_ROOT:-$(dirname "$(readlink -f "$(command -v dotnet)")")}
host_rid=$(uname -s | tr '[:upper:]' '[:lower:]' | sed 's/darwin/osx/')-$(uname -m | sed 's/x86_64/x64/;s/aarch64/arm64/')
pack() {
    local dir
    dir=$(ls -d "$dotnet_root/packs/$EMSCRIPTEN_PACK_PREFIX.$1.$host_rid"/*/ 2>/dev/null | sort -V | tail -1)
    [[ -n "$dir" ]] || { echo "error: $EMSCRIPTEN_PACK_PREFIX.$1.$host_rid not found; run 'dotnet workload install $workload'" >&2; exit 1; }
    echo "${dir%/}/tools"
}
sdk=$(pack Sdk)
export DOTNET_EMSCRIPTEN_LLVM_ROOT="$sdk/bin"
export DOTNET_EMSCRIPTEN_BINARYEN_ROOT="$sdk"
export DOTNET_EMSCRIPTEN_NODE_JS="$(pack Node)/bin/node"
export EM_CACHE="$(pack Cache)/emscripten/cache"
export EM_FROZEN_CACHE=1
export PATH="$sdk/emscripten:$sdk/bin:$(pack Python)/bin:$PATH"

work=$(mktemp -d "${TMPDIR:-/tmp}/ktx-wasm.XXXXXX")
trap 'rm -rf "$work"' EXIT

git clone --quiet --depth 1 --branch "$KTX_TAG" https://github.com/KhronosGroup/KTX-Software.git "$work/src"

emcmake cmake -S "$work/src" -B "$work/build" -G Ninja \
    -DCMAKE_BUILD_TYPE=Release \
    -DCMAKE_C_FLAGS="$flags" \
    -DCMAKE_CXX_FLAGS="$flags" \
    -DBUILD_SHARED_LIBS=OFF \
    -DKTX_FEATURE_TESTS=OFF \
    -DKTX_FEATURE_TOOLS=OFF \
    -DKTX_FEATURE_DOC=OFF \
    -DKTX_FEATURE_GL_UPLOAD=OFF \
    -DKTX_FEATURE_ETC_UNPACK=OFF \
    -DBASISU_SUPPORT_SSE=OFF
cmake --build "$work/build" --target ktx

# libktx's writer entry points (bound by Ktx2.NET) link against the ASTC encoder archive; fold
# both into the single archive the relink references. An MRI script rather than extract-and-add
# keeps members whose basenames collide. The linker still pulls only the objects the pinvoke
# table reaches.
rm -f "$output"
{
    echo "create $output"
    for archive in "$work/build/libktx.a" $(find "$work/build" -name 'libastcenc*.a'); do
        echo "addlib $archive"
    done
    echo "save"
    echo "end"
} | llvm-ar -M
llvm-ranlib "$output"
echo "wrote $output ($(wc -c <"$output") bytes)"
