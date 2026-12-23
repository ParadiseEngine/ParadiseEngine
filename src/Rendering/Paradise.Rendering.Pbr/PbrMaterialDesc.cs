using System.Numerics;

namespace Paradise.Rendering.Pbr;

/// <summary>Material blending and coverage classification for PBR draw preparation.</summary>
public enum PbrAlphaMode : byte
{
    Opaque,
    /// <summary>Cut out where the base color's alpha is below <see cref="PbrMaterialDesc.AlphaCutoff"/>,
    /// in the main pass and, for stock materials, in the depth prepass and shadow casters too.</summary>
    /// <remarks>Kept out of opaque occlusion and reordering, as a cutout cannot hide what is behind it.</remarks>
    Mask,
    Blend,
}

/// <summary>Offset, scale and rotation of one of a material's texture coordinates: glTF's <c>KHR_texture_transform</c>.</summary>
/// <remarks>The coordinate is scaled, then rotated by <see cref="Rotation"/> radians, then offset. The rotation's sign
/// matches Khronos's glTF Sample Renderer and three.js, not the extension README's GLSL sample, which read column-major
/// turns the other way.</remarks>
public readonly record struct PbrUvTransform(Vector2 Offset, Vector2 Scale, float Rotation)
{
    public static readonly PbrUvTransform Identity = new(Vector2.Zero, Vector2.One, 0f);

    /// <summary>The transform as the matrix the shaders apply: <c>uv' = Vector2.Transform(uv, ToMatrix())</c>.</summary>
    /// <remarks>The identity's matrix is exactly the identity, so it moves no coordinate by a rounding step.</remarks>
    public Matrix3x2 ToMatrix()
    {
        var (sin, cos) = MathF.SinCos(Rotation);
        return new Matrix3x2(
            cos * Scale.X, -sin * Scale.X,
            sin * Scale.Y, cos * Scale.Y,
            Offset.X, Offset.Y);
    }
}

/// <summary>The glTF material extensions a material uses: which of <see cref="PbrMaterialDesc"/>'s extension
/// members are set.</summary>
/// <remarks>The same bits as <c>MaterialUniforms.extensions</c> (<c>MaterialClearcoat</c> and so on in
/// <c>Common/material.slang</c>).</remarks>
[Flags]
public enum PbrMaterialExtensions : uint
{
    None = 0,
    Clearcoat = 1,
    Sheen = 2,
    Anisotropy = 4,
    Specular = 8,
    Ior = 16,
    Iridescence = 32,
}

/// <summary><c>KHR_materials_clearcoat</c>'s factors; the defaults are glTF's.</summary>
public sealed record PbrClearcoat
{
    public float Factor { get; init; }
    public float RoughnessFactor { get; init; }
    /// <summary><c>clearcoatNormalTexture.scale</c>.</summary>
    public float NormalScale { get; init; } = 1f;
}

/// <summary><c>KHR_materials_sheen</c>'s factors; the defaults are glTF's.</summary>
public sealed record PbrSheen
{
    /// <summary>Linear RGB.</summary>
    public Vector3 ColorFactor { get; init; }
    public float RoughnessFactor { get; init; }
}

/// <summary><c>KHR_materials_anisotropy</c>'s factors; the defaults are glTF's.</summary>
public sealed record PbrAnisotropy
{
    public float Strength { get; init; }
    /// <summary>Radians, counter-clockwise from the tangent.</summary>
    public float Rotation { get; init; }
}

/// <summary><c>KHR_materials_specular</c>'s factors; the defaults are glTF's.</summary>
public sealed record PbrSpecular
{
    public float Factor { get; init; } = 1f;
    /// <summary>Linear RGB.</summary>
    public Vector3 ColorFactor { get; init; } = Vector3.One;
}

/// <summary><c>KHR_materials_iridescence</c>'s factors; the defaults are glTF's.</summary>
public sealed record PbrIridescence
{
    public float Factor { get; init; }
    public float Ior { get; init; } = 1.3f;
    /// <summary>Nanometres.</summary>
    public float ThicknessMinimum { get; init; } = 100f;
    /// <summary>Nanometres.</summary>
    public float ThicknessMaximum { get; init; } = 400f;
}

/// <summary>Renderer-owned material parameters, independent of source containers and asset documents.</summary>
/// <remarks>Loaders map cooked material documents to this description and resolve texture dependencies
/// separately through PbrMaterialTextures.</remarks>
public sealed record PbrMaterialDesc
{
    public string? Name { get; init; }

    /// <summary>Whether both sides of a triangle render. False culls back faces (counter-clockwise
    /// winding is front) in the scene, prepass, motion-vector and occluder passes.</summary>
    /// <remarks>True draws both sides and shades a back face with its normal flipped, as glTF
    /// specifies for <c>doubleSided</c>. It defaults to true, which keeps a description that does not
    /// set it rendering as before; glTF's own default is false, so a loader maps the document's
    /// value. Shadow casters render both sides either way, so a single-sided wall still blocks light
    /// from behind.</remarks>
    public bool DoubleSided { get; init; } = true;
    public Vector4 BaseColorFactor { get; init; } = Vector4.One;
    public float MetallicFactor { get; init; }
    public float RoughnessFactor { get; init; } = 0.8f;
    public Vector3 EmissiveFactor { get; init; }
    public float NormalScale { get; init; } = 1f;
    public float OcclusionStrength { get; init; } = 1f;
    public float TransmissionFactor { get; init; }
    public PbrAlphaMode AlphaMode { get; init; }

    /// <summary>The base-color alpha below which a <see cref="PbrAlphaMode.Mask"/> material is cut out.</summary>
    /// <remarks>glTF's <c>alphaCutoff</c>, 0.5 by default. A custom material program that resolves its
    /// surface through the stock path cuts out in the main pass; its depth and shadow passes still
    /// draw the full triangle, since they bind only the stock material layout.</remarks>
    public float AlphaCutoff { get; init; } = 0.5f;
    public PbrUvTransform BaseColorUvTransform { get; init; } = PbrUvTransform.Identity;
    public PbrUvTransform MetallicRoughnessUvTransform { get; init; } = PbrUvTransform.Identity;
    public PbrUvTransform NormalUvTransform { get; init; } = PbrUvTransform.Identity;
    public PbrUvTransform OcclusionUvTransform { get; init; } = PbrUvTransform.Identity;
    public PbrUvTransform EmissiveUvTransform { get; init; } = PbrUvTransform.Identity;

    // The glTF material extensions: null where the material does not use one. They reach the shaders
    // (MaterialUniforms); a layered program, such as a surface shader that names one of their fields, shades with them.
    public PbrClearcoat? Clearcoat { get; init; }
    public PbrSheen? Sheen { get; init; }
    public PbrAnisotropy? Anisotropy { get; init; }
    public PbrSpecular? Specular { get; init; }

    /// <summary><c>KHR_materials_ior</c>'s index of refraction; null is glTF's 1.5 without the extension.</summary>
    public float? Ior { get; init; }

    public PbrIridescence? Iridescence { get; init; }

    /// <summary>The extensions whose members are set.</summary>
    public PbrMaterialExtensions Extensions =>
        (Clearcoat is null ? 0 : PbrMaterialExtensions.Clearcoat)
        | (Sheen is null ? 0 : PbrMaterialExtensions.Sheen)
        | (Anisotropy is null ? 0 : PbrMaterialExtensions.Anisotropy)
        | (Specular is null ? 0 : PbrMaterialExtensions.Specular)
        | (Ior is null ? 0 : PbrMaterialExtensions.Ior)
        | (Iridescence is null ? 0 : PbrMaterialExtensions.Iridescence);

    public int ProcKind { get; init; }
    public float ProcNoiseScale { get; init; } = 1f;
    public float ProcFlowSpeed { get; init; } = 1f;
    public float ProcEmissiveStrength { get; init; } = 1f;
    public Vector3 ProcColorA { get; init; }
    public Vector3 ProcColorB { get; init; }
}

/// <summary>Independently resolved, upload-ready payloads for the five standard material texture slots.</summary>
/// <remarks>Null, or an empty payload, selects the slot's default texture. Each payload must be in a
/// format this renderer's device accepts (<see cref="IRenderer.SupportedTextureCompression"/>) and in
/// its slot's colour space: sRGB for base color and emissive, a normal-map layout for normal, linear
/// data otherwise. AddMaterial uploads the payloads synchronously and retains none of them. Uploaded
/// textures are shared by format and content until their last material is released.
/// <para>The renderer reads no texture file format. Asset paths, identities, I/O and decoding belong
/// to the runtime loader, which decodes off the render thread.</para></remarks>
public readonly record struct PbrMaterialTextures
{
    public CompressedTextureData? BaseColor { get; init; }
    public CompressedTextureData? MetallicRoughness { get; init; }
    public CompressedTextureData? Normal { get; init; }
    public CompressedTextureData? Occlusion { get; init; }
    public CompressedTextureData? Emissive { get; init; }
}
