using System.Numerics;
using System.Runtime.InteropServices;
using Paradise.Rendering.Graph;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>The CPU-path motion pass skips the draws the camera's frustum culled (#544): two renderers draw the same
/// frames, one culling and one not, and every texel of their motion targets must match bit for bit.</summary>
/// <remarks>Both renderers of a case share one device (#537), as in <see cref="MotionVectorsBatchingTests"/>.</remarks>
public class MotionVectorsCullingTests
{
    private const uint Size = 64;

    /// <summary>One renderer's copy of the test scene, and the instances the steps change.</summary>
    private sealed class World : IDisposable
    {
        public readonly PbrRenderer Pbr;
        public readonly MotionCapture Capture;
        public readonly MotionVectorsFeature Motion;
        public readonly PbrScene Scene;
        public readonly PbrMesh Cube;
        public readonly PbrMesh MaskedCube;
        public readonly int Masked;
        public readonly PbrInstance Returning;
        public readonly PbrInstance Entering;
        public readonly PbrInstance Leaving;
        public readonly PbrInstance Edge;
        public readonly PbrInstance Far;
        public readonly PbrInstance Mirrored;
        public readonly PbrInstance SkinnedA;
        public readonly PbrInstance SkinnedB;

        public World(IReadbackRenderer backend, bool culled, bool batched, bool gpuDriven)
        {
            Pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
            Capture = new MotionCapture(backend, Size);
            Pbr.Pipeline.Add(Capture);
            Motion = Pbr.Pipeline.Find<MotionVectorsFeature>()!;
            Motion.BatchingEnabled = batched;

            var materials = Pbr.Materials;
            var plain = materials.AddDefaultMaterial(Vector4.One);
            // Alpha-masked materials keep their instances on the CPU path in a GPU-driven frame.
            var masked = Masked = materials.AddMaterial(new PbrMaterialDesc { AlphaMode = PbrAlphaMode.Mask });
            var glass = materials.AddMaterial(new PbrMaterialDesc
            {
                BaseColorFactor = new Vector4(1f, 1f, 1f, 0.5f),
                AlphaMode = PbrAlphaMode.Blend,
            });
            var (cubeVertices, cubeIndices) = Procedural.UnitCube();
            var (quadVertices, quadIndices) = Quad();
            PbrMesh Mesh(float[] vertices, uint[] indices, int material) => new([Pbr.UploadPrimitive(vertices, indices, material)]);

            Cube = Mesh(cubeVertices, cubeIndices, plain);
            MaskedCube = Mesh(cubeVertices, cubeIndices, masked);
            var otherMaskedCube = Mesh(cubeVertices, cubeIndices, masked);
            var glassA = Mesh(quadVertices, quadIndices, glass);
            var glassB = Mesh(quadVertices, quadIndices, glass);
            var (skinVertices, skinWeights, skinIndices) = SkinnedQuad();
            var skinned = new PbrMesh([Pbr.UploadSkinnedPrimitive(skinVertices, skinWeights, skinIndices, masked)]);

            Scene = new PbrScene
            {
                Camera = new PbrCamera
                {
                    View = Matrix4x4.Identity,
                    Projection = PbrMath.Perspective(MathF.PI / 3f, 1f, 0.1f, 50f),
                },
                Visibility = new PbrVisibility { GpuDriven = gpuDriven, FrustumEnabled = culled },
            };
            PbrInstance Add(PbrMesh mesh, Matrix4x4 model)
            {
                var instance = new PbrInstance { Mesh = mesh, Model = model };
                Scene.Instances.Add(instance);
                return instance;
            }

            // At 5 m the view reaches 2.9 m to either side. Culled draws sit inside runs of one geometry, beside
            // it, behind the camera and past the far plane.
            Add(Cube, At(-1.6f, 0.9f, -5f));
            Add(Cube, At(-12f, 0.9f, -5f));
            Add(Cube, At(1.4f, 0.9f, -5f));
            Returning = Add(MaskedCube, At(-1.6f, 0f, -5f));
            Far = Add(otherMaskedCube, At(-12f, 0f, -5f));
            Leaving = Add(MaskedCube, At(-0.6f, 0f, -5f));
            Entering = Add(MaskedCube, At(6f, 0f, -5f));
            Add(MaskedCube, At(0f, 0f, 5f));
            Add(MaskedCube, At(0f, 0f, -80f));
            Edge = Add(MaskedCube, At(3.4f, -0.9f, -5f));
            Mirrored = Add(MaskedCube, Matrix4x4.CreateScale(-1f, 1f, 1f) * At(1.4f, 0f, -5f));
            Add(MaskedCube, Matrix4x4.CreateScale(-1f, 1f, 1f) * At(-10f, 0f, -5f));
            SkinnedA = Add(skinned, Matrix4x4.CreateTranslation(-0.3f, -0.6f, -3.5f));
            SkinnedA.JointOffset = 0;
            SkinnedB = Add(skinned, Matrix4x4.CreateTranslation(-6f, -0.6f, -3.5f));
            SkinnedB.JointOffset = 4;
            // Glass over the top row, with copies out of view between them once sorted back to front.
            Add(glassA, Matrix4x4.CreateTranslation(-1f, 1.2f, -4.4f));
            Add(glassB, Matrix4x4.CreateTranslation(9f, 1.3f, -4.5f));
            Add(glassB, Matrix4x4.CreateTranslation(0.2f, 1.3f, -4.6f));
            Add(glassA, Matrix4x4.CreateTranslation(-9f, 1.2f, -4.7f));
            Add(glassA, Matrix4x4.CreateTranslation(1f, 1.2f, -4.8f));
            Pose(0);
        }

        public void Pose(int step)
        {
            Pbr.SetJointPalette(0, [Matrix4x4.Identity, Matrix4x4.CreateTranslation(0.02f * step, 0f, 0f)]);
            Pbr.SetJointPalette(4, [Matrix4x4.Identity, Matrix4x4.CreateTranslation(0f, 0.015f * step, 0f)]);
        }

        public byte[] Render()
        {
            Pbr.RenderFrame(Scene);
            return Capture.Read();
        }

        /// <summary>The CPU-path items the motion pass drew last frame, batched or not.</summary>
        public long DrawnItems
        {
            get
            {
                var report = Pbr.LastPathReport;
                return report.Draws(PbrGeometryPass.MotionVectors, PbrDrawPath.CpuInstanced).Instances
                    + report.Draws(PbrGeometryPass.MotionVectors, PbrDrawPath.CpuPerDraw).Instances;
            }
        }

        public void Dispose() => Pbr.Dispose();
    }

    private static Matrix4x4 At(float x, float y, float z) =>
        Matrix4x4.CreateRotationY(0.4f) * Matrix4x4.CreateScale(0.7f) * Matrix4x4.CreateTranslation(x, y, z);

    private static (float[] Vertices, uint[] Indices) Quad() =>
    ([
        -0.5f, -0.5f, 0f, 0, 0, 1, 0, 0, 1, 0, 0, 1,
         0.5f, -0.5f, 0f, 0, 0, 1, 1, 0, 1, 0, 0, 1,
         0.5f,  0.5f, 0f, 0, 0, 1, 1, 1, 1, 0, 0, 1,
        -0.5f,  0.5f, 0f, 0, 0, 1, 0, 1, 1, 0, 0, 1,
    ], [0, 1, 2, 0, 2, 3]);

    /// <summary>A quad whose bottom edge follows joint 0 and top edge joint 1.</summary>
    private static (float[] Vertices, float[] JointsWeights, uint[] Indices) SkinnedQuad()
    {
        var (vertices, indices) = Quad();
        float[] weights =
        [
            0, 1, 0, 0, 1, 0, 0, 0,
            0, 1, 0, 0, 1, 0, 0, 0,
            1, 0, 0, 0, 1, 0, 0, 0,
            1, 0, 0, 0, 1, 0, 0, 0,
        ];
        return (vertices, weights, indices);
    }

    private static IReadbackRenderer? Backend()
    {
        try { return TestBackend.CreateHeadless(Size, Size); }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter available: {error.Message}");
            return null;
        }
    }

    private static string FirstDifference(byte[] culled, byte[] unculled)
    {
        var texels = Texels(culled);
        var expected = Texels(unculled);
        var differing = 0;
        var first = -1;
        for (var i = 0; i < texels.Length; i++)
        {
            if (texels[i] == expected[i]) continue;
            differing++;
            if (first < 0) first = i;
        }
        return differing == 0 ? string.Empty
            : $"{differing} texels differ; first at ({first % Size}, {first / Size}): culled {texels[first]}, unculled {expected[first]}";
    }

    private static Vector4[] Texels(byte[] bytes) => MemoryMarshal.Cast<byte, Vector4>(bytes).ToArray();

    private static Vector4 TexelAt(byte[] bytes, Vector3 world, in PbrCamera camera)
    {
        var clip = Vector4.Transform(new Vector4(world, 1f), camera.View * camera.Projection);
        var x = (int)((clip.X / clip.W * 0.5f + 0.5f) * Size);
        var y = (int)((0.5f - clip.Y / clip.W * 0.5f) * Size);
        return Texels(bytes)[y * (int)Size + x];
    }

    private static int Valid(byte[] bytes) => Texels(bytes).Count(texel => texel.W == 1f);

    [Test]
    [Arguments(true, false)]
    [Arguments(false, false)]
    [Arguments(true, true)]
    public async Task Culled_draws_leave_the_motion_target_as_drawing_them_does(bool batched, bool gpuDriven)
    {
        using var backend = Backend();
        if (backend is null) return;
        using var culled = new World(backend, culled: true, batched, gpuDriven);
        using var unculled = new World(backend, culled: false, batched, gpuDriven);
        World[] worlds = [culled, unculled];

        const int cut = 5;
        // Each step changes both scenes alike. The texel checked after a step lies on a draw the camera culled the
        // frame before, which must reproject as it would had it been drawn then.
        (string Name, Action<World, int> Change, Func<World, Vector3?> Check)[] steps =
        [
            ("first frame", static (_, _) => { }, static _ => null),
            ("steady camera move", static (w, s) => w.Scene.Camera.View = Matrix4x4.CreateTranslation(-0.03f * s, 0.01f * s, 0f),
                static _ => null),
            ("a draw enters the view and another leaves it", static (w, _) =>
            {
                w.Entering.Model = At(0.6f, 0f, -5f);
                w.Leaving.Model = At(-8f, 0f, -5f);
            }, static w => w.Entering.Model.Translation),
            ("a skinned character enters the view", static (w, _) =>
                w.SkinnedB.Model = Matrix4x4.CreateTranslation(0.6f, -0.6f, -3.5f),
                static w => w.SkinnedB.Model.Translation + new Vector3(0f, -0.3f, 0f)),
            ("the camera pans onto a culled draw", static (w, _) => w.Scene.Camera.View = Matrix4x4.CreateTranslation(-0.8f, 0f, 0f),
                static w => w.Edge.Model.Translation),
            // The camera moves 2 m right, leaving the left column out of view until it returns.
            ("cut", static (w, _) =>
            {
                w.Scene.Camera.View = Matrix4x4.CreateTranslation(-2f, 0f, 0f);
                w.Scene.TemporalHistoryVersion++;
            }, static _ => null),
            ("steady after the cut", static (w, _) => w.Entering.Model *= Matrix4x4.CreateTranslation(0.05f, 0f, 0f), static _ => null),
            ("spawn in and out of view", static (w, _) =>
            {
                w.Scene.Instances.Add(new PbrInstance { Mesh = w.MaskedCube, Model = At(0f, 1.6f, -4.5f) });
                w.Scene.Instances.Add(new PbrInstance { Mesh = w.MaskedCube, Model = At(14f, 1.6f, -4.5f) });
                w.Scene.Instances.Add(new PbrInstance { Mesh = w.Cube, Model = At(-14f, 1.6f, -4.5f) });
            }, static _ => null),
            ("removal in and out of view", static (w, _) =>
            {
                w.Scene.Instances.Remove(w.Far);
                w.Scene.Instances.Remove(w.Mirrored);
            }, static _ => null),
            ("mirroring", static (w, _) => w.Edge.Model = Matrix4x4.CreateScale(-1f, 1f, 1f) * w.Edge.Model, static _ => null),
            ("the camera returns to what the cut left out", static (w, _) => w.Scene.Camera.View = Matrix4x4.Identity,
                static w => w.Returning.Model.Translation),
            ("steady", static (w, s) => w.Scene.Camera.View = Matrix4x4.CreateTranslation(0.02f * s, 0f, 0f), static _ => null),
        ];

        var everCulled = 0;
        for (var s = 0; s < steps.Length; s++)
        {
            var results = new byte[2][];
            for (var w = 0; w < worlds.Length; w++)
            {
                var world = worlds[w];
                steps[s].Change(world, s);
                world.Pose(s);
                results[w] = world.Render();
            }
            var name = steps[s].Name;
            await Assert.That(FirstDifference(results[0], results[1])).IsEqualTo(string.Empty).Because(name);

            var frame = culled.Pbr.FrameForTest;
            var items = frame.Opaque.Count + frame.Blend.Count;
            var culledDraws = culled.Pbr.Pipeline.Find<FrustumCullingFeature>()!.CulledDrawCount;
            everCulled = Math.Max(everCulled, culledDraws);
            await Assert.That(culled.DrawnItems).IsEqualTo(items - culledDraws).Because(name);
            await Assert.That(unculled.DrawnItems).IsEqualTo(unculled.Pbr.FrameForTest.Opaque.Count + unculled.Pbr.FrameForTest.Blend.Count)
                .Because(name);

            if (s is 0 or cut)
            {
                await Assert.That(Valid(results[1])).IsEqualTo(0).Because(name);
                continue;
            }
            await Assert.That(Valid(results[1])).IsGreaterThan(100).Because(name);
            if (steps[s].Check(culled) is { } point)
                await Assert.That(TexelAt(results[0], point, culled.Scene.Camera).W).IsEqualTo(1f).Because(name);
        }
        // Rigid and skinned draws of both buckets were culled, in most frames several.
        await Assert.That(everCulled).IsGreaterThanOrEqualTo(8);
        await Assert.That(culled.Pbr.Pipeline.Find<GpuDrivenFeature>()!.InstanceCount > 0).IsEqualTo(gpuDriven);
    }

    [Test]
    public async Task A_culled_draw_inside_a_run_does_not_end_it()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var world = new World(backend, culled: true, batched: true, gpuDriven: false);
        var masked = world.MaskedCube;
        var (vertices, indices) = Procedural.UnitCube();
        var other = new PbrMesh([world.Pbr.UploadPrimitive(vertices, indices, world.Masked)]);
        world.Scene.Instances.Clear();
        world.Scene.Instances.Add(new PbrInstance { Mesh = masked, Model = At(-1f, 0f, -5f) });
        world.Scene.Instances.Add(new PbrInstance { Mesh = other, Model = At(-12f, 0f, -5f) });
        world.Scene.Instances.Add(new PbrInstance { Mesh = masked, Model = At(1f, 0f, -5f) });

        world.Render();
        await Assert.That(world.Pbr.Pipeline.Find<FrustumCullingFeature>()!.CulledDrawCount).IsEqualTo(1);
        await Assert.That(world.Motion.DrawCalls).IsEqualTo(1);
        await Assert.That(world.Motion.SavedDrawCalls).IsEqualTo(1);

        world.Scene.Visibility.FrustumEnabled = false;
        world.Render();
        await Assert.That(world.Motion.DrawCalls).IsEqualTo(3);
    }
}
