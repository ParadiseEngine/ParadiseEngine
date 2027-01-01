using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Paradise.Rendering.Vulkan.Internal;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace Paradise.Rendering.Vulkan;

public sealed unsafe partial class VulkanRenderer
{
    private const ShaderStage RasterStages = ShaderStage.Vertex | ShaderStage.Fragment | ShaderStage.Mesh | ShaderStage.Task;
    private const ShaderStage RayTracingStages = ShaderStage.RayGeneration | ShaderStage.Miss | ShaderStage.ClosestHit | ShaderStage.AnyHit;

    private uint _passStamp;
    private readonly List<BufferResource> _passBuffers = [];
    private readonly List<ViewResource> _passViews = [];
    private readonly List<AccelerationStructureResource> _passStructures = [];
    private VkImageMemoryBarrier2[] _imageBarriers = new VkImageMemoryBarrier2[32];
    private int _imageBarrierCount;
    private VkMemoryBarrier2 _memoryBarrier;
    private readonly BoundSet[] _bound = new BoundSet[8];
    private uint _dirtySets;
    private PipelineResource? _pipeline;
    private VkPipelineLayout _boundLayout;
    private const int MaxFramesInFlight = 4;
    private readonly ulong[] _presentValues = new ulong[MaxFramesInFlight];
    private int _presentCursor;
    private readonly Dictionary<string, byte[]> _labels = new(StringComparer.Ordinal);

    private struct BoundSet
    {
        public BindGroupResource? Group;
        public uint DynamicOffset;
        public bool HasOffset;
    }

    public void Submit(in RenderCommandStream stream) => TrySubmit(in stream);

    /// <inheritdoc/>
    /// <remarks>False when the swapchain was out of date: it is rebuilt for the next frame, and this one is dropped
    /// without running.</remarks>
    public bool TrySubmit(in RenderCommandStream stream)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ThrowIfValidationFailed();
        RenderCommandStreamValidator.Validate(in stream, allowBackbuffer: true, _pipelineHasDepth);
        Collect();
        PaceFrame();
        if (!_target.TryAcquire(out var backbuffer, out var acquired)) return false;

        _pendingAcquire = acquired;
        var commands = _graphicsCommands.Begin(_graphics);
        List<PendingCapture>? captures = null;
        BeginJournal();
        try
        {
            var timed = BeginTimings(commands);
            Execute(in stream, ref commands, backbuffer, timed);
            CopyTimings(commands);
            captures = RecordCaptures(commands, backbuffer);
            if (_target.PresentSignal.IsNotNull) TransitionForPresent(commands, backbuffer);
            _device.Api.vkEndCommandBuffer(commands).CheckResult();
        }
        catch
        {
            AbandonFrame(commands);
            FailCaptures(captures, null);
            ReleaseAcquiredImage(backbuffer);
            throw;
        }

        var submitted = false;
        try
        {
            SubmitFrame(commands, _target.PresentSignal, presenting: true);
            submitted = true;
            EndJournal();
            var frame = TrackFrame(_lastPresentValue);
            FinishTimings(_lastPresentValue, frame);
            _target.Present();
        }
        catch (Exception error)
        {
            FailCaptures(captures, error);
            if (!submitted)
            {
                AbandonFrame(commands);
                ReleaseAcquiredImage(backbuffer);
            }
            throw;
        }

        CompleteCaptures(captures);
        ThrowIfValidationFailed();
        return true;
    }

    public void SubmitOffscreen(in RenderCommandStream stream)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ThrowIfValidationFailed();
        RenderCommandStreamValidator.Validate(in stream, allowBackbuffer: false, _pipelineHasDepth);
        Collect();
        _pendingAcquire = default;
        var commands = _graphicsCommands.Begin(_graphics);
        BeginJournal();
        try
        {
            Execute(in stream, ref commands, null, timed: false);
            _device.Api.vkEndCommandBuffer(commands).CheckResult();
            SubmitFrame(commands, default, presenting: false);
            EndJournal();
        }
        catch
        {
            AbandonFrame(commands);
            throw;
        }
        ThrowIfValidationFailed();
    }

    /// <summary>Drops the command buffer a failed recording left open. Async work already submitted is still waited
    /// on by the next graphics submission, so retirement stays behind it.</summary>
    private void AbandonFrame(VkCommandBuffer commands)
    {
        if (_inAsync) _computeCommands!.Discard(commands);
        else _graphicsCommands.Discard(commands);
        _inAsync = false;
        if (_journaling) RollBackJournal();
        JoinAsyncWork();
    }

    /// <summary>Hands back the swapchain image of a frame that failed before its submission: an empty submission
    /// waits for the acquisition (unless a segment of the frame already did), moves the image to the present layout
    /// and signals presentation, and the image is presented. Otherwise the image would stay acquired and its acquire
    /// semaphore signaled, until reusing the semaphore broke the next acquisition or the swapchain ran out of images.</summary>
    /// <remarks>Best effort: a failure here is dropped, so the frame's own exception is the one the caller sees.</remarks>
    private void ReleaseAcquiredImage(ViewResource backbuffer)
    {
        var signal = _target.PresentSignal;
        try
        {
            if (signal.IsNull) return;
            var commands = _graphicsCommands.Begin(_graphics);
            try
            {
                // What the failed recording did to the image never ran: its contents are discarded, and the
                // transition orders after any segment of the frame that was submitted and wrote it.
                backbuffer.Texture.States[0] = new HazardState
                {
                    Layout = VkImageLayout.Undefined,
                    WriteStages = VkPipelineStageFlags2.ColorAttachmentOutput,
                    WriteAccess = VkAccessFlags2.ColorAttachmentWrite,
                };
                TransitionForPresent(commands, backbuffer);
                _device.Api.vkEndCommandBuffer(commands).CheckResult();
            }
            catch
            {
                _graphicsCommands.Discard(commands);
                throw;
            }
            // Paced like a frame: the acquire semaphore it waits on comes round again only after it completes.
            RecordPresent(SubmitSegment(commands, signal));
            _target.Present();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _target.Abandon();
        }
        finally
        {
            _pendingAcquire = default;
        }
    }

    /// <summary>Keeps a swapchain at most its frames in flight ahead of the GPU, and a headless target its own number.</summary>
    private void PaceFrame()
    {
        var depth = Math.Clamp(_target.PacesFrames ? _options.FramesInFlight : _options.HeadlessFramesInFlight, 1, _presentValues.Length);
        var oldest = _presentValues[(_presentCursor + _presentValues.Length - depth) % _presentValues.Length];
        if (oldest != 0) _graphics.Wait(oldest, ReadbackTimeout);
    }

    /// <summary>Submits a frame's last graphics segment, which waits for all of its async work, so the frame's
    /// timeline value retires everything it used on either queue.</summary>
    private void SubmitFrame(VkCommandBuffer commands, VkSemaphore signal, bool presenting)
    {
        JoinAsyncWork();
        var value = SubmitSegment(commands, signal);
        if (presenting) RecordPresent(value);
    }

    private void RecordPresent(ulong value)
    {
        _presentValues[_presentCursor] = value;
        _presentCursor = (_presentCursor + 1) % _presentValues.Length;
        _lastPresentValue = value;
    }

    private ulong _lastPresentValue;

    /// <summary>Submits the open uploads, if any, followed by <paramref name="commands"/>; the first segment of a
    /// frame also waits for its swapchain image.</summary>
    private ulong SubmitSegment(VkCommandBuffer commands, VkSemaphore signal)
    {
        var buffers = stackalloc VkCommandBuffer[2];
        var count = 0;
        if (_uploadsOpen)
        {
            _device.Api.vkEndCommandBuffer(_uploads).CheckResult();
            buffers[count++] = _uploads;
            _uploadsOpen = false;
        }
        buffers[count++] = commands;
        var wait = _pendingAcquire;
        _pendingAcquire = default;
        var value = SubmitGraphics(new ReadOnlySpan<VkCommandBuffer>(buffers, count), wait, signal);
        if (_journaling) CommitJournal();
        return value;
    }

    /// <summary>Submits command buffers to the graphics queue, signalling the next timeline value.</summary>
    private ulong SubmitGraphics(ReadOnlySpan<VkCommandBuffer> commands, VkSemaphore wait, VkSemaphore signal)
    {
        var value = _graphics.Advance();
        var infos = stackalloc VkCommandBufferSubmitInfo[commands.Length];
        for (var i = 0; i < commands.Length; i++) infos[i] = new VkCommandBufferSubmitInfo { commandBuffer = commands[i] };
        var waits = stackalloc VkSemaphoreSubmitInfo[2];
        var waitCount = 0u;
        if (wait.IsNotNull)
            waits[waitCount++] = new VkSemaphoreSubmitInfo { semaphore = wait, stageMask = VkPipelineStageFlags2.AllCommands };
        if (_asyncWaitValue != 0 && _compute is not null)
        {
            waits[waitCount++] = new VkSemaphoreSubmitInfo { semaphore = _compute.Semaphore, value = _asyncWaitValue, stageMask = VkPipelineStageFlags2.AllCommands };
            _asyncWaitValue = 0;
        }
        var signals = stackalloc VkSemaphoreSubmitInfo[2];
        var signalCount = 0u;
        signals[signalCount++] = new VkSemaphoreSubmitInfo { semaphore = _graphics.Semaphore, value = value, stageMask = VkPipelineStageFlags2.AllCommands };
        if (signal.IsNotNull)
            signals[signalCount++] = new VkSemaphoreSubmitInfo { semaphore = signal, stageMask = VkPipelineStageFlags2.AllCommands };
        var submit = new VkSubmitInfo2
        {
            waitSemaphoreInfoCount = waitCount,
            pWaitSemaphoreInfos = waits,
            commandBufferInfoCount = (uint)commands.Length,
            pCommandBufferInfos = infos,
            signalSemaphoreInfoCount = signalCount,
            pSignalSemaphoreInfos = signals,
        };
        var result = _device.QueueSubmit2(_graphics.Queue, 1, &submit, default);
        if (result != VkResult.Success)
        {
            ThrowIfValidationFailed();
            result.CheckResult();
        }
        _graphicsCommands.Submitted(value);
        _staging.Submitted(value);
        return value;
    }

    // -------- Async compute --------

    private VkSemaphore _pendingAcquire;
    private bool _inAsync;
    private ulong _asyncAfter;
    private ulong _asyncWaitValue;
    private ulong _asyncUnjoined;
    private readonly HashSet<object> _asyncResources = new(ReferenceEqualityComparer.Instance);
    private readonly List<object> _asyncPassResources = [];

    /// <summary>How many passes ran on the compute queue; for tests.</summary>
    internal int AsyncSubmissions { get; private set; }

    /// <summary>Whether the async compute pass whose commands start at <paramref name="start"/> can run on the compute
    /// queue: the device has one, and every resource the pass binds is shared with it.</summary>
    private bool CanRunAsync(ReadOnlySpan<RenderCommand> commands, int start)
    {
        if (_compute is null) return false;
        _asyncPassResources.Clear();
        for (var i = start; i < commands.Length && commands[i].Kind != RenderCommandKind.EndComputePass; i++)
        {
            ref readonly var command = ref commands[i];
            if (command.Kind == RenderCommandKind.SetBindGroup)
            {
                foreach (var use in ResolveBindGroup(command.SetBindGroup.Group).Uses)
                {
                    if (use.Buffer is { } buffer)
                    {
                        if (!buffer.Shared) return false;
                        _asyncPassResources.Add(buffer);
                    }
                    else if (use.View is { } view)
                    {
                        if (!view.Texture.Shared) return false;
                        _asyncPassResources.Add(view);
                    }
                    else if (use.Structure is { } structure)
                    {
                        if (!structure.Storage.Shared) return false;
                        _asyncPassResources.Add(structure);
                    }
                }
            }
            else if (command.Kind == RenderCommandKind.SetRayTracingPipeline
                && ResolveRayTracingPipeline(command.SetRayTracingPipeline.Pipeline).BindingTable is { } table)
            {
                if (!table.Buffer.Shared) return false;
                _asyncPassResources.Add(table.Buffer);
            }
        }
        return true;
    }

    /// <summary>Submits the graphics work recorded so far and opens a compute command buffer that waits for it.</summary>
    private void BeginAsync(ref VkCommandBuffer cmd)
    {
        _device.Api.vkEndCommandBuffer(cmd).CheckResult();
        _asyncAfter = SubmitSegment(cmd, default);
        cmd = _computeCommands!.Begin(_compute!);
        _inAsync = true;
        // The semaphore wait already makes every earlier graphics access visible. Barriers on the compute queue only
        // order after that wait (an image's layout transition must), or after an earlier async pass on the same queue,
        // whose state is kept: either way they name no graphics stage, which a compute queue may not.
        foreach (var resource in _asyncPassResources)
        {
            switch (resource)
            {
                case BufferResource buffer when !_asyncResources.Contains(buffer):
                    Journal(buffer);
                    buffer.State = default;
                    break;
                case AccelerationStructureResource structure when !_asyncResources.Contains(structure):
                    Journal(structure);
                    structure.State = default;
                    break;
                case ViewResource view when !_asyncResources.Contains(view.Texture):
                    Journal(view.Texture);
                    for (var layer = view.BaseLayer; layer < view.BaseLayer + view.LayerCount; layer++)
                    {
                        for (var mip = view.BaseMip; mip < view.BaseMip + view.MipCount; mip++)
                        {
                            ref var state = ref view.Texture.StateOf(mip, layer);
                            state = new HazardState { Layout = state.Layout, WriteStages = VkPipelineStageFlags2.AllCommands };
                        }
                    }
                    break;
            }
        }
    }

    /// <summary>Submits the async pass to the compute queue and opens the next graphics segment, which overlaps it until
    /// a pass touches what it used.</summary>
    private void EndAsync(ref VkCommandBuffer cmd)
    {
        _device.Api.vkEndCommandBuffer(cmd).CheckResult();
        _asyncUnjoined = SubmitCompute(cmd, _asyncAfter);
        _inAsync = false;
        foreach (var resource in _asyncPassResources) _asyncResources.Add(resource is ViewResource view ? view.Texture : resource);
        _pipeline = null;
        ResetBindings();
        cmd = _graphicsCommands.Begin(_graphics);
    }

    private ulong SubmitCompute(VkCommandBuffer commands, ulong graphicsValue)
    {
        var compute = _compute!;
        var value = compute.Advance();
        var info = new VkCommandBufferSubmitInfo { commandBuffer = commands };
        var wait = new VkSemaphoreSubmitInfo { semaphore = _graphics.Semaphore, value = graphicsValue, stageMask = VkPipelineStageFlags2.AllCommands };
        var signal = new VkSemaphoreSubmitInfo { semaphore = compute.Semaphore, value = value, stageMask = VkPipelineStageFlags2.AllCommands };
        var submit = new VkSubmitInfo2
        {
            waitSemaphoreInfoCount = 1,
            pWaitSemaphoreInfos = &wait,
            commandBufferInfoCount = 1,
            pCommandBufferInfos = &info,
            signalSemaphoreInfoCount = 1,
            pSignalSemaphoreInfos = &signal,
        };
        var result = _device.QueueSubmit2(compute.Queue, 1, &submit, default);
        if (result != VkResult.Success)
        {
            ThrowIfValidationFailed();
            result.CheckResult();
        }
        _computeCommands!.Submitted(value);
        AsyncSubmissions++;
        if (_journaling) CommitJournal();
        return value;
    }

    /// <summary>Whether the pass whose uses were just gathered touches anything an unjoined async pass used.</summary>
    private bool TouchesAsyncWork()
    {
        if (_asyncResources.Count == 0 || _inAsync) return false;
        foreach (var buffer in _passBuffers)
            if (_asyncResources.Contains(buffer)) return true;
        foreach (var view in _passViews)
            if (_asyncResources.Contains(view.Texture)) return true;
        foreach (var structure in _passStructures)
            if (_asyncResources.Contains(structure)) return true;
        return false;
    }

    /// <summary>Submits the graphics segment recorded so far and opens one that waits for the async work.</summary>
    private void JoinAsync(ref VkCommandBuffer cmd)
    {
        _device.Api.vkEndCommandBuffer(cmd).CheckResult();
        SubmitSegment(cmd, default);
        JoinAsyncWork();
        cmd = _graphicsCommands.Begin(_graphics);
    }

    /// <summary>Makes the next graphics submission wait for every async pass submitted so far.</summary>
    private void JoinAsyncWork()
    {
        if (_asyncUnjoined == 0) return;
        _asyncWaitValue = Math.Max(_asyncWaitValue, _asyncUnjoined);
        _asyncUnjoined = 0;
        _asyncResources.Clear();
    }

    private void Execute(in RenderCommandStream stream, ref VkCommandBuffer cmd, ViewResource? backbuffer, bool timed)
    {
        var commands = stream.Commands.Span;
        var passes = stream.Passes.Span;
        var names = stream.PassNames;
        var api = _device.Api;
        var passOrdinal = 0;
        var labelled = false;
        try
        {
            for (var i = 0; i < commands.Length; i++)
            {
                ref readonly var command = ref commands[i];
                switch (command.Kind)
                {
                    case RenderCommandKind.BeginPass:
                    {
                        BeginRenderPass(ref cmd, passes[command.BeginPass.PassIndex], backbuffer, commands, i + 1, names, passOrdinal,
                            timed, out labelled);
                        break;
                    }
                    case RenderCommandKind.EndPass:
                        _device.CmdEndRendering(cmd);
                        WriteTimestamp(cmd, timed, passOrdinal, begin: false);
                        passOrdinal++;
                        EndLabel(cmd, ref labelled);
                        break;
                    case RenderCommandKind.BeginComputePass:
                        if (command.BeginComputePass.Async && CanRunAsync(commands, i + 1)) BeginAsync(ref cmd);
                        labelled = BeginLabel(cmd, names, passOrdinal);
                        WriteTimestamp(cmd, timed, passOrdinal, begin: true);
                        ResetBindings();
                        break;
                    case RenderCommandKind.EndComputePass:
                        WriteTimestamp(cmd, timed, passOrdinal, begin: false);
                        passOrdinal++;
                        EndLabel(cmd, ref labelled);
                        if (_inAsync) EndAsync(ref cmd);
                        break;
                    case RenderCommandKind.HostPass:
                    {
                        var host = stream.HostPasses.Span[command.HostPass.CallbackIndex];
                        var target = host.Target.IsValid ? ResolveView(host.Target)
                            : backbuffer ?? throw new InvalidOperationException("SubmitOffscreen host callbacks require an explicit target.");
                        // A host callback may record against anything, so it waits for all async work.
                        if (_asyncUnjoined != 0) JoinAsync(ref cmd);
                        labelled = BeginLabel(cmd, names, passOrdinal);
                        if (timed) _hostTimingSlots[_timingPool].Add(passOrdinal);
                        WriteTimestamp(cmd, timed, passOrdinal, begin: true);
                        RunHostPass(cmd, host, target);
                        WriteTimestamp(cmd, timed, passOrdinal, begin: false);
                        passOrdinal++;
                        EndLabel(cmd, ref labelled);
                        break;
                    }
                    case RenderCommandKind.SetPipeline:
                        BindPipeline(cmd, ResolveRenderPipeline(command.SetPipeline.Pipeline));
                        break;
                    case RenderCommandKind.SetComputePipeline:
                        BindPipeline(cmd, ResolveComputePipeline(command.SetComputePipeline.Pipeline));
                        break;
                    case RenderCommandKind.SetRayTracingPipeline:
                        BindPipeline(cmd, ResolveRayTracingPipeline(command.SetRayTracingPipeline.Pipeline));
                        break;
                    case RenderCommandKind.SetBindGroup:
                    {
                        var p = command.SetBindGroup;
                        ref var slot = ref _bound[p.GroupIndex];
                        slot.Group = ResolveBindGroup(p.Group);
                        slot.DynamicOffset = p.DynamicOffset;
                        slot.HasOffset = p.HasDynamicOffset;
                        _dirtySets |= 1u << (int)p.GroupIndex;
                        break;
                    }
                    case RenderCommandKind.SetVertexBuffer:
                    {
                        var p = command.SetVertexBuffer;
                        var buffer = ResolveBuffer(p.Buffer).Buffer;
                        var offset = p.Offset;
                        api.vkCmdBindVertexBuffers(cmd, p.Slot, 1, &buffer, &offset);
                        break;
                    }
                    case RenderCommandKind.SetIndexBuffer:
                    {
                        var p = command.SetIndexBuffer;
                        api.vkCmdBindIndexBuffer(cmd, ResolveBuffer(p.Buffer).Buffer, p.Offset, VulkanFormats.ToVk(p.Format));
                        break;
                    }
                    case RenderCommandKind.Draw:
                    {
                        FlushBindings(cmd);
                        var d = command.Draw;
                        api.vkCmdDraw(cmd, d.VertexCount, d.InstanceCount, d.FirstVertex, d.FirstInstance);
                        break;
                    }
                    case RenderCommandKind.DrawIndexed:
                    {
                        FlushBindings(cmd);
                        var d = command.DrawIndexed;
                        api.vkCmdDrawIndexed(cmd, d.IndexCount, d.InstanceCount, d.FirstIndex, d.BaseVertex, d.FirstInstance);
                        break;
                    }
                    case RenderCommandKind.DrawIndexedIndirect:
                    {
                        FlushBindings(cmd);
                        var d = command.DrawIndexedIndirect;
                        api.vkCmdDrawIndexedIndirect(cmd, ResolveBuffer(d.Buffer).Buffer, d.Offset, 1, 20);
                        break;
                    }
                    case RenderCommandKind.MultiDrawIndexedIndirect:
                    {
                        if (!SupportsMultiDrawIndirect)
                            throw new NotSupportedException("Multi-draw indirect is disabled on this renderer; check SupportsMultiDrawIndirect.");
                        FlushBindings(cmd);
                        var d = command.MultiDrawIndexedIndirect;
                        api.vkCmdDrawIndexedIndirect(cmd, ResolveBuffer(d.Buffer).Buffer, d.Offset, d.DrawCount, 20);
                        break;
                    }
                    case RenderCommandKind.MultiDrawIndexedIndirectCount:
                    {
                        if (!SupportsMultiDrawIndirectCount)
                            throw new NotSupportedException("Indirect count draws are disabled on this renderer; check SupportsMultiDrawIndirectCount.");
                        FlushBindings(cmd);
                        var d = command.MultiDrawIndexedIndirectCount;
                        api.vkCmdDrawIndexedIndirectCount(cmd, ResolveBuffer(d.Buffer).Buffer, d.Offset, ResolveBuffer(d.CountBuffer).Buffer,
                            d.CountOffset, d.MaxDrawCount, 20);
                        break;
                    }
                    case RenderCommandKind.DrawMeshTasks:
                    {
                        if (!SupportsMeshShaders) throw new NotSupportedException("This device has no mesh shaders; check SupportsMeshShaders.");
                        FlushBindings(cmd);
                        var d = command.DrawMeshTasks;
                        api.vkCmdDrawMeshTasksEXT(cmd, d.GroupCountX, d.GroupCountY, d.GroupCountZ);
                        break;
                    }
                    case RenderCommandKind.SetViewport:
                    {
                        var v = command.SetViewport;
                        var viewport = new VkViewport { x = v.X, y = v.Y + v.Height, width = v.Width, height = -v.Height, minDepth = v.MinDepth, maxDepth = v.MaxDepth };
                        api.vkCmdSetViewport(cmd, 0, 1, &viewport);
                        break;
                    }
                    case RenderCommandKind.SetScissorRect:
                    {
                        var s = command.SetScissorRect;
                        var rect = new VkRect2D { offset = new VkOffset2D { x = (int)s.X, y = (int)s.Y }, extent = new VkExtent2D { width = s.Width, height = s.Height } };
                        api.vkCmdSetScissor(cmd, 0, 1, &rect);
                        break;
                    }
                    case RenderCommandKind.Dispatch:
                    {
                        PrepareDispatch(ref cmd, ShaderStage.Compute);
                        var d = command.Dispatch;
                        api.vkCmdDispatch(cmd, d.WorkgroupCountX, d.WorkgroupCountY, d.WorkgroupCountZ);
                        break;
                    }
                    case RenderCommandKind.TraceRays:
                    {
                        PrepareDispatch(ref cmd, RayTracingStages);
                        TraceRays(cmd, command.TraceRays);
                        break;
                    }
                    default:
                        throw new InvalidOperationException($"Unknown RenderCommandKind '{command.Kind}'.");
                }
            }
        }
        finally
        {
            ResetBindings();
            _pipeline = null;
        }
    }

    // -------- Bindings --------

    private void ResetBindings()
    {
        for (var i = 0; i < _bound.Length; i++) _bound[i] = default;
        _dirtySets = 0;
        _boundLayout = default;
    }

    private void BindPipeline(VkCommandBuffer cmd, PipelineResource pipeline)
    {
        _device.Api.vkCmdBindPipeline(cmd, pipeline.BindPoint, pipeline.Pipeline);
        _pipeline = pipeline;
        if (pipeline.Layout.Handle != _boundLayout.Handle)
        {
            _boundLayout = pipeline.Layout;
            for (var i = 0; i < _bound.Length; i++)
                if (_bound[i].Group is not null) _dirtySets |= 1u << i;
        }
    }

    /// <summary>Binds the groups set since the last draw that the current pipeline's layout has room for.</summary>
    /// <remarks>A group whose layout differs from the pipeline's at that index is one the pipeline never reads (an
    /// empty gap, as WebGPU allows), so it is left unbound rather than bound against an incompatible layout.</remarks>
    private void FlushBindings(VkCommandBuffer cmd)
    {
        if (_dirtySets == 0 || _pipeline is not { } pipeline) return;
        var sets = pipeline.SetLayouts;
        for (var i = 0; i < sets.Length; i++)
        {
            if ((_dirtySets & (1u << i)) == 0) continue;
            ref var slot = ref _bound[i];
            if (slot.Group is not { } group || group.Layout.Handle != sets[i].Handle) continue;
            var set = group.Set;
            var offset = slot.DynamicOffset;
            _device.Api.vkCmdBindDescriptorSets(cmd, pipeline.BindPoint, pipeline.Layout, (uint)i, 1, &set, slot.HasOffset ? 1u : 0u, &offset);
            _dirtySets &= ~(1u << i);
        }
    }

    private void PrepareDispatch(ref VkCommandBuffer cmd, ShaderStage stages)
    {
        BeginUsage();
        if (_pipeline is { } pipeline)
        {
            for (var i = 0; i < pipeline.SetLayouts.Length && i < _bound.Length; i++)
            {
                if (_bound[i].Group is { } group && group.Layout.Handle == pipeline.SetLayouts[i].Handle) UseGroup(group, stages);
            }
            // Without VK_KHR_ray_tracing_maintenance1 a binding table read is a shader read in the ray-tracing stage.
            if (pipeline.BindingTable is { } table)
                UseBuffer(table.Buffer, VkPipelineStageFlags2.RayTracingShaderKHR, VkAccessFlags2.ShaderRead, false);
        }
        if (TouchesAsyncWork())
        {
            // A new command buffer has nothing bound, so the pipeline and every group are bound again after the join.
            JoinAsync(ref cmd);
            if (_pipeline is { } rebind) _device.Api.vkCmdBindPipeline(cmd, rebind.BindPoint, rebind.Pipeline);
            for (var i = 0; i < _bound.Length; i++)
                if (_bound[i].Group is not null) _dirtySets |= 1u << i;
        }
        EmitBarriers(cmd);
        FlushBindings(cmd);
    }

    // -------- Render passes --------

    // The current pass's color attachments, reused from pass to pass.
    private readonly ViewResource?[] _passColors = new ViewResource?[RenderPassDesc.MaxColorAttachments];

    private void BeginRenderPass(ref VkCommandBuffer cmd, in RenderPassDesc pass, ViewResource? backbuffer, ReadOnlySpan<RenderCommand> commands,
        int start, IReadOnlyList<string>? names, int ordinal, bool timed, out bool labelled)
    {
        ResetBindings();
        BeginUsage();
        // Every color attachment: the backbuffer where ColorView is unset, otherwise that view.
        // A copy, so the count-aware indexer can be read from a readonly reference.
        var attachments = pass;
        var colorCount = attachments.ColorAttachmentCount;
        var colors = _passColors;
        for (var slot = 0; slot < colorCount; slot++)
        {
            var src = attachments[slot];
            if (src.ResolveView.IsValid)
                throw new NotSupportedException("This backend draws one sample per pixel and resolves nothing; check IRenderer.SupportsMultisampling.");
            var view = src.ColorView.IsValid
                ? ResolveView(src.ColorView)
                : backbuffer ?? throw new InvalidOperationException("SubmitOffscreen streams must render only into explicit ColorView targets.");
            colors[slot] = view;
            UseView(view, VkPipelineStageFlags2.ColorAttachmentOutput,
                VkAccessFlags2.ColorAttachmentRead | VkAccessFlags2.ColorAttachmentWrite, true, VkImageLayout.AttachmentOptimal);
        }
        var color = colorCount > 0 ? colors[0] : null;

        ViewResource? depth = null;
        if (pass.Depth is { } d)
        {
            depth = d.DepthView.IsValid ? ResolveView(d.DepthView) : ResolveTexture(d.DepthTexture).Default!;
            UseView(depth, VkPipelineStageFlags2.EarlyFragmentTests | VkPipelineStageFlags2.LateFragmentTests,
                VkAccessFlags2.DepthStencilAttachmentRead | VkAccessFlags2.DepthStencilAttachmentWrite, true, VkImageLayout.AttachmentOptimal);
        }

        for (var i = start; i < commands.Length && commands[i].Kind != RenderCommandKind.EndPass; i++)
        {
            ref readonly var command = ref commands[i];
            switch (command.Kind)
            {
                case RenderCommandKind.SetBindGroup:
                    UseGroup(ResolveBindGroup(command.SetBindGroup.Group), RasterStages);
                    break;
                case RenderCommandKind.SetVertexBuffer:
                    UseBuffer(ResolveBuffer(command.SetVertexBuffer.Buffer), VkPipelineStageFlags2.VertexAttributeInput, VkAccessFlags2.VertexAttributeRead, false);
                    break;
                case RenderCommandKind.SetIndexBuffer:
                    UseBuffer(ResolveBuffer(command.SetIndexBuffer.Buffer), VkPipelineStageFlags2.IndexInput, VkAccessFlags2.IndexRead, false);
                    break;
                case RenderCommandKind.DrawIndexedIndirect:
                    UseBuffer(ResolveBuffer(command.DrawIndexedIndirect.Buffer), VkPipelineStageFlags2.DrawIndirect, VkAccessFlags2.IndirectCommandRead, false);
                    break;
                case RenderCommandKind.MultiDrawIndexedIndirect:
                    UseBuffer(ResolveBuffer(command.MultiDrawIndexedIndirect.Buffer), VkPipelineStageFlags2.DrawIndirect, VkAccessFlags2.IndirectCommandRead, false);
                    break;
                case RenderCommandKind.MultiDrawIndexedIndirectCount:
                    UseBuffer(ResolveBuffer(command.MultiDrawIndexedIndirectCount.Buffer), VkPipelineStageFlags2.DrawIndirect, VkAccessFlags2.IndirectCommandRead, false);
                    UseBuffer(ResolveBuffer(command.MultiDrawIndexedIndirectCount.CountBuffer), VkPipelineStageFlags2.DrawIndirect, VkAccessFlags2.IndirectCommandRead, false);
                    break;
            }
        }
        if (TouchesAsyncWork()) JoinAsync(ref cmd);
        labelled = BeginLabel(cmd, names, ordinal);
        WriteTimestamp(cmd, timed, ordinal, begin: true);
        EmitBarriers(cmd);

        var reference = color ?? depth ?? throw new InvalidOperationException("A render pass needs a color or depth attachment.");
        var width = Math.Max(1, reference.Texture.Width >> (int)reference.BaseMip);
        var height = Math.Max(1, reference.Texture.Height >> (int)reference.BaseMip);
        var colorInfos = stackalloc VkRenderingAttachmentInfo[RenderPassDesc.MaxColorAttachments];
        for (var slot = 0; slot < colorCount; slot++)
        {
            var src = attachments[slot];
            colorInfos[slot] = new VkRenderingAttachmentInfo
            {
                imageView = colors[slot]!.View,
                imageLayout = VkImageLayout.AttachmentOptimal,
                loadOp = src.Load == LoadOp.Clear ? VkAttachmentLoadOp.Clear : VkAttachmentLoadOp.Load,
                storeOp = src.Store == StoreOp.Store ? VkAttachmentStoreOp.Store : VkAttachmentStoreOp.DontCare,
                clearValue = new VkClearValue(src.ClearValue.R, src.ClearValue.G, src.ClearValue.B, src.ClearValue.A),
            };
        }
        var depthInfo = default(VkRenderingAttachmentInfo);
        if (depth is not null && pass.Depth is { } dd)
        {
            depthInfo = new VkRenderingAttachmentInfo
            {
                imageView = depth.View,
                imageLayout = VkImageLayout.AttachmentOptimal,
                loadOp = dd.DepthLoad == LoadOp.Clear ? VkAttachmentLoadOp.Clear : VkAttachmentLoadOp.Load,
                storeOp = dd.DepthStore == StoreOp.Store ? VkAttachmentStoreOp.Store : VkAttachmentStoreOp.DontCare,
                clearValue = new VkClearValue(dd.ClearDepth, 0),
            };
        }
        var rendering = new VkRenderingInfo
        {
            renderArea = new VkRect2D { extent = new VkExtent2D { width = width, height = height } },
            layerCount = 1,
            colorAttachmentCount = (uint)colorCount,
            pColorAttachments = colorCount == 0 ? null : colorInfos,
            pDepthAttachment = depth is null ? null : &depthInfo,
        };
        _device.CmdBeginRendering(cmd, &rendering);
        var viewport = new VkViewport { x = 0, y = height, width = width, height = -(float)height, minDepth = 0, maxDepth = 1 };
        _device.Api.vkCmdSetViewport(cmd, 0, 1, &viewport);
        var scissor = new VkRect2D { extent = new VkExtent2D { width = width, height = height } };
        _device.Api.vkCmdSetScissor(cmd, 0, 1, &scissor);
    }

    private void RunHostPass(VkCommandBuffer cmd, HostPassInvocation host, ViewResource target)
    {
        if (host.Callback is not VulkanHostPass callback)
            throw new NotSupportedException("Host callback does not support Vulkan.");
        FullBarrier(cmd);
        BeginUsage();
        UseView(target, VkPipelineStageFlags2.ColorAttachmentOutput,
            VkAccessFlags2.ColorAttachmentRead | VkAccessFlags2.ColorAttachmentWrite, true, VkImageLayout.ColorAttachmentOptimal);
        EmitBarriers(cmd);
        var texture = target.Texture;
        callback.Record(new VulkanHostPassContext(NativeHandles, cmd, texture.Image, target.View, texture.Format,
            Math.Max(1, texture.Width >> (int)target.BaseMip), Math.Max(1, texture.Height >> (int)target.BaseMip)));
        FullBarrier(cmd);
        ResetBindings();
        _pipeline = null;
    }

    private void FullBarrier(VkCommandBuffer cmd)
    {
        var barrier = new VkMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.AllCommands,
            srcAccessMask = VkAccessFlags2.MemoryWrite,
            dstStageMask = VkPipelineStageFlags2.AllCommands,
            dstAccessMask = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
        };
        var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
        _device.CmdPipelineBarrier2(cmd, &dependency);
    }

    private void TransitionForPresent(VkCommandBuffer cmd, ViewResource backbuffer)
    {
        Journal(backbuffer.Texture);
        ref var state = ref backbuffer.Texture.States[0];
        var barrier = new VkImageMemoryBarrier2
        {
            srcStageMask = state.WriteStages | state.ReadStages | VkPipelineStageFlags2.ColorAttachmentOutput,
            srcAccessMask = state.WriteAccess,
            dstStageMask = VkPipelineStageFlags2.None,
            dstAccessMask = VkAccessFlags2.None,
            oldLayout = state.Layout,
            newLayout = VkImageLayout.PresentSrcKHR,
            srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            image = backbuffer.Texture.Image,
            subresourceRange = new VkImageSubresourceRange { aspectMask = VkImageAspectFlags.Color, levelCount = 1, layerCount = 1 },
        };
        var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
        _device.CmdPipelineBarrier2(cmd, &dependency);
        state = default;
        state.Layout = VkImageLayout.PresentSrcKHR;
    }

    // -------- Barriers --------

    private void BeginUsage()
    {
        _passStamp++;
        _passBuffers.Clear();
        _passViews.Clear();
        _passStructures.Clear();
    }

    private void UseGroup(BindGroupResource group, ShaderStage passStages)
    {
        if (group.PassStamp == _passStamp) return;
        group.PassStamp = _passStamp;
        foreach (var use in group.Uses)
        {
            var stages = VulkanFormats.PipelineStages(use.Visibility & passStages);
            if (stages == VkPipelineStageFlags2.None) continue;
            if (use.Buffer is { } buffer) UseBuffer(buffer, stages, use.Access, use.Writes);
            else if (use.View is { } view) UseView(view, stages, use.Access, use.Writes, use.Layout);
            else if (use.Structure is { } structure) UseStructure(structure, stages);
        }
    }

    private void UseBuffer(BufferResource buffer, VkPipelineStageFlags2 stages, VkAccessFlags2 access, bool writes)
    {
        if (buffer.Released) throw new StaleHandleException("A submitted stream uses a buffer that was already destroyed.");
        if (buffer.PassStamp != _passStamp)
        {
            Journal(buffer);
            buffer.PassStamp = _passStamp;
            buffer.PassStages = stages;
            buffer.PassAccess = access;
            buffer.PassWrites = writes;
            _passBuffers.Add(buffer);
            return;
        }
        buffer.PassStages |= stages;
        buffer.PassAccess |= access;
        buffer.PassWrites |= writes;
    }

    private void UseView(ViewResource view, VkPipelineStageFlags2 stages, VkAccessFlags2 access, bool writes, VkImageLayout layout)
    {
        if (view.Texture.Released) throw new StaleHandleException("A submitted stream uses a texture that was already destroyed.");
        if (view.PassStamp != _passStamp)
        {
            Journal(view.Texture);
            view.PassStamp = _passStamp;
            view.PassStages = stages;
            view.PassAccess = access;
            view.PassWrites = writes;
            view.PassLayout = layout;
            _passViews.Add(view);
            return;
        }
        view.PassStages |= stages;
        view.PassAccess |= access;
        view.PassWrites |= writes;
        if (layout == VkImageLayout.General) view.PassLayout = layout;
    }

    private void UseStructure(AccelerationStructureResource structure, VkPipelineStageFlags2 stages)
    {
        if (structure.PassStamp == _passStamp) return;
        structure.PassStamp = _passStamp;
        Journal(structure);
        _passStructures.Add(structure);
        ref var state = ref structure.State;
        if (state.WriteStages != VkPipelineStageFlags2.None && (stages & ~state.VisibleStages) != 0)
        {
            AddMemoryBarrier(state.WriteStages, state.WriteAccess, stages, VkAccessFlags2.AccelerationStructureReadKHR);
            state.VisibleStages |= stages;
        }
        state.ReadStages |= stages;
    }

    private void EmitBarriers(VkCommandBuffer cmd)
    {
        foreach (var buffer in _passBuffers) BufferBarrier(ref buffer.State, buffer.PassStages, buffer.PassAccess, buffer.PassWrites);
        foreach (var view in _passViews) ViewBarriers(view);
        if (_memoryBarrier.srcStageMask == VkPipelineStageFlags2.None && _memoryBarrier.dstStageMask == VkPipelineStageFlags2.None
            && _imageBarrierCount == 0) return;

        var memory = _memoryBarrier;
        fixed (VkImageMemoryBarrier2* images = _imageBarriers)
        {
            var hasMemory = memory.dstStageMask != VkPipelineStageFlags2.None;
            var dependency = new VkDependencyInfo
            {
                memoryBarrierCount = hasMemory ? 1u : 0u,
                pMemoryBarriers = &memory,
                imageMemoryBarrierCount = (uint)_imageBarrierCount,
                pImageMemoryBarriers = images,
            };
            _device.CmdPipelineBarrier2(cmd, &dependency);
        }
        _memoryBarrier = new VkMemoryBarrier2();
        _imageBarrierCount = 0;
    }

    private void AddMemoryBarrier(VkPipelineStageFlags2 srcStages, VkAccessFlags2 srcAccess, VkPipelineStageFlags2 dstStages, VkAccessFlags2 dstAccess)
    {
        if (_memoryBarrier.sType == 0) _memoryBarrier = new VkMemoryBarrier2();
        _memoryBarrier.srcStageMask |= srcStages;
        _memoryBarrier.srcAccessMask |= srcAccess;
        _memoryBarrier.dstStageMask |= dstStages;
        _memoryBarrier.dstAccessMask |= dstAccess;
    }

    private void BufferBarrier(ref HazardState state, VkPipelineStageFlags2 stages, VkAccessFlags2 access, bool writes)
    {
        if (writes)
        {
            if (state.WriteStages != VkPipelineStageFlags2.None || state.ReadStages != VkPipelineStageFlags2.None)
                AddMemoryBarrier(state.WriteStages | state.ReadStages, state.WriteAccess, stages, access);
            state.WriteStages = stages;
            state.WriteAccess = WriteAccessOf(access);
            state.ReadStages = VkPipelineStageFlags2.None;
            state.VisibleStages = VkPipelineStageFlags2.None;
            return;
        }
        if (state.WriteStages != VkPipelineStageFlags2.None && (stages & ~state.VisibleStages) != 0)
        {
            AddMemoryBarrier(state.WriteStages, state.WriteAccess, stages, access);
            state.VisibleStages |= stages;
        }
        state.ReadStages |= stages;
    }

    private static VkAccessFlags2 WriteAccessOf(VkAccessFlags2 access) => access & (VkAccessFlags2.ShaderStorageWrite
        | VkAccessFlags2.ColorAttachmentWrite | VkAccessFlags2.DepthStencilAttachmentWrite | VkAccessFlags2.TransferWrite
        | VkAccessFlags2.AccelerationStructureWriteKHR | VkAccessFlags2.ShaderWrite | VkAccessFlags2.MemoryWrite);

    private void ViewBarriers(ViewResource view)
    {
        var texture = view.Texture;
        var aspect = texture.Aspect;
        for (var layer = view.BaseLayer; layer < view.BaseLayer + view.LayerCount; layer++)
        {
            var runStart = view.BaseMip;
            var end = view.BaseMip + view.MipCount;
            while (runStart < end)
            {
                ref var first = ref texture.StateOf(runStart, layer);
                var runEnd = runStart + 1;
                while (runEnd < end && Same(in texture.StateOf(runEnd, layer), in first)) runEnd++;
                ImageBarrier(texture, aspect, runStart, runEnd - runStart, layer, view.PassStages, view.PassAccess, view.PassWrites, view.PassLayout);
                for (var mip = runStart; mip < runEnd; mip++) texture.StateOf(mip, layer) = texture.StateOf(runStart, layer);
                runStart = runEnd;
            }
        }
    }

    private static bool Same(in HazardState a, in HazardState b) =>
        a.Layout == b.Layout && a.WriteStages == b.WriteStages && a.WriteAccess == b.WriteAccess && a.ReadStages == b.ReadStages
        && a.VisibleStages == b.VisibleStages;

    /// <summary>Applies one usage to the run of mips that start at <paramref name="mip"/>, which share one state.</summary>
    private void ImageBarrier(TextureResource texture, VkImageAspectFlags aspect, uint mip, uint mips, uint layer,
        VkPipelineStageFlags2 stages, VkAccessFlags2 access, bool writes, VkImageLayout layout)
    {
        ref var state = ref texture.StateOf(mip, layer);
        if (state.Layout != layout)
        {
            AddImageBarrier(texture.Image, aspect, mip, mips, layer, state.WriteStages | state.ReadStages, state.WriteAccess, stages, access, state.Layout, layout);
            state.Layout = layout;
            state.WriteStages = stages;
            state.WriteAccess = writes ? WriteAccessOf(access) : VkAccessFlags2.None;
            state.ReadStages = writes ? VkPipelineStageFlags2.None : stages;
            state.VisibleStages = stages;
            return;
        }
        if (writes)
        {
            if (state.WriteStages != VkPipelineStageFlags2.None || state.ReadStages != VkPipelineStageFlags2.None)
                AddImageBarrier(texture.Image, aspect, mip, mips, layer, state.WriteStages | state.ReadStages, state.WriteAccess, stages, access, layout, layout);
            state.WriteStages = stages;
            state.WriteAccess = WriteAccessOf(access);
            state.ReadStages = VkPipelineStageFlags2.None;
            state.VisibleStages = VkPipelineStageFlags2.None;
            return;
        }
        if (state.WriteStages != VkPipelineStageFlags2.None && (stages & ~state.VisibleStages) != 0)
        {
            AddImageBarrier(texture.Image, aspect, mip, mips, layer, state.WriteStages, state.WriteAccess, stages, access, layout, layout);
            state.VisibleStages |= stages;
        }
        state.ReadStages |= stages;
    }

    private void AddImageBarrier(VkImage image, VkImageAspectFlags aspect, uint mip, uint mips, uint layer,
        VkPipelineStageFlags2 srcStages, VkAccessFlags2 srcAccess, VkPipelineStageFlags2 dstStages, VkAccessFlags2 dstAccess,
        VkImageLayout oldLayout, VkImageLayout newLayout)
    {
        if (_imageBarrierCount == _imageBarriers.Length) Array.Resize(ref _imageBarriers, _imageBarriers.Length * 2);
        _imageBarriers[_imageBarrierCount++] = new VkImageMemoryBarrier2
        {
            srcStageMask = srcStages,
            srcAccessMask = srcAccess,
            dstStageMask = dstStages,
            dstAccessMask = dstAccess,
            oldLayout = oldLayout,
            newLayout = newLayout,
            srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
            image = image,
            subresourceRange = new VkImageSubresourceRange
            {
                aspectMask = aspect,
                baseMipLevel = mip,
                levelCount = mips,
                baseArrayLayer = layer,
                layerCount = 1,
            },
        };
    }

    // -------- Labels --------

    private bool BeginLabel(VkCommandBuffer cmd, IReadOnlyList<string>? names, int ordinal)
    {
        if (!_device.Features.DebugLabels || names is null || ordinal >= names.Count) return false;
        var name = names[ordinal];
        if (!_labels.TryGetValue(name, out var bytes))
        {
            bytes = new byte[System.Text.Encoding.UTF8.GetByteCount(name) + 1];
            System.Text.Encoding.UTF8.GetBytes(name, bytes);
            _labels.Add(name, bytes);
        }
        fixed (byte* text = bytes)
        {
            var label = new VkDebugUtilsLabelEXT { pLabelName = text };
            _device.InstanceApi.vkCmdBeginDebugUtilsLabelEXT(cmd, &label);
        }
        return true;
    }

    private void EndLabel(VkCommandBuffer cmd, ref bool labelled)
    {
        if (!labelled) return;
        _device.InstanceApi.vkCmdEndDebugUtilsLabelEXT(cmd);
        labelled = false;
    }
}
