using TUnit.Assertions.Enums;
using System.Numerics;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>The scene-color capture seam end to end: enabling capture splits the main pass and
/// leaves opaque-only scenes pixel-identical; a blend material running refractionFixture.slang
/// provably samples the opaque scene BEHIND it through its group-2 extra entry; Resize recreates
/// the view, raises the event, and <see cref="MaterialResourceCache.UpdateExtraEntry"/> rebinds a
/// live material to the new view.</summary>
public class SceneColorCaptureTests
{
    /// <summary>Flip the capture switch and let the pipeline adopt it NOW. A switch is adopted at
    /// the start of a frame, so a host that wants to bind a material to the view before the next
    /// one begins the frame itself — which is what BeginFrame is public for.</summary>
    private static void SetCapture(PbrRenderer pbr, bool enabled)
    {
        pbr.Switches.Set(PbrFeatures.SceneColorCapture.Id, enabled);
        pbr.Pipeline.BeginFrame();
    }

    /// <summary>The capture feature, reached the way anything reaches a feature.</summary>
    private static SceneColorCaptureFeature Capture(PbrRenderer pbr) =>
        pbr.Pipeline.Find<SceneColorCaptureFeature>()!;

    private static IReadbackRenderer? TryCreateHeadlessOrSkip(uint width = 64, uint height = 64)
    {
        try
        {
            return TestBackend.CreateHeadless(width, height);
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

    private static PbrScene BuildScene(PbrRenderer pbr, Vector4 opaqueColor)
    {
        var (vertices, indices) = Procedural.UnitCube();
        var materialId = pbr.Materials.AddDefaultMaterial(opaqueColor);
        var mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, materialId)]);

        var scene = new PbrScene
        {
            Camera = new PbrCamera
            {
                View = PbrMath.LookAt(new Vector3(0f, 0.6f, 2.6f), Vector3.Zero, Vector3.UnitY),
                Projection = PbrMath.Perspective(MathF.PI / 3f, 1f, 0.1f, 100f),
                Position = new Vector3(0f, 0.6f, 2.6f),
            },
        };
        scene.Lights.Add(new PbrLight
        {
            Type = PbrLightType.Directional,
            Direction = Vector3.Normalize(new Vector3(0.4f, 1f, 0.5f)),
            Intensity = 1.2f,
        });
        scene.Instances.Add(new PbrInstance { Mesh = mesh });
        return scene;
    }

    private static PbrMaterialDesc BlendMaterial(uint width, uint height) => new PbrMaterialDesc
    {
        Name = "capture-consumer",
        RoughnessFactor = 0.5f,
        AlphaMode = PbrAlphaMode.Blend,
        // The fixture reads the screen size from the free procColorA lanes (ProcKind stays 0).
        ProcColorA = new Vector3(width, height, 0f),
    };

    [Test]
    public async Task capture_is_pixel_neutral_for_scenes_without_blend_materials()
    {
        var renderer = TryCreateHeadlessOrSkip();
        if (renderer is null) return;
        try
        {
            using var pbr = new PbrRenderer(renderer, new FeatureSwitches(), 64, 64);
            var scene = BuildScene(pbr, new Vector4(0.2f, 0.7f, 0.3f, 1f));

            for (var i = 0; i < 2; i++) pbr.RenderFrame(scene);
            var off = (byte[])renderer.ReadbackColor(out _, out _).Clone();

            SetCapture(pbr, true);
            await Assert.That(Capture(pbr).View.IsValid).IsTrue();
            for (var i = 0; i < 2; i++) pbr.RenderFrame(scene);
            var on = renderer.ReadbackColor(out _, out _);

            // The split (Clear A / blit / Load B) must not change a single pixel of an
            // opaque-only frame — the same draws hit the same targets with the same state.
            await Assert.That(off.AsSpan().SequenceEqual(on)).IsTrue();

            SetCapture(pbr, false);
            await Assert.That(Capture(pbr).View.IsValid).IsFalse();
        }
        finally
        {
            renderer.Dispose();
        }
    }

    [Test]
    public async Task a_blend_material_samples_the_opaque_scene_behind_it()
    {
        var renderer = TryCreateHeadlessOrSkip();
        if (renderer is null) return;
        try
        {
            using var pbr = new PbrRenderer(renderer, new FeatureSwitches(), 64, 64);
            SetCapture(pbr, true);

            var program = ShaderProgramLoader.Load(typeof(SceneColorCaptureTests).Assembly, "Shaders.refractionFixture");
            var programId = pbr.RegisterMaterialProgram(program);
            var material = BlendMaterial(64, 64);
            var materialId = pbr.Materials.AddMaterial(in material, default, programId, [BindGroupEntryDesc.ForTextureView(7, Capture(pbr).View)]);

            // A RED opaque cube behind, and a capture-consuming blend quad in front of the camera.
            var scene = BuildScene(pbr, new Vector4(0.9f, 0.05f, 0.05f, 1f));
            var (vertices, indices) = Procedural.UnitCube();
            var quadMesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, materialId)]);
            scene.Instances.Add(new PbrInstance
            {
                Mesh = quadMesh,
                Model = Matrix4x4.CreateScale(new Vector3(1.2f, 1.2f, 0.02f))
                    * Matrix4x4.CreateTranslation(0f, 0.4f, 1.2f),
            });

            for (var i = 0; i < 3; i++) pbr.RenderFrame(scene);
            var pixels = renderer.ReadbackColor(out var w, out var h);

            // Center pixel: the blend quad covers it, and the fixture emits the CAPTURED color at
            // this exact screen position — the red cube. If capture were broken (zero texture,
            // stale view, wrong pass order) this reads black or clear-color blue instead.
            var idx = (int)((h / 2) * w + (w / 2)) * 4;
            var b = pixels[idx + 0];
            var r = pixels[idx + 2];
            await Assert.That((int)r).IsGreaterThan(120);
            await Assert.That((int)r).IsGreaterThan(b + 40);
        }
        finally
        {
            renderer.Dispose();
        }
    }

    /// <summary>The target-following path: no view handle, no event, no rebind. The material
    /// names the target and the cache keeps the binding current.</summary>
    [Test]
    public async Task a_material_that_follows_the_scene_color_target_samples_it_without_an_event()
    {
        var renderer = TryCreateHeadlessOrSkip();
        if (renderer is null) return;
        try
        {
            using var pbr = new PbrRenderer(renderer, new FeatureSwitches(), 64, 64);
            SetCapture(pbr, true);

            var program = ShaderProgramLoader.Load(typeof(SceneColorCaptureTests).Assembly, "Shaders.refractionFixture");
            var programId = pbr.RegisterMaterialProgram(program);
            var material = BlendMaterial(64, 64);
            var materialId = pbr.Materials.AddMaterial(in material, default, programId, [], [new MaterialTarget(7, PbrTargets.SceneColor)]);

            var scene = BuildScene(pbr, new Vector4(0.9f, 0.05f, 0.05f, 1f));
            var (vertices, indices) = Procedural.UnitCube();
            scene.Instances.Add(new PbrInstance
            {
                Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, materialId)]),
                Model = Matrix4x4.CreateScale(new Vector3(1.2f, 1.2f, 0.02f)) * Matrix4x4.CreateTranslation(0f, 0.4f, 1.2f),
            });

            for (var i = 0; i < 3; i++) pbr.RenderFrame(scene);
            var pixels = renderer.ReadbackColor(out var w, out var h);
            var idx = (int)((h / 2) * w + (w / 2)) * 4;
            var b = pixels[idx + 0];
            var r = pixels[idx + 2];

            await Assert.That(pbr.Materials.TargetsOf(materialId).ToArray()).IsEquivalentTo([PbrTargets.SceneColor], CollectionOrdering.Matching);
            await Assert.That((int)r).IsGreaterThan(120);
            await Assert.That((int)r).IsGreaterThan(b + 40);
        }
        finally
        {
            renderer.Dispose();
        }
    }

    /// <summary>What used to need SceneColorViewChanged: the resize retires the view, and the
    /// next frame binds the new one with nobody subscribed to anything. The scene turns green
    /// after the resize, because the OLD texture still holds the red capture and a group left
    /// pointing at it would keep sampling red — which is exactly what the old event guarded.</summary>
    [Test]
    public async Task a_followed_target_survives_resize_with_no_rebind()
    {
        var renderer = TryCreateHeadlessOrSkip();
        if (renderer is null) return;
        try
        {
            using var pbr = new PbrRenderer(renderer, new FeatureSwitches(), 64, 64);
            SetCapture(pbr, true);
            var oldView = Capture(pbr).View;

            var program = ShaderProgramLoader.Load(typeof(SceneColorCaptureTests).Assembly, "Shaders.refractionFixture");
            var programId = pbr.RegisterMaterialProgram(program);
            var material = BlendMaterial(96, 96);
            var materialId = pbr.Materials.AddMaterial(in material, default, programId, [], [new MaterialTarget(7, PbrTargets.SceneColor)]);
            var (vertices, indices) = Procedural.UnitCube();
            var quad = new PbrMesh([pbr.UploadPrimitive(vertices, indices, materialId)]);
            var quadModel = Matrix4x4.CreateScale(new Vector3(1.2f, 1.2f, 0.02f)) * Matrix4x4.CreateTranslation(0f, 0.4f, 1.2f);

            var red = BuildScene(pbr, new Vector4(0.9f, 0.05f, 0.05f, 1f));
            red.Instances.Add(new PbrInstance { Mesh = quad, Model = quadModel });
            for (var i = 0; i < 2; i++) pbr.RenderFrame(red);

            renderer.Resize(96, 96);
            pbr.Resize(96, 96);
            var green = BuildScene(pbr, new Vector4(0.05f, 0.9f, 0.05f, 1f));
            green.Instances.Add(new PbrInstance { Mesh = quad, Model = quadModel });
            for (var i = 0; i < 3; i++) pbr.RenderFrame(green);
            var pixels = renderer.ReadbackColor(out var w, out var h);
            var idx = (int)((h / 2) * w + (w / 2)) * 4;
            var g = pixels[idx + 1];
            var r = pixels[idx + 2];

            await Assert.That(Capture(pbr).View).IsNotEqualTo(oldView);
            await Assert.That((int)g).IsGreaterThan(120);
            await Assert.That((int)g).IsGreaterThan(r + 40);
        }
        finally
        {
            renderer.Dispose();
        }
    }

    /// <summary>A lower render scale (#654) replaces the capture inside the frame that takes it: a material that follows the target and
    /// one a host rebinds in <see cref="SceneColorCaptureFeature.ViewChanged"/> both read the new one in that frame. The scene turns
    /// green with the scale, as the old texture still holds red.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task a_scale_change_replaces_the_capture_within_its_frame(bool follows)
    {
        var renderer = TryCreateHeadlessOrSkip(96, 96);
        if (renderer is null) return;
        using (renderer)
        {
            using var pbr = new PbrRenderer(renderer, new FeatureSwitches(), 96, 96);
            SetCapture(pbr, true);
            var capture = Capture(pbr);
            var program = ShaderProgramLoader.Load(typeof(SceneColorCaptureTests).Assembly, "Shaders.refractionFixture");
            var programId = pbr.RegisterMaterialProgram(program);
            var material = BlendMaterial(48, 48);
            var materialId = follows
                ? pbr.Materials.AddMaterial(in material, default, programId, [], [new MaterialTarget(7, PbrTargets.SceneColor)])
                : pbr.Materials.AddMaterial(in material, default, programId, [BindGroupEntryDesc.ForTextureView(7, capture.View)]);
            var raised = 0;
            capture.ViewChanged += () =>
            {
                raised++;
                if (!follows) pbr.Materials.UpdateExtraEntry(materialId, BindGroupEntryDesc.ForTextureView(7, capture.View));
            };
            var (vertices, indices) = Procedural.UnitCube();
            var quad = new PbrMesh([pbr.UploadPrimitive(vertices, indices, materialId)]);
            PbrScene Scene(Vector4 color)
            {
                var scene = BuildScene(pbr, color);
                scene.Instances.Add(new PbrInstance
                {
                    Mesh = quad,
                    Model = Matrix4x4.CreateScale(new Vector3(1.2f, 1.2f, 0.02f)) * Matrix4x4.CreateTranslation(0f, 0.4f, 1.2f),
                });
                return scene;
            }
            var red = Scene(new Vector4(0.9f, 0.05f, 0.05f, 1f));
            for (var i = 0; i < 2; i++) pbr.RenderFrame(red);
            var oldView = capture.View;
            await Assert.That(raised).IsEqualTo(0);

            var green = Scene(new Vector4(0.05f, 0.9f, 0.05f, 1f));
            green.Upscaling.Scale = PbrUpscaling.Performance;
            TestBackend.PushValidationScope(renderer);
            pbr.RenderFrame(green);
            await Assert.That(TestBackend.PopValidationScope(renderer)).IsEmpty();
            var pixels = renderer.ReadbackColor(out var w, out var h);
            var center = (int)((h / 2) * w + (w / 2)) * 4;
            await Assert.That(raised).IsEqualTo(1);
            await Assert.That(capture.View).IsNotEqualTo(oldView);
            await Assert.That((int)pixels[center + 1]).IsGreaterThan(120);
            await Assert.That((int)pixels[center + 1]).IsGreaterThan(pixels[center + 2] + 40);
        }
    }

    /// <summary>With capture off the target does not exist; the binding is black, never
    /// dangling, and the fixture that emits the captured color emits nothing.</summary>
    [Test]
    public async Task a_followed_target_reads_black_while_capture_is_off()
    {
        var renderer = TryCreateHeadlessOrSkip();
        if (renderer is null) return;
        try
        {
            using var pbr = new PbrRenderer(renderer, new FeatureSwitches(), 64, 64);

            var program = ShaderProgramLoader.Load(typeof(SceneColorCaptureTests).Assembly, "Shaders.refractionFixture");
            var programId = pbr.RegisterMaterialProgram(program);
            var material = BlendMaterial(64, 64);
            var materialId = pbr.Materials.AddMaterial(in material, default, programId, [], [new MaterialTarget(7, PbrTargets.SceneColor)]);
            var scene = BuildScene(pbr, new Vector4(0.9f, 0.05f, 0.05f, 1f));
            var (vertices, indices) = Procedural.UnitCube();
            scene.Instances.Add(new PbrInstance
            {
                Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, materialId)]),
                Model = Matrix4x4.CreateScale(new Vector3(1.2f, 1.2f, 0.02f)) * Matrix4x4.CreateTranslation(0f, 0.4f, 1.2f),
            });

            for (var i = 0; i < 2; i++) pbr.RenderFrame(scene);
            var pixels = renderer.ReadbackColor(out var w, out var h);
            var idx = (int)((h / 2) * w + (w / 2)) * 4;
            var r = pixels[idx + 2];

            await Assert.That((int)r).IsLessThan(60);
        }
        finally
        {
            renderer.Dispose();
        }
    }

    [Test]
    public async Task resize_recreates_the_view_raises_the_event_and_update_extra_entry_rebinds()
    {
        var renderer = TryCreateHeadlessOrSkip();
        if (renderer is null) return;
        try
        {
            using var pbr = new PbrRenderer(renderer, new FeatureSwitches(), 64, 64);
            SetCapture(pbr, true);
            var oldView = Capture(pbr).View;

            var program = ShaderProgramLoader.Load(typeof(SceneColorCaptureTests).Assembly, "Shaders.refractionFixture");
            var programId = pbr.RegisterMaterialProgram(program);
            var material = BlendMaterial(96, 96);
            var materialId = pbr.Materials.AddMaterial(in material, default, programId, [BindGroupEntryDesc.ForTextureView(7, Capture(pbr).View)]);

            var raised = 0;
            Capture(pbr).ViewChanged += () => raised++;

            renderer.Resize(96, 96);
            pbr.Resize(96, 96);

            await Assert.That(raised).IsEqualTo(1);
            await Assert.That(Capture(pbr).View.IsValid).IsTrue();
            await Assert.That(Capture(pbr).View).IsNotEqualTo(oldView);

            // The game-side rebind the event exists for — then the frame renders with the fresh
            // view (an unbound stale view would surface as a Dawn error / dropped draws).
            pbr.Materials.UpdateExtraEntry(materialId, BindGroupEntryDesc.ForTextureView(7, Capture(pbr).View));
            var scene = BuildScene(pbr, new Vector4(0.2f, 0.7f, 0.3f, 1f));
            pbr.RenderFrame(scene);
        }
        finally
        {
            renderer.Dispose();
        }
    }

    [Test]
    public async Task capture_alpha_carries_the_opaque_scene_depth()
    {
        var renderer = TryCreateHeadlessOrSkip();
        if (renderer is null) return;
        try
        {
            using var pbr = new PbrRenderer(renderer, new FeatureSwitches(), 64, 64);
            SetCapture(pbr, true);

            var program = ShaderProgramLoader.Load(typeof(SceneColorCaptureTests).Assembly, "Shaders.depthProbeFixture");
            var programId = pbr.RegisterMaterialProgram(program);
            var material = BlendMaterial(64, 64);
            var materialId = pbr.Materials.AddMaterial(in material, default, programId, [BindGroupEntryDesc.ForTextureView(7, Capture(pbr).View)]);

            // An opaque cube in the middle distance, and a fullscreen-ish probe quad in front of
            // the camera visualizing captured DEPTH as grayscale.
            var scene = BuildScene(pbr, new Vector4(0.9f, 0.05f, 0.05f, 1f));
            var (vertices, indices) = Procedural.UnitCube();
            var probeMesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, materialId)]);
            scene.Instances.Add(new PbrInstance
            {
                Mesh = probeMesh,
                Model = Matrix4x4.CreateScale(new Vector3(6f, 6f, 0.02f))
                    * Matrix4x4.CreateTranslation(0f, 0.6f, 1.2f),
            });

            for (var i = 0; i < 3; i++) pbr.RenderFrame(scene);
            var pixels = renderer.ReadbackColor(out var w, out var h);

            // The probe amplifies reversed depth: over the cube it reads white, over the cleared
            // background black — a contrast no tonemap flattens.
            var center = pixels[(int)((h / 2) * w + (w / 2)) * 4 + 2];
            var corner = pixels[(int)(2 * w + 2) * 4 + 2];
            await Assert.That((int)center).IsGreaterThan(corner + 60);
        }
        finally
        {
            renderer.Dispose();
        }
    }

    [Test]
    public async Task disabling_capture_raises_the_event_with_an_invalid_view()
    {
        var renderer = TryCreateHeadlessOrSkip();
        if (renderer is null) return;
        try
        {
            using var pbr = new PbrRenderer(renderer, new FeatureSwitches(), 64, 64);
            SetCapture(pbr, true);

            var raised = 0;
            var viewValidInHandler = true;
            Capture(pbr).ViewChanged += () =>
            {
                raised++;
                viewValidInHandler = Capture(pbr).View.IsValid;
            };

            // Disable must notify too — a subscriber still bound to the old view is otherwise
            // left holding a bind group over a destroyed resource. In the handler the view is
            // already INVALID: unbind/repoint, never re-bind it.
            SetCapture(pbr, false);
            await Assert.That(raised).IsEqualTo(1);
            await Assert.That(viewValidInHandler).IsFalse();
        }
        finally
        {
            renderer.Dispose();
        }
    }

    [Test]
    public async Task update_extra_entry_validates_binding_and_kind()
    {
        var renderer = TryCreateHeadlessOrSkip();
        if (renderer is null) return;
        try
        {
            using var pbr = new PbrRenderer(renderer, new FeatureSwitches(), 64, 64);
            SetCapture(pbr, true);
            var program = ShaderProgramLoader.Load(typeof(SceneColorCaptureTests).Assembly, "Shaders.refractionFixture");
            var programId = pbr.RegisterMaterialProgram(program);
            var material = BlendMaterial(64, 64);
            var materialId = pbr.Materials.AddMaterial(in material, default, programId, [BindGroupEntryDesc.ForTextureView(7, Capture(pbr).View)]);

            // Standard slots are off limits.
            await Assert.That(() => pbr.Materials.UpdateExtraEntry(
                materialId, BindGroupEntryDesc.ForTextureView(2, Capture(pbr).View))).Throws<ArgumentException>();
            // Unknown extra binding.
            await Assert.That(() => pbr.Materials.UpdateExtraEntry(
                materialId, BindGroupEntryDesc.ForTextureView(9, Capture(pbr).View))).Throws<ArgumentException>();
            // Kind mismatch: a sampler where the program declares a texture.
            var sampler = renderer.CreateSampler(new SamplerDesc(
                "WrongKind",
                SamplerAddressMode.ClampToEdge, SamplerAddressMode.ClampToEdge, SamplerAddressMode.ClampToEdge,
                SamplerFilterMode.Linear, SamplerFilterMode.Linear, SamplerFilterMode.Nearest, 1));
            await Assert.That(() => pbr.Materials.UpdateExtraEntry(
                materialId, BindGroupEntryDesc.ForSampler(7, sampler))).Throws<ArgumentException>();
        }
        finally
        {
            renderer.Dispose();
        }
    }
}
