using System.Numerics;
using System.Runtime.InteropServices;
using Paradise.Rendering.Graph;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>The instanced motion pass against the one-draw-per-item pass: two renderers draw the same frames, one
/// in batches and one without, and every texel of their motion targets must match bit for bit.</summary>
public class MotionVectorsBatchingTests
{
    private const uint Size = 64;
    private const int TexelBytes = 16;

    private sealed class MotionCapture : IRenderFeature
    {
        private readonly IReadbackRenderer _backend;
        private readonly ShaderProgramDesc _program;
        private readonly ComputePipelineHandle _pipeline;
        private readonly BufferHandle _buffer;
        private const ulong Bytes = Size * Size * TexelBytes;

        public MotionCapture(IReadbackRenderer backend)
        {
            _backend = backend;
            _program = ShaderProgramLoader.Load(typeof(MotionVectorsBatchingTests).Assembly, "Shaders.motionReadbackFixture");
            _pipeline = backend.CreateComputePipeline(_program);
            _buffer = backend.CreateBuffer(new BufferDesc("MotionReadback", Bytes, BufferUsage.Storage | BufferUsage.CopySrc));
        }

        public FeatureDefinition Definition { get; } = new("test.motionCapture", true, "Copies the motion target.");
        public FrameRequirements Requires => FrameRequirements.MotionVectors;
        public void Resize(uint width, uint height) { }
        public byte[] Read() => _backend.ReadbackBuffer(_buffer, 0, Bytes);

        public void Setup(in FrameContext frame)
        {
            if (!frame.Blackboard.TryGet(PbrResults.MotionVectors, out var motion)) return;
            frame.Graph.AddComputePass("Test.MotionCapture", RenderPassEvent.Overlay)
                .BindGroup(0, "Test.MotionCapture", ShaderPrograms.FindGroup(_program, 0),
                [
                    GraphBinding.Texture(0, motion),
                    GraphBinding.Buffer(1, _buffer, 0, Bytes),
                ])
                .NeverCull()
                .Record(this, static (MotionCapture self, ref PassRecording pass, int _) =>
                {
                    pass.Encoder.SetComputePipeline(self._pipeline);
                    pass.SetBindGroup(0);
                    pass.Encoder.Dispatch(new DispatchCommand((Size + 7) / 8, (Size + 7) / 8, 1));
                }, 0);
        }

        public void Dispose()
        {
            _backend.DestroyComputePipeline(_pipeline);
            _backend.DestroyBuffer(_buffer);
        }
    }

    /// <summary>One renderer's copy of the test scene, and the instances the steps change.</summary>
    private sealed class World : IDisposable
    {
        public readonly IReadbackRenderer Backend;
        public readonly PbrRenderer Pbr;
        public readonly MotionCapture Capture;
        public readonly MotionVectorsFeature Motion;
        public readonly PbrScene Scene;
        public readonly PbrMesh Cube;
        public readonly PbrMesh MaskedCube;
        public readonly PbrMesh TieMesh;
        public readonly PbrInstance Moving;
        public readonly PbrInstance Removed;
        public readonly PbrInstance Mirrored;
        public readonly PbrInstance SingleSided;
        public readonly PbrInstance Lod;
        public readonly PbrInstance SkinnedA;
        public readonly PbrInstance SkinnedB;
        public readonly Vector3 TiePosition = new(1f, -0.9f, -4f);
        public PbrInstance Tie;

        public World(IReadbackRenderer backend, bool batched, bool gpuDriven)
        {
            Backend = backend;
            Pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
            Capture = new MotionCapture(backend);
            Pbr.Pipeline.Add(Capture);
            Motion = Pbr.Pipeline.Find<MotionVectorsFeature>()!;
            Motion.BatchingEnabled = batched;

            var materials = Pbr.Materials;
            var plain = materials.AddDefaultMaterial(Vector4.One);
            // Alpha-masked materials keep their instances on the CPU path in a GPU-driven frame.
            var masked = materials.AddMaterial(new PbrMaterialDesc { AlphaMode = PbrAlphaMode.Mask });
            var maskedSingleSided = materials.AddMaterial(new PbrMaterialDesc { AlphaMode = PbrAlphaMode.Mask, DoubleSided = false });
            var glass = materials.AddMaterial(new PbrMaterialDesc
            {
                BaseColorFactor = new Vector4(1f, 1f, 1f, 0.5f),
                AlphaMode = PbrAlphaMode.Blend,
            });
            var (cubeVertices, cubeIndices) = Procedural.UnitCube();
            var (quadVertices, quadIndices) = Quad();
            PbrMesh Mesh(float[] vertices, uint[] indices, int material) => new([Pbr.UploadPrimitive(vertices, indices, material)]);

            Cube = Mesh(cubeVertices, cubeIndices, plain);
            var otherCube = Mesh(cubeVertices, cubeIndices, plain);
            MaskedCube = Mesh(cubeVertices, cubeIndices, masked);
            var singleSidedCube = Mesh(cubeVertices, cubeIndices, maskedSingleSided);
            // Two meshes of the same triangles in distinct buffers: drawn in one place, their depths are equal.
            var tieFirst = Mesh(quadVertices, quadIndices, masked);
            TieMesh = Mesh(quadVertices, quadIndices, masked);
            var glassA = Mesh(quadVertices, quadIndices, glass);
            var glassB = Mesh(quadVertices, quadIndices, glass);
            var lodMesh = new PbrMesh([Pbr.UploadPrimitive(cubeVertices, cubeIndices, masked)])
            {
                Lods = [new PbrMeshLod([Pbr.UploadPrimitive(quadVertices, quadIndices, masked)], 0.08f)],
            };
            var (skinVertices, skinWeights, skinIndices) = SkinnedQuad();
            var skinned = new PbrMesh([Pbr.UploadSkinnedPrimitive(skinVertices, skinWeights, skinIndices, masked)]);

            Scene = new PbrScene
            {
                Camera = new PbrCamera
                {
                    View = Matrix4x4.Identity,
                    Projection = PbrMath.Perspective(MathF.PI / 3f, 1f, 0.1f, 50f),
                },
                Visibility = new PbrVisibility { GpuDriven = gpuDriven },
            };
            var instances = Scene.Instances;
            PbrInstance Add(PbrMesh mesh, Matrix4x4 model)
            {
                var instance = new PbrInstance { Mesh = mesh, Model = model };
                instances.Add(instance);
                return instance;
            }
            Matrix4x4 At(float x, float y, float z, float scale = 0.7f) =>
                Matrix4x4.CreateRotationY(0.4f) * Matrix4x4.CreateScale(scale) * Matrix4x4.CreateTranslation(x, y, z);

            // Runs of one geometry broken by another, so batches split and join in submission order.
            Add(Cube, At(-1.6f, 0.9f, -5f));
            Moving = Add(Cube, At(-0.6f, 0.9f, -5f));
            Removed = Add(otherCube, At(0.4f, 0.9f, -5f));
            Add(Cube, At(1.4f, 0.9f, -5f));
            Add(MaskedCube, At(-1.6f, 0f, -5f));
            Add(MaskedCube, At(-0.6f, 0f, -5f));
            // Same geometry as the tie's second draw, elsewhere: batching that regrouped would draw the
            // second before the first, and the first draw at equal depth would no longer win.
            Add(TieMesh, Matrix4x4.CreateScale(0.6f) * Matrix4x4.CreateTranslation(-1f, -0.9f, -4f));
            Add(tieFirst, Matrix4x4.CreateScale(0.6f) * Matrix4x4.CreateTranslation(TiePosition));
            Tie = Add(TieMesh, Matrix4x4.CreateScale(0.6f) * Matrix4x4.CreateTranslation(TiePosition));
            // Mirrored copies: double-sided ones batch with unmirrored ones, single-sided ones do not.
            Mirrored = Add(MaskedCube, Matrix4x4.CreateScale(-1f, 1f, 1f) * At(0.4f, 0f, -5f));
            Add(MaskedCube, At(1.4f, 0f, -5f));
            Add(singleSidedCube, Matrix4x4.CreateScale(-1f, 1f, 1f) * At(-1.6f, -1.8f, -6f));
            SingleSided = Add(singleSidedCube, At(-0.4f, -1.8f, -6f));
            Lod = Add(lodMesh, At(0.9f, -1.8f, -6f));
            SkinnedA = Add(skinned, Matrix4x4.CreateTranslation(-0.3f, -0.6f, -3.5f));
            SkinnedA.JointOffset = 0;
            SkinnedB = Add(skinned, Matrix4x4.CreateTranslation(0.3f, -0.6f, -3.5f));
            SkinnedB.JointOffset = 4;
            // Glass of two geometries at several depths, in front of and behind the opaque rows: sorted back to
            // front, their geometries interleave.
            Add(glassA, Matrix4x4.CreateTranslation(-1f, 0.5f, -4.4f));
            Add(glassB, Matrix4x4.CreateTranslation(0.2f, 0.4f, -4.6f));
            Add(glassA, Matrix4x4.CreateTranslation(1f, 0.3f, -4.8f));
            Add(glassB, Matrix4x4.CreateScale(3f) * Matrix4x4.CreateTranslation(0f, 0.5f, -7f));
            Pose(0);
        }

        public void Pose(int step)
        {
            Pbr.SetJointPalette(0, [Matrix4x4.Identity, Matrix4x4.CreateTranslation(0.02f * step, 0f, 0f)]);
            Pbr.SetJointPalette(4, [Matrix4x4.Identity, Matrix4x4.CreateTranslation(0f, 0.015f * step, 0f)]);
            Pbr.SetJointPalette(8, [Matrix4x4.CreateTranslation(-0.01f * step, 0f, 0f), Matrix4x4.Identity]);
        }

        public string Name = "";

        public byte[] Render()
        {
            // TEMPORARY (#537): how long each frame and readback take, and how long a stalled one takes to land.
            var clock = System.Diagnostics.Stopwatch.StartNew();
            try { Pbr.RenderFrame(Scene); }
            catch (TimeoutException)
            {
                TestTimeline.Note($"{Name} render timed out after {clock.Elapsed.TotalSeconds:0.000} s");
                throw;
            }
            var rendered = clock.Elapsed.TotalSeconds;
            try
            {
                var bytes = Capture.Read();
                TestTimeline.Note($"{Name} render {rendered:0.000} read {clock.Elapsed.TotalSeconds - rendered:0.000}");
                return bytes;
            }
            catch (TimeoutException)
            {
                TestTimeline.Note($"{Name} read timed out after {clock.Elapsed.TotalSeconds - rendered:0.000} s (render {rendered:0.000})");
                if (Backend is WebGpuRenderer webGpu) webGpu.ReadbackTimeout = TimeSpan.FromSeconds(120);
                var retry = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    Capture.Read();
                    TestTimeline.Note($"{Name} the retried read landed after {retry.Elapsed.TotalSeconds:0.000} s more");
                }
                catch (Exception error)
                {
                    TestTimeline.Note($"{Name} the retried read failed after {retry.Elapsed.TotalSeconds:0.000} s: {error.Message}");
                }
                throw;
            }
        }

        public void Dispose() => Pbr.Dispose();
    }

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

    // TEMPORARY (#537): Dawn's errors and device losses, into the timeline.
    private sealed class TimelineLog(string name) : Microsoft.Extensions.Logging.ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => logLevel >= Microsoft.Extensions.Logging.LogLevel.Warning;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter) =>
            TestTimeline.Note($"{name} {logLevel}: {formatter(state, exception)}");
    }

    private static IReadbackRenderer? Backend(string name = "")
    {
        try { return TestBackend.CreateHeadless(Size, Size, new TimelineLog(name)); }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter available: {error.Message}");
            return null;
        }
    }

    private static string FirstDifference(byte[] batched, byte[] perDraw)
    {
        var texels = Texels(batched);
        var expected = Texels(perDraw);
        var differing = 0;
        var first = -1;
        for (var i = 0; i < texels.Length; i++)
        {
            if (texels[i] == expected[i]) continue;
            differing++;
            if (first < 0) first = i;
        }
        return differing == 0 ? string.Empty
            : $"{differing} texels differ; first at ({first % Size}, {first / Size}): batched {texels[first]}, per draw {expected[first]}";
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
    [Arguments(false)]
    [Arguments(true)]
    public async Task The_instanced_pass_writes_the_texels_the_per_draw_pass_does(bool gpuDriven)
    {
        // One device for both: the per-draw renderer's pipelines are the batched one's, which the device already
        // built, so the second renderer's first frame does not pay for them again.
        using var backend = Backend($"({gpuDriven})");
        if (backend is null) return;
        using var batched = new World(backend, batched: true, gpuDriven) { Name = $"batched({gpuDriven})" };
        using var perDraw = new World(backend, batched: false, gpuDriven) { Name = $"perDraw({gpuDriven})" };
        TestTimeline.Note($"worlds({gpuDriven}) built");
        World[] worlds = [batched, perDraw];

        // Each step changes both scenes alike; the tie's second instance is new every frame, so it has no history
        // while the first one has, and the texel shows which of the two drew first.
        (string Name, Action<World, int> Change)[] steps =
        [
            ("first frame", static (_, _) => { }),
            ("steady camera move", static (w, s) => w.Scene.Camera.View = Matrix4x4.CreateTranslation(-0.03f * s, 0.01f * s, 0f)),
            ("objects and poses move", static (w, s) =>
            {
                w.Scene.Camera.View = Matrix4x4.CreateTranslation(-0.03f * s, 0.01f * s, 0f);
                w.Moving.Model *= Matrix4x4.CreateTranslation(0.08f, 0.02f, 0f);
                w.Lod.Model *= Matrix4x4.CreateTranslation(-0.05f, 0f, 0f);
            }),
            ("cut", static (w, s) =>
            {
                w.Scene.Camera.View = Matrix4x4.CreateTranslation(0.1f, 0f, 0f);
                w.Motion.ResetHistory();
            }),
            ("steady after the cut", static (w, _) => w.Moving.Model *= Matrix4x4.CreateTranslation(-0.05f, 0f, 0f)),
            ("spawn", static (w, _) =>
            {
                w.Scene.Instances.Add(new PbrInstance { Mesh = w.Cube, Model = Matrix4x4.CreateScale(0.5f) * Matrix4x4.CreateTranslation(0f, 1.6f, -4.5f) });
                w.Scene.Instances.Add(new PbrInstance { Mesh = w.MaskedCube, Model = Matrix4x4.CreateScale(0.5f) * Matrix4x4.CreateTranslation(1.2f, 1.6f, -4.5f) });
            }),
            ("removal", static (w, _) => w.Scene.Instances.Remove(w.Removed)),
            ("level of detail change", static (w, _) =>
            {
                w.Lod.LodBias = 0.1f;
                w.Lod.Model *= Matrix4x4.CreateTranslation(0.05f, 0.02f, 0f);
            }),
            ("mirroring one copy and unmirroring another", static (w, _) =>
            {
                w.SingleSided.Model = Matrix4x4.CreateScale(-1f, 1f, 1f) * w.SingleSided.Model;
                w.Mirrored.Model = Matrix4x4.CreateScale(-1f, 1f, 1f) * w.Mirrored.Model;
            }),
            ("skinning stops and a palette moves", static (w, _) =>
            {
                w.SkinnedB.JointOffset = -1;
                w.SkinnedA.JointOffset = 8;
            }),
            ("skinning restarts", static (w, _) => w.SkinnedB.JointOffset = 4),
            ("steady", static (w, s) => w.Scene.Camera.View = Matrix4x4.CreateTranslation(-0.02f * s, 0f, 0f)),
        ];

        for (var s = 0; s < steps.Length; s++)
        {
            var results = new byte[2][];
            for (var w = 0; w < worlds.Length; w++)
            {
                var world = worlds[w];
                var index = world.Scene.Instances.IndexOf(world.Tie);
                world.Tie = new PbrInstance { Mesh = world.TieMesh, Model = world.Tie.Model };
                world.Scene.Instances[index] = world.Tie;
                steps[s].Change(world, s);
                world.Pose(s);
                try { results[w] = world.Render(); }
                catch (TimeoutException error)
                {
                    throw new TimeoutException($"{world.Name}, step {s} ({steps[s].Name}): {error.Message}\nTimeline of the last 90 s:\n{TestTimeline.Since(90)}", error);
                }
            }
            await Assert.That(FirstDifference(results[0], results[1])).IsEqualTo(string.Empty).Because(steps[s].Name);
            // The first frame and the cut have no history.
            if (s is not 0 and not 3)
            {
                await Assert.That(Valid(results[1])).IsGreaterThan(200).Because(steps[s].Name);
                // The tie's first draw has history and wins at equal depth.
                await Assert.That(TexelAt(results[1], perDraw.TiePosition, perDraw.Scene.Camera).W).IsEqualTo(1f).Because(steps[s].Name);
            }
        }

        var frame = batched.Pbr.FrameForTest;
        await Assert.That(frame.Opaque.Count).IsGreaterThan(8);
        // The level of detail step switched the instance to its quad.
        await Assert.That(frame.Opaque.Any(draw => ReferenceEquals(draw.Instance, batched.Lod) && draw.Primitive.IndexCount == 6)).IsTrue();
        await Assert.That(frame.Blend.Count).IsEqualTo(4);
        await Assert.That(batched.Pbr.Pipeline.Find<GpuDrivenFeature>()!.InstanceCount > 0).IsEqualTo(gpuDriven);
        await Assert.That(batched.Motion.SavedDrawCalls).IsGreaterThan(0);
        await Assert.That(batched.Motion.DrawCalls + batched.Motion.SavedDrawCalls).IsEqualTo(perDraw.Motion.DrawCalls);
        await Assert.That(perDraw.Motion.SavedDrawCalls).IsEqualTo(0);
    }

    [Test]
    public async Task Instancing_off_keeps_one_draw_per_item()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var world = new World(backend, batched: true, gpuDriven: false);
        world.Scene.Instancing = new PbrInstancing { Enabled = false };
        world.Render();
        var frame = world.Pbr.FrameForTest;
        await Assert.That(world.Motion.DrawCalls).IsEqualTo(frame.Opaque.Count + frame.Blend.Count);
        await Assert.That(world.Motion.SavedDrawCalls).IsEqualTo(0);
    }

    // TEMPORARY (#537): what a renderer's first frames cost on this adapter, alone on it.
    [Test]
    [NotInParallel]
    public async Task Experiment_first_frame_costs()
    {
        FeatureDefinition[] optional =
        [
            PbrFeatures.Shadows, PbrFeatures.ContactShadows, PbrFeatures.RayTracedAo, PbrFeatures.ScreenSpaceReflection,
            PbrFeatures.GlobalIllumination, PbrFeatures.LightCulling, PbrFeatures.Decals, PbrFeatures.Exposure,
            PbrFeatures.DepthOfField, PbrFeatures.MotionBlur, PbrFeatures.ColorGrading, PbrFeatures.LensDistortion,
            PbrFeatures.ChromaticAberration, PbrFeatures.Vignette, PbrFeatures.FilmGrain, PbrFeatures.Sharpening,
            PbrFeatures.Fog, PbrFeatures.TemporalAntiAliasing, PbrFeatures.Fxaa, PbrFeatures.Bloom,
        ];
        (string Name, Action<World> Configure)[] variants =
        [
            ("default", _ => { }),
            ("shadow atlas 512", w => w.Pbr.Pipeline.Find<ShadowFeature>()!.AtlasSize = 512),
            ("shadows off", w => w.Pbr.Switches.Set(PbrFeatures.Shadows.Id, false)),
            ("optional features off", w => { foreach (var f in optional) w.Pbr.Switches.Set(f.Id, false); }),
        ];
        var frames = 0;
        for (var round = 0; round < 2; round++)
        {
            foreach (var (name, configure) in variants)
            {
                foreach (var gpuDriven in new[] { false, true })
                {
                    using var backend = Backend($"experiment {name}");
                    if (backend is null) return;
                    using var first = new World(backend, batched: true, gpuDriven) { Name = $"exp{round} {name} gpu={gpuDriven} first" };
                    configure(first);
                    for (var i = 0; i < 3; i++) first.Render();
                    using var second = new World(backend, batched: false, gpuDriven) { Name = $"exp{round} {name} gpu={gpuDriven} second on the same device" };
                    configure(second);
                    for (var i = 0; i < 3; i++) second.Render();
                    frames += 6;
                }
            }
        }
        await Assert.That(frames).IsEqualTo(96);
    }
}
