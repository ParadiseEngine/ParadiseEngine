using Paradise.WebGPU;

namespace Paradise.Testing;

/// <summary>Completes, on the calling thread, what a test asks of a Dawn device.</summary>
internal static class WebGpuRequests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(
        double.TryParse(Environment.GetEnvironmentVariable("PARADISE_GPU_TIMEOUT_SECONDS"), System.Globalization.CultureInfo.InvariantCulture,
            out var seconds) && seconds > 0 ? seconds : 10);

    /// <summary>Processes the instance's events until <paramref name="request"/> completes.</summary>
    public static T Complete<T>(this Instance instance, Task<T> request) =>
        instance.TryProcessEventsUntil(request, s_timeout, out var result)
            ? result
            : throw new TimeoutException($"Dawn did not answer within {s_timeout.TotalSeconds:0.#} s.");

    /// <summary>The error the device's last pushed scope caught, <see cref="ErrorType.NoError"/> where it caught none.</summary>
    public static (ErrorType Type, string Message) PopErrorScope(this Instance instance, Device device)
    {
        var (_, type, message) = instance.Complete(device.PopErrorScopeAsync());
        return (type, message);
    }
}
