using Paradise.Features;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>Copies a square frame's motion target, or another result of its layout, texel for texel as stored, into a buffer a test reads back.</summary>
internal sealed class MotionCapture : IRenderFeature
{
    private const int TexelBytes = 16;
    private readonly IReadbackRenderer _backend;
    private readonly uint _size;
    private readonly ShaderProgramDesc _program;
    private readonly ComputePipelineHandle _pipeline;
    private readonly BufferHandle _buffer;

    private readonly string _result;

    public MotionCapture(IReadbackRenderer backend, uint size, string result = PbrResults.MotionVectors)
    {
        _result = result;
        _backend = backend;
        _size = size;
        _program = ShaderProgramLoader.Load(typeof(MotionCapture).Assembly, "Shaders.motionReadbackFixture");
        _pipeline = backend.CreateComputePipeline(_program);
        _buffer = backend.CreateBuffer(new BufferDesc("MotionReadback", Bytes, BufferUsage.Storage | BufferUsage.CopySrc));
    }

    private ulong Bytes => (ulong)_size * _size * TexelBytes;

    public FeatureDefinition Definition => new("test.motionCapture." + _result, true, "Copies the motion target.");
    public FrameRequirements Requires => FrameRequirements.MotionVectors;
    public void Resize(uint width, uint height) { }
    public byte[] Read() => _backend.ReadbackBuffer(_buffer, 0, Bytes);

    public void Setup(in FrameContext frame)
    {
        if (!frame.Blackboard.TryGet(_result, out var motion)) return;
        frame.Graph.AddComputePass("Test.MotionCapture", RenderPassEvent.Overlay)
            .BindGroup(0, "Test.MotionCapture", ShaderPrograms.FindGroup(_program, 0),
            [
                GraphBinding.Texture(0, motion),
                GraphBinding.Buffer(1, _buffer, 0, Bytes),
            ])
            .NeverCull()
            .Record(this, static (MotionCapture self, ref PassRecording pass, int _) =>
            {
                pass.Encoder.SetComputePipeline(self._pipeline);
                pass.SetBindGroup(0);
                pass.Encoder.Dispatch(new DispatchCommand((self._size + 7) / 8, (self._size + 7) / 8, 1));
            }, 0);
    }

    public void Dispose()
    {
        _backend.DestroyComputePipeline(_pipeline);
        _backend.DestroyBuffer(_buffer);
    }
}
