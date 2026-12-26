using System.Numerics;
using Paradise.Export.Data;
using Paradise.Export.Serialization;
using Paradise.Rendering.Pbr;
using Paradise.Runtime.Pbr;

namespace Paradise.Runtime.Test;

/// <summary>A built material document maps to the renderer's description (#571).</summary>
public class PbrMaterialDocumentTests
{
    /// <summary>A document written before the texture transforms and the extensions describes the material it did: identities,
    /// no extension, the description's defaults.</summary>
    [Test]
    public async Task a_document_without_the_new_fields_describes_what_it_did()
    {
        var material = PbrMaterialDocument.Describe(ExportDocumentReader.ReadMaterial("""
            Name = "wall"
            MetallicFactor = 0.25
            RoughnessFactor = 0.75
            AlphaMode = "Opaque"
            DoubleSided = false
            BaseColorUvOffset = [0.5, 0.0]
            BaseColorUvScale = [2.0, 2.0]
            BaseColorUvRotation = 0.0
            BaseColorFactor = "#FF8000FF"
            """));

        await Assert.That(material.Name).IsEqualTo("wall");
        await Assert.That(material.MetallicFactor).IsEqualTo(0.25f);
        await Assert.That(material.RoughnessFactor).IsEqualTo(0.75f);
        await Assert.That(material.DoubleSided).IsFalse();
        await Assert.That(material.BaseColorFactor).IsEqualTo(new Vector4(1f, 128f / 255f, 0f, 1f));
        await Assert.That(material.BaseColorUvTransform).IsEqualTo(new PbrUvTransform(new Vector2(0.5f, 0f), new Vector2(2f, 2f), 0f));
        await Assert.That(material.AlphaCutoff).IsEqualTo(0.5f);
        await Assert.That(material.Extensions).IsEqualTo(PbrMaterialExtensions.None);
        await Assert.That(material.Ior).IsNull();
        await Assert.That(material.TransmissionFactor).IsEqualTo(0f);
        await Assert.That(material.TransmissionUvTransform).IsEqualTo(PbrUvTransform.Identity);
        await Assert.That(material.Detail).IsNull();
        await Assert.That(material.Height).IsNull();
        await Assert.That(material.Triplanar).IsNull();
        foreach (var transform in new[]
        {
            material.MetallicRoughnessUvTransform, material.NormalUvTransform, material.OcclusionUvTransform, material.EmissiveUvTransform,
        })
            await Assert.That(transform).IsEqualTo(PbrUvTransform.Identity);
    }

    /// <summary>One key of an extension is enough to use it: the others take glTF's defaults.</summary>
    [Test]
    public async Task an_extension_with_some_of_its_keys_takes_gltf_defaults_for_the_rest()
    {
        var material = PbrMaterialDocument.Describe(new LevelMaterialData
        {
            ClearcoatFactor = 0.5f,
            SpecularColorFactor = [0.5f, 0.25f, 1f],
            IridescenceThicknessMaximum = 500f,
            SheenRoughnessFactor = 0.3f,
            DiffuseTransmissionFactor = 0.6f,
        });

        await Assert.That(material.Clearcoat).IsEqualTo(new PbrClearcoat { Factor = 0.5f });
        await Assert.That(material.Specular).IsEqualTo(new PbrSpecular { ColorFactor = new Vector3(0.5f, 0.25f, 1f) });
        await Assert.That(material.Iridescence).IsEqualTo(new PbrIridescence { ThicknessMaximum = 500f });
        await Assert.That(material.Sheen).IsEqualTo(new PbrSheen { RoughnessFactor = 0.3f });
        await Assert.That(material.DiffuseTransmission).IsEqualTo(new PbrDiffuseTransmission { Factor = 0.6f });
        await Assert.That(material.Anisotropy).IsNull();
        await Assert.That(material.Extensions).IsEqualTo(PbrMaterialExtensions.Clearcoat | PbrMaterialExtensions.Specular
            | PbrMaterialExtensions.Iridescence | PbrMaterialExtensions.Sheen | PbrMaterialExtensions.DiffuseTransmission);

        // Its texture alone is enough too, with glTF's factor of 0 until the document sets one.
        var textured = PbrMaterialDocument.Describe(new LevelMaterialData
        {
            DiffuseTransmissionColorTexture = "leaf.diffusetransmission.packed.ktx2", DiffuseTransmissionUvOffset = [0.5f, 0.25f],
        });
        await Assert.That(textured.DiffuseTransmission).IsEqualTo(new PbrDiffuseTransmission
        {
            UvTransform = new PbrUvTransform(new Vector2(0.5f, 0.25f), Vector2.One, 0f),
        });
    }

    [Test]
    public async Task a_procedural_recipe_maps_to_the_number_the_shader_knows_it_by()
    {
        var lava = PbrMaterialDocument.Describe(new LevelMaterialData { MaterialKind = "lava", EmissiveStrength = 4f, NoiseScale = 2f, FlowSpeed = 0.5f });
        await Assert.That((lava.ProcKind, lava.ProcEmissiveStrength, lava.ProcNoiseScale, lava.ProcFlowSpeed)).IsEqualTo((1, 4f, 2f, 0.5f));
        await Assert.That(PbrMaterialDocument.Describe(new LevelMaterialData { MaterialKind = "nebula" }).ProcKind).IsEqualTo(9);
        await Assert.That(PbrMaterialDocument.Describe(new LevelMaterialData()).ProcKind).IsEqualTo(0);
    }

    [Test]
    public async Task an_unknown_alpha_mode_or_recipe_is_refused_by_name()
    {
        await Assert.That(() => PbrMaterialDocument.Describe(new LevelMaterialData { AlphaMode = "Dither" }))
            .Throws<FormatException>().WithMessageContaining("'Dither'");
        await Assert.That(() => PbrMaterialDocument.Describe(new LevelMaterialData { MaterialKind = "plasma" }))
            .Throws<FormatException>().WithMessageContaining("'plasma'");
    }
}
