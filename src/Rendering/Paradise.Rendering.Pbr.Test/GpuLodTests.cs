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
