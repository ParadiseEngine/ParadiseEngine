using System;
using System.Collections.Generic;

namespace Paradise.Rendering.Vulkan;

/// <summary>Thrown after the Khronos validation layer reported an error, from the next submission or readback of a
/// renderer created with <see cref="VulkanRendererOptions.Validation"/>.</summary>
public sealed class VulkanValidationException : Exception
{
    public VulkanValidationException(IReadOnlyList<string> messages)
        : base($"The Vulkan validation layer reported {messages.Count} error(s):{Environment.NewLine}{string.Join(Environment.NewLine, messages)}")
    {
        Messages = messages;
    }

    /// <summary>The layer's messages, oldest first.</summary>
    public IReadOnlyList<string> Messages { get; }
}
