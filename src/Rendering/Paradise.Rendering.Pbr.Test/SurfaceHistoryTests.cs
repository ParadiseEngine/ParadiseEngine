using System.Numerics;
using Paradise.Rendering.Pbr.Test.Baseline;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>When a frame has a surface history, and what a material may say of its past (#654, step 4). No test here needs a GPU.</summary>
public class SurfaceHistoryTests
{
    private sealed class Rig : IDisposable
    {
        public readonly ResourceTrackingRenderer Backend;
        public readonly PbrRenderer Pbr;
        public readonly PbrScene Scene;
        private readonly RecordingRenderer _recorder;

        /// <param name="records">False where a test measures what a frame allocates: what the recorder keeps would be in it.</param>
        public Rig(float scale = PbrUpscaling.Quality, bool taa = false, bool gpuDriven = false, bool records = true)
        {
            Backend = new ResourceTrackingRenderer { SupportsIndirectFirstInstance = gpuDriven, KeepCommands = records };
            _recorder = new RecordingRenderer(Backend);
            Pbr = new PbrRenderer(records ? _recorder : Backend, new FeatureSwitches(), 1280, 720);
            Scene = new RenderScaleScene(Pbr, gpuDriven ? ScaleEffects.GpuDriven : ScaleEffects.None).Scene;
            Scene.Upscaling.Scale = scale;
            Scene.Taa.Enabled = taa;
        }

        public MaterialResourceCache Materials => Pbr.Materials;
        public MotionVectorsFeature Motion => Pbr.Pipeline.Find<MotionVectorsFeature>()!;
        public RecordingRenderer.CapturedFrame Frame => _recorder.Frames[^1];
        public void DropNext() => _recorder.SubmissionsToDrop = 1;

        public PbrInstance Add(int material, float x = 0f)
        {
            var (vertices, indices) = Procedural.UnitCube();
            var instance = new PbrInstance
            {
                Mesh = new PbrMesh([Pbr.UploadPrimitive(vertices, indices, material)]), Model = Matrix4x4.CreateTranslation(x, 0.5f, 0f),
            };
            Scene.Instances.Add(instance);
            return instance;
        }

        public void Draw(int frames = 1)
        {
            for (var i = 0; i < frames; i++) Pbr.RenderFrame(Scene);
        }

        public bool Ran(string pass) => Pbr.LastPassNames.Contains(pass);
        public string[] Targets => [.. Backend.Textures.Values.Select(desc => desc.Name ?? "").Where(name => name.StartsWith("PbrSurfaceHistory", StringComparison.Ordinal)).Order(StringComparer.Ordinal)];
        public void Dispose() => Pbr.Dispose();
    }

    private static readonly PbrMaterialDesc s_screen = new() { History = new PbrHistory { Reactivity = 1f } };

    /// <summary>A scene that says nothing records what it did before materials could, whichever way it is resolved.</summary>
    [Test]
    [Arguments(1f, true, false)]
    [Arguments(1.5f, false, false)]
    [Arguments(1.5f, false, true)]
    public async Task a_scene_that_says_nothing_pays_nothing(float scale, bool taa, bool gpuDriven)
    {
        string Signature(Rig rig) => FrameSignature.Format("frame", rig.Frame);
        using var plain = new Rig(scale, taa, gpuDriven);
        using var unseen = new Rig(scale, taa, gpuDriven);
        plain.Add(plain.Materials.AddDefaultMaterial(Vector4.One));
        unseen.Add(unseen.Materials.AddDefaultMaterial(Vector4.One));
        // A material that says something and that no instance has is not seen.
        unseen.Materials.AddMaterial(s_screen);
        plain.Draw(5);
        unseen.Draw(5);
        await Assert.That(Signature(unseen)).IsEqualTo(Signature(plain));
        foreach (var rig in new[] { plain, unseen })
        {
            await Assert.That(rig.Targets).IsEmpty();
            await Assert.That(rig.Pbr.LastPassNames.Any(name => name is "MotionVectors.History" or "MotionVectors.NoHistory")).IsFalse();
            await Assert.That(rig.Motion.SurfaceHistoryDrawn).IsFalse();
        }
    }

    [Test]
    [Arguments(1f, true, false)]
    [Arguments(1.5f, false, false)]
    [Arguments(1.5f, false, true)]
    public async Task the_pass_comes_with_what_says_something_and_goes_a_frame_after_it(float scale, bool taa, bool gpuDriven)
    {
        using var rig = new Rig(scale, taa, gpuDriven);
        rig.Draw(3);
        var screen = rig.Add(rig.Materials.AddMaterial(s_screen));
        rig.Draw();
        await Assert.That(rig.Ran("MotionVectors.History") && rig.Ran("MotionVectors.NoHistory")).IsTrue();
        await Assert.That(rig.Targets).IsEquivalentTo(PbrTargets.SurfaceHistory);
        rig.Draw(3);
        await Assert.That(rig.Ran("MotionVectors.History")).IsTrue();
        await Assert.That(rig.Ran("MotionVectors.NoHistory")).IsFalse();

        rig.Scene.Instances.Remove(screen);
        rig.Draw();
        await Assert.That(rig.Ran("MotionVectors.History")).IsTrue();
        rig.Draw();
        await Assert.That(rig.Ran("MotionVectors.History")).IsFalse();
        // Out of the camera's view is the same as not there, on the path that knows.
        if (gpuDriven) return;
        rig.Scene.Instances.Add(screen);
        screen.Model = Matrix4x4.CreateTranslation(500f, 0f, 0f);
        rig.Draw(3);
        await Assert.That(rig.Ran("MotionVectors.History")).IsFalse();
        screen.Model = Matrix4x4.CreateTranslation(0f, 0.5f, 0f);
        rig.Draw();
        await Assert.That(rig.Ran("MotionVectors.NoHistory")).IsTrue();
    }

    [Test]
    public async Task a_dropped_frame_leaves_the_target_it_would_have_written()
    {
        using var rig = new Rig();
        var material = rig.Materials.AddMaterial(new PbrMaterialDesc());
        rig.Add(material);
        string Written()
        {
            var at = -1;
            foreach (var command in rig.Frame.Commands)
            {
                if (command.Kind is RenderCommandKind.BeginPass or RenderCommandKind.BeginComputePass) at++;
                if (command.Kind != RenderCommandKind.BeginPass || rig.Pbr.LastPassNames[at] != "MotionVectors.History") continue;
                return rig.Backend.Textures[rig.Backend.Views[rig.Frame.Passes[command.BeginPass.PassIndex][0].ColorView].Texture].Name!;
            }
            return "";
        }
        rig.Materials.SetTextureShift(material, new Vector2(0.1f, 0f));
        rig.Draw(2);
        var first = Written();
        rig.Materials.SetTextureShift(material, new Vector2(0.2f, 0f));
        rig.DropNext();
        rig.Draw();
        // The picture moved by both steps since the last frame that was shown.
        rig.Materials.SetTextureShift(material, new Vector2(0.3f, 0f));
        await Assert.That(Vector2.Distance(rig.Materials.HistoryOf(material)!.TexcoordMotion, new Vector2(-0.2f, 0f))).IsLessThan(1e-5f);
        rig.Draw();
        var second = Written();
        await Assert.That(PbrTargets.SurfaceHistory).Contains(first).And.Contains(second);
        await Assert.That(second).IsNotEqualTo(first);
        await Assert.That(rig.Materials.HistoryOf(material)!.TexcoordMotion).IsEqualTo(Vector2.Zero);
    }

    [Test]
    public async Task a_materials_reactivity_follows_from_what_it_is()
    {
        using var rig = new Rig();
        MaterialHistory? Of(PbrMaterialDesc description) => rig.Materials.HistoryOf(rig.Materials.AddMaterial(description));
        var blended = new PbrMaterialDesc { AlphaMode = PbrAlphaMode.Blend };
        await Assert.That(Of(new PbrMaterialDesc())).IsNull();
        await Assert.That(Of(blended)).IsNull();
        await Assert.That(Of(new PbrMaterialDesc { History = new PbrHistory() })!.Reactivity).IsEqualTo(0f);
        // Below zero stands for the opacity.
        await Assert.That(Of(blended with { History = new PbrHistory() })!.Reactivity).IsLessThan(0f);
        await Assert.That(Of(blended with { History = new PbrHistory { FollowsSurface = true } })!.Reactivity).IsEqualTo(0f);
        foreach (var (given, taken) in new[] { (0.4f, 0.4f), (-3f, 0f), (7f, 1f), (float.NaN, 0f) })
            await Assert.That(Of(blended with { History = new PbrHistory { Reactivity = given } })!.Reactivity).IsEqualTo(taken);
        await Assert.That(Of(blended with { History = new PbrHistory() })!.Places).IsFalse();
        await Assert.That(Of(blended with { History = new PbrHistory { FollowsSurface = true } })!.Places).IsTrue();
        await Assert.That(Of(s_screen)!.Places).IsFalse();
    }

    /// <summary>Every texture moves by the shift in the mesh's coordinates, whatever its own transform; the motion is what is left of a
    /// shift that wraps by whole repeats.</summary>
    [Test]
    public async Task a_texture_shift_moves_every_texture_alike()
    {
        using var rig = new Rig();
        var description = new PbrMaterialDesc
        {
            BaseColorUvTransform = new PbrUvTransform(new Vector2(0.1f, 0.2f), new Vector2(2f, 4f), 0.3f),
            EmissiveUvTransform = new PbrUvTransform(Vector2.Zero, new Vector2(1f, 0.5f), 0f),
        };
        var material = rig.Materials.AddMaterial(description);
        var ubo = rig.Backend.Buffers.Single(entry => entry.Value.Name == $"PbrMaterial[{material}]").Key;
        // Less than half a repeat of the base color: a frame that moves further has the same picture as one that moves back.
        var shift = new Vector2(0.15f, -0.05f);
        rig.Materials.SetTextureShift(material, shift);
        var uniforms = System.Runtime.InteropServices.MemoryMarshal.Read<MaterialUniformsGpu>(rig.Backend.BufferData[ubo]);
        static Vector2 Apply(UvTransformGpu transform, Vector2 uv) => new(
            transform.U.X * uv.X + transform.U.Y * uv.Y + transform.U.Z, transform.V.X * uv.X + transform.V.Y * uv.Y + transform.V.Z);
        var at = new Vector2(0.6f, 0.7f);
        foreach (var (moved, original) in new[] { (uniforms.BaseColorUv, description.BaseColorUvTransform), (uniforms.EmissiveUv, description.EmissiveUvTransform) })
            await Assert.That(Vector2.Distance(Apply(moved, at + shift), Vector2.Transform(at, original.ToMatrix()))).IsLessThan(1e-5f);
        await Assert.That(Vector2.Distance(rig.Materials.HistoryOf(material)!.TexcoordMotion, -shift)).IsLessThan(1e-5f);

        // One repeat of the base color along U is half a texture coordinate, without a turn.
        var sign = rig.Materials.AddMaterial(new PbrMaterialDesc { BaseColorUvTransform = new PbrUvTransform(Vector2.Zero, new Vector2(2f, 1f), 0f) });
        rig.Add(sign);
        rig.Materials.SetTextureShift(sign, new Vector2(0.48f, 0f));
        rig.Draw(2);
        rig.Materials.SetTextureShift(sign, new Vector2(0.01f, 0f));
        await Assert.That(Vector2.Distance(rig.Materials.HistoryOf(sign)!.TexcoordMotion, new Vector2(-0.03f, 0f))).IsLessThan(1e-5f);

        await Assert.That(() => rig.Materials.SetTextureShift(sign, new Vector2(float.NaN, 0f))).Throws<ArgumentOutOfRangeException>();
        rig.Scene.Instances.Clear();
        await Assert.That(rig.Materials.HasHistories).IsTrue();
        await Assert.That(rig.Materials.ReleaseMaterial(sign) && rig.Materials.ReleaseMaterial(material)).IsTrue();
        await Assert.That(rig.Materials.HasHistories).IsFalse();
        rig.Draw(3);
        await Assert.That(rig.Targets).IsEmpty();
    }

    [Test]
    public async Task a_surface_says_something_where_its_file_has_the_hook()
    {
        static PbrSurfaceShader Load(string name) => PbrSurfaceShader.Load(typeof(SurfaceHistoryTests).Assembly, "Shaders." + name);
        foreach (var name in new[] { "plainSurface", "waveSurface", "scrollSurface" }) await Assert.That(Load(name).Reprojects).IsFalse();
        foreach (var name in new[] { "signSurface", "screenSurface", "waterSurface" })
        {
            await Assert.That(Load(name).Reprojects).IsTrue();
            await Assert.That(Load(name).Displaces).IsFalse();
        }
        using var rig = new Rig();
        var sign = rig.Pbr.RegisterSurfaceShader(Load("signSurface"));
        await Assert.That(rig.Materials.HistoryOf(rig.Materials.AddMaterial(new PbrMaterialDesc(), default, sign))!.Places).IsTrue();
        var error = Assert.Throws<InvalidOperationException>(() => rig.Pbr.ReloadSurfaceShader(sign, Load("signSurface") with { Reprojects = false }));
        await Assert.That(error!.Message).Contains("reproject");
        rig.Pbr.ReloadSurfaceShader(sign, Load("signSurface"));
    }

    /// <summary>A cut-out picture that moves casts another shadow, so a shadow view kept from the frame before is drawn again.</summary>
    [Test]
    public async Task a_moved_cutout_recuts_its_shadow()
    {
        using var rig = new Rig();
        var cutout = rig.Materials.AddMaterial(new PbrMaterialDesc { AlphaMode = PbrAlphaMode.Mask });
        var solid = rig.Materials.AddMaterial(new PbrMaterialDesc());
        rig.Add(cutout);
        foreach (var material in new[] { cutout, solid }) rig.Materials.SetTextureShift(material, new Vector2(0.1f, 0f));
        await Assert.That(rig.Materials.CoverageShifted(cutout)).IsTrue();
        await Assert.That(rig.Materials.CoverageShifted(solid)).IsFalse();
        rig.Draw();
        await Assert.That(rig.Materials.CoverageShifted(cutout)).IsFalse();
    }

    [Test]
    public async Task drawing_it_allocates_nothing()
    {
        using var rig = new Rig(records: false);
        var material = rig.Materials.AddMaterial(new PbrMaterialDesc { AlphaMode = PbrAlphaMode.Blend, History = new PbrHistory() });
        rig.Add(material);
        rig.Add(rig.Materials.AddMaterial(s_screen), 1f);
        using var plain = new Rig(records: false);
        plain.Add(plain.Materials.AddMaterial(new PbrMaterialDesc { AlphaMode = PbrAlphaMode.Blend }));
        plain.Add(plain.Materials.AddDefaultMaterial(Vector4.One), 1f);
        static long Allocated(Rig rig)
        {
            rig.Draw(20);
            var before = GC.GetAllocatedBytesForCurrentThread();
            rig.Draw(20);
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }
        var (said, nothing) = (Allocated(rig), Allocated(plain));
        TestContext.Current?.Output.WriteLine($"HISTORY allocates {said / 20} bytes a frame, {nothing / 20} without");
        await Assert.That(said).IsLessThanOrEqualTo(nothing);
    }
}
