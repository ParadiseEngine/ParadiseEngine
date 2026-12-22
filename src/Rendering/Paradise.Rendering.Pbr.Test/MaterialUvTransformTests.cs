using System.Numerics;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>Each of the five stock textures is sampled through its own transform (#571): a transform on one moves
/// that texture and no other.</summary>
/// <remarks>The transform under test collapses its texture onto the centre of one texel (scale 0), where a linear
/// filter returns that texel exactly. The frame must then be the one drawn with that texture replaced by the texel
/// alone, every other texture still varying across the face: a transform that reached another texture, or missed its
/// own, draws something else.</remarks>
public class MaterialUvTransformTests
{
    private const uint Size = 64;

    public enum Slot
    {
        BaseColor,
        MetallicRoughness,
        Normal,
        Occlusion,
        Emissive,
    }

    /// <summary>Texel (1, 1) of the 2x2 textures, the last of their four.</summary>
    private static readonly PbrUvTransform s_ontoLastTexel = new(new Vector2(0.75f, 0.75f), Vector2.Zero, 0f);

    private static readonly byte[] s_baseColor = [230, 60, 40, 255, 40, 200, 60, 255, 50, 80, 220, 255, 240, 240, 240, 255];
    private static readonly byte[] s_metallicRoughness = [0, 60, 0, 255, 0, 200, 255, 255, 0, 120, 128, 255, 0, 250, 30, 255];
    private static readonly byte[] s_normal = [128, 128, 255, 255, 200, 128, 255, 255, 128, 60, 255, 255, 90, 170, 255, 255];
    private static readonly byte[] s_occlusion = [255, 0, 0, 255, 80, 0, 0, 255, 160, 0, 0, 255, 30, 0, 0, 255];
    private static readonly byte[] s_emissive = [0, 0, 0, 255, 120, 0, 0, 255, 0, 0, 120, 255, 60, 60, 0, 255];

    private static CompressedTextureData Texture(TextureFormat format, byte[] texels)
    {
        var width = texels.Length == 4 ? 1 : 2;
        return new CompressedTextureData(texels, width, width, format, 1, 1, 4,
            [new CompressedTextureMipLevel(width, width, 0, texels.Length, width * 4, width, width, width)]);
    }

    private static PbrMaterialTextures Textures(Slot? single = null)
    {
        byte[] Texels(Slot slot, byte[] texels) => slot == single ? texels[12..16] : texels;
        return new PbrMaterialTextures
        {
            BaseColor = Texture(TextureFormat.Rgba8UnormSrgb, Texels(Slot.BaseColor, s_baseColor)),
            MetallicRoughness = Texture(TextureFormat.Rgba8Unorm, Texels(Slot.MetallicRoughness, s_metallicRoughness)),
            Normal = Texture(TextureFormat.Rgba8Unorm, Texels(Slot.Normal, s_normal)),
            Occlusion = Texture(TextureFormat.Rgba8Unorm, Texels(Slot.Occlusion, s_occlusion)),
            Emissive = Texture(TextureFormat.Rgba8UnormSrgb, Texels(Slot.Emissive, s_emissive)),
        };
    }

    private static readonly PbrMaterialDesc s_material = new()
    {
        BaseColorFactor = Vector4.One,
        MetallicFactor = 1f,
        RoughnessFactor = 1f,
        EmissiveFactor = Vector3.One,
    };

    private static PbrMaterialDesc Transformed(Slot slot) => slot switch
    {
        Slot.BaseColor => s_material with { BaseColorUvTransform = s_ontoLastTexel },
        Slot.MetallicRoughness => s_material with { MetallicRoughnessUvTransform = s_ontoLastTexel },
        Slot.Normal => s_material with { NormalUvTransform = s_ontoLastTexel },
        Slot.Occlusion => s_material with { OcclusionUvTransform = s_ontoLastTexel },
        Slot.Emissive => s_material with { EmissiveUvTransform = s_ontoLastTexel },
        _ => throw new ArgumentOutOfRangeException(nameof(slot)),
    };

    private static byte[] Render(IReadbackRenderer backend, PbrMaterialDesc desc, PbrMaterialTextures textures)
    {
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var material = pbr.Materials.AddMaterial(desc, textures);
        var (vertices, indices) = Procedural.UnitCube();
        var eye = new Vector3(1.6f, 1.4f, 2.2f);
        var scene = new PbrScene
        {
            Camera = new PbrCamera
            {
                View = PbrMath.LookAt(eye, Vector3.Zero, Vector3.UnitY),
                Projection = PbrMath.Perspective(MathF.PI / 3f, 1f, 0.1f, 100f),
                Position = eye,
            },
        };
        scene.Lights.Add(new PbrLight
        {
            Direction = Vector3.Normalize(new Vector3(0.3f, 1f, 0.6f)),
            Color = Vector3.One,
            Intensity = 2f,
        });
        scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, material)]) });
        for (var i = 0; i < 2; i++) pbr.RenderFrame(scene);
        return (byte[])backend.ReadbackColor(out _, out _).Clone();
    }

    [Test]
    [Arguments(Slot.BaseColor)]
    [Arguments(Slot.MetallicRoughness)]
    [Arguments(Slot.Normal)]
    [Arguments(Slot.Occlusion)]
    [Arguments(Slot.Emissive)]
    public async Task a_texture_transform_moves_its_texture_and_no_other(Slot slot)
    {
        IReadbackRenderer backend;
        try
        {
            backend = TestBackend.CreateHeadless(Size, Size);
        }
        catch (Exception ex) when (ex is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter available: {ex.Message}");
            return;
        }

        using (backend)
        {
            var untransformed = Render(backend, s_material, Textures());
            var transformed = Render(backend, Transformed(slot), Textures());
            var thatTexelAlone = Render(backend, s_material, Textures(slot));

            await Assert.That(transformed.AsSpan().SequenceEqual(thatTexelAlone)).IsTrue();
            await Assert.That(transformed.AsSpan().SequenceEqual(untransformed)).IsFalse();
        }
    }

    /// <summary>The block holds each transform as the matrix it composes to, the identity exactly, and a material that sets
    /// none draws through identities.</summary>
    [Test]
    public async Task the_block_holds_each_texture_transform_as_its_matrix()
    {
        var transform = new PbrUvTransform(new Vector2(0.25f, -0.5f), new Vector2(2f, 3f), MathF.PI / 2f);
        var uniforms = MaterialResourceCache.Uniforms(s_material with
        {
            MetallicRoughnessUvTransform = transform,
            EmissiveUvTransform = PbrUvTransform.Identity with { Offset = new Vector2(0.5f, 0f) },
        });

        var identity = new UvTransformGpu { U = new Vector4(1, 0, 0, 0), V = new Vector4(0, 1, 0, 0) };
        await Assert.That(uniforms.BaseColorUv).IsEqualTo(identity);
        await Assert.That(uniforms.NormalUv).IsEqualTo(identity);
        await Assert.That(uniforms.OcclusionUv).IsEqualTo(identity);
        await Assert.That(uniforms.EmissiveUv).IsEqualTo(identity with { U = new Vector4(1, 0, 0.5f, 0) });

        // Scaled, rotated a quarter turn, then offset: (1, 0) goes to (0, -2) + offset, (0, 1) to (3, 0) + offset.
        var m = transform.ToMatrix();
        await Assert.That(uniforms.MetallicRoughnessUv).IsEqualTo(new UvTransformGpu
        {
            U = new Vector4(m.M11, m.M21, m.M31, 0),
            V = new Vector4(m.M12, m.M22, m.M32, 0),
        });
        var x = Vector2.Transform(Vector2.UnitX, m);
        var y = Vector2.Transform(Vector2.UnitY, m);
        await Assert.That(Vector2.Distance(x, new Vector2(0.25f, -2.5f))).IsLessThan(1e-6f);
        await Assert.That(Vector2.Distance(y, new Vector2(3.25f, -0.5f))).IsLessThan(1e-6f);
    }

    /// <summary>The extensions' factors reach the block under their names, with glTF's defaults and a clear bit for an
    /// extension the material does not use; the values that rode in spare lanes have names of their own.</summary>
    [Test]
    public async Task the_block_holds_the_extensions_factors_and_the_named_lanes()
    {
        var none = MaterialResourceCache.Uniforms(new PbrMaterialDesc());
        await Assert.That(none.Extensions).IsEqualTo(0u);
        await Assert.That(none.Ior).IsEqualTo(1.5f);
        await Assert.That(none.SpecularFactor).IsEqualTo(1f);
        await Assert.That(none.SpecularColorFactor).IsEqualTo(Vector3.One);
        await Assert.That(none.ClearcoatNormalScale).IsEqualTo(1f);
        await Assert.That(none.IridescenceIor).IsEqualTo(1.3f);
        await Assert.That(none.IridescenceThicknessMinimum).IsEqualTo(100f);
        await Assert.That(none.IridescenceThicknessMaximum).IsEqualTo(400f);
        await Assert.That(none.SheenColorFactor).IsEqualTo(Vector3.Zero);
        await Assert.That(none.AlphaMasked).IsEqualTo(0u);
        await Assert.That(none.AlphaCutoff).IsEqualTo(0.5f);

        var all = MaterialResourceCache.Uniforms(new PbrMaterialDesc
        {
            AlphaMode = PbrAlphaMode.Mask,
            AlphaCutoff = 0.3f,
            TransmissionFactor = 0.25f,
            EmissiveFactor = new Vector3(1, 2, 3),
            Clearcoat = new PbrClearcoat { Factor = 0.9f, RoughnessFactor = 0.2f, NormalScale = 0.7f },
            Sheen = new PbrSheen { ColorFactor = new Vector3(0.1f, 0.2f, 0.3f), RoughnessFactor = 0.4f },
            Anisotropy = new PbrAnisotropy { Strength = 0.6f, Rotation = 1.2f },
            Specular = new PbrSpecular { Factor = 0.5f, ColorFactor = new Vector3(0.9f, 0.8f, 0.7f) },
            Ior = 1.33f,
            Iridescence = new PbrIridescence { Factor = 0.8f, Ior = 1.8f, ThicknessMinimum = 200f, ThicknessMaximum = 600f },
        });
        await Assert.That(all.Extensions).IsEqualTo(63u);
        await Assert.That(all.AlphaMasked).IsEqualTo(1u);
        await Assert.That(all.AlphaCutoff).IsEqualTo(0.3f);
        await Assert.That(all.TransmissionFactor).IsEqualTo(0.25f);
        await Assert.That(all.EmissiveFactor).IsEqualTo(new Vector3(1, 2, 3));
        await Assert.That((all.ClearcoatFactor, all.ClearcoatRoughnessFactor, all.ClearcoatNormalScale)).IsEqualTo((0.9f, 0.2f, 0.7f));
        await Assert.That((all.SheenColorFactor, all.SheenRoughnessFactor)).IsEqualTo((new Vector3(0.1f, 0.2f, 0.3f), 0.4f));
        await Assert.That((all.AnisotropyStrength, all.AnisotropyRotation)).IsEqualTo((0.6f, 1.2f));
        await Assert.That((all.SpecularFactor, all.SpecularColorFactor)).IsEqualTo((0.5f, new Vector3(0.9f, 0.8f, 0.7f)));
        await Assert.That(all.Ior).IsEqualTo(1.33f);
        await Assert.That((all.IridescenceFactor, all.IridescenceIor, all.IridescenceThicknessMinimum, all.IridescenceThicknessMaximum))
            .IsEqualTo((0.8f, 1.8f, 200f, 600f));
    }
}
