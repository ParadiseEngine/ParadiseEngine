using System.Collections.Concurrent;
using System.Security.Cryptography;
using Paradise.Rendering.Internal;

namespace Paradise.Rendering.WebGPU;

/// <summary>An <see cref="IWebGpuPipelineCache"/> on disk, so a run loads what earlier runs compiled: what every
/// <see cref="WebGpuRenderer"/> uses unless its options say otherwise.</summary>
/// <remarks>
/// Each value is a file named by a SHA-256 of Dawn's key, which carries the shader source, the adapter, its driver
/// and the Dawn version, so builds and GPUs never share a value. Files are written beside their name and moved
/// over it, and a value whose checksum does not match is a miss, so an interrupted write or another process costs
/// compile time, never a wrong pipeline. What it loads stays in memory for the process's later renderers. Old
/// files are trimmed to <see cref="MaxBytes"/> by the time they were last written or used. Deleting the directory
/// at any time is safe.
/// </remarks>
public sealed class WebGpuDiskPipelineCache : IWebGpuPipelineCache
{
    /// <summary>The size the directory is trimmed to when a process first opens it.</summary>
    public const long MaxBytes = 1L << 30;

    private static readonly ConcurrentDictionary<string, WebGpuDiskPipelineCache> s_caches =
        new(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private static readonly Lazy<WebGpuDiskPipelineCache?> s_default =
        new(static () => PipelineCacheFiles.DefaultDirectory("dawn") is { } directory ? For(directory) : null);

    private readonly ConcurrentDictionary<string, byte[]> _entries = new(StringComparer.Ordinal);

    /// <summary>A cache over <paramref name="directory"/> that shares no memory with the process's others; tests use it
    /// to stand for a later run.</summary>
    internal WebGpuDiskPipelineCache(string directory)
    {
        Directory = directory;
        ThreadPool.QueueUserWorkItem(static path => PipelineCacheFiles.Trim(path, MaxBytes), directory, preferLocal: false);
    }

    /// <summary>The cache in the per-user directory, or null when the <c>PARADISE_PIPELINE_CACHE</c> environment
    /// variable is <c>off</c>; that variable can also name another directory.</summary>
    /// <remarks>On Windows, <c>%LOCALAPPDATA%\Paradise\PipelineCache\dawn</c>.</remarks>
    public static WebGpuDiskPipelineCache? Default => s_default.Value;

    /// <summary>The directory it keeps its files in.</summary>
    public string Directory { get; }

    /// <summary>The cache over <paramref name="directory"/>, one a directory in a process.</summary>
    public static WebGpuDiskPipelineCache For(string directory)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        return s_caches.GetOrAdd(Path.GetFullPath(directory), static path => new WebGpuDiskPipelineCache(path));
    }

    /// <inheritdoc/>
    public int Load(ReadOnlySpan<byte> key, Span<byte> value)
    {
        var name = NameOf(key);
        if (!_entries.TryGetValue(name, out var stored))
        {
            var path = Path.Combine(Directory, name);
            stored = PipelineCacheFiles.Read(path, []);
            if (stored is null) return 0;
            PipelineCacheFiles.Touch(path);
            stored = _entries.GetOrAdd(name, stored);
        }
        if (value.Length >= stored.Length) stored.CopyTo(value);
        return stored.Length;
    }

    /// <inheritdoc/>
    public void Store(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
    {
        var name = NameOf(key);
        _entries[name] = value.ToArray();
        // A value that cannot be written is compiled again by the next run; this run keeps it in memory.
        PipelineCacheFiles.Write(Path.Combine(Directory, name), [], value);
    }

    private static string NameOf(ReadOnlySpan<byte> key) => Convert.ToHexString(SHA256.HashData(key));
}
