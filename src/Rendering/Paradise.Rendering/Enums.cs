using System;

namespace Paradise.Rendering;

/// <summary>How a buffer may be used by the GPU. Combine with bitwise OR.</summary>
[Flags]
public enum BufferUsage : uint
{
    None = 0,
    Vertex = 1 << 0,
    Index = 1 << 1,
    Uniform = 1 << 2,
    Storage = 1 << 3,
    CopySrc = 1 << 4,
    CopyDst = 1 << 5,
    Indirect = 1 << 6,
}

/// <summary>Pixel formats supported by textures and render attachments. Mirrors WebGPU's GPUTextureFormat subset used by the engine.</summary>
public enum TextureFormat : uint
{
    Undefined = 0,
    R8Unorm,
    Rgba8Unorm,
    Rgba8UnormSrgb,
    Bgra8Unorm,
    Bgra8UnormSrgb,
    // 32-bit float RGBA; use an unfilterable-float binding unless float filtering is granted.
    Rgba32Float,
    // 16-bit float RGBA — filterable in core WebGPU; used for CPU-baked lookup tables that need
    // more precision than 8-bit (the DFG environment-BRDF LUT).
    Rgba16Float,
    Depth32Float,
    Depth24PlusStencil8,
    // BC block-compressed formats: the KTX2 transcoder's desktop targets (BC7 color/ORM, BC5
    // normals) and BC1/3/4 passthrough. Require TextureCompressionFormats.Bc.
    Bc1RgbaUnorm,
    Bc1RgbaUnormSrgb,
    Bc3RgbaUnorm,
    Bc3RgbaUnormSrgb,
    Bc4RUnorm,
    Bc5RgUnorm,
    Bc7RgbaUnorm,
    Bc7RgbaUnormSrgb,
    // Single-channel full-precision float storage, including read-write bindings.
    // Appended after the BC formats to preserve their numeric values.
    R32Float,
    // Mobile block-compressed formats, the transcoder's targets on adapters without BC. ETC2/EAC
    // require TextureCompressionFormats.Etc2 and ASTC requires TextureCompressionFormats.Astc.
    Etc2Rgba8Unorm,
    Etc2Rgba8UnormSrgb,
    EacRg11Unorm,
    Astc4x4Unorm,
    Astc4x4UnormSrgb,
}

/// <summary>Block-compressed texture families a device was granted. Combine with bitwise OR.</summary>
/// <remarks>Each family is an optional device feature; check the granted flags rather than
/// inferring compression support from the platform or another family's availability.</remarks>
[Flags]
public enum TextureCompressionFormats : byte
{
    None = 0,
    Bc = 1 << 0,
    Etc2 = 1 << 1,
    Astc = 1 << 2,
}

/// <summary>Depth/stencil comparison function. Mirrors WebGPU's GPUCompareFunction.</summary>
public enum CompareFunction : byte
{
    Never = 0,
    Less,
    Equal,
    LessEqual,
    Greater,
    NotEqual,
    GreaterEqual,
    Always,
}

/// <summary>Which triangle faces a pipeline discards. Mirrors WebGPU's GPUCullMode.</summary>
/// <remarks>Which faces are front is the pipeline's <see cref="FrontFace"/>. None draws both sides;
/// shaders that shade back faces read <c>SV_IsFrontFace</c> to flip their normal.</remarks>
public enum CullMode : byte
{
    None = 0,
    Front,
    Back,
}

/// <summary>The screen-space winding of a front face. Mirrors WebGPU's GPUFrontFace.</summary>
/// <remarks>Counter-clockwise is glTF's convention and the default. A draw whose model matrix
/// mirrors (negative determinant) reverses its triangles' winding, so it draws with
/// <see cref="Clockwise"/> to keep culling and <c>SV_IsFrontFace</c> about its outside.</remarks>
public enum FrontFace : byte
{
    CounterClockwise = 0,
    Clockwise,
}

/// <summary>Color-target blend preset. The contract deliberately exposes presets, not raw blend
/// factors — <see cref="AlphaBlend"/> uses src-alpha / one-minus-src-alpha for color and
/// source-over alpha, which covers AlphaMode=Blend + transmission.</summary>
public enum BlendMode : byte
{
    Opaque = 0,
    AlphaBlend,
    // Additive (src·1 + dst·1) — HDR accumulation, e.g. bloom upsample-and-add.
    Additive,
}

/// <summary>How a texture may be used by the GPU. Combine with bitwise OR.</summary>
[Flags]
public enum TextureUsage : uint
{
    None = 0,
    CopySrc = 1 << 0,
    CopyDst = 1 << 1,
    TextureBinding = 1 << 2,
    StorageBinding = 1 << 3,
    RenderAttachment = 1 << 4,
}

/// <summary>How a texture is viewed when bound/attached (independent of its storage dimension).</summary>
public enum TextureViewDimension : byte
{
    D2 = 0,
    D2Array,
    Cube,
    /// <summary>A whole <see cref="TextureDimension.D3"/> texture, over its one array layer.</summary>
    D3,
}

/// <summary>Texture storage dimensionality.</summary>
public enum TextureDimension : byte
{
    D1 = 0,
    D2,
    D3,
}

/// <summary>How sampler reads beyond [0,1) are wrapped.</summary>
public enum SamplerAddressMode : byte
{
    Repeat = 0,
    MirrorRepeat,
    ClampToEdge,
}

/// <summary>Sampler filtering for magnification, minification, and mip selection.</summary>
public enum SamplerFilterMode : byte
{
    Nearest = 0,
    Linear,
}

/// <summary>Shader stages a binding or shader module is visible to. Combine with bitwise OR.</summary>
/// <remarks>Stages after <see cref="Compute"/> exist only on backends that report the matching
/// capability, such as <see cref="IRenderer.SupportsMeshShaders"/>.</remarks>
[Flags]
public enum ShaderStage : uint
{
    None = 0,
    Vertex = 1 << 0,
    Fragment = 1 << 1,
    Compute = 1 << 2,
    /// <summary>A mesh shader, which replaces vertex input and the vertex stage.</summary>
    Mesh = 1 << 3,
    /// <summary>A task (amplification) shader, which launches mesh shader workgroups.</summary>
    Task = 1 << 4,
    /// <summary>A ray-tracing pipeline's ray generation shader.</summary>
    RayGeneration = 1 << 5,
    /// <summary>A ray-tracing pipeline's miss shader.</summary>
    Miss = 1 << 6,
    /// <summary>A ray-tracing pipeline's closest-hit shader.</summary>
    ClosestHit = 1 << 7,
    /// <summary>A ray-tracing pipeline's any-hit shader.</summary>
    AnyHit = 1 << 8,
}

/// <summary>Primitive assembly mode for a render pipeline.</summary>
public enum PrimitiveTopology : byte
{
    PointList = 0,
    LineList,
    LineStrip,
    TriangleList,
    TriangleStrip,
}

/// <summary>Index buffer element width.</summary>
public enum IndexFormat : byte
{
    Uint16 = 0,
    Uint32,
}

/// <summary>What to do with the existing attachment contents at the start of a render pass.</summary>
public enum LoadOp : byte
{
    Load = 0,
    Clear,
}

/// <summary>What to do with the rendered attachment contents at the end of a render pass.</summary>
public enum StoreOp : byte
{
    Store = 0,
    Discard,
}

/// <summary>Vertex attribute element layout. Mirrors WebGPU's GPUVertexFormat.</summary>
public enum VertexFormat : uint
{
    Undefined = 0,
    Float32,
    Float32x2,
    Float32x3,
    Float32x4,
    Uint8x4,
    Unorm8x4,
    Sint16x2,
    Snorm16x2,
    Uint16x2,
    Uint16x4,
    Sint32,
    Sint32x2,
    Sint32x3,
    Sint32x4,
    Uint32,
    Uint32x2,
    Uint32x3,
    Uint32x4,
}

/// <summary>How a vertex buffer is stepped through during a draw — per vertex or per instance.</summary>
public enum VertexStepMode : byte
{
    Vertex = 0,
    Instance,
}

/// <summary>Type of resource referenced by a bind group layout entry.</summary>
public enum BindingResourceType : byte
{
    UniformBuffer = 0,
    StorageBuffer,
    ReadonlyStorageBuffer,
    Sampler,
    ComparisonSampler,
    SampledTexture,
    // A sampled texture whose float format is not filterable (e.g. Rgba32Float) — read via
    // textureLoad. Backend maps it to SampleType=UnfilterableFloat.
    UnfilterableFloatTexture,
    // A depth texture sampled as a WGSL texture_depth_2d — required for shadow maps read through a
    // ComparisonSampler (textureSampleCompareLevel). Backend maps it to SampleType=Depth.
    DepthTexture,
    // A depth texture ARRAY (texture_depth_2d_array) — the per-light shadow-map array. SampleType
    // Depth, ViewDimension D2Array.
    DepthTextureArray,
    MultisampledTexture,
    StorageTexture,
    SampledTextureArray,
    // A filterable float texture_3d, such as a froxel volume sampled trilinearly.
    SampledTexture3D,
    // A texture_storage_3d; format and access as for StorageTexture.
    StorageTexture3D,
    // A ray-tracing acceleration structure (Slang RaytracingAccelerationStructure); only on a backend
    // whose IRenderer.SupportsRayQuery or SupportsRayTracingPipeline is true.
    AccelerationStructure,
}

/// <summary>Access mode of a <see cref="BindingResourceType.StorageTexture"/> binding.</summary>
/// <remarks>The chosen access must be supported by the texture format and match the shader declaration.</remarks>
public enum StorageTextureAccess : byte
{
    WriteOnly = 0,
    ReadOnly,
    ReadWrite,
}
