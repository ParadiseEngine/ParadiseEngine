using System.Collections.Concurrent;
using System.Security.Cryptography;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Sdf.Benchmarks;

/// <summary>Dawn's compiled shaders and pipelines on disk, a file a value named by a SHA-256 of its key,
/// so that a run loads what earlier runs compiled.</summary>
/// <remarks>Without it, Dawn's D3D12 backend spends minutes in FXC on every run of a grid scene. Keys
/// carry the shader source, the adapter and the Dawn version, so builds and GPUs never share a value.
/// A value is written beside its file and moved over it, so a reader never sees half of one.</remarks>
internal sealed class DirectoryPipelineCache : IWebGpuPipelineCache
{
    private static readonly ConcurrentDictionary<string, DirectoryPipelineCache> s_caches = new();
    private readonly string _directory;

    private DirectoryPipelineCache(string directory)
    {
        _directory = directory;
        Directory.CreateDirectory(directory);
    }

    /// <summary>The cache over <paramref name="directory"/>, one a process.</summary>
    public static DirectoryPipelineCache For(string directory) => s_caches.GetOrAdd(Path.GetFullPath(directory), static path => new DirectoryPipelineCache(path));

    /// <summary>Where the benchmark keeps it unless <c>--pipeline-cache</c> says otherwise.</summary>
    public static string DefaultDirectory => Path.Combine(Path.GetTempPath(), "Paradise.Rendering.Sdf.Benchmarks", "pipelines");

    public int Load(ReadOnlySpan<byte> key, Span<byte> value)
    {
        var path = PathOf(key);
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var length = checked((int)file.Length);
            if (value.Length >= length) file.ReadExactly(value[..length]);
            return length;
        }
        catch (FileNotFoundException)
        {
            return 0;
        }
    }

    public void Store(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
    {
        var path = PathOf(key);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            file.Write(value);
        File.Move(temporary, path, overwrite: true);
    }

    private string PathOf(ReadOnlySpan<byte> key) => Path.Combine(_directory, Convert.ToHexString(SHA256.HashData(key)));
}
