using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>The size the scene is drawn at, below the output's, and its way back up to it.</summary>
/// <remarks>Everything up to temporal antialiasing runs at the render size, exposure and everything after it at the output size. A
/// change reallocates the render targets and resets temporal history, as a resize does, so it is a setting to choose and not one to
/// animate. See RENDER_SCALE.md.</remarks>
public sealed record PbrUpscaling
{
    public const float Native = 1f;
    public const float Quality = 1.5f;
    public const float Balanced = 1.7f;
    public const float Performance = 2f;

    /// <summary>The largest <see cref="Scale"/> a frame uses.</summary>
    public const float MaxScale = 4f;

    /// <summary>Output pixels a render pixel, along each axis: <see cref="Native"/>, which changes nothing, to <see cref="MaxScale"/>.</summary>
    /// <remarks>Values outside are limited to it, and one that is not finite is <see cref="Native"/>.</remarks>
    public float Scale { get; set; } = Native;

    /// <summary>The render size of a frame of <paramref name="output"/>'s size at <paramref name="scale"/>, each side to the nearest pixel.</summary>
    public static FrameSize RenderSize(FrameSize output, float scale)
    {
        scale = AntiAliasingMath.FiniteClamp(scale, Native, MaxScale, Native);
        return FrameSize.AtLeastOne((uint)MathF.Round(output.Width / scale), (uint)MathF.Round(output.Height / scale));
    }
}
