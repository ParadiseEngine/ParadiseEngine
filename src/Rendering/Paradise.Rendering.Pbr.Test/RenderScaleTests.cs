using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using Paradise.Features;
using Paradise.Rendering.Graph;
using Paradise.Rendering.Pbr.Test.Baseline;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>The render size and the output size (#654): what every target, pass and uniform of a frame uses, and how the two
/// change. No test here needs a GPU.</summary>
public class RenderScaleTests
{
    private static readonly FrameSize s_output = new(1279, 719);

    private enum Side { Render, Output }

    // Every target a frame writes is on one of these lists. A new one fails the test until it is on the list of the size it has.
    private static readonly string[] s_renderSized =
    [
        PbrTargets.Depth, PbrTargets.Hdr, PbrTargets.SceneColor, PbrTargets.PrepassNormal, PbrTargets.PrepassDepth, PbrTargets.OccluderDepth,
        PbrTargets.MotionVectors, PbrTargets.MotionDepth, .. PbrTargets.SurfaceHistory, PbrTargets.SsrHistory, PbrTargets.FogColor,
        "PbrTaaColor0", "PbrTaaColor1", "PbrTaaDepth0", "PbrTaaDepth1", "PbrUpscaleMotion", "PbrUpscaleSurface0", "PbrUpscaleSurface1",
    ];

    private static readonly string[] s_outputSized =
    [
        "PbrUpscaledColor", "PbrUpscaleColor0", "PbrUpscaleColor1", "PbrExposedColor", "PbrPostDepthOfField", "PbrPostMotionBlur", PbrTargets.DisplayColor, "PbrPostColorGrading",
        "PbrPostLensDistortion", "PbrPostChromaticAberration", "PbrPostVignette", "PbrPostFilmGrain", "PbrPostSharpening", "PbrFxaaColor",
    ];

    private static readonly string[] s_sizedByTheirOwn =
    [
        PbrTargets.ShadowArray, PbrTargets.FogIntegrated, .. PbrTargets.FogScattering, .. PbrTargets.GiIrradiance, .. PbrTargets.GiVisibility,
        "PbrExposure0", "PbrExposure1", "Pbr.FallbackShadowDepth",
    ];

    // What stays at the render size and is read after the stretch, by the post effects alone: they share one bind group, so the
    // display effects bind what only depth of field and motion blur read.
    private static readonly string[] s_readAcross = [PbrTargets.PrepassDepth, PbrTargets.MotionVectors];

    // The uniform buffers that hold a frame size, and which.
    private static readonly Dictionary<string, Side[]> s_uniformSizes = new()
    {
        ["PbrSsaoUniforms"] = [Side.Render],
        ["PbrOcclusionUniforms"] = [Side.Render],
        ["PbrGpuCullUniforms"] = [Side.Render],
        ["PbrGpuDepthTileUniforms"] = [Side.Render],
        ["PbrSsrUniforms"] = [Side.Render],
        ["PbrRtaoUniforms"] = [Side.Render],
        ["PbrLightCullUniforms"] = [Side.Render],
        ["PbrFogUniforms"] = [Side.Render],
        ["PbrTaaUniforms"] = [Side.Render],
        ["PbrUpscalePrepareUniforms"] = [Side.Render, Side.Output],
        ["PbrUpscaleUniforms"] = [Side.Render, Side.Output],
        ["PbrFxaaUniforms"] = [Side.Output],
    };

    private static FrameSize Ceiling(FrameSize size, float scale) =>
        new((uint)MathF.Ceiling(size.Width * scale), (uint)MathF.Ceiling(size.Height * scale));

    /// <summary>The size a target must have, and the side that writes it; null for one sized by something else than the frame.</summary>
    private static (FrameSize Size, Side Side)? Expected(string name, FrameSize render, FrameSize output)
    {
        if (s_renderSized.Contains(name)) return (render, Side.Render);
        if (s_outputSized.Contains(name)) return (output, Side.Output);
        if (name == PbrTargets.RayTracedAo || name == PbrTargets.SsrReflection) return (Ceiling(render, 0.5f), Side.Render);
        var mip = Array.IndexOf(PbrTargets.Bloom, name);
        if (mip >= 0) return (new FrameSize(output.Width >> (mip + 1), output.Height >> (mip + 1)), Side.Output);
        if (name.StartsWith("PbrExposureMeter", StringComparison.Ordinal))
        {
            var size = output;
            for (var level = int.Parse(name["PbrExposureMeter".Length..], CultureInfo.InvariantCulture); level >= 0; level--)
                size = new FrameSize((size.Width + 3) / 4, (size.Height + 3) / 4);
            return (size, Side.Output);
        }
        return s_sizedByTheirOwn.Contains(name) ? null
            : throw new InvalidOperationException($"Nothing says which size the target '{name}' has: list it in {nameof(RenderScaleTests)}.");
    }

    private static PbrRenderer Renderer(ResourceTrackingRenderer backend, IRenderer seen, FrameSize size)
    {
        var pbr = new PbrRenderer(seen, new FeatureSwitches(), size.Width, size.Height);
        pbr.Switches.Set(PbrFeatures.SceneColorCapture.Id, true);
        pbr.Switches.Set(PbrFeatures.GiProbes.Id, true);
        return pbr;
    }

    private static IEnumerable<TextureDesc> Targets(ResourceTrackingRenderer backend) => backend.Textures.Values
        .Where(desc => (desc.Usage & (TextureUsage.RenderAttachment | TextureUsage.StorageBinding)) != 0);

    [Test]
    [Arguments(ScaleEffects.All, PbrUpscalingFilter.Temporal)]
    [Arguments(ScaleEffects.All, PbrUpscalingFilter.PlainStretch)]
    [Arguments(ScaleEffects.All | ScaleEffects.GpuDriven, PbrUpscalingFilter.Temporal)]
    [Arguments(ScaleEffects.All | ScaleEffects.GpuDriven, PbrUpscalingFilter.PlainStretch)]
    [Arguments((ScaleEffects.All | ScaleEffects.FogMarch) & ~(ScaleEffects.Fog | ScaleEffects.Taa), PbrUpscalingFilter.Temporal)]
    [Arguments((ScaleEffects.All | ScaleEffects.FogMarch) & ~(ScaleEffects.Fog | ScaleEffects.Taa), PbrUpscalingFilter.PlainStretch)]
    public async Task every_target_pass_and_uniform_has_the_size_of_its_side(ScaleEffects effects, PbrUpscalingFilter filter)
    {
        var backend = new ResourceTrackingRenderer { SupportsIndirectFirstInstance = true };
        var recorder = new RecordingRenderer(backend);
        using var pbr = Renderer(backend, recorder, s_output);
        var content = new RenderScaleScene(pbr, effects);
        content.Scene.Upscaling = new PbrUpscaling { Scale = PbrUpscaling.Quality, Filter = filter };
        content.Render(pbr, 4);
        pbr.BuildTraceGeometry();
        content.Render(pbr, 4);
        var render = new FrameSize(853, 479);
        await Assert.That(pbr.RenderSize).IsEqualTo(render);
        await Assert.That(pbr.OutputSize).IsEqualTo(s_output);

        var wrong = new List<string>();
        foreach (var target in Targets(backend))
            if (Expected(target.Name!, render, s_output) is { } expected && (target.Width, target.Height) != (expected.Size.Width, expected.Size.Height))
                wrong.Add($"target {target.Name} is {target.Width}x{target.Height}, not {expected.Size.Width}x{expected.Size.Height}");

        var names = pbr.LastPassNames;
        var stretch = names.ToList().IndexOf(filter == PbrUpscalingFilter.Temporal ? "Upscaling.Resolve" : "Upscaling.Stretch");
        await Assert.That(stretch).IsGreaterThan(0);
        CheckPasses(backend, recorder.Frames[^1], names, stretch, render, wrong);
        CheckUniforms(backend, render, wrong);
        await Assert.That(string.Join('\n', wrong)).IsEmpty();
    }

    private static void CheckPasses(ResourceTrackingRenderer backend, RecordingRenderer.CapturedFrame frame, IReadOnlyList<string> names,
        int stretch, FrameSize render, List<string> wrong)
    {
        var pass = -1;
        void Written(TextureDesc desc)
        {
            var side = pass < stretch ? Side.Render : Side.Output;
            if (Expected(desc.Name!, render, s_output) is { } expected && expected.Side != side)
                wrong.Add($"pass {names[pass]}, on the {side} side, writes {desc.Name}");
        }
        foreach (var command in frame.Commands)
        {
            switch (command.Kind)
            {
                case RenderCommandKind.BeginComputePass:
                    pass++;
                    break;
                case RenderCommandKind.BeginPass:
                    pass++;
                    var attachments = frame.Passes[command.BeginPass.PassIndex];
                    for (var c = 0; c < attachments.ColorAttachmentCount; c++)
                    {
                        if (attachments[c].ColorView.IsValid) Written(backend.Textures[backend.Views[attachments[c].ColorView].Texture]);
                        else if (pass <= stretch) wrong.Add($"pass {names[pass]} writes the backbuffer before the stretch");
                    }
                    if (attachments.Depth is { } depth) Written(backend.Textures[depth.DepthTexture]);
                    break;
                case RenderCommandKind.SetBindGroup:
                    var group = backend.BindGroups[command.SetBindGroup.Group];
                    foreach (var entry in group.Entries.Span)
                    {
                        if (entry.Kind != BindGroupEntryKind.TextureView) continue;
                        var desc = backend.Textures[backend.Views[entry.View].Texture];
                        if ((desc.Usage & (TextureUsage.RenderAttachment | TextureUsage.StorageBinding)) == 0) continue;
                        var storage = group.Layout.Entries.First(layout => layout.Binding == entry.Binding).Type == BindingResourceType.StorageTexture;
                        if (storage) Written(desc);
                        else if (pass > stretch && Expected(desc.Name!, render, s_output) is { Side: Side.Render }
                            && !(names[pass].StartsWith("Post.", StringComparison.Ordinal) && s_readAcross.Contains(desc.Name)))
                            wrong.Add($"pass {names[pass]}, on the output side, reads {desc.Name}");
                        // The upscaler's first pass works at the render size and holds the frame against the output-size history.
                        else if (pass < stretch && names[pass] != "Upscaling.Prepare" && Expected(desc.Name!, render, s_output) is { Side: Side.Output })
                            wrong.Add($"pass {names[pass]}, on the render side, reads {desc.Name}");
                    }
                    break;
            }
        }
        if (pass + 1 != names.Count) wrong.Add($"{pass + 1} passes recorded and {names.Count} named");
    }

    private static void CheckUniforms(ResourceTrackingRenderer backend, FrameSize render, List<string> wrong)
    {
        foreach (var (buffer, desc) in backend.Buffers)
        {
            if ((desc.Usage & BufferUsage.Uniform) == 0) continue;
            var bytes = backend.BufferData[buffer];
            var holds = new[] { Side.Render, Side.Output }.Where(side => Holds(bytes, side == Side.Render ? render : s_output)).ToArray();
            var name = desc.Name ?? "";
            var expected = name.StartsWith("PbrPost", StringComparison.Ordinal) ? [Side.Render, Side.Output] : s_uniformSizes.GetValueOrDefault(name, []);
            if (holds.Length > 0 && !holds.SequenceEqual(expected))
                wrong.Add($"uniforms {name} hold the size of [{string.Join(", ", holds)}], and are listed with [{string.Join(", ", expected)}]");
        }
    }

    private static bool Holds(byte[] bytes, FrameSize size)
    {
        var floats = MemoryMarshal.Cast<byte, float>(bytes);
        var words = MemoryMarshal.Cast<byte, uint>(bytes);
        for (var i = 0; i + 1 < floats.Length; i++)
            if ((floats[i] == size.Width && floats[i + 1] == size.Height) || (words[i] == size.Width && words[i + 1] == size.Height)) return true;
        return false;
    }

    /// <summary>Native scale, or one so near it that every pixel stays, adds no pass and no target, and one left behind is let go.</summary>
    [Test]
    public async Task a_scale_that_keeps_the_size_changes_nothing()
    {
        var backend = new ResourceTrackingRenderer();
        var recorder = new RecordingRenderer(backend);
        using var pbr = Renderer(backend, recorder, s_output);
        var content = new RenderScaleScene(pbr, ScaleEffects.All);
        content.Render(pbr, 6);
        string Signature() => FrameSignature.Format("frame", recorder.Frames[^1]);
        string Passes() => string.Join(' ', pbr.LastPassNames);
        string Resources() => string.Join(' ', Targets(backend).Select(desc => $"{desc.Name}:{desc.Width}x{desc.Height}").Order(StringComparer.Ordinal));
        var (passes, resources) = (Passes(), Resources());
        await Assert.That(passes).DoesNotContain("Upscaling");
        await Assert.That(resources).DoesNotContain("Upscale");
        var destroyed = backend.DestroyedTextures.Count;

        content.Render(pbr, 1);
        var (even, odd) = ("", Signature());
        content.Render(pbr, 1);
        even = Signature();
        content.Scene.Upscaling.Scale = 1.0001f;
        content.Render(pbr, 1);
        await Assert.That(Signature() == odd || Signature() == even).IsTrue();
        await Assert.That(backend.DestroyedTextures.Count).IsEqualTo(destroyed);

        content.Scene.Upscaling.Scale = 2f;
        content.Render(pbr, 3);
        await Assert.That(Passes()).Contains("Upscaling.Resolve");
        await Assert.That(Passes()).DoesNotContain("Upscaling.Stretch");
        await Assert.That(Passes()).DoesNotContain("Taa.Resolve");
        content.Scene.Upscaling.Filter = PbrUpscalingFilter.PlainStretch;
        content.Render(pbr, 3);
        await Assert.That(Passes()).Contains("Upscaling.Stretch");
        await Assert.That(Passes()).Contains("Taa.Resolve");
        await Assert.That(Resources()).DoesNotContain("PbrUpscaleColor");
        content.Scene.Upscaling.Scale = float.NaN;
        content.Render(pbr, 6);
        await Assert.That(Passes()).IsEqualTo(passes);
        await Assert.That(Resources()).IsEqualTo(resources);
    }

    /// <summary>Resizing and rescaling, in both orders and again and again, leaves the targets a fresh renderer would have made and
    /// nothing else.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task resizing_and_rescaling_leave_no_stale_size_and_no_leak(bool gpuDriven)
    {
        var effects = ScaleEffects.All | (gpuDriven ? ScaleEffects.GpuDriven : 0);
        (FrameSize Size, float Scale)[] steps =
        [
            (new(640, 360), 1f), (new(640, 360), 1.5f), (new(1279, 719), 1.5f), (new(1279, 719), 2f), (new(333, 777), 2f), (new(333, 777), 1f), (new(640, 360), 1.7f),
        ];
        var backend = new ResourceTrackingRenderer { SupportsIndirectFirstInstance = true };
        using var pbr = Renderer(backend, backend, steps[0].Size);
        var content = new RenderScaleScene(pbr, effects);
        pbr.BuildTraceGeometry();
        string Sizes(ResourceTrackingRenderer of) => string.Join('\n', Targets(of).Select(desc => $"{desc.Name} {desc.Width}x{desc.Height}")
            .Concat(of.Buffers.Values.Where(desc => desc.Name is "PbrOcclusionDepthTiles" or "PbrGpuDepthPyramid").Select(desc => $"{desc.Name} {desc.Size}"))
            .Order(StringComparer.Ordinal));

        var counts = new List<int>();
        for (var round = 0; round < 4; round++)
        {
            foreach (var (size, scale) in steps)
            {
                // The scale is set before the resize in one round and after it in the next.
                if (round % 2 == 0) content.Scene.Upscaling.Scale = scale;
                pbr.Resize(size.Width, size.Height);
                content.Scene.Upscaling.Scale = scale;
                content.Render(pbr, 4);
                if (round > 0) continue;

                var freshBackend = new ResourceTrackingRenderer { SupportsIndirectFirstInstance = true };
                using var fresh = Renderer(freshBackend, freshBackend, size);
                var freshContent = new RenderScaleScene(fresh, effects);
                freshContent.Scene.Upscaling.Scale = scale;
                fresh.BuildTraceGeometry();
                freshContent.Render(fresh, 4);
                await Assert.That(Sizes(backend)).IsEqualTo(Sizes(freshBackend));
            }
            content.Render(pbr, 8);
            counts.Add(backend.ResourceCount);
        }
        await Assert.That(counts[2]).IsEqualTo(counts[1]);
        await Assert.That(counts[3]).IsEqualTo(counts[1]);
    }

    /// <summary>What the textures a frame writes take, of any size: a lower scale takes less, its own target included. The numbers in
    /// RENDER_SCALE.md are this test's output.</summary>
    [Test]
    [Arguments(1920u, 1080u, ScaleEffects.GpuDriven | ScaleEffects.Occlusion)]
    [Arguments(1920u, 1080u, ScaleEffects.All | ScaleEffects.GpuDriven)]
    [Arguments(3840u, 2160u, ScaleEffects.GpuDriven | ScaleEffects.Occlusion)]
    [Arguments(3840u, 2160u, ScaleEffects.All | ScaleEffects.GpuDriven)]
    public async Task a_lower_scale_takes_less_memory(uint width, uint height, ScaleEffects effects)
    {
        double Mebibytes(float scale, PbrUpscalingFilter filter, bool taa)
        {
            var backend = new ResourceTrackingRenderer { SupportsIndirectFirstInstance = true };
            using var pbr = new PbrRenderer(backend, new FeatureSwitches(), width, height);
            var content = new RenderScaleScene(pbr, effects);
            content.Scene.Upscaling = new PbrUpscaling { Scale = scale, Filter = filter };
            content.Scene.Taa.Enabled = taa;
            content.Render(pbr, 4);
            return Targets(backend).Sum(desc => (double)desc.Width * desc.Height * desc.DepthOrArrayLayers * desc.Format switch
            {
                TextureFormat.Rgba16Float => 8,
                TextureFormat.Depth32Float or TextureFormat.R32Float => 4,
                _ => throw new InvalidOperationException($"How many bytes a texel of {desc.Format} has is not listed."),
            }) / 1048576.0;
        }
        // Each filter against the native frame a game would have without it: with TAA for the one that takes its place.
        foreach (var (filter, taa) in new[] { (PbrUpscalingFilter.PlainStretch, false), (PbrUpscalingFilter.Temporal, true) })
        {
            var sizes = new[] { PbrUpscaling.Native, PbrUpscaling.Quality, PbrUpscaling.Balanced, PbrUpscaling.Performance }.Select(scale => Mebibytes(scale, filter, taa)).ToArray();
            TestContext.Current?.Output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"MEMORY {width}x{height} {effects} {filter}: {string.Join(" / ", sizes.Select(size => size.ToString("0", CultureInfo.InvariantCulture)))} MiB"));
            for (var i = 1; i < sizes.Length; i++) await Assert.That(sizes[i]).IsLessThan(sizes[i - 1]);
        }
    }

    [Test]
    [Arguments(1920u, 1080u, 1f, 1920u, 1080u)]
    [Arguments(1920u, 1080u, 1.5f, 1280u, 720u)]
    [Arguments(1920u, 1080u, 1.7f, 1129u, 635u)]
    [Arguments(3840u, 2160u, 2f, 1920u, 1080u)]
    [Arguments(1279u, 719u, 1.5f, 853u, 479u)]
    [Arguments(1279u, 719u, 2f, 640u, 360u)]
    [Arguments(1u, 1u, 2f, 1u, 1u)]
    [Arguments(1920u, 1080u, 0.5f, 1920u, 1080u)]
    [Arguments(1920u, 1080u, 100f, 480u, 270u)]
    [Arguments(1920u, 1080u, float.NaN, 1920u, 1080u)]
    public async Task the_render_size_is_the_output_by_the_scale_to_the_nearest_pixel(uint width, uint height, float scale, uint renderWidth, uint renderHeight)
    {
        await Assert.That(PbrUpscaling.RenderSize(new FrameSize(width, height), scale)).IsEqualTo(new FrameSize(renderWidth, renderHeight));
    }

    [Test]
    public async Task switched_off_the_scene_is_drawn_at_the_output_size_and_the_view_never_follows_the_rounding()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = Renderer(backend, backend, s_output);
        var content = new RenderScaleScene(pbr, ScaleEffects.None);
        var aspect = pbr.AspectRatio;
        content.Scene.Upscaling.Scale = 2f;
        content.Render(pbr, 1);
        await Assert.That(pbr.RenderSize).IsEqualTo(new FrameSize(640, 360));
        await Assert.That(pbr.AspectRatio).IsEqualTo(aspect);
        await Assert.That(aspect).IsEqualTo(1279f / 719f);

        pbr.Switches.Set(PbrFeatures.Upscaling.Id, false);
        content.Render(pbr, 1);
        await Assert.That(pbr.RenderSize).IsEqualTo(s_output);
        await Assert.That(Targets(backend).Select(desc => desc.Name)).DoesNotContain("PbrUpscaledColor");
        pbr.Switches.Set(PbrFeatures.Upscaling.Id, true);
        content.Render(pbr, 1);
        await Assert.That(pbr.RenderSize).IsEqualTo(new FrameSize(640, 360));
    }

    private sealed class SizeProbe(string name) : IRenderFeature
    {
        public FrameSize Resized;
        public int Resizes;
        public FrameSize Setup;
        public (FrameSize Render, FrameSize Output) Both;
        public FeatureDefinition Definition { get; } = new("test.size." + name, true, "");
        public FrameRequirements Requires => FrameRequirements.None;
        public void Resize(uint width, uint height) => (Resized, Resizes) = (new FrameSize(width, height), Resizes + 1);

        void IRenderFeature.Setup(in FrameContext frame) =>
            (Setup, Both) = (new FrameSize(frame.Width, frame.Height), (frame.RenderSize, frame.OutputSize));

        public void Dispose() { }
    }

    /// <summary>A game's feature is told the size of the scene's color where it stands, and may ask for either.</summary>
    [Test]
    public async Task a_games_feature_gets_the_size_of_its_place_in_the_frame()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = Renderer(backend, backend, s_output);
        var content = new RenderScaleScene(pbr, ScaleEffects.None);
        SizeProbe before = new("before"), after = new("after"), last = new("last");
        pbr.Pipeline.Add(before, PbrFeatureOrder.Fog).Add(after, PbrFeatureOrder.Exposure).Add(last);
        content.Render(pbr, 1);
        foreach (var probe in new[] { before, after, last })
            await Assert.That((probe.Resized, probe.Setup, probe.Resizes)).IsEqualTo((s_output, s_output, 1));

        content.Scene.Upscaling.Scale = 2f;
        content.Render(pbr, 1);
        var render = new FrameSize(640, 360);
        await Assert.That((before.Resized, before.Setup)).IsEqualTo((render, render));
        foreach (var probe in new[] { after, last }) await Assert.That((probe.Resized, probe.Setup)).IsEqualTo((s_output, s_output));
        foreach (var probe in new[] { before, after, last }) await Assert.That((probe.Both, probe.Resizes)).IsEqualTo(((render, s_output), 2));
    }

    /// <summary>Levels by error and culling by size count output pixels, on both paths: a lower scale draws the same triangles.</summary>
    [Test]
    public async Task a_lower_scale_drops_no_detail()
    {
        var backend = new ResourceTrackingRenderer { SupportsIndirectFirstInstance = true };
        var recorder = new RecordingRenderer(backend) { HideMergedDraws = true };
        using var pbr = new PbrRenderer(recorder, new FeatureSwitches(), 1280, 720);
        var content = new RenderScaleScene(pbr, ScaleEffects.None);
        var scene = content.Scene;
        scene.Instancing.Enabled = false;
        var material = pbr.Materials.AddDefaultMaterial(Vector4.One);
        PbrPrimitive Level(int rings)
        {
            var (vertices, indices) = RenderScaleScene.Sphere(rings, rings * 2);
            return pbr.UploadPrimitive(vertices, indices, material);
        }
        var mesh = new PbrMesh([Level(20)]) { Lods = [PbrMeshLod.ByError([Level(10)], 0.06f), PbrMeshLod.ByError([Level(5)], 0.12f)] };
        for (var i = 0; i < 40; i++)
            scene.Instances.Add(new PbrInstance { Mesh = mesh, Model = Matrix4x4.CreateScale(0.1f + i % 8 * 0.15f) * Matrix4x4.CreateTranslation((i % 8 - 4) * 0.5f, 0.5f, -0.6f * i) });
        scene.Visibility.MinScreenPixels = 12f;

        uint[] Drawn(float scale)
        {
            scene.Upscaling.Scale = scale;
            scene.TemporalHistoryVersion++;
            content.Render(pbr, 3);
            return [.. recorder.Frames[^1].Commands.Where(command => command.Kind == RenderCommandKind.DrawIndexed).Select(command => command.DrawIndexed.IndexCount)];
        }
        var native = Drawn(1f);
        // Every level is drawn, and something is too small to be.
        foreach (var rings in new[] { 20, 10, 5 }) await Assert.That(native).Contains((uint)(rings * rings * 12));
        scene.Visibility.MinScreenPixels = 0f;
        await Assert.That(Drawn(1f).Length).IsGreaterThan(native.Length);
        scene.Visibility.MinScreenPixels = 12f;
        scene.Upscaling.Filter = PbrUpscalingFilter.PlainStretch;
        await Assert.That(Drawn(2f).SequenceEqual(native)).IsTrue();
        // The temporal upscaler draws motion vectors, as temporal antialiasing does at native scale.
        scene.Upscaling.Filter = PbrUpscalingFilter.Temporal;
        scene.Taa.Enabled = true;
        await Assert.That(Drawn(2f).SequenceEqual(Drawn(1f))).IsTrue();
        scene.Taa.Enabled = false;

        scene.Visibility.GpuDriven = true;
        scene.Instancing.Enabled = true;
        float PixelScale(float scale)
        {
            scene.Upscaling.Scale = scale;
            content.Render(pbr, 2);
            var uniforms = backend.Buffers.Single(entry => entry.Value.Name == "PbrGpuCullUniforms").Key;
            return MemoryMarshal.Read<GpuCullUniformsGpu>(backend.BufferData[uniforms]).LodError.X;
        }
        await Assert.That(PixelScale(1f)).IsGreaterThan(0f);
        await Assert.That(PixelScale(2f)).IsEqualTo(PixelScale(1f));
    }
}
