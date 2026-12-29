using System;
using WgVertexFormat = Paradise.WebGPU.VertexFormat;
using WgPrimitiveTopology = Paradise.WebGPU.PrimitiveTopology;
using WgIndexFormat = Paradise.WebGPU.IndexFormat;
using WgVertexStepMode = Paradise.WebGPU.VertexStepMode;
using WgBufferUsage = Paradise.WebGPU.BufferUsage;
using WgTextureFormat = Paradise.WebGPU.TextureFormat;
using WgTextureUsage = Paradise.WebGPU.TextureUsage;
using WgTextureDimension = Paradise.WebGPU.TextureDimension;
using WgAddressMode = Paradise.WebGPU.AddressMode;
using WgFilterMode = Paradise.WebGPU.FilterMode;
using WgMipmapFilterMode = Paradise.WebGPU.MipmapFilterMode;
using WgCompareFunction = Paradise.WebGPU.CompareFunction;
using WgTextureViewDimension = Paradise.WebGPU.TextureViewDimension;

namespace Paradise.Rendering.WebGPU.Internal;

/// <summary>Maps rendering enum values explicitly to and from WebGPU's.</summary>
/// <remarks>Numeric casts would depend on the libraries sharing enum values. Texture conversion
/// from WebGPU supports only its explicitly listed subset of the forward mappings.</remarks>
internal static class FormatConversions
{
    public static WgVertexFormat ToWgpu(VertexFormat f) => f switch
    {
        VertexFormat.Float32 => WgVertexFormat.Float32,
        VertexFormat.Float32x2 => WgVertexFormat.Float32x2,
        VertexFormat.Float32x3 => WgVertexFormat.Float32x3,
        VertexFormat.Float32x4 => WgVertexFormat.Float32x4,
        VertexFormat.Uint8x4 => WgVertexFormat.Uint8x4,
        VertexFormat.Unorm8x4 => WgVertexFormat.Unorm8x4,
        VertexFormat.Sint16x2 => WgVertexFormat.Sint16x2,
        VertexFormat.Snorm16x2 => WgVertexFormat.Snorm16x2,
        VertexFormat.Uint16x2 => WgVertexFormat.Uint16x2,
        VertexFormat.Uint16x4 => WgVertexFormat.Uint16x4,
        VertexFormat.Sint32 => WgVertexFormat.Sint32,
        VertexFormat.Sint32x2 => WgVertexFormat.Sint32x2,
        VertexFormat.Sint32x3 => WgVertexFormat.Sint32x3,
        VertexFormat.Sint32x4 => WgVertexFormat.Sint32x4,
        VertexFormat.Uint32 => WgVertexFormat.Uint32,
        VertexFormat.Uint32x2 => WgVertexFormat.Uint32x2,
        VertexFormat.Uint32x3 => WgVertexFormat.Uint32x3,
        VertexFormat.Uint32x4 => WgVertexFormat.Uint32x4,
        _ => throw new NotSupportedException($"Vertex format '{f}' has no WebGPU mapping."),
    };

    public static Paradise.WebGPU.FrontFace ToWgpu(FrontFace f) => f switch
    {
        FrontFace.CounterClockwise => Paradise.WebGPU.FrontFace.CCW,
        FrontFace.Clockwise => Paradise.WebGPU.FrontFace.CW,
        _ => throw new NotSupportedException($"Front face '{f}' has no WebGPU mapping."),
    };

    public static Paradise.WebGPU.CullMode ToWgpu(CullMode c) => c switch
    {
        CullMode.None => Paradise.WebGPU.CullMode.None,
        CullMode.Front => Paradise.WebGPU.CullMode.Front,
        CullMode.Back => Paradise.WebGPU.CullMode.Back,
        _ => throw new NotSupportedException($"Cull mode '{c}' has no WebGPU mapping."),
    };

    public static WgPrimitiveTopology ToWgpu(PrimitiveTopology t) => t switch
    {
        PrimitiveTopology.PointList => WgPrimitiveTopology.PointList,
        PrimitiveTopology.LineList => WgPrimitiveTopology.LineList,
        PrimitiveTopology.LineStrip => WgPrimitiveTopology.LineStrip,
        PrimitiveTopology.TriangleList => WgPrimitiveTopology.TriangleList,
        PrimitiveTopology.TriangleStrip => WgPrimitiveTopology.TriangleStrip,
        _ => throw new NotSupportedException($"Topology '{t}' has no WebGPU mapping."),
    };

    public static WgIndexFormat ToWgpu(IndexFormat f) => f switch
    {
        IndexFormat.Uint16 => WgIndexFormat.Uint16,
        IndexFormat.Uint32 => WgIndexFormat.Uint32,
        _ => throw new NotSupportedException($"Index format '{f}' has no WebGPU mapping."),
    };

    public static WgVertexStepMode ToWgpu(VertexStepMode m) => m switch
    {
        VertexStepMode.Vertex => WgVertexStepMode.Vertex,
        VertexStepMode.Instance => WgVertexStepMode.Instance,
        _ => throw new NotSupportedException($"Step mode '{m}' has no WebGPU mapping."),
    };

    public static WgBufferUsage ToWgpu(BufferUsage u)
    {
        var w = WgBufferUsage.None;
        if ((u & BufferUsage.Vertex) != 0) w |= WgBufferUsage.Vertex;
        if ((u & BufferUsage.Index) != 0) w |= WgBufferUsage.Index;
        if ((u & BufferUsage.Uniform) != 0) w |= WgBufferUsage.Uniform;
        if ((u & BufferUsage.Storage) != 0) w |= WgBufferUsage.Storage;
        if ((u & BufferUsage.CopySrc) != 0) w |= WgBufferUsage.CopySrc;
        if ((u & BufferUsage.CopyDst) != 0) w |= WgBufferUsage.CopyDst;
        if ((u & BufferUsage.Indirect) != 0) w |= WgBufferUsage.Indirect;
        return w;
    }

    public static WgTextureFormat ToWgpu(TextureFormat f) => f switch
    {
        TextureFormat.Undefined => WgTextureFormat.Undefined,
        TextureFormat.R8Unorm => WgTextureFormat.R8Unorm,
        TextureFormat.Rgba8Unorm => WgTextureFormat.RGBA8Unorm,
        TextureFormat.Rgba8UnormSrgb => WgTextureFormat.RGBA8UnormSrgb,
        TextureFormat.Bgra8Unorm => WgTextureFormat.BGRA8Unorm,
        TextureFormat.Bgra8UnormSrgb => WgTextureFormat.BGRA8UnormSrgb,
        TextureFormat.Rgba32Float => WgTextureFormat.RGBA32Float,
        TextureFormat.Rgba16Float => WgTextureFormat.RGBA16Float,
        TextureFormat.R32Float => WgTextureFormat.R32Float,
        TextureFormat.Depth32Float => WgTextureFormat.Depth32Float,
        TextureFormat.Depth24PlusStencil8 => WgTextureFormat.Depth24PlusStencil8,
        TextureFormat.Bc1RgbaUnorm => WgTextureFormat.BC1RGBAUnorm,
        TextureFormat.Bc1RgbaUnormSrgb => WgTextureFormat.BC1RGBAUnormSrgb,
        TextureFormat.Bc3RgbaUnorm => WgTextureFormat.BC3RGBAUnorm,
        TextureFormat.Bc3RgbaUnormSrgb => WgTextureFormat.BC3RGBAUnormSrgb,
        TextureFormat.Bc4RUnorm => WgTextureFormat.BC4RUnorm,
        TextureFormat.Bc5RgUnorm => WgTextureFormat.BC5RGUnorm,
        TextureFormat.Bc7RgbaUnorm => WgTextureFormat.BC7RGBAUnorm,
        TextureFormat.Bc7RgbaUnormSrgb => WgTextureFormat.BC7RGBAUnormSrgb,
        TextureFormat.Etc2Rgba8Unorm => WgTextureFormat.ETC2RGBA8Unorm,
        TextureFormat.Etc2Rgba8UnormSrgb => WgTextureFormat.ETC2RGBA8UnormSrgb,
        TextureFormat.EacRg11Unorm => WgTextureFormat.EACRG11Unorm,
        TextureFormat.Astc4x4Unorm => WgTextureFormat.ASTC4x4Unorm,
        TextureFormat.Astc4x4UnormSrgb => WgTextureFormat.ASTC4x4UnormSrgb,
        _ => throw new NotSupportedException($"Texture format '{f}' has no WebGPU mapping."),
    };

    public static WgTextureUsage ToWgpu(TextureUsage u)
    {
        var w = WgTextureUsage.None;
        if ((u & TextureUsage.CopySrc) != 0) w |= WgTextureUsage.CopySrc;
        if ((u & TextureUsage.CopyDst) != 0) w |= WgTextureUsage.CopyDst;
        if ((u & TextureUsage.TextureBinding) != 0) w |= WgTextureUsage.TextureBinding;
        if ((u & TextureUsage.StorageBinding) != 0) w |= WgTextureUsage.StorageBinding;
        if ((u & TextureUsage.RenderAttachment) != 0) w |= WgTextureUsage.RenderAttachment;
        return w;
    }

    public static WgTextureDimension ToWgpu(TextureDimension d) => d switch
    {
        TextureDimension.D1 => WgTextureDimension._1D,
        TextureDimension.D2 => WgTextureDimension._2D,
        TextureDimension.D3 => WgTextureDimension._3D,
        _ => throw new NotSupportedException($"Texture dimension '{d}' has no WebGPU mapping."),
    };

    public static WgAddressMode ToWgpu(SamplerAddressMode m) => m switch
    {
        SamplerAddressMode.Repeat => WgAddressMode.Repeat,
        SamplerAddressMode.MirrorRepeat => WgAddressMode.MirrorRepeat,
        SamplerAddressMode.ClampToEdge => WgAddressMode.ClampToEdge,
        _ => throw new NotSupportedException($"Address mode '{m}' has no WebGPU mapping."),
    };

    public static WgFilterMode ToWgpu(SamplerFilterMode m) => m switch
    {
        SamplerFilterMode.Nearest => WgFilterMode.Nearest,
        SamplerFilterMode.Linear => WgFilterMode.Linear,
        _ => throw new NotSupportedException($"Filter mode '{m}' has no WebGPU mapping."),
    };

    public static WgMipmapFilterMode ToWgpuMipmap(SamplerFilterMode m) => m switch
    {
        SamplerFilterMode.Nearest => WgMipmapFilterMode.Nearest,
        SamplerFilterMode.Linear => WgMipmapFilterMode.Linear,
        _ => throw new NotSupportedException($"Mipmap filter mode '{m}' has no WebGPU mapping."),
    };

    public static WgCompareFunction ToWgpu(CompareFunction f) => f switch
    {
        CompareFunction.Never => WgCompareFunction.Never,
        CompareFunction.Less => WgCompareFunction.Less,
        CompareFunction.Equal => WgCompareFunction.Equal,
        CompareFunction.LessEqual => WgCompareFunction.LessEqual,
        CompareFunction.Greater => WgCompareFunction.Greater,
        CompareFunction.NotEqual => WgCompareFunction.NotEqual,
        CompareFunction.GreaterEqual => WgCompareFunction.GreaterEqual,
        CompareFunction.Always => WgCompareFunction.Always,
        _ => throw new NotSupportedException($"Compare function '{f}' has no WebGPU mapping."),
    };

    public static WgTextureViewDimension ToWgpu(TextureViewDimension d) => d switch
    {
        TextureViewDimension.D2 => WgTextureViewDimension._2D,
        TextureViewDimension.D2Array => WgTextureViewDimension._2DArray,
        TextureViewDimension.Cube => WgTextureViewDimension.Cube,
        TextureViewDimension.D3 => WgTextureViewDimension._3D,
        _ => throw new NotSupportedException($"Texture view dimension '{d}' has no WebGPU mapping."),
    };

    public static TextureFormat FromWgpu(WgTextureFormat f) => f switch
    {
        WgTextureFormat.Undefined => TextureFormat.Undefined,
        WgTextureFormat.R8Unorm => TextureFormat.R8Unorm,
        WgTextureFormat.RGBA8Unorm => TextureFormat.Rgba8Unorm,
        WgTextureFormat.RGBA8UnormSrgb => TextureFormat.Rgba8UnormSrgb,
        WgTextureFormat.BGRA8Unorm => TextureFormat.Bgra8Unorm,
        WgTextureFormat.BGRA8UnormSrgb => TextureFormat.Bgra8UnormSrgb,
        WgTextureFormat.Depth32Float => TextureFormat.Depth32Float,
        WgTextureFormat.Depth24PlusStencil8 => TextureFormat.Depth24PlusStencil8,
        // Reject unmapped formats here with a descriptive error; Undefined would defer failure to
        // GPU pipeline validation.
        _ => throw new NotSupportedException($"WebGPU texture format '{f}' has no Paradise.Rendering mapping."),
    };
}
