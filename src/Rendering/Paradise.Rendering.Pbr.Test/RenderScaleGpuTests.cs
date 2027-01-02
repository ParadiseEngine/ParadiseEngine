using System.Globalization;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>Every kind of frame drawn at a lower render scale shows what the native one shows, at an odd output size (#654).</summary>
public class RenderScaleGpuTests
{
    private const uint Width = 1279;
    private const uint Height = 719;
    private const int Block = 16;
    private const int Frames = 12;

    private static IReadbackRenderer? Backend(uint width = Width, uint height = Height)
    {
        try { return TestBackend.CreateHeadless(width, height); }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter available: {error.Message}");
            return null;
        }
    }

    private static byte[] Render(IReadbackRenderer backend, ScaleEffects effects, float scale, PbrUpscalingFilter filter = PbrUpscalingFilter.Temporal,
        Action<PbrScene>? change = null)
    {
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Width, Height);
        var content = new RenderScaleScene(pbr, effects);
        content.Scene.Upscaling = new PbrUpscaling { Scale = scale, Filter = filter };
        change?.Invoke(content.Scene);
        if ((effects & (ScaleEffects.ProbeGi | ScaleEffects.RayTracedAo)) != 0) pbr.BuildTraceGeometry();
        TestBackend.PushValidationScope(backend);
        content.Render(pbr, Frames);
        var pixels = (byte[])backend.ReadbackColor(out _, out _).Clone();
        var error = TestBackend.PopValidationScope(backend);
        if (error.Length > 0) throw new InvalidOperationException(error);
        return pixels;
    }

    /// <summary>How far two images are apart once each is averaged over blocks of 16 pixels, which a softer edge does not move and a
    /// shifted, missing or misread one does: the mean over the blocks and the worst, of 255.</summary>
    private static (double Mean, double Worst) BlockDifference(byte[] a, byte[] b)
    {
        double sum = 0, worst = 0;
        var blocks = 0;
        Span<long> difference = stackalloc long[3];
        for (var y = 0; y + Block <= Height; y += Block)
            for (var x = 0; x + Block <= Width; x += Block)
            {
                difference.Clear();
                for (var dy = 0; dy < Block; dy++)
                    for (var dx = 0; dx < Block; dx++)
                    {
                        var i = (int)(((y + dy) * Width + x + dx) * 4);
                        for (var c = 0; c < 3; c++) difference[c] += a[i + c] - b[i + c];
                    }
                var apart = Math.Max(Math.Abs(difference[0]), Math.Max(Math.Abs(difference[1]), Math.Abs(difference[2]))) / (double)(Block * Block);
                sum += apart;
                worst = Math.Max(worst, apart);
                blocks++;
            }
        return (sum / blocks, worst);
    }

    private static double Psnr(byte[] a, byte[] b)
    {
        double squares = 0;
        for (var i = 0; i < a.Length; i++)
            if (i % 4 != 3) squares += (a[i] - b[i]) * (a[i] - b[i]);
        return 10 * Math.Log10(255.0 * 255.0 / Math.Max(squares / (a.Length / 4 * 3), 1e-9));
    }

    [Test]
    [Arguments("cpu", ScaleEffects.None)]
    [Arguments("cpu-occlusion", ScaleEffects.Occlusion)]
    [Arguments("gpu", ScaleEffects.GpuDriven)]
    [Arguments("gpu-occlusion", ScaleEffects.GpuDriven | ScaleEffects.Occlusion)]
    [Arguments("ssao", ScaleEffects.Ssao)]
    [Arguments("contact-shadows", ScaleEffects.ContactShadows)]
    [Arguments("rtao", ScaleEffects.RayTracedAo)]
    [Arguments("reflections", ScaleEffects.Reflections)]
    [Arguments("lights", ScaleEffects.Lights)]
    [Arguments("fog", ScaleEffects.Fog | ScaleEffects.Lights)]
    [Arguments("fog-march", ScaleEffects.FogMarch | ScaleEffects.Lights)]
    [Arguments("decals", ScaleEffects.Decals)]
    [Arguments("probe-gi", ScaleEffects.ProbeGi)]
    [Arguments("transparent", ScaleEffects.Transparent)]
    [Arguments("taa", ScaleEffects.Taa)]
    [Arguments("exposure", ScaleEffects.Exposure)]
    [Arguments("depth-of-field", ScaleEffects.DepthOfField)]
    [Arguments("motion-blur", ScaleEffects.MotionBlur)]
    [Arguments("bloom", ScaleEffects.Bloom)]
    [Arguments("fxaa", ScaleEffects.Fxaa)]
    [Arguments("display", ScaleEffects.Display)]
    [Arguments("all", ScaleEffects.All)]
    [Arguments("all-gpu", ScaleEffects.All | ScaleEffects.GpuDriven)]
    public async Task a_lower_scale_shows_what_the_native_one_shows(string name, ScaleEffects effects)
    {
        using var backend = Backend();
        if (backend is null) return;
        var native = Render(backend, effects, PbrUpscaling.Native);
        Save(backend, name + "-native", native);
        // The effect is in the picture, or a scale could not break it.
        if (effects is not (ScaleEffects.None or ScaleEffects.Occlusion or ScaleEffects.GpuDriven or (ScaleEffects.GpuDriven | ScaleEffects.Occlusion)))
            await Assert.That(native.AsSpan().SequenceEqual(Render(backend, ScaleEffects.None, PbrUpscaling.Native))).IsFalse();
        foreach (var (scale, filter) in new[]
        {
            (PbrUpscaling.Quality, PbrUpscalingFilter.Temporal), (PbrUpscaling.Performance, PbrUpscalingFilter.Temporal),
            (PbrUpscaling.Performance, PbrUpscalingFilter.PlainStretch),
        })
        {
            var scaled = Render(backend, effects, scale, filter);
            Save(backend, FormattableString.Invariant($"{name}-{filter}-{scale}x"), scaled);
            var (mean, worst) = BlockDifference(native, scaled);
            TestContext.Current?.Output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"SCALE {name} {filter} {scale}x: blocks differ by {mean:0.000} on average and {worst:0.00} at worst, {Psnr(native, scaled):0.0} dB"));
            await Assert.That(mean).IsLessThan(0.5);
            await Assert.That(worst).IsLessThan(16.0);
        }
    }

    /// <summary>The most a half float holds is stored as it is. A step more is no half float: the upscaler takes it for a broken
    /// pixel and stores black, in every channel and for the frames that read it back.</summary>
    [Test]
    [Arguments(PbrUpscaling.Quality)]
    [Arguments(PbrUpscaling.Performance)]
    public async Task a_background_as_bright_as_a_half_float_holds_stays_bright(float scale)
    {
        using var backend = Backend();
        if (backend is null) return;
        const float most = 65504f;
        static void Brightest(PbrScene scene) => scene.ClearColor = new ColorRgba(most, most, most, 1f);
        static int Bright(byte[] pixels)
        {
            var count = 0;
            for (var i = 0; i < pixels.Length; i += 4)
                if (pixels[i] >= 250 && pixels[i + 1] >= 250 && pixels[i + 2] >= 250) count++;
            return count;
        }

        var native = Bright(Render(backend, ScaleEffects.None, PbrUpscaling.Native, change: Brightest));
        var scaled = Bright(Render(backend, ScaleEffects.None, scale, PbrUpscalingFilter.Temporal, Brightest));
        TestContext.Current?.Output.WriteLine(FormattableString.Invariant($"SCALE brightest Temporal {scale}x: {scaled} bright pixels, {native} at the native size"));

        await Assert.That(native).IsGreaterThan((int)(Width * Height) / 10);
        await Assert.That(scaled).IsGreaterThan(native * 97 / 100);
    }

    private static void Save(IReadbackRenderer backend, string name, byte[] pixels)
    {
        if (Environment.GetEnvironmentVariable("PARADISE_RENDER_SCALE_ARTIFACTS") is not { Length: > 0 } directory) return;
        Directory.CreateDirectory(directory);
        using var file = File.Create(Path.Combine(directory, name + ".png"));
        PngWriter.Write(file, new ColorReadback(pixels, Width, Height), backend.ColorFormat);
        var raw = new byte[pixels.Length + 8];
        BitConverter.TryWriteBytes(raw.AsSpan(0), Width);
        BitConverter.TryWriteBytes(raw.AsSpan(4), Height);
        pixels.CopyTo(raw, 8);
        File.WriteAllBytes(Path.Combine(directory, name + ".raw"), raw);
    }
}
