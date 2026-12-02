using System;

namespace Paradise.Rendering;

/// <summary>A renderer on a native device whose results can be read back synchronously: the frame's pixels,
/// buffer contents and per-pass GPU time.</summary>
/// <remarks>Implemented by the desktop backends, so tests, tools and benchmarks can run against whichever one a host
/// selects. Every member blocks on the GPU and belongs on no frame path.</remarks>
public interface IReadbackRenderer : IRenderer, IDisposable
{
    /// <summary>The headless target's pixels as top-down, tightly packed four-byte texels in
    /// <see cref="IRenderer.ColorFormat"/>.</summary>
    byte[] ReadbackColor(out uint width, out uint height);

    /// <summary><paramref name="size"/> bytes of a buffer from <paramref name="offset"/>, after all submitted work.</summary>
    /// <remarks>Offset and size must be non-zero multiples of four where noted by the backend.</remarks>
    byte[] ReadbackBuffer(BufferHandle handle, ulong offset, ulong size);

    /// <summary>True when per-pass GPU timing can work in this build and on this device.</summary>
    bool SupportsPassTiming { get; }

    /// <summary>Time each pass of the presenting submissions that follow.</summary>
    bool PassTimingEnabled { get; set; }

    /// <summary>GPU milliseconds of each pass of the last presenting submission, in the order the passes began.</summary>
    double[] ReadPassTimings();
}
