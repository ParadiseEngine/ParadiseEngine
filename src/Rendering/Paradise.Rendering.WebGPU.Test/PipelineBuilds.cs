namespace Paradise.Rendering.WebGPU.Test;

/// <summary>Builds a pipeline now, as a stream that binds it would: with parallel creation (the default) nothing is built
/// before that.</summary>
internal static class PipelineBuilds
{
    public static PipelineHandle Build(this WebGpuRenderer renderer, PipelineHandle pipeline)
    {
        renderer.DeviceForTest.ResolvePipeline(pipeline);
        return pipeline;
    }

    public static ComputePipelineHandle Build(this WebGpuRenderer renderer, ComputePipelineHandle pipeline)
    {
        renderer.DeviceForTest.ResolveComputePipeline(pipeline);
        return pipeline;
    }
}
