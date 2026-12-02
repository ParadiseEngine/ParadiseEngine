using System;
using System.Runtime.CompilerServices;
using Paradise.Rendering.Internal;
using Vortice.Vulkan;

namespace Paradise.Rendering.Vulkan.Internal;

/// <summary>A SPIR-V module identified by its content, so two loads of one program share a native module.</summary>
internal sealed class SpirvKey : IEquatable<SpirvKey>
{
    private readonly ReadOnlyMemory<byte> _bytes;

    public SpirvKey(ReadOnlyMemory<byte> bytes)
    {
        _bytes = bytes;
        var hash = 14695981039346656037UL;
        foreach (var b in bytes.Span)
        {
            hash ^= b;
            hash *= 1099511628211UL;
        }
        Hash = hash;
    }

    public ulong Hash { get; }

    public ReadOnlyMemory<byte> Bytes => _bytes;

    public bool Equals(SpirvKey? other) =>
        other is not null && Hash == other.Hash && _bytes.Length == other._bytes.Length && _bytes.Span.SequenceEqual(other._bytes.Span);

    public override bool Equals(object? obj) => obj is SpirvKey key && Equals(key);

    public override int GetHashCode() => (int)(Hash ^ (Hash >> 32));
}

/// <summary>Native shader modules keyed by SPIR-V content, patched once to WGSL's index semantics.</summary>
internal sealed unsafe class ShaderModules : IDisposable
{
    private readonly VulkanDevice _device;
    private readonly RefCountedCache<SpirvKey, VkShaderModule> _modules;
    private readonly ConditionalWeakTable<ShaderBinary, SpirvKey> _keys = new();

    public ShaderModules(VulkanDevice device)
    {
        _device = device;
        _modules = new RefCountedCache<SpirvKey, VkShaderModule>(module => _device.Api.vkDestroyShaderModule(module));
    }

    public int Count => _modules.Count;

    public SpirvKey KeyOf(ShaderModuleDesc module)
    {
        var binary = module.Spirv ?? throw new InvalidOperationException(
            $"Shader entry point '{module.EntryPoint}' carries no SPIR-V. Build the program with Slang.targets (SlangEmitSpirv) " +
            "and load it with ShaderProgramLoader.Load.");
        return _keys.GetValue(binary, static b => new SpirvKey(b.Bytes));
    }

    public RefCountedCache<SpirvKey, VkShaderModule>.Lease Acquire(SpirvKey key) => _modules.Acquire(key, () => Create(key.Bytes));

    private VkShaderModule Create(ReadOnlyMemory<byte> spirv)
    {
        var patched = SpirvPatcher.Patch(spirv);
        fixed (byte* code = patched.Span)
        {
            var info = new VkShaderModuleCreateInfo { codeSize = (nuint)patched.Length, pCode = (uint*)code };
            VkShaderModule module;
            _device.Api.vkCreateShaderModule(&info, &module).CheckResult();
            return module;
        }
    }

    public void Dispose() => _modules.Dispose();
}
