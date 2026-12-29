#!/usr/bin/env python3
"""Restore and build a consumer of every staged library package before anything is pushed.

Usage: verify_staged_packages.py <feed-directory> <version>

Packing proves each package builds from source, where every Paradise dependency is a project
reference. A consumer sees only package references. This builds a throwaway consumer of every
staged library package at exactly <version>, with each staged id resolvable only from the
staging feed and everything else from nuget.org. A Paradise dependency that was not staged, or
that names another version, fails restore here instead of breaking consumers after the push;
resolving it to a different nuget.org release (NU1603) is an error, not a warning.
dotnet tool packages (PackageType DotnetTool) cannot be referenced and are skipped.

The packages that also ship lib/net10.0 (all of them, built for NativeAOT-LLVM browsers) get a
second, net10.0 consumer: one of them depending on a package without a net10.0 build fails there.

The consumer also compiles a game shader that includes the PBR and SDF packages' shader headers,
so both packages must bring their include paths and the Slang toolchain whichever imports first,
and a PBR material shader that tests the packaged headers' shader API version and names a deprecated
name, as a version's shim is (shader API 6 has none, so the shader deprecates one of its own, written with
the material accessors): its build must warn at that name with the replacement, and its reflection record
the version.
It also builds a PBR surface shader, which the PBR package's build targets generate every pass's
program from; it has a binding of its own, so it gets a generated parameters type too.
A custom material program marked MaterialParameters="true" must get its generated parameters type
(from the PBR package's analyzer), which the consumer's C# sets, as it sets the surface's and loads it.

The consumer must resolve Dawn for each desktop platform once, from Paradise.WebGPU.Native, which the WebGPU package
brings, and that package's build files must put DXC beside the win-x64 one.
"""

from __future__ import annotations

import json
import os
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET
import zipfile
from pathlib import Path
from xml.sax.saxutils import quoteattr


def staged_libraries(feed: Path, version: str) -> tuple[list[str], list[str]]:
    """Every staged library id, and those of them that ship a net10.0 build."""
    ids = []
    net10 = []
    for package in sorted(feed.glob(f"*.{version}.nupkg")):
        with zipfile.ZipFile(package) as archive:
            nuspec = next(name for name in archive.namelist() if name.endswith(".nuspec") and "/" not in name)
            root = ET.fromstring(archive.read(nuspec))
        metadata = next(child for child in root if child.tag.endswith("metadata"))
        package_id = next(child.text for child in metadata if child.tag.endswith("}id") or child.tag == "id")
        types = [element.get("name") for element in metadata.iter() if element.tag.endswith("packageType")]
        if "DotnetTool" in types:
            continue
        ids.append(package_id)
        if any(name.startswith("lib/net10.0/") for name in archive.namelist()):
            net10.append(package_id)
    return ids, net10


def write_consumer(work: Path, feed: Path, version: str, ids: list[str], framework: str) -> None:
    patterns = "\n".join(f"      <package pattern={quoteattr(package_id)} />" for package_id in ids)
    (work / "nuget.config").write_text(f"""<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="staged" value={quoteattr(str(feed))} />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="staged">
{patterns}
    </packageSource>
    <packageSource key="nuget.org">
      <package pattern="*" />
    </packageSource>
  </packageSourceMapping>
</configuration>
""", encoding="utf-8")

    references = "\n".join(
        f"    <PackageReference Include={quoteattr(package_id)} Version={quoteattr(f'[{version}]')} />" for package_id in ids)
    (work / "StagedConsumer.csproj").write_text(f"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>{framework}</TargetFramework>
    <Nullable>enable</Nullable>
    <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>
    <!-- An unstaged dependency would otherwise resolve to an older nuget.org release with only a
         warning (NU1603): the very drift this check exists to catch. -->
    <WarningsAsErrors>$(WarningsAsErrors);NU1603;NU1605;NU1608</WarningsAsErrors>
  </PropertyGroup>
  <ItemGroup>
{references}
  </ItemGroup>
</Project>
""", encoding="utf-8")
    (work / "Consumer.cs").write_text("namespace StagedConsumer;\n\npublic static class Marker\n{\n}\n", encoding="utf-8")
    if SHADER_PACKAGES.issubset(ids):
        write_consumer_shader(work)


# The packages whose shader headers a game includes; each brings its own include path.
SHADER_PACKAGES = {"Paradise.Rendering.Pbr", "Paradise.Rendering.Sdf"}


def write_consumer_shader(work: Path) -> None:
    (work / "consumer.slang").write_text("""#include "Common/noise.slang"
#include "Common/sdfShapes.slang"

[[vk::binding(0, 0)]] RWStructuredBuffer<float4> results;

[shader("compute")]
[numthreads(64, 1, 1)]
void computeMain(uint3 id : SV_DispatchThreadID)
{
    float3 p = float3(id.x, 0.0, 0.0);
    results[id.x] = float4(sdfFieldNormal(p, 1, 1e-3), fbm(p) + sdfFieldDistance(p, 1));
}
""", encoding="utf-8")
    (work / "consumerPbr.slang").write_text("""#include "Common/pbrCore.slang"
#if !defined(PARADISE_PBR_SHADER_API) || PARADISE_PBR_SHADER_API < 5
#error "The packaged PBR headers define no shader API version"
#endif

// Shader API 6 deprecates no name: the packaged targets must report this one as they would a shim.
[deprecated("consumer: oldGlow is materialUniforms().emissiveFactor")]
float3 oldGlow() { return materialUniforms().emissiveFactor; }

[shader("vertex")]
VertexOutput vertexMain(VertexInput input)
{
    return pbrTransformVertex(input, float3(0.0, 0.0, 0.0));
}

[shader("fragment")]
float4 fragmentMain(FragmentInput input) : SV_Target
{
    PbrSurface surface = resolvePbrSurface(input);
    surface.emissive += oldGlow() * 0.001;
    return shadeSurface(input, surface);
}
""", encoding="utf-8")
    (work / "consumerSurface.slang").write_text("""#include "Common/surfaceShader.slang"
#include "Common/materialParameters.slang"

struct Ripple
{
    [Range(0.0, 1.0)] [Default(0.05)] float height;
};
[[vk::binding(7, 2)]] ConstantBuffer<Ripple> ripple;

void surface(SurfaceInput input, inout PbrSurface s)
{
    s.emissive += fbm(input.objectPos) * 0.1;
    s.baseColor.a *= step(0.2, fbm(input.objectPos * 4.0));
}

void displace(inout SurfaceVertex v)
{
    v.position.y += sin(v.time + v.position.x) * ripple.height;
}
""", encoding="utf-8")
    (work / "lava.slang").write_text("""#include "Common/pbrCore.slang"
#include "Common/materialParameters.slang"

struct Lava
{
    [Default3(1.0, 0.3, 0.1)] float3 tint;
    [Range(0.0, 1.0)] float flow;
};
[[vk::binding(7, 2)]] ConstantBuffer<Lava> lava;
[[vk::binding(8, 2)]] Texture2D noise;

[shader("vertex")]
VertexOutput vertexMain(VertexInput input)
{
    return pbrTransformVertex(input, float3(0.0, 0.0, 0.0));
}

[shader("fragment")]
float4 fragmentMain(FragmentInput input) : SV_Target
{
    PbrSurface surface = resolvePbrSurface(input);
    surface.emissive += lava.tint * lava.flow * noise.Sample(baseColorSampler, input.texcoord).rgb;
    return shadeSurface(input, surface);
}
""", encoding="utf-8")
    # Compiles only if the package's targets passed the reflections to its generator.
    (work / "Lava.cs").write_text("""namespace StagedConsumer;

public static class LavaUse
{
    public static LavaParameters Make() => new() { Tint = new System.Numerics.Vector3(1, 0, 0), Flow = 0.5f };

    public static ConsumerSurfaceParameters MakeSurface() => new() { Height = 0.1f };

    public static Paradise.Rendering.Pbr.PbrSurfaceShader LoadSurface() => ConsumerSurfaceParameters.LoadSurfaceShader();
}
""", encoding="utf-8")
    project = work / "StagedConsumer.csproj"
    project.write_text(project.read_text(encoding="utf-8").replace(
        "</Project>", "  <ItemGroup>\n    <SlangShader Include=\"consumer.slang\" />\n    <SlangShader Include=\"consumerPbr.slang\" />\n"
        "    <SlangSurfaceShader Include=\"consumerSurface.slang\" />\n"
        "    <SlangShader Include=\"lava.slang\" MaterialParameters=\"true\" />\n  </ItemGroup>\n</Project>"), encoding="utf-8")


def check_consumer_shader(work: Path, framework: str, output: str) -> bool:
    """The shader's deprecated name warned at its use, and the program recorded the packaged headers' version."""
    warnings = [line for line in output.splitlines()
                if "consumerPbr.slang(20," in line and "warning SLANG31200:" in line and "materialUniforms().emissiveFactor" in line]
    if not warnings:
        print("::error::Building a shader that names a deprecated name gave no SLANG31200 warning at its line naming "
              "the replacement.")
        return False
    reflection = json.loads((work / "obj" / "Release" / framework / "shaders" / "consumerPbr.reflection.json")
                            .read_text(encoding="utf-8"))
    recorded = [attribute["arguments"] for parameter in reflection["parameters"]
                for attribute in parameter.get("userAttribs", []) if attribute["name"] == "ShaderApi"]
    if not recorded or recorded[0][0] != "Paradise.Rendering.Pbr":
        print("::error::A shader compiled against the packaged PBR headers records no shader API version.")
        return False
    print(f"The packaged PBR headers are shader API {recorded[0][1]}, and a deprecated name warns: {warnings[0].strip()}")
    return True


WEBGPU_PACKAGE = "Paradise.Rendering.WebGPU"
DAWN_PACKAGE = "Paradise.WebGPU.Native"
DAWN_LIBRARIES = {
    "win-x64": "webgpu_dawn.dll",
    "linux-x64": "libwebgpu_dawn.so",
    "linux-arm64": "libwebgpu_dawn.so",
    "osx-x64": "libwebgpu_dawn.dylib",
    "osx-arm64": "libwebgpu_dawn.dylib",
}


def check_consumer_dawn(work: Path, framework: str, environment: dict[str, str]) -> bool:
    """The WebGPU package brings Dawn for every desktop platform, and DXC beside it on Windows."""
    completed = subprocess.run(
        ["dotnet", "msbuild", "StagedConsumer.csproj", "-t:ResolvePackageAssets", "-getItem:RuntimeTargetsCopyLocalItems"],
        cwd=work, env=environment, check=False, capture_output=True, text=True)
    if completed.returncode != 0:
        print(completed.stdout + completed.stderr)
        print("::error::The consumer's native libraries do not resolve.")
        return False
    items = json.loads(completed.stdout)["Items"]["RuntimeTargetsCopyLocalItems"]
    for platform, name in DAWN_LIBRARIES.items():
        sources = [item["FullPath"] for item in items
                   if item["DestinationSubPath"].replace("\\", "/") == f"runtimes/{platform}/native/{name}"]
        if len(sources) != 1 or f"/{DAWN_PACKAGE.lower()}/" not in sources[0].replace("\\", "/") or not Path(sources[0]).is_file():
            print(f"::error::A {platform} consumer must take {name} from {DAWN_PACKAGE} alone, but resolves {sources}.")
            return False
    output = work / "bin" / "Release" / framework / "runtimes" / "win-x64" / "native"
    missing = [name for name in ("dxcompiler.dll", "dxil.dll") if not (output / name).is_file()]
    if missing:
        print(f"::error::The consumer's output has no {' or '.join(missing)} beside the win-x64 Dawn: D3D12 would fall back to FXC.")
        return False
    print(f"A consumer takes Dawn from {DAWN_PACKAGE} on {', '.join(DAWN_LIBRARIES)}, with DXC on win-x64.")
    return True


def run(arguments: list[str], work: Path, environment: dict[str, str]) -> int:
    print("+ " + " ".join(arguments), flush=True)
    return subprocess.run(arguments, cwd=work, env=environment, check=False).returncode


def run_captured(arguments: list[str], work: Path, environment: dict[str, str]) -> tuple[int, str]:
    print("+ " + " ".join(arguments), flush=True)
    completed = subprocess.run(arguments, cwd=work, env=environment, check=False, capture_output=True, text=True)
    print(completed.stdout + completed.stderr, flush=True)
    return completed.returncode, completed.stdout + completed.stderr


def main() -> int:
    if len(sys.argv) != 3:
        print(__doc__, file=sys.stderr)
        return 2
    feed = Path(sys.argv[1]).resolve()
    version = sys.argv[2]
    ids, net10 = staged_libraries(feed, version)
    if not ids:
        print(f"::error::No library packages at version {version} in {feed}")
        return 1
    consumers = [("net11.0", ids)] + ([("net10.0", net10)] if net10 else [])
    for framework, consumed in consumers:
        if consume(feed, version, consumed, framework) != 0:
            return 1
    return 0


def consume(feed: Path, version: str, ids: list[str], framework: str) -> int:
    print(f"Consuming {len(ids)} staged packages at {version} from {framework}: {' '.join(ids)}", flush=True)

    # Outside the repository, so its Directory.Build/Packages props and global.json stay out of it.
    with tempfile.TemporaryDirectory(prefix="staged-consumer-") as directory:
        work = Path(directory) / "consumer"
        work.mkdir()
        write_consumer(work, feed, version, ids, framework)
        # A private package folder, so a package cached from an earlier run cannot stand in for a
        # staged one. Beside the project, not inside it: the SDK's default **/*.cs glob would
        # compile sources that packages ship as content.
        environment = dict(os.environ, NUGET_PACKAGES=str(Path(directory) / "packages"))
        if run(["dotnet", "restore", "StagedConsumer.csproj"], work, environment) != 0:
            print(f"::error::The staged packages do not restore as a {framework} consumer sees them: a Paradise "
                  "dependency is missing from the staging feed, names another version or has no build for "
                  f"{framework}.")
            return 1
        code, output = run_captured(["dotnet", "build", "StagedConsumer.csproj", "--no-restore", "-c", "Release"], work, environment)
        if code != 0:
            print(f"::error::A {framework} consumer of the staged packages does not build.")
            return 1
        if SHADER_PACKAGES.issubset(ids) and not check_consumer_shader(work, framework, output):
            return 1
        if WEBGPU_PACKAGE in ids and not check_consumer_dawn(work, framework, environment):
            return 1
    print(f"The staged packages restore and build as a {framework} consumer.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
