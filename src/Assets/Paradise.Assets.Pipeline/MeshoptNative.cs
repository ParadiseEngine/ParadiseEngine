using System.Reflection;
using System.Runtime.InteropServices;

namespace Paradise.Assets.Pipeline;

/// <summary>What <see cref="MeshOptimizer"/> calls of meshoptimizer's C API (<c>meshoptimizer.h</c>, version 1.3); <c>size_t</c> is <see cref="nuint"/>.</summary>
/// <remarks>The library trusts its arguments: a bad count or index is an out-of-bounds access, so only the wrapper, which checks them, calls these.</remarks>
internal static unsafe partial class MeshoptNative
{
    private const string Library = "meshoptimizer";

    static MeshoptNative() => NativeLibrary.SetDllImportResolver(typeof(MeshoptNative).Assembly, Resolve);

    /// <summary>This host as the packages and <c>third_party/meshoptimizer</c> spell it.</summary>
    public static string Host { get; } =
        (OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux")
        + "-" + RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();

    [LibraryImport(Library, EntryPoint = "meshopt_generateVertexRemap")]
    public static partial nuint GenerateVertexRemap(uint* destination, uint* indices, nuint indexCount, void* vertices, nuint vertexCount, nuint vertexSize);

    [LibraryImport(Library, EntryPoint = "meshopt_remapVertexBuffer")]
    public static partial void RemapVertexBuffer(void* destination, void* vertices, nuint vertexCount, nuint vertexSize, uint* remap);

    [LibraryImport(Library, EntryPoint = "meshopt_remapIndexBuffer")]
    public static partial void RemapIndexBuffer(uint* destination, uint* indices, nuint indexCount, uint* remap);

    [LibraryImport(Library, EntryPoint = "meshopt_optimizeVertexCache")]
    public static partial void OptimizeVertexCache(uint* destination, uint* indices, nuint indexCount, nuint vertexCount);

    [LibraryImport(Library, EntryPoint = "meshopt_optimizeOverdraw")]
    public static partial void OptimizeOverdraw(uint* destination, uint* indices, nuint indexCount, float* positions, nuint vertexCount, nuint positionStride, float threshold);

    [LibraryImport(Library, EntryPoint = "meshopt_optimizeVertexFetch")]
    public static partial nuint OptimizeVertexFetch(void* destination, uint* indices, nuint indexCount, void* vertices, nuint vertexCount, nuint vertexSize);

    [LibraryImport(Library, EntryPoint = "meshopt_simplify")]
    public static partial nuint Simplify(
        uint* destination, uint* indices, nuint indexCount, float* positions, nuint vertexCount, nuint positionStride,
        nuint targetIndexCount, float targetError, uint options, float* resultError);

    [LibraryImport(Library, EntryPoint = "meshopt_simplifyWithAttributes")]
    public static partial nuint SimplifyWithAttributes(
        uint* destination, uint* indices, nuint indexCount, float* positions, nuint vertexCount, nuint positionStride,
        float* attributes, nuint attributeStride, float* attributeWeights, nuint attributeCount, byte* vertexLock,
        nuint targetIndexCount, float targetError, uint options, float* resultError);

    [LibraryImport(Library, EntryPoint = "meshopt_simplifyScale")]
    public static partial float SimplifyScale(float* positions, nuint vertexCount, nuint positionStride);

    [LibraryImport(Library, EntryPoint = "meshopt_analyzeVertexCache")]
    public static partial VertexCacheStatistics AnalyzeVertexCache(uint* indices, nuint indexCount, nuint vertexCount, uint cacheSize, uint warpSize, uint primitiveGroupSize);

    /// <summary>A source build's copy under <c>runtimes/</c>, which its <c>deps.json</c> does not name; otherwise zero, and .NET looks where packages put native assets.</summary>
    private static nint Resolve(string name, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (name != Library) return 0;
        var file = OperatingSystem.IsWindows() ? "meshoptimizer.dll" : OperatingSystem.IsMacOS() ? "libmeshoptimizer.dylib" : "libmeshoptimizer.so";
        var path = Path.Combine(AppContext.BaseDirectory, "runtimes", Host, "native", file);
        return File.Exists(path) && NativeLibrary.TryLoad(path, out var library) ? library : 0;
    }
}

/// <summary>How a simulated FIFO vertex cache fares on an index buffer; a figure to compare orders by, not a measure of any GPU.</summary>
/// <param name="VerticesTransformed">Vertices the cache missed, so a vertex shader would run for them.</param>
/// <param name="WarpsExecuted">Groups of vertices shaded, when a warp size was given.</param>
/// <param name="Acmr">Vertices transformed per triangle: 0.5 at best, 3 at worst.</param>
/// <param name="Atvr">Vertices transformed per vertex: 1 at best.</param>
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct VertexCacheStatistics(uint VerticesTransformed, uint WarpsExecuted, float Acmr, float Atvr);
