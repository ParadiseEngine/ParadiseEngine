using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using Microsoft.Extensions.Logging;
using Paradise.Rendering.ShaderReload;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>Shader hot reload of the engine's own programs (#557, stage two): every part of the renderer gets them from
/// <see cref="EnginePrograms"/>, and <see cref="PbrRenderer.ReloadEngineProgram"/> rebuilds what each built from one.</summary>
[NotInParallel]
public class EngineProgramReloadTests
{
    private const uint Size = 96;
    private static readonly TimeSpan s_compileTimeout = TimeSpan.FromSeconds(120);
    private static readonly ShaderWatcherOptions s_watch = new() { Debounce = TimeSpan.FromMilliseconds(50) };

    /// <summary>Every program the engine embeds, by name (<c>Shaders.pbr</c>, …).</summary>
    private static string[] EngineProgramNames { get; } = [.. typeof(PbrRenderer).Assembly.GetManifestResourceNames()
        .Where(static resource => resource.EndsWith(".raw-reflection.json", StringComparison.Ordinal))
        .Select(static resource => resource[..^".raw-reflection.json".Length])
        .Order(StringComparer.Ordinal)];

    private static IReadbackRenderer? Backend()
    {
        try { return TestBackend.CreateHeadless(Size, Size); }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No GPU adapter: {error.Message}");
            return null;
        }
    }

    [Test]
    public async Task every_engine_program_keeps_its_own_interface_and_the_registry_loads_it()
    {
        await Assert.That(EngineProgramNames.Length).IsGreaterThanOrEqualTo(40);
        var programs = new EnginePrograms();
        foreach (var name in EngineProgramNames)
        {
            var embedded = ShaderPrograms.Load(name);
            EnginePrograms.RequireSameInterface(name, embedded, ShaderPrograms.Load(name));
            programs.Replace(name, embedded);
            await Assert.That(ReferenceEquals(programs.Load(name), embedded)).IsTrue();
        }
        await Assert.That(programs.ReplacedCount).IsEqualTo(EngineProgramNames.Length);
    }

    [Test]
    public async Task a_replacement_that_changes_the_interface_is_refused_naming_what_and_changes_nothing()
    {
        var programs = new EnginePrograms();
        const string Name = "Shaders.composite";
        var composite = ShaderPrograms.Load(Name);
        var group0 = composite.Layout.Groups.Single(static group => group.GroupIndex == 0);

        var withoutBloom = composite with
        {
            Layout = composite.Layout with
            {
                Groups = [new BindGroupLayoutDesc(0, [.. group0.Entries.Where(static entry => entry.Binding != 2)])],
            },
        };
        await Assert.That(() => programs.Replace(Name, withoutBloom)).Throws<InvalidOperationException>()
            .WithMessageContaining("group 0 binding 2 is [no such binding]");

        var renamed = composite with { Modules = [.. composite.Modules.Select(static module => module with { EntryPoint = module.EntryPoint + "2" })] };
        await Assert.That(() => programs.Replace(Name, renamed)).Throws<InvalidOperationException>()
            .WithMessageContaining("its entry points");

        var moved = composite with
        {
            UniformBlocks = [.. composite.UniformBlocks.Select(static block =>
                block with { Fields = [.. block.Fields.Select(static field => field with { Offset = field.Offset + 4 })] })],
        };
        await Assert.That(() => programs.Replace(Name, moved)).Throws<InvalidOperationException>()
            .WithMessageContaining("the fields of group 0 binding 3");

        var shadow = ShaderPrograms.Load("Shaders.shadow");
        var widened = shadow with { VertexBuffers = [.. shadow.VertexBuffers.Select(static buffer => buffer with { Stride = buffer.Stride + 4 })] };
        await Assert.That(() => programs.Replace("Shaders.shadow", widened)).Throws<InvalidOperationException>()
            .WithMessageContaining("its vertex input");

        await Assert.That(() => programs.Replace("Shaders.water", composite)).Throws<ArgumentException>();
        await Assert.That(programs.ReplacedCount).IsEqualTo(0);
        await Assert.That(programs.Load(Name).Modules[0].Wgsl).IsEqualTo(composite.Modules[0].Wgsl);
    }

    /// <summary>A scene that reaches as many of the engine's programs as one renderer can draw: shadows of three kinds
    /// of light, cut-out, blended, instanced and skinned materials, the prepass and its effects, GI and its probes, fog,
    /// the temporal and post effects and the capture. A GPU-driven frame (<see cref="Render"/>) takes occlusion culling
    /// and froxel fog with it; a CPU-path frame occludes on the CPU path and marches fog per pixel.</summary>
    internal sealed class Stage : IDisposable
    {
        private readonly PbrScene _scene;
        private int _frame;

        public Stage(IRenderer backend)
        {
            var switches = new FeatureSwitches();
            switches.Set(PbrFeatures.GiProbes.Id, true);
            switches.Set(PbrFeatures.SceneColorCapture.Id, true);
            Pbr = new PbrRenderer(backend, switches, Size, Size);
            var pbr = Pbr;
            var (vertices, indices) = Procedural.UnitCube();
            var grey = pbr.Materials.AddDefaultMaterial(new Vector4(0.6f, 0.62f, 0.66f, 1));
            var orange = pbr.Materials.AddMaterial(new PbrMaterialDesc { BaseColorFactor = new Vector4(0.85f, 0.55f, 0.2f, 1), RoughnessFactor = 0.1f });
            var glass = pbr.Materials.AddMaterial(new PbrMaterialDesc
            {
                BaseColorFactor = new Vector4(0.5f, 0.75f, 0.95f, 0.45f), RoughnessFactor = 0.2f, AlphaMode = PbrAlphaMode.Blend,
            });
            var card = pbr.Materials.AddMaterial(new PbrMaterialDesc { AlphaMode = PbrAlphaMode.Mask, BaseColorFactor = new Vector4(0.3f, 0.8f, 0.4f, 1) },
                new PbrMaterialTextures { BaseColor = HalfOpaque() });
            var joints = new float[vertices.Length / 12 * 8];
            for (var i = 0; i < joints.Length; i += 8) joints[i + 4] = 1;
            var eye = new Vector3(1.8f, 2.4f, 3.4f);
            _scene = new PbrScene
            {
                Camera = new PbrCamera
                {
                    View = PbrMath.LookAt(eye, new Vector3(0, 0.2f, 0), Vector3.UnitY),
                    Projection = PbrMath.Perspective(MathF.PI / 3, 1, 0.1f, 40),
                    Position = eye,
                },
                HasSkyBackground = true,
                SkyTopColor = new Vector3(0.2f, 0.3f, 0.6f),
                SkyHorizonColor = new Vector3(0.6f, 0.7f, 0.8f),
                Ssao = new PbrSsao { Enabled = true, Radius = 0.6f },
                ContactShadows = new PbrContactShadows { Enabled = true },
                RayTracedAo = new PbrRayTracedAo { Enabled = true, RaysPerPixel = 2 },
                Ssr = new PbrScreenSpaceReflection { Enabled = true },
                MotionVectors = new PbrMotionVectors { Enabled = true },
                Fog = new PbrFog { Enabled = true, Density = 0.05f },
                Taa = new PbrTaa { Enabled = true },
                Fxaa = new PbrFxaa { Enabled = true },
                Bloom = new PbrBloom { Enabled = true, Threshold = 0.5f },
                Exposure = new PbrExposure { Enabled = true, Automatic = true },
                DepthOfField = new PbrDepthOfField { Enabled = true },
                MotionBlur = new PbrMotionBlur { Enabled = true },
                ColorGrading = new PbrColorGrading { Enabled = true, Temperature = 0.2f },
                LensDistortion = new PbrLensDistortion { Enabled = true, Strength = 0.05f },
                ChromaticAberration = new PbrChromaticAberration { Enabled = true },
                Vignette = new PbrVignette { Enabled = true },
                FilmGrain = new PbrFilmGrain { Enabled = true },
                Sharpening = new PbrSharpening { Enabled = true },
                Visibility = new PbrVisibility { OcclusionEnabled = true },
            };
            _scene.Lights.Add(new PbrLight { Direction = Vector3.Normalize(new Vector3(0.4f, 1, 0.5f)), Intensity = 2.5f, CastsShadows = true });
            _scene.Lights.Add(new PbrLight { Type = PbrLightType.Point, Position = new Vector3(1.2f, 2.6f, 1.4f), Range = 10, Intensity = 12, CastsShadows = true });
            _scene.Lights.Add(new PbrLight
            {
                Type = PbrLightType.Spot, Position = new Vector3(-1.5f, 2.5f, 1), Direction = Vector3.Normalize(new Vector3(-0.5f, 1, 0.3f)),
                Range = 8, Intensity = 10, CastsShadows = true,
            });
            _scene.Instances.Add(new PbrInstance
            {
                Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, grey)]),
                Model = Matrix4x4.CreateScale(5, 0.1f, 5) * Matrix4x4.CreateTranslation(0, -0.05f, 0),
            });
            var cube = new PbrMesh([pbr.UploadPrimitive(vertices, indices, orange)]);
            for (var i = 0; i < 6; i++)
                _scene.Instances.Add(new PbrInstance { Mesh = cube, Model = Matrix4x4.CreateScale(0.4f) * Matrix4x4.CreateTranslation(-1.5f + i * 0.6f, 0.2f, 0.4f) });
            var cardMesh = new PbrMesh([pbr.UploadPrimitive(CardVertices(), [0, 1, 2, 0, 2, 3], card)]);
            for (var i = 0; i < 2; i++)
                _scene.Instances.Add(new PbrInstance { Mesh = cardMesh, Model = Matrix4x4.CreateTranslation(-0.6f + i * 1.4f, 0, -0.8f) });
            _scene.Instances.Add(new PbrInstance
            {
                Mesh = new PbrMesh([pbr.UploadSkinnedPrimitive(vertices, joints, indices, orange)]), JointOffset = 0,
                Model = Matrix4x4.CreateScale(0.5f) * Matrix4x4.CreateTranslation(0.9f, 0.25f, -0.4f),
            });
            _scene.Instances.Add(new PbrInstance
            {
                Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, glass)]),
                Model = Matrix4x4.CreateScale(1.2f, 0.8f, 0.05f) * Matrix4x4.CreateTranslation(0.2f, 0.4f, 1.2f),
            });
            // Through the extended programs where the device allows them, one draw and a batch.
            var extended = new PbrMesh([pbr.UploadPrimitive(vertices, indices, pbr.Materials.AddMaterial(new PbrMaterialDesc { Triplanar = new PbrTriplanar() }))]);
            for (var i = 0; i < 2; i++)
                _scene.Instances.Add(new PbrInstance { Mesh = extended, Model = Matrix4x4.CreateScale(0.3f) * Matrix4x4.CreateTranslation(-1.4f + i * 0.5f, 0.15f, 1.2f) });
            // Cut out in the depth passes by the extended depth program.
            _scene.Instances.Add(new PbrInstance
            {
                Mesh = new PbrMesh([pbr.UploadPrimitive(CardVertices(), [0, 1, 2, 0, 2, 3], pbr.Materials.AddMaterial(
                    new PbrMaterialDesc { AlphaMode = PbrAlphaMode.Mask, Triplanar = new PbrTriplanar() }, new PbrMaterialTextures { BaseColor = HalfOpaque() }))]),
                Model = Matrix4x4.CreateScale(0.4f) * Matrix4x4.CreateTranslation(1.6f, 0, 0.8f),
            });
            // Through the layered programs, one draw and a batch.
            var layered = new PbrMesh([pbr.UploadPrimitive(vertices, indices, pbr.Materials.AddMaterial(new PbrMaterialDesc { Clearcoat = new PbrClearcoat { Factor = 1f } }))]);
            for (var i = 0; i < 2; i++)
                _scene.Instances.Add(new PbrInstance { Mesh = layered, Model = Matrix4x4.CreateScale(0.3f) * Matrix4x4.CreateTranslation(0.4f + i * 0.5f, 0.15f, 1.4f) });
            pbr.Pipeline.Find<ProbeGiFeature>()!.Settings = new PbrGi { Enabled = true, RaysPerProbe = 32, MaxProbes = 64 };
            pbr.BuildTraceGeometry();
        }

        public PbrRenderer Pbr { get; }

        /// <summary>A frame on each path: the CPU one, with and without instancing, and the GPU-driven one.</summary>
        public void RenderEveryPath()
        {
            Render(gpuDriven: false);
            Render(gpuDriven: false, instancing: false);
            Render(gpuDriven: true);
        }

        /// <param name="attempts">How many times to render the frame, for a backend that drops the first ones.</param>
        public void Render(bool gpuDriven, bool instancing = true, int attempts = 1)
        {
            _scene.Instancing.Enabled = instancing;
            _scene.Visibility.GpuDriven = gpuDriven;
            _scene.Fog.Integration = gpuDriven ? PbrFogIntegration.Froxels : PbrFogIntegration.RayMarch;
            _scene.ElapsedSeconds = _frame * 0.05f;
            for (var attempt = 0; attempt < attempts; attempt++)
            {
                Pbr.SetJointPalette(0, [Matrix4x4.CreateRotationY(_frame * 0.2f)]);
                Pbr.RenderFrame(_scene);
            }
            _frame++;
        }

        public void Dispose() => Pbr.Dispose();
    }

    private static float[] CardVertices() =>
    [
        -1, 0.2f, 0, 0, 0, 1, 0, 1, 1, 0, 0, 1,
        1, 0.2f, 0, 0, 0, 1, 1, 1, 1, 0, 0, 1,
        1, 1.8f, 0, 0, 0, 1, 1, 0, 1, 0, 0, 1,
        -1, 1.8f, 0, 0, 0, 1, 0, 0, 1, 0, 0, 1,
    ];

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

    /// <summary>The program with a comment ending each module's WGSL: the same shader, told apart by its source.</summary>
    private static ShaderProgramDesc Marked(ShaderProgramDesc program, string mark) => program with
    {
        Modules = [.. program.Modules.Select(module => module with { Wgsl = module.Wgsl + $"\n// {mark}\n" })],
    };

    /// <summary>Each program replaced in turn, with its own code marked, is what the backend's live shader modules hold
    /// after the next frames, and its unmarked code no longer: whatever built pipelines from it built them again.</summary>
    /// <remarks>Dawn's modules are read by their WGSL (by reflection: the backend does not expose its internals to this
    /// suite); the Vulkan backend compiles SPIR-V, which the mark leaves as it is, so there the test holds the frames to
    /// no validation error.</remarks>
    [Test]
    public async Task every_engine_program_a_frame_uses_is_rebuilt_from_its_replacement()
    {
        var backend = Backend();
        if (backend is null) return;
        try
        {
            TestBackend.PushValidationScope(backend);
            using var stage = new Stage(backend);
            // Marked first, each with its own name: two programs may compile to the same code (pbr and pbrExtended).
            foreach (var name in EngineProgramNames) stage.Pbr.ReloadEngineProgram(name, Marked(ShaderPrograms.Load(name), "first " + name));
            for (var i = 0; i < 3; i++) stage.RenderEveryPath();
            var dawn = backend is WebGpuRenderer;
            var live = dawn ? LiveWgsl(backend) : [];
            var used = EngineProgramNames.Where(name => live.Any(wgsl => wgsl.EndsWith($"// first {name}\n", StringComparison.Ordinal))).ToArray();
            if (dawn)
                Console.WriteLine($"Engine programs this scene builds pipelines from ({used.Length} of {EngineProgramNames.Length}): " +
                    $"{string.Join(", ", used)}; not: {string.Join(", ", EngineProgramNames.Except(used))}");

            var stale = new List<string>();
            foreach (var name in EngineProgramNames)
            {
                var program = ShaderPrograms.Load(name);
                var mark = "reloaded " + name;
                stage.Pbr.ReloadEngineProgram(name, Marked(program, mark));
                stage.RenderEveryPath();
                if (!dawn || !used.Contains(name)) continue;
                live = LiveWgsl(backend);
                if (live.Any(wgsl => wgsl.EndsWith($"// first {name}\n", StringComparison.Ordinal))) stale.Add($"{name} still holds its replaced code");
                if (!live.Any(wgsl => wgsl.EndsWith($"// {mark}\n", StringComparison.Ordinal))) stale.Add($"{name} was not rebuilt");
            }

            await Assert.That(TestBackend.PopValidationScope(backend)).IsEmpty();
            await Assert.That(stale).IsEmpty();
            if (dawn) await Assert.That(used.Length).IsGreaterThanOrEqualTo(40);
        }
        finally
        {
            backend.Dispose();
        }
    }

    [Test]
    public async Task repeated_engine_reloads_leave_the_backend_holding_what_the_first_did()
    {
        var backend = Backend();
        if (backend is null) return;
        try
        {
            using var stage = new Stage(backend);
            stage.RenderEveryPath();
            void ReplaceAll(int round)
            {
                foreach (var name in EngineProgramNames) stage.Pbr.ReloadEngineProgram(name, Marked(ShaderPrograms.Load(name), $"round {round}"));
                stage.RenderEveryPath();
                stage.RenderEveryPath();
            }

            ReplaceAll(0);
            var first = ShaderReloadTests.Residency(backend);
            var pipelines = stage.Pbr.PipelineVariantCountForTest;
            for (var round = 1; round < 4; round++) ReplaceAll(round);

            await Assert.That(ShaderReloadTests.Residency(backend)).IsEqualTo(first);
            await Assert.That(stage.Pbr.PipelineVariantCountForTest).IsEqualTo(pipelines);
        }
        finally
        {
            backend.Dispose();
        }
    }

    /// <summary>A copy of an engine program's source to edit, compiled with the engine's manifest and its shader
    /// directory as an include directory, as the source's own directory serves the original.</summary>
    private sealed class EngineWorkspace : IDisposable
    {
        private readonly string _original;

        public EngineWorkspace(string name)
        {
            var manifest = SlangShaderManifest.ForAssembly(typeof(PbrRenderer).Assembly);
            var built = manifest.Find(name);
            Directory = Path.Combine(Path.GetTempPath(), "paradise-engine-reload-test-" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(Directory);
            var source = Path.Combine(Directory, name + ".slang");
            _original = File.ReadAllText(built.Path);
            File.WriteAllText(source, _original);
            Shader = built with { Path = source };
            Manifest = manifest with { IncludeDirectories = [.. manifest.IncludeDirectories, Path.GetDirectoryName(built.Path)!] };
        }

        public string Directory { get; }
        public SlangShaderSource Shader { get; }
        public SlangShaderManifest Manifest { get; }

        public void Edit(string from, string to)
        {
            if (!_original.Contains(from, StringComparison.Ordinal)) throw new ArgumentException($"'{from}' is not in {Shader.Name}.", nameof(from));
            File.WriteAllText(Shader.Path, _original.Replace(from, to, StringComparison.Ordinal));
        }

        public void Dispose()
        {
            try
            {
                System.IO.Directory.Delete(Directory, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private sealed class Capture : ILogger
    {
        public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Enqueue((logLevel, formatter(state, exception)));

        public string[] Errors => [.. Entries.Where(static entry => entry.Level >= LogLevel.Error).Select(static entry => entry.Message)];
    }

    private const string Tonemapped = "return applyTonemap(hdr, comp.tone.y, comp.tone.z, comp.tone.x);";

    private static PbrScene CubeScene(PbrRenderer pbr)
    {
        var eye = new Vector3(0f, 1.5f, 3f);
        var scene = new PbrScene
        {
            Camera = new PbrCamera
            {
                View = PbrMath.LookAt(eye, Vector3.Zero, Vector3.UnitY),
                Projection = PbrMath.Perspective(MathF.PI / 3f, 1f, 0.1f, 100f),
                Position = eye,
            },
        };
        scene.Lights.Add(new PbrLight { Direction = Vector3.Normalize(new Vector3(0.4f, 1f, 0.5f)), Intensity = 1.2f });
        var (vertices, indices) = Procedural.UnitCube();
        var material = pbr.Materials.AddMaterial(new PbrMaterialDesc { BaseColorFactor = new Vector4(0.6f, 0.5f, 0.4f, 1f), RoughnessFactor = 0.4f });
        scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, material)]) });
        return scene;
    }

    private static byte[] Render(PbrRenderer pbr, IReadbackRenderer backend, PbrScene scene, int frames = 2)
    {
        for (var i = 0; i < frames; i++) pbr.RenderFrame(scene);
        return (byte[])backend.ReadbackColor(out _, out _).Clone();
    }

    private static async Task<int> ApplyUntil(MaterialProgramReloader reload, Func<bool> done, string what, Capture? log = null)
    {
        var waited = Stopwatch.StartNew();
        var replaced = 0;
        while (!done())
        {
            if (waited.Elapsed > s_compileTimeout)
                throw new TimeoutException($"{what} Logged: {string.Join(" | ", log?.Entries.Select(static entry => entry.Message) ?? [])}");
            replaced += reload.ApplyPending();
            await Task.Delay(10).ConfigureAwait(false);
        }

        return replaced;
    }

    private static async Task Idle(MaterialProgramReloader reload) =>
        await ApplyUntil(reload, () => reload.Outstanding == 0, "The first compile never finished.").ConfigureAwait(false);

    [Test]
    public async Task an_edit_to_an_engine_program_shows_in_the_next_frame_and_one_that_changes_its_bindings_is_refused()
    {
        var backend = Backend();
        if (backend is null) return;
        using var workspace = new EngineWorkspace("composite");
        try
        {
            using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
            var materials = pbr.Materials;
            var scene = CubeScene(pbr);
            var before = Render(pbr, backend, scene);
            var log = new Capture();
            using var reload = new MaterialProgramReloader(pbr, SlangShaderManifest.ForAssembly(typeof(EngineProgramReloadTests).Assembly), log, s_watch)
            {
                EngineManifest = workspace.Manifest,
            };
            reload.WatchEngineProgram(workspace.Shader);
            await Idle(reload).ConfigureAwait(false);

            // Bloom moved from binding 2, where the composite's bind group still puts it.
            workspace.Edit("[[vk::binding(2, 0)]]\nTexture2D<float4> bloomTex;", "[[vk::binding(4, 0)]]\nTexture2D<float4> bloomTex;");
            var refused = await ApplyUntil(reload, () => log.Errors.Any(static message => message.Contains("group 0 binding 2", StringComparison.Ordinal)),
                "The changed binding was never refused.", log).ConfigureAwait(false);
            await Assert.That(refused).IsEqualTo(0);
            await Assert.That(Render(pbr, backend, scene).AsSpan().SequenceEqual(before)).IsTrue();
            await Assert.That(log.Errors.Single()).Contains("Shaders.composite");

            var saved = Stopwatch.GetTimestamp();
            workspace.Edit(Tonemapped, "return applyTonemap(hdr, comp.tone.y, comp.tone.z, comp.tone.x) * float3(1.0, 0.25, 0.25);");
            await ApplyUntil(reload, () => log.Entries.Any(static entry => entry.Message.StartsWith("Engine program Shaders.composite now draws", StringComparison.Ordinal)),
                "The edit never replaced the program.", log).ConfigureAwait(false);
            var after = Render(pbr, backend, scene, frames: 1);
            Console.WriteLine($"Engine program save to new image: {Stopwatch.GetElapsedTime(saved).TotalMilliseconds:F0} ms " +
                $"({string.Join("; ", log.Entries.Select(static entry => entry.Message).Where(static message => message.Contains(" ms", StringComparison.Ordinal)))})");

            await Assert.That(after.AsSpan().SequenceEqual(before)).IsFalse();
            await Assert.That(ReferenceEquals(pbr.Materials, materials)).IsTrue();
            await Assert.That(log.Errors.Length).IsEqualTo(1);
        }
        finally
        {
            backend.Dispose();
        }
    }

    /// <summary>The backend refuses the third of the four exposure pipelines a replacement builds again: every feature goes
    /// back to the program it had, the frame draws as before, and nothing built on the way is left behind.</summary>
    [Test]
    public async Task a_replacement_the_backend_refuses_is_rolled_back_and_the_program_it_had_draws_again()
    {
        var backend = Backend();
        if (backend is null) return;
        try
        {
            var recording = new Baseline.RecordingRenderer(backend);
            using var pbr = new PbrRenderer(recording, new FeatureSwitches(), Size, Size);
            var scene = CubeScene(pbr);
            scene.Bloom = new PbrBloom { Enabled = true, Threshold = 0.2f };
            scene.Exposure = new PbrExposure { Enabled = true, CompensationEv = 0.5f };
            var before = Render(pbr, backend, scene);
            var residency = ShaderReloadTests.Residency(backend);
            const string Name = "Shaders.exposure";
            var original = pbr.EngineProgramForTest(Name);

            var built = 0;
            recording.Refuse = program => program.Modules[0].Wgsl.EndsWith("// refused\n", StringComparison.Ordinal) && ++built == 3;
            await Assert.That(() => pbr.ReloadEngineProgram(Name, Marked(original, "refused"))).Throws<InvalidOperationException>()
                .WithMessageContaining("Engine program 'Shaders.exposure' cannot be replaced: the backend refused");
            recording.Refuse = null;

            await Assert.That(built).IsEqualTo(3);
            await Assert.That(pbr.EngineProgramForTest(Name).Modules[0].Wgsl).IsEqualTo(original.Modules[0].Wgsl);
            await Assert.That(Render(pbr, backend, scene).AsSpan().SequenceEqual(before)).IsTrue().Because("the frame draws as before");
            await Assert.That(ShaderReloadTests.Residency(backend)).IsEqualTo(residency);
        }
        finally
        {
            backend.Dispose();
        }
    }

    /// <summary>The WGSL of every shader module Dawn holds.</summary>
    private static HashSet<string> LiveWgsl(IReadbackRenderer backend)
    {
        var device = Member(backend, "DeviceForTest");
        var cache = device.GetType().GetField("_shaderModuleCache", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(device)!;
        var entries = (IDictionary)cache.GetType().GetField("_entries", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(cache)!;
        var wgsl = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in entries.Keys) wgsl.Add((string)key.GetType().GetProperty("Wgsl")!.GetValue(key)!);
        return wgsl;
    }

    private static object Member(object owner, string name) =>
        owner.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(owner)
        ?? throw new MissingMemberException(owner.GetType().Name, name);
}
