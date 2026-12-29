using Paradise.Features;
using Paradise.Rendering.Benchmarking;
using Paradise.Rendering.Vulkan;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Sdf.Test;

/// <summary>The benchmarks' continuous mode (#526) on a real GPU: a short run of a small scene with two frames in
/// flight accounts for every frame it rendered.</summary>
/// <remarks>Not in parallel, like <see cref="SdfRendererGpuTests"/>.</remarks>
[NotInParallel]
public class ContinuousRunGpuTests
{
    private const uint Size = 32;
    private const int InFlight = 2;

    [Test]
    public async Task a_short_continuous_run_accounts_for_every_frame()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var sdf = TestFrame.Renderer(backend, new FeatureSwitches(), Size, Size);
        var scene = TestFrame.ParityScene();
        var timed = backend.SupportsPassTiming;
        backend.PassTimingEnabled = timed;
        var settings = new ContinuousSettings(Warmup: 3, Frames: 12, Observe: true, ReadTimings: timed);

        var summary = ContinuousRun.Execute(new RendererSignals(backend), settings, phases: 0, (_, _) => sdf.RenderFrame(scene));

        await Assert.That(summary.Unsubmitted).IsEqualTo(0);
        await Assert.That(summary.Unfinished).IsEqualTo(0);
        // Every measured frame had an ID of its own, one after another, after the warm-up's.
        await Assert.That(summary.FirstFrame).IsEqualTo(4UL);
        await Assert.That(summary.LastFrame).IsEqualTo(15UL);
        await Assert.That(backend.CompletedFrames).IsEqualTo(backend.SubmittedFrames);
        await Assert.That(summary.MaxInFlight).IsBetween(1UL, (ulong)InFlight);
        // Timed (Vulkan, or Dawn built with profiling), every frame's timings were read; untimed, none were sought.
        await Assert.That(summary.TimingsMissed).IsEqualTo(0);
        await Assert.That(summary.TimingsRead).IsEqualTo(timed ? settings.Frames : 0);
        if (timed) await Assert.That(summary.PassSumP50).IsNotNull();
    }

    [Test]
    public async Task the_control_run_finishes_every_frame_without_observing()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var sdf = TestFrame.Renderer(backend, new FeatureSwitches(), Size, Size);
        var scene = TestFrame.ParityScene();
        backend.PassTimingEnabled = false;
        var settings = new ContinuousSettings(Warmup: 2, Frames: 8, Observe: false, ReadTimings: false);

        var summary = ContinuousRun.Execute(new RendererSignals(backend), settings, phases: 0, (_, _) => sdf.RenderFrame(scene));

        await Assert.That(summary.Unsubmitted).IsEqualTo(0);
        await Assert.That(summary.Unfinished).IsEqualTo(0);
        await Assert.That(summary.LastFrame - summary.FirstFrame + 1).IsEqualTo((ulong)settings.Frames);
        await Assert.That(summary.MaxInFlight).IsEqualTo(0UL);
    }

    // TestBackend's renderers keep one headless frame in flight; this one allows two, as the benchmarks do.
    private static IReadbackRenderer? Backend()
    {
        try
        {
            return TestBackend.IsVulkan
                ? GpuRequirement.Accept(VulkanRenderer.CreateHeadless(new VulkanRendererOptions { HeadlessFramesInFlight = InFlight }, Size, Size))
                : GpuRequirement.Accept(WebGpuRenderer.CreateHeadless(new WebGpuRendererOptions { HeadlessFramesInFlight = InFlight }, Size, Size));
        }
        catch (Exception error) when (error is AdapterUnavailableException or VulkanUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No GPU: {error.Message}");
            return null;
        }
    }
}
