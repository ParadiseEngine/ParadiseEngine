using System;
using System.Collections.Generic;
using System.Numerics;
using Hexa.NET.ImGui;
using ImGuiApi = Hexa.NET.ImGui.ImGui;
using Paradise.WebGPU;

namespace Paradise.Ui.ImGui.Test;

/// <summary>Checks snapshot offsets, clipping and overlay pixels against real ImGui and
/// WebGPU.</summary>
/// <remarks>GPU tests skip without an adapter; ImGui tests run serially because its current context
/// is global.</remarks>
[NotInParallel]
public class ImGuiWebGpuRendererTests
{
    private const int Width = 256;
    private const int Height = 256;

    internal static WebGpuTestDevice? TryCreateDevice() => WebGpuTestDevice.TryCreate("Paradise.Ui.ImGui.Test");

    [Test]
    public async Task snapshot_concatenates_lists_and_matches_totals()
    {
        using var imgui = new ImGuiTestContext(Width, Height);
        var drawData = imgui.Frame(() => ImGuiTestContext.Panel("hello"));

        // Texture capture first, always: it is what stamps the ImTextureID the draw commands
        // carry, and reading a command's id before that trips an assert inside ImGui.
        ImGuiTextureCapture.CaptureFrom(drawData, new ImGuiTextureOps());
        var snapshot = new ImGuiDrawSnapshot();
        snapshot.Capture(drawData);

        await Assert.That(snapshot.VertexBytes).IsEqualTo(drawData.TotalVtxCount * ImGuiDrawSnapshot.VertexStride);
        await Assert.That(snapshot.IndexBytes).IsEqualTo(drawData.TotalIdxCount * sizeof(ushort));
        await Assert.That(snapshot.CommandCount).IsGreaterThan(0);
        // Every command's index range must land inside the concatenated buffers.
        for (var i = 0; i < snapshot.CommandCount; i++)
        {
            var command = snapshot.Commands[i];
            await Assert.That((int)(command.IndexOffset + command.ElementCount) * sizeof(ushort))
                .IsLessThanOrEqualTo(snapshot.IndexBytes);
        }
    }

    [Test]
    public async Task renders_a_window_over_a_composited_background()
    {
        using var imgui = new ImGuiTestContext(Width, Height);
        using var gpu = TryCreateDevice();
        if (gpu is null) return;

        using var renderer = new ImGuiWebGpuRenderer(gpu.Device, TextureFormat.RGBA8Unorm);
        var ops = new ImGuiTextureOps();

        // The font atlas reaches the renderer the way it does in production: as texture ops
        // captured off the frame, not as a one-shot atlas upload.
        var drawData = imgui.Frame(() => ImGuiTestContext.Panel("hello"));
        ImGuiTextureCapture.CaptureFrom(drawData, ops);
        var snapshot = new ImGuiDrawSnapshot();
        snapshot.Capture(drawData);
        var pending = new List<ImGuiTextureOp>();
        ops.DrainTo(pending);
        renderer.ApplyTextureOps(pending);

        var pixels = RenderOverGreen(gpu, renderer, snapshot);

        // Inside the window (title bar region): not the green background.
        await Assert.That(pixels.IsBackgroundAt(100, 50)).IsFalse();
        // Far corner: untouched composited background (green, LoadOp.Load held).
        var outside = pixels.At(Width - 8, Height - 8);
        await Assert.That(outside.R).IsEqualTo((byte)0);
        await Assert.That(Math.Abs(outside.G - 102)).IsLessThan(3); // 0.4 x 255 in a Unorm target
        await Assert.That(outside.B).IsEqualTo((byte)0);
    }

    /// <summary>Checks texture lookup retention during the fixed retirement delay and skipping after expiry.</summary>
    /// <remarks>The same snapshot is deliberately reused across the delay boundary.</remarks>
    [Test]
    public async Task a_destroyed_texture_keeps_drawing_until_the_snapshots_naming_it_are_gone()
    {
        using var imgui = new ImGuiTestContext(Width, Height);
        using var gpu = TryCreateDevice();
        if (gpu is null) return;

        using var renderer = new ImGuiWebGpuRenderer(gpu.Device, TextureFormat.RGBA8Unorm);
        var ops = new ImGuiTextureOps();
        var drawData = imgui.Frame(() => ImGuiTestContext.Panel("hello"));
        ImGuiTextureCapture.CaptureFrom(drawData, ops);
        var snapshot = new ImGuiDrawSnapshot();
        snapshot.Capture(drawData);
        var pending = new List<ImGuiTextureOp>();
        ops.DrainTo(pending);
        renderer.ApplyTextureOps(pending);
        var atlasId = snapshot.Commands[0].TextureId;

        await Assert.That(RenderOverGreen(gpu, renderer, snapshot).IsBackgroundAt(100, 50)).IsFalse();

        // ImGui asks for the atlas back — the frame that would replace this snapshot has not been
        // published yet, so the renderer is still handed the one that names it.
        renderer.ApplyTextureOps([ImGuiTextureOp.Destroy(atlasId)]);
        await Assert.That(RenderOverGreen(gpu, renderer, snapshot).IsBackgroundAt(100, 50)).IsFalse();

        // Once the delay is spent the texture really is freed, and the stale snapshot draws
        // nothing rather than sampling a destroyed texture.
        renderer.ApplyTextureOps([]);
        renderer.ApplyTextureOps([]);
        await Assert.That(RenderOverGreen(gpu, renderer, snapshot).IsBackgroundAt(100, 50)).IsTrue();
    }

    /// <summary>What the overlay creates on a renderer's device goes with it, and so the device goes with the renderer
    /// (#634).</summary>
    [Test]
    public async Task a_disposed_overlay_leaves_no_dawn_object_alive()
    {
        using var imgui = new ImGuiTestContext(Width, Height);
        var ops = new ImGuiTextureOps();
        var drawData = imgui.Frame(() => ImGuiTestContext.Panel("hello"));
        ImGuiTextureCapture.CaptureFrom(drawData, ops);
        var snapshot = new ImGuiDrawSnapshot();
        snapshot.Capture(drawData);
        var captured = new List<ImGuiTextureOp>();
        ops.DrainTo(captured);

        await DawnObjects.AssertNoneLeft(() =>
        {
            using var gpu = TryCreateDevice();
            if (gpu is null) return false;
            using var renderer = new ImGuiWebGpuRenderer(gpu.Device, TextureFormat.RGBA8Unorm);
            // Applied twice: the second replaces a live texture, which waits out its retirement and goes at disposal.
            renderer.ApplyTextureOps([.. captured]);
            RenderOverGreen(gpu, renderer, snapshot);
            renderer.ApplyTextureOps([.. captured]);
            RenderOverGreen(gpu, renderer, snapshot);
            return true;
        }).ConfigureAwait(false);
    }

    internal readonly record struct Readback(byte[] Pixels)
    {
        public (byte R, byte G, byte B) At(int x, int y)
        {
            var i = (y * Width + x) * 4;
            return (Pixels[i], Pixels[i + 1], Pixels[i + 2]);
        }

        /// <summary>True when nothing was drawn here — the clear colour survived.</summary>
        public bool IsBackgroundAt(int x, int y)
        {
            var (r, g, b) = At(x, y);
            return r == 0 && b == 0 && Math.Abs(g - 102) < 3; // 0.4 x 255 in a Unorm target
        }
    }

    /// <summary>Clear to green, draw <paramref name="snapshot"/> over it, and read the result
    /// back. Green because <see cref="ImGuiWebGpuRenderer.Render"/> composites with
    /// <c>LoadOp.Load</c>, so "still green" is exactly "this command did not draw".</summary>
    internal static Readback RenderOverGreen(WebGpuTestDevice gpu, ImGuiWebGpuRenderer renderer, ImGuiDrawSnapshot snapshot)
    {
        using var target = gpu.CreateTarget("ImGuiTest.Target", Width, Height, TextureFormat.RGBA8Unorm);
        using var view = target.CreateView();
        using (var encoder = gpu.Device.CreateCommandEncoder())
        {
            WebGpuTestDevice.Clear(encoder, view, new Color { G = 0.4, A = 1 });
            renderer.Render(encoder, view, Width, Height, snapshot);
            gpu.Submit(encoder);
        }
        return new Readback(gpu.Read(target, Width, Height));
    }

    [Test]
    public async Task host_texture_ids_below_the_reserved_floor_are_rejected()
    {
        using var gpu = TryCreateDevice();
        if (gpu is null) return;
        using var renderer = new ImGuiWebGpuRenderer(gpu.Device, TextureFormat.RGBA8Unorm);
        using var texture = gpu.CreateTarget("ImGuiTest.HostTexture", 4, 4, TextureFormat.RGBA8Unorm);
        using var view = texture.CreateView();

        // An id in ImGui's own space would be overwritten the moment ImGui created a texture
        // with that UniqueID, so it is refused rather than silently shadowed.
        await Assert.That(() => renderer.RegisterTexture(1, view))
            .Throws<ArgumentOutOfRangeException>();
        renderer.RegisterTexture(ImGuiWebGpuRenderer.FirstHostTextureId, view);

        // Unregistering has the same floor, and for a sharper reason: an ImGui-owned texture is
        // retired by its Destroy op, which also frees the GPU object and holds the lookup for the
        // destroy delay. Taking it away here would skip both.
        await Assert.That(() => renderer.UnregisterTexture(1)).Throws<ArgumentOutOfRangeException>();
        renderer.UnregisterTexture(ImGuiWebGpuRenderer.FirstHostTextureId);
        // Idempotent: unregistering what is not there is not an error.
        renderer.UnregisterTexture(ImGuiWebGpuRenderer.FirstHostTextureId);
    }

    /// <summary>Disposal releases everything and is safe to repeat: a second release of a native handle would free an
    /// object that is still in use, or crash.</summary>
    [Test]
    public async Task disposing_twice_is_a_no_op()
    {
        using var imgui = new ImGuiTestContext(Width, Height);
        using var gpu = TryCreateDevice();
        if (gpu is null) return;

        using var renderer = new ImGuiWebGpuRenderer(gpu.Device, TextureFormat.RGBA8Unorm);
        var ops = new ImGuiTextureOps();
        var drawData = imgui.Frame(() => ImGuiTestContext.Panel("hello"));
        ImGuiTextureCapture.CaptureFrom(drawData, ops);
        var snapshot = new ImGuiDrawSnapshot();
        snapshot.Capture(drawData);
        var pending = new List<ImGuiTextureOp>();
        ops.DrainTo(pending);
        renderer.ApplyTextureOps(pending);
        // Render once so the vertex/index buffers exist and there is something to free.
        RenderOverGreen(gpu, renderer, snapshot);

        await Assert.That(() => { renderer.Dispose(); renderer.Dispose(); }).ThrowsNothing();
    }
}
