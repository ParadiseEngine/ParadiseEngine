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

/// <summary>A shadow view as an element of the <c>frameLights</c> storage buffer holds it (112 B).</summary>
[StructLayout(LayoutKind.Explicit, Size = 112)]
public struct ShadowViewGpu
{
    // Row by row, as Matrix4x4 lays it out: lighting.slang's shadowViewClip rebuilds it from its rows.
    [FieldOffset(0)] public Matrix4x4 ViewProj; // the view's world-to-clip matrix (row vectors)
    [FieldOffset(64)] public Vector4 Rect;      // xy offset, zw extent of the inset viewport
    [FieldOffset(80)] public Vector4 Data;      // x world texel, yz camera split near/far, w array layer
    [FieldOffset(96)] public Vector4 Depth;     // xy light near/far, z perspective flag, w viewport resolution
}

/// <summary>Mirror of lighting.slang <c>FrameLight</c> (112 B), an element of the <c>frameLights</c> storage buffer:
/// a scene light or a shadow view.</summary>
/// <remarks>The frame's lights come first, slot i at element i, and its shadow views after them, from the element
/// <c>frame.shadowFilter.z</c> names, so every program reading lights binds one storage buffer for both. An element
/// is as large as a view; a light leaves its last 16 bytes unused.</remarks>
[StructLayout(LayoutKind.Explicit, Size = 112)]
public struct FrameLightGpu
{
    [FieldOffset(0)] public SceneLightGpu Light;
    [FieldOffset(0)] public ShadowViewGpu View;
}

/// <summary>Inline storage for the 9 L2 spherical-harmonic ambient coefficients
/// (Ramamoorthi order, band factors premultiplied at export; [0].w is the enable flag).</summary>
[InlineArray(9)]
public struct AmbientShArray
{
    private Vector4 _element0;
}

/// <summary>Mirror of lighting.slang <c>FrameUniforms.lightMasks</c>: which scene light slots the scene pass
/// visits. Bit i of the pair (low word first) is <c>sceneLight(i)</c>.</summary>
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

/// <summary>Mirror of lighting.slang <c>FrameUniforms</c> (464 B): the camera and frame constants.</summary>
/// <remarks>The lights and shadow views travel in the <c>frameLights</c> storage buffer
/// (<see cref="FrameLightGpu"/>); <see cref="ShadowFilter"/>.z says where the views start.</remarks>
[StructLayout(LayoutKind.Explicit, Size = 464)]
public struct FrameUniformsGpu
{
    /// <summary>Scene light slots a frame shades: the width of the froxel masks (two words) and the
    /// size of the CPU tables, not of any buffer layout.</summary>
    public const int MaxSceneLights = 64;

    /// <summary>Shadow views a frame may plan: up to four views per directional light, one per spot,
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
    [FieldOffset(256)] public Vector4 ShadowSettings;  // x 1/atlasSize (texel), yzw tonemap
    [FieldOffset(272)] public Vector4 Time;            // x elapsed seconds (procedural animation)
    [FieldOffset(288)] public Vector4 ShadowFilter;    // x soft-shadow PCF disk radius (texels), y cascade blend, z frameLights element of shadow view 0
    [FieldOffset(304)] public Matrix4x4 InvViewProj;   // depth → world for screen-space effects
    [FieldOffset(368)] public Matrix4x4 ViewProj;
    [FieldOffset(432)] public Vector4 ContactShadowSettings;
    [FieldOffset(448)] public LightSlotMasksGpu LightMasks;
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

/// <summary>Mirror of material.slang <c>UvTransform</c>: a texture transform's 2x3 matrix, one row in the xyz of each.</summary>
[StructLayout(LayoutKind.Explicit, Size = 32)]
public struct UvTransformGpu
{
    [FieldOffset(0)] public Vector4 U;
    [FieldOffset(16)] public Vector4 V;

    public static UvTransformGpu From(in PbrUvTransform transform)
    {
        var m = transform.ToMatrix();
        return new UvTransformGpu { U = new Vector4(m.M11, m.M21, m.M31, 0f), V = new Vector4(m.M12, m.M22, m.M32, 0f) };
    }
}

/// <summary>Mirror of material.slang <c>MaterialUniforms</c> (352 B).</summary>
[StructLayout(LayoutKind.Explicit, Size = 352)]
public struct MaterialUniformsGpu
{
    [FieldOffset(0)] public Vector4 BaseColorFactor;
    [FieldOffset(16)] public float MetallicFactor;
    [FieldOffset(20)] public float RoughnessFactor;
    [FieldOffset(24)] public float NormalScale;
    [FieldOffset(28)] public float OcclusionStrength;
    [FieldOffset(32)] public Vector3 EmissiveFactor;
    [FieldOffset(44)] public float TransmissionFactor;
    [FieldOffset(48)] public float AlphaCutoff;
    [FieldOffset(52)] public uint AlphaMasked;
    [FieldOffset(56)] public uint Extensions; // PbrMaterialExtensions
    [FieldOffset(60)] public float Ior;
    [FieldOffset(64)] public UvTransformGpu BaseColorUv;
    [FieldOffset(96)] public UvTransformGpu MetallicRoughnessUv;
    [FieldOffset(128)] public UvTransformGpu NormalUv;
    [FieldOffset(160)] public UvTransformGpu OcclusionUv;
    [FieldOffset(192)] public UvTransformGpu EmissiveUv;
    [FieldOffset(224)] public Vector4 ProcColorA;     // procedural recipe color A
    [FieldOffset(240)] public Vector4 ProcColorB;     // procedural recipe color B
    [FieldOffset(256)] public Vector4 ProcParams;     // x kind, y noiseScale, z flowSpeed, w emissiveStrength
    [FieldOffset(272)] public Vector3 SheenColorFactor;
    [FieldOffset(284)] public float SheenRoughnessFactor;
    [FieldOffset(288)] public Vector3 SpecularColorFactor;
    [FieldOffset(300)] public float SpecularFactor;
    [FieldOffset(304)] public float ClearcoatFactor;
    [FieldOffset(308)] public float ClearcoatRoughnessFactor;
    [FieldOffset(312)] public float ClearcoatNormalScale;
    [FieldOffset(316)] public float AnisotropyStrength;
    [FieldOffset(320)] public float AnisotropyRotation;
    [FieldOffset(324)] public float IridescenceFactor;
    [FieldOffset(328)] public float IridescenceIor;
    [FieldOffset(332)] public float IridescenceThicknessMinimum;
    [FieldOffset(336)] public float IridescenceThicknessMaximum;
}
