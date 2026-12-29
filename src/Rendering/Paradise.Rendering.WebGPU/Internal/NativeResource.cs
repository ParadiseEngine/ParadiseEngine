namespace Paradise.Rendering.WebGPU.Internal;

/// <summary>Owns a native object and keeps what it depends on cached until the object is released.</summary>
internal sealed class NativeResource<T>(T native, List<IDisposable> dependencies) : IDisposable where T : IDisposable
{
    private bool _disposed;

    public T Native { get; } = native;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // First: a pipeline not built yet must never be built from the modules and layout released below.
        Native.Dispose();
        foreach (var dependency in dependencies) dependency.Dispose();
        dependencies.Clear();
    }
}
