using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>Stretches the color alone with a clamped bicubic filter, each frame by itself.</summary>
internal sealed class PlainStretch(PbrContext ctx) : IUpscaler
{
    private const string Program = "Shaders.stretch";
    private const string Target = "PbrUpscaledColor";

    private PipelineHandle _pipeline;
    private BindGroupLayoutDesc _layout = null!;

    public GraphTexture AddPasses(in FrameContext frame, in UpscalingInputs inputs)
    {
        WarmUp();
        ctx.Targets.Ensure(Target, ctx.OutputSizeTarget(PbrTargets.HdrFormat));
        var output = frame.Graph.Texture(Target);
        frame.Graph.AddRasterPass("Upscaling.Stretch", RenderPassEvent.BeforePost, 5)
            .Color(0, output, LoadOp.Clear)
            .BindGroup(0, "PbrStretch", _layout,
            [
                GraphBinding.Texture(0, inputs.Color),
            ])
            .Record(this, static (PlainStretch self, ref PassRecording pass, int _) => Fullscreen.Record(ref pass, self._pipeline));
        return output;
    }

    public void WarmUp()
    {
        if (_pipeline.IsValid) return;
        var program = ctx.Shaders.Load(Program);
        _layout = ShaderPrograms.FindGroup(program, 0);
        _pipeline = CreatePipeline(program);
    }

    private PipelineHandle CreatePipeline(ShaderProgramDesc program) =>
        ctx.Renderer.CreatePipeline(program, PbrTargets.HdrFormat);

    public void ProgramReplaced(string name, ShaderProgramDesc program)
    {
        if (name == Program && _pipeline.IsValid) EnginePrograms.Swap(ctx.Renderer, ref _pipeline, CreatePipeline(program));
    }

    public void Release() => ctx.Targets.Release(Target);

    public void Dispose()
    {
        Release();
        if (_pipeline.IsValid) ctx.Renderer.DestroyPipeline(_pipeline);
    }
}
