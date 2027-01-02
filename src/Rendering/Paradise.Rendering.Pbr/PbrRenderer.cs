using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using System.Buffers;
using System.Numerics;
using Paradise.Features;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>The PBR scene renderer: a <see cref="RenderPipeline"/> of features over one shared
/// context, driven once per frame through a <see cref="FrameGraph"/>. Owns geometry upload, the
/// material cache and the draw ring; the passes themselves belong to the features in
/// <see cref="Pipeline"/>, which a host may extend.</summary>
public sealed partial class PbrRenderer : IDisposable
{
    private const int FloatsPerVertex = 12;         // pos3/normal3/uv2/tan4 interleave
    private const int SkinFloatsPerVertex = 8;      // joint4 (indices as floats) + weight4
    private const int SkinnedFloatsPerVertex = FloatsPerVertex + SkinFloatsPerVertex; // vertexMainSkinned's stride

    /// <summary>Joint matrices the shared palette holds before it first grows (256 KiB).</summary>
    public const int InitialSkinnedJoints = 4096;

    /// <summary>The most joint matrices the shared palette grows to: WebGPU's default
    /// <c>maxStorageBufferBindingSize</c> (128 MiB) of 64-byte matrices.</summary>
    /// <remarks>Instances share the palette, which doubles as staged offsets need it; writes past this
    /// maximum are skipped and logged once per frame.</remarks>
    public const int MaxSkinnedJoints = 1 << 21;

    /// <summary>The scene lights a frame shades until a host sets <see cref="LightBudget"/>.</summary>
    public const int DefaultLightBudget = 256;

    /// <summary>The decals a frame draws until a host sets <see cref="DecalBudget"/>.</summary>
    public const int DefaultDecalBudget = 256;

    /// <summary>The fog volumes a frame's fog holds until a host sets <see cref="FogVolumeBudget"/>.</summary>
    public const int DefaultFogVolumeBudget = 256;

    private readonly IRenderer _renderer;
    private readonly ILogger _log;
    private readonly PbrContext _ctx;
    private readonly MaterialPrograms _programs;
    private readonly FrameGraph _graph;
    private readonly ArrayBufferWriter<RenderCommand> _commandWriter = new(256);
    private readonly HashSet<PbrGeometryOwnership> _geometry = [];
    private readonly object _geometryOwner = new();
    // One native call draws many primitives only from shared buffers, so rigid geometry is pooled when the
    // backend can multi-draw or merges indirect draws, and keeps buffers of its own otherwise.
    private readonly GeometryPool? _pool;
    // Variants a program's materials wanted and could not have, reported once each.
    private readonly HashSet<(int ProgramId, PbrMaterialVariant Variant)> _variantUnavailableReported = [];
    private bool _jointOverflowReported;  // report a full palette buffer once, not per instance
    private int _decalsPastBudget;  // the last frame's, so that the first frame to leave decals out reports them
    // Palette writes made after extraction posed the frame's boxes wait for the frame to end, so the frame
    // uploads the matrices its culling bounded.
    private bool _palettesCaptured;
    private Matrix4x4[] _heldMatrices = [];
    private int _heldMatrixCount;
    private readonly List<(int Offset, int Start, int Count)> _heldWrites = [];
    private float _renderScale = PbrUpscaling.Native;
    private bool _disposed;
    private bool _rendering;
#if PARADISE_PROFILING
    private readonly System.Diagnostics.Stopwatch _clock = new();
#endif

    /// <param name="renderer">The backend the frame is submitted to.</param>
    /// <param name="switches">The process-wide feature configuration, read each frame.
    /// Required so this renderer cannot silently ignore host configuration by creating a private
    /// switchboard; unconfigured hosts explicitly pass <c>new FeatureSwitches()</c>.</param>
    /// <param name="width">Frame width in pixels.</param>
    /// <param name="height">Frame height in pixels.</param>
    /// <param name="maxAnisotropy">Anisotropic filtering cap for material textures.</param>
    /// <param name="specularAaVariance">Geometric specular-AA strength.</param>
    /// <param name="specularAaClamp">Geometric specular-AA clamp.</param>
    /// <param name="logger">Where engine diagnostics go.</param>
    public PbrRenderer(
        IRenderer renderer, FeatureSwitches switches, uint width, uint height,
        ushort maxAnisotropy = 16, float specularAaVariance = 0.25f, float specularAaClamp = 0.18f,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(switches);
        _renderer = renderer;
        BeginStartupReport();
        _log = logger ?? NullLogger.Instance;
        var shaders = new EnginePrograms();
        _programs = new MaterialPrograms(renderer, shaders);
        _ctx = new PbrContext(renderer, _log, _programs, shaders, FrameSize.AtLeastOne(width, height));
        if (renderer.SupportsMultiDrawIndirect || renderer.MergesIndirectDraws) _pool = new GeometryPool(renderer, FloatsPerVertex);
        _graph = new FrameGraph(_ctx.Targets, _ctx.BindGroups, _log);
        Materials = new MaterialResourceCache(renderer, _programs.BuiltIn, maxAnisotropy, _ctx.Targets)
        {
            IsFrameInProgress = () => _rendering,
            VariantMaterialGroup = VariantMaterialGroup,
            HasDepthVariant = _programs.HasDepthVariant,
            CoverageGroup = () => _programs.CoverageGroup,
            ParallaxIgnored = name => LogParallaxIgnored(_log, name ?? "(unnamed)"),
            ReadsRecords = _programs.ReadsRecords,
            RecordParameters = _programs.RecordParametersOf,
            RecordGroup = () => _programs.RecordGroup,
        };
        _ctx.Materials = Materials;

        Pipeline = new RenderPipeline(_ctx.OutputSize.Width, _ctx.OutputSize.Height, switches) { OutputSizeOrder = PbrFeatureOrder.Upscaling };
        PbrBuiltInFeatures.AddTo(Pipeline, _ctx, specularAaVariance, specularAaClamp);
    }

    public MaterialResourceCache Materials { get; }

    /// <summary>The most materials that draw from a record at once where the backend has bindless tables
    /// (<see cref="PbrVisibility.MaterialRecords"/>); one past them keeps its bind group.</summary>
    public const int MaxMaterialRecords = MaterialTable.MaxRecords;

    /// <summary>Whether GPU-driven instances may read their materials from records on this backend.</summary>
    public bool SupportsMaterialRecords => _programs.SupportsRecords;

    /// <summary>The most scene lights a frame shades, 1 to <see cref="FrameUniformsGpu.MaxSceneLights"/>;
    /// <see cref="DefaultLightBudget"/> until set.</summary>
    /// <remarks>A frame shades the first lights of <see cref="PbrScene.Lights"/> up to it and leaves out the rest, which
    /// <see cref="LastDroppedLights"/> counts and a warning reports. A light of zero intensity or color is not counted: it
    /// takes no place in the budget. It is a limit, not a reservation: buffers and tables
    /// follow the lights frames hold. Binning tests every light against every froxel, so its cost grows with the
    /// lights and with the frame's size.</remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is below 1 or above the maximum.</exception>
    public int LightBudget
    {
        get => _ctx.LightBudget;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, FrameUniformsGpu.MaxSceneLights);
            if (_rendering) throw new InvalidOperationException("Set the light budget between frames.");
            _ctx.LightBudget = value;
        }
    }

    /// <summary>The scene lights the last <see cref="RenderFrame"/> left out, past <see cref="LightBudget"/>; those of zero
    /// intensity or color, which light nothing, are not among them.</summary>
    public int LastDroppedLights { get; private set; }

    /// <summary>The most decals a frame draws, 1 to <see cref="PbrDecals.MaxDecals"/>; <see cref="DefaultDecalBudget"/>
    /// until set.</summary>
    /// <remarks>A frame draws the first valid, enabled volumes of <see cref="PbrDecals.Volumes"/> up to it and leaves out
    /// the rest, which <see cref="LastDroppedDecals"/> counts and a warning reports. A limit, not a reservation: the
    /// decal buffer follows the decals frames hold. The decals are binned in the light grid's froxels, so a fragment
    /// pays for those near it; binning tests every decal against every froxel.</remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is below 1 or above the maximum.</exception>
    public int DecalBudget
    {
        get => _ctx.DecalBudget;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, PbrDecals.MaxDecals);
            if (_rendering) throw new InvalidOperationException("Set the decal budget between frames.");
            _ctx.DecalBudget = value;
        }
    }

    /// <summary>The decals the last <see cref="RenderFrame"/> left out: valid, enabled volumes past
    /// <see cref="DecalBudget"/>, and those whose material the decal texture array had no layers left for.</summary>
    public int LastDroppedDecals { get; private set; }

    /// <summary>The most local fog volumes a frame's fog holds, 1 to <see cref="PbrFogVolume.MaxPerScene"/>;
    /// <see cref="DefaultFogVolumeBudget"/> until set.</summary>
    /// <remarks>A frame with fog takes the first volumes of <see cref="PbrScene.FogVolumes"/> up to it and leaves out the
    /// rest, which <see cref="LastDroppedFogVolumes"/> counts and a warning reports. The volumes are binned in the light
    /// grid, a froxel for the froxel integration and a screen tile for the march, so a sample pays for those near it.</remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is below 1 or above the maximum.</exception>
    public int FogVolumeBudget
    {
        get => _ctx.FogVolumeBudget;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, PbrFogVolume.MaxPerScene);
            if (_rendering) throw new InvalidOperationException("Set the fog volume budget between frames.");
            _ctx.FogVolumeBudget = value;
        }
    }

    /// <summary>The fog volumes the last <see cref="RenderFrame"/> left out, past <see cref="FogVolumeBudget"/>.</summary>
    public int LastDroppedFogVolumes { get; private set; }

    /// <summary>CPU time the last <see cref="RenderFrame"/> spent in each of its phases. Filled
    /// only by a build with <c>-p:ParadiseProfiling=true</c>; zero otherwise.</summary>
    public PbrCpuTimings LastCpuTimings { get; private set; }

    /// <summary>What the last <see cref="RenderFrame"/> left off the GPU-driven path and why, and what each geometry pass
    /// drew on each path.</summary>
    /// <remarks>Read it between frames; during a frame it is empty. The draws by pass are counted from the frame's
    /// commands on the first read after the frame, so a host that never reads it pays nothing for them.</remarks>
    public PbrPathReport LastPathReport
    {
        get
        {
            if (_pathReportPending && !_rendering) CompletePathReport();
            return _pathReport;
        }
    }

    /// <summary>Whether a profiling build times <see cref="RenderFrame"/>'s phases into <see cref="LastCpuTimings"/>;
    /// true by default.</summary>
    /// <remarks>A benchmark's control run turns it off to learn what measuring costs (#526). No effect in a build
    /// without profiling.</remarks>
    public bool CpuTimingEnabled { get; set; } = true;

    /// <summary>Whether the last <see cref="RenderFrame"/> went to the GPU; false before the first.</summary>
    /// <remarks>False where the backend dropped it (<see cref="IRenderer.TrySubmit"/>): on a lost or outdated surface, or in
    /// a browser while its pipelines are being built. A host that renders only on demand renders again until it is true.</remarks>
    public bool LastFrameSubmitted { get; private set; }

    /// <summary>The passes the last frame submitted, in the order a backend times them.</summary>
    public IReadOnlyList<string> LastPassNames => _graph.LivePassNames;

    /// <summary>The features that make up a frame, in the order they set up. A host adds its own
    /// through <see cref="RenderPipeline.Add"/> — after these by default, or at a
    /// <see cref="PbrFeatureOrder"/> slot to land between two of them; they see the engine's
    /// targets by the names in <see cref="PbrTargets"/> and its results by those in
    /// <see cref="PbrResults"/>.</summary>
    public RenderPipeline Pipeline { get; }

    /// <summary>The engine's feature configuration, as this renderer reads it every frame.
    /// Flipping a switch here changes the next frame — see <see cref="PbrFeatures"/> for the
    /// names, and note that a scene's own <c>Enabled</c> flags still have to agree.</summary>
    public FeatureSwitches Switches => Pipeline.Switches;

    /// <summary>The size of the finished frame: what the renderer was made with or last resized to.</summary>
    public FrameSize OutputSize => _ctx.OutputSize;

    /// <summary>The size the last frame's scene was drawn at, <see cref="OutputSize"/> by the scene's <see cref="PbrUpscaling.Scale"/>.</summary>
    /// <remarks>A frame takes its scene's scale when it begins, so a scale just set is not in it yet.</remarks>
    public FrameSize RenderSize => _ctx.RenderSize;

    /// <summary>The finished frame's width over its height, for the camera's projection at any render scale.</summary>
    /// <remarks>The render size is rounded to whole pixels, so its own ratio differs a little and would change the view.</remarks>
    public float AspectRatio => _ctx.OutputSize.Width / (float)_ctx.OutputSize.Height;

    /// <summary>Resizes the finished frame; the render size follows by the scale the last frame was drawn at.</summary>
    public void Resize(uint width, uint height)
    {
        var size = FrameSize.AtLeastOne(width, height);
        if (size == _ctx.OutputSize) return;
        Resize(PbrUpscaling.RenderSize(size, _renderScale), size);
    }

    /// <summary>Takes the scene's render scale for the frame, once its switches are known and before anything reads a size.</summary>
    private void ApplyRenderScale(PbrScene scene)
    {
        _renderScale = Pipeline.IsEnabled(PbrFeatures.Upscaling.Id) ? scene.Upscaling.Scale : PbrUpscaling.Native;
        var renderSize = PbrUpscaling.RenderSize(_ctx.OutputSize, _renderScale);
        if (renderSize != _ctx.RenderSize) Resize(renderSize, _ctx.OutputSize);
        _ctx.TemporalUpscaling = renderSize != _ctx.OutputSize && scene.Upscaling.Filter == PbrUpscalingFilter.Temporal
            && Pipeline.IsEnabled(PbrFeatures.MotionVectors.Id) && Pipeline.IsEnabled(PbrFeatures.Scene.Id);
    }

    private void Resize(FrameSize renderSize, FrameSize outputSize)
    {
        _ctx.Resize(renderSize, outputSize);
        // Features re-declare their targets in list order, so the capture — whose ViewChanged
        // subscribers rebind materials — sees a consistent scene before it fires.
        Pipeline.Resize(renderSize, outputSize);
    }

    /// <summary>Registers a custom rigid material shader and returns its positive program
    /// ID.</summary>
    /// <remarks>Compile game shaders against Common/pbrCore.slang and load them through
    /// ShaderProgramLoader. A program compiled against another <see cref="PbrShaderApi"/> version, or
    /// headers that record none, is refused before any layout check. Extra group-2 bindings start at StandardMaterialEntryCount; groups
    /// 0/1/3 must be compatible subsets of the built-in layout. Optional instanced entry points
    /// use Common/pbrInstancing.slang and its group-0 storage binding. Validate at registration to avoid
    /// asynchronous GPU errors. Shadows and prepass use built-in vertices, so opaque vertex
    /// displacement is not reflected in those passes; they draw whole triangles too, unless the
    /// program promises <see cref="MaterialProgramOptions.StockAlphaCutout"/>.</remarks>
    public int RegisterMaterialProgram(
        ShaderProgramDesc program,
        string vertexEntryPoint = "vertexMain",
        string fragmentEntryPoint = "fragmentMain") =>
        _programs.Register(Materials, program, vertexEntryPoint, fragmentEntryPoint);

    /// <summary>Registers a custom rigid material with explicit optimization guarantees and optional instanced entries.</summary>
    public int RegisterMaterialProgram(
        ShaderProgramDesc program,
        MaterialProgramOptions options,
        string vertexEntryPoint = "vertexMain",
        string fragmentEntryPoint = "fragmentMain") =>
        _programs.Register(Materials, program, vertexEntryPoint, fragmentEntryPoint, options);

    /// <summary>Registers a surface shader's generated programs and returns its positive program ID, which
    /// every <see cref="MaterialResourceCache"/> <c>AddMaterial</c> overload takes as a whole program's.</summary>
    /// <remarks>Build the surface with a <c>SlangSurfaceShader</c> item and load it with
    /// <see cref="PbrSurfaceShader.Load"/>. Its materials draw rigid and skinned, single and instanced, and on the
    /// GPU-driven path where the stock material would. A surface without a vertex hook leaves the depth, shadow and
    /// motion passes to the stock programs unless a material of it is alpha-masked, which they then cut out by the
    /// surface's opacity; a surface with one is placed by it in every pass, and is never culled by its mesh's bounds.
    /// Release it with <see cref="ReleaseMaterialProgram"/>.</remarks>
    public int RegisterSurfaceShader(PbrSurfaceShader surface)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _programs.RegisterSurface(Materials, surface);
    }

    /// <summary>Whether materials of <paramref name="programId"/>, 0 for the built-in program, draw their extension textures and
    /// feature data (<see cref="PbrMaterialTextures.Clearcoat"/> and on, <see cref="PbrMaterialDesc.Detail"/>,
    /// <see cref="PbrMaterialDesc.Height"/>, <see cref="PbrMaterialDesc.Triplanar"/>).</summary>
    /// <remarks>They need a program that binds more sampled textures a stage than WebGPU's default of 16, so the answer
    /// follows from <see cref="IRenderer.MaxSampledTexturesPerShaderStage"/> and, for a surface shader, from the textures it
    /// binds itself. Where false, such a material draws from its factors and the five standard textures, and the renderer
    /// logs so once a program. A whole material program binds none of them.</remarks>
    /// <exception cref="ArgumentException">No custom program is registered as <paramref name="programId"/>.</exception>
    public bool SupportsExtendedMaterials(int programId = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(programId);
        return _programs.VariantMaterialGroup(programId, PbrMaterialVariant.Extended, out _) is not null;
    }

    private BindGroupLayoutDesc? VariantMaterialGroup(int programId, PbrMaterialVariant variant, string? material)
    {
        var group = _programs.VariantMaterialGroup(programId, variant, out var unavailable);
        // What keeps one extended variant from a device keeps them all.
        if (PbrMaterialVariants.BindsExtended(variant)) variant = PbrMaterialVariant.Extended;
        if (unavailable is not null && _variantUnavailableReported.Add((programId, variant)))
            LogVariantUnavailable(_log, material ?? "(unnamed)", variant, unavailable);
        return group;
    }

    /// <summary>Releases an unused custom material program and its cached pipelines.</summary>
    public bool ReleaseMaterialProgram(int programId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_rendering) throw new InvalidOperationException("Release render resources between frames.");
        return _programs.Release(Materials, programId);
    }

    /// <summary>Replaces a registered custom program's shaders under its ID, keeping its materials and their bind
    /// groups; the next frame draws with it.</summary>
    /// <remarks>Call between frames. <paramref name="program"/> is validated as registration validates one, with the
    /// entry points and <see cref="MaterialProgramOptions"/> the program was registered with, and its group-2 layout
    /// must be the one the program's materials were built with. A program that fails either is refused before
    /// anything changes, so the registered one keeps drawing. Otherwise the program's cached pipelines are destroyed
    /// and rebuild on their next use. Shader hot reload (<c>Paradise.Rendering.ShaderReload</c>) calls this. A program
    /// registered with a <see cref="MaterialProgramOptions.RecordProgram"/> is left without one, which was compiled from the
    /// source before the edit: its materials draw from their bind groups until
    /// <see cref="ReloadMaterialProgram(int, ShaderProgramDesc, ShaderProgramDesc)"/> replaces both.</remarks>
    /// <exception cref="ArgumentException">No custom program is registered as <paramref name="programId"/>.</exception>
    /// <exception cref="InvalidOperationException">The program is invalid, not layout-compatible with the frame, or
    /// changes the program's group-2 layout; the message names the binding.</exception>
    public void ReloadMaterialProgram(int programId, ShaderProgramDesc program) => ReloadProgram(programId, program, null);

    /// <summary>Replaces a registered custom program's shaders and its record program together
    /// (<see cref="MaterialProgramOptions.RecordProgram"/>), as <see cref="ReloadMaterialProgram(int, ShaderProgramDesc)"/>
    /// replaces the first: its materials keep drawing from their records, with the replacement.</summary>
    /// <remarks>A material gets its record when it is made and never later: one made while the program had no record program,
    /// after <see cref="ReloadMaterialProgram(int, ShaderProgramDesc)"/> say, keeps its bind group when this brings one back,
    /// and <see cref="PbrPathReport.Records"/> counts it under <see cref="PbrRecordReason.NoRecordProgram"/>.</remarks>
    /// <exception cref="InvalidOperationException">Also where <paramref name="recordProgram"/> is not a record program of
    /// this engine's headers.</exception>
    public void ReloadMaterialProgram(int programId, ShaderProgramDesc program, ShaderProgramDesc recordProgram)
    {
        ArgumentNullException.ThrowIfNull(recordProgram);
        ReloadProgram(programId, program, recordProgram);
    }

    private void ReloadProgram(int programId, ShaderProgramDesc program, ShaderProgramDesc? recordProgram)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(program);
        if (_rendering) throw new InvalidOperationException("Reload material programs between frames.");
        _programs.Reload(Materials, programId, program, recordProgram);
        // Whether its materials draw from their records follows the programs it came with.
        Pipeline.Find<GpuDrivenFeature>()?.Scene.InvalidateGroups();
    }

    /// <summary>Replaces a registered surface shader's programs, every pass's, under its ID, keeping its materials and
    /// their bind groups; the next frame draws with them in the main pass, the prepass, the shadow casters and the
    /// motion vectors.</summary>
    /// <remarks>Call between frames. The programs are validated as <see cref="RegisterSurfaceShader"/> validates
    /// them, the main program's group-2 layout must be the one the surface's materials were built with, and the surface
    /// must keep or lack the vertex hook as the registered one does: whether it displaces decided how every pass draws
    /// the materials made with it. A surface that fails any of these is refused before anything changes, so the
    /// registered programs keep drawing. Otherwise the surface's cached pipelines are destroyed and rebuild on their
    /// next use, and the shadow views kept from earlier frames are drawn again. Shader hot reload
    /// (<c>Paradise.Rendering.ShaderReload</c>) calls this.</remarks>
    /// <exception cref="ArgumentException">No custom program is registered as <paramref name="programId"/>.</exception>
    /// <exception cref="InvalidOperationException">The program is not a surface shader; or the surface is invalid, not
    /// layout-compatible with the frame, changes the group-2 layout (the message names the binding), or adds or removes
    /// the vertex hook (the message names the surface).</exception>
    public void ReloadSurfaceShader(int programId, PbrSurfaceShader surface)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(surface);
        if (_rendering) throw new InvalidOperationException("Reload material programs between frames.");
        _programs.ReloadSurface(Materials, programId, surface);
        // The shadow cache compares casters, not what draws them: a surface's opacity cuts its masked materials' shadows.
        Pipeline.Find<ShadowFeature>()?.InvalidateKeptViews();
        // Whether its materials draw from their records follows the programs it came with.
        Pipeline.Find<GpuDrivenFeature>()?.Scene.InvalidateGroups();
    }

    /// <summary>Replaces one of the engine's own programs, <c>Shaders.pbr</c>, <c>Shaders.shadow</c> or
    /// <c>Shaders.bloom</c> say, with one compiled from an edited source; the next frame draws with it.</summary>
    /// <remarks>Call between frames. The replacement must keep the program's interface: its entry points, every
    /// binding of its bind groups, its push constants, vertex inputs and the fields of its buffers, which the renderer
    /// built its bind groups and uniform data around; only its code changes. One that does not is refused before
    /// anything changes, and the program it would replace keeps drawing. Otherwise every part of the renderer that
    /// built pipelines from the program destroys them and builds them again from the replacement, now or on its next
    /// use; the shadow views kept from earlier frames are drawn again. Programs the renderer loads later, a feature's
    /// first use of one say, load the replacement. Shader hot reload (<c>Paradise.Rendering.ShaderReload</c>) calls this;
    /// a host that never does pays nothing in its frames.</remarks>
    /// <param name="name">The program's name, <c>Shaders.</c> and its source's file name without extension, as
    /// <see cref="ShaderProgramDesc.Name"/> has it for a program the run-time compiler built.</param>
    /// <param name="program">The replacement.</param>
    /// <exception cref="ArgumentException">The engine has no program <paramref name="name"/>.</exception>
    /// <exception cref="InvalidOperationException">The replacement changes the program's interface, and the message names
    /// what; or the backend refused a pipeline built from it, and every part of the renderer builds its pipelines from
    /// the program it had again.</exception>
    public void ReloadEngineProgram(string name, ShaderProgramDesc program)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(program);
        if (_rendering) throw new InvalidOperationException("Reload engine programs between frames.");
        var previous = _ctx.Shaders.Replace(name, program);
        try
        {
            RebuildFrom(name, program);
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or NotSupportedException)
        {
            // The backend refused a pipeline: every part goes back to the program it had, whose pipelines it built before.
            _ctx.Shaders.Replace(name, previous);
            RebuildFrom(name, previous);
            throw new InvalidOperationException(
                $"Engine program '{name}' cannot be replaced: the backend refused a pipeline built from it, and the program " +
                $"it would replace draws again. {error.Message}", error);
        }
    }

    private void RebuildFrom(string name, ShaderProgramDesc program)
    {
        _programs.ProgramReplaced(name, program);
        foreach (var feature in Pipeline.Features)
            if (feature is IEngineProgramUser user) user.ProgramReplaced(name, program);
    }

    /// <summary>Creates the pipelines of <paramref name="feature"/>'s own passes now, those not created yet, for an effect
    /// the host is about to turn on.</summary>
    /// <remarks>Call between frames. A feature creates its pipelines in the first frame that draws with them, so turning one
    /// on in play costs that frame their build, or in a browser holds the picture until they are ready. An effect may
    /// also need others' passes: warm up <see cref="PbrFeatures.Composite"/> and <see cref="PbrFeatures.Presentation"/>
    /// with the first display effect (color grading to FXAA), <see cref="PbrFeatures.Prepass"/> with one that reads depth and
    /// <see cref="PbrFeatures.MotionVectors"/> with one that reads motion. Pipelines that follow the scene's geometry and materials (skinned,
    /// cut-out, mirrored or GPU-driven draws, say) are not covered. Dawn builds a pipeline when a frame first binds it unless
    /// <c>WebGpuRendererOptions.ParallelPipelineCreation</c> is off, so there this only loads the programs.</remarks>
    /// <param name="feature">A feature of <see cref="Pipeline"/>, on or off, such as <c>PbrFeatures.Bloom.Id</c>; nothing
    /// happens for one that is not there or has nothing to create ahead.</param>
    public void WarmUp(FeatureId feature)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_rendering) throw new InvalidOperationException("Warm up features between frames.");
        foreach (var candidate in Pipeline.Features)
            if (candidate.Definition.Id == feature && candidate is IEngineProgramUser user) user.WarmUp();
    }

    internal ShaderProgramDesc EngineProgramForTest(string name) => _ctx.Shaders.Load(name);

    /// <summary>Stage one instance's joint matrices at <paramref name="offset"/> in the palette
    /// buffer. Call for every skinned instance each frame before <see cref="RenderFrame"/>, which
    /// uploads the whole staged range in one write.
    ///
    /// Matrices use the same convention as <c>DrawUniformsGpu.Mvp</c> — a System.Numerics
    /// row-vector product, applied in the shader as <c>mul(matrix, vector)</c>.</summary>
    /// <remarks>A write made during a frame after its extraction, from a feature's <c>Setup</c> say, is held until
    /// the frame ends and reaches the next frame: culling bounds each skinned draw by the palette extraction saw,
    /// so that is the palette the frame uploads.</remarks>
    public void SetJointPalette(int offset, ReadOnlySpan<Matrix4x4> matrices)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_palettesCaptured)
        {
            Hold(offset, matrices);
            return;
        }
        // Growth replaces the buffer that this frame's recorded bind groups name, so it waits for a
        // write made between frames; a write during a frame that needs more room is an overflow.
        var end = (long)offset + matrices.Length;
        if (offset < 0 || end > int.MaxValue || !(end <= _ctx.JointCapacity || (!_rendering && _ctx.EnsureJointCapacity((int)end))))
        {
            // Report overflow once per frame; missing palettes otherwise resemble broken rigs.
            if (!_jointOverflowReported)
            {
                _jointOverflowReported = true;
                LogJointPaletteOverflow(_log, offset, matrices.Length, MaxSkinnedJoints);
            }
            return;
        }
        matrices.CopyTo(_ctx.JointPalettes.AsSpan(offset));
        _ctx.JointHighWater = Math.Max(_ctx.JointHighWater, offset + matrices.Length);
    }

    private void Hold(int offset, ReadOnlySpan<Matrix4x4> matrices)
    {
        var end = _heldMatrixCount + matrices.Length;
        if (end > _heldMatrices.Length) Array.Resize(ref _heldMatrices, Math.Max(end, _heldMatrices.Length * 2));
        matrices.CopyTo(_heldMatrices.AsSpan(_heldMatrixCount));
        _heldWrites.Add((offset, _heldMatrixCount, matrices.Length));
        _heldMatrixCount = end;
    }

    /// <summary>Applies, in order, the palette writes held during the frame that just ended.</summary>
    private void ReleaseHeldPalettes()
    {
        _palettesCaptured = false;
        if (_disposed) return;
        foreach (var (offset, start, count) in _heldWrites) SetJointPalette(offset, _heldMatrices.AsSpan(start, count));
        _heldWrites.Clear();
        _heldMatrixCount = 0;
    }

    /// <summary>Uploads a skinned primitive by interleaving 12 vertex floats with 8 joint/weight floats.</summary>
    /// <remarks>Separate vertex and joint/weight streams are combined once into the
    /// 20-float <c>vertexMainSkinned</c> stream. Subsequent poses upload joint palettes rather than
    /// rewriting every vertex.</remarks>
    public PbrPrimitive UploadSkinnedPrimitive(ReadOnlySpan<float> vertices, ReadOnlySpan<float> jointsWeights, ReadOnlySpan<uint> indices, int materialId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_rendering) throw new InvalidOperationException("Upload render resources between frames.");
        if (vertices.Length % FloatsPerVertex != 0)
            throw new ArgumentException("The vertex stream must contain complete vertices.", nameof(vertices));
        var vertexCount = vertices.Length / FloatsPerVertex;
        if (vertexCount * SkinFloatsPerVertex != jointsWeights.Length)
        {
            throw new ArgumentException(
                $"Skin stream holds {jointsWeights.Length} floats; {vertexCount} vertices need " +
                $"{vertexCount * SkinFloatsPerVertex}.", nameof(jointsWeights));
        }

        var interleaved = new float[vertexCount * SkinnedFloatsPerVertex];
        for (var i = 0; i < vertexCount; i++)
        {
            vertices.Slice(i * FloatsPerVertex, FloatsPerVertex).CopyTo(interleaved.AsSpan(i * SkinnedFloatsPerVertex));
            jointsWeights.Slice(i * SkinFloatsPerVertex, SkinFloatsPerVertex)
                .CopyTo(interleaved.AsSpan(i * SkinnedFloatsPerVertex + FloatsPerVertex));
        }

        return UploadSkinnedPrimitive(interleaved, indices, materialId);
    }

    /// <summary>Uploads an already-interleaved 20-float skinned stream from cooked or procedural geometry.</summary>
    /// <remarks>The source spans are consumed synchronously and are not retained. The primitive keeps, for each joint
    /// its vertices name, the box of those vertices, from which each frame bounds its posed draws for culling.</remarks>
    public PbrPrimitive UploadSkinnedPrimitive(ReadOnlySpan<float> vertices, ReadOnlySpan<uint> indices, int materialId)
    {
        var primitive = UploadPrimitive(vertices, indices, materialId, stride: SkinnedFloatsPerVertex);
        return primitive with
        {
            Skinned = true,
            SkinBounds = SkinBounds.Build(vertices, SkinnedFloatsPerVertex, MaxSkinnedJoints),
        };
    }

    /// <summary>Upload one interleaved primitive (12 floats per vertex: pos3/normal3/uv2/tan4 —
    /// the rigid PBR layout). Also the entry point for procedural geometry.
    /// <paramref name="dynamic"/> makes the vertex buffer updatable via
    /// <see cref="UpdatePrimitiveVertices"/> — the CPU-skinning path re-writes it per frame.</summary>
    /// <remarks>Call between render frames; material variants borrow the returned geometry's lifetime.</remarks>
    public PbrPrimitive UploadPrimitive(ReadOnlySpan<float> vertices, ReadOnlySpan<uint> indices, int materialId, bool dynamic = false, int stride = FloatsPerVertex)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_rendering) throw new InvalidOperationException("Upload render resources between frames.");
        var traceMesh = _ctx.Trace.AddMesh(vertices, stride, indices);
        var vb = default(BufferHandle);
        var ib = default(BufferHandle);
        PooledGeometry? pooled = null;
        try
        {
            if (_pool is not null && !dynamic && stride == FloatsPerVertex)
            {
                pooled = _pool.Add(vertices, indices);
                vb = pooled.Value.Vertices;
                ib = pooled.Value.Indices;
            }
            else
            {
                var vbDesc = new BufferDesc("PbrVertices", 0, dynamic ? BufferUsage.Vertex | BufferUsage.CopyDst : BufferUsage.Vertex);
                vb = _renderer.CreateBufferWithData(in vbDesc, vertices);
                var ibDesc = new BufferDesc("PbrIndices", 0, BufferUsage.Index);
                ib = _renderer.CreateBufferWithData(in ibDesc, indices);
            }

            // Position occupies the first three floats in either rigid or skinned streams.
            var min = new Vector3(float.MaxValue);
            var max = new Vector3(float.MinValue);
            for (var v = 0; v + 2 < vertices.Length; v += stride)
            {
                var p = new Vector3(vertices[v], vertices[v + 1], vertices[v + 2]);
                min = Vector3.Min(min, p);
                max = Vector3.Max(max, p);
            }
            if (vertices.Length < stride) { min = max = Vector3.Zero; }

            var ownership = new PbrGeometryOwnership(_geometryOwner, vb, ib, traceMesh, pooled);
            var primitive = new PbrPrimitive(
                vb, ib, (uint)indices.Length,
                (ulong)vertices.Length * sizeof(float), (ulong)indices.Length * sizeof(uint), materialId,
                min, max, TraceMesh: traceMesh, Dynamic: dynamic)
            {
                Ownership = ownership,
                VertexByteOffset = pooled is { } vertexRange ? (ulong)vertexRange.BaseVertex * FloatsPerVertex * sizeof(float) : 0,
                IndexByteOffset = pooled is { } indexRange ? (ulong)indexRange.FirstIndex * sizeof(uint) : 0,
            };
            _geometry.Add(ownership);
            return primitive;
        }
        catch
        {
            if (pooled is { } range) _pool!.Free(range);
            else
            {
                if (ib.IsValid) _renderer.DestroyBuffer(ib);
                if (vb.IsValid) _renderer.DestroyBuffer(vb);
            }
            if (traceMesh >= 0) _ctx.Trace.RemoveMesh(traceMesh);
            throw;
        }
    }

    /// <summary>Releases an uploaded primitive's geometry and trace hierarchy once.</summary>
    /// <remarks>Material variants made with <c>with</c> borrow the same geometry ownership;
    /// release only after every mesh using it has retired, between frames. Materials have their
    /// own lifetime. A repeated release returns false; foreign geometry is rejected.</remarks>
    public bool ReleasePrimitive(PbrPrimitive primitive)
    {
        ArgumentNullException.ThrowIfNull(primitive);
        var ownership = primitive.Ownership;
        if (ownership is null || !Owns(ownership, primitive) || ownership.TraceMesh != primitive.TraceMesh)
            throw new ArgumentException("The primitive does not identify geometry uploaded by this renderer.", nameof(primitive));
        if (ownership.Released) return false;
        if (_rendering) throw new InvalidOperationException("Release render resources between frames.");
        ReleaseGeometry(ownership);
        return true;
    }

    private void ReleaseGeometry(PbrGeometryOwnership ownership)
    {
        ownership.Released = true;
        _geometry.Remove(ownership);
        if (ownership.TraceMesh >= 0) _ctx.Trace.RemoveMesh(ownership.TraceMesh);
        if (ownership.Pooled is { } pooled)
        {
            _pool!.Free(pooled);
            return;
        }
        try { _renderer.DestroyBuffer(ownership.Vertices); }
        finally { _renderer.DestroyBuffer(ownership.Indices); }
    }

    /// <summary>Builds the trace hierarchy of every uploaded primitive now, so the next frame that traces (probe GI,
    /// ray-traced AO) sees the whole scene and builds nothing.</summary>
    /// <remarks>Call between frames, at load: it builds on this thread and the build workers, and returns once
    /// every hierarchy is built, merged and uploaded. Without it the first frame that traces starts the builds on
    /// workers, and each primitive joins tracing in a frame after its hierarchy is ready; until then it neither
    /// occludes nor bounces light. A host that never traces needs neither call and builds nothing.</remarks>
    public void BuildTraceGeometry()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_rendering) throw new InvalidOperationException("Build trace geometry between frames.");
        _ctx.Trace.CompleteBuilds();
    }

    /// <summary>Starts building every uploaded primitive's trace hierarchy on worker threads, and each primitive
    /// uploaded later as it is uploaded, without waiting.</summary>
    /// <remarks>A loading screen calls this, renders until <see cref="PendingTraceHierarchies"/> is zero, then
    /// calls <see cref="BuildTraceGeometry"/>, which is left only the merge and the upload.</remarks>
    public void StartTraceGeometry()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _ctx.Trace.StartBuilds();
    }

    /// <summary>Primitives whose trace hierarchy is queued or building on a worker.</summary>
    public int PendingTraceHierarchies => _ctx.Trace.PendingMeshCount;

    /// <summary>Whether <paramref name="ownership"/>, from this renderer, holds exactly the geometry <paramref name="primitive"/> names.</summary>
    private bool Owns(PbrGeometryOwnership ownership, PbrPrimitive primitive) =>
        ReferenceEquals(ownership.Owner, _geometryOwner)
        && ownership.Vertices == primitive.VertexBuffer && ownership.Indices == primitive.IndexBuffer
        && primitive.VertexByteOffset == (ownership.Pooled is { } vertices ? (ulong)vertices.BaseVertex * FloatsPerVertex * sizeof(float) : 0)
        && primitive.IndexByteOffset == (ownership.Pooled is { } indices ? (ulong)indices.FirstIndex * sizeof(uint) : 0);

    private void ValidateGeometry(PbrPrimitive primitive)
    {
        if (primitive.Ownership is not { } ownership) return;
        if (!Owns(ownership, primitive))
            throw new ArgumentException("The primitive does not identify geometry uploaded by this renderer.", nameof(primitive));
        ObjectDisposedException.ThrowIf(ownership.Released, primitive);
    }

    // The meshes and GI proxies this frame has validated: instances share meshes, and each needs checking once
    // a frame (a mesh's primitives can change between frames). Emptied after each frame, so they keep nothing alive.
    private readonly HashSet<PbrMesh> _validatedMeshes = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<PbrMesh> _validatedProxies = new(ReferenceEqualityComparer.Instance);

    private void ValidateGeometry(PbrScene scene)
    {
        try
        {
            foreach (var instance in scene.Instances)
            {
                var mesh = instance.Mesh;
                if (_validatedMeshes.Add(mesh))
                {
                    foreach (var primitive in mesh.Primitives) ValidateGeometry(primitive);
                    ValidateLods(mesh);
                }
                if (instance.GiMesh is { } proxy) ValidateProxy(proxy);
            }
            foreach (var instance in scene.GiGeometry.Instances) ValidateProxy(instance.GiMesh ?? instance.Mesh);
        }
        finally
        {
            _validatedMeshes.Clear();
            _validatedProxies.Clear();
        }
    }

    private void ValidateProxy(PbrMesh proxy)
    {
        if (!_validatedProxies.Add(proxy)) return;
        foreach (var primitive in proxy.Primitives) ValidateGeometry(primitive);
    }

    private void ValidateLods(PbrMesh mesh)
    {
        var finer = float.PositiveInfinity;
        var finerError = 0f;
        foreach (var lod in mesh.Lods)
        {
            ArgumentNullException.ThrowIfNull(lod, nameof(mesh));
            if (lod.GeometricError.HasValue != LodSelection.ByError(mesh))
                throw new ArgumentException("Every level of detail of a mesh carries a geometric error, or none does.", nameof(mesh));
            if (lod.GeometricError is { } error)
            {
                if (!(float.IsFinite(error) && error >= finerError))
                    throw new ArgumentException(
                        $"Level-of-detail geometric errors must be finite, not negative and not decrease from level to level; found {error} after {finerError}.",
                        nameof(mesh));
                finerError = error;
            }
            else if (!(lod.ScreenSize > 0f && lod.ScreenSize < finer))
                throw new ArgumentException(
                    $"Level-of-detail screen sizes must be positive and decrease from level to level; found {lod.ScreenSize} after {finer}.",
                    nameof(mesh));
            finer = lod.ScreenSize;
            foreach (var primitive in lod.Primitives) ValidateGeometry(primitive);
        }
    }

    /// <summary>Re-write a dynamic primitive's vertex stream (CPU skinning). The primitive must
    /// have been uploaded with <c>dynamic: true</c>; the float count must match the upload.
    /// NOTE: the shadow frustum fit uses the UPLOAD-time AABB — poses that swing far outside
    /// the bind-pose bounds can clip at the directional shadow edge.</summary>
    public void UpdatePrimitiveVertices(in PbrPrimitive primitive, ReadOnlySpan<float> vertices)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateGeometry(primitive);
        if ((ulong)vertices.Length * sizeof(float) != primitive.VertexByteLength)
            throw new ArgumentException(
                $"Vertex float count {vertices.Length} does not match the uploaded primitive " +
                $"({primitive.VertexByteLength / sizeof(float)}).");
        _renderer.UpdateBuffer(primitive.VertexBuffer, 0, vertices);
    }

    /// <summary>Extract a frame, declare and compile its passes, then upload and submit.</summary>
    /// <remarks>Finish instance and joint-palette updates before calling this method or during
    /// feature PrepareFrame callbacks. Instance data is frozen before feature Setup runs.</remarks>
    /// <remarks>State carried into the next frame (temporal history, the GI update schedule, the
    /// previous jitter) advances only when the backend submitted the frame; a frame dropped on a
    /// lost or outdated surface, or one that threw, leaves it as the last submitted frame did.</remarks>
    public void RenderFrame(PbrScene scene)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_rendering) throw new InvalidOperationException("A render frame is already active.");
        _rendering = true;
        LastFrameSubmitted = false;
        var submitted = false;
        var pipelines = _renderer.PipelineCreations?.Mark() ?? default;
        try
        {
            submitted = RenderFrameCore(scene);
            if (submitted) Materials.Records?.FrameSubmitted();
            if (submitted) Materials.FrameSubmitted();
        }
        finally
        {
            try { Pipeline.EndFrame(submitted); }
            finally
            {
                try { _ctx.EndFrame(submitted); }
                finally
                {
                    _rendering = false;
                    ReleaseHeldPalettes();
                }
            }
        }
        LastFrameSubmitted = submitted;
        ReportFramePipelines(pipelines, submitted);
    }

    private bool RenderFrameCore(PbrScene scene)
    {

        var timings = new PbrCpuTimings();
        BeginPathReport();
        Lap();
        // Before anything reads a switch: this fixes which features run in THIS frame and is the
        // only place a transition is announced, so the trace-hierarchy decision below and the
        // features' own setup cannot disagree about what is on.
        _ctx.BeginFrame(scene);
        Pipeline.BeginFrame();
        ApplyRenderScale(scene);
        Pipeline.PrepareFrame();
        _ctx.SelectLights();
        ReportDroppedLights(_ctx.Lights.Dropped);
        ReportDroppedVolumes();
        ValidateGeometry(scene);
        var gpuPath = !(scene.Visibility.GpuDriven && Pipeline.IsEnabled(PbrFeatures.GpuDriven.Id)) ? PbrPathReason.PathOff
            : !_renderer.SupportsIndirectFirstInstance ? PbrPathReason.NoIndirectFirstInstance
            : PbrPathReason.None;
        var gpuOcclusion = scene.Visibility.OcclusionEnabled && Pipeline.IsEnabled(PbrFeatures.OcclusionCulling.Id);
        _palettesCaptured = true;
        _ctx.Frame.Extract(scene, Materials, _ctx.View, _ctx.ViewProjection, _ctx.JointPalettes,
            Pipeline.IsEnabled(PbrFeatures.Instancing.Id), _ctx.OutputSize.Height, gpuPath, gpuOcclusion);
        var opaque = _ctx.Opaque;
        _ctx.EnsureDrawCapacity(_ctx.Frame.DrawCount);

        Materials.ResolveTargets();
        Materials.UploadParameters();
        timings.Partition = Lap();
        // The instance hierarchy is a per-frame CPU build; only frames that trace pay for it —
        // which means asking the switches too, or a build with the tracers configured off still
        // pays for a hierarchy nothing will walk.
        var tracesAo = scene.RayTracedAo.Enabled && Pipeline.IsEnabled(PbrFeatures.RayTracedAo.Id);
        var tracesGi = _ctx.TraceGlobalIllumination;
        if (tracesAo || tracesGi)
            _ctx.Trace.BuildFrame(opaque, Materials, scene, rayTracedAo: tracesAo, globalIllumination: tracesGi,
                gpuInstances: _ctx.Frame.GpuInstances);
        timings.TraceBuild = Lap();
        // Staging remains mandatory when the preparation feature is switched off.
        if (!Pipeline.IsEnabled(PbrFeatures.DrawPreparation.Id))
            _ctx.Frame.PrepareDirect(_ctx.DrawStaging, (int)_ctx.DrawStride);
        _graph.Reset();
        Pipeline.Setup(_graph);
        timings.Setup = Lap();

        _commandWriter.ResetWrittenCount();
        var stream = _graph.Compile(_commandWriter);
        _ctx.BindGroups.EndFrame();
        timings.Compile = Lap();
        EndPathReport(stream);

        // Frame extraction and pass recording are complete; upload everything the stream reads.
        Pipeline.BeforeSubmit();
        if (_ctx.Frame.DrawCount > 0)
            _renderer.UpdateBuffer<byte>(_ctx.DrawUniformRing, 0, _ctx.DrawStaging.AsSpan(0, _ctx.Frame.DrawCount * (int)_ctx.DrawStride));
        // One write for every skinned instance staged this frame — the payload GPU skinning trades
        // for the whole vertex stream. Reset so a frame that skins nothing uploads nothing.
        if (_ctx.JointHighWater > 0)
        {
            _renderer.UpdateBuffer<Matrix4x4>(_ctx.JointBuffer, 0, _ctx.JointPalettes.AsSpan(0, _ctx.JointHighWater));
            _ctx.JointHighWater = 0;
        }

        timings.Upload = Lap();
        var submitted = _renderer.TrySubmit(in stream);
        timings.Submit = Lap();
        LastCpuTimings = timings;
        return submitted;
    }

    /// <summary>Counts the lights past the budget, and logs them when a frame first leaves any out.</summary>
    private void ReportDroppedLights(int dropped)
    {
        if (dropped > 0 && LastDroppedLights == 0)
            LogLightsDropped(_log, _ctx.Lights.Count + dropped, _ctx.LightBudget, dropped, FrameUniformsGpu.MaxSceneLights);
        LastDroppedLights = dropped;
    }

    /// <summary>Counts the decals and fog volumes their features left out while packing the frame's, and logs each
    /// kind when a frame first leaves any out.</summary>
    private void ReportDroppedVolumes()
    {
        // The decals a full texture array left out are in the count too; DecalFeature reports those itself.
        var decals = _ctx.Decals.PastBudget;
        if (decals > 0 && _decalsPastBudget == 0)
            LogDecalsDropped(_log, _ctx.Decals.Count + decals, _ctx.DecalBudget, decals, PbrDecals.MaxDecals);
        _decalsPastBudget = decals;
        LastDroppedDecals = _ctx.Decals.Dropped;
        var fogVolumes = _ctx.FogVolumes.Dropped;
        if (fogVolumes > 0 && LastDroppedFogVolumes == 0)
            LogFogVolumesDropped(_log, _ctx.FogVolumes.Count + fogVolumes, _ctx.FogVolumeBudget, fogVolumes, PbrFogVolume.MaxPerScene);
        LastDroppedFogVolumes = fogVolumes;
    }

    /// <summary>Milliseconds since the previous lap; 0 in a build without profiling.</summary>
#if PARADISE_PROFILING
    private double Lap()
    {
        if (!CpuTimingEnabled) return 0;
        var ms = _clock.Elapsed.TotalMilliseconds;
        _clock.Restart();
        return ms;
    }
#else
    private static double Lap() => 0;
#endif

    internal int PipelineVariantCountForTest => _programs.PipelineCount;
    internal int PooledGeometryPagesForTest => _pool?.PageCount ?? 0;
    // Culling is invisible in the submitted stream — a pass that was declared and dropped and
    // a pass that was never declared look identical. The baseline asserts on this so that
    // "the frame is unchanged" cannot be satisfied by culling quietly doing nothing.
    internal int CulledPassCountForTest => _graph.CulledPassCount;
    internal int SkinnedPipelineVariantCountForTest => _programs.SkinnedPipelineCount;
    internal int CustomProgramCountForTest => _programs.CustomProgramCount;
    internal int SurfacePipelineCountForTest(SurfacePass pass) => _programs.SurfacePipelineCount(pass);
    internal int RecordPipelineCountForTest => _programs.RecordPipelineCount;
    internal int PackedDrawCapacityForTest => _ctx.Frame.Draws.Length;
    internal int JointCapacityForTest => _ctx.JointCapacity;
    internal bool FramePackingEnabledForTest => _ctx.Frame.Packed;
    internal PbrFrameData FrameForTest => _ctx.Frame;
    internal TraceScene TraceForTest => _ctx.Trace;

    public void Dispose()
    {
        if (_disposed) return;
        if (_rendering) throw new InvalidOperationException("Dispose the renderer between frames.");
        _disposed = true;
        var cleanup = new ResourceCleanup();
        cleanup.Dispose(Materials);
        cleanup.Dispose(Pipeline);
        cleanup.Dispose(_programs);
        foreach (var ownership in _geometry)
        {
            ownership.Released = true;
            if (ownership.Pooled is not null) continue;
            cleanup.Release(ownership.Vertices, _renderer.DestroyBuffer);
            cleanup.Release(ownership.Indices, _renderer.DestroyBuffer);
        }
        _geometry.Clear();
        if (_pool is not null) cleanup.Dispose(_pool);
        cleanup.Dispose(_ctx);
        cleanup.ThrowIfFailed();
    }

    [LoggerMessage(EventId = 92, Level = LogLevel.Warning,
        Message = "Material '{Material}' draws without what only the {Variant} variant of its program binds or shades: {Reason}. Reported once a program.")]
    private static partial void LogVariantUnavailable(ILogger logger, string material, PbrMaterialVariant variant, string reason);

    [LoggerMessage(EventId = 93, Level = LogLevel.Warning,
        Message = "Material '{Material}' is triplanar and has a height map: it draws without parallax, which has no texture coordinate to shift there.")]
    private static partial void LogParallaxIgnored(ILogger logger, string material);

    [LoggerMessage(
        EventId = 90,
        Level = LogLevel.Error,
        Message = "Joint palette overflow: {Offset}+{Count} exceeds MaxSkinnedJoints ({Max}). Skinned meshes past this point render in bind pose.")]
    private static partial void LogJointPaletteOverflow(ILogger logger, int offset, int count, int max);

    [LoggerMessage(
        EventId = 97,
        Level = LogLevel.Warning,
        Message = "The scene holds {Lights} lights and the light budget is {Budget}: the last {Dropped} light nothing. Raise PbrRenderer.LightBudget (at most {Max}), or put the lights that matter first.")]
    private static partial void LogLightsDropped(ILogger logger, int lights, int budget, int dropped, int max);

    [LoggerMessage(
        EventId = 98,
        Level = LogLevel.Warning,
        Message = "The scene holds {Decals} valid, enabled decals and the decal budget is {Budget}: {Dropped} of them draw nothing. Raise PbrRenderer.DecalBudget (at most {Max}), or put the decals that matter first.")]
    private static partial void LogDecalsDropped(ILogger logger, int decals, int budget, int dropped, int max);

    [LoggerMessage(
        EventId = 100,
        Level = LogLevel.Warning,
        Message = "The scene holds {Volumes} fog volumes and the fog volume budget is {Budget}: the last {Dropped} hold no fog. Raise PbrRenderer.FogVolumeBudget (at most {Max}), or put the volumes that matter first.")]
    private static partial void LogFogVolumesDropped(ILogger logger, int volumes, int budget, int dropped, int max);
}
