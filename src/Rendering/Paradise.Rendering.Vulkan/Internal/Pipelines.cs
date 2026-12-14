using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Paradise.Rendering.Internal;
using Vortice.Vulkan;

namespace Paradise.Rendering.Vulkan.Internal;

/// <summary>A pipeline layout and the set layouts it holds, in group order with empty layouts in the gaps.</summary>
internal sealed class LayoutEntry : IDisposable
{
    public VkPipelineLayout Layout;
    public VkDescriptorSetLayout[] SetLayouts = [];
    public List<IDisposable> Leases = [];
    public VulkanDevice Device = null!;

    public void Dispose()
    {
        Device.Api.vkDestroyPipelineLayout(Layout);
        foreach (var lease in Leases) lease.Dispose();
    }
}

/// <summary>What a graphics or mesh pipeline renders with, beyond its shaders and layout.</summary>
internal readonly record struct RasterState(
    TextureFormat ColorFormat,
    TextureFormat? DepthFormat,
    bool WritesColor,
    bool DepthWrite,
    CompareFunction DepthCompare,
    BlendMode Blend,
    CullMode Cull,
    FrontFace FrontFace,
    PrimitiveTopology Topology,
    // The formats of color attachments 1 and up; every target takes Blend.
    TextureFormat[]? AdditionalColorFormats = null);

/// <summary>A native pipeline shared by every handle built from the same content, with the leases it holds.</summary>
internal sealed class NativePipeline : IDisposable
{
    public VkPipeline Pipeline;
    public LayoutEntry Layout = null!;
    public List<IDisposable> Leases = [];
    public Retirement Retirement = null!;
    public Timeline Timeline = null!;

    public void Dispose()
    {
        Retirement.Add(new Retirement.Entry(Timeline.Submitted, Retirement.Kind.Pipeline, Pipeline.Handle));
        foreach (var lease in Leases) lease.Dispose();
    }
}

/// <summary>Builds pipelines through content-keyed caches and one <see cref="VkPipelineCache"/>.</summary>
internal sealed unsafe class Pipelines : IDisposable
{
    private readonly VulkanDevice _device;
    private readonly Descriptors _descriptors;
    private readonly ShaderModules _modules;
    private readonly Retirement _retirement;
    private readonly Timeline _timeline;
    private readonly RefCountedCache<string, LayoutEntry> _layouts;
    private readonly RefCountedCache<string, NativePipeline> _pipelines;
    private readonly VkPipelineCache _cache;
    private readonly PipelineCacheFile? _file;
    private readonly byte[]? _loadedHash;
    private volatile bool _created;

    /// <param name="cacheDirectory">Where the <see cref="VkPipelineCache"/> is kept between runs, or null for nowhere.</param>
    public Pipelines(VulkanDevice device, Descriptors descriptors, ShaderModules modules, Retirement retirement, Timeline timeline,
        string? cacheDirectory)
    {
        _device = device;
        _descriptors = descriptors;
        _modules = modules;
        _retirement = retirement;
        _timeline = timeline;
        _layouts = new RefCountedCache<string, LayoutEntry>(static layout => layout.Dispose());
        _pipelines = new RefCountedCache<string, NativePipeline>(static pipeline => pipeline.Dispose());
        _file = cacheDirectory is null ? null : PipelineCacheFile.For(device, cacheDirectory);
        var initial = _file?.Read();
        if (initial is not null && TryCreateCache(initial, out _cache))
        {
            _loadedHash = SHA256.HashData(initial);
        }
        else if (!TryCreateCache([], out _cache))
        {
            throw new VulkanUnavailableException("vkCreatePipelineCache failed for an empty cache.");
        }
    }

    // A driver may reject data the file's tag did not rule out; the renderer then starts with an empty cache.
    private bool TryCreateCache(byte[] initial, out VkPipelineCache cache)
    {
        fixed (byte* data = initial)
        {
            var info = new VkPipelineCacheCreateInfo { initialDataSize = (nuint)initial.Length, pInitialData = data };
            VkPipelineCache created;
            var result = _device.Api.vkCreatePipelineCache(&info, &created);
            cache = created;
            return result == VkResult.Success;
        }
    }

    /// <summary>Native pipelines built so far; a handle that shares a pipeline of the same content builds none.</summary>
    public long Built { get; private set; }

    /// <summary>What <see cref="Cache"/> gave the last pipeline built, as the driver's creation feedback tells.</summary>
    public PipelineCacheOutcome LastCacheOutcome { get; private set; }

    /// <summary>Records that a pipeline was built through <see cref="Cache"/>, so disposing saves it, with the
    /// feedback the driver gave about it.</summary>
    public void NoteCreated(in VkPipelineCreationFeedback feedback)
    {
        _created = true;
        Built++;
        LastCacheOutcome = (feedback.flags & VkPipelineCreationFeedbackFlags.Valid) == 0 ? PipelineCacheOutcome.Unknown
            : (feedback.flags & VkPipelineCreationFeedbackFlags.ApplicationPipelineCacheHit) != 0 ? PipelineCacheOutcome.Hit
            : PipelineCacheOutcome.Miss;
    }

    /// <summary>Feedback structures for a pipeline of <paramref name="stageCount"/> stages, or none where the device
    /// gives no feedback; chain <paramref name="info"/> into the create info when it is not.</summary>
    /// <remarks>Each stage gets a structure too, as earlier versions of the specification required as many as the stages.</remarks>
    public bool Feedback(VkPipelineCreationFeedback* pipeline, VkPipelineCreationFeedback* stages, uint stageCount,
        out VkPipelineCreationFeedbackCreateInfo info)
    {
        info = new VkPipelineCreationFeedbackCreateInfo
        {
            pPipelineCreationFeedback = pipeline,
            pipelineStageCreationFeedbackCount = stageCount,
            pPipelineStageCreationFeedbacks = stages,
        };
        return _device.Features.PipelineCreationFeedback;
    }

    /// <summary>Writes the cache's contents to its file, unless this run built no pipeline or the contents are what it loaded.</summary>
    /// <remarks>A renderer that builds nothing must not replace a full file with its empty cache. Two renderers of one
    /// device that run at once both start from the same file, and the one disposed last replaces the other's
    /// additions: that costs a later run compile time, never a wrong pipeline.</remarks>
    private void Save()
    {
        if (_file is null || !_created) return;
        nuint size;
        if (_device.Api.vkGetPipelineCacheData(_cache, &size, null) != VkResult.Success || size == 0 || size > int.MaxValue) return;
        var data = new byte[size];
        fixed (byte* pointer = data)
        {
            var result = _device.Api.vkGetPipelineCacheData(_cache, &size, pointer);
            if (result != VkResult.Success) return;
        }
        var contents = data.AsSpan(0, (int)size);
        if (_loadedHash is not null && SHA256.HashData(contents).AsSpan().SequenceEqual(_loadedHash)) return;
        _file.Write(contents);
    }

    public int Count => _pipelines.Count;

    public int LayoutCount => _layouts.Count;

    public VkPipelineCache Cache => _cache;

    /// <summary>The pipeline layout for <paramref name="layout"/>; WebGPU groups are Vulkan descriptor sets one to one.</summary>
    public RefCountedCache<string, LayoutEntry>.Lease AcquireLayout(PipelineLayoutDesc? layout)
    {
        var groups = layout?.Groups ?? [];
        var maxGroup = -1;
        foreach (var g in groups) maxGroup = Math.Max(maxGroup, (int)g.GroupIndex);
        var leases = new RefCountedCache<string, SetLayout>.Lease[maxGroup + 1];
        var key = new StringBuilder();
        try
        {
            for (var i = 0; i <= maxGroup; i++)
            {
                BindGroupLayoutDesc? match = null;
                foreach (var g in groups)
                {
                    if (g.GroupIndex == i)
                    {
                        match = g;
                        break;
                    }
                }
                leases[i] = match is null ? _descriptors.Empty.Retain() : _descriptors.Acquire(match);
                key.Append(leases[i].Value.Layout.Handle).Append(';');
            }

            return _layouts.Acquire(key.ToString(), () =>
            {
                var sets = new VkDescriptorSetLayout[leases.Length];
                for (var i = 0; i < sets.Length; i++) sets[i] = leases[i].Value.Layout;
                fixed (VkDescriptorSetLayout* pSets = sets)
                {
                    var info = new VkPipelineLayoutCreateInfo { setLayoutCount = (uint)sets.Length, pSetLayouts = pSets };
                    VkPipelineLayout native;
                    _device.Api.vkCreatePipelineLayout(&info, &native).CheckResult();
                    var entry = new LayoutEntry { Layout = native, SetLayouts = sets, Device = _device };
                    foreach (var lease in leases) entry.Leases.Add(lease.Retain());
                    return entry;
                }
            });
        }
        finally
        {
            foreach (var lease in leases) lease?.Dispose();
        }
    }

    public RefCountedCache<string, NativePipeline>.Lease AcquireGraphics(
        PipelineLayoutDesc? layout, ShaderModuleDesc vertex, ShaderModuleDesc? fragment,
        ReadOnlySpan<VertexBufferLayoutDesc> vertexLayouts, in RasterState state)
    {
        var vertexKey = _modules.KeyOf(vertex);
        var fragmentKey = fragment is null ? null : _modules.KeyOf(fragment);
        var key = new StringBuilder("G|");
        AppendModule(key, vertexKey, vertex.EntryPoint);
        if (fragmentKey is not null) AppendModule(key, fragmentKey, fragment!.EntryPoint);
        key.Append('|');
        foreach (var vl in vertexLayouts)
        {
            key.Append(vl.Stride).Append(',').Append((int)vl.StepMode).Append('[');
            foreach (var a in vl.Attributes) key.Append(a.ShaderLocation).Append(':').Append((int)a.Format).Append(':').Append(a.Offset).Append(';');
            key.Append(']');
        }
        AppendState(key, state);
        var layoutLease = AcquireLayout(layout);
        key.Append('|').Append(layoutLease.Value.Layout.Handle);
        var descriptors = vertexLayouts.ToArray();
        var raster = state;
        try
        {
            return _pipelines.Acquire(key.ToString(), () =>
                BuildGraphics(layoutLease, vertexKey, vertex.EntryPoint, fragmentKey, fragment?.EntryPoint, descriptors, raster, null, null, mesh: false));
        }
        finally
        {
            layoutLease.Dispose();
        }
    }

    public RefCountedCache<string, NativePipeline>.Lease AcquireMesh(
        PipelineLayoutDesc? layout, ShaderModuleDesc? task, ShaderModuleDesc mesh, ShaderModuleDesc fragment, in RasterState state)
    {
        var meshKey = _modules.KeyOf(mesh);
        var fragmentKey = _modules.KeyOf(fragment);
        var taskKey = task is null ? null : _modules.KeyOf(task);
        var key = new StringBuilder("M|");
        if (taskKey is not null) AppendModule(key, taskKey, task!.EntryPoint);
        AppendModule(key, meshKey, mesh.EntryPoint);
        AppendModule(key, fragmentKey, fragment.EntryPoint);
        AppendState(key, state);
        var layoutLease = AcquireLayout(layout);
        key.Append('|').Append(layoutLease.Value.Layout.Handle);
        var raster = state;
        try
        {
            return _pipelines.Acquire(key.ToString(), () =>
                BuildGraphics(layoutLease, meshKey, mesh.EntryPoint, fragmentKey, fragment.EntryPoint, [], raster, taskKey, task?.EntryPoint, mesh: true));
        }
        finally
        {
            layoutLease.Dispose();
        }
    }

    public RefCountedCache<string, NativePipeline>.Lease AcquireCompute(PipelineLayoutDesc? layout, ShaderModuleDesc compute)
    {
        var computeKey = _modules.KeyOf(compute);
        var key = new StringBuilder("C|");
        AppendModule(key, computeKey, compute.EntryPoint);
        var layoutLease = AcquireLayout(layout);
        key.Append('|').Append(layoutLease.Value.Layout.Handle);
        try
        {
            return _pipelines.Acquire(key.ToString(), () => BuildCompute(layoutLease, computeKey, compute.EntryPoint));
        }
        finally
        {
            layoutLease.Dispose();
        }
    }

    private static void AppendModule(StringBuilder key, SpirvKey module, string entryPoint) =>
        key.Append(module.Hash).Append(':').Append(module.Bytes.Length).Append(':').Append(entryPoint).Append(';');

    private static void AppendState(StringBuilder key, in RasterState s)
    {
        key.Append('|').Append((int)s.ColorFormat).Append(',').Append(s.DepthFormat is { } d ? (int)d : -1).Append(',')
           .Append(s.WritesColor ? 1 : 0).Append(',').Append(s.DepthWrite ? 1 : 0).Append(',').Append((int)s.DepthCompare).Append(',')
           .Append((int)s.Blend).Append(',').Append((int)s.Cull).Append(',').Append((int)s.FrontFace).Append(',').Append((int)s.Topology);
        if (s.AdditionalColorFormats is { } extra)
            foreach (var format in extra) key.Append('+').Append((int)format);
    }

    private NativePipeline BuildGraphics(
        RefCountedCache<string, LayoutEntry>.Lease layout, SpirvKey firstKey, string firstEntry, SpirvKey? fragmentKey, string? fragmentEntry,
        VertexBufferLayoutDesc[] vertexLayouts, RasterState state, SpirvKey? taskKey, string? taskEntry, bool mesh)
    {
        var result = new NativePipeline { Layout = layout.Value, Retirement = _retirement, Timeline = _timeline };
        result.Leases.Add(layout.Retain());
        var names = new List<nint>();
        try
        {
            var stages = stackalloc VkPipelineShaderStageCreateInfo[3];
            var stageCount = 0u;
            if (taskKey is not null) stages[stageCount++] = Stage(result, names, taskKey, taskEntry!, VkShaderStageFlags.TaskEXT);
            stages[stageCount++] = Stage(result, names, firstKey, firstEntry, mesh ? VkShaderStageFlags.MeshEXT : VkShaderStageFlags.Vertex);
            if (fragmentKey is not null) stages[stageCount++] = Stage(result, names, fragmentKey, fragmentEntry!, VkShaderStageFlags.Fragment);

            var attributeCount = 0;
            foreach (var vl in vertexLayouts) attributeCount += vl.Attributes.Length;
            var bindings = stackalloc VkVertexInputBindingDescription[Math.Max(1, vertexLayouts.Length)];
            var attributes = stackalloc VkVertexInputAttributeDescription[Math.Max(1, attributeCount)];
            var attributeCursor = 0u;
            for (var i = 0; i < vertexLayouts.Length; i++)
            {
                var vl = vertexLayouts[i];
                bindings[i] = new VkVertexInputBindingDescription
                {
                    binding = (uint)i,
                    stride = (uint)vl.Stride,
                    inputRate = vl.StepMode == VertexStepMode.Instance ? VkVertexInputRate.Instance : VkVertexInputRate.Vertex,
                };
                foreach (var a in vl.Attributes)
                {
                    attributes[attributeCursor++] = new VkVertexInputAttributeDescription
                    {
                        location = a.ShaderLocation,
                        binding = (uint)i,
                        format = VulkanFormats.ToVk(a.Format),
                        offset = (uint)a.Offset,
                    };
                }
            }
            var vertexInput = new VkPipelineVertexInputStateCreateInfo
            {
                vertexBindingDescriptionCount = (uint)vertexLayouts.Length,
                pVertexBindingDescriptions = bindings,
                vertexAttributeDescriptionCount = attributeCursor,
                pVertexAttributeDescriptions = attributes,
            };
            var strip = state.Topology is PrimitiveTopology.LineStrip or PrimitiveTopology.TriangleStrip;
            var inputAssembly = new VkPipelineInputAssemblyStateCreateInfo
            {
                topology = VulkanFormats.ToVk(state.Topology),
                primitiveRestartEnable = strip,
            };
            var viewport = new VkPipelineViewportStateCreateInfo { viewportCount = 1, scissorCount = 1 };
            var rasterization = new VkPipelineRasterizationStateCreateInfo
            {
                polygonMode = VkPolygonMode.Fill,
                cullMode = VulkanFormats.ToVk(state.Cull),
                frontFace = VulkanFormats.ToVk(state.FrontFace),
                lineWidth = 1f,
            };
            var multisample = new VkPipelineMultisampleStateCreateInfo { rasterizationSamples = VkSampleCountFlags.Count1 };
            var depth = new VkPipelineDepthStencilStateCreateInfo
            {
                depthTestEnable = state.DepthFormat is not null,
                depthWriteEnable = state.DepthFormat is not null && state.DepthWrite,
                depthCompareOp = VulkanFormats.ToVk(state.DepthCompare),
            };
            var attachment = new VkPipelineColorBlendAttachmentState { colorWriteMask = VkColorComponentFlags.All };
            switch (state.Blend)
            {
                case BlendMode.AlphaBlend:
                    attachment.blendEnable = true;
                    attachment.srcColorBlendFactor = VkBlendFactor.SrcAlpha;
                    attachment.dstColorBlendFactor = VkBlendFactor.OneMinusSrcAlpha;
                    attachment.colorBlendOp = VkBlendOp.Add;
                    attachment.srcAlphaBlendFactor = VkBlendFactor.One;
                    attachment.dstAlphaBlendFactor = VkBlendFactor.OneMinusSrcAlpha;
                    attachment.alphaBlendOp = VkBlendOp.Add;
                    break;
                case BlendMode.Additive:
                    attachment.blendEnable = true;
                    attachment.srcColorBlendFactor = VkBlendFactor.One;
                    attachment.dstColorBlendFactor = VkBlendFactor.One;
                    attachment.colorBlendOp = VkBlendOp.Add;
                    attachment.srcAlphaBlendFactor = VkBlendFactor.One;
                    attachment.dstAlphaBlendFactor = VkBlendFactor.One;
                    attachment.alphaBlendOp = VkBlendOp.Add;
                    break;
            }
            var hasColor = state.WritesColor;
            var extra = state.AdditionalColorFormats ?? [];
            var colorCount = hasColor ? 1 + extra.Length : 0;
            // Every color target takes the same blend.
            var attachments = stackalloc VkPipelineColorBlendAttachmentState[RenderPassDesc.MaxColorAttachments];
            var colorFormats = stackalloc VkFormat[RenderPassDesc.MaxColorAttachments];
            colorFormats[0] = hasColor ? VulkanFormats.ToVk(state.ColorFormat, _device.DepthStencilFormat) : VkFormat.Undefined;
            for (var i = 0; i < colorCount; i++)
            {
                attachments[i] = attachment;
                if (i > 0) colorFormats[i] = VulkanFormats.ToVk(extra[i - 1], _device.DepthStencilFormat);
            }
            var blend = new VkPipelineColorBlendStateCreateInfo { attachmentCount = (uint)colorCount, pAttachments = attachments };
            var dynamicStates = stackalloc VkDynamicState[] { VkDynamicState.Viewport, VkDynamicState.Scissor };
            var dynamic = new VkPipelineDynamicStateCreateInfo { dynamicStateCount = 2, pDynamicStates = dynamicStates };
            var rendering = new VkPipelineRenderingCreateInfo
            {
                colorAttachmentCount = (uint)colorCount,
                pColorAttachmentFormats = colorFormats,
                depthAttachmentFormat = state.DepthFormat is { } df ? VulkanFormats.ToVk(df, _device.DepthStencilFormat) : VkFormat.Undefined,
            };
            VkPipelineCreationFeedback feedback = default;
            var stageFeedback = stackalloc VkPipelineCreationFeedback[3];
            if (Feedback(&feedback, stageFeedback, stageCount, out var feedbackInfo)) rendering.pNext = &feedbackInfo;
            var info = new VkGraphicsPipelineCreateInfo
            {
                pNext = &rendering,
                stageCount = stageCount,
                pStages = stages,
                pVertexInputState = mesh ? null : &vertexInput,
                pInputAssemblyState = mesh ? null : &inputAssembly,
                pViewportState = &viewport,
                pRasterizationState = &rasterization,
                pMultisampleState = &multisample,
                pDepthStencilState = &depth,
                pColorBlendState = &blend,
                pDynamicState = &dynamic,
                layout = layout.Value.Layout,
            };
            VkPipeline pipeline;
            var created = _device.Api.vkCreateGraphicsPipelines(_cache, 1, &info, &pipeline);
            if (created != VkResult.Success)
                throw new InvalidOperationException($"vkCreateGraphicsPipelines failed for '{firstEntry}'/'{fragmentEntry}': {created}.");
            NoteCreated(feedback);
            result.Pipeline = pipeline;
            return result;
        }
        catch
        {
            foreach (var lease in result.Leases) lease.Dispose();
            throw;
        }
        finally
        {
            foreach (var name in names) NativeMemory.Free((void*)name);
        }
    }

    private NativePipeline BuildCompute(RefCountedCache<string, LayoutEntry>.Lease layout, SpirvKey key, string entryPoint)
    {
        var result = new NativePipeline { Layout = layout.Value, Retirement = _retirement, Timeline = _timeline };
        result.Leases.Add(layout.Retain());
        var names = new List<nint>();
        try
        {
            var stage = Stage(result, names, key, entryPoint, VkShaderStageFlags.Compute);
            var info = new VkComputePipelineCreateInfo { stage = stage, layout = layout.Value.Layout };
            VkPipelineCreationFeedback feedback = default;
            VkPipelineCreationFeedback stageFeedback = default;
            if (Feedback(&feedback, &stageFeedback, 1, out var feedbackInfo)) info.pNext = &feedbackInfo;
            VkPipeline pipeline;
            var created = _device.Api.vkCreateComputePipelines(_cache, 1, &info, &pipeline);
            if (created != VkResult.Success) throw new InvalidOperationException($"vkCreateComputePipelines failed for '{entryPoint}': {created}.");
            NoteCreated(feedback);
            result.Pipeline = pipeline;
            return result;
        }
        catch
        {
            foreach (var lease in result.Leases) lease.Dispose();
            throw;
        }
        finally
        {
            foreach (var name in names) NativeMemory.Free((void*)name);
        }
    }

    /// <summary>A stage of <paramref name="owner"/>; the module lease and entry-point name live as long as needed.</summary>
    public VkPipelineShaderStageCreateInfo Stage(NativePipeline owner, List<nint> names, SpirvKey key, string entryPoint, VkShaderStageFlags stage)
    {
        var module = _modules.Acquire(key);
        owner.Leases.Add(module);
        var name = NativeStrings.Allocate(entryPoint);
        names.Add((nint)name);
        return new VkPipelineShaderStageCreateInfo { stage = stage, module = module.Value, pName = name };
    }

    public void Dispose()
    {
        _pipelines.Dispose();
        _layouts.Dispose();
        Save();
        _device.Api.vkDestroyPipelineCache(_cache);
    }
}
