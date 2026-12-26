using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>A process that creates and disposes renderers does not grow with each (#612).</summary>
public class RendererReleaseTests
{
    private const uint Size = 64;
    private const int WarmUp = 2;
    private const int Renderers = 6;
    private const long BytesARenderer = 100L << 20;

    /// <summary>Six PBR renderers, each on a backend of its own, drawn once and disposed one after another, leave on
    /// Windows fewer than 24 threads and 512 handles behind between them, and add less than 100 MB each to the process.</summary>
    /// <remarks>
    /// <para>Collected after the loop, since finalizers are what free the WebGPU backend's native objects. Before #612's
    /// fix each renderer kept about 150 MB, 50 threads and 2,300 handles on Dawn's D3D12 backend (RX 6900 XT): six added
    /// 878 MB, 300 threads and 13,738 handles, and a test class with a renderer a test ran out of memory.</para>
    /// <para>The threads and handles are the exact measure: a device chain that is still alive holds its driver's. The
    /// memory bound is a coarse one, because private bytes move with the allocator: with the fix the six added -39 MB
    /// run alone, and 219 MB with 2 threads and -2 handles at the end of this whole project's run. Where a Dawn instance
    /// costs less than the bound, only the threads and handles show a leak.</para>
    /// </remarks>
    [Test]
    [NotInParallel]
    public async Task renderers_created_and_disposed_one_after_another_do_not_accumulate()
    {
        for (var i = 0; i < WarmUp; i++)
        {
            if (!CreateDrawAndDispose()) return;
        }
        var before = Measure();
        for (var i = 0; i < Renderers; i++) CreateDrawAndDispose();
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

    // In a frame of its own, so that nothing of the renderer stays referenced when it returns.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool CreateDrawAndDispose()
    {
        IReadbackRenderer backend;
        try
        {
            backend = TestBackend.CreateHeadless(Size, Size);
        }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter: {error.Message}");
            return false;
        }
        using (backend)
        {
            using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
            var (vertices, indices) = Procedural.UnitCube();
            var material = pbr.Materials.AddMaterial(new PbrMaterialDesc { BaseColorFactor = new Vector4(0.7f, 0.35f, 0.15f, 1f), RoughnessFactor = 0.5f });
            var eye = new Vector3(1.5f, 1.2f, 3f);
            var scene = new PbrScene
            {
                Camera = new PbrCamera
                {
                    View = PbrMath.LookAt(eye, Vector3.Zero, Vector3.UnitY),
                    Projection = PbrMath.Perspective(MathF.PI / 4f, 1f, 0.1f, 40f),
                    Position = eye,
                },
                ClearColor = new ColorRgba(0, 0, 0, 1),
            };
            scene.Lights.Add(new PbrLight { Direction = Vector3.Normalize(new Vector3(0.3f, 0.8f, 0.6f)), Intensity = 1.5f });
            scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, material)]) });
            pbr.RenderFrame(scene);
            if (backend.ReadbackColor(out _, out _).AsSpan().IndexOfAnyExcept((byte)0, (byte)255) < 0)
                throw new InvalidOperationException("The renderer drew nothing.");
        }
        return true;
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
