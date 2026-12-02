using System.Numerics;
using System.Runtime.InteropServices;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

public class GpuOcclusionTests
{
    private const uint Size = 128;

    private static IReadbackRenderer? Backend()
    {
        try { return TestBackend.CreateHeadless(Size, Size); }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter: {error.Message}");
            return null;
        }
    }

    private sealed record Fixture(PbrScene Scene, PbrInstance Wall, PbrInstance[] Hidden, PbrInstance[] Beside);

    /// <summary>A wall in front of a block of targets it hides completely, with targets beside it in plain view.</summary>
    private static Fixture Scene(PbrRenderer pbr)
    {
        var (vertices, indices) = Procedural.UnitCube();
        PbrMesh Mesh(Vector4 color) => new([pbr.UploadPrimitive(vertices, indices, pbr.Materials.AddMaterial(new PbrMaterialDesc
        {
            Name = "occlusion", BaseColorFactor = color, RoughnessFactor = 0.8f, EmissiveFactor = new Vector3(color.X, color.Y, color.Z) * 0.3f,
        }))]);
        var wallMesh = Mesh(new Vector4(0.6f, 0.6f, 0.6f, 1));
        var target = Mesh(new Vector4(0.9f, 0.3f, 0.2f, 1));
        var scene = new PbrScene
        {
            Camera = new PbrCamera { View = Matrix4x4.Identity, Projection = PbrMath.Perspective(MathF.PI / 3f, 1f, 0.1f, 100f) },
            Visibility = new PbrVisibility { GpuDriven = true, OcclusionEnabled = true },
            Bloom = new PbrBloom { Enabled = false },
            Tonemap = new PbrTonemap { Mode = PbrTonemapMode.Linear },
            ClearColor = new ColorRgba(0, 0, 0, 1),
        };
        scene.Lights.Add(new PbrLight
        {
            Type = PbrLightType.Directional, Direction = Vector3.Normalize(new Vector3(0.3f, 1f, 0.6f)), Intensity = 2f, CastsShadows = true,
        });
        var wall = new PbrInstance { Mesh = wallMesh, Model = Matrix4x4.CreateScale(3f, 3f, 0.25f) * Matrix4x4.CreateTranslation(0, 0, -3f) };
        scene.Instances.Add(wall);
        var hidden = new List<PbrInstance>();
        for (var y = 0; y < 3; y++)
            for (var x = 0; x < 3; x++)
                hidden.Add(new PbrInstance { Mesh = target, Model = Matrix4x4.CreateScale(0.6f) * Matrix4x4.CreateTranslation((x - 1) * 1.5f, (y - 1) * 1.5f, -8f) });
        PbrInstance[] beside =
        [
            new() { Mesh = target, Model = Matrix4x4.CreateScale(0.5f) * Matrix4x4.CreateTranslation(-2.6f, 0, -5f) },
            new() { Mesh = target, Model = Matrix4x4.CreateScale(0.5f) * Matrix4x4.CreateTranslation(2.6f, 1f, -5f) },
        ];
        scene.Instances.AddRange(hidden);
        scene.Instances.AddRange(beside);
        return new Fixture(scene, wall, [.. hidden], beside);
    }

    private static uint[] Words(IReadbackRenderer backend, BufferHandle buffer, ulong count) =>
        MemoryMarshal.Cast<byte, uint>(backend.ReadbackBuffer(buffer, 0, count * sizeof(uint))).ToArray();

    /// <summary>The slots listed in <paramref name="view"/>'s groups.</summary>
    private static HashSet<uint> Listed(IReadbackRenderer backend, GpuDrivenFeature feature, int view)
    {
        var store = feature.Scene;
        var arguments = Words(backend, feature.ArgumentBuffer, (ulong)(GpuDrivenFrameData.OcclusionViewCount * store.GroupCount * 5));
        var lists = Words(backend, feature.VisibleBuffer, (ulong)(GpuDrivenFrameData.OcclusionViewCount * store.VisibleCapacity));
        var slots = new HashSet<uint>();
        for (var group = 0; group < store.GroupCount; group++)
        {
            var record = (view * store.GroupCount + group) * 5;
            foreach (var slot in lists.AsSpan((int)arguments[record + 4], (int)arguments[record + 1])) slots.Add(slot);
        }
        return slots;
    }

    private static HashSet<uint> Slots(GpuScene store, IEnumerable<PbrInstance> instances) =>
        [.. instances.Select(instance => (uint)store.SlotOf(instance))];

    /// <summary>gpuCull.slang's occlusion test on the CPU: Visibility.TryProject, then the coarsest pyramid
    /// level whose texels the rectangle spans at most two of, each way.</summary>
    private static bool Occluded(PbrInstance instance, in Matrix4x4 viewProjection, float[] pyramid, GpuDepthPyramid layout)
    {
        var primitive = instance.Mesh.Primitives[0];
        if (!Visibility.TryProject(primitive.LocalMin, primitive.LocalMax, instance.Model * viewProjection, Size, Size,
            out var rectangle, out var nearest)) return false;
        uint x0 = (uint)rectangle.X / 8, y0 = (uint)rectangle.Y / 8, x1 = (uint)rectangle.Z / 8, y1 = (uint)rectangle.W / 8;
        uint offset = 0, width = layout.TilesX, height = layout.TilesY;
        for (var level = 0; level + 1 < layout.LevelCount && Math.Max(x1 - x0, y1 - y0) > 1; level++)
        {
            offset += width * height;
            width = (width + 1) / 2;
            height = (height + 1) / 2;
            x0 /= 2; y0 /= 2; x1 /= 2; y1 /= 2;
        }
        for (var y = y0; y <= y1; y++)
            for (var x = x0; x <= x1; x++)
                if (nearest >= pyramid[offset + y * width + x]) return false;
        return true;
    }

    [Test]
    public async Task two_phases_draw_what_was_visible_then_what_the_pyramid_shows_and_never_change_the_image()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var fixture = Scene(pbr);
        var scene = fixture.Scene;
        var feature = pbr.Pipeline.Find<GpuDrivenFeature>()!;
        var store = feature.Scene;

        // Without history nothing draws in the first phase, so nothing hides anything from the second.
        GpuDrivenTests.Render(backend, pbr, scene);
        await Assert.That(pbr.LastPassNames).Contains("GpuDriven.DepthPyramid");
        await Assert.That(pbr.LastPassNames).Contains("Main.DepthPrime.Late");
        await Assert.That(pbr.LastPassNames.Any(name => name.StartsWith("Visibility.", StringComparison.Ordinal))).IsFalse();
        var all = Slots(store, scene.Instances);
        await Assert.That(Listed(backend, feature, GpuDrivenFrameData.FirstPhaseView)).IsEmpty();
        await Assert.That(Listed(backend, feature, GpuDrivenFrameData.SecondPhaseView)).IsEquivalentTo(all);

        // The next frame draws all of it first, and the wall's depth now hides the targets behind it,
        GpuDrivenTests.Render(backend, pbr, scene);
        await Assert.That(Listed(backend, feature, GpuDrivenFrameData.FirstPhaseView)).IsEquivalentTo(all);
        await Assert.That(Listed(backend, feature, GpuDrivenFrameData.SecondPhaseView)).IsEmpty();

        // so from then on they draw in neither phase.
        GpuDrivenTests.Render(backend, pbr, scene);
        var visible = Slots(store, fixture.Beside.Append(fixture.Wall));
        var occluded = backend.ReadbackColor(out _, out _).ToArray();
        await Assert.That(Listed(backend, feature, GpuDrivenFrameData.FirstPhaseView)).IsEquivalentTo(visible);
        await Assert.That(Listed(backend, feature, GpuDrivenFrameData.SecondPhaseView)).IsEmpty();
        await Assert.That(Listed(backend, feature, GpuDrivenFrameData.CameraView).IsSupersetOf(Slots(store, fixture.Hidden))).IsTrue();
        scene.Visibility.OcclusionEnabled = false;
        GpuDrivenTests.Render(backend, pbr, scene);
        GpuDrivenTests.AssertNearlySame(occluded, backend.ReadbackColor(out _, out _).ToArray(), tolerance: 0, allowed: 0);
        await Assert.That(occluded.Count(value => value > 40)).IsGreaterThan(occluded.Length / 8);
        scene.Visibility.OcclusionEnabled = true;
        GpuDrivenTests.Render(backend, pbr, scene);
        GpuDrivenTests.Render(backend, pbr, scene);

        // The wall moves away: the targets it hid appear in the second phase of the same frame.
        fixture.Wall.Model = Matrix4x4.CreateScale(0.5f) * Matrix4x4.CreateTranslation(0, -2.5f, -4f);
        GpuDrivenTests.Render(backend, pbr, scene);
        var revealed = backend.ReadbackColor(out _, out _).ToArray();
        await Assert.That(Listed(backend, feature, GpuDrivenFrameData.SecondPhaseView).IsSupersetOf(Slots(store, fixture.Hidden))).IsTrue();
        scene.Visibility.OcclusionEnabled = false;
        GpuDrivenTests.Render(backend, pbr, scene);
        GpuDrivenTests.AssertNearlySame(revealed, backend.ReadbackColor(out _, out _).ToArray(), tolerance: 0, allowed: 0);
    }

    [Test]
    public async Task the_second_phase_matches_the_cpu_reference_over_the_gpu_pyramid()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var fixture = Scene(pbr);
        var scene = fixture.Scene;
        // Targets the wall covers only in part, and one close to its edge.
        foreach (var x in new[] { -3.4f, -2.2f, 2.0f, 3.1f })
            scene.Instances.Add(new PbrInstance { Mesh = fixture.Hidden[0].Mesh, Model = Matrix4x4.CreateScale(0.5f) * Matrix4x4.CreateTranslation(x, 0.3f, -9f) });
        var feature = pbr.Pipeline.Find<GpuDrivenFeature>()!;
        GpuDrivenTests.Render(backend, pbr, scene);
        GpuDrivenTests.Render(backend, pbr, scene);
        var store = feature.Scene;
        var before = GpuDrivenTests.LodStates(backend, store);
        GpuDrivenTests.Render(backend, pbr, scene);
        var layout = feature.Pyramid!;
        var pyramid = MemoryMarshal.Cast<byte, float>(backend.ReadbackBuffer(layout.Buffer, 0, layout.Bytes)).ToArray();

        // Each level keeps the farthest of the 2x2 below it.
        uint offset = 0, width = layout.TilesX, height = layout.TilesY;
        for (var level = 1; level < layout.LevelCount; level++)
        {
            var next = offset + width * height;
            uint nextWidth = (width + 1) / 2, nextHeight = (height + 1) / 2;
            for (uint y = 0; y < nextHeight; y++)
                for (uint x = 0; x < nextWidth; x++)
                {
                    var farthest = 1f;
                    for (var dy = 0u; dy < 2 && y * 2 + dy < height; dy++)
                        for (var dx = 0u; dx < 2 && x * 2 + dx < width; dx++)
                            farthest = MathF.Min(farthest, pyramid[offset + (y * 2 + dy) * width + x * 2 + dx]);
                    await Assert.That(pyramid[next + y * nextWidth + x]).IsEqualTo(farthest);
                }
            offset = next;
            width = nextWidth;
            height = nextHeight;
        }
        await Assert.That(width * height).IsEqualTo(1u);
        await Assert.That(pyramid[..(int)(layout.TilesX * layout.TilesY)].Count(depth => depth > 0f)).IsGreaterThan(10);

        var viewProjection = PbrMath.ViewProjection(scene.Camera.View, PbrMath.ReverseDepth(scene.Camera.Projection));
        var states = GpuDrivenTests.LodStates(backend, store);
        var second = Listed(backend, feature, GpuDrivenFrameData.SecondPhaseView);
        var hidden = 0;
        foreach (var instance in scene.Instances)
        {
            var slot = store.SlotOf(instance);
            var expected = GpuDrivenTests.Inside(instance, viewProjection) && !Occluded(instance, viewProjection, pyramid, layout);
            await Assert.That((states[slot] & (1u << 16)) != 0).IsEqualTo(expected);
            await Assert.That(second.Contains((uint)slot)).IsEqualTo(expected && (before[slot] & (1u << 16)) == 0);
            if (!expected) hidden++;
        }
        await Assert.That(hidden).IsGreaterThanOrEqualTo(fixture.Hidden.Length);
    }
}
