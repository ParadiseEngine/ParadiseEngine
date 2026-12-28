namespace Paradise.Rendering.Pbr.Test;

/// <summary>Storage buffers each program binds a shader stage, counted from its reflected layout, against
/// WebGPU's default <c>maxStorageBuffersPerShaderStage</c>, which the renderer does not ask the device to raise.</summary>
/// <remarks>Dawn counts every storage binding of the pipeline layout a stage can see, read-only or not, whether or
/// not the stage reads it; the loader gives each entry its file's visibility, so the layout is what counts.</remarks>
public class StorageBufferBudgetTests
{
    private const int DefaultLimit = 8;

    private static IEnumerable<string> Programs() =>
        typeof(PbrRenderer).Assembly.GetManifestResourceNames()
            .Where(resource => resource.EndsWith(".reflection.json", StringComparison.Ordinal))
            .Select(resource => resource[..^".reflection.json".Length])
            .Order(StringComparer.Ordinal);

    private static int StorageBuffers(ShaderProgramDesc program, ShaderStage stage)
    {
        var count = 0;
        foreach (var group in program.Layout.Groups)
            foreach (var entry in group.Entries)
                if (entry.Type is BindingResourceType.StorageBuffer or BindingResourceType.ReadonlyStorageBuffer
                    && (entry.Visibility & stage) != 0)
                    count += (int)Math.Max(entry.Count, 1);
        return count;
    }

    [Test]
    public async Task every_program_stays_within_the_default_storage_buffers_a_stage()
    {
        var over = new List<string>();
        var programs = 0;
        foreach (var name in Programs())
        {
            var program = ShaderPrograms.Load(name);
            programs++;
            foreach (var stage in new[] { ShaderStage.Vertex, ShaderStage.Fragment, ShaderStage.Compute })
            {
                var count = StorageBuffers(program, stage);
                if (count > DefaultLimit) over.Add($"{name} {stage}: {count}");
            }
        }
        await Assert.That(programs).IsGreaterThan(40);
        await Assert.That(over).IsEmpty();
    }

    /// <summary>The probe trace is the program with the least room: the frame's lights and shadow views share one
    /// buffer, and the trace materials ride in the vertex buffer, so that it binds no more than the limit.</summary>
    [Test]
    public async Task the_probe_trace_binds_the_lights_within_the_limit()
    {
        var trace = ShaderPrograms.Load("Shaders.probeTrace");
        await Assert.That(StorageBuffers(trace, ShaderStage.Compute)).IsLessThanOrEqualTo(DefaultLimit);
        await Assert.That(ShaderPrograms.FindGroup(trace, 1).Entries.Any(entry => entry.Binding == 9)).IsTrue();
    }

    /// <summary>Every pass's program a surface shader generates, as reflected and under the layout its pipelines are
    /// built with, for each of this project's SlangSurfaceShader fixtures.</summary>
    [Test]
    public async Task every_program_a_surface_shader_generates_stays_within_the_default_storage_buffers_a_stage()
    {
        var backend = new ResourceTrackingRenderer();
        using var programs = new MaterialPrograms(backend);
        using var materials = new MaterialResourceCache(backend, programs.BuiltIn);
        var assembly = typeof(StorageBufferBudgetTests).Assembly;
        var surfaces = assembly.GetManifestResourceNames()
            .Where(resource => resource.EndsWith(".surface.json", StringComparison.Ordinal))
            .Select(resource => resource[..^".surface.json".Length])
            .Order(StringComparer.Ordinal)
            .ToArray();
        var over = new List<string>();
        var layouts = 0;
        foreach (var name in surfaces)
        {
            var surface = PbrSurfaceShader.Load(assembly, name);
            foreach (var program in new[] { surface.Main, surface.Depth, surface.Motion })
                foreach (var stage in new[] { ShaderStage.Vertex, ShaderStage.Fragment })
                    if (StorageBuffers(program, stage) > DefaultLimit) over.Add($"{program.Name} as reflected, {stage}");
            var programId = programs.RegisterSurface(materials, surface);
            foreach (var (pass, program) in programs.SurfaceLayouts(programId))
            {
                layouts++;
                foreach (var stage in new[] { ShaderStage.Vertex, ShaderStage.Fragment })
                {
                    var count = StorageBuffers(program, stage);
                    if (count > DefaultLimit) over.Add($"{name} {pass} {stage}: {count}");
                }
            }
        }
        await Assert.That(surfaces.Length).IsGreaterThanOrEqualTo(4);
        await Assert.That(layouts).IsEqualTo(surfaces.Length * 8);
        await Assert.That(over).IsEmpty();
    }

    /// <summary>A record program (#604) binds what the instanced scene program does and one storage buffer more, every
    /// material's record: eight a stage, the default limit, with none left for a material's own. It is drawn only where
    /// the backend has bindless tables, which no device held to WebGPU's limits has.</summary>
    [Test]
    public async Task a_record_program_binds_the_material_records_as_its_one_storage_buffer_more()
    {
        var instanced = ShaderPrograms.Load("Shaders.pbrInstanced");
        // The translucent variants have none (#605).
        var names = PbrMaterialVariants.All.Select(static info => info.RecordProgram).OfType<string>().Prepend(MaterialPrograms.RecordProgram).ToArray();
        foreach (var name in names)
        {
            var program = ShaderPrograms.Load(name);
            var records = ShaderPrograms.FindGroup(program, 2).Entries.Single(static entry => entry.Binding == 0);
            await Assert.That(records.Type).IsEqualTo(BindingResourceType.ReadonlyStorageBuffer).Because(name);
            foreach (var stage in new[] { ShaderStage.Vertex, ShaderStage.Fragment })
            {
                await Assert.That(StorageBuffers(program, stage)).IsEqualTo(StorageBuffers(instanced, stage) + 1).Because(name);
                await Assert.That(StorageBuffers(program, stage)).IsEqualTo(DefaultLimit).Because(name);
            }
        }
        await Assert.That(names.Length).IsEqualTo(6);
    }

    /// <summary>A custom instanced material program shares the built-in groups 0, 1 and 3 of the instanced program,
    /// and may add storage buffers of its own in group 2 only as far as these leave room.</summary>
    [Test]
    public async Task the_instanced_scene_program_leaves_a_custom_material_one_storage_buffer()
    {
        var instanced = ShaderPrograms.Load("Shaders.pbrInstanced");
        foreach (var stage in new[] { ShaderStage.Vertex, ShaderStage.Fragment })
            await Assert.That(StorageBuffers(instanced, stage)).IsLessThanOrEqualTo(DefaultLimit - 1);
    }
}
