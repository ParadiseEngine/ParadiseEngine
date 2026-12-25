#!/usr/bin/env bash
# Runs the test suites in two phases and appends every summary to test-output.txt.
#
#   run-tests.sh cpu         every test project in the solution except the GPU ones, in parallel
#   run-tests.sh gpu         the GPU projects in the solution, one at a time, with bounded test parallelism
#   run-tests.sh build-gpu   builds just the GPU projects gpu runs, for a lane that runs nothing else
#
# SOLUTION names the solution to test (ParadiseEngine.slnx by default); pull requests pass one
# narrowed to the projects they affect (see select-tests.py). GPU_SKIP_PROJECTS names GPU projects
# (space-separated, by project name) a lane leaves to another. TEST_FRAMEWORK picks the framework the
# tests run on (net11.0 by default): every project also builds net10.0, which CI compiles but does
# not test. GPU_EXTRA_BACKENDS (space-separated PARADISE_RENDER_BACKEND values, such as vulkan) runs the
# suites that select their backend through TestBackend once more on each.
#
# The phases are separate because GPU tests on a software adapter (lavapipe, WARP) saturate every
# core: run beside the CPU suites they starved timing-sensitive concurrency tests and, on Linux,
# exhausted the runner.
set -euo pipefail

mode=${1:?usage: run-tests.sh cpu|gpu}
solution=${SOLUTION:-ParadiseEngine.slnx}
framework=${TEST_FRAMEWORK:-net11.0}
gpu_projects=(
  src/Rendering/Paradise.Rendering.WebGPU.Test/Paradise.Rendering.WebGPU.Test.csproj
  src/Rendering/Paradise.Rendering.Vulkan.Test/Paradise.Rendering.Vulkan.Test.csproj
  src/Rendering/Paradise.Rendering.Pbr.Test/Paradise.Rendering.Pbr.Test.csproj
  src/Rendering/Paradise.Rendering.Sdf.Test/Paradise.Rendering.Sdf.Test.csproj
  src/UI/Paradise.Ui.ImGui.Test/Paradise.Ui.ImGui.Test.csproj
  src/UI/Paradise.Ui.Noesis.Test/Paradise.Ui.Noesis.Test.csproj
)
# GPU suites whose renderer comes from TestBackend, so they can run on every backend.
backend_projects=(
  src/Rendering/Paradise.Rendering.Pbr.Test/Paradise.Rendering.Pbr.Test.csproj
  src/Rendering/Paradise.Rendering.Sdf.Test/Paradise.Rendering.Sdf.Test.csproj
)

projects_in() {
  grep -oE 'Path="[^"]+\.csproj"' "$1" | sed -E 's/^Path="(.*)"$/\1/' | tr '\\' '/' || true
}

in_solution() {
  projects_in "$solution" | grep -qxF "$1"
}

skipped_on_lane() {
  [[ " ${GPU_SKIP_PROJECTS:-} " == *" $(basename "$1" .csproj) "* ]]
}

case "$mode" in
  cpu)
    cp "$solution" ParadiseEngine.cpu.slnx
    present=()
    for project in "${gpu_projects[@]}"; do
      if in_solution "$project"; then present+=("$project"); fi
    done
    if ((${#present[@]})); then dotnet sln ParadiseEngine.cpu.slnx remove "${present[@]}"; fi
    tests=0
    while IFS= read -r project; do
      if grep -q '<IsTestProject>true</IsTestProject>' "$project"; then tests=$((tests + 1)); fi
    done < <(projects_in ParadiseEngine.cpu.slnx)
    if ((tests == 0)); then
      echo "No CPU test projects in $solution"
      exit 0
    fi
    dotnet test --solution ParadiseEngine.cpu.slnx --no-build --framework "$framework" --output normal 2>&1 | tee -a test-output.txt
    ;;
  build-gpu)
    present=()
    for project in "${gpu_projects[@]}"; do
      if in_solution "$project" && ! skipped_on_lane "$project"; then present+=("$project"); fi
    done
    if ((${#present[@]} == 0)); then
      echo "No GPU test projects in $solution"
      exit 0
    fi
    # One build of a solution holding them and what they reference, so MSBuild builds the shared
    # projects once and in parallel, and builds nothing the GPU suites do not need.
    dotnet new sln --format slnx --name ParadiseEngine.gpu --force
    dotnet sln ParadiseEngine.gpu.slnx add --in-root "${present[@]}"
    dotnet build ParadiseEngine.gpu.slnx -p:TreatWarningsAsErrors=true
    ;;
  gpu)
    status=0
    # What the suites measured on this lane's device, and the adapter each ran on (GpuRequirement), printed at
    # the end: a passing test's output is not shown.
    export PARADISE_GPU_REPORT="$PWD/gpu-report.txt"
    : > "$PARADISE_GPU_REPORT"
    for project in "${gpu_projects[@]}"; do
      name=$(basename "$project" .csproj)
      if ! in_solution "$project"; then
        echo "Skipping $name: not in $solution"
        continue
      fi
      if skipped_on_lane "$project"; then
        echo "Skipping $name on this lane (GPU_SKIP_PROJECTS)"
        continue
      fi
      dotnet test --project "$project" --no-build --framework "$framework" --output normal --maximum-parallel-tests "${GPU_TEST_PARALLELISM:-2}" 2>&1 \
        | tee -a test-output.txt || status=1
    done
    for backend in ${GPU_EXTRA_BACKENDS:-}; do
      for project in "${backend_projects[@]}"; do
        name=$(basename "$project" .csproj)
        if ! in_solution "$project" || skipped_on_lane "$project"; then continue; fi
        echo "Running $name on the $backend backend"
        PARADISE_RENDER_BACKEND="$backend" dotnet test --project "$project" --no-build --framework "$framework" --output normal \
          --maximum-parallel-tests "${GPU_TEST_PARALLELISM:-2}" 2>&1 | tee -a test-output.txt || status=1
      done
    done
    sort -u "$PARADISE_GPU_REPORT"
    exit $status
    ;;
  *)
    echo "unknown mode: $mode" >&2
    exit 2
    ;;
esac
