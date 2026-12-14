namespace Paradise.Rendering.WebGPU;

/// <summary>Keeps what Dawn compiled, shaders and pipelines, under keys Dawn chooses, so that another
/// device, or another run, loads them instead of compiling them again.</summary>
/// <remarks>
/// Set through <see cref="WebGpuRendererOptions.PipelineCache"/>, <see cref="WebGpuDiskPipelineCache.Default"/>
/// unless a host chooses otherwise. It matters most on Dawn's D3D12
/// backend, whose shader compiler (FXC) takes seconds for each large SDF program. Keys include the
/// adapter, driver and Dawn version, so one cache may serve several devices.
/// Dawn calls both methods from its own threads, possibly at once; implementations must be
/// thread-safe. A method that throws costs compile time, not correctness: the device logs it once
/// and compiles what it could not load.
/// </remarks>
public interface IWebGpuPipelineCache
{
    /// <summary>The length of the value stored under <paramref name="key"/>, or 0 for none. Copies the
    /// value into <paramref name="value"/> when it fits; Dawn first asks with an empty span for the length.</summary>
    int Load(ReadOnlySpan<byte> key, Span<byte> value);

    /// <summary>Stores <paramref name="value"/> under <paramref name="key"/>, replacing what was there.</summary>
    void Store(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value);
}
