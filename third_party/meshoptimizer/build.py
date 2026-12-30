#!/usr/bin/env python3
"""Cross-compiles the meshoptimizer libraries of meshoptimizer.manifest.json, all from any one host.

    python3 -m venv .venv && .venv/bin/pip install ziglang==<the manifest's zig>
    .venv/bin/python third_party/meshoptimizer/build.py            rebuild them and record their checksums
    .venv/bin/python third_party/meshoptimizer/build.py --check    rebuild elsewhere and compare with the recorded ones

The same Zig gives the same bytes on every host; CI runs --check on Linux when this directory changes.
To upgrade, change version and commit (and zig, if wanted) in the manifest, rebuild, and run the pipeline's tests:
MeshOptimizerTests pins what the optimizer returns. Needs git, and network access to GitHub.
"""

import hashlib
import json
import os
import shutil
import subprocess
import sys
import tempfile

HERE = os.path.dirname(os.path.abspath(__file__))
MANIFEST = os.path.join(HERE, "meshoptimizer.manifest.json")
REPOSITORY = "https://github.com/zeux/meshoptimizer"


def zig(*arguments, **options):
    return subprocess.run([sys.executable, "-m", "ziglang", *arguments], check=True, **options)


def fetch(manifest, work):
    source = os.path.join(work, "source")
    subprocess.run(["git", "clone", "--quiet", "--depth", "1", "--branch", f"v{manifest['version']}",
                    "-c", "advice.detachedHead=false", "-c", "core.autocrlf=false", REPOSITORY, source], check=True)
    commit = subprocess.run(["git", "rev-parse", "HEAD"], cwd=source, check=True, capture_output=True, text=True).stdout.strip()
    if commit != manifest["commit"]:
        raise SystemExit(f"v{manifest['version']} is commit {commit}, but the manifest pins {manifest['commit']}")
    shutil.copy(os.path.join(HERE, "runtime.cpp"), source)
    return source


def compile_library(manifest, source, rid):
    """Builds one library; paths are relative to the source, so none of this host's ends up in it."""
    library = manifest["libraries"][rid]
    windows = rid.startswith("win-")
    export = "__declspec(dllexport)" if windows else '__attribute__((visibility("default")))'
    directory = f"out/{rid}"
    os.makedirs(os.path.join(source, directory))
    output = f"{directory}/{library['file']}"
    sources = sorted(f"src/{name}" for name in os.listdir(os.path.join(source, "src")) if name.endswith(".cpp"))
    linker = ["-Wl,-s"]
    if rid.startswith("osx-"):
        linker.append(f"-Wl,-install_name,@rpath/{library['file']}")
    zig("cc", "-target", library["target"], "-shared", *manifest["flags"], f"-DMESHOPTIMIZER_API={export}",
        *linker, "-o", output, *sources, "runtime.cpp", cwd=source)
    return os.path.join(source, output)


def main():
    check = sys.argv[1:] == ["--check"]
    if sys.argv[1:] and not check:
        raise SystemExit(__doc__)
    with open(MANIFEST, encoding="utf-8") as handle:
        text = handle.read()
    manifest = json.loads(text)
    found = zig("version", capture_output=True, text=True).stdout.strip()
    if found != manifest["zig"]:
        raise SystemExit(f"the manifest pins Zig {manifest['zig']}, but ziglang is {found}")

    failed = False
    with tempfile.TemporaryDirectory(prefix="meshoptimizer-") as work:
        source = fetch(manifest, work)
        for rid, library in manifest["libraries"].items():
            built = compile_library(manifest, source, rid)
            with open(built, "rb") as handle:
                digest = hashlib.sha256(handle.read()).hexdigest()
            vendored = os.path.join(HERE, rid, library["file"])
            if check:
                with open(vendored, "rb") as handle:
                    committed = hashlib.sha256(handle.read()).hexdigest()
                same = digest == library["sha256"] == committed
                failed |= not same
                print(f"{rid}: same bytes" if same else
                      f"{rid}: built {digest}, recorded {library['sha256']}, vendored {committed}")
                continue

            os.makedirs(os.path.dirname(vendored), exist_ok=True)
            shutil.copyfile(built, vendored)
            # Edited in place, so that the file keeps its layout: one library a line, as json.dumps writes it.
            text = text.replace(json.dumps(library)[1:-1], json.dumps({**library, "sha256": digest})[1:-1])
            print(f"{rid}: {os.path.getsize(vendored)} bytes, {digest}")
        if not check:
            with open(MANIFEST, "w", encoding="utf-8", newline="\n") as handle:
                handle.write(text)
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
