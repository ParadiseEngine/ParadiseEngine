using System;

namespace Paradise.Rendering;

/// <summary>Defines backend-independent GPU resource lifetime and command-stream
/// submission.</summary>
/// <remarks>Destroy calls invalidate handles synchronously without waiting for the GPU; native
/// storage remains available to already-submitted work until it completes. Submit or discard
/// recorded streams before destroying resources they reference. Native overlays, backend
/// device/readback helpers and raw shader-module construction remain backend-specific; reflected
/// programs provide the shared pipeline API.</remarks>
public interface IRenderer : ITextureFactory, IBindGroupFactory
{
    /// <summary>The backend's color-target format — the swapchain format when presenting to a
    /// surface, or the offscreen target's format when headless. Pipelines drawing to that target
    /// must match it; other offscreen attachments may use different formats.</summary>
    TextureFormat ColorFormat { get; }

    /// <summary>Block-compressed texture families the device granted. Creating a texture whose
    /// <see cref="TextureFormats.RequiredCompression"/> is outside this set throws; callers
    /// without a usable family upload RGBA32-transcoded data.</summary>
    TextureCompressionFormats SupportedTextureCompression { get; }

    /// <summary>Required alignment for dynamic uniform-buffer offsets in bytes. Uniform
    /// rings must round their per-draw stride up to this.</summary>
    uint UniformBufferOffsetAlignment { get; }

    /// <summary>The adapter the backend runs on; null for a backend that cannot say, such as a recording one.</summary>
    /// <remarks>Read once when the device is created. <see cref="GpuAdapterInfo.IsSoftware"/> tells a software
    /// rasterizer (WARP, lavapipe) from a GPU.</remarks>
    GpuAdapterInfo? Adapter => null;

    /// <summary>The most sampled textures a pipeline layout may show one shader stage, counted over all its bind groups.</summary>
    /// <remarks>WebGPU's <c>maxSampledTexturesPerShaderStage</c>, whose default of 16 every device grants and a backend
    /// that says nothing keeps. A layout past it fails validation, so a program that needs more is drawn only where
    /// this allows.</remarks>
    uint MaxSampledTexturesPerShaderStage => DefaultMaxSampledTexturesPerShaderStage;

    /// <summary>The <see cref="MaxSampledTexturesPerShaderStage"/> every WebGPU device grants.</summary>
    const uint DefaultMaxSampledTexturesPerShaderStage = 16;

    /// <summary>True when an indirect draw honours a non-zero first instance.</summary>
    /// <remarks>WebGPU's optional <c>indirect-first-instance</c> feature: without it such a draw is a
    /// no-op, so GPU-written arguments must keep first instance zero. Backends that cannot grant it
    /// keep the default.</remarks>
    bool SupportsIndirectFirstInstance => false;

    /// <summary>True when the backend executes <see cref="RenderCommandKind.MultiDrawIndexedIndirect"/>.</summary>
    /// <remarks>Dawn's <c>multi-draw-indirect</c> feature, offered only behind its unsafe-API switch, which the backend sets by default, and
    /// absent on Metal; a backend without it keeps the default and never receives the command.</remarks>
    bool SupportsMultiDrawIndirect => false;

    /// <summary>True when the backend turns consecutive <see cref="RenderCommandKind.DrawIndexedIndirect"/> commands whose
    /// records lie end to end into one native call, as long as no other command comes between them.</summary>
    /// <remarks>Dawn on Direct3D 12, without any optional feature. Worth sharing vertex and index buffers for: a draw
    /// that binds its own is a native call of its own.</remarks>
    bool MergesIndirectDraws => false;

    /// <summary>The most native indirect draw calls one pass should hold: past it the backend loses the device, or takes
    /// longer than a frame may. A multi-draw counts once, as do the draws <see cref="MergesIndirectDraws"/> joins.</summary>
    /// <remarks>Dawn has such a limit; a backend that says nothing has none.</remarks>
    int MaxIndirectCallsPerPass => int.MaxValue;

    /// <summary>True when the backend executes <see cref="RenderCommandKind.MultiDrawIndexedIndirectCount"/>, whose
    /// draw count a GPU pass writes.</summary>
    /// <remarks>Vulkan's <c>drawIndirectCount</c>; WebGPU has no equivalent.</remarks>
    bool SupportsMultiDrawIndirectCount => false;

    /// <summary>True when bind group layouts may hold unbounded, partially bound resource arrays
    /// (<see cref="BindGroupLayoutEntryDesc.Count"/> zero) that shaders index dynamically: bindless tables.</summary>
    /// <remarks>Vulkan's descriptor indexing. WebGPU allows neither.</remarks>
    bool SupportsBindless => false;

    /// <summary>The most elements a bindless table holds where <see cref="SupportsBindless"/>; zero elsewhere.</summary>
    uint BindlessCapacity => 0;

    /// <summary>True when compute passes begun with <see cref="RenderCommandEncoder.BeginComputePass(bool)"/> run on
    /// a separate compute queue, overlapping the graphics work that does not touch their resources.</summary>
    /// <remarks>Without it such passes run in stream order, which is always correct.</remarks>
    bool SupportsAsyncCompute => false;

    /// <summary>True when compute and fragment shaders can trace rays against acceleration structures inline
    /// (<c>RayQuery</c>), and <see cref="CreateBottomLevelAccelerationStructure"/> and its siblings work.</summary>
    bool SupportsRayQuery => false;

    /// <summary>True when <see cref="CreateRayTracingPipeline"/> and <see cref="RenderCommandKind.TraceRays"/> work.</summary>
    bool SupportsRayTracingPipeline => false;

    /// <summary>True when <see cref="CreateMeshPipeline"/> and <see cref="RenderCommandKind.DrawMeshTasks"/> work.</summary>
    bool SupportsMeshShaders => false;

    /// <summary>True when a pipeline and the attachments it draws into may have four samples per pixel, which
    /// <see cref="ColorAttachmentDesc.ResolveView"/> averages into a single-sampled texture.</summary>
    /// <remarks>WebGPU guarantees one and four samples for every format a pass can render to, and no other count.</remarks>
    bool SupportsMultisampling => false;

    /// <summary>True when compute shaders may use subgroup (wave) operations: ballot, broadcast, arithmetic and
    /// shuffle within <see cref="SubgroupSize"/> invocations.</summary>
    bool SupportsSubgroupOperations => false;

    /// <summary>Invocations per subgroup when <see cref="SupportsSubgroupOperations"/>, otherwise zero.</summary>
    uint SubgroupSize => 0;

    /// <summary>True when shaders may perform 64-bit integer atomics on storage buffers.</summary>
    bool SupportsShaderInt64Atomics => false;

    /// <summary>Every pipeline this backend built, with its time and what its pipeline cache gave; null for a
    /// backend that does not report them.</summary>
    /// <remarks>Read on the render thread. It reports; it never changes when or how a pipeline is built.</remarks>
    PipelineCreationLog? PipelineCreations => null;

    /// <summary>Resize the presentation target (surface or offscreen texture) to
    /// <paramref name="width"/> x <paramref name="height"/>. Zero-sized requests are clamped
    /// to 1.</summary>
    void Resize(uint width, uint height);

    /// <summary>Create a buffer without an initial data upload.</summary>
    BufferHandle CreateBuffer(in BufferDesc desc);

    /// <summary>Create a buffer and immediately upload <paramref name="data"/> to it. The buffer
    /// is created with <see cref="BufferUsage.CopyDst"/> implicitly added so the upload can
    /// succeed, and grown to fit <paramref name="data"/> if the descriptor asks for less.</summary>
    BufferHandle CreateBufferWithData<T>(in BufferDesc desc, ReadOnlySpan<T> data) where T : unmanaged;

    /// <summary>Write <paramref name="data"/> into an existing buffer at <paramref name="offset"/>
    /// — the per-frame uniform upload path (frame/draw UBO rings).</summary>
    void UpdateBuffer<T>(BufferHandle handle, ulong offset, ReadOnlySpan<T> data) where T : unmanaged;

    /// <summary>Invalidate a buffer handle and release its storage after already-submitted work completes.</summary>
    /// <remarks>Returns without waiting for GPU completion or a presenting frame.</remarks>
    void DestroyBuffer(BufferHandle handle);

    /// <summary>Create a sampler.</summary>
    SamplerHandle CreateSampler(in SamplerDesc desc);

    /// <summary>Destroy a sampler.</summary>
    void DestroySampler(SamplerHandle handle);

    /// <summary>Creates a pipeline from reflected vertex layout, target format and primitive
    /// topology.</summary>
    /// <param name="fragmentEntryPoint">Selects among multiple <c>[shader("fragment")]</c> entry
    /// points (e.g. linear vs sRGB-encoding); null takes the first.</param>
    /// <param name="vertexEntryPoint">The vertex-side twin, for programs authoring more than one
    /// vertex entry (rigid vs skinned). Selecting the module also selects its reflected vertex
    /// layout: the two must move together, or one entry point's stride is fed to another's
    /// attributes and the draw produces nothing without erroring.</param>
    /// <param name="cullMode">Faces to discard.</param>
    /// <param name="frontFace">The winding of a front face; clockwise for a mirrored draw.</param>
    /// <param name="additionalColorFormats">The formats of color attachments 1 and up, which the
    /// fragment stage writes as <c>SV_Target1</c> onward, for a pass with as many attachments; every
    /// target takes <paramref name="blend"/>. At most
    /// <see cref="RenderPassDesc.MaxColorAttachments"/> targets in all.</param>
    /// <param name="sampleCount">Samples per pixel of every attachment of the passes it draws in, the depth
    /// attachment included: 1, or 4 where <see cref="SupportsMultisampling"/>. A fragment stage chooses which of
    /// them a fragment covers with <c>SV_Coverage</c>.</param>
    PipelineHandle CreatePipeline(
        in ShaderProgramDesc program,
        TextureFormat colorFormat,
        PrimitiveTopology topology = PrimitiveTopology.TriangleList,
        IndexFormat stripIndexFormat = IndexFormat.Uint16,
        TextureFormat? depthStencilFormat = null,
        BlendMode blend = BlendMode.Opaque,
        bool depthWriteEnabled = true,
        CompareFunction depthCompare = CompareFunction.Less,
        string? fragmentEntryPoint = null,
        string? vertexEntryPoint = null,
        CullMode cullMode = CullMode.None,
        FrontFace frontFace = FrontFace.CounterClockwise,
        ReadOnlyMemory<TextureFormat> additionalColorFormats = default,
        uint sampleCount = 1);

    /// <summary>Build a depth-only pipeline, with no color target, such as a shadow caster's.</summary>
    /// <param name="vertexLayouts">Overrides the program's reflected vertex layout, so a caster whose
    /// shader declares only position can read it from the full interleaved mesh buffer.</param>
    /// <param name="fragmentEntryPoint">A fragment stage that only discards, for alpha-tested casters;
    /// null builds the pipeline without one.</param>
    /// <param name="frontFace">The winding of a front face; clockwise for a mirrored draw.</param>
    /// <param name="sampleCount">Samples per pixel of the depth attachment it draws into: 1, or 4 where
    /// <see cref="SupportsMultisampling"/>, as for a depth prepass of a multisampled pass.</param>
    PipelineHandle CreateDepthOnlyPipeline(
        in ShaderProgramDesc program,
        TextureFormat depthStencilFormat,
        ReadOnlyMemory<VertexBufferLayoutDesc> vertexLayouts,
        CompareFunction depthCompare = CompareFunction.Less,
        string? vertexEntryPoint = null,
        CullMode cullMode = CullMode.None,
        string? fragmentEntryPoint = null,
        FrontFace frontFace = FrontFace.CounterClockwise,
        uint sampleCount = 1);

    /// <summary>Destroy a pipeline.</summary>
    void DestroyPipeline(PipelineHandle handle);

    /// <summary>Build a COMPUTE pipeline from a Slang-reflected program. Module selection: the
    /// first <see cref="ShaderStage.Compute"/> module, or the one whose entry point matches
    /// <paramref name="entryPoint"/>. The layout comes from <c>program.Layout</c> when it carries
    /// groups (the reflected path), otherwise the backend's implicit layout — exactly like the
    /// render path. Bind and dispatch inside a
    /// <see cref="RenderCommandEncoder.BeginComputePass()"/> block.</summary>
    ComputePipelineHandle CreateComputePipeline(in ShaderProgramDesc program, string? entryPoint = null);

    /// <summary>Destroy a compute pipeline.</summary>
    void DestroyComputePipeline(ComputePipelineHandle handle);

    /// <summary>Build a mesh-shading pipeline: an optional task stage, a mesh stage and a fragment stage.</summary>
    /// <remarks>Requires <see cref="SupportsMeshShaders"/>. Entry points select among modules as in
    /// <see cref="CreatePipeline(in ShaderProgramDesc, TextureFormat, PrimitiveTopology, IndexFormat, TextureFormat?, BlendMode, bool, CompareFunction, string?, string?, CullMode, FrontFace, ReadOnlyMemory{TextureFormat}, uint)"/>;
    /// a null <paramref name="taskEntryPoint"/> builds no task stage.</remarks>
    PipelineHandle CreateMeshPipeline(
        in ShaderProgramDesc program,
        TextureFormat colorFormat,
        TextureFormat? depthStencilFormat = null,
        BlendMode blend = BlendMode.Opaque,
        bool depthWriteEnabled = true,
        CompareFunction depthCompare = CompareFunction.Less,
        string? meshEntryPoint = null,
        string? fragmentEntryPoint = null,
        string? taskEntryPoint = null,
        CullMode cullMode = CullMode.None,
        FrontFace frontFace = FrontFace.CounterClockwise) =>
        throw new NotSupportedException($"{GetType().Name} has no mesh shaders; check SupportsMeshShaders.");

    /// <summary>Build a ray-tracing pipeline from a program's ray generation, miss and closest-hit entry points.</summary>
    /// <remarks>Requires <see cref="SupportsRayTracingPipeline"/>. The shader binding table has the program's one ray
    /// generation shader, its miss shaders in entry-point order and one triangle hit group per closest-hit shader,
    /// paired with the any-hit shader of the same position when there is one.</remarks>
    RayTracingPipelineHandle CreateRayTracingPipeline(in ShaderProgramDesc program, uint maxRecursionDepth = 1) =>
        throw new NotSupportedException($"{GetType().Name} has no ray-tracing pipelines; check SupportsRayTracingPipeline.");

    /// <summary>Destroy a ray-tracing pipeline.</summary>
    void DestroyRayTracingPipeline(RayTracingPipelineHandle handle) =>
        throw new NotSupportedException($"{GetType().Name} has no ray-tracing pipelines.");

    /// <summary>Build a bottom-level acceleration structure over one triangle mesh before the next submission.</summary>
    /// <remarks>Requires <see cref="SupportsRayQuery"/> or <see cref="SupportsRayTracingPipeline"/>. The vertex
    /// and index buffers are read when the build runs and may be destroyed after the next submission.</remarks>
    AccelerationStructureHandle CreateBottomLevelAccelerationStructure(in BottomLevelAccelerationStructureDesc desc) =>
        throw new NotSupportedException($"{GetType().Name} has no acceleration structures; check SupportsRayQuery.");

    /// <summary>Create a top-level acceleration structure for up to <paramref name="maxInstances"/> instances.</summary>
    /// <remarks>It is empty until <see cref="BuildTopLevelAccelerationStructure"/>.</remarks>
    AccelerationStructureHandle CreateTopLevelAccelerationStructure(string? name, uint maxInstances) =>
        throw new NotSupportedException($"{GetType().Name} has no acceleration structures; check SupportsRayQuery.");

    /// <summary>Rebuild a top-level acceleration structure from <paramref name="instances"/> before the next submission.</summary>
    /// <remarks>Submitted work keeps tracing the previous contents; the build runs ahead of the next stream.</remarks>
    void BuildTopLevelAccelerationStructure(AccelerationStructureHandle topLevel, ReadOnlySpan<AccelerationStructureInstanceDesc> instances) =>
        throw new NotSupportedException($"{GetType().Name} has no acceleration structures; check SupportsRayQuery.");

    /// <summary>Invalidate an acceleration structure handle and release its storage after submitted work completes.</summary>
    void DestroyAccelerationStructure(AccelerationStructureHandle handle) =>
        throw new NotSupportedException($"{GetType().Name} has no acceleration structures.");

    /// <summary>Submit a recorded stream, acquiring and presenting the color target.</summary>
    /// <remarks>One presenting call per frame. Any number of SubmitOffscreen calls may precede
    /// it, and queue order guarantees their results are visible to it.</remarks>
    void Submit(in RenderCommandStream stream);

    /// <summary>Submits as <see cref="Submit"/> does, and says whether the frame went out.</summary>
    /// <remarks>False when the color target could not be acquired (a lost or outdated surface), or in a
    /// browser while a pipeline the stream binds is still being built, so none of the stream ran. A caller that keeps state across frames commits it only on true:
    /// history a dropped frame would have written was never written. The default submits and
    /// answers true, for backends whose presentation cannot be skipped.</remarks>
    bool TrySubmit(in RenderCommandStream stream)
    {
        Submit(in stream);
        return true;
    }

    /// <summary>Submit a stream that touches no backbuffer.</summary>
    /// <remarks>Every color attachment must carry a valid ColorView; depth-only and compute
    /// passes are supported. Does not acquire or present the swapchain. Resource retirement
    /// does not require a later presenting Submit.</remarks>
    void SubmitOffscreen(in RenderCommandStream stream);
}
