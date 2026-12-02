using System;
using Vortice.Vulkan;

namespace Paradise.Rendering.Vulkan.Internal;

/// <summary>What the GPU last did to a buffer or one image subresource, for deriving the next barrier.</summary>
/// <remarks>Valid only within <see cref="Epoch"/>: every command buffer opens with a full memory barrier, so state
/// recorded under an older epoch is already visible and waits on nothing. Image layouts persist across epochs.</remarks>
internal struct HazardState
{
    public uint Epoch;
    public VkPipelineStageFlags2 WriteStages;
    public VkAccessFlags2 WriteAccess;
    public VkPipelineStageFlags2 ReadStages;
    public VkPipelineStageFlags2 VisibleStages;
    public VkImageLayout Layout;
}

/// <summary>A buffer and its allocation.</summary>
internal sealed class BufferResource
{
    public VkBuffer Buffer;
    public VmaAllocation Allocation;
    public ulong Size;
    public BufferUsage Usage;
    public ulong DeviceAddress;
    public HazardState State;
    public uint PassStamp;
    public uint JournalStamp;
    public VkPipelineStageFlags2 PassStages;
    public VkAccessFlags2 PassAccess;
    public bool PassWrites;
    public uint UploadEpoch;
    public ulong UploadStart;
    public ulong UploadEnd;
    public ulong LastBatch;

    /// <summary>Shared concurrently by the graphics and compute families, so an async pass may bind it.</summary>
    public bool Shared;
    public bool Released;
}

/// <summary>A texture, its default view and the state of every subresource (mip-major within each layer).</summary>
internal sealed class TextureResource
{
    public VkImage Image;
    public VmaAllocation Allocation;
    public bool OwnsImage = true;
    public VkImageView DefaultView;
    public VkFormat Format;
    public TextureFormat EngineFormat;
    public VkImageAspectFlags Aspect;
    public TextureDimension Dimension;
    public uint Width;
    public uint Height;
    public uint Depth;
    public uint MipLevels;
    public uint ArrayLayers;
    public TextureUsage Usage;
    public HazardState[] States = [];
    public uint JournalStamp;
    public ulong LastBatch;

    /// <summary>Shared concurrently by the graphics and compute families, so an async pass may bind it.</summary>
    public bool Shared;
    public bool Released;
    public ViewResource? Default;

    public ref HazardState StateOf(uint mip, uint layer) => ref States[layer * MipLevels + mip];

    public void ResetStates(VkImageLayout layout)
    {
        States = new HazardState[Math.Max(1u, MipLevels * ArrayLayers)];
        for (var i = 0; i < States.Length; i++) States[i].Layout = layout;
    }
}

/// <summary>A view of a range of a texture's subresources.</summary>
internal sealed class ViewResource
{
    public VkImageView View;
    public TextureResource Texture = null!;
    public uint BaseMip;
    public uint MipCount;
    public uint BaseLayer;
    public uint LayerCount;
    public VkImageAspectFlags Aspect;
    public bool OwnsView;
    public uint PassStamp;
    public VkImageLayout PassLayout;
    public VkPipelineStageFlags2 PassStages;
    public VkAccessFlags2 PassAccess;
    public bool PassWrites;
}

internal sealed class SamplerResource
{
    public VkSampler Sampler;
}

/// <summary>How one resource of a bind group is used, which is what its barriers are derived from.</summary>
internal readonly record struct BindingUse(
    BufferResource? Buffer,
    ViewResource? View,
    AccelerationStructureResource? Structure,
    ShaderStage Visibility,
    VkAccessFlags2 Access,
    bool Writes,
    VkImageLayout Layout);

/// <summary>A descriptor set, the pool it came from, its layout and what it binds.</summary>
internal sealed class BindGroupResource
{
    public VkDescriptorSet Set;
    public DescriptorPoolEntry Pool = null!;
    public VkDescriptorSetLayout Layout;
    public IDisposable? LayoutLease;
    public BindingUse[] Uses = [];
    public bool HasDynamicOffset;
    public uint PassStamp;
}

/// <summary>A graphics, compute, mesh or ray-tracing pipeline and the layout its bind groups must match.</summary>
internal sealed class PipelineResource
{
    public VkPipeline Pipeline;
    public VkPipelineLayout Layout;
    public VkDescriptorSetLayout[] SetLayouts = [];
    public VkPipelineBindPoint BindPoint;
    public bool HasDepth;
    public IDisposable? Lease;
    public ShaderBindingTable? BindingTable;
}

/// <summary>The shader binding table of a ray-tracing pipeline: one buffer with its regions.</summary>
internal sealed class ShaderBindingTable
{
    public BufferResource Buffer = null!;
    public VkStridedDeviceAddressRegionKHR RayGeneration;
    public VkStridedDeviceAddressRegionKHR Miss;
    public VkStridedDeviceAddressRegionKHR Hit;
}

/// <summary>An acceleration structure and the buffer that stores it.</summary>
internal sealed class AccelerationStructureResource
{
    public VkAccelerationStructureKHR Structure;
    public BufferResource Storage = null!;
    public ulong DeviceAddress;
    public bool TopLevel;
    public uint MaxInstances;
    public ulong ScratchSize;
    public BufferResource? Scratch;
    public HazardState State;
    public uint PassStamp;
    public uint JournalStamp;
}
