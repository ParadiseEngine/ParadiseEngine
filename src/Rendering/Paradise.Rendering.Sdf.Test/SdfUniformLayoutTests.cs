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
        // The cone prepass, and the scene programs that read its starts.
        foreach (var name in (string[])["Shaders.sdfConeGrid", "Shaders.sdfConeInstanced"])
        {
            var cone = Load(name);
            SdfUniformLayout.ValidateShapes(cone);
            SdfUniformLayout.ValidateCone(cone);
            await Assert.That(cone.UniformBlocks.Length).IsEqualTo(2);
        }
        foreach (var kind in (string[])["sdfScene", "sdfSceneReflections", "sdfSceneProbesReflections", "sdfSceneGBuffer"])
        {
            foreach (var variant in (string[])["GridCone", "InstancedCone"])
            {
                var program = Load("Shaders." + kind + variant);
                var probes = kind == "sdfSceneProbesReflections";
                SdfUniformLayout.ValidateScene(program, probes);
                SdfUniformLayout.ValidateCone(program);
                await Assert.That(program.UniformBlocks.Length).IsEqualTo(probes ? 3 : 2);
            }
        }
        // The eye-depth and shadow mask passes, and the scene programs that read them.
        foreach (var variant in (string[])["", "Grid", "Instanced"])
        {
            var mask = Load("Shaders.sdfShadowMask" + variant);
            SdfUniformLayout.ValidateShapes(mask);
            await Assert.That(mask.UniformBlocks.Length).IsEqualTo(1);
            var depth = Load("Shaders.sdfEyeDepth" + variant);
            SdfUniformLayout.ValidateShapes(depth);
            await Assert.That(depth.UniformBlocks.Length).IsEqualTo(1);
            if (variant.Length > 0)
            {
                var coneDepth = Load("Shaders.sdfEyeDepth" + variant + "Cone");
                SdfUniformLayout.ValidateShapes(coneDepth);
                SdfUniformLayout.ValidateCone(coneDepth);
                await Assert.That(coneDepth.UniformBlocks.Length).IsEqualTo(2);
            }
            foreach (var kind in (string[])["sdfScene", "sdfSceneReflections", "sdfSceneProbesReflections", "sdfSceneGBuffer"])
            {
                var program = Load("Shaders." + kind + variant + "Masked");
                var probes = kind == "sdfSceneProbesReflections";
                SdfUniformLayout.ValidateScene(program, probes);
                await Assert.That(program.UniformBlocks.Length).IsEqualTo(probes ? 2 : 1);
            }
            // The fallback pass after the grid's masked sky and G-buffer programs.
            if (variant.Length == 0) continue;
            foreach (var kind in (string[])["sdfScene", "sdfSceneGBuffer"])
            {
                var fallback = Load("Shaders." + kind + variant + "Fallback");
                SdfUniformLayout.ValidateScene(fallback, probes: false);
                await Assert.That(fallback.UniformBlocks.Length).IsEqualTo(1);
            }
        }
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
        await Assert.That(Unsafe.SizeOf<SdfConeUniformsGpu>()).IsEqualTo(16);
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
    [Arguments("Shaders.sdfSceneGridCone", false, false)]
    [Arguments("Shaders.sdfSceneReflectionsGridCone", false, false)]
    [Arguments("Shaders.sdfSceneProbesReflectionsGridCone", true, false)]
    [Arguments("Shaders.sdfSceneGBufferGridCone", false, false)]
    [Arguments("Shaders.sdfSceneInstancedCone", false, false)]
    [Arguments("Shaders.sdfSceneReflectionsInstancedCone", false, false)]
    [Arguments("Shaders.sdfSceneProbesReflectionsInstancedCone", true, false)]
    [Arguments("Shaders.sdfSceneGBufferInstancedCone", false, false)]
    [Arguments("Shaders.sdfSceneMasked", false, false)]
    [Arguments("Shaders.sdfSceneReflectionsMasked", false, false)]
    [Arguments("Shaders.sdfSceneProbesReflectionsMasked", true, false)]
    [Arguments("Shaders.sdfSceneGBufferMasked", false, false)]
    [Arguments("Shaders.sdfSceneGridMasked", false, false)]
    [Arguments("Shaders.sdfSceneReflectionsGridMasked", false, false)]
    [Arguments("Shaders.sdfSceneProbesReflectionsGridMasked", true, false)]
    [Arguments("Shaders.sdfSceneGBufferGridMasked", false, false)]
    [Arguments("Shaders.sdfSceneInstancedMasked", false, false)]
    [Arguments("Shaders.sdfSceneReflectionsInstancedMasked", false, false)]
    [Arguments("Shaders.sdfSceneProbesReflectionsInstancedMasked", true, false)]
    [Arguments("Shaders.sdfSceneGBufferInstancedMasked", false, false)]
    public async Task field_programs_bind_the_frame_and_shapes_and_the_probes_only_where_they_light_from_them(
        string name, bool probes, bool gBuffer)
    {
        var program = Load(name);
        var masked = name.EndsWith("Masked", StringComparison.Ordinal);
        var unmasked = masked ? name[..^"Masked".Length] : name;
        var cone = unmasked.EndsWith("Cone", StringComparison.Ordinal);
        var variant = cone ? unmasked[..^"Cone".Length] : unmasked;
        var instanced = variant.EndsWith("Instanced", StringComparison.Ordinal);
        var grid = instanced || variant.EndsWith("Grid", StringComparison.Ordinal);
        // The grid's masked programs that leave what the mask lacks to the fallback pass.
        var defers = masked && grid && !name.Contains("Reflections", StringComparison.Ordinal);

        // The same bindings in every pass that reads the field, so they share the scene's
        // buffers; a program without probes declares nothing of them, only the ambient pass
        // reads back the scene's depth and the targets the scene pass wrote beside it, and every
        // one of them binds the lights at 7. A program selects shapes through their hierarchy at
        // 8, or, in a grid program, folds the grid at 9, never both. A program with probes reads
        // their distances at 10. An instanced program adds the instances and their groups' shapes
        // at 11 and 12 to its grid twin's bindings. A cone program adds the cone prepass's starts and
        // its uniforms at 13 and 14 to its twin's, a masked one the shadow mask's three targets at 15
        // to 17 and the eye depth it shades from at 18, and a masked grid program without
        // reflections the fallback pass's count and list at 19 and 20.
        await Assert.That(program.Layout.Groups.Length).IsEqualTo(1);
        var entries = program.Layout.Groups[0].Entries;
        uint[] expected =
        [
            0u, 1u, .. probes ? [2u, 3u] : Array.Empty<uint>(), .. gBuffer ? [4u, 5u, 6u] : Array.Empty<uint>(), 7u, grid ? 9u : 8u,
            .. probes ? [10u] : Array.Empty<uint>(), .. instanced ? [11u, 12u] : Array.Empty<uint>(), .. cone ? [13u, 14u] : Array.Empty<uint>(),
            .. masked ? [15u, 16u, 17u, 18u] : Array.Empty<uint>(), .. defers ? [19u, 20u] : Array.Empty<uint>(),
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
        // R32Float, which WebGPU does not filter: only an unfilterable layout accepts it.
        if (cone) await Assert.That(TypeAt(13)).IsEqualTo(BindingResourceType.UnfilterableFloatTexture);
        if (cone) await Assert.That(TypeAt(14)).IsEqualTo(BindingResourceType.UniformBuffer);
        foreach (var target in (uint[])[15u, 16u, 17u])
            if (masked) await Assert.That(TypeAt(target)).IsEqualTo(BindingResourceType.SampledTexture);
        if (masked) await Assert.That(TypeAt(18)).IsEqualTo(BindingResourceType.UnfilterableFloatTexture);
        if (defers) await Assert.That(TypeAt(19)).IsEqualTo(BindingResourceType.StorageBuffer);
        if (defers) await Assert.That(TypeAt(20)).IsEqualTo(BindingResourceType.StorageBuffer);
        if (gBuffer)
        {
            await Assert.That(TypeAt(4)).IsEqualTo(BindingResourceType.UnfilterableFloatTexture);
            await Assert.That(TypeAt(5)).IsEqualTo(BindingResourceType.SampledTexture);
            await Assert.That(TypeAt(6)).IsEqualTo(BindingResourceType.SampledTexture);
        }
    }

    [Test]
    [Arguments("Shaders.sdfSceneGridFallback", false)]
    [Arguments("Shaders.sdfSceneInstancedFallback", true)]
    [Arguments("Shaders.sdfSceneGBufferGridFallback", false)]
    [Arguments("Shaders.sdfSceneGBufferInstancedFallback", true)]
    public async Task the_fallback_pass_reads_what_its_masked_program_reads_and_writes_what_it_shades_to_a_texture_of_its_own(string name, bool instanced)
    {
        // Its masked program's bindings, the list it reads at 19 and 20, then what it shades for each
        // listed pixel at 21: a storage texture of its own, not the targets, which it does not bind.
        var program = Load(name);
        var entries = program.Layout.Groups[0].Entries;
        uint[] expected = [0u, 1u, 7u, 9u, .. instanced ? [11u, 12u] : Array.Empty<uint>(), 15u, 16u, 17u, 18u, 19u, 20u, 21u];
        await Assert.That(entries.Select(entry => entry.Binding).SequenceEqual(expected)).IsTrue();
        await Assert.That(SdfUniformLayout.DeclaresHierarchy(program)).IsFalse();
        foreach (var binding in (uint[])[19u, 20u])
            await Assert.That(entries.First(entry => entry.Binding == binding).Type).IsEqualTo(BindingResourceType.StorageBuffer);
        var results = entries.First(entry => entry.Binding == 21);
        await Assert.That(results.Type).IsEqualTo(BindingResourceType.StorageTexture);
        await Assert.That(results.StorageFormat).IsEqualTo(SdfTargets.HdrFormat);
    }

    [Test]
    [Arguments("Shaders.sdfSceneFallbackResolve")]
    [Arguments("Shaders.sdfSceneGBufferFallbackResolve")]
    public async Task the_fallback_resolve_reads_what_the_fallback_pass_shaded_and_each_pixel_s_slot(string name)
    {
        // What the fallback pass shaded at 21, and each pixel's slot at 22: R32Float, which only an
        // unfilterable layout accepts.
        var entries = Load(name).Layout.Groups[0].Entries;
        await Assert.That(entries.Select(entry => entry.Binding).SequenceEqual([21u, 22u])).IsTrue();
        await Assert.That(entries[0].Type).IsEqualTo(BindingResourceType.SampledTexture);
        await Assert.That(entries[1].Type).IsEqualTo(BindingResourceType.UnfilterableFloatTexture);
    }

    [Test]
    [Arguments("Shaders.sdfConeGrid", false)]
    [Arguments("Shaders.sdfConeInstanced", true)]
    public async Task the_cone_prepass_folds_the_grid_and_writes_its_starts(string name, bool instanced)
    {
        var program = Load(name);
        // The field's bindings as the scene's grid programs number them, the lights among them
        // (declared by the field it includes, never read, yet WebGPU binds every entry of a
        // layout, so SdfConeFeature offers them), then its starts and its uniforms.
        var entries = program.Layout.Groups[0].Entries;
        uint[] expected = [0u, 1u, 7u, 9u, .. instanced ? [11u, 12u] : Array.Empty<uint>(), 13u, 14u];
        await Assert.That(entries.Select(entry => entry.Binding).SequenceEqual(expected)).IsTrue();
        var starts = entries.First(entry => entry.Binding == 13);
        await Assert.That(starts.Type).IsEqualTo(BindingResourceType.StorageTexture);
        await Assert.That(starts.StorageFormat).IsEqualTo(SdfTargets.ConeFormat);
        await Assert.That(entries.First(entry => entry.Binding == 14).Type).IsEqualTo(BindingResourceType.UniformBuffer);
    }

    [Test]
    [Arguments("", false, false)]
    [Arguments("Grid", true, false)]
    [Arguments("Instanced", true, true)]
    public async Task the_shadow_mask_and_eye_depth_passes_read_the_field_as_the_scene_programs_do(string variant, bool grid, bool instanced)
    {
        // The frame, the shapes, the lights and the hierarchy or the grid, and the instances, as the
        // scene's own program of that variant binds them; the mask then the eye depth at 18, the
        // eye-depth pass of the frames the cone prepass ran in its starts and uniforms at 13 and 14.
        uint[] field = [0u, 1u, 7u, grid ? 9u : 8u, .. instanced ? [11u, 12u] : Array.Empty<uint>()];
        foreach (var (name, extra) in (ValueTuple<string, uint[]>[])
            [("sdfShadowMask" + variant, [18u]), ("sdfEyeDepth" + variant, []), .. grid ? [("sdfEyeDepth" + variant + "Cone", [13u, 14u])] : Array.Empty<ValueTuple<string, uint[]>>()])
        {
            var program = Load("Shaders." + name);
            var entries = program.Layout.Groups[0].Entries;
            await Assert.That(entries.Select(entry => entry.Binding).SequenceEqual([.. field, .. extra])).IsTrue();
            await Assert.That(SdfUniformLayout.DeclaresHierarchy(program)).IsEqualTo(!grid);
            if (extra.Contains(18u))
                await Assert.That(entries.First(entry => entry.Binding == 18).Type).IsEqualTo(BindingResourceType.UnfilterableFloatTexture);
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
