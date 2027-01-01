using System.Numerics;

namespace Paradise.Rendering.Pbr;

/// <summary>Exposure applied to HDR color before depth of field, motion blur and bloom.</summary>
public sealed record PbrExposure
{
    public bool Enabled { get; set; }
    public bool Automatic { get; set; }
    public float CompensationEv { get; set; }
    public float MinEv { get; set; } = -10f;
    public float MaxEv { get; set; } = 10f;
    public float MiddleGray { get; set; } = 0.18f;
    public float BrightenSpeed { get; set; } = 2f;
    public float DarkenSpeed { get; set; } = 4f;
}

/// <summary>Thin-lens depth of field for opaque surfaces, with distances in metres.</summary>
public sealed record PbrDepthOfField
{
    public bool Enabled { get; set; }
    public float FocusDistance { get; set; } = 5f;
    public float FocalLengthMm { get; set; } = 50f;
    public float FNumber { get; set; } = 2.8f;
    public float SensorHeightMm { get; set; } = 24f;
    /// <summary>The most the blur reaches, in pixels of the finished frame, at most 32. The pass's cost follows it up to 4 pixels: 8 samples a pixel at 1,
    /// 16 at 2, 32 at 4 and 64 above.</summary>
    public float MaxRadiusPixels { get; set; } = 16f;
}

/// <summary>Camera and per-object blur over a fraction of the frame's motion vector.</summary>
public sealed record PbrMotionBlur
{
    public bool Enabled { get; set; }
    public float ShutterAngle { get; set; } = 180f;
    /// <summary>The most the blur reaches, in pixels of the finished frame, at most 64.</summary>
    public float MaxRadiusPixels { get; set; } = 32f;
    public int Samples { get; set; } = 16;
    public float DepthRejectionMetres { get; set; } = 0.1f;
}

/// <summary>Linear display-referred grading, optionally followed by a trilinear color lookup.</summary>
/// <remarks>Read every frame and never retained, so a host may update the instance it owns in place;
/// the renderer uploads a <see cref="Lut"/> again whenever the reference changes.</remarks>
public sealed record PbrColorGrading
{
    public bool Enabled { get; set; }
    /// <summary>White-balance shift from neutral, in the range −1 (cool) to 1 (warm).</summary>
    public float Temperature { get; set; }
    public float Tint { get; set; }
    public float Contrast { get; set; } = 1f;
    public float Saturation { get; set; } = 1f;
    public Vector3 Lift { get; set; }
    public Vector3 Gamma { get; set; } = Vector3.One;
    public Vector3 Gain { get; set; } = Vector3.One;
    public PbrColorLut? Lut { get; set; }
    public float LutStrength { get; set; } = 1f;
}

/// <summary>An immutable linear RGB cube flattened as x = red + blue × size, y = green.</summary>
public sealed class PbrColorLut
{
    private readonly Vector3[] _colors;

    public PbrColorLut(int size, ReadOnlySpan<Vector3> colors)
    {
        if (size is < 2 or > 64) throw new ArgumentOutOfRangeException(nameof(size), "LUT size must be 2–64.");
        if (colors.Length != size * size * size) throw new ArgumentException("A LUT needs size cubed colors.", nameof(colors));
        foreach (var color in colors)
        {
            if (!float.IsFinite(color.X) || !float.IsFinite(color.Y) || !float.IsFinite(color.Z)
                || color.X < 0f || color.Y < 0f || color.Z < 0f
                || color.X > 1f || color.Y > 1f || color.Z > 1f)
                throw new ArgumentException("LUT colors must be finite linear RGB values in [0, 1].", nameof(colors));
        }
        Size = size;
        _colors = colors.ToArray();
    }

    public int Size { get; }
    public ReadOnlySpan<Vector3> Colors => _colors;

    public static PbrColorLut Identity(int size)
    {
        if (size is < 2 or > 64) throw new ArgumentOutOfRangeException(nameof(size));
        var colors = new Vector3[size * size * size];
        for (var green = 0; green < size; green++)
        for (var blue = 0; blue < size; blue++)
        for (var red = 0; red < size; red++)
            colors[green * size * size + blue * size + red] = new Vector3(red, green, blue) / (size - 1f);
        return new PbrColorLut(size, colors);
    }
}

/// <summary>Radial barrel or pincushion distortion in normalized screen coordinates.</summary>
public sealed record PbrLensDistortion
{
    public bool Enabled { get; set; }
    public float Strength { get; set; }
    public float Cubic { get; set; }
    public float Scale { get; set; } = 1f;
}

/// <summary>Radial red/blue channel separation, measured in pixels at the image edges.</summary>
public sealed record PbrChromaticAberration
{
    public bool Enabled { get; set; }
    public float IntensityPixels { get; set; } = 1f;
}

/// <summary>Elliptical vignette with normalized radius and a soft transition.</summary>
public sealed record PbrVignette
{
    public bool Enabled { get; set; }
    public float Intensity { get; set; } = 0.35f;
    public float Radius { get; set; } = 0.65f;
    public float Softness { get; set; } = 0.4f;
    public Vector3 Color { get; set; }
}

/// <summary>Zero-centered luminance-dependent grain, clipped to nonnegative output and deterministic for fixed time and seed.</summary>
public sealed record PbrFilmGrain
{
    public bool Enabled { get; set; }
    public float Intensity { get; set; } = 0.03f;
    public float Response { get; set; } = 0.8f;
    public uint Seed { get; set; }
}

/// <summary>Local contrast sharpening with neighborhood bounds to limit ringing.</summary>
public sealed record PbrSharpening
{
    public bool Enabled { get; set; }
    public float Strength { get; set; } = 0.3f;
}

/// <summary>CPU counterparts of exposure adaptation and thin-lens circle-of-confusion equations.</summary>
public static class PbrPostMath
{
    internal static float Finite(float value, float fallback, float minimum, float maximum) =>
        Math.Clamp(float.IsFinite(value) ? value : fallback, minimum, maximum);

    public static float AdaptExposureEv(float previous, float target, float speed, float deltaSeconds)
    {
        previous = Finite(previous, 0f, -24f, 24f);
        target = Finite(target, 0f, -24f, 24f);
        speed = Finite(speed, 0f, 0f, 100f);
        deltaSeconds = Finite(deltaSeconds, 0f, 0f, 1f);
        return previous + (target - previous) * (1f - MathF.Exp(-speed * deltaSeconds));
    }

    public static float CircleOfConfusionPixels(float depth, uint height, PbrDepthOfField settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var focal = Finite(settings.FocalLengthMm, 50f, 1f, 300f) * 0.001f;
        var focus = Finite(settings.FocusDistance, 5f, focal + 0.001f, 100000f);
        var fNumber = Finite(settings.FNumber, 2.8f, 0.5f, 64f);
        var sensor = Finite(settings.SensorHeightMm, 24f, 1f, 100f) * 0.001f;
        var radius = focal * focal / (2f * fNumber * (focus - focal) * sensor) * height;
        var maximum = Finite(settings.MaxRadiusPixels, 16f, 0f, 32f);
        return Math.Clamp(radius * (1f - focus / MathF.Max(depth, 0.001f)), -maximum, maximum);
    }
}
