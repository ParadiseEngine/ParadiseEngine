using System.Numerics;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>The extensions' textures over their factors (#591), in the extended variant.</summary>
public partial class LayeredMaterialTests
{
    /// <summary>The slots from <see cref="PbrMaterialTextures.Clearcoat"/> to <see cref="PbrMaterialTextures.Transmission"/>.</summary>
    private const int ExtensionSlots = 7;
    private const int ClearcoatNormalSlot = 1;
    private const int TransmissionSlot = 6;
    private const int EverySlot = -1;

    /// <summary>Four texels in a row; no channel repeats a value.</summary>
    private static readonly byte[] s_texels = [200, 90, 150, 220, 110, 170, 230, 120, 240, 140, 60, 180, 70, 50, 190, 250];

    private static Vector4 Texel(int texel) =>
        new Vector4(s_texels[texel * 4], s_texels[texel * 4 + 1], s_texels[texel * 4 + 2], s_texels[texel * 4 + 3]) / 255f;

    private static PbrMaterialTextures ExtensionTextures(IEnumerable<int> slots)
    {
        var texture = new CompressedTextureData(s_texels, 4, 1, TextureFormat.Rgba8Unorm, 1, 1, 4,
            [new CompressedTextureMipLevel(4, 1, 0, s_texels.Length, s_texels.Length, 1, 4, 1)]);
        var has = slots.ToHashSet();
        CompressedTextureData? Of(int slot) => has.Contains(slot) ? texture : null;
        return new PbrMaterialTextures
        {
            Clearcoat = Of(0), ClearcoatNormal = Of(1), Sheen = Of(2), Anisotropy = Of(3), Specular = Of(4), Iridescence = Of(5), Transmission = Of(6),
        };
    }

    private static bool SkipWithoutExtended(IReadbackRenderer backend)
    {
        if (backend.MaxSampledTexturesPerShaderStage >= ShaderPrograms.SampledTexturesPerStage(ShaderPrograms.Load("Shaders.pbrExtended"))) return false;
        Skip.Test("The device binds too few textures for the extended variant.");
        return true;
    }

    /// <summary>Every extension at once, so that a channel read into another's field shows.</summary>
    private static readonly PbrMaterialDesc s_everyExtension = s_plain with
    {
        NormalScale = 0f, MetallicFactor = 0.2f, RoughnessFactor = 0.35f, Ior = 1.7f,
        Clearcoat = new PbrClearcoat { Factor = 0.9f, RoughnessFactor = 0.8f, NormalScale = 0.5f },
        Sheen = new PbrSheen { ColorFactor = new Vector3(0.4f, 0.6f, 0.9f), RoughnessFactor = 0.9f },
        Anisotropy = new PbrAnisotropy { Strength = 0.9f, Rotation = 2.2f },
        Specular = new PbrSpecular { Factor = 0.9f, ColorFactor = new Vector3(4f, 2f, 1f) },
        Iridescence = new PbrIridescence { Factor = 0.8f, ThicknessMinimum = 150f, ThicknessMaximum = 600f },
    };

    /// <summary>The material with each slot's transform putting its whole mesh on one texel of its texture.</summary>
    private static PbrMaterialDesc At(PbrMaterialDesc desc, Func<int, int> texelOf)
    {
        PbrUvTransform Of(int slot) => new(new Vector2((texelOf(slot) + 0.5f) / 4f, 0.5f), Vector2.Zero, 0f);
        return desc with
        {
            Clearcoat = desc.Clearcoat! with { UvTransform = Of(0), NormalUvTransform = Of(1) },
            Sheen = desc.Sheen! with { UvTransform = Of(2) },
            Anisotropy = desc.Anisotropy! with { UvTransform = Of(3) },
            Specular = desc.Specular! with { UvTransform = Of(4) },
            Iridescence = desc.Iridescence! with { UvTransform = Of(5) },
            TransmissionUvTransform = Of(6),
        };
    }

    /// <summary>The factors that say what <paramref name="slot"/>'s texel does, as its extension defines it.</summary>
    private static PbrMaterialDesc Resolve(PbrMaterialDesc desc, int slot, Vector4 texel)
    {
        var rgb = new Vector3(texel.X, texel.Y, texel.Z);
        return slot switch
        {
            0 => desc with { Clearcoat = desc.Clearcoat! with { Factor = desc.Clearcoat.Factor * texel.X, RoughnessFactor = desc.Clearcoat.RoughnessFactor * texel.Y } },
            2 => desc with { Sheen = desc.Sheen! with { ColorFactor = desc.Sheen.ColorFactor * rgb, RoughnessFactor = desc.Sheen.RoughnessFactor * texel.W } },
            3 => desc with
            {
                Anisotropy = desc.Anisotropy! with
                {
                    Strength = desc.Anisotropy.Strength * texel.Z,
                    Rotation = desc.Anisotropy.Rotation + MathF.Atan2(texel.Y * 2f - 1f, texel.X * 2f - 1f),
                },
            },
            4 => desc with { Specular = desc.Specular! with { ColorFactor = desc.Specular.ColorFactor * rgb, Factor = desc.Specular.Factor * texel.W } },
            5 => desc with
            {
                Iridescence = desc.Iridescence! with
                {
                    Factor = desc.Iridescence.Factor * texel.X,
                    ThicknessMaximum = float.Lerp(desc.Iridescence.ThicknessMinimum, desc.Iridescence.ThicknessMaximum, texel.Y),
                },
            },
            TransmissionSlot => desc with { TransmissionFactor = desc.TransmissionFactor * texel.X },
            _ => desc,
        };
    }

    /// <summary>The coat's normal on a surface facing +Z whose tangent is +X.</summary>
    private static Vector3 CoatNormal(PbrMaterialDesc desc, Vector4 texel)
    {
        var xy = (new Vector2(texel.X, texel.Y) * 2f - Vector2.One) * desc.Clearcoat!.NormalScale;
        return new Vector3(xy, MathF.Sqrt(1f - xy.LengthSquared()));
    }

    /// <summary>A texture's channels scale or replace its own fields and no other, at the texel its own transform puts it on:
    /// the lit pixel is the formula's, evaluated in C# with the factors the texel leaves, and the image that of a material
    /// with those factors and no texture.</summary>
    [Test]
    [Arguments(0)]
    [Arguments(ClearcoatNormalSlot)]
    [Arguments(2)]
    [Arguments(3)]
    [Arguments(4)]
    [Arguments(5)]
    [Arguments(TransmissionSlot)]
    [Arguments(EverySlot)]
    public async Task an_extensions_texture_scales_its_own_fields_and_no_other(int slot)
    {
        var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        using (backend)
        {
            if (SkipWithoutExtended(backend)) return;
            using var rig = new Rig(backend, null);
            int[] slots = slot == EverySlot ? [.. Enumerable.Range(0, ExtensionSlots)] : [slot];
            var textures = ExtensionTextures(slots);
            var factors = slot == TransmissionSlot ? s_everyExtension with { TransmissionFactor = 0.8f } : s_everyExtension;
            var wrong = new List<string>();
            var images = new List<Vector4[]>();
            for (var texel = 0; texel < 4; texel++)
            {
                // Every other slot's transform is a texel on: one that moved this texture would show.
                int TexelOf(int of) => slot == EverySlot ? (texel + of) % 4 : of == slot ? texel : (texel + 1) % 4;
                var expected = slots.Aggregate(factors, (desc, of) => Resolve(desc, of, Texel(TexelOf(of))));
                Vector3? coatNormal = slots.Contains(ClearcoatNormalSlot) ? CoatNormal(factors, Texel(TexelOf(ClearcoatNormalSlot))) : null;
                var material = rig.Material(At(factors, TexelOf), textures: textures);
                await Assert.That(rig.Pbr.Materials.IsExtended(material)).IsTrue();

                // The C# formula has no glass response.
                if (slot != TransmissionSlot)
                {
                    var quad = new PbrInstance { Mesh = Quad(rig, material) };
                    foreach (var viewDegrees in new[] { 0f, 40f })
                    {
                        var (sin, cos) = MathF.SinCos(viewDegrees * MathF.PI / 180f);
                        var v = new Vector3(sin, 0f, cos);
                        foreach (var toLight in new[] { new Vector3(-sin, 0.02f, cos), new Vector3(0.3f, 0.8f, 0.6f) })
                        {
                            var light = new PbrLight { Direction = Vector3.Normalize(toLight), Intensity = 1.5f, Specular = 0.7f };
                            var scene = Dark(v * 3f);
                            scene.Lights.Add(light);
                            scene.Instances.Add(quad);
                            Compare(rig.Render(scene)[Middle], MaterialModels.Shade(expected, Vector3.UnitZ, Vector3.UnitX, v, light, 0f, coatNormal), $"light {toLight}");
                        }
                        var furnace = Furnace(v * 3f);
                        furnace.Instances.Add(quad);
                        Compare(rig.Render(furnace)[Middle], MaterialModels.Shade(expected, Vector3.UnitZ, Vector3.UnitX, v, null, 1f, coatNormal), "environment");

                        void Compare(Vector4 actual, Vector3 formula, string lit)
                        {
                            var error = Vector3.Abs(new Vector3(actual.X, actual.Y, actual.Z) - formula);
                            var allowed = Vector3.Max(formula * 0.01f, new Vector3(1e-3f));
                            if (!(error.X <= allowed.X && error.Y <= allowed.Y && error.Z <= allowed.Z))
                                wrong.Add($"texel {texel} at {viewDegrees} degrees, {lit}: {actual}, expected {formula}");
                        }
                    }
                }

                images.Add(rig.Render(Studio(rig, material)));
                if (coatNormal is null) await AssertSame(rig.Render(Studio(rig, rig.Material(expected))), images[^1]).ConfigureAwait(false);
            }
            await Assert.That(rig.Errors()).IsEmpty();
            await Assert.That(wrong).IsEmpty();
            for (var texel = 1; texel < 4; texel++) await Assert.That(Differing(images[0], images[texel], 5e-3f)).IsGreaterThan(50);
        }
    }

    public enum Extended
    {
        Detail,
        Triplanar,
        Parallax,
        CoatTextures,
        SpecularTexture,
        TransmissionTexture,
    }

    /// <summary>An extended material draws through the narrowest program that shades all it uses, and is drawn as by the one with
    /// every lobe, which a sheen that adds nothing asks for (#609). A specular or a transmission texture scales a factor the
    /// material has without the extension, so it needs a program that reads it.</summary>
    [Test]
    [Arguments(Extended.Detail, PbrMaterialVariant.ExtendedPlain)]
    [Arguments(Extended.Triplanar, PbrMaterialVariant.ExtendedPlain)]
    [Arguments(Extended.Parallax, PbrMaterialVariant.ExtendedPlain)]
    [Arguments(Extended.CoatTextures, PbrMaterialVariant.ExtendedCoated)]
    [Arguments(Extended.SpecularTexture, PbrMaterialVariant.ExtendedCoated)]
    [Arguments(Extended.TransmissionTexture, PbrMaterialVariant.ExtendedCoated)]
    public async Task the_narrowest_extended_program_draws_what_the_one_with_every_lobe_does(Extended use, PbrMaterialVariant narrow)
    {
        var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        using (backend)
        {
            if (SkipWithoutExtended(backend)) return;
            using var rig = new Rig(backend, null);
            var map = ExtensionTextures([0]).Clearcoat;
            var plain = s_plain with { RoughnessFactor = 0.3f, TransmissionFactor = use == Extended.TransmissionTexture ? 0.8f : 0f };
            var (desc, textures) = use switch
            {
                Extended.Detail => (plain with { Detail = new PbrDetail { ColorStrength = 0.6f, NormalStrength = 0.4f } },
                    new PbrMaterialTextures { DetailColor = map, DetailNormal = map }),
                Extended.Triplanar => (plain with { Triplanar = new PbrTriplanar { Scale = 0.7f } }, new PbrMaterialTextures { BaseColor = map }),
                Extended.Parallax => (plain with { Height = new PbrHeight() }, new PbrMaterialTextures { BaseColor = map, Height = map }),
                Extended.CoatTextures => (plain with { Clearcoat = new PbrClearcoat { Factor = 0.9f, RoughnessFactor = 0.5f, NormalScale = 0.5f }, Ior = 1.7f },
                    ExtensionTextures(Enumerable.Range(0, ExtensionSlots))),
                Extended.SpecularTexture => (plain, ExtensionTextures([4])),
                _ => (plain, ExtensionTextures([TransmissionSlot])),
            };
            var material = rig.Material(desc, textures: textures);
            var full = rig.Material(desc with { Sheen = new PbrSheen() }, textures: textures);
            await Assert.That(rig.Pbr.Materials.VariantOf(material)).IsEqualTo(narrow);
            await Assert.That(rig.Pbr.Materials.VariantOf(full)).IsEqualTo(PbrMaterialVariant.Extended);
            var drawn = rig.Render(Studio(rig, material));
            await AssertSame(rig.Render(Studio(rig, full)), drawn).ConfigureAwait(false);
            await Assert.That(Differing(rig.Render(Studio(rig, rig.Material(plain))), drawn, 5e-3f)).IsGreaterThan(50);
            await Assert.That(rig.Errors()).IsEmpty();
        }
    }

    /// <summary>A device at WebGPU's default 16 textures draws the material layered, from its factors.</summary>
    [Test]
    public async Task at_the_default_limit_a_textured_extension_draws_from_its_factors()
    {
        IReadbackRenderer backend;
        try
        {
            backend = TestBackend.CreateHeadlessWithTextureLimit(16, Size, Size);
        }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No GPU adapter: {error.Message}");
            return;
        }
        using (backend)
        {
            using var rig = new Rig(backend, null);
            var textured = rig.Material(s_everyExtension, textures: ExtensionTextures(Enumerable.Range(0, ExtensionSlots)));
            await Assert.That(rig.Pbr.Materials.VariantOf(textured)).IsEqualTo(PbrMaterialVariant.Layered);
            var expected = rig.Render(Studio(rig, rig.Material(s_everyExtension)));
            await AssertSame(expected, rig.Render(Studio(rig, textured))).ConfigureAwait(false);
            await Assert.That(rig.Errors()).IsEmpty();
        }
    }
}
