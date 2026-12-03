using System;
using Paradise.Rendering.Vulkan.Internal;
using Vortice.Vulkan;

namespace Paradise.Rendering.Vulkan;

public sealed partial class VulkanRenderer
{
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
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (additionalColorFormats.Length >= RenderPassDesc.MaxColorAttachments)
            throw new ArgumentException(
                $"At most {RenderPassDesc.MaxColorAttachments} color targets per pipeline (got {additionalColorFormats.Length + 1}).",
                nameof(additionalColorFormats));
        var vertex = SelectModule(program, ShaderStage.Vertex, vertexEntryPoint, "vertex")!;
        var fragment = SelectModule(program, ShaderStage.Fragment, fragmentEntryPoint, "fragment")!;
        var layouts = program.VertexBuffersByEntryPoint.TryGetValue(vertex.EntryPoint, out var perEntry) ? perEntry : program.VertexBuffers;
        var state = new RasterState(colorFormat, depthStencilFormat, true, depthWriteEnabled, depthCompare, blend, cullMode, frontFace, topology,
            additionalColorFormats.IsEmpty ? null : additionalColorFormats.ToArray());
        var lease = _pipelines.AcquireGraphics(program.Layout, vertex, fragment, layouts, state);
        return RegisterRenderPipeline(lease, depthStencilFormat is not null);
    }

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
        ObjectDisposedException.ThrowIf(_disposed, this);
        var vertex = SelectModule(program, ShaderStage.Vertex, vertexEntryPoint, "vertex")!;
        var fragment = fragmentEntryPoint is null ? null : SelectModule(program, ShaderStage.Fragment, fragmentEntryPoint, "fragment");
        var state = new RasterState(depthStencilFormat, depthStencilFormat, false, true, depthCompare, BlendMode.Opaque, cullMode, frontFace,
            PrimitiveTopology.TriangleList);
        var lease = _pipelines.AcquireGraphics(program.Layout, vertex, fragment, vertexLayouts.Span, state);
        return RegisterRenderPipeline(lease, true);
    }

    public PipelineHandle CreateMeshPipeline(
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
        FrontFace frontFace = FrontFace.CounterClockwise)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!SupportsMeshShaders) throw new NotSupportedException("This device has no mesh shaders; check SupportsMeshShaders.");
        if (taskEntryPoint is not null && !SupportsTaskShaders) throw new NotSupportedException("This device has no task shaders.");
        var mesh = SelectModule(program, ShaderStage.Mesh, meshEntryPoint, "mesh")!;
        var fragment = SelectModule(program, ShaderStage.Fragment, fragmentEntryPoint, "fragment")!;
        var task = taskEntryPoint is null ? null : SelectModule(program, ShaderStage.Task, taskEntryPoint, "task");
        var state = new RasterState(colorFormat, depthStencilFormat, true, depthWriteEnabled, depthCompare, blend, cullMode, frontFace,
            PrimitiveTopology.TriangleList);
        var lease = _pipelines.AcquireMesh(program.Layout, task, mesh, fragment, state);
        return RegisterRenderPipeline(lease, depthStencilFormat is not null);
    }

    private PipelineHandle RegisterRenderPipeline(Paradise.Rendering.Internal.RefCountedCache<string, NativePipeline>.Lease lease, bool hasDepth)
    {
        try
        {
            var native = lease.Value;
            var resource = new PipelineResource
            {
                Pipeline = native.Pipeline,
                Layout = native.Layout.Layout,
                SetLayouts = native.Layout.SetLayouts,
                BindPoint = VkPipelineBindPoint.Graphics,
                HasDepth = hasDepth,
                Lease = lease,
            };
            var (index, generation) = _renderPipelines.Add(resource);
            var handle = new PipelineHandle(index, generation);
            _pipelineHasDepth[handle] = hasDepth;
            return handle;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    public void DestroyPipeline(PipelineHandle handle)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_renderPipelines.Detach(handle.Index, handle.Generation, out var pipeline)) return;
        pipeline.Lease?.Dispose();
        _pipelineHasDepth.Remove(handle);
        Collect();
    }

    public ComputePipelineHandle CreateComputePipeline(in ShaderProgramDesc program, string? entryPoint = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var compute = SelectModule(program, ShaderStage.Compute, entryPoint, "compute")!;
        var lease = _pipelines.AcquireCompute(program.Layout, compute);
        try
        {
            var native = lease.Value;
            var (index, generation) = _computePipelines.Add(new PipelineResource
            {
                Pipeline = native.Pipeline,
                Layout = native.Layout.Layout,
                SetLayouts = native.Layout.SetLayouts,
                BindPoint = VkPipelineBindPoint.Compute,
                Lease = lease,
            });
            return new ComputePipelineHandle(index, generation);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    public void DestroyComputePipeline(ComputePipelineHandle handle)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_computePipelines.Detach(handle.Index, handle.Generation, out var pipeline)) return;
        pipeline.Lease?.Dispose();
        Collect();
    }

    /// <summary>Native pipelines shared by live handles, for tests that check residency.</summary>
    internal int PipelineCacheCountForTest => _pipelines.Count;

    internal int ShaderModuleCountForTest => _modules.Count;

    internal int SetLayoutCountForTest => _descriptors.LayoutCount;

    internal int PendingRetirementsForTest => _retirement.Count;

    /// <summary>The module of <paramref name="stage"/> named <paramref name="entryPoint"/>, or the first one when null.</summary>
    private static ShaderModuleDesc? SelectModule(in ShaderProgramDesc program, ShaderStage stage, string? entryPoint, string kind)
    {
        ShaderModuleDesc? selected = null;
        foreach (var module in program.Modules)
        {
            if ((module.Stage & stage) == 0) continue;
            if (entryPoint is null)
            {
                selected ??= module;
            }
            else if (string.Equals(module.EntryPoint, entryPoint, StringComparison.Ordinal))
            {
                selected = module;
            }
        }
        if (selected is null)
            throw new InvalidOperationException(entryPoint is null
                ? $"ShaderProgramDesc has no {kind} module."
                : $"ShaderProgramDesc has no {kind} module named '{entryPoint}'.");
        return selected;
    }

    internal PipelineResource ResolveRenderPipeline(PipelineHandle h)
    {
        if (!_renderPipelines.TryGet(h.Index, h.Generation, out var pipeline))
            throw new StaleHandleException($"Pipeline handle ({h.Index},{h.Generation}) is stale or invalid.");
        return pipeline;
    }

    internal PipelineResource ResolveComputePipeline(ComputePipelineHandle h)
    {
        if (!_computePipelines.TryGet(h.Index, h.Generation, out var pipeline))
            throw new StaleHandleException($"Compute pipeline handle ({h.Index},{h.Generation}) is stale or invalid.");
        return pipeline;
    }
}
