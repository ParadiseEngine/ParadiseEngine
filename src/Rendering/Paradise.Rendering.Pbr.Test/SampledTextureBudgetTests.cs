namespace Paradise.Rendering.Pbr.Test;

/// <summary>Sampled textures each program binds a shader stage, counted from its reflected layout, against WebGPU's
/// default <c>maxSampledTexturesPerShaderStage</c>, which the renderer does not ask the device to raise (#571).</summary>
/// <remarks>As for <see cref="StorageBufferBudgetTests"/>, Dawn counts every sampled-texture binding of the pipeline layout
/// a stage can see, whether or not the stage samples it, so the layout is what counts. The stock scene programs bind 15:
/// a game's program has one texture of its own, which the extension textures of glTF's material models cannot take.</remarks>
public class SampledTextureBudgetTests
{
    private const int DefaultLimit = 16;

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
        var programs = 0;
        foreach (var name in Programs(typeof(PbrRenderer).Assembly))
        {
            var program = ShaderPrograms.Load(name);
            programs++;
            foreach (var stage in s_stages)
            {
                var count = SampledTextures(program, stage);
                if (count > DefaultLimit) over.Add($"{name} {stage}: {count}");
            }
        }

        await Assert.That(programs).IsGreaterThan(40);
        await Assert.That(over).IsEmpty();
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

        await Assert.That(surfaces.Length).IsGreaterThanOrEqualTo(4);
        await Assert.That(layouts).IsEqualTo(surfaces.Length * 8);
        await Assert.That(over).IsEmpty();
    }
}
