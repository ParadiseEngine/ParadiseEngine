using System;
using Paradise.Windowing;
using Vortice.Vulkan;

namespace Paradise.Rendering.Vulkan.Internal;

/// <summary>Creates a <see cref="VkSurfaceKHR"/> from <c>Paradise.Windowing</c>'s native handles.</summary>
internal static unsafe partial class SurfaceFactory
{
    public static VkSurfaceKHR Create(VkInstanceApi api, in SurfaceDescriptor desc)
    {
        VkSurfaceKHR surface;
        VkResult result;
        switch (desc.Platform)
        {
            case SurfacePlatform.Win32:
            {
                if (desc.WindowHandle == 0) throw new ArgumentException("A Win32 surface needs an HWND.", nameof(desc));
                var info = new VkWin32SurfaceCreateInfoKHR { hwnd = desc.WindowHandle, hinstance = GetModuleHandleW(null) };
                result = api.vkCreateWin32SurfaceKHR(&info, &surface);
                break;
            }
            case SurfacePlatform.Xlib:
            {
                if (desc.DisplayHandle == 0 || desc.WindowHandle == 0)
                    throw new ArgumentException("An Xlib surface needs a Display* and a Window.", nameof(desc));
                var info = new VkXlibSurfaceCreateInfoKHR { dpy = desc.DisplayHandle, window = (ulong)desc.WindowHandle };
                result = api.vkCreateXlibSurfaceKHR(&info, &surface);
                break;
            }
            case SurfacePlatform.Wayland:
            {
                if (desc.DisplayHandle == 0 || desc.WindowHandle == 0)
                    throw new ArgumentException("A Wayland surface needs a wl_display* and a wl_surface*.", nameof(desc));
                var info = new VkWaylandSurfaceCreateInfoKHR { display = desc.DisplayHandle, surface = desc.WindowHandle };
                result = api.vkCreateWaylandSurfaceKHR(&info, &surface);
                break;
            }
            case SurfacePlatform.Cocoa:
            {
                if (desc.WindowHandle == 0) throw new ArgumentException("A Cocoa surface needs a CAMetalLayer* (MoltenVK).", nameof(desc));
                var info = new VkMetalSurfaceCreateInfoEXT { pLayer = desc.WindowHandle };
                result = api.vkCreateMetalSurfaceEXT(&info, &surface);
                break;
            }
            default:
                throw new NotSupportedException($"Surface platform '{desc.Platform}' is not supported by the Vulkan backend.");
        }
        if (result != VkResult.Success)
            throw new VulkanUnavailableException($"Creating a {desc.Platform} surface failed: {result}. The loader may lack the platform's surface extension.");
        return surface;
    }

    [System.Runtime.InteropServices.LibraryImport("kernel32", EntryPoint = "GetModuleHandleW")]
    private static partial nint GetModuleHandleW(char* moduleName);
}
