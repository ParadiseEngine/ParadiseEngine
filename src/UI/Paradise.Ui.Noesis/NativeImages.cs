using System.Collections.Concurrent;
using Paradise.WebGPU;

namespace Paradise.Ui.Noesis;

/// <summary>A native texture and its view, released together and once.</summary>
/// <remarks>Released, not destroyed: commands recorded and not yet submitted may use it, and Dawn frees its storage once
/// they have run.</remarks>
internal sealed class NativeImage(Texture texture, TextureView view)
{
    private bool _released;

    public Texture Texture { get; } = texture;
    public TextureView View { get; } = view;

    public void Release()
    {
        if (_released) return;
        _released = true;
        View.Dispose();
        Texture.Dispose();
    }
}

/// <summary>The native images behind the textures and render targets Noesis holds.</summary>
/// <remarks>Noesis alone knows when it is done with one: its managed object is then finalized, on the finalizer's
/// thread, where Dawn's device must not be used. The finalizer retires the image and the render thread releases it
/// (<see cref="ReleaseRetired"/>). What Noesis still holds when the device goes is released with it.</remarks>
internal sealed class NativeImages
{
    private readonly HashSet<NativeImage> _live = [];
    private readonly ConcurrentQueue<NativeImage> _retired = new();

    /// <summary>Images not yet released.</summary>
    public int Count => _live.Count;

    public NativeImage Add(Texture texture)
    {
        var image = new NativeImage(texture, texture.CreateView());
        _live.Add(image);
        return image;
    }

    /// <summary>Hands an image back; callable from any thread.</summary>
    public void Retire(NativeImage image) => _retired.Enqueue(image);

    /// <summary>Releases what was retired since the last call, on the render thread.</summary>
    public void ReleaseRetired()
    {
        while (_retired.TryDequeue(out var image))
        {
            if (_live.Remove(image)) image.Release();
        }
    }

    /// <summary>Releases every image, on the render thread.</summary>
    public void ReleaseAll()
    {
        foreach (var image in _live) image.Release();
        _live.Clear();
        _retired.Clear();
    }
}
