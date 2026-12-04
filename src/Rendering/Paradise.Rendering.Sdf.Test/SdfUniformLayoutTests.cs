using System.Runtime.CompilerServices;

namespace Paradise.Rendering.Sdf.Test;

/// <summary>Checks shader-reflected SDF layouts against the CPU mirrors; needs no GPU.</summary>
public class SdfUniformLayoutTests
{
    private static ShaderProgramDesc Load(string name) =>
        ShaderProgramLoader.Load(typeof(SdfRenderer).Assembly, name);

    [Test]
    public async Task mirrors_match_the_reflected_layouts()
    {
        var scene = Load("Shaders.sdfScene");
        var sceneReflections = Load("Shaders.sdfSceneReflections");
        var sceneBoth = Load("Shaders.sdfSceneProbesReflections");
        var sceneGBuffer = Load("Shaders.sdfSceneGBuffer");
        var ambient = Load("Shaders.sdfAmbient");
        var probeTrace = Load("Shaders.sdfProbeTrace");
        var probeBlend = Load("Shaders.sdfProbeBlend");
        var probeDistances = Load("Shaders.sdfProbeDistances");
        var bloom = Load("Shaders.sdfBloom");
        var composite = Load("Shaders.sdfComposite");
        var fxaa = Load("Shaders.sdfFxaa");

        SdfUniformLayout.ValidateScene(scene, probes: false);
        SdfUniformLayout.ValidateScene(sceneReflections, probes: false);
        SdfUniformLayout.ValidateScene(sceneBoth, probes: true);
        SdfUniformLayout.ValidateScene(sceneGBuffer, probes: false);
        SdfUniformLayout.ValidateScene(ambient, probes: true);
        SdfUniformLayout.ValidateScene(probeTrace, probes: true);
        SdfUniformLayout.ValidateGi(probeBlend);
        SdfUniformLayout.ValidateGi(probeDistances);
        SdfUniformLayout.ValidateBloom(bloom);
        SdfUniformLayout.ValidateComposite(composite);
        SdfUniformLayout.ValidateFxaa(fxaa);
        // The frame, and the probes where the program lights from them; every other pass has
        // one block of its own.
        await Assert.That(scene.UniformBlocks.Length).IsEqualTo(1);
        await Assert.That(sceneReflections.UniformBlocks.Length).IsEqualTo(1);
        await Assert.That(sceneBoth.UniformBlocks.Length).IsEqualTo(2);
        await Assert.That(sceneGBuffer.UniformBlocks.Length).IsEqualTo(1);
        await Assert.That(ambient.UniformBlocks.Length).IsEqualTo(2);
        await Assert.That(probeTrace.UniformBlocks.Length).IsEqualTo(2);
        await Assert.That(probeBlend.UniformBlocks.Length).IsEqualTo(1);
        await Assert.That(probeDistances.UniformBlocks.Length).IsEqualTo(1);
        await Assert.That(bloom.UniformBlocks.Length).IsEqualTo(1);
        await Assert.That(composite.UniformBlocks.Length).IsEqualTo(1);
        await Assert.That(fxaa.UniformBlocks.Length).IsEqualTo(1);
    }

    [Test]
    public async Task struct_sizes_match_wgsl_totals()
    {
        await Assert.That(Unsafe.SizeOf<SdfShapeGpu>()).IsEqualTo(160);
        await Assert.That(Unsafe.SizeOf<SdfLightGpu>()).IsEqualTo(64);
        await Assert.That(Unsafe.SizeOf<SdfBvhNodeGpu>()).IsEqualTo(32);
        await Assert.That(Unsafe.SizeOf<SdfFrameUniformsGpu>()).IsEqualTo(288);
        await Assert.That(Unsafe.SizeOf<SdfGiUniformsGpu>()).IsEqualTo(128);
        await Assert.That(Unsafe.SizeOf<SdfBloomUniformsGpu>()).IsEqualTo(16);
        await Assert.That(Unsafe.SizeOf<SdfCompositeUniformsGpu>()).IsEqualTo(16);
        await Assert.That(Unsafe.SizeOf<SdfFxaaUniformsGpu>()).IsEqualTo(32);
    }

    [Test]
    [Arguments("Shaders.sdfScene", false, false)]
    [Arguments("Shaders.sdfSceneReflections", false, false)]
    [Arguments("Shaders.sdfSceneProbesReflections", true, false)]
    [Arguments("Shaders.sdfSceneGBuffer", false, false)]
    [Arguments("Shaders.sdfAmbient", true, true)]
    [Arguments("Shaders.sdfProbeTrace", true, false)]
    [Arguments("Shaders.sdfSceneGrid", false, false)]
    [Arguments("Shaders.sdfSceneReflectionsGrid", false, false)]
    [Arguments("Shaders.sdfSceneProbesReflectionsGrid", true, false)]
    [Arguments("Shaders.sdfSceneGBufferGrid", false, false)]
    [Arguments("Shaders.sdfAmbientGrid", true, true)]
    [Arguments("Shaders.sdfProbeTraceGrid", true, false)]
    [Arguments("Shaders.sdfSceneInstanced", false, false)]
    [Arguments("Shaders.sdfSceneReflectionsInstanced", false, false)]
    [Arguments("Shaders.sdfSceneProbesReflectionsInstanced", true, false)]
    [Arguments("Shaders.sdfSceneGBufferInstanced", false, false)]
    [Arguments("Shaders.sdfAmbientInstanced", true, true)]
    [Arguments("Shaders.sdfProbeTraceInstanced", true, false)]
    public async Task field_programs_bind_the_frame_and_shapes_and_the_probes_only_where_they_light_from_them(
        string name, bool probes, bool gBuffer)
    {
        var program = Load(name);
        var instanced = name.EndsWith("Instanced", StringComparison.Ordinal);
        var grid = instanced || name.EndsWith("Grid", StringComparison.Ordinal);

        // The same bindings in every pass that reads the field, so they share the scene's
        // buffers; a program without probes declares nothing of them, only the ambient pass
        // reads back the scene's depth and the targets the scene pass wrote beside it, and every
        // one of them binds the lights at 7. A program selects shapes through their hierarchy at
        // 8, or, in a grid program, folds the grid at 9, never both. A program with probes reads
        // their distances at 10. An instanced program adds the instances and their groups' shapes
        // at 11 and 12 to its grid twin's bindings.
        await Assert.That(program.Layout.Groups.Length).IsEqualTo(1);
        var entries = program.Layout.Groups[0].Entries;
        uint[] expected =
        [
            0u, 1u, .. probes ? [2u, 3u] : Array.Empty<uint>(), .. gBuffer ? [4u, 5u, 6u] : Array.Empty<uint>(), 7u, grid ? 9u : 8u,
            .. probes ? [10u] : Array.Empty<uint>(), .. instanced ? [11u, 12u] : Array.Empty<uint>(),
        ];
        await Assert.That(entries.Select(entry => entry.Binding).SequenceEqual(expected)).IsTrue();
        await Assert.That(SdfUniformLayout.DeclaresLights(program)).IsTrue();
        await Assert.That(SdfUniformLayout.DeclaresHierarchy(program)).IsEqualTo(!grid);
        const bool lights = true;
        BindingResourceType TypeAt(uint binding) => entries.First(entry => entry.Binding == binding).Type;
        await Assert.That(TypeAt(0)).IsEqualTo(BindingResourceType.UniformBuffer);
        await Assert.That(TypeAt(1)).IsEqualTo(BindingResourceType.ReadonlyStorageBuffer);
        if (probes) await Assert.That(TypeAt(3)).IsEqualTo(BindingResourceType.UniformBuffer);
        if (probes) await Assert.That(TypeAt(10)).IsEqualTo(BindingResourceType.SampledTexture);
        if (lights) await Assert.That(TypeAt(7)).IsEqualTo(BindingResourceType.ReadonlyStorageBuffer);
        await Assert.That(TypeAt(grid ? 9u : 8u)).IsEqualTo(BindingResourceType.ReadonlyStorageBuffer);
        if (instanced) await Assert.That(TypeAt(11)).IsEqualTo(BindingResourceType.ReadonlyStorageBuffer);
        if (instanced) await Assert.That(TypeAt(12)).IsEqualTo(BindingResourceType.ReadonlyStorageBuffer);
        if (gBuffer)
        {
            await Assert.That(TypeAt(4)).IsEqualTo(BindingResourceType.UnfilterableFloatTexture);
            await Assert.That(TypeAt(5)).IsEqualTo(BindingResourceType.SampledTexture);
            await Assert.That(TypeAt(6)).IsEqualTo(BindingResourceType.SampledTexture);
        }
    }

    [Test]
    public async Task validator_catches_a_doctored_field_offset()
    {
        var program = Load("Shaders.sdfScene");
        var blocks = (UniformBlockDesc[])program.UniformBlocks.Clone();
        var index = Array.FindIndex(blocks, block => block.Name == "sdfFrame");
        var fields = (UniformFieldDesc[])blocks[index].Fields.Clone();
        fields[2] = fields[2] with { Offset = fields[2].Offset + 4 };
        blocks[index] = blocks[index] with { Fields = fields };
        var doctored = new ShaderProgramDesc(program.Modules, program.Layout, program.VertexBuffers) { UniformBlocks = blocks };

        // Everything but the one offset is intact, so the offset is what it objects to.
        var error = Assert.Throws<InvalidOperationException>(() => SdfUniformLayout.ValidateScene(doctored, probes: false));
        await Assert.That(error.Message).Contains("'counts'@128+16");
    }
}
