using System;
using System.Collections.Generic;
using Vortice.Vulkan;

namespace Paradise.Rendering.Vulkan.Internal;

/// <summary>Native objects whose handles are gone but whose storage submitted work may still use, destroyed once the
/// graphics timeline passes the last submission that could reference them.</summary>
/// <remarks>Entries are plain structs, so retiring allocates nothing beyond the queue's growth.</remarks>
internal sealed class Retirement
{
    private readonly VulkanDevice _device;
    private readonly Queue<Entry> _entries = new();

    public enum Kind : byte
    {
        Buffer,
        Image,
        ImageView,
        Sampler,
        Pipeline,
        DescriptorSet,
        AccelerationStructure,
    }

    public readonly record struct Entry(
        ulong Value,
        Kind Kind,
        ulong Handle,
        VmaAllocation Allocation = default,
        VkDescriptorPool Pool = default,
        DescriptorPoolEntry? PoolEntry = null);

    public Retirement(VulkanDevice device) => _device = device;

    public int Count => _entries.Count;

    public void Add(in Entry entry) => _entries.Enqueue(entry);

    /// <summary>Destroys everything whose retirement value <paramref name="timeline"/> has reached.</summary>
    public void Collect(Timeline timeline)
    {
        if (_entries.Count == 0) return;
        while (_entries.Count > 0 && timeline.IsComplete(_entries.Peek().Value)) Destroy(_entries.Dequeue());
    }

    /// <summary>Destroys everything; the device must be idle.</summary>
    public void CollectAll()
    {
        while (_entries.Count > 0) Destroy(_entries.Dequeue());
    }

    private unsafe void Destroy(in Entry entry)
    {
        var api = _device.Api;
        switch (entry.Kind)
        {
            case Kind.Buffer:
                Vma.vmaDestroyBuffer(_device.Allocator, new VkBuffer(entry.Handle), entry.Allocation);
                break;
            case Kind.Image:
                Vma.vmaDestroyImage(_device.Allocator, new VkImage(entry.Handle), entry.Allocation);
                break;
            case Kind.ImageView:
                api.vkDestroyImageView(new VkImageView(entry.Handle));
                break;
            case Kind.Sampler:
                api.vkDestroySampler(new VkSampler(entry.Handle));
                break;
            case Kind.Pipeline:
                api.vkDestroyPipeline(new VkPipeline(entry.Handle));
                break;
            case Kind.DescriptorSet:
                var set = new VkDescriptorSet(entry.Handle);
                api.vkFreeDescriptorSets(entry.Pool, 1, &set);
                entry.PoolEntry?.Release();
                break;
            case Kind.AccelerationStructure:
                api.vkDestroyAccelerationStructureKHR(new VkAccelerationStructureKHR(entry.Handle));
                break;
            default:
                throw new InvalidOperationException($"Unknown retirement kind {entry.Kind}.");
        }
    }
}
