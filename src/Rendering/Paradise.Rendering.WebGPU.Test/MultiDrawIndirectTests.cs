using System.Buffers;
using Paradise.Rendering.WebGPU.Internal;

namespace Paradise.Rendering.WebGPU.Test;

public class MultiDrawIndirectTests
{
    private static WebGpuRenderer? Create(WebGpuRendererOptions options)
    {
        try { return GpuRequirement.Accept(WebGpuRenderer.CreateHeadless(options, 8, 8)); }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter: {error.Message}");
            return null;
        }
    }

    [Test]
    public async Task without_unsafe_apis_the_device_has_no_multi_draw_and_refuses_the_command()
    {
        using var renderer = Create(new WebGpuRendererOptions { AllowUnsafeApis = false });
        if (renderer is null) return;
        await Assert.That(renderer.SupportsMultiDrawIndirect).IsFalse();
        var arguments = renderer.CreateBuffer(new BufferDesc("MultiDrawArguments", 40, BufferUsage.Indirect | BufferUsage.Storage));
        try
        {
            var writer = new ArrayBufferWriter<RenderCommand>();
            var encoder = new RenderCommandEncoder(writer);
            var pass = new RenderPassDesc(1, null);
            pass[0] = new ColorAttachmentDesc(RenderViewHandle.Invalid, LoadOp.Clear, StoreOp.Store, new ColorRgba(0, 0, 0, 1));
            encoder.BeginPass(0);
            encoder.MultiDrawIndexedIndirect(new MultiDrawIndexedIndirectCommand(arguments, 0, 2));
            encoder.EndPass();
            var stream = new RenderCommandStream(writer.WrittenMemory, new[] { pass });
            await Assert.That(() => renderer.Submit(in stream)).Throws<NotSupportedException>();
        }
        finally
        {
            renderer.DestroyBuffer(arguments);
        }
    }

    /// <summary>Direct3D 12 joins consecutive indirect draws without any optional feature, and its calls are bounded with
    /// multi-draw or without (#632); elsewhere only the multi-draws Dawn validates are (#627).</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task the_calls_a_pass_may_hold_follow_the_backend_and_its_multi_draw(bool allowUnsafeApis)
    {
        using var renderer = Create(new WebGpuRendererOptions { AllowUnsafeApis = allowUnsafeApis });
        if (renderer is null) return;
        var direct3D12 = renderer.Adapter.Backend == "Dawn on D3D12";
        await Assert.That(renderer.MergesIndirectDraws).IsEqualTo(direct3D12);
        await Assert.That(renderer.MaxIndirectCallsPerPass).IsEqualTo(
            direct3D12 ? WebGpuDevice.MaxDirect3D12IndirectCalls
            : renderer.SupportsMultiDrawIndirect ? WebGpuDevice.MaxValidatedMultiDraws
            : int.MaxValue);
    }

    /// <summary>Dawn's EncodeIndirectDrawValidationCommands gives each multi-draw its records, 28 bytes each where the
    /// shader reads the instance index, aligned to 256, in one storage binding.</summary>
    /// <param name="multiDraws">The pass's multi-draws; the first two rows are what #627 drew and what lost the device.</param>
    [Test]
    [Arguments(174_704, 24, true)]
    [Arguments(177_632, 24, false)]
    [Arguments(WebGpuDevice.MaxValidatedMultiDraws, 64, true)]
    [Arguments(WebGpuDevice.MaxDirect3D12IndirectCalls, 256, true)]
    public async Task the_multi_draws_a_pass_may_hold_fit_dawns_validation_with_every_record_one_dispatch_writes(int multiDraws, int records, bool fits)
    {
        var bytes = multiDraws * ((records * 28L + 255) & ~255L);
        await Assert.That(bytes <= 128L << 20).IsEqualTo(fits);
    }

    /// <summary>By default the device has multi-draw wherever Dawn offers it, which on Metal is nowhere.</summary>
    [Test]
    public async Task by_default_the_device_works_and_has_multi_draw_where_dawn_offers_it()
    {
        using var renderer = Create(new WebGpuRendererOptions());
        if (renderer is null) return;
        if (renderer.Adapter.Backend == "Dawn on D3D12") await Assert.That(renderer.SupportsMultiDrawIndirect).IsTrue();
        if (renderer.Adapter.Backend == "Dawn on Metal") await Assert.That(renderer.SupportsMultiDrawIndirect).IsFalse();
        renderer.RenderClearFrame(new ColorRgba(0, 1, 0, 1));
        var pixels = renderer.ReadbackColor(out _, out _);
        await Assert.That(pixels[1]).IsEqualTo((byte)255);
        await Assert.That(pixels[0] + pixels[2]).IsEqualTo(0);
    }
}
