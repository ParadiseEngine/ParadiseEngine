using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Paradise.Rendering.WebGPU;

/// <summary>An <see cref="IWebGpuPipelineCache"/> in memory, for the renderers one process creates.</summary>
/// <remarks>Entries are kept by a SHA-256 of Dawn's key, whose keys carry whole shader sources. Nothing
/// is evicted: what it holds is what the process compiled.</remarks>
public sealed class WebGpuPipelineCache : IWebGpuPipelineCache
{
    private readonly ConcurrentDictionary<Hash, byte[]> _entries = new();

    /// <summary>How many values it holds.</summary>
    public int Count => _entries.Count;

    /// <inheritdoc/>
    public int Load(ReadOnlySpan<byte> key, Span<byte> value)
    {
        if (!_entries.TryGetValue(Hash.Of(key), out var stored)) return 0;
        if (value.Length >= stored.Length) stored.CopyTo(value);
        return stored.Length;
    }

    /// <inheritdoc/>
    public void Store(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value) => _entries[Hash.Of(key)] = value.ToArray();

    private readonly record struct Hash(ulong A, ulong B, ulong C, ulong D)
    {
        public static Hash Of(ReadOnlySpan<byte> key)
        {
            Span<ulong> words = stackalloc ulong[4];
            SHA256.HashData(key, System.Runtime.InteropServices.MemoryMarshal.AsBytes(words));
            return new Hash(words[0], words[1], words[2], words[3]);
        }
    }
}
