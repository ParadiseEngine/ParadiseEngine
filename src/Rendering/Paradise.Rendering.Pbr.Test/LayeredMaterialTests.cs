using System.Numerics;
using System.Runtime.InteropServices;
using Paradise.Features;
using Paradise.Rendering.Graph;
using Paradise.Rendering.Vulkan;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>The shading of the glTF material extensions' factors (#579), in programs compiled with
/// <c>PARADISE_PBR_LAYERED_MATERIAL</c>: the variant a material that uses an extension draws through, and a surface shader
/// that names one of the extensions' fields.</summary>
[NotInParallel]
public partial class LayeredMaterialTests
{
    /// <summary>Odd, so that the middle pixel's centre lies on the camera's axis.</summary>
    private const uint Size = 65;

    private const int Middle = (int)(Size / 2 * Size + Size / 2);

    private static readonly PbrMaterialDesc s_plain = new()
    {
        BaseColorFactor = new Vector4(0.7f, 0.35f, 0.15f, 1f), RoughnessFactor = 0.5f,
    };

    private static IReadbackRenderer? TryCreateHeadlessOrSkip()
    {
        try
        {
            return TestBackend.CreateHeadless(Size, Size);
        }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter available: {error.Message}");
            return null;
        }
    }

    private static PbrSurfaceShader Layered() =>
        PbrSurfaceShader.Load(typeof(LayeredMaterialTests).Assembly, "Shaders.layeredSurface");

    /// <summary>A renderer whose materials draw through one surface shader, or the stock program, and whose linear scene
    /// color a test reads as floats.</summary>
    private sealed class Rig : IDisposable
    {
        private readonly IReadbackRenderer _backend;
        private readonly HdrCapture _capture;

        public Rig(IReadbackRenderer backend, PbrSurfaceShader? surface)
        {
            _backend = backend;
            TestBackend.PushValidationScope(backend);
            Pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
            _capture = new HdrCapture(backend);
            Pbr.Pipeline.Add(_capture);
            ProgramId = surface is null ? 0 : Pbr.RegisterSurfaceShader(surface);
        }

        public PbrRenderer Pbr { get; }
        public int ProgramId { get; }

        public int Material(PbrMaterialDesc desc, MaterialParameters? parameters = null, PbrMaterialTextures textures = default) => parameters is null
            ? Pbr.Materials.AddMaterial(in desc, textures, ProgramId)
            : Pbr.Materials.AddMaterial(in desc, default, ProgramId, parameters);

        public Vector4[] Render(PbrScene scene, int frames = 1)
        {
            for (var i = 0; i < frames; i++) Pbr.RenderFrame(scene);
            return _capture.Read();
        }

        public string Errors() => TestBackend.PopValidationScope(_backend);

        public void Dispose()
        {
            Pbr.Dispose();
            _capture.Release();
        }
    }

    /// <summary>Copies the frame's linear HDR color into a buffer after the scene drew.</summary>
    private sealed class HdrCapture : IRenderFeature
    {
        private const ulong Bytes = (ulong)Size * Size * 16;
        private readonly IReadbackRenderer _backend;
        private readonly ShaderProgramDesc _program;
        private readonly ComputePipelineHandle _pipeline;
        private readonly BufferHandle _texels;

        public HdrCapture(IReadbackRenderer backend)
        {
            _backend = backend;
            _program = ShaderProgramLoader.Load(typeof(LayeredMaterialTests).Assembly, "Shaders.motionReadbackFixture");
            _pipeline = backend.CreateComputePipeline(_program);
            _texels = backend.CreateBuffer(new BufferDesc("HdrReadback", Bytes, BufferUsage.Storage | BufferUsage.CopySrc));
        }

        public FeatureDefinition Definition { get; } = new("test.hdrCapture", true);
        public FrameRequirements Requires => FrameRequirements.None;
        public void Resize(uint width, uint height) { }
        public Vector4[] Read() => MemoryMarshal.Cast<byte, Vector4>(_backend.ReadbackBuffer(_texels, 0, Bytes)).ToArray();

        public void Setup(in FrameContext frame)
        {
            if (!frame.Blackboard.TryGet(PbrResults.SceneColor, out var color)) return;
            frame.Graph.AddComputePass("Test.HdrCapture", RenderPassEvent.Overlay)
                .BindGroup(0, "Test.HdrCapture", ShaderPrograms.FindGroup(_program, 0),
                    [GraphBinding.Texture(0, color), GraphBinding.Buffer(1, _texels, 0, Bytes)])
                .NeverCull()
                .Record(this, static (HdrCapture self, ref PassRecording pass, int _) =>
                {
                    pass.Encoder.SetComputePipeline(self._pipeline);
                    pass.SetBindGroup(0);
                    pass.Encoder.Dispatch(new DispatchCommand((Size + 7) / 8, (Size + 7) / 8, 1));
                }, 0);
        }

        public void Release()
        {
            _backend.DestroyComputePipeline(_pipeline);
            _backend.DestroyBuffer(_texels);
        }

        public void Dispose() { }
    }

    private static PbrCamera Camera(Vector3 eye) => new()
    {
        View = PbrMath.LookAt(eye, Vector3.Zero, Vector3.UnitY),
        Projection = PbrMath.Perspective(MathF.PI / 4f, 1f, 0.1f, 40f),
        Position = eye,
    };

    private static PbrScene Dark(Vector3 eye) => new()
    {
        Camera = Camera(eye),
        Ambient = new PbrAmbient { Flat = true, Sky = Vector3.Zero },
        ClearColor = new ColorRgba(0f, 0f, 0f, 1f),
    };

    /// <summary>A scene lit by white of radiance 1 from every direction, and by nothing else.</summary>
    private static PbrScene Furnace(Vector3 eye) => new()
    {
        Camera = Camera(eye),
        Ambient = new PbrAmbient { Flat = true, Sky = Vector3.One },
        HasSkyBackground = true,
        SkyReflections = true,
        SkyTopColor = Vector3.One,
        SkyHorizonColor = Vector3.One,
        SkyGroundBottom = Vector3.One,
        SkyGroundHorizon = Vector3.One,
    };

    /// <summary>A quad two metres wide in the plane z = 0, facing +Z.</summary>
    private static PbrMesh Quad(Rig rig, int material) => new([rig.Pbr.UploadPrimitive(
    [
        -1, -1, 0, 0, 0, 1, 0, 1, 1, 0, 0, 1,
        1, -1, 0, 0, 0, 1, 1, 1, 1, 0, 0, 1,
        1, 1, 0, 0, 0, 1, 1, 0, 1, 0, 0, 1,
        -1, 1, 0, 0, 0, 1, 0, 0, 1, 0, 0, 1,
    ], [0, 1, 2, 0, 2, 3], material)]);

    private static (float[] Vertices, uint[] Indices) Sphere(int rings = 48, int segments = 96)
    {
        var vertices = new List<float>();
        for (var r = 0; r <= rings; r++)
            for (var s = 0; s <= segments; s++)
            {
                var (sinTheta, cosTheta) = MathF.SinCos(MathF.PI * r / rings);
                var (sinPhi, cosPhi) = MathF.SinCos(MathF.Tau * s / segments);
                var n = new Vector3(sinTheta * cosPhi, cosTheta, sinTheta * sinPhi);
                vertices.AddRange([n.X, n.Y, n.Z, n.X, n.Y, n.Z, s / (float)segments, r / (float)rings, -sinPhi, 0, cosPhi, 1]);
            }
        var indices = new List<uint>();
        for (var r = 0; r < rings; r++)
            for (var s = 0; s < segments; s++)
            {
                var a = (uint)(r * (segments + 1) + s);
                var b = a + (uint)segments + 1;
                indices.AddRange([a, a + 1, b, a + 1, b + 1, b]);
            }
        return ([.. vertices], [.. indices]);
    }

    private static PbrMaterialDesc[] Models() =>
    [
        s_plain,
        s_plain with { MetallicFactor = 1f, RoughnessFactor = 0.3f },
        s_plain with { Ior = 1.1f },
        s_plain with { Ior = 2.4f, RoughnessFactor = 0.3f },
        s_plain with { Specular = new PbrSpecular { Factor = 0.4f } },
        s_plain with { Specular = new PbrSpecular { ColorFactor = new Vector3(6f, 2f, 0.1f) }, Ior = 1.8f, MetallicFactor = 0.3f },
        s_plain with { Clearcoat = new PbrClearcoat { Factor = 1f } },
        s_plain with { Clearcoat = new PbrClearcoat { Factor = 0.6f, RoughnessFactor = 0.4f }, EmissiveFactor = new Vector3(0.5f, 0.2f, 1f) },
        s_plain with
        {
            MetallicFactor = 1f, Clearcoat = new PbrClearcoat { Factor = 1f, RoughnessFactor = 0.15f }, Ior = 1.33f,
            Specular = new PbrSpecular { Factor = 0.8f, ColorFactor = new Vector3(0.2f, 0.9f, 1f) },
        },
        s_plain with { Sheen = new PbrSheen { ColorFactor = new Vector3(0.9f, 0.5f, 0.2f), RoughnessFactor = 0.4f } },
        s_plain with { Sheen = new PbrSheen { ColorFactor = Vector3.One } },
        s_plain with { MetallicFactor = 1f, RoughnessFactor = 0.3f, Anisotropy = new PbrAnisotropy { Strength = 0.7f } },
        s_plain with { RoughnessFactor = 0.4f, Anisotropy = new PbrAnisotropy { Strength = 1f, Rotation = 0.9f } },
        s_plain with { RoughnessFactor = 0.2f, Anisotropy = new PbrAnisotropy { Strength = 0.02f } },
        s_plain with { RoughnessFactor = 0.3f, Iridescence = new PbrIridescence { Factor = 1f } },
        s_plain with { MetallicFactor = 1f, RoughnessFactor = 0.3f, Iridescence = new PbrIridescence { Factor = 0.7f, Ior = 1.8f, ThicknessMaximum = 550f } },
        s_plain with
        {
            MetallicFactor = 0.5f, RoughnessFactor = 0.35f, Ior = 1.7f, Clearcoat = new PbrClearcoat { Factor = 0.8f, RoughnessFactor = 0.2f },
            Specular = new PbrSpecular { Factor = 0.9f, ColorFactor = new Vector3(1f, 0.7f, 0.4f) },
            Sheen = new PbrSheen { ColorFactor = new Vector3(0.1f, 0.3f, 0.6f), RoughnessFactor = 0.6f },
            Anisotropy = new PbrAnisotropy { Strength = 0.6f, Rotation = 2.2f },
            Iridescence = new PbrIridescence { Factor = 0.5f, ThicknessMaximum = 320f }, EmissiveFactor = new Vector3(0.1f, 0f, 0.2f),
        },
        s_plain with { DiffuseTransmission = new PbrDiffuseTransmission { Factor = 0.6f, ColorFactor = new Vector3(0.2f, 0.9f, 0.4f) } },
        s_plain with
        {
            MetallicFactor = 0.4f, RoughnessFactor = 0.3f, Ior = 1.7f, Clearcoat = new PbrClearcoat { Factor = 0.7f, RoughnessFactor = 0.2f },
            DiffuseTransmission = new PbrDiffuseTransmission { Factor = 1f, ColorFactor = new Vector3(0.9f, 0.6f, 0.3f) },
        },
        s_plain with
        {
            Sheen = new PbrSheen { ColorFactor = new Vector3(0.1f, 0.3f, 0.6f), RoughnessFactor = 0.6f },
            DiffuseTransmission = new PbrDiffuseTransmission { Factor = 0.3f },
        },
    ];

    /// <summary>The whole lighting of a flat surface at the frame's middle, one light or a uniform environment, against
    /// the same in C#: each model alone and together, over view and light angles.</summary>
    /// <remarks>Within 1%: the scene target holds 11 bits, and the environment BRDF is read from a 128-texel table. The
    /// normal scale is 0 because the default normal map's 128 of 255 leans the normal by 0.3 degrees.</remarks>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task a_lit_surface_is_the_formula_evaluated_in_csharp(bool stock)
    {
        var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        using (backend)
        {
            using var rig = new Rig(backend, stock ? null : Layered());
            var wrong = new List<string>();
            // Only the stock programs shade diffuse transmission (#605).
            foreach (var desc in Models().Where(model => stock || model.DiffuseTransmission is null).Select(static model => model with { NormalScale = 0f }))
            {
                var quad = new PbrInstance { Mesh = Quad(rig, rig.Material(desc)) };
                foreach (var viewDegrees in new[] { 0f, 40f, 70f })
                {
                    var (sin, cos) = MathF.SinCos(viewDegrees * MathF.PI / 180f);
                    var v = new Vector3(sin, 0f, cos);
                    foreach (var (toLight, size) in new[]
                    {
                        (new Vector3(-sin, 0.02f, cos), 0f), (new Vector3(0.3f, 0.8f, 0.6f), 0f), (new Vector3(-0.9f, -0.1f, 0.3f), 0f),
                        (new Vector3(0.2f, 0.4f, 0.8f), 12f), (new Vector3(0.3f, 0.2f, -0.8f), 0f),
                    })
                    {
                        var light = new PbrLight { Direction = Vector3.Normalize(toLight), Intensity = 1.5f, Specular = 0.7f, Size = size };
                        var scene = Dark(v * 3f);
                        scene.Lights.Add(light);
                        scene.Instances.Add(quad);
                        Compare(rig.Render(scene)[Middle], MaterialModels.Shade(desc, Vector3.UnitZ, Vector3.UnitX, v, light, 0f), $"light {toLight}");
                    }
                    var furnace = Furnace(v * 3f);
                    furnace.Instances.Add(quad);
                    Compare(rig.Render(furnace)[Middle], MaterialModels.Shade(desc, Vector3.UnitZ, Vector3.UnitX, v, null, 1f), "environment");

                    void Compare(Vector4 actual, Vector3 expected, string lit)
                    {
                        var error = Vector3.Abs(new Vector3(actual.X, actual.Y, actual.Z) - expected);
                        var allowed = Vector3.Max(expected * 0.01f, new Vector3(1e-3f));
                        if (!(error.X <= allowed.X && error.Y <= allowed.Y && error.Z <= allowed.Z))
                            wrong.Add($"{desc} at {viewDegrees} degrees, {lit}: {actual}, expected {expected}");
                    }
                }
            }
            await Assert.That(rig.Errors()).IsEmpty();
            await Assert.That(wrong).IsEmpty();
        }
    }

    /// <summary>In a white furnace no model returns more than the surface without it, plus what its own lobe may add by its
    /// specification: a coat its weight, which the layers under it lose; a dielectric's reflection its strength.</summary>
    /// <remarks>Not that a surface returns at most 1: the stock lighting adds a dielectric's reflection to its whole diffuse,
    /// so a white one returns more than it receives without any extension.</remarks>
    [Test]
    public async Task in_a_white_furnace_a_model_adds_no_more_than_its_own_lobe_may()
    {
        var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        using (backend)
        {
            using var rig = new Rig(backend, Layered());
            var (vertices, indices) = Sphere();
            var eye = new Vector3(0f, 0f, 3f);
            Vector4[] Render(PbrMaterialDesc desc)
            {
                var scene = Furnace(eye);
                scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([rig.Pbr.UploadPrimitive(vertices, indices, rig.Material(desc))]) });
                return rig.Render(scene);
            }

            const float slack = 0.005f; // the scene target's precision and the BRDF table's
            foreach (var roughness in new[] { 0.04f, 0.3f, 0.6f, 1f })
            {
                var metal = new PbrMaterialDesc { BaseColorFactor = Vector4.One, MetallicFactor = 1f, RoughnessFactor = roughness };
                var white = metal with { MetallicFactor = 0f };
                foreach (var under in new[] { metal, white })
                {
                    var bare = Render(under);
                    foreach (var coatRoughness in new[] { 0f, 0.5f, 1f })
                    {
                        var coated = Render(under with { Clearcoat = new PbrClearcoat { Factor = 1f, RoughnessFactor = coatRoughness } });
                        // The coat weighs at most w and returns at most 1: at most max(bare, 1) comes out.
                        await Assert.That(Enumerable.Range(0, bare.Length)
                            .Count(i => coated[i].Y > MathF.Max(bare[i].Y, 1f) + slack)).IsEqualTo(0);
                    }
                }
                // White metal, coated or not, returns what it receives and no more.
                await Assert.That(Render(metal with { Clearcoat = new PbrClearcoat { Factor = 1f } }).Max(static c => c.Y)).IsLessThanOrEqualTo(1f + slack);

                var matte = Render(white with { Specular = new PbrSpecular { Factor = 0f } });
                foreach (var (strength, ior) in new[] { (1f, 1.5f), (0.5f, 1.5f), (1f, 0f), (1f, 2.4f) })
                {
                    var glossy = Render(white with { Ior = ior, Specular = new PbrSpecular { Factor = strength, ColorFactor = new Vector3(4f) } });
                    await Assert.That(Enumerable.Range(0, matte.Length).Count(i => glossy[i].Y > matte[i].Y + strength + slack)).IsEqualTo(0);
                }

                foreach (var under in new[] { metal, white })
                {
                    var bare = Render(under);
                    int Brighter(PbrMaterialDesc desc, Func<int, float> most) => Render(desc)
                        .Where((c, i) => MathF.Max(c.X, MathF.Max(c.Y, c.Z)) > most(i) + slack).Count();
                    // A sheen adds what it takes from the layers under it: at most max(bare, 1) comes out.
                    foreach (var sheenRoughness in new[] { 0f, 0.3f, 1f })
                        await Assert.That(Brighter(under with { Sheen = new PbrSheen { ColorFactor = Vector3.One, RoughnessFactor = sheenRoughness } },
                            i => MathF.Max(bare[i].Y, 1f))).IsEqualTo(0);
                    // An anisotropic surface reflects uniform light as an isotropic one.
                    await Assert.That(Brighter(under with { Anisotropy = new PbrAnisotropy { Strength = 1f, Rotation = 0.5f } }, i => bare[i].Y)).IsEqualTo(0);
                    // A film reflects at most all of it, in place of the base's reflection.
                    var diffuse = under == metal ? null : matte;
                    foreach (var (ior, thickness) in new[] { (1.3f, 400f), (1.8f, 250f), (2.4f, 600f) })
                        await Assert.That(Brighter(under with { Iridescence = new PbrIridescence { Factor = 1f, Ior = ior, ThicknessMaximum = thickness } },
                            i => 1f + (diffuse?[i].Y ?? 0f))).IsEqualTo(0);
                }
            }
            await Assert.That(rig.Errors()).IsEmpty();
        }
    }

    /// <summary>A lit sphere before a sky, and a slab under it.</summary>
    private static PbrScene Studio(Rig rig, int material)
    {
        var (vertices, indices) = Sphere();
        var scene = Furnace(new Vector3(1.2f, 1f, 2.6f));
        scene.SkyHorizonColor = new Vector3(0.8f, 0.7f, 0.5f);
        scene.SkyGroundBottom = new Vector3(0.05f);
        scene.SkyGroundHorizon = new Vector3(0.2f);
        scene.Lights.Add(new PbrLight { Direction = Vector3.Normalize(new Vector3(0.4f, 1f, 0.6f)), Intensity = 1.5f });
        scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([rig.Pbr.UploadPrimitive(vertices, indices, material)]) });
        return scene;
    }

    /// <summary>How far apart two texels are, relative to the brighter where that is above 1: a highlight's step in the
    /// fp16 scene target grows with it.</summary>
    private static float Distance(Vector4 a, Vector4 b)
    {
        var d = Vector4.Abs(a - b);
        var brightest = Vector4.Max(Vector4.Abs(a), Vector4.Abs(b));
        return MathF.Max(MathF.Max(d.X, d.Y), d.Z) / MathF.Max(MathF.Max(MathF.Max(brightest.X, brightest.Y), brightest.Z), 1f);
    }

    private static int Differing(Vector4[] a, Vector4[] b, float tolerance)
    {
        var differing = 0;
        for (var i = 0; i < a.Length; i++)
            if (!(Distance(a[i], b[i]) <= tolerance)) differing++;
        return differing;
    }

    /// <summary>Two images of programs a compiler may round differently: within two steps of the 11-bit target.</summary>
    private static async Task AssertSame(Vector4[] expected, Vector4[] actual)
    {
        var worst = Enumerable.Range(0, expected.Length).MaxBy(i => Distance(expected[i], actual[i]));
        await Assert.That(Differing(expected, actual, 2e-3f)).IsEqualTo(0)
            .Because($"texel ({worst % (int)Size}, {worst / (int)Size}) is {actual[worst]}, expected {expected[worst]}");
    }

    /// <summary>How many texels of a frame an alpha-masked draw that cuts nothing out may shade otherwise than an opaque
    /// one on Metal, each within <see cref="MetalMaskedTolerance"/>.</summary>
    /// <remarks>On Metal the screen-space derivatives of a fragment function that holds a <c>discard</c>, even one that
    /// never runs, are not those of one that holds none: Apple GPUs are reported to shade the fragments of adjacent
    /// triangles in one quad unless the function can discard. The specular anti-aliasing's roughness follows the
    /// derivative, so the masked and the unmasked entries differ at a few texels on triangle edges, and nowhere with it
    /// off (#594). Measured through Dawn on the hosted runner's Apple Paravirtual device, on three spheres of 24 by 48
    /// segments: 12 to 14 of the 4,225 texels, the worst at a <see cref="Distance"/> of 3.4e-3. The bounds leave room
    /// for the Apple GPUs that were not measured.</remarks>
    private const int MetalMaskedTexels = 40;

    private const float MetalMaskedTolerance = 1e-2f;

    private static bool IsMetal(IReadbackRenderer backend) => backend switch
    {
        WebGpuRenderer webGpu => webGpu.NativeDevice.GetAdapterInfo(out var adapter) == WebGpuSharp.Status.Success
            && adapter.BackendType == WebGpuSharp.BackendType.Metal,
        // Through MoltenVK, which draws with Metal: not measured, and allowed what Dawn on Metal is.
        VulkanRenderer => OperatingSystem.IsMacOS(),
        _ => false,
    };

    /// <summary>The stock program shades an alpha-masked material that cuts nothing out as it shades an opaque one, but
    /// on Metal for the texels where the specular anti-aliasing's derivative differs (<see cref="MetalMaskedTexels"/>).</summary>
    [Test]
    public async Task a_masked_material_that_cuts_nothing_out_is_shaded_as_an_opaque_one()
    {
        var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        using (backend)
        {
            Vector4[] Render(PbrAlphaMode mode, bool specularAa)
            {
                using var rig = new Rig(backend, null);
                if (!specularAa) rig.Pbr.Pipeline.Find<SceneFeature>()!.SetSpecularAa(0f, 0f);
                var material = rig.Material(s_plain with { AlphaMode = mode });
                var (vertices, indices) = Sphere(24, 48);
                var mesh = new PbrMesh([rig.Pbr.UploadPrimitive(vertices, indices, material)]);
                var scene = Studio(rig, material);
                scene.Instances.Clear();
                for (var i = 0; i < 3; i++)
                    scene.Instances.Add(new PbrInstance
                    {
                        Mesh = mesh, JointOffset = -1,
                        Model = Matrix4x4.CreateScale(0.4f) * Matrix4x4.CreateTranslation(i * 0.7f - 0.7f, 0f, 0f),
                    });
                scene.Instancing.Enabled = false;
                return rig.Render(scene);
            }

            var opaque = Render(PbrAlphaMode.Opaque, specularAa: true);
            var masked = Render(PbrAlphaMode.Mask, specularAa: true);
            var opaqueUnwidened = Render(PbrAlphaMode.Opaque, specularAa: false);
            var maskedUnwidened = Render(PbrAlphaMode.Mask, specularAa: false);
            await Assert.That(Differing(opaque, opaqueUnwidened, 0f)).IsGreaterThan(0);
            await AssertSame(opaqueUnwidened, maskedUnwidened).ConfigureAwait(false);
            if (IsMetal(backend))
            {
                // Measured through Dawn alone.
                if (backend is WebGpuRenderer) await Assert.That(Differing(opaqueUnwidened, maskedUnwidened, 0f)).IsEqualTo(0);
                await Assert.That(Differing(opaque, masked, 0f)).IsLessThanOrEqualTo(MetalMaskedTexels);
                await Assert.That(Differing(opaque, masked, MetalMaskedTolerance)).IsEqualTo(0);
            }
            else
            {
                await AssertSame(opaque, masked).ConfigureAwait(false);
            }
        }
    }

    [Test]
    public async Task a_material_that_uses_no_extension_draws_through_a_layered_program_what_the_stock_one_draws()
    {
        var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        using (backend)
        {
            using var stock = new Rig(backend, null);
            var expected = stock.Render(Studio(stock, stock.Material(s_plain)));
            using var layered = new Rig(backend, Layered());
            var actual = layered.Render(Studio(layered, layered.Material(s_plain)));
            await Assert.That(expected.Any(static c => c.Y > 0.1f)).IsTrue();
            await AssertSame(expected, actual).ConfigureAwait(false);
        }
    }

    [Test]
    [Arguments("specular")]
    [Arguments("specularColor")]
    [Arguments("ior")]
    [Arguments("clearcoat")]
    [Arguments("clearcoatRoughness")]
    [Arguments("clearcoatNormal")]
    [Arguments("sheenColor")]
    [Arguments("sheenRoughness")]
    [Arguments("anisotropy")]
    [Arguments("anisotropyDirection")]
    [Arguments("iridescence")]
    [Arguments("iridescenceIor")]
    [Arguments("iridescenceThickness")]
    public async Task a_materials_factor_and_a_surfaces_field_change_the_image_alike(string field)
    {
        var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        using (backend)
        {
            // What the field starts from: a field that shapes a layer needs the layer.
            var before = field switch
            {
                "clearcoatRoughness" or "clearcoatNormal" => s_plain with { Clearcoat = new PbrClearcoat { Factor = 1f, RoughnessFactor = 0.1f } },
                "sheenRoughness" => s_plain with { Sheen = new PbrSheen { ColorFactor = Vector3.One, RoughnessFactor = 0.3f } },
                "anisotropy" => s_plain with { MetallicFactor = 1f },
                "anisotropyDirection" => s_plain with { MetallicFactor = 1f, Anisotropy = new PbrAnisotropy { Strength = 0.8f } },
                "iridescenceIor" or "iridescenceThickness" => s_plain with { Iridescence = new PbrIridescence { Factor = 1f } },
                _ => s_plain,
            };
            var after = field switch
            {
                "specular" => before with { Specular = new PbrSpecular { Factor = 0.2f } },
                "specularColor" => before with { Specular = new PbrSpecular { ColorFactor = new Vector3(5f, 1f, 0.2f) } },
                "ior" => before with { Ior = 2f },
                "clearcoat" => before with { Clearcoat = new PbrClearcoat { Factor = 1f } },
                "clearcoatRoughness" => before with { Clearcoat = new PbrClearcoat { Factor = 1f, RoughnessFactor = 0.6f } },
                "sheenColor" => before with { Sheen = new PbrSheen { ColorFactor = new Vector3(0.2f, 0.4f, 0.9f), RoughnessFactor = 0.4f } },
                "sheenRoughness" => before with { Sheen = before.Sheen! with { RoughnessFactor = 0.9f } },
                "anisotropy" => before with { Anisotropy = new PbrAnisotropy { Strength = 0.8f } },
                "anisotropyDirection" => before with { Anisotropy = before.Anisotropy! with { Rotation = 1.3f } },
                "iridescence" => before with { Iridescence = new PbrIridescence { Factor = 1f } },
                "iridescenceIor" => before with { Iridescence = before.Iridescence! with { Ior = 1.9f } },
                "iridescenceThickness" => before with { Iridescence = before.Iridescence! with { ThicknessMaximum = 250f } },
                _ => null,
            };
            LayerFieldsSurfaceParameters Fields(PbrMaterialDesc desc, float tilt = 0f) => new()
            {
                ClearcoatTilt = tilt,
                Specular = desc.Specular?.Factor ?? 1f,
                SpecularColor = desc.Specular?.ColorFactor ?? Vector3.One,
                Ior = desc.Ior ?? 1.5f,
                Clearcoat = desc.Clearcoat?.Factor ?? 0f,
                ClearcoatRoughness = desc.Clearcoat?.RoughnessFactor ?? 0f,
                SheenColor = desc.Sheen?.ColorFactor ?? Vector3.Zero,
                SheenRoughness = desc.Sheen?.RoughnessFactor ?? 0f,
                Anisotropy = desc.Anisotropy?.Strength ?? 0f,
                AnisotropyRotation = desc.Anisotropy?.Rotation ?? 0f,
                Iridescence = desc.Iridescence?.Factor ?? 0f,
                IridescenceIor = desc.Iridescence?.Ior ?? 1.3f,
                IridescenceThickness = desc.Iridescence?.ThicknessMaximum ?? 400f,
            };
            // The surface sets the extensions' fields alone.
            var bare = s_plain with { MetallicFactor = before.MetallicFactor };

            // A coat is widened against aliasing only on a material with the extension: without it, the two are one image.
            using var surface = new Rig(backend, LayerFieldsSurfaceParameters.LoadSurfaceShader());
            surface.Pbr.Pipeline.Find<SceneFeature>()!.SetSpecularAa(0f, 0f);
            var without = surface.Render(Studio(surface, surface.Material(bare, Fields(before))));
            Vector4[] RenderFields(PbrAlphaMode mode) => surface.Render(Studio(surface, surface.Material(
                bare with { AlphaMode = mode }, Fields(after ?? before, after is null ? 0.4f : 0f))));
            var with = RenderFields(PbrAlphaMode.Opaque);
            await Assert.That(Differing(without, with, 5e-3f)).IsGreaterThan(50);
            // An alpha-masked material draws through an entry of its own.
            await AssertSame(with, RenderFields(PbrAlphaMode.Mask)).ConfigureAwait(false);
            if (after is null) return;

            using var material = new Rig(backend, Layered());
            material.Pbr.Pipeline.Find<SceneFeature>()!.SetSpecularAa(0f, 0f);
            var factors = material.Render(Studio(material, material.Material(after)));
            await AssertSame(factors, with).ConfigureAwait(false);
        }
    }

    public enum DrawPath
    {
        Instanced,
        GpuDriven,
        Skinned,
        Masked,
    }

    /// <param name="stockProgram">Whether the material draws through the stock program's variant, or a surface shader.</param>
    /// <param name="textured">Whether it has every extension's texture, and draws through the extended variant.</param>
    /// <param name="coatedOnly">Whether it leaves out what the coated variant does, and so draws through that one.</param>
    [Test]
    [Arguments(DrawPath.Instanced, true)]
    [Arguments(DrawPath.GpuDriven, true)]
    [Arguments(DrawPath.Skinned, true)]
    [Arguments(DrawPath.Masked, true)]
    [Arguments(DrawPath.Instanced, false)]
    [Arguments(DrawPath.GpuDriven, false)]
    [Arguments(DrawPath.Skinned, false)]
    [Arguments(DrawPath.Masked, false)]
    [Arguments(DrawPath.Instanced, true, true)]
    [Arguments(DrawPath.GpuDriven, true, true)]
    [Arguments(DrawPath.Skinned, true, true)]
    [Arguments(DrawPath.Masked, true, true)]
    [Arguments(DrawPath.Instanced, false, true)]
    [Arguments(DrawPath.GpuDriven, false, true)]
    [Arguments(DrawPath.Skinned, false, true)]
    [Arguments(DrawPath.Masked, false, true)]
    [Arguments(DrawPath.Instanced, true, false, true)]
    [Arguments(DrawPath.GpuDriven, true, false, true)]
    [Arguments(DrawPath.Skinned, true, false, true)]
    [Arguments(DrawPath.Masked, true, false, true)]
    [Arguments(DrawPath.Instanced, true, true, true)]
    [Arguments(DrawPath.GpuDriven, true, true, true)]
    [Arguments(DrawPath.Skinned, true, true, true)]
    [Arguments(DrawPath.Masked, true, true, true)]
    public async Task every_path_draws_what_a_plain_draw_does(DrawPath path, bool stockProgram, bool textured = false, bool coatedOnly = false)
    {
        var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        using (backend)
        {
            var desc = s_plain with
            {
                Ior = 1.8f, Clearcoat = new PbrClearcoat { Factor = 1f, RoughnessFactor = 0.2f },
                Sheen = new PbrSheen { ColorFactor = new Vector3(0.3f, 0.1f, 0.5f), RoughnessFactor = 0.5f },
                Anisotropy = new PbrAnisotropy { Strength = 0.7f, Rotation = 0.6f }, Iridescence = new PbrIridescence { Factor = 0.6f },
            };
            if (coatedOnly) desc = desc with { Sheen = null, Anisotropy = null, Iridescence = null };
            // A transmissive material is not drawn GPU-driven.
            if (textured && path != DrawPath.GpuDriven) desc = desc with { TransmissionFactor = 0.5f };
            if (textured && SkipWithoutExtended(backend)) return;
            Vector4[] Draw(DrawPath? path, PbrMaterialDesc desc, out PbrPathReport report, bool stock = false)
            {
                using var rig = new Rig(backend, stock ? null : Layered());
                var textures = textured && desc.Clearcoat is not null ? ExtensionTextures(Enumerable.Range(0, ExtensionSlots)) : default;
                if (path == DrawPath.Masked) desc = desc with { AlphaMode = PbrAlphaMode.Mask };
                var material = rig.Material(desc, textures: textures);
                if (textures.Clearcoat is not null && !rig.Pbr.Materials.IsExtended(material)) throw new InvalidOperationException("Not drawn extended.");
                var (vertices, indices) = Sphere(24, 48);
                var joints = new float[vertices.Length / 12 * 8];
                for (var i = 0; i < joints.Length; i += 8) joints[i + 4] = 1f;
                var mesh = new PbrMesh([path == DrawPath.Skinned
                    ? rig.Pbr.UploadSkinnedPrimitive(vertices, joints, indices, material)
                    : rig.Pbr.UploadPrimitive(vertices, indices, material)]);
                if (path == DrawPath.Skinned) rig.Pbr.SetJointPalette(0, [Matrix4x4.Identity]);
                var scene = Studio(rig, material);
                scene.Instances.Clear();
                for (var i = 0; i < 3; i++)
                    scene.Instances.Add(new PbrInstance
                    {
                        Mesh = mesh, JointOffset = path == DrawPath.Skinned ? 0 : -1,
                        Model = Matrix4x4.CreateScale(0.4f) * Matrix4x4.CreateTranslation(i * 0.7f - 0.7f, 0f, 0f),
                    });
                scene.Instancing.Enabled = path is DrawPath.Instanced or DrawPath.GpuDriven;
                scene.Visibility.GpuDriven = path == DrawPath.GpuDriven;
                var image = rig.Render(scene, 2);
                report = rig.Pbr.LastPathReport;
                return image;
            }

            var plain = Draw(null, desc, out _);
            var drawn = Draw(path, desc, out var report, stockProgram);
            if (path == DrawPath.GpuDriven) await Assert.That(report.Content(PbrPathReason.None).Instances).IsEqualTo(3);
            await Assert.That(Differing(plain, Draw(null, s_plain, out _), 5e-3f)).IsGreaterThan(100);
            if (path == DrawPath.Masked && IsMetal(backend))
            {
                // The layered program answers for the texels where the stock one's two entries agree (MetalMaskedTexels).
                var stock = Draw(null, s_plain, out _, stock: true);
                var stockMasked = Draw(path, s_plain, out _, stock: true);
                for (var i = 0; i < plain.Length; i++)
                    if (stock[i] != stockMasked[i]) drawn[i] = plain[i];
                await Assert.That(Differing(stock, stockMasked, 0f)).IsLessThanOrEqualTo(MetalMaskedTexels);
                await Assert.That(Differing(stock, stockMasked, MetalMaskedTolerance)).IsEqualTo(0);
            }
            await AssertSame(plain, drawn).ConfigureAwait(false);
        }
    }

    /// <summary>A strength fading to 0 ends in the isotropic highlight, without a step; and a mesh whose tangents are zero, as
    /// the glTF reader leaves an anisotropic one without any, has that highlight at any strength.</summary>
    [Test]
    public async Task no_strength_and_no_tangents_both_draw_the_isotropic_highlight()
    {
        var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        using (backend)
        {
            using var rig = new Rig(backend, null);
            var smooth = s_plain with { MetallicFactor = 1f, RoughnessFactor = 0.2f };
            var (vertices, indices) = Sphere();
            var untangented = (float[])vertices.Clone();
            for (var i = 0; i < untangented.Length; i += 12) untangented.AsSpan(i + 8, 3).Clear();
            Vector4[] Render(float? strength, float[] mesh)
            {
                var scene = Studio(rig, rig.Material(smooth with { Anisotropy = strength is { } s ? new PbrAnisotropy { Strength = s } : null }));
                var material = scene.Instances[0].Mesh.Primitives[0].MaterialId;
                scene.Instances.Clear();
                scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([rig.Pbr.UploadPrimitive(mesh, indices, material)]) });
                return rig.Render(scene);
            }

            var isotropic = Render(null, vertices);
            await Assert.That(Differing(isotropic, Render(1e-5f, vertices), 0.02f)).IsEqualTo(0);
            await Assert.That(Differing(isotropic, Render(0.8f, vertices), 0.02f)).IsGreaterThan(50);
            // Against the same mesh, since without a tangent the default normal map no longer leans the normal.
            await AssertSame(Render(null, untangented), Render(0.8f, untangented)).ConfigureAwait(false);
        }
    }

    /// <summary>An anisotropic mirror reflects the sky about a normal bent toward the view across its rough direction: seen from
    /// the side it is rough along, it reflects where an isotropic one does; from across it, elsewhere.</summary>
    [Test]
    public async Task an_anisotropic_surface_reflects_the_sky_about_its_bent_normal()
    {
        var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        using (backend)
        {
            using var rig = new Rig(backend, null);
            var metal = new PbrMaterialDesc { BaseColorFactor = Vector4.One, MetallicFactor = 1f, RoughnessFactor = 0.2f, NormalScale = 0f };
            // The quad faces +Z, seen from above it, under a bright sky and over a dark ground.
            float Render(PbrAnisotropy? anisotropy)
            {
                var scene = Dark(new Vector3(0f, 2f, 2f));
                scene.HasSkyBackground = scene.SkyReflections = true;
                scene.SkyTopColor = scene.SkyHorizonColor = Vector3.One;
                scene.SkyGroundHorizon = scene.SkyGroundBottom = Vector3.Zero;
                scene.Instances.Add(new PbrInstance { Mesh = Quad(rig, rig.Material(metal with { Anisotropy = anisotropy })) });
                return rig.Render(scene)[Middle].Y;
            }

            var isotropic = Render(null);
            var along = Render(new PbrAnisotropy { Strength = 1f, Rotation = MathF.PI / 2f });
            var across = Render(new PbrAnisotropy { Strength = 1f });
            // The view leans along +Y, so an isotropic surface reflects the ground. Rough along Y, its normal bends toward the
            // view and the reflection comes back up. Rough along X, the view has no lean that way to bend by.
            await Assert.That(isotropic).IsLessThan(0.1f);
            await Assert.That(across).IsLessThan(0.1f);
            await Assert.That(along).IsGreaterThan(0.9f);
            await Assert.That(rig.Errors()).IsEmpty();
        }
    }

    /// <summary>The coat's normal is its own: a light behind the surface's normal lights a coat that leans toward it.</summary>
    [Test]
    public async Task a_light_the_base_faces_away_from_still_lights_a_coat_that_leans_toward_it()
    {
        var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        using (backend)
        {
            using var rig = new Rig(backend, LayerFieldsSurfaceParameters.LoadSurfaceShader());
            float Render(float tilt)
            {
                var fields = new LayerFieldsSurfaceParameters
                {
                    Specular = 1f, SpecularColor = Vector3.One, Ior = 1.5f, Clearcoat = 1f, ClearcoatRoughness = 0.8f, ClearcoatTilt = tilt,
                };
                var scene = Dark(new Vector3(0f, 0f, 3f));
                scene.Lights.Add(new PbrLight { Direction = Vector3.Normalize(new Vector3(0f, 1f, -0.05f)), Intensity = 4f });
                scene.Instances.Add(new PbrInstance { Mesh = Quad(rig, rig.Material(s_plain, fields)) });
                return rig.Render(scene)[Middle].Y;
            }

            await Assert.That(Render(0f)).IsEqualTo(0f);
            await Assert.That(Render(0.5f)).IsGreaterThan(0.001f);
        }
    }

    /// <summary>A coat over a black surface that reflects nothing of its own shows the coat alone. The screen-space reflection
    /// reaches it by its own roughness, whatever the base's, and the probes light it where they light the base.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task a_coat_reflects_the_screen_and_the_probes(bool screenSpace)
    {
        var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        using (backend)
        {
            Vector4[] Render(bool on, float coat)
            {
                using var rig = new Rig(backend, Layered());
                var black = new PbrMaterialDesc
                {
                    BaseColorFactor = new Vector4(0f, 0f, 0f, 1f), RoughnessFactor = 1f, Specular = new PbrSpecular { Factor = 0f },
                    Clearcoat = new PbrClearcoat { Factor = coat },
                };
                var (vertices, indices) = Procedural.UnitCube();
                var scene = Dark(new Vector3(0f, 1.2f, 3f));
                scene.Instances.Add(new PbrInstance
                {
                    Mesh = new PbrMesh([rig.Pbr.UploadPrimitive(vertices, indices, rig.Material(black))]),
                    Model = Matrix4x4.CreateScale(6f, 0.1f, 6f) * Matrix4x4.CreateTranslation(0f, -0.55f, 0f),
                });
                // A wall for the floor to reflect: glowing on screen, and lit by a lamp for the probes.
                var wall = black with
                {
                    BaseColorFactor = Vector4.One, Clearcoat = null, EmissiveFactor = screenSpace ? new Vector3(2f, 1f, 0.5f) : Vector3.Zero,
                };
                scene.Instances.Add(new PbrInstance
                {
                    Mesh = new PbrMesh([rig.Pbr.UploadPrimitive(vertices, indices, rig.Material(wall))]),
                    Model = Matrix4x4.CreateScale(5f, 2f, 0.2f) * Matrix4x4.CreateTranslation(0f, 0.5f, -1.5f),
                });
                if (screenSpace)
                {
                    scene.Ssr.Enabled = on;
                }
                else
                {
                    scene.Lights.Add(new PbrLight { Direction = Vector3.Normalize(new Vector3(0f, 0.3f, 1f)), Intensity = 3f, Specular = 0f });
                    rig.Pbr.Pipeline.Find<ProbeGiFeature>()!.Settings = new PbrGi { Enabled = on };
                    rig.Pbr.BuildTraceGeometry();
                }
                return rig.Render(scene, screenSpace ? 3 : 12);
            }

            // The floor below the wall's foot: the lower part of the frame.
            static float Floor(Vector4[] image) => image[(int)(Size * Size * 3 / 4)..].Average(static c => c.Y);
            var reflected = Floor(Render(true, 1f));
            await Assert.That(reflected).IsGreaterThan(0.002f);
            await Assert.That(Floor(Render(false, 1f))).IsLessThan(reflected / 20f);
            await Assert.That(Floor(Render(true, 0f))).IsLessThan(reflected / 20f);
        }
    }

    private static PbrMaterialVariant VariantOf(PbrRenderer pbr, PbrMaterialDesc desc, int programId = 0) =>
        pbr.Materials.VariantOf(pbr.Materials.AddMaterial(in desc, default, programId));

    [Test]
    [Arguments(48u)]
    [Arguments(16u)]
    public async Task each_extension_asks_for_a_variant_that_shades_it_which_every_device_offers(uint limit)
    {
        var backend = new ResourceTrackingRenderer { MaxSampledTexturesPerShaderStage = limit };
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        await Assert.That(VariantOf(pbr, s_plain)).IsEqualTo(PbrMaterialVariant.Base);
        PbrMaterialDesc[] uses =
        [
            s_plain with { Clearcoat = new PbrClearcoat() }, s_plain with { Specular = new PbrSpecular() }, s_plain with { Ior = 1.5f },
            s_plain with { Sheen = new PbrSheen() }, s_plain with { Anisotropy = new PbrAnisotropy() }, s_plain with { Iridescence = new PbrIridescence() },
        ];
        foreach (var desc in uses[..3]) await Assert.That(VariantOf(pbr, desc)).IsEqualTo(PbrMaterialVariant.Coated);
        // Any other extension needs the lobes the coated variant leaves out, a coat beside it or not.
        foreach (var desc in uses[3..])
        {
            await Assert.That(VariantOf(pbr, desc)).IsEqualTo(PbrMaterialVariant.Layered);
            await Assert.That(VariantOf(pbr, desc with { Clearcoat = new PbrClearcoat(), Ior = 1.5f })).IsEqualTo(PbrMaterialVariant.Layered);
        }
        // Where the device binds the extended textures an extended variant with the same shading draws both, and the one without
        // them elsewhere.
        await Assert.That(VariantOf(pbr, s_plain with { Triplanar = new PbrTriplanar() }))
            .IsEqualTo(limit == 48 ? PbrMaterialVariant.ExtendedPlain : PbrMaterialVariant.Base);
        await Assert.That(VariantOf(pbr, uses[0] with { Triplanar = new PbrTriplanar() }))
            .IsEqualTo(limit == 48 ? PbrMaterialVariant.ExtendedCoated : PbrMaterialVariant.Coated);
        await Assert.That(VariantOf(pbr, uses[3] with { Triplanar = new PbrTriplanar() }))
            .IsEqualTo(limit == 48 ? PbrMaterialVariant.Extended : PbrMaterialVariant.Layered);
        // A surface may set a sheen on any material, so its variant has every lobe.
        var surface = pbr.RegisterSurfaceShader(PbrSurfaceShader.Load(typeof(LayeredMaterialTests).Assembly, "Shaders.plainSurface"));
        await Assert.That(VariantOf(pbr, uses[0], surface)).IsEqualTo(PbrMaterialVariant.Layered);
        await Assert.That(VariantOf(pbr, s_plain with { Triplanar = new PbrTriplanar() }, surface))
            .IsEqualTo(limit == 48 ? PbrMaterialVariant.Extended : PbrMaterialVariant.Base);
        // A whole program shades with the factors itself, or does not.
        var whole = pbr.RegisterMaterialProgram(ShaderProgramLoader.Load(typeof(LayeredMaterialTests).Assembly, "Shaders.surfaceFixture"));
        await Assert.That(VariantOf(pbr, uses[0], whole)).IsEqualTo(PbrMaterialVariant.Base);
    }

    [Test]
    public async Task a_renderer_builds_no_layered_pipeline_until_a_material_with_an_extension_draws()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        string[] Layered() => [.. backend.Pipelines.Values.Select(static program => program.Name ?? "")
            .Where(static name => name.Contains("Layered", StringComparison.Ordinal) || name.Contains("Coated", StringComparison.Ordinal))];
        var (vertices, indices) = Procedural.UnitCube();
        var scene = Dark(new Vector3(0f, 1f, 3f));
        scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, pbr.Materials.AddMaterial(s_plain))]) });
        pbr.RenderFrame(scene);
        var coated = pbr.Materials.AddMaterial(s_plain with { Clearcoat = new PbrClearcoat { Factor = 1f } });
        pbr.RenderFrame(scene);
        await Assert.That(Layered()).IsEmpty();
        scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, coated)]) });
        pbr.RenderFrame(scene);
        await Assert.That(Layered()).IsEquivalentTo(["Shaders.pbrCoated"]);
        var cloth = pbr.Materials.AddMaterial(s_plain with { Sheen = new PbrSheen { ColorFactor = Vector3.One } });
        scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, cloth)]) });
        pbr.RenderFrame(scene);
        await Assert.That(Layered()).IsEquivalentTo(["Shaders.pbrCoated", "Shaders.pbrLayered"]);
    }

    /// <summary>The layered variant of a surface that names no field, and the extended one of the stock program, draw a coated
    /// material as the stock coated variant does, which leaves the other lobes out.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task the_other_programs_variants_shade_as_the_stock_coated_one_does(bool extended)
    {
        var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        using (backend)
        {
            var coated = s_plain with { Ior = 1.8f, Clearcoat = new PbrClearcoat { Factor = 1f, RoughnessFactor = 0.2f } };
            using var stock = new Rig(backend, null);
            var coatedMaterial = stock.Material(coated);
            await Assert.That(stock.Pbr.Materials.VariantOf(coatedMaterial)).IsEqualTo(PbrMaterialVariant.Coated);
            var expected = stock.Render(Studio(stock, coatedMaterial));
            using var other = new Rig(backend, extended ? null : PbrSurfaceShader.Load(typeof(LayeredMaterialTests).Assembly, "Shaders.plainSurface"));
            if (extended && !other.Pbr.SupportsExtendedMaterials())
            {
                Skip.Test("The device binds too few textures for the extended variant.");
                return;
            }
            var material = other.Material(extended ? coated with { Detail = new PbrDetail() } : coated);
            await Assert.That(other.Pbr.Materials.VariantOf(material)).IsEqualTo(extended ? PbrMaterialVariant.ExtendedCoated : PbrMaterialVariant.Layered);
            await AssertSame(expected, other.Render(Studio(other, material))).ConfigureAwait(false);
            await Assert.That(other.Errors()).IsEmpty();
        }
    }

    /// <summary>The build compiles a surface that names an extension's field with the extensions' shading, and no other: the
    /// base programs, whose materials would pay for it, are free of it.</summary>
    [Test]
    public async Task only_a_surface_that_names_an_extensions_field_compiles_with_their_shading()
    {
        static string Wgsl(System.Reflection.Assembly assembly, string name)
        {
            using var stream = assembly.GetManifestResourceStream($"Shaders.{name}.wgsl")!;
            return new StreamReader(stream).ReadToEnd();
        }
        var tests = typeof(LayeredMaterialTests).Assembly;
        foreach (var name in new[] { "layeredSurface", "layerFieldsSurface" })
            await Assert.That(Wgsl(tests, name)).Contains("clearcoatWeight");
        foreach (var name in new[] { "plainSurface", "waveSurface", "waterFixture" })
            await Assert.That(Wgsl(tests, name)).DoesNotContain("clearcoatWeight");
        var engine = typeof(PbrRenderer).Assembly;
        foreach (var name in new[] { "pbr", "pbrInstanced" })
            await Assert.That(Wgsl(engine, name)).DoesNotContain("clearcoatWeight");
        // Nor does an extended one for a material with no extension (#609).
        foreach (var name in new[] { "pbrExtendedPlain", "pbrInstancedExtendedPlain" })
            await Assert.That(Wgsl(engine, name)).DoesNotContain("clearcoatWeight");
        // A coated material would pay for the other lobes' mere presence (#601).
        foreach (var name in new[] { "pbrCoated", "pbrInstancedCoated", "pbrExtendedCoated", "pbrInstancedExtendedCoated" })
        {
            await Assert.That(Wgsl(engine, name)).Contains("clearcoatWeight");
            foreach (var lobe in new[] { "sheenLobe", "ggxAnisotropicLobe", "iridescentSensitivity" })
            {
                await Assert.That(Wgsl(engine, name)).DoesNotContain(lobe);
                await Assert.That(Wgsl(engine, name.Replace("Coated", name.Contains("Extended", StringComparison.Ordinal) ? "" : "Layered", StringComparison.Ordinal))).Contains(lobe);
            }
        }
    }
}
