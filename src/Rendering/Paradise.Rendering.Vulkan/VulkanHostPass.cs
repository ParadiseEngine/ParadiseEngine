using System;
using Vortice.Vulkan;

namespace Paradise.Rendering.Vulkan;

/// <summary>Records native Vulkan commands in a frame-graph host pass.</summary>
/// <remarks>The callback runs on the render thread with the frame's command buffer outside any render pass. Its target
/// arrives in <see cref="VkImageLayout.ColorAttachmentOptimal"/> and must be left there; the renderer places full memory
/// barriers around the callback, so it may read and write any resource it owns. Keep captured resources alive until the
/// submission completes.</remarks>
public sealed class VulkanHostPass(Action<VulkanHostPassContext> record) : HostRenderPass
{
    private readonly Action<VulkanHostPassContext> _record = record ?? throw new ArgumentNullException(nameof(record));

    internal void Record(in VulkanHostPassContext context) => _record(context);
}

/// <summary>What a <see cref="VulkanHostPass"/> records with: the command buffer and the color target.</summary>
public readonly record struct VulkanHostPassContext(
    VulkanNativeHandles Device,
    VkCommandBuffer CommandBuffer,
    VkImage Target,
    VkImageView TargetView,
    VkFormat TargetFormat,
    uint Width,
    uint Height);

/// <summary>The renderer's native Vulkan objects, for integrations such as upscalers (DLSS, FSR, XeSS) and UI libraries.</summary>
/// <remarks>Borrowed: the renderer owns and destroys them. Submit only through the renderer, or on these queues after
/// waiting for its work.</remarks>
/// <param name="ApiVersion">The Vulkan version the device runs: 1.3, or 1.2 with <c>VK_KHR_dynamic_rendering</c> and
/// <c>VK_KHR_synchronization2</c> enabled, whose <c>KHR</c> entry points stand in for the 1.3 ones.</param>
public readonly record struct VulkanNativeHandles(
    VkInstance Instance,
    VkPhysicalDevice PhysicalDevice,
    VkDevice Device,
    VkQueue GraphicsQueue,
    uint GraphicsQueueFamily,
    VkQueue ComputeQueue,
    uint ComputeQueueFamily,
    VmaAllocator Allocator,
    VkVersion ApiVersion);
