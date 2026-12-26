using System.Numerics;
using Paradise.Export.Data;
using Paradise.Rendering.Pbr;

namespace Paradise.Runtime.Pbr;

/// <summary>Maps a built material document (<see cref="LevelMaterialData"/>, as <c>ExportDocumentReader.ReadMaterial</c> reads
/// it) to the renderer's description.</summary>
/// <remarks>The texture slots are paths the loader resolves on its own, into <see cref="PbrKtx2Textures"/>. A document written
/// before a field existed maps to the description's default for it, so it draws as it did; an extension none of whose keys the
/// document holds is one the material does not use.</remarks>
public static class PbrMaterialDocument
{
    /// <summary>The procedural recipes <c>MaterialKind</c> names, by the number <c>Common/procedural.slang</c> knows them by.</summary>
    private static readonly string[] s_kinds = ["", "lava", "marble", "jade", "ice", "molten_metal", "obsidian", "gem", "amber", "nebula"];

    /// <exception cref="FormatException">The document names an alpha mode or a procedural recipe this renderer does not have.</exception>
    public static PbrMaterialDesc Describe(LevelMaterialData document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return new PbrMaterialDesc
        {
            Name = document.Name,
            DoubleSided = document.DoubleSided,
            BaseColorFactor = document.BaseColorFactor.ToVector4(),
            MetallicFactor = document.MetallicFactor,
            RoughnessFactor = document.RoughnessFactor,
            EmissiveFactor = Rgb(document.EmissiveFactor),
            NormalScale = document.NormalScale,
            OcclusionStrength = document.OcclusionStrength,
            TransmissionFactor = document.TransmissionFactor,
            AlphaMode = AlphaMode(document.AlphaMode),
            AlphaCutoff = document.AlphaCutoff,
            BaseColorUvTransform = UvTransform(document.BaseColorUvOffset, document.BaseColorUvScale, document.BaseColorUvRotation),
            MetallicRoughnessUvTransform = UvTransform(document.MetallicRoughnessUvOffset, document.MetallicRoughnessUvScale,
                document.MetallicRoughnessUvRotation),
            NormalUvTransform = UvTransform(document.NormalUvOffset, document.NormalUvScale, document.NormalUvRotation),
            OcclusionUvTransform = UvTransform(document.OcclusionUvOffset, document.OcclusionUvScale, document.OcclusionUvRotation),
            EmissiveUvTransform = UvTransform(document.EmissiveUvOffset, document.EmissiveUvScale, document.EmissiveUvRotation),
            Clearcoat = document.ClearcoatFactor is null && document.ClearcoatRoughnessFactor is null && document.ClearcoatNormalScale is null
                && document.ClearcoatTexture is null && document.ClearcoatNormalTexture is null
                ? null
                : new PbrClearcoat
                {
                    Factor = document.ClearcoatFactor ?? 0f,
                    RoughnessFactor = document.ClearcoatRoughnessFactor ?? 0f,
                    NormalScale = document.ClearcoatNormalScale ?? 1f,
                    UvTransform = UvTransform(document.ClearcoatUvOffset, document.ClearcoatUvScale, document.ClearcoatUvRotation),
                    NormalUvTransform = UvTransform(document.ClearcoatNormalUvOffset, document.ClearcoatNormalUvScale,
                        document.ClearcoatNormalUvRotation),
                },
            Sheen = document.SheenColorFactor is null && document.SheenRoughnessFactor is null && document.SheenColorTexture is null
                ? null
                : new PbrSheen
                {
                    ColorFactor = Vector3Or(document.SheenColorFactor, Vector3.Zero),
                    RoughnessFactor = document.SheenRoughnessFactor ?? 0f,
                    UvTransform = UvTransform(document.SheenUvOffset, document.SheenUvScale, document.SheenUvRotation),
                },
            Anisotropy = document.AnisotropyStrength is null && document.AnisotropyRotation is null && document.AnisotropyTexture is null
                ? null
                : new PbrAnisotropy
                {
                    Strength = document.AnisotropyStrength ?? 0f,
                    Rotation = document.AnisotropyRotation ?? 0f,
                    UvTransform = UvTransform(document.AnisotropyUvOffset, document.AnisotropyUvScale, document.AnisotropyUvRotation),
                },
            Specular = document.SpecularFactor is null && document.SpecularColorFactor is null && document.SpecularColorTexture is null
                ? null
                : new PbrSpecular
                {
                    Factor = document.SpecularFactor ?? 1f,
                    ColorFactor = Vector3Or(document.SpecularColorFactor, Vector3.One),
                    UvTransform = UvTransform(document.SpecularUvOffset, document.SpecularUvScale, document.SpecularUvRotation),
                },
            Ior = document.Ior,
            Iridescence = document.IridescenceFactor is null && document.IridescenceIor is null
                && document.IridescenceThicknessMinimum is null && document.IridescenceThicknessMaximum is null && document.IridescenceTexture is null
                ? null
                : new PbrIridescence
                {
                    Factor = document.IridescenceFactor ?? 0f,
                    Ior = document.IridescenceIor ?? 1.3f,
                    ThicknessMinimum = document.IridescenceThicknessMinimum ?? 100f,
                    ThicknessMaximum = document.IridescenceThicknessMaximum ?? 400f,
                    UvTransform = UvTransform(document.IridescenceUvOffset, document.IridescenceUvScale, document.IridescenceUvRotation),
                },
            DiffuseTransmission = document.DiffuseTransmissionFactor is null && document.DiffuseTransmissionColorFactor is null
                && document.DiffuseTransmissionColorTexture is null
                ? null
                : new PbrDiffuseTransmission
                {
                    Factor = document.DiffuseTransmissionFactor ?? 0f,
                    ColorFactor = Vector3Or(document.DiffuseTransmissionColorFactor, Vector3.One),
                    UvTransform = UvTransform(document.DiffuseTransmissionUvOffset, document.DiffuseTransmissionUvScale,
                        document.DiffuseTransmissionUvRotation),
                },
            TransmissionUvTransform = UvTransform(document.TransmissionUvOffset, document.TransmissionUvScale, document.TransmissionUvRotation),
            Detail = Detail(document),
            Height = Height(document),
            Triplanar = document.Triplanar
                ? new PbrTriplanar
                {
                    Scale = document.TriplanarScale ?? s_triplanar.Scale,
                    Sharpness = document.TriplanarSharpness ?? s_triplanar.Sharpness,
                }
                : null,
            ProcKind = ProcKind(document.MaterialKind),
            ProcNoiseScale = document.NoiseScale,
            ProcFlowSpeed = document.FlowSpeed,
            ProcEmissiveStrength = document.EmissiveStrength,
            ProcColorA = Rgb(document.ColorA),
            ProcColorB = Rgb(document.ColorB),
        };
    }

    // The features' defaults are the description's, for a key absent beside one that is present.
    private static readonly PbrDetail s_detail = new();
    private static readonly PbrHeight s_height = new();
    private static readonly PbrTriplanar s_triplanar = new();

    private static PbrDetail? Detail(LevelMaterialData document) =>
        document.DetailColorTexture is null && document.DetailNormalTexture is null
        && document.DetailColorStrength is null && document.DetailNormalStrength is null
            ? null
            : new PbrDetail
            {
                ColorStrength = document.DetailColorStrength ?? s_detail.ColorStrength,
                NormalStrength = document.DetailNormalStrength ?? s_detail.NormalStrength,
                UvTransform = UvTransform(document.DetailUvOffset, document.DetailUvScale, document.DetailUvRotation),
            };

    private static PbrHeight? Height(LevelMaterialData document) =>
        document.HeightTexture is null && document.HeightScale is null && document.HeightSteps is null
            ? null
            : new PbrHeight
            {
                Scale = document.HeightScale ?? s_height.Scale,
                Steps = document.HeightSteps ?? s_height.Steps,
                UvTransform = UvTransform(document.HeightUvOffset, document.HeightUvScale, document.HeightUvRotation),
            };

    private static Vector3 Rgb(Color32 color) => new(color.R, color.G, color.B);

    private static PbrAlphaMode AlphaMode(string mode) =>
        Enum.TryParse<PbrAlphaMode>(mode, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed)
            ? parsed
            : throw new FormatException($"Material alpha mode '{mode}' is none of Opaque, Mask and Blend.");

    private static int ProcKind(string kind)
    {
        var index = Array.FindIndex(s_kinds, name => string.Equals(name, kind, StringComparison.OrdinalIgnoreCase));
        return index >= 0
            ? index
            : throw new FormatException($"Material kind '{kind}' is no procedural recipe this renderer has ({string.Join(", ", s_kinds[1..])}).");
    }

    private static PbrUvTransform UvTransform(float[] offset, float[] scale, float rotation) =>
        new(Vector2Or(offset, Vector2.Zero), Vector2Or(scale, Vector2.One), rotation);

    private static Vector2 Vector2Or(float[]? values, Vector2 fallback) =>
        values is { Length: 2 } v ? new Vector2(v[0], v[1]) : fallback;

    private static Vector3 Vector3Or(float[]? values, Vector3 fallback) =>
        values is { Length: 3 } v ? new Vector3(v[0], v[1], v[2]) : fallback;
}
