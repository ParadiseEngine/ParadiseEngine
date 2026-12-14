using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using WebGpuSharp;
using WebGpuSharp.FFI;
using WebGpuSharp.Marshalling;

namespace Paradise.Rendering.WebGPU.Internal;

/// <summary>Keeps, for each presenting frame, a future that resolves when the queue has done the work submitted up to
/// and including it, so frames can be paced and their completion observed by ID.</summary>
/// <remarks>One <c>wgpuQueueOnSubmittedWorkDone</c> a frame, in <c>WaitAnyOnly</c> mode: its callback runs only inside a
/// wait on this thread, and a future is retired by the wait that sees it complete. Observing completion polls with a
/// zero timeout, as timestamp readback does (<c>docs/rendering/showcase-profiling.md</c>), since Dawn's timed waits held
/// native handles on D3D12; only the pacing wait, which a headless renderer always made once a frame, is timed.</remarks>
internal sealed unsafe class FrameFences(Queue queue, Instance instance)
{
    // More than the most frames a headless target lets be in flight, so a frame's slot is reused only after the pacing
    // wait has seen it finish.
    private const int Capacity = 16;
    private readonly FutureWaitInfo[] _futures = new FutureWaitInfo[Capacity];
    private readonly bool[] _retired = new bool[Capacity];
    private ulong _completed;

    /// <summary>Frames tracked so far: the ID of the last one.</summary>
    public ulong Submitted { get; private set; }

    /// <summary>The latest frame known finished, with all before it, after polling the futures of those that follow.</summary>
    public ulong Completed
    {
        get
        {
            while (_completed < Submitted && Poll(_completed + 1, 0)) _completed++;
            return _completed;
        }
    }

    /// <summary>Starts the future of the presenting submission just made, frame <paramref name="frame"/>.</summary>
    public void Track(ulong frame)
    {
        var slot = Slot(frame);
        if (frame > Capacity && !Poll(frame - Capacity, 0))
            throw new InvalidOperationException($"Frame {frame - Capacity} has not finished; at most {Capacity} frames can be tracked in flight.");
        var future = WebGPU_FFI.QueueOnSubmittedWorkDone(WebGPUMarshal.GetHandle(queue), new QueueWorkDoneCallbackInfoFFI
        {
            Mode = CallbackMode.WaitAnyOnly,
            Callback = &OnWorkDone,
        });
        _futures[slot] = new FutureWaitInfo { Future = future };
        _retired[slot] = false;
        Submitted = frame;
    }

    /// <summary>Waits until <paramref name="frame"/> has finished: a timed wait on its own future, then zero-timeout
    /// polls that retire the earlier ones, which finished before it.</summary>
    /// <exception cref="TimeoutException">The GPU did not finish it within <paramref name="timeoutNs"/>.</exception>
    public void Wait(ulong frame, ulong timeoutNs)
    {
        if (frame <= _completed) return;
        if (!Poll(frame, timeoutNs))
        {
            throw new TimeoutException($"The GPU did not finish frame {frame} within {timeoutNs / 1e9:0.#} s. "
                + "A software adapter may need PARADISE_GPU_TIMEOUT_SECONDS raised.");
        }
        while (_completed < frame && Poll(_completed + 1, 0)) _completed++;
        _completed = Math.Max(_completed, frame);
    }

    /// <summary>Whether <paramref name="frame"/> has finished, waiting up to <paramref name="timeoutNs"/> for it.</summary>
    /// <exception cref="InvalidOperationException">The wait failed, or the frame's work did not complete (a lost device).</exception>
    private bool Poll(ulong frame, ulong timeoutNs)
    {
        var slot = Slot(frame);
        if (_retired[slot]) return true;
        t_status = default;
        fixed (FutureWaitInfo* wait = &_futures[slot])
        {
            var status = WebGPU_FFI.InstanceWaitAny(WebGPUMarshal.GetHandle(instance), 1, wait, timeoutNs);
            if (status is not (WaitStatus.Success or WaitStatus.TimedOut))
                throw new InvalidOperationException($"Waiting for frame {frame} failed: {status}.");
            if (!wait->Completed) return false;
        }
        _retired[slot] = true;
        if (t_status != QueueWorkDoneStatus.Success)
            throw new InvalidOperationException($"Frame {frame}'s work did not complete: {t_status}.");
        return true;
    }

    private static int Slot(ulong frame) => (int)(frame % Capacity);

    [ThreadStatic]
    private static QueueWorkDoneStatus t_status;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnWorkDone(QueueWorkDoneStatus status, StringViewFFI message, void* userdata1, void* userdata2) =>
        t_status = status;
}
