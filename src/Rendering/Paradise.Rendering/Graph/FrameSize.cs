using System;
using System.Numerics;

namespace Paradise.Rendering.Graph;

/// <summary>A frame's extent in whole pixels.</summary>
public readonly record struct FrameSize(uint Width, uint Height)
{
    /// <summary>The size with each side at least one pixel, as a minimized window's must be.</summary>
    public static FrameSize AtLeastOne(uint width, uint height) => new(Math.Max(1, width), Math.Max(1, height));

    /// <summary>A shader's <c>float4</c> of a texel's extent in UVs (xy) and the size in pixels (zw).</summary>
    public Vector4 TexelAndPixels => new(1f / Width, 1f / Height, Width, Height);

    /// <summary>A shader's <c>float4</c> of the size in pixels (xy) and a texel's extent in UVs (zw).</summary>
    public Vector4 PixelsAndTexel => new(Width, Height, 1f / Width, 1f / Height);
}
