namespace Paradise.Rendering.Pbr.Test;

/// <summary>Sampled textures each program binds a shader stage, counted from its reflected layout, against WebGPU's
/// default <c>maxSampledTexturesPerShaderStage</c>, which every program a scene cannot do without must fit (#571).</summary>
/// <remarks>As for <see cref="StorageBufferBudgetTests"/>, Dawn counts every sampled-texture binding of the pipeline layout
/// a stage can see, whether or not the stage samples it, so the layout is what counts. The stock scene programs bind 15:
/// a game's program has one texture of its own, which the extension textures of glTF's material models cannot take. Those
/// are in the extended variants (#578), which a material draws through only where the device allows more; every other
/// program stays at the default.</remarks>
public class SampledTextureBudgetTests
{
    private const int DefaultLimit = 16;

    /// <summary>The extended variants' textures: the scene programs' 15, the seven extension textures and the three of the
    /// material features.</summary>
    private const int ExtendedTextures = 25;

    /// <summary>What Dawn grants on D3D12, Vulkan and all but the oldest Metal devices (#578).</summary>
    private const int RaisedLimit = 48;

    private static bool IsExtended(ShaderProgramDesc program) =>
        program.UniformBlocks.Any(static block => block is { Group: 2, Binding: MaterialResourceCache.ReservedMaterialBindingStart });

    private static readonly ShaderStage[] s_stages = [ShaderStage.Vertex, ShaderStage.Fragment, ShaderStage.Compute];

    private static IEnumerable<string> Programs(System.Reflection.Assembly assembly) =>
        assembly.GetManifestResourceNames()
            .Where(resource => resource.EndsWith(".reflection.json", StringComparison.Ordinal))
            .Select(resource => resource[..^".reflection.json".Length])
            .Order(StringComparer.Ordinal);

    private static int SampledTextures(ShaderProgramDesc program, ShaderStage stage)
    {
        var count = 0;
        foreach (var group in program.Layout.Groups)
            foreach (var entry in group.Entries)
                if (entry.Type is BindingResourceType.SampledTexture or BindingResourceType.UnfilterableFloatTexture
                        or BindingResourceType.DepthTexture or BindingResourceType.DepthTextureArray
                        or BindingResourceType.MultisampledTexture or BindingResourceType.SampledTextureArray
                        or BindingResourceType.SampledTexture3D
                    && (entry.Visibility & stage) != 0)
                    count += (int)Math.Max(entry.Count, 1);
        return count;
    }

    [Test]
    public async Task every_program_of_the_engine_stays_within_the_default_sampled_textures_a_stage()
    {
        var over = new List<string>();
        var extended = new List<string>();
        var programs = 0;
        foreach (var name in Programs(typeof(PbrRenderer).Assembly))
        {
            var program = ShaderPrograms.Load(name);
            if (IsExtended(program))
            {
                extended.Add(name);
                continue;
            }
            programs++;
            foreach (var stage in s_stages)
            {
                var count = SampledTextures(program, stage);
                if (count > DefaultLimit) over.Add($"{name} {stage}: {count}");
            }
        }

        await Assert.That(programs).IsGreaterThan(40);
        await Assert.That(over).IsEmpty();
        await Assert.That(extended).IsEquivalentTo(["Shaders.pbrExtended", "Shaders.pbrInstancedExtended", "Shaders.pbrExtendedPlain",
            "Shaders.pbrInstancedExtendedPlain", "Shaders.pbrExtendedCoated", "Shaders.pbrInstancedExtendedCoated",
            "Shaders.pbrExtendedCoatedTranslucent", "Shaders.pbrInstancedExtendedCoatedTranslucent",
            "Shaders.pbrExtendedTranslucent", "Shaders.pbrInstancedExtendedTranslucent"]);
    }

    /// <summary>The translucent extended variants bind one more, the texture of KHR_materials_diffuse_transmission (#605); the
    /// translucent variants over the base bindings bind the scene programs' 15 and a block, so every device draws them.</summary>
    [Test]
    [Arguments("Shaders.pbrExtendedCoatedTranslucent", ExtendedTextures + 1)]
    [Arguments("Shaders.pbrInstancedExtendedCoatedTranslucent", ExtendedTextures + 1)]
    [Arguments("Shaders.pbrExtendedTranslucent", ExtendedTextures + 1)]
    [Arguments("Shaders.pbrInstancedExtendedTranslucent", ExtendedTextures + 1)]
    [Arguments("Shaders.pbrCoatedTranslucent", DefaultLimit - 1)]
    [Arguments("Shaders.pbrInstancedCoatedTranslucent", DefaultLimit - 1)]
    [Arguments("Shaders.pbrLayeredTranslucent", DefaultLimit - 1)]
    [Arguments("Shaders.pbrInstancedLayeredTranslucent", DefaultLimit - 1)]
    public async Task the_translucent_programs_bind_the_textures_of_the_programs_they_add_the_term_to_and_one_where_extended(string name, int textures)
    {
        var program = ShaderPrograms.Load(name);
        foreach (var stage in new[] { ShaderStage.Vertex, ShaderStage.Fragment })
            await Assert.That(SampledTextures(program, stage)).IsEqualTo(textures);
        await Assert.That(ShaderPrograms.SampledTexturesPerStage(program)).IsEqualTo((uint)textures);
    }

    /// <summary>The extended variants bind 25, which leaves a surface shader 23 textures of its own at Dawn's raised limit
    /// and 19 at the 44 Safari grants; the renderer counts them as this test does.</summary>
    [Test]
    [Arguments("Shaders.pbrExtended")]
    [Arguments("Shaders.pbrInstancedExtended")]
    [Arguments("Shaders.pbrExtendedPlain")]
    [Arguments("Shaders.pbrInstancedExtendedPlain")]
    [Arguments("Shaders.pbrExtendedCoated")]
    [Arguments("Shaders.pbrInstancedExtendedCoated")]
    public async Task the_extended_programs_leave_a_surface_shader_twenty_three_at_the_raised_limit(string name)
    {
        var program = ShaderPrograms.Load(name);
        foreach (var stage in new[] { ShaderStage.Vertex, ShaderStage.Fragment })
        {
            await Assert.That(SampledTextures(program, stage)).IsEqualTo(ExtendedTextures);
            await Assert.That(RaisedLimit - SampledTextures(program, stage)).IsEqualTo(23);
        }
        await Assert.That(ShaderPrograms.SampledTexturesPerStage(program)).IsEqualTo((uint)ExtendedTextures);
        await Assert.That(ShaderPrograms.SampledTexturesPerStage(ShaderPrograms.Load("Shaders.pbr"))).IsEqualTo(DefaultLimit - 1u);
    }

    /// <summary>The material's five, the shadow atlas, the decal atlas, the prepass normal and depth, the sky and DFG tables,
    /// ray-traced AO, the screen-space reflection and the two probe atlases: one under the limit, which is a game's.</summary>
    [Test]
    [Arguments("Shaders.pbr")]
    [Arguments("Shaders.pbrInstanced")]
    public async Task the_scene_programs_leave_a_game_program_one_sampled_texture(string name)
    {
        var program = ShaderPrograms.Load(name);
        foreach (var stage in new[] { ShaderStage.Vertex, ShaderStage.Fragment })
            await Assert.That(SampledTextures(program, stage)).IsEqualTo(DefaultLimit - 1);
    }

    /// <summary>The game programs of this project's fixtures that are drawn, each with its own texture where it has one.
    /// <c>parameterLayoutFixture</c>, which binds two of its own, is only reflected, never drawn.</summary>
    [Test]
    public async Task every_drawn_fixture_program_stays_within_the_default_sampled_textures_a_stage()
    {
        var over = new List<string>();
        var programs = 0;
        foreach (var name in Programs(typeof(SampledTextureBudgetTests).Assembly).Where(name => name != "Shaders.parameterLayoutFixture"))
        {
            var program = ShaderProgramLoader.Load(typeof(SampledTextureBudgetTests).Assembly, name);
            if (IsExtended(program)) continue;
            programs++;
            foreach (var stage in s_stages)
            {
                var count = SampledTextures(program, stage);
                if (count > DefaultLimit) over.Add($"{name} {stage}: {count}");
            }
        }

        await Assert.That(programs).IsGreaterThan(10);
        await Assert.That(over).IsEmpty();
    }

    /// <summary>Every pass's program a surface shader generates, under the layout its pipelines are built with, for each of
    /// this project's SlangSurfaceShader fixtures.</summary>
    [Test]
    public async Task every_program_a_surface_shader_generates_stays_within_the_default_sampled_textures_a_stage()
    {
        var backend = new ResourceTrackingRenderer();
        using var programs = new MaterialPrograms(backend);
        using var materials = new MaterialResourceCache(backend, programs.BuiltIn);
        var assembly = typeof(SampledTextureBudgetTests).Assembly;
        var surfaces = assembly.GetManifestResourceNames()
            .Where(resource => resource.EndsWith(".surface.json", StringComparison.Ordinal))
            .Select(resource => resource[..^".surface.json".Length])
            .Order(StringComparer.Ordinal)
            .ToArray();
        var over = new List<string>();
        var layouts = 0;
        foreach (var name in surfaces)
        {
            var programId = programs.RegisterSurface(materials, PbrSurfaceShader.Load(assembly, name));
            foreach (var (pass, program) in programs.SurfaceLayouts(programId))
            {
                layouts++;
                foreach (var stage in new[] { ShaderStage.Vertex, ShaderStage.Fragment })
                {
                    var count = SampledTextures(program, stage);
                    if (count > DefaultLimit) over.Add($"{name} {pass} {stage}: {count}");
                }
            }
        }

        foreach (var name in surfaces)
        {
            var programId = programs.RegisterSurface(materials, PbrSurfaceShader.Load(assembly, name));
            var own = SampledTextures(programs.SurfaceLayouts(programId).First().Program, ShaderStage.Fragment) - (DefaultLimit - 1);
            foreach (var (pass, program) in programs.VariantLayouts(programId, PbrMaterialVariant.Extended))
                foreach (var stage in new[] { ShaderStage.Vertex, ShaderStage.Fragment })
                    await Assert.That(SampledTextures(program, stage)).IsEqualTo(ExtendedTextures + own).Because($"{name} {pass}");
        }

        await Assert.That(surfaces.Length).IsGreaterThanOrEqualTo(4);
        await Assert.That(layouts).IsEqualTo(surfaces.Length * 8);
        await Assert.That(over).IsEmpty();
    }
}
