using System;

namespace Paradise.Rendering.Vulkan;

/// <summary>Thrown when no suitable Vulkan device can be created: the loader is missing, no physical device offers
/// dynamic rendering, synchronization2 and timeline semaphores (Vulkan 1.3, or 1.2 with the two extensions), or the
/// requested device is absent.</summary>
/// <remarks>Distinct from other failures so a host or test can fall back to another backend, or skip, without
/// hiding a device that exists but fails to work.</remarks>
public sealed class VulkanUnavailableException : Exception
{
    public VulkanUnavailableException(string message) : base(message) { }
    public VulkanUnavailableException(string message, Exception innerException) : base(message, innerException) { }
}
