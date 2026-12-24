using System.Runtime.InteropServices;
using Paradise.Rendering.Graph;
using Paradise.Windowing;

namespace Paradise.Rendering.Vulkan.Test;

/// <summary>A window's swapchain: frames present, and a frame that fails after acquiring its image hands the image
/// back, so neither the images nor the acquire semaphores run out.</summary>
/// <remarks>Opens a plain Win32 window, so it runs on Windows with a desktop and skips elsewhere (CI runners).</remarks>
[NotInParallel]
public partial class SwapchainGpuTests
{
    private sealed class RecordingFailedException(string message) : Exception(message);

    private const uint WindowVisible = 0x10000000;
    private const uint OverlappedWindow = 0x00CF0000;
    private const uint RemoveMessage = 0x0001;

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowMessage
    {
        public nint Window;
        public uint Message;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public int X;
        public int Y;
        public uint Private;
    }

    [LibraryImport("user32", EntryPoint = "CreateWindowExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateWindowEx(uint exStyle, string className, string windowName, uint style, int x, int y, int width,
        int height, nint parent, nint menu, nint instance, nint parameter);

    [LibraryImport("user32", EntryPoint = "DestroyWindow")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyWindow(nint window);

    [LibraryImport("user32", EntryPoint = "PeekMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PeekMessage(out WindowMessage message, nint window, uint first, uint last, uint remove);

    [LibraryImport("user32", EntryPoint = "DispatchMessageW")]
    private static partial nint DispatchMessage(in WindowMessage message);

    private static void Pump()
    {
        while (PeekMessage(out var message, 0, 0, 0, RemoveMessage)) DispatchMessage(in message);
    }

    [Test]
    public async Task frames_that_fail_after_acquiring_hand_their_images_back()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("Opens a Win32 window.");
            return;
        }
        // The predefined STATIC class needs no registration; the window lives on this thread, which the test never leaves
        // before it is destroyed.
        var window = CreateWindowEx(0, "STATIC", "Paradise Vulkan swapchain test", OverlappedWindow | WindowVisible, 64, 64, 160, 160, 0, 0, 0, 0);
        if (window == 0)
        {
            Skip.Test("No desktop to open a window on.");
            return;
        }

        int failures = 0, presented = 0;
        try
        {
            VulkanRenderer renderer;
            try
            {
                renderer = GpuRequirement.Accept(VulkanRenderer.Create(new SurfaceDescriptor(SurfacePlatform.Win32, 0, window, 128, 128),
                    new VulkanRendererOptions { FramesInFlight = 2 }));
            }
            catch (VulkanUnavailableException error)
            {
                GpuRequirement.Skip($"No Vulkan device can present to a window: {error.Message}");
                return;
            }

            using (renderer)
            {
                var failing = new ClearFrame(new ColorRgba(1, 0, 0, 1));
                failing.Graph.AddHostPass("fails", RenderPassEvent.Overlay,
                    new VulkanHostPass(_ => throw new RecordingFailedException("The host pass failed.")), FrameGraph.Backbuffer);
                var fine = new ClearFrame(new ColorRgba(0, 1, 0, 1));

                // More failures in a row than the swapchain has images or acquire semaphores, then between good frames:
                // an image or semaphore a failure kept would break the validation layer's checks or block acquisition.
                for (var frame = 0; frame < 24; frame++)
                {
                    try
                    {
                        renderer.Submit(failing.Record());
                    }
                    catch (RecordingFailedException)
                    {
                        failures++;
                    }
                    if (frame >= 12 && renderer.TrySubmit(fine.Record())) presented++;
                    Pump();
                }
                for (var frame = 0; frame < 4; frame++)
                {
                    if (renderer.TrySubmit(fine.Record())) presented++;
                    Pump();
                }
            }
        }
        finally
        {
            DestroyWindow(window);
            Pump();
        }

        await Assert.That(failures).IsEqualTo(24);
        await Assert.That(presented).IsGreaterThan(8);
    }
}
