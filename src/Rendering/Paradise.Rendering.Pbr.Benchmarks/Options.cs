using System.Globalization;

namespace Paradise.Rendering.Pbr.Benchmarks;

/// <summary>Scene features the stress scene can turn on, each the way a shipped game would: <c>--with</c> names them.</summary>
[Flags]
internal enum SceneFeatures
{
    None = 0,
    Ssao = 1 << 0,
    SoftShadows = 1 << 1,
    ContactShadows = 1 << 2,
    Taa = 1 << 3,
    Bloom = 1 << 4,
    Gi = 1 << 5,
    Ssr = 1 << 6,
    RayTracedAo = 1 << 7,
    Fog = 1 << 8,
    Regroup = 1 << 9,

    /// <summary><c>PbrMotionVectors</c> without a temporal consumer, so the motion pass can be measured alone.</summary>
    MotionVectors = 1 << 10,

    /// <summary>Every opaque and transparent material has a texture in each extension and feature slot and draws through the
    /// extended program (#578).</summary>
    ExtendedMaterials = 1 << 11,

    /// <summary>Every material has a specular strength and an IOR of its own and draws through the layered program (#579).</summary>
    LayeredMaterials = 1 << 12,

    /// <summary>Every material has a clear coat and draws through the layered program (#579).</summary>
    CoatedMaterials = 1 << 13,

    /// <summary>Every material has a sheen and draws through the layered program (#579).</summary>
    SheenMaterials = 1 << 14,

    /// <summary>Every material is anisotropic and draws through the layered program (#579).</summary>
    AnisotropicMaterials = 1 << 15,

    /// <summary>Every material has a thin film and draws through the layered program (#579).</summary>
    IridescentMaterials = 1 << 16,

    /// <summary>Every material has a detail color and a detail normal map and draws through the extended program (#590).</summary>
    DetailMaterials = 1 << 17,

    /// <summary>Every material is mapped along the world's axes and draws through the extended program (#590).</summary>
    TriplanarMaterials = 1 << 18,

    /// <summary>Every material has a height map, searched in 16 steps, and draws through the extended program (#590).</summary>
    ParallaxMaterials = 1 << 19,

    /// <summary>Every material has a clear coat whose strength and roughness a texture scales, and draws through an extended
    /// program (#609).</summary>
    CoatTextureMaterials = 1 << 20,

    /// <summary>The materials are by turns stock, with detail maps, with a textured clear coat, and with a sheen and every extended
    /// texture: four programs, which the CPU path binds in the order the instances come (#609).</summary>
    MixedMaterials = 1 << 21,

    /// <summary>The CPU path's opaque draws in the order the scene lists its instances, not ordered by pipeline as they are by
    /// default: <c>PbrInstancing.OrderByProgram</c> off (#613).</summary>
    SubmissionOrder = 1 << 22,

    /// <summary>The field's instances come kind of material by kind, where <see cref="MixedMaterials"/> has four: a scene
    /// that is already in the order <c>PbrInstancing.OrderByProgram</c> would give it (#613).</summary>
    SortedInstances = 1 << 23,

    /// <summary>Every material lets half of its diffuse light through (<c>KHR_materials_diffuse_transmission</c>) and draws
    /// through a translucent program: the narrow one, or with one of the lobes' options the one with every lobe; with
    /// <see cref="ExtendedMaterials"/> or a feature's option, the extended ones (#605).</summary>
    TranslucentMaterials = 1 << 24,

    /// <summary>Everything a game ships with; <see cref="Regroup"/> and <see cref="SubmissionOrder"/> are draw-order choices,
    /// not features, and stay out, as do <see cref="ExtendedMaterials"/>, <see cref="LayeredMaterials"/> and the ones after
    /// it, which change the scene's materials or their order.</summary>
    All = Ssao | SoftShadows | ContactShadows | Taa | Bloom | Gi | Ssr | RayTracedAo | Fog | MotionVectors,
}

/// <summary>How frames are measured: <c>--mode</c>.</summary>
internal enum FrameMode
{
    /// <summary>Each frame between two drains of the GPU: wall time no game sees, with per-pass attribution.</summary>
    Isolated,

    /// <summary>Frames back to back with a bounded number in flight, as a game runs them.</summary>
    Continuous,
}

/// <summary>The command line. Options come in pairs, <c>--name value</c>.</summary>
internal sealed record Options(int[] InstanceCounts, int Meshes, uint Width, uint Height, int Frames, int Warmup, int Moving, string? Only = null)
{
    private static readonly (string Name, SceneFeatures Feature)[] s_featureNames =
    [
        ("ssao", SceneFeatures.Ssao),
        ("soft-shadows", SceneFeatures.SoftShadows),
        ("contact-shadows", SceneFeatures.ContactShadows),
        ("taa", SceneFeatures.Taa),
        ("bloom", SceneFeatures.Bloom),
        ("gi", SceneFeatures.Gi),
        ("ssr", SceneFeatures.Ssr),
        ("rtao", SceneFeatures.RayTracedAo),
        ("fog", SceneFeatures.Fog),
        ("regroup", SceneFeatures.Regroup),
        ("motion-vectors", SceneFeatures.MotionVectors),
        ("extended-materials", SceneFeatures.ExtendedMaterials),
        ("layered-materials", SceneFeatures.LayeredMaterials),
        ("coated-materials", SceneFeatures.CoatedMaterials),
        ("sheen-materials", SceneFeatures.SheenMaterials),
        ("anisotropic-materials", SceneFeatures.AnisotropicMaterials),
        ("iridescent-materials", SceneFeatures.IridescentMaterials),
        ("detail-materials", SceneFeatures.DetailMaterials),
        ("triplanar-materials", SceneFeatures.TriplanarMaterials),
        ("parallax-materials", SceneFeatures.ParallaxMaterials),
        ("coat-texture-materials", SceneFeatures.CoatTextureMaterials),
        ("mixed-materials", SceneFeatures.MixedMaterials),
        ("submission-order", SceneFeatures.SubmissionOrder),
        ("sorted-instances", SceneFeatures.SortedInstances),
        ("translucent-materials", SceneFeatures.TranslucentMaterials),
        ("all", SceneFeatures.All),
    ];

    public string[] Backends { get; init; } = [global::Backends.Dawn];

    /// <summary>Engine switches, as <c>FeatureOverrides.Parse</c> reads them.</summary>
    public string? Features { get; init; }

    public SceneFeatures With { get; init; }

    public bool DepthPriming { get; init; } = true;

    /// <summary>Point lights whose range reaches the visible field.</summary>
    public int PointLights { get; init; }

    /// <summary>Point lights behind the camera, whose range reaches no visible pixel.</summary>
    public int OffScreenLights { get; init; }

    /// <summary>How many of <see cref="PointLights"/> cast shadows.</summary>
    public int ShadowedLights { get; init; }

    /// <summary>Spot lights pointing down onto the visible field.</summary>
    public int SpotLights { get; init; }

    /// <summary>How many of <see cref="SpotLights"/> cast shadows.</summary>
    public int ShadowedSpotLights { get; init; }

    /// <summary><c>--dark-lights</c>: the percentage of the point and spot lights whose intensity is zero, spread evenly through
    /// the scene's list, as a level's lights that are switched off are.</summary>
    public int DarkLights { get; init; }

    /// <summary><c>--dof</c>: depth of field with this <c>PbrDepthOfField.MaxRadiusPixels</c>, focused 60 m ahead through a lens
    /// so fast that nearly all of the field is blurred by the whole of it; null for none.</summary>
    public float? DofRadius { get; init; }

    /// <summary><c>--dof-lens normal</c>: a 50 mm lens at f/2.8, which leaves nearly all of the field in focus, instead of the fast
    /// one of <see cref="DofRadius"/>.</summary>
    public bool DofNormalLens { get; init; }

    /// <summary><c>--highlights</c>: bright emissive spheres 5 to 20 cm across over the visible field, a few pixels each or less,
    /// which a blur of too few samples breaks into dots.</summary>
    public int Highlights { get; init; }

    /// <summary>How far the light grids are grown about their centres, 1 for the fields the scenarios light.
    /// <see cref="LightGrid"/> grows them to hold more lights at the same spacing.</summary>
    public float LightField { get; init; } = 1f;

    /// <summary>Decals 2.5 m across projected down onto the visible field, on the point lights' grid.</summary>
    public int Decals { get; init; }

    /// <summary>Local fog volumes 5 m across standing on the visible field, on the point lights' grid; they turn the fog on.</summary>
    public int FogVolumes { get; init; }

    /// <summary><c>--fog-integration march</c>: <see cref="PbrFogIntegration.RayMarch"/> instead of the froxel grid.</summary>
    public bool FogMarch { get; init; }

    /// <summary>Skinned characters in the near field, each posed every frame through a palette of its own.</summary>
    public int Skinned { get; init; }

    /// <summary>The percentage of <see cref="Skinned"/> placed out of the camera's view, half behind it and half beside the field.</summary>
    public int SkinnedOffView { get; init; }

    /// <summary>Alpha-blended instances in the near field.</summary>
    public int Transparent { get; init; }

    /// <summary>Small objects, 5 to 20 cm across, scattered over the whole field.</summary>
    public int Debris { get; init; }

    /// <summary><c>--levels</c>: levels of detail each of the field's meshes has, level 0 included, 1 to
    /// <see cref="StressScene.MaxLevels"/>.</summary>
    public int Levels { get; init; } = StressScene.DefaultLevels;

    /// <summary><c>--lod-error</c>: the field's levels carry their geometric errors and are chosen by them, against this many
    /// pixels (<c>PbrLod.MaxErrorPixels</c>, #646); null for their authored screen sizes. 0 draws level 0 everywhere.</summary>
    public float? LodError { get; init; }

    /// <summary><c>--min-pixels</c>: <c>PbrVisibility.MinScreenPixels</c> (#646).</summary>
    public float MinPixels { get; init; }

    /// <summary><c>--render-scale</c>: <c>PbrUpscaling.Scale</c>, a number or native, quality, balanced or performance (#654).</summary>
    public float RenderScale { get; init; } = PbrUpscaling.Native;

    /// <summary><c>--upscaling temporal</c> or <c>stretch</c>: <c>PbrUpscaling.Filter</c>, which a render scale below native uses (#654).</summary>
    public PbrUpscalingFilter Upscaling { get; init; } = PbrUpscalingFilter.Temporal;

    /// <summary><c>--sun-elevation</c>: the sun's height over the horizon in degrees, at which small casters throw long shadows
    /// when it is low; null for the scene's own, 63.</summary>
    public float? SunElevation { get; init; }

    /// <summary><c>--min-texels</c>: <c>PbrVisibility.MinShadowTexels</c> (#646).</summary>
    public float MinTexels { get; init; }

    /// <summary>Materials the field's meshes take in turn: with as many as <c>--meshes</c>, every mesh has its own (#604).</summary>
    public int Materials { get; init; } = StressScene.DefaultMaterials;

    /// <summary><c>--material-records auto</c>, <c>on</c> or <c>off</c>: whether the GPU-driven path reads materials from
    /// their records or binds a group for each (<c>PbrVisibility.MaterialRecords</c>, #604).</summary>
    public PbrMaterialRecords MaterialRecords { get; init; } = PbrMaterialRecords.Automatic;

    /// <summary><c>--material-record-threshold</c>: the materials from which <c>auto</c> reads records
    /// (<c>PbrVisibility.MaterialRecordThreshold</c>).</summary>
    public int MaterialRecordThreshold { get; init; } = PbrVisibility.DefaultMaterialRecordThreshold;

    /// <summary><c>PbrGi.ProbesPerFrame</c> with <c>--with gi</c>; 0, the renderer's default, traces the whole volume each frame.</summary>
    public int GiProbesPerFrame { get; init; }

    /// <summary>Prints each pass's median GPU time and each CPU phase's median.</summary>
    public bool Passes { get; init; }

    /// <summary>Draws every shadow view every frame, as before local views kept their tiles (#523).</summary>
    public bool ShadowRedraw { get; init; }

    /// <summary><c>ShadowFeature.ShareAtlas</c>.</summary>
    public bool ShareShadowAtlas { get; init; }

    /// <summary><c>ShadowFeature.ViewBudget</c>: the most shadow views a frame plans (#583).</summary>
    public int ShadowViews { get; init; } = ShadowFeature.DefaultViewBudget;

    /// <summary><c>ShadowFeature.AtlasSize</c>.</summary>
    public uint ShadowAtlas { get; init; } = 4096;

    /// <summary>A pass name, or a CPU phase as <c>cpu.Compile</c>, whose time is printed for every measured frame.</summary>
    public string? Series { get; init; }

    /// <summary>Measures each configuration this many times, each with a renderer of its own.</summary>
    public int Repeat { get; init; } = 1;

    /// <summary>Prints <see cref="PbrRenderer.LastPathReport"/> of each row's last frame under the row.</summary>
    public bool Report { get; init; }

    /// <summary>Saves each configuration's last frame here.</summary>
    public string? OutDirectory { get; init; }

    /// <summary>Where the backends keep compiled pipelines between runs: null for their own default, <c>off</c> for nowhere, or a directory.</summary>
    public string? PipelineCache { get; init; }

    /// <summary><c>--pipeline-creation sync</c>: Dawn builds each pipeline in the call that creates it, as before #566,
    /// rather than when a stream first binds it, in parallel (<c>WebGpuRendererOptions.ParallelPipelineCreation</c>).</summary>
    public bool ParallelPipelines { get; init; } = true;

    /// <summary><c>--skip-shader-optimizations true</c>: Dawn's D3D12 backend compiles shaders without optimizing them
    /// (<c>WebGpuRendererOptions.SkipShaderOptimizations</c>).</summary>
    public bool SkipShaderOptimizations { get; init; }

    /// <summary><c>--dxc true</c> or <c>false</c>: the compiler Dawn's D3D12 backend uses, DXC or FXC
    /// (<c>WebGpuRendererOptions.UseDxc</c>); left out, the Dawn library's own choice.</summary>
    public bool? UseDxc { get; init; }

    /// <summary><c>--trace-geometry load</c>: the scene's trace hierarchies are built at load
    /// (<see cref="PbrRenderer.BuildTraceGeometry"/>), so the first frame that traces sees the whole scene; by default
    /// (<c>frames</c>) they build on workers from that frame and join over the frames after it (#540, #548).</summary>
    public bool TraceGeometryAtLoad { get; init; }

    /// <summary><c>--software-adapter true</c>: measures a backend that runs on a software adapter (WARP, lavapipe)
    /// instead of stopping with its name (#595).</summary>
    public bool SoftwareAdapter { get; init; }

    /// <summary>Isolated frames, each between two drains of the GPU, or continuous ones, back to back (#526).</summary>
    public FrameMode Mode { get; init; }

    /// <summary>In continuous mode, frames the renderer may have submitted and unfinished.</summary>
    public int InFlight { get; init; } = 2;

    /// <summary>In continuous mode, whether each row is followed by a control run without pass timing or CPU phases.</summary>
    public bool Control { get; init; } = true;

    /// <summary>In continuous mode, an interval longer than this many medians is a stall.</summary>
    public double StallFactor { get; init; } = 2.0;

    public static IReadOnlyList<string> FeatureNames => [.. s_featureNames.Select(f => f.Name)];

    public string Describe()
    {
        var parts = new List<string>();
        foreach (var (name, feature) in s_featureNames)
        {
            if (feature != SceneFeatures.All && (With & feature) == feature) parts.Add(name);
        }
        if (!DepthPriming) parts.Add("no depth priming");
        if (PointLights > 0) parts.Add($"{PointLights} point lights in view{(ShadowedLights > 0 ? $" ({ShadowedLights} shadowed)" : "")}");
        if (OffScreenLights > 0) parts.Add($"{OffScreenLights} point lights off screen");
        if (SpotLights > 0) parts.Add($"{SpotLights} spot lights in view{(ShadowedSpotLights > 0 ? $" ({ShadowedSpotLights} shadowed)" : "")}");
        if (DarkLights > 0) parts.Add($"{DarkLights}% of the point and spot lights dark");
        if (DofRadius is { } radius) parts.Add(FormattableString.Invariant($"depth of field up to {radius} px{(DofNormalLens ? " through a normal lens" : "")}"));
        if (Highlights > 0) parts.Add($"{Highlights} small highlights");
        if (LightField != 1f) parts.Add(FormattableString.Invariant($"light grids grown {LightField}x"));
        if (Decals > 0) parts.Add($"{Decals} decals in view");
        if (FogVolumes > 0) parts.Add($"{FogVolumes} fog volumes in view");
        if (FogMarch) parts.Add("fog marched a pixel");
        if (Skinned > 0) parts.Add($"{Skinned} skinned characters of {StressScene.CharacterJoints} joints"
            + (SkinnedOffView > 0 ? $" ({SkinnedOffView}% out of view)" : ""));
        if (Transparent > 0) parts.Add($"{Transparent} transparent instances");
        if (Debris > 0) parts.Add($"{Debris} small objects");
        if (Materials != StressScene.DefaultMaterials) parts.Add($"{Materials} material{(Materials == 1 ? "" : "s")} over the field's meshes");
        if (MaterialRecords != PbrMaterialRecords.Automatic) parts.Add($"material records {(MaterialRecords == PbrMaterialRecords.On ? "on" : "off")}");
        if (MaterialRecordThreshold != PbrVisibility.DefaultMaterialRecordThreshold) parts.Add($"records from {MaterialRecordThreshold} materials");
        if ((With & SceneFeatures.Gi) != 0) parts.Add(GiProbesPerFrame > 0 ? $"{GiProbesPerFrame} probes a frame" : "whole probe volume each frame");
        if (Features is not null) parts.Add($"switches {Features}");
        if (ShadowRedraw) parts.Add("every shadow view redrawn");
        if (ShareShadowAtlas) parts.Add("shadow atlas shared");
        if (ShadowViews != ShadowFeature.DefaultViewBudget) parts.Add($"up to {ShadowViews} shadow views");
        if (ShadowAtlas != 4096) parts.Add($"shadow atlas of {ShadowAtlas}");
        if (Levels != StressScene.DefaultLevels) parts.Add($"{Levels} levels a mesh");
        if (LodError is { } pixels) parts.Add(FormattableString.Invariant($"levels by error, at most {pixels} px"));
        if (SunElevation is { } degrees) parts.Add(FormattableString.Invariant($"sun {degrees} degrees high"));
        if (RenderScale != PbrUpscaling.Native)
        {
            var size = PbrUpscaling.RenderSize(new Paradise.Rendering.Graph.FrameSize(Width, Height), RenderScale);
            parts.Add(FormattableString.Invariant($"drawn at {size.Width}x{size.Height} ({RenderScale}x) and {(Upscaling == PbrUpscalingFilter.Temporal ? "upscaled from several frames" : "stretched")}"));
        }
        if (MinPixels > 0) parts.Add(FormattableString.Invariant($"instances under {MinPixels} px left out"));
        if (MinTexels > 0) parts.Add(FormattableString.Invariant($"casters under {MinTexels} texels left out"));
        if (TraceGeometryAtLoad) parts.Add("trace geometry built at load");
        return parts.Count == 0 ? "one shadowed sun, nothing else" : "one shadowed sun, " + string.Join(", ", parts);
    }

    public static Options Parse(string[] args)
    {
        if (args.Length % 2 != 0)
            throw new ArgumentException($"Option '{args[^1]}' has no value.");
        var options = new Options([12_500, 25_000, 50_000], 200, 1280, 720, 60, 10, 0);
        for (var i = 0; i < args.Length; i += 2)
        {
            var value = args[i + 1];
            options = args[i] switch
            {
                "--instances" => options with { InstanceCounts = [.. value.Split(',').Select(v => int.Parse(v, CultureInfo.InvariantCulture))] },
                "--meshes" => options with { Meshes = int.Parse(value, CultureInfo.InvariantCulture) },
                "--frames" => options with { Frames = int.Parse(value, CultureInfo.InvariantCulture) },
                "--warmup" => options with { Warmup = int.Parse(value, CultureInfo.InvariantCulture) },
                "--moving" => options with { Moving = int.Parse(value, CultureInfo.InvariantCulture) },
                "--only" => options with { Only = value },
                "--backend" => options with { Backends = ParseBackends(value) },
                "--size" => options with
                {
                    Width = uint.Parse(value.Split('x')[0], CultureInfo.InvariantCulture),
                    Height = uint.Parse(value.Split('x')[1], CultureInfo.InvariantCulture),
                },
                "--features" => options with { Features = value },
                "--with" => options with { With = options.With | ParseFeatures(value) },
                "--depth-priming" => options with { DepthPriming = bool.Parse(value) },
                "--point-lights" => options with { PointLights = int.Parse(value, CultureInfo.InvariantCulture) },
                "--off-screen-lights" => options with { OffScreenLights = int.Parse(value, CultureInfo.InvariantCulture) },
                "--shadowed-lights" => options with { ShadowedLights = int.Parse(value, CultureInfo.InvariantCulture) },
                "--spot-lights" => options with { SpotLights = int.Parse(value, CultureInfo.InvariantCulture) },
                "--shadowed-spot-lights" => options with { ShadowedSpotLights = int.Parse(value, CultureInfo.InvariantCulture) },
                "--dark-lights" => options with { DarkLights = int.Parse(value, CultureInfo.InvariantCulture) },
                "--dof" => options with { DofRadius = float.Parse(value, CultureInfo.InvariantCulture) },
                "--dof-lens" => options with
                {
                    DofNormalLens = value.ToLowerInvariant() switch
                    {
                        "normal" => true,
                        "fast" => false,
                        _ => throw new ArgumentException($"--dof-lens is fast or normal, not '{value}'."),
                    },
                },
                "--highlights" => options with { Highlights = int.Parse(value, CultureInfo.InvariantCulture) },
                "--light-field" => options with { LightField = float.Parse(value, CultureInfo.InvariantCulture) },
                "--decals" => options with { Decals = int.Parse(value, CultureInfo.InvariantCulture) },
                "--fog-volumes" => options with { FogVolumes = int.Parse(value, CultureInfo.InvariantCulture) },
                "--fog-integration" => options with
                {
                    FogMarch = value.ToLowerInvariant() switch
                    {
                        "march" => true,
                        "froxels" => false,
                        _ => throw new ArgumentException($"--fog-integration is froxels or march, not '{value}'."),
                    },
                },
                "--skinned" => options with { Skinned = int.Parse(value, CultureInfo.InvariantCulture) },
                "--skinned-off-view" => options with { SkinnedOffView = int.Parse(value, CultureInfo.InvariantCulture) },
                "--transparent" => options with { Transparent = int.Parse(value, CultureInfo.InvariantCulture) },
                "--debris" => options with { Debris = int.Parse(value, CultureInfo.InvariantCulture) },
                "--levels" => options with { Levels = int.Parse(value, CultureInfo.InvariantCulture) },
                "--lod-error" => options with { LodError = float.Parse(value, CultureInfo.InvariantCulture) },
                "--sun-elevation" => options with { SunElevation = float.Parse(value, CultureInfo.InvariantCulture) },
                "--render-scale" => options with { RenderScale = ParseScale(value) },
                "--upscaling" => options with
                {
                    Upscaling = value.ToLowerInvariant() switch
                    {
                        "temporal" => PbrUpscalingFilter.Temporal,
                        "stretch" => PbrUpscalingFilter.PlainStretch,
                        _ => throw new ArgumentException($"--upscaling is temporal or stretch, not '{value}'."),
                    },
                },
                "--min-pixels" => options with { MinPixels = float.Parse(value, CultureInfo.InvariantCulture) },
                "--min-texels" => options with { MinTexels = float.Parse(value, CultureInfo.InvariantCulture) },
                "--materials" => options with { Materials = int.Parse(value, CultureInfo.InvariantCulture) },
                "--material-records" => options with
                {
                    MaterialRecords = value.ToLowerInvariant() switch
                    {
                        "auto" => PbrMaterialRecords.Automatic,
                        "on" or "true" => PbrMaterialRecords.On,
                        "off" or "false" => PbrMaterialRecords.Off,
                        _ => throw new ArgumentException($"--material-records is auto, on or off, not '{value}'."),
                    },
                },
                "--material-record-threshold" => options with { MaterialRecordThreshold = int.Parse(value, CultureInfo.InvariantCulture) },
                "--gi-probes-per-frame" => options with { GiProbesPerFrame = int.Parse(value, CultureInfo.InvariantCulture) },
                "--passes" => options with { Passes = bool.Parse(value) },
                "--series" => options with { Series = value },
                "--share-shadow-atlas" => options with { ShareShadowAtlas = bool.Parse(value) },
                "--shadow-views" => options with { ShadowViews = int.Parse(value, CultureInfo.InvariantCulture) },
                "--shadow-atlas" => options with { ShadowAtlas = uint.Parse(value, CultureInfo.InvariantCulture) },
                "--shadow-redraw" => options with { ShadowRedraw = bool.Parse(value) },
                "--repeat" => options with { Repeat = Math.Max(1, int.Parse(value, CultureInfo.InvariantCulture)) },
                "--out" => options with { OutDirectory = value },
                "--report" => options with { Report = bool.Parse(value) },
                "--pipeline-cache" => options with { PipelineCache = value },
                "--pipeline-creation" => options with
                {
                    ParallelPipelines = value.ToLowerInvariant() switch
                    {
                        "parallel" => true,
                        "sync" => false,
                        _ => throw new ArgumentException($"--pipeline-creation is parallel or sync, not '{value}'."),
                    },
                },
                "--skip-shader-optimizations" => options with { SkipShaderOptimizations = bool.Parse(value) },
                "--dxc" => options with { UseDxc = bool.Parse(value) },
                Paradise.Rendering.Benchmarking.BenchmarkAdapter.Option => options with { SoftwareAdapter = bool.Parse(value) },
                "--trace-geometry" => options with
                {
                    TraceGeometryAtLoad = value.ToLowerInvariant() switch
                    {
                        "load" => true,
                        "frames" => false,
                        _ => throw new ArgumentException($"--trace-geometry is load or frames, not '{value}'."),
                    },
                },
                "--mode" => options with { Mode = Enum.Parse<FrameMode>(value, ignoreCase: true) },
                "--in-flight" => options with { InFlight = Math.Clamp(int.Parse(value, CultureInfo.InvariantCulture), 1, 4) },
                "--control" => options with { Control = bool.Parse(value) },
                "--stall-factor" => options with { StallFactor = double.Parse(value, CultureInfo.InvariantCulture) },
                _ => throw new ArgumentException($"Unknown option '{args[i]}'."),
            };
        }
        // Tail percentiles need more frames than a median, and the first frames' JIT would read as stalls.
        if (options.Mode == FrameMode.Continuous)
        {
            var (frames, warmup) = Paradise.Rendering.Benchmarking.ContinuousDefaults.Apply(args, options.Frames, options.Warmup);
            options = options with { Frames = frames, Warmup = warmup };
        }
        if (options.StallFactor <= 1)
            throw new ArgumentException("--stall-factor is a multiple of the median interval, above 1.");
        if (options.Series is { } series && series.StartsWith("cpu.", StringComparison.OrdinalIgnoreCase)
            && !CpuPhases.Names.Any(name => name.Equals(series[4..], StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException($"Unknown CPU phase '{series[4..]}' in --series; use cpu. and one of {string.Join(", ", CpuPhases.Names)}.");
        if (options.ShadowedLights > options.PointLights)
            throw new ArgumentException("--shadowed-lights counts among --point-lights, so it cannot exceed them.");
        if (options.Levels is < 1 or > StressScene.MaxLevels)
            throw new ArgumentException($"--levels is 1 to {StressScene.MaxLevels}.");
        if (options.Materials < 1)
            throw new ArgumentException("--materials is how many materials the field's meshes take in turn, at least 1.");
        if (options.SkinnedOffView is < 0 or > 100)
            throw new ArgumentException("--skinned-off-view is a percentage, 0 to 100.");
        if (options.DarkLights is < 0 or > 100)
            throw new ArgumentException("--dark-lights is a percentage, 0 to 100.");
        if (options.ShadowedSpotLights > options.SpotLights)
            throw new ArgumentException("--shadowed-spot-lights counts among --spot-lights, so it cannot exceed them.");
        if (!(options.LightField >= 1f))
            throw new ArgumentException("--light-field grows the light grids, so it is at least 1.");
        // The sun takes one of the scene's light slots.
        if (1 + options.PointLights + options.OffScreenLights + options.SpotLights > FrameUniformsGpu.MaxSceneLights)
            throw new ArgumentException($"At most {FrameUniformsGpu.MaxSceneLights - 1} point and spot lights fit beside the sun.");
        if (options.Decals > PbrDecals.MaxDecals)
            throw new ArgumentException($"A frame draws at most {PbrDecals.MaxDecals} decals.");
        if (options.FogVolumes > PbrFogVolume.MaxPerScene)
            throw new ArgumentException($"A frame's fog holds at most {PbrFogVolume.MaxPerScene} volumes.");
        return options;
    }

    private static float ParseScale(string value)
    {
        var scale = value.ToLowerInvariant() switch
        {
            "native" => PbrUpscaling.Native,
            "quality" => PbrUpscaling.Quality,
            "balanced" => PbrUpscaling.Balanced,
            "performance" => PbrUpscaling.Performance,
            _ => float.Parse(value, CultureInfo.InvariantCulture),
        };
        return scale is >= PbrUpscaling.Native and <= PbrUpscaling.MaxScale
            ? scale
            : throw new ArgumentException($"--render-scale is {PbrUpscaling.Native} to {PbrUpscaling.MaxScale}, or native, quality, balanced or performance.");
    }

    private static SceneFeatures ParseFeatures(string value)
    {
        var features = SceneFeatures.None;
        foreach (var name in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var found = Array.FindIndex(s_featureNames, f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (found < 0)
                throw new ArgumentException($"Unknown feature '{name}' in --with; use {string.Join(", ", FeatureNames)}.");
            features |= s_featureNames[found].Feature;
        }
        return features;
    }

    private static string[] ParseBackends(string value)
    {
        var backends = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var backend in backends)
        {
            if (Array.IndexOf(global::Backends.All, backend) < 0)
                throw new ArgumentException($"Unknown backend '{backend}'; use {string.Join(", ", global::Backends.All)}.");
        }
        return backends;
    }
}
