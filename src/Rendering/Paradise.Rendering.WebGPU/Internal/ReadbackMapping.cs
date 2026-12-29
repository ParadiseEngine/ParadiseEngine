using System.Diagnostics;
using Paradise.WebGPU;
using WgBuffer = Paradise.WebGPU.Buffer;

namespace Paradise.Rendering.WebGPU.Internal;

/// <summary>A mapping Dawn was asked for, which a wait on its future completes.</summary>
internal readonly record struct PendingMap(Future Future, Task<BufferMapResult> Request);

/// <summary>Maps readback buffers on the calling thread.</summary>
/// <remarks>The caller owns the buffer exclusively and must unmap it in a finally block, including on failure.</remarks>
internal static class ReadbackMapping
{
    /// <summary>Maps the first <paramref name="bytes"/> of <paramref name="buffer"/> for reading, waiting for the GPU
    /// work that uses it.</summary>
    /// <exception cref="TimeoutException">The mapping did not complete within <paramref name="timeoutNs"/>.</exception>
    /// <exception cref="InvalidOperationException">Dawn refused the mapping.</exception>
    internal static void Map(Instance instance, WgBuffer buffer, nuint bytes, ulong timeoutNs)
    {
        var (future, request) = Request(buffer, bytes);
        ThrowUnlessMapped(NativeWait.Complete(instance, future, request, timeoutNs, "GPU readback"));
    }

    /// <summary>Starts mapping the first <paramref name="bytes"/> of <paramref name="buffer"/> for reading.</summary>
    /// <remarks>The mapping completes once the GPU has finished the work that uses the buffer, inside a
    /// <see cref="Poll"/> or <see cref="Await"/> on this thread.</remarks>
    internal static PendingMap Request(WgBuffer buffer, nuint bytes)
    {
        var request = buffer.MapAsync(MapMode.Read, 0, bytes, out var future);
        return new PendingMap(future, request);
    }

    /// <summary>Whether a requested mapping has completed, without waiting.</summary>
    internal static bool Poll(Instance instance, in PendingMap map) =>
        map.Request.IsCompleted || NativeWait.Poll(instance, map.Future, 0);

    /// <summary>Polls a requested mapping until it completes, yielding between polls, and checks that it mapped.</summary>
    /// <remarks>Without Dawn's timed waits, which held native handles for each timing readback on D3D12. On failure the
    /// pending mapping is aborted and its cancellation drained, so the buffer is unmapped.</remarks>
    internal static void Await(Instance instance, WgBuffer buffer, in PendingMap map, TimeSpan timeout)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            while (!Poll(instance, map))
            {
                if (Stopwatch.GetElapsedTime(started) >= timeout)
                    throw new TimeoutException($"GPU readback did not complete within {timeout.TotalSeconds:0.#} seconds.");
                Thread.Yield();
            }
        }
        catch
        {
            // Abort a pending map and drain its cancellation without a timed wait.
            buffer.Unmap();
            NativeWait.Poll(instance, map.Future, 0);
            throw;
        }
        ThrowUnlessMapped(map.Request.GetAwaiter().GetResult());
    }

    private static void ThrowUnlessMapped(in BufferMapResult result)
    {
        if (result.Status != MapAsyncStatus.Success)
            throw new InvalidOperationException($"GPU readback mapping failed ({result.Status}): {result.Message}");
    }
}
