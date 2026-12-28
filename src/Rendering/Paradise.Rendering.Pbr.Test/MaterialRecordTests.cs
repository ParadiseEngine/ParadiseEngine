using System.Numerics;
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
        scene.Visibility.MaterialRecords = records;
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
        scene.Visibility.MaterialRecords = records;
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
        scene.Visibility.MaterialRecords = records;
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
        sceneBound.Visibility.MaterialRecords = false;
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
        byte[] Draw(bool records, out int withRecord, out PbrRunCounts runs)
        {
            using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
            var ids = Enumerable.Range(0, PbrRenderer.MaxMaterialRecords + 4)
                .Select(seed => pbr.Materials.AddMaterial(new PbrMaterialDesc { BaseColorFactor = Color(seed), RoughnessFactor = 0.5f }))
                .ToArray();
            withRecord = ids.Count(id => pbr.Materials.RecordOf(id) >= 0);
            var (vertices, indices) = Procedural.UnitCube();
            var scene = EmptyScene(occlusion: false, 4, 2);
            scene.Visibility.MaterialRecords = records;
            // The last four of the table, and the four past it.
            for (var i = 0; i < 8; i++)
                scene.Instances.Add(new PbrInstance
                {
                    Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, ids[PbrRenderer.MaxMaterialRecords - 4 + i])]),
                    Model = Matrix4x4.CreateScale(0.45f) * Matrix4x4.CreateTranslation((i % 4 - 1.5f) * 1.15f, 0f, -(i / 4) * 1.15f),
                });
            for (var frame = 0; frame < 2; frame++) GpuDrivenTests.Render(backend, pbr, scene);
            runs = pbr.LastPathReport.Runs(PbrGeometryPass.Main);
            return backend.ReadbackColor(out _, out _).ToArray();
        }

        var bound = Draw(records: false, out _, out var boundRuns);
        var read = Draw(records: true, out var withRecord, out var readRuns);
        await Assert.That(withRecord).IsEqualTo(PbrRenderer.MaxMaterialRecords);
        // Four materials in one run from their records, then, through another pipeline, a run for each of the four that
        // bind a group.
        await Assert.That(readRuns.Runs).IsEqualTo(5);
        await Assert.That(readRuns.PipelineBreaks).IsEqualTo(1);
        await Assert.That(readRuns.MaterialBreaks).IsEqualTo(3);
        await Assert.That(boundRuns.MaterialBreaks).IsEqualTo(7);
        GpuDrivenTests.AssertNearlySame(bound, read, tolerance: 0, allowed: 0);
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
            scene.Visibility.MaterialRecords = records;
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
        await Assert.That(pbr.Materials.DrawRecordOf(leaf)).IsEqualTo(-1);
        await Assert.That(pbr.Materials.Records!.RecordCount).IsEqualTo(1);

        var (vertices, indices) = Procedural.UnitCube();
        var scene = EmptyScene(occlusion: false, 3, 1);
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
            ShaderStruct.VerifyStorage<MaterialRecordGpu>(program, "materialRecords");
            await Assert.That(ShaderPrograms.FindGroup(program, 2).Entries.SequenceEqual(shared.Entries)).IsTrue().Because(info.RecordProgram);
            await Assert.That(program.Modules.Any(module => module.EntryPoint == MaterialPrograms.UnmaskedEntry)).IsTrue();
            await Assert.That(program.Modules.Any(module => module.EntryPoint == MaterialPrograms.UnmaskedEntry + MaterialPrograms.FeaturedSuffix))
                .IsEqualTo(info.BindsExtended);
        }
    }
}
