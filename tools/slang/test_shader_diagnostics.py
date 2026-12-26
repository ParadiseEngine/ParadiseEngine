"""Verify that Slang's diagnostics reach MSBuild as warnings and errors with their file and line.

A game shader that names a deprecated name builds with a warning at each use that names the replacement, on
every build, and MSBuild's warning settings apply to it; a shader that does not compile fails the build with
an error at its file and line (#554). That is how a PBR shader API version's shims warn; not every
version has one, so the shader here deprecates two names of its own, a function and a property of the frame
uniforms, as a shim would.
"""

import pathlib
import subprocess
import tempfile
import xml.etree.ElementTree as ET

root = pathlib.Path(__file__).resolve().parents[2]
DEPRECATED = '''#include "Common/pbrCore.slang"

[deprecated("shader API 0: oldGlow is materialUniforms().emissiveFactor")]
float3 oldGlow() { return materialUniforms().emissiveFactor; }

extension FrameUniforms
{
    [deprecated("shader API 0: frame.seconds is frame.time.x")]
    property float seconds { get { return this.time.x; } }
}

[shader("vertex")]
VertexOutput vertexMain(VertexInput input)
{
    return pbrTransformVertex(input, float3(0.0, 0.0, 0.0));
}

[shader("fragment")]
float4 fragmentMain(FragmentInput input) : SV_Target
{
    PbrSurface surface = resolvePbrSurface(input);
    surface.emissive += oldGlow() * 0.5;
    surface.emissive *= frac(frame.seconds);
    return shadeSurface(input, surface);
}
'''
# Each deprecated name, how the shader writes its use, and what its warning names as the replacement.
replacements = {
    "oldGlow": ("oldGlow() * 0.5", "materialUniforms().emissiveFactor"),
    "seconds": ("frac(frame.seconds)", "frame.time.x"),
}


def uses(path, names):
    """(line, column, name) of the first use of each name in the file, 1-based as Slang reports them."""
    found = []
    for name, (written, _) in names.items():
        for number, text in enumerate(path.read_text().splitlines(), start=1):
            start = text.find(written)
            if start >= 0:
                found.append((number, start + written.index(name) + 1, name))
                break
    return found


with tempfile.TemporaryDirectory(prefix="slang-diagnostics-") as directory:
    temporary = pathlib.Path(directory)

    def consumer(name, shader):
        project = ET.Element("Project")
        properties = ET.SubElement(project, "PropertyGroup")
        ET.SubElement(properties, "IntermediateOutputPath").text = str(temporary / f"obj-{name}") + "/"
        ET.SubElement(project, "Import", Project=str(root / "src" / "Slang.targets"))
        items = ET.SubElement(project, "ItemGroup")
        ET.SubElement(items, "SlangShader", Include=str(shader))
        ET.SubElement(items, "SlangIncludeDir", Include=str(root / "src" / "Rendering" / "Paradise.Rendering.Pbr" / "Shaders"))
        path = temporary / f"{name}.proj"
        ET.ElementTree(project).write(path, encoding="unicode")
        return path

    def build(project, *arguments):
        run = subprocess.run([
            "dotnet", "msbuild", str(project), "-t:CompileSlangShaders", "-nologo", "-m:1", "-nr:false", "-v:m",
            *arguments,
        ], capture_output=True, text=True)
        return run.returncode, run.stdout + run.stderr

    fixture = temporary / "deprecatedNameFixture.slang"
    fixture.write_text(DEPRECATED)
    deprecated = consumer("deprecated", fixture)
    expected = uses(fixture, replacements)
    assert len(expected) == len(replacements), expected

    def assert_reported(output, severity):
        for line, column, name in expected:
            prefix = f"{fixture}({line},{column},"
            reported = [text for text in output.splitlines() if text.strip().startswith(prefix)]
            assert reported, f"No diagnostic at {prefix}:\n{output}"
            assert f"{severity} SLANG31200:" in reported[0] and replacements[name][1] in reported[0], reported[0]

    code, output = build(deprecated)
    assert code == 0, output
    assert_reported(output, "warning")
    reflection = temporary / "obj-deprecated" / "shaders" / "deprecatedNameFixture.reflection.json"
    compiled = reflection.stat().st_mtime_ns

    # An up-to-date build reports them again without compiling.
    code, output = build(deprecated)
    assert code == 0, output
    assert_reported(output, "warning")
    assert reflection.stat().st_mtime_ns == compiled, "An unchanged shader was compiled again"

    code, output = build(deprecated, "-warnaserror")
    assert code != 0, output
    assert_reported(output, "error")
    code, output = build(deprecated, "-warnaserror", "-p:MSBuildWarningsNotAsErrors=SLANG31200")
    assert code == 0, output
    assert_reported(output, "warning")
    code, output = build(deprecated, "-p:MSBuildWarningsAsMessages=SLANG31200")
    assert code == 0 and "warning SLANG31200" not in output, output

    # A shader that does not compile: an error at its file and line, and no later step runs on its outputs.
    broken = temporary / "broken.slang"
    broken.write_text(
        '#include "Common/pbrCore.slang"\n'
        '[shader("fragment")]\n'
        "float4 fragmentMain(FragmentInput input) : SV_Target\n"
        "{\n"
        "    return frame.lightsOfTheFrame[0];\n"
        "}\n"
    )
    code, output = build(consumer("broken", broken))
    assert code != 0, output
    errors = [text for text in output.splitlines() if text.strip().startswith(f"{broken}(5,18,")]
    assert errors and "error SLANG30027:" in errors[0] and "'lightsOfTheFrame' is not a member of 'FrameUniforms'" in errors[0], output
    assert "MSB3030" not in output, output
    print("PASS: deprecated names warn at each use with the replacement on every build, under MSBuild's warning "
          "settings; a compile error fails the build at its file and line")
