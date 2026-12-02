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

    /// <summary>True when an indirect draw honours a non-zero first instance.</summary>
    /// <remarks>WebGPU's optional <c>indirect-first-instance</c> feature: without it such a draw is a
    /// no-op, so GPU-written arguments must keep first instance zero. Backends that cannot grant it
    /// keep the default.</remarks>
    bool SupportsIndirectFirstInstance => false;

    /// <summary>True when the backend executes <see cref="RenderCommandKind.MultiDrawIndexedIndirect"/>.</summary>
    /// <remarks>Dawn's <c>multi-draw-indirect</c> feature, offered only behind its unsafe-API switch and
    /// absent on Metal; a backend without it keeps the default and never receives the command.</remarks>
    bool SupportsMultiDrawIndirect => false;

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
        ReadOnlyMemory<TextureFormat> additionalColorFormats = default);

    /// <summary>Build a depth-only pipeline, with no color target, such as a shadow caster's.</summary>
    /// <param name="vertexLayouts">Overrides the program's reflected vertex layout, so a caster whose
    /// shader declares only position can read it from the full interleaved mesh buffer.</param>
    /// <param name="fragmentEntryPoint">A fragment stage that only discards, for alpha-tested casters;
    /// null builds the pipeline without one.</param>
    /// <param name="frontFace">The winding of a front face; clockwise for a mirrored draw.</param>
    PipelineHandle CreateDepthOnlyPipeline(
        in ShaderProgramDesc program,
        TextureFormat depthStencilFormat,
        ReadOnlyMemory<VertexBufferLayoutDesc> vertexLayouts,
        CompareFunction depthCompare = CompareFunction.Less,
        string? vertexEntryPoint = null,
        CullMode cullMode = CullMode.None,
        string? fragmentEntryPoint = null,
        FrontFace frontFace = FrontFace.CounterClockwise);

    /// <summary>Destroy a pipeline.</summary>
    void DestroyPipeline(PipelineHandle handle);

    /// <summary>Build a COMPUTE pipeline from a Slang-reflected program. Module selection: the
    /// first <see cref="ShaderStage.Compute"/> module, or the one whose entry point matches
    /// <paramref name="entryPoint"/>. The layout comes from <c>program.Layout</c> when it carries
    /// groups (the reflected path), otherwise the backend's implicit layout — exactly like the
    /// render path. Bind and dispatch inside a
    /// <see cref="RenderCommandEncoder.BeginComputePass"/> block.</summary>
    ComputePipelineHandle CreateComputePipeline(in ShaderProgramDesc program, string? entryPoint = null);

    /// <summary>Destroy a compute pipeline.</summary>
    void DestroyComputePipeline(ComputePipelineHandle handle);

    /// <summary>Submit a recorded stream, acquiring and presenting the color target.</summary>
    /// <remarks>One presenting call per frame. Any number of SubmitOffscreen calls may precede
    /// it, and queue order guarantees their results are visible to it.</remarks>
    void Submit(in RenderCommandStream stream);

    /// <summary>Submits as <see cref="Submit"/> does, and says whether the frame went out.</summary>
    /// <remarks>False when the color target could not be acquired (a lost or outdated surface), so
    /// none of the stream ran. A caller that keeps state across frames commits it only on true:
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
