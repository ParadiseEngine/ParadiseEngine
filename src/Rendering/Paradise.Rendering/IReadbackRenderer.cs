using System;

namespace Paradise.Rendering;

/// <summary>A renderer on a native device whose results can be read back synchronously: the frame's pixels,
/// buffer contents and per-pass GPU time.</summary>
/// <remarks>Implemented by the desktop backends, so tests, tools and benchmarks can run against whichever one a host
/// selects. Every member but the frame counters and <see cref="TryReadPassTimings"/> blocks on the GPU and belongs on no
/// frame path; those three never wait, so a benchmark can keep frames in flight and still see each one finish.</remarks>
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

    /// <summary>Presenting submissions so far, which is the ID of the last one: frames are numbered from 1.</summary>
    ulong SubmittedFrames { get; }

    /// <summary>The ID of the latest frame the GPU has finished, every earlier frame included, as the device reports
    /// it now; zero before the first.</summary>
    /// <remarks>Never waits: it asks the device each call, so a frame the GPU just finished may show a call later.
    /// Dawn tracks frames only on a headless target, and throws <see cref="NotSupportedException"/> on a window,
    /// where tracking would cost every frame of a game a native callback.</remarks>
    ulong CompletedFrames { get; }

    /// <summary>The pass timings of <paramref name="frame"/>, an ID <see cref="SubmittedFrames"/> gave, without waiting
    /// for the GPU.</summary>
    /// <remarks>A backend keeps the timings of its last eight timed frames; a frame older than that, or one submitted
    /// with <see cref="PassTimingEnabled"/> off, is <see cref="FrameTimingStatus.Missed"/>.</remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="frame"/> is zero or not yet submitted.</exception>
    FrameTimingStatus TryReadPassTimings(ulong frame, out FramePassTimings timings);
}
