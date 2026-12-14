using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using WebGpuSharp;
using WebGpuSharp.FFI;
using WebGpuSharp.Marshalling;

namespace Paradise.Rendering.WebGPU.Internal;

/// <summary>Maps a readback on the calling thread without Dawn's timed native waits.</summary>
internal static class ReadbackMapping
{
    /// <remarks>The caller owns the buffer exclusively and must unmap it in a finally block,
    /// including on failure. No callback captures managed or stack state: a cancelled mapping
    /// may complete after a timeout. Zero-timeout polling avoids the D3D12 event retention in
    /// the timed queue-wait/map-wait sequence in WebGPUSharp 0.5.7.</remarks>
    internal static void Map(Instance instance, WebGpuSharp.Buffer buffer, nuint bytes)
    {
        var info = Request(buffer, bytes);
        Await(instance, buffer, ref info, TimeSpan.FromSeconds(5));
    }

    /// <summary>Starts mapping the first <paramref name="bytes"/> of <paramref name="buffer"/> for reading.</summary>
    /// <remarks>The mapping completes once the GPU has finished the work that uses the buffer, inside a
    /// <see cref="Poll"/> or <see cref="Await"/> on this thread.</remarks>
    internal static unsafe FutureWaitInfo Request(WebGpuSharp.Buffer buffer, nuint bytes) => new()
    {
        Future = WebGPUMarshal.GetHandle(buffer).MapAsync(MapMode.Read, 0, bytes, new BufferMapCallbackInfoFFI
        {
            Mode = CallbackMode.WaitAnyOnly,
            Callback = &Mapped,
        }),
    };

    /// <summary>Whether a requested mapping has completed, without waiting.</summary>
    internal static unsafe bool Poll(Instance instance, ref FutureWaitInfo info)
    {
        if (info.Completed) return true;
        fixed (FutureWaitInfo* wait = &info)
        {
            var status = WebGPUMarshal.GetHandle(instance).WaitAny(1, wait, 0);
            if (status is not (WaitStatus.Success or WaitStatus.TimedOut))
                throw new InvalidOperationException($"Readback wait failed: {status}.");
            return wait->Completed;
        }
    }

    /// <summary>Polls a requested mapping until it completes, yielding between polls, and checks that it mapped.</summary>
    /// <remarks>On failure the pending mapping is aborted and its cancellation drained, so the buffer is unmapped.</remarks>
    internal static unsafe void Await(Instance instance, WebGpuSharp.Buffer buffer, ref FutureWaitInfo info, TimeSpan timeout)
    {
        var nativeBuffer = WebGPUMarshal.GetHandle(buffer);
        var started = Stopwatch.GetTimestamp();
        try
        {
            while (!Poll(instance, ref info))
            {
                if (Stopwatch.GetElapsedTime(started) >= timeout)
                    throw new TimeoutException($"GPU readback did not complete within {timeout.TotalSeconds:0.#} seconds.");
                Thread.Yield();
            }
        }
        catch
        {
            // Abort a pending map and drain its cancellation callback without a timed wait.
            nativeBuffer.Unmap();
            fixed (FutureWaitInfo* wait = &info) WebGPUMarshal.GetHandle(instance).WaitAny(1, wait, 0);
            throw;
        }
        if (nativeBuffer.GetMapState() != BufferMapState.Mapped)
            throw new InvalidOperationException("GPU readback mapping failed.");
    }

    // Dawn requires a callback even when only the future and final map state are consumed.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void Mapped(MapAsyncStatus status, StringViewFFI message, void* first, void* second)
    {
    }
}
