using System;
using Vortice.Vulkan;

namespace Paradise.Rendering.Vulkan.Internal;

/// <summary>Maps engine enums onto Vulkan's.</summary>
internal static class VulkanFormats
{
    public static VkFormat ToVk(TextureFormat format, VkFormat depthStencil) => format switch
    {
        TextureFormat.R8Unorm => VkFormat.R8Unorm,
        TextureFormat.Rgba8Unorm => VkFormat.R8G8B8A8Unorm,
        TextureFormat.Rgba8UnormSrgb => VkFormat.R8G8B8A8Srgb,
        TextureFormat.Bgra8Unorm => VkFormat.B8G8R8A8Unorm,
        TextureFormat.Bgra8UnormSrgb => VkFormat.B8G8R8A8Srgb,
        TextureFormat.Rgba32Float => VkFormat.R32G32B32A32Sfloat,
        TextureFormat.Rgba16Float => VkFormat.R16G16B16A16Sfloat,
        TextureFormat.R32Float => VkFormat.R32Sfloat,
        TextureFormat.Depth32Float => VkFormat.D32Sfloat,
        TextureFormat.Depth24PlusStencil8 => depthStencil,
        TextureFormat.Bc1RgbaUnorm => VkFormat.Bc1RgbaUnormBlock,
        TextureFormat.Bc1RgbaUnormSrgb => VkFormat.Bc1RgbaSrgbBlock,
        TextureFormat.Bc3RgbaUnorm => VkFormat.Bc3UnormBlock,
        TextureFormat.Bc3RgbaUnormSrgb => VkFormat.Bc3SrgbBlock,
        TextureFormat.Bc4RUnorm => VkFormat.Bc4UnormBlock,
        TextureFormat.Bc5RgUnorm => VkFormat.Bc5UnormBlock,
        TextureFormat.Bc7RgbaUnorm => VkFormat.Bc7UnormBlock,
        TextureFormat.Bc7RgbaUnormSrgb => VkFormat.Bc7SrgbBlock,
        TextureFormat.Etc2Rgba8Unorm => VkFormat.Etc2R8G8B8A8UnormBlock,
        TextureFormat.Etc2Rgba8UnormSrgb => VkFormat.Etc2R8G8B8A8SrgbBlock,
        TextureFormat.EacRg11Unorm => VkFormat.EacR11G11UnormBlock,
        TextureFormat.Astc4x4Unorm => VkFormat.Astc4x4UnormBlock,
        TextureFormat.Astc4x4UnormSrgb => VkFormat.Astc4x4SrgbBlock,
        _ => throw new NotSupportedException($"Texture format '{format}' has no Vulkan mapping."),
    };

    public static TextureFormat FromVk(VkFormat format) => format switch
    {
        VkFormat.B8G8R8A8Unorm => TextureFormat.Bgra8Unorm,
        VkFormat.B8G8R8A8Srgb => TextureFormat.Bgra8UnormSrgb,
        VkFormat.R8G8B8A8Unorm => TextureFormat.Rgba8Unorm,
        VkFormat.R8G8B8A8Srgb => TextureFormat.Rgba8UnormSrgb,
        VkFormat.R16G16B16A16Sfloat => TextureFormat.Rgba16Float,
        _ => throw new NotSupportedException($"Vulkan format '{format}' has no engine mapping."),
    };

    public static bool IsDepth(TextureFormat format) => format is TextureFormat.Depth32Float or TextureFormat.Depth24PlusStencil8;

    public static VkImageAspectFlags AspectOf(TextureFormat format) => format switch
    {
        TextureFormat.Depth32Float => VkImageAspectFlags.Depth,
        TextureFormat.Depth24PlusStencil8 => VkImageAspectFlags.Depth | VkImageAspectFlags.Stencil,
        _ => VkImageAspectFlags.Color,
    };

    /// <summary>Bytes per texel, or per 4x4 block for a compressed format, and the block's edge in texels.</summary>
    public static (uint Bytes, uint Block) TexelBlock(TextureFormat format) => format switch
    {
        TextureFormat.R8Unorm => (1, 1),
        TextureFormat.Rgba8Unorm or TextureFormat.Rgba8UnormSrgb or TextureFormat.Bgra8Unorm or TextureFormat.Bgra8UnormSrgb => (4, 1),
        TextureFormat.R32Float or TextureFormat.Depth32Float or TextureFormat.Depth24PlusStencil8 => (4, 1),
        TextureFormat.Rgba16Float => (8, 1),
        TextureFormat.Rgba32Float => (16, 1),
        TextureFormat.Bc1RgbaUnorm or TextureFormat.Bc1RgbaUnormSrgb or TextureFormat.Bc4RUnorm => (8, 4),
        TextureFormat.Bc3RgbaUnorm or TextureFormat.Bc3RgbaUnormSrgb or TextureFormat.Bc5RgUnorm
            or TextureFormat.Bc7RgbaUnorm or TextureFormat.Bc7RgbaUnormSrgb => (16, 4),
        TextureFormat.Etc2Rgba8Unorm or TextureFormat.Etc2Rgba8UnormSrgb or TextureFormat.EacRg11Unorm => (16, 4),
        TextureFormat.Astc4x4Unorm or TextureFormat.Astc4x4UnormSrgb => (16, 4),
        _ => throw new NotSupportedException($"Texture format '{format}' has no texel size."),
    };

    public static VkFormat ToVk(VertexFormat format) => format switch
    {
        VertexFormat.Float32 => VkFormat.R32Sfloat,
        VertexFormat.Float32x2 => VkFormat.R32G32Sfloat,
        VertexFormat.Float32x3 => VkFormat.R32G32B32Sfloat,
        VertexFormat.Float32x4 => VkFormat.R32G32B32A32Sfloat,
        VertexFormat.Uint8x4 => VkFormat.R8G8B8A8Uint,
        VertexFormat.Unorm8x4 => VkFormat.R8G8B8A8Unorm,
        VertexFormat.Sint16x2 => VkFormat.R16G16Sint,
        VertexFormat.Snorm16x2 => VkFormat.R16G16Snorm,
        VertexFormat.Uint16x2 => VkFormat.R16G16Uint,
        VertexFormat.Uint16x4 => VkFormat.R16G16B16A16Uint,
        VertexFormat.Sint32 => VkFormat.R32Sint,
        VertexFormat.Sint32x2 => VkFormat.R32G32Sint,
        VertexFormat.Sint32x3 => VkFormat.R32G32B32Sint,
        VertexFormat.Sint32x4 => VkFormat.R32G32B32A32Sint,
        VertexFormat.Uint32 => VkFormat.R32Uint,
        VertexFormat.Uint32x2 => VkFormat.R32G32Uint,
        VertexFormat.Uint32x3 => VkFormat.R32G32B32Uint,
        VertexFormat.Uint32x4 => VkFormat.R32G32B32A32Uint,
        _ => throw new NotSupportedException($"Vertex format '{format}' has no Vulkan mapping."),
    };

    public static VkBufferUsageFlags ToVk(BufferUsage usage, bool deviceAddress, bool accelerationInput)
    {
        var flags = VkBufferUsageFlags.TransferSrc | VkBufferUsageFlags.TransferDst;
        if ((usage & BufferUsage.Vertex) != 0) flags |= VkBufferUsageFlags.VertexBuffer;
        if ((usage & BufferUsage.Index) != 0) flags |= VkBufferUsageFlags.IndexBuffer;
        if ((usage & BufferUsage.Uniform) != 0) flags |= VkBufferUsageFlags.UniformBuffer;
        if ((usage & BufferUsage.Storage) != 0) flags |= VkBufferUsageFlags.StorageBuffer;
        if ((usage & BufferUsage.Indirect) != 0) flags |= VkBufferUsageFlags.IndirectBuffer;
        var geometry = (usage & (BufferUsage.Vertex | BufferUsage.Index | BufferUsage.Storage)) != 0;
        if (deviceAddress && geometry) flags |= VkBufferUsageFlags.ShaderDeviceAddress;
        if (accelerationInput && geometry) flags |= VkBufferUsageFlags.AccelerationStructureBuildInputReadOnlyKHR;
        return flags;
    }

    public static VkImageUsageFlags ToVk(TextureUsage usage, bool depth)
    {
        var flags = VkImageUsageFlags.None;
        if ((usage & TextureUsage.CopySrc) != 0) flags |= VkImageUsageFlags.TransferSrc;
        if ((usage & TextureUsage.CopyDst) != 0) flags |= VkImageUsageFlags.TransferDst;
        if ((usage & TextureUsage.TextureBinding) != 0) flags |= VkImageUsageFlags.Sampled;
        if ((usage & TextureUsage.StorageBinding) != 0) flags |= VkImageUsageFlags.Storage;
        if ((usage & TextureUsage.RenderAttachment) != 0)
            flags |= depth ? VkImageUsageFlags.DepthStencilAttachment : VkImageUsageFlags.ColorAttachment;
        return flags;
    }

    public static VkCompareOp ToVk(CompareFunction compare) => compare switch
    {
        CompareFunction.Never => VkCompareOp.Never,
        CompareFunction.Less => VkCompareOp.Less,
        CompareFunction.Equal => VkCompareOp.Equal,
        CompareFunction.LessEqual => VkCompareOp.LessOrEqual,
        CompareFunction.Greater => VkCompareOp.Greater,
        CompareFunction.NotEqual => VkCompareOp.NotEqual,
        CompareFunction.GreaterEqual => VkCompareOp.GreaterOrEqual,
        CompareFunction.Always => VkCompareOp.Always,
        _ => throw new NotSupportedException($"Compare function '{compare}' has no Vulkan mapping."),
    };

    public static VkSamplerAddressMode ToVk(SamplerAddressMode mode) => mode switch
    {
        SamplerAddressMode.Repeat => VkSamplerAddressMode.Repeat,
        SamplerAddressMode.MirrorRepeat => VkSamplerAddressMode.MirroredRepeat,
        SamplerAddressMode.ClampToEdge => VkSamplerAddressMode.ClampToEdge,
        _ => throw new NotSupportedException($"Address mode '{mode}' has no Vulkan mapping."),
    };

    public static VkFilter ToVk(SamplerFilterMode mode) => mode == SamplerFilterMode.Linear ? VkFilter.Linear : VkFilter.Nearest;

    public static VkSamplerMipmapMode ToVkMipmap(SamplerFilterMode mode) =>
        mode == SamplerFilterMode.Linear ? VkSamplerMipmapMode.Linear : VkSamplerMipmapMode.Nearest;

    public static VkPrimitiveTopology ToVk(PrimitiveTopology topology) => topology switch
    {
        PrimitiveTopology.PointList => VkPrimitiveTopology.PointList,
        PrimitiveTopology.LineList => VkPrimitiveTopology.LineList,
        PrimitiveTopology.LineStrip => VkPrimitiveTopology.LineStrip,
        PrimitiveTopology.TriangleList => VkPrimitiveTopology.TriangleList,
        PrimitiveTopology.TriangleStrip => VkPrimitiveTopology.TriangleStrip,
        _ => throw new NotSupportedException($"Topology '{topology}' has no Vulkan mapping."),
    };

    public static VkCullModeFlags ToVk(CullMode cull) => cull switch
    {
        CullMode.None => VkCullModeFlags.None,
        CullMode.Front => VkCullModeFlags.Front,
        CullMode.Back => VkCullModeFlags.Back,
        _ => throw new NotSupportedException($"Cull mode '{cull}' has no Vulkan mapping."),
    };

    public static VkFrontFace ToVk(FrontFace face) => face == FrontFace.Clockwise ? VkFrontFace.Clockwise : VkFrontFace.CounterClockwise;

    public static VkIndexType ToVk(IndexFormat format) => format == IndexFormat.Uint32 ? VkIndexType.Uint32 : VkIndexType.Uint16;

    public static VkShaderStageFlags ToVk(ShaderStage stage)
    {
        var flags = VkShaderStageFlags.None;
        if ((stage & ShaderStage.Vertex) != 0) flags |= VkShaderStageFlags.Vertex;
        if ((stage & ShaderStage.Fragment) != 0) flags |= VkShaderStageFlags.Fragment;
        if ((stage & ShaderStage.Compute) != 0) flags |= VkShaderStageFlags.Compute;
        if ((stage & ShaderStage.Mesh) != 0) flags |= VkShaderStageFlags.MeshEXT;
        if ((stage & ShaderStage.Task) != 0) flags |= VkShaderStageFlags.TaskEXT;
        if ((stage & ShaderStage.RayGeneration) != 0) flags |= VkShaderStageFlags.RaygenKHR;
        if ((stage & ShaderStage.Miss) != 0) flags |= VkShaderStageFlags.MissKHR;
        if ((stage & ShaderStage.ClosestHit) != 0) flags |= VkShaderStageFlags.ClosestHitKHR;
        if ((stage & ShaderStage.AnyHit) != 0) flags |= VkShaderStageFlags.AnyHitKHR;
        return flags;
    }

    /// <summary>The pipeline stages a binding visible to <paramref name="stage"/> is read or written in.</summary>
    public static VkPipelineStageFlags2 PipelineStages(ShaderStage stage)
    {
        var flags = VkPipelineStageFlags2.None;
        if ((stage & ShaderStage.Vertex) != 0) flags |= VkPipelineStageFlags2.VertexShader;
        if ((stage & ShaderStage.Fragment) != 0) flags |= VkPipelineStageFlags2.FragmentShader;
        if ((stage & ShaderStage.Compute) != 0) flags |= VkPipelineStageFlags2.ComputeShader;
        if ((stage & ShaderStage.Mesh) != 0) flags |= VkPipelineStageFlags2.MeshShaderEXT;
        if ((stage & ShaderStage.Task) != 0) flags |= VkPipelineStageFlags2.TaskShaderEXT;
        if ((stage & (ShaderStage.RayGeneration | ShaderStage.Miss | ShaderStage.ClosestHit | ShaderStage.AnyHit)) != 0)
            flags |= VkPipelineStageFlags2.RayTracingShaderKHR;
        return flags;
    }
}
