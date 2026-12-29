using System.Runtime.InteropServices;

namespace Paradise.Rendering.WebGPU.Internal;

/// <summary>An Objective-C autorelease pool for as long as it is in scope; nothing off Apple's platforms.</summary>
/// <remarks>A .NET thread has none, so what native code autoreleases on it stays until the thread ends. Dawn's Metal
/// backend autoreleases a few objects for each frame it presents, and one of them holds the device: without a pool they
/// pile up frame by frame, and a disposed renderer's device is never freed.</remarks>
internal readonly ref partial struct AutoreleasePool
{
    private readonly nint _pool;

    private AutoreleasePool(nint pool) => _pool = pool;

    public static AutoreleasePool Begin() =>
        new(OperatingSystem.IsMacOS() || OperatingSystem.IsIOS() ? Push() : 0);

    public void Dispose()
    {
        if (_pool != 0) Pop(_pool);
    }

    [LibraryImport("/usr/lib/libobjc.dylib", EntryPoint = "objc_autoreleasePoolPush")]
    private static partial nint Push();

    [LibraryImport("/usr/lib/libobjc.dylib", EntryPoint = "objc_autoreleasePoolPop")]
    private static partial void Pop(nint pool);
}
