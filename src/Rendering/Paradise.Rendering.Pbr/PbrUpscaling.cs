using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>How a scene drawn below the output's size gets back up to it.</summary>
public enum PbrUpscalingFilter
{
    /// <summary>Jitters the camera and gathers the samples of several frames at the output size, in temporal antialiasing's place.</summary>
    /// <remarks>Needs the <c>rendering.motionVectors</c> and <c>rendering.scene</c> switches, and is <see cref="PlainStretch"/> without them.</remarks>
    Temporal,

    /// <summary>Stretches each frame by itself with a bicubic filter.</summary>
    PlainStretch,
}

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

    /// <summary>What rebuilds the output where <see cref="Scale"/> leaves the scene smaller; at native scale it changes nothing.</summary>
    public PbrUpscalingFilter Filter { get; set; } = PbrUpscalingFilter.Temporal;

    /// <summary>The render size of a frame of <paramref name="output"/>'s size at <paramref name="scale"/>, each side to the nearest pixel.</summary>
    public static FrameSize RenderSize(FrameSize output, float scale)
    {
        scale = AntiAliasingMath.FiniteClamp(scale, Native, MaxScale, Native);
        return FrameSize.AtLeastOne((uint)MathF.Round(output.Width / scale), (uint)MathF.Round(output.Height / scale));
    }
}
