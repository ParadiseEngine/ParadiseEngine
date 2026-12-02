using System;

namespace Paradise.Rendering.Vulkan;

/// <summary>Thrown when a resource handle is stale, invalid or was never issued by this renderer.</summary>
public sealed class StaleHandleException : InvalidOperationException
{
    public StaleHandleException(string message) : base(message) { }
}
