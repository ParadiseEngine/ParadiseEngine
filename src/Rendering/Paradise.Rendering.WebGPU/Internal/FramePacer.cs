using System;

namespace Paradise.Rendering.WebGPU.Internal;

/// <summary>Bounds how far frame submission may run ahead of the GPU when the target does not.</summary>
/// <remarks>
/// An offscreen target never blocks, so on a software adapter a headless loop queues hundreds of
/// frames, and the next capture, readback or device destruction must drain them all inside a
/// timeout sized for one frame. Waiting, just before each submission, for the frame
/// <paramref name="framesInFlight"/> before it keeps at most that many frames in flight while the
/// CPU still records the next frame concurrently: one by default, more for a benchmark that runs
/// frames as a window's swapchain would pace them.
/// </remarks>
internal sealed class FramePacer(bool targetPacesFrames, int framesInFlight, Action<ulong> waitForFrame)
{
    /// <summary>The frames this pacer lets be in flight, from one to four.</summary>
    public int FramesInFlight { get; } = Math.Clamp(framesInFlight, 1, 4);

    /// <summary>Call immediately before submitting frame <paramref name="frame"/>, numbered from 1, for presentation.</summary>
    public void BeforeFrameSubmit(ulong frame)
    {
        if (targetPacesFrames || frame <= (ulong)FramesInFlight) return;
        waitForFrame(frame - (ulong)FramesInFlight);
    }
}
