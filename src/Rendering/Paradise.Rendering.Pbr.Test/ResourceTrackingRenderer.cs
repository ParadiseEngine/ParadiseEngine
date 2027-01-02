using System.Runtime.InteropServices;

namespace Paradise.Rendering.Pbr.Test;

internal sealed class ResourceTrackingRenderer : IRenderer
{
    private uint _nextHandle = 1;
    public Dictionary<BufferHandle, BufferDesc> Buffers { get; } = [];
    public Dictionary<BufferHandle, byte[]> BufferData { get; } = [];
    public Dictionary<BufferHandle, int> DestroyedBuffers { get; } = [];
    public Dictionary<TextureHandle, TextureDesc> Textures { get; } = [];
    public Dictionary<TextureHandle, int> DestroyedTextures { get; } = [];
    public Dictionary<TextureViewHandle, TextureViewDesc> Views { get; } = [];
    public Dictionary<SamplerHandle, SamplerDesc> Samplers { get; } = [];
    public Dictionary<BindGroupHandle, BindGroupDesc> BindGroups { get; } = [];
    public Dictionary<BindGroupHandle, int> DestroyedBindGroups { get; } = [];
    public Dictionary<PipelineHandle, ShaderProgramDesc> Pipelines { get; } = [];
    public Dictionary<PipelineHandle, int> DestroyedPipelines { get; } = [];
    public Dictionary<PipelineHandle, CullMode> PipelineCull { get; } = [];
    public Dictionary<PipelineHandle, FrontFace> PipelineFrontFace { get; } = [];
    public Dictionary<PipelineHandle, string?> PipelineFragmentEntry { get; } = [];
    public Dictionary<ComputePipelineHandle, ShaderProgramDesc> ComputePipelines { get; } = [];
    public string? FailNextBufferName { get; set; }
    public bool FailNextBindGroup { get; set; }
    public bool FailNextPipeline { get; set; }
    public int? FailTextureWriteAfter { get; set; }
    public Action<object>? AfterDestroy { get; set; }
    public RenderCommand[] LastCommands { get; private set; } = [];

    public TextureFormat ColorFormat => TextureFormat.Rgba8Unorm;
    public TextureCompressionFormats SupportedTextureCompression => TextureCompressionFormats.None;
    public uint UniformBufferOffsetAlignment => 256;
    public uint MaxSampledTexturesPerShaderStage { get; init; } = IRenderer.DefaultMaxSampledTexturesPerShaderStage;

    /// <summary>True where a test plans GPU-driven frames, whose commands this renderer records and never runs.</summary>
    public bool SupportsIndirectFirstInstance { get; init; }

    public bool SupportsMultiDrawIndirect { get; init; }
    public bool MergesIndirectDraws { get; init; }
    public int MaxIndirectCallsPerPass { get; init; } = int.MaxValue;

    /// <summary>True where a test plans frames whose main pass reads materials from their records, as a backend with
    /// bindless tables draws them.</summary>
    public bool SupportsBindless { get; init; }

    public uint BindlessCapacity => SupportsBindless ? 16384u : 0u;
    public int ResourceCount => Buffers.Count + Textures.Count + Views.Count + Samplers.Count
        + BindGroups.Count + Pipelines.Count + ComputePipelines.Count;

    public void Resize(uint width, uint height) { }

    public BufferHandle CreateBuffer(in BufferDesc desc)
    {
        if (FailNextBufferName is not null && FailNextBufferName == desc.Name)
        {
            FailNextBufferName = null;
            throw new InvalidOperationException("Injected buffer creation failure.");
        }
        var handle = new BufferHandle(_nextHandle++, 1);
        Buffers.Add(handle, desc);
        BufferData.Add(handle, new byte[checked((int)desc.Size)]);
        return handle;
    }

    public BufferHandle CreateBufferWithData<T>(in BufferDesc desc, ReadOnlySpan<T> data) where T : unmanaged
    {
        var bytes = MemoryMarshal.AsBytes(data);
        var handle = CreateBuffer(desc with { Size = Math.Max(desc.Size, (ulong)bytes.Length) });
        bytes.CopyTo(BufferData[handle]);
        return handle;
    }

    /// <summary>The name of a buffer whose next update throws, for failures in the middle of a feature's setup.</summary>
    public string? FailNextUpdateOf { get; set; }

    public void UpdateBuffer<T>(BufferHandle handle, ulong offset, ReadOnlySpan<T> data) where T : unmanaged
    {
        if (FailNextUpdateOf is not null && FailNextUpdateOf == Buffers[handle].Name)
        {
            FailNextUpdateOf = null;
            throw new InvalidOperationException("Injected buffer update failure.");
        }
        MemoryMarshal.AsBytes(data).CopyTo(BufferData[handle].AsSpan(checked((int)offset)));
    }

    public void DestroyBuffer(BufferHandle handle)
    {
        Remove(Buffers, handle);
        BufferData.Remove(handle);
        DestroyedBuffers[handle] = DestroyedBuffers.GetValueOrDefault(handle) + 1;
        AfterDestroy?.Invoke(handle);
    }

    public TextureHandle CreateTexture(in TextureDesc desc)
    {
        var handle = new TextureHandle(_nextHandle++, 1);
        Textures.Add(handle, desc);
        return handle;
    }

    public void WriteTexture(TextureHandle handle, uint mipLevel, ReadOnlySpan<byte> data, uint bytesPerRow,
        uint rowsPerImage, uint width, uint height, uint depthOrArrayLayers = 1)
    {
        if (!Textures.ContainsKey(handle)) throw new InvalidOperationException("Texture is not live.");
        if (FailTextureWriteAfter is not { } remaining) return;
        FailTextureWriteAfter = remaining > 0 ? remaining - 1 : null;
        if (remaining == 0) throw new InvalidOperationException("Injected texture upload failure.");
    }

    public void DestroyTexture(TextureHandle handle)
    {
        Remove(Textures, handle);
        DestroyedTextures[handle] = DestroyedTextures.GetValueOrDefault(handle) + 1;
        AfterDestroy?.Invoke(handle);
    }

    public TextureViewHandle CreateTextureView(in TextureViewDesc desc)
    {
        if (!Textures.ContainsKey(desc.Texture)) throw new InvalidOperationException("Texture is not live.");
        var handle = new TextureViewHandle(_nextHandle++, 1);
        Views.Add(handle, desc);
        return handle;
    }

    public void DestroyTextureView(TextureViewHandle handle) => Remove(Views, handle);

    public SamplerHandle CreateSampler(in SamplerDesc desc)
    {
        var handle = new SamplerHandle(_nextHandle++, 1);
        Samplers.Add(handle, desc);
        return handle;
    }

    public void DestroySampler(SamplerHandle handle)
    {
        Remove(Samplers, handle);
        AfterDestroy?.Invoke(handle);
    }

    public BindGroupHandle CreateBindGroup(in BindGroupDesc desc)
    {
        if (FailNextBindGroup)
        {
            FailNextBindGroup = false;
            throw new InvalidOperationException("Injected bind group creation failure.");
        }
        var handle = new BindGroupHandle(_nextHandle++, 1);
        BindGroups.Add(handle, desc with { Entries = desc.Entries.ToArray() });
        return handle;
    }

    public void DestroyBindGroup(BindGroupHandle handle)
    {
        Remove(BindGroups, handle);
        DestroyedBindGroups[handle] = DestroyedBindGroups.GetValueOrDefault(handle) + 1;
        AfterDestroy?.Invoke(handle);
    }

    public PipelineHandle CreatePipeline(in ShaderProgramDesc program, TextureFormat colorFormat,
        PrimitiveTopology topology = PrimitiveTopology.TriangleList, IndexFormat stripIndexFormat = IndexFormat.Uint16,
        TextureFormat? depthStencilFormat = null, BlendMode blend = BlendMode.Opaque, bool depthWriteEnabled = true,
        CompareFunction depthCompare = CompareFunction.Less, string? fragmentEntryPoint = null, string? vertexEntryPoint = null,
        CullMode cullMode = CullMode.None, FrontFace frontFace = FrontFace.CounterClockwise,
        ReadOnlyMemory<TextureFormat> additionalColorFormats = default,
        uint sampleCount = 1)
    {
        if (FailNextPipeline)
        {
            FailNextPipeline = false;
            throw new InvalidOperationException("Injected pipeline creation failure.");
        }
        var handle = new PipelineHandle(_nextHandle++, 1);
        Pipelines.Add(handle, program);
        PipelineCull.Add(handle, cullMode);
        PipelineFrontFace.Add(handle, frontFace);
        PipelineFragmentEntry.Add(handle, fragmentEntryPoint);
        PipelineCreations.Record(PipelineKind.Render, program.Name, vertexEntryPoint, fragmentEntryPoint, TimeSpan.FromTicks(1),
            PipelineCacheOutcome.Unknown);
        return handle;
    }

    /// <summary>Every pipeline is reported as built, taking one tick.</summary>
    public PipelineCreationLog PipelineCreations { get; } = new();

    public PipelineHandle CreateDepthOnlyPipeline(in ShaderProgramDesc program, TextureFormat depthStencilFormat,
        ReadOnlyMemory<VertexBufferLayoutDesc> vertexLayouts, CompareFunction depthCompare = CompareFunction.Less,
        string? vertexEntryPoint = null, CullMode cullMode = CullMode.None, string? fragmentEntryPoint = null,
        FrontFace frontFace = FrontFace.CounterClockwise,
        uint sampleCount = 1) =>
        CreatePipeline(program, ColorFormat, cullMode: cullMode, frontFace: frontFace);

    public void DestroyPipeline(PipelineHandle handle)
    {
        Remove(Pipelines, handle);
        DestroyedPipelines[handle] = DestroyedPipelines.GetValueOrDefault(handle) + 1;
    }

    public ComputePipelineHandle CreateComputePipeline(in ShaderProgramDesc program, string? entryPoint = null)
    {
        var handle = new ComputePipelineHandle(_nextHandle++, 1);
        ComputePipelines.Add(handle, program);
        PipelineCreations.Record(PipelineKind.Compute, program.Name, entryPoint, null, TimeSpan.FromTicks(1), PipelineCacheOutcome.Unknown);
        return handle;
    }

    public void DestroyComputePipeline(ComputePipelineHandle handle) => Remove(ComputePipelines, handle);

    /// <summary>How many coming submissions to drop, as a lost or outdated surface does.</summary>
    public int SubmissionsToDrop { get; set; }

    /// <summary>False where a test measures what a frame allocates: the copy of its commands is this renderer's own.</summary>
    public bool KeepCommands { get; init; } = true;

    public void Submit(in RenderCommandStream stream)
    {
        if (KeepCommands) LastCommands = stream.Commands.ToArray();
    }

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
    public void SubmitOffscreen(in RenderCommandStream stream) => Submit(in stream);

    private static void Remove<THandle, TDesc>(Dictionary<THandle, TDesc> resources, THandle handle)
        where THandle : notnull
    {
        if (!resources.Remove(handle)) throw new InvalidOperationException($"Resource {handle} is not live.");
    }
}
