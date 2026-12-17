using System.Numerics;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>An alpha-masked material is cut out wherever the scene decides coverage, not only in the
/// colour pass: its shadow and its prepass depth follow its alpha (#410).</summary>
public class AlphaCutoutTests
{
    private const uint Size = 192;
    private static readonly Vector4 CardColor = new(0.9f, 0.3f, 0.2f, 1f);

    private static IReadbackRenderer? Backend()
    {
        try { return TestBackend.CreateHeadless(Size, Size); }
        catch (Exception ex) when (ex is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter available: {ex.Message}");
            return null;
        }
    }

    /// <summary>A white texture whose left half is opaque and right half fully transparent.</summary>
    private static CompressedTextureData HalfOpaque()
    {
        const int width = 64;
        var data = new byte[width * 4];
        for (var x = 0; x < width; x++)
        {
            data[x * 4] = data[x * 4 + 1] = data[x * 4 + 2] = 255;
            data[x * 4 + 3] = x < width / 2 ? (byte)255 : (byte)0;
        }
        return new CompressedTextureData(data, width, 1, TextureFormat.Rgba8UnormSrgb, 1, 1, 4,
            [new CompressedTextureMipLevel(width, 1, 0, data.Length, data.Length, 1, width, 1)]);
    }

    /// <summary>An upright card facing +Z from <paramref name="left"/> to <paramref name="right"/>, with
    /// u running 0..1 across the full card from x = -1 to x = 1.</summary>
    private static float[] Card(float left, float right)
    {
        float U(float x) => (x + 1f) / 2f;
        return
        [
            left, 0.2f, 0, 0, 0, 1, U(left), 1, 1, 0, 0, 1,
            right, 0.2f, 0, 0, 0, 1, U(right), 1, 1, 0, 0, 1,
            right, 1.8f, 0, 0, 0, 1, U(right), 0, 1, 0, 0, 1,
            left, 1.8f, 0, 0, 0, 1, U(left), 0, 1, 0, 0, 1,
        ];
    }

    private static PbrScene Scene(PbrRenderer pbr, PbrPrimitive card, bool instancing)
    {
        var (vertices, indices) = Procedural.UnitCube();
        var floor = pbr.Materials.AddDefaultMaterial(new Vector4(0.35f, 0.35f, 0.35f, 1), roughness: 1);
        var eye = new Vector3(0.8f, 1.8f, 3.2f);
        var scene = new PbrScene
        {
            Camera = new PbrCamera
            {
                Position = eye,
                View = PbrMath.LookAt(eye, new Vector3(0, 0.6f, -1), Vector3.UnitY),
                Projection = PbrMath.Perspective(MathF.PI / 3, 1, 0.1f, 100),
            },
            Ambient = new PbrAmbient { Sky = new Vector3(0.05f), Equator = new Vector3(0.05f), Ground = new Vector3(0.05f), Flat = true },
            Tonemap = new PbrTonemap { Mode = PbrTonemapMode.Linear },
            Ssao = new PbrSsao { Enabled = true, Intensity = 1f },
            Instancing = new PbrInstancing { Enabled = instancing },
        };
        scene.Instances.Add(new PbrInstance
        {
            Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, floor)]),
            Model = Matrix4x4.CreateScale(10, 0.1f, 10) * Matrix4x4.CreateTranslation(0, -0.05f, 0),
        });
        scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([card]) });
        scene.Lights.Add(new PbrLight
        {
            // From behind and to the left, so the card's shadow falls across the floor in view.
            Direction = Vector3.Normalize(new Vector3(-0.8f, 0.7f, -0.4f)),
            Intensity = 1.5f,
            CastsShadows = true,
        });
        return scene;
    }

    private static byte[] Capture(PbrRenderer pbr, IReadbackRenderer backend, PbrScene scene, string name)
    {
        pbr.RenderFrame(scene);
        var pixels = (byte[])backend.ReadbackColor(out var width, out var height).Clone();
        if (Environment.GetEnvironmentVariable("PARADISE_CUTOUT_ARTIFACTS") is { Length: > 0 } directory)
        {
            Directory.CreateDirectory(directory);
            using var output = File.Create(Path.Combine(directory, name + ".png"));
            PngWriter.Write(output, new ColorReadback(pixels, width, height), backend.ColorFormat);
        }
        return pixels;
    }

    private static int ChangedPixels(byte[] a, byte[] b) =>
        Enumerable.Range(0, a.Length / 4).Count(i => Math.Abs(a[i * 4] - b[i * 4]) +
            Math.Abs(a[i * 4 + 1] - b[i * 4 + 1]) + Math.Abs(a[i * 4 + 2] - b[i * 4 + 2]) > 12);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task a_cut_out_card_shades_shadows_and_occludes_like_the_geometry_of_its_opaque_half(bool instancing)
    {
        using var backend = Backend();
        if (backend is null) return;
        uint[] indices = [0, 1, 2, 0, 2, 3];

        using var halfGeometry = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var plain = halfGeometry.Materials.AddDefaultMaterial(CardColor, roughness: 1);
        var reference = Capture(halfGeometry, backend,
            Scene(halfGeometry, halfGeometry.UploadPrimitive(Card(-1, 0), indices, plain), instancing), $"half-{instancing}");

        using var cutout = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var masked = cutout.Materials.AddMaterial(
            new PbrMaterialDesc { AlphaMode = PbrAlphaMode.Mask, BaseColorFactor = CardColor, RoughnessFactor = 1 },
            new PbrMaterialTextures { BaseColor = HalfOpaque() });
        var maskedScene = Scene(cutout, cutout.UploadPrimitive(Card(-1, 1), indices, masked), instancing);
        var cut = Capture(cutout, backend, maskedScene, $"cutout-{instancing}");

        using var solid = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var opaque = solid.Materials.AddDefaultMaterial(CardColor, roughness: 1);
        var whole = Capture(solid, backend, Scene(solid, solid.UploadPrimitive(Card(-1, 1), indices, opaque), instancing), $"whole-{instancing}");

        await Assert.That(cutout.Materials.IsCutout(masked)).IsTrue();
        // A solid card differs across its right half and its shadow. Cut out in the colour pass alone,
        // its shadow and prepass footprint stay whole: over 1000 pixels. Only the seam at u = 0.5 may differ.
        await Assert.That(ChangedPixels(reference, whole)).IsGreaterThan(3000);
        await Assert.That(ChangedPixels(reference, cut)).IsLessThan(60);
    }

    /// <summary>The fixture program's card, masked by <see cref="HalfOpaque"/>, under a white tint: the image of a stock
    /// masked card wherever the passes agree on its coverage.</summary>
    private static byte[] CaptureCustom(IReadbackRenderer backend, bool stockCutout, bool instancing, out bool cutout)
    {
        var tint = backend.CreateBufferWithData<Vector4>(new BufferDesc("CutoutTint", 0, BufferUsage.Uniform), [Vector4.One]);
        try
        {
            using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
            var program = pbr.RegisterMaterialProgram(
                ShaderProgramLoader.Load(typeof(AlphaCutoutTests).Assembly, "Shaders.cutoutFixture"),
                new MaterialProgramOptions { StockAlphaCutout = stockCutout, InstancedVertexEntryPoint = "vertexMainInstanced" });
            var masked = pbr.Materials.AddMaterial(
                new PbrMaterialDesc { AlphaMode = PbrAlphaMode.Mask, BaseColorFactor = CardColor, RoughnessFactor = 1 },
                new PbrMaterialTextures { BaseColor = HalfOpaque() }, program, [BindGroupEntryDesc.ForBuffer(7, tint, 0, 16)]);
            cutout = pbr.Materials.IsCutout(masked);
            uint[] indices = [0, 1, 2, 0, 2, 3];
            return Capture(pbr, backend, Scene(pbr, pbr.UploadPrimitive(Card(-1, 1), indices, masked), instancing),
                $"custom-{stockCutout}-{instancing}");
        }
        finally
        {
            backend.DestroyBuffer(tint);
        }
    }

    /// <summary>A custom program's material group holds its own bindings, so the depth passes cannot bind it to the
    /// stock cutout pipelines; a program that promises the stock cutout is cut out there through its standard entries.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task a_custom_program_with_the_stock_cutout_shadows_and_occludes_like_a_stock_masked_card(bool instancing)
    {
        using var backend = Backend();
        if (backend is null) return;
        uint[] indices = [0, 1, 2, 0, 2, 3];

        using var halfGeometry = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var plain = halfGeometry.Materials.AddDefaultMaterial(CardColor, roughness: 1);
        var reference = Capture(halfGeometry, backend,
            Scene(halfGeometry, halfGeometry.UploadPrimitive(Card(-1, 0), indices, plain), instancing), $"custom-half-{instancing}");

        var promised = CaptureCustom(backend, stockCutout: true, instancing, out var promisedCutout);
        var unpromised = CaptureCustom(backend, stockCutout: false, instancing, out var unpromisedCutout);

        await Assert.That(promisedCutout).IsTrue();
        await Assert.That(unpromisedCutout).IsFalse();
        await Assert.That(ChangedPixels(reference, promised)).IsLessThan(60);
        // Without the promise the colour pass alone cuts the card out: its whole shadow and prepass footprint remain.
        await Assert.That(ChangedPixels(reference, unpromised)).IsGreaterThan(400);
    }

    [Test]
    public async Task only_stock_cutouts_cut_out_in_depth_passes()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);

        var masked = pbr.Materials.AddMaterial(new PbrMaterialDesc { AlphaMode = PbrAlphaMode.Mask });
        var opaque = pbr.Materials.AddMaterial(new PbrMaterialDesc());
        var blended = pbr.Materials.AddMaterial(new PbrMaterialDesc { AlphaMode = PbrAlphaMode.Blend });

        await Assert.That(pbr.Materials.IsCutout(masked)).IsTrue();
        await Assert.That(pbr.Materials.IsCutout(opaque)).IsFalse();
        await Assert.That(pbr.Materials.IsCutout(blended)).IsFalse();
        await Assert.That(new PbrMaterialDesc().AlphaCutoff).IsEqualTo(0.5f);

        var tint = backend.CreateBufferWithData<Vector4>(new BufferDesc("CutoutTint", 0, BufferUsage.Uniform), [Vector4.One]);
        var fixture = ShaderProgramLoader.Load(typeof(AlphaCutoutTests).Assembly, "Shaders.cutoutFixture");
        int Custom(bool stockCutout, PbrAlphaMode mode) => pbr.Materials.AddMaterial(new PbrMaterialDesc { AlphaMode = mode }, default,
            pbr.RegisterMaterialProgram(fixture,
                new MaterialProgramOptions { StockAlphaCutout = stockCutout, InstancedVertexEntryPoint = "vertexMainInstanced" }),
            [BindGroupEntryDesc.ForBuffer(7, tint, 0, 16)]);

        await Assert.That(pbr.Materials.IsCutout(Custom(stockCutout: false, PbrAlphaMode.Mask))).IsFalse();
        await Assert.That(pbr.Materials.IsCutout(Custom(stockCutout: true, PbrAlphaMode.Opaque))).IsFalse();
        await Assert.That(pbr.Materials.IsCutout(Custom(stockCutout: true, PbrAlphaMode.Blend))).IsFalse();

        // The depth passes bind the standard entries in the stock layout: a group of its own, released with the material.
        var groups = backend.BindGroups.Count;
        var promised = Custom(stockCutout: true, PbrAlphaMode.Mask);
        await Assert.That(pbr.Materials.IsCutout(promised)).IsTrue();
        await Assert.That(backend.BindGroups.Count).IsEqualTo(groups + 2);
        var depthGroup = backend.BindGroups[pbr.Materials.GetDepthBindGroup(promised)];
        await Assert.That(depthGroup.Entries.Length).IsEqualTo(MaterialResourceCache.StandardMaterialEntryCount);
        await Assert.That(depthGroup.Layout).IsEqualTo(backend.BindGroups[pbr.Materials.GetBindGroup(masked)].Layout);
        await Assert.That(backend.BindGroups[pbr.Materials.GetBindGroup(promised)].Entries.Length)
            .IsEqualTo(MaterialResourceCache.StandardMaterialEntryCount + 1);
        await Assert.That(pbr.Materials.GetDepthBindGroup(masked)).IsEqualTo(pbr.Materials.GetBindGroup(masked));
        await Assert.That(pbr.Materials.ReleaseMaterial(promised)).IsTrue();
        await Assert.That(backend.BindGroups.Count).IsEqualTo(groups);
    }

    /// <summary>A discard anywhere in a fragment shader may cost early depth testing, so the stock opaque
    /// pipelines of a material with no cutout use the entry without one; masked and blended pipelines
    /// keep the cutout, and the pipelines a frame binds follow its materials.</summary>
    [Test]
    public async Task only_masked_materials_keep_the_cutout_in_their_scene_pipelines()
    {
        var backend = new ResourceTrackingRenderer();
        using var programs = new MaterialPrograms(backend);
        string? Entry(PipelineHandle pipeline) => backend.PipelineFragmentEntry[pipeline];

        await Assert.That(Entry(programs.Get(0, BlendMode.Opaque, default, masked: false))).IsEqualTo(MaterialPrograms.UnmaskedEntry);
        await Assert.That(Entry(programs.Get(0, BlendMode.Opaque, default, masked: true))).IsEqualTo("fragmentMain");
        await Assert.That(Entry(programs.GetSkinned(BlendMode.Opaque, default, masked: false))).IsEqualTo(MaterialPrograms.UnmaskedEntry);
        await Assert.That(Entry(programs.GetSkinned(BlendMode.Opaque, default, masked: true))).IsEqualTo("fragmentMain");
        await Assert.That(Entry(programs.GetInstancedPipeline(0, false, BlendMode.Opaque, default, masked: false))).IsEqualTo(MaterialPrograms.UnmaskedEntry);
        await Assert.That(Entry(programs.GetInstancedPipeline(0, false, BlendMode.Opaque, default, masked: true))).IsEqualTo("fragmentMain");
        // Blending keeps the cutout (a masked material with transmission blends), as one pipeline either way.
        var blended = programs.Get(0, BlendMode.AlphaBlend, default, masked: false);
        await Assert.That(Entry(blended)).IsEqualTo("fragmentMain");
        await Assert.That(programs.Get(0, BlendMode.AlphaBlend, default, masked: true)).IsEqualTo(blended);

        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        var (vertices, indices) = Procedural.UnitCube();
        var scene = new PbrScene();
        foreach (var material in new[]
        {
            pbr.Materials.AddMaterial(new PbrMaterialDesc { AlphaMode = PbrAlphaMode.Mask }),
            pbr.Materials.AddMaterial(new PbrMaterialDesc()),
        })
        {
            var mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, material)]);
            for (var i = 0; i < 3; i++)
                scene.Instances.Add(new PbrInstance { Mesh = mesh, Model = Matrix4x4.CreateTranslation(i * 2f, 0, -6) });
        }
        var before = backend.PipelineFragmentEntry.Keys.ToHashSet();
        pbr.RenderFrame(scene);
        var created = backend.PipelineFragmentEntry.Where(entry => !before.Contains(entry.Key)).Select(entry => entry.Value).ToList();
        await Assert.That(created).Contains(MaterialPrograms.UnmaskedEntry);
        await Assert.That(created).Contains("fragmentMain");
    }

    /// <summary>A fragment its mask cuts out is discarded before it is lit (shadePbrCoreMasked), where a discard
    /// ahead of the lighting seam keeps paying for the lighting: the two draw the same image.</summary>
    [Test]
    public async Task a_cutout_made_in_the_lighting_seam_draws_what_a_discard_ahead_of_it_draws()
    {
        using var backend = Backend();
        if (backend is null) return;
        uint[] indices = [0, 1, 2, 0, 2, 3];

        byte[] Masked(string fixture)
        {
            using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
            var program = pbr.RegisterMaterialProgram(ShaderProgramLoader.Load(typeof(AlphaCutoutTests).Assembly, fixture));
            var masked = pbr.Materials.AddMaterial(
                new PbrMaterialDesc { AlphaMode = PbrAlphaMode.Mask, BaseColorFactor = CardColor, RoughnessFactor = 1 },
                new PbrMaterialTextures { BaseColor = HalfOpaque() }, program);
            return Capture(pbr, backend, Scene(pbr, pbr.UploadPrimitive(Card(-1, 1), indices, masked), instancing: false), fixture);
        }

        var ahead = Masked("Shaders.surfaceFixture");
        var seam = Masked("Shaders.maskedCoreFixture");

        using var solid = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var opaque = solid.Materials.AddDefaultMaterial(CardColor, roughness: 1);
        var whole = Capture(solid, backend, Scene(solid, solid.UploadPrimitive(Card(-1, 1), indices, opaque), instancing: false), "seam-whole");

        await Assert.That(seam.AsSpan().SequenceEqual(ahead)).IsTrue();
        await Assert.That(ChangedPixels(whole, seam)).IsGreaterThan(1000);
    }
}
