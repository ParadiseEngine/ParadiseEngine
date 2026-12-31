using System.Numerics;
using System.Runtime.InteropServices;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

public class GpuLodTests
{
    private const uint Size = 96;

    private static IReadbackRenderer? Backend()
    {
        try { return TestBackend.CreateHeadless(Size, Size); }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter: {error.Message}");
            return null;
        }
    }

    /// <summary>Whether a size lies so close to a threshold or its hysteresis band that float rounding may decide the level.</summary>
    private static bool Ambiguous(float size, PbrMeshLod[] lods, float hysteresis)
    {
        foreach (var lod in lods)
            foreach (var edge in new[] { lod.ScreenSize, lod.ScreenSize * (1f - hysteresis), lod.ScreenSize * (1f + hysteresis) })
                if (MathF.Abs(size - edge) <= edge * 1e-4f) return true;
        return false;
    }

    /// <summary>Whether an error covers so nearly the pixels allowed, or their hysteresis band, that float rounding may decide the level.</summary>
    private static bool AmbiguousError(float pixelsPerUnit, PbrMeshLod[] lods, float hysteresis, float maxPixels)
    {
        if (float.IsPositiveInfinity(pixelsPerUnit)) return false;
        foreach (var lod in lods)
            foreach (var edge in new[] { maxPixels, maxPixels * (1f - hysteresis), maxPixels * (1f + hysteresis) })
                if (MathF.Abs(lod.GeometricError!.Value * pixelsPerUnit - edge) <= edge * 1e-4f) return true;
        return false;
    }

    /// <summary>Levels chosen by error, over render heights, fields of view, distances and scales, each frame starting from
    /// the levels of the one before it, on the GPU as on the CPU reference.</summary>
    [Test]
    public async Task gpu_selection_by_error_matches_the_cpu_reference_over_distance_scale_field_of_view_and_height()
    {
        var compared = 0;
        var switches = 0;
        var held = 0;
        var levelsAt = new Dictionary<uint, int>();
        foreach (var size in new uint[] { 64, 160, 384 })
        {
            IReadbackRenderer backend;
            try { backend = TestBackend.CreateHeadless(size, size); }
            catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
            {
                GpuRequirement.Skip($"No WebGPU adapter: {error.Message}");
                return;
            }
            using var owned = backend;
            using var pbr = new PbrRenderer(backend, new FeatureSwitches(), size, size);
            var fixture = GpuDrivenTests.Scene(pbr);
            var scene = fixture.Scene;
            scene.Visibility.GpuDriven = true;
            var mesh = fixture.Lod with
            {
                Lods = [PbrMeshLod.ByError(fixture.Lod.Lods[0].Primitives, 0.013f), PbrMeshLod.ByError(fixture.Lod.Lods[1].Primitives, 0.047f)],
            };
            for (var i = 0; i < 40; i++)
                scene.Instances.Add(new PbrInstance
                {
                    Mesh = mesh,
                    Model = Matrix4x4.CreateRotationY(i * 0.7f) * Matrix4x4.CreateScale(0.4f + i % 4 * 0.45f, 0.5f, i % 3 == 0 ? -0.6f : 0.6f)
                        * Matrix4x4.CreateTranslation((i % 5 - 2) * 1.3f, 0.4f, 1.5f - i * 1.1f),
                    LodBias = i % 5 == 0 ? 0.6f : i % 7 == 0 ? 1.8f : 1f,
                });
            var view = scene.Camera.View;
            var feature = pbr.Pipeline.Find<GpuDrivenFeature>()!;
            var selection = new LodSelection();
            var previous = new Dictionary<PbrInstance, LodLevels>(ReferenceEqualityComparer.Instance);
            (float Dolly, float FieldOfView, float MaxPixels)[] steps =
            [
                (0f, 1f, 1f), (-0.9f, 1f, 1f), (-2.3f, 1f, 1f), (-2.3f, 0.23f, 1f), (-2.0f, 0.24f, 1f), (0.7f, 1f, 1f), (3.1f, 1f, 1f),
                (3.3f, 1.05f, 1f), (3.3f, 1.05f, 2f), (1.2f, 1.05f, 0.5f), (1.2f, 1.6f, 0.5f), (0.9f, 1.55f, 0.5f), (-0.3f, 1f, 1f),
            ];
            for (var frame = 0; frame < steps.Length; frame++)
            {
                var step = steps[frame];
                scene.Camera.View = view * Matrix4x4.CreateTranslation(0, 0, -step.Dolly);
                scene.Camera.Projection = PbrMath.Perspective(step.FieldOfView, 1f, 0.1f, 60f);
                scene.Lod.MaxErrorPixels = step.MaxPixels;
                scene.Lod.ShadowBias = frame < 6 ? 0.5f : 0.3f;
                GpuDrivenTests.Render(backend, pbr, scene);
                var instances = pbr.FrameForTest.GpuInstances.ToArray();
                var reference = GpuDrivenTests.ReferenceLevels(selection, scene, instances, size);
                var fresh = GpuDrivenTests.ReferenceLevels(new LodSelection(), scene, instances, size);
                var states = GpuDrivenTests.LodStates(backend, feature.Scene);
                var viewProjection = PbrMath.ViewProjection(scene.Camera.View, PbrMath.ReverseDepth(scene.Camera.Projection));
                foreach (var instance in instances.Where(item => ReferenceEquals(item.Mesh, mesh)))
                {
                    var expected = reference[instance];
                    var pixels = LodSelection.PixelsPerUnit(mesh.Primitives, instance.Model, viewProjection, scene.Camera.Projection.M22, size)
                        * instance.LodBias;
                    if (AmbiguousError(pixels, mesh.Lods, scene.Lod.Hysteresis, step.MaxPixels)
                        || AmbiguousError(pixels * scene.Lod.ShadowBias, mesh.Lods, scene.Lod.Hysteresis, step.MaxPixels))
                        throw new InvalidOperationException($"{size} pixels, frame {frame}: an error lies on a threshold; move the fixture.");
                    var state = states[feature.Scene.SlotOf(instance)];
                    await Assert.That(new LodLevels((int)(state & 0xFF), (int)((state >> 8) & 0xFF))).IsEqualTo(expected);
                    if (previous.TryGetValue(instance, out var before) && before != expected) switches++;
                    if (fresh[instance] != expected) held++;
                    previous[instance] = expected;
                    if (frame == 0) levelsAt[size] = levelsAt.GetValueOrDefault(size) + expected.Camera;
                    compared++;
                }
            }
        }
        await Assert.That(compared).IsEqualTo(3 * 13 * 40);
        await Assert.That(switches).IsGreaterThan(100);
        // Hysteresis decided some of them.
        await Assert.That(held).IsGreaterThan(5);
        // The same view at a greater height draws finer levels.
        await Assert.That(levelsAt[64]).IsGreaterThan(levelsAt[160]);
        await Assert.That(levelsAt[160]).IsGreaterThan(levelsAt[384]);
    }

    [Test]
    public async Task gpu_level_selection_matches_the_cpu_reference_frame_by_frame()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var fixture = GpuDrivenTests.Scene(pbr);
        var scene = fixture.Scene;
        scene.Visibility.GpuDriven = true;
        // A field of instances receding from the camera, which crosses every level both ways as it dollies.
        for (var i = 0; i < 24; i++)
            scene.Instances.Add(new PbrInstance
            {
                Mesh = fixture.Lod,
                Model = Matrix4x4.CreateRotationY(i * 0.7f) * Matrix4x4.CreateTranslation((i % 3 - 1) * 1.7f, 0.4f, -2.6f - i * 2.3f),
                LodBias = i % 5 == 0 ? 0.6f : i % 7 == 0 ? 1.8f : 1f,
            });
        var view = scene.Camera.View;
        var feature = pbr.Pipeline.Find<GpuDrivenFeature>()!;
        var selection = new LodSelection();
        float[] dolly = [0f, -2.1f, -4.6f, -7.3f, -3.2f, 1.1f, 3.4f, 0.6f, -1.7f, -1.7f, -1.7f, 2.2f];
        var compared = 0;
        var switches = 0;
        var previous = new Dictionary<PbrInstance, LodLevels>(ReferenceEqualityComparer.Instance);
        for (var frame = 0; frame < dolly.Length; frame++)
        {
            scene.Camera.View = view * Matrix4x4.CreateTranslation(0, 0, -dolly[frame]);
            if (frame == 6) scene.Lod.ShadowBias = 0.3f;
            if (frame == 8) scene.Lod.Hysteresis = 0.25f;
            scene.Lod.ForcedLevel = frame == 9 ? 1 : -1;
            // An instance gone for a frame comes back without its hysteresis, as on the CPU path.
            var leaving = scene.Instances[^5];
            if (frame == 4) scene.Instances.Remove(leaving);
            if (frame == 5) scene.Instances.Add(leaving);
            GpuDrivenTests.Render(backend, pbr, scene);

            var instances = pbr.FrameForTest.GpuInstances.ToArray();
            var reference = GpuDrivenTests.ReferenceLevels(selection, scene, instances);
            var states = GpuDrivenTests.LodStates(backend, feature.Scene);
            var viewProjection = PbrMath.ViewProjection(scene.Camera.View, PbrMath.ReverseDepth(scene.Camera.Projection));
            foreach (var instance in instances)
            {
                var expected = reference[instance];
                var lods = instance.Mesh.Lods;
                if (lods.Length > 0 && scene.Lod.ForcedLevel < 0)
                {
                    var size = LodSelection.ScreenSize(instance.Mesh.Primitives, instance.Model, viewProjection, scene.Camera.Projection.M22)
                        * scene.Lod.Bias * instance.LodBias;
                    if (Ambiguous(size, lods, scene.Lod.Hysteresis) || Ambiguous(size * scene.Lod.ShadowBias, lods, scene.Lod.Hysteresis))
                        throw new InvalidOperationException($"Frame {frame}: a projected size of {size} lies on a threshold; move the fixture.");
                }
                var state = states[feature.Scene.SlotOf(instance)];
                await Assert.That(new LodLevels((int)(state & 0xFF), (int)((state >> 8) & 0xFF))).IsEqualTo(expected);
                if (previous.TryGetValue(instance, out var before) && before != expected) switches++;
                previous[instance] = expected;
                compared++;
            }
        }
        await Assert.That(compared).IsGreaterThan(200);
        await Assert.That(switches).IsGreaterThan(20);

        // The camera's lists draw the levels the reference picks.
        var store = feature.Scene;
        var arguments = MemoryMarshal.Cast<byte, uint>(backend.ReadbackBuffer(feature.ArgumentBuffer, 0,
            (ulong)store.GroupCount * OcclusionCullingFeature.IndirectStride)).ToArray();
        var lists = MemoryMarshal.Cast<byte, uint>(backend.ReadbackBuffer(feature.VisibleBuffer, 0,
            (ulong)store.VisibleCapacity * sizeof(uint))).ToArray();
        var camera = PbrMath.ViewProjection(scene.Camera.View, PbrMath.ReverseDepth(scene.Camera.Projection));
        var items = pbr.FrameForTest.GpuInstances.ToArray();
        await GpuDrivenTests.AssertViewLists(store, arguments, lists, GpuDrivenFrameData.CameraView, items,
            camera, item => previous[item].Camera).ConfigureAwait(false);
    }
}
