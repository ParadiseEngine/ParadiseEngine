using System;
using System.Numerics;

namespace Paradise.Assets.Gltf;

/// <summary>CPU-side GLB geometry, transforms, materials, image payloads, skins and animation channels.</summary>
/// <remarks>Geometry-only reads leave image payloads empty; cooking, upload and transcoding are separate operations.</remarks>
public sealed record GltfAsset(
    GltfMeshInstance[] Instances,
    GltfMeshData[] Meshes,
    GltfMaterialData[] Materials,
    GltfImageData[] Images,
    GltfNodeData[] Nodes,
    GltfSkinData[] Skins,
    GltfAnimationData[] Animations);

/// <summary>One node of the default scene that carries a mesh, with its node hierarchy baked
/// into a single world transform (System.Numerics row-vector convention; no handedness
/// conversion anywhere — the contract is RH glTF-native). <see cref="NodeIndex"/> addresses
/// <see cref="GltfAsset.Nodes"/>; <see cref="SkinIndex"/> is −1 for rigid meshes.</summary>
public sealed record GltfMeshInstance(
    int MeshIndex,
    Matrix4x4 WorldTransform,
    string? NodeName,
    int NodeIndex = -1,
    int SkinIndex = -1);

/// <summary>The full node hierarchy's rest-pose local transforms used when cooking skeletons and clips.</summary>
public sealed record GltfNodeData(
    string? Name,
    int ParentIndex, // −1 = no parent in the full node hierarchy
    Vector3 RestTranslation,
    Quaternion RestRotation,
    Vector3 RestScale);

/// <summary>One skin: joint node indices + inverse bind matrices (row-vector convention, the
/// same transpose duality as node matrices). Joint palette for a mesh instance:
/// inverseBind[i] × jointWorld[i] × inverse(meshWorld).</summary>
public sealed record GltfSkinData(
    string? Name,
    int[] JointNodes,
    Matrix4x4[] InverseBindMatrices);

public enum GltfAnimationPath : byte
{
    Translation = 0,
    Rotation,
    Scale,
}

/// <summary>One animation clip: per-channel keyframes targeting node T/R/S. Times are seconds
/// ascending; Values are packed floats (3 per key for T/S, 4 per key — XYZW quaternion — for
/// R). LINEAR (Lerp/Slerp) and STEP interpolation only; CUBICSPLINE is rejected at load.</summary>
public sealed record GltfAnimationData(
    string? Name,
    GltfAnimationChannelData[] Channels)
{
    public float Duration
    {
        get
        {
            var end = 0f;
            foreach (var channel in Channels)
            {
                if (channel.Times.Length > 0) end = Math.Max(end, channel.Times[^1]);
            }
            return end;
        }
    }
}

public sealed record GltfAnimationChannelData(
    int NodeIndex,
    GltfAnimationPath Path,
    bool Step, // STEP interpolation (else LINEAR)
    float[] Times,
    float[] Values);

public sealed record GltfMeshData(
    string? Name,
    GltfPrimitive[] Primitives);

/// <summary>One draw batch: interleaved vertices — <see cref="FloatsPerVertex"/> floats each
/// (pos3, normal3, uv2, tangent4) — and uint indices. Attribute gaps are default-filled and
/// flagged: tangents (1,0,0,1), or (0,0,0,1) for an anisotropic material without a normal map, which then draws
/// isotropic; texcoords zero, normals +Y.</summary>
/// <remarks>
/// Tangents the glTF lacks are computed with MikkTSpace (<see cref="HasGeneratedTangents"/>) where the primitive has
/// normals and texture coordinates and its material has a normal map, a clear coat normal map or anisotropy.
/// Vertices whose corners get different tangents, at a texture seam or a mirror, are split: the copies follow the
/// glTF's vertices, so <see cref="VertexCount"/> can exceed the POSITION accessor's count, and
/// <see cref="Indices"/> names them. A corner no tangent can be computed for keeps the default. A flat-shaded
/// primitive, one without normals, keeps the defaults throughout.
/// </remarks>
public sealed record GltfPrimitive(
    float[] Vertices,
    uint[] Indices,
    int MaterialIndex,
    bool HasNormals,
    bool HasTexCoords,
    bool HasTangents,
    float[]? JointsWeights = null)
{
    public const int FloatsPerVertex = 12;

    /// <summary>Whether the tangents were computed here because the glTF has none; <see cref="HasTangents"/> is then false.</summary>
    public bool HasGeneratedTangents { get; init; }

    /// <summary>Floats per skin-stream vertex: four joint indices followed by four weights.</summary>
    /// <remarks><see cref="JointsWeights"/> is null unless both skin attributes exist; <see cref="Vertices"/> retains its base layout.</remarks>
    public const int SkinFloatsPerVertex = 8;

    public int VertexCount => Vertices.Length / FloatsPerVertex;
}

public enum GltfAlphaMode : byte
{
    Opaque = 0,
    Mask,
    Blend,
}

/// <summary>Rotation/offset/scale applied to one texture's UV set (KHR_texture_transform).</summary>
public readonly record struct GltfUvTransform(Vector2 Offset, Vector2 Scale, float Rotation)
{
    public static readonly GltfUvTransform Identity = new(Vector2.Zero, Vector2.One, 0f);
}

/// <summary>An image a material extension samples, by its index in <see cref="GltfAsset.Images"/>, and its
/// KHR_texture_transform; null in the extension's record where it has no such texture.</summary>
public readonly record struct GltfTextureUse(int Image, GltfUvTransform UvTransform);

/// <summary>KHR_materials_clearcoat's factors, glTF's defaults filled in, and its textures.</summary>
public sealed record GltfClearcoat(float Factor, float RoughnessFactor, float NormalScale)
{
    /// <summary>Red scales the factor.</summary>
    public GltfTextureUse? Texture { get; init; }
    /// <summary>Green scales the roughness.</summary>
    public GltfTextureUse? RoughnessTexture { get; init; }
    public GltfTextureUse? NormalTexture { get; init; }
}

/// <summary>KHR_materials_sheen's factors, glTF's defaults filled in, and its textures.</summary>
public sealed record GltfSheen(Vector3 ColorFactor, float RoughnessFactor)
{
    /// <summary>RGB, sRGB-encoded.</summary>
    public GltfTextureUse? ColorTexture { get; init; }
    /// <summary>Alpha scales the roughness.</summary>
    public GltfTextureUse? RoughnessTexture { get; init; }
}

/// <summary>KHR_materials_anisotropy's factors, glTF's defaults filled in, and its texture.</summary>
public sealed record GltfAnisotropy(float Strength, float Rotation)
{
    /// <summary>Red and green are the direction, blue scales the strength.</summary>
    public GltfTextureUse? Texture { get; init; }
}

/// <summary>KHR_materials_specular's factors, glTF's defaults filled in, and its textures.</summary>
public sealed record GltfSpecular(float Factor, Vector3 ColorFactor)
{
    /// <summary>Alpha scales the factor.</summary>
    public GltfTextureUse? Texture { get; init; }
    /// <summary>RGB, sRGB-encoded.</summary>
    public GltfTextureUse? ColorTexture { get; init; }
}

/// <summary>KHR_materials_iridescence's factors, glTF's defaults filled in, and its textures.</summary>
public sealed record GltfIridescence(float Factor, float Ior, float ThicknessMinimum, float ThicknessMaximum)
{
    /// <summary>Red scales the factor.</summary>
    public GltfTextureUse? Texture { get; init; }
    /// <summary>Green places the thickness between the minimum and the maximum.</summary>
    public GltfTextureUse? ThicknessTexture { get; init; }
}

/// <summary>KHR_materials_diffuse_transmission's factors, glTF's defaults filled in, and its textures.</summary>
public sealed record GltfDiffuseTransmission(float Factor, Vector3 ColorFactor)
{
    /// <summary>Alpha scales the factor.</summary>
    public GltfTextureUse? Texture { get; init; }
    /// <summary>RGB, sRGB-encoded.</summary>
    public GltfTextureUse? ColorTexture { get; init; }
}

/// <summary>glTF metallic-roughness material mapped onto the export contract's shape. Image
/// fields index into <see cref="GltfAsset.Images"/>; −1 = not present. KHR_texture_basisu
/// indirection is already resolved.</summary>
public sealed record GltfMaterialData(
    string? Name,
    Vector4 BaseColorFactor,
    float MetallicFactor,
    float RoughnessFactor,
    Vector3 EmissiveFactor,
    float NormalScale,
    float OcclusionStrength,
    float TransmissionFactor,
    GltfAlphaMode AlphaMode,
    float AlphaCutoff,
    bool DoubleSided,
    int BaseColorImage,
    int MetallicRoughnessImage,
    int NormalImage,
    int OcclusionImage,
    int EmissiveImage,
    GltfUvTransform BaseColorUvTransform)
{
    public GltfUvTransform MetallicRoughnessUvTransform { get; init; } = GltfUvTransform.Identity;
    public GltfUvTransform NormalUvTransform { get; init; } = GltfUvTransform.Identity;
    public GltfUvTransform OcclusionUvTransform { get; init; } = GltfUvTransform.Identity;
    public GltfUvTransform EmissiveUvTransform { get; init; } = GltfUvTransform.Identity;

    /// <summary>KHR_materials_transmission's texture, whose red scales <see cref="TransmissionFactor"/>.</summary>
    public GltfTextureUse? TransmissionTexture { get; init; }

    // The material extensions; null where the material does not carry the extension.
    public GltfClearcoat? Clearcoat { get; init; }
    public GltfSheen? Sheen { get; init; }
    public GltfAnisotropy? Anisotropy { get; init; }
    public GltfSpecular? Specular { get; init; }
    /// <summary>KHR_materials_ior's index of refraction.</summary>
    public float? Ior { get; init; }
    public GltfIridescence? Iridescence { get; init; }
    public GltfDiffuseTransmission? DiffuseTransmission { get; init; }

    // Optional procedural-material metadata; the GLB reader leaves these values at their defaults.
    public int ProcKind { get; init; }
    public float ProcNoiseScale { get; init; } = 1f;
    public float ProcFlowSpeed { get; init; } = 1f;
    public float ProcEmissiveStrength { get; init; } = 1f;
    public Vector3 ProcColorA { get; init; }
    public Vector3 ProcColorB { get; init; }
}

/// <summary>Image bytes read from an embedded buffer view or an external image resolver.</summary>
/// <remarks><see cref="GltfSceneReader.Read(ReadOnlyMemory{byte})"/> requires KTX2; <see cref="GltfSceneReader.ReadGeometry(ReadOnlyMemory{byte})"/> returns empty image payloads.</remarks>
public sealed record GltfImageData(
    byte[] Bytes);
