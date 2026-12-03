using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Paradise.Features;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Sdf;

/// <summary>Temporal anti-aliasing for the SDF frame: jitters the eye rays within their pixels and
/// resolves them against a reprojected, neighbourhood-clamped history before bloom.</summary>
/// <remarks>Runs where <see cref="SdfScene.Temporal"/> is enabled. Before any pass uploads the
/// frame (<see cref="PrepareFrame"/>) it moves the camera by a point of an 8-sample Halton sequence
/// within a pixel, so the scene pass's rays and depths shift together and no field program changes.
/// The resolve is a pass of its own that reprojects through the unjittered cameras (no per-shape
/// motion), clamps to the current neighbourhood and advances <see cref="SdfResults.SceneColor"/> to
/// the history it writes. The jitter sample, the history being read and the previous camera
/// advance only for frames the GPU ran (#451).</remarks>
public sealed class SdfTemporalFeature : IRenderFeature
{
    /// <summary>Jitter samples before the sequence repeats.</summary>
    public const int SampleCount = 8;

    private readonly SdfContext _ctx;
    private readonly PipelineHandle _pipeline;
    private readonly BufferHandle _uniformBuffer;
    private readonly BindGroupLayoutDesc _layout;
    private uint _sample;
    private int _write;
    private bool _historyValid;
    private bool _active;
    private bool _recorded;
    private Matrix4x4 _previousViewProjection = Matrix4x4.Identity;

    internal SdfTemporalFeature(SdfContext ctx)
    {
        _ctx = ctx;
        var renderer = ctx.Renderer;
        var program = SdfContext.LoadProgram("Shaders.sdfTemporal");
        SdfUniformLayout.ValidateTemporal(program);
        _layout = SdfContext.FindGroup(program, 0);
        _pipeline = renderer.CreatePipeline(program, SdfTargets.HdrFormat);
        _uniformBuffer = renderer.CreateBuffer(new BufferDesc("SdfTemporalUniforms", UniformBytes, BufferUsage.Uniform | BufferUsage.CopyDst));
    }

    private static ulong UniformBytes => (ulong)Unsafe.SizeOf<SdfTemporalUniformsGpu>();

    public FeatureDefinition Definition => SdfFeatures.Temporal;
    public FrameRequirements Requires => FrameRequirements.None;

    /// <summary>Whether the last frame this feature resolved read a history.</summary>
    public bool HistoryReady { get; private set; }

    /// <summary>This frame's camera offset in pixels, x right and y down.</summary>
    public Vector2 JitterPixels { get; private set; }

    /// <summary>A sample of the jitter sequence, in pixels from the pixel's centre: Halton (2, 3)
    /// points 1 to <see cref="SampleCount"/>, which cover a pixel evenly within a few frames.</summary>
    public static Vector2 Jitter(uint sample) =>
        new(Halton(sample % SampleCount + 1, 2) - 0.5f, Halton(sample % SampleCount + 1, 3) - 0.5f);

    private static float Halton(uint index, uint radix)
    {
        var result = 0f;
        var fraction = 1f / radix;
        while (index > 0)
        {
            result += fraction * (index % radix);
            index /= radix;
            fraction /= radix;
        }
        return result;
    }

    /// <summary>Forgets the history and restarts the jitter sequence, for a host that cuts to
    /// another view.</summary>
    public void ResetHistory()
    {
        _historyValid = false;
        HistoryReady = false;
        _sample = 0;
        JitterPixels = Vector2.Zero;
    }

    public void Resize(uint width, uint height) => ResetHistory();

    public void OnEnabledChanged(bool enabled) => ResetHistory();

    public void PrepareFrame()
    {
        var settings = _ctx.Scene.Temporal;
        _active = settings.Enabled;
        _recorded = false;
        if (!_active)
        {
            JitterPixels = Vector2.Zero;
            return;
        }
        var reach = float.IsFinite(settings.JitterScale) ? Math.Clamp(settings.JitterScale, 0f, 2f) : 1f;
        JitterPixels = Jitter(_sample) * reach;
        _ctx.Jitter(JitterPixels);
    }

    public void Setup(in FrameContext frame)
    {
        if (!_active || !frame.Blackboard.TryGet(SdfResults.SceneColor, out var source)) return;
        foreach (var name in SdfTargets.TemporalHistory)
            _ctx.Targets.Ensure(name, _ctx.FrameTarget(SdfTargets.HdrFormat));

        var settings = _ctx.Scene.Temporal;
        HistoryReady = _historyValid;
        var uniforms = new SdfTemporalUniformsGpu
        {
            Screen = new Vector4(1f / frame.Width, 1f / frame.Height, frame.Width, frame.Height),
            Parameters = new Vector4(
                FiniteClamp(settings.HistoryWeight, 0f, 0.98f, 0.9f),
                FiniteClamp(settings.VarianceGamma, 0.5f, 3f, 1.25f),
                HistoryReady ? 1f : 0f, 0f),
            // Both cameras without their jitter: a history pixel stands for its pixel's centre, and
            // the jittered sample is taken as one of this pixel's, so a still camera maps each pixel
            // onto itself.
            InverseViewProjection = _ctx.UnjitteredInverseViewProjection,
            PreviousViewProjection = _previousViewProjection,
        };
        _ctx.Renderer.UpdateBuffer<SdfTemporalUniformsGpu>(_uniformBuffer, 0, MemoryMarshal.CreateReadOnlySpan(ref uniforms, 1));

        var graph = frame.Graph;
        var previousName = SdfTargets.TemporalHistory[1 - _write];
        var previous = graph.Texture(previousName);
        var output = graph.Texture(SdfTargets.TemporalHistory[_write]);
        // Last frame's history is bound by view and declared as history: nothing this frame writes it.
        graph.AddRasterPass("Sdf.Temporal", RenderPassEvent.BeforePost)
            // Next frame's history, whether or not anything after reads it this frame.
            .NeverCull()
            .Color(0, output, LoadOp.Clear, StoreOp.Store, new ColorRgba(0f, 0f, 0f, 1f))
            .BindGroup(0, "SdfTemporal", _layout,
            [
                GraphBinding.Buffer(0, _uniformBuffer, 0, UniformBytes),
                GraphBinding.Texture(1, source),
                GraphBinding.Texture(2, graph.Texture(SdfTargets.Depth)),
                GraphBinding.View(3, _ctx.Targets.View(previousName)),
                GraphBinding.Sampler(4, _ctx.LinearClampSampler),
            ])
            .ReadsHistory(previous)
            .Record(this, Record);
        frame.Blackboard.Advance(SdfResults.SceneColor, source, output);
    }

    private static float FiniteClamp(float value, float min, float max, float fallback) =>
        float.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;

    private static void Record(SdfTemporalFeature self, ref PassRecording pass, int _)
    {
        SdfContext.DrawFullscreen(ref pass, self._pipeline);
        self._recorded = true;
    }

    /// <summary>Makes this frame's resolve the next frame's history and moves the jitter on, only
    /// for a frame the GPU ran; a submitted frame without a resolve forgets the history.</summary>
    public void EndFrame(bool submitted)
    {
        if (!submitted) return;
        if (!_recorded)
        {
            ResetHistory();
            return;
        }
        _previousViewProjection = _ctx.UnjitteredViewProjection;
        _historyValid = true;
        _sample = (_sample + 1) % SampleCount;
        _write = 1 - _write;
    }

    public void Dispose()
    {
        _ctx.Renderer.DestroyPipeline(_pipeline);
        _ctx.Renderer.DestroyBuffer(_uniformBuffer);
    }
}
