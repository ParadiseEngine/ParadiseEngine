using System.Numerics;
using Paradise.Rendering.ShaderReload;
using Paradise.Rendering.Vulkan;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>Material records on the GPU-driven path (#604): where the backend has bindless tables, the main pass reads
/// each instance's material from one table, draws what the bind groups draw, byte for byte, in a number of multi-draws
/// that does not grow with the materials, and takes a freed slot again only after the frames that could read it.</summary>
/// <remarks>On the Vulkan backend whatever backend the suite runs on, since no other has the tables; skipped without it.</remarks>
[NotInParallel]
public class MaterialRecordTests
{
    private const uint Size = 128;

    private static IReadbackRenderer? CreateOrSkip()
    {
        VulkanRenderer backend;
        try
        {
            backend = GpuRequirement.Accept(VulkanRenderer.CreateHeadless(new VulkanRendererOptions(), Size, Size));
        }
        catch (Exception error) when (error is VulkanUnavailableException or DllNotFoundException)
        {
            // A run on the Vulkan backend needs its device; a run on Dawn may be on a machine that has none.
            if (TestBackend.IsVulkan) GpuRequirement.Skip($"No Vulkan device: {error.Message}");
            else Skip.Test($"No Vulkan 1.3 device: {error.Message}");
            return null;
        }
        if (backend.SupportsBindless && backend.SupportsMultiDrawIndirect) return backend;
        backend.Dispose();
        Skip.Test("This device has no bindless tables or no multi-draw.");
        return null;
    }

    /// <summary>A 4x4 texture of one colour, a little different in each texel so that two are never one upload.</summary>
    private static CompressedTextureData Texture(int seed, TextureFormat format = TextureFormat.Rgba8Unorm)
    {
        var data = new byte[4 * 4 * 4];
        for (var texel = 0; texel < 16; texel++)
        {
            data[texel * 4] = (byte)(60 + seed * 53 % 180 + texel);
            data[texel * 4 + 1] = (byte)(60 + seed * 97 % 180 + texel);
            data[texel * 4 + 2] = (byte)(60 + seed * 31 % 180 + texel);
            data[texel * 4 + 3] = 255;
        }
        return new CompressedTextureData(data, 4, 4, format, 1, 1, 4, [new CompressedTextureMipLevel(4, 4, 0, data.Length, 16, 4, 4, 4)]);
    }

    private static PbrMaterialRecords Switch(bool records) => records ? PbrMaterialRecords.On : PbrMaterialRecords.Off;

    private static Vector4 Color(int seed) => new(0.25f + seed * 37 % 60 / 100f, 0.25f + seed * 59 % 60 / 100f, 0.25f + seed * 83 % 60 / 100f, 1f);

    /// <summary>The kinds of material the stock programs and a surface shader draw through a variant of their own.</summary>
    private static readonly (string Name, PbrMaterialVariant Variant, bool Surface)[] s_kinds =
    [
        ("base", PbrMaterialVariant.Base, false),
        ("coated", PbrMaterialVariant.Coated, false),
        ("layered", PbrMaterialVariant.Layered, false),
        ("extended plain", PbrMaterialVariant.ExtendedPlain, false),
        ("extended coated", PbrMaterialVariant.ExtendedCoated, false),
        ("extended", PbrMaterialVariant.Extended, false),
        ("triplanar", PbrMaterialVariant.ExtendedPlain, false),
        ("surface", PbrMaterialVariant.Base, true),
        ("surface, layered", PbrMaterialVariant.Layered, true),
        ("surface, extended", PbrMaterialVariant.Extended, true),
    ];

    private static int AddMaterial(PbrRenderer pbr, int kind, int seed, int surfaceProgram)
    {
        var desc = new PbrMaterialDesc
        {
            Name = $"{s_kinds[kind].Name} {seed}",
            BaseColorFactor = Color(seed),
            RoughnessFactor = 0.35f + seed % 5 * 0.1f,
            MetallicFactor = seed % 3 * 0.3f,
        };
        var textures = new PbrMaterialTextures { BaseColor = Texture(seed, TextureFormat.Rgba8UnormSrgb) };
        switch (kind)
        {
            case 1:
                desc = desc with { Clearcoat = new PbrClearcoat { Factor = 0.8f, RoughnessFactor = 0.2f } };
                break;
            case 2:
                desc = desc with { Sheen = new PbrSheen { ColorFactor = new Vector3(0.6f, 0.3f, 0.5f), RoughnessFactor = 0.5f } };
                break;
            case 3:
                desc = desc with { Detail = new PbrDetail { UvTransform = PbrUvTransform.Identity with { Scale = new Vector2(3f) }, ColorStrength = 0.6f } };
                textures = textures with { DetailColor = Texture(seed + 1000, TextureFormat.Rgba8UnormSrgb) };
                break;
            case 4:
                desc = desc with { Clearcoat = new PbrClearcoat { Factor = 1f, RoughnessFactor = 0.4f } };
                textures = textures with { Clearcoat = Texture(seed + 2000) };
                break;
            case 5:
                desc = desc with { Sheen = new PbrSheen { ColorFactor = new Vector3(0.7f), RoughnessFactor = 0.6f } };
                textures = textures with { Sheen = Texture(seed + 3000), Emissive = Texture(seed + 3500, TextureFormat.Rgba8UnormSrgb) };
                desc = desc with { EmissiveFactor = new Vector3(0.2f) };
                break;
            case 6:
                desc = desc with { Triplanar = new PbrTriplanar { Scale = 0.7f } };
                break;
            case 7:
                desc = desc with { ProcColorA = new Vector3(0.1f, 0.3f, 0.05f) };
                textures = textures with { Emissive = Texture(seed + 4000, TextureFormat.Rgba8UnormSrgb) };
                break;
            case 8:
                desc = desc with { Sheen = new PbrSheen { ColorFactor = new Vector3(0.4f, 0.6f, 0.2f), RoughnessFactor = 0.4f }, ProcColorA = new Vector3(0.2f, 0f, 0.1f) };
                break;
            case 9:
                desc = desc with { Detail = new PbrDetail { ColorStrength = 0.5f }, ProcColorA = new Vector3(0f, 0.1f, 0.3f) };
                textures = textures with { DetailColor = Texture(seed + 5000, TextureFormat.Rgba8UnormSrgb), Emissive = Texture(seed + 5500, TextureFormat.Rgba8UnormSrgb) };
                break;
        }
        return pbr.Materials.AddMaterial(desc, textures, s_kinds[kind].Surface ? surfaceProgram : 0);
    }

    /// <summary>A lit GPU-driven scene whose camera sees a grid of <paramref name="columns"/> by <paramref name="rows"/> cubes.</summary>
    private static PbrScene EmptyScene(bool occlusion, int columns, int rows)
    {
        var reach = MathF.Max(rows, columns * 0.75f);
        var eye = new Vector3(0f, reach * 1.1f + 3f, reach * 0.9f + 2f);
        var scene = new PbrScene
        {
            Camera = new PbrCamera
            {
                View = PbrMath.LookAt(eye, new Vector3(0f, 0f, -rows * 0.45f), Vector3.UnitY), Position = eye,
                Projection = PbrMath.Perspective(0.9f, 1f, 0.1f, 80f),
            },
            Visibility = new PbrVisibility { GpuDriven = true, OcclusionEnabled = occlusion },
            Bloom = new PbrBloom { Enabled = false },
            Tonemap = new PbrTonemap { Mode = PbrTonemapMode.Linear },
            ClearColor = new ColorRgba(0.02f, 0.02f, 0.03f, 1f),
        };
        scene.Lights.Add(new PbrLight { Type = PbrLightType.Directional, Direction = Vector3.Normalize(new Vector3(0.3f, 1f, 0.5f)), Intensity = 2.5f, CastsShadows = true });
        return scene;
    }

    private static Matrix4x4 Place(int index, int columns) =>
        Matrix4x4.CreateRotationY(index * 0.41f) * Matrix4x4.CreateScale(index % 7 == 3 ? -0.45f : 0.45f, 0.45f, 0.45f)
        * Matrix4x4.CreateTranslation((index % columns - (columns - 1) * 0.5f) * 1.15f, 0f, -(index / columns) * 1.15f);

    private sealed record Drawn(byte[] Image, PbrRunCounts MainRuns, long MainCalls, long PrimeCalls, int Records, PbrMaterialVariant[] Variants);

    /// <summary>Every kind of material, <paramref name="perKind"/> of each on a cube of its own, drawn GPU-driven with the
    /// materials read from records or from their bind groups.</summary>
    private static Drawn DrawKinds(IReadbackRenderer backend, bool records, bool occlusion, int perKind)
    {
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var surface = pbr.RegisterSurfaceShader(PbrSurfaceShader.Load(typeof(MaterialRecordTests).Assembly, "Shaders.recordSurface"));
        var (vertices, indices) = Procedural.UnitCube();
        var columns = s_kinds.Length;
        var scene = EmptyScene(occlusion, columns, perKind);
        scene.Visibility.MaterialRecords = Switch(records);
        var variants = new PbrMaterialVariant[s_kinds.Length];
        for (var row = 0; row < perKind; row++)
        {
            for (var kind = 0; kind < s_kinds.Length; kind++)
            {
                var material = AddMaterial(pbr, kind, row * s_kinds.Length + kind, surface);
                variants[kind] = pbr.Materials.VariantOf(material);
                scene.Instances.Add(new PbrInstance
                {
                    Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, material)]),
                    Model = Place(row * columns + kind, columns),
                });
            }
        }
        for (var frame = 0; frame < 3; frame++) GpuDrivenTests.Render(backend, pbr, scene);
        var report = pbr.LastPathReport;
        return new Drawn(backend.ReadbackColor(out _, out _).ToArray(), report.Runs(PbrGeometryPass.Main),
            report.Draws(PbrGeometryPass.Main, PbrDrawPath.GpuDriven).Calls, report.Draws(PbrGeometryPass.DepthPrime, PbrDrawPath.GpuDriven).Calls,
            pbr.Materials.Records?.RecordCount ?? 0, variants);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task records_draw_what_bind_groups_draw_for_every_stock_variant_and_a_surface_shader(bool occlusion)
    {
        using var backend = CreateOrSkip();
        if (backend is null) return;
        const int perKind = 3;
        var bound = DrawKinds(backend, records: false, occlusion, perKind);
        var read = DrawKinds(backend, records: true, occlusion, perKind);

        for (var kind = 0; kind < s_kinds.Length; kind++)
            await Assert.That(read.Variants[kind]).IsEqualTo(s_kinds[kind].Variant).Because(s_kinds[kind].Name);
        await Assert.That(read.Records).IsEqualTo(s_kinds.Length * perKind);
        // Every material is read from its record, so nothing ends a run but a program or a winding.
        await Assert.That(read.MainRuns.MaterialBreaks).IsEqualTo(0);
        await Assert.That(bound.MainRuns.MaterialBreaks).IsGreaterThanOrEqualTo(s_kinds.Length);
        await Assert.That(read.MainCalls).IsLessThan(bound.MainCalls);
        await Assert.That(bound.Image.Count(value => value > 40)).IsGreaterThan(bound.Image.Length / 8);
        GpuDrivenTests.AssertNearlySame(bound.Image, read.Image, tolerance: 0, allowed: 0);
    }

    /// <summary>Forty-eight cubes over <paramref name="materials"/> base materials, each cube a primitive of its own.</summary>
    private static (PbrRunCounts Runs, long MainCalls, long PrimeCalls, byte[] Image) DrawMaterials(IReadbackRenderer backend, int materials, bool records)
    {
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var (vertices, indices) = Procedural.UnitCube();
        var ids = Enumerable.Range(0, materials).Select(seed => AddMaterial(pbr, 0, seed, 0)).ToArray();
        var scene = EmptyScene(occlusion: false, 8, 6);
        scene.Visibility.MaterialRecords = Switch(records);
        for (var i = 0; i < 48; i++)
            scene.Instances.Add(new PbrInstance
            {
                Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, ids[i % materials])]),
                Model = Matrix4x4.CreateScale(0.45f) * Matrix4x4.CreateTranslation((i % 8 - 3.5f) * 1.15f, 0f, -(i / 8) * 1.15f),
            });
        for (var frame = 0; frame < 2; frame++) GpuDrivenTests.Render(backend, pbr, scene);
        var report = pbr.LastPathReport;
        return (report.Runs(PbrGeometryPass.Main), report.Draws(PbrGeometryPass.Main, PbrDrawPath.GpuDriven).Calls,
            report.Draws(PbrGeometryPass.DepthPrime, PbrDrawPath.GpuDriven).Calls, backend.ReadbackColor(out _, out _).ToArray());
    }

    [Test]
    public async Task the_multi_draws_of_a_scene_do_not_grow_with_its_materials()
    {
        using var backend = CreateOrSkip();
        if (backend is null) return;
        var one = DrawMaterials(backend, 1, records: true);
        var few = DrawMaterials(backend, 6, records: true);
        var many = DrawMaterials(backend, 48, records: true);
        var bound = DrawMaterials(backend, 48, records: false);

        await Assert.That(many.MainCalls).IsEqualTo(one.MainCalls);
        await Assert.That(few.MainCalls).IsEqualTo(one.MainCalls);
        await Assert.That(many.Runs.Runs).IsEqualTo(one.Runs.Runs);
        await Assert.That(many.Runs.MaterialBreaks).IsEqualTo(0);
        // Every pass that draws by count draws a segment a call, and a segment no longer ends with a material.
        await Assert.That(many.PrimeCalls).IsEqualTo(one.PrimeCalls);
        // The bind groups' path draws a call a material, there and in the main pass.
        await Assert.That(bound.MainCalls).IsGreaterThanOrEqualTo(48);
        await Assert.That(bound.Runs.MaterialBreaks).IsGreaterThanOrEqualTo(47);
        if (backend.SupportsMultiDrawIndirectCount) await Assert.That(bound.PrimeCalls).IsGreaterThanOrEqualTo(48);
        GpuDrivenTests.AssertNearlySame(bound.Image, many.Image, tolerance: 0, allowed: 0);
    }

    /// <summary>Twenty-four cubes of base and coated materials under <paramref name="decals"/> hard-edged decals projected
    /// down onto them, drawn GPU-driven; the materials' records in use, and the frame.</summary>
    private static (int Records, int MaterialBreaks, byte[] Image) DrawDecals(
        IReadbackRenderer backend, int decals, bool records, bool lightCulling)
    {
        var switches = new FeatureSwitches();
        switches.Set(PbrFeatures.LightCulling.Id, lightCulling);
        using var pbr = new PbrRenderer(backend, switches, Size, Size) { DecalBudget = PbrDecals.MaxDecals };
        var (vertices, indices) = Procedural.UnitCube();
        var scene = EmptyScene(occlusion: false, 6, 4);
        scene.Visibility.MaterialRecords = Switch(records);
        for (var i = 0; i < 24; i++)
            scene.Instances.Add(new PbrInstance
            {
                Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, AddMaterial(pbr, i % 2, i, 0))]),
                Model = Matrix4x4.CreateScale(0.45f) * Matrix4x4.CreateTranslation((i % 6 - 2.5f) * 1.15f, 0f, -(i / 6) * 1.15f),
            });
        var tints = Enumerable.Range(0, 4).Select(m => new PbrDecalMaterial { Color = new Vector4(m % 2, m / 2, 1f - m / 3f, 0.8f) }).ToArray();
        var side = Math.Max((int)MathF.Ceiling(MathF.Sqrt(decals)), 1);
        for (var i = 0; i < decals; i++)
            scene.Decals.Volumes.Add(new PbrDecal
            {
                Material = tints[i % tints.Length],
                Model = Matrix4x4.CreateScale(7.5f / side * 1.6f, 5f / side * 1.6f, 1f) * Matrix4x4.CreateRotationX(-MathF.PI / 2f)
                    * Matrix4x4.CreateRotationY(i * 0.7f)
                    * Matrix4x4.CreateTranslation(((i % side + 0.5f) / side - 0.5f) * 7.5f, 0.2f, ((i / side + 0.5f) / side - 0.5f) * 5f - 1.7f),
                Order = i * 7 % 5,
                EdgeFade = 0f,
                DepthFade = 0f,
            });
        for (var frame = 0; frame < 2; frame++) GpuDrivenTests.Render(backend, pbr, scene);
        return (pbr.Materials.Records?.RecordCount ?? 0, pbr.LastPathReport.Runs(PbrGeometryPass.Main).MaterialBreaks,
            backend.ReadbackColor(out _, out _).ToArray());
    }

    /// <summary>The record programs are scene programs too, compiled from the headers the bound ones are: they walk the
    /// decals of the fragment's froxel (#621), from the masks and, past 64 decals, the lists, and draw what the bind
    /// groups' programs draw and what a frame without the light grid, walking every decal, draws.</summary>
    [Test]
    [Arguments(40)]
    [Arguments(200)]
    public async Task records_draw_the_decals_of_a_froxel_as_bind_groups_do(int decals)
    {
        using var backend = CreateOrSkip();
        if (backend is null) return;
        var bare = DrawDecals(backend, 0, records: true, lightCulling: true);
        var read = DrawDecals(backend, decals, records: true, lightCulling: true);
        var bound = DrawDecals(backend, decals, records: false, lightCulling: true);
        var walked = DrawDecals(backend, decals, records: true, lightCulling: false);

        await Assert.That(read.Records).IsEqualTo(24);
        await Assert.That(read.MaterialBreaks).IsEqualTo(0);
        await Assert.That(bound.MaterialBreaks).IsGreaterThanOrEqualTo(20);
        await Assert.That(read.Image.Zip(bare.Image).Count(pair => pair.First != pair.Second)).IsGreaterThan(1000);
        GpuDrivenTests.AssertNearlySame(bound.Image, read.Image, tolerance: 0, allowed: 0);
        GpuDrivenTests.AssertNearlySame(walked.Image, read.Image, tolerance: 0, allowed: 0);
    }

    /// <summary>Two renderers draw the same scene frame by frame, one from records and one from bind groups, while three
    /// materials with textures of their own leave it and three join it every frame.</summary>
    [Test]
    public async Task materials_added_and_removed_over_many_frames_leak_no_slot_and_show_no_stale_texture()
    {
        using var backend = CreateOrSkip();
        if (backend is null) return;
        const int live = 24;
        const int churn = 3;
        const int frames = 40;
        using var read = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        using var bound = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var (vertices, indices) = Procedural.UnitCube();
        var sceneRead = EmptyScene(occlusion: false, 6, 4);
        var sceneBound = EmptyScene(occlusion: false, 6, 4);
        sceneRead.Visibility.MaterialRecords = PbrMaterialRecords.On;
        sceneBound.Visibility.MaterialRecords = PbrMaterialRecords.Off;
        var places = new Queue<(int Place, int Read, PbrInstance ReadInstance, int Bound, PbrInstance BoundInstance)>();
        var seed = 0;
        var table = default(MaterialTable);
        var releasedAt = new Dictionary<int, int>();
        var earliestReuse = int.MaxValue;
        var distinct = new HashSet<int>();

        void Add(int place, int frame)
        {
            PbrInstance Into(PbrRenderer pbr, PbrScene scene, out int material)
            {
                material = AddMaterial(pbr, 0, seed, 0);
                var instance = new PbrInstance
                {
                    Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, material)]),
                    Model = Matrix4x4.CreateScale(0.45f) * Matrix4x4.CreateTranslation((place % 6 - 2.5f) * 1.15f, 0f, -(place / 6) * 1.15f),
                };
                scene.Instances.Add(instance);
                return instance;
            }
            var readInstance = Into(read, sceneRead, out var readMaterial);
            var boundInstance = Into(bound, sceneBound, out var boundMaterial);
            seed++;
            var record = read.Materials.RecordOf(readMaterial);
            distinct.Add(record);
            if (releasedAt.Remove(record, out var released)) earliestReuse = Math.Min(earliestReuse, frame - released);
            places.Enqueue((place, readMaterial, readInstance, boundMaterial, boundInstance));
        }

        void Remove(PbrRenderer pbr, PbrScene scene, PbrInstance instance, int material)
        {
            scene.Instances.Remove(instance);
            pbr.ReleasePrimitive(instance.Mesh.Primitives[0]);
            pbr.Materials.ReleaseMaterial(material);
        }

        for (var place = 0; place < live; place++) Add(place, 0);
        table = read.Materials.Records!;
        await Assert.That(bound.Materials.Records!.RecordCount).IsEqualTo(live);
        for (var frame = 1; frame <= frames; frame++)
        {
            for (var i = 0; i < churn; i++)
            {
                var (place, readMaterial, readInstance, boundMaterial, boundInstance) = places.Dequeue();
                releasedAt[read.Materials.RecordOf(readMaterial)] = frame;
                Remove(read, sceneRead, readInstance, readMaterial);
                Remove(bound, sceneBound, boundInstance, boundMaterial);
                Add(place, frame);
            }
            GpuDrivenTests.Render(backend, read, sceneRead);
            var fromRecords = backend.ReadbackColor(out _, out _).ToArray();
            GpuDrivenTests.Render(backend, bound, sceneBound);
            var fromGroups = backend.ReadbackColor(out _, out _).ToArray();
            if (!fromRecords.AsSpan().SequenceEqual(fromGroups))
                Assert.Fail($"Frame {frame} drawn from records differs from the one drawn from bind groups.");
            if (frame == frames) await Assert.That(fromGroups.Count(value => value > 40)).IsGreaterThan(fromGroups.Length / 8);
        }

        // Each frame submits once, so a record released before frame f is free again for the materials of frame f + 4.
        await Assert.That(earliestReuse).IsEqualTo(RetiringSlots.ReuseDelayFrames);
        await Assert.That(table.RecordCount).IsEqualTo(live);
        await Assert.That(table.RecordHighWater).IsEqualTo(live + churn * RetiringSlots.ReuseDelayFrames);
        await Assert.That(distinct.Count).IsEqualTo(table.RecordHighWater);
        // The white texture, the flat normal map and each material's base color.
        await Assert.That(table.TextureCount).IsEqualTo(2 + live);
        await Assert.That(table.TextureHighWater).IsEqualTo(2 + live + churn * RetiringSlots.ReuseDelayFrames);
        await Assert.That(read.LastPathReport.Runs(PbrGeometryPass.Main).MaterialBreaks).IsEqualTo(0);
    }

    [Test]
    public async Task a_material_past_the_table_keeps_its_bind_group_and_draws_beside_the_records()
    {
        using var backend = CreateOrSkip();
        if (backend is null) return;
        byte[] Draw(bool records, out int withRecord, out PbrRunCounts runs, out PbrPathReport report)
        {
            using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
            var ids = Enumerable.Range(0, PbrRenderer.MaxMaterialRecords + 4)
                .Select(seed => pbr.Materials.AddMaterial(new PbrMaterialDesc { BaseColorFactor = Color(seed), RoughnessFactor = 0.5f }))
                .ToArray();
            withRecord = ids.Count(id => pbr.Materials.RecordOf(id) >= 0);
            var (vertices, indices) = Procedural.UnitCube();
            var scene = EmptyScene(occlusion: false, 4, 2);
            scene.Visibility.MaterialRecords = Switch(records);
            // The last four of the table, and the four past it.
            for (var i = 0; i < 8; i++)
                scene.Instances.Add(new PbrInstance
                {
                    Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, ids[PbrRenderer.MaxMaterialRecords - 4 + i])]),
                    Model = Matrix4x4.CreateScale(0.45f) * Matrix4x4.CreateTranslation((i % 4 - 1.5f) * 1.15f, 0f, -(i / 4) * 1.15f),
                });
            for (var frame = 0; frame < 2; frame++) GpuDrivenTests.Render(backend, pbr, scene);
            report = pbr.LastPathReport;
            runs = report.Runs(PbrGeometryPass.Main);
            return backend.ReadbackColor(out _, out _).ToArray();
        }

        var bound = Draw(records: false, out _, out var boundRuns, out var boundReport);
        var read = Draw(records: true, out var withRecord, out var readRuns, out var readReport);
        await Assert.That(withRecord).IsEqualTo(PbrRenderer.MaxMaterialRecords);
        await Assert.That(readReport.Records(PbrRecordReason.None)).IsEqualTo(new PbrRecordCounts(4, 4));
        await Assert.That(readReport.Records(PbrRecordReason.TableFull)).IsEqualTo(new PbrRecordCounts(4, 4));
        await Assert.That(boundReport.Records(PbrRecordReason.RecordsOff)).IsEqualTo(new PbrRecordCounts(8, 8));
        // Four materials in one run from their records, then, through another pipeline, a run for each of the four that
        // bind a group.
        await Assert.That(readRuns.Runs).IsEqualTo(5);
        await Assert.That(readRuns.PipelineBreaks).IsEqualTo(1);
        await Assert.That(readRuns.MaterialBreaks).IsEqualTo(3);
        await Assert.That(boundRuns.MaterialBreaks).IsEqualTo(7);
        GpuDrivenTests.AssertNearlySame(bound, read, tolerance: 0, allowed: 0);
    }

    private static byte[] RenderAndRead(IReadbackRenderer backend, PbrRenderer pbr, PbrScene scene, int frames = 1)
    {
        for (var frame = 0; frame < frames; frame++) GpuDrivenTests.Render(backend, pbr, scene);
        return backend.ReadbackColor(out _, out _).ToArray();
    }

    [Test]
    public async Task automatic_reads_records_from_the_threshold_up_and_decides_when_the_groups_form()
    {
        using var backend = CreateOrSkip();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var (vertices, indices) = Procedural.UnitCube();
        var scene = EmptyScene(occlusion: false, 4, 2);
        await Assert.That(scene.Visibility.MaterialRecords).IsEqualTo(PbrMaterialRecords.Automatic);
        await Assert.That(scene.Visibility.MaterialRecordThreshold).IsEqualTo(PbrVisibility.DefaultMaterialRecordThreshold);
        scene.Visibility.MaterialRecordThreshold = 4;
        void Add(int index) => scene.Instances.Add(new PbrInstance
        {
            Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, AddMaterial(pbr, 0, index, 0))]),
            Model = Matrix4x4.CreateScale(0.45f) * Matrix4x4.CreateTranslation((index % 4 - 1.5f) * 1.15f, 0f, -(index / 4) * 1.15f),
        });
        var groups = pbr.Pipeline.Find<GpuDrivenFeature>()!.Scene;

        for (var i = 0; i < 3; i++) Add(i);
        RenderAndRead(backend, pbr, scene, frames: 2);
        var report = pbr.LastPathReport;
        await Assert.That(report.MaterialRecords).IsFalse();
        await Assert.That(report.Records(PbrRecordReason.BelowThreshold)).IsEqualTo(new PbrRecordCounts(3, 3));
        await Assert.That(report.Records(PbrRecordReason.None)).IsEqualTo(default(PbrRecordCounts));
        await Assert.That(report.Runs(PbrGeometryPass.Main).MaterialBreaks).IsEqualTo(2);

        // A frame that changes no group decides nothing.
        var rebuilds = groups.GroupRebuilds;
        RenderAndRead(backend, pbr, scene);
        await Assert.That(groups.GroupRebuilds).IsEqualTo(rebuilds);

        // The fourth material reaches the threshold when the groups form with it.
        Add(3);
        var fromRecords = RenderAndRead(backend, pbr, scene, frames: 2);
        report = pbr.LastPathReport;
        await Assert.That(report.MaterialRecords).IsTrue();
        await Assert.That(report.Records(PbrRecordReason.None)).IsEqualTo(new PbrRecordCounts(4, 4));
        await Assert.That(report.Records(PbrRecordReason.BelowThreshold)).IsEqualTo(default(PbrRecordCounts));
        await Assert.That(report.Runs(PbrGeometryPass.Main).MaterialBreaks).IsEqualTo(0);
        await Assert.That(fromRecords.Count(value => value > 40)).IsGreaterThan(fromRecords.Length / 16);

        // A change of the decision has the groups form again, once.
        scene.Visibility.MaterialRecordThreshold = 5;
        rebuilds = groups.GroupRebuilds;
        var below = RenderAndRead(backend, pbr, scene, frames: 2);
        await Assert.That(groups.GroupRebuilds).IsEqualTo(rebuilds + 1);
        report = pbr.LastPathReport;
        await Assert.That(report.Records(PbrRecordReason.BelowThreshold)).IsEqualTo(new PbrRecordCounts(4, 4));
        await Assert.That(report.Runs(PbrGeometryPass.Main).MaterialBreaks).IsEqualTo(3);
        GpuDrivenTests.AssertNearlySame(fromRecords, below, tolerance: 0, allowed: 0);

        scene.Visibility.MaterialRecords = PbrMaterialRecords.On;
        var on = RenderAndRead(backend, pbr, scene);
        await Assert.That(pbr.LastPathReport.Records(PbrRecordReason.None)).IsEqualTo(new PbrRecordCounts(4, 4));
        GpuDrivenTests.AssertNearlySame(fromRecords, on, tolerance: 0, allowed: 0);

        scene.Visibility.MaterialRecords = PbrMaterialRecords.Off;
        var off = RenderAndRead(backend, pbr, scene);
        report = pbr.LastPathReport;
        await Assert.That(report.MaterialRecords).IsFalse();
        await Assert.That(report.Records(PbrRecordReason.RecordsOff)).IsEqualTo(new PbrRecordCounts(4, 4));
        GpuDrivenTests.AssertNearlySame(fromRecords, off, tolerance: 0, allowed: 0);
    }

    /// <summary>A texture of the backend's own for a parameters type to bind, which its caller destroys.</summary>
    private static MaterialTexture OwnTexture(IRenderer backend, int seed, out TextureHandle handle)
    {
        var desc = new TextureDesc($"Own[{seed}]", 4, 4, 1, 1, 1, TextureDimension.D2, TextureFormat.Rgba8Unorm,
            TextureUsage.TextureBinding | TextureUsage.CopyDst);
        handle = backend.CreateTexture(in desc);
        backend.WriteTexture(handle, 0, Texture(seed + 7000).Data, 16, 4, 4, 4);
        return MaterialTexture.Of(handle, in desc);
    }

    /// <summary>The values of the <paramref name="seed"/>th material of <c>glowSurface</c>: every field of its block, and its
    /// texture, one of <paramref name="maps"/>, for three in four.</summary>
    private static GlowSurfaceParameters Glow(int seed, MaterialTexture[] maps) => new()
    {
        Tint = new Vector3(0.2f + seed % 4 * 0.2f, 0.9f - seed % 3 * 0.3f, 0.3f + seed % 5 * 0.15f),
        Gain = 0.4f + seed % 3 * 0.3f,
        Tiling = new Vector2(1f + seed % 2, 1f + seed % 3),
        Rim = new Vector4(0.05f * (seed % 4), 0.1f, 0.02f * (seed % 5), 0f),
        GlowMap = seed % 4 == 3 ? default : maps[seed % maps.Length],
    };

    /// <summary>A material of <c>glowSurface</c> that draws through its base, layered or extended variant by <paramref name="seed"/>.</summary>
    private static int AddGlow(PbrRenderer pbr, int program, int seed, GlowSurfaceParameters glow)
    {
        var desc = new PbrMaterialDesc
        {
            Name = $"glow {seed}", BaseColorFactor = Color(seed), RoughnessFactor = 0.4f + seed % 4 * 0.1f, ProcColorA = new Vector3(0.5f, 0.2f, 0.1f),
        };
        var textures = new PbrMaterialTextures { BaseColor = Texture(seed, TextureFormat.Rgba8UnormSrgb) };
        switch (seed % 3)
        {
            case 1:
                desc = desc with { Sheen = new PbrSheen { ColorFactor = new Vector3(0.5f, 0.3f, 0.6f), RoughnessFactor = 0.5f } };
                break;
            case 2:
                desc = desc with { Detail = new PbrDetail { ColorStrength = 0.5f } };
                textures = textures with { DetailColor = Texture(seed + 6000, TextureFormat.Rgba8UnormSrgb) };
                break;
        }
        return pbr.Materials.AddMaterial(desc, textures, program, glow);
    }

    private sealed record OwnDrawn(byte[] Image, PbrPathReport Report, int Records, PbrMaterialVariant[] Variants);

    /// <summary>Twelve cubes, each of a material of <c>glowSurface</c> with parameters of its own, drawn GPU-driven with the
    /// materials read from records or from their bind groups.</summary>
    private static OwnDrawn DrawGlow(IReadbackRenderer backend, bool records, bool occlusion, MaterialTexture[] maps)
    {
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var program = pbr.RegisterSurfaceShader(GlowSurfaceParameters.LoadSurfaceShader());
        var (vertices, indices) = Procedural.UnitCube();
        var scene = EmptyScene(occlusion, 4, 3);
        scene.Visibility.MaterialRecords = Switch(records);
        var variants = new PbrMaterialVariant[12];
        for (var i = 0; i < variants.Length; i++)
        {
            var material = AddGlow(pbr, program, i, Glow(i, maps));
            variants[i] = pbr.Materials.VariantOf(material);
            scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, material)]), Model = Place(i, 4) });
        }
        var image = RenderAndRead(backend, pbr, scene, frames: 3);
        return new OwnDrawn(image, pbr.LastPathReport, pbr.Materials.Records?.RecordCount ?? 0, variants);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task a_surface_with_parameters_of_its_own_draws_from_records_what_it_draws_from_bind_groups(bool occlusion)
    {
        using var backend = CreateOrSkip();
        if (backend is null) return;
        var handles = new TextureHandle[3];
        var maps = Enumerable.Range(0, handles.Length).Select(seed => OwnTexture(backend, seed, out handles[seed])).ToArray();
        try
        {
            var bound = DrawGlow(backend, records: false, occlusion, maps);
            var read = DrawGlow(backend, records: true, occlusion, maps);

            await Assert.That(read.Variants.Distinct().Order()).IsEquivalentTo(
                new[] { PbrMaterialVariant.Base, PbrMaterialVariant.Extended, PbrMaterialVariant.Layered });
            await Assert.That(read.Records).IsEqualTo(12);
            await Assert.That(read.Report.Records(PbrRecordReason.None).Materials).IsEqualTo(12);
            await Assert.That(read.Report.Runs(PbrGeometryPass.Main).MaterialBreaks).IsEqualTo(0);
            await Assert.That(bound.Report.Records(PbrRecordReason.RecordsOff).Materials).IsEqualTo(12);
            // Bound, a material ends a run wherever a variant or a winding has not already.
            await Assert.That(bound.Report.Runs(PbrGeometryPass.Main).MaterialBreaks).IsGreaterThanOrEqualTo(6);
            await Assert.That(read.Report.Runs(PbrGeometryPass.Main).Runs).IsLessThan(bound.Report.Runs(PbrGeometryPass.Main).Runs);
            await Assert.That(bound.Image.Count(value => value > 40)).IsGreaterThan(bound.Image.Length / 8);
            GpuDrivenTests.AssertNearlySame(bound.Image, read.Image, tolerance: 0, allowed: 0);
        }
        finally
        {
            foreach (var handle in handles) backend.DestroyTexture(handle);
        }
    }

    /// <summary>Two renderers draw the same four materials of <c>glowSurface</c>, one from records and one from bind
    /// groups, while the test changes a block, sets a texture, changes it and clears it.</summary>
    [Test]
    public async Task a_changed_parameter_updates_the_record_in_place_before_the_next_frame()
    {
        using var backend = CreateOrSkip();
        if (backend is null) return;
        var handles = new TextureHandle[3];
        var maps = Enumerable.Range(0, handles.Length).Select(seed => OwnTexture(backend, seed, out handles[seed])).ToArray();
        try
        {
            using var read = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
            using var bound = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
            var (vertices, indices) = Procedural.UnitCube();
            var sceneRead = EmptyScene(occlusion: false, 2, 2);
            var sceneBound = EmptyScene(occlusion: false, 2, 2);
            sceneRead.Visibility.MaterialRecords = PbrMaterialRecords.On;
            sceneBound.Visibility.MaterialRecords = PbrMaterialRecords.Off;
            var glows = new List<(GlowSurfaceParameters Read, GlowSurfaceParameters Bound)>();
            var materials = new List<int>();
            void Fill(PbrRenderer pbr, PbrScene scene, bool reads)
            {
                var program = pbr.RegisterSurfaceShader(GlowSurfaceParameters.LoadSurfaceShader());
                for (var i = 0; i < 4; i++)
                {
                    var glow = Glow(i, maps);
                    var material = AddGlow(pbr, program, i, glow);
                    scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, material)]), Model = Place(i, 2) });
                    if (reads)
                    {
                        glows.Add((glow, glow));
                        materials.Add(material);
                    }
                    else
                    {
                        glows[i] = (glows[i].Read, glow);
                    }
                }
            }
            Fill(read, sceneRead, reads: true);
            Fill(bound, sceneBound, reads: false);
            var table = read.Materials.Records!;
            var rebuilds = read.Pipeline.Find<GpuDrivenFeature>()!.Scene.GroupRebuilds;

            byte[] Frame(string step)
            {
                var fromRecords = RenderAndRead(backend, read, sceneRead, frames: 2);
                var fromGroups = RenderAndRead(backend, bound, sceneBound, frames: 2);
                if (!fromRecords.AsSpan().SequenceEqual(fromGroups))
                    Assert.Fail($"With {step}, the frame drawn from records differs from the one drawn from bind groups.");
                if (read.LastPathReport.Records(PbrRecordReason.None).Materials != 4)
                    Assert.Fail($"With {step}, not every material was read from its record.");
                return fromRecords;
            }
            void Each(int index, Action<GlowSurfaceParameters> change)
            {
                change(glows[index].Read);
                change(glows[index].Bound);
            }

            var first = Frame("as added");
            var textures = table.TextureCount;

            Each(1, glow => { glow.Tint = new Vector3(0.1f, 1f, 0.2f); glow.Gain = 2.5f; });
            var tinted = Frame("a block changed");
            await Assert.That(tinted.AsSpan().SequenceEqual(first)).IsFalse();
            // The record holds the block's bytes as the material's own buffer does.
            var record = read.Materials.RecordOf(materials[1]);
            var heldTint = System.Runtime.InteropServices.MemoryMarshal.Read<Vector3>(table.ParametersOf(record));
            var heldGain = System.Runtime.InteropServices.MemoryMarshal.Read<float>(table.ParametersOf(record)[12..]);
            await Assert.That(heldTint).IsEqualTo(new Vector3(0.1f, 1f, 0.2f));
            await Assert.That(heldGain).IsEqualTo(2.5f);

            // The fourth material has no glow map: setting one takes a slot of the table the others do not use.
            var unused = OwnTexture(backend, 50, out var fresh);
            try
            {
                Each(3, glow => glow.GlowMap = unused);
                var mapped = Frame("a texture set");
                await Assert.That(mapped.AsSpan().SequenceEqual(tinted)).IsFalse();
                await Assert.That(table.TextureCount).IsEqualTo(textures + 1);

                Each(3, glow => glow.GlowMap = maps[0]);
                var remapped = Frame("a texture changed");
                await Assert.That(remapped.AsSpan().SequenceEqual(mapped)).IsFalse();
                await Assert.That(table.TextureCount).IsEqualTo(textures);
                await Assert.That(table.RetiringTextures).IsEqualTo(1);
            }
            finally
            {
                backend.DestroyTexture(fresh);
            }

            Each(3, glow => glow.GlowMap = default);
            var cleared = Frame("a texture cleared");
            GpuDrivenTests.AssertNearlySame(tinted, cleared, tolerance: 0, allowed: 0);
            // In place: no record moved, and the groups never formed again.
            await Assert.That(table.RecordCount).IsEqualTo(4);
            await Assert.That(table.RecordHighWater).IsEqualTo(4);
            await Assert.That(read.Pipeline.Find<GpuDrivenFeature>()!.Scene.GroupRebuilds).IsEqualTo(rebuilds + 1);
        }
        finally
        {
            foreach (var handle in handles) backend.DestroyTexture(handle);
        }
    }

    /// <summary>The churn of <see cref="materials_added_and_removed_over_many_frames_leak_no_slot_and_show_no_stale_texture"/>
    /// with materials of <c>glowSurface</c>, each with a texture of its own that is destroyed as its material leaves.</summary>
    [Test]
    public async Task materials_with_textures_of_their_own_come_and_go_without_a_leaked_slot_or_a_stale_texture()
    {
        using var backend = CreateOrSkip();
        if (backend is null) return;
        const int live = 12;
        const int churn = 2;
        const int frames = 40;
        using var read = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        using var bound = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var readProgram = read.RegisterSurfaceShader(GlowSurfaceParameters.LoadSurfaceShader());
        var boundProgram = bound.RegisterSurfaceShader(GlowSurfaceParameters.LoadSurfaceShader());
        var (vertices, indices) = Procedural.UnitCube();
        var sceneRead = EmptyScene(occlusion: false, 4, 3);
        var sceneBound = EmptyScene(occlusion: false, 4, 3);
        sceneRead.Visibility.MaterialRecords = PbrMaterialRecords.On;
        sceneBound.Visibility.MaterialRecords = PbrMaterialRecords.Off;
        var places = new Queue<(int Place, TextureHandle Own, int Read, PbrInstance ReadInstance, int Bound, PbrInstance BoundInstance)>();
        var seed = 0;

        void Add(int place)
        {
            // Every material is of the base variant with one glow map, so the slots can be counted.
            var map = OwnTexture(backend, seed, out var own);
            PbrInstance Into(PbrRenderer pbr, PbrScene scene, int program, out int material)
            {
                var glow = new GlowSurfaceParameters { Tint = new Vector3(1f, 0.8f, 0.6f), Gain = 1f + seed % 3, GlowMap = map };
                material = pbr.Materials.AddMaterial(new PbrMaterialDesc { BaseColorFactor = Color(seed), RoughnessFactor = 0.5f }, default, program, glow);
                var instance = new PbrInstance { Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, material)]), Model = Place(place, 4) };
                scene.Instances.Add(instance);
                return instance;
            }
            var readInstance = Into(read, sceneRead, readProgram, out var readMaterial);
            var boundInstance = Into(bound, sceneBound, boundProgram, out var boundMaterial);
            seed++;
            places.Enqueue((place, own, readMaterial, readInstance, boundMaterial, boundInstance));
        }

        void Remove(PbrRenderer pbr, PbrScene scene, PbrInstance instance, int material)
        {
            scene.Instances.Remove(instance);
            pbr.ReleasePrimitive(instance.Mesh.Primitives[0]);
            pbr.Materials.ReleaseMaterial(material);
        }

        try
        {
            for (var place = 0; place < live; place++) Add(place);
            var table = read.Materials.Records!;
            for (var frame = 1; frame <= frames; frame++)
            {
                for (var i = 0; i < churn; i++)
                {
                    var (place, own, readMaterial, readInstance, boundMaterial, boundInstance) = places.Dequeue();
                    Remove(read, sceneRead, readInstance, readMaterial);
                    Remove(bound, sceneBound, boundInstance, boundMaterial);
                    // Its owner destroys the texture at once: the table must not name it in the next frame.
                    backend.DestroyTexture(own);
                    Add(place);
                }
                var fromRecords = RenderAndRead(backend, read, sceneRead);
                var fromGroups = RenderAndRead(backend, bound, sceneBound);
                if (!fromRecords.AsSpan().SequenceEqual(fromGroups))
                    Assert.Fail($"Frame {frame} drawn from records differs from the one drawn from bind groups.");
                if (frame == frames) await Assert.That(fromGroups.Count(value => value > 40)).IsGreaterThan(fromGroups.Length / 8);
            }

            await Assert.That(table.RecordCount).IsEqualTo(live);
            await Assert.That(table.RecordHighWater).IsEqualTo(live + churn * RetiringSlots.ReuseDelayFrames);
            // The white texture, the flat normal map and each material's glow map.
            await Assert.That(table.TextureCount).IsEqualTo(2 + live);
            await Assert.That(table.TextureHighWater).IsEqualTo(2 + live + churn * RetiringSlots.ReuseDelayFrames);
            await Assert.That(read.LastPathReport.Records(PbrRecordReason.None).Materials).IsEqualTo(live);
            await Assert.That(read.LastPathReport.Runs(PbrGeometryPass.Main).MaterialBreaks).IsEqualTo(0);
        }
        finally
        {
            foreach (var place in places) backend.DestroyTexture(place.Own);
        }
    }

    private static MaterialProgramOptions WholeProgramOptions(bool recordProgram) => new()
    {
        PreservesMeshBounds = true,
        OpaqueCoverage = true,
        AllowsOpaqueReordering = true,
        InstancedVertexEntryPoint = "vertexMainInstanced",
        InstancedFragmentEntryPoint = "fragmentMainInstanced",
        RecordProgram = recordProgram ? ShaderProgramLoader.Load(typeof(MaterialRecordTests).Assembly, "Shaders.recordProgramFixture.bindless") : null,
    };

    private static ShaderProgramDesc WholeProgram => ShaderProgramLoader.Load(typeof(MaterialRecordTests).Assembly, "Shaders.recordProgramFixture");

    private static RecordProgramFixtureParameters Stripes(int seed, MaterialTexture[] maps) => new()
    {
        Tint = new Vector3(0.9f - seed % 3 * 0.3f, 0.3f + seed % 4 * 0.2f, 0.5f),
        Frequency = 4f + seed * 3f,
        StripeMap = seed % 3 == 2 ? default : maps[seed % maps.Length],
    };

    [Test]
    public async Task a_whole_program_draws_from_records_what_it_draws_from_bind_groups()
    {
        using var backend = CreateOrSkip();
        if (backend is null) return;
        var handles = new TextureHandle[2];
        var maps = Enumerable.Range(0, handles.Length).Select(seed => OwnTexture(backend, seed, out handles[seed])).ToArray();
        (byte[] Image, PbrPathReport Report) Draw(bool records, bool recordProgram)
        {
            using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
            var program = pbr.RegisterMaterialProgram(WholeProgram, WholeProgramOptions(recordProgram));
            var (vertices, indices) = Procedural.UnitCube();
            var scene = EmptyScene(occlusion: false, 4, 2);
            scene.Visibility.MaterialRecords = Switch(records);
            for (var i = 0; i < 8; i++)
            {
                var material = pbr.Materials.AddMaterial(
                    new PbrMaterialDesc { BaseColorFactor = Color(i), RoughnessFactor = 0.5f, ProcColorA = new Vector3(0.2f, 0.1f, 0.4f) },
                    new PbrMaterialTextures { BaseColor = Texture(i, TextureFormat.Rgba8UnormSrgb) }, program, Stripes(i, maps));
                scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, material)]), Model = Place(i, 4) });
            }
            return (RenderAndRead(backend, pbr, scene, frames: 3), pbr.LastPathReport);
        }

        try
        {
            var bound = Draw(records: false, recordProgram: true);
            var read = Draw(records: true, recordProgram: true);
            var without = Draw(records: true, recordProgram: false);

            await Assert.That(read.Report.Content(PbrPathReason.None).Instances).IsEqualTo(8);
            await Assert.That(read.Report.Records(PbrRecordReason.None)).IsEqualTo(new PbrRecordCounts(8, 8));
            await Assert.That(read.Report.Runs(PbrGeometryPass.Main).MaterialBreaks).IsEqualTo(0);
            await Assert.That(bound.Report.Records(PbrRecordReason.RecordsOff)).IsEqualTo(new PbrRecordCounts(8, 8));
            // Eight materials in two windings: bound, each ends a run but where the winding already has.
            await Assert.That(bound.Report.Runs(PbrGeometryPass.Main).MaterialBreaks).IsEqualTo(6);
            await Assert.That(read.Report.Runs(PbrGeometryPass.Main).Runs).IsEqualTo(2);
            // Registered without its record program, it keeps bind groups and says so.
            await Assert.That(without.Report.Records(PbrRecordReason.NoRecordProgram)).IsEqualTo(new PbrRecordCounts(8, 8));
            await Assert.That(bound.Image.Count(value => value > 40)).IsGreaterThan(bound.Image.Length / 8);
            GpuDrivenTests.AssertNearlySame(bound.Image, read.Image, tolerance: 0, allowed: 0);
            GpuDrivenTests.AssertNearlySame(bound.Image, without.Image, tolerance: 0, allowed: 0);
        }
        finally
        {
            foreach (var handle in handles) backend.DestroyTexture(handle);
        }
    }

    /// <summary>A directory for the sources a test edits and what it compiles from them.</summary>
    private sealed class Workspace : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "paradise-record-reload-test-" + Guid.NewGuid().ToString("N"));

        public Workspace() => Directory.CreateDirectory(Path);

        /// <summary>A copy of <paramref name="source"/> with <paramref name="from"/> replaced, under the name it has.</summary>
        public string Edited(string source, string from, string to)
        {
            var text = File.ReadAllText(source);
            if (!text.Contains(from, StringComparison.Ordinal)) throw new ArgumentException($"'{from}' is not in {source}.", nameof(from));
            var copy = System.IO.Path.Combine(Path, System.IO.Path.GetFileName(source));
            File.WriteAllText(copy, text.Replace(from, to, StringComparison.Ordinal));
            return copy;
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    /// <summary>A surface compiled at run time as hot reload compiles it comes with its record programs, so its materials
    /// keep their records and the next frame draws the edit from them.</summary>
    [Test]
    public async Task a_surface_reloaded_through_the_compiler_keeps_its_records_and_draws_its_edit()
    {
        using var backend = CreateOrSkip();
        if (backend is null) return;
        var manifest = SlangShaderManifest.ForAssembly(typeof(MaterialRecordTests).Assembly);
        var built = manifest.FindSurface("glowSurface")!;
        await Assert.That(built.Bindless).IsTrue();
        using var workspace = new Workspace();
        var source = workspace.Edited(built.Path, "* materialParameters(glow).gain", "* materialParameters(glow).gain * 3.0");
        var compilation = new SlangCompiler(manifest).CompileSurface(built with { Path = source }, System.IO.Path.Combine(workspace.Path, "edited"));
        var edited = compilation.Shader
            ?? throw new InvalidOperationException(string.Join("\n", compilation.Programs.Select(static program => program.Diagnostics)));
        await Assert.That(edited.Records.Keys.Order()).IsEquivalentTo(
            new[] { PbrMaterialVariant.Base, PbrMaterialVariant.Extended, PbrMaterialVariant.Layered });

        var handles = new TextureHandle[3];
        var maps = Enumerable.Range(0, handles.Length).Select(seed => OwnTexture(backend, seed, out handles[seed])).ToArray();
        (byte[] Image, PbrPathReport Report) Draw(bool records, PbrSurfaceShader first, PbrSurfaceShader? replacement)
        {
            using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
            var program = pbr.RegisterSurfaceShader(first);
            var (vertices, indices) = Procedural.UnitCube();
            var scene = EmptyScene(occlusion: false, 3, 2);
            scene.Visibility.MaterialRecords = Switch(records);
            for (var i = 0; i < 6; i++)
            {
                var material = AddGlow(pbr, program, i, Glow(i, maps));
                scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, material)]), Model = Place(i, 3) });
            }
            var image = RenderAndRead(backend, pbr, scene, frames: 2);
            if (replacement is null) return (image, pbr.LastPathReport);
            pbr.ReloadSurfaceShader(program, replacement);
            return (RenderAndRead(backend, pbr, scene), pbr.LastPathReport);
        }

        try
        {
            var registered = GlowSurfaceParameters.LoadSurfaceShader();
            var stale = Draw(records: true, registered, null);
            var reference = Draw(records: false, edited, null);
            var reloaded = Draw(records: true, registered, edited);
            var without = Draw(records: true, registered, edited with { Records = new Dictionary<PbrMaterialVariant, ShaderProgramDesc>() });

            await Assert.That(reference.Image.AsSpan().SequenceEqual(stale.Image)).IsFalse().Because("the edit changes the image");
            await Assert.That(reloaded.Report.Records(PbrRecordReason.None)).IsEqualTo(new PbrRecordCounts(6, 6));
            await Assert.That(reloaded.Report.Runs(PbrGeometryPass.Main).MaterialBreaks).IsEqualTo(0);
            GpuDrivenTests.AssertNearlySame(reference.Image, reloaded.Image, tolerance: 0, allowed: 0);
            // A replacement that comes without record programs returns the materials to their bind groups, and says so.
            await Assert.That(without.Report.Records(PbrRecordReason.NoRecordProgram)).IsEqualTo(new PbrRecordCounts(6, 6));
            GpuDrivenTests.AssertNearlySame(reference.Image, without.Image, tolerance: 0, allowed: 0);
        }
        finally
        {
            foreach (var handle in handles) backend.DestroyTexture(handle);
        }
    }

    /// <summary><c>pbrBindless</c> compiled from an edited copy replaces the stock record program: the frame after
    /// <see cref="PbrRenderer.ReloadEngineProgram"/> draws with it, and with the embedded one again once that is put back.</summary>
    [Test]
    public async Task a_replaced_stock_record_program_draws_the_next_frame()
    {
        using var backend = CreateOrSkip();
        if (backend is null) return;
        var manifest = SlangShaderManifest.ForAssembly(typeof(PbrRenderer).Assembly);
        var built = manifest.Find("pbrBindless");
        using var workspace = new Workspace();
        var source = workspace.Edited(built.Path, "return shadePbrUnmasked(input.surface);",
            "return shadePbrUnmasked(input.surface) * float4(1.0, 0.25, 0.25, 1.0);");
        // The copy includes the headers by the directory the original is in.
        var compiler = new SlangCompiler(manifest with { IncludeDirectories = [.. manifest.IncludeDirectories, System.IO.Path.GetDirectoryName(built.Path)!] });
        var compilation = compiler.Compile(built with { Path = source }, System.IO.Path.Combine(workspace.Path, "edited"));
        var edited = compilation.Program ?? throw new InvalidOperationException(compilation.Diagnostics);

        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var (vertices, indices) = Procedural.UnitCube();
        var scene = EmptyScene(occlusion: false, 2, 2);
        scene.Visibility.MaterialRecords = PbrMaterialRecords.On;
        for (var i = 0; i < 4; i++)
            scene.Instances.Add(new PbrInstance
            {
                Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, AddMaterial(pbr, 0, i, 0))]),
                Model = Matrix4x4.CreateScale(0.45f) * Matrix4x4.CreateTranslation((i % 2 - 0.5f) * 1.15f, 0f, -(i / 2) * 1.15f),
            });
        var before = RenderAndRead(backend, pbr, scene, frames: 2);
        var pipelines = pbr.RecordPipelineCountForTest;
        await Assert.That(pipelines).IsGreaterThan(0);

        pbr.ReloadEngineProgram(MaterialPrograms.RecordProgram, edited);
        var after = RenderAndRead(backend, pbr, scene);
        await Assert.That(pbr.LastPathReport.Records(PbrRecordReason.None)).IsEqualTo(new PbrRecordCounts(4, 4));
        await Assert.That(pbr.RecordPipelineCountForTest).IsEqualTo(pipelines);
        long Green(byte[] image)
        {
            var sum = 0L;
            for (var i = 1; i < image.Length; i += 4) sum += image[i];
            return sum;
        }
        // The edit dims the green and blue of what the record program shades, the four cubes.
        await Assert.That(after.AsSpan().SequenceEqual(before)).IsFalse();
        await Assert.That(Green(after)).IsLessThan(Green(before));

        // A program with another interface is refused, and the replacement keeps drawing.
        await Assert.That(() => pbr.ReloadEngineProgram(MaterialPrograms.RecordProgram, ShaderPrograms.Load("Shaders.pbrInstanced")))
            .Throws<InvalidOperationException>();
        GpuDrivenTests.AssertNearlySame(after, RenderAndRead(backend, pbr, scene), tolerance: 0, allowed: 0);

        pbr.ReloadEngineProgram(MaterialPrograms.RecordProgram, ShaderPrograms.Load(MaterialPrograms.RecordProgram));
        GpuDrivenTests.AssertNearlySame(before, RenderAndRead(backend, pbr, scene), tolerance: 0, allowed: 0);
    }

    [Test]
    public async Task a_whole_program_reloaded_with_its_record_program_keeps_its_records_and_without_it_binds_groups()
    {
        using var backend = CreateOrSkip();
        if (backend is null) return;
        var map = OwnTexture(backend, 0, out var handle);
        try
        {
            using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
            var options = WholeProgramOptions(recordProgram: true);
            var program = pbr.RegisterMaterialProgram(WholeProgram, options);
            var (vertices, indices) = Procedural.UnitCube();
            var scene = EmptyScene(occlusion: false, 2, 2);
            scene.Visibility.MaterialRecords = PbrMaterialRecords.On;
            for (var i = 0; i < 4; i++)
            {
                var material = pbr.Materials.AddMaterial(new PbrMaterialDesc { BaseColorFactor = Color(i), RoughnessFactor = 0.5f }, default, program,
                    Stripes(i, [map]));
                scene.Instances.Add(new PbrInstance
                {
                    Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, material)]),
                    Model = Matrix4x4.CreateScale(0.45f) * Matrix4x4.CreateTranslation((i % 2 - 0.5f) * 1.15f, 0f, -(i / 2) * 1.15f),
                });
            }
            var before = RenderAndRead(backend, pbr, scene, frames: 2);
            await Assert.That(pbr.LastPathReport.Records(PbrRecordReason.None)).IsEqualTo(new PbrRecordCounts(4, 4));

            // Both again, as an edit that changes nothing compiles them: the records stay.
            pbr.ReloadMaterialProgram(program, WholeProgram, options.RecordProgram!);
            GpuDrivenTests.AssertNearlySame(before, RenderAndRead(backend, pbr, scene), tolerance: 0, allowed: 0);
            await Assert.That(pbr.LastPathReport.Records(PbrRecordReason.None)).IsEqualTo(new PbrRecordCounts(4, 4));

            // The program alone leaves it without a record program, which was compiled from the source before the edit.
            pbr.ReloadMaterialProgram(program, WholeProgram);
            GpuDrivenTests.AssertNearlySame(before, RenderAndRead(backend, pbr, scene), tolerance: 0, allowed: 0);
            await Assert.That(pbr.LastPathReport.Records(PbrRecordReason.NoRecordProgram)).IsEqualTo(new PbrRecordCounts(4, 4));

            // What is no record program is refused, and nothing changes.
            await Assert.That(() => pbr.ReloadMaterialProgram(program, WholeProgram, WholeProgram)).Throws<InvalidOperationException>();
            GpuDrivenTests.AssertNearlySame(before, RenderAndRead(backend, pbr, scene), tolerance: 0, allowed: 0);
            await Assert.That(pbr.LastPathReport.Records(PbrRecordReason.NoRecordProgram)).IsEqualTo(new PbrRecordCounts(4, 4));

            // With it again, the materials read the records they kept.
            pbr.ReloadMaterialProgram(program, WholeProgram, options.RecordProgram!);
            GpuDrivenTests.AssertNearlySame(before, RenderAndRead(backend, pbr, scene), tolerance: 0, allowed: 0);
            await Assert.That(pbr.LastPathReport.Records(PbrRecordReason.None)).IsEqualTo(new PbrRecordCounts(4, 4));
        }
        finally
        {
            backend.DestroyTexture(handle);
        }
    }

    /// <summary>A block larger than a record holds is no fault of the record program compiled with it: registration takes
    /// both, on a backend with the tables and on one without, and the program's materials keep their bind groups.</summary>
    [Test]
    public async Task a_whole_program_whose_block_is_too_large_for_a_record_registers_and_keeps_bind_groups()
    {
        using var backend = CreateOrSkip();
        if (backend is null) return;
        var assembly = typeof(MaterialRecordTests).Assembly;
        var wide = ShaderProgramLoader.Load(assembly, "Shaders.wideBlockFixture");
        var options = WholeProgramOptions(recordProgram: false) with { RecordProgram = ShaderProgramLoader.Load(assembly, "Shaders.wideBlockFixture.bindless") };
        await Assert.That(MaterialPrograms.OwnParametersOf(wide)).IsNull();

        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var program = pbr.RegisterMaterialProgram(wide, options);
        var (vertices, indices) = Procedural.UnitCube();
        var scene = EmptyScene(occlusion: false, 3, 1);
        scene.Visibility.MaterialRecords = PbrMaterialRecords.On;
        for (var i = 0; i < 3; i++)
        {
            var parameters = new WideBlockFixtureParameters { Last = 0.5f + i * 0.25f };
            parameters.SetRows(12, new Vector4(0.2f * i, 0.6f, 0.3f, 0f));
            var material = pbr.Materials.AddMaterial(new PbrMaterialDesc { BaseColorFactor = Color(i), RoughnessFactor = 0.5f }, default, program, parameters);
            scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, material)]), Model = Place(i, 3) });
        }
        var image = RenderAndRead(backend, pbr, scene, frames: 2);
        var report = pbr.LastPathReport;
        await Assert.That(report.Content(PbrPathReason.None).Instances).IsEqualTo(3);
        await Assert.That(report.Records(PbrRecordReason.OwnBindings)).IsEqualTo(new PbrRecordCounts(3, 3));
        await Assert.That(report.MaterialRecords).IsFalse();
        await Assert.That(image.Count(value => value > 40)).IsGreaterThan(image.Length / 16);

        // The same registration where no record program is ever drawn through.
        using var plain = new PbrRenderer(new ResourceTrackingRenderer(), new FeatureSwitches(), 16, 16);
        await Assert.That(plain.RegisterMaterialProgram(wide, options)).IsEqualTo(1);
    }

    /// <summary>Hot reload watches a whole program and its record program under one ID: an edit to the source compiles
    /// both, <see cref="MaterialProgramReloader.ApplyPending"/> replaces both, and the next frame draws the edit from the
    /// records the materials kept.</summary>
    [Test]
    public async Task a_watched_whole_program_reloads_with_its_record_program_and_keeps_its_records()
    {
        using var backend = CreateOrSkip();
        if (backend is null) return;
        var manifest = SlangShaderManifest.ForAssembly(typeof(MaterialRecordTests).Assembly);
        var bound = manifest.Find("recordProgramFixture");
        var record = manifest.Find("recordProgramFixture.bindless");
        await Assert.That(record.SpirvOnly).IsTrue();
        using var workspace = new Workspace();
        const string Dim = "procColorA.rgb * 0.25;";
        // Copies of both, side by side: the record program's source includes the other by its name.
        var source = workspace.Edited(bound.Path, Dim, Dim);
        var wrapper = workspace.Edited(record.Path, "#include", "#include");
        var map = OwnTexture(backend, 0, out var handle);
        try
        {
            using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
            var program = pbr.RegisterMaterialProgram(WholeProgram, WholeProgramOptions(recordProgram: true));
            var (vertices, indices) = Procedural.UnitCube();
            var scene = EmptyScene(occlusion: false, 2, 2);
            scene.Visibility.MaterialRecords = PbrMaterialRecords.On;
            for (var i = 0; i < 4; i++)
            {
                var material = pbr.Materials.AddMaterial(
                    new PbrMaterialDesc { BaseColorFactor = Color(i), RoughnessFactor = 0.5f, ProcColorA = new Vector3(0.2f, 0.1f, 0.4f) }, default,
                    program, Stripes(i, [map]));
                scene.Instances.Add(new PbrInstance
                {
                    Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, material)]),
                    Model = Matrix4x4.CreateScale(0.45f) * Matrix4x4.CreateTranslation((i % 2 - 0.5f) * 1.15f, 0f, -(i / 2) * 1.15f),
                });
            }
            var before = RenderAndRead(backend, pbr, scene, frames: 2);

            using var reload = new MaterialProgramReloader(pbr, manifest, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
                new ShaderWatcherOptions { Debounce = TimeSpan.FromMilliseconds(50) });
            reload.Watch(program, bound with { Path = source }, record with { Path = wrapper });
            var replaced = 0;
            async Task Until(Func<bool> done, string what)
            {
                var waited = System.Diagnostics.Stopwatch.StartNew();
                while (!done())
                {
                    if (waited.Elapsed > TimeSpan.FromMinutes(5)) throw new TimeoutException(what);
                    replaced += reload.ApplyPending();
                    await Task.Delay(10).ConfigureAwait(false);
                }
            }
            await Until(() => reload.Outstanding == 0, "The first compile never finished.").ConfigureAwait(false);
            await Assert.That(replaced).IsEqualTo(0);

            File.WriteAllText(source, File.ReadAllText(source).Replace(Dim, "procColorA.rgb * 2.0;", StringComparison.Ordinal));
            await Until(() => replaced > 0, "The edit never replaced the program.").ConfigureAwait(false);
            var after = RenderAndRead(backend, pbr, scene);
            await Assert.That(replaced).IsEqualTo(1);
            await Assert.That(pbr.LastPathReport.Records(PbrRecordReason.None)).IsEqualTo(new PbrRecordCounts(4, 4));
            await Assert.That(after.AsSpan().SequenceEqual(before)).IsFalse().Because("the edit changes the image");

            // The bound program was replaced with the same edit: bind groups draw what the records do.
            scene.Visibility.MaterialRecords = PbrMaterialRecords.Off;
            GpuDrivenTests.AssertNearlySame(after, RenderAndRead(backend, pbr, scene), tolerance: 0, allowed: 0);
        }
        finally
        {
            backend.DestroyTexture(handle);
        }
    }

    /// <summary>One scene with a material for each reason a material has of its own, drawn with the records on.</summary>
    [Test]
    public async Task the_path_report_says_why_each_material_keeps_its_bind_group()
    {
        using var backend = CreateOrSkip();
        if (backend is null) return;
        var tint = backend.CreateBufferWithData<Vector4>(new BufferDesc("Tint", 0, BufferUsage.Uniform), [new(0.6f, 0.2f, 0, 0)]);
        var map = OwnTexture(backend, 0, out var handle);
        try
        {
            byte[] Draw(bool records, out PbrPathReport report, out int groups)
            {
                using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
                var assembly = typeof(MaterialRecordTests).Assembly;
                var plain = new PbrMaterialDesc { BaseColorFactor = Color(3), RoughnessFactor = 0.5f };
                var glow = pbr.RegisterSurfaceShader(GlowSurfaceParameters.LoadSurfaceShader());
                var gains = pbr.RegisterSurfaceShader(GainsSurfaceParameters.LoadSurfaceShader());
                var unbuilt = pbr.RegisterSurfaceShader(PbrSurfaceShader.Load(assembly, "Shaders.plainSurface"));
                var whole = pbr.RegisterMaterialProgram(ShaderProgramLoader.Load(assembly, "Shaders.instancedMaterialFixture"), new MaterialProgramOptions
                {
                    PreservesMeshBounds = true, InstancedVertexEntryPoint = "vertexMainInstanced", InstancedFragmentEntryPoint = "fragmentMainInstanced",
                });
                var gainsParameters = new GainsSurfaceParameters { Tint = new Vector3(0.3f, 0.5f, 0.2f) };
                gainsParameters.SetGains(1, 0.8f);
                int[] materials =
                [
                    // Read from their records: the built-in program and a surface whose parameters ride in one.
                    pbr.Materials.AddMaterial(plain),
                    pbr.Materials.AddMaterial(plain with { BaseColorFactor = Color(4) }),
                    pbr.Materials.AddMaterial(plain, default, glow, Glow(0, [map])),
                    // OwnBindings: a block laid out otherwise in a record, and a binding supplied as an extra entry.
                    pbr.Materials.AddMaterial(plain, default, gains, gainsParameters),
                    pbr.Materials.AddMaterial(plain, default, whole, [BindGroupEntryDesc.ForBuffer(7, tint, 0, 16)]),
                    // NoRecordProgram: a surface built without Bindless.
                    pbr.Materials.AddMaterial(plain, default, unbuilt),
                ];
                var (vertices, indices) = Procedural.UnitCube();
                var scene = EmptyScene(occlusion: false, 3, 2);
                scene.Visibility.MaterialRecords = Switch(records);
                for (var i = 0; i < materials.Length; i++)
                    scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, materials[i])]), Model = Place(i, 3) });
                var image = RenderAndRead(backend, pbr, scene, frames: 3);
                report = pbr.LastPathReport;
                groups = pbr.Pipeline.Find<GpuDrivenFeature>()!.GroupCount;
                return image;
            }

            var bound = Draw(records: false, out var boundReport, out _);
            var read = Draw(records: true, out var report, out var groups);
            await Assert.That(report.Content(PbrPathReason.None).Instances).IsEqualTo(6);
            await Assert.That(report.Records(PbrRecordReason.None)).IsEqualTo(new PbrRecordCounts(3, 3));
            await Assert.That(report.Records(PbrRecordReason.OwnBindings)).IsEqualTo(new PbrRecordCounts(2, 2));
            await Assert.That(report.Records(PbrRecordReason.NoRecordProgram)).IsEqualTo(new PbrRecordCounts(1, 1));
            await Assert.That(Enum.GetValues<PbrRecordReason>().Sum(reason => report.Records(reason).Groups)).IsEqualTo(groups);
            await Assert.That(report.MaterialRecords).IsTrue();
            // The switch comes before a material's own reason.
            await Assert.That(boundReport.Records(PbrRecordReason.RecordsOff)).IsEqualTo(new PbrRecordCounts(6, 6));
            await Assert.That(boundReport.MaterialRecords).IsFalse();
            GpuDrivenTests.AssertNearlySame(bound, read, tolerance: 0, allowed: 0);
        }
        finally
        {
            backend.DestroyTexture(handle);
            backend.DestroyBuffer(tint);
        }
    }

    /// <summary>A translucent material (#605) is one the GPU-driven path draws and no record holds: it keeps its bind group
    /// and draws beside the records through its own program, as a material past the table does, and the image is that of
    /// bind groups alone.</summary>
    [Test]
    public async Task a_translucent_material_keeps_its_bind_group_and_draws_beside_the_records()
    {
        using var backend = CreateOrSkip();
        if (backend is null) return;
        byte[] Draw(bool records, out int[] recordOf, out PbrMaterialVariant[] variants, out PbrRunCounts runs)
        {
            using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
            // Four plain materials, then four leaves: a light behind the cubes shows what the leaves let through.
            var ids = Enumerable.Range(0, 8)
                .Select(seed => pbr.Materials.AddMaterial(new PbrMaterialDesc
                {
                    BaseColorFactor = Color(seed), RoughnessFactor = 0.5f,
                    DiffuseTransmission = seed < 4 ? null : new PbrDiffuseTransmission { Factor = 0.6f, ColorFactor = new Vector3(0.3f, 0.9f, 0.4f) },
                }))
                .ToArray();
            recordOf = [.. ids.Select(pbr.Materials.RecordOf)];
            variants = [.. ids.Select(pbr.Materials.VariantOf)];
            var (vertices, indices) = Procedural.UnitCube();
            var scene = EmptyScene(occlusion: false, 4, 2);
            scene.Visibility.MaterialRecords = Switch(records);
            scene.Lights.Add(new PbrLight { Type = PbrLightType.Directional, Direction = Vector3.Normalize(new Vector3(-0.2f, -0.6f, -1f)), Intensity = 2f });
            for (var i = 0; i < 8; i++)
                scene.Instances.Add(new PbrInstance
                {
                    Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, ids[i])]),
                    Model = Matrix4x4.CreateScale(0.45f) * Matrix4x4.CreateTranslation((i % 4 - 1.5f) * 1.15f, 0f, -(i / 4) * 1.15f),
                });
            for (var frame = 0; frame < 2; frame++) GpuDrivenTests.Render(backend, pbr, scene);
            runs = pbr.LastPathReport.Runs(PbrGeometryPass.Main);
            return backend.ReadbackColor(out _, out _).ToArray();
        }

        var bound = Draw(records: false, out _, out _, out var boundRuns);
        var read = Draw(records: true, out var recordOf, out var variants, out var readRuns);
        await Assert.That(variants.Take(4).All(static variant => variant == PbrMaterialVariant.Base)).IsTrue();
        await Assert.That(variants.Skip(4).All(static variant => variant == PbrMaterialVariant.CoatedTranslucent)).IsTrue();
        await Assert.That(recordOf.Take(4).All(static record => record >= 0)).IsTrue();
        await Assert.That(recordOf.Skip(4).All(static record => record == -1)).IsTrue();
        // The four plain materials in one run from their records, then, through the translucent program, a run for each
        // leaf, which binds its group.
        await Assert.That(readRuns.Runs).IsEqualTo(5);
        await Assert.That(readRuns.PipelineBreaks).IsEqualTo(1);
        await Assert.That(readRuns.MaterialBreaks).IsEqualTo(3);
        await Assert.That(boundRuns.MaterialBreaks).IsEqualTo(6);
        GpuDrivenTests.AssertNearlySame(bound, read, tolerance: 0, allowed: 0);
    }

    /// <summary>The same choice as far as it shows without a device: on a backend that says it has bindless tables, a
    /// translucent material gets no record, a plain one does, and a GPU-driven frame builds the record program's pipeline
    /// for the one and the translucent program's own for the other, with no record program of a translucent variant asked
    /// for.</summary>
    [Test]
    public async Task without_a_device_a_translucent_material_gets_no_record_and_its_own_programs_pipeline()
    {
        var backend = new ResourceTrackingRenderer { SupportsBindless = true, SupportsIndirectFirstInstance = true };
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        await Assert.That(pbr.SupportsMaterialRecords).IsTrue();
        var plain = pbr.Materials.AddMaterial(new PbrMaterialDesc { RoughnessFactor = 0.5f });
        var leaf = pbr.Materials.AddMaterial(new PbrMaterialDesc
        {
            RoughnessFactor = 0.5f, DiffuseTransmission = new PbrDiffuseTransmission { Factor = 0.6f },
        });
        var sheenLeaf = pbr.Materials.AddMaterial(new PbrMaterialDesc
        {
            RoughnessFactor = 0.5f, DiffuseTransmission = new PbrDiffuseTransmission { Factor = 0.6f },
            Sheen = new PbrSheen { ColorFactor = new Vector3(0.5f), RoughnessFactor = 0.5f },
        });
        await Assert.That(pbr.Materials.VariantOf(leaf)).IsEqualTo(PbrMaterialVariant.CoatedTranslucent);
        await Assert.That(pbr.Materials.VariantOf(sheenLeaf)).IsEqualTo(PbrMaterialVariant.LayeredTranslucent);
        await Assert.That(pbr.Materials.RecordOf(plain)).IsGreaterThanOrEqualTo(0);
        await Assert.That(pbr.Materials.RecordOf(leaf)).IsEqualTo(-1);
        await Assert.That(pbr.Materials.RecordOf(sheenLeaf)).IsEqualTo(-1);
        await Assert.That(pbr.Materials.DrawRecordOf(leaf, out var reason)).IsEqualTo(-1);
        await Assert.That(reason).IsEqualTo(PbrRecordReason.NoRecordProgram);
        await Assert.That(pbr.Materials.Records!.RecordCount).IsEqualTo(1);

        var (vertices, indices) = Procedural.UnitCube();
        var scene = EmptyScene(occlusion: false, 3, 1);
        scene.Visibility.MaterialRecords = PbrMaterialRecords.On;
        foreach (var (material, i) in new[] { plain, leaf, sheenLeaf }.Select(static (material, i) => (material, i)))
            scene.Instances.Add(new PbrInstance
            {
                Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, material)]),
                Model = Matrix4x4.CreateScale(0.45f) * Matrix4x4.CreateTranslation((i - 1) * 1.15f, 0f, 0f),
            });
        pbr.RenderFrame(scene);
        pbr.RenderFrame(scene);

        var report = pbr.LastPathReport;
        await Assert.That(report.GpuDriven).IsTrue();
        await Assert.That(report.Content(PbrPathReason.None).Instances).IsEqualTo(3);
        await Assert.That(report.Records(PbrRecordReason.None)).IsEqualTo(new PbrRecordCounts(1, 1));
        await Assert.That(report.Records(PbrRecordReason.NoRecordProgram)).IsEqualTo(new PbrRecordCounts(2, 2));
        // One run from the record, then one for each leaf's program and bind group.
        var runs = report.Runs(PbrGeometryPass.Main);
        await Assert.That(runs.Runs).IsEqualTo(3);
        await Assert.That(runs.PipelineBreaks).IsEqualTo(2);
        var programs = backend.Pipelines.Values.Select(static program => program.Name ?? "").ToHashSet(StringComparer.Ordinal);
        await Assert.That(programs).Contains(MaterialPrograms.RecordProgram);
        await Assert.That(programs).Contains("Shaders.pbrInstancedCoatedTranslucent");
        await Assert.That(programs).Contains("Shaders.pbrInstancedLayeredTranslucent");
        await Assert.That(programs.Where(static name => name.Contains("pbrBindless", StringComparison.Ordinal))).IsEquivalentTo(new[] { MaterialPrograms.RecordProgram });
    }

    [Test]
    public async Task a_freed_slot_waits_for_the_frames_that_could_read_it()
    {
        var slots = new RetiringSlots(3);
        await Assert.That(slots.TryTake(0, out _) && slots.TryTake(0, out _) && slots.TryTake(0, out _)).IsTrue();
        await Assert.That(slots.TryTake(0, out _)).IsFalse();
        await Assert.That(slots.Live).IsEqualTo(3);

        slots.Release(1, frame: 10);
        await Assert.That(slots.Live).IsEqualTo(2);
        for (var frame = 10UL; frame < 10 + RetiringSlots.ReuseDelayFrames; frame++)
        {
            await Assert.That(slots.TryTake(frame, out _)).IsFalse().Because($"frame {frame}");
            await Assert.That(slots.Retiring).IsEqualTo(1);
        }
        await Assert.That(slots.TryTake(10 + RetiringSlots.ReuseDelayFrames, out var again)).IsTrue();
        await Assert.That(again).IsEqualTo(1);
        await Assert.That(slots.Retiring).IsEqualTo(0);
        await Assert.That(slots.HighWater).IsEqualTo(3);
    }

    [Test]
    public async Task slots_that_wait_leave_room_for_what_replaces_them_up_to_the_most_that_may_live()
    {
        var slots = new RetiringSlots(capacity: 4, mostLive: 2);
        await Assert.That(slots.TryTake(0, out _) && slots.TryTake(0, out _)).IsTrue();
        await Assert.That(slots.TryTake(0, out _)).IsFalse();

        // The whole set replaced before another frame: the two spare slots, while the first two wait.
        slots.Release(0, frame: 0);
        slots.Release(1, frame: 0);
        var tookFirst = slots.TryTake(0, out var first);
        var tookSecond = slots.TryTake(0, out var second);
        await Assert.That(tookFirst && tookSecond).IsTrue();
        await Assert.That(new[] { first, second }).IsEquivalentTo(new[] { 2, 3 });
        await Assert.That(slots.TryTake(0, out _)).IsFalse();

        // Replaced once more at once, nothing is left until the first two have waited.
        slots.Release(2, frame: 0);
        await Assert.That(slots.TryTake(RetiringSlots.ReuseDelayFrames - 1, out _)).IsFalse();
        await Assert.That(slots.TryTake(RetiringSlots.ReuseDelayFrames, out var reused)).IsTrue();
        await Assert.That(reused).IsLessThan(3);
        await Assert.That(slots.Live).IsEqualTo(2);
    }

    [Test]
    public async Task a_whole_set_of_materials_replaced_between_two_frames_finds_records()
    {
        using var backend = CreateOrSkip();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        int[] AddAll() => [.. Enumerable.Range(0, PbrRenderer.MaxMaterialRecords)
            .Select(seed => pbr.Materials.AddMaterial(new PbrMaterialDesc { BaseColorFactor = Color(seed), RoughnessFactor = 0.5f }))];

        var level = AddAll();
        await Assert.That(level.All(id => pbr.Materials.RecordOf(id) >= 0)).IsTrue();
        foreach (var id in level) pbr.Materials.ReleaseMaterial(id);
        var next = AddAll();
        await Assert.That(next.All(id => pbr.Materials.RecordOf(id) >= 0)).IsTrue();
        var table = pbr.Materials.Records!;
        await Assert.That(table.RecordCount).IsEqualTo(PbrRenderer.MaxMaterialRecords);
        await Assert.That(table.RetiringRecords).IsEqualTo(PbrRenderer.MaxMaterialRecords);
        await Assert.That(table.RecordHighWater).IsEqualTo(MaterialTable.RecordSlots);
        // As many live as may be: one more keeps its bind group.
        var past = pbr.Materials.AddMaterial(new PbrMaterialDesc { RoughnessFactor = 0.5f });
        await Assert.That(pbr.Materials.RecordOf(past)).IsEqualTo(-1);
    }

    /// <summary>The stock record programs are built for every variant but the translucent ones (#605), read one record layout
    /// and bind one group 2.</summary>
    [Test]
    public async Task every_variant_but_the_translucent_ones_has_a_record_program_that_binds_the_one_table()
    {
        var shared = ShaderPrograms.FindGroup(ShaderPrograms.Load(MaterialPrograms.RecordProgram), 2);
        await Assert.That(shared.Entries.Select(entry => (entry.Binding, entry.Type, entry.Count))).IsEquivalentTo(new[]
        {
            (0u, BindingResourceType.ReadonlyStorageBuffer, 1u),
            (2u, BindingResourceType.Sampler, 1u),
            (63u, BindingResourceType.SampledTexture, 0u),
        });
        // A translucent variant's block is in no record: it has no record program, and its materials keep their bind groups.
        await Assert.That(PbrMaterialVariants.All.Where(static info => info.RecordProgram is null).Select(static info => info.Variant))
            .IsEquivalentTo(PbrMaterialVariants.All.Where(static info => info.Translucent).Select(static info => info.Variant));
        var embedded = typeof(PbrRenderer).Assembly.GetManifestResourceNames();
        await Assert.That(embedded.Where(static name => name.Contains("pbrBindless", StringComparison.Ordinal)
            && name.Contains("Translucent", StringComparison.Ordinal))).IsEmpty();
        foreach (var info in PbrMaterialVariants.All)
        {
            if (info.RecordProgram is null) continue;
            var program = ShaderPrograms.Load(info.RecordProgram);
            MaterialPrograms.VerifyRecord(program);
            await Assert.That(ShaderPrograms.FindGroup(program, 2).Entries.SequenceEqual(shared.Entries)).IsTrue().Because(info.RecordProgram);
            await Assert.That(program.Modules.Any(module => module.EntryPoint == MaterialPrograms.UnmaskedEntry)).IsTrue();
            await Assert.That(program.Modules.Any(module => module.EntryPoint == MaterialPrograms.UnmaskedEntry + MaterialPrograms.FeaturedSuffix))
                .IsEqualTo(info.BindsExtended);
        }
    }

    /// <summary>A record is one size for every program, which only the compiled module says: Slang's reflection leaves
    /// out the offset that holds it there.</summary>
    [Test]
    public async Task every_record_program_reads_records_of_the_tables_size_and_its_own_block_where_the_bound_one_has_it()
    {
        var assembly = typeof(MaterialRecordTests).Assembly;
        await Assert.That(System.Runtime.CompilerServices.Unsafe.SizeOf<MaterialRecordGpu>()).IsEqualTo(MaterialTable.RecordBytes);
        await Assert.That(System.Runtime.CompilerServices.Unsafe.SizeOf<MaterialUniformsGpu>()).IsEqualTo(MaterialTable.ExtendedOffset);
        await Assert.That(System.Runtime.CompilerServices.Unsafe.SizeOf<ExtendedMaterialUniformsGpu>())
            .IsEqualTo(MaterialTable.TexturesOffset - MaterialTable.ExtendedOffset);
        await Assert.That(System.Runtime.CompilerServices.Unsafe.SizeOf<MaterialTextureSlotsGpu>())
            .IsEqualTo(MaterialTable.ParametersOffset - MaterialTable.TexturesOffset);

        ShaderProgramDesc[] programs =
        [
            ShaderPrograms.Load(MaterialPrograms.RecordProgram),
            // A translucent variant has none (#605).
            .. PbrMaterialVariants.All.Select(static info => info.RecordProgram).OfType<string>().Select(ShaderPrograms.Load),
            .. GlowSurfaceParameters.LoadSurfaceShader().Records.Values,
            .. PbrSurfaceShader.Load(assembly, "Shaders.recordSurface").Records.Values,
            .. GainsSurfaceParameters.LoadSurfaceShader().Records.Values,
            ShaderProgramLoader.Load(assembly, "Shaders.recordProgramFixture.bindless"),
        ];
        await Assert.That(programs.Length).IsEqualTo(1 + PbrMaterialVariants.All.Count(static info => !info.Translucent) + 3 * 3 + 1);
        foreach (var program in programs)
        {
            MaterialPrograms.VerifyRecord(program);
            var spirv = program.Modules[0].Spirv!.Bytes;
            await Assert.That(SpirvStorage.ElementStride(spirv.Span, 2, 0)).IsEqualTo((uint)MaterialTable.RecordBytes).Because(program.Name!);
            // The parser against a buffer whose stride the reflection does give: the instance draws.
            await Assert.That(SpirvStorage.ElementStride(spirv.Span, 0, 1))
                .IsEqualTo((uint)System.Runtime.CompilerServices.Unsafe.SizeOf<DrawUniformsGpu>()).Because(program.Name!);
            await Assert.That(SpirvStorage.ElementStride(spirv.Span, 2, 2)).IsNull();
        }

        // What a record holds of each fixture's own bindings, from its bound program.
        var glow = MaterialPrograms.OwnParametersOf(GlowSurfaceParameters.LoadSurfaceShader().Main)!;
        await Assert.That(glow.BlockBinding).IsEqualTo(7u);
        await Assert.That(glow.BlockBytes).IsEqualTo(48);
        await Assert.That(glow.TextureBindings).IsEquivalentTo(new[] { 9u });
        await Assert.That(RecordParameterLayout.SlotOf(9)).IsEqualTo(MaterialTable.ParameterTextureStart + 2);
        await Assert.That(ReferenceEquals(MaterialPrograms.OwnParametersOf(ShaderPrograms.Load("Shaders.pbr")), RecordParameterLayout.None)).IsTrue();
        // A sampler of its own has no place in a record, nor has a second block.
        await Assert.That(MaterialPrograms.OwnParametersOf(ShaderProgramLoader.Load(assembly, "Shaders.lavaFixture"))).IsNull();
        await Assert.That(MaterialPrograms.OwnParametersOf(ShaderProgramLoader.Load(assembly, "Shaders.parameterLayoutFixture"))).IsNull();

        // Nor has what these add to the glow surface's group 2: a record's texture slots end with binding 22, and it holds
        // plain 2D textures and no buffer but the one block, whose fields end within its bytes for them.
        var main = GlowSurfaceParameters.LoadSurfaceShader().Main;
        const ShaderStage Stages = ShaderStage.Vertex | ShaderStage.Fragment;
        ShaderProgramDesc With(BindGroupLayoutEntryDesc entry) => main with
        {
            Layout = main.Layout with
            {
                Groups = [.. main.Layout.Groups.Select(group => group.GroupIndex != 2 ? group : group with { Entries = [.. group.Entries, entry] })],
            },
        };
        ShaderProgramDesc Ending(uint end) => main with
        {
            UniformBlocks = [.. main.UniformBlocks.Select(block => block is not { Group: 2, Binding: 7 } ? block
                : block with { Fields = [.. block.Fields, new UniformFieldDesc("more", end - 16, 16)] })],
        };
        await Assert.That(MaterialPrograms.OwnParametersOf(With(new(22, Stages, BindingResourceType.SampledTexture)))!.TextureBindings)
            .IsEquivalentTo(new[] { 9u, 22u });
        await Assert.That(MaterialPrograms.OwnParametersOf(With(new(23, Stages, BindingResourceType.SampledTexture)))).IsNull();
        await Assert.That(MaterialPrograms.OwnParametersOf(With(new(10, Stages, BindingResourceType.SampledTexture, Count: 4)))).IsNull();
        await Assert.That(MaterialPrograms.OwnParametersOf(With(new(10, Stages, BindingResourceType.SampledTexture3D)))).IsNull();
        await Assert.That(MaterialPrograms.OwnParametersOf(With(new(10, Stages, BindingResourceType.ReadonlyStorageBuffer)))).IsNull();
        await Assert.That(MaterialPrograms.OwnParametersOf(With(new(10, Stages, BindingResourceType.Sampler)))).IsNull();
        await Assert.That(MaterialPrograms.OwnParametersOf(Ending(MaterialTable.ParameterBytes))!.BlockBytes).IsEqualTo(MaterialTable.ParameterBytes);
        await Assert.That(MaterialPrograms.OwnParametersOf(Ending(MaterialTable.ParameterBytes + 16))).IsNull();
    }
}
