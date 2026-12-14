using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Paradise.Rendering.Vulkan.Internal;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace Paradise.Rendering.Vulkan;

public sealed unsafe partial class VulkanRenderer
{
    public AccelerationStructureHandle CreateBottomLevelAccelerationStructure(in BottomLevelAccelerationStructureDesc desc)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        RequireAccelerationStructures();
        var vertices = ResolveBuffer(desc.VertexBuffer);
        var indices = ResolveBuffer(desc.IndexBuffer);
        if (vertices.DeviceAddress == 0 || indices.DeviceAddress == 0)
            throw new InvalidOperationException("Acceleration-structure inputs need Vertex, Index or Storage usage.");
        var triangles = desc.IndexCount / 3;
        var geometry = new VkAccelerationStructureGeometryKHR
        {
            geometryType = VkGeometryTypeKHR.Triangles,
            flags = desc.Opaque ? VkGeometryFlagsKHR.Opaque : VkGeometryFlagsKHR.None,
        };
        geometry.geometry.triangles = new VkAccelerationStructureGeometryTrianglesDataKHR
        {
            vertexFormat = VkFormat.R32G32B32Sfloat,
            vertexStride = desc.VertexStride,
            maxVertex = Math.Max(1, desc.VertexCount) - 1,
            indexType = VulkanFormats.ToVk(desc.IndexFormat),
        };
        geometry.geometry.triangles.vertexData.deviceAddress = vertices.DeviceAddress + desc.VertexOffset;
        geometry.geometry.triangles.indexData.deviceAddress = indices.DeviceAddress + desc.IndexOffset;
        var build = new VkAccelerationStructureBuildGeometryInfoKHR
        {
            type = VkAccelerationStructureTypeKHR.BottomLevel,
            flags = VkBuildAccelerationStructureFlagsKHR.PreferFastTrace,
            mode = VkBuildAccelerationStructureModeKHR.Build,
            geometryCount = 1,
            pGeometries = &geometry,
        };
        var structure = CreateStructure(desc.Name, &build, triangles, VkAccelerationStructureTypeKHR.BottomLevel);
        build.dstAccelerationStructure = structure.Structure;

        var commands = BeginUploads();
        BeginUsage();
        UseBuffer(vertices, VkPipelineStageFlags2.AccelerationStructureBuildKHR, VkAccessFlags2.ShaderRead, false);
        UseBuffer(indices, VkPipelineStageFlags2.AccelerationStructureBuildKHR, VkAccessFlags2.ShaderRead, false);
        EmitBarriers(commands);
        var scratch = CreateScratch(structure.ScratchSize);
        build.scratchData.deviceAddress = Align(scratch.DeviceAddress, _device.Features.MinAccelerationStructureScratchOffsetAlignment);
        var range = new VkAccelerationStructureBuildRangeInfoKHR { primitiveCount = triangles };
        var pRange = &range;
        _device.Api.vkCmdBuildAccelerationStructuresKHR(commands, 1, &build, &pRange);
        structure.State.WriteStages = VkPipelineStageFlags2.AccelerationStructureBuildKHR;
        structure.State.WriteAccess = VkAccessFlags2.AccelerationStructureWriteKHR;
        structure.State.VisibleStages = VkPipelineStageFlags2.None;
        ReleaseBuffer(scratch, _graphics.Next);
        vertices.LastBatch = _uploadBatch;
        indices.LastBatch = _uploadBatch;
        structure.Storage.LastBatch = _uploadBatch;
        var (index, generation) = _accelerationStructures.Add(structure);
        return new AccelerationStructureHandle(index, generation);
    }

    public AccelerationStructureHandle CreateTopLevelAccelerationStructure(string? name, uint maxInstances)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        RequireAccelerationStructures();
        maxInstances = Math.Max(1, maxInstances);
        var geometry = new VkAccelerationStructureGeometryKHR { geometryType = VkGeometryTypeKHR.Instances };
        geometry.geometry.instances = new VkAccelerationStructureGeometryInstancesDataKHR();
        var build = new VkAccelerationStructureBuildGeometryInfoKHR
        {
            type = VkAccelerationStructureTypeKHR.TopLevel,
            flags = VkBuildAccelerationStructureFlagsKHR.PreferFastTrace,
            mode = VkBuildAccelerationStructureModeKHR.Build,
            geometryCount = 1,
            pGeometries = &geometry,
        };
        var structure = CreateStructure(name, &build, maxInstances, VkAccelerationStructureTypeKHR.TopLevel);
        structure.TopLevel = true;
        structure.MaxInstances = maxInstances;
        structure.Scratch = CreateScratch(structure.ScratchSize);
        var (index, generation) = _accelerationStructures.Add(structure);
        return new AccelerationStructureHandle(index, generation);
    }

    public void BuildTopLevelAccelerationStructure(AccelerationStructureHandle topLevel, ReadOnlySpan<AccelerationStructureInstanceDesc> instances)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var structure = ResolveAccelerationStructure(topLevel);
        if (!structure.TopLevel) throw new ArgumentException("The handle names a bottom-level acceleration structure.", nameof(topLevel));
        if ((uint)instances.Length > structure.MaxInstances)
            throw new ArgumentOutOfRangeException(nameof(instances), $"{instances.Length} instances exceed the structure's {structure.MaxInstances}.");

        var commands = BeginUploads();
        var size = (ulong)Math.Max(1, instances.Length) * (ulong)sizeof(VkAccelerationStructureInstanceKHR);
        var (chunk, offset) = _staging.Allocate(size, 16, _graphics);
        var target = (VkAccelerationStructureInstanceKHR*)(chunk.Mapped + offset);
        BeginUsage();
        for (var i = 0; i < instances.Length; i++)
        {
            ref readonly var instance = ref instances[i];
            var bottom = ResolveAccelerationStructure(instance.BottomLevel);
            if (bottom.TopLevel) throw new ArgumentException($"Instance {i} names a top-level structure.", nameof(instances));
            UseStructure(bottom, VkPipelineStageFlags2.AccelerationStructureBuildKHR);
            var m = instance.Transform;
            var native = new VkAccelerationStructureInstanceKHR
            {
                transform = new VkTransformMatrixKHR(m.M11, m.M21, m.M31, m.M41, m.M12, m.M22, m.M32, m.M42, m.M13, m.M23, m.M33, m.M43),
                accelerationStructureReference = bottom.DeviceAddress,
            };
            native.instanceCustomIndex = instance.InstanceId;
            native.mask = instance.Mask;
            native.instanceShaderBindingTableRecordOffset = 0;
            native.flags = VkGeometryInstanceFlagsKHR.TriangleFacingCullDisable
                | (instance.Opaque ? VkGeometryInstanceFlagsKHR.ForceOpaque : VkGeometryInstanceFlagsKHR.None);
            target[i] = native;
        }
        Vma.vmaFlushAllocation(_device.Allocator, chunk.Allocation, offset, size);
        // A rebuild before the uploads are submitted overwrites the structure and its scratch the last build used.
        ref var own = ref structure.State;
        if (own.WriteStages != VkPipelineStageFlags2.None || own.ReadStages != VkPipelineStageFlags2.None)
        {
            AddMemoryBarrier(own.WriteStages | own.ReadStages, own.WriteAccess, VkPipelineStageFlags2.AccelerationStructureBuildKHR,
                VkAccessFlags2.AccelerationStructureReadKHR | VkAccessFlags2.AccelerationStructureWriteKHR);
        }
        EmitBarriers(commands);

        var geometry = new VkAccelerationStructureGeometryKHR { geometryType = VkGeometryTypeKHR.Instances };
        geometry.geometry.instances = new VkAccelerationStructureGeometryInstancesDataKHR();
        geometry.geometry.instances.data.deviceAddress = chunk.DeviceAddress + offset;
        var build = new VkAccelerationStructureBuildGeometryInfoKHR
        {
            type = VkAccelerationStructureTypeKHR.TopLevel,
            flags = VkBuildAccelerationStructureFlagsKHR.PreferFastTrace,
            mode = VkBuildAccelerationStructureModeKHR.Build,
            dstAccelerationStructure = structure.Structure,
            geometryCount = 1,
            pGeometries = &geometry,
        };
        build.scratchData.deviceAddress = Align(structure.Scratch!.DeviceAddress, _device.Features.MinAccelerationStructureScratchOffsetAlignment);
        var range = new VkAccelerationStructureBuildRangeInfoKHR { primitiveCount = (uint)instances.Length };
        var pRange = &range;
        _device.Api.vkCmdBuildAccelerationStructuresKHR(commands, 1, &build, &pRange);
        structure.State.WriteStages = VkPipelineStageFlags2.AccelerationStructureBuildKHR;
        structure.State.WriteAccess = VkAccessFlags2.AccelerationStructureWriteKHR;
        structure.State.ReadStages = VkPipelineStageFlags2.None;
        structure.State.VisibleStages = VkPipelineStageFlags2.None;
        structure.Storage.LastBatch = _uploadBatch;
    }

    public void DestroyAccelerationStructure(AccelerationStructureHandle handle)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_accelerationStructures.Detach(handle.Index, handle.Generation, out var structure)) return;
        ReleaseAccelerationStructure(structure, RetireValue(structure.Storage.LastBatch));
        Collect();
    }

    private void ReleaseAccelerationStructure(AccelerationStructureResource structure, ulong value)
    {
        _retirement.Add(new Retirement.Entry(value, Retirement.Kind.AccelerationStructure, structure.Structure.Handle));
        ReleaseBuffer(structure.Storage, value);
        if (structure.Scratch is { } scratch) ReleaseBuffer(scratch, value);
    }

    internal AccelerationStructureResource ResolveAccelerationStructure(AccelerationStructureHandle h)
    {
        if (!_accelerationStructures.TryGet(h.Index, h.Generation, out var structure))
            throw new StaleHandleException($"Acceleration structure handle ({h.Index},{h.Generation}) is stale or invalid.");
        return structure;
    }

    private void RequireAccelerationStructures()
    {
        if (!_device.Features.AccelerationStructures)
            throw new NotSupportedException("This device has no acceleration structures; check SupportsRayQuery or SupportsRayTracingPipeline.");
    }

    private AccelerationStructureResource CreateStructure(string? name, VkAccelerationStructureBuildGeometryInfoKHR* build, uint primitives,
        VkAccelerationStructureTypeKHR type)
    {
        var sizes = new VkAccelerationStructureBuildSizesInfoKHR();
        _device.Api.vkGetAccelerationStructureBuildSizesKHR(VkAccelerationStructureBuildTypeKHR.Device, build, &primitives, &sizes);
        var storage = CreateDeviceBuffer(sizes.accelerationStructureSize,
            VkBufferUsageFlags.AccelerationStructureStorageKHR | VkBufferUsageFlags.ShaderDeviceAddress, 256);
        var info = new VkAccelerationStructureCreateInfoKHR { buffer = storage.Buffer, size = sizes.accelerationStructureSize, type = type };
        VkAccelerationStructureKHR native;
        _device.Api.vkCreateAccelerationStructureKHR(&info, &native).CheckResult();
        var address = new VkAccelerationStructureDeviceAddressInfoKHR { accelerationStructure = native };
        _device.SetName(VkObjectType.AccelerationStructureKHR, native.Handle, name);
        return new AccelerationStructureResource
        {
            Structure = native,
            Storage = storage,
            DeviceAddress = _device.Api.vkGetAccelerationStructureDeviceAddressKHR(&address),
            ScratchSize = sizes.buildScratchSize,
        };
    }

    private BufferResource CreateScratch(ulong size) =>
        CreateDeviceBuffer(size + _device.Features.MinAccelerationStructureScratchOffsetAlignment,
            VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.ShaderDeviceAddress, _device.Features.MinAccelerationStructureScratchOffsetAlignment);

    private BufferResource CreateDeviceBuffer(ulong size, VkBufferUsageFlags usage, ulong alignment)
    {
        var info = new VkBufferCreateInfo { size = Math.Max(4, size), usage = usage | VkBufferUsageFlags.TransferDst, sharingMode = VkSharingMode.Exclusive };
        var shared = ShareWithCompute(ref info.sharingMode, ref info.queueFamilyIndexCount, ref info.pQueueFamilyIndices);
        var allocation = new VmaAllocationCreateInfo { usage = VmaMemoryUsage.AutoPreferDevice };
        Vma.vmaCreateBufferWithAlignment(_device.Allocator, in info, in allocation, alignment, out var buffer, out var memory).CheckResult();
        var resource = new BufferResource { Buffer = buffer, Allocation = memory, Size = info.size, Shared = shared };
        if ((usage & VkBufferUsageFlags.ShaderDeviceAddress) != 0)
        {
            var address = new VkBufferDeviceAddressInfo { buffer = buffer };
            resource.DeviceAddress = _device.Api.vkGetBufferDeviceAddress(&address);
        }
        return resource;
    }

    private static ulong Align(ulong value, ulong alignment) => alignment <= 1 ? value : (value + alignment - 1) / alignment * alignment;

    // -------- Ray-tracing pipelines --------

    public RayTracingPipelineHandle CreateRayTracingPipeline(in ShaderProgramDesc program, uint maxRecursionDepth = 1)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!SupportsRayTracingPipeline) throw new NotSupportedException("This device has no ray-tracing pipelines; check SupportsRayTracingPipeline.");
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var built = _pipelines.Built;
        var raygen = new List<ShaderModuleDesc>();
        var misses = new List<ShaderModuleDesc>();
        var closest = new List<ShaderModuleDesc>();
        var anyHits = new List<ShaderModuleDesc>();
        foreach (var module in program.Modules)
        {
            switch (module.Stage)
            {
                case ShaderStage.RayGeneration: raygen.Add(module); break;
                case ShaderStage.Miss: misses.Add(module); break;
                case ShaderStage.ClosestHit: closest.Add(module); break;
                case ShaderStage.AnyHit: anyHits.Add(module); break;
            }
        }
        if (raygen.Count != 1) throw new InvalidOperationException($"A ray-tracing program needs one ray generation shader; it has {raygen.Count}.");

        var layoutLease = _pipelines.AcquireLayout(program.Layout);
        var native = new NativePipeline { Layout = layoutLease.Value, Retirement = _retirement, Timeline = _graphics };
        native.Leases.Add(layoutLease);
        var names = new List<nint>();
        try
        {
            var stageCount = 1 + misses.Count + closest.Count + anyHits.Count;
            var stages = new VkPipelineShaderStageCreateInfo[stageCount];
            var s = 0;
            stages[s++] = _pipelines.Stage(native, names, _modules.KeyOf(raygen[0]), raygen[0].EntryPoint, VkShaderStageFlags.RaygenKHR);
            foreach (var miss in misses) stages[s++] = _pipelines.Stage(native, names, _modules.KeyOf(miss), miss.EntryPoint, VkShaderStageFlags.MissKHR);
            var closestStart = s;
            foreach (var hit in closest) stages[s++] = _pipelines.Stage(native, names, _modules.KeyOf(hit), hit.EntryPoint, VkShaderStageFlags.ClosestHitKHR);
            var anyStart = s;
            foreach (var hit in anyHits) stages[s++] = _pipelines.Stage(native, names, _modules.KeyOf(hit), hit.EntryPoint, VkShaderStageFlags.AnyHitKHR);

            var groupCount = 1 + misses.Count + Math.Max(closest.Count, anyHits.Count);
            var groups = new VkRayTracingShaderGroupCreateInfoKHR[groupCount];
            var g = 0;
            groups[g++] = General(0);
            for (var i = 0; i < misses.Count; i++) groups[g++] = General((uint)(1 + i));
            for (var i = 0; i < Math.Max(closest.Count, anyHits.Count); i++)
            {
                groups[g++] = new VkRayTracingShaderGroupCreateInfoKHR
                {
                    type = VkRayTracingShaderGroupTypeKHR.TrianglesHitGroup,
                    generalShader = VK_SHADER_UNUSED_KHR,
                    closestHitShader = i < closest.Count ? (uint)(closestStart + i) : VK_SHADER_UNUSED_KHR,
                    anyHitShader = i < anyHits.Count ? (uint)(anyStart + i) : VK_SHADER_UNUSED_KHR,
                    intersectionShader = VK_SHADER_UNUSED_KHR,
                };
            }

            fixed (VkPipelineShaderStageCreateInfo* pStages = stages)
            fixed (VkRayTracingShaderGroupCreateInfoKHR* pGroups = groups)
            {
                var info = new VkRayTracingPipelineCreateInfoKHR
                {
                    stageCount = (uint)stages.Length,
                    pStages = pStages,
                    groupCount = (uint)groups.Length,
                    pGroups = pGroups,
                    maxPipelineRayRecursionDepth = Math.Clamp(maxRecursionDepth, 1, Math.Max(1, _device.Features.MaxRayRecursionDepth)),
                    layout = layoutLease.Value.Layout,
                };
                VkPipelineCreationFeedback feedback = default;
                var stageFeedback = stackalloc VkPipelineCreationFeedback[stages.Length];
                if (_pipelines.Feedback(&feedback, stageFeedback, (uint)stages.Length, out var feedbackInfo)) info.pNext = &feedbackInfo;
                VkPipeline pipeline;
                _device.Api.vkCreateRayTracingPipelinesKHR(default, _pipelines.Cache, 1, &info, &pipeline).CheckResult();
                _pipelines.NoteCreated(feedback);
                native.Pipeline = pipeline;
            }

            var table = CreateBindingTable(native.Pipeline, groupCount, misses.Count, groupCount - 1 - misses.Count);
            var resource = new PipelineResource
            {
                Pipeline = native.Pipeline,
                Layout = layoutLease.Value.Layout,
                SetLayouts = layoutLease.Value.SetLayouts,
                BindPoint = VkPipelineBindPoint.RayTracingKHR,
                Lease = native,
                BindingTable = table,
            };
            var (index, generation) = _rayTracingPipelines.Add(resource);
            ReportIfBuilt(built, PipelineKind.RayTracing, program.Name, raygen[0].EntryPoint, null, started);
            return new RayTracingPipelineHandle(index, generation);
        }
        catch
        {
            if (native.Pipeline.IsNotNull) native.Dispose();
            else foreach (var lease in native.Leases) lease.Dispose();
            throw;
        }
        finally
        {
            foreach (var name in names) NativeMemory.Free((void*)name);
        }
    }

    private static VkRayTracingShaderGroupCreateInfoKHR General(uint shader) => new()
    {
        type = VkRayTracingShaderGroupTypeKHR.General,
        generalShader = shader,
        closestHitShader = VK_SHADER_UNUSED_KHR,
        anyHitShader = VK_SHADER_UNUSED_KHR,
        intersectionShader = VK_SHADER_UNUSED_KHR,
    };

    private ShaderBindingTable CreateBindingTable(VkPipeline pipeline, int groupCount, int missCount, int hitCount)
    {
        var features = _device.Features;
        var handleSize = features.ShaderGroupHandleSize;
        var handleStride = (uint)Align(handleSize, Math.Max(1, features.ShaderGroupHandleAlignment));
        var baseAlignment = Math.Max(1, features.ShaderGroupBaseAlignment);
        var raygenSize = Align(handleStride, baseAlignment);
        var missSize = Align((ulong)missCount * handleStride, baseAlignment);
        var hitSize = Align((ulong)hitCount * handleStride, baseAlignment);
        var handles = new byte[groupCount * handleSize];
        fixed (byte* pHandles = handles)
            _device.Api.vkGetRayTracingShaderGroupHandlesKHR(pipeline, 0, (uint)groupCount, (nuint)handles.Length, pHandles).CheckResult();

        var table = new byte[raygenSize + missSize + hitSize];
        handles.AsSpan(0, (int)handleSize).CopyTo(table);
        for (var i = 0; i < missCount; i++)
            handles.AsSpan((1 + i) * (int)handleSize, (int)handleSize).CopyTo(table.AsSpan((int)(raygenSize + (ulong)i * handleStride)));
        for (var i = 0; i < hitCount; i++)
            handles.AsSpan((1 + missCount + i) * (int)handleSize, (int)handleSize).CopyTo(table.AsSpan((int)(raygenSize + missSize + (ulong)i * handleStride)));

        var buffer = CreateDeviceBuffer((ulong)table.Length,
            VkBufferUsageFlags.ShaderBindingTableKHR | VkBufferUsageFlags.ShaderDeviceAddress | VkBufferUsageFlags.TransferSrc, baseAlignment);
        var commands = BeginUploads();
        var (chunk, offset) = _staging.Allocate((ulong)table.Length, 16, _graphics);
        table.CopyTo(new Span<byte>(chunk.Mapped + offset, table.Length));
        Vma.vmaFlushAllocation(_device.Allocator, chunk.Allocation, offset, (ulong)table.Length);
        var copy = new VkBufferCopy { srcOffset = offset, size = (ulong)table.Length };
        _device.Api.vkCmdCopyBuffer(commands, chunk.Buffer, buffer.Buffer, 1, &copy);
        buffer.State.WriteStages = VkPipelineStageFlags2.Copy;
        buffer.State.WriteAccess = VkAccessFlags2.TransferWrite;
        buffer.LastBatch = _uploadBatch;
        return new ShaderBindingTable
        {
            Buffer = buffer,
            RayGeneration = new VkStridedDeviceAddressRegionKHR { deviceAddress = buffer.DeviceAddress, stride = raygenSize, size = raygenSize },
            Miss = new VkStridedDeviceAddressRegionKHR
            {
                deviceAddress = missCount == 0 ? 0 : buffer.DeviceAddress + raygenSize,
                stride = handleStride,
                size = missSize,
            },
            Hit = new VkStridedDeviceAddressRegionKHR
            {
                deviceAddress = hitCount == 0 ? 0 : buffer.DeviceAddress + raygenSize + missSize,
                stride = handleStride,
                size = hitSize,
            },
        };
    }

    public void DestroyRayTracingPipeline(RayTracingPipelineHandle handle)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_rayTracingPipelines.Detach(handle.Index, handle.Generation, out var pipeline)) return;
        ReleaseRayTracingPipeline(pipeline);
        Collect();
    }

    private void ReleaseRayTracingPipeline(PipelineResource pipeline)
    {
        pipeline.Lease?.Dispose();
        if (pipeline.BindingTable is { } table) ReleaseBuffer(table.Buffer, RetireValue(table.Buffer.LastBatch));
    }

    internal PipelineResource ResolveRayTracingPipeline(RayTracingPipelineHandle h)
    {
        if (!_rayTracingPipelines.TryGet(h.Index, h.Generation, out var pipeline))
            throw new StaleHandleException($"Ray-tracing pipeline handle ({h.Index},{h.Generation}) is stale or invalid.");
        return pipeline;
    }

    private void TraceRays(VkCommandBuffer cmd, in TraceRaysCommand command)
    {
        if (_pipeline is not { BindingTable: { } table })
            throw new InvalidOperationException("TraceRays needs a ray-tracing pipeline bound with SetRayTracingPipeline.");
        var raygen = table.RayGeneration;
        var miss = table.Miss;
        var hit = table.Hit;
        var callable = default(VkStridedDeviceAddressRegionKHR);
        _device.Api.vkCmdTraceRaysKHR(cmd, &raygen, &miss, &hit, &callable, command.Width, command.Height, command.Depth);
    }
}
