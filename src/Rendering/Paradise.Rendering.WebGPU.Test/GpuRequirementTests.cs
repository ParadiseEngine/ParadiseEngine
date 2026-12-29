using Paradise.Rendering.WebGPU.Internal;

namespace Paradise.Rendering.WebGPU.Test;

/// <summary><c>PARADISE_REQUIRE_GPU</c> (#595): what its values ask, which adapters the hardware requirement refuses, and
/// how Dawn's adapter reads as a <see cref="GpuAdapterInfo"/>.</summary>
public class GpuRequirementTests
{
    private static readonly GpuAdapterInfo s_gpu = new("Dawn on D3D12", "AMD Radeon RX 6900 XT", "", GpuAdapterType.Discrete);
    private static readonly GpuAdapterInfo s_warp = new("Dawn on D3D12", "Microsoft Basic Render Driver", "", GpuAdapterType.Cpu);

    [Test]
    // The level by name: the enum is internal to each test project, and a test method is public.
    [Arguments(null, nameof(GpuRequirementLevel.None))]
    [Arguments("", nameof(GpuRequirementLevel.None))]
    [Arguments(" ", nameof(GpuRequirementLevel.None))]
    [Arguments("0", nameof(GpuRequirementLevel.None))]
    [Arguments("false", nameof(GpuRequirementLevel.None))]
    [Arguments("1", nameof(GpuRequirementLevel.Any))]
    [Arguments("true", nameof(GpuRequirementLevel.Any))]
    [Arguments("True", nameof(GpuRequirementLevel.Any))]
    [Arguments("hardware", nameof(GpuRequirementLevel.Hardware))]
    [Arguments("Hardware", nameof(GpuRequirementLevel.Hardware))]
    [Arguments(" hardware ", nameof(GpuRequirementLevel.Hardware))]
    public async Task the_variable_reads_as_no_requirement_any_adapter_or_hardware(string? value, string level)
    {
        await Assert.That(GpuRequirement.Parse(value)).IsEqualTo(Enum.Parse<GpuRequirementLevel>(level));
    }

    [Test]
    [Arguments("hardwar")]
    [Arguments("yes")]
    [Arguments("2")]
    [Arguments("software")]
    public async Task a_value_it_does_not_know_is_an_error_that_names_it_rather_than_no_requirement(string value)
    {
        var thrown = await Assert.That(() => GpuRequirement.Parse(value)).Throws<InvalidOperationException>();

        await Assert.That(thrown!.Message).Contains($"'{value}'");
        await Assert.That(thrown.Message).Contains(GpuRequirement.EnvironmentVariable);
    }

    [Test]
    [Arguments(nameof(GpuRequirementLevel.None))]
    [Arguments(nameof(GpuRequirementLevel.Any))]
    public async Task a_software_adapter_is_accepted_unless_hardware_is_required(string level)
    {
        var asked = Enum.Parse<GpuRequirementLevel>(level);

        await Assert.That(GpuRequirement.Refusal(s_warp, asked)).IsNull();
        await Assert.That(GpuRequirement.Refusal(null, asked)).IsNull();
    }

    [Test]
    public async Task requiring_hardware_refuses_a_software_adapter_by_name_and_accepts_a_gpu()
    {
        var refusal = GpuRequirement.Refusal(s_warp, GpuRequirementLevel.Hardware);

        await Assert.That(refusal).IsNotNull();
        await Assert.That(refusal!).Contains("Microsoft Basic Render Driver");
        await Assert.That(refusal).Contains("Dawn on D3D12");
        await Assert.That(refusal).Contains("PARADISE_REQUIRE_GPU=hardware");
        await Assert.That(GpuRequirement.Refusal(s_gpu, GpuRequirementLevel.Hardware)).IsNull();
    }

    [Test]
    public async Task requiring_hardware_refuses_a_backend_that_does_not_name_its_adapter()
    {
        await Assert.That(GpuRequirement.Refusal(null, GpuRequirementLevel.Hardware)).IsNotNull();
    }

    [Test]
    [Arguments(Paradise.WebGPU.AdapterType.DiscreteGPU, GpuAdapterType.Discrete)]
    [Arguments(Paradise.WebGPU.AdapterType.IntegratedGPU, GpuAdapterType.Integrated)]
    [Arguments(Paradise.WebGPU.AdapterType.CPU, GpuAdapterType.Cpu)]
    [Arguments(Paradise.WebGPU.AdapterType.Unknown, GpuAdapterType.Unknown)]
    public async Task dawns_adapter_type_carries_over(Paradise.WebGPU.AdapterType reported, GpuAdapterType type)
    {
        var adapter = WebGpuDevice.Describe(Paradise.WebGPU.BackendType.D3D12, reported, "Some adapter", "Some driver");

        await Assert.That(adapter.Type).IsEqualTo(type);
        await Assert.That(adapter.Backend).IsEqualTo("Dawn on D3D12");
        await Assert.That(adapter.Name).IsEqualTo("Some adapter");
        await Assert.That(adapter.Driver).IsEqualTo("Some driver");
    }

    [Test]
    public async Task warp_as_dawn_reports_it_is_software_and_an_adapter_dawn_cannot_type_goes_by_its_name()
    {
        var warp = WebGpuDevice.Describe(Paradise.WebGPU.BackendType.D3D12, Paradise.WebGPU.AdapterType.CPU, "Microsoft Basic Render Driver", null);
        var untypedWarp = WebGpuDevice.Describe(Paradise.WebGPU.BackendType.D3D12, Paradise.WebGPU.AdapterType.Unknown, "Microsoft Basic Render Driver", null);
        var untypedGpu = WebGpuDevice.Describe(Paradise.WebGPU.BackendType.Vulkan, Paradise.WebGPU.AdapterType.Unknown, "AMD Radeon RX 6900 XT", null);
        var nameless = WebGpuDevice.Describe(Paradise.WebGPU.BackendType.Vulkan, Paradise.WebGPU.AdapterType.Unknown, null, null);

        await Assert.That(warp.IsSoftware).IsTrue();
        await Assert.That(untypedWarp.IsSoftware).IsTrue();
        await Assert.That(untypedGpu.IsSoftware).IsFalse();
        await Assert.That(untypedGpu.IsIdentified).IsTrue();
        await Assert.That(nameless.Name).IsEqualTo("");
        await Assert.That(nameless.Driver).IsEqualTo("");
        await Assert.That(nameless.IsIdentified).IsFalse();
    }

    [Test]
    public async Task requiring_hardware_refuses_an_adapter_dawn_gave_neither_a_type_nor_a_name()
    {
        // What a failed adapter query leaves: not software by anything it says, and not shown to be a GPU either.
        var unidentified = WebGpuDevice.Describe(Paradise.WebGPU.BackendType.D3D12, Paradise.WebGPU.AdapterType.Unknown, null, null);
        var namedOnly = WebGpuDevice.Describe(Paradise.WebGPU.BackendType.D3D12, Paradise.WebGPU.AdapterType.Unknown, "AMD Radeon RX 6900 XT", null);

        var refusal = GpuRequirement.Refusal(unidentified, GpuRequirementLevel.Hardware);

        await Assert.That(refusal).IsNotNull();
        await Assert.That(refusal!).Contains("neither a type nor a name");
        await Assert.That(refusal).Contains("Dawn on D3D12");
        await Assert.That(GpuRequirement.Refusal(unidentified, GpuRequirementLevel.Any)).IsNull();
        await Assert.That(GpuRequirement.Refusal(namedOnly, GpuRequirementLevel.Hardware)).IsNull();
    }

    [Test]
    public async Task a_renderer_reports_the_adapter_dawn_runs_it_on()
    {
        WebGpuRenderer renderer;
        try
        {
            renderer = GpuRequirement.Accept(WebGpuRenderer.CreateHeadless(8, 8));
        }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter available on this host: {error.Message}");
            return;
        }

        using (renderer)
        {
            var adapter = renderer.Adapter;
            Console.WriteLine(adapter);
            await Assert.That(renderer.NativeDevice.GetAdapterInfo(out var native)).IsEqualTo(Paradise.WebGPU.Status.Success);
            await Assert.That(adapter.Backend).IsEqualTo($"Dawn on {native.BackendType}");
            await Assert.That(adapter.Name).IsEqualTo(native.Device);
            await Assert.That(adapter.Name.Length).IsGreaterThan(0);
            await Assert.That(adapter.IsIdentified).IsTrue();
            await Assert.That(adapter.Type == GpuAdapterType.Cpu).IsEqualTo(native.AdapterType == Paradise.WebGPU.AdapterType.CPU);
            await Assert.That(WebGpuRenderer.DescribeAdapter(renderer.NativeDevice)).IsEqualTo(adapter);
            await Assert.That(((IRenderer)renderer).Adapter).IsEqualTo(adapter);
        }
    }
}
