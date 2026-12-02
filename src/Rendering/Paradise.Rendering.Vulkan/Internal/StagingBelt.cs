using System;
using System.Collections.Generic;
using Vortice.Vulkan;

namespace Paradise.Rendering.Vulkan.Internal;

/// <summary>Host-visible, persistently mapped staging memory carved linearly for uploads, recycled per submission.</summary>
/// <remarks>Chunks used by a batch retire with its timeline value and return to the free list when it completes, so
/// steady-state uploads allocate nothing. An upload larger than a chunk gets a chunk of its own size.</remarks>
internal sealed unsafe class StagingBelt : IDisposable
{
    private const ulong ChunkSize = 8 << 20;

    private readonly VulkanDevice _device;
    private readonly List<Chunk> _active = [];
    private readonly Queue<Chunk> _retired = new();
    private readonly List<Chunk> _free = [];
    private Chunk? _current;

    internal sealed class Chunk
    {
        public VkBuffer Buffer;
        public VmaAllocation Allocation;
        public byte* Mapped;
        public ulong Size;
        public ulong Offset;
        public ulong RetireValue;
        public ulong DeviceAddress;
    }

    public StagingBelt(VulkanDevice device) => _device = device;

    /// <summary>Reserves <paramref name="size"/> bytes aligned to <paramref name="alignment"/>.</summary>
    public (Chunk Chunk, ulong Offset) Allocate(ulong size, ulong alignment, Timeline timeline)
    {
        alignment = Math.Max(alignment, 16);
        if (_current is { } current)
        {
            var aligned = (current.Offset + alignment - 1) / alignment * alignment;
            if (aligned + size <= current.Size)
            {
                current.Offset = aligned + size;
                return (current, aligned);
            }
        }

        var chunk = Take(Math.Max(size, ChunkSize), timeline);
        chunk.Offset = size;
        _active.Add(chunk);
        _current = chunk;
        return (chunk, 0);
    }

    /// <summary>Every chunk the batch used retires once <paramref name="value"/> completes.</summary>
    public void Submitted(ulong value)
    {
        foreach (var chunk in _active)
        {
            chunk.RetireValue = value;
            _retired.Enqueue(chunk);
        }
        _active.Clear();
        _current = null;
    }

    private Chunk Take(ulong size, Timeline timeline)
    {
        while (_retired.Count > 0 && timeline.IsComplete(_retired.Peek().RetireValue)) _free.Add(_retired.Dequeue());
        for (var i = 0; i < _free.Count; i++)
        {
            if (_free[i].Size < size) continue;
            var reused = _free[i];
            _free.RemoveAt(i);
            reused.Offset = 0;
            return reused;
        }
        return Create(size);
    }

    private Chunk Create(ulong size)
    {
        var features = _device.Features;
        var usage = VkBufferUsageFlags.TransferSrc;
        if (features.AccelerationStructures)
            usage |= VkBufferUsageFlags.ShaderDeviceAddress | VkBufferUsageFlags.AccelerationStructureBuildInputReadOnlyKHR;
        var info = new VkBufferCreateInfo { size = size, usage = usage, sharingMode = VkSharingMode.Exclusive };
        var allocation = new VmaAllocationCreateInfo
        {
            usage = VmaMemoryUsage.Auto,
            flags = VmaAllocationCreateFlags.HostAccessSequentialWrite | VmaAllocationCreateFlags.Mapped,
        };
        VmaAllocationInfo allocated;
        Vma.vmaCreateBuffer(_device.Allocator, in info, in allocation, out var buffer, out var memory, &allocated).CheckResult();
        var chunk = new Chunk { Buffer = buffer, Allocation = memory, Mapped = (byte*)allocated.pMappedData, Size = size };
        if (features.AccelerationStructures)
        {
            var address = new VkBufferDeviceAddressInfo { buffer = buffer };
            chunk.DeviceAddress = _device.Api.vkGetBufferDeviceAddress(&address);
        }
        return chunk;
    }

    public void Dispose()
    {
        foreach (var chunk in _active) Vma.vmaDestroyBuffer(_device.Allocator, chunk.Buffer, chunk.Allocation);
        foreach (var chunk in _retired) Vma.vmaDestroyBuffer(_device.Allocator, chunk.Buffer, chunk.Allocation);
        foreach (var chunk in _free) Vma.vmaDestroyBuffer(_device.Allocator, chunk.Buffer, chunk.Allocation);
        _active.Clear();
        _retired.Clear();
        _free.Clear();
    }
}
