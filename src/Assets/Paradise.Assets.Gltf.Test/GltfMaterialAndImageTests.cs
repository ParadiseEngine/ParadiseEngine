using TUnit.Assertions.Enums;
using System.IO;
using System.Numerics;
using System.Text.Json.Nodes;

namespace Paradise.Assets.Gltf.Test;

public class GltfMaterialAndImageTests
{
    private static readonly byte[] PngMagicBytes = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];
    private static readonly byte[] Ktx2MagicBytes = [0xAB, 0x4B, 0x54, 0x58, 0x20, 0x32, 0x30, 0xBB, 0x0D, 0x0A, 0x1A, 0x0A, 9, 9];
    private static readonly byte[] JpegMagicBytes = [0xFF, 0xD8, 0xFF, 0xE0, 4, 4];

    private static GlbTestBuilder AssetWithMaterial(JsonObject material, out int materialIndex)
    {
        var b = new GlbTestBuilder();
        var position = b.AddFloatAccessor([0, 0, 0, 1, 0, 0, 0, 1, 0], "VEC3");
        materialIndex = b.AddMaterial(material);
        var mesh = b.AddMesh(GlbTestBuilder.Primitive(position, material: materialIndex));
        b.SetSceneRoots(b.AddNode(mesh: mesh));
        return b;
    }

    private static byte[] Ktx2Payload(byte tail)
    {
        var bytes = new byte[Ktx2MagicBytes.Length + 4];
        Ktx2MagicBytes.CopyTo(bytes, 0);
        bytes[^1] = tail;
        return bytes;
    }

    [Test]
    public async Task full_metallic_roughness_material_round_trips()
    {
        var b = new GlbTestBuilder();
        var position = b.AddFloatAccessor([0, 0, 0, 1, 0, 0, 0, 1, 0], "VEC3");
        var baseImage = b.AddImage(Ktx2Payload(1));
        var ktxImage = b.AddImage(Ktx2Payload(2));
        var baseTexture = b.AddTexture(source: baseImage);
        // basisu source wins over the base source.
        var normalTexture = b.AddTexture(source: baseImage, basisuSource: ktxImage);

        var material = new JsonObject
        {
            ["name"] = "crate",
            ["pbrMetallicRoughness"] = new JsonObject
            {
                ["baseColorFactor"] = new JsonArray { 0.1, 0.2, 0.3, 0.9 },
                ["baseColorTexture"] = new JsonObject
                {
                    ["index"] = baseTexture,
                    ["extensions"] = new JsonObject
                    {
                        ["KHR_texture_transform"] = new JsonObject
                        {
                            ["offset"] = new JsonArray { 0.25, 0.5 },
                            ["scale"] = new JsonArray { 2.0, 3.0 },
                            ["rotation"] = 0.5,
                        },
                    },
                },
                ["metallicFactor"] = 0.75,
                ["roughnessFactor"] = 0.4,
                ["metallicRoughnessTexture"] = new JsonObject { ["index"] = baseTexture },
            },
            ["normalTexture"] = new JsonObject { ["index"] = normalTexture, ["scale"] = 0.8 },
            ["occlusionTexture"] = new JsonObject { ["index"] = baseTexture, ["strength"] = 0.6 },
            ["emissiveTexture"] = new JsonObject { ["index"] = baseTexture },
            ["emissiveFactor"] = new JsonArray { 1.0, 0.5, 0.25 },
            ["alphaMode"] = "MASK",
            ["alphaCutoff"] = 0.33,
            ["doubleSided"] = true,
            ["extensions"] = new JsonObject
            {
                ["KHR_materials_transmission"] = new JsonObject { ["transmissionFactor"] = 0.9 },
            },
        };
        var materialIndex = b.AddMaterial(material);
        var mesh = b.AddMesh(GlbTestBuilder.Primitive(position, material: materialIndex));
        b.SetSceneRoots(b.AddNode(mesh: mesh));

        var asset = GltfSceneReader.Read(b.Build());
        var m = asset.Materials[materialIndex];

        await Assert.That(m.Name).IsEqualTo("crate");
        await Assert.That(m.BaseColorFactor).IsEqualTo(new Vector4(0.1f, 0.2f, 0.3f, 0.9f));
        await Assert.That(m.MetallicFactor).IsEqualTo(0.75f);
        await Assert.That(m.RoughnessFactor).IsEqualTo(0.4f);
        await Assert.That(m.EmissiveFactor).IsEqualTo(new Vector3(1f, 0.5f, 0.25f));
        await Assert.That(m.NormalScale).IsEqualTo(0.8f);
        await Assert.That(m.OcclusionStrength).IsEqualTo(0.6f);
        await Assert.That(m.TransmissionFactor).IsEqualTo(0.9f);
        await Assert.That(m.AlphaMode).IsEqualTo(GltfAlphaMode.Mask);
        await Assert.That(m.AlphaCutoff).IsEqualTo(0.33f);
        await Assert.That(m.DoubleSided).IsTrue();

        await Assert.That(m.BaseColorImage).IsEqualTo(baseImage);
        await Assert.That(m.MetallicRoughnessImage).IsEqualTo(baseImage);
        await Assert.That(m.NormalImage).IsEqualTo(ktxImage); // basisu indirection resolved
        await Assert.That(m.OcclusionImage).IsEqualTo(baseImage);
        await Assert.That(m.EmissiveImage).IsEqualTo(baseImage);

        await Assert.That(m.BaseColorUvTransform.Offset).IsEqualTo(new Vector2(0.25f, 0.5f));
        await Assert.That(m.BaseColorUvTransform.Scale).IsEqualTo(new Vector2(2f, 3f));
        await Assert.That(m.BaseColorUvTransform.Rotation).IsEqualTo(0.5f);

        await Assert.That(asset.Meshes[0].Primitives[0].MaterialIndex).IsEqualTo(materialIndex);
    }

    private static JsonObject Transformed(int texture, double offset, JsonObject? extra = null)
    {
        var info = extra ?? new JsonObject();
        info["index"] = texture;
        info["extensions"] = new JsonObject
        {
            ["KHR_texture_transform"] = new JsonObject
            {
                ["offset"] = new JsonArray { offset, offset + 0.5 },
                ["scale"] = new JsonArray { 2.0, 4.0 },
                ["rotation"] = offset * 2,
            },
        };
        return info;
    }

    /// <summary>KHR_texture_transform on every texture and the six material extensions' factors (#571).</summary>
    [Test]
    public async Task every_texture_transform_and_the_material_extensions_factors_are_read()
    {
        var b = new GlbTestBuilder();
        var position = b.AddFloatAccessor([0, 0, 0, 1, 0, 0, 0, 1, 0], "VEC3");
        var texture = b.AddTexture(source: b.AddImage(Ktx2Payload(1)));
        var material = new JsonObject
        {
            ["pbrMetallicRoughness"] = new JsonObject
            {
                ["baseColorTexture"] = Transformed(texture, 0.125),
                ["metallicRoughnessTexture"] = Transformed(texture, 0.25),
            },
            ["normalTexture"] = Transformed(texture, 0.375, new JsonObject { ["scale"] = 0.5 }),
            ["occlusionTexture"] = Transformed(texture, 0.5, new JsonObject { ["strength"] = 0.75 }),
            ["emissiveTexture"] = Transformed(texture, 0.625),
            ["extensions"] = new JsonObject
            {
                ["KHR_materials_clearcoat"] = new JsonObject
                {
                    ["clearcoatFactor"] = 0.7,
                    ["clearcoatRoughnessFactor"] = 0.15,
                    ["clearcoatNormalTexture"] = new JsonObject { ["index"] = texture, ["scale"] = 0.65 },
                },
                ["KHR_materials_sheen"] = new JsonObject { ["sheenColorFactor"] = new JsonArray { 0.2, 0.3, 0.4 }, ["sheenRoughnessFactor"] = 0.45 },
                ["KHR_materials_anisotropy"] = new JsonObject { ["anisotropyStrength"] = 0.55, ["anisotropyRotation"] = 1.1 },
                ["KHR_materials_specular"] = new JsonObject { ["specularFactor"] = 0.35, ["specularColorFactor"] = new JsonArray { 0.9, 0.85, 0.8 } },
                ["KHR_materials_ior"] = new JsonObject { ["ior"] = 1.45 },
                ["KHR_materials_iridescence"] = new JsonObject
                {
                    ["iridescenceFactor"] = 0.25,
                    ["iridescenceIor"] = 1.6,
                    ["iridescenceThicknessMinimum"] = 150.0,
                    ["iridescenceThicknessMaximum"] = 450.0,
                },
                ["KHR_materials_diffuse_transmission"] = new JsonObject
                {
                    ["diffuseTransmissionFactor"] = 0.6, ["diffuseTransmissionColorFactor"] = new JsonArray { 0.2, 0.9, 0.4 },
                },
            },
        };
        var materialIndex = b.AddMaterial(material);
        b.SetSceneRoots(b.AddNode(mesh: b.AddMesh(GlbTestBuilder.Primitive(position, material: materialIndex))));

        var m = GltfSceneReader.Read(b.Build()).Materials[materialIndex];

        static GltfUvTransform Expected(float offset) => new(new Vector2(offset, offset + 0.5f), new Vector2(2f, 4f), offset * 2);
        await Assert.That(m.BaseColorUvTransform).IsEqualTo(Expected(0.125f));
        await Assert.That(m.MetallicRoughnessUvTransform).IsEqualTo(Expected(0.25f));
        await Assert.That(m.NormalUvTransform).IsEqualTo(Expected(0.375f));
        await Assert.That(m.OcclusionUvTransform).IsEqualTo(Expected(0.5f));
        await Assert.That(m.EmissiveUvTransform).IsEqualTo(Expected(0.625f));
        await Assert.That(m.NormalScale).IsEqualTo(0.5f);
        await Assert.That(m.OcclusionStrength).IsEqualTo(0.75f);

        await Assert.That(m.Clearcoat).IsEqualTo(new GltfClearcoat(0.7f, 0.15f, 0.65f) { NormalTexture = new GltfTextureUse(0, GltfUvTransform.Identity) });
        await Assert.That(m.Sheen).IsEqualTo(new GltfSheen(new Vector3(0.2f, 0.3f, 0.4f), 0.45f));
        await Assert.That(m.Anisotropy).IsEqualTo(new GltfAnisotropy(0.55f, 1.1f));
        await Assert.That(m.Specular).IsEqualTo(new GltfSpecular(0.35f, new Vector3(0.9f, 0.85f, 0.8f)));
        await Assert.That(m.Ior).IsEqualTo(1.45f);
        await Assert.That(m.Iridescence).IsEqualTo(new GltfIridescence(0.25f, 1.6f, 150f, 450f));
        await Assert.That(m.DiffuseTransmission).IsEqualTo(new GltfDiffuseTransmission(0.6f, new Vector3(0.2f, 0.9f, 0.4f)));
    }

    /// <summary>Every texture of the extensions is read as its image and its own transform (#578).</summary>
    [Test]
    public async Task every_extension_texture_is_read_with_its_image_and_its_transform()
    {
        var b = new GlbTestBuilder();
        var textures = Enumerable.Range(0, 13).Select(i => b.AddTexture(source: b.AddImage(Ktx2Payload((byte)(i + 1))))).ToArray();
        JsonObject Slot(int i) => Transformed(textures[i], i / 16.0);
        static GltfTextureUse Expected(int i) => new(i, new GltfUvTransform(new Vector2(i / 16f, i / 16f + 0.5f), new Vector2(2f, 4f), i / 8f));
        var materialIndex = b.AddMaterial(new JsonObject
        {
            ["extensions"] = new JsonObject
            {
                ["KHR_materials_clearcoat"] = new JsonObject
                {
                    ["clearcoatTexture"] = Slot(0), ["clearcoatRoughnessTexture"] = Slot(1), ["clearcoatNormalTexture"] = Slot(2),
                },
                ["KHR_materials_sheen"] = new JsonObject { ["sheenColorTexture"] = Slot(3), ["sheenRoughnessTexture"] = Slot(4) },
                ["KHR_materials_anisotropy"] = new JsonObject { ["anisotropyTexture"] = Slot(5) },
                ["KHR_materials_specular"] = new JsonObject { ["specularTexture"] = Slot(6), ["specularColorTexture"] = Slot(7) },
                ["KHR_materials_iridescence"] = new JsonObject { ["iridescenceTexture"] = Slot(8), ["iridescenceThicknessTexture"] = Slot(9) },
                ["KHR_materials_transmission"] = new JsonObject { ["transmissionFactor"] = 0.5, ["transmissionTexture"] = Slot(10) },
                ["KHR_materials_diffuse_transmission"] = new JsonObject
                {
                    ["diffuseTransmissionTexture"] = Slot(11), ["diffuseTransmissionColorTexture"] = Slot(12),
                },
            },
        });
        var m = GltfSceneReader.Read(b.Build()).Materials[materialIndex];

        await Assert.That(m.Clearcoat!.Texture).IsEqualTo(Expected(0));
        await Assert.That(m.Clearcoat.RoughnessTexture).IsEqualTo(Expected(1));
        await Assert.That(m.Clearcoat.NormalTexture).IsEqualTo(Expected(2));
        await Assert.That(m.Sheen!.ColorTexture).IsEqualTo(Expected(3));
        await Assert.That(m.Sheen.RoughnessTexture).IsEqualTo(Expected(4));
        await Assert.That(m.Anisotropy!.Texture).IsEqualTo(Expected(5));
        await Assert.That(m.Specular!.Texture).IsEqualTo(Expected(6));
        await Assert.That(m.Specular.ColorTexture).IsEqualTo(Expected(7));
        await Assert.That(m.Iridescence!.Texture).IsEqualTo(Expected(8));
        await Assert.That(m.Iridescence.ThicknessTexture).IsEqualTo(Expected(9));
        await Assert.That(m.TransmissionTexture).IsEqualTo(Expected(10));
        await Assert.That(m.DiffuseTransmission!.Texture).IsEqualTo(Expected(11));
        await Assert.That(m.DiffuseTransmission.ColorTexture).IsEqualTo(Expected(12));
    }

    /// <summary>An extension present with none of its properties takes glTF's defaults; one absent stays absent.</summary>
    [Test]
    public async Task an_empty_extension_takes_gltf_defaults_and_an_absent_one_is_null()
    {
        var b = AssetWithMaterial(new JsonObject
        {
            ["extensions"] = new JsonObject
            {
                ["KHR_materials_clearcoat"] = new JsonObject(),
                ["KHR_materials_specular"] = new JsonObject(),
                ["KHR_materials_ior"] = new JsonObject(),
                ["KHR_materials_iridescence"] = new JsonObject(),
                ["KHR_materials_diffuse_transmission"] = new JsonObject(),
            },
        }, out var materialIndex);
        var m = GltfSceneReader.Read(b.Build()).Materials[materialIndex];

        await Assert.That(m.Clearcoat).IsEqualTo(new GltfClearcoat(0f, 0f, 1f));
        await Assert.That(m.Specular).IsEqualTo(new GltfSpecular(1f, Vector3.One));
        await Assert.That(m.Ior).IsEqualTo(1.5f);
        await Assert.That(m.Iridescence).IsEqualTo(new GltfIridescence(0f, 1.3f, 100f, 400f));
        await Assert.That(m.DiffuseTransmission).IsEqualTo(new GltfDiffuseTransmission(0f, Vector3.One));
        await Assert.That(m.Sheen).IsNull();
        await Assert.That(m.Anisotropy).IsNull();
        await Assert.That(m.NormalUvTransform).IsEqualTo(GltfUvTransform.Identity);
    }

    [Test]
    public async Task defaulted_material_uses_gltf_spec_defaults()
    {
        var b = AssetWithMaterial(new JsonObject(), out var materialIndex);
        var m = GltfSceneReader.Read(b.Build()).Materials[materialIndex];

        await Assert.That(m.BaseColorFactor).IsEqualTo(Vector4.One);
        await Assert.That(m.MetallicFactor).IsEqualTo(1f);
        await Assert.That(m.RoughnessFactor).IsEqualTo(1f);
        await Assert.That(m.EmissiveFactor).IsEqualTo(Vector3.Zero);
        await Assert.That(m.AlphaMode).IsEqualTo(GltfAlphaMode.Opaque);
        await Assert.That(m.AlphaCutoff).IsEqualTo(0.5f);
        await Assert.That(m.TransmissionFactor).IsEqualTo(0f);
        await Assert.That(m.BaseColorImage).IsEqualTo(-1);
        await Assert.That(m.NormalImage).IsEqualTo(-1);
        await Assert.That(m.BaseColorUvTransform).IsEqualTo(GltfUvTransform.Identity);
        await Assert.That(m.EmissiveUvTransform).IsEqualTo(GltfUvTransform.Identity);
        await Assert.That(m.Clearcoat).IsNull();
        await Assert.That(m.Ior).IsNull();
        await Assert.That(m.Iridescence).IsNull();
        await Assert.That(m.DiffuseTransmission).IsNull();
    }

    [Test]
    public async Task unknown_alpha_mode_throws()
    {
        var b = AssetWithMaterial(new JsonObject { ["alphaMode"] = "SHINY" }, out _);
        await Assert.That(() => GltfSceneReader.Read(b.Build())).Throws<InvalidDataException>();
    }

    [Test]
    public async Task ktx2_images_load_with_bytes_intact()
    {
        var b = new GlbTestBuilder();
        var position = b.AddFloatAccessor([0, 0, 0, 1, 0, 0, 0, 1, 0], "VEC3");
        // A stale MIME type must not override the payload's KTX2 signature.
        var ktx2 = b.AddImage(Ktx2MagicBytes, mimeType: "image/png");
        var mesh = b.AddMesh(GlbTestBuilder.Primitive(position));
        b.SetSceneRoots(b.AddNode(mesh: mesh));

        var asset = GltfSceneReader.Read(b.Build());
        await Assert.That(asset.Images[ktx2].Bytes).IsEquivalentTo(Ktx2MagicBytes, CollectionOrdering.Matching);
    }

    [Test]
    public async Task non_ktx2_images_are_rejected_naming_the_detected_format()
    {
        // KTX2-only contract: PNG/JPEG in a GLB means the toktx pass didn't run — the reader
        // fails fast instead of shipping a decode path per legacy container.
        foreach (var (bytes, expectedName) in new[]
                 {
                     (PngMagicBytes, "PNG"),
                     (JpegMagicBytes, "JPEG"),
                     (new byte[] { 1, 2, 3, 4 }, "unrecognized"),
                 })
        {
            var b = new GlbTestBuilder();
            var position = b.AddFloatAccessor([0, 0, 0, 1, 0, 0, 0, 1, 0], "VEC3");
            b.AddImage(bytes);
            var mesh = b.AddMesh(GlbTestBuilder.Primitive(position));
            b.SetSceneRoots(b.AddNode(mesh: mesh));
            var glb = b.Build();

            var thrown = false;
            try
            {
                _ = GltfSceneReader.Read(glb);
            }
            catch (NotSupportedException ex)
            {
                thrown = true;
                await Assert.That(ex.Message.Contains(expectedName, StringComparison.Ordinal)).IsTrue();
                await Assert.That(ex.Message.Contains("KTX2", StringComparison.Ordinal)).IsTrue();
            }
            await Assert.That(thrown).IsTrue();
        }
    }

    [Test]
    public async Task external_image_uri_throws()
    {
        var b = new GlbTestBuilder();
        var position = b.AddFloatAccessor([0, 0, 0, 1, 0, 0, 0, 1, 0], "VEC3");
        b.AddExternalImage("textures/crate.png");
        var mesh = b.AddMesh(GlbTestBuilder.Primitive(position));
        b.SetSceneRoots(b.AddNode(mesh: mesh));
        await Assert.That(() => GltfSceneReader.Read(b.Build())).Throws<NotSupportedException>();
    }

    [Test]
    public async Task external_image_uri_loads_ktx2_via_resolver()
    {
        var b = new GlbTestBuilder();
        var position = b.AddFloatAccessor([0, 0, 0, 1, 0, 0, 0, 1, 0], "VEC3");
        b.AddExternalImage("crate_0.ktx2");
        var mesh = b.AddMesh(GlbTestBuilder.Primitive(position));
        b.SetSceneRoots(b.AddNode(mesh: mesh));

        string? requested = null;
        var asset = GltfSceneReader.Read(b.Build(), uri =>
        {
            requested = uri;
            return Ktx2MagicBytes;
        });

        // The resolver is asked for the image's uri, and its (KTX2) bytes populate the image.
        await Assert.That(requested).IsEqualTo("crate_0.ktx2");
        await Assert.That(asset.Images.Length).IsEqualTo(1);
        await Assert.That(asset.Images[0].Bytes).IsEquivalentTo(Ktx2MagicBytes, CollectionOrdering.Matching);
    }

    [Test]
    public async Task external_image_uri_is_percent_decoded_before_resolving()
    {
        var b = new GlbTestBuilder();
        var position = b.AddFloatAccessor([0, 0, 0, 1, 0, 0, 0, 1, 0], "VEC3");
        b.AddExternalImage("crate%200.ktx2");
        var mesh = b.AddMesh(GlbTestBuilder.Primitive(position));
        b.SetSceneRoots(b.AddNode(mesh: mesh));

        string? requested = null;
        GltfSceneReader.Read(b.Build(), uri =>
        {
            requested = uri;
            return Ktx2MagicBytes;
        });

        // The resolver receives the literal file name, not the percent-encoded glTF uri.
        await Assert.That(requested).IsEqualTo("crate 0.ktx2");
    }

    [Test]
    public async Task external_image_resolver_rejects_non_ktx2_bytes()
    {
        var b = new GlbTestBuilder();
        var position = b.AddFloatAccessor([0, 0, 0, 1, 0, 0, 0, 1, 0], "VEC3");
        b.AddExternalImage("crate_0.ktx2");
        var mesh = b.AddMesh(GlbTestBuilder.Primitive(position));
        b.SetSceneRoots(b.AddNode(mesh: mesh));

        // A resolver returning PNG bytes must still be rejected (KTX2-only contract).
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        await Assert.That(() => GltfSceneReader.Read(b.Build(), _ => png)).Throws<NotSupportedException>();
    }

    [Test]
    public async Task image_buffer_view_on_external_buffer_throws()
    {
        // Consistency with the accessor path: an image whose bufferView targets an external
        // buffer must throw, not silently slice the embedded BIN chunk at that offset.
        var b = new GlbTestBuilder();
        var position = b.AddFloatAccessor([0, 0, 0, 1, 0, 0, 0, 1, 0], "VEC3");
        b.ExtraBuffers = [new JsonObject { ["byteLength"] = 64, ["uri"] = "textures/external.bin" }];
        var externalView = b.AddRawBufferView(new JsonObject
        {
            ["buffer"] = 1,
            ["byteOffset"] = 0,
            ["byteLength"] = 14,
        });
        b.AddRawImage(new JsonObject { ["bufferView"] = externalView });
        var mesh = b.AddMesh(GlbTestBuilder.Primitive(position));
        b.SetSceneRoots(b.AddNode(mesh: mesh));
        await Assert.That(() => GltfSceneReader.Read(b.Build())).Throws<NotSupportedException>();
    }

    [Test]
    public async Task texture_index_out_of_range_throws()
    {
        var b = AssetWithMaterial(new JsonObject
        {
            ["pbrMetallicRoughness"] = new JsonObject
            {
                ["baseColorTexture"] = new JsonObject { ["index"] = 3 },
            },
        }, out _);
        await Assert.That(() => GltfSceneReader.Read(b.Build())).Throws<InvalidDataException>();
    }
}
