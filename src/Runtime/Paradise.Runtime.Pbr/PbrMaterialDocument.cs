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
                ? null
                : new PbrClearcoat
                {
                    Factor = document.ClearcoatFactor ?? 0f,
                    RoughnessFactor = document.ClearcoatRoughnessFactor ?? 0f,
                    NormalScale = document.ClearcoatNormalScale ?? 1f,
                },
            Sheen = document.SheenColorFactor is null && document.SheenRoughnessFactor is null
                ? null
                : new PbrSheen
                {
                    ColorFactor = Vector3Or(document.SheenColorFactor, Vector3.Zero),
                    RoughnessFactor = document.SheenRoughnessFactor ?? 0f,
                },
            Anisotropy = document.AnisotropyStrength is null && document.AnisotropyRotation is null
                ? null
                : new PbrAnisotropy { Strength = document.AnisotropyStrength ?? 0f, Rotation = document.AnisotropyRotation ?? 0f },
            Specular = document.SpecularFactor is null && document.SpecularColorFactor is null
                ? null
                : new PbrSpecular
                {
                    Factor = document.SpecularFactor ?? 1f,
                    ColorFactor = Vector3Or(document.SpecularColorFactor, Vector3.One),
                },
            Ior = document.Ior,
            Iridescence = document.IridescenceFactor is null && document.IridescenceIor is null
                && document.IridescenceThicknessMinimum is null && document.IridescenceThicknessMaximum is null
                ? null
                : new PbrIridescence
                {
                    Factor = document.IridescenceFactor ?? 0f,
                    Ior = document.IridescenceIor ?? 1.3f,
                    ThicknessMinimum = document.IridescenceThicknessMinimum ?? 100f,
                    ThicknessMaximum = document.IridescenceThicknessMaximum ?? 400f,
                },
            ProcKind = ProcKind(document.MaterialKind),
            ProcNoiseScale = document.NoiseScale,
            ProcFlowSpeed = document.FlowSpeed,
            ProcEmissiveStrength = document.EmissiveStrength,
            ProcColorA = Rgb(document.ColorA),
            ProcColorB = Rgb(document.ColorB),
        };
    }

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
