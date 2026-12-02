using System.Runtime.InteropServices;

namespace Paradise.Rendering;

// Handles marked [StructLayout(Size = 16)] reserve space for backend-specific
// packing (type tag, slot generation widening, etc.) without an ABI break later. Identity is the
// (Index, Generation) pair only — the trailing 8 bytes are intentional padding and excluded from
// equality/hashing by record-struct synthesis (it only considers declared positional members).

/// <summary>Opaque handle to a backend GPU buffer. Default value is invalid.</summary>
[StructLayout(LayoutKind.Sequential, Size = 16)]
public readonly record struct BufferHandle(uint Index, uint Generation)
{
    public bool IsValid => Generation != 0;
    public static readonly BufferHandle Invalid = default;
}

/// <summary>Opaque handle to a backend GPU texture. Default value is invalid.</summary>
[StructLayout(LayoutKind.Sequential, Size = 16)]
public readonly record struct TextureHandle(uint Index, uint Generation)
{
    public bool IsValid => Generation != 0;
    public static readonly TextureHandle Invalid = default;
}

/// <summary>A view into a <see cref="TextureHandle"/> — a specific dimension and array-layer range
/// (e.g. one layer of a shadow array as a 2D render target, or the whole array as a 2D-array
/// sampled texture).</summary>
public readonly record struct TextureViewHandle(uint Index, uint Generation)
{
    public bool IsValid => Generation != 0;
    public static readonly TextureViewHandle Invalid = default;
}

/// <summary>Opaque handle to a backend GPU sampler. Default value is invalid.</summary>
[StructLayout(LayoutKind.Sequential, Size = 16)]
public readonly record struct SamplerHandle(uint Index, uint Generation)
{
    public bool IsValid => Generation != 0;
    public static readonly SamplerHandle Invalid = default;
}

/// <summary>Opaque handle to a backend GPU bind group. Default value is invalid.</summary>
[StructLayout(LayoutKind.Sequential, Size = 16)]
public readonly record struct BindGroupHandle(uint Index, uint Generation)
{
    public bool IsValid => Generation != 0;
    public static readonly BindGroupHandle Invalid = default;
}

/// <summary>Opaque handle to a backend GPU pipeline state object. Default value is invalid.</summary>
[StructLayout(LayoutKind.Sequential, Size = 16)]
public readonly record struct PipelineHandle(uint Index, uint Generation)
{
    public bool IsValid => Generation != 0;
    public static readonly PipelineHandle Invalid = default;
}

/// <summary>Opaque handle to a backend GPU COMPUTE pipeline. A distinct type from
/// <see cref="PipelineHandle"/> on purpose: compute pipelines live in their own backend slot
/// space, and the split makes "draw with a compute pipeline" unrepresentable rather than a
/// runtime error. Default value is invalid.</summary>
[StructLayout(LayoutKind.Sequential, Size = 16)]
public readonly record struct ComputePipelineHandle(uint Index, uint Generation)
{
    public bool IsValid => Generation != 0;
    public static readonly ComputePipelineHandle Invalid = default;
}

/// <summary>Opaque handle to a backend GPU shader module. Default value is invalid.</summary>
[StructLayout(LayoutKind.Sequential, Size = 16)]
public readonly record struct ShaderHandle(uint Index, uint Generation)
{
    public bool IsValid => Generation != 0;
    public static readonly ShaderHandle Invalid = default;
}

/// <summary>Opaque handle to a ray-tracing acceleration structure, bottom or top level. Default value is invalid.</summary>
/// <remarks>Only a backend whose <see cref="IRenderer.SupportsRayQuery"/> or
/// <see cref="IRenderer.SupportsRayTracingPipeline"/> is true creates them.</remarks>
[StructLayout(LayoutKind.Sequential, Size = 16)]
public readonly record struct AccelerationStructureHandle(uint Index, uint Generation)
{
    public bool IsValid => Generation != 0;
    public static readonly AccelerationStructureHandle Invalid = default;
}

/// <summary>Opaque handle to a ray-tracing pipeline and its shader binding table. Default value is invalid.</summary>
[StructLayout(LayoutKind.Sequential, Size = 16)]
public readonly record struct RayTracingPipelineHandle(uint Index, uint Generation)
{
    public bool IsValid => Generation != 0;
    public static readonly RayTracingPipelineHandle Invalid = default;
}

/// <summary>Opaque handle to a backend GPU texture view used as a render attachment. Default value is invalid.</summary>
[StructLayout(LayoutKind.Sequential, Size = 16)]
public readonly record struct RenderViewHandle(uint Index, uint Generation)
{
    public bool IsValid => Generation != 0;
    public static readonly RenderViewHandle Invalid = default;
}
