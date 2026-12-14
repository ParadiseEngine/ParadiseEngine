using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Paradise.Rendering.Vulkan.Internal;
using Vortice.Vulkan;

namespace Paradise.Rendering.Vulkan;

public sealed unsafe partial class VulkanRenderer
{
    private const int MaxTimedPasses = 128;

    // The timed frames TryReadPassTimings can still read: twice the frames that may be in flight, so a caller that reads
    // a frame's timings a few frames after submitting it finds them. PaceFrame has finished the frame that last used a
    // pool before a frame resets it.
    private const int TimingPools = 2 * MaxFramesInFlight;
    private readonly VkQueryPool[] _timingPools = new VkQueryPool[TimingPools];
    private readonly ulong[] _timingValues = new ulong[TimingPools];
    private readonly ulong[] _timingFrames = new ulong[TimingPools];
    private readonly int[] _timedPasses = new int[TimingPools];
    // Whether a pool's frame cannot be given a GPU time: it had passes past MaxTimedPasses, or async compute work that
    // its graphics passes' timestamps do not enclose (see FrameSpan).
    private readonly bool[] _timingUnbounded = new bool[TimingPools];
    // The ordinals of a pool's passes that ran on the async compute queue.
    private readonly List<int>[] _asyncTimingSlots = CreateHostTimingSlots();
    // While a frame records: whether a graphics pass has written its begin timestamp; whether async work may still end
    // after every graphics end timestamp recorded so far; and the command buffer of a graphics end timestamp recorded
    // after async work that was not yet joined, which encloses that work only if it is the frame's last.
    private bool _timingGraphicsBegun;
    private bool _timingAsyncOpen;
    private VkCommandBuffer _timingEndBeforeJoin;
    // Each pool's timestamps, copied by its frame's last command buffer into host memory that is read without the driver.
    private readonly (VkBuffer Buffer, VmaAllocation Allocation, nint Mapped)[] _timingResults = new (VkBuffer, VmaAllocation, nint)[TimingPools];
    private readonly List<int>[] _hostTimingSlots = CreateHostTimingSlots();
    private int _timingPool;
    private int _lastTimedPool = -1;
    private bool _timingThisFrame;

    private static List<int>[] CreateHostTimingSlots()
    {
        var slots = new List<int>[TimingPools];
        for (var i = 0; i < slots.Length; i++) slots[i] = [];
        return slots;
    }

    private readonly record struct PendingCapture(TaskCompletionSource<ColorReadback> Request, VkBuffer Buffer, VmaAllocation Allocation, uint Width, uint Height);

    /// <summary>True when the device can time passes: every Vulkan device with timestamps on its graphics queue.</summary>
    /// <remarks>Unlike Dawn's, Vulkan's timestamps need no optional device feature, so timing works in every build,
    /// not only with <c>PARADISE_PROFILING</c>.</remarks>
    public bool SupportsPassTiming => _device.Features.Timestamps;

    /// <summary>Times up to the first 128 passes of each presenting submission.</summary>
    public bool PassTimingEnabled { get; set; }

    /// <summary>GPU milliseconds of each pass of the last timed presenting submission, in the order they began; host
    /// passes report zero. Blocks until that submission finishes. Empty when nothing was timed.</summary>
    public double[] ReadPassTimings()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_lastTimedPool < 0) return [];
        var pool = _lastTimedPool;
        if (_timedPasses[pool] == 0) return [];
        _graphics.Wait(_timingValues[pool], ReadbackTimeout);
        return ReadTimings(pool).Passes;
    }

    /// <inheritdoc/>
    /// <remarks>The frame's GPU time runs from its first graphics pass's start, which is when the work submitted before
    /// it has finished, uploads included, to its last graphics pass's end. It is measured on the graphics queue alone,
    /// since Vulkan promises comparable timestamps only within a queue, and it is given for a frame with async compute
    /// work only when that work lies inside it (see <see cref="FrameSpan"/>).</remarks>
    public FrameTimingStatus TryReadPassTimings(ulong frame, out FramePassTimings timings)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (frame == 0 || frame > SubmittedFrames)
            throw new ArgumentOutOfRangeException(nameof(frame), frame, $"Frames are numbered from 1, and {SubmittedFrames} have been submitted.");
        timings = default;
        var pool = Array.IndexOf(_timingFrames, frame);
        if (pool < 0 || _timedPasses[pool] == 0) return FrameTimingStatus.Missed;
        if (!_graphics.IsComplete(_timingValues[pool])) return FrameTimingStatus.Pending;
        timings = ReadTimings(pool);
        return FrameTimingStatus.Read;
    }

    /// <summary>The timings of a pool whose frame has finished, from the host buffer its frame copied them into.</summary>
    /// <remarks>Reads memory rather than asking the driver: lavapipe answers <c>vkGetQueryPoolResults</c> only once
    /// the device is idle, even without <c>WAIT</c>, which held a frame loop for every frame in flight.</remarks>
    private FramePassTimings ReadTimings(int pool)
    {
        var count = _timedPasses[pool];
        var (_, allocation, mapped) = _timingResults[pool];
        Vma.vmaInvalidateAllocation(_device.Allocator, allocation, 0, (ulong)count * 2 * sizeof(ulong));
        var raw = new ReadOnlySpan<ulong>((void*)mapped, count * 2);
        var passes = new double[count];
        var period = _device.TimestampPeriod;
        for (var i = 0; i < count; i++)
        {
            if (_hostTimingSlots[pool].Contains(i)) continue;
            var begin = raw[i * 2];
            var end = raw[i * 2 + 1];
            passes[i] = end >= begin ? (end - begin) * period / 1_000_000.0 : 0.0;
        }
        double? frame = _timingUnbounded[pool] ? null
            : FrameSpan(raw, count, _hostTimingSlots[pool], _asyncTimingSlots[pool], _device.GraphicsTimestampBits) * period / 1_000_000.0;
        return new FramePassTimings(passes, frame);
    }

    /// <summary>The ticks from the first graphics pass's begin timestamp to the last graphics pass's end, in pass order,
    /// which on the graphics queue is submission order; null when the frame has no graphics pass with timestamps.</summary>
    /// <remarks>
    /// <para>Only graphics-queue timestamps are compared. A frame's async compute work counts when the graphics
    /// timestamps enclose it, which the recording checks (<see cref="WriteTimestamp"/>): an async pass is submitted to
    /// wait, at every stage, for the graphics segment before it, which holds the frame's first begin timestamp, and the
    /// frame's last graphics segment, which holds its last end timestamp, waits at every stage for all of its async work.
    /// So the work starts after the first timestamp is written and ends before the last one is, and the interval holds
    /// it without reading a clock of the compute queue.</para>
    /// <para>Timestamps written at the bottom of the pipe on one queue do not go backwards in submission order, so the
    /// difference is taken modulo the queue's <c>timestampValidBits</c>, across a wrap.</para>
    /// </remarks>
    internal static ulong? FrameSpan(ReadOnlySpan<ulong> raw, int count, List<int> hostSlots, List<int> asyncSlots, uint validBits)
    {
        var first = -1;
        var last = -1;
        for (var i = 0; i < count; i++)
        {
            if (hostSlots.Contains(i) || asyncSlots.Contains(i)) continue;
            if (first < 0) first = i;
            last = i;
        }
        if (first < 0) return null;
        var mask = validBits >= 64 ? ulong.MaxValue : (1UL << (int)validBits) - 1;
        return (raw[last * 2 + 1] - raw[first * 2]) & mask;
    }

    private void InitializeTimestamps()
    {
        if (!_device.Features.Timestamps) return;
        for (var i = 0; i < _timingPools.Length; i++)
        {
            var info = new VkQueryPoolCreateInfo { queryType = VkQueryType.Timestamp, queryCount = MaxTimedPasses * 2 };
            VkQueryPool pool;
            _device.Api.vkCreateQueryPool(&info, &pool).CheckResult();
            _timingPools[i] = pool;
            _timingResults[i] = CreateHostBuffer(MaxTimedPasses * 2 * sizeof(ulong));
        }
    }

    private void DisposeTimestamps()
    {
        for (var i = 0; i < _timingPools.Length; i++)
        {
            if (_timingPools[i].IsNotNull) _device.Api.vkDestroyQueryPool(_timingPools[i]);
            _timingPools[i] = VkQueryPool.Null;
            if (_timingResults[i].Buffer.IsNotNull) Vma.vmaDestroyBuffer(_device.Allocator, _timingResults[i].Buffer, _timingResults[i].Allocation);
            _timingResults[i] = default;
        }
    }

    /// <summary>Resets the next query pool when this presenting submission is timed.</summary>
    private bool BeginTimings(VkCommandBuffer cmd)
    {
        _timingThisFrame = PassTimingEnabled && SupportsPassTiming;
        if (!_timingThisFrame) return false;
        _timingPool = (_timingPool + 1) % _timingPools.Length;
        _timedPasses[_timingPool] = 0;
        _timingFrames[_timingPool] = 0;
        _timingUnbounded[_timingPool] = false;
        _hostTimingSlots[_timingPool].Clear();
        _asyncTimingSlots[_timingPool].Clear();
        _timingGraphicsBegun = false;
        _timingAsyncOpen = false;
        _timingEndBeforeJoin = default;
        _device.Api.vkCmdResetQueryPool(cmd, _timingPools[_timingPool], 0, MaxTimedPasses * 2);
        return true;
    }

    private void WriteTimestamp(VkCommandBuffer cmd, bool timed, int ordinal, bool begin)
    {
        if (!timed) return;
        if (ordinal >= MaxTimedPasses)
        {
            _timingUnbounded[_timingPool] = true;
            return;
        }
        if (_inAsync)
        {
            // Async work before any graphics pass has begun starts before the frame's first graphics timestamp.
            if (!_timingGraphicsBegun) _timingUnbounded[_timingPool] = true;
            if (begin) _asyncTimingSlots[_timingPool].Add(ordinal);
            _timingAsyncOpen = true;
            _timingEndBeforeJoin = default;
        }
        else if (_hostTimingSlots[_timingPool].Contains(ordinal))
        {
            // Host passes are not part of the span (FrameSpan), so they enclose nothing.
        }
        else if (begin) _timingGraphicsBegun = true;
        // With every async pass so far joined, the submission that waits for them is this command buffer's or an
        // earlier one on the graphics queue, so this end timestamp is written after all of them have finished.
        else if (_asyncUnjoined == 0) _timingAsyncOpen = false;
        // Otherwise only the frame's last segment, which SubmitFrame joins before submitting it, would wait for them.
        else if (_timingAsyncOpen) _timingEndBeforeJoin = cmd;
        // Both ends at the bottom of the pipe: a timestamp there is written once everything recorded before it has
        // finished. A begin timestamp at the top of the pipe is written as soon as the GPU reaches it, before the
        // barriers that wait for the previous pass, so each pass's interval also held its predecessor's tail and the
        // passes' times added up to more than the frame (#486).
        _device.CmdWriteTimestamp2(cmd, VkPipelineStageFlags2.BottomOfPipe, _timingPools[_timingPool], (uint)(ordinal * 2 + (begin ? 0 : 1)));
        if (!begin) _timedPasses[_timingPool] = ordinal + 1;
    }

    /// <summary>At the end of a timed frame's last graphics segment, which has joined its async work, copies its
    /// timestamps into the pool's host buffer once each is available.</summary>
    private void CopyTimings(VkCommandBuffer cmd)
    {
        if (!_timingThisFrame || _timedPasses[_timingPool] == 0) return;
        // cmd is the frame's last segment: SubmitFrame makes it wait for all of the frame's async work.
        if (_timingAsyncOpen && _timingEndBeforeJoin.Handle != 0 && _timingEndBeforeJoin.Handle == cmd.Handle) _timingAsyncOpen = false;
        // Async work still open may end after the frame's last graphics timestamp.
        if (_timingAsyncOpen) _timingUnbounded[_timingPool] = true;
        _device.Api.vkCmdCopyQueryPoolResults(cmd, _timingPools[_timingPool], 0, (uint)_timedPasses[_timingPool] * 2,
            _timingResults[_timingPool].Buffer, 0, sizeof(ulong), VkQueryResultFlags.Bit64 | VkQueryResultFlags.Wait);
        var barrier = new VkMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.Copy,
            srcAccessMask = VkAccessFlags2.TransferWrite,
            dstStageMask = VkPipelineStageFlags2.Host,
            dstAccessMask = VkAccessFlags2.HostRead,
        };
        var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
        _device.CmdPipelineBarrier2(cmd, &dependency);
    }

    /// <summary>Records the timeline value and ID of the frame the current pool timed; called after submission.</summary>
    private void FinishTimings(ulong value, ulong frame)
    {
        if (!_timingThisFrame) return;
        _timingValues[_timingPool] = value;
        _timingFrames[_timingPool] = frame;
        _lastTimedPool = _timingPool;
    }

    // -------- Readback --------

    /// <summary>Synchronously reads the headless target as top-down, tightly packed B8G8R8A8.</summary>
    /// <remarks>Blocks on GPU completion. A swapchain image expires at presentation; use <see cref="CaptureFrameAsync"/>.</remarks>
    public byte[] ReadbackColor(out uint width, out uint height)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ThrowIfValidationFailed();
        var texture = _target.Readable ?? throw new InvalidOperationException(
            "ReadbackColor needs a target that can be copied out of. A swapchain image is not; build the renderer from a headless SurfaceDescriptor.");
        width = texture.Width;
        height = texture.Height;
        var size = (ulong)width * height * 4;
        var (buffer, allocation, mapped) = CreateHostBuffer(size);
        try
        {
            var cmd = BeginReadback();
            CopyImageToBuffer(cmd, texture, buffer);
            EndReadback(cmd);
            Vma.vmaInvalidateAllocation(_device.Allocator, allocation, 0, size);
            var pixels = new byte[size];
            new ReadOnlySpan<byte>((void*)mapped, (int)size).CopyTo(pixels);
            ThrowIfValidationFailed();
            return pixels;
        }
        finally
        {
            Vma.vmaDestroyBuffer(_device.Allocator, buffer, allocation);
        }
    }

    /// <summary>Reads <paramref name="size"/> bytes of a buffer back to the CPU after all submitted work. Blocks.</summary>
    public byte[] ReadbackBuffer(BufferHandle handle, ulong offset, ulong size)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ThrowIfValidationFailed();
        if (size == 0 || size % 4 != 0 || offset % 4 != 0)
            throw new ArgumentException("Buffer readback offset and size must be non-zero multiples of four.", nameof(size));
        var source = ResolveBuffer(handle);
        if (offset + size > source.Size) throw new ArgumentOutOfRangeException(nameof(size), "The range overruns the buffer.");
        var (buffer, allocation, mapped) = CreateHostBuffer(size);
        try
        {
            var cmd = BeginReadback();
            BeginUsage();
            UseBuffer(source, VkPipelineStageFlags2.Copy, VkAccessFlags2.TransferRead, false);
            EmitBarriers(cmd);
            var copy = new VkBufferCopy { srcOffset = offset, dstOffset = 0, size = size };
            _device.Api.vkCmdCopyBuffer(cmd, source.Buffer, buffer, 1, &copy);
            EndReadback(cmd);
            Vma.vmaInvalidateAllocation(_device.Allocator, allocation, 0, size);
            var bytes = new byte[size];
            new ReadOnlySpan<byte>((void*)mapped, (int)size).CopyTo(bytes);
            ThrowIfValidationFailed();
            return bytes;
        }
        finally
        {
            Vma.vmaDestroyBuffer(_device.Allocator, buffer, allocation);
        }
    }

    private VkCommandBuffer BeginReadback()
    {
        if (_uploadsOpen) FlushUploads();
        Collect();
        return _graphicsCommands.Begin(_graphics);
    }

    private void EndReadback(VkCommandBuffer cmd)
    {
        _device.Api.vkEndCommandBuffer(cmd).CheckResult();
        var value = SubmitGraphics(new ReadOnlySpan<VkCommandBuffer>(&cmd, 1), default, default);
        _graphics.Wait(value, ReadbackTimeout);
        Collect();
    }

    private (VkBuffer Buffer, VmaAllocation Allocation, nint Mapped) CreateHostBuffer(ulong size)
    {
        var info = new VkBufferCreateInfo { size = size, usage = VkBufferUsageFlags.TransferDst, sharingMode = VkSharingMode.Exclusive };
        var allocation = new VmaAllocationCreateInfo
        {
            usage = VmaMemoryUsage.Auto,
            flags = VmaAllocationCreateFlags.HostAccessRandom | VmaAllocationCreateFlags.Mapped,
        };
        VmaAllocationInfo allocated;
        Vma.vmaCreateBuffer(_device.Allocator, in info, in allocation, out var buffer, out var memory, &allocated).CheckResult();
        return (buffer, memory, (nint)allocated.pMappedData);
    }

    private void CopyImageToBuffer(VkCommandBuffer cmd, TextureResource texture, VkBuffer buffer)
    {
        BeginUsage();
        UseView(texture.Default!, VkPipelineStageFlags2.Copy, VkAccessFlags2.TransferRead, false, VkImageLayout.TransferSrcOptimal);
        EmitBarriers(cmd);
        var region = new VkBufferImageCopy
        {
            imageSubresource = new VkImageSubresourceLayers { aspectMask = VkImageAspectFlags.Color, layerCount = 1 },
            imageExtent = new VkExtent3D { width = texture.Width, height = texture.Height, depth = 1 },
        };
        _device.Api.vkCmdCopyImageToBuffer(cmd, texture.Image, VkImageLayout.TransferSrcOptimal, buffer, 1, &region);
    }

    // -------- Capture --------

    /// <summary>Queues capture of the next presented frame.</summary>
    /// <remarks>Callable from any thread. The render thread records the copy into the frame and completes the task
    /// after the GPU finishes it.</remarks>
    /// <exception cref="NotSupportedException">The window was not created with <see cref="VulkanRendererOptions.AllowCapture"/>,
    /// or its surface does not allow copying.</exception>
    public Task<ColorReadback> CaptureFrameAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_target.SupportsCapture)
            throw new NotSupportedException("This target cannot be captured. Create the window renderer with AllowCapture.");
        var request = new TaskCompletionSource<ColorReadback>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (cancellationToken.CanBeCanceled)
        {
            var registration = cancellationToken.Register(static state => ((TaskCompletionSource<ColorReadback>)state!).TrySetCanceled(), request);
            request.Task.ContinueWith(static (_, state) => ((CancellationTokenRegistration)state!).Dispose(), registration,
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        // Acceptance is atomic with closing the queue, so the queue's answer is the disposed check.
#pragma warning disable CA1513
        if (!_captures.TryEnqueue(request)) throw new ObjectDisposedException(nameof(VulkanRenderer));
#pragma warning restore CA1513
        return request.Task;
    }

    /// <summary>Whether this renderer's frames can be captured.</summary>
    public bool CanCaptureFrame => _target.SupportsCapture;

    private List<PendingCapture>? RecordCaptures(VkCommandBuffer cmd, ViewResource backbuffer)
    {
        if (_captures.IsEmpty) return null;
        List<PendingCapture>? pending = null;
        var texture = backbuffer.Texture;
        while (_captures.TryDequeue(out var request))
        {
            if (request.Task.IsCompleted) continue;
            var size = (ulong)texture.Width * texture.Height * 4;
            var (buffer, allocation, _) = CreateHostBuffer(size);
            CopyImageToBuffer(cmd, texture, buffer);
            (pending ??= []).Add(new PendingCapture(request, buffer, allocation, texture.Width, texture.Height));
        }
        return pending;
    }

    private void CompleteCaptures(List<PendingCapture>? pending)
    {
        if (pending is null) return;
        try
        {
            _graphics.Wait(_graphics.Submitted, ReadbackTimeout);
        }
        catch (Exception error)
        {
            FailCaptures(pending, error);
            throw;
        }
        foreach (var capture in pending)
        {
            try
            {
                var size = (ulong)capture.Width * capture.Height * 4;
                VmaAllocationInfo info;
                Vma.vmaGetAllocationInfo(_device.Allocator, capture.Allocation, &info);
                Vma.vmaInvalidateAllocation(_device.Allocator, capture.Allocation, 0, size);
                var pixels = new byte[size];
                new ReadOnlySpan<byte>(info.pMappedData, (int)size).CopyTo(pixels);
                capture.Request.TrySetResult(new ColorReadback(pixels, capture.Width, capture.Height));
            }
            catch (Exception error)
            {
                capture.Request.TrySetException(error);
            }
            finally
            {
                Vma.vmaDestroyBuffer(_device.Allocator, capture.Buffer, capture.Allocation);
            }
        }
    }

    private void FailCaptures(List<PendingCapture>? pending, Exception? error)
    {
        if (pending is null) return;
        var reason = error ?? new InvalidOperationException("The frame failed before it was submitted.");
        foreach (var capture in pending)
        {
            capture.Request.TrySetException(reason);
            _retirement.Add(new Retirement.Entry(_graphics.Next, Retirement.Kind.Buffer, capture.Buffer.Handle, capture.Allocation));
        }
    }
}
