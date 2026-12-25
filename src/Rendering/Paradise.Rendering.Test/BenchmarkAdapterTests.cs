using Paradise.Rendering.Benchmarking;

namespace Paradise.Rendering.Test;

/// <summary>The benchmarks name their adapter and do not measure a software one unasked (#595).</summary>
public class BenchmarkAdapterTests
{
    private static readonly GpuAdapterInfo s_gpu = new("Dawn on D3D12", "AMD Radeon RX 6900 XT", "", GpuAdapterType.Discrete);
    private static readonly GpuAdapterInfo s_warp = new("Dawn on D3D12", "Microsoft Basic Render Driver", "", GpuAdapterType.Cpu);

    [Test]
    public async Task a_software_adapter_is_refused_by_name_unless_the_run_asks_for_it()
    {
        var refusal = BenchmarkAdapter.Refusal("Dawn (D3D12)", s_warp, allowSoftware: false);

        await Assert.That(refusal).IsNotNull();
        await Assert.That(refusal!).Contains("Microsoft Basic Render Driver");
        await Assert.That(refusal).Contains("Dawn (D3D12)");
        await Assert.That(refusal).Contains(BenchmarkAdapter.Option);
        await Assert.That(BenchmarkAdapter.Refusal("Dawn (D3D12)", s_warp, allowSoftware: true)).IsNull();
    }

    [Test]
    public async Task a_gpu_and_a_backend_that_names_no_adapter_are_measured()
    {
        await Assert.That(BenchmarkAdapter.Refusal("Dawn (D3D12)", s_gpu, allowSoftware: false)).IsNull();
        await Assert.That(BenchmarkAdapter.Refusal("Dawn (D3D12)", null, allowSoftware: false)).IsNull();
    }

    [Test]
    public async Task the_line_names_the_backend_and_its_adapter()
    {
        await Assert.That(BenchmarkAdapter.Line("Dawn (D3D12)", s_warp))
            .IsEqualTo("Dawn (D3D12) adapter: Dawn on D3D12, Microsoft Basic Render Driver, Cpu, software");
        await Assert.That(BenchmarkAdapter.Line("Vulkan", null)).IsEqualTo("Vulkan adapter: not reported by the backend");
    }
}
