using WebGpuSharp.FFI;
using WebGpuSharp.Internal;
using WebGpuSharp.Marshalling;

namespace Paradise.Rendering.WebGPU.Internal;

/// <summary>The native references a device's objects were created with and that no WebGPUSharp wrapper releases,
/// released when the device is disposed.</summary>
/// <remarks>
/// <para>WebGPUSharp 0.5.8 wraps a new object by adding a reference to the one Dawn returned it with, and the wrapper's
/// finalizer releases one of the two: <c>Device.CreateTexture</c>, <c>Texture.CreateView</c>, <c>Device.GetQueue</c>,
/// the adapter request and every other <c>FromHandle</c> but the device's and the encoders'. The other reference kept
/// the object for the life of the process, and one such object keeps its device, adapter and instance, whose backends
/// own the devices Dawn made on Direct3D 11 and Vulkan while it chose an adapter: about 140 MB, 48 threads and 2,300
/// handles for each renderer created and disposed on an RX 6900 XT (#612).</para>
/// <para>The engine records each object it makes that way and gives the first reference back when the device is
/// disposed, so the wrappers' finalizers then free the objects and, after the last of them, the instance. Not as each
/// object is destroyed: the release that frees an object runs Dawn's destructor on its thread, a finalizer's, and
/// Dawn's device is not thread-safe, so it must not happen while the device still draws.</para>
/// <para>It applies to the WebGPUSharp version it was verified against and holds nothing on another: releasing a
/// reference a fixed WebGPUSharp no longer leaves would free objects their wrappers still use.</para>
/// </remarks>
internal sealed unsafe class NativeReferences
{
    /// <summary>The WebGPUSharp version whose wrappers were verified to leave a reference behind.</summary>
    public static readonly Version VerifiedWebGpuSharp = new(0, 5, 8, 0);

    /// <summary>Whether the loaded WebGPUSharp is <see cref="VerifiedWebGpuSharp"/>.</summary>
    public static bool AppliesToLoadedWebGpuSharp { get; } =
        typeof(WebGpuSharp.Device).Assembly.GetName().Version == VerifiedWebGpuSharp;

    private readonly struct Held(nuint target, delegate*<nuint, void> release)
    {
        public readonly nuint Target = target;
        public readonly delegate*<nuint, void> Release = release;
    }

    private readonly bool _applies;
    private readonly List<Held> _held = [];
    private bool _released;

    public NativeReferences() : this(AppliesToLoadedWebGpuSharp)
    {
    }

    internal NativeReferences(bool applies) => _applies = applies;

    /// <summary>References recorded and not yet released.</summary>
    public int Count => _held.Count;

    /// <summary>Records the reference the object behind <paramref name="wrapper"/> was created with.</summary>
    /// <remarks>Call it once for each wrapper WebGPUSharp returns from a call that creates the object or returns a new
    /// reference to it. After <see cref="Release"/> the reference is released at once.</remarks>
    public void Hold<THandle>(WebGPUManagedHandleBase<THandle>? wrapper)
        where THandle : unmanaged, IEquatable<THandle>, IWebGpuHandle<THandle>
    {
        if (!_applies || wrapper is null) return;
        var handle = WebGPUMarshal.GetHandle(wrapper);
        if (THandle.IsNull(handle)) return;
        var target = THandle.AsPointer(ref handle);
        if (_released) ReleaseOne<THandle>(target);
        else _held.Add(new Held(target, &ReleaseOne<THandle>));
    }

    /// <summary>Releases every recorded reference, the last recorded first.</summary>
    public void Release()
    {
        _released = true;
        for (var i = _held.Count - 1; i >= 0; i--) _held[i].Release(_held[i].Target);
        _held.Clear();
    }

    private static void ReleaseOne<THandle>(nuint target) where THandle : unmanaged, IWebGpuHandle<THandle> =>
        THandle.Release(THandle.UnsafeFromPointer(target));
}
