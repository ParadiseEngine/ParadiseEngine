using System;

namespace Paradise.Rendering.Vulkan;

public sealed unsafe partial class VulkanRenderer
{
    // The graphics timeline value of each recent frame, by ID. PaceFrame lets at most MaxFramesInFlight frames be
    // unfinished, so every frame older than this ring has finished.
    private readonly ulong[] _frameValues = new ulong[2 * MaxFramesInFlight];
    private ulong _completedFrames;

    /// <inheritdoc/>
    public ulong SubmittedFrames { get; private set; }

    /// <inheritdoc/>
    /// <remarks>Reads the graphics queue's timeline semaphore, which every frame's last submission signals after the
    /// frame's async compute work has joined it: no fence, event or handle a frame.</remarks>
    public ulong CompletedFrames
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var ring = (ulong)_frameValues.Length;
            var known = Math.Max(_completedFrames, SubmittedFrames > ring ? SubmittedFrames - ring : 0);
            if (known < SubmittedFrames)
            {
                var reached = _graphics.Completed;
                for (var frame = SubmittedFrames; frame > known; frame--)
                {
                    if (_frameValues[frame % ring] > reached) continue;
                    known = frame;
                    break;
                }
            }
            _completedFrames = known;
            return known;
        }
    }

    /// <summary>Numbers a presenting submission whose last segment signals <paramref name="value"/>.</summary>
    private ulong TrackFrame(ulong value)
    {
        var frame = ++SubmittedFrames;
        _frameValues[frame % (ulong)_frameValues.Length] = value;
        return frame;
    }
}
