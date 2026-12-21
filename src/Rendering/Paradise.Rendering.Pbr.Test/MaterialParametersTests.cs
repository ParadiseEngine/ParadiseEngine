using System.Numerics;
using System.Runtime.InteropServices;
using Paradise.Rendering.Graph;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>A generated parameters type (LavaFixtureParameters, from Shaders/lavaFixture.slang) as a material's owner of its
/// own bindings: registration, the layout check, uploads and lifetime.</summary>
public class MaterialParametersTests
{
    private static PbrMaterialDesc Material() => new() { Name = "lava" };

    private sealed class Fixture : IDisposable
    {
        public Fixture()
        {
            Programs = new MaterialPrograms(Renderer);
            Materials = new MaterialResourceCache(Renderer, Programs.BuiltIn);
            Program = Programs.Register(Materials, LavaFixtureParameters.LoadProgram(), "vertexMain", "fragmentMain");
        }

        public ResourceTrackingRenderer Renderer { get; } = new();
        public MaterialPrograms Programs { get; }
        public MaterialResourceCache Materials { get; }
        public int Program { get; }

        public BindGroupEntryDesc[] Entries(int material) => Renderer.BindGroups[Materials.GetBindGroup(material)].Entries.ToArray();

        public void Dispose()
        {
            Materials.Dispose();
            Programs.Dispose();
        }
    }

    private static float FloatAt(byte[] bytes, uint offset) => BitConverter.ToSingle(bytes, (int)offset);

    [Test]
    public async Task a_material_binds_its_parameters_block_texture_and_sampler_and_takes_their_values()
    {
        using var fixture = new Fixture();
        var lava = new LavaFixtureParameters { Tint = new Vector3(1, 0.5f, 0.25f), Flow = 0.75f };
        var id = fixture.Materials.AddMaterial(Material(), default, fixture.Program, lava);

        var entries = fixture.Entries(id);
        await Assert.That(entries.Length).IsEqualTo(10);
        await Assert.That(entries[7].Binding).IsEqualTo(7u);
        await Assert.That(entries[7].Size).IsEqualTo(64ul);
        // Unset, the texture is the cache's white and the sampler the material sampler.
        await Assert.That(entries[8].Texture).IsEqualTo(entries[1].Texture);
        await Assert.That(entries[9].Sampler).IsEqualTo(entries[2].Sampler);
        var bytes = fixture.Renderer.BufferData[entries[7].Buffer];
        await Assert.That(FloatAt(bytes, 0)).IsEqualTo(1f);
        await Assert.That(FloatAt(bytes, 4)).IsEqualTo(0.5f);
        await Assert.That(FloatAt(bytes, 12)).IsEqualTo(0.75f);
        await Assert.That(lava.IsAttached).IsTrue();
        await Assert.That(lava.MaterialId).IsEqualTo(id);
    }

    [Test]
    public async Task a_change_reaches_the_buffer_at_the_next_upload_and_not_before()
    {
        using var fixture = new Fixture();
        var lava = new LavaFixtureParameters();
        var id = fixture.Materials.AddMaterial(Material(), default, fixture.Program, lava);
        var buffer = fixture.Entries(id)[7].Buffer;
        var group = fixture.Materials.GetBindGroup(id);

        lava.Flow = 0.25f;
        lava.Glow = 1;
        lava.SetBands(1, new Vector4(0, 1, 0, 0));
        await Assert.That(FloatAt(fixture.Renderer.BufferData[buffer], 12)).IsEqualTo(0.5f);
        fixture.Materials.UploadParameters();
        var bytes = fixture.Renderer.BufferData[buffer];
        await Assert.That(FloatAt(bytes, 12)).IsEqualTo(0.25f);
        await Assert.That(BitConverter.ToUInt32(bytes, 16)).IsEqualTo(1u);
        await Assert.That(FloatAt(bytes, 52)).IsEqualTo(1f);
        // Values travel through the buffer: the group stays.
        await Assert.That(fixture.Materials.GetBindGroup(id)).IsEqualTo(group);
    }

    [Test]
    public async Task a_texture_or_sampler_change_rebuilds_the_group_at_the_next_upload()
    {
        using var fixture = new Fixture();
        var lava = new LavaFixtureParameters();
        var id = fixture.Materials.AddMaterial(Material(), default, fixture.Program, lava);
        var original = fixture.Materials.GetBindGroup(id);
        var desc = new TextureDesc("noise", 4, 4, 1, 1, 1, TextureDimension.D2, TextureFormat.Rgba8Unorm, TextureUsage.TextureBinding);
        var noise = fixture.Renderer.CreateTexture(in desc);
        var sampler = fixture.Renderer.CreateSampler(new SamplerDesc("nearest", SamplerAddressMode.ClampToEdge, SamplerAddressMode.ClampToEdge,
            SamplerAddressMode.ClampToEdge, SamplerFilterMode.Nearest, SamplerFilterMode.Nearest, SamplerFilterMode.Nearest));

        lava.LavaNoise = MaterialTexture.Of(noise, in desc);
        lava.LavaSampler = sampler;
        await Assert.That(fixture.Materials.GetBindGroup(id)).IsEqualTo(original);
        fixture.Materials.UploadParameters();
        var entries = fixture.Entries(id);
        await Assert.That(entries[8].Texture).IsEqualTo(noise);
        await Assert.That(entries[9].Sampler).IsEqualTo(sampler);
        await Assert.That(fixture.Renderer.BindGroups.ContainsKey(original)).IsFalse();

        // The same texture again changes nothing.
        var rebuilt = fixture.Materials.GetBindGroup(id);
        lava.LavaNoise = MaterialTexture.Of(noise, in desc);
        fixture.Materials.UploadParameters();
        await Assert.That(fixture.Materials.GetBindGroup(id)).IsEqualTo(rebuilt);

        fixture.Materials.ReleaseMaterial(id);
        fixture.Renderer.DestroyTexture(noise);
        fixture.Renderer.DestroySampler(sampler);
    }

    [Test]
    public async Task releasing_the_material_releases_the_parameters_buffer_and_frees_the_parameters()
    {
        using var fixture = new Fixture();
        var lava = new LavaFixtureParameters();
        var first = fixture.Materials.AddMaterial(Material(), default, fixture.Program, lava);
        var buffer = fixture.Entries(first)[7].Buffer;
        await Assert.That(() => fixture.Materials.AddMaterial(Material(), default, fixture.Program, lava))
            .Throws<InvalidOperationException>().WithMessageContaining("already belong to material");

        lava.Flow = 0.1f;
        await Assert.That(fixture.Materials.ReleaseMaterial(first)).IsTrue();
        await Assert.That(fixture.Renderer.DestroyedBuffers[buffer]).IsEqualTo(1);
        await Assert.That(lava.IsAttached).IsFalse();
        await Assert.That(lava.MaterialId).IsEqualTo(-1);
        // The change queued before the release is dropped with the material.
        fixture.Materials.UploadParameters();

        lava.Flow = 0.9f;
        var second = fixture.Materials.AddMaterial(Material(), default, fixture.Program, lava);
        await Assert.That(FloatAt(fixture.Renderer.BufferData[fixture.Entries(second)[7].Buffer], 12)).IsEqualTo(0.9f);

        // Disposing the cache releases it too.
        var live = fixture.Entries(second)[7].Buffer;
        fixture.Materials.Dispose();
        await Assert.That(fixture.Renderer.DestroyedBuffers[live]).IsEqualTo(1);
        await Assert.That(lava.IsAttached).IsFalse();
    }

    [Test]
    public async Task a_failed_material_releases_the_parameters_buffer_and_leaves_them_free()
    {
        using var fixture = new Fixture();
        var lava = new LavaFixtureParameters();
        var before = fixture.Renderer.ResourceCount;
        fixture.Renderer.FailNextBindGroup = true;
        await Assert.That(() => fixture.Materials.AddMaterial(Material(), default, fixture.Program, lava)).Throws<InvalidOperationException>();
        await Assert.That(fixture.Renderer.ResourceCount).IsEqualTo(before);
        await Assert.That(lava.IsAttached).IsFalse();
        await Assert.That(fixture.Materials.MaterialCount).IsEqualTo(0);
        fixture.Materials.AddMaterial(Material(), default, fixture.Program, lava);
        await Assert.That(lava.IsAttached).IsTrue();
    }

    [Test]
    public async Task a_layout_the_program_no_longer_reflects_is_refused_naming_the_field()
    {
        using var fixture = new Fixture();
        var current = LavaFixtureParameters.LoadProgram();
        LavaFixtureParameters.ParameterLayout.Verify(current);

        // The shader renamed 'flow' since the type was generated.
        var renamed = Reflected(current, field => field.Name == "flow" ? field with { Name = "speed" } : field);
        var program = fixture.Programs.Register(fixture.Materials, renamed, "vertexMain", "fragmentMain");
        await Assert.That(() => fixture.Materials.AddMaterial(Material(), default, program, new LavaFixtureParameters()))
            .Throws<InvalidOperationException>().WithMessageContaining("field 'speed'");

        // Or moved it.
        var moved = Reflected(current, field => field.Name == "flow" ? field with { Offset = 16 } : field);
        await Assert.That(() => LavaFixtureParameters.ParameterLayout.Verify(moved))
            .Throws<InvalidOperationException>().WithMessageContaining("'flow'@12+4, but the program reflects 'flow'@16+4");

        // A program without the texture binding the type sets.
        var withoutTexture = current with
        {
            Layout = current.Layout with
            {
                Groups = [.. current.Layout.Groups.Select(group => group.GroupIndex == 2
                    ? group with { Entries = [.. group.Entries.Where(entry => entry.Binding != 8)] } : group)],
            },
        };
        await Assert.That(() => LavaFixtureParameters.ParameterLayout.Verify(withoutTexture))
            .Throws<InvalidOperationException>().WithMessageContaining("LavaNoise ('lavaNoise')");

        // Another program's parameters.
        await Assert.That(() => ParameterLayoutFixtureParameters.ParameterLayout.Verify(current))
            .Throws<InvalidOperationException>();
        await Assert.That(fixture.Materials.MaterialCount).IsEqualTo(0);
    }

    private static ShaderProgramDesc Reflected(ShaderProgramDesc program, Func<UniformFieldDesc, UniformFieldDesc> change) => program with
    {
        UniformBlocks = [.. program.UniformBlocks.Select(block => block.Group == 2 && block.Binding == 7
            ? block with { Fields = [.. block.Fields.Select(change)] } : block)],
    };

    [Test]
    public async Task bindings_the_parameters_set_cannot_come_from_extra_entries_too()
    {
        using var fixture = new Fixture();
        var buffer = fixture.Renderer.CreateBuffer(new BufferDesc("external", 64, BufferUsage.Uniform));
        await Assert.That(() => fixture.Materials.AddMaterial(Material(), default, fixture.Program, new LavaFixtureParameters(),
            [BindGroupEntryDesc.ForBuffer(7, buffer, 0, 64)])).Throws<ArgumentException>().WithMessageContaining("LavaFixtureParameters");

        var id = fixture.Materials.AddMaterial(Material(), default, fixture.Program, new LavaFixtureParameters());
        await Assert.That(() => fixture.Materials.UpdateExtraEntry(id, BindGroupEntryDesc.ForBuffer(7, buffer, 0, 64)))
            .Throws<ArgumentException>().WithMessageContaining("belongs to its LavaFixtureParameters");
        // A stock material has no parameters to take.
        await Assert.That(() => fixture.Materials.AddMaterial(Material(), default, 0, new LavaFixtureParameters()))
            .Throws<ArgumentException>();
        fixture.Renderer.DestroyBuffer(buffer);
    }

    [Test]
    public async Task an_unset_texture_can_follow_a_frame_target_and_refuses_a_texture_while_it_does()
    {
        var renderer = new ResourceTrackingRenderer();
        using var targets = new GraphTextureRegistry(renderer);
        using var programs = new MaterialPrograms(renderer);
        using var materials = new MaterialResourceCache(renderer, programs.BuiltIn, 16, targets);
        var program = programs.Register(materials, RefractionFixtureParameters.LoadProgram(), "vertexMain", "fragmentMain");
        var target = new TextureDesc(null, 4, 4, 1, 1, 1, TextureDimension.D2, TextureFormat.Rgba8Unorm,
            TextureUsage.TextureBinding | TextureUsage.RenderAttachment);
        targets.Ensure("capture", target);
        var refraction = new RefractionFixtureParameters();
        var id = materials.AddMaterial(Material(), default, program, refraction, [], [new MaterialTarget(7, "capture")]);
        BindGroupEntryDesc Bound() => renderer.BindGroups[materials.GetBindGroup(id)].Entries.ToArray()[7];
        await Assert.That(Bound().View).IsEqualTo(targets.View("capture"));
        var followed = materials.TargetsOf(id).ToArray();
        await Assert.That(followed).IsEquivalentTo(["capture"]);

        var desc = new TextureDesc("still", 4, 4, 1, 1, 1, TextureDimension.D2, TextureFormat.Rgba8Unorm, TextureUsage.TextureBinding);
        var still = renderer.CreateTexture(in desc);
        await Assert.That(() => refraction.SceneColorTexture = MaterialTexture.Of(still, in desc))
            .Throws<InvalidOperationException>().WithMessageContaining("RefractionFixtureParameters.SceneColorTexture ('sceneColorTexture')");
        targets.Ensure("capture", target with { Width = 8 });
        materials.ResolveTargets();
        materials.UploadParameters();
        await Assert.That(Bound().View).IsEqualTo(targets.View("capture"));

        // Released, the texture is the parameters' to set again; set, a target cannot bind it too.
        materials.ReleaseMaterial(id);
        refraction.SceneColorTexture = MaterialTexture.Of(still, in desc);
        await Assert.That(() => materials.AddMaterial(Material(), default, program, refraction, [], [new MaterialTarget(7, "capture")]))
            .Throws<ArgumentException>().WithMessageContaining("which is set");
        id = materials.AddMaterial(Material(), default, program, refraction);
        await Assert.That(Bound().Texture).IsEqualTo(still);
        await Assert.That(materials.TargetsOf(id).Length).IsEqualTo(0);
        materials.ReleaseMaterial(id);
        renderer.DestroyTexture(still);
    }

    [Test]
    public async Task values_outside_a_declared_range_and_unfit_textures_are_refused_by_name()
    {
        var lava = new LavaFixtureParameters();
        await Assert.That(lava.Tint).IsEqualTo(new Vector3(1, 0.3f, 0.1f));
        await Assert.That(lava.Flow).IsEqualTo(0.5f);
        await Assert.That(() => lava.Flow = 1.5f).Throws<ArgumentOutOfRangeException>().WithMessageContaining("LavaFixtureParameters.Flow");
        await Assert.That(() => lava.Flow = float.NaN).Throws<ArgumentOutOfRangeException>();
        await Assert.That(lava.Flow).IsEqualTo(0.5f);
        lava.Flow = 1f;

        var volume = new TextureDesc("volume", 4, 4, 4, 1, 1, TextureDimension.D3, TextureFormat.Rgba8Unorm, TextureUsage.TextureBinding);
        var precise = new TextureDesc("precise", 4, 4, 1, 1, 1, TextureDimension.D2, TextureFormat.Rgba32Float, TextureUsage.TextureBinding);
        await Assert.That(() => lava.LavaNoise = MaterialTexture.Of(new TextureHandle(1, 1), in volume))
            .Throws<ArgumentException>().WithMessageContaining("LavaFixtureParameters.LavaNoise ('lavaNoise'");
        await Assert.That(() => lava.LavaNoise = MaterialTexture.Of(new TextureHandle(1, 1), in precise))
            .Throws<ArgumentException>().WithMessageContaining("Rgba32Float");
        await Assert.That(lava.LavaNoise.IsSet).IsFalse();

        var layout = new ParameterLayoutFixtureParameters();
        await Assert.That(layout.Steps).IsEqualTo(3);
        await Assert.That(() => layout.Steps = 6).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => layout.Steps = -3).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => layout.Count = 11).Throws<ArgumentOutOfRangeException>();
        layout.Steps = -2;
        layout.Count = 10;
        var single = new TextureDesc("single", 4, 4, 1, 1, 1, TextureDimension.D2, TextureFormat.Rgba8Unorm, TextureUsage.TextureBinding);
        var layers = single with { DepthOrArrayLayers = 4 };
        layout.Layers = MaterialTexture.Of(new TextureHandle(2, 1), in layers);
        layout.Volume = MaterialTexture.Of(new TextureHandle(3, 1), in volume);
        await Assert.That(() => layout.Layers = MaterialTexture.Of(new TextureHandle(4, 1), in single))
            .Throws<ArgumentException>().WithMessageContaining("ParameterLayoutFixtureParameters.Layers");
    }

    [Test]
    public async Task a_texture_with_no_default_must_be_set_before_the_material_is_made()
    {
        var renderer = new ResourceTrackingRenderer();
        using var programs = new MaterialPrograms(renderer);
        using var materials = new MaterialResourceCache(renderer, programs.BuiltIn);
        var program = programs.Register(materials, ParameterLayoutFixtureParameters.LoadProgram(), "vertexMain", "fragmentMain");
        var parameters = new ParameterLayoutFixtureParameters();
        var before = renderer.ResourceCount;
        await Assert.That(() => materials.AddMaterial(Material(), default, program, parameters))
            .Throws<InvalidOperationException>().WithMessageContaining("ParameterLayoutFixtureParameters.Layers ('layers'");
        await Assert.That(renderer.ResourceCount).IsEqualTo(before);

        var layers = new TextureDesc("layers", 4, 4, 2, 1, 1, TextureDimension.D2, TextureFormat.Rgba8Unorm, TextureUsage.TextureBinding);
        var volume = new TextureDesc("volume", 4, 4, 4, 1, 1, TextureDimension.D3, TextureFormat.Rgba8Unorm, TextureUsage.TextureBinding);
        parameters.Layers = MaterialTexture.Of(renderer.CreateTexture(in layers), in layers);
        parameters.Volume = MaterialTexture.Of(renderer.CreateTexture(in volume), in volume);
        var id = materials.AddMaterial(Material(), default, program, parameters);
        var entries = renderer.BindGroups[materials.GetBindGroup(id)].Entries.ToArray();
        await Assert.That(entries.Select(entry => entry.Binding)).IsEquivalentTo(Enumerable.Range(0, 12).Select(binding => (uint)binding));
        await Assert.That(entries[8].Size).IsEqualTo(16ul);
        await Assert.That(BitConverter.ToSingle(renderer.BufferData[entries[8].Buffer], 4)).IsEqualTo(0.5f);
    }

    [Test]
    public async Task setting_properties_and_uploading_every_frame_allocates_nothing()
    {
        using var fixture = new Fixture();
        var lava = new LavaFixtureParameters();
        fixture.Materials.AddMaterial(Material(), default, fixture.Program, lava);
        var other = new LavaFixtureParameters();
        fixture.Materials.AddMaterial(Material(), default, fixture.Program, other);

        void Frame(int frame)
        {
            lava.Flow = frame % 10 * 0.1f;
            lava.Tint = new Vector3(frame, 1, 2);
            lava.Glow = (uint)(frame % 2);
            lava.SetBands(frame % LavaFixtureParameters.BandsLength, new Vector4(frame));
            other.Flow = 0.5f;
            fixture.Materials.UploadParameters();
        }

        for (var frame = 0; frame < 16; frame++) Frame(frame);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var frame = 0; frame < 1000; frame++) Frame(frame);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        await Assert.That(allocated).IsEqualTo(0L);
    }

    private static IReadbackRenderer? Backend(uint size)
    {
        try { return TestBackend.CreateHeadless(size, size); }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter: {error.Message}");
            return null;
        }
    }

    [Test]
    public async Task the_image_changes_as_the_parameters_say()
    {
        const uint size = 64;
        using var backend = Backend(size);
        if (backend is null) return;
        var black = new TextureDesc("Black", 1, 1, 1, 1, 1, TextureDimension.D2, TextureFormat.Rgba8Unorm,
            TextureUsage.TextureBinding | TextureUsage.CopyDst);
        var noise = backend.CreateTexture(in black);
        backend.WriteTexture(noise, 0, [0, 0, 0, 255], 4, 1, 1, 1);
        TestBackend.PushValidationScope(backend);
        var bgra = backend.ColorFormat is TextureFormat.Bgra8Unorm or TextureFormat.Bgra8UnormSrgb;
        using (var pbr = new PbrRenderer(backend, new FeatureSwitches(), size, size))
        {
            var program = pbr.RegisterMaterialProgram(LavaFixtureParameters.LoadProgram());
            var lava = new LavaFixtureParameters { Flow = 0 };
            var material = pbr.Materials.AddMaterial(
                new PbrMaterialDesc { Name = "lava", BaseColorFactor = new Vector4(0.2f, 0.2f, 0.2f, 1) }, default, program, lava);
            var (vertices, indices) = Procedural.UnitCube();
            var eye = new Vector3(0, 1.5f, 3);
            var scene = new PbrScene
            {
                Camera = new PbrCamera
                {
                    View = PbrMath.LookAt(eye, Vector3.Zero, Vector3.UnitY),
                    Position = eye,
                    Projection = PbrMath.Perspective(1f, 1f, 0.1f, 30f),
                },
                Ambient = new PbrAmbient { Sky = new Vector3(0.5f), Flat = true },
            };
            scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, material)]) });

            Vector3 Mean()
            {
                pbr.RenderFrame(scene);
                var pixels = backend.ReadbackColor(out _, out _);
                var sum = Vector3.Zero;
                for (var i = 0; i < pixels.Length; i += 4)
                    sum += new Vector3(pixels[i + (bgra ? 2 : 0)], pixels[i + 1], pixels[i + (bgra ? 0 : 2)]);
                return sum / (pixels.Length / 4);
            }

            var dark = Mean();
            lava.Tint = new Vector3(1, 0, 0);
            lava.Flow = 1;
            var red = Mean();
            lava.Tint = new Vector3(0, 0, 1);
            var blue = Mean();
            lava.Flow = 0;
            lava.Glow = 1;
            lava.SetBands(1, new Vector4(0, 1, 0, 0));
            var green = Mean();
            // The emission is the tint times the noise texture: black turns it off again.
            lava.Glow = 0;
            lava.Flow = 1;
            lava.Tint = new Vector3(1, 0, 0);
            lava.LavaNoise = MaterialTexture.Of(noise, in black);
            var masked = Mean();
            pbr.Materials.ReleaseMaterial(material);

            await Assert.That(TestBackend.PopValidationScope(backend)).IsEqualTo(string.Empty);
            await Assert.That(red.X).IsGreaterThan(dark.X + 10);
            await Assert.That(MathF.Abs(red.Z - dark.Z)).IsLessThan(3f);
            await Assert.That(blue.Z).IsGreaterThan(dark.Z + 10);
            await Assert.That(MathF.Abs(blue.X - dark.X)).IsLessThan(3f);
            await Assert.That(green.Y).IsGreaterThan(dark.Y + 10);
            await Assert.That(MathF.Abs(green.X - dark.X)).IsLessThan(3f);
            await Assert.That(Vector3.Distance(masked, dark)).IsLessThan(2f);
        }

        backend.DestroyTexture(noise);
    }

    [Test]
    public async Task the_generated_layout_matches_the_compilers_byte_for_byte()
    {
        var program = ParameterLayoutFixtureParameters.LoadProgram();
        ParameterLayoutFixtureParameters.ParameterLayout.Verify(program);
        var reflected = program.UniformBlocks.Single(block => block.Group == 2 && block.Binding == 7);
        uint At(string field) => reflected.Fields.Single(candidate => candidate.Name == field).Offset;
        await Assert.That(Marshal.SizeOf<ParameterLayoutFixtureParameters.LayoutMaterialGpu>()).IsEqualTo((int)reflected.SizeBytes);
        await Assert.That(Marshal.SizeOf<ParameterLayoutFixtureParameters.LayoutExtraGpu>()).IsEqualTo(16);

        var frame = new Matrix4x4(1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16);
        var ripple = new ParameterLayoutFixtureParameters.RippleGpu { Direction = new Vector2(1, 2), Amplitude = 3, Active = 1 };
        var parameters = new ParameterLayoutFixtureParameters
        {
            Scale = 1.5f,
            Mode = -3,
            Flags = 7,
            Enabled = 1,
            Offset = new Vector2(4, 5),
            Tint = new Vector3(6, 7, 8),
            Color = new Vector4(9, 10, 11, 12),
            Frame = frame,
            Ripple = ripple,
            Steps = 4,
            Count = 9,
        };
        parameters.SetPalette(2, new Vector4(13, 14, 15, 16));
        parameters.SetWeights(1, 17);
        parameters.SetAxes(1, new Vector3(18, 19, 20));
        parameters.SetSwitches(1, 1);
        parameters.SetRipples(1, ripple with { Amplitude = 21 });
        var bytes = parameters.Block(0).ToArray();

        await Assert.That(FloatAt(bytes, At("scale"))).IsEqualTo(1.5f);
        await Assert.That(BitConverter.ToInt32(bytes, (int)At("mode"))).IsEqualTo(-3);
        await Assert.That(BitConverter.ToUInt32(bytes, (int)At("flags"))).IsEqualTo(7u);
        await Assert.That(BitConverter.ToUInt32(bytes, (int)At("enabled"))).IsEqualTo(1u);
        await Assert.That(FloatAt(bytes, At("offset") + 4)).IsEqualTo(5f);
        await Assert.That(FloatAt(bytes, At("tint") + 8)).IsEqualTo(8f);
        await Assert.That(FloatAt(bytes, At("color") + 12)).IsEqualTo(12f);
        // A float4x4 holds the matrix as System.Numerics lays it out, the engine's convention (DrawUniformsGpu).
        await Assert.That(MemoryMarshal.Read<Matrix4x4>(bytes.AsSpan((int)At("frame")))).IsEqualTo(frame);
        await Assert.That(FloatAt(bytes, At("ripple") + 8)).IsEqualTo(3f);
        await Assert.That(BitConverter.ToUInt32(bytes, (int)At("ripple") + 12)).IsEqualTo(1u);
        await Assert.That(FloatAt(bytes, At("palette") + 2 * 16 + 12)).IsEqualTo(16f);
        // Uniform arrays of scalars and float3 have a 16-byte stride.
        await Assert.That(FloatAt(bytes, At("weights") + 16)).IsEqualTo(17f);
        await Assert.That(FloatAt(bytes, At("axes") + 16 + 8)).IsEqualTo(20f);
        await Assert.That(BitConverter.ToUInt32(bytes, (int)At("switches") + 16)).IsEqualTo(1u);
        await Assert.That(FloatAt(bytes, At("ripples") + 16 + 8)).IsEqualTo(21f);
        await Assert.That(BitConverter.ToInt32(bytes, (int)At("steps"))).IsEqualTo(4);
        await Assert.That(BitConverter.ToUInt32(bytes, (int)At("count"))).IsEqualTo(9u);
        await Assert.That(parameters.GetWeights(1)).IsEqualTo(17f);
        await Assert.That(parameters.GetSwitches(0)).IsEqualTo(0u);
        await Assert.That(() => parameters.GetPalette(3)).Throws<IndexOutOfRangeException>();

        var extra = parameters.Block(1).ToArray();
        await Assert.That(MemoryMarshal.Read<Vector4>(extra)).IsEqualTo(new Vector4(0.25f, 0.5f, 0.75f, 1));
        var steps = ParameterLayoutFixtureParameters.ParameterLayout.Blocks[0].Fields.Single(field => field.Name == "steps");
        await Assert.That((steps.Minimum, steps.Maximum)).IsEqualTo(((double?)-2, (double?)5));
        await Assert.That(steps.Default).IsEquivalentTo([3.0]);
    }
}
