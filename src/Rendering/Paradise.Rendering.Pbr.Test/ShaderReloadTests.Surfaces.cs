using System.Numerics;
using Paradise.Rendering.ShaderReload;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>Surface shaders reload (#557): an edit to a surface's file generates and compiles its four programs again,
/// as the build does, and replaces them together, in every pass they draw.</summary>
public partial class ShaderReloadTests
{
    /// <summary>A copy of one of this project's surface shaders to edit, in a directory of its own.</summary>
    private sealed class SurfaceWorkspace : IDisposable
    {
        private readonly string _original;

        private SurfaceWorkspace(string directory, SlangSurfaceSource surface, string original)
        {
            Directory = directory;
            Surface = surface;
            _original = original;
        }

        public string Directory { get; }
        public SlangSurfaceSource Surface { get; }

        public static SurfaceWorkspace Create(string name)
        {
            var built = Manifest.FindSurface(name) ?? throw new InvalidOperationException($"No surface shader '{name}' was built.");
            var directory = Path.Combine(Path.GetTempPath(), "paradise-surface-reload-test-" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(directory);
            var source = Path.Combine(directory, name + ".slang");
            var original = File.ReadAllText(built.Path);
            File.WriteAllText(source, original);
            return new SurfaceWorkspace(directory, built with { Path = source }, original);
        }

        public void Edit(string from, string to)
        {
            if (!_original.Contains(from, StringComparison.Ordinal)) throw new ArgumentException($"'{from}' is not in {Surface.Name}.", nameof(from));
            File.WriteAllText(Surface.Path, _original.Replace(from, to, StringComparison.Ordinal));
        }

        public void Append(string text) => File.WriteAllText(Surface.Path, _original + text);

        /// <summary>The surface as the file holds it now, compiled as the reloader compiles it.</summary>
        public PbrSurfaceShader Compile(string output)
        {
            var compilation = new SlangCompiler(Manifest).CompileSurface(Surface, Path.Combine(Directory, output));
            return compilation.Shader ?? throw new InvalidOperationException(
                string.Join("\n", compilation.Programs.Select(static program => program.Diagnostics)));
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

    private const string WaveRise = "wave.rise * v.time";
    private const string WaveRiseEdited = "wave.rise * 2.0 * v.time + 0.25";

    /// <summary>The wave surface's cube, lifted by its heightfield and rising, over a slab, under a shadowing light, with
    /// the prepass and motion vectors on; every pass is captured.</summary>
    private sealed class WaveStage : IDisposable
    {
        private readonly IReadbackRenderer _backend;
        private readonly TextureHandle _heightfield;
        private readonly PbrScene _scene;

        public WaveStage(IReadbackRenderer backend, PbrSurfaceShader wave, bool extended = false)
        {
            _backend = backend;
            Rig = new SurfaceShaderTests.Rig(backend, wave, extended);
            (_heightfield, var heightfield) = SurfaceShaderTests.Heightfield(backend, 0.3f);
            var material = Rig.Material(new PbrMaterialDesc { BaseColorFactor = new Vector4(0.8f, 0.5f, 0.3f, 1), RoughnessFactor = 0.5f },
                new WaveSurfaceParameters { HeightfieldTexture = heightfield, Rise = 0.5f });
            var slab = Rig.Pbr.Materials.AddDefaultMaterial(new Vector4(0.5f, 0.5f, 0.5f, 1));
            var (vertices, indices) = Procedural.UnitCube();
            var eye = new Vector3(0, 2.2f, 3.2f);
            _scene = new PbrScene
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
            _scene.Lights.Add(new PbrLight { Direction = Vector3.Normalize(new Vector3(0.6f, 1, 0.2f)), Intensity = 2, CastsShadows = true });
            _scene.Instances.Add(new PbrInstance
            {
                Mesh = new PbrMesh([Rig.Pbr.UploadPrimitive(vertices, indices, slab)]),
                Model = Matrix4x4.CreateScale(6, 0.1f, 6) * Matrix4x4.CreateTranslation(0, -0.6f, 0),
            });
            _scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([Rig.Pbr.UploadPrimitive(vertices, indices, material)]) });
        }

        public SurfaceShaderTests.Rig Rig { get; }

        public SurfaceShaderTests.Passes Render(int firstFrame, int frames) =>
            Rig.Render(_scene, frames, frame => _scene.ElapsedSeconds = frame * 0.1f, firstFrame);

        public void Dispose()
        {
            Rig.Dispose();
            _backend.DestroyTexture(_heightfield);
        }
    }

    /// <param name="extended">Whether the material draws through the surface's extended variant, which reloads with it.</param>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task a_surface_shaders_edit_shows_in_the_next_frame_in_the_main_pass_the_prepass_its_shadow_and_its_motion(bool extended)
    {
        var backend = Backend();
        if (backend is null) return;
        if (extended && backend.MaxSampledTexturesPerShaderStage < 26)
        {
            var allowed = backend.MaxSampledTexturesPerShaderStage;
            backend.Dispose();
            Skip.Test($"The device allows {allowed} sampled textures a stage.");
            return;
        }
        using var workspace = SurfaceWorkspace.Create("waveSurface");
        try
        {
            var original = workspace.Compile("original");
            workspace.Edit(WaveRise, WaveRiseEdited);
            var edited = workspace.Compile("edited");
            workspace.Edit(WaveRise, WaveRise);

            SurfaceShaderTests.Passes reference, stale, reloaded;
            using (var stage = new WaveStage(backend, edited, extended)) reference = stage.Render(0, 4);
            using (var stage = new WaveStage(backend, original, extended)) stale = stage.Render(0, 4);
            using (var stage = new WaveStage(backend, original, extended))
            {
                stage.Render(0, 3);
                var log = new Capture();
                using var reload = new MaterialProgramReloader(stage.Rig.Pbr, Manifest, log, s_watch);
                reload.Watch(stage.Rig.ProgramId, workspace.Surface);
                await Idle(reload).ConfigureAwait(false);

                var saved = System.Diagnostics.Stopwatch.GetTimestamp();
                workspace.Edit(WaveRise, WaveRiseEdited);
                await ApplyOnceReplaced(reload).ConfigureAwait(false);
                reloaded = stage.Render(3, 1);
                Console.WriteLine($"Surface save to new image on {Describe(backend)}: " +
                    $"{System.Diagnostics.Stopwatch.GetElapsedTime(saved).TotalMilliseconds:F0} ms ({Logged(log)})");
                await Assert.That(log.Errors).IsEmpty();
            }

            await Assert.That(reloaded.Errors).IsEmpty();
            foreach (var (pass, pick) in Pick)
            {
                await Assert.That(pick(reference).AsSpan().SequenceEqual(pick(stale))).IsFalse().Because($"the edit changes the {pass}");
                await Assert.That(pick(reloaded).AsSpan().SequenceEqual(pick(reference))).IsTrue()
                    .Because($"the {pass} after the reload is the edited surface's");
            }
        }
        finally
        {
            backend.Dispose();
        }
    }

    private static readonly (string Pass, Func<SurfaceShaderTests.Passes, byte[]> Pick)[] Pick =
    [
        ("main pass", static passes => passes.Color),
        ("prepass", static passes => passes.Prepass),
        ("shadow atlas", static passes => passes.Atlas),
        ("motion vectors", static passes => passes.Motion),
    ];

    /// <summary>A surface without a vertex hook leaves its opaque materials' shadows to the stock casters, but cuts its
    /// masked ones out by its own opacity: an edit to it must redraw the shadow views the cache would keep.</summary>
    [Test]
    public async Task a_masked_surfaces_edit_redraws_the_shadow_views_kept_from_earlier_frames()
    {
        var backend = Backend();
        if (backend is null) return;
        using var workspace = SurfaceWorkspace.Create("dissolveSurface");
        try
        {
            var original = workspace.Compile("original");
            workspace.Edit("input.objectPos.x < material.procColorB.y", "input.objectPos.z < material.procColorB.y");
            var edited = workspace.Compile("edited");

            (SurfaceShaderTests.Passes Passes, int KeptViews) Render(PbrSurfaceShader surface, PbrSurfaceShader? replacement)
            {
                using var rig = new SurfaceShaderTests.Rig(backend, surface);
                rig.Pbr.Pipeline.Find<ShadowFeature>()!.ForceRedraw = false;
                var material = rig.Material(new PbrMaterialDesc { AlphaMode = PbrAlphaMode.Mask, BaseColorFactor = Vector4.One });
                var (vertices, indices) = Procedural.UnitCube();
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
                };
                scene.Lights.Add(new PbrLight
                {
                    Type = PbrLightType.Point, Position = new Vector3(0.4f, 2.4f, 1.2f), Range = 10, Intensity = 12, CastsShadows = true,
                });
                scene.Instances.Add(new PbrInstance
                {
                    Mesh = new PbrMesh([rig.Pbr.UploadPrimitive(vertices, indices, material)]),
                    Model = Matrix4x4.CreateRotationY(0.6f),
                });
                rig.Render(scene, 3);
                if (replacement is not null) rig.Pbr.ReloadSurfaceShader(rig.ProgramId, replacement);
                return (rig.Render(scene, 1, firstFrame: 3), rig.Pbr.Pipeline.Find<ShadowFeature>()!.CacheStatistics.KeptViews);
            }

            var reference = Render(edited, null).Passes;
            var (stale, staleKept) = Render(original, null);
            var (reloaded, reloadedKept) = Render(original, edited);

            // Without the reload nothing a cached view compares changed: its views are kept.
            await Assert.That(staleKept).IsGreaterThan(0);
            await Assert.That(reloadedKept).IsEqualTo(0);
            await Assert.That(reloaded.Errors).IsEmpty();
            await Assert.That(reference.Atlas.AsSpan().SequenceEqual(stale.Atlas)).IsFalse();
            await Assert.That(reloaded.Atlas.AsSpan().SequenceEqual(reference.Atlas)).IsTrue();
            await Assert.That(reloaded.Prepass.AsSpan().SequenceEqual(reference.Prepass)).IsTrue();
        }
        finally
        {
            backend.Dispose();
        }
    }

    [Test]
    public async Task an_edit_that_adds_the_vertex_hook_is_refused_by_name_and_the_old_programs_keep_drawing()
    {
        var backend = Backend();
        if (backend is null) return;
        using var workspace = SurfaceWorkspace.Create("tintSurface");
        try
        {
            using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
            var programId = pbr.RegisterSurfaceShader(PbrSurfaceShader.Load(typeof(ShaderReloadTests).Assembly, "Shaders.tintSurface"));
            var scene = Scene(pbr, pbr.Materials.AddMaterial(Material() with { ProcColorA = new Vector3(0, 0, 0.25f) }, default, programId));
            var before = Render(pbr, backend, scene);
            var log = new Capture();
            using var reload = new MaterialProgramReloader(pbr, Manifest, log, s_watch);
            reload.Watch(programId, "tintSurface");
            reload.Watch(programId, workspace.Surface);
            await Idle(reload).ConfigureAwait(false);

            workspace.Append("\nvoid displace(inout SurfaceVertex v)\n{\n    v.position.y += 0.5;\n}\n");
            var replaced = await ApplyUntilLogged(reload, log,
                message => message.Contains("'Shaders.tintSurface'", StringComparison.Ordinal) && message.Contains("adds its vertex hook", StringComparison.Ordinal))
                .ConfigureAwait(false);
            await Assert.That(replaced).IsEqualTo(0).Because(Logged(log));
            await Assert.That(Render(pbr, backend, scene).AsSpan().SequenceEqual(before)).IsTrue();

            workspace.Edit("s.emissive += material.procColorA.rgb;", "s.emissive += material.procColorA.rgb * 3.0;");
            await ApplyOnceReplaced(reload).ConfigureAwait(false);
            await Assert.That(Render(pbr, backend, scene).AsSpan().SequenceEqual(before)).IsFalse();
        }
        finally
        {
            backend.Dispose();
        }
    }

    [Test]
    public async Task a_surface_that_removes_the_vertex_hook_is_refused_by_name()
    {
        var backend = Backend();
        if (backend is null) return;
        using var workspace = SurfaceWorkspace.Create("waveSurface");
        try
        {
            using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
            var programId = pbr.RegisterSurfaceShader(PbrSurfaceShader.Load(typeof(ShaderReloadTests).Assembly, "Shaders.waveSurface"));
            workspace.Edit("void displace(inout SurfaceVertex v)", "void unusedDisplace(inout SurfaceVertex v)");
            var hookless = workspace.Compile("hookless");

            await Assert.That(hookless.Displaces).IsFalse();
            await Assert.That(() => pbr.ReloadSurfaceShader(programId, hookless)).Throws<InvalidOperationException>()
                .WithMessageContaining("Surface shader 'Shaders.waveSurface' (material program 1) cannot be replaced: the edit removes its vertex hook");
        }
        finally
        {
            backend.Dispose();
        }
    }

    [Test]
    public async Task a_surface_is_replaced_only_whole_and_a_whole_program_only_as_one()
    {
        var backend = Backend();
        if (backend is null) return;
        try
        {
            using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
            var assembly = typeof(ShaderReloadTests).Assembly;
            var surface = PbrSurfaceShader.Load(assembly, "Shaders.tintSurface");
            var program = ShaderProgramLoader.Load(assembly, "Shaders." + Fixture);
            var surfaceId = pbr.RegisterSurfaceShader(surface);
            var programId = pbr.RegisterMaterialProgram(program);

            await Assert.That(() => pbr.ReloadMaterialProgram(surfaceId, surface.Main)).Throws<InvalidOperationException>()
                .WithMessageContaining("is a surface shader");
            await Assert.That(() => pbr.ReloadSurfaceShader(programId, surface)).Throws<InvalidOperationException>()
                .WithMessageContaining("is not a surface shader");
            await Assert.That(() => pbr.ReloadSurfaceShader(0, surface)).Throws<ArgumentException>();
            // A surface's programs come from one file: another surface's depth program reflects another material group.
            var mixed = surface with { Depth = PbrSurfaceShader.Load(assembly, "Shaders.waveSurface").Depth };
            await Assert.That(() => pbr.ReloadSurfaceShader(surfaceId, mixed)).Throws<InvalidOperationException>()
                .WithMessageContaining("depth and motion programs must declare the material group");
            pbr.ReloadSurfaceShader(surfaceId, surface);
        }
        finally
        {
            backend.Dispose();
        }
    }

    [Test]
    public async Task repeated_surface_reloads_leave_the_backend_holding_what_the_first_did()
    {
        var backend = Backend();
        if (backend is null) return;
        using var workspace = SurfaceWorkspace.Create("waveSurface");
        try
        {
            var variants = new PbrSurfaceShader[5];
            for (var i = 0; i < variants.Length; i++)
            {
                workspace.Edit(WaveRise, $"wave.rise * {i + 1}.0 * v.time");
                variants[i] = workspace.Compile($"variant{i}");
            }

            using var stage = new WaveStage(backend, PbrSurfaceShader.Load(typeof(ShaderReloadTests).Assembly, "Shaders.waveSurface"));
            var pbr = stage.Rig.Pbr;
            var frame = 0;
            stage.Render(frame, 2);
            frame += 2;

            pbr.ReloadSurfaceShader(stage.Rig.ProgramId, variants[0]);
            stage.Render(frame++, 1);
            var first = Residency(backend);
            var pipelines = SurfacePipelines(pbr);
            await Assert.That(pipelines.Sum()).IsGreaterThan(pbr.PipelineVariantCountForTest);
            foreach (var variant in variants.Skip(1))
            {
                pbr.ReloadSurfaceShader(stage.Rig.ProgramId, variant);
                await Assert.That(stage.Render(frame++, 1).Errors).IsEmpty();
            }

            await Assert.That(Residency(backend)).IsEqualTo(first);
            await Assert.That(SurfacePipelines(pbr)).IsEquivalentTo(pipelines);
        }
        finally
        {
            backend.Dispose();
        }
    }

    private static string Logged(Capture log) => string.Join(" | ", log.Entries.Select(static entry => entry.Message));

    /// <summary>The renderer's pipelines by kind: the main pass's, then each surface pass's.</summary>
    private static int[] SurfacePipelines(PbrRenderer pbr) =>
    [
        pbr.PipelineVariantCountForTest,
        .. Enum.GetValues<SurfacePass>().Select(pbr.SurfacePipelineCountForTest),
    ];
}
