using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Paradise.Features;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>Stabilized directional cascades and a dynamic atlas shared with local lights.
/// Each tile is rendered through its own viewport in one depth pass. A whole light's faces are
/// admitted together; atlas pressure lowers their resolution before dropping the light.</summary>
public sealed partial class ShadowFeature : IRenderFeature, IEngineProgramUser
{
    /// <summary>The shadow views a frame plans until a host sets <see cref="ViewBudget"/>: 64 point lights' faces.</summary>
    public const int DefaultViewBudget = 384;

    private const uint DefaultMapSize = 1024;
    private const string Program = "Shaders.shadow";
    private const string InstancedProgram = "Shaders.shadowInstanced";
    private const string CutoutProgram = "Shaders.shadowCutout";
    private const string CutoutInstancedProgram = "Shaders.shadowCutoutInstanced";
    private const string ClearProgram = "Shaders.shadowClear";
    private const int InitialViews = 64;

    /// <summary>The frames a light that went dark keeps its place in the atlas: four seconds at 60 a second.</summary>
    /// <remarks>A light that flickers or blinks faster than this costs no more than one that stays on: its tiles, and those of
    /// the lights it shares the atlas with, are where they were when it comes back. One dark for longer gives its
    /// place up, and is redrawn once if it returns.</remarks>
    internal const int HeldFrames = 240;

    private readonly PbrContext _ctx;
    private readonly DepthBatching _batches = new();
    private readonly InstancePages<ShadowDrawUniformsGpu> _instances;
    private BindGroupLayoutDesc? _instancesGroup;
    private ShaderProgramDesc? _instancedProgram;
    private PipelineHandle _instancedPipeline;
    private PipelineHandle _instancedSkinnedPipeline;
    private ShaderProgramDesc _program;
    private PipelineHandle _pipeline;
    private PipelineHandle _skinnedPipeline;
    // Alpha-tested casters, by [instanced, skinned]: they bind the material in group 2 and discard.
    private ShaderProgramDesc? _cutoutProgram;
    private ShaderProgramDesc? _cutoutInstancedProgram;
    private readonly PipelineHandle[] _cutoutPipelines = new PipelineHandle[4];
    private readonly DrawRingPages _drawUniforms;
    private readonly JointBinding _jointGroup;
    // Casters a surface shader places or cuts out, drawn by its depth program: the main pass's draw uniforms with the
    // light's transform for mvp, one draw at a time (ring) or a batch's in a row (instances, at binding 3).
    private DrawRingPages? _surfaceDraws;
    private readonly InstancePages<DrawUniformsGpu> _surfaceInstances;
    private uint _mapSize = DefaultMapSize;
    private float _blurTexels = 3f;
    private uint _allocatedAtlasSize;
    private uint _atlasSize = 4096;
    private readonly ShadowAtlasAllocator _atlas = new();
    private readonly List<ShadowAtlasRequest> _requests = [];

    private readonly List<ShadowView> _views = [];
    // The views of dark lights that keep their place (HeldFrames): a tile each, never drawn and told to nobody.
    private readonly List<ShadowView> _held = [];
    // By the light's index in the scene, the frames since it was last lit.
    private int[] _darkFrames = new int[64];
    private GpuDrivenFrameData _gpu;
    private readonly GpuShadowCasters _gpuCasters;
    private readonly ShadowSizeMemory _sizeMemory = new();
    private SizeCulling _size;
    // Of the view being recorded: its index, clip w and texel scale, which its casters are measured with.
    private int _sizeView;
    private Matrix4x4 _sizeVp;
    private float _sizeScale;
    private PbrCullCounts _culled;
    // By the light's index in the scene, as long as the most lights a scene has held (EnsureLights).
    private int[] _firstView = new int[64];
    private int[] _viewCount = new int[64];
    // Retained in the light record for custom shaders; built-ins use per-view texel sizes.
    private float[] _texelWorld = new float[64];

    // Point lights' casters (#506 item 4). Every face of a point light lies inside the cube of
    // half-size its far plane around the light, so a caster whose world box misses that cube is
    // outside all six. The light's first face lists the casters left, and its faces test only those,
    // where each face would test every caster of the frame. World boxes are computed once a frame.
    private int[] _lightCasters = [];
    private int _lightCasterCount;
    private int _lightCastersCulled;
    private int _listedLight = -1;
    private Vector3[] _casterMin = [];
    private Vector3[] _casterMax = [];
    private bool _casterBoundsReady;

    // Local views keep their tiles between frames (#523): which views this frame draws, whether its pass
    // loads the atlas (and so clears each redrawn tile itself), and whether the pass was recorded at all.
    private readonly ShadowViewCache _cache = new();
    // By view, as long as the most views a frame has planned (PlanRedraws).
    private bool[] _redraw = new bool[InitialViews];
    private int _viewBudget = DefaultViewBudget;
    private bool _loadAtlas;
    private bool _atlasRecorded;
    private ShadowCacheStatistics _cacheStatistics;
    private PipelineHandle _clearPipeline;

    internal ShadowFeature(PbrContext ctx)
    {
        _ctx = ctx;
        var renderer = ctx.Renderer;
        _instances = new InstancePages<ShadowDrawUniformsGpu>(renderer, "PbrShadowInstances");
        _surfaceInstances = new InstancePages<DrawUniformsGpu>(renderer, "PbrShadowSurfaceInstances");
        _gpuCasters = new GpuShadowCasters(ctx);

        // Shader taps clamp to tile texel centers before hardware comparison filtering.
        Sampler = renderer.CreateSampler(new SamplerDesc(
            "PbrShadowSampler",
            SamplerAddressMode.ClampToEdge, SamplerAddressMode.ClampToEdge, SamplerAddressMode.ClampToEdge,
            SamplerFilterMode.Linear, SamplerFilterMode.Linear, SamplerFilterMode.Nearest,
            MaxAnisotropy: 1, Compare: CompareFunction.LessEqual));

        // Preserve the one-layer array layout used by raster, GI and custom shader bindings.
        EnsureAtlas();
        // Plan() is where "no light has a tile" is normally established, and a build with shadows
        // switched off never runs one — so the invariant is established here too, rather than
        // resting on _firstView's zeroes, which mean "view 0" and not "no view".
        ClearPlan();

        // Depth-only caster pipeline. Its group-0 draw UBO is a dynamic-offset ring like the main
        // one; the vertex layout reads position from the full interleaved mesh stride (shadow.slang
        // declares only location 0).
        _program = ShaderPrograms.WithDynamicDrawRing(ctx.Shaders.Load(Program));
        ShaderStruct.VerifyUniform<ShadowDrawUniformsGpu>(_program, "draw");

        _drawUniforms = new DrawRingPages(renderer, "PbrShadowDrawRing", ShaderPrograms.FindGroup(_program, 0),
            (uint)Unsafe.SizeOf<ShadowDrawUniformsGpu>());
        _jointGroup = new JointBinding(ctx, "PbrShadowJointGroup", ShaderPrograms.FindGroup(_program, 1));
    }

    public FeatureDefinition Definition => PbrFeatures.Shadows;
    public FrameRequirements Requires => FrameRequirements.None;

    /// <summary>Rejects casters outside each light view, independently of camera visibility: rigid ones by their
    /// bounds, skinned ones by the box of their pose this frame.</summary>
    public bool CasterCullingEnabled { get; set; } = true;
    public int DrawCalls { get; private set; }
    public int SavedDrawCalls { get; private set; }
    /// <summary>CPU-path casters outside the views drawn, counted once a view.</summary>
    public int CulledDrawCount { get; private set; }

    /// <summary>CPU-path casters inside the views drawn that were too small on them (<see cref="PbrVisibility.MinShadowTexels"/>),
    /// counted once a view.</summary>
    public int SmallDrawCount { get; private set; }

    /// <summary>Both counts, by the kind of view.</summary>
    internal ref readonly PbrCullCounts CulledCounts => ref _culled;

    /// <summary>Draws every view every frame, as before local views kept their tiles (#523).</summary>
    /// <remarks>Off, a spot light or a point light's face keeps its tile from the last frame it was drawn until
    /// something that can change it does (see SHADOWS.md); the atlas then holds the same depth either way.</remarks>
    public bool ForceRedraw { get; set; }

    /// <summary>What the last frame kept and redrew.</summary>
    public ShadowCacheStatistics CacheStatistics => _cacheStatistics;

    /// <summary>Redraws every view next frame. For a change the feature cannot see: a mesh's vertices or a
    /// material's textures written in place, behind <see cref="PbrPrimitive"/> and the material cache.</summary>
    public void InvalidateKeptViews() => _cache.Invalidate();

    /// <summary>Number of parallel camera-depth slices for a directional light, 1..4.</summary>
    public int CascadeCount { get; set; } = 4;
    /// <summary>Practical split blend: 0 is uniform, 1 logarithmic.</summary>
    public float CascadeSplitLambda { get; set; } = 0.65f;
    /// <summary>Maximum camera depth receiving directional shadows, in metres.</summary>
    public float MaxDistance { get; set; } = 100f;
    /// <summary>Fraction of a cascade blended into the following cascade, 0..0.3.</summary>
    public float CascadeBlend { get; set; } = 0.1f;
    /// <summary>Shared atlas extent (power of two, 512..8192). Memory is bounded by this value,
    /// irrespective of the number of lights. Local lights and directional cascades share it.</summary>
    public uint AtlasSize
    {
        get => _atlasSize;
        set => _atlasSize = Math.Clamp(ShadowAtlasAllocator.RoundResolution(value), 512u, 8192u);
    }
    /// <summary>What happens when the point and spot lights of one <see cref="PbrLight.ShadowPriority"/> do not all fit in
    /// the atlas at the resolutions they ask for. False, the default: each in its turn takes the highest it can get, and
    /// those the atlas has no room left for cast no shadow. True: all of them are lowered together until they fit, so more lights cast
    /// shadows, the nearest ones coarser.</summary>
    /// <remarks>Lights that fit are the same either way. Directional lights never share: they keep the resolution they
    /// ask for, and the sharing lights of their priority divide what is left. Lights of a higher priority keep taking what they ask for
    /// first. While sharing, a light that comes or goes can change every sharing light's resolution, and the views it
    /// changes are redrawn.</remarks>
    public bool ShareAtlas { get; set; }

    /// <summary>The most shadow views a frame plans, 1 to <see cref="FrameUniformsGpu.MaxShadowViews"/>;
    /// <see cref="DefaultViewBudget"/> until set.</summary>
    /// <remarks>Views are given out in admission order (<see cref="PbrLight.ShadowPriority"/>, then resolution, then scene
    /// order), each light whole: one whose views would pass the budget casts no shadow, and a later one that needs fewer
    /// may still fit. <see cref="LightsPastViewLimit"/> counts them and a warning reports them. It is a limit, not a
    /// reservation: buffers and tables follow the views frames plan. What a view costs is its drawing, in a frame that
    /// cannot keep its tile (see SHADOWS.md).</remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is below 1 or above the maximum.</exception>
    public int ViewBudget
    {
        get => _viewBudget;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, FrameUniformsGpu.MaxShadowViews);
            _viewBudget = value;
        }
    }

    /// <summary>The views the last frame planned could have at most: <see cref="ViewBudget"/>, or fewer where the
    /// GPU-driven casters' lists, records and draws hold fewer.</summary>
    public int ViewLimit { get; private set; } = DefaultViewBudget;

    /// <summary>Lights the frame shades that cast shadows (<see cref="PbrLight.CastsShadows"/>) and had no view in the last frame planned:
    /// the atlas or the view limit had no room for them.</summary>
    public int LightsWithoutShadow { get; private set; }

    /// <summary>Those of <see cref="LightsWithoutShadow"/> whose views would have passed <see cref="ViewLimit"/>; the
    /// others found no room in the atlas.</summary>
    public int LightsPastViewLimit { get; private set; }

    /// <summary>The most recent frame's admitted views, for diagnostics and atlas inspection.</summary>
    public IReadOnlyList<ShadowView> Views => _views;

    /// <summary>Requested directional tile resolution and automatic local-light ceiling, rounded
    /// up to a power of two within 256..8192; atlas pressure may reduce it.</summary>
    public uint MapSize
    {
        get => _mapSize;
        set
        {
            var clamped = Math.Clamp(ShadowAtlasAllocator.RoundResolution(value), 256u, 8192u);
            if (clamped == _mapSize) return;
            _mapSize = clamped;
        }
    }

    /// <summary>Maximum PCSS search and filter radius in shadow texels, clamped to 0.5..32.</summary>
    public float BlurTexels
    {
        get => _blurTexels;
        set => _blurTexels = Math.Clamp(value, 0.5f, 32f);
    }

    /// <summary>Compatibility alias for half of <see cref="MaxDistance"/>.</summary>
    public float DirectionalRadius
    {
        get => MaxDistance * 0.5f;
        set => MaxDistance = value > 0 ? value * 2f : float.MaxValue;
    }

    /// <summary>The comparison sampler the scene pass reads the array with.</summary>
    public SamplerHandle Sampler { get; }

    public void Resize(uint width, uint height)
    {
        // AtlasSize controls texture allocation; MapSize controls tile requests, independent of frame size.
    }

    /// <summary>Clears retained diagnostics when the feature stops publishing its frame plan.</summary>
    public void OnEnabledChanged(bool enabled)
    {
        if (!enabled) ClearPlan();
        _sizeMemory.Clear();
        _cache.Invalidate();
    }

    private void ClearPlan()
    {
        DrawCalls = SavedDrawCalls = CulledDrawCount = SmallDrawCount = 0;
        _culled = default;
        _cacheStatistics = default;
        LightsWithoutShadow = LightsPastViewLimit = 0;
        _views.Clear();
        _held.Clear();
        Array.Fill(_firstView, -1);
        Array.Clear(_viewCount);
    }

    public void Setup(in FrameContext frame)
    {
        _gpu = frame.Blackboard.GetOrDefault(GpuDrivenFrameData.Key, default);
        Plan(_ctx.Scene, _ctx.View);
        if (EnsureAtlas()) _cache.Invalidate();

        _drawUniforms.Clear();
        _instances.Clear();
        _surfaceDraws?.Clear();
        _surfaceInstances.Clear();
        _listedLight = -1;
        _casterBoundsReady = false;
        _atlasRecorded = false;
        PlanSizes();
        PlanRedraws();
        var array = frame.Graph.Texture(PbrTargets.ShadowArray);
        frame.Blackboard.Publish(ShadowFrameData.Key, new ShadowFrameData(
            array, Sampler, _atlasSize, BlurTexels, CascadeBlend,
            _views, _firstView, _viewCount, _texelWorld));
        _gpuCasters.Forget(_sizeMemory.HeldRows);
        if (_views.Count == 0) return;
        // A kept tile must survive the pass, whatever reads the atlas after it this frame.
        var atlas = frame.Graph.AddRasterPass("Shadow.Atlas", RenderPassEvent.Shadows)
            .DepthLayer(array, 0, _loadAtlas ? LoadOp.Load : LoadOp.Clear, ForceRedraw ? null : StoreOp.Store, clear: 1f);
        _gpuCasters.Declare(frame.Graph, atlas, _gpu, _views, CasterCullingEnabled, _size, _sizeMemory);
        atlas.Record(this, RecordAtlas);
    }

    /// <summary>Takes the frame's rule for small casters. A tile kept from another rule holds other casters, so a change
    /// draws every view again.</summary>
    private void PlanSizes()
    {
        var size = SizeCulling.Of(_ctx.Scene.Visibility.MinShadowTexels, _ctx.Scene.Lod);
        if (size != _size) _cache.Invalidate();
        _size = size;
        if (size.Active) _sizeMemory.Plan(_views, _ctx.Scene.Lights, _ctx.Frame.Sizes, _held);
        else _sizeMemory.Clear();
    }

    /// <summary>What each view culled for its size when it was last drawn.</summary>
    internal ShadowSizeMemory SizeMemory => _sizeMemory;

    /// <summary>The GPU-driven casters, which count what they cull on the GPU.</summary>
    internal GpuShadowCasters GpuCasters => _gpuCasters;

    /// <summary>The GPU-driven shadow casters' indirect records, one per view and group.</summary>
    internal BufferHandle GpuArgumentBuffer => _gpuCasters.ArgumentBuffer;

    /// <summary>The GPU-driven shadow casters' visible lists, one per view.</summary>
    internal BufferHandle GpuVisibleBuffer => _gpuCasters.VisibleBuffer;

    /// <summary>Upload the caster uniforms the recorders staged. Here rather than at the end of
    /// <see cref="Setup"/> because staging happens while the graph RECORDS, which is inside the
    /// compile — and before the submit, because that is when the GPU reads the ring.</summary>
    public void BeforeSubmit()
    {
        _instances.Upload();
        _surfaceInstances.Upload();
        _drawUniforms.Upload();
        _surfaceDraws?.Upload();
    }

    /// <summary>Doubles the per-light tables until they hold <paramref name="lights"/>; <see cref="ClearPlan"/> fills them.</summary>
    private void EnsureLights(int lights)
    {
        if (lights <= _firstView.Length) return;
        var capacity = _firstView.Length;
        while (capacity < lights) capacity *= 2;
        _firstView = new int[capacity];
        _viewCount = new int[capacity];
        _texelWorld = new float[capacity];
        Array.Resize(ref _darkFrames, capacity);
    }

    // Matrix indices remain compact regardless of where the allocator places the tiles.
    // Lights go by their index in the scene throughout, which a light before them going dark does not change.
    private void Plan(PbrScene scene, in Matrix4x4 view)
    {
        EnsureLights(scene.Lights.Count);
        var withoutShadowBefore = LightsWithoutShadow;
        ClearPlan();
        if (CasterCount == 0 && !_gpu.Active) return;

        ComputeWorldBounds(out var center, out var extent);
        // Camera distance selects local-light tile resolution; use scene center if the view is singular.
        var cameraPosition = Matrix4x4.Invert(view, out var viewInverse)
            ? viewInverse.Translation
            : center;
        var requests = _requests;
        requests.Clear();
        var cascadeCount = Math.Clamp(CascadeCount, 1, 4);
        void Request(int index, bool held)
        {
            var light = scene.Lights[index];
            var count = light.Type == PbrLightType.Directional ? cascadeCount : light.Type == PbrLightType.Point ? 6 : 1;
            var resolution = light.Type == PbrLightType.Directional ? _mapSize : light.ShadowResolution;
            if (resolution == 0)
            {
                // Projected angular extent chooses local-light resolution. Quantized powers of
                // two and retained rectangles avoid needless movement on steady scenes.
                var distance = MathF.Max(1f, Vector3.Distance(cameraPosition, light.Position));
                resolution = (uint)Math.Clamp(_mapSize * light.Range / distance, 128f, _mapSize);
            }
            requests.Add(new ShadowAtlasRequest(index, count, resolution, light.ShadowPriority,
                Shares: ShareAtlas && light.Type != PbrLightType.Directional, held));
        }
        var lights = _ctx.Lights;
        for (var slot = 0; slot < lights.Count; slot++)
        {
            var index = lights.SceneIndex(slot);
            _darkFrames[index] = 0;
            if (lights[slot].CastsShadows) Request(index, held: false);
        }
        var casting = requests.Count;
        // A light that was never lit has no place to keep, and asks for none, unless it moved to the index of one that had.
        foreach (var index in lights.DarkCasters)
            if (!_atlas.Tiles(index).IsEmpty && ++_darkFrames[index] <= HeldFrames) Request(index, held: true);
        var gpuViews = GpuShadowCasters.MaxViews(_gpu, out var gpuLimit);
        ViewLimit = Math.Min(_viewBudget, gpuViews);
        _atlas.Allocate(_atlasSize, CollectionsMarshal.AsSpan(requests), ViewLimit);
        LightsPastViewLimit = _atlas.PastViewLimit;
        var (cameraNear, cameraFar) = CascadedShadowMath.CameraRange(scene.Camera.Projection);
        var shadowFar = MathF.Max(cameraNear + 0.01f, MathF.Min(cameraFar, MathF.Max(MaxDistance, cameraNear + 0.01f)));
        foreach (var request in requests)
        {
            var lightTiles = _atlas.Tiles(request.Light);
            var light = scene.Lights[request.Light];
            if (request.Held)
            {
                for (var f = 0; f < lightTiles.Length; f++)
                    _held.Add(new ShadowView(request.Light, f, lightTiles[f], default, 0f, 0f, 0f, default, light.Type != PbrLightType.Directional));
                continue;
            }
            if (lightTiles.IsEmpty)
            {
                LightsWithoutShadow++;
                continue;
            }
            _firstView[request.Light] = _views.Count; // matrix/view index, distinct from physical layer
            _viewCount[request.Light] = lightTiles.Length;
            for (var f = 0; f < lightTiles.Length; f++)
            {
                var tile = lightTiles[f];
                var resolution = tile.Size - 2; // a clear one-texel guard around every viewport
                float texelWorld, splitNear = 0, splitFar = 0;
                Vector2 depth;
                Matrix4x4 vp;
                if (light.Type == PbrLightType.Directional)
                {
                    splitNear = CascadedShadowMath.Split(cameraNear, shadowFar, f, cascadeCount, CascadeSplitLambda);
                    splitFar = CascadedShadowMath.Split(cameraNear, shadowFar, f + 1, cascadeCount, CascadeSplitLambda);
                    var overlapNear = f == 0 ? splitNear : splitNear -
                        (splitNear - CascadedShadowMath.Split(cameraNear, shadowFar, f - 1, cascadeCount, CascadeSplitLambda)) * Math.Clamp(CascadeBlend, 0, 0.3f);
                    vp = CascadedShadowMath.Fit(scene.Camera, light.Direction, overlapNear, splitFar,
                        center, extent, resolution, out texelWorld, out depth);
                }
                else
                {
                    vp = ComputeLocalLightMatrix(light, f, resolution, out texelWorld);
                    depth = new Vector2(0.05f, MathF.Max(light.Range, 1f));
                }
                _views.Add(new ShadowView(request.Light, f, tile, vp, texelWorld, splitNear, splitFar,
                    depth, light.Type != PbrLightType.Directional));
                if (f == 0) _texelWorld[request.Light] = texelWorld;
            }
        }
        // Logged when a frame first leaves any out, as the lights past PbrRenderer.LightBudget are.
        if (LightsWithoutShadow > 0 && withoutShadowBefore == 0)
            LogLightsWithoutShadow(_ctx.Log, casting, LightsWithoutShadow, LightsPastViewLimit, ViewLimit,
                gpuViews < _viewBudget ? gpuLimit : "ShadowFeature.ViewBudget",
                LightsWithoutShadow - LightsPastViewLimit, _atlasSize, FrameUniformsGpu.MaxShadowViews);
    }

    [LoggerMessage(EventId = 102, Level = LogLevel.Warning,
        Message = "{Casting} lights cast shadows and {Without} have none: the views of {PastLimit} would pass the frame's limit of {Limit} ({LimitSource}), and the {AtlasSize}-texel atlas had no room for {NoRoom}. Raise ShadowFeature.ViewBudget (at most {Max}) or AtlasSize, set ShareAtlas, or give the lights that matter a higher ShadowPriority.")]
    private static partial void LogLightsWithoutShadow(ILogger logger, int casting, int without, int pastLimit, int limit,
        string limitSource, int noRoom, uint atlasSize, int max);

    /// <returns>Whether the atlas was created anew, which loses every tile kept in the old one.</returns>
    private bool EnsureAtlas()
    {
        if (_allocatedAtlasSize == _atlasSize) return false;
        // Keep the array binding contract used by raster, GI and game shaders, with one layer.
        _ctx.Targets.Ensure(PbrTargets.ShadowArray,
            PbrTargets.RenderTarget(_atlasSize, _atlasSize, TextureFormat.Depth32Float, 1));
        _allocatedAtlasSize = _atlasSize;
        return true;
    }

    /// <summary>Decides which views this frame draws: every one when <see cref="ForceRedraw"/> is set or no local
    /// light has a view, otherwise the cascades and the local views <see cref="ShadowViewCache"/> cannot keep.</summary>
    /// <remarks>The pass loads the atlas only when it keeps a tile; a frame that keeps none clears it whole.</remarks>
    private void PlanRedraws()
    {
        _cacheStatistics = default;
        _loadAtlas = false;
        var views = CollectionsMarshal.AsSpan(_views);
        if (_redraw.Length < views.Length)
        {
            var capacity = _redraw.Length;
            while (capacity < views.Length) capacity *= 2;
            _redraw = new bool[capacity];
        }
        var local = false;
        foreach (ref readonly var view in views) local |= view.Perspective;
        foreach (var view in _held) local |= view.Perspective;
        if (ForceRedraw || !local)
        {
            _cache.Invalidate();
            for (var i = 0; i < views.Length; i++) Redraw(i, views[i].Perspective ? ShadowRedrawCause.Forced : ShadowRedrawCause.Cascade);
            return;
        }
        _cache.BeginPlan();
        TrackCasters();
        for (var i = 0; i < views.Length; i++)
        {
            ref readonly var view = ref views[i];
            if (!view.Perspective)
            {
                Redraw(i, ShadowRedrawCause.Cascade);
                continue;
            }
            var gpuReaches = _gpu.Active && Visibility.IntersectsFrustum(_gpu.WorldMin, _gpu.WorldMax, view.Vp);
            // Null: only the casters decide, once every view has been planned.
            if (_cache.Plan(in view, i, gpuReaches) is { } cause) Redraw(i, cause);
        }
        foreach (var view in _held)
        {
            if (!view.Perspective || !_cache.CanHold(in view, out var vp)) continue;
            // The CPU cannot see those casters change, so a tile they reach now would be redrawn anyway.
            if (_gpu.Active && Visibility.IntersectsFrustum(_gpu.WorldMin, _gpu.WorldMax, vp)) continue;
            _cache.Hold(in view);
        }
        _cache.ResolveCasters();
        for (var k = 0; k < _cache.CandidateCount; k++)
        {
            var keeps = _cache.Keeps(k, out var i);
            _loadAtlas |= keeps;
            if (i < 0)
            {
                if (keeps) _cacheStatistics.HeldViews++;
                continue;
            }
            if (!keeps)
            {
                Redraw(i, ShadowRedrawCause.Casters);
                continue;
            }
            _redraw[i] = false;
            _cacheStatistics.KeptViews++;
        }
        _cache.EndPlan();
    }

    /// <summary>Hands the frame's casters to the cache, once for every view; in a churn, a sample of them first,
    /// and the rest only where the cache asks for them (#533).</summary>
    private void TrackCasters()
    {
        var count = CasterCount;
        var objects = CollectionsMarshal.AsSpan(_ctx.Frame.Objects);
        if (_cache.Churning)
        {
            var step = _cache.BeginSample(count);
            for (var i = 0; i < count; i += step)
            {
                var sample = Caster(i);
                _cache.Sample(sample.Instance, sample.Primitive, in objects[sample.ObjectIndex].Model);
            }
            if (!_cache.EndSample()) return;
        }
        var cameraMoved = _ctx.Scene.Camera.Position != _drawnCamera;
        _cache.BeginCasters(count);
        for (var i = 0; i < count; i++)
        {
            var draw = Caster(i);
            if (!draw.CastsShadow) continue;
            _cache.AddCaster(draw.Instance, draw.Primitive, in objects[draw.ObjectIndex].Model,
                _ctx.Materials.Displaces(draw.Primitive.MaterialId),
                recut: (cameraMoved && _ctx.Materials.CoverageFollowsCamera(draw.Primitive.MaterialId))
                    || (_ctx.Materials.HasHistories && _ctx.Materials.CoverageShifted(draw.Primitive.MaterialId)),
                anySize: _size.Active && !draw.Instance.CullWhenSmall);
        }
        _cache.EndCasters();
    }

    private void Redraw(int view, ShadowRedrawCause cause)
    {
        _redraw[view] = true;
        var size = _views[view].Tile.Size;
        ref var statistics = ref _cacheStatistics;
        statistics.RedrawnViews++;
        statistics.RedrawnTexels += (long)size * size;
        switch (cause)
        {
            case ShadowRedrawCause.Cascade: statistics.Cascades++; break;
            case ShadowRedrawCause.Forced: statistics.Forced++; break;
            case ShadowRedrawCause.Unkept: statistics.Unkept++; break;
            case ShadowRedrawCause.Tile: statistics.Tile++; break;
            case ShadowRedrawCause.Light: statistics.Light++; break;
            case ShadowRedrawCause.GpuDriven: statistics.GpuDriven++; break;
            case ShadowRedrawCause.Deforming: statistics.Deforming++; break;
            case ShadowRedrawCause.Churn: statistics.Churn++; break;
            default: statistics.Casters++; break;
        }
    }

    /// <summary>A view counts as drawn only when its frame reached the GPU with the atlas pass in it (#439).</summary>
    public void EndFrame(bool submitted)
    {
        _cache.EndFrame(submitted, _atlasRecorded);
        _sizeMemory.EndFrame(submitted);
        _gpuCasters.EndFrame(submitted);
        if (submitted) _drawnCamera = _ctx.Scene.Camera.Position;
    }

    // Where the camera was in the last submitted frame: a caster cut out under parallax covers what that camera saw.
    private Vector3 _drawnCamera;

    private static void RecordAtlas(ShadowFeature self, ref PassRecording pass, int _)
    {
        self._atlasRecorded = true;
        for (var view = 0; view < self._views.Count; view++)
        {
            if (!self._redraw[view]) continue;
            if (self._loadAtlas) self.ClearTile(ref pass.Encoder, self._views[view].Tile);
            RecordView(self, ref pass, view);
        }
    }

    /// <summary>Clears a whole tile, guard included, to the far depth in a pass that loads the atlas.</summary>
    /// <remarks>The viewport's depth range [1, 1] stores exactly the 1.0 <see cref="LoadOp.Clear"/> would; the scissor
    /// keeps the triangle inside the tile wherever a rasterizer's guard band reaches.</remarks>
    private void ClearTile(ref RenderCommandEncoder encoder, ShadowAtlasTile tile)
    {
        EnsureClearPipeline();
        encoder.SetViewport(tile.X, tile.Y, tile.Size, tile.Size, 1f, 1f);
        encoder.SetScissorRect(tile.X, tile.Y, tile.Size, tile.Size);
        encoder.SetPipeline(_clearPipeline);
        encoder.Draw(new DrawCommand(3, 1, 0, 0));
    }

    private static void RecordView(ShadowFeature self, ref PassRecording pass, int view)
    {
        self.BeginSizes(view);
        if (self._ctx.Frame.InstancingEnabled) self.RecordInstanced(ref pass, view);
        else self.RecordDraws(ref pass, view);
        if (self._size.Active) self._sizeMemory.EndView(view, self._ctx.Frame.Sizes.Count);
        self.DrawCalls += self._gpuCasters.Record(ref pass, view);
    }

    private void RecordDraws(ref PassRecording pass, int view)
    {
        ref var encoder = ref pass.Encoder;
        var item = _views[view];
        var vp = item.Vp;
        // Clip-space clipping confines geometry to this integer-aligned viewport; the empty
        // border and shader tap clamping keep hardware PCF from reaching adjacent tiles.
        encoder.SetViewport(item.Tile.X + 1, item.Tile.Y + 1, item.Tile.Size - 2, item.Tile.Size - 2);
        var frameGroup = _jointGroup.Group;
        encoder.SetBindGroup(1, frameGroup);
        var activePipeline = default(PipelineHandle);
        var boundMaterial = -1;
        var objects = CollectionsMarshal.AsSpan(_ctx.Frame.Objects);
        var listed = PointLightCasters(item, out var candidates);
        var count = listed ? candidates.Length : CasterCount;
        for (var n = 0; n < count; n++)
        {
            var i = listed ? candidates[n] : n;
            var draw = Caster(i);
            if (!draw.CastsShadow) continue;
            var primitive = draw.Primitive;
            ref readonly var data = ref objects[draw.ObjectIndex];
            if (!CasterVisible(in draw, data.Model * vp) || CasterSmall(in draw)) continue;
            var skinned = primitive.Skinned;
            var cutout = _ctx.Materials.IsCutout(primitive.MaterialId);
            var surface = _ctx.Materials.SurfaceDepthProgram(primitive.MaterialId);
            var pipeline = surface != 0 ? _ctx.Programs.GetSurfaceShadow(surface, instanced: false, skinned, cutout)
                : cutout ? CutoutPipeline(instanced: false, skinned)
                : skinned ? SkinnedPipeline() : RigidPipeline();
            if (activePipeline != pipeline)
            {
                encoder.SetPipeline(pipeline);
                activePipeline = pipeline;
            }
            var group = surface != 0 ? _ctx.SurfaceFrameGroup : _jointGroup.Group;
            if (frameGroup != group)
            {
                encoder.SetBindGroup(1, group);
                frameGroup = group;
            }
            if ((cutout || surface != 0) && boundMaterial != primitive.MaterialId)
            {
                encoder.SetBindGroup(2, _ctx.Materials.GetDepthBindGroup(primitive.MaterialId));
                boundMaterial = primitive.MaterialId;
            }
            if (surface != 0)
            {
                _surfaceDraws ??= NewSurfaceDraws();
                var caster = data with { Mvp = data.Model * vp };
                MemoryMarshal.Write(_surfaceDraws.Take(out var surfaceGroup, out var surfaceOffset), in caster);
                encoder.SetBindGroup(0, surfaceGroup, dynamicOffset: surfaceOffset);
                encoder.SetGeometry(primitive);
                encoder.DrawIndexed(new DrawIndexedCommand(primitive.IndexCount, 1, 0, 0, 0));
                DrawCalls++;
                continue;
            }
            var uniforms = new ShadowDrawUniformsGpu
            {
                LightMvp = data.Model * vp,
                // The caster poses from the same palette slice its mesh does, so the shadow
                // tracks the animation instead of staying in bind pose.
                Params = new Vector4(skinned ? data.Highlight.Y : -1f, 0f, 0f, 0f),
            };
            MemoryMarshal.Write(_drawUniforms.Take(out var drawGroup, out var offset), in uniforms);
            encoder.SetBindGroup(0, drawGroup, dynamicOffset: offset);
            encoder.SetGeometry(primitive);
            encoder.DrawIndexed(new DrawIndexedCommand(primitive.IndexCount, 1, 0, 0, 0));
            DrawCalls++;
        }
    }

    /// <summary>The camera's opaque draws followed by the shadow-only ones: every draw this pass renders,
    /// except camera draws whose <see cref="FrameDraw.CastsShadow"/> leaves the shadow to another level of detail.</summary>
    private int CasterCount => _ctx.Opaque.Count + _ctx.Frame.ShadowsOnly.Count;

    private FrameDraw Caster(int index) =>
        index < _ctx.Opaque.Count ? _ctx.Opaque[index] : _ctx.Frame.ShadowsOnly[index - _ctx.Opaque.Count];

    /// <summary>For a point light's face, the casters whose world box reaches the cube the light's faces
    /// lie in, in caster order; false for any other view, which tests every caster.</summary>
    private bool PointLightCasters(in ShadowView item, out ReadOnlySpan<int> candidates)
    {
        candidates = default;
        var light = _ctx.Scene.Lights[item.LightIndex];
        if (!CasterCullingEnabled || light.Type != PbrLightType.Point) return false;
        if (_listedLight != item.LightIndex) ListLightCasters(item.LightIndex, light.Position, MathF.Max(light.Range, 1f));
        // A caster left off the list is outside each of the light's faces, as CasterVisible would find.
        CulledDrawCount += _lightCastersCulled;
        _culled.Add(PbrCullView.LocalShadows, PbrCullReason.Frustum, _lightCastersCulled);
        candidates = _lightCasters.AsSpan(0, _lightCasterCount);
        return true;
    }

    private void ListLightCasters(int lightIndex, Vector3 position, float far)
    {
        var count = CasterCount;
        EnsureCasterBounds(count);
        if (_lightCasters.Length < count) _lightCasters = new int[DrawBufferCapacity.Grow(_lightCasters.Length, count)];
        // Generous for rounding in the world boxes and in the faces' own matrices.
        var pad = 1e-3f * far + 1e-5f * (MathF.Abs(position.X) + MathF.Abs(position.Y) + MathF.Abs(position.Z));
        var low = position - new Vector3(far + pad);
        var high = position + new Vector3(far + pad);
        var listed = 0;
        var culled = 0;
        for (var i = 0; i < count; i++)
        {
            var min = _casterMin[i];
            var max = _casterMax[i];
            // NaN bounds mark a caster every face must test: its box is unknown or untrustworthy.
            if (float.IsNaN(min.X) || (max.X >= low.X && max.Y >= low.Y && max.Z >= low.Z
                && min.X <= high.X && min.Y <= high.Y && min.Z <= high.Z))
            {
                _lightCasters[listed++] = i;
            }
            else if (Caster(i).CastsShadow)
            {
                culled++;
            }
        }
        _lightCasterCount = listed;
        _lightCastersCulled = culled;
        _listedLight = lightIndex;
    }

    /// <summary>Each caster's world box, from its object box (posed, for a skinned caster) and model transform; NaN for
    /// one <see cref="CasterVisible"/> never culls, or whose transform is not affine.</summary>
    private void EnsureCasterBounds(int count)
    {
        if (_casterBoundsReady) return;
        _casterBoundsReady = true;
        if (_casterMin.Length < count)
        {
            var capacity = DrawBufferCapacity.Grow(_casterMin.Length, count);
            _casterMin = new Vector3[capacity];
            _casterMax = new Vector3[capacity];
        }
        var objects = CollectionsMarshal.AsSpan(_ctx.Frame.Objects);
        for (var i = 0; i < count; i++)
        {
            var draw = Caster(i);
            // Infinite or NaN boxes (a degenerate model) stay on every face's list.
            if (DrawVisibility.TryCasterBounds(_ctx.Frame, _ctx.Materials, in draw, out var min, out var max))
                ShadowViewCache.TryWorldBox(min, max, in objects[draw.ObjectIndex].Model, out _casterMin[i], out _casterMax[i]);
            else
                _casterMin[i] = _casterMax[i] = new Vector3(float.NaN);
        }
    }

    private bool CasterVisible(in FrameDraw draw, in Matrix4x4 lightMvp)
    {
        // This pass places the stock vertices for every material but a displacing surface shader's. Mutable streams,
        // skinned ones whose palette nothing bounds, and displaced ones remain visible.
        var visible = !CasterCullingEnabled
            || !DrawVisibility.TryCasterBounds(_ctx.Frame, _ctx.Materials, in draw, out var min, out var max)
            || Visibility.IntersectsFrustum(min, max, lightMvp);
        if (!visible)
        {
            CulledDrawCount++;
            _culled.Add(CullViewOf(_views[_sizeView]), PbrCullReason.Frustum, 1);
        }
        return visible;
    }

    internal static PbrCullView CullViewOf(in ShadowView view) => view.Perspective ? PbrCullView.LocalShadows : PbrCullView.Cascades;

    /// <summary><see cref="LodSelection.PixelScale"/> of a shadow view in its texels: the length of clip y's gradient is the
    /// projection's Y scale, the view being a rotation and a move.</summary>
    internal static float TexelScale(in ShadowView view) =>
        LodSelection.PixelScale(new Vector3(view.Vp.M12, view.Vp.M22, view.Vp.M32).Length(), view.Tile.Size - 2);

    private void BeginSizes(int view)
    {
        _sizeView = view;
        if (!_size.Active) return;
        _sizeVp = _views[view].Vp;
        _sizeScale = TexelScale(_views[view]);
        _sizeMemory.BeginView(view, _ctx.Frame.Sizes.Count);
    }

    /// <summary>Whether a caster inside the view being recorded is too small on it. Every draw of an object is decided alike.</summary>
    private bool CasterSmall(in FrameDraw draw)
    {
        if (!_size.Active) return false;
        var sizes = _ctx.Frame.Sizes;
        ref readonly var sphere = ref sizes.Sphere(draw.ObjectIndex);
        var was = sizes.Previous(draw.ObjectIndex) >= 0 ? _sizeMemory.Was(_sizeView, draw.ObjectIndex) : null;
        var small = sphere.Shadow && _size.Culls(sphere.Diameter(_sizeVp, _sizeScale), was);
        _sizeMemory.Set(draw.ObjectIndex, small);
        if (!small) return false;
        SmallDrawCount++;
        _culled.Add(CullViewOf(_views[_sizeView]), PbrCullReason.Size, 1);
        return true;
    }

    private void RecordInstanced(ref PassRecording pass, int view)
    {
        if (_instancedProgram is null)
        {
            _instancedProgram = _ctx.Shaders.Load(InstancedProgram);
            ShaderStruct.VerifyStorage<ShadowDrawUniformsGpu>(_instancedProgram, "instances");
        }
        // Kept through a replacement of the program, which has the same groups.
        _instancesGroup ??= ShaderPrograms.FindGroup(_instancedProgram, 0);
        _batches.Clear(CasterCount);
        var item = _views[view];
        var objects = CollectionsMarshal.AsSpan(_ctx.Frame.Objects);
        var listed = PointLightCasters(item, out var candidates);
        var count = listed ? candidates.Length : CasterCount;
        for (var n = 0; n < count; n++)
        {
            var i = listed ? candidates[n] : n;
            var draw = Caster(i);
            if (!draw.CastsShadow) continue;
            ref readonly var data = ref objects[draw.ObjectIndex];
            if (!CasterVisible(in draw, data.Model * item.Vp) || CasterSmall(in draw)) continue;
            // Casters render both sides whatever the material says: a single-sided wall still
            // blocks light arriving from behind it.
            _batches.Add(i, DepthGeometry.Of(draw.Primitive, _ctx.Frame.IsSkinned(draw), default, _ctx.Materials), reorder: true);
        }

        ref var encoder = ref pass.Encoder;
        encoder.SetViewport(item.Tile.X + 1, item.Tile.Y + 1, item.Tile.Size - 2, item.Tile.Size - 2);
        var frameGroup = _jointGroup.Group;
        encoder.SetBindGroup(1, frameGroup);
        var activePipeline = default(PipelineHandle);
        foreach (var batch in _batches.Batches)
        {
            var geometry = batch.Geometry;
            var surface = geometry.Surface != 0;
            var pipeline = surface
                ? _ctx.Programs.GetSurfaceShadow(geometry.Surface, instanced: true, geometry.SkinnedStream, _ctx.Materials.IsCutout(geometry.Cutout))
                : geometry.IsCutout ? CutoutPipeline(instanced: true, geometry.SkinnedStream)
                : InstancedPipeline(geometry.SkinnedStream);
            if (activePipeline != pipeline)
            {
                encoder.SetPipeline(pipeline);
                activePipeline = pipeline;
            }
            var group = surface ? _ctx.SurfaceFrameGroup : _jointGroup.Group;
            if (frameGroup != group)
            {
                encoder.SetBindGroup(1, group);
                frameGroup = group;
            }
            if (geometry.IsCutout) encoder.SetBindGroup(2, _ctx.Materials.GetDepthBindGroup(geometry.Cutout));
            if (surface)
            {
                RecordSurfaceBatch(ref encoder, batch, item.Vp, objects);
                continue;
            }
            // One draw, unless the batch is longer than a page may be.
            var index = batch.First;
            for (var left = batch.Count; left > 0;)
            {
                var rows = _instances.Take(left, out var first);
                for (var row = 0; row < rows.Length; row++, index = _batches.Next(index))
                {
                    ref readonly var data = ref objects[Caster(index).ObjectIndex];
                    rows[row] = new ShadowDrawUniformsGpu
                    {
                        LightMvp = data.Model * item.Vp,
                        Params = new Vector4(geometry.Skinned ? data.Highlight.Y : -1f, 0f, 0f, 0f),
                    };
                }
                encoder.SetBindGroup(0, _instances.Group(_instancesGroup));
                encoder.SetGeometry(geometry);
                encoder.DrawIndexed(new DrawIndexedCommand(geometry.IndexCount, (uint)rows.Length, 0, 0, (uint)first));
                DrawCalls++;
                SavedDrawCalls += rows.Length - 1;
                left -= rows.Length;
            }
        }
    }

    /// <summary>A batch of casters a surface shader's depth program draws: each its draw uniforms with the light's
    /// transform for mvp, in a row of <see cref="_surfaceInstances"/>.</summary>
    private void RecordSurfaceBatch(ref RenderCommandEncoder encoder, in DepthBatch batch, in Matrix4x4 vp,
        ReadOnlySpan<DrawUniformsGpu> objects)
    {
        var geometry = batch.Geometry;
        var index = batch.First;
        for (var left = batch.Count; left > 0;)
        {
            var rows = _surfaceInstances.Take(left, out var first);
            for (var row = 0; row < rows.Length; row++, index = _batches.Next(index))
            {
                ref readonly var data = ref objects[Caster(index).ObjectIndex];
                rows[row] = data with { Mvp = data.Model * vp };
            }
            encoder.SetBindGroup(0, _surfaceInstances.Group(MaterialPrograms.SurfaceDepthInstancesGroup));
            encoder.SetGeometry(geometry);
            encoder.DrawIndexed(new DrawIndexedCommand(geometry.IndexCount, (uint)rows.Length, 0, 0, (uint)first));
            DrawCalls++;
            SavedDrawCalls += rows.Length - 1;
            left -= rows.Length;
        }
    }

    private int _pageLimit;

    /// <summary>For tests: the most instances, or draws made one at a time, a page of either holds. Set before the
    /// first frame.</summary>
    internal int PageLimitForTest
    {
        set
        {
            _pageLimit = value;
            _instances.PageBytes = (long)value * Unsafe.SizeOf<ShadowDrawUniformsGpu>();
            _surfaceInstances.PageBytes = (long)value * Unsafe.SizeOf<DrawUniformsGpu>();
            _drawUniforms.PageSlots = value;
        }
    }

    /// <summary>For tests: pages the casters' instances and draws take.</summary>
    internal int PageCountForTest =>
        _instances.PageCount + _surfaceInstances.PageCount + _drawUniforms.PageCount + (_surfaceDraws?.PageCount ?? 0);

    private DrawRingPages NewSurfaceDraws()
    {
        var draws = new DrawRingPages(_ctx.Renderer, "PbrShadowSurfaceDrawRing", _ctx.Programs.Group(0), (uint)Unsafe.SizeOf<DrawUniformsGpu>());
        if (_pageLimit > 0) draws.PageSlots = _pageLimit;
        return draws;
    }

    private PipelineHandle InstancedPipeline(bool skinned)
    {
        ref var pipeline = ref (skinned ? ref _instancedSkinnedPipeline : ref _instancedPipeline);
        if (pipeline.IsValid) return pipeline;
        var layout = skinned
            ? _instancedProgram!.VertexBuffersByEntryPoint["vertexMainSkinned"]
            : ShaderPrograms.PositionOnlyLayout(_ctx.Programs.MeshStride);
        pipeline = _ctx.Renderer.CreateDepthOnlyPipeline(_instancedProgram!, TextureFormat.Depth32Float,
            layout, vertexEntryPoint: skinned ? "vertexMainSkinned" : "vertexMain");
        return pipeline;
    }

    /// <summary>The alpha-tested caster pipeline. It reads the full vertex stream for texture
    /// coordinates and keeps a fragment stage that only discards.</summary>
    private PipelineHandle CutoutPipeline(bool instanced, bool skinned)
    {
        ref var pipeline = ref _cutoutPipelines[(instanced ? 2 : 0) + (skinned ? 1 : 0)];
        if (pipeline.IsValid) return pipeline;
        var program = instanced
            ? _cutoutInstancedProgram ??= ShaderPrograms.WithMaterialGroup(_ctx.Shaders.Load(CutoutInstancedProgram), _ctx.Programs.Group(2))
            : _cutoutProgram ??= CutoutLayout(_ctx.Shaders.Load(CutoutProgram));
        var entry = skinned ? "vertexMainSkinned" : "vertexMain";
        pipeline = _ctx.Renderer.CreateDepthOnlyPipeline(program, TextureFormat.Depth32Float,
            program.VertexBuffersByEntryPoint[entry], vertexEntryPoint: entry, fragmentEntryPoint: "fragmentCutout");
        return pipeline;
    }

    private void EnsureClearPipeline()
    {
        if (!_clearPipeline.IsValid)
            _clearPipeline = _ctx.Renderer.CreateDepthOnlyPipeline(_ctx.Shaders.Load(ClearProgram), TextureFormat.Depth32Float,
                ReadOnlyMemory<VertexBufferLayoutDesc>.Empty, CompareFunction.Always);
    }

    void IEngineProgramUser.WarmUp()
    {
        RigidPipeline();
        EnsureClearPipeline();
    }

    private PipelineHandle RigidPipeline()
    {
        if (!_pipeline.IsValid) _pipeline = CreatePipeline(_program);
        return _pipeline;
    }

    private PipelineHandle SkinnedPipeline()
    {
        if (_skinnedPipeline.IsValid) return _skinnedPipeline;
        var layout = _program.VertexBuffersByEntryPoint.TryGetValue("vertexMainSkinned", out var vb)
            ? vb
            : throw new InvalidOperationException("shadow.slang reflects no vertexMainSkinned layout.");
        _skinnedPipeline = _ctx.Renderer.CreateDepthOnlyPipeline(
            _program, TextureFormat.Depth32Float, layout, vertexEntryPoint: "vertexMainSkinned");
        return _skinnedPipeline;
    }

    // Perspective texel sizes are metres per metre of receiver distance.
    private static Matrix4x4 ComputeLocalLightMatrix(
        PbrLight light, int face, uint resolution, out float texelWorld)
    {
        switch (light.Type)
        {
            case PbrLightType.Spot:
            {
                var aim = light.Direction.LengthSquared() > 1e-6f ? Vector3.Normalize(-light.Direction) : -Vector3.UnitY;
                var up = MathF.Abs(aim.Y) > 0.95f ? Vector3.UnitZ : Vector3.UnitY;
                var view = PbrMath.LookAt(light.Position, light.Position + aim, up);
                var fov = Math.Clamp(light.SpotOuterDegrees * (MathF.PI / 180f) * 1.05f, 0.1f, 3.0f);
                var proj = PbrMath.Perspective(fov, 1f, 0.05f, MathF.Max(light.Range, 1f));
                texelWorld = 2f * MathF.Tan(fov * 0.5f) / resolution; // per metre of distance
                return PbrMath.ViewProjection(view, proj);
            }
            case PbrLightType.Point:
            {
                var (dir, up) = CubeFace(face);
                var view = PbrMath.LookAt(light.Position, light.Position + dir, up);
                var proj = PbrMath.Perspective(MathF.PI / 2f, 1f, 0.05f, MathF.Max(light.Range, 1f));
                texelWorld = 2f / resolution; // tan(90°/2) = 1; per metre of distance
                return PbrMath.ViewProjection(view, proj);
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(light), "Expected a point or spot light.");
        }
    }

    // Standard cube-face direction/up (RH), indexed to match the shader's getPointShadowFace:
    // +X, -X, +Y, -Y, +Z, -Z.
    private static (Vector3 Dir, Vector3 Up) CubeFace(int face) => face switch
    {
        0 => (Vector3.UnitX, -Vector3.UnitY),
        1 => (-Vector3.UnitX, -Vector3.UnitY),
        2 => (Vector3.UnitY, Vector3.UnitZ),
        3 => (-Vector3.UnitY, -Vector3.UnitZ),
        4 => (Vector3.UnitZ, -Vector3.UnitY),
        _ => (-Vector3.UnitZ, -Vector3.UnitY),
    };

    // World-space AABB over every caster (their object-space bounds transformed by Model).
    private void ComputeWorldBounds(out Vector3 center, out Vector3 extent)
    {
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        var objects = CollectionsMarshal.AsSpan(_ctx.Frame.Objects);
        for (var i = 0; i < CasterCount; i++)
        {
            var draw = Caster(i);
            if (!draw.CastsShadow) continue;
            var primitive = draw.Primitive;
            ref readonly var data = ref objects[draw.ObjectIndex];
            for (var c = 0; c < 8; c++)
            {
                var corner = new Vector3(
                    (c & 1) == 0 ? primitive.LocalMin.X : primitive.LocalMax.X,
                    (c & 2) == 0 ? primitive.LocalMin.Y : primitive.LocalMax.Y,
                    (c & 4) == 0 ? primitive.LocalMin.Z : primitive.LocalMax.Z);
                var wp = Vector3.Transform(corner, data.Model);
                min = Vector3.Min(min, wp);
                max = Vector3.Max(max, wp);
            }
        }
        if (_gpu.Active)
        {
            min = Vector3.Min(min, _gpu.WorldMin);
            max = Vector3.Max(max, _gpu.WorldMax);
        }
        if (min.X > max.X) { min = max = Vector3.Zero; }
        center = (min + max) * 0.5f;
        extent = (max - min) * 0.5f;
    }

    private PipelineHandle CreatePipeline(ShaderProgramDesc program) => _ctx.Renderer.CreateDepthOnlyPipeline(program,
        TextureFormat.Depth32Float, ShaderPrograms.PositionOnlyLayout(_ctx.Programs.MeshStride));

    private ShaderProgramDesc CutoutLayout(ShaderProgramDesc program) =>
        ShaderPrograms.WithMaterialGroup(ShaderPrograms.WithDynamicDrawRing(program), _ctx.Programs.Group(2));

    /// <summary>Rebuilds the caster pipeline from a replaced <c>shadow</c>, and destroys the others built from a replaced
    /// program, which rebuild from it on their next use. Every view is drawn again next frame, after any replacement:
    /// the cache compares casters, not what draws them.</summary>
    void IEngineProgramUser.ProgramReplaced(string name, ShaderProgramDesc program)
    {
        switch (name)
        {
            case Program:
                var laidOut = ShaderPrograms.WithDynamicDrawRing(program);
                if (_pipeline.IsValid) EnginePrograms.Swap(_ctx.Renderer, ref _pipeline, CreatePipeline(laidOut));
                _program = laidOut;
                Destroy(ref _skinnedPipeline);
                break;
            case InstancedProgram when _instancedProgram is not null:
                _instancedProgram = program;
                Destroy(ref _instancedPipeline);
                Destroy(ref _instancedSkinnedPipeline);
                break;
            case CutoutProgram when _cutoutProgram is not null:
                _cutoutProgram = CutoutLayout(program);
                Destroy(ref _cutoutPipelines[0]);
                Destroy(ref _cutoutPipelines[1]);
                break;
            case CutoutInstancedProgram when _cutoutInstancedProgram is not null:
                _cutoutInstancedProgram = ShaderPrograms.WithMaterialGroup(program, _ctx.Programs.Group(2));
                Destroy(ref _cutoutPipelines[2]);
                Destroy(ref _cutoutPipelines[3]);
                break;
            case ClearProgram:
                Destroy(ref _clearPipeline);
                break;
        }
        _gpuCasters.ProgramReplaced(name, program);
        _cache.Invalidate();
    }

    private void Destroy(ref PipelineHandle pipeline)
    {
        if (pipeline.IsValid) _ctx.Renderer.DestroyPipeline(pipeline);
        pipeline = default;
    }

    public void Dispose()
    {
        var renderer = _ctx.Renderer;
        Destroy(ref _instancedPipeline);
        Destroy(ref _clearPipeline);
        _gpuCasters.Dispose();
        Destroy(ref _instancedSkinnedPipeline);
        for (var i = 0; i < _cutoutPipelines.Length; i++) Destroy(ref _cutoutPipelines[i]);
        _instances.Dispose();
        _surfaceInstances.Dispose();
        _surfaceDraws?.Dispose();
        Destroy(ref _skinnedPipeline);
        Destroy(ref _pipeline);
        _drawUniforms.Dispose();
        _jointGroup.Dispose();
        renderer.DestroySampler(Sampler);
    }
}

/// <summary>One admitted shadow view, of the light at <paramref name="LightIndex"/> in <see cref="PbrScene.Lights"/>. Split depths are positive camera-space distances.
/// The tile includes a one-texel clear guard; Vp maps into its inset viewport.</summary>
public readonly record struct ShadowView(int LightIndex, int Face, ShadowAtlasTile Tile, Matrix4x4 Vp,
    float TexelWorld, float SplitNear, float SplitFar, Vector2 DepthRange, bool Perspective);
