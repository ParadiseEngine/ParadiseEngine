using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Paradise.Rendering.Graph;
using Paradise.Features;

namespace Paradise.Rendering.Pbr;

/// <summary>Draws depth-tested markers for the current relocated GI probes.</summary>
public sealed class ProbeGiDebugFeature : IRenderFeature, IEngineProgramUser
{
    private const string Program = "Shaders.probeDebug";

    [StructLayout(LayoutKind.Sequential)]
    private struct DebugUniforms
    {
        public Matrix4x4 ViewProjection;
        public Vector4 Right;
        public Vector4 Up;
    }

    private PipelineHandle _debugPipeline;
    private BufferHandle _debugUniformBuffer;
    private ShaderProgramDesc? _debugProgram;
    private GraphBinding[] _debugProbeBindings = [];

    private readonly PbrContext _ctx;

    internal ProbeGiDebugFeature(PbrContext ctx) => _ctx = ctx;

    public FeatureDefinition Definition => PbrFeatures.GiProbes;
    public FrameRequirements Requires => FrameRequirements.None;

    /// <summary>World-space radius of probe markers in metres.</summary>
    public float ProbeRadius { get; set; } = 0.08f;

    public void Resize(uint width, uint height) { }

    public void Setup(in FrameContext frame)
    {
        if (!frame.Blackboard.TryGet(ProbeFrameData.Key, out var probes) || probes.ProbeCount == 0
            || !frame.Blackboard.TryGet(PbrResults.GiIrradiance, out var irradiance)
            || !frame.Blackboard.TryGet(PbrResults.GiVisibility, out var visibility)) return;
        if (!_debugPipeline.IsValid)
        {
            _debugProgram = _ctx.Shaders.Load(Program);
            var mirror = default(DebugUniforms);
            ShaderMirror.Uniform(_debugProgram, "debug", ref mirror)
                .Field("viewProjection", ref mirror.ViewProjection)
                .Field("right", ref mirror.Right)
                .Field("up", ref mirror.Up)
                .End();
            _debugPipeline = CreatePipeline(_debugProgram);
            _debugUniformBuffer = _ctx.Renderer.CreateBuffer(new BufferDesc(
                "PbrProbeDebug", (ulong)Unsafe.SizeOf<DebugUniforms>(), BufferUsage.Uniform | BufferUsage.CopyDst));
        }

        Matrix4x4.Invert(_ctx.View, out var camera);
        var radius = Math.Clamp(ProbeRadius, 0.001f, 10f);
        var uniforms = new DebugUniforms
        {
            ViewProjection = _ctx.ViewProjection,
            Right = new Vector4(camera.M11, camera.M12, camera.M13, radius),
            Up = new Vector4(camera.M21, camera.M22, camera.M23, 0f),
        };
        _ctx.Renderer.UpdateBuffer<DebugUniforms>(_debugUniformBuffer, 0, MemoryMarshal.CreateReadOnlySpan(ref uniforms, 1));
        var graph = frame.Graph;
        graph.AddRasterPass("Gi.DebugProbes", RenderPassEvent.AfterTransparent)
            .Color(0, graph.Texture(PbrTargets.Hdr), LoadOp.Load)
            .Depth(graph.Texture(PbrTargets.Depth), LoadOp.Load)
            .BindGroup(0, "PbrProbeDebugCamera", ShaderPrograms.FindGroup(_debugProgram!, 0),
                [GraphBinding.Buffer(0, _debugUniformBuffer, 0, 96)])
            .BindGroup(3, "PbrProbeDebugStates", ShaderPrograms.FindGroup(_debugProgram!, 3),
                ProbeBindings.Write(ref _debugProbeBindings, _debugProgram!, irradiance, visibility, probes))
            .Record(this, RecordDebug, probes.ProbeCount);
    }

    private static void RecordDebug(ProbeGiDebugFeature self, ref PassRecording pass, int count)
    {
        pass.Encoder.SetPipeline(self._debugPipeline);
        pass.SetBindGroup(0);
        pass.SetBindGroup(3);
        pass.Encoder.Draw(new DrawCommand(6, (uint)count, 0, 0));
    }

    private PipelineHandle CreatePipeline(ShaderProgramDesc program) => _ctx.Renderer.CreatePipeline(program, PbrTargets.HdrFormat,
        depthStencilFormat: TextureFormat.Depth32Float, depthWriteEnabled: false, depthCompare: PbrTargets.NearerOrEqualDepth);

    void IEngineProgramUser.ProgramReplaced(string name, ShaderProgramDesc program)
    {
        if (name != Program || !_debugPipeline.IsValid) return;
        _ctx.Renderer.DestroyPipeline(_debugPipeline);
        _debugProgram = program;
        _debugPipeline = CreatePipeline(program);
    }

    public void Dispose()
    {
        if (_debugPipeline.IsValid) _ctx.Renderer.DestroyPipeline(_debugPipeline);
        if (_debugUniformBuffer.IsValid) _ctx.Renderer.DestroyBuffer(_debugUniformBuffer);
    }
}
