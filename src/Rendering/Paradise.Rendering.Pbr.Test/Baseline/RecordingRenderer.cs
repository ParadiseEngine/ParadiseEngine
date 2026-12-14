using System;
using System.Collections.Generic;
using Paradise.Rendering;

namespace Paradise.Rendering.Pbr.Test.Baseline;

/// <summary>Forwards rendering calls and records submitted command streams.</summary>
/// <remarks>The decorator makes pass wiring and load operations testable independently of pixel
/// output or backend.</remarks>
internal sealed class RecordingRenderer : IRenderer
{
    private readonly IRenderer _inner;
    private readonly List<CapturedFrame> _frames = [];

    public RecordingRenderer(IRenderer inner) => _inner = inner;

    /// <summary>Copies a submitted stream's commands and pass descriptors for later assertions.</summary>
    /// <remarks>The source arrays may be reused on the next frame; native callback objects are not captured here.</remarks>
    internal readonly record struct CapturedFrame(
        RenderCommand[] Commands,
        RenderPassDesc[] Passes,
        bool Presenting);

    internal IReadOnlyList<CapturedFrame> Frames => _frames;
    internal List<(BufferHandle Buffer, Type ElementType, byte[] Data)> BufferUpdates { get; } = [];
    internal bool RecordBufferUpdates { get; set; }
    internal Dictionary<BindGroupHandle, BindGroupDesc> BindGroups { get; } = [];
    internal bool RecordBindGroups { get; set; }

    /// <summary>Reports the backend without <c>IndirectFirstInstance</c>, to exercise the fallback on a device that has it.</summary>
    internal bool HideIndirectFirstInstance { get; init; }

    /// <summary>The last presenting submit — the frame a pixel readback corresponds to.</summary>
    internal CapturedFrame LastPresentedFrame
    {
        get
        {
            for (var i = _frames.Count - 1; i >= 0; i--)
                if (_frames[i].Presenting)
                    return _frames[i];
            throw new InvalidOperationException("No presenting frame was submitted.");
        }
    }

    internal void Clear() => _frames.Clear();

    private void Capture(in RenderCommandStream stream, bool presenting) =>
        _frames.Add(new CapturedFrame(stream.Commands.ToArray(), stream.Passes.ToArray(), presenting));

    public void Submit(in RenderCommandStream stream)
    {
        Capture(in stream, presenting: true);
        _inner.Submit(in stream);
    }

    /// <summary>How many coming presenting submissions to drop unrun, as a lost or outdated surface does.</summary>
    internal int SubmissionsToDrop { get; set; }

    public bool TrySubmit(in RenderCommandStream stream)
    {
        if (SubmissionsToDrop > 0)
        {
            SubmissionsToDrop--;
            return false;
        }
        Submit(in stream);
        return true;
    }

    public void SubmitOffscreen(in RenderCommandStream stream)
    {
        Capture(in stream, presenting: false);
        _inner.SubmitOffscreen(in stream);
    }

    // ---- pure delegation below ----------------------------------------------------------------

    public TextureFormat ColorFormat => _inner.ColorFormat;
    public TextureCompressionFormats SupportedTextureCompression => _inner.SupportedTextureCompression;
    public uint UniformBufferOffsetAlignment => _inner.UniformBufferOffsetAlignment;
    public bool SupportsIndirectFirstInstance => !HideIndirectFirstInstance && _inner.SupportsIndirectFirstInstance;
    public bool SupportsMultiDrawIndirect => _inner.SupportsMultiDrawIndirect;

    public void Resize(uint width, uint height) => _inner.Resize(width, height);

    public BufferHandle CreateBuffer(in BufferDesc desc) => _inner.CreateBuffer(in desc);

    public BufferHandle CreateBufferWithData<T>(in BufferDesc desc, ReadOnlySpan<T> data) where T : unmanaged =>
        _inner.CreateBufferWithData(in desc, data);

    public void UpdateBuffer<T>(BufferHandle handle, ulong offset, ReadOnlySpan<T> data) where T : unmanaged
    {
        if (RecordBufferUpdates)
            BufferUpdates.Add((handle, typeof(T), System.Runtime.InteropServices.MemoryMarshal.AsBytes(data).ToArray()));
        _inner.UpdateBuffer(handle, offset, data);
    }

    public void DestroyBuffer(BufferHandle handle) => _inner.DestroyBuffer(handle);

    public TextureHandle CreateTexture(in TextureDesc desc) => _inner.CreateTexture(in desc);

    public void WriteTexture(TextureHandle handle, uint mipLevel, ReadOnlySpan<byte> data, uint bytesPerRow, uint rowsPerImage, uint width, uint height, uint depthOrArrayLayers = 1) =>
        _inner.WriteTexture(handle, mipLevel, data, bytesPerRow, rowsPerImage, width, height, depthOrArrayLayers);

    public void DestroyTexture(TextureHandle handle) => _inner.DestroyTexture(handle);

    public TextureViewHandle CreateTextureView(in TextureViewDesc desc) => _inner.CreateTextureView(in desc);

    public void DestroyTextureView(TextureViewHandle handle) => _inner.DestroyTextureView(handle);

    public SamplerHandle CreateSampler(in SamplerDesc desc) => _inner.CreateSampler(in desc);

    public void DestroySampler(SamplerHandle handle) => _inner.DestroySampler(handle);

    public BindGroupHandle CreateBindGroup(in BindGroupDesc desc)
    {
        var handle = _inner.CreateBindGroup(in desc);
        if (RecordBindGroups) BindGroups[handle] = desc with { Entries = desc.Entries.ToArray() };
        return handle;
    }

    public void DestroyBindGroup(BindGroupHandle handle) => _inner.DestroyBindGroup(handle);

    public PipelineHandle CreatePipeline(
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
        ReadOnlyMemory<TextureFormat> additionalColorFormats = default)
    {
        var handle = _inner.CreatePipeline(in program, colorFormat, topology, stripIndexFormat, depthStencilFormat,
            blend, depthWriteEnabled, depthCompare, fragmentEntryPoint, vertexEntryPoint, cullMode, frontFace, additionalColorFormats);
        Programs[handle] = program;
        return handle;
    }

    /// <summary>The program each pipeline was built from, so assertions can tell passes apart.</summary>
    internal Dictionary<PipelineHandle, ShaderProgramDesc> Programs { get; } = [];

    public PipelineHandle CreateDepthOnlyPipeline(
        in ShaderProgramDesc program,
        TextureFormat depthStencilFormat,
        ReadOnlyMemory<VertexBufferLayoutDesc> vertexLayouts,
        CompareFunction depthCompare = CompareFunction.Less,
        string? vertexEntryPoint = null,
        CullMode cullMode = CullMode.None,
        string? fragmentEntryPoint = null,
        FrontFace frontFace = FrontFace.CounterClockwise)
    {
        var handle = _inner.CreateDepthOnlyPipeline(in program, depthStencilFormat, vertexLayouts, depthCompare, vertexEntryPoint, cullMode, fragmentEntryPoint, frontFace);
        Programs[handle] = program;
        return handle;
    }

    public void DestroyPipeline(PipelineHandle handle) => _inner.DestroyPipeline(handle);

    public ComputePipelineHandle CreateComputePipeline(in ShaderProgramDesc program, string? entryPoint = null) =>
        _inner.CreateComputePipeline(in program, entryPoint);

    public void DestroyComputePipeline(ComputePipelineHandle handle) => _inner.DestroyComputePipeline(handle);
}
