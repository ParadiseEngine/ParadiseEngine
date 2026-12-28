using System.Numerics;
using System.Runtime.InteropServices;
using Paradise.Rendering.WebGPU;
using ProjectionCase = Paradise.Rendering.Pbr.Test.LightCullingTests.ProjectionCase;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>Decals beyond 32 and fog volumes beyond 16 on the GPU (#621): the compute pass bins them as
/// <see cref="ClusterBinning"/> does, set for set, and a frame draws the same picture from its sets as it does walking
/// every decal and every volume, since the sets only cull.</summary>
public class FroxelVolumeTests
{
    private const uint Size = 128;

    private static IReadbackRenderer? Backend()
    {
        try { return TestBackend.CreateHeadless(Size, Size); }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter available on this host: {error.Message}");
            return null;
        }
    }

    private static byte[] Render(PbrRenderer pbr, IReadbackRenderer backend, PbrScene scene)
    {
        pbr.RenderFrame(scene);
        return backend.ReadbackColor(out _, out _).ToArray();
    }

    /// <summary>A floor seen from above and aside, under a dim sun and a flat sky: something for decals to land on.</summary>
    private static PbrScene DecalScene(PbrRenderer pbr, ProjectionCase projectionKind = ProjectionCase.Perspective)
    {
        var (vertices, indices) = Procedural.UnitCube();
        var mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, pbr.Materials.AddDefaultMaterial(new Vector4(0.5f, 0.5f, 0.5f, 1f)))]);
        var eye = new Vector3(0f, 4f, 7f);
        var scene = new PbrScene
        {
            Camera = new PbrCamera
            {
                View = PbrMath.LookAt(eye, Vector3.Zero, Vector3.UnitY),
                Projection = LightCullingTests.Projection(projectionKind, 1f, 0.1f, 100f),
                Position = eye,
            },
            Ambient = new PbrAmbient { Sky = new Vector3(0.3f), Flat = true },
            Bloom = new PbrBloom { Enabled = false },
            Tonemap = new PbrTonemap { Mode = PbrTonemapMode.Linear },
        };
        scene.Instances.Add(new PbrInstance
        {
            Mesh = mesh,
            Model = Matrix4x4.CreateScale(new Vector3(12f, 0.1f, 12f)) * Matrix4x4.CreateTranslation(0f, -0.05f, 0f),
        });
        scene.Lights.Add(new PbrLight { Type = PbrLightType.Directional, Direction = Vector3.Normalize(new Vector3(0.3f, 1f, 0.2f)), Intensity = 1.5f });
        return scene;
    }

    /// <summary>Decals projected down onto the floor on a grid: hard-edged, so that a set that misses one shows; turned,
    /// overlapping their neighbours, in four tints, and painted in an order that is not the list's.</summary>
    private static void AddDecals(PbrScene scene, int count)
    {
        var materials = new PbrDecalMaterial[4];
        for (var m = 0; m < materials.Length; m++)
        {
            materials[m] = new PbrDecalMaterial
            {
                Color = new Vector4(m % 2, m / 2, 1f - m / 3f, 0.7f),
                MaterialWeight = 0.5f,
                Roughness = 0.3f + m * 0.2f,
            };
        }
        var side = (int)MathF.Ceiling(MathF.Sqrt(count));
        var down = Matrix4x4.CreateRotationX(-MathF.PI / 2f);
        for (var i = 0; i < count; i++)
        {
            var size = 11f / side * 1.7f;
            scene.Decals.Volumes.Add(new PbrDecal
            {
                Material = materials[i % materials.Length],
                Model = Matrix4x4.CreateScale(size, size, 1f) * down * Matrix4x4.CreateRotationY(i * 0.7f)
                    * Matrix4x4.CreateTranslation(((i % side + 0.5f) / side - 0.5f) * 11f, 0f, ((i / side + 0.5f) / side - 0.5f) * 11f),
                Order = i * 7 % 5,
                EdgeFade = 0f,
                DepthFade = 0f,
            });
        }
    }

    /// <summary>The list buffer one frame's binning left, with where its lists may lie.</summary>
    private sealed record ReadBack(uint[] Words, ClusterGrid Grid, float[] Depths, int FirstSlotWord, int Cursor, int MaskedSlots);

    private static ReadBack Read(IReadbackRenderer backend, LightCullingFeature culling)
    {
        var words = MemoryMarshal.Cast<byte, uint>(backend.ReadbackBuffer(culling.ListBuffer, 0, culling.ListBufferBytes)).ToArray();
        var cursor = culling.ReservedLists
            ? (int)MemoryMarshal.Read<uint>(backend.ReadbackBuffer(culling.CursorBuffer, 0, sizeof(uint)))
            : culling.FirstFroxelSlotWord;
        var depths = new float[ClusterBinning.ZSlices + 1];
        ClusterBinning.FillSliceDepths(culling.Near, culling.Far, depths);
        return new ReadBack(words, culling.Grid, depths, culling.FirstFroxelSlotWord, cursor, culling.MaskedSlots);
    }

    /// <summary>A table's sets, read from the shader's buffer, are the twin's: slot for slot and in ascending order, the
    /// slots below the mask limit in the masks and the rest in a list. Returns how many slots the sets hold together.</summary>
    private static long AssertTableMatches(ReadBack frame, int firstRecord, int sets, int[] starts, List<ushort> slots, string what)
    {
        var held = 0L;
        for (var set = 0; set < sets; set++)
        {
            var expected = slots.GetRange(starts[set], starts[set + 1] - starts[set]);
            var read = FroxelLightLayout.ReadList(frame.Words, firstRecord + set);
            if (!read.SequenceEqual(expected))
                throw new InvalidOperationException(
                    $"{what} set {set}: the shader holds [{string.Join(", ", read)}], the twin [{string.Join(", ", expected)}].");
            var (_, listed) = FroxelLightLayout.ListOf(frame.Words, firstRecord + set);
            if (listed != expected.Count(slot => slot >= frame.MaskedSlots))
                throw new InvalidOperationException($"{what} set {set} lists {listed} slots, not its slots from {frame.MaskedSlots} up.");
            held += expected.Count;
        }
        return held;
    }

    /// <summary>Every list of every table lies on words of its own, between where binning began reserving and where it
    /// stopped.</summary>
    private static void AssertListsAreTheirOwn(ReadBack frame, FroxelTables tables)
    {
        var owner = new int[frame.Words.Length];
        var records = tables.RecordsWords / FroxelLightLayout.RecordWords;
        for (var record = FroxelLightLayout.FirstFroxelRecord; record < records; record++)
        {
            var (first, count) = FroxelLightLayout.ListOf(frame.Words, record);
            var words = FroxelLightLayout.SlotWords(count);
            if (words > 0 && (first < frame.FirstSlotWord || first + words > frame.Cursor))
                throw new InvalidOperationException(
                    $"Record {record}'s list, words {first} to {first + words}, lies outside the {frame.FirstSlotWord} to {frame.Cursor} binning reserved.");
            for (var word = first; word < first + words; word++)
            {
                if (owner[word] != 0) throw new InvalidOperationException($"Records {owner[word]} and {record} both hold word {word}.");
                owner[word] = record;
            }
        }
        if (frame.Cursor > frame.Words.Length)
            throw new InvalidOperationException($"Binning reserved up to word {frame.Cursor} of a buffer of {frame.Words.Length}.");
    }

    /// <summary>The lights' sets beside the other tables are still the twin's.</summary>
    private static void AssertLightsMatch(ReadBack frame, LightCullingFeature culling)
    {
        var starts = new int[frame.Grid.FroxelCount + 1];
        var slots = new List<ushort>();
        ClusterBinning.Bin(frame.Grid, frame.Depths, culling.LightsForTest, starts, slots);
        AssertTableMatches(frame, FroxelLightLayout.FirstFroxelRecord, frame.Grid.FroxelCount, starts, slots, "Light");
    }

    [Test]
    [Arguments(ProjectionCase.Perspective)]
    [Arguments(ProjectionCase.Orthographic)]
    [Arguments(ProjectionCase.OffCenterOrthographic)]
    [Arguments(ProjectionCase.OffCenterPerspective)]
    [Arguments(ProjectionCase.JitteredPerspective)]
    public async Task the_compute_pass_bins_decals_exactly_as_the_cpu_twin_does(ProjectionCase projectionKind)
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var culling = pbr.Pipeline.Find<LightCullingFeature>()!;
        var scene = DecalScene(pbr, projectionKind);
        AddDecals(scene, 90);
        for (var i = 0; i < 70; i++)
        {
            scene.Lights.Add(new PbrLight
            {
                Type = PbrLightType.Point, Position = new Vector3(i % 9 - 4f, 0.5f, i / 9 - 4f), Range = 1.5f, Intensity = 0.2f,
            });
        }
        // Masks and lists as a frame of 90 has them; lists alone; and the two split low.
        foreach (var maskedSlots in (int[])[FroxelLightLayout.MaskedSlots, 0, 21])
        {
            culling.MaskedSlots = maskedSlots;
            pbr.RenderFrame(scene);
            var frame = Read(backend, culling);
            await Assert.That(culling.Active).IsTrue();
            await Assert.That(culling.DecalBoxesForTest.Length).IsEqualTo(90);
            await Assert.That(culling.Tables.DecalRecord).IsEqualTo(FroxelLightLayout.FirstFroxelRecord + frame.Grid.FroxelCount);

            var starts = new int[frame.Grid.FroxelCount + 1];
            var slots = new List<ushort>();
            ClusterBinning.BinBoxes(frame.Grid, frame.Depths, culling.DecalBoxesForTest, starts, slots);
            var held = AssertTableMatches(frame, culling.Tables.DecalRecord, frame.Grid.FroxelCount, starts, slots, "Decal");
            AssertLightsMatch(frame, culling);
            AssertListsAreTheirOwn(frame, culling.Tables);
            // Not vacuous: the sets name decals, and cull most of them from most froxels.
            await Assert.That(held).IsGreaterThan(0);
            await Assert.That(held).IsLessThan((long)frame.Grid.FroxelCount * 90 / 4);
            await Assert.That(frame.Cursor).IsGreaterThan(frame.FirstSlotWord);
        }
    }

    /// <summary>A frame of more decals than it drew before #621, and of more than the masks hold: from its sets it draws
    /// what it draws walking every decal, with the masks and the lists split wherever.</summary>
    [Test]
    [Arguments(33)]
    [Arguments(65)]
    [Arguments(200)]
    [Arguments(PbrDecals.MaxDecals)]
    public async Task decals_past_32_draw_the_same_from_their_sets_and_without_them(int count)
    {
        using var backend = Backend();
        if (backend is null) return;
        var switches = new FeatureSwitches();
        using var pbr = new PbrRenderer(backend, switches, Size, Size) { DecalBudget = PbrDecals.MaxDecals };
        var culling = pbr.Pipeline.Find<LightCullingFeature>()!;
        var decals = pbr.Pipeline.Find<DecalFeature>()!;
        var scene = DecalScene(pbr);
        var bare = Render(pbr, backend, scene);
        AddDecals(scene, count);

        var binned = Render(pbr, backend, scene);
        await Assert.That(culling.Active).IsTrue();
        await Assert.That(culling.Tables.Decals).IsTrue();
        await Assert.That(decals.ActiveDecalCount).IsEqualTo(count);
        await Assert.That(pbr.LastDroppedDecals).IsEqualTo(0);
        await Assert.That(binned.Zip(bare).Count(pair => pair.First != pair.Second)).IsGreaterThan(2000);

        switches.Set(PbrFeatures.LightCulling.Id, false);
        var walked = Render(pbr, backend, scene);
        await Assert.That(culling.Active).IsFalse();
        await Assert.That(walked.AsSpan().SequenceEqual(binned)).IsTrue();

        switches.Set(PbrFeatures.LightCulling.Id, true);
        foreach (var maskedSlots in (int[])[0, 5, 40])
        {
            culling.MaskedSlots = maskedSlots;
            await Assert.That(Render(pbr, backend, scene).AsSpan().SequenceEqual(binned)).IsTrue().Because($"lists from slot {maskedSlots}");
        }

        // The budget's first decals draw another picture, and the rest are counted.
        culling.MaskedSlots = FroxelLightLayout.MaskedSlots;
        pbr.DecalBudget = 20;
        var budgeted = Render(pbr, backend, scene);
        await Assert.That(pbr.LastDroppedDecals).IsEqualTo(count - 20);
        await Assert.That(budgeted.AsSpan().SequenceEqual(binned)).IsFalse();
    }

    /// <summary>The slot is the paint order, and a set is walked lowest slot first through its masks and then its list:
    /// of two decals over the same spot, one early in the masks and one late in a list, the later one shows, whichever
    /// stands first in the scene's list.</summary>
    [Test]
    public async Task a_decal_in_a_list_paints_over_one_in_the_masks_by_its_order()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var culling = pbr.Pipeline.Find<LightCullingFeature>()!;
        var scene = DecalScene(pbr);
        PbrDecal Paint(Vector3 color, int order) => new()
        {
            Material = new PbrDecalMaterial { Color = new Vector4(color, 1f), EmissionWeight = 1f, Emission = color },
            Model = Matrix4x4.CreateScale(4f, 4f, 1f) * Matrix4x4.CreateRotationX(-MathF.PI / 2f),
            Order = order,
        };
        var red = Paint(Vector3.UnitX, order: 100);
        var green = Paint(Vector3.UnitY, order: -100);
        scene.Decals.Volumes.Add(red);
        // Seventy more between the two in paint order, off in a corner: the first takes slot 0, the last slot 71.
        var filler = new PbrDecalMaterial();
        for (var i = 0; i < 70; i++)
            scene.Decals.Volumes.Add(new PbrDecal { Material = filler, Model = Matrix4x4.CreateScale(0.2f) * Matrix4x4.CreateTranslation(-5.5f, 0f, -5.5f) });
        scene.Decals.Volumes.Add(green);

        Vector3 Centre(byte[] pixels)
        {
            var i = ((int)Size / 2 * (int)Size + (int)Size / 2) * 4;
            return backend.ColorFormat is TextureFormat.Bgra8Unorm or TextureFormat.Bgra8UnormSrgb
                ? new Vector3(pixels[i + 2], pixels[i + 1], pixels[i]) : new Vector3(pixels[i], pixels[i + 1], pixels[i + 2]);
        }
        var redOnTop = Centre(Render(pbr, backend, scene));
        await Assert.That(culling.ReservedLists).IsTrue();
        await Assert.That(redOnTop.X).IsGreaterThan(redOnTop.Y + 100f);

        (red.Order, green.Order) = (green.Order, red.Order);
        var greenOnTop = Centre(Render(pbr, backend, scene));
        await Assert.That(greenOnTop.Y).IsGreaterThan(greenOnTop.X + 100f);
    }

    /// <summary>Fog seen down -Z through a camera whose near and far planes the medium reaches past, as
    /// <see cref="FogTests"/> has it.</summary>
    private static PbrScene FogScene(PbrFogIntegration integration, bool perspective)
    {
        var scene = new PbrScene
        {
            Camera = new PbrCamera
            {
                View = PbrMath.LookAt(new Vector3(0, 0, 2), Vector3.Zero, Vector3.UnitY),
                Projection = perspective ? PbrMath.Perspective(MathF.PI / 3f, 1, 1f, 8f) : PbrMath.Orthographic(4f, 1, 1f, 8f),
                Position = new Vector3(0, 0, 2),
            },
            ClearColor = new ColorRgba(0.2f, 0.3f, 0.4f, 1),
            Tonemap = new PbrTonemap { Mode = PbrTonemapMode.Linear },
            Fog = new PbrFog
            {
                Enabled = true, Density = 0.02f, HeightFalloff = 0, MaxDistance = 12f, Steps = 48,
                Color = Vector3.Zero, LightScattering = true, Albedo = Vector3.One, Anisotropy = 0,
                Integration = integration, Froxels = new PbrFroxelGrid(32, 32, 48), TemporalBlend = 0,
            },
        };
        scene.Lights.Add(new PbrLight { Type = PbrLightType.Directional, Direction = -Vector3.UnitZ, Intensity = 0.6f });
        scene.Lights.Add(new PbrLight { Type = PbrLightType.Point, Position = new Vector3(0.5f, 0.2f, -1f), Range = 3f, Intensity = 3f });
        return scene;
    }

    /// <summary>Volumes all through the fog: before the camera's near plane (depth 1), within its range, and past its
    /// far plane (depth 8), turned, of every size, some thinner than a step.</summary>
    private static void AddFogVolumes(PbrScene scene, int count)
    {
        var random = new Random(621);
        float Next(float low, float high) => low + (float)random.NextDouble() * (high - low);
        for (var i = 0; i < count; i++)
        {
            scene.FogVolumes.Add(new PbrFogVolume
            {
                Transform = Matrix4x4.CreateScale(Next(0.2f, 1.2f), Next(0.2f, 1.2f), i % 4 == 0 ? Next(0.02f, 0.1f) : Next(0.2f, 1.2f))
                    * Matrix4x4.CreateFromYawPitchRoll(Next(0f, MathF.Tau), Next(0f, MathF.Tau), 0f)
                    * Matrix4x4.CreateTranslation(Next(-2.2f, 2.2f), Next(-2.2f, 2.2f), Next(-10f, 1.6f)),
                Density = Next(0.2f, 1.5f),
                Albedo = new Vector3(Next(0.3f, 1f), Next(0.3f, 1f), Next(0.3f, 1f)),
            });
        }
    }

    [Test]
    [Arguments(PbrFogIntegration.Froxels, true)]
    [Arguments(PbrFogIntegration.Froxels, false)]
    [Arguments(PbrFogIntegration.RayMarch, true)]
    [Arguments(PbrFogIntegration.RayMarch, false)]
    public async Task the_compute_pass_bins_fog_volumes_exactly_as_the_cpu_twin_does(PbrFogIntegration integration, bool perspective)
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var culling = pbr.Pipeline.Find<LightCullingFeature>()!;
        var scene = FogScene(integration, perspective);
        AddFogVolumes(scene, 90);
        foreach (var maskedSlots in (int[])[FroxelLightLayout.MaskedSlots, 0, 21])
        {
            culling.MaskedSlots = maskedSlots;
            pbr.RenderFrame(scene);
            var frame = Read(backend, culling);
            var tables = culling.Tables;
            await Assert.That(culling.Active).IsTrue();
            await Assert.That(culling.FogVolumeBoxesForTest.Length).IsEqualTo(90);
            // No decals in this frame: the volumes' table follows the lights' records.
            await Assert.That(tables.FogVolumeRecord).IsEqualTo(FroxelLightLayout.FirstFroxelRecord + frame.Grid.FroxelCount);
            await Assert.That(tables.FogColumns).IsEqualTo(integration == PbrFogIntegration.RayMarch);

            var sets = tables.FogVolumeSets;
            await Assert.That(sets).IsEqualTo(tables.FogColumns ? frame.Grid.TilesX * frame.Grid.TilesY : frame.Grid.FroxelCount);
            var starts = new int[sets + 1];
            var slots = new List<ushort>();
            if (tables.FogColumns) ClusterBinning.BinColumns(frame.Grid, culling.FogVolumeBoxesForTest, starts, slots);
            else ClusterBinning.BinBoxes(frame.Grid, frame.Depths, culling.FogVolumeBoxesForTest, starts, slots);
            var held = AssertTableMatches(frame, tables.FogVolumeRecord, sets, starts, slots, "Fog volume");
            AssertLightsMatch(frame, culling);
            AssertListsAreTheirOwn(frame, tables);
            await Assert.That(held).IsGreaterThan(0);
            await Assert.That(held).IsLessThan((long)sets * 90);
        }
    }

    /// <summary>A fog of more volumes than a scene held before #621, and of more than the masks hold: from the sets it is
    /// the fog that walking every volume makes, in the froxel grid and marched, with volumes before the near plane and
    /// past the far one, where the froxel sets end and the march's tile sets do not.</summary>
    [Test]
    [Arguments(PbrFogIntegration.Froxels, true, 17)]
    [Arguments(PbrFogIntegration.Froxels, true, 300)]
    [Arguments(PbrFogIntegration.Froxels, false, 80)]
    [Arguments(PbrFogIntegration.RayMarch, true, 17)]
    [Arguments(PbrFogIntegration.RayMarch, true, 300)]
    [Arguments(PbrFogIntegration.RayMarch, false, 80)]
    public async Task fog_volumes_past_16_fog_the_same_from_their_sets_and_without_them(PbrFogIntegration integration, bool perspective, int count)
    {
        using var backend = Backend();
        if (backend is null) return;
        var switches = new FeatureSwitches();
        using var pbr = new PbrRenderer(backend, switches, Size, Size) { FogVolumeBudget = PbrFogVolume.MaxPerScene };
        var culling = pbr.Pipeline.Find<LightCullingFeature>()!;
        var scene = FogScene(integration, perspective);
        var bare = Render(pbr, backend, scene);
        AddFogVolumes(scene, count);

        var binned = Render(pbr, backend, scene);
        await Assert.That(culling.Active).IsTrue();
        await Assert.That(culling.Tables.FogVolumes).IsTrue();
        await Assert.That(pbr.LastDroppedFogVolumes).IsEqualTo(0);
        await Assert.That(binned.Zip(bare).Count(pair => pair.First != pair.Second)).IsGreaterThan(2000);

        switches.Set(PbrFeatures.LightCulling.Id, false);
        var walked = Render(pbr, backend, scene);
        await Assert.That(culling.Active).IsFalse();
        await Assert.That(walked.AsSpan().SequenceEqual(binned)).IsTrue();

        switches.Set(PbrFeatures.LightCulling.Id, true);
        foreach (var maskedSlots in (int[])[0, 5, 40])
        {
            culling.MaskedSlots = maskedSlots;
            await Assert.That(Render(pbr, backend, scene).AsSpan().SequenceEqual(binned)).IsTrue().Because($"lists from slot {maskedSlots}");
        }

        culling.MaskedSlots = FroxelLightLayout.MaskedSlots;
        pbr.FogVolumeBudget = 10;
        var budgeted = Render(pbr, backend, scene);
        await Assert.That(pbr.LastDroppedFogVolumes).IsEqualTo(count - 10);
        await Assert.That(budgeted.AsSpan().SequenceEqual(binned)).IsFalse();
    }
}
