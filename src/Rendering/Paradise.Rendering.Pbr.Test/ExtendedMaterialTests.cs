using System.Numerics;
using Microsoft.Extensions.Logging;
using Paradise.Features;
using Paradise.Rendering.Pbr.Test.Baseline;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>Materials with extension textures or feature data (#578): the extended program variants that bind them, on every
/// path of the main pass, and what they draw on a device at WebGPU's default sampled-texture limit.</summary>
[NotInParallel]
public class ExtendedMaterialTests
{
    private const int Slots = PbrMaterialTextures.ExtendedSlotCount;
    private const int Rows = Slots + 2; // the slots, then the two rows of fields
    private const uint Width = 160;
    private const uint Height = 192;
    private const uint CapableLimit = 48;

    private static IReadbackRenderer? Backend(uint width = Width, uint height = Height, uint? limit = null, ILogger? log = null)
    {
        try
        {
            return limit is { } held
                ? TestBackend.CreateHeadlessWithTextureLimit(held, width, height, log)
                : TestBackend.CreateHeadless(width, height, log);
        }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No GPU adapter: {error.Message}");
            return null;
        }
    }

    /// <summary>A backend whose device allows the extended programs; null, with the test skipped, where none does.</summary>
    private static IReadbackRenderer? CapableBackend(uint width = Width, uint height = Height)
    {
        var backend = Backend(width, height);
        if (backend is null) return null;
        var needed = ShaderPrograms.SampledTexturesPerStage(ShaderPrograms.Load("Shaders.pbrExtended"));
        if (backend.MaxSampledTexturesPerShaderStage >= needed) return backend;
        var allowed = backend.MaxSampledTexturesPerShaderStage;
        backend.Dispose();
        Skip.Test($"The device allows {allowed} sampled textures a stage; the extended programs bind {needed}.");
        return null;
    }

    /// <summary>What this machine's device grants, printed, and written where CI prints it (<c>run-tests.sh</c>), for the runs
    /// whose hardware a developer does not have (#578).</summary>
    [Test]
    public async Task the_device_grants_at_least_the_default_sampled_textures_and_an_option_holds_it_there()
    {
        using var backend = Backend(16, 16);
        if (backend is null) return;
        var granted = backend.MaxSampledTexturesPerShaderStage;
        var report = $"MaxSampledTexturesPerShaderStage: {granted} on {TestBackend.Describe(backend)}";
        Console.WriteLine(report);
        if (Environment.GetEnvironmentVariable("PARADISE_GPU_REPORT") is { Length: > 0 } file)
            File.AppendAllText(file, report + "\n");
        await Assert.That(granted).IsGreaterThanOrEqualTo(16u);
        if (backend is WebGpuRenderer webGpu)
        {
            // Only that limit is raised: the others stay what every WebGPU device grants.
            webGpu.NativeDevice.GetLimits(out Paradise.WebGPU.Limits limits);
            await Assert.That(limits.MaxSampledTexturesPerShaderStage).IsEqualTo(granted);
            await Assert.That(limits.MaxStorageBuffersPerShaderStage).IsEqualTo(8u);
            await Assert.That(limits.MaxBindGroups).IsEqualTo(4u);
            await Assert.That(limits.MaxUniformBufferBindingSize).IsEqualTo(65536ul);
        }

        using var held = Backend(16, 16, limit: 16);
        await Assert.That(held!.MaxSampledTexturesPerShaderStage).IsEqualTo(16u);
        using var below = Backend(16, 16, limit: 1);
        await Assert.That(below!.MaxSampledTexturesPerShaderStage).IsEqualTo(16u);
        using var above = Backend(16, 16, limit: uint.MaxValue);
        await Assert.That(above!.MaxSampledTexturesPerShaderStage).IsEqualTo(granted);
    }

    /// <summary>Texel <paramref name="texel"/> of the four of slot <paramref name="slot"/>'s texture: no two alike.</summary>
    private static byte[] Texel(int slot, int texel) =>
        [(byte)(20 + slot * 20), (byte)(30 + texel * 60), (byte)(220 - slot * 15), (byte)(255 - slot * 9 - texel * 40)];

    private static Vector4 TexelValue(int slot, int texel)
    {
        var bytes = Texel(slot, texel);
        return new Vector4(bytes[0], bytes[1], bytes[2], bytes[3]) / 255f;
    }

    private static CompressedTextureData Texture(int slot)
    {
        byte[] data = [.. Enumerable.Range(0, 4).SelectMany(texel => Texel(slot, texel))];
        return new CompressedTextureData(data, 4, 1, TextureFormat.Rgba8Unorm, 1, 1, 4,
            [new CompressedTextureMipLevel(4, 1, 0, data.Length, data.Length, 1, 4, 1)]);
    }

    private static PbrMaterialTextures EveryTexture() => new()
    {
        Clearcoat = Texture(0),
        ClearcoatNormal = Texture(1),
        Sheen = Texture(2),
        Anisotropy = Texture(3),
        Specular = Texture(4),
        Iridescence = Texture(5),
        Transmission = Texture(6),
        DetailColor = Texture(7),
        DetailNormal = Texture(8),
        Height = Texture(9),
    };

    /// <summary>The material whose card reads binding <paramref name="probed"/> while the transform of slot
    /// <paramref name="moved"/> alone steps one texel on; every expected value is distinct.</summary>
    private static PbrMaterialDesc Probe(int probed, int moved)
    {
        PbrUvTransform Of(int slot) => slot == moved ? PbrUvTransform.Identity with { Offset = new Vector2(0.25f, 0f) } : PbrUvTransform.Identity;
        // The two detail textures share one transform, slot 7's: column 8 moves nothing.
        var steps = (probed == 8 ? 7 : probed) == moved;
        return new PbrMaterialDesc
        {
            Name = $"probe {probed} moved {moved}",
            ProcNoiseScale = probed,
            BaseColorFactor = probed switch
            {
                < Slots => TexelValue(probed, steps ? 1 : 0),
                Slots => new Vector4(0.25f, 0.75f, 0.125f, 24f),
                _ => new Vector4(1f, 0.5f, 6f, (1 << Slots) - 1),
            },
            Clearcoat = new PbrClearcoat { UvTransform = Of(0), NormalUvTransform = Of(1) },
            Sheen = new PbrSheen { UvTransform = Of(2) },
            Anisotropy = new PbrAnisotropy { UvTransform = Of(3) },
            Specular = new PbrSpecular { UvTransform = Of(4) },
            Iridescence = new PbrIridescence { UvTransform = Of(5) },
            TransmissionUvTransform = Of(6),
            Detail = new PbrDetail { UvTransform = Of(7), ColorStrength = 0.25f, NormalStrength = 0.75f },
            Height = new PbrHeight { UvTransform = Of(9), Scale = 0.125f, Steps = 24 },
            Triplanar = new PbrTriplanar { Scale = 0.5f, Sharpness = 6f },
        };
    }

    /// <summary>A unit card facing the camera whose every vertex is at the centre of a four-texel row's first texel.</summary>
    private static float[] Card() =>
    [
        -0.5f, -0.5f, 0, 0, 0, 1, 0.125f, 0.5f, 1, 0, 0, 1,
        0.5f, -0.5f, 0, 0, 0, 1, 0.125f, 0.5f, 1, 0, 0, 1,
        0.5f, 0.5f, 0, 0, 0, 1, 0.125f, 0.5f, 1, 0, 0, 1,
        -0.5f, 0.5f, 0, 0, 0, 1, 0.125f, 0.5f, 1, 0, 0, 1,
    ];

    private static readonly uint[] s_cardIndices = [0, 1, 2, 0, 2, 3];

    /// <summary>Weights that leave every vertex to joint 0.</summary>
    private static float[] CardJoints()
    {
        var joints = new float[4 * 8];
        for (var i = 0; i < joints.Length; i += 8) joints[i + 4] = 1;
        return joints;
    }

    /// <summary>The camera looks down −Z at a grid of unit cells, <paramref name="columns"/> by <paramref name="rows"/>.</summary>
    private static PbrScene GridScene(int columns, int rows)
    {
        var projection = Matrix4x4.CreateOrthographic(columns, rows, 0.1f, 10f);
        return new PbrScene
        {
            Camera = new PbrCamera
            {
                View = PbrMath.LookAt(new Vector3(0, 0, 5), Vector3.Zero, Vector3.UnitY),
                Projection = projection,
                Position = new Vector3(0, 0, 5),
            },
            Ambient = new PbrAmbient { Sky = Vector3.Zero, Equator = Vector3.Zero, Ground = Vector3.Zero },
        };
    }

    public enum DrawPath
    {
        Single,
        Instanced,
        GpuDriven,
        Skinned,
        SkinnedInstanced,
    }

    /// <summary>The programs of every render pipeline the recorded frames set.</summary>
    private static HashSet<string> ProgramsDrawn(RecordingRenderer recording) =>
    [
        .. recording.Frames.SelectMany(static frame => frame.Commands)
            .Where(static command => command.Kind == RenderCommandKind.SetPipeline)
            .Select(command => recording.Programs[command.SetPipeline.Pipeline].Name ?? ""),
    ];

    /// <summary>Column m moves slot m's transform, row r reads binding r: each card is green only if the fragment stage read
    /// that slot's own texture, at the texel its own transform and no other put it on.</summary>
    [Test]
    [Arguments(DrawPath.Single, false)]
    [Arguments(DrawPath.Instanced, false)]
    [Arguments(DrawPath.GpuDriven, false)]
    [Arguments(DrawPath.Skinned, false)]
    [Arguments(DrawPath.SkinnedInstanced, false)]
    [Arguments(DrawPath.Single, true)]
    [Arguments(DrawPath.Instanced, true)]
    [Arguments(DrawPath.GpuDriven, true)]
    [Arguments(DrawPath.Skinned, true)]
    [Arguments(DrawPath.SkinnedInstanced, true)]
    public async Task each_texture_reaches_the_fragment_stage_and_its_transform_moves_it_and_no_other(DrawPath path, bool surface)
    {
        using var backend = CapableBackend();
        if (backend is null) return;
        TestBackend.PushValidationScope(backend);
        var recording = new RecordingRenderer(backend);
        using var pbr = new PbrRenderer(recording, new FeatureSwitches(), Width, Height);
        var programId = 0;
        if (surface)
        {
            programId = pbr.RegisterSurfaceShader(PbrSurfaceShader.Load(typeof(ExtendedMaterialTests).Assembly, "Shaders.extendedSurface"));
        }
        else
        {
            pbr.ReloadEngineProgram("Shaders.pbrExtended", ShaderProgramLoader.Load(typeof(ExtendedMaterialTests).Assembly, "Shaders.extendedProbeFixture"));
            pbr.ReloadEngineProgram("Shaders.pbrInstancedExtended",
                ShaderProgramLoader.Load(typeof(ExtendedMaterialTests).Assembly, "Shaders.extendedProbeInstancedFixture"));
        }

        var skinned = path is DrawPath.Skinned or DrawPath.SkinnedInstanced;
        var scene = GridScene(Slots, Rows);
        scene.Instancing.Enabled = path is not (DrawPath.Single or DrawPath.Skinned);
        scene.Visibility.GpuDriven = path == DrawPath.GpuDriven;
        var textures = EveryTexture();
        for (var moved = 0; moved < Slots; moved++)
            for (var probed = 0; probed < Rows; probed++)
            {
                var material = pbr.Materials.AddMaterial(Probe(probed, moved), textures, programId);
                await Assert.That(pbr.Materials.IsExtended(material)).IsTrue();
                await Assert.That(pbr.Materials.GetProgramId(material)).IsEqualTo(programId);
                var mesh = new PbrMesh([skinned
                    ? pbr.UploadSkinnedPrimitive(Card(), CardJoints(), s_cardIndices, material)
                    : pbr.UploadPrimitive(Card(), s_cardIndices, material)]);
                // Two instances a card, half a cell each, so that every path that batches has something to.
                for (var half = 0; half < 2; half++)
                    scene.Instances.Add(new PbrInstance
                    {
                        Mesh = mesh,
                        JointOffset = skinned ? 0 : -1,
                        Model = Matrix4x4.CreateScale(0.45f, 0.9f, 1f)
                            * Matrix4x4.CreateTranslation(moved - Slots / 2f + 0.25f + half * 0.5f, Rows / 2f - probed - 0.5f, 0f),
                    });
            }

        pbr.SetJointPalette(0, [Matrix4x4.Identity]);
        pbr.RenderFrame(scene);
        recording.Clear();
        pbr.SetJointPalette(0, [Matrix4x4.Identity]);
        pbr.RenderFrame(scene);
        var pixels = backend.ReadbackColor(out var width, out _);

        var wrong = new List<string>();
        for (var moved = 0; moved < Slots; moved++)
            for (var probed = 0; probed < Rows; probed++)
                for (var half = 0; half < 2; half++)
                {
                    var x = (int)((moved + 0.25f + half * 0.5f) * Width / Slots);
                    var y = (int)((probed + 0.5f) * Height / Rows);
                    var at = (y * (int)width + x) * 4;
                    // BGRA: green won, whatever the tone curve made of it.
                    if (pixels[at + 1] < 128 || pixels[at] > 64 || pixels[at + 2] > 64)
                        wrong.Add($"binding {probed}, moved {moved}: ({pixels[at + 2]}, {pixels[at + 1]}, {pixels[at]})");
                }
        await Assert.That(TestBackend.PopValidationScope(backend)).IsEmpty();
        await Assert.That(wrong).IsEmpty();

        var instanced = path is not (DrawPath.Single or DrawPath.Skinned);
        await Assert.That(ProgramsDrawn(recording)).Contains(surface ? "Shaders.extendedSurface.extended"
            : instanced ? "Shaders.extendedProbeInstancedFixture" : "Shaders.extendedProbeFixture");
        if (path == DrawPath.GpuDriven)
            await Assert.That(pbr.LastPathReport.Content(PbrPathReason.None).Instances).IsEqualTo(scene.Instances.Count);
    }

    /// <summary>A scene of stock materials, opaque, cut out and blended, lit and shadowed.</summary>
    private static PbrScene LitScene(PbrRenderer pbr, Func<PbrMaterialDesc, int> add)
    {
        var (vertices, indices) = Procedural.UnitCube();
        var eye = new Vector3(1.8f, 2.4f, 3.4f);
        var scene = new PbrScene
        {
            Camera = new PbrCamera
            {
                View = PbrMath.LookAt(eye, new Vector3(0, 0.2f, 0), Vector3.UnitY),
                Projection = PbrMath.Perspective(MathF.PI / 3, 1, 0.1f, 40),
                Position = eye,
            },
        };
        scene.Lights.Add(new PbrLight { Direction = Vector3.Normalize(new Vector3(0.4f, 1, 0.5f)), Intensity = 2.5f, CastsShadows = true });
        void Cube(PbrMaterialDesc desc, Matrix4x4 model) =>
            scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, add(desc))]), Model = model });
        Cube(new PbrMaterialDesc { Name = "ground", BaseColorFactor = new Vector4(0.6f, 0.62f, 0.66f, 1) },
            Matrix4x4.CreateScale(5, 0.1f, 5) * Matrix4x4.CreateTranslation(0, -0.05f, 0));
        Cube(new PbrMaterialDesc
        {
            Name = "coated", BaseColorFactor = new Vector4(0.8f, 0.4f, 0.2f, 1), RoughnessFactor = 0.3f,
            Clearcoat = new PbrClearcoat { Factor = 0.7f, RoughnessFactor = 0.2f }, Sheen = new PbrSheen { ColorFactor = new Vector3(0.2f, 0.3f, 0.1f) },
        }, Matrix4x4.CreateTranslation(0, 0.5f, 0));
        Cube(new PbrMaterialDesc { Name = "masked", BaseColorFactor = new Vector4(0.2f, 0.8f, 0.3f, 0.6f), AlphaMode = PbrAlphaMode.Mask },
            Matrix4x4.CreateScale(0.5f) * Matrix4x4.CreateTranslation(-1.2f, 0.25f, 0.6f));
        Cube(new PbrMaterialDesc { Name = "glass", BaseColorFactor = new Vector4(0.5f, 0.7f, 0.9f, 0.4f), AlphaMode = PbrAlphaMode.Blend },
            Matrix4x4.CreateScale(0.8f, 0.8f, 0.05f) * Matrix4x4.CreateTranslation(0.4f, 0.4f, 1.3f));
        return scene;
    }

    private sealed class Capture : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (Entries) Entries.Add((logLevel, formatter(state, exception)));
        }
    }

    /// <summary>On a device held to 16 sampled textures the same description draws what it draws without its extension
    /// textures, through the base programs, and the renderer says so once a program, naming the material.</summary>
    [Test]
    public async Task at_the_default_limit_an_extended_material_draws_from_its_factors_and_the_renderer_says_so_once()
    {
        var log = new Capture();
        using var backend = Backend(96, 96, limit: 16, log);
        if (backend is null) return;
        (byte[] Image, string[] Programs, string Errors) Draw(bool textures, ILogger? logger)
        {
            TestBackend.PushValidationScope(backend);
            var recording = new RecordingRenderer(backend);
            using var pbr = new PbrRenderer(recording, new FeatureSwitches(), 96, 96, logger: logger);
            if (pbr.SupportsExtendedMaterials()) throw new InvalidOperationException("A device at 16 offered the extended variant.");
            var scene = LitScene(pbr, desc =>
            {
                var material = textures
                    ? pbr.Materials.AddMaterial(desc with { Detail = new PbrDetail() }, EveryTexture())
                    : pbr.Materials.AddMaterial(desc);
                if (pbr.Materials.IsExtended(material)) throw new InvalidOperationException("The material draws extended.");
                return material;
            });
            for (var i = 0; i < 3; i++) pbr.RenderFrame(scene);
            var image = backend.ReadbackColor(out _, out _).ToArray();
            return (image, [.. recording.Programs.Values.Select(static program => program.Name ?? "").Distinct()], TestBackend.PopValidationScope(backend));
        }

        var factors = Draw(textures: false, null);
        var extended = Draw(textures: true, log);

        await Assert.That(factors.Image.Any(static b => b is not (0 or 255))).IsTrue();
        await Assert.That(extended.Image.AsSpan().SequenceEqual(factors.Image)).IsTrue();
        await Assert.That(extended.Errors).IsEmpty();
        await Assert.That(extended.Programs.Where(static name => name.Contains("Extended", StringComparison.Ordinal))).IsEmpty();
        var reported = log.Entries.Where(static entry => entry.Message.Contains("Extended variant", StringComparison.Ordinal)).ToArray();
        await Assert.That(reported.Length).IsEqualTo(1);
        await Assert.That(reported[0].Level).IsEqualTo(LogLevel.Warning);
        await Assert.That(reported[0].Message).Contains("'ground'");
        await Assert.That(reported[0].Message).Contains("binds 25 sampled textures a shader stage and the device allows 16");
        await Assert.That(log.Entries.Where(static entry => entry.Level >= LogLevel.Error)).IsEmpty();
    }

    [Test]
    public async Task a_surface_shader_at_the_default_limit_draws_its_base_program()
    {
        using var backend = Backend(32, 32, limit: 16);
        if (backend is null) return;
        TestBackend.PushValidationScope(backend);
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 32, 32);
        var program = pbr.RegisterSurfaceShader(PbrSurfaceShader.Load(typeof(ExtendedMaterialTests).Assembly, "Shaders.extendedSurface"));
        await Assert.That(pbr.SupportsExtendedMaterials(program)).IsFalse();
        var material = pbr.Materials.AddMaterial(Probe(0, 0), EveryTexture(), program);
        await Assert.That(pbr.Materials.IsExtended(material)).IsFalse();
        var scene = GridScene(1, 1);
        scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([pbr.UploadPrimitive(Card(), s_cardIndices, material)]) });
        pbr.RenderFrame(scene);
        var pixels = backend.ReadbackColor(out var width, out _);
        var centre = (16 * (int)width + 16) * 4;

        await Assert.That(TestBackend.PopValidationScope(backend)).IsEmpty();
        // Blue, what the surface emits where PARADISE_PBR_EXTENDED_MATERIAL is not defined.
        await Assert.That(pixels[centre]).IsGreaterThan((byte)128);
        await Assert.That(pixels[centre + 1]).IsLessThan((byte)64);
    }

    [Test]
    public async Task a_renderer_with_no_extended_material_builds_no_extended_pipeline()
    {
        var backend = new ResourceTrackingRenderer { MaxSampledTexturesPerShaderStage = CapableLimit };
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 32, 32);
        var scene = LitScene(pbr, desc => pbr.Materials.AddMaterial(desc));
        pbr.RenderFrame(scene);
        await Assert.That(ExtendedPipelines(backend)).IsEmpty();

        var before = backend.Pipelines.Count;
        var (vertices, indices) = Procedural.UnitCube();
        var material = pbr.Materials.AddMaterial(new PbrMaterialDesc { Triplanar = new PbrTriplanar() });
        await Assert.That(ExtendedPipelines(backend)).IsEmpty().Because("a pipeline is built when a material first draws, not when it is made");
        scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, material)]) });
        pbr.RenderFrame(scene);
        await Assert.That(ExtendedPipelines(backend)).IsEquivalentTo(["Shaders.pbrExtendedPlain"]);
        await Assert.That(backend.Pipelines.Count).IsEqualTo(before + 1);
    }

    private static IEnumerable<string> ExtendedPipelines(ResourceTrackingRenderer backend) =>
        backend.Pipelines.Values.Select(static program => program.Name ?? "").Where(static name => name.Contains("Extended", StringComparison.Ordinal));

    [Test]
    public async Task textures_and_each_feature_ask_for_the_variant_and_transforms_and_factors_do_not()
    {
        var backend = new ResourceTrackingRenderer { MaxSampledTexturesPerShaderStage = CapableLimit };
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        bool Extended(PbrMaterialDesc desc, PbrMaterialTextures textures = default) => pbr.Materials.IsExtended(pbr.Materials.AddMaterial(desc, textures));

        await Assert.That(pbr.SupportsExtendedMaterials()).IsTrue();
        await Assert.That(Extended(new PbrMaterialDesc())).IsFalse();
        await Assert.That(Extended(new PbrMaterialDesc
        {
            Clearcoat = new PbrClearcoat { Factor = 1, UvTransform = new PbrUvTransform(Vector2.One, Vector2.One, 0) }, TransmissionFactor = 0.5f,
        })).IsFalse();
        await Assert.That(Extended(new PbrMaterialDesc(), new PbrMaterialTextures { BaseColor = Texture(0), Normal = Texture(1) })).IsFalse();
        await Assert.That(Extended(new PbrMaterialDesc { Detail = new PbrDetail() })).IsTrue();
        await Assert.That(Extended(new PbrMaterialDesc { Height = new PbrHeight() })).IsTrue();
        await Assert.That(Extended(new PbrMaterialDesc { Triplanar = new PbrTriplanar() })).IsTrue();
        await Assert.That(Extended(new PbrMaterialDesc(), new PbrMaterialTextures { Height = Texture(9) })).IsTrue();

        // A material of a whole program binds none, and says so.
        var whole = pbr.RegisterMaterialProgram(ShaderProgramLoader.Load(typeof(ExtendedMaterialTests).Assembly, "Shaders.surfaceFixture"));
        await Assert.That(pbr.SupportsExtendedMaterials(whole)).IsFalse();
        await Assert.That(pbr.Materials.IsExtended(pbr.Materials.AddMaterial(new PbrMaterialDesc(), EveryTexture(), whole))).IsFalse();
    }

    [Test]
    public async Task an_extended_material_releases_what_it_made_and_a_failure_leaves_nothing()
    {
        var backend = new ResourceTrackingRenderer { MaxSampledTexturesPerShaderStage = CapableLimit };
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        var before = backend.ResourceCount;
        var masked = Probe(0, 0) with { AlphaMode = PbrAlphaMode.Mask };
        var material = pbr.Materials.AddMaterial(masked, EveryTexture());

        // Two blocks, ten textures, and two groups: its own and the depth passes', which holds what places its cutout.
        await Assert.That(backend.ResourceCount).IsEqualTo(before + 14);
        var group = backend.BindGroups[pbr.Materials.GetBindGroup(material)];
        await Assert.That(group.Entries.ToArray().Select(static entry => entry.Binding))
            .IsEquivalentTo(Enumerable.Range(0, 7).Concat(Enumerable.Range(32, 11)).Select(static binding => (uint)binding));
        var depth = backend.BindGroups[pbr.Materials.GetDepthBindGroup(material)];
        await Assert.That(depth.Entries.ToArray().Select(static entry => entry.Binding))
            .IsEquivalentTo(Enumerable.Range(0, 9).Select(static binding => (uint)binding));
        // A feature that leaves the coverage where it was leaves the depth passes the stock programs and layout.
        var still = pbr.Materials.AddMaterial(masked with { Height = null, Triplanar = null }, EveryTexture());
        await Assert.That(pbr.Materials.SurfaceDepthProgram(still)).IsEqualTo(0);
        await Assert.That(backend.BindGroups[pbr.Materials.GetDepthBindGroup(still)].Entries.Length).IsEqualTo(MaterialResourceCache.StandardMaterialEntryCount);
        await Assert.That(pbr.Materials.ReleaseMaterial(still)).IsTrue();
        await Assert.That(() => pbr.Materials.UpdateExtraEntry(material, BindGroupEntryDesc.ForTexture(33, default)))
            .Throws<ArgumentException>().WithMessageContaining("reserved for the engine");

        await Assert.That(pbr.Materials.ReleaseMaterial(material)).IsTrue();
        await Assert.That(backend.ResourceCount).IsEqualTo(before);

        backend.FailNextBindGroup = true;
        await Assert.That(() => pbr.Materials.AddMaterial(masked, EveryTexture())).Throws<InvalidOperationException>();
        await Assert.That(backend.ResourceCount).IsEqualTo(before);
    }

    /// <summary>A game binds 7 to 31; one past them is the engine's, refused by the program's name and the binding.</summary>
    [Test]
    [Arguments(31u, true)]
    [Arguments(32u, false)]
    [Arguments(40u, false)]
    public async Task a_game_binding_in_the_reserved_range_is_refused_by_name(uint binding, bool registers)
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        var fixture = ShaderProgramLoader.Load(typeof(ExtendedMaterialTests).Assembly, "Shaders.surfaceFixture");
        var program = fixture with
        {
            Layout = fixture.Layout with
            {
                Groups = [.. fixture.Layout.Groups.Select(group => group.GroupIndex != 2 ? group : group with
                {
                    Entries = [.. group.Entries, new BindGroupLayoutEntryDesc(binding, ShaderStage.Vertex | ShaderStage.Fragment, BindingResourceType.SampledTexture)],
                })],
            },
        };

        if (registers)
        {
            await Assert.That(pbr.RegisterMaterialProgram(program)).IsEqualTo(1);
            return;
        }
        var refusal = await Assert.That(() => pbr.RegisterMaterialProgram(program)).Throws<InvalidOperationException>();
        await Assert.That(refusal!.Message).Contains("'Shaders.surfaceFixture'");
        await Assert.That(refusal.Message).Contains($"group 2 binding {binding}");
        await Assert.That(refusal.Message).Contains("7 to 31");
        await Assert.That(pbr.CustomProgramCountForTest).IsEqualTo(0);
    }

    private static readonly Dictionary<PbrMaterialVariant, ShaderProgramDesc> s_noVariants = [];

    /// <summary>Each variant the engine lists is one the build made: its two stock programs and, unless they alone have it, a
    /// program of every surface shader under the same defines (<c>SlangSurfaceVariant</c>).</summary>
    [Test]
    public async Task the_build_makes_every_variant_the_engine_lists()
    {
        var surface = PbrSurfaceShader.Load(typeof(ExtendedMaterialTests).Assembly, "Shaders.plainSurface");
        await Assert.That(surface.Variants.Keys).IsEquivalentTo(PbrMaterialVariants.OfSurfaces.Select(static info => info.Variant));
        foreach (var info in PbrMaterialVariants.All)
        {
            await Assert.That(ShaderPrograms.Load(info.Program).Modules).IsNotEmpty();
            await Assert.That(ShaderPrograms.Load(info.InstancedProgram).Modules).IsNotEmpty();
            if (info.StockOnly) continue;
            await Assert.That(surface.Variants[info.Variant].Name).IsEqualTo("Shaders.plainSurface" + info.SurfaceSuffix);
            await Assert.That(surface.DepthVariants.GetValueOrDefault(info.Variant)?.Name)
                .IsEqualTo(info.HasDepthProgram ? "Shaders.plainSurface" + info.SurfaceDepthSuffix : null);
        }
    }

    /// <summary>A surface built before the variant existed registers and draws through its base program; one whose materials may
    /// draw through a variant is not replaced by one without.</summary>
    [Test]
    public async Task a_surface_without_its_variant_draws_the_base_program_and_never_replaces_one_that_has_it()
    {
        var log = new Capture();
        var backend = new ResourceTrackingRenderer { MaxSampledTexturesPerShaderStage = CapableLimit };
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16, logger: log);
        var surface = PbrSurfaceShader.Load(typeof(ExtendedMaterialTests).Assembly, "Shaders.plainSurface");
        var bare = pbr.RegisterSurfaceShader(surface with { Variants = s_noVariants });
        await Assert.That(pbr.SupportsExtendedMaterials(bare)).IsFalse();
        await Assert.That(pbr.Materials.IsExtended(pbr.Materials.AddMaterial(new PbrMaterialDesc { Height = new PbrHeight() }, default, bare))).IsFalse();
        await Assert.That(log.Entries.Single().Message).Contains("built without its extended variant");
        pbr.ReloadSurfaceShader(bare, surface);
        await Assert.That(pbr.SupportsExtendedMaterials(bare)).IsTrue();

        var whole = pbr.RegisterSurfaceShader(surface);
        await Assert.That(() => pbr.ReloadSurfaceShader(whole, surface with { Variants = s_noVariants }))
            .Throws<InvalidOperationException>().WithMessageContaining("without the Extended variant");
        await Assert.That(pbr.SupportsExtendedMaterials(whole)).IsTrue();
    }

    /// <summary>A surface built without the depth program of its variant still draws a feature's masked material, cut out in the depth
    /// passes by the base one, and does not replace a surface whose materials may be cut out with it.</summary>
    [Test]
    public async Task a_surface_without_its_depth_variant_cuts_out_with_the_base_one()
    {
        var backend = new ResourceTrackingRenderer { MaxSampledTexturesPerShaderStage = CapableLimit };
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        var surface = PbrSurfaceShader.Load(typeof(ExtendedMaterialTests).Assembly, "Shaders.plainSurface");
        var without = surface with { DepthVariants = s_noVariants };
        var masked = new PbrMaterialDesc { AlphaMode = PbrAlphaMode.Mask, Triplanar = new PbrTriplanar() };
        var (old, whole) = (pbr.RegisterSurfaceShader(without), pbr.RegisterSurfaceShader(surface));
        var (oldMaterial, wholeMaterial) = (pbr.Materials.AddMaterial(masked, default, old), pbr.Materials.AddMaterial(masked, default, whole));

        await Assert.That(pbr.Materials.IsExtended(oldMaterial)).IsTrue();
        await Assert.That(pbr.Materials.SurfaceDepthProgram(oldMaterial)).IsEqualTo(old);
        await Assert.That(backend.BindGroups[pbr.Materials.GetDepthBindGroup(oldMaterial)].Entries.Length).IsEqualTo(MaterialResourceCache.StandardMaterialEntryCount);
        await Assert.That(pbr.Materials.SurfaceDepthProgram(wholeMaterial)).IsEqualTo(MaterialPrograms.VariantId(whole, PbrMaterialVariant.Extended));
        await Assert.That(pbr.Materials.GetDepthBindGroup(wholeMaterial)).IsEqualTo(pbr.Materials.GetBindGroup(wholeMaterial));
        await Assert.That(() => pbr.ReloadSurfaceShader(whole, without)).Throws<InvalidOperationException>().WithMessageContaining("without the Extended depth program");
        pbr.ReloadSurfaceShader(whole, surface);
    }

    /// <summary>A whole program compiled with the define declares the engine's reserved bindings, and is refused as any
    /// other that binds them: only surface shaders have the variant.</summary>
    [Test]
    public async Task a_whole_program_that_declares_the_extended_material_is_refused()
    {
        using var pbr = new PbrRenderer(new ResourceTrackingRenderer(), new FeatureSwitches(), 16, 16);
        await Assert.That(() => pbr.RegisterMaterialProgram(
                ShaderProgramLoader.Load(typeof(ExtendedMaterialTests).Assembly, "Shaders.extendedProbeFixture")))
            .Throws<InvalidOperationException>().WithMessageContaining("binding 32 ('materialExtended')");
    }
}
