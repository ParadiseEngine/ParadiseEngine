using System.Numerics;
using System.Runtime.InteropServices;
using Paradise.Features;
using Paradise.Rendering.Graph;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>Copies a texture the frame published on its blackboard into a buffer, for a test to read its texels.</summary>
internal sealed class TextureCapture : IRenderFeature
{
    private readonly IReadbackRenderer _backend;
    private readonly string _result;
    private readonly uint _width;
    private readonly uint _height;
    private readonly ShaderProgramDesc _program = ShaderProgramLoader.Load(typeof(TextureCapture).Assembly, "Shaders.textureReadbackFixture");
    private readonly ComputePipelineHandle _pipeline;
    private readonly BufferHandle _texels;

    public TextureCapture(IReadbackRenderer backend, string result, uint width, uint height)
    {
        _backend = backend;
        _result = result;
        _width = width;
        _height = height;
        _pipeline = backend.CreateComputePipeline(_program);
        _texels = backend.CreateBuffer(new BufferDesc("TextureCapture", Bytes, BufferUsage.Storage | BufferUsage.CopySrc));
    }

    private ulong Bytes => (ulong)_width * _height * 16;

    public FeatureDefinition Definition { get; } = new("test.textureCapture", true);
    public FrameRequirements Requires => FrameRequirements.None;
    public void Resize(uint width, uint height) { }

    public Vector4[] Read() => MemoryMarshal.Cast<byte, Vector4>(_backend.ReadbackBuffer(_texels, 0, Bytes)).ToArray();

    public void Setup(in FrameContext frame)
    {
        if (!frame.Blackboard.TryGet(_result, out var texture)) return;
        frame.Graph.AddComputePass("Test.TextureCapture", RenderPassEvent.Overlay)
            .BindGroup(0, "Test.TextureCapture", ShaderPrograms.FindGroup(_program, 0),
                [GraphBinding.Texture(0, texture), GraphBinding.Buffer(1, _texels, 0, Bytes)])
            .NeverCull()
            .Record(this, static (TextureCapture self, ref PassRecording pass, int _) =>
            {
                pass.Encoder.SetComputePipeline(self._pipeline);
                pass.SetBindGroup(0);
                pass.Encoder.Dispatch(new DispatchCommand((self._width + 7) / 8, (self._height + 7) / 8, 1));
            });
    }

    public void Dispose()
    {
        _backend.DestroyComputePipeline(_pipeline);
        _backend.DestroyBuffer(_texels);
    }
}
