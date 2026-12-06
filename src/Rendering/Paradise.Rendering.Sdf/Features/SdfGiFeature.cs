using System.Numerics;
using System.Runtime.InteropServices;
using Paradise.Features;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Sdf;

/// <summary>Keeps a grid of irradiance probes lit by tracing the field from each of them.</summary>
/// <remarks>Two passes a frame, both before the scene: one traces every probe's rays, a texel
/// each, and one folds them into the probe atlas, blending with last frame's. With
/// <see cref="SdfGi.Visibility"/> a third folds how far the rays went into the distance atlas, by
/// which a lookup weighs each probe by whether it sees the point it lights. Each atlas is two
/// textures written in turn, so a frame reads the one before it. The scene pass finds the atlases
/// under <see cref="SdfResults.Probes"/> and <see cref="SdfResults.ProbeDistances"/>; in a frame
/// this feature does not run it lights from the sky alone. Which atlas is current, the ray
/// rotation and whether the atlases hold light advance only for frames the GPU ran
/// (<see cref="EndFrame"/>).</remarks>
public sealed class SdfGiFeature : IRenderFeature
{
    private readonly SdfContext _ctx;
    // The probe trace three times, as SdfSceneData.ProgramVariant picks: for the list or
    // hierarchy, for the grid of a large scene ([1]), and for the grid of a scene with instances ([2]).
    private readonly PipelineHandle[] _tracePipeline = new PipelineHandle[3];
    private readonly PipelineHandle _blendPipeline;
    private readonly PipelineHandle _distancePipeline;
    private readonly BindGroupLayoutDesc[] _traceLayout = new BindGroupLayoutDesc[3];
    private int _traceVariant;
    private readonly BindGroupLayoutDesc _blendLayout;
    private readonly BindGroupLayoutDesc _distanceLayout;
    private SdfProbeGrid _grid;
    private int _rays;
    private bool _visibility;
    private int _current;
    private int _frame;
    private bool _hasHistory;
    // What a frame leaves for the next once the GPU has run it: the atlas it wrote, the ray set it
    // used, whether the atlases hold light. A dropped or failed frame wrote nothing, so the next
    // frame reads the atlas and rotation the last submitted one left (#451).
    private (int Current, int Frame, bool HasHistory) _next;
    private bool _advancePending;
    private readonly GraphBinding[] _traceBindings = new GraphBinding[16];
    private readonly PipelineHandle?[] _cachedPipeline = new PipelineHandle?[3];
    private readonly BindGroupLayoutDesc[] _cachedLayout = new BindGroupLayoutDesc[3];
    private bool _cachedTrace;
    private GraphBinding Unused => GraphBinding.Buffer(63, _ctx.FieldCacheUniforms, 0, SdfContext.FieldCacheBytes);
    private static readonly TextureFormat[] s_rayDistanceFormat = [SdfTargets.ProbeFormat];

    internal SdfGiFeature(SdfContext ctx)
    {
        _ctx = ctx;
        var renderer = ctx.Renderer;
        for (var grid = 0; grid < 3; grid++)
        {
            var trace = SdfContext.LoadProgram("Shaders.sdfProbeTrace" + SdfSceneData.ProgramSuffix(grid));
            SdfUniformLayout.ValidateScene(trace, probes: true);
            _traceLayout[grid] = SdfContext.FindGroup(trace, 0);
            _tracePipeline[grid] = renderer.CreatePipeline(trace, SdfTargets.ProbeFormat, additionalColorFormats: s_rayDistanceFormat);
        }
        var blend = SdfContext.LoadProgram("Shaders.sdfProbeBlend");
        SdfUniformLayout.ValidateGi(blend);
        _blendLayout = SdfContext.FindGroup(blend, 0);
        _blendPipeline = renderer.CreatePipeline(blend, SdfTargets.ProbeFormat);
        var distances = SdfContext.LoadProgram("Shaders.sdfProbeDistances");
        SdfUniformLayout.ValidateGi(distances);
        _distanceLayout = SdfContext.FindGroup(distances, 0);
        _distancePipeline = renderer.CreatePipeline(distances, SdfTargets.ProbeFormat);
    }

    public FeatureDefinition Definition => SdfFeatures.Gi;
    public FrameRequirements Requires => FrameRequirements.None;

    /// <summary>The grid the last frame this feature ran in updated; empty before the first.</summary>
    public SdfProbeGrid Grid => _grid;

    /// <summary>Rays traced by the last frame this feature ran in.</summary>
    public int RaysTraced { get; private set; }

    /// <summary>Whether the last frame this feature traced its probes in folded the scene's instances.</summary>
    internal bool TracedInstances => RaysTraced > 0 && _traceVariant == 2;

    public void Resize(uint width, uint height)
    {
    }

    // Probes that sat out some frames describe a scene that may have moved on.
    public void OnEnabledChanged(bool enabled)
    {
        _hasHistory = false;
        RaysTraced = 0;
    }

    public void Setup(in FrameContext frame)
    {
        // A frame set up but never ended is one the GPU never ran.
        if (_advancePending) EndFrame(submitted: false);
        var settings = _ctx.Scene.Gi;
        if (!settings.Enabled)
        {
            // Probes that sit out a frame the GPU runs start over when they return.
            _next = (_current, _frame, false);
            _advancePending = true;
            RaysTraced = 0;
            return;
        }

        var grid = SdfGiMath.Fit(settings);
        var rays = Math.Clamp(settings.RaysPerProbe, 4, SdfGiMath.MaxRaysPerProbe);
        if (grid != _grid || rays != _rays)
        {
            // Moved or resized probes hold light from somewhere else: start over. Immediate, not
            // left for EndFrame: the atlases are recreated here, whether or not this frame runs.
            _grid = grid;
            _rays = rays;
            _hasHistory = false;
            _ctx.Targets.Ensure(SdfTargets.ProbeRays, SdfContext.Target((uint)rays, (uint)grid.Count, SdfTargets.ProbeFormat));
            _ctx.Targets.Ensure(SdfTargets.ProbeRayDistances, SdfContext.Target((uint)rays, (uint)grid.Count, SdfTargets.ProbeFormat));
            foreach (var atlas in SdfTargets.Probes)
                _ctx.Targets.Ensure(atlas, SdfContext.Target(grid.AtlasWidth, grid.AtlasHeight, SdfTargets.ProbeFormat));
            foreach (var atlas in SdfTargets.ProbeDistances)
                _ctx.Targets.Ensure(atlas, SdfContext.Target(grid.DistanceAtlasWidth, grid.DistanceAtlasHeight, SdfTargets.ProbeFormat));
        }
        // Distances are kept only while visibility reads them, so ones that sat out a frame
        // describe a scene that may have moved on: switching visibility on starts over as well.
        if (settings.Visibility && !_visibility) _hasHistory = false;
        _visibility = settings.Visibility;
        RaysTraced = rays * grid.Count;

        var data = _ctx.SceneData;
        data.Upload(_ctx);
        data.DeclareGridBuild(frame.Graph);
        _traceVariant = data.ProgramVariant;
        var uniforms = new SdfGiUniformsGpu
        {
            Origin = new Vector4(grid.Origin, grid.Spacing),
            Counts = new Vector4(grid.CountX, grid.CountY, grid.CountZ, grid.PerRow),
            Params = new Vector4(
                float.IsFinite(settings.Intensity) ? MathF.Max(settings.Intensity, 0f) : 1f,
                settings.Visibility ? 1f : 0f,
                NormalBias * grid.Spacing,
                rays),
            Update = new Vector4(
                _hasHistory && float.IsFinite(settings.Hysteresis) ? 1f - Math.Clamp(settings.Hysteresis, 0f, 0.99f) : 1f,
                float.IsFinite(settings.MaxRayDistance) ? MathF.Max(settings.MaxRayDistance, grid.Spacing) : 40f,
                ClearanceForValidity * grid.Spacing,
                _hasHistory && float.IsFinite(settings.Bounce) ? Math.Clamp(settings.Bounce, 0f, 1f) : 0f),
            RayRotation = SdfGiMath.FrameRotation(_frame),
        };
        _ctx.Renderer.UpdateBuffer<SdfGiUniformsGpu>(_ctx.GiUniforms, 0, MemoryMarshal.CreateReadOnlySpan(ref uniforms, 1));

        var previousName = SdfTargets.Probes[_current];
        var current = _current ^ 1;
        var graph = frame.Graph;
        var previous = graph.Texture(previousName);
        var previousView = _ctx.Targets.View(previousName);
        var target = graph.Texture(SdfTargets.Probes[current]);
        var rayTexture = graph.Texture(SdfTargets.ProbeRays);
        var rayDistances = graph.Texture(SdfTargets.ProbeRayDistances);
        var black = new ColorRgba(0f, 0f, 0f, 0f);
        var previousDistancesName = SdfTargets.ProbeDistances[_current];
        var previousDistances = graph.Texture(previousDistancesName);
        var previousDistancesView = _ctx.Targets.View(previousDistancesName);

        // Last frame's atlases are bound by view and declared as history: this frame has no pass
        // that writes them, and the bounce gain is zero until they hold something. Without
        // visibility no lookup reads distances, and the trace binds black in their place.
        var cacheBuilt = frame.Blackboard.TryGet(SdfResults.FieldCache, out var cacheVolume);
        var cacheHeld = !cacheBuilt && frame.Blackboard.TryGet(SdfResults.FieldCacheHeld, out cacheVolume);
        var cacheParity = default(GraphTexture);
        if (cacheBuilt) frame.Blackboard.TryGet(SdfResults.FieldCacheParity, out cacheParity);
        else if (cacheHeld) frame.Blackboard.TryGet(SdfResults.FieldCacheParityHeld, out cacheParity);
        _cachedTrace = (cacheBuilt || cacheHeld) && _traceVariant > 0;
        if (_cachedTrace && _cachedPipeline[_traceVariant] is null)
        {
            var program = SdfContext.LoadProgram("Shaders.sdfProbeTrace" + SdfSceneData.ProgramSuffix(_traceVariant) + "Cached");
            SdfUniformLayout.ValidateFieldCache(program);
            _cachedLayout[_traceVariant] = SdfContext.FindGroup(program, 0);
            _cachedPipeline[_traceVariant] = _ctx.Renderer.CreatePipeline(program, SdfTargets.ProbeFormat, additionalColorFormats: s_rayDistanceFormat);
        }
        var traceLayout = _cachedTrace ? _cachedLayout[_traceVariant] : _traceLayout[_traceVariant];
        var trace = graph.AddRasterPass("Sdf.ProbeTrace", RenderPassEvent.GlobalIllumination)
            .Color(0, rayTexture, LoadOp.Clear, clear: black)
            .Color(1, rayDistances, LoadOp.Clear, clear: black)
            .BindGroup(0, _cachedTrace ? "SdfProbeTraceCached" : "SdfProbeTrace", traceLayout, SdfContext.Declared(traceLayout,
            [
                !_cachedTrace ? Unused : cacheBuilt ? GraphBinding.Texture(18, cacheVolume) : GraphBinding.View(18, _ctx.Targets.View(SdfTargets.FieldCache)),
                !_cachedTrace ? Unused : GraphBinding.Sampler(19, _ctx.LinearClampSampler),
                !_cachedTrace ? Unused : GraphBinding.Buffer(20, _ctx.FieldCacheUniforms, 0, SdfContext.FieldCacheBytes),
                !_cachedTrace ? Unused : cacheBuilt ? GraphBinding.Texture(21, cacheParity) : GraphBinding.View(21, _ctx.Targets.View(SdfTargets.FieldCacheParity)),
                GraphBinding.Buffer(0, data.FrameBuffer, 0, SdfSceneData.FrameBytes),
                GraphBinding.Buffer(1, data.ShapeBuffer, 0, data.ShapeBytes),
                GraphBinding.View(2, previousView),
                GraphBinding.Buffer(3, _ctx.GiUniforms, 0, SdfContext.GiBytes),
                GraphBinding.Buffer(7, data.LightBuffer, 0, data.LightBytes),
                GraphBinding.Buffer(8, data.HierarchyBuffer, 0, data.HierarchyBytes),
                GraphBinding.Buffer(9, data.GridBuffer, 0, data.GridBytes),
                settings.Visibility ? GraphBinding.View(10, previousDistancesView) : GraphBinding.Texture(10, frame.Black),
                GraphBinding.Buffer(11, data.InstanceBuffer, 0, data.InstanceBytes),
                GraphBinding.Buffer(12, data.GroupShapeBuffer, 0, data.GroupShapeBytes),
            ], _traceBindings))
            .ReadsHistory(previous);
        if (settings.Visibility) trace.ReadsHistory(previousDistances);
        if (_cachedTrace && cacheHeld)
        {
            trace.ReadsHistory(cacheVolume);
            trace.ReadsHistory(cacheParity);
        }
        trace.Record(this, RecordTrace);
        // The atlas is next frame's history whether or not anything reads it this frame: with the
        // scene or the composite switched off nothing does, and the graph would cull the blend,
        // or keep it and infer a discarding store, while this feature still swaps atlases and
        // counts history.
        graph.AddRasterPass("Sdf.ProbeBlend", RenderPassEvent.GlobalIllumination, offset: 1)
            .NeverCull()
            .Color(0, target, LoadOp.Clear, StoreOp.Store, black)
            .BindGroup(0, "SdfProbeBlend", _blendLayout,
            [
                GraphBinding.Texture(0, rayTexture),
                GraphBinding.View(1, previousView),
                GraphBinding.Buffer(2, _ctx.GiUniforms, 0, SdfContext.GiBytes),
            ])
            .ReadsHistory(previous)
            .Record(this, RecordBlend);
        frame.Blackboard.Publish(SdfResults.Probes, target);
        if (settings.Visibility)
        {
            var distances = graph.Texture(SdfTargets.ProbeDistances[current]);
            graph.AddRasterPass("Sdf.ProbeDistances", RenderPassEvent.GlobalIllumination, offset: 2)
                .NeverCull()
                .Color(0, distances, LoadOp.Clear, StoreOp.Store, black)
                .BindGroup(0, "SdfProbeDistances", _distanceLayout,
                [
                    GraphBinding.Texture(0, rayDistances),
                    GraphBinding.View(1, previousDistancesView),
                    GraphBinding.Buffer(2, _ctx.GiUniforms, 0, SdfContext.GiBytes),
                ])
                .ReadsHistory(previousDistances)
                .Record(this, RecordDistances);
            frame.Blackboard.Publish(SdfResults.ProbeDistances, distances);
        }
        _next = (current, _frame + 1, true);
        _advancePending = true;
    }

    /// <summary>Makes the atlas this frame wrote the one the next frame reads, and moves the ray
    /// set on, but only when the frame was submitted.</summary>
    public void EndFrame(bool submitted)
    {
        if (!_advancePending) return;
        _advancePending = false;
        if (!submitted) return;
        (_current, _frame, _hasHistory) = _next;
    }

    // Fractions of the probe spacing: how far a lookup steps off its surface before weighing the
    // probes around it, and how far from every surface a probe is fully trusted.
    private const float NormalBias = 0.2f;
    private const float ClearanceForValidity = 0.05f;

    private static void RecordTrace(SdfGiFeature self, ref PassRecording pass, int _) =>
        SdfContext.DrawFullscreen(ref pass, self._cachedTrace ? self._cachedPipeline[self._traceVariant]!.Value : self._tracePipeline[self._traceVariant]);

    private static void RecordBlend(SdfGiFeature self, ref PassRecording pass, int _) =>
        SdfContext.DrawFullscreen(ref pass, self._blendPipeline);

    private static void RecordDistances(SdfGiFeature self, ref PassRecording pass, int _) =>
        SdfContext.DrawFullscreen(ref pass, self._distancePipeline);

    public void Dispose()
    {
        foreach (var trace in _tracePipeline) _ctx.Renderer.DestroyPipeline(trace);
        _ctx.Renderer.DestroyPipeline(_blendPipeline);
        _ctx.Renderer.DestroyPipeline(_distancePipeline);
    }
}
