namespace Paradise.Rendering.Sdf.Test;

/// <summary>The field cache (<see cref="SdfFieldCacheFeature"/>) through a real device: when it runs,
/// what it changes in a frame, and that a volume updated in part is the volume built whole.</summary>
[NotInParallel]
public class SdfFieldCacheGpuTests
{
    private const uint Size = 96;

    private static FeatureSwitches Cached(bool on = true) => new(FeatureOverrides.Parse((on ? "+" : "-") + SdfFeatures.FieldCache.Id));

    /// <summary>A wet yard: a glossy ground that reflects posts, blobs and a hard box standing on it,
    /// under a low sun whose shadows the reflections show, on the grid through buried spheres.</summary>
    private static SdfScene Yard(bool reflections = true, bool probes = false)
    {
        var scene = new SdfScene { Camera = TestFrame.Perspective(new Vector3(3.5f, 2.2f, 4.5f), new Vector3(0f, 0.4f, 0f)) };
        scene.Shapes.Add(SdfShape.Plane() with { Material = new SdfMaterial(new Vector3(0.6f), 0.15f) });
        var random = new Random(493);
        for (var i = 0; i < 24; i++)
        {
            var at = new Vector3(random.NextSingle() * 5f - 2.5f, 0f, random.NextSingle() * 5f - 3f);
            var color = new Vector3(0.3f + 0.6f * random.NextSingle(), 0.3f + 0.6f * random.NextSingle(), 0.3f + 0.6f * random.NextSingle());
            scene.Shapes.Add((i % 3) switch
            {
                0 => SdfShape.Capsule(Matrix4x4.CreateTranslation(at + new Vector3(0f, 0.6f, 0f)), 0.06f, 0.5f) with { Material = new SdfMaterial(color, 0.5f) },
                1 => SdfShape.Sphere(at + new Vector3(0f, 0.3f, 0f), 0.3f) with { Smoothness = 0.15f, Material = new SdfMaterial(color, 0.3f) },
                _ => SdfShape.Box(Matrix4x4.CreateRotationY(at.X) * Matrix4x4.CreateTranslation(at + new Vector3(0f, 0.25f, 0f)), new Vector3(0.25f), 0.03f) with
                {
                    Material = new SdfMaterial(color, 0.6f),
                },
            });
        }
        scene.Lights.Add(new SdfLight { Direction = new Vector3(0.8f, 0.45f, 0.3f), Intensity = 2f });
        scene.Reflections = new SdfReflections { Enabled = reflections, MaxRoughness = 0.5f };
        scene.Gi = new SdfGi { Enabled = probes, BoundsMin = new Vector3(-3f, -0.5f, -3.5f), BoundsMax = new Vector3(3f, 2f, 2.5f), ProbeSpacing = 0.75f };
        return TestFrame.WithFarShapes(scene);
    }

    private static (int Differing, int Largest) Compare(byte[] a, byte[] b, int tolerance)
    {
        var (differing, largest) = (0, 0);
        for (var y = 0; y < Size; y++)
        for (var x = 0; x < Size; x++)
        {
            var (p, q) = (TestFrame.Pixel(a, Size, x, y), TestFrame.Pixel(b, Size, x, y));
            var difference = Math.Max(Math.Abs(p.R - q.R), Math.Max(Math.Abs(p.G - q.G), Math.Abs(p.B - q.B)));
            largest = Math.Max(largest, difference);
            if (difference > tolerance) differing++;
        }
        return (differing, largest);
    }

    [Test]
    public async Task the_cache_is_opt_in_and_serves_grid_scenes_that_trace_reflections_or_probes()
    {
        using var backend = TestFrame.Backend(Size);
        if (backend is null) return;
        var scene = Yard();

        // Off by default: the frame runs the programs it always did.
        using (var plain = new SdfRenderer(backend, new FeatureSwitches(), Size, Size))
        {
            for (var frame = 0; frame < 2; frame++) TestFrame.Render(backend, plain, scene);
            await Assert.That(plain.Pipeline.Find<SdfFieldCacheFeature>()!.Ran).IsFalse();
            await Assert.That(plain.Pipeline.Find<SdfSceneFeature>()!.UsedFieldCache).IsFalse();
        }

        var switches = Cached();
        using var renderer = new SdfRenderer(backend, switches, Size, Size);
        var cache = renderer.Pipeline.Find<SdfFieldCacheFeature>()!;
        var feature = renderer.Pipeline.Find<SdfSceneFeature>()!;
        // The frame that packs the scene changes it throughout: it draws without the cache, which
        // is built once the scene holds still, and kept while it does.
        var uncached = TestFrame.Render(backend, renderer, scene);
        await Assert.That(cache.Ran).IsFalse();
        await Assert.That(feature.UsedFieldCache).IsFalse();
        var built = TestFrame.Render(backend, renderer, scene);
        await Assert.That(renderer.LastPassNames.SequenceEqual(["Sdf.FieldCache", "Sdf.Cone", "Sdf.Scene", "Sdf.Composite"])).IsTrue();
        await Assert.That(cache.BricksBuilt).IsEqualTo(cache.Bricks);
        await Assert.That(feature.UsedFieldCache).IsTrue();
        var kept = TestFrame.Render(backend, renderer, scene);
        await Assert.That(renderer.LastPassNames.SequenceEqual(["Sdf.Cone", "Sdf.Scene", "Sdf.Composite"])).IsTrue();
        await Assert.That(cache.Ran).IsTrue();
        await Assert.That(feature.UsedFieldCache).IsTrue();
        await Assert.That(kept.SequenceEqual(built)).IsTrue();
        // The volume is the grid's, two texels to a cell's side.
        var grid = renderer.SceneData.Grid;
        await Assert.That(cache.Texels).IsEqualTo((grid.Dims.X * 2, grid.Dims.Y * 2, grid.Dims.Z * 2));

        // Switched off, the frame is the one it drew before the cache was built.
        switches.Set(SdfFeatures.FieldCache.Id, false);
        await Assert.That(TestFrame.Render(backend, renderer, scene).SequenceEqual(uncached)).IsTrue();
        await Assert.That(cache.Ran).IsFalse();
        await Assert.That(feature.UsedFieldCache).IsFalse();
        switches.Set(SdfFeatures.FieldCache.Id, true);

        // Without reflections or probes no ray it serves is traced; the same scene the grid does not
        // serve has no grid to cache.
        var dry = Yard(reflections: false);
        for (var frame = 0; frame < 2; frame++) TestFrame.Render(backend, renderer, dry);
        await Assert.That(cache.Ran).IsFalse();
        var small = Yard();
        small.Shapes.RemoveRange(25, small.Shapes.Count - 25);
        for (var frame = 0; frame < 2; frame++) TestFrame.Render(backend, renderer, small);
        await Assert.That(cache.Ran).IsFalse();
        await Assert.That(feature.UsedGrid).IsFalse();

        // Probes alone: their rays read it, the scene pass, which traces no reflection, does not.
        var lit = Yard(reflections: false, probes: true);
        for (var frame = 0; frame < 3; frame++) TestFrame.Render(backend, renderer, lit);
        await Assert.That(cache.Ran).IsTrue();
        await Assert.That(renderer.Pipeline.Find<SdfGiFeature>()!.UsedFieldCache).IsTrue();
        await Assert.That(feature.UsedFieldCache).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task reflections_and_probes_through_the_cache_light_the_scene_as_the_field_does(bool probes)
    {
        byte[] Draw(bool cached)
        {
            using var backend = TestFrame.Backend(Size)!;
            using var renderer = new SdfRenderer(backend, Cached(cached), Size, Size);
            var scene = Yard(probes: probes);
            byte[] pixels = [];
            // Long enough for the probes to settle.
            for (var frame = 0; frame < (probes ? 60 : 2); frame++) pixels = TestFrame.Render(backend, renderer, scene);
            if (renderer.Pipeline.Find<SdfSceneFeature>()!.UsedFieldCache != cached) throw new InvalidOperationException("The frame ran the wrong programs.");
            return pixels;
        }

        if (TestFrame.Backend(Size) is not { } probe) return;
        probe.Dispose();
        var (differing, largest) = Compare(Draw(cached: false), Draw(cached: true), 4);
        // What the rays hit is the field's; the shadows lighting it, read from the cache, fall a little
        // differently at the edges of thin casters. (13 of these 9,216 pixels differ by more than 4
        // levels, by 25 at most, on the adapter they were measured on.)
        await Assert.That(differing).IsLessThan((int)(Size * Size) / 200);
        await Assert.That(largest).IsLessThan(48);
    }

    [Test]
    public async Task a_volume_updated_where_items_moved_is_the_volume_a_new_renderer_builds()
    {
        using var backend = TestFrame.Backend(Size);
        if (backend is null) return;
        var scene = SdfGridTests.Mixed(out var side);
        scene.Camera = TestFrame.Perspective(new Vector3(0f, 8f, side * 0.6f), Vector3.Zero, far: 200f);
        scene.Lights.Add(new SdfLight { Direction = new Vector3(0.5f, 0.9f, 0.35f), Intensity = 2f });
        scene.Reflections = new SdfReflections { Enabled = true, MaxRoughness = 1f };
        using var moving = new SdfRenderer(backend, Cached(), Size, Size);
        var cache = moving.Pipeline.Find<SdfFieldCacheFeature>()!;
        for (var frame = 0; frame < 2; frame++) TestFrame.Render(backend, moving, scene);
        await Assert.That(cache.BricksBuilt).IsEqualTo(cache.Bricks);

        // Each frame nudges a few hard shapes and carries a few instances across cells: the grid
        // patches its lists, and the cache builds again only the bricks they reach.
        var random = new Random(8);
        var hard = Enumerable.Range(1, scene.Shapes.Count - 3)
            .Where(i => scene.Shapes[i].Smoothness == 0f && scene.Shapes[i].Operation == SdfOperation.Union && scene.Shapes[i].Transform.Translation.Length() < side * 0.3f)
            .ToArray();
        var inner = Enumerable.Range(0, scene.Instances.Count).Where(k => scene.Instances[k].Transform.Translation.Length() < side * 0.3f).ToArray();
        byte[] drawn = [];
        var partial = 0;
        for (var frame = 0; frame < 6; frame++)
        {
            for (var m = 0; m < 4; m++)
            {
                // One a frame jumps, so that where it was lies apart from where it is.
                var i = hard[random.Next(hard.Length)];
                var step = m == 0 ? 6f : 1f;
                scene.Shapes[i] = scene.Shapes[i] with { Transform = scene.Shapes[i].Transform * Matrix4x4.CreateTranslation(step * (random.NextSingle() - 0.5f), 0f, step * (random.NextSingle() - 0.5f)) };
            }
            for (var m = 0; m < 2; m++)
            {
                var k = inner[random.Next(inner.Length)];
                scene.Instances[k] = scene.Instances[k] with { Transform = scene.Instances[k].Transform * Matrix4x4.CreateTranslation(0.6f, 0f, 0.3f) };
            }
            drawn = TestFrame.Render(backend, moving, scene);
            await Assert.That(cache.Ran).IsTrue();
            if (cache.BricksBuilt > 0 && cache.BricksBuilt < cache.Bricks / 2) partial++;
        }
        await Assert.That(partial).IsGreaterThanOrEqualTo(4);

        // A new renderer builds the whole volume once the scene holds still: the same texels, in
        // every cell a sample reads them in, and the same frame.
        using var fresh = new SdfRenderer(backend, Cached(), Size, Size);
        fresh.SceneData.GpuBuild.AlwaysKeepsLists = true;
        byte[] redrawn = [];
        for (var frame = 0; frame < 2; frame++) redrawn = TestFrame.Render(backend, fresh, scene);
        var whole = fresh.Pipeline.Find<SdfFieldCacheFeature>()!;
        await Assert.That(whole.BricksBuilt).IsEqualTo(cache.Bricks);
        await Assert.That(whole.Texels).IsEqualTo(cache.Texels);
        var (updated, built) = (ReadVolume(backend, cache), ReadVolume(backend, whole));
        var grid = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(
            backend.ReadbackBuffer(fresh.SceneData.GridBuffer, 0, fresh.SceneData.GridBytes)).ToArray();
        var (tx, ty, tz) = whole.Texels;
        var (read, stale) = (0, 0);
        for (var z = 0; z < tz; z++)
        for (var y = 0; y < ty; y++)
        for (var x = 0; x < tx; x++)
        {
            var cell = x / 2 + (int)grid[0] * (y / 2 + (int)grid[1] * (z / 2));
            var record = SdfGrid.HeaderUints + SdfGrid.CellUints * cell;
            // Read only where the cell lists something and is not far from all of it.
            if (grid[record + 1] == 0 || (grid[record + 2] & 2u) != 0) continue;
            read++;
            var texel = x + tx * (y + ty * z);
            if (updated[texel] != built[texel]) stale++;
        }
        await Assert.That(read).IsGreaterThan(1000);
        await Assert.That(stale).IsEqualTo(0);
        await Assert.That(drawn.SequenceEqual(redrawn)).IsTrue();
    }

    private struct ReadbackDims
    {
        public uint X;
        public uint Y;
        public uint Z;
        public uint W;
    }

    /// <summary>Every texel of a renderer's field cache volume, in x, then y, then z order.</summary>
    private static Vector4[] ReadVolume(IReadbackRenderer backend, SdfFieldCacheFeature cache)
    {
        var (x, y, z) = cache.Texels;
        var program = ShaderProgramLoader.Load(typeof(SdfFieldCacheGpuTests).Assembly, "Shaders.fieldCacheReadback");
        var pipeline = backend.CreateComputePipeline(program);
        var dims = new ReadbackDims { X = (uint)x, Y = (uint)y, Z = (uint)z, W = 0u };
        var uniforms = backend.CreateBufferWithData(new BufferDesc("Test.CacheReadback", 16, BufferUsage.Uniform),
            System.Runtime.InteropServices.MemoryMarshal.CreateReadOnlySpan(ref dims, 1));
        var bytes = (ulong)x * (ulong)y * (ulong)z * 16;
        var texels = backend.CreateBuffer(new BufferDesc("Test.CacheTexels", bytes, BufferUsage.Storage | BufferUsage.CopySrc));
        var group = backend.CreateBindGroup(new BindGroupDesc("Test.CacheReadback", program.Layout.Groups[0],
        new[]
        {
            BindGroupEntryDesc.ForTexture(0, cache.VolumeTexture),
            BindGroupEntryDesc.ForBuffer(1, texels, 0, bytes),
            BindGroupEntryDesc.ForBuffer(2, uniforms, 0, 16),
        }));
        var commands = new System.Buffers.ArrayBufferWriter<RenderCommand>(8);
        var encoder = new RenderCommandEncoder(commands);
        encoder.BeginComputePass();
        encoder.SetComputePipeline(pipeline);
        encoder.SetBindGroup(0, group);
        encoder.Dispatch(new DispatchCommand((uint)(x + 3) / 4, (uint)(y + 3) / 4, (uint)(z + 3) / 4));
        encoder.EndComputePass();
        backend.SubmitOffscreen(new RenderCommandStream(commands.WrittenMemory, ReadOnlyMemory<RenderPassDesc>.Empty));
        var read = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Vector4>(backend.ReadbackBuffer(texels, 0, bytes)).ToArray();
        backend.DestroyBindGroup(group);
        backend.DestroyBuffer(texels);
        backend.DestroyBuffer(uniforms);
        backend.DestroyComputePipeline(pipeline);
        return read;
    }

    [Test]
    public async Task a_scene_that_changes_throughout_draws_without_the_cache_until_it_holds_still()
    {
        using var backend = TestFrame.Backend(Size);
        if (backend is null) return;
        using var renderer = new SdfRenderer(backend, Cached(), Size, Size);
        using var plain = new SdfRenderer(backend, Cached(false), Size, Size);
        var cache = renderer.Pipeline.Find<SdfFieldCacheFeature>()!;
        var scene = Yard();
        for (var frame = 0; frame < 2; frame++) TestFrame.Render(backend, renderer, scene);
        await Assert.That(cache.Ran).IsTrue();

        // Every shape moves: the frame draws as a renderer without the cache does.
        for (var i = 1; i < scene.Shapes.Count; i++)
            scene.Shapes[i] = scene.Shapes[i] with { Transform = scene.Shapes[i].Transform * Matrix4x4.CreateTranslation(0.05f, 0f, 0f) };
        var moved = TestFrame.Render(backend, renderer, scene);
        await Assert.That(cache.Ran).IsFalse();
        await Assert.That(renderer.Pipeline.Find<SdfSceneFeature>()!.UsedFieldCache).IsFalse();
        TestFrame.Render(backend, plain, scene);
        await Assert.That(moved.SequenceEqual(TestFrame.Render(backend, plain, scene))).IsTrue();

        // Held still, it is built whole again.
        TestFrame.Render(backend, renderer, scene);
        await Assert.That(cache.BricksBuilt).IsEqualTo(cache.Bricks);
    }
}
