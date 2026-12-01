namespace Paradise.Jobs;

/// <summary>Whether the runtime can start threads.</summary>
internal static class ThreadingSupport
{
#if NET11_0_OR_GREATER
    public static bool IsMultithreadingSupported => System.Runtime.CompilerServices.RuntimeFeature.IsMultithreadingSupported;
#else
    // .NET 10 has no RuntimeFeature.IsMultithreadingSupported. Its net10.0 build serves NativeAOT-LLVM,
    // which has no threads on browser-wasm or WASI; a threaded browser runtime only loses its workers.
    public static bool IsMultithreadingSupported => !OperatingSystem.IsBrowser() && !OperatingSystem.IsWasi();
#endif
}
