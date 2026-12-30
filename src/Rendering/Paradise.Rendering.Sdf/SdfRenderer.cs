using System.Buffers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Paradise.Features;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Sdf;

/// <summary>The signed-distance-field scene renderer: a <see cref="RenderPipeline"/> of features
/// driven once per frame through a <see cref="FrameGraph"/>.</summary>
/// <remarks>A path of its own beside the PBR renderer, sharing only the backend contract. It
/// draws no meshes: the scene is a list of analytic shapes traced per pixel. Hosts extend the
/// frame through <see cref="Pipeline"/> and read <see cref="SdfTargets"/> by name.</remarks>
public sealed class SdfRenderer : IDisposable
{
    /// <summary>The most shapes a scene may hold.</summary>
    /// <remarks>The shape buffer starts at 256 shapes and doubles as a scene outgrows it, up to
    /// this bound (10 MiB, well inside WebGPU's default 128 MiB storage binding). Each ray tests
    /// every shape's bounds once and then samples only the shapes it can come near, so the bounds
    /// tests are what grows with the count; see the README for measurements.</remarks>
    public const int MaxShapes = 65536;

    /// <summary>The most instances a scene may place (<see cref="SdfScene.Instances"/>).</summary>
    /// <remarks>A grid entry holds an instance's index in 18 bits beside its shape's place in its
    /// group (<see cref="MaxGroupShapes"/>).</remarks>
    public const int MaxInstances = 1 << (31 - SdfGrid.InstanceShapeBits);

    /// <summary>The most shapes a group may hold (<see cref="SdfShapeGroup.Shapes"/>).</summary>
    public const int MaxGroupShapes = 1 << SdfGrid.InstanceShapeBits;

    /// <summary>The most lights a scene may hold.</summary>
    /// <remarks>The light buffer starts at 8 lights and doubles as a scene outgrows it. Every pixel
    /// visits every light, but a point or spot light whose range ends short of the pixel, or that
    /// faces away, costs it a few instructions and no shadow march; see the README.</remarks>
    public const int MaxLights = 256;

    private readonly IRenderer _renderer;
    private readonly SdfContext _ctx;

    /// <summary>The packed scene, for tests.</summary>
    internal SdfSceneData SceneData => _ctx.SceneData;
    private readonly FrameGraph _graph;
    private readonly ArrayBufferWriter<RenderCommand> _commandWriter = new(64);
    private bool _disposed;
    private bool _rendering;

    /// <param name="renderer">The backend the frame is submitted to.</param>
    /// <param name="switches">The process-wide feature configuration, read each frame;
    /// unconfigured hosts explicitly pass <c>new FeatureSwitches()</c>.</param>
    /// <param name="width">Frame width in pixels.</param>
    /// <param name="height">Frame height in pixels.</param>
    /// <param name="logger">Where frame-graph diagnostics go.</param>
    public SdfRenderer(IRenderer renderer, FeatureSwitches switches, uint width, uint height, ILogger? logger = null)
        : this(renderer, switches, width, height, logger, buildsProgramsUpFront: true)
    {
    }

    /// <summary>For tests, which draw a few frames each: without <paramref name="buildsProgramsUpFront"/> the scene and
    /// probe programs are built the first frame that runs them.</summary>
    internal SdfRenderer(IRenderer renderer, FeatureSwitches switches, uint width, uint height, ILogger? logger, bool buildsProgramsUpFront)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        ArgumentNullException.ThrowIfNull(switches);
        _renderer = renderer;
        _ctx = new SdfContext(renderer, width, height, buildsProgramsUpFront);
        _graph = new FrameGraph(_ctx.Targets, _ctx.BindGroups, logger ?? NullLogger.Instance);
        Pipeline = new RenderPipeline(_ctx.Width, _ctx.Height, switches);
        Pipeline
            .Add(new SdfParallelMarginsFeature(_ctx), SdfFeatureOrder.ParallelMargins)
            .Add(new SdfGiFeature(_ctx), SdfFeatureOrder.Gi)
            .Add(new SdfConeFeature(_ctx), SdfFeatureOrder.Cone)
            .Add(new SdfShadowMaskFeature(_ctx), SdfFeatureOrder.ShadowMask)
            .Add(new SdfSceneFeature(_ctx), SdfFeatureOrder.Scene)
            .Add(new SdfTemporalFeature(_ctx), SdfFeatureOrder.Temporal)
            .Add(new SdfBloomFeature(_ctx), SdfFeatureOrder.Bloom)
            .Add(new SdfCompositeFeature(_ctx), SdfFeatureOrder.Composite)
            .Add(new SdfFxaaFeature(_ctx), SdfFeatureOrder.Fxaa);
    }

    /// <summary>The features that make up a frame, in the order they set up.</summary>
    /// <remarks>A host adds its own through <see cref="RenderPipeline.Add"/> at an
    /// <see cref="SdfFeatureOrder"/> slot; they see the targets named in <see cref="SdfTargets"/>
    /// and the results named in <see cref="SdfResults"/>.</remarks>
    public RenderPipeline Pipeline { get; }

    /// <summary>The engine's feature configuration, as this renderer reads it every frame.</summary>
    public FeatureSwitches Switches => Pipeline.Switches;

    /// <summary>Whether the last <see cref="RenderFrame"/> went to the GPU; false before the first.</summary>
    /// <remarks>False where the backend dropped it (<see cref="IRenderer.TrySubmit"/>): on a lost or outdated surface, or in
    /// a browser while its pipelines are being built. A host that renders only on demand renders again until it is true.</remarks>
    public bool LastFrameSubmitted { get; private set; }

    /// <summary>The passes the last frame submitted, in the order a backend times them.</summary>
    public IReadOnlyList<string> LastPassNames => _graph.LivePassNames;

    public float AspectRatio => _ctx.Width / (float)_ctx.Height;

    public void Resize(uint width, uint height)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        if (width == _ctx.Width && height == _ctx.Height) return;
        _ctx.Resize(width, height);
        Pipeline.Resize(width, height);
    }

    /// <summary>Pack the scene, declare and compile its passes, then upload and submit.</summary>
    /// <exception cref="ArgumentException">The camera cannot be inverted, a shape is not a
    /// similarity transform of its primitive, or the scene exceeds <see cref="MaxShapes"/> or
    /// <see cref="MaxLights"/>.</exception>
    public void RenderFrame(SdfScene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_rendering) throw new InvalidOperationException("A render frame is already active.");
        _rendering = true;
        var submitted = false;
        try
        {
            _ctx.BeginFrame(scene);
            Pipeline.BeginFrame();
            Pipeline.PrepareFrame();
            _graph.Reset();
            Pipeline.Setup(_graph);

            _commandWriter.ResetWrittenCount();
            var stream = _graph.Compile(_commandWriter);
            _ctx.BindGroups.EndFrame();

            Pipeline.BeforeSubmit();
            submitted = _renderer.TrySubmit(in stream);
        }
        finally
        {
            LastFrameSubmitted = submitted;
            _ctx.SceneData.EndFrame(submitted);
            try { Pipeline.EndFrame(submitted); }
            finally { _rendering = false; }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        if (_rendering) throw new InvalidOperationException("Dispose the renderer between frames.");
        _disposed = true;
        // Features release their pipelines and buffers before the context retires what they bound.
        try
        {
            Pipeline.Dispose();
        }
        finally
        {
            _ctx.Dispose();
        }
    }
}
