using System.Numerics;
using System.Runtime.InteropServices;
using Paradise.Features;
using Paradise.Rendering.Graph;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>Surface shaders (#555): the fixtures under Shaders/Surfaces are compiled by this project's
/// SlangSurfaceShader items into every pass's program, as a game's are, and drawn against the stock material
/// texel for texel in the main pass, the depth + normal prepass, the shadow atlas and the motion vectors.</summary>
[NotInParallel]
public class SurfaceShaderTests
{
    private const uint Size = 96;
    private const uint AtlasSize = 1024;

    private static IReadbackRenderer? TryCreateHeadlessOrSkip()
    {
        try
        {
            return TestBackend.CreateHeadless(Size, Size);
        }
        catch (AdapterUnavailableException ex)
        {
            GpuRequirement.Skip($"No WebGPU adapter available on this host: {ex.Message}");
            return null;
        }
        catch (DllNotFoundException ex)
        {
            GpuRequirement.Skip($"WebGPU native library not loadable on this host: {ex.Message}");
            return null;
        }
    }

    private static PbrSurfaceShader Surface(string name) =>
        PbrSurfaceShader.Load(typeof(SurfaceShaderTests).Assembly, "Shaders." + name);

    /// <summary>What every pass of a frame left: the color target, the prepass's normal and depth, the shadow
    /// atlas and the motion vectors, each as its bytes; and the validation errors of the renderer's whole life.</summary>
    internal sealed record Passes(byte[] Color, byte[] Prepass, byte[] Atlas, byte[] Motion, string Errors);

    /// <summary>A renderer with a capture of every pass, over a scene whose materials one of two ways makes: the stock
    /// program, or a surface shader.</summary>
    internal sealed class Rig : IDisposable
    {
        private readonly IReadbackRenderer _backend;
        private readonly PassCapture _capture;
        private readonly bool _extended;
        private bool _scoped = true;

        /// <param name="extended">Whether every material has feature data that changes nothing (detail maps without a map), and so draws through its program's extended variant.</param>
        public Rig(IReadbackRenderer backend, PbrSurfaceShader? surface, bool extended = false)
        {
            _backend = backend;
            _extended = extended;
            TestBackend.PushValidationScope(backend);
            Pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
            var shadows = Pbr.Pipeline.Find<ShadowFeature>()!;
            shadows.AtlasSize = AtlasSize;
            shadows.MapSize = 256;
            shadows.ForceRedraw = true;
            _capture = new PassCapture(backend, Pbr);
            Pbr.Pipeline.Add(_capture);
            ProgramId = surface is null ? 0 : Pbr.RegisterSurfaceShader(surface);
        }

        public PbrRenderer Pbr { get; }
        public int ProgramId { get; }

        public int Material(PbrMaterialDesc desc, PbrMaterialTextures textures = default) =>
            Checked(Pbr.Materials.AddMaterial(Described(desc), textures, ProgramId));

        public int Material(PbrMaterialDesc desc, MaterialParameters parameters) =>
            Checked(Pbr.Materials.AddMaterial(Described(desc), default, ProgramId, parameters));

        private PbrMaterialDesc Described(PbrMaterialDesc desc) => _extended ? desc with { Detail = new PbrDetail() } : desc;

        private int Checked(int material) => Pbr.Materials.IsExtended(material) == _extended
            ? material
            : throw new InvalidOperationException($"The material draws through the {(_extended ? "base" : "extended")} program.");

        /// <summary>Renders frames <paramref name="firstFrame"/> on; the errors are those of the render, and of the
        /// rig's construction for its first.</summary>
        /// <remarks>Dawn keeps error scopes per thread: a render pushes and pops its own on the thread it runs on.</remarks>
        public Passes Render(PbrScene scene, int frames, Action<int>? beforeFrame = null, int firstFrame = 0)
        {
            if (!_scoped) TestBackend.PushValidationScope(_backend);
            for (var frame = firstFrame; frame < firstFrame + frames; frame++)
            {
                beforeFrame?.Invoke(frame);
                Pbr.RenderFrame(scene);
            }
            var color = _backend.ReadbackColor(out _, out _).ToArray();
            _scoped = false;
            return new Passes(color, _capture.Prepass(), _capture.Atlas(), _capture.Motion(), TestBackend.PopValidationScope(_backend));
        }

        public void Dispose()
        {
            Pbr.Dispose();
            _capture.Release();
        }
    }

    /// <summary>Copies the prepass's targets, the shadow atlas and the motion vectors into buffers after every pass drew.</summary>
    private sealed class PassCapture : IRenderFeature
    {
        private readonly IReadbackRenderer _backend;
        private readonly PbrRenderer _pbr;
        private readonly ShaderProgramDesc _prepassProgram;
        private readonly ShaderProgramDesc _atlasProgram;
        private readonly ShaderProgramDesc _motionProgram;
        private readonly ComputePipelineHandle _prepassPipeline;
        private readonly ComputePipelineHandle _atlasPipeline;
        private readonly ComputePipelineHandle _motionPipeline;
        private readonly BufferHandle _prepass;
        private readonly BufferHandle _atlas;
        private readonly BufferHandle _motion;

        private const ulong ScreenBytes = (ulong)Size * Size * 16;
        private const ulong AtlasBytes = (ulong)AtlasSize * AtlasSize * sizeof(float);

        public PassCapture(IReadbackRenderer backend, PbrRenderer pbr)
        {
            _backend = backend;
            _pbr = pbr;
            var assembly = typeof(SurfaceShaderTests).Assembly;
            _prepassProgram = ShaderProgramLoader.Load(assembly, "Shaders.prepassReadbackFixture");
            _atlasProgram = ShaderProgramLoader.Load(assembly, "Shaders.shadowAtlasReadback");
            _motionProgram = ShaderProgramLoader.Load(assembly, "Shaders.motionReadbackFixture");
            _prepassPipeline = backend.CreateComputePipeline(_prepassProgram);
            _atlasPipeline = backend.CreateComputePipeline(_atlasProgram);
            _motionPipeline = backend.CreateComputePipeline(_motionProgram);
            _prepass = backend.CreateBuffer(new BufferDesc("SurfacePrepassReadback", ScreenBytes, BufferUsage.Storage | BufferUsage.CopySrc));
            _atlas = backend.CreateBuffer(new BufferDesc("SurfaceAtlasReadback", AtlasBytes, BufferUsage.Storage | BufferUsage.CopySrc));
            _motion = backend.CreateBuffer(new BufferDesc("SurfaceMotionReadback", ScreenBytes, BufferUsage.Storage | BufferUsage.CopySrc));
        }

        public FeatureDefinition Definition { get; } = new("test.surfacePassCapture", true);
        public FrameRequirements Requires => FrameRequirements.DepthNormalPrepass | FrameRequirements.MotionVectors;
        public void Resize(uint width, uint height) { }

        public byte[] Prepass() => _backend.ReadbackBuffer(_prepass, 0, ScreenBytes);
        public byte[] Atlas() => _backend.ReadbackBuffer(_atlas, 0, AtlasBytes);
        public byte[] Motion() => _backend.ReadbackBuffer(_motion, 0, ScreenBytes);

        public void Setup(in FrameContext frame)
        {
            var graph = frame.Graph;
            if (frame.Blackboard.TryGet(PbrResults.PrepassNormal, out var normal) && frame.Blackboard.TryGet(PbrResults.PrepassDepth, out var depth))
                Dispatch(graph, "Test.SurfacePrepass", _prepassProgram, PrepassTarget,
                    [GraphBinding.Texture(0, normal), GraphBinding.Texture(1, depth), GraphBinding.Buffer(2, _prepass, 0, ScreenBytes)]);
            if (frame.Blackboard.TryGet(ShadowFrameData.Key, out var shadows) && shadows.Views.Count > 0 && shadows.AtlasSize == AtlasSize)
                Dispatch(graph, "Test.SurfaceAtlas", _atlasProgram, AtlasTarget,
                    [GraphBinding.TextureArray(0, shadows.Atlas), GraphBinding.Buffer(1, _atlas, 0, AtlasBytes)]);
            if (frame.Blackboard.TryGet(PbrResults.MotionVectors, out var motion))
                Dispatch(graph, "Test.SurfaceMotion", _motionProgram, MotionTarget,
                    [GraphBinding.Texture(0, motion), GraphBinding.Buffer(1, _motion, 0, ScreenBytes)]);
        }

        private const int PrepassTarget = 0;
        private const int AtlasTarget = 1;
        private const int MotionTarget = 2;

        private void Dispatch(FrameGraph graph, string name, ShaderProgramDesc program, int target, GraphBinding[] bindings) =>
            graph.AddComputePass(name, RenderPassEvent.Overlay)
                .BindGroup(0, name, ShaderPrograms.FindGroup(program, 0), bindings)
                .NeverCull()
                .Record(this, static (PassCapture self, ref PassRecording pass, int target) =>
                {
                    var (pipeline, x, y) = target switch
                    {
                        PrepassTarget => (self._prepassPipeline, (Size + 7) / 8, (Size + 7) / 8),
                        AtlasTarget => (self._atlasPipeline, (AtlasSize * AtlasSize + 63) / 64, 1u),
                        _ => (self._motionPipeline, (Size + 7) / 8, (Size + 7) / 8),
                    };
                    pass.Encoder.SetComputePipeline(pipeline);
                    pass.SetBindGroup(0);
                    pass.Encoder.Dispatch(new DispatchCommand(x, y, 1));
                }, target);

        public void Release()
        {
            _backend.DestroyComputePipeline(_prepassPipeline);
            _backend.DestroyComputePipeline(_atlasPipeline);
            _backend.DestroyComputePipeline(_motionPipeline);
            _backend.DestroyBuffer(_prepass);
            _backend.DestroyBuffer(_atlas);
            _backend.DestroyBuffer(_motion);
        }

        public void Dispose() { }
    }

    /// <summary>A ground slab, a row of cubes that instance, an alpha-masked card, a blended pane and a skinned box
    /// posed by a turning joint, under a shadowing light; the cubes slide and the joint turns, frame to frame.</summary>
    private sealed class Stage
    {
        public required PbrScene Scene { get; init; }
        public required PbrInstance[] Cubes { get; init; }
        public required PbrRenderer Pbr { get; init; }

        public void Animate(int frame)
        {
            Scene.ElapsedSeconds = frame * 0.1f;
            for (var i = 0; i < Cubes.Length; i++)
                Cubes[i].Model = Matrix4x4.CreateScale(0.4f) * Matrix4x4.CreateTranslation(-1.2f + i * 0.6f + frame * 0.05f, 0.2f, 0.4f);
            Pbr.SetJointPalette(0, [Matrix4x4.CreateRotationY(frame * 0.2f)]);
        }

        public static Stage Build(Rig rig, PbrLightType light, bool withCard = true)
        {
            var pbr = rig.Pbr;
            var (vertices, indices) = Procedural.UnitCube();
            var grey = rig.Material(new PbrMaterialDesc { BaseColorFactor = new Vector4(0.6f, 0.62f, 0.66f, 1), RoughnessFactor = 0.8f });
            var orange = rig.Material(new PbrMaterialDesc { BaseColorFactor = new Vector4(0.85f, 0.55f, 0.2f, 1), RoughnessFactor = 0.4f });
            var glass = rig.Material(new PbrMaterialDesc
            {
                BaseColorFactor = new Vector4(0.5f, 0.75f, 0.95f, 0.45f), RoughnessFactor = 0.2f, AlphaMode = PbrAlphaMode.Blend,
            });
            var ground = new PbrMesh([pbr.UploadPrimitive(vertices, indices, grey)]);
            var cube = new PbrMesh([pbr.UploadPrimitive(vertices, indices, orange)]);
            var pane = new PbrMesh([pbr.UploadPrimitive(vertices, indices, glass)]);
            var joints = new float[vertices.Length / 12 * 8];
            for (var i = 0; i < joints.Length; i += 8) joints[i + 4] = 1;
            var skinned = new PbrMesh([pbr.UploadSkinnedPrimitive(vertices, joints, indices, orange)]);

            var eye = new Vector3(1.8f, 2.4f, 3.4f);
            var scene = new PbrScene
            {
                Camera = new PbrCamera
                {
                    View = PbrMath.LookAt(eye, new Vector3(0, 0.2f, 0), Vector3.UnitY),
                    Projection = PbrMath.Perspective(MathF.PI / 3, 1, 0.1f, 40),
                    Position = eye,
                },
                Ssao = new PbrSsao { Enabled = true, Radius = 0.6f },
                MotionVectors = new PbrMotionVectors { Enabled = true },
            };
            scene.Lights.Add(light == PbrLightType.Point
                ? new PbrLight { Type = PbrLightType.Point, Position = new Vector3(1.2f, 2.6f, 1.4f), Range = 10, Intensity = 12, CastsShadows = true }
                : new PbrLight { Direction = Vector3.Normalize(new Vector3(0.4f, 1, 0.5f)), Intensity = 2.5f, CastsShadows = true });
            scene.Instances.Add(new PbrInstance { Mesh = ground, Model = Matrix4x4.CreateScale(5, 0.1f, 5) * Matrix4x4.CreateTranslation(0, -0.05f, 0) });
            var cubes = new PbrInstance[4];
            for (var i = 0; i < cubes.Length; i++)
            {
                cubes[i] = new PbrInstance { Mesh = cube };
                scene.Instances.Add(cubes[i]);
            }
            if (withCard)
            {
                var card = rig.Material(new PbrMaterialDesc { AlphaMode = PbrAlphaMode.Mask, BaseColorFactor = new Vector4(0.3f, 0.8f, 0.4f, 1) },
                    new PbrMaterialTextures { BaseColor = HalfOpaque() });
                scene.Instances.Add(new PbrInstance
                {
                    Mesh = new PbrMesh([pbr.UploadPrimitive(CardVertices(), [0, 1, 2, 0, 2, 3], card)]),
                    Model = Matrix4x4.CreateTranslation(-0.6f, 0, -0.8f),
                });
            }
            scene.Instances.Add(new PbrInstance
            {
                Mesh = skinned, JointOffset = 0,
                Model = Matrix4x4.CreateScale(0.5f) * Matrix4x4.CreateTranslation(0.9f, 0.25f, -0.4f),
            });
            scene.Instances.Add(new PbrInstance
            {
                Mesh = pane, Model = Matrix4x4.CreateScale(1.2f, 0.8f, 0.05f) * Matrix4x4.CreateTranslation(0.2f, 0.4f, 1.2f),
            });
            return new Stage { Scene = scene, Cubes = cubes, Pbr = pbr };
        }
    }

    /// <summary>An upright card facing +Z, two metres wide, its u running across it.</summary>
    private static float[] CardVertices() =>
    [
        -1, 0.2f, 0, 0, 0, 1, 0, 1, 1, 0, 0, 1,
        1, 0.2f, 0, 0, 0, 1, 1, 1, 1, 0, 0, 1,
        1, 1.8f, 0, 0, 0, 1, 1, 0, 1, 0, 0, 1,
        -1, 1.8f, 0, 0, 0, 1, 0, 0, 1, 0, 0, 1,
    ];

    /// <summary>A white texture whose alpha falls from opaque to clear across it, so a cutoff cuts mid-card.</summary>
    private static CompressedTextureData HalfOpaque()
    {
        const int width = 64;
        var data = new byte[width * 4];
        for (var x = 0; x < width; x++)
        {
            data[x * 4] = data[x * 4 + 1] = data[x * 4 + 2] = 255;
            data[x * 4 + 3] = (byte)(255 - x * 4);
        }
        return new CompressedTextureData(data, width, 1, TextureFormat.Rgba8UnormSrgb, 1, 1, 4,
            [new CompressedTextureMipLevel(width, 1, 0, data.Length, data.Length, 1, width, 1)]);
    }

    private static Passes RenderStage(IReadbackRenderer backend, PbrSurfaceShader? surface, PbrLightType light, bool instancing,
        bool gpuDriven, out Rig rig, bool extended = false)
    {
        rig = new Rig(backend, surface, extended);
        var stage = Stage.Build(rig, light);
        stage.Scene.Instancing.Enabled = instancing;
        stage.Scene.Visibility.GpuDriven = gpuDriven;
        return rig.Render(stage.Scene, 4, stage.Animate);
    }

    /// <summary>Whether two color targets hold the same image as different programs may round it, within a step of 255.</summary>
    private static bool SameColor(byte[] expected, byte[] actual) =>
        expected.Length == actual.Length && expected.Zip(actual).All(static pair => Math.Abs(pair.First - pair.Second) <= 1);

    /// <summary>The extended variant of a material without the features' textures or the extensions' factors draws the base
    /// program's image, its textures read through the sampling header's plain case: in the
    /// main pass through its own layout, and in the depth, shadow and motion passes through the base one (#578).</summary>
    [Test]
    [Arguments(null, false, false)]
    [Arguments(null, true, false)]
    [Arguments(null, true, true)]
    [Arguments("dissolveSurface", false, false)]
    [Arguments("dissolveSurface", true, false)]
    [Arguments("dissolveSurface", true, true)]
    public async Task an_extended_material_draws_what_the_base_one_draws_in_every_pass(string? name, bool instancing, bool gpuDriven)
    {
        var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        try
        {
            if (backend.MaxSampledTexturesPerShaderStage < 25)
            {
                Skip.Test($"The device allows {backend.MaxSampledTexturesPerShaderStage} sampled textures a stage.");
                return;
            }
            var surface = name is null ? null : Surface(name);
            var plain = RenderStage(backend, surface, PbrLightType.Directional, instancing, gpuDriven, out var plainRig);
            plainRig.Dispose();
            var extended = RenderStage(backend, surface, PbrLightType.Directional, instancing, gpuDriven, out var extendedRig, extended: true);
            extendedRig.Dispose();

            await Assert.That(plain.Errors).IsEmpty();
            await Assert.That(extended.Errors).IsEmpty();
            await Assert.That(plain.Color.Any(static b => b != 0)).IsTrue();
            await Assert.That(SameColor(plain.Color, extended.Color)).IsTrue();
            await Assert.That(extended.Prepass.AsSpan().SequenceEqual(plain.Prepass)).IsTrue();
            await Assert.That(extended.Atlas.AsSpan().SequenceEqual(plain.Atlas)).IsTrue();
            await Assert.That(extended.Motion.AsSpan().SequenceEqual(plain.Motion)).IsTrue();
        }
        finally
        {
            backend.Dispose();
        }
    }

    [Test]
    [Arguments(PbrLightType.Directional, false, false)]
    [Arguments(PbrLightType.Directional, true, false)]
    [Arguments(PbrLightType.Point, true, false)]
    [Arguments(PbrLightType.Directional, true, true)]
    public async Task a_surface_that_changes_nothing_draws_what_the_stock_material_draws_in_every_pass(
        PbrLightType light, bool instancing, bool gpuDriven)
    {
        var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        try
        {
            var stock = RenderStage(backend, null, light, instancing, gpuDriven, out var stockRig);
            stockRig.Dispose();
            var surface = RenderStage(backend, Surface("plainSurface"), light, instancing, gpuDriven, out var surfaceRig);
            var masked = surfaceRig.Pbr.SurfacePipelineCountForTest(SurfacePass.Prepass);
            surfaceRig.Dispose();

            await Assert.That(stock.Errors).IsEmpty();
            await Assert.That(surface.Errors).IsEmpty();
            await Assert.That(stock.Color.Any(static b => b != 0)).IsTrue();
            await Assert.That(stock.Motion.Any(static b => b != 0)).IsTrue();
            await Assert.That(surface.Color.AsSpan().SequenceEqual(stock.Color)).IsTrue();
            await Assert.That(surface.Prepass.AsSpan().SequenceEqual(stock.Prepass)).IsTrue();
            await Assert.That(surface.Atlas.AsSpan().SequenceEqual(stock.Atlas)).IsTrue();
            await Assert.That(surface.Motion.AsSpan().SequenceEqual(stock.Motion)).IsTrue();
            // The alpha-masked card is cut out by the surface's own opacity, through its own depth program.
            await Assert.That(masked).IsGreaterThan(0);
        }
        finally
        {
            backend.Dispose();
        }
    }

    [Test]
    public async Task a_surface_that_changes_neither_vertices_nor_coverage_builds_no_depth_shadow_or_motion_pipeline()
    {
        var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        try
        {
            using var rig = new Rig(backend, Surface("plainSurface"));
            var stage = Stage.Build(rig, PbrLightType.Directional, withCard: false);
            await Assert.That(rig.Render(stage.Scene, 3, stage.Animate).Errors).IsEmpty();

            foreach (var pass in new[] { SurfacePass.Prepass, SurfacePass.Shadow, SurfacePass.Motion, SurfacePass.DepthPrime })
                await Assert.That(rig.Pbr.SurfacePipelineCountForTest(pass)).IsEqualTo(0);
            // The skinned box draws through the surface's own main program.
            await Assert.That(rig.Pbr.SurfacePipelineCountForTest(SurfacePass.MainSkinned)).IsGreaterThan(0);
        }
        finally
        {
            backend.Dispose();
        }
    }

    /// <summary>surfaceFixture.slang written as a surface shader draws what the whole program draws.</summary>
    [Test]
    public async Task the_surface_fixture_as_a_surface_shader_draws_what_the_whole_program_draws()
    {
        var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        try
        {
            using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
            var whole = pbr.RegisterMaterialProgram(ShaderProgramLoader.Load(typeof(SurfaceShaderTests).Assembly, "Shaders.surfaceFixture"));
            var surface = pbr.RegisterSurfaceShader(Surface("tintSurface"));
            var desc = new PbrMaterialDesc { BaseColorFactor = new Vector4(0.6f, 0.5f, 0.4f, 1), RoughnessFactor = 0.4f, ProcColorA = new Vector3(0, 0, 4) };
            var (vertices, indices) = Procedural.UnitCube();

            byte[] RenderWith(int programId)
            {
                var material = pbr.Materials.AddMaterial(in desc, default, programId);
                var scene = new PbrScene
                {
                    Camera = new PbrCamera
                    {
                        View = PbrMath.LookAt(new Vector3(0, 1.5f, 3), Vector3.Zero, Vector3.UnitY),
                        Projection = PbrMath.Perspective(MathF.PI / 3, 1, 0.1f, 100),
                        Position = new Vector3(0, 1.5f, 3),
                    },
                };
                scene.Lights.Add(new PbrLight { Direction = Vector3.Normalize(new Vector3(0.4f, 1, 0.5f)), Intensity = 1.2f });
                scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, material)]) });
                for (var i = 0; i < 3; i++) pbr.RenderFrame(scene);
                return backend.ReadbackColor(out _, out _).ToArray();
            }

            var stock = RenderWith(0);
            var program = RenderWith(whole);
            var generated = RenderWith(surface);
            await Assert.That(generated.AsSpan().SequenceEqual(program)).IsTrue();
            await Assert.That(generated.AsSpan().SequenceEqual(stock)).IsFalse();
        }
        finally
        {
            backend.Dispose();
        }
    }

    internal static (TextureHandle Texture, MaterialTexture Parameter) Heightfield(IRenderer renderer, float height)
    {
        var desc = new TextureDesc("SurfaceHeightfield", 4, 4, 1, 1, 1, TextureDimension.D2,
            TextureFormat.Rgba16Float, TextureUsage.TextureBinding | TextureUsage.CopyDst);
        var texture = renderer.CreateTexture(in desc);
        var texels = new Half[4 * 4 * 4];
        for (var i = 0; i < 16; i++)
        {
            texels[i * 4] = (Half)height;
            texels[i * 4 + 3] = (Half)1f;
        }
        renderer.WriteTexture(texture, 0, MemoryMarshal.AsBytes<Half>(texels), 4 * 8, 4, 4, 4);
        return (texture, MaterialTexture.Of(texture, in desc));
    }

    /// <summary>One cube on a slab, drawn either by the wave surface, lifted by its heightfield and rising at
    /// <paramref name="speed"/> metres a second, both set through its generated parameters, or by the stock material,
    /// its model lifted by as much; skinned, it turns on its one joint.</summary>
    private static Passes RenderLifted(IReadbackRenderer backend, bool surface, float lift, float speed, out int depthPipelines,
        bool skinned = false, bool extended = false)
    {
        using var rig = new Rig(backend, surface ? WaveSurfaceParameters.LoadSurfaceShader() : null, extended);
        var (vertices, indices) = Procedural.UnitCube();
        var (texture, heightfield) = Heightfield(backend, lift);
        var desc = new PbrMaterialDesc { BaseColorFactor = new Vector4(0.8f, 0.5f, 0.3f, 1), RoughnessFactor = 0.5f };
        var (flat, unlifted) = Heightfield(backend, 0f);
        var wave = new WaveSurfaceParameters { HeightfieldTexture = unlifted };
        var material = surface ? rig.Material(desc, wave) : rig.Material(desc);
        // Set once the material exists, so the depth, shadow and motion passes see them through the upload and the
        // group it rebuilds.
        wave.Rise = speed;
        wave.HeightfieldTexture = heightfield;
        var slab = rig.Pbr.Materials.AddDefaultMaterial(new Vector4(0.5f, 0.5f, 0.5f, 1));
        var eye = new Vector3(0, 2.2f, 3.2f);
        var scene = new PbrScene
        {
            Camera = new PbrCamera
            {
                View = PbrMath.LookAt(eye, new Vector3(0, 0.4f, 0), Vector3.UnitY),
                Projection = PbrMath.Perspective(MathF.PI / 3, 1, 0.1f, 40),
                Position = eye,
            },
            Ssao = new PbrSsao { Enabled = true },
            MotionVectors = new PbrMotionVectors { Enabled = true },
        };
        scene.Lights.Add(new PbrLight { Direction = Vector3.Normalize(new Vector3(0.6f, 1, 0.2f)), Intensity = 2, CastsShadows = true });
        scene.Instances.Add(new PbrInstance
        {
            Mesh = new PbrMesh([rig.Pbr.UploadPrimitive(vertices, indices, slab)]),
            Model = Matrix4x4.CreateScale(6, 0.1f, 6) * Matrix4x4.CreateTranslation(0, -0.6f, 0),
        });
        var joints = new float[vertices.Length / 12 * 8];
        for (var i = 0; i < joints.Length; i += 8) joints[i + 4] = 1;
        var primitive = skinned
            ? rig.Pbr.UploadSkinnedPrimitive(vertices, joints, indices, material)
            : rig.Pbr.UploadPrimitive(vertices, indices, material);
        var cube = new PbrInstance { Mesh = new PbrMesh([primitive]), JointOffset = skinned ? 0 : -1 };
        scene.Instances.Add(cube);
        var passes = rig.Render(scene, 3, frame =>
        {
            scene.ElapsedSeconds = frame * 0.1f;
            if (!surface) cube.Model = Matrix4x4.CreateTranslation(0, lift + speed * scene.ElapsedSeconds, 0);
            if (skinned) rig.Pbr.SetJointPalette(0, [Matrix4x4.CreateRotationY(frame * 0.3f)]);
        });
        depthPipelines = rig.Pbr.SurfacePipelineCountForTest(SurfacePass.Prepass) + rig.Pbr.SurfacePipelineCountForTest(SurfacePass.Shadow);
        backend.DestroyTexture(texture);
        backend.DestroyTexture(flat);
        return passes;
    }

    /// <summary>Texels whose floats differ by more than <paramref name="tolerance"/>.</summary>
    private static int Differing(byte[] expected, byte[] actual, float tolerance)
    {
        var a = MemoryMarshal.Cast<byte, float>(expected);
        var b = MemoryMarshal.Cast<byte, float>(actual);
        var differing = 0;
        for (var i = 0; i < a.Length; i++)
            if (!(MathF.Abs(a[i] - b[i]) <= tolerance)) differing++;
        return differing;
    }

    [Test]
    public async Task a_displacing_surface_casts_the_shadow_and_writes_the_depth_normals_and_motion_of_the_displaced_mesh()
    {
        var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        try
        {
            var unlifted = RenderLifted(backend, surface: false, lift: 0, speed: 0, out _);
            var expected = RenderLifted(backend, surface: false, lift: 0.5f, speed: 1, out _);
            var actual = RenderLifted(backend, surface: true, lift: 0.5f, speed: 1, out var depthPipelines);

            await Assert.That(depthPipelines).IsGreaterThan(0);
            await Assert.That(actual.Errors).IsEmpty();
            // The lift moves every pass: far from the unlifted cube, within rounding of the cube whose model is lifted.
            // A transform folded into the model rounds otherwise than an offset in object space, by a few ulps in depth
            // and a texel along a silhouette.
            var texels = (int)(Size * Size * 4);
            await Assert.That(Differing(unlifted.Prepass, expected.Prepass, 1e-3f)).IsGreaterThan(texels / 50);
            await Assert.That(Differing(expected.Prepass, actual.Prepass, 1e-3f)).IsLessThan(texels / 200);
            var atlasTexels = (int)(AtlasSize * AtlasSize);
            await Assert.That(Differing(unlifted.Atlas, expected.Atlas, 1e-4f)).IsGreaterThan(atlasTexels / 500);
            await Assert.That(Differing(expected.Atlas, actual.Atlas, 1e-4f)).IsLessThan(atlasTexels / 5000);
            await Assert.That(Differing(unlifted.Motion, expected.Motion, 1e-3f)).IsGreaterThan(texels / 50);
            await Assert.That(Differing(expected.Motion, actual.Motion, 1e-3f)).IsLessThan(texels / 200);
        }
        finally
        {
            backend.Dispose();
        }
    }

    /// <summary>An extended material's displacing passes, depth priming included, bind the base layout with the surface's own
    /// texture and block, which changes to its parameters reach as they do the main pass's.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task an_extended_material_of_a_displacing_surface_draws_what_the_base_one_draws_in_every_pass(bool skinned)
    {
        var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        try
        {
            if (backend.MaxSampledTexturesPerShaderStage < 26)
            {
                Skip.Test($"The device allows {backend.MaxSampledTexturesPerShaderStage} sampled textures a stage.");
                return;
            }
            var plain = RenderLifted(backend, surface: true, lift: 0.5f, speed: 1, out _, skinned);
            var extended = RenderLifted(backend, surface: true, lift: 0.5f, speed: 1, out _, skinned, extended: true);

            await Assert.That(extended.Errors).IsEmpty();
            await Assert.That(SameColor(plain.Color, extended.Color)).IsTrue();
            await Assert.That(extended.Prepass.AsSpan().SequenceEqual(plain.Prepass)).IsTrue();
            await Assert.That(extended.Atlas.AsSpan().SequenceEqual(plain.Atlas)).IsTrue();
            await Assert.That(extended.Motion.AsSpan().SequenceEqual(plain.Motion)).IsTrue();
        }
        finally
        {
            backend.Dispose();
        }
    }

    /// <summary>With nothing to move, the surface's own depth, shadow and motion programs, rigid or skinned, write what
    /// the stock ones do.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task a_displacing_surface_that_does_not_move_draws_what_the_stock_material_draws(bool skinned)
    {
        var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        try
        {
            var stock = RenderLifted(backend, surface: false, lift: 0, speed: 0, out _, skinned);
            var surface = RenderLifted(backend, surface: true, lift: 0, speed: 0, out var depthPipelines, skinned);
            await Assert.That(depthPipelines).IsGreaterThan(0);
            await Assert.That(surface.Errors).IsEmpty();
            await Assert.That(surface.Color.AsSpan().SequenceEqual(stock.Color)).IsTrue();
            await Assert.That(surface.Prepass.AsSpan().SequenceEqual(stock.Prepass)).IsTrue();
            await Assert.That(surface.Atlas.AsSpan().SequenceEqual(stock.Atlas)).IsTrue();
            await Assert.That(surface.Motion.AsSpan().SequenceEqual(stock.Motion)).IsTrue();
        }
        finally
        {
            backend.Dispose();
        }
    }

    /// <summary>Covered prepass texels (depth above the far plane) and shadow atlas texels nearer than the far plane.</summary>
    private static (int Prepass, int Atlas) Coverage(Passes passes)
    {
        var prepass = 0;
        var texels = MemoryMarshal.Cast<byte, Vector4>(passes.Prepass);
        foreach (var texel in texels)
            if (texel.W > 0) prepass++;
        var atlas = 0;
        foreach (var depth in MemoryMarshal.Cast<byte, float>(passes.Atlas))
            if (depth < 1) atlas++;
        return (prepass, atlas);
    }

    /// <summary>The dissolve fixture alone over an empty view, on an alpha-masked or an opaque material.</summary>
    private static Passes RenderDissolve(IReadbackRenderer backend, PbrAlphaMode mode, bool instanced)
    {
        using var rig = new Rig(backend, Surface("dissolveSurface"));
        var (vertices, indices) = Procedural.UnitCube();
        var material = rig.Material(new PbrMaterialDesc { AlphaMode = mode, BaseColorFactor = Vector4.One });
        var eye = new Vector3(0.5f, 1.5f, 3);
        var scene = new PbrScene
        {
            Camera = new PbrCamera
            {
                View = PbrMath.LookAt(eye, Vector3.Zero, Vector3.UnitY),
                Projection = PbrMath.Perspective(MathF.PI / 3, 1, 0.1f, 40),
                Position = eye,
            },
            Ssao = new PbrSsao { Enabled = true },
            MotionVectors = new PbrMotionVectors { Enabled = true },
        };
        scene.Instancing.Enabled = instanced;
        scene.Lights.Add(new PbrLight { Direction = Vector3.Normalize(new Vector3(0.3f, 1, 0.4f)), Intensity = 2, CastsShadows = true });
        var mesh = new PbrMesh([rig.Pbr.UploadPrimitive(vertices, indices, material)]);
        scene.Instances.Add(new PbrInstance { Mesh = mesh, Model = Matrix4x4.CreateTranslation(-0.6f, 0, 0) });
        scene.Instances.Add(new PbrInstance { Mesh = mesh, Model = Matrix4x4.CreateTranslation(0.6f, 0, 0) });
        return rig.Render(scene, 2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task a_surface_that_cuts_out_by_its_own_rule_is_cut_out_in_the_prepass_and_its_shadow(bool instanced)
    {
        var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        try
        {
            var opaque = RenderDissolve(backend, PbrAlphaMode.Opaque, instanced);
            var masked = RenderDissolve(backend, PbrAlphaMode.Mask, instanced);
            await Assert.That(opaque.Errors).IsEmpty();
            await Assert.That(masked.Errors).IsEmpty();
            var whole = Coverage(opaque);
            var cut = Coverage(masked);
            // Half of each cube is gone: what is left covers less, though the hollow half still covers some.
            await Assert.That(cut.Prepass).IsGreaterThan(0);
            await Assert.That(cut.Prepass).IsLessThan(whole.Prepass * 9 / 10);
            await Assert.That(cut.Atlas).IsGreaterThan(0);
            await Assert.That(cut.Atlas).IsLessThan(whole.Atlas * 9 / 10);
        }
        finally
        {
            backend.Dispose();
        }
    }

    [Test]
    public async Task the_build_finds_the_vertex_hook_in_the_file()
    {
        await Assert.That(Surface("plainSurface").Displaces).IsFalse();
        await Assert.That(Surface("tintSurface").Displaces).IsFalse();
        await Assert.That(Surface("dissolveSurface").Displaces).IsFalse();
        await Assert.That(Surface("rawSurface").Displaces).IsFalse();
        await Assert.That(Surface("waveSurface").Displaces).IsTrue();
    }

    [Test]
    public async Task a_name_no_slang_surface_shader_item_built_is_refused_at_load() =>
        await Assert.That(() => PbrSurfaceShader.Load(typeof(SurfaceShaderTests).Assembly, "Shaders.waterFixture"))
            .Throws<InvalidOperationException>();

    /// <summary>A surface takes a program ID, binds its own parameters from 7 up as a whole program does, and gives its
    /// pipelines back when it is released.</summary>
    [Test]
    public async Task a_surface_registers_as_a_program_and_releases_its_pipelines()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        var programId = pbr.RegisterSurfaceShader(WaveSurfaceParameters.LoadSurfaceShader());
        var desc = new PbrMaterialDesc { BaseColorFactor = Vector4.One };
        await Assert.That(() => pbr.Materials.AddMaterial(in desc, default, programId)).Throws<ArgumentException>();
        var (texture, heightfield) = Heightfield(backend, 0.25f);
        var material = pbr.Materials.AddMaterial(in desc, default, programId, new WaveSurfaceParameters { HeightfieldTexture = heightfield });
        var (vertices, indices) = Procedural.UnitCube();
        var joints = new float[vertices.Length / 12 * 8];
        for (var i = 0; i < joints.Length; i += 8) joints[i + 4] = 1;
        var scene = new PbrScene
        {
            Camera = new PbrCamera
            {
                View = PbrMath.LookAt(new Vector3(0, 1, 3), Vector3.Zero, Vector3.UnitY),
                Projection = PbrMath.Perspective(MathF.PI / 3, 1, 0.1f, 40),
            },
            Ssao = new PbrSsao { Enabled = true },
            MotionVectors = new PbrMotionVectors { Enabled = true },
        };
        scene.Lights.Add(new PbrLight { Direction = Vector3.UnitY, CastsShadows = true });
        scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, material)]) });
        scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([pbr.UploadSkinnedPrimitive(vertices, joints, indices, material)]), JointOffset = 0 });
        pbr.SetJointPalette(0, [Matrix4x4.Identity]);
        pbr.RenderFrame(scene);

        foreach (var pass in new[] { SurfacePass.MainSkinned, SurfacePass.Prepass, SurfacePass.Shadow, SurfacePass.Motion, SurfacePass.DepthPrime })
            await Assert.That(pbr.SurfacePipelineCountForTest(pass)).IsGreaterThan(0);
        scene.Instances.Clear();
        pbr.Materials.ReleaseMaterial(material);
        await Assert.That(pbr.ReleaseMaterialProgram(programId)).IsTrue();
        foreach (var pass in Enum.GetValues<SurfacePass>())
            await Assert.That(pbr.SurfacePipelineCountForTest(pass)).IsEqualTo(0);
        backend.DestroyTexture(texture);
    }

    /// <summary>A surface with bindings of its own gets its parameters type from its main program's reflection, which
    /// loads its three programs; one without gets none.</summary>
    [Test]
    public async Task a_surface_gets_its_parameters_type_only_where_it_has_bindings_of_its_own()
    {
        var surface = WaveSurfaceParameters.LoadSurfaceShader();
        await Assert.That(surface.Displaces).IsTrue();
        await Assert.That(surface.Main.Name).IsEqualTo(WaveSurfaceParameters.ProgramName);
        WaveSurfaceParameters.ParameterLayout.Verify(surface);
        await Assert.That(WaveSurfaceParameters.ParameterLayout.Blocks.Single().Binding).IsEqualTo(8u);
        await Assert.That(WaveSurfaceParameters.ParameterLayout.Textures.Single().Binding).IsEqualTo(7u);

        var assembly = typeof(SurfaceShaderTests).Assembly;
        foreach (var name in new[] { "PlainSurfaceParameters", "TintSurfaceParameters", "DissolveSurfaceParameters" })
            await Assert.That(assembly.GetType("Paradise.Rendering.Pbr.Test." + name)).IsNull();

        // Opted out with MaterialParameters="false": its binding, which the generator would refuse, is left to extraEntries.
        await Assert.That(assembly.GetType("Paradise.Rendering.Pbr.Test.RawSurfaceParameters")).IsNull();
        var raw = Surface("rawSurface");
        await Assert.That(ShaderPrograms.FindGroup(raw.Main, 2).Entries.Any(static entry => entry.Binding == 7)).IsTrue();
    }

    /// <summary>The depth and motion programs bind the material's group, so a material made from the surface's parameters
    /// binds its block and texture there too, and is checked against what those programs reflect.</summary>
    [Test]
    public async Task a_surface_material_binds_its_parameters_in_every_pass_and_is_checked_against_each()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        var surface = WaveSurfaceParameters.LoadSurfaceShader();
        var programId = pbr.RegisterSurfaceShader(surface);
        var desc = new PbrMaterialDesc { BaseColorFactor = Vector4.One };
        var (texture, heightfield) = Heightfield(backend, 0.25f);
        var wave = new WaveSurfaceParameters { HeightfieldTexture = heightfield, Rise = 0.5f };
        var material = pbr.Materials.AddMaterial(in desc, default, programId, wave);

        var entries = backend.BindGroups[pbr.Materials.GetBindGroup(material)].Entries.ToArray();
        await Assert.That(entries[7].Texture).IsEqualTo(texture);
        await Assert.That(entries[8].Binding).IsEqualTo(8u);
        await Assert.That(BitConverter.ToSingle(backend.BufferData[entries[8].Buffer], 0)).IsEqualTo(0.5f);
        // The prepass, the shadow casters and the motion vectors draw it with its own programs, under this group.
        await Assert.That(pbr.Materials.SurfaceDepthProgram(material)).IsEqualTo(programId);
        await Assert.That(pbr.Materials.Displaces(material)).IsTrue();
        pbr.Materials.ReleaseMaterial(material);

        // A depth program whose block no longer matches the type is refused by name, as the main program's would be.
        var moved = surface with
        {
            Depth = surface.Depth with
            {
                UniformBlocks = [.. surface.Depth.UniformBlocks.Select(block => block.Group == 2 && block.Binding == 8
                    ? block with { Fields = [.. block.Fields.Select(field => field with { Name = "lift" })] } : block)],
            },
        };
        await Assert.That(() => WaveSurfaceParameters.ParameterLayout.Verify(moved))
            .Throws<InvalidOperationException>().WithMessageContaining("'Shaders.waveSurface.depth'");
        var stale = pbr.RegisterSurfaceShader(moved);
        await Assert.That(() => pbr.Materials.AddMaterial(in desc, default, stale, new WaveSurfaceParameters { HeightfieldTexture = heightfield }))
            .Throws<InvalidOperationException>().WithMessageContaining("field 'lift'");
        await Assert.That(pbr.Materials.MaterialCount).IsEqualTo(0);
        backend.DestroyTexture(texture);
    }

    [Test]
    public async Task the_gpu_driven_path_takes_a_surface_that_changes_neither_vertices_nor_coverage()
    {
        var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        try
        {
            using var rig = new Rig(backend, Surface("plainSurface"));
            var stage = Stage.Build(rig, PbrLightType.Directional, withCard: false);
            stage.Scene.Visibility.GpuDriven = true;
            await Assert.That(rig.Render(stage.Scene, 2, stage.Animate).Errors).IsEmpty();
            var report = rig.Pbr.LastPathReport;
            await Assert.That(report.Content(PbrPathReason.NoInstancedProgram).Instances).IsEqualTo(0);
            // The slab and the cubes; the skinned box and the blended pane keep the CPU path for reasons of their own.
            await Assert.That(report.Content(PbrPathReason.None).Instances).IsEqualTo(5);
            await Assert.That(report.Content(PbrPathReason.Skinned).Instances).IsEqualTo(1);
            await Assert.That(report.Content(PbrPathReason.Blended).Instances).IsEqualTo(1);
        }
        finally
        {
            backend.Dispose();
        }
    }
}
