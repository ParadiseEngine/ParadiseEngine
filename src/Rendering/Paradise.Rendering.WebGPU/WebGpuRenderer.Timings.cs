using System;
using System.Collections.Generic;
using Paradise.Rendering.WebGPU.Internal;
using WgBuffer = WebGpuSharp.Buffer;
using WgCommandEncoder = WebGpuSharp.CommandEncoder;

namespace Paradise.Rendering.WebGPU;

public sealed partial class WebGpuRenderer
{
    // The pass ordinals of the stream being executed that are native host passes, which carry no timestamps.
    private readonly List<int> _hostTimingSlots = [];

    /// <summary>True when per-pass GPU timing can work: the build compiled it in
    /// (<c>-p:ParadiseProfiling=true</c>) and the adapter granted timestamp queries.
    /// <see cref="PassTimingEnabled"/> has no effect otherwise.</summary>
    public bool SupportsPassTiming => _device.SupportsTimestampQuery;

    /// <summary>Enables GPU timing for up to the first 128 passes of each presenting submission.</summary>
    /// <remarks>Native host passes retain their ordinal but report zero. ReadPassTimings blocks
    /// for results; this switch has no effect without SupportsPassTiming.</remarks>
    public bool PassTimingEnabled { get; set; }

    /// <summary>GPU duration in milliseconds of each pass of the last presenting submit, in the
    /// order the passes were begun (render and compute alike). Blocks until that submit has
    /// finished. Native host passes report zero; only the first 128 pass ordinals are recorded.
    /// Empty when the last submit recorded no timings or profiling is not compiled in.</summary>
    public double[] ReadPassTimings()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
#if !PARADISE_PROFILING
        return [];
#else
        return _lastTimedSlot < 0 ? [] : ReadTimingSlot(_lastTimedSlot, wait: true)!.Value.Passes;
#endif
    }

    /// <inheritdoc/>
    /// <remarks>Each timed frame's timestamps are copied into a readback buffer of its own, mapped when they are first
    /// asked for and polled with a zero timeout, as <see cref="ReadPassTimings"/> polls. Dawn gives no frame time:
    /// its timestamps are not known to share one clock across passes on every backend, and on Metal its pass intervals
    /// add up to many times the frame (#487). Without <c>-p:ParadiseProfiling=true</c> every frame is missed.</remarks>
    public FrameTimingStatus TryReadPassTimings(ulong frame, out FramePassTimings timings)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (frame == 0 || frame > _submittedFrames)
            throw new ArgumentOutOfRangeException(nameof(frame), frame, $"Frames are numbered from 1, and {_submittedFrames} have been submitted.");
        timings = default;
#if !PARADISE_PROFILING
        return FrameTimingStatus.Missed;
#else
        var slot = Array.IndexOf(_slotFrames, frame);
        if (slot < 0) return FrameTimingStatus.Missed;
        if (ReadTimingSlot(slot, wait: false) is not { } read) return FrameTimingStatus.Pending;
        timings = read;
        return FrameTimingStatus.Read;
#endif
    }

#if !PARADISE_PROFILING
    private static WebGpuSharp.PassTimestampWrites? TimestampsFor(int passOrdinal) => null;

    private static void ResolveTimings(WgCommandEncoder encoder, int timedPasses)
    {
    }

    private static void FinishTimings(ulong frame)
    {
    }

    private static void DisposeTimings()
    {
    }
#else
    // Per-pass GPU timing: one timestamp pair per pass of the presenting stream, resolved after the stream and copied
    // into the readback buffer of one of TimingSlots slots, which keep the last timed frames until they are read.
    // Created on first use.
    private const int MaxTimedPasses = 128;
    private const int TimingSlots = 8;
    private WebGpuSharp.QuerySet? _timingQueries;
    private WgBuffer? _timingResolve;
    private readonly WgBuffer?[] _slotBuffers = new WgBuffer?[TimingSlots];
    private readonly ulong[] _slotFrames = new ulong[TimingSlots];
    private readonly int[] _slotPasses = new int[TimingSlots];
    private readonly List<int>[] _slotHostPasses = CreateSlotHostPasses();
    private readonly WebGpuSharp.FutureWaitInfo[] _slotMaps = new WebGpuSharp.FutureWaitInfo[TimingSlots];
    private readonly bool[] _slotMapping = new bool[TimingSlots];
    private readonly FramePassTimings?[] _slotResults = new FramePassTimings?[TimingSlots];
    private int _nextTimingSlot;
    // The slot the stream being submitted copied its timestamps into, or -1, until the submission numbers its frame.
    private int _resolvedSlot = -1;
    private bool _resolvedThisFrame;
    // The slot of the last presenting submission that went through ResolveTimings, or -1 when it was not timed.
    private int _lastTimedSlot = -1;

    private static List<int>[] CreateSlotHostPasses()
    {
        var slots = new List<int>[TimingSlots];
        for (var i = 0; i < slots.Length; i++) slots[i] = [];
        return slots;
    }

    private WebGpuSharp.PassTimestampWrites? TimestampsFor(int passOrdinal)
    {
        if (!PassTimingEnabled || !SupportsPassTiming || passOrdinal >= MaxTimedPasses) return null;
        if (_timingQueries is null)
        {
            var queryDesc = new WebGpuSharp.QuerySetDescriptor { Label = "ParadisePassTimings", Type = WebGpuSharp.QueryType.Timestamp, Count = MaxTimedPasses * 2 };
            _timingQueries = _device.Device.CreateQuerySet(in queryDesc)
                ?? throw new InvalidOperationException("Timestamp query set creation returned null.");
            _device.References.Hold(_timingQueries);
            _timingResolve = _device.Device.CreateBuffer(new WebGpuSharp.BufferDescriptor
            {
                Label = "ParadisePassTimingsResolve",
                Size = MaxTimedPasses * 16,
                Usage = WebGpuSharp.BufferUsage.QueryResolve | WebGpuSharp.BufferUsage.CopySrc,
            }) ?? throw new InvalidOperationException("Timing resolve buffer creation returned null.");
            _device.References.Hold(_timingResolve);
        }
        return new WebGpuSharp.PassTimestampWrites
        {
            QuerySet = _timingQueries,
            BeginningOfPassWriteIndex = (uint)(passOrdinal * 2),
            EndOfPassWriteIndex = (uint)(passOrdinal * 2 + 1),
        };
    }

    /// <summary>After the stream: resolve the pass timestamps and copy them into the next free slot.</summary>
    /// <remarks>A slot whose mapping was asked for and has not completed cannot take a copy; that frame's timings are
    /// then dropped, and <see cref="TryReadPassTimings"/> reports it missed.</remarks>
    private void ResolveTimings(WgCommandEncoder encoder, int timedPasses)
    {
        _resolvedThisFrame = true;
        _resolvedSlot = -1;
        if (timedPasses == 0 || _timingQueries is null) return;
        var slot = _nextTimingSlot;
        if (!TryRecycleTimingSlot(slot)) return;
        _slotFrames[slot] = 0;
        _slotPasses[slot] = timedPasses;
        _slotResults[slot] = null;
        _slotHostPasses[slot].Clear();
        _slotHostPasses[slot].AddRange(_hostTimingSlots);
        encoder.ResolveQuerySet(_timingQueries, 0, (uint)(timedPasses * 2), _timingResolve!, 0);
        encoder.CopyBufferToBuffer(_timingResolve!, 0, _slotBuffers[slot]!, 0, (ulong)(timedPasses * 16));
        _resolvedSlot = slot;
        _nextTimingSlot = (slot + 1) % TimingSlots;
    }

    /// <summary>Numbers the timings the submitted stream resolved with its frame's ID.</summary>
    private void FinishTimings(ulong frame)
    {
        if (!_resolvedThisFrame) return;
        _resolvedThisFrame = false;
        _lastTimedSlot = _resolvedSlot;
        if (_resolvedSlot >= 0) _slotFrames[_resolvedSlot] = frame;
    }

    /// <summary>Makes a slot's readback buffer free for a copy: created, or unmapped once a mapping asked for it has
    /// completed.</summary>
    private bool TryRecycleTimingSlot(int slot)
    {
        var buffer = _slotBuffers[slot] ??= CreateTimingReadback();
        if (!_slotMapping[slot]) return true;
        if (!ReadbackMapping.Poll(_device.Instance, ref _slotMaps[slot])) return false;
        _slotMapping[slot] = false;
        if (buffer.GetMapState() != WebGpuSharp.BufferMapState.Unmapped) buffer.Unmap();
        return true;
    }

    /// <summary>A slot's timings, mapping its buffer if no one asked yet; null while the mapping is pending and
    /// <paramref name="wait"/> is false.</summary>
    private FramePassTimings? ReadTimingSlot(int slot, bool wait)
    {
        if (_slotResults[slot] is { } cached) return cached;
        var buffer = _slotBuffers[slot]!;
        var count = _slotPasses[slot];
        var bytes = (nuint)(count * 16);
        if (!_slotMapping[slot])
        {
            _slotMaps[slot] = ReadbackMapping.Request(buffer, bytes);
            _slotMapping[slot] = true;
        }
        try
        {
            if (wait) ReadbackMapping.Await(_device.Instance, buffer, ref _slotMaps[slot], ReadbackTimeout);
            else if (!ReadbackMapping.Poll(_device.Instance, ref _slotMaps[slot])) return null;
            _slotMapping[slot] = false;
            if (buffer.GetMapState() != WebGpuSharp.BufferMapState.Mapped)
                throw new InvalidOperationException("GPU readback mapping failed.");
            var passes = new double[count];
            var hostPasses = _slotHostPasses[slot];
            buffer.GetConstMappedRange(0, bytes, (ReadOnlySpan<byte> mapped) =>
            {
                for (var i = 0; i < count; i++)
                {
                    if (hostPasses.Contains(i)) continue;
                    var begin = BitConverter.ToUInt64(mapped.Slice(i * 16, 8));
                    var end = BitConverter.ToUInt64(mapped.Slice(i * 16 + 8, 8));
                    passes[i] = end >= begin ? (end - begin) / 1_000_000.0 : 0.0;
                }
            });
            var result = new FramePassTimings(passes, Frame: null);
            _slotResults[slot] = result;
            return result;
        }
        finally
        {
            if (!_slotMapping[slot] && buffer.GetMapState() != WebGpuSharp.BufferMapState.Unmapped)
                buffer.Unmap();
        }
    }

    private WebGpuSharp.Buffer CreateTimingReadback()
    {
        var buffer = _device.Device.CreateBuffer(new WebGpuSharp.BufferDescriptor
        {
            Label = "ParadisePassTimingsReadback",
            Size = MaxTimedPasses * 16,
            Usage = WebGpuSharp.BufferUsage.MapRead | WebGpuSharp.BufferUsage.CopyDst,
        }) ?? throw new InvalidOperationException("Timing readback buffer creation returned null.");
        _device.References.Hold(buffer);
        return buffer;
    }

    private void DisposeTimings()
    {
        for (var i = 0; i < _slotBuffers.Length; i++)
        {
            _slotBuffers[i]?.Destroy();
            _slotBuffers[i] = null;
        }
        _timingResolve?.Destroy();
        _timingQueries?.Destroy();
        _timingResolve = null;
        _timingQueries = null;
    }
#endif
}
