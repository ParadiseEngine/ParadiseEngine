"""Verify the shader manifest Slang.targets writes for run-time compiles, and the shared WGSL patch.

Paradise.Rendering.ShaderReload compiles a project's shaders at run time from the manifest, with the
WGSL patch the build compiles from src/SlangWgslPatch.cs. This builds a consumer whose paths hold
spaces, then checks that the manifest names what CompileSlangShaders ran with and that the patch
step turned the shadow texture into a depth texture.
"""

import json
import os
import pathlib
import subprocess
import tempfile
import xml.etree.ElementTree as ET

root = pathlib.Path(__file__).resolve().parents[2]
with tempfile.TemporaryDirectory(prefix="slang-manifest-") as directory:
    temporary = pathlib.Path(directory)
    includes = temporary / "shared includes"
    (includes / "Common").mkdir(parents=True)
    (includes / "Common" / "shadow.slang").write_text(
        "[[vk::binding(1, 1)]] Texture2DArray<float> shadowTexture;\n"
        "[[vk::binding(2, 1)]] SamplerComparisonState shadowSampler;\n"
    )
    sources = temporary / "game shaders"
    sources.mkdir()
    shader = sources / "lit.slang"
    shader.write_text(
        '#include "Common/shadow.slang"\n'
        '[shader("fragment")]\n'
        "float4 fragmentMain(float4 position : SV_Position) : SV_Target\n"
        "{\n"
        "    float lit = shadowTexture.SampleCmpLevelZero(shadowSampler, float3(position.xy, 0.0), 0.5);\n"
        "    return float4(lit, lit, lit, 1.0);\n"
        "}\n"
    )
    project = ET.Element("Project")
    properties = ET.SubElement(project, "PropertyGroup")
    ET.SubElement(properties, "IntermediateOutputPath").text = str(temporary / "obj") + "/"
    ET.SubElement(project, "Import", Project=str(root / "src" / "Slang.targets"))
    items = ET.SubElement(project, "ItemGroup")
    ET.SubElement(items, "SlangShader", Include=str(shader))
    # A trailing separator, as a package's build/ targets file writes it: the manifest trims it as -I does.
    ET.SubElement(items, "SlangIncludeDir", Include=str(includes) + os.sep)
    consumer = temporary / "consumer.proj"
    ET.ElementTree(project).write(consumer, encoding="unicode")

    run = subprocess.run([
        "dotnet", "msbuild", str(consumer), "-t:_PatchShadowDepthTextureWgsl",
        "-nologo", "-m:1", "-nr:false", "-v:minimal",
    ], capture_output=True, text=True)
    if run.returncode:
        raise AssertionError(run.stdout + run.stderr)

    outputs = temporary / "obj" / "shaders"
    manifest = json.loads((outputs / "slang-shaders.json").read_text())
    assert pathlib.Path(manifest["compiler"]).is_file(), manifest["compiler"]
    assert manifest["emitSpirv"] is True, manifest
    assert pathlib.Path(manifest["outputDirectory"]) == outputs, manifest["outputDirectory"]
    assert manifest["includeDirectories"] == [str(includes)], manifest["includeDirectories"]
    assert manifest["shaders"] == [{"name": "lit", "source": str(shader), "spirvOnly": False}], manifest["shaders"]
    assert manifest["surfaces"] == [], manifest["surfaces"]

    wgsl = (outputs / "lit.wgsl").read_text()
    assert "texture_depth_2d_array" in wgsl, "The shared patch left the shadow texture a sampled texture"
    assert "texture_2d_array<f32>" not in wgsl, wgsl
    print("PASS: the manifest names the build's compiler, includes and shaders; the shared patch ran")
