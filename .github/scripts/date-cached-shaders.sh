#!/usr/bin/env bash
# Makes the build take the compiled shaders actions/cache restored as up to date. Run it after dotnet restore.
#
# CompileSlangShaders compares times, and a checkout and a restore write its inputs anew: every cached output would look
# older than they are. The cache's key is the content of those inputs, so what it holds is what they compile to. All the
# files get one time, since some of them (inputs.cache, the surface wrappers) are inputs of the others.
set -euo pipefail

stamp=$(mktemp)
find src/Rendering -path '*/obj/Debug/*' \( -path '*/shaders/*' -o -path '*/surface/*' \) -type f -exec touch -r "$stamp" {} +
rm "$stamp"
