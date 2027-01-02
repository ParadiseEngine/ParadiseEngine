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
    DiffuseTransmission = 64,
}

/// <summary><c>KHR_materials_clearcoat</c>'s factors; the defaults are glTF's.</summary>
public sealed record PbrClearcoat
{
    public float Factor { get; init; }
    public float RoughnessFactor { get; init; }
    /// <summary><c>clearcoatNormalTexture.scale</c>.</summary>
    public float NormalScale { get; init; } = 1f;
    /// <summary>The transform of <see cref="PbrMaterialTextures.Clearcoat"/>.</summary>
    public PbrUvTransform UvTransform { get; init; } = PbrUvTransform.Identity;
    /// <summary>The transform of <see cref="PbrMaterialTextures.ClearcoatNormal"/>.</summary>
    public PbrUvTransform NormalUvTransform { get; init; } = PbrUvTransform.Identity;
}

/// <summary><c>KHR_materials_sheen</c>'s factors; the defaults are glTF's.</summary>
public sealed record PbrSheen
{
    /// <summary>Linear RGB.</summary>
    public Vector3 ColorFactor { get; init; }
    public float RoughnessFactor { get; init; }
    /// <summary>The transform of <see cref="PbrMaterialTextures.Sheen"/>.</summary>
    public PbrUvTransform UvTransform { get; init; } = PbrUvTransform.Identity;
}

/// <summary><c>KHR_materials_anisotropy</c>'s factors; the defaults are glTF's.</summary>
public sealed record PbrAnisotropy
{
    public float Strength { get; init; }
    /// <summary>Radians, counter-clockwise from the tangent.</summary>
    public float Rotation { get; init; }
    /// <summary>The transform of <see cref="PbrMaterialTextures.Anisotropy"/>.</summary>
    public PbrUvTransform UvTransform { get; init; } = PbrUvTransform.Identity;
}

/// <summary><c>KHR_materials_specular</c>'s factors; the defaults are glTF's.</summary>
public sealed record PbrSpecular
{
    public float Factor { get; init; } = 1f;
    /// <summary>Linear RGB.</summary>
    public Vector3 ColorFactor { get; init; } = Vector3.One;
    /// <summary>The transform of <see cref="PbrMaterialTextures.Specular"/>.</summary>
    public PbrUvTransform UvTransform { get; init; } = PbrUvTransform.Identity;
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
    /// <summary>The transform of <see cref="PbrMaterialTextures.Iridescence"/>.</summary>
    public PbrUvTransform UvTransform { get; init; } = PbrUvTransform.Identity;
}

/// <summary><c>KHR_materials_diffuse_transmission</c>'s factors, for a thin surface that lets diffuse light through, such as a
/// leaf or a sheet of paper; the defaults are glTF's.</summary>
/// <remarks><see cref="Factor"/> of the diffuse light that falls on either side leaves the other side, tinted by
/// <see cref="ColorFactor"/>, and the rest is reflected as before. The stock programs shade it through their translucent
/// variants; a surface shader's or a whole program's material draws without it, and the renderer logs so.</remarks>
public sealed record PbrDiffuseTransmission
{
    public float Factor { get; init; }
    /// <summary>Linear RGB.</summary>
    public Vector3 ColorFactor { get; init; } = Vector3.One;
    /// <summary>The transform of <see cref="PbrMaterialTextures.DiffuseTransmission"/>.</summary>
    public PbrUvTransform UvTransform { get; init; } = PbrUvTransform.Identity;
}

/// <summary>Detail maps: <see cref="PbrMaterialTextures.DetailColor"/> and <see cref="PbrMaterialTextures.DetailNormal"/>, tiled over the
/// material's own textures.</summary>
/// <remarks>Neither fades with distance beyond what its mip levels do, which end in the map's mean color and a flat normal.</remarks>
public sealed record PbrDetail
{
    /// <summary>The tiling both textures share.</summary>
    public PbrUvTransform UvTransform { get; init; } = PbrUvTransform.Identity;
    /// <summary>How far the base color goes to the detail color: 0 leaves it alone, 1 is the detail color whole. The alpha stays
    /// the base color's.</summary>
    public float ColorStrength { get; init; } = 1f;
    /// <summary>The detail normal's scale, as glTF's normal scale: 0 leaves the normal alone, 1 applies the detail normal whole,
    /// turned to stand on the material's own normal map (reoriented normal mapping).</summary>
    public float NormalStrength { get; init; } = 1f;
}

/// <summary>A height map for parallax mapping, <see cref="PbrMaterialTextures.Height"/>: every texture of the material is read where
/// the view ray meets the map below the surface.</summary>
/// <remarks>It needs tangents; a surface without them draws unshifted. A masked material's depth and shadow are cut out by the
/// same offset, the camera's, so a kept shadow view one reaches is drawn again when the camera moves. The surface itself
/// stays flat: depth, silhouettes and self-shadowing are its geometry's. A <see cref="PbrMaterialDesc.Triplanar"/> material
/// ignores it.</remarks>
public sealed record PbrHeight
{
    /// <summary>The steps a search takes at most.</summary>
    public const int MaxSteps = 256;

    /// <summary>The map's depth from white to black, in texture-coordinate units.</summary>
    public float Scale { get; init; } = 0.05f;
    /// <summary>Steps of the parallax search, up to <see cref="MaxSteps"/>; 0 is no parallax.</summary>
    public int Steps { get; init; } = 16;
    public PbrUvTransform UvTransform { get; init; } = PbrUvTransform.Identity;
}

/// <summary>Triplanar mapping: every texture of the material projected along the world's three axes and blended by the normal,
/// for surfaces without usable texture coordinates.</summary>
/// <remarks>The pattern stands still in the world: it does not follow an object that moves, turns or deforms.</remarks>
public sealed record PbrTriplanar
{
    /// <summary>Texture repeats a world unit.</summary>
    public float Scale { get; init; } = 1f;
    /// <summary>The exponent of the blend between the three projections: higher is sharper.</summary>
    public float Sharpness { get; init; } = 4f;
}

/// <summary>What a material says of its own past, for temporal antialiasing and the temporal upscaler: how far to trust what earlier
/// frames gathered of it. See MOTION_VECTORS.md, "The surface history".</summary>
/// <remarks>A material without one is judged by its motion and brightness alone, and a frame that shows none that has one runs no
/// pass for it. A surface shader says the same for each pixel in a <c>reproject</c> hook, which starts from these values, and can
/// say where its pattern was too; a stock material's moves with <see cref="MaterialResourceCache.SetTextureShift"/>.</remarks>
public sealed record PbrHistory
{
    /// <summary>How little of earlier frames belongs to what the material shows: 0 keeps them, 1 shows each frame alone, as
    /// a screen that changes its whole picture needs. Limited to 0 to 1.</summary>
    /// <remarks>Null takes a blended material's opacity, and is 0 for any other and for one that
    /// <see cref="FollowsSurface"/>. Blended surfaces over each other add up.</remarks>
    public float? Reactivity { get; init; }

    /// <summary>For a blended material: whether the history moves with the surface itself, as flowing water's or a dense sheet's should,
    /// and not with what is seen through it.</summary>
    /// <remarks>An opaque material's always moves with its surface. A blended one that has a <see cref="PbrHistory"/> and does not follow
    /// its surface leaves the motion of what is behind it in the motion vectors, where one without writes none.</remarks>
    public bool FollowsSurface { get; init; }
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
    /// <summary>The transform of <see cref="PbrMaterialTextures.Transmission"/>.</summary>
    public PbrUvTransform TransmissionUvTransform { get; init; } = PbrUvTransform.Identity;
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
    public PbrDiffuseTransmission? DiffuseTransmission { get; init; }

    // The material features, null where the material does not use one. One that does draws through its program's extended
    // variant (PbrRenderer.SupportsExtendedMaterials), as one with an extension texture does.
    public PbrDetail? Detail { get; init; }
    public PbrHeight? Height { get; init; }
    public PbrTriplanar? Triplanar { get; init; }

    /// <summary>The extensions whose members are set.</summary>
    public PbrMaterialExtensions Extensions =>
        (Clearcoat is null ? 0 : PbrMaterialExtensions.Clearcoat)
        | (Sheen is null ? 0 : PbrMaterialExtensions.Sheen)
        | (Anisotropy is null ? 0 : PbrMaterialExtensions.Anisotropy)
        | (Specular is null ? 0 : PbrMaterialExtensions.Specular)
        | (Ior is null ? 0 : PbrMaterialExtensions.Ior)
        | (Iridescence is null ? 0 : PbrMaterialExtensions.Iridescence)
        | (DiffuseTransmission is null ? 0 : PbrMaterialExtensions.DiffuseTransmission);

    /// <summary>What temporal effects should know of the material's past; null where there is nothing to say.</summary>
    public PbrHistory? History { get; init; }

    public int ProcKind { get; init; }
    public float ProcNoiseScale { get; init; } = 1f;
    public float ProcFlowSpeed { get; init; } = 1f;
    public float ProcEmissiveStrength { get; init; } = 1f;
    public Vector3 ProcColorA { get; init; }
    public Vector3 ProcColorB { get; init; }
}

/// <summary>Independently resolved, upload-ready payloads for a material's texture slots: the five standard ones, and those of
/// the glTF material extensions and the material features.</summary>
/// <remarks>Null, or an empty payload, selects the slot's default texture. Each payload must be in a
/// format this renderer's device accepts (<see cref="IRenderer.SupportedTextureCompression"/>) and in
/// its slot's colour space: sRGB for base color and emissive, a normal-map layout for normal, linear
/// data otherwise. AddMaterial uploads the payloads synchronously and retains none of them. Uploaded
/// textures are shared by format and content until their last material is released.
/// <para>The renderer reads no texture file format. Asset paths, identities, I/O and decoding belong
/// to the runtime loader, which decodes off the render thread.</para>
/// <para>A material with any slot from <see cref="Clearcoat"/> on draws through its program's extended variant where the device
/// binds enough textures (<see cref="PbrRenderer.SupportsExtendedMaterials"/>); elsewhere those slots are not uploaded and it
/// draws from its factors.</para></remarks>
public readonly record struct PbrMaterialTextures
{
    public CompressedTextureData? BaseColor { get; init; }
    public CompressedTextureData? MetallicRoughness { get; init; }
    public CompressedTextureData? Normal { get; init; }
    public CompressedTextureData? Occlusion { get; init; }
    public CompressedTextureData? Emissive { get; init; }

    /// <summary>Clearcoat (red) and its roughness (green); linear.</summary>
    public CompressedTextureData? Clearcoat { get; init; }
    /// <summary>A normal-map layout.</summary>
    public CompressedTextureData? ClearcoatNormal { get; init; }
    /// <summary>Sheen color (RGB, sRGB) and roughness (alpha, linear).</summary>
    public CompressedTextureData? Sheen { get; init; }
    /// <summary>Direction in tangent space (red, green) and strength (blue); linear.</summary>
    public CompressedTextureData? Anisotropy { get; init; }
    /// <summary>Specular color (RGB, sRGB) and strength (alpha, linear).</summary>
    public CompressedTextureData? Specular { get; init; }
    /// <summary>Iridescence (red) and thickness (green); linear.</summary>
    public CompressedTextureData? Iridescence { get; init; }
    /// <summary>Transmission (red); linear.</summary>
    public CompressedTextureData? Transmission { get; init; }
    /// <summary>sRGB.</summary>
    public CompressedTextureData? DetailColor { get; init; }
    /// <summary>A normal-map layout.</summary>
    public CompressedTextureData? DetailNormal { get; init; }
    /// <summary>Height (red), white the highest; linear.</summary>
    public CompressedTextureData? Height { get; init; }
    /// <summary>Diffuse transmission color (RGB, sRGB) and factor (alpha, linear), of a material with
    /// <see cref="PbrMaterialDesc.DiffuseTransmission"/>.</summary>
    public CompressedTextureData? DiffuseTransmission { get; init; }

    /// <summary>The slots every extended variant binds, <see cref="Clearcoat"/> to <see cref="Height"/>.</summary>
    internal const int ExtendedSlotCount = 10;

    /// <summary>The slot after them, <see cref="DiffuseTransmission"/>'s, which the translucent extended variants alone bind:
    /// its binding and its bit follow from its number as the others' do.</summary>
    internal const int DiffuseTransmissionSlot = ExtendedSlotCount;

    /// <summary>Those of <see cref="ExtendedSlots"/> that are the glTF extensions', <see cref="Clearcoat"/> to
    /// <see cref="Transmission"/>; the others are the material features'.</summary>
    internal const uint ExtensionSlots = (1u << 7) - 1;

    /// <summary>The slots from <see cref="Clearcoat"/> on, in the order of their bindings and of their bits in
    /// <c>ExtendedMaterialUniforms.textures</c>.</summary>
    internal CompressedTextureData? Extended(int slot) => slot switch
    {
        0 => Clearcoat,
        1 => ClearcoatNormal,
        2 => Sheen,
        3 => Anisotropy,
        4 => Specular,
        5 => Iridescence,
        6 => Transmission,
        7 => DetailColor,
        8 => DetailNormal,
        9 => Height,
        DiffuseTransmissionSlot => DiffuseTransmission,
        _ => throw new ArgumentOutOfRangeException(nameof(slot)),
    };

    internal static bool IsExtendedNormal(int slot) => slot is 1 or 8;

    internal bool HasDiffuseTransmission => DiffuseTransmission is { IsEmpty: false };

    /// <summary>A bit for each extended slot that has a payload.</summary>
    internal uint ExtendedSlots
    {
        get
        {
            var slots = 0u;
            for (var slot = 0; slot < ExtendedSlotCount; slot++)
                if (Extended(slot) is { IsEmpty: false }) slots |= 1u << slot;
            return slots;
        }
    }
}
