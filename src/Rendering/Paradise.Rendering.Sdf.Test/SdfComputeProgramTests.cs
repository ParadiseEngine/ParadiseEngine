namespace Paradise.Rendering.Sdf.Test;

/// <summary>Every compute program the renderer ships, and every program a new renderer builds, as pipelines on the backend
/// the suite runs on.</summary>
/// <remarks>Dawn reports a pipeline its backend's compiler rejects as a validation error rather than
/// an exception, and dispatching that pipeline then does nothing. On D3D12, FXC rejected the grid
/// build's scan (a barrier in a loop it could not prove uniform, X3663), so the grid was never
/// written and every grid scene drew dark. Only a host whose Dawn runs on D3D12 catches that
/// compiler; elsewhere this checks that each entry point builds.
/// Not in parallel, like <see cref="SdfRendererGpuTests"/>.</remarks>
[NotInParallel]
public class SdfComputeProgramTests
{
    /// <summary>The renderer's programs, by the name <see cref="SdfContext.LoadProgram"/> takes.</summary>
    private static IEnumerable<string> Programs() =>
        typeof(SdfRenderer).Assembly.GetManifestResourceNames()
            .Where(resource => resource.EndsWith(".wgsl", StringComparison.Ordinal))
            .Select(resource => resource[..^".wgsl".Length])
            .Order(StringComparer.Ordinal);

    [Test]
    public async Task every_compute_program_builds_without_a_validation_error()
    {
        using var backend = TestFrame.Backend(4);
        if (backend is null) return;
        var failed = new List<string>();
        var built = 0;
        foreach (var name in Programs())
        {
            var program = SdfContext.LoadProgram(name);
            foreach (var module in program.Modules)
            {
                if ((module.Stage & ShaderStage.Compute) == 0) continue;
                TestBackend.PushValidationScope(backend);
                backend.DestroyComputePipeline(backend.CreateComputePipeline(program, module.EntryPoint));
                built++;
                var errors = TestBackend.PopValidationScope(backend);
                if (errors.Length > 0) failed.Add(name + ":" + module.EntryPoint + ": " + errors);
            }
        }
        // The grid build alone has 26 entry points; the cone, fallback and probe programs add more.
        await Assert.That(built).IsGreaterThan(30);
        await Assert.That(failed).IsEmpty();
    }

    [Test]
    public async Task a_new_renderer_builds_its_programs_up_front_without_a_validation_error()
    {
        using var backend = TestFrame.Backend(4);
        if (backend is null) return;
        TestBackend.PushValidationScope(backend);
        using (new SdfRenderer(backend, new FeatureSwitches(), 4, 4))
        {
        }
        await Assert.That(TestBackend.PopValidationScope(backend)).IsEmpty();
    }
}
