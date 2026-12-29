using Paradise.Rendering.WebGPU;
using Paradise.WebGPU;
using WgBuffer = Paradise.WebGPU.Buffer;
using WgTexture = Paradise.WebGPU.Texture;
using WgTextureFormat = Paradise.WebGPU.TextureFormat;

namespace Paradise.Testing;

/// <summary>A Dawn device of a test's own, for code that draws on a device rather than through a renderer.</summary>
internal sealed class WebGpuTestDevice : IDisposable
{
    private WebGpuTestDevice(Instance instance, Adapter adapter, Device device)
    {
        Instance = instance;
        Adapter = adapter;
        Device = device;
        Queue = device.GetQueue();
    }

    public Instance Instance { get; }
    public Adapter Adapter { get; }
    public Device Device { get; }
    public Queue Queue { get; }

    /// <summary>A device, or null where the host has no Dawn or no adapter, after skipping the test or failing it where
    /// the run requires a GPU (<see cref="GpuRequirement"/>).</summary>
    public static WebGpuTestDevice? TryCreate(string label)
    {
        try
        {
            var instance = Wgpu.CreateInstance();
            var options = new RequestAdapterOptions { PowerPreference = PowerPreference.HighPerformance, FeatureLevel = FeatureLevel.Core };
            if (instance.Complete(instance.RequestAdapterAsync(options)).TryGetValue(out var adapter))
            {
                var requested = instance.Complete(adapter.RequestDeviceAsync(new DeviceDescriptor
                {
                    Label = System.Text.Encoding.UTF8.GetBytes(label),
                    UncapturedErrorCallbackInfo = new UncapturedErrorCallbackInfo
                    {
                        Callback = (_, type, message) => Console.Error.WriteLine($"[{label}][wgpu {type}] {message}"),
                    },
                }));
                if (requested.TryGetValue(out var device))
                    return GpuRequirement.Accept(new WebGpuTestDevice(instance, adapter, device), WebGpuRenderer.DescribeAdapter(device));
                adapter.Dispose();
            }
            instance.Dispose();
            GpuRequirement.Skip("No WebGPU adapter available.");
        }
        catch (DllNotFoundException error)
        {
            GpuRequirement.Skip($"WebGPU native library not loadable on this host: {error.Message}");
        }
        return null;
    }

    public (ErrorType Type, string Message) PopErrorScope() => Instance.PopErrorScope(Device);

    public void WaitForSubmittedWork() => Instance.Complete(Queue.OnSubmittedWorkDoneAsync());

    /// <summary>A texture to draw into and read back.</summary>
    public WgTexture CreateTarget(string label, uint width, uint height, WgTextureFormat format) =>
        Device.CreateTexture(new TextureDescriptor
        {
            Label = System.Text.Encoding.UTF8.GetBytes(label),
            Size = new Extent3D { Width = width, Height = height },
            Format = format,
            Usage = TextureUsage.RenderAttachment | TextureUsage.CopySrc,
            Dimension = TextureDimension._2D,
        });

    /// <summary>Records a pass that clears <paramref name="target"/> and draws nothing.</summary>
    public static void Clear(CommandEncoder encoder, TextureView target, Color color)
    {
        using var pass = encoder.BeginRenderPass(new RenderPassDescriptor
        {
            ColorAttachments = [new RenderPassColorAttachment { View = target, LoadOp = LoadOp.Clear, StoreOp = StoreOp.Store, ClearValue = color }],
        });
        pass.End();
    }

    /// <summary>Submits what <paramref name="encoder"/> recorded.</summary>
    public void Submit(CommandEncoder encoder)
    {
        using var commands = encoder.Finish();
        Queue.Submit([commands]);
    }

    /// <summary>The texture's four-byte texels, row after row without padding.</summary>
    public byte[] Read(WgTexture texture, uint width, uint height)
    {
        var padded = (width * 4 + 255u) & ~255u;
        var size = (nuint)(padded * height);
        using WgBuffer readback = Device.CreateBuffer(new BufferDescriptor
        {
            Label = "WebGpuTestDevice.Readback"u8,
            Size = size,
            Usage = BufferUsage.MapRead | BufferUsage.CopyDst,
        });
        using (var encoder = Device.CreateCommandEncoder())
        {
            encoder.CopyTextureToBuffer(
                new TexelCopyTextureInfo { Texture = texture },
                new TexelCopyBufferInfo { Buffer = readback, Layout = new TexelCopyBufferLayout { BytesPerRow = padded, RowsPerImage = height } },
                new Extent3D { Width = width, Height = height });
            Submit(encoder);
        }
        var mapping = Instance.Complete(readback.MapAsync(MapMode.Read, 0, size));
        if (mapping.Status != MapAsyncStatus.Success) throw new InvalidOperationException($"Readback failed: {mapping.Message}");
        var mapped = readback.GetConstMappedRange(0, size);
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
            mapped.Slice((int)(y * padded), (int)width * 4).CopyTo(pixels.AsSpan((int)(y * width * 4)));
        readback.Unmap();
        return pixels;
    }

    public void Dispose()
    {
        Queue.Dispose();
        Device.Destroy();
        Device.Dispose();
        Adapter.Dispose();
        Instance.Dispose();
    }
}
