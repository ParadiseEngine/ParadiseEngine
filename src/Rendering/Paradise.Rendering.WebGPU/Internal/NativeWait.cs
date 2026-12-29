using Paradise.WebGPU;

namespace Paradise.Rendering.WebGPU.Internal;

/// <summary>Waits for what Dawn was asked, on the calling thread.</summary>
/// <remarks>Dawn's device is not thread-safe, and it completes a request inside a wait on the request's future, so the
/// thread that owns the device is the one that waits.</remarks>
internal static class NativeWait
{
    /// <summary>Whether <paramref name="future"/> has completed, waiting up to <paramref name="timeoutNs"/> for it.</summary>
    /// <exception cref="InvalidOperationException">Dawn refused the wait.</exception>
    public static bool Poll(Instance instance, Future future, ulong timeoutNs)
    {
        var wait = new FutureWaitInfo { Future = future };
        var status = instance.WaitAny(new Span<FutureWaitInfo>(ref wait), timeoutNs);
        if (status is not (WaitStatus.Success or WaitStatus.TimedOut))
            throw new InvalidOperationException($"Waiting for Dawn failed: {status}.");
        return wait.Completed;
    }

    /// <summary>The result of <paramref name="request"/>, whose future is <paramref name="future"/>.</summary>
    /// <param name="what">What was asked, for the timeout's message.</param>
    /// <exception cref="TimeoutException">It did not complete within <paramref name="timeoutNs"/>.</exception>
    public static T Complete<T>(Instance instance, Future future, Task<T> request, ulong timeoutNs, string what)
    {
        if (!Poll(instance, future, timeoutNs))
        {
            throw new TimeoutException($"{what} did not complete within {timeoutNs / 1e9:0.#} s. "
                + "A software adapter may need PARADISE_GPU_TIMEOUT_SECONDS raised.");
        }
        return request.GetAwaiter().GetResult();
    }

    /// <summary>Waits until the queue has done everything submitted so far.</summary>
    public static void SubmittedWork(Instance instance, Queue queue, ulong timeoutNs)
    {
        var request = queue.OnSubmittedWorkDoneAsync(out var future);
        var (status, message) = Complete(instance, future, request, timeoutNs, "The submitted GPU work");
        if (status != QueueWorkDoneStatus.Success)
            throw new InvalidOperationException($"The submitted GPU work did not complete ({status}): {message}");
    }
}
