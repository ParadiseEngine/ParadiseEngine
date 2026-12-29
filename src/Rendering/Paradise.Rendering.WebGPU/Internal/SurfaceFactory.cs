using Paradise.Windowing;
using System;
using Paradise.WebGPU;
using WgSurfaceDescriptor = Paradise.WebGPU.SurfaceDescriptor;
using SurfaceDescriptor = Paradise.Windowing.SurfaceDescriptor;

namespace Paradise.Rendering.WebGPU.Internal;

/// <summary>OS-dispatched native surface creation. Maps a <see cref="SurfaceDescriptor"/> from
/// <c>Paradise.Windowing</c> onto the appropriate WebGPU surface source. The headless path is
/// rejected here: callers must skip surface creation entirely and
/// take the headless adapter path in <see cref="WebGpuDevice"/>.</summary>
internal static class SurfaceFactory
{
    public static Surface Create(Instance instance, in SurfaceDescriptor desc)
    {
        var native = desc.Platform switch
        {
            SurfacePlatform.Win32 => Win32(desc.WindowHandle),
            SurfacePlatform.Xlib => Xlib(desc.DisplayHandle, desc.WindowHandle),
            SurfacePlatform.Wayland => Wayland(desc.DisplayHandle, desc.WindowHandle),
            SurfacePlatform.Cocoa => MetalLayer(desc.WindowHandle),
            SurfacePlatform.Headless => throw new InvalidOperationException(
                "Headless surfaces must skip CreateSurface entirely and use the headless adapter path."),
            _ => throw new NotSupportedException($"Surface platform '{desc.Platform}' is not supported by the WebGPU backend."),
        };
        var surface = instance.CreateSurface(native);
        return surface != default
            ? surface
            : throw new InvalidOperationException($"Instance.CreateSurface returned null for platform '{desc.Platform}'.");
    }

    private static WgSurfaceDescriptor Win32(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) throw new ArgumentException("Win32 surface requires a non-null HWND.", nameof(hwnd));
        // Hinstance is optional in Dawn — leaving it null lets the implementation pick.
        return new WgSurfaceDescriptor { SurfaceSourceWindowsHWND = new SurfaceSourceWindowsHWND { Hwnd = hwnd } };
    }

    private static WgSurfaceDescriptor Xlib(IntPtr display, IntPtr window)
    {
        if (display == IntPtr.Zero) throw new ArgumentException("Xlib surface requires a non-null Display*.", nameof(display));
        if (window == IntPtr.Zero) throw new ArgumentException("Xlib surface requires a non-null Window XID.", nameof(window));
        return new WgSurfaceDescriptor
        {
            SurfaceSourceXlibWindow = new SurfaceSourceXlibWindow { Display = display, Window = (ulong)window.ToInt64() },
        };
    }

    private static WgSurfaceDescriptor Wayland(IntPtr display, IntPtr surface)
    {
        if (display == IntPtr.Zero) throw new ArgumentException("Wayland surface requires a non-null wl_display*.", nameof(display));
        if (surface == IntPtr.Zero) throw new ArgumentException("Wayland surface requires a non-null wl_surface*.", nameof(surface));
        return new WgSurfaceDescriptor
        {
            SurfaceSourceWaylandSurface = new SurfaceSourceWaylandSurface { Display = display, Surface = surface },
        };
    }

    private static WgSurfaceDescriptor MetalLayer(IntPtr metalLayer)
    {
        if (metalLayer == IntPtr.Zero) throw new ArgumentException("Cocoa surface requires a non-null CAMetalLayer*.", nameof(metalLayer));
        return new WgSurfaceDescriptor { SurfaceSourceMetalLayer = new SurfaceSourceMetalLayer { Layer = metalLayer } };
    }
}
