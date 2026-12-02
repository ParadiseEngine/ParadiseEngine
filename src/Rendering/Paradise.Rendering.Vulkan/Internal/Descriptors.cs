using System;
using System.Collections.Generic;
using System.Text;
using Paradise.Rendering.Internal;
using Vortice.Vulkan;

namespace Paradise.Rendering.Vulkan.Internal;

/// <summary>A descriptor pool and how many live sets it holds.</summary>
internal sealed class DescriptorPoolEntry
{
    public VkDescriptorPool Pool;
    public bool UpdateAfterBind;
    public int Live;

    public void Release() => Live--;
}

/// <summary>A descriptor set layout built from one bind group layout, with what each binding is.</summary>
internal sealed class SetLayout
{
    public VkDescriptorSetLayout Layout;
    public VkDescriptorType[] Types = [];
    public BindGroupLayoutEntryDesc[] Entries = [];
    public bool UpdateAfterBind;
    /// <summary>The descriptors the highest binding sizes per set when it is unbounded; zero otherwise.</summary>
    public uint VariableCapacity;

    /// <summary>The descriptors the layout's unbounded bindings reserve, which sizes the pools it allocates from.</summary>
    public uint BindlessReserve;
}

/// <summary>Content-keyed set layouts and the pools sets are allocated from.</summary>
/// <remarks>Structurally identical bind group layouts share one native layout, which is what makes a bind group
/// built from a program's layout compatible with every pipeline built from it.</remarks>
internal sealed unsafe class Descriptors : IDisposable
{
    private const uint SetsPerPool = 1024;
    private const uint DescriptorsPerType = 4096;

    private readonly VulkanDevice _device;
    private readonly RefCountedCache<string, SetLayout> _layouts;
    private readonly List<DescriptorPoolEntry> _pools = [];
    private DescriptorPoolEntry? _current;
    private DescriptorPoolEntry? _currentUpdateAfterBind;

    public Descriptors(VulkanDevice device)
    {
        _device = device;
        _layouts = new RefCountedCache<string, SetLayout>(layout => _device.Api.vkDestroyDescriptorSetLayout(layout.Layout));
        Empty = Acquire(new BindGroupLayoutDesc(0, []));
    }

    /// <summary>The layout a pipeline puts in a group index its program leaves unused.</summary>
    public RefCountedCache<string, SetLayout>.Lease Empty { get; }

    public int LayoutCount => _layouts.Count;

    /// <summary>The most descriptors an unbounded (bindless) binding may hold.</summary>
    public uint BindlessCapacity => Math.Min(16384u, Math.Max(1u, _device.Limits.maxPerStageDescriptorSampledImages / 2));

    public RefCountedCache<string, SetLayout>.Lease Acquire(BindGroupLayoutDesc desc) =>
        _layouts.Acquire(Key(desc), () => Build(desc));

    public static VkDescriptorType TypeOf(in BindGroupLayoutEntryDesc entry) => entry.Type switch
    {
        BindingResourceType.UniformBuffer => entry.HasDynamicOffset ? VkDescriptorType.UniformBufferDynamic : VkDescriptorType.UniformBuffer,
        BindingResourceType.StorageBuffer or BindingResourceType.ReadonlyStorageBuffer =>
            entry.HasDynamicOffset ? VkDescriptorType.StorageBufferDynamic : VkDescriptorType.StorageBuffer,
        BindingResourceType.Sampler or BindingResourceType.ComparisonSampler => VkDescriptorType.Sampler,
        BindingResourceType.StorageTexture or BindingResourceType.StorageTexture3D => VkDescriptorType.StorageImage,
        BindingResourceType.AccelerationStructure => VkDescriptorType.AccelerationStructureKHR,
        _ => VkDescriptorType.SampledImage,
    };

    private SetLayout Build(BindGroupLayoutDesc desc)
    {
        var entries = desc.Entries;
        var bindings = new VkDescriptorSetLayoutBinding[entries.Length];
        var flags = new VkDescriptorBindingFlags[entries.Length];
        var types = new VkDescriptorType[entries.Length];
        var updateAfterBind = false;
        var variable = 0u;
        var reserve = 0u;
        for (var i = 0; i < entries.Length; i++)
        {
            var e = entries[i];
            types[i] = TypeOf(e);
            var count = e.Count;
            if (count == 0)
            {
                if (!_device.Features.Bindless)
                    throw new NotSupportedException($"Binding {e.Binding} is an unbounded array, which needs SupportsBindless.");
                count = BindlessCapacity;
                reserve += count;
                updateAfterBind = true;
                flags[i] = VkDescriptorBindingFlags.PartiallyBound | VkDescriptorBindingFlags.UpdateAfterBind;
                // Only the highest binding may size itself per set; an earlier one keeps the full capacity.
                if (i == entries.Length - 1)
                {
                    variable = count;
                    flags[i] |= VkDescriptorBindingFlags.VariableDescriptorCount;
                }
            }
            bindings[i] = new VkDescriptorSetLayoutBinding
            {
                binding = e.Binding,
                descriptorType = types[i],
                descriptorCount = count,
                stageFlags = VulkanFormats.ToVk(e.Visibility),
            };
        }

        fixed (VkDescriptorSetLayoutBinding* pBindings = bindings)
        fixed (VkDescriptorBindingFlags* pFlags = flags)
        {
            var bindingFlags = new VkDescriptorSetLayoutBindingFlagsCreateInfo { bindingCount = (uint)flags.Length, pBindingFlags = pFlags };
            var info = new VkDescriptorSetLayoutCreateInfo
            {
                pNext = updateAfterBind ? &bindingFlags : null,
                flags = updateAfterBind ? VkDescriptorSetLayoutCreateFlags.UpdateAfterBindPool : VkDescriptorSetLayoutCreateFlags.None,
                bindingCount = (uint)bindings.Length,
                pBindings = pBindings,
            };
            VkDescriptorSetLayout layout;
            _device.Api.vkCreateDescriptorSetLayout(&info, &layout).CheckResult();
            return new SetLayout
            {
                Layout = layout,
                Types = types,
                Entries = entries,
                UpdateAfterBind = updateAfterBind,
                VariableCapacity = variable,
                BindlessReserve = reserve,
            };
        }
    }

    /// <summary>Allocates a set of <paramref name="layout"/>; <paramref name="variableCount"/> sizes an unbounded binding.</summary>
    public (VkDescriptorSet Set, DescriptorPoolEntry Pool) Allocate(SetLayout layout, uint variableCount)
    {
        ref var current = ref layout.UpdateAfterBind ? ref _currentUpdateAfterBind : ref _current;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            current ??= CreatePool(layout.UpdateAfterBind, layout.BindlessReserve);
            var setLayout = layout.Layout;
            var variable = new VkDescriptorSetVariableDescriptorCountAllocateInfo { descriptorSetCount = 1, pDescriptorCounts = &variableCount };
            var info = new VkDescriptorSetAllocateInfo
            {
                pNext = layout.VariableCapacity > 0 ? &variable : null,
                descriptorPool = current.Pool,
                descriptorSetCount = 1,
                pSetLayouts = &setLayout,
            };
            VkDescriptorSet set;
            var result = _device.Api.vkAllocateDescriptorSets(&info, &set);
            if (result == VkResult.Success)
            {
                current.Live++;
                return (set, current);
            }
            if (result is not (VkResult.ErrorOutOfPoolMemory or VkResult.ErrorFragmentedPool)) result.CheckResult();
            current = null;
        }
        throw new InvalidOperationException("A fresh descriptor pool could not hold the set.");
    }

    private DescriptorPoolEntry CreatePool(bool updateAfterBind, uint bindlessReserve)
    {
        var perType = Math.Max(DescriptorsPerType, bindlessReserve * 4);
        var features = _device.Features;
        var sizes = stackalloc VkDescriptorPoolSize[9];
        var count = 0u;
        sizes[count++] = new VkDescriptorPoolSize { type = VkDescriptorType.UniformBuffer, descriptorCount = perType };
        sizes[count++] = new VkDescriptorPoolSize { type = VkDescriptorType.UniformBufferDynamic, descriptorCount = perType };
        sizes[count++] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageBuffer, descriptorCount = perType };
        sizes[count++] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageBufferDynamic, descriptorCount = perType };
        sizes[count++] = new VkDescriptorPoolSize { type = VkDescriptorType.SampledImage, descriptorCount = perType };
        sizes[count++] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageImage, descriptorCount = perType };
        sizes[count++] = new VkDescriptorPoolSize { type = VkDescriptorType.Sampler, descriptorCount = perType };
        if (features.AccelerationStructures)
            sizes[count++] = new VkDescriptorPoolSize { type = VkDescriptorType.AccelerationStructureKHR, descriptorCount = Math.Min(perType, 1024u) };
        var info = new VkDescriptorPoolCreateInfo
        {
            flags = VkDescriptorPoolCreateFlags.FreeDescriptorSet | (updateAfterBind ? VkDescriptorPoolCreateFlags.UpdateAfterBind : VkDescriptorPoolCreateFlags.None),
            maxSets = SetsPerPool,
            poolSizeCount = count,
            pPoolSizes = sizes,
        };
        VkDescriptorPool pool;
        _device.Api.vkCreateDescriptorPool(&info, &pool).CheckResult();
        var entry = new DescriptorPoolEntry { Pool = pool, UpdateAfterBind = updateAfterBind };
        _pools.Add(entry);
        return entry;
    }

    private static string Key(BindGroupLayoutDesc desc)
    {
        var sb = new StringBuilder(desc.Entries.Length * 20);
        foreach (var e in desc.Entries)
        {
            sb.Append(e.Binding).Append(':')
              .Append((int)e.Visibility).Append(':')
              .Append((int)e.Type).Append(':')
              .Append(e.HasDynamicOffset ? '1' : '0').Append(':')
              .Append(e.Count).Append('|');
        }
        return sb.ToString();
    }

    public void Dispose()
    {
        Empty.Dispose();
        _layouts.Dispose();
        foreach (var pool in _pools) _device.Api.vkDestroyDescriptorPool(pool.Pool);
        _pools.Clear();
    }
}
