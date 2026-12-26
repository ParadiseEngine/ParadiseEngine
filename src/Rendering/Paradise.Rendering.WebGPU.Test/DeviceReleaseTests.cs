using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Paradise.Rendering.WebGPU.Internal;
using TUnit.Core;

namespace Paradise.Rendering.WebGPU.Test;

/// <summary>A disposed renderer's instance, adapter, device and objects are freed once WebGPUSharp's wrappers of them
/// are (#612).</summary>
public class DeviceReleaseTests
{
    private const int WarmUp = 2;
    private const int Renderers = 8;
    private const long BytesARenderer = 100L << 20;

    /// <summary>The engine releases the references WebGPUSharp leaves behind only for the version it was verified on.</summary>
    /// <remarks>On any other WebGPUSharp the engine releases nothing and a disposed renderer's device chain is never
    /// freed, as before #612. Before changing <see cref="NativeReferences.VerifiedWebGpuSharp"/>, read the new version's
    /// <c>FromHandle</c> methods: where they still add a reference to an object that was returned with one, raise the
    /// version; where they no longer do, <see cref="NativeReferences"/> has to go, since releasing a reference that is
    /// not there frees objects their wrappers still use.</remarks>
    [Test]
    public async Task the_loaded_webgpusharp_is_the_version_whose_references_the_engine_releases()
    {
        await Assert.That(typeof(WebGpuSharp.Device).Assembly.GetName().Version).IsEqualTo(NativeReferences.VerifiedWebGpuSharp);
        await Assert.That(NativeReferences.AppliesToLoadedWebGpuSharp).IsTrue();
    }

    /// <summary>Eight renderers created, used and disposed one after another leave on Windows fewer than 24 threads and
    /// 512 handles behind between them, and add less than 100 MB each to the process.</summary>
    /// <remarks>
    /// <para>Collected after the loop, since finalizers are what free WebGPUSharp's objects. Before #612's fix each
    /// renderer kept about 140 MB, 48 threads and 2,300 handles on Dawn's D3D12 backend (RX 6900 XT): its instance never
    /// died, and held the Direct3D 11 and Vulkan devices Dawn had made while choosing an adapter. Eight added 1,134 MB,
    /// 392 threads and 18,275 handles.</para>
    /// <para>The threads and handles are the exact measure: a device chain that is still alive holds its driver's. With
    /// the fix eight runs of this loop added none of either. The memory bound is a coarse one, because private bytes
    /// move with the allocator: those runs added 27 to 75 MB in all. Where an instance costs less than the bound, only
    /// the threads and handles show a leak.</para>
    /// </remarks>
    [Test]
    [NotInParallel]
    public async Task renderers_created_and_disposed_one_after_another_do_not_accumulate()
    {
        for (var i = 0; i < WarmUp; i++)
        {
            if (!CreateUseAndDispose()) return;
        }
        var before = Measure();
        for (var i = 0; i < Renderers; i++) CreateUseAndDispose();
        var after = Measure();

        Console.WriteLine($"{Renderers} renderers created and disposed: {(after.Bytes - before.Bytes) / 1048576.0:F1} MB, "
            + $"{after.Threads - before.Threads} threads, {after.Handles - before.Handles} handles");
        if (OperatingSystem.IsWindows())
        {
            await Assert.That(after.Threads - before.Threads).IsLessThan(24);
            await Assert.That(after.Handles - before.Handles).IsLessThan(512);
        }
        await Assert.That(after.Bytes - before.Bytes).IsLessThan(Renderers * BytesARenderer);
    }

    /// <summary>A device records each object made on it, keeps the record when the object is destroyed, and holds
    /// nothing once it is disposed.</summary>
    [Test]
    public async Task a_renderer_records_what_it_creates_and_releases_it_when_disposed()
    {
        WebGpuRenderer renderer;
        try
        {
            renderer = GpuRequirement.Accept(WebGpuRenderer.CreateHeadless(32, 32));
        }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip(error.Message);
            return;
        }
        using (renderer)
        {
            var references = renderer.DeviceForTest.References;
            // The adapter, the queue and the headless target's texture.
            await Assert.That(references.Count).IsEqualTo(3);

            var texture = renderer.CreateTexture(new TextureDesc(
                "Recorded", 4, 4, 1, 1, 1, TextureDimension.D2, TextureFormat.Rgba8Unorm, TextureUsage.TextureBinding));
            // The texture and its default view.
            await Assert.That(references.Count).IsEqualTo(5);
            renderer.DestroyTexture(texture);
            // Held until the device is disposed, not released as the object is destroyed.
            await Assert.That(references.Count).IsEqualTo(5);

            renderer.Dispose();
            await Assert.That(references.Count).IsEqualTo(0);
        }
    }

    /// <summary>Where Dawn has Direct3D 12, one instance holds it from before the first renderer, and stays the same
    /// one while renderers come and go.</summary>
    /// <remarks>Letting go of it after a removal is not exercised here: it would leave the rest of the process without
    /// what the instance is kept for.</remarks>
    [Test]
    public async Task direct3d_12_is_held_by_one_instance_while_renderers_come_and_go()
    {
        if (!CreateUseAndDispose()) return;
        if (!Direct3D12DeviceKeeper.IsKept)
        {
            Skip.Test("Dawn has no Direct3D 12 here.");
            return;
        }
        CreateUseAndDispose();
        await Assert.That(Direct3D12DeviceKeeper.IsKept).IsTrue();
        await Assert.That(Direct3D12DeviceKeeper.TimesTaken).IsEqualTo(1);
    }

    /// <summary>Only a report that the Direct3D device was removed makes the engine let go of that instance: a device
    /// Dawn refused to create, or one a host destroyed, does not.</summary>
    [Test]
    [Arguments(WebGpuSharp.DeviceLostReason.Unknown, "ID3D12Device::CreateDescriptorHeap failed with DXGI_ERROR_DEVICE_REMOVED (0x887A0005)", true)]
    [Arguments(WebGpuSharp.DeviceLostReason.FailedCreation, "Failed to create device: ID3D12Device::CreateDescriptorHeap failed with DXGI_ERROR_DEVICE_REMOVED (0x887A0005)", true)]
    [Arguments(WebGpuSharp.DeviceLostReason.FailedCreation, "Required limit (17) is greater than the supported limit (16).", false)]
    [Arguments(WebGpuSharp.DeviceLostReason.Unknown, "A valid external Instance reference no longer exists.", false)]
    [Arguments(WebGpuSharp.DeviceLostReason.Destroyed, "DXGI_ERROR_DEVICE_REMOVED", false)]
    public async Task only_a_removed_direct3d_device_counts_as_a_removal(WebGpuSharp.DeviceLostReason reason, string message, bool removal)
    {
        await Assert.That(Direct3D12DeviceKeeper.IsRemoval(reason, message)).IsEqualTo(removal);
    }

    // In a frame of its own, so that nothing of the renderer stays referenced when it returns.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool CreateUseAndDispose()
    {
        WebGpuRenderer renderer;
        try
        {
            renderer = GpuRequirement.Accept(WebGpuRenderer.CreateHeadless(32, 32));
        }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip(error.Message);
            return false;
        }
        using (renderer)
        {
            DrawWithEveryKindOfObject(renderer);
        }
        return true;
    }

    /// <summary>A compute pass into a storage texture and a raster pass that samples it, read back: buffers, a texture,
    /// views, a sampler, bind groups and their layouts, shader modules, a compute and a render pipeline.</summary>
    private static void DrawWithEveryKindOfObject(WebGpuRenderer renderer)
    {
        var compute = ShaderProgramLoader.Load(typeof(DeviceReleaseTests).Assembly, "Shaders.compute");
        var blit = ShaderProgramLoader.Load(typeof(DeviceReleaseTests).Assembly, "Shaders.computeBlit");
        var computePipeline = renderer.CreateComputePipeline(compute);
        var storage = renderer.CreateTexture(new TextureDesc(
            "ReleaseTarget", 32, 32, 1, 1, 1, TextureDimension.D2,
            TextureFormat.Rgba16Float, TextureUsage.StorageBinding | TextureUsage.TextureBinding));
        var storageView = renderer.CreateTextureView(new TextureViewDesc("ReleaseTargetView", storage, TextureViewDimension.D2, 0, 1));
        ReadOnlySpan<float> tint = [1f, 1f, 1f, 0f];
        var parameters = renderer.CreateBufferWithData(new BufferDesc("ReleaseParams", 0, BufferUsage.Uniform), tint);
        ReadOnlySpan<float> read = [1f];
        var readBuffer = renderer.CreateBufferWithData(new BufferDesc("ReleaseRead", 0, BufferUsage.Storage), read);
        var writeBuffer = renderer.CreateBuffer(new BufferDesc("ReleaseWrite", 4, BufferUsage.Storage));
        var computeGroup = renderer.CreateBindGroup(new BindGroupDesc("ReleaseCompute", compute.Layout.Groups[0], new[]
        {
            BindGroupEntryDesc.ForBuffer(0, parameters, 0, 16),
            BindGroupEntryDesc.ForBuffer(1, readBuffer, 0, 4),
            BindGroupEntryDesc.ForBuffer(2, writeBuffer, 0, 4),
            BindGroupEntryDesc.ForTextureView(3, storageView),
        }));
        var computeCommands = new ArrayBufferWriter<RenderCommand>(16);
        var computeEncoder = new RenderCommandEncoder(computeCommands);
        computeEncoder.BeginComputePass();
        computeEncoder.SetComputePipeline(computePipeline);
        computeEncoder.SetBindGroup(0, computeGroup);
        computeEncoder.Dispatch(new DispatchCommand(4, 4, 1));
        computeEncoder.EndComputePass();
        renderer.SubmitOffscreen(new RenderCommandStream(computeCommands.WrittenMemory, ReadOnlyMemory<RenderPassDesc>.Empty));

        var pipeline = renderer.CreatePipeline(blit, renderer.ColorFormat);
        var sampler = renderer.CreateSampler(new SamplerDesc(
            "ReleaseSampler", SamplerAddressMode.ClampToEdge, SamplerAddressMode.ClampToEdge, SamplerAddressMode.ClampToEdge,
            SamplerFilterMode.Linear, SamplerFilterMode.Linear, SamplerFilterMode.Nearest, 1));
        var blitGroup = renderer.CreateBindGroup(new BindGroupDesc("ReleaseBlit", blit.Layout.Groups[0], new[]
        {
            BindGroupEntryDesc.ForTextureView(0, storageView),
            BindGroupEntryDesc.ForSampler(1, sampler),
        }));
        var commands = new ArrayBufferWriter<RenderCommand>(16);
        var encoder = new RenderCommandEncoder(commands);
        encoder.BeginPass(0);
        encoder.SetPipeline(pipeline);
        encoder.SetBindGroup(0, blitGroup);
        encoder.Draw(new DrawCommand(3, 1, 0, 0));
        encoder.EndPass();
        var pass = new RenderPassDesc { ColorAttachmentCount = 1 };
        pass[0] = new ColorAttachmentDesc(RenderViewHandle.Invalid, LoadOp.Clear, StoreOp.Store, ColorRgba.Black);
        renderer.Submit(new RenderCommandStream(commands.WrittenMemory, new[] { pass }));
        if (renderer.ReadbackColor(out _, out _).AsSpan().IndexOfAnyExcept((byte)0) < 0)
            throw new InvalidOperationException("The renderer drew nothing.");
        // Destroyed while the renderer lives: their references are still released with the device.
        renderer.DestroyBindGroup(blitGroup);
        renderer.DestroyBuffer(writeBuffer);
    }

    private static (long Bytes, int Threads, int Handles) Measure()
    {
        for (var pass = 0; pass < 3; pass++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        using var process = Process.GetCurrentProcess();
        // Private bytes where the platform counts them as Windows does; elsewhere what the process has resident.
        return (OperatingSystem.IsWindows() ? process.PrivateMemorySize64 : process.WorkingSet64, process.Threads.Count, process.HandleCount);
    }
}
