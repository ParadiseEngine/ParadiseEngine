using System.Numerics;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>How a frame of an <see cref="UpscalingScene"/> is drawn.</summary>
internal readonly record struct UpscalingMode(string Name, float Scale, PbrUpscalingFilter Filter = PbrUpscalingFilter.Temporal, bool Taa = false,
    UpscalingSays Says = UpscalingSays.Nothing)
{
    /// <summary>The same with materials that say something of their past.</summary>
    public UpscalingMode Saying(UpscalingSays says) => this with { Name = $"{Name}-{says.ToString().ToLowerInvariant()}", Says = says };

    public static readonly UpscalingMode NativeTaa = new("native-taa", 1f, Taa: true);
    public static readonly UpscalingMode Native = new("native", 1f);
    public static UpscalingMode Stretch(float scale) => new(FormattableString.Invariant($"stretch-{scale}x"), scale, PbrUpscalingFilter.PlainStretch);
    public static UpscalingMode Temporal(float scale) => new(FormattableString.Invariant($"temporal-{scale}x"), scale);
}

/// <summary>A picture as display values, three floats of 0 to 255 a pixel.</summary>
internal sealed record UpscalingImage(uint Width, uint Height, float[] Rgb)
{
    public double Error(UpscalingImage other)
    {
        double squares = 0;
        for (var i = 0; i < Rgb.Length; i++) squares += (Rgb[i] - other.Rgb[i]) * (double)(Rgb[i] - other.Rgb[i]);
        return Math.Sqrt(squares / Rgb.Length);
    }

    public static double Decibels(double error) => 20 * Math.Log10(255.0 / Math.Max(error, 1e-6));

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var pixels = new byte[Width * Height * 4];
        for (var i = 0; i < Width * Height; i++)
        {
            for (var c = 0; c < 3; c++) pixels[i * 4 + c] = (byte)Math.Clamp(MathF.Round(Rgb[i * 3 + c]), 0f, 255f);
            pixels[i * 4 + 3] = 255;
        }
        using var file = File.Create(path);
        PngWriter.Write(file, new ColorReadback(pixels, Width, Height), TextureFormat.Rgba8Unorm);
    }
}

/// <summary>Draws one subject in one mode, frame after frame.</summary>
internal sealed class UpscalingRig : IDisposable
{
    private readonly IReadbackRenderer _backend;
    private readonly UpscalingScene _content;
    public PbrRenderer Pbr { get; }
    public PbrScene Scene => _content.Scene;

    public UpscalingRig(IReadbackRenderer backend, UpscalingSubject subject, UpscalingMode mode, uint width, uint height)
    {
        _backend = backend;
        Pbr = new PbrRenderer(backend, new FeatureSwitches(), width, height);
        _content = new UpscalingScene(Pbr, subject, mode.Says);
        Scene.Upscaling = new PbrUpscaling { Scale = mode.Scale, Filter = mode.Filter };
        Scene.Taa.Enabled = mode.Taa;
    }

    public UpscalingImage Draw(int frame)
    {
        Advance(frame);
        return Read();
    }

    public void Draw(int frame, UpscalingImage into)
    {
        Advance(frame);
        Read(into);
    }

    public void Advance(int frame)
    {
        _content.Pose(frame);
        TestBackend.PushValidationScope(_backend);
        Pbr.RenderFrame(Scene);
        var error = TestBackend.PopValidationScope(_backend);
        if (error.Length > 0 || !Pbr.LastFrameSubmitted) throw new InvalidOperationException($"Frame {frame} was not drawn: {error}");
    }

    public UpscalingImage Read() => Read(new UpscalingImage(Pbr.OutputSize.Width, Pbr.OutputSize.Height, new float[Pbr.OutputSize.Width * Pbr.OutputSize.Height * 3]));

    private UpscalingImage Read(UpscalingImage into)
    {
        var pixels = _backend.ReadbackColor(out var width, out var height);
        var swap = _backend.ColorFormat is TextureFormat.Bgra8Unorm or TextureFormat.Bgra8UnormSrgb;
        var rgb = into.Rgb;
        for (var i = 0; i < width * height; i++)
            for (var c = 0; c < 3; c++) rgb[i * 3 + c] = pixels[i * 4 + (swap ? 2 - c : c)];
        return into;
    }

    private const float Dark = 64f;

    private static readonly float[] s_linear = [.. Enumerable.Range(0, 256).Select(i => i / 255f).Select(v => v <= 0.04045f ? v / 12.92f : MathF.Pow((v + 0.055f) / 1.055f, 2.4f))];

    /// <summary>The frame as <paramref name="grid"/> by <paramref name="grid"/> samples a pixel show it, averaged in linear light before
    /// tone mapping, where the engine's own resolves work.</summary>
    /// <remarks>Its own renderer must draw it: the camera moves between the samples. What clips is read from a second, darker frame.</remarks>
    public UpscalingImage Reference(int frame, int grid)
    {
        _content.Pose(frame);
        var projection = Scene.Camera.Projection;
        UpscalingImage? image = null, dark = null;
        var sum = new float[Pbr.OutputSize.Width * Pbr.OutputSize.Height * 3];
        for (var i = 0; i < grid * grid; i++)
        {
            var offset = new Vector2((i % grid + 0.5f) / grid - 0.5f, (i / grid + 0.5f) / grid - 0.5f);
            Scene.Camera.Projection = AntiAliasingMath.JitterProjection(projection, offset, Pbr.OutputSize.Width, Pbr.OutputSize.Height);
            Pbr.RenderFrame(Scene);
            // One picture is a hundred megabytes at 3840x2160: every sample is read into the same one.
            image = image is null ? Read() : Read(image);
            for (var p = 0; p < sum.Length; p++) sum[p] += s_linear[(int)image.Rgb[p]];
            if (!_content.Bright) continue;
            Scene.Tonemap.Exposure = 1f / Dark;
            Pbr.RenderFrame(Scene);
            Scene.Tonemap.Exposure = 1f;
            dark = dark is null ? Read() : Read(dark);
            for (var p = 0; p < sum.Length; p++)
                if (image.Rgb[p] >= 255f) sum[p] += s_linear[(int)dark.Rgb[p]] * Dark - 1f;
        }
        Scene.Camera.Projection = projection;
        for (var p = 0; p < sum.Length; p++)
        {
            var v = Math.Clamp(sum[p] / (grid * grid), 0f, 1f);
            sum[p] = 255f * (v <= 0.0031308f ? 12.92f * v : 1.055f * MathF.Pow(v, 1f / 2.4f) - 0.055f);
        }
        return image! with { Rgb = sum };
    }

    public void Dispose() => Pbr.Dispose();
}
