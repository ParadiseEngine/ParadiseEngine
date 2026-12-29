using System.Runtime.InteropServices;
using Paradise.Windowing;

namespace Paradise.Rendering.WebGPU.Test;

/// <summary>Presenting to a native surface that nobody sees: a Metal layer without a window, or a hidden window.</summary>
public partial class SurfaceGpuTests
{
    [Test]
    public async Task a_surface_presents_and_is_captured_before_and_after_a_resize()
    {
        using var surface = HiddenSurface.CreateOrSkip();
        if (surface is null) return;
        using var renderer = CreateOrSkip(surface);
        if (renderer is null) return;

        for (var i = 0; i < 5; i++) renderer.RenderClearFrame(ColorRgba.Black);
        var before = await CaptureClearFrame(renderer, new ColorRgba(1, 0, 0, 1)).ConfigureAwait(false);
        renderer.Resize(333, 77);
        var after = await CaptureClearFrame(renderer, new ColorRgba(0, 0, 1, 1)).ConfigureAwait(false);

        await Assert.That((before.Width, before.Height)).IsEqualTo((200u, 100u));
        await Assert.That(before.Pixels.AsSpan(0, 4).ToArray()).IsEquivalentTo(Texel(renderer.ColorFormat, red: 255, blue: 0));
        await Assert.That((after.Width, after.Height)).IsEqualTo((333u, 77u));
        await Assert.That(after.Pixels.AsSpan(0, 4).ToArray()).IsEquivalentTo(Texel(renderer.ColorFormat, red: 0, blue: 255));
    }

    /// <summary>What Dawn autoreleases as it presents holds the device, and a .NET thread drains no pool by itself.</summary>
    [Test]
    [NotInParallel]
    public Task a_disposed_surface_renderer_leaves_no_dawn_object_alive() => DawnObjects.AssertNoneLeft(static () =>
    {
        using var surface = HiddenSurface.CreateOrSkip();
        if (surface is null) return false;
        using var renderer = CreateOrSkip(surface);
        if (renderer is null) return false;
        for (var i = 0; i < 5; i++) renderer.RenderClearFrame(ColorRgba.Black);
        renderer.Resize(333, 77);
        renderer.RenderClearFrame(ColorRgba.Black);
        return true;
    });

    private static Task<ColorReadback> CaptureClearFrame(WebGpuRenderer renderer, in ColorRgba color)
    {
        var capture = renderer.CaptureFrameAsync();
        renderer.RenderClearFrame(in color);
        return capture;
    }

    private static byte[] Texel(TextureFormat format, byte red, byte blue) =>
        format is TextureFormat.Bgra8Unorm or TextureFormat.Bgra8UnormSrgb ? [blue, 0, red, 255] : [red, 0, blue, 255];

    private static WebGpuRenderer? CreateOrSkip(HiddenSurface surface)
    {
        try
        {
            return GpuRequirement.Accept(new WebGpuRenderer(surface.Describe(200, 100), allowCapture: true));
        }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"WebGPU unavailable: {error.Message}");
            return null;
        }
    }

    private sealed partial class HiddenSurface(SurfacePlatform platform, nint handle) : IDisposable
    {
        public static HiddenSurface? CreateOrSkip()
        {
            if (OperatingSystem.IsMacOS())
            {
                NativeLibrary.Load("/System/Library/Frameworks/QuartzCore.framework/QuartzCore");
                return new HiddenSurface(SurfacePlatform.Cocoa, Send(GetClass("CAMetalLayer"), GetSelector("new")));
            }
            if (OperatingSystem.IsWindows())
            {
                // A window of the system's own class, never shown.
                var window = CreateWindow(0, "STATIC", null, 0, 0, 0, 200, 100, 0, 0, 0, 0);
                return window != 0
                    ? new HiddenSurface(SurfacePlatform.Win32, window)
                    : throw new InvalidOperationException($"No window: error {Marshal.GetLastPInvokeError()}.");
            }
            Skip.Test("A surface needs a display server here.");
            return null;
        }

        public SurfaceDescriptor Describe(uint width, uint height) => new(platform, 0, handle, width, height);

        public void Dispose()
        {
            if (platform == SurfacePlatform.Cocoa) Send(handle, GetSelector("release"));
            else DestroyWindow(handle);
        }

        [LibraryImport("/usr/lib/libobjc.dylib", EntryPoint = "objc_getClass", StringMarshalling = StringMarshalling.Utf8)]
        private static partial nint GetClass(string name);

        [LibraryImport("/usr/lib/libobjc.dylib", EntryPoint = "sel_registerName", StringMarshalling = StringMarshalling.Utf8)]
        private static partial nint GetSelector(string name);

        [LibraryImport("/usr/lib/libobjc.dylib", EntryPoint = "objc_msgSend")]
        private static partial nint Send(nint receiver, nint selector);

        [LibraryImport("user32", EntryPoint = "CreateWindowExW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
        private static partial nint CreateWindow(uint extendedStyle, string className, string? title, uint style,
            int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);

        [LibraryImport("user32")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool DestroyWindow(nint window);
    }
}
