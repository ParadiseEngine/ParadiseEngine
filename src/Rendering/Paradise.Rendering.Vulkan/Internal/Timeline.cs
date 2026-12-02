using System;
using Vortice.Vulkan;

namespace Paradise.Rendering.Vulkan.Internal;

/// <summary>A queue's timeline semaphore: every submission signals the next value, and work retires by value.</summary>
internal sealed unsafe class Timeline : IDisposable
{
    private readonly VkDeviceApi _api;
    private ulong _completed;

    public Timeline(VkDeviceApi api, VkQueue queue, uint family)
    {
        _api = api;
        Queue = queue;
        Family = family;
        var type = new VkSemaphoreTypeCreateInfo { semaphoreType = VkSemaphoreType.Timeline, initialValue = 0 };
        var info = new VkSemaphoreCreateInfo { pNext = &type };
        VkSemaphore semaphore;
        api.vkCreateSemaphore(&info, &semaphore).CheckResult();
        Semaphore = semaphore;
    }

    public VkSemaphore Semaphore { get; }
    public VkQueue Queue { get; }
    public uint Family { get; }

    /// <summary>The value the last submission signals; zero before the first.</summary>
    public ulong Submitted { get; private set; }

    /// <summary>The value the next submission will signal.</summary>
    public ulong Next => Submitted + 1;

    /// <summary>Claims <see cref="Next"/> for a submission about to happen.</summary>
    public ulong Advance() => ++Submitted;

    public ulong Completed
    {
        get
        {
            if (_completed >= Submitted) return _completed;
            ulong value;
            _api.vkGetSemaphoreCounterValue(Semaphore, &value).CheckResult();
            _completed = value;
            return value;
        }
    }

    public bool IsComplete(ulong value) => value <= _completed || value <= Completed;

    /// <summary>Waits until <paramref name="value"/> completes.</summary>
    /// <exception cref="TimeoutException">The GPU did not reach it within <paramref name="timeout"/>.</exception>
    public void Wait(ulong value, TimeSpan timeout)
    {
        if (IsComplete(value)) return;
        var semaphore = Semaphore;
        var info = new VkSemaphoreWaitInfo { semaphoreCount = 1, pSemaphores = &semaphore, pValues = &value };
        var nanoseconds = (ulong)Math.Max(1, timeout.Ticks) * 100UL;
        var result = _api.vkWaitSemaphores(&info, nanoseconds);
        if (result == VkResult.Timeout)
        {
            throw new TimeoutException(
                $"The GPU did not finish submitted work within {timeout.TotalSeconds:0.#} s. " +
                "A software adapter may need PARADISE_GPU_TIMEOUT_SECONDS raised.");
        }
        result.CheckResult();
        _completed = Math.Max(_completed, value);
    }

    public void Dispose() => _api.vkDestroySemaphore(Semaphore);
}
