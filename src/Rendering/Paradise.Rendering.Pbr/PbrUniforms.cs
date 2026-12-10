using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Paradise.Rendering.Pbr;

// CPU uniform layouts match Slang reflection, checked at renderer initialization and in tests.
// Upload Matrix4x4 bytes unchanged: row-major numerics data read column-major supplies the
// transpose needed by shader mul(M,v). Normal matrices still require transpose(inverse(model)); see
// PbrMath.NormalMatrix.

/// <summary>Mirror of pbr.slang <c>SceneLight</c> (96 B, array stride 96).</summary>
[StructLayout(LayoutKind.Explicit, Size = 96)]
public struct SceneLightGpu
{
    [FieldOffset(0)] public Vector4 PositionAndType;    // xyz position, w: 0 dir / 1 point / 2 spot
    [FieldOffset(16)] public Vector4 DirectionAndRange; // xyz surface→light dir (directional), w range
    [FieldOffset(32)] public Vector4 ColorAndIntensity; // rgb linear color, w intensity
    [FieldOffset(48)] public Vector4 SpotAngles;        // x outer°, y inner°, z base shadow tile (<0 none), w strength
    [FieldOffset(64)] public Vector4 ShadowAtlas;       // x attenuation decay, y view count, z LIGHT_PARAM_SPECULAR, w soft flag
    // x: LIGHT_PARAM_SIZE — directional carries 1−cos(angular°) precomputed (Godot light_storage
    // convention); point/spot carry the raw world radius (the shader derives the per-fragment
    // angular term). Softens specular highlights + NdotL like Godot's size_A. y: shadow texel
    // world size (renderer-filled), z: indirect energy, w: PCSS emitter radius/tan(angular radius).
    [FieldOffset(80)] public Vector4 SizeParams;
}

/// <summary>Inline storage for the scene lights (96-byte stride).</summary>
[InlineArray(FrameUniformsGpu.MaxSceneLights)]
public struct SceneLightArray
{
    private SceneLightGpu _element0;
}

/// <summary>Inline storage for the shadow view-projection matrices, one per SHADOW VIEW and
/// indexed by the view, independently of the packed atlas tile. Stride matches WGSL's 64-byte mat4.
///
/// <para>Sized by <see cref="FrameUniformsGpu.MaxShadowViews"/> rather than by the light budget,
/// so raising the light cap does not multiply the shadow budget by six.</para></summary>
[InlineArray(FrameUniformsGpu.MaxShadowViews)]
public struct ShadowMatrixArray
{
    private Matrix4x4 _element0;
}

[InlineArray(FrameUniformsGpu.MaxShadowViews)]
public struct ShadowVectorArray
{
    private Vector4 _element0;
}

/// <summary>Inline storage for the 9 L2 spherical-harmonic ambient coefficients
/// (Ramamoorthi order, band factors premultiplied at export; [0].w is the enable flag).</summary>
[InlineArray(9)]
public struct AmbientShArray
{
    private Vector4 _element0;
}

/// <summary>Mirror of lighting.slang <c>FrameUniforms.lightMasks</c>: which scene light slots the scene pass
/// visits. Bit i of the pair (low word first) is <c>sceneLights[i]</c>.</summary>
[StructLayout(LayoutKind.Sequential, Size = 16)]
public struct LightSlotMasksGpu
{
    /// <summary>Directional lights, which no froxel mask holds and every fragment shades (bits 0..31).</summary>
    public uint Directional0;

    /// <summary>Directional lights, bits 32..63.</summary>
    public uint Directional1;

    /// <summary>Every live slot, below the scene light count (bits 0..31).</summary>
    public uint Live0;

    /// <summary>Every live slot, bits 32..63.</summary>
    public uint Live1;
}

/// <summary>Mirror of pbr.slang <c>FrameUniforms</c> (49616 B).</summary>
[StructLayout(LayoutKind.Explicit, Size = 49616)]
public struct FrameUniformsGpu
{
    public const int MaxSceneLights = 64;

    /// <summary>Shadow metadata budget: up to four views per directional light, one per spot,
    /// and six per point light, all packed into one independently sized depth atlas.</summary>
    public const int MaxShadowViews = 384;

    [FieldOffset(0)] public Vector4 CameraPos;       // xyz world camera, w unused
    [FieldOffset(16)] public Vector4 Ambient;        // rgb sky, a exposure
    [FieldOffset(32)] public Vector4 AmbientEquator; // rgb equator, w scene light count
    [FieldOffset(48)] public Vector4 AmbientGround;  // rgb ground, w flat-ambient flag
    [FieldOffset(64)] public Vector4 AaSettings;     // y specular-AA variance, z clamp
    [FieldOffset(80)] public AmbientShArray AmbientSh;         // 9 × 16 = 144 B (L2 sky-SH irradiance)
    // Forward+ froxel clustering (see pbr.slang): forward.w = cluster near, params.w = far.
    [FieldOffset(224)] public Vector4 CameraForward; // xyz world camera forward, w cluster near
    [FieldOffset(240)] public Vector4 ClusterParams; // x tilesX, y tilesY, z zSlices, w cluster far
    [FieldOffset(256)] public SceneLightArray Lights;          // 64 × 96 = 6144 B
    [FieldOffset(6400)] public Vector4 ShadowSettings;         // x 1/atlasSize (texel), yzw tonemap
    [FieldOffset(6416)] public ShadowMatrixArray SceneLightShadowMatrices; // 384 × 64 = 24576 B
    [FieldOffset(30992)] public Vector4 Time;                  // x elapsed seconds (procedural animation)
    [FieldOffset(31008)] public Vector4 ShadowFilter;          // x soft-shadow PCF disk radius (texels)
    [FieldOffset(31088)] public ShadowVectorArray ShadowViewRects;
    [FieldOffset(37232)] public ShadowVectorArray ShadowViewData;
    [FieldOffset(43376)] public ShadowVectorArray ShadowViewDepth;
    [FieldOffset(49520)] public Matrix4x4 ViewProj;
    [FieldOffset(49584)] public Vector4 ContactShadowSettings;
    [FieldOffset(49600)] public LightSlotMasksGpu LightMasks;
    [FieldOffset(31024)] public Matrix4x4 InvViewProj;         // depth → world for screen-space effects
}

/// <summary>Mirror of pbr.slang <c>DrawUniforms</c> (208 B; ring slots stride to the device's
/// dynamic-offset alignment, ≥256).</summary>
[StructLayout(LayoutKind.Explicit, Size = 208)]
public struct DrawUniformsGpu
{
    [FieldOffset(0)] public Matrix4x4 Mvp;
    [FieldOffset(64)] public Matrix4x4 Model;
    [FieldOffset(128)] public Matrix4x4 NormalMatrix;
    [FieldOffset(192)] public Vector4 Highlight; // x highlight, y joint base, z GI disabled, w decals disabled
}

/// <summary>Mirror of shadow.slang <c>ShadowDrawUniforms</c>: the combined light-VP × model
/// matrix for one shadow caster, plus the joint palette base index a skinned caster poses from.
/// Written into the shadow draw ring at the device's dynamic-offset stride (≥256), like
/// <see cref="DrawUniformsGpu"/>.</summary>
[StructLayout(LayoutKind.Explicit, Size = 80)]
public struct ShadowDrawUniformsGpu
{
    [FieldOffset(0)] public Matrix4x4 LightMvp;
    [FieldOffset(64)] public Vector4 Params; // x: joint palette base index, yzw unused
}

/// <summary>Mirror of pbr.slang group-3 <c>SsaoUniforms</c>: params (x intensity, y radius, z bias,
/// w power), screen (xy 1/size, zw size) and rtao (x: ray-traced AO texture bound, y: screen-space
/// reflection bound, z: roughness at which it has faded out, w: SSAO taps a pixel).</summary>
[StructLayout(LayoutKind.Explicit, Size = 48)]
public struct SsaoUniformsGpu
{
    [FieldOffset(0)] public Vector4 Params;
    [FieldOffset(16)] public Vector4 Screen;
    [FieldOffset(32)] public Vector4 Rtao;
}

/// <summary>Mirror of sky.slang <c>SkyUniforms</c>: Godot's ProceduralSkyMaterial as a per-view-ray
/// two-gradient (sky above the horizon, ground below), reconstructing the world eye direction from
/// <see cref="InvViewProj"/>. All four colours are LINEAR and untonemapped (raw sky endpoints); the
/// shader blends the gradient in linear space and the downstream composite applies tone mapping.</summary>
[StructLayout(LayoutKind.Explicit, Size = 192)]
public struct SkyUniformsGpu
{
    [FieldOffset(0)] public Vector4 SkyTop;        // above horizon, at zenith; w: sun angleMax cos
    [FieldOffset(16)] public Vector4 SkyHorizon;   // above horizon, at the horizon; w: sun inv curve
    [FieldOffset(32)] public Vector4 GroundBottom; // below horizon, at nadir
    [FieldOffset(48)] public Vector4 GroundHorizon;// below horizon, at the horizon
    [FieldOffset(64)] public Vector4 Params;       // x: inv_sky_curve, y: inv_ground_curve, z: tonemap mode, w: tonemap exposure
    [FieldOffset(80)] public Vector4 CameraPos;    // xyz: world camera position, w: tonemap white
    [FieldOffset(96)] public Vector4 SunDirection; // xyz: to-sun (unit), w: enabled flag
    [FieldOffset(112)] public Vector4 SunColor;    // rgb: linear colour × energy, w: sun size cos
    [FieldOffset(128)] public Matrix4x4 InvViewProj;// NDC(far plane) → world, for the eye ray
}

/// <summary>Mirror of composite.slang <c>CompositeUniforms</c>: the tone operator + bloom
/// intensity for the final post-process pass.</summary>
[StructLayout(LayoutKind.Explicit, Size = 16)]
public struct CompositeUniformsGpu
{
    [FieldOffset(0)] public Vector4 Tone; // x mode, y exposure, z white, w bloom intensity
}

/// <summary>Mirror of pbr.slang <c>MaterialUniforms</c> (128 B).</summary>
[StructLayout(LayoutKind.Explicit, Size = 128)]
public struct MaterialUniformsGpu
{
    [FieldOffset(0)] public Vector4 BaseColorFactor;
    [FieldOffset(16)] public float MetallicFactor;
    [FieldOffset(20)] public float RoughnessFactor;
    [FieldOffset(24)] public float NormalScale;
    [FieldOffset(28)] public float OcclusionStrength;
    [FieldOffset(32)] public Vector4 EmissiveFactor; // rgb emissive, w transmission
    [FieldOffset(48)] public Vector4 UvOffsetScale;  // xy offset, zw scale (baseColor KHR_texture_transform)
    [FieldOffset(64)] public Vector4 UvRotation;     // x radians, yzw unused
    [FieldOffset(80)] public Vector4 ProcColorA;     // procedural recipe color A
    [FieldOffset(96)] public Vector4 ProcColorB;     // procedural recipe color B
    [FieldOffset(112)] public Vector4 ProcParams;    // x kind, y noiseScale, z flowSpeed, w emissiveStrength
}
