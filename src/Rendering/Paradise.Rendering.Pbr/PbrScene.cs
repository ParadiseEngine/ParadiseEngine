using System.Numerics;

namespace Paradise.Rendering.Pbr;

public enum PbrLightType : byte
{
    Directional = 0,
    Point = 1,
    Spot = 2,
}

/// <summary>One punctual light (up to <see cref="PbrRenderer.LightBudget"/> per frame).
/// Color is LINEAR. For directionals, <see cref="Direction"/> points FROM the surface TOWARD
/// the light (the shader's L convention).</summary>
/// <remarks>The renderer reads <see cref="PbrScene.Lights"/> every frame and retains no light, so a
/// host may update the lights it owns in place instead of allocating new ones each frame. A light whose
/// <see cref="Intensity"/> or <see cref="Color"/> is zero is left out of the frame: it costs nothing and takes no place in
/// the budget, so a host may leave lights that are switched off in the list.</remarks>
public sealed record PbrLight
{
    public PbrLightType Type { get; set; }
    public Vector3 Position { get; set; }
    public Vector3 Direction { get; set; } = Vector3.UnitY;
    public Vector3 Color { get; set; } = Vector3.One;
    public float Intensity { get; set; } = 1f;
    public float Range { get; set; }
    // Distance-falloff exponent for point/spot lights (Godot's LIGHT_PARAM_ATTENUATION / omni_/spot_
    // attenuation). The shader applies pow(distance, -exponent): Godot's default 1.0 is inverse-LINEAR,
    // not inverse-square. Unused by directionals (no range falloff).
    public float AttenuationExponent { get; set; } = 1f;
    public float SpotOuterDegrees { get; set; } = 45f;
    public float SpotInnerDegrees { get; set; }

    // Shadow intent. The atlas tile assignment + light-space matrices are computed by the renderer
    // each frame (it owns the atlas), so ToGpu leaves the shadow slots "off" (base tile -1) and the
    // renderer overrides SpotAngles.zw + ShadowAtlas for lights that actually get a tile.
    public bool CastsShadows { get; set; }
    public float ShadowStrength { get; set; } = 1f;
    public bool SoftShadows { get; set; }
    /// <summary>Local shadow tile resolution. Zero selects it from projected light extent.</summary>
    public uint ShadowResolution { get; set; }
    /// <summary>Atlas admission priority; larger values retain quality before smaller ones.</summary>
    public int ShadowPriority { get; set; }
    /// <summary>PCSS local emitter radius in metres.</summary>
    public float ShadowSourceRadius { get; set; } = 0.1f;
    /// <summary>PCSS directional emitter angular diameter in degrees (the sun is about 0.53°).</summary>
    public float ShadowAngularDiameter { get; set; } = 0.53f;
    // Godot LIGHT_PARAM_SPECULAR: scales the specular lobe (default 0.5 — Godot's own), and with it what a
    // dielectric's diffuse loses to that lobe under this light, up to all of it at 1 (#593).
    public float Specular { get; set; } = 0.5f;
    // Godot LIGHT_PARAM_SIZE: directional = angular diameter in DEGREES; point/spot = world
    // radius in meters. 0 = punctual (no highlight softening).
    public float Size { get; set; }
    /// <summary>How much of this light the probes bounce (Godot's <c>light_indirect_energy</c>):
    /// 1 carries it faithfully, 0 keeps it out of the indirect lighting entirely.</summary>
    public float IndirectEnergy { get; set; } = 1f;

    /// <summary>Whether the light can change any pixel it reaches: false where its color times its intensity is zero, which
    /// every use of it in the shaders multiplies by. Either may be negative, and a NaN is not zero.</summary>
    internal bool AddsLight => Color * Intensity != Vector3.Zero;

    public SceneLightGpu ToGpu() => new()
    {
        PositionAndType = new Vector4(Position, (float)Type),
        DirectionAndRange = new Vector4(Direction, Range),
        ColorAndIntensity = new Vector4(Color, Intensity),
        SpotAngles = new Vector4(SpotOuterDegrees, SpotInnerDegrees, -1f, 0f), // z=-1 → no shadow
        ShadowAtlas = new Vector4(AttenuationExponent, 0f, Specular, 0f), // x=decay, z=specular amount; renderer fills y/w for shadow tiles
        // Directional: precompute 1−cos(angular) like Godot's light_storage; point/spot pass the
        // raw radius (the shader derives the per-fragment angular term from distance).
        SizeParams = new Vector4(
            Type == PbrLightType.Directional ? 1f - MathF.Cos(Size * (MathF.PI / 180f)) : Size,
            0f, MathF.Max(IndirectEnergy, 0f), 0f),
    };
}

/// <summary>Hemisphere ambient (linear colors) + exposure; <see cref="Flat"/> uses the sky
/// color everywhere (the exported "flat ambient" mode).</summary>
/// <remarks>Read every frame and never retained, so a host may update the instance it owns in place.</remarks>
public sealed record PbrAmbient
{
    public Vector3 Sky { get; set; } = new(0.21f, 0.23f, 0.26f);
    public Vector3 Equator { get; set; } = new(0.11f, 0.12f, 0.13f);
    public Vector3 Ground { get; set; } = new(0.05f, 0.05f, 0.05f);
    public float Exposure { get; set; } = 1f;
    public bool Flat { get; set; }
    /// <summary>Optional L2 spherical-harmonic sky irradiance (E/π), 9 RGB coefficients in
    /// Ramamoorthi order with the band factors Â=(1, 2/3, 1/4) premultiplied — the per-normal
    /// ambient Godot's sky-SH produces. When set (and not <see cref="Flat"/>), the shader uses
    /// this instead of the 3-zone hemisphere blend.</summary>
    public Vector3[]? Sh { get; set; }
}

/// <summary>Tone-mapping operator applied to the linear HDR result before the sRGB OETF. Mirrors
/// Godot's <c>Environment</c> tone mapper so the exported scene renders with the same look. Values
/// match Godot's <c>ToneMapper</c> enum ordering.</summary>
public enum PbrTonemapMode : byte
{
    Linear = 0,
    Reinhard = 1,
    Filmic = 2,
    Aces = 3,
    Agx = 4,
}

/// <summary>Scene tone-mapping parameters (exported from Godot's Environment). <see cref="Exposure"/>
/// scales the linear color before the operator; <see cref="White"/> is the operator's white point.</summary>
/// <remarks>Read every frame and never retained, so a host may update the instance it owns in place.</remarks>
public sealed record PbrTonemap
{
    public PbrTonemapMode Mode { get; set; } = PbrTonemapMode.Filmic;
    public float Exposure { get; set; } = 1f;
    public float White { get; set; } = 1f;
}

/// <summary>Bloom (HDR glow) parameters for the post-process composite. When <see cref="Enabled"/>,
/// the renderer runs a threshold + progressive dual-filter blur on the linear HDR scene target and
/// adds it back scaled by <see cref="Intensity"/>. <see cref="Threshold"/>/<see cref="Knee"/> set
/// the soft-knee brightness onset (the maximum linear HDR color channel).</summary>
/// <remarks>Read every frame and never retained, so a host may update the instance it owns in place.</remarks>
public sealed record PbrBloom
{
    public bool Enabled { get; set; }
    public float Threshold { get; set; } = 1f;
    public float Knee { get; set; } = 0.5f;
    public float Intensity { get; set; } = 0.6f;
}

/// <summary>Ray-traced ambient occlusion: hemisphere rays from the depth + normal pre-pass into the
/// scene's bounding volume hierarchy. <see cref="MaxDistance"/> is how far an occluder counts, in
/// world units; <see cref="NormalBias"/> lifts the ray origin off its surface.</summary>
public sealed record PbrRayTracedAo
{
    public bool Enabled { get; set; }
    public int RaysPerPixel { get; set; } = 4;
    public float MaxDistance { get; set; } = 1f;
    public float NormalBias { get; set; } = 0.01f;

    /// <summary>Fraction of the render size (<see cref="PbrUpscaling"/>) the occlusion is traced at, (0, 1]. Half
    /// resolution traces a quarter of the rays and upsamples bilinearly, which ambient occlusion
    /// — a low-frequency term — tolerates well.</summary>
    public float ResolutionScale { get; set; } = 0.5f;
}

/// <summary>Screen-space reflection: each pixel's mirror ray marched through the depth + normal
/// pre-pass, colored from the previous frame's HDR scene. Sharp — a rough surface fades it out
/// toward <see cref="MaxRoughness"/> and keeps the probe or sky specular instead.</summary>
public sealed record PbrScreenSpaceReflection
{
    public bool Enabled { get; set; }

    /// <summary>Maximum screen-space marching steps, 1 to 256, with extra depth reads during hit refinement.</summary>
    public int MaxSteps { get; set; } = 64;

    /// <summary>How far a reflected ray travels, in world units, before it gives up.</summary>
    public float MaxDistance { get; set; } = 12f;

    /// <summary>How far behind a surface the ray may be and still count as hitting it, in world
    /// units; too thin misses thin geometry, too thick smears a surface over what is behind it.</summary>
    public float Thickness { get; set; } = 0.3f;

    /// <summary>Roughness at which the reflection has faded out completely.</summary>
    public float MaxRoughness { get; set; } = 0.5f;

    /// <summary>Scales the reflected color.</summary>
    public float Intensity { get; set; } = 1f;

    /// <summary>Fraction of the render size (<see cref="PbrUpscaling"/>) the reflection is traced at, (0, 1].</summary>
    public float ResolutionScale { get; set; } = 1f;
}

/// <summary>Controls an instance's participation in probe tracing and probe lighting.</summary>
public enum PbrGiMode : byte
{
    /// <summary>Traced: the instance occludes and bounces light, and receives it.</summary>
    Static = 0,

    /// <summary>Receives light from the probes but is not traced — a moving prop or a
    /// character, whose bounce would lag a frame behind it anyway.</summary>
    Dynamic = 1,

    /// <summary>Neither traced nor lit by the probes: shaded with the sky ambient alone.</summary>
    Disabled = 2,
}

/// <summary>Screen-space ambient-occlusion parameters (from Godot's Environment SSAO). When
/// <see cref="Enabled"/>, the renderer reconstructs positions from a depth/normal prepass and darkens ambient in
/// creases/contacts. <see cref="Radius"/> is in world units.</summary>
public sealed record PbrSsao
{
    public bool Enabled { get; set; }
    public float Radius { get; set; } = 1f;
    public float Intensity { get; set; } = 2f;
    public float Bias { get; set; } = 0.05f;
    public float Power { get; set; } = 1.5f;

    /// <summary>Pre-pass taps each shaded pixel reads, clamped to 4..32.</summary>
    /// <remarks>Each tap is a depth load and a position reconstruction in the main pass, paid per
    /// shaded pixel: 6 costs measurably less than the default 12 for a slightly noisier crease.</remarks>
    public int Samples { get; set; } = 12;
}

/// <summary>CPU milliseconds of one <see cref="PbrRenderer.RenderFrame"/>, by phase: extracting the
/// scene, building the trace hierarchy, feature setup (draw packing, uniform uploads, cluster binning, pass
/// declaration), graph compile (sorting, culling, recording), draw-ring upload, and submit.</summary>
public struct PbrCpuTimings
{
    public double Partition;
    public double TraceBuild;
    public double Setup;
    public double Compile;
    public double Upload;
    public double Submit;
    public readonly double Total => Partition + TraceBuild + Setup + Compile + Upload + Submit;
}

/// <summary>Camera state: matrices via <see cref="PbrMath"/>, plus the world position the
/// shader needs for view vectors.</summary>
public struct PbrCamera
{
    public Matrix4x4 View;
    public Matrix4x4 Projection;
    public Vector3 Position;
}

/// <summary>Explicitly produces motion even when no temporal effect requests it.</summary>
public sealed record PbrMotionVectors
{
    public bool Enabled { get; set; }
}

/// <summary>One uploaded draw batch: geometry handles plus the material it binds.</summary>
public sealed record PbrPrimitive(
    BufferHandle VertexBuffer,
    BufferHandle IndexBuffer,
    uint IndexCount,
    ulong VertexByteLength,
    ulong IndexByteLength,
    int MaterialId,
    // Object-space AABB (for fitting the directional shadow frustum). Default (zero) is treated as
    // "unknown" and contributes only the instance origin to the world bounds.
    Vector3 LocalMin = default,
    Vector3 LocalMax = default,
    // Uploaded with joints/weights interleaved after the tangent (20 floats/vertex instead of 12),
    // which selects the skinned pipeline and its matching vertex layout. The two must travel
    // together: the rigid layout over a skinned buffer reads tangents as positions.
    bool Skinned = false,
    // The primitive's mesh in the renderer's trace scene, or -1 when it has none (a dynamic
    // primitive keeps the hierarchy of the geometry it was uploaded with).
    int TraceMesh = -1,
    // Mutable vertex streams cannot be culled against their upload-time bounds.
    bool Dynamic = false)
{
    internal PbrGeometryOwnership? Ownership { get; init; }

    /// <summary>What bounds the posed vertices of a primitive <see cref="PbrRenderer.UploadSkinnedPrimitive(ReadOnlySpan{float}, ReadOnlySpan{uint}, int)"/>
    /// uploaded; null for any other, whose skinned draws are never culled.</summary>
    internal SkinBounds? SkinBounds { get; init; }

    /// <summary>Where the vertices start in <see cref="VertexBuffer"/>, which a pooled primitive shares with others.</summary>
    /// <remarks>Bind <see cref="VertexByteLength"/> bytes from here; zero unless the renderer pools geometry for multi-draw.</remarks>
    public ulong VertexByteOffset { get; init; }

    /// <summary>Where the indices start in <see cref="IndexBuffer"/>, which a pooled primitive shares with others.</summary>
    public ulong IndexByteOffset { get; init; }
}

internal sealed class PbrGeometryOwnership(
    object owner, BufferHandle vertices, BufferHandle indices, int traceMesh, PooledGeometry? pooled = null)
{
    public object Owner { get; } = owner;
    public BufferHandle Vertices { get; } = vertices;
    public BufferHandle Indices { get; } = indices;
    public int TraceMesh { get; } = traceMesh;

    /// <summary>The pool ranges the geometry occupies, or null for buffers of its own.</summary>
    public PooledGeometry? Pooled { get; } = pooled;
    public bool Released { get; set; }
}

/// <summary>An uploaded mesh (one or more primitives sharing an instance transform).</summary>
public sealed record PbrMesh(PbrPrimitive[] Primitives)
{
    /// <summary>Coarser levels of detail, finest first, that replace <see cref="Primitives"/> as an instance shrinks on screen.</summary>
    /// <remarks>Level 0 is <see cref="Primitives"/>, whose bounds measure the projected size for every
    /// level. The levels are chosen one of two ways, the same for all of a mesh's: by
    /// <see cref="PbrMeshLod.GeometricError"/>, which must not decrease from level to level, or by
    /// <see cref="PbrMeshLod.ScreenSize"/>, which must decrease. An instance keeps
    /// its identity across levels, so motion vectors and temporal history continue through a switch.
    /// Probe GI traces level 0 or the instance's <see cref="PbrInstance.GiMesh"/>; ray-traced AO traces
    /// the level the camera draws.</remarks>
    public PbrMeshLod[] Lods { get; init; } = [];

    /// <summary>The primitives of level <paramref name="level"/>, 0 being <see cref="Primitives"/>.</summary>
    public PbrPrimitive[] Level(int level) => level == 0 ? Primitives : Lods[level - 1].Primitives;
}

/// <summary>One coarser level of detail of a <see cref="PbrMesh"/>.</summary>
/// <param name="Primitives">Drawn instead of the mesh's primitives while this level is selected, each
/// with its own material. Empty draws nothing, which culls an instance beyond its last level.</param>
/// <param name="ScreenSize">The projected diameter of the mesh's bounds, as a fraction of the view's
/// height, below which this level takes over from the finer one. Not read where the level has a
/// <see cref="GeometricError"/>.</param>
public sealed record PbrMeshLod(PbrPrimitive[] Primitives, float ScreenSize)
{
    /// <summary>The largest distance of this level's surface from level 0's, in the mesh's own units; null for a level
    /// chosen by <see cref="ScreenSize"/>.</summary>
    /// <remarks>What a mesh simplifier reports, made absolute: before the instance's transform, measured against level 0
    /// and not the level before. With it an instance draws the coarsest level whose error projects to at most
    /// <see cref="PbrLod.MaxErrorPixels"/>, so the choice follows distance, scale, field of view and render height with no
    /// threshold to author. Finite, not negative, and not below the finer level's. A mesh gives every level an error or none.</remarks>
    public float? GeometricError { get; init; }

    /// <summary>A level chosen by its <see cref="GeometricError"/>.</summary>
    public static PbrMeshLod ByError(PbrPrimitive[] primitives, float geometricError) =>
        new(primitives, 0f) { GeometricError = geometricError };
}

/// <summary>One rendered instance of an uploaded mesh.</summary>
public sealed class PbrInstance
{
    public required PbrMesh Mesh { get; init; }
    /// <summary>Optional rigid proxy used by probe GI in place of <see cref="Mesh"/>.</summary>
    /// <remarks>The proxy uses this instance's model transform and its own primitive materials.
    /// Rasterization, direct shadows and ray-traced AO continue to use the rendered mesh.</remarks>
    public PbrMesh? GiMesh;
    public Matrix4x4 Model = Matrix4x4.Identity;
    public float Highlight;
    /// <summary>Whether projected scene decals may modify this instance’s PBR surface.</summary>
    public bool ReceivesDecals = true;
    /// <summary>Index of this instance's first joint matrix in the renderer's palette buffer, or
    /// −1 for an instance without a palette. Mesh instances can share geometry while selecting
    /// different poses through their palette offsets.
    /// Write the matrices with <c>PbrRenderer.SetJointPalette</c> before the frame.</summary>
    public int JointOffset = -1;
    /// <summary>How the instance takes part in global illumination; static by default, so a scene
    /// lights itself with nothing authored.</summary>
    public PbrGiMode GiMode = PbrGiMode.Static;
    /// <summary>Whether the instance only casts shadows: shadow maps draw it, camera passes never do.</summary>
    /// <remarks>Godot's <c>SHADOW_CASTING_SETTING_SHADOWS_ONLY</c>, for geometry such as a cutaway's
    /// hidden roof. Discarding its fragments in a custom material is not equivalent: the depth +
    /// normal pre-pass uses the stock shader, so screen-space reflections, SSAO and contact shadows
    /// would see it in front of the visible scene. Probe GI still follows <see cref="GiMode"/>.</remarks>
    public bool ShadowsOnly;
    /// <summary>Multiplies this instance's projected size before its level of detail is chosen; below one picks coarser levels sooner.</summary>
    public float LodBias = 1f;
    /// <summary>Whether views may leave the instance out for being small on them (<see cref="PbrVisibility.MinScreenPixels"/>,
    /// <see cref="PbrVisibility.MinShadowTexels"/>).</summary>
    /// <remarks>False for what must stay visible at any distance, such as a small bright marker or a distant light's housing.</remarks>
    public bool CullWhenSmall = true;
}

/// <summary>How instances choose among their mesh's <see cref="PbrMesh.Lods"/>.</summary>
/// <remarks>Selection runs by the projected size of level 0's bounds, or by the projected error of each level where the
/// mesh's levels carry one (<see cref="PbrMeshLod.GeometricError"/>), once for the camera and once for
/// shadow casters: on the CPU at frame extraction, or on the GPU in the cull pass for instances the
/// GPU-driven path draws (<see cref="PbrVisibility.GpuDriven"/>), with the same rules. Each instance
/// remembers its levels between frames so it changes level only after crossing a threshold by the
/// hysteresis band.</remarks>
public sealed class PbrLod
{
    /// <summary>The most pixels a level's <see cref="PbrMeshLod.GeometricError"/> may cover on screen for the level to be drawn.</summary>
    /// <remarks>The error is projected at the nearest depth of level 0's bounding sphere, on the finished frame's height whatever
    /// the scale the scene is drawn at (<see cref="PbrUpscaling"/>), and multiplied by the biases as a projected size is. An
    /// instance whose sphere reaches the camera draws level 0. Meshes without errors do not read it. A value that is not finite counts as 1.</remarks>
    public float MaxErrorPixels = 1f;

    /// <summary>Multiplies every instance's projected size; below one picks coarser levels sooner.</summary>
    public float Bias = 1f;

    /// <summary>Further multiplies the projected size for shadow casters, which can afford coarser levels than the camera.</summary>
    /// <remarks>Where the shadow level differs, the camera's level is drawn only by camera passes and
    /// the shadow level only by shadow maps.</remarks>
    public float ShadowBias = 0.5f;

    /// <summary>The fraction of a threshold by which the projected size, or error, must pass it before the level changes.</summary>
    public float Hysteresis = 0.1f;

    /// <summary>The level every instance draws, clamped to each mesh's coarsest; −1 selects by projected size.</summary>
    public int ForcedLevel = -1;
}

/// <summary>Automatic instancing of compatible draws, and the order opaque draws come in.</summary>
public sealed record PbrInstancing
{
    public bool Enabled { get; set; } = true;

    /// <summary>Packs frame draws eagerly and groups compatible opaque draws to instance nonconsecutive objects.</summary>
    /// <remarks>Disabled by default: ordinary frames stage the uniform ring directly. Opt-in because regrouping adds
    /// preparation work. The groups come ordered by pipeline as <see cref="OrderByProgram"/> has it, whether or not that
    /// is set, each pipeline's in the order they first appear. It can change the winner at equal depth. Custom programs
    /// without reorder permission and alpha-masked draws form boundaries; blended draws retain depth order.
    /// Requires instancing and the draw preparation feature to be enabled.</remarks>
    public bool PackAndRegroup { get; set; }

    /// <summary>Orders opaque draws by what binds a pipeline in the main pass: program and variant, culling and winding,
    /// and the vertex stream.</summary>
    /// <remarks>Enabled by default (#613). A stable sort that packs nothing: draws of one pipeline keep the order they came
    /// in, and pipelines the order they first appear in. It can change the winner at equal depth, where coplanar opaque
    /// surfaces drawn by different pipelines overlap: false keeps the order the scene lists its instances in, for content
    /// that relies on it. It stays inside boundaries: custom programs without reorder permission and alpha-masked draws;
    /// blended draws retain depth order. It applies whether or not <see cref="Enabled"/> is set, and requires the draw
    /// preparation feature.</remarks>
    public bool OrderByProgram { get; set; } = true;
}

/// <summary>The geometry participating in probe GI, independently of the rendered instance set.</summary>
public sealed class PbrGiGeometry
{
    /// <summary>Include static scene instances, using their GI proxies when supplied.</summary>
    public bool IncludeSceneInstances = true;

    /// <summary>Additional GI-only instances, such as streamed geometry or coarse distant occluders.</summary>
    /// <remarks>Only opaque or alpha-tested static instances participate. Entries are not drawn or
    /// used by direct shadows or ray-traced AO. Removing an entry removes it from tracing next frame;
    /// uploaded geometry remains live until ReleasePrimitive or renderer disposal.</remarks>
    public List<PbrInstance> Instances { get; } = [];
}

/// <summary>The mutable CPU state consumed by one frame.</summary>
/// <remarks>Lights, instances and every settings object are mutable: animate one by assigning its
/// properties (<c>scene.DepthOfField.FocusDistance = d</c>), which allocates nothing. Replacing it with
/// <c>with</c> works too, but allocates a copy each time.</remarks>
public sealed class PbrScene
{
    public PbrInstancing Instancing = new();
    public PbrFog Fog = new();
    public List<PbrFogVolume> FogVolumes { get; } = [];
    public PbrCamera Camera;
    public PbrAmbient Ambient = new();
    public PbrTonemap Tonemap = new();
    public PbrBloom Bloom = new();
    public PbrExposure Exposure = new();
    public PbrDepthOfField DepthOfField = new();
    public PbrMotionBlur MotionBlur = new();
    public PbrColorGrading ColorGrading = new();
    public PbrLensDistortion LensDistortion = new();
    public PbrChromaticAberration ChromaticAberration = new();
    public PbrVignette Vignette = new();
    public PbrFilmGrain FilmGrain = new();
    public PbrSharpening Sharpening = new();
    public PbrTaa Taa = new();
    public PbrUpscaling Upscaling = new();
    public PbrFxaa Fxaa = new();
    /// <summary>Simulation seconds since the previous frame, clamped by temporal post effects.</summary>
    public float DeltaSeconds = 1f / 60f;
    /// <summary>Elapsed seconds driving time-animated procedural materials. Set each frame (pinned
    /// via <c>--anim-time</c> for deterministic screenshots/parity).</summary>
    public float ElapsedSeconds;
    public ColorRgba ClearColor = ColorRgba.CornflowerBlue;
    // Optional procedural-sky background (Godot ProceduralSkyMaterial), all colors LINEAR and
    // UNTONEMAPPED. When HasSkyBackground is set, the renderer draws a fullscreen background
    // evaluating Godot's two-part gradient (sky above the horizon, ground below) per reconstructed
    // view ray; the downstream composite applies Tonemap to the resulting HDR color.
    public bool HasSkyBackground;
    public Vector3 SkyTopColor;        // above horizon, at zenith
    public Vector3 SkyHorizonColor;    // above horizon, at the horizon
    public Vector3 SkyGroundBottom;    // below horizon, at nadir — defaults black until the exporter populates it
    public Vector3 SkyGroundHorizon;   // below horizon, at the horizon — defaults black until the exporter populates it
    public float SkySkyCurveInv = 4f;  // Godot inv_sky_curve  = 0.6 / sky_curve  (default 4)
    public float SkyGroundCurveInv = 30f; // Godot inv_ground_curve = 0.6 / ground_curve (default 30)
    // Godot Environment.reflected_light_source: ambient SPECULAR from the sky (GGX-prefiltered
    // gradient LUT × split-sum env BRDF). Only effective with HasSkyBackground.
    public bool SkyReflections;
    // ProceduralSky sun disk/halo (Godot sky_material.cpp LIGHT0 branch): to-sun direction,
    // LINEAR colour × energy, and the cosine thresholds/curve. Hosts must update SkySunEnabled
    // when their corresponding directional light is enabled or disabled.
    public bool SkySunEnabled;
    public Vector3 SkySunDirection;      // to-sun (unit)
    public Vector3 SkySunColorEnergy;    // linear colour × light energy
    public float SkySunSizeCos = 2f;     // cos(light angular distance); >1 = disk never triggers
    public float SkySunAngleMaxCos = 2f; // halo outer cosine threshold
    public float SkySunInvCurve = 24f;   // halo falloff exponent (1.6/curve^1.4, Godot's mapping)
    // SSAO reconstructs positions from the depth/normal prepass and darkens ambient in creases/contacts.
    public PbrSsao Ssao = new();
    public PbrContactShadows ContactShadows = new();
    public PbrRayTracedAo RayTracedAo = new();
    public PbrScreenSpaceReflection Ssr = new();
    public PbrDecals Decals { get; } = new();
    public PbrVisibility Visibility = new();
    public PbrLod Lod = new();
    public PbrMotionVectors MotionVectors = new();
    /// <summary>Increment on camera cuts, teleports or discontinuous scene edits to reject temporal history.</summary>
    public ulong TemporalHistoryVersion;
    public List<PbrLight> Lights { get; } = [];
    public List<PbrInstance> Instances { get; } = [];
    public PbrGiGeometry GiGeometry { get; } = new();
}

/// <summary>Conservative scene visibility; GPU occlusion uses the current frame and costs an additional depth pass.</summary>
/// <remarks>With <see cref="GpuDriven"/>, occlusion culls the GPU-driven instances in two phases against a
/// depth pyramid built from the first phase's depth priming, without the additional depth pass.</remarks>
public sealed class PbrVisibility
{
    public bool FrustumEnabled = true;
    public bool OcclusionEnabled;

    /// <summary>The camera leaves out an instance whose projected diameter is below this many pixels of the finished frame, whatever
    /// the scale the scene is drawn at (<see cref="PbrUpscaling"/>); zero, the default, leaves out none.</summary>
    /// <remarks>The diameter is that of level 0's bounding sphere, or of a skinned instance's box of its pose. Every camera pass
    /// leaves the instance out: prepass, depth priming, main and motion vectors. Its shadow, probe GI and ray-traced AO are not
    /// affected, and its motion history goes on. Instances without bounds to trust, and those that clear
    /// <see cref="PbrInstance.CullWhenSmall"/>, stay. An instance left out returns, and one drawn goes, only once its diameter is
    /// past the minimum by <see cref="PbrLod.Hysteresis"/>. The image changes. The <c>rendering.frustumCulling</c> switch turns
    /// this off with the frustum's culling; <see cref="FrustumEnabled"/> does not.</remarks>
    public float MinScreenPixels;

    /// <summary>A shadow view leaves out a caster whose projected diameter is below this many of the view's own texels; zero, the
    /// default, leaves out none.</summary>
    /// <remarks>As <see cref="MinScreenPixels"/>, decided by each cascade, spot light and point light's face for itself and
    /// whatever the camera decides. A change redraws every kept local view.</remarks>
    public float MinShadowTexels;

    /// <summary>Draws the opaque depth in a depth-only pass first, so the main pass shades each visible opaque pixel once.</summary>
    /// <remarks>Costs a second vertex pass over the opaque occluders and saves the shading of every
    /// hidden layer; the image is unchanged. Turn off for a scene that has almost no overdraw.</remarks>
    public bool DepthPrimingEnabled = true;

    /// <summary>Draws eligible opaque instances from a persistent GPU instance store, grouped by primitive with one indirect draw per group.</summary>
    /// <remarks>False keeps every instance on the CPU path. Needs instancing and a backend that honours
    /// a non-zero indirect first instance; without either the frame stays on the CPU path. An instance
    /// is eligible when every level of its mesh is rigid, static, bounded and drawn by an opaque
    /// program that supports instancing, without alpha cutout; the others keep the CPU path in the
    /// same frame. In a GPU-driven frame <see cref="OcclusionEnabled"/> culls only the GPU-driven
    /// instances: the CPU path's draws are frustum-culled but not occlusion-culled (#466). See
    /// <see cref="GpuDrivenFeature"/>.</remarks>
    public bool GpuDriven;

    /// <summary>With <see cref="GpuDriven"/>, on a backend with bindless tables (<see cref="IRenderer.SupportsBindless"/>): whether
    /// the main pass reads each instance's material from its record in one table, so that one multi-draw spans materials.</summary>
    /// <remarks>The image is the same either way. A material has a record when its program has a record program (the built-in
    /// one, a surface shader built with <c>Bindless="true"</c>, a whole program registered with one), a record can hold its
    /// own bindings, and the table has room for it (<see cref="PbrRenderer.MaxMaterialRecords"/> materials at once); the
    /// others keep their groups in the same frame, and <see cref="PbrPathReport.Records"/> says why.</remarks>
    public PbrMaterialRecords MaterialRecords = PbrMaterialRecords.Automatic;

    /// <summary>With <see cref="PbrMaterialRecords.Automatic"/>: the fewest distinct materials with a record among the
    /// GPU-driven groups for which the main pass reads records.</summary>
    /// <remarks>Records save a draw call for each material after the first and cost every fragment a read through the
    /// texture table, so below some count of materials binding their groups is cheaper. Where that count lies depends on
    /// what a draw call costs the driver and on how many pixels are shaded. <see cref="DefaultMaterialRecordThreshold"/> is
    /// the lowest count measured on a native driver where they pay at 1280x720 and at 3840x2160 (#604); through Mesa's
    /// Dozen, whose calls are a thousand times dearer, they pay from the second material. The count is taken when the
    /// groups form, not every frame.</remarks>
    public int MaterialRecordThreshold = DefaultMaterialRecordThreshold;

    /// <summary>What <see cref="MaterialRecordThreshold"/> starts at.</summary>
    public const int DefaultMaterialRecordThreshold = 64;
}

/// <summary>When the GPU-driven path's main pass reads materials from their records (<see cref="PbrVisibility.MaterialRecords"/>).</summary>
public enum PbrMaterialRecords : byte
{
    /// <summary>Where the groups hold at least <see cref="PbrVisibility.MaterialRecordThreshold"/> distinct materials with a record.</summary>
    Automatic,

    /// <summary>For every material with a record.</summary>
    On,

    /// <summary>Never: every material binds its own group, as on a backend without bindless tables.</summary>
    Off,
}

/// <summary>Fine direct-light shadows from the visible depth buffer, complementing shadow maps.
/// Off-screen or hidden blockers cannot contribute. The engine switch must also permit them.</summary>
public sealed record PbrContactShadows
{
    public bool Enabled { get; set; }
    public float Length { get; set; } = 0.5f;
    public float Thickness { get; set; } = 0.05f;
    public int Steps { get; set; } = 16;
    public float Strength { get; set; } = 1f;
}
