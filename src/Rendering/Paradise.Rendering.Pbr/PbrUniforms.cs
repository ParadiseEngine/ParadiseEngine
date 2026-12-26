using System.Numerics;
using System.Runtime.InteropServices;

namespace Paradise.Rendering.Pbr;

// The build generates a struct for each one the shaders lay out in a buffer (ShaderStructsGenerator), named after it with
// Gpu appended and documented in the shader. This file holds what the shaders' own layout cannot say: the frameLights union,
// and members added to generated structs.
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

/// <summary>lighting.slang's <c>FrameUniforms</c>: the camera and frame constants.</summary>
/// <remarks>The lights and shadow views travel in the <c>frameLights</c> storage buffer
/// (<see cref="FrameLightGpu"/>); <see cref="ShadowFilter"/>.z says where the views start and .w how many the frame planned.</remarks>
public partial struct FrameUniformsGpu
{
    /// <summary>The most scene lights any frame shades, whatever its <see cref="PbrRenderer.LightBudget"/>. No table or
    /// buffer is sized by it: it is as far as binning, which tests every light against every froxel, was measured.</summary>
    public const int MaxSceneLights = 1024;

    /// <summary><see cref="FrameLightSetsGpu.Sun"/> of a frame without a directional light.</summary>
    public const uint NoSunLight = uint.MaxValue;

    /// <summary>The most shadow views any frame plans, whatever its <see cref="ShadowFeature.ViewBudget"/>: up to four
    /// per directional light, one per spot and six per point light. No table or buffer is sized by it: it is what the
    /// largest atlas (8192) holds in the smallest tiles (128), so no frame could place more.</summary>
    public const int MaxShadowViews = 4096;
}

/// <summary>lighting.slang's <c>FrameLightSets</c>: what the frame's light sets hold beyond the lights.</summary>
/// <remarks><see cref="EveryFirst"/> to <see cref="EveryEnd"/> are the live slots past the masks, which shade without
/// clustering: list positions from <see cref="EverySlotPosition"/> + <see cref="FroxelLightLayout.MaskedSlots"/> to
/// just past the last live slot, both zero for a frame of no more lights than the masks hold.</remarks>
public partial struct FrameLightSetsGpu
{
    /// <summary>Where list positions stop naming 16-bit halves of <c>froxelLights</c> and name slots themselves.</summary>
    public const uint EverySlotPosition = 0x80000000u;

    /// <summary>The sets of a frame of <paramref name="lights"/> live slots.</summary>
    internal static FrameLightSetsGpu For(uint sun, bool lists, int lights) => new()
    {
        Sun = sun,
        Lists = lists ? 1u : 0u,
        EveryFirst = lights > FroxelLightLayout.MaskedSlots ? EverySlotPosition + FroxelLightLayout.MaskedSlots : 0u,
        EveryEnd = lights > FroxelLightLayout.MaskedSlots ? EverySlotPosition + (uint)lights : 0u,
    };
}

/// <summary>material.slang's <c>UvTransform</c>: a texture transform's 2x3 matrix, one row in the xyz of each.</summary>
internal partial struct UvTransformGpu
{
    public static UvTransformGpu From(in PbrUvTransform transform)
    {
        var m = transform.ToMatrix();
        return new UvTransformGpu { U = new Vector4(m.M11, m.M21, m.M31, 0f), V = new Vector4(m.M12, m.M22, m.M32, 0f) };
    }
}
