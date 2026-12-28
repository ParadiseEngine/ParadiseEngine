using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace Paradise.Rendering.Pbr.Test;

/// <summary><c>KHR_materials_diffuse_transmission</c> (#605): the term the stock programs' translucent variants shade with,
/// which variant a material asks for, and what a material without the extension is left with.</summary>
/// <remarks>The pixels held to a number come from a surface whose reflection is off (a specular strength of 0). Its diffuse
/// light is whole whatever the stock model does with the share a reflection takes (#593), so the extension's formula is all
/// of what it returns.</remarks>
public partial class LayeredMaterialTests
{
    private static readonly Vector3 s_leafColor = new(0.7f, 0.35f, 0.15f);

    /// <summary>A leaf: no reflection, and 0.6 of its diffuse light let through, tinted green.</summary>
    private static readonly PbrMaterialDesc s_leaf = new()
    {
        BaseColorFactor = new Vector4(s_leafColor, 1f), RoughnessFactor = 0.5f, NormalScale = 0f, Specular = new PbrSpecular { Factor = 0f },
        DiffuseTransmission = new PbrDiffuseTransmission { Factor = 0.6f, ColorFactor = new Vector3(0.2f, 0.9f, 0.4f) },
    };

    private static readonly string[] s_translucentPrograms =
    [
        "pbrCoatedTranslucent", "pbrInstancedCoatedTranslucent", "pbrLayeredTranslucent", "pbrInstancedLayeredTranslucent",
        "pbrExtendedCoatedTranslucent", "pbrInstancedExtendedCoatedTranslucent", "pbrExtendedTranslucent", "pbrInstancedExtendedTranslucent",
    ];

    private static CompressedTextureData TexelRow() =>
        new(s_texels, 4, 1, TextureFormat.Rgba8Unorm, 1, 1, 4, [new CompressedTextureMipLevel(4, 1, 0, s_texels.Length, s_texels.Length, 1, 4, 1)]);

    private static bool SkipWithoutTranslucentExtended(IReadbackRenderer backend)
    {
        var needed = ShaderPrograms.SampledTexturesPerStage(ShaderPrograms.Load("Shaders.pbrExtendedTranslucent"));
        if (backend.MaxSampledTexturesPerShaderStage >= needed) return false;
        Skip.Test("The device binds too few textures for the translucent extended variants.");
        return true;
    }

    private static bool Within(Vector4 actual, Vector3 expected, float relative = 0.01f)
    {
        var error = Vector3.Abs(new Vector3(actual.X, actual.Y, actual.Z) - expected);
        var allowed = Vector3.Max(expected * relative, new Vector3(1e-3f));
        return error.X <= allowed.X && error.Y <= allowed.Y && error.Z <= allowed.Z;
    }

    /// <summary>The acceptance of #605. A leaf lit from behind shows on its front the diffuse lobe about its flipped normal,
    /// times the factor and the colour, and nothing else; lit from the front it reflects what the factor leaves. A metal's share
    /// has no diffuse light to let through.</summary>
    [Test]
    public async Task a_leaf_lit_from_behind_shows_the_light_on_its_front_by_the_extensions_formula()
    {
        var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        using (backend)
        {
            using var rig = new Rig(backend, null);
            var wrong = new List<string>();
            foreach (var desc in new[] { s_leaf, s_leaf with { MetallicFactor = 0.5f }, s_leaf with { DiffuseTransmission = new PbrDiffuseTransmission { Factor = 1f } } })
            {
                var material = rig.Material(desc);
                await Assert.That(rig.Pbr.Materials.VariantOf(material)).IsEqualTo(PbrMaterialVariant.CoatedTranslucent);
                var quad = new PbrInstance { Mesh = Quad(rig, material) };
                var transmission = desc.DiffuseTransmission!;
                foreach (var viewDegrees in new[] { 0f, 40f, 70f })
                {
                    var (sin, cos) = MathF.SinCos(viewDegrees * MathF.PI / 180f);
                    var v = new Vector3(sin, 0f, cos);
                    foreach (var (toLight, size) in new[]
                    {
                        (new Vector3(0f, 0f, -1f), 0f), (new Vector3(0.3f, 0.2f, -0.8f), 0f), (new Vector3(-0.8f, 0.5f, -0.3f), 0f),
                        (new Vector3(0.9f, 0.1f, -0.05f), 12f), (new Vector3(0.9f, 0.1f, 0.05f), 12f), (new Vector3(0.3f, 0.8f, 0.6f), 0f),
                    })
                    {
                        var light = new PbrLight
                        {
                            Direction = Vector3.Normalize(toLight), Color = new Vector3(1f, 0.9f, 0.7f), Intensity = 1.5f, Specular = 0.7f, Size = size,
                        };
                        var scene = Dark(v * 3f);
                        scene.Lights.Add(light);
                        scene.Instances.Add(quad);
                        var actual = rig.Render(scene)[Middle];

                        // The extension's formula, written out: the two shares of the diffuse lobe, each for its side's cosine.
                        var widened = 1f - MathF.Cos(size * (MathF.PI / 180f));
                        var cosine = Vector3.Dot(Vector3.UnitZ, light.Direction);
                        var radiance = light.Color * light.Intensity * (1f - desc.MetallicFactor);
                        var behind = transmission.ColorFactor * transmission.Factor * radiance * Math.Clamp(widened - cosine, 0f, 1f);
                        var reflected = s_leafColor * (1f - transmission.Factor) * radiance * Math.Clamp(widened + cosine, 0f, 1f);
                        // Only a light behind is held to the number: in front of a part metal there is its reflection too.
                        if (cosine + widened <= 0f || desc.MetallicFactor == 0f)
                        {
                            if (!Within(actual, behind + reflected))
                                wrong.Add($"{desc.DiffuseTransmission}, metallic {desc.MetallicFactor}, at {viewDegrees} degrees, light {toLight}: {actual}, the formula gives {behind + reflected}");
                        }
                        if (!Within(actual, MaterialModels.Shade(desc, Vector3.UnitZ, Vector3.UnitX, v, light, 0f)))
                            wrong.Add($"{desc.DiffuseTransmission}, metallic {desc.MetallicFactor}, at {viewDegrees} degrees, light {toLight}: {actual} is not the C# twin's");
                        if (cosine < -0.1f && desc.MetallicFactor < 1f)
                            await Assert.That(actual.Y).IsGreaterThan(0.01f).Because("a light behind the leaf shows on its front");
                    }
                }
            }
            await Assert.That(rig.Errors()).IsEmpty();
            await Assert.That(wrong).IsEmpty();
        }
    }

    /// <summary>Without the extension the same surface lit from behind is black: the term is the whole of the difference.</summary>
    [Test]
    public async Task a_surface_without_the_extension_lit_from_behind_stays_dark()
    {
        var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        using (backend)
        {
            using var rig = new Rig(backend, null);
            float Render(PbrMaterialDesc desc)
            {
                var scene = Dark(new Vector3(0f, 0f, 3f));
                scene.Lights.Add(new PbrLight { Direction = Vector3.Normalize(new Vector3(0.3f, 0.2f, -0.8f)), Intensity = 2f });
                scene.Instances.Add(new PbrInstance { Mesh = Quad(rig, rig.Material(desc)) });
                return rig.Render(scene)[Middle].Y;
            }

            await Assert.That(Render(s_leaf with { DiffuseTransmission = null })).IsEqualTo(0f);
            await Assert.That(Render(s_leaf with { DiffuseTransmission = new PbrDiffuseTransmission() })).IsEqualTo(0f);
            await Assert.That(Render(s_leaf)).IsGreaterThan(0.5f);
            await Assert.That(rig.Errors()).IsEmpty();
        }
    }

    /// <summary>The light's shadow is read on the light's side of the leaf, as a front that faced the light reads it. The leaf
    /// casts a shadow itself, and is not in it; a wall between the leaf and the light shadows what the leaf would let through.</summary>
    [Test]
    [Arguments(PbrLightType.Directional, false)]
    [Arguments(PbrLightType.Directional, true)]
    [Arguments(PbrLightType.Point, false)]
    [Arguments(PbrLightType.Spot, false)]
    public async Task a_leaf_lit_from_behind_is_shadowed_by_what_stands_between_it_and_the_light_and_not_by_itself(PbrLightType type, bool soft)
    {
        var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        using (backend)
        {
            using var rig = new Rig(backend, null);
            var leaf = rig.Material(s_leaf);
            var wall = rig.Material(s_plain);
            var lamp = new Vector3(0.4f, 0.6f, -2f);
            var light = new PbrLight
            {
                Type = type, Position = lamp, Range = 12f, Intensity = type == PbrLightType.Directional ? 2f : 6f,
                Direction = Vector3.Normalize(type == PbrLightType.Directional ? new Vector3(0.2f, 0.3f, -1f) : lamp),
                CastsShadows = true, SoftShadows = soft,
            };
            Vector4 Render(bool shadows, bool walled)
            {
                var scene = Dark(new Vector3(0f, 0f, 3f));
                scene.Lights.Add(light with { CastsShadows = shadows });
                scene.Instances.Add(new PbrInstance { Mesh = Quad(rig, leaf) });
                if (walled)
                    scene.Instances.Add(new PbrInstance
                    {
                        Mesh = Quad(rig, wall), Model = Matrix4x4.CreateScale(3f) * Matrix4x4.CreateTranslation(0f, 0f, -1f),
                    });
                return rig.Render(scene, 2)[Middle];
            }

            var unshadowed = Render(shadows: false, walled: false);
            var expected = new Vector3(unshadowed.X, unshadowed.Y, unshadowed.Z);
            await Assert.That(expected.Y).IsGreaterThan(0.2f);
            if (type == PbrLightType.Directional)
            {
                var transmission = s_leaf.DiffuseTransmission!;
                var formula = transmission.ColorFactor * transmission.Factor * light.Intensity * -light.Direction.Z;
                await Assert.That(Within(unshadowed, formula)).IsTrue().Because($"{unshadowed} without shadows, the formula gives {formula}");
            }
            var alone = Render(shadows: true, walled: false);
            await Assert.That(Within(alone, expected, 0.03f)).IsTrue().Because($"{alone} with the leaf's own shadow, {expected} without shadows");
            // Without shadows the wall changes nothing; with them the leaf is in its shadow.
            await Assert.That(Within(Render(shadows: false, walled: true), expected)).IsTrue();
            await Assert.That(Render(shadows: true, walled: true).Y).IsLessThan(expected.Y * 0.05f);
            await Assert.That(rig.Errors()).IsEmpty();
        }
    }

    /// <summary>Which side of a leaf a light is on is the leaf's own to say, and not its normal map's. The shadow of a light
    /// behind is read behind, so the leaf's own shadow no longer hides the reflection that a map leaning toward that light would
    /// add; nor does a map leaning away from a light in front let any of that light through.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task a_normal_map_does_not_move_a_light_to_the_other_side_of_a_leaf(bool shadows)
    {
        var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        using (backend)
        {
            using var rig = new Rig(backend, null);
            // One normal everywhere, leaning 64 degrees toward +X: the quad faces +Z with its tangent along +X.
            byte[] texels = [242, 128, 255, 255, 242, 128, 255, 255, 242, 128, 255, 255, 242, 128, 255, 255];
            var map = new CompressedTextureData(texels, 4, 1, TextureFormat.Rgba8Unorm, 1, 1, 4,
                [new CompressedTextureMipLevel(4, 1, 0, texels.Length, texels.Length, 1, 4, 1)]);
            var lean = new Vector2(texels[0], texels[1]) / 255f * 2f - Vector2.One;
            var mapped = new Vector3(lean, MathF.Sqrt(1f - lean.LengthSquared()));
            var desc = s_leaf with { NormalScale = 1f };
            var material = rig.Material(desc, textures: new PbrMaterialTextures { Normal = map });
            await Assert.That(rig.Pbr.Materials.VariantOf(material)).IsEqualTo(PbrMaterialVariant.CoatedTranslucent);
            var quad = new PbrInstance { Mesh = Quad(rig, material) };
            var transmission = desc.DiffuseTransmission!;
            var tolerance = shadows ? 0.03f : 0.01f;
            var wrong = new List<string>();
            // Behind the leaf and toward the map's lean, behind and away from it, and the same two in front.
            foreach (var toLight in new[] { new Vector3(0.8f, 0f, -0.6f), new Vector3(-0.8f, 0f, -0.6f), new Vector3(0.8f, 0f, 0.6f), new Vector3(-0.8f, 0f, 0.6f) })
            {
                var light = new PbrLight { Direction = toLight, Color = new Vector3(1f, 0.9f, 0.7f), Intensity = 1.5f, CastsShadows = shadows };
                var view = new Vector3(0f, 0f, 1f);
                var scene = Dark(view * 3f);
                scene.Lights.Add(light);
                scene.Instances.Add(quad);
                var actual = rig.Render(scene, shadows ? 2 : 1)[Middle];

                // The side is the quad's, the cosine the map's.
                var cosine = Vector3.Dot(mapped, toLight);
                var radiance = light.Color * light.Intensity;
                var expected = toLight.Z < 0f
                    ? transmission.ColorFactor * transmission.Factor * radiance * MathF.Max(-cosine, 0f)
                    : s_leafColor * (1f - transmission.Factor) * radiance * MathF.Max(cosine, 0f);
                if (!Within(actual, expected, tolerance))
                    wrong.Add($"light {toLight}: {actual}, the formula gives {expected}");
                var twin = MaterialModels.Shade(desc, mapped, Vector3.UnitX, view, light, 0f, surfaceNormal: Vector3.UnitZ);
                if (!Within(actual, twin, tolerance))
                    wrong.Add($"light {toLight}: {actual}, the C# twin gives {twin}");
            }
            await Assert.That(rig.Errors()).IsEmpty();
            await Assert.That(wrong).IsEmpty();
        }
    }

    /// <summary>The ambient behind the surface is what it lets through: the hemisphere's ground under a leaf that faces the sky,
    /// and the harmonics about the flipped normal.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task the_ambient_behind_a_translucent_surface_lights_its_front_by_what_it_lets_through(bool harmonics)
    {
        var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        using (backend)
        {
            using var rig = new Rig(backend, null);
            Vector3 sky = new(0.9f, 0.6f, 0.3f), equator = new(0.4f, 0.4f, 0.4f), ground = new(0.1f, 0.3f, 0.8f);
            // E/pi along +Y and -Y of constant, linear and quadratic coefficients: the linear one changes sign with the normal.
            Vector3[] sh = [new(2f, 1.6f, 1.2f), new(0.9f, 0.5f, -0.2f), default, default, default, default, new(0.3f, 0.2f, 0.1f), default, new(-0.2f, 0.1f, 0.3f)];
            Vector3 Harmonic(float y) => Vector3.Max(Vector3.Zero,
                sh[0] * 0.282095f + sh[1] * (0.488603f * y) - sh[6] * 0.315392f - sh[8] * 0.546274f);
            var above = harmonics ? Harmonic(1f) : sky;
            var below = harmonics ? Harmonic(-1f) : ground;

            Vector4 Render(PbrMaterialDesc desc)
            {
                var scene = Dark(new Vector3(0f, 3f, 1.5f));
                scene.Ambient = new PbrAmbient { Sky = sky, Equator = equator, Ground = ground, Sh = harmonics ? sh : null };
                // The quad faces +Y: the sky lights its front and the ground its back.
                scene.Instances.Add(new PbrInstance { Mesh = Quad(rig, rig.Material(desc)), Model = Matrix4x4.CreateRotationX(-MathF.PI / 2f) });
                return rig.Render(scene)[Middle];
            }

            var transmission = s_leaf.DiffuseTransmission!;
            var opaque = Render(s_leaf with { DiffuseTransmission = null });
            await Assert.That(Within(opaque, s_leafColor * above)).IsTrue().Because($"{opaque} without the extension, the ambient gives {s_leafColor * above}");
            var leaf = Render(s_leaf);
            var expected = s_leafColor * (1f - transmission.Factor) * above + transmission.ColorFactor * transmission.Factor * below;
            await Assert.That(Within(leaf, expected)).IsTrue().Because($"{leaf}, the formula gives {expected}");
            var through = Render(s_leaf with { DiffuseTransmission = transmission with { Factor = 1f, ColorFactor = Vector3.One } });
            await Assert.That(Within(through, below)).IsTrue().Because($"{through} with all of it let through, the ambient behind is {below}");
            await Assert.That(rig.Errors()).IsEmpty();
        }
    }

    /// <summary>Inside a probe volume the ambient behind is the probes' along the flipped normal: a leaf that reflects nothing,
    /// before a wall a lamp lights, shows the wall's light on the side that faces away from it.</summary>
    [Test]
    public async Task the_probes_light_a_translucent_surface_from_behind()
    {
        var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        using (backend)
        {
            float Render(bool probes, bool translucent)
            {
                using var rig = new Rig(backend, null);
                var black = new PbrMaterialDesc
                {
                    BaseColorFactor = new Vector4(0f, 0f, 0f, 1f), RoughnessFactor = 1f, NormalScale = 0f, Specular = new PbrSpecular { Factor = 0f },
                    DiffuseTransmission = translucent ? new PbrDiffuseTransmission { Factor = 1f } : null,
                };
                var (vertices, indices) = Procedural.UnitCube();
                var scene = Dark(new Vector3(0f, 0f, 3f));
                scene.Instances.Add(new PbrInstance
                {
                    Mesh = new PbrMesh([rig.Pbr.UploadPrimitive(vertices, indices, rig.Material(black))]),
                    Model = Matrix4x4.CreateScale(0.6f, 0.6f, 0.05f),
                });
                var wall = black with { BaseColorFactor = Vector4.One, DiffuseTransmission = null };
                scene.Instances.Add(new PbrInstance
                {
                    Mesh = new PbrMesh([rig.Pbr.UploadPrimitive(vertices, indices, rig.Material(wall))]),
                    Model = Matrix4x4.CreateScale(6f, 4f, 0.2f) * Matrix4x4.CreateTranslation(0f, 0f, -1.5f),
                });
                // From the camera's side: it lights the wall, and the leaf's front only by what the leaf reflects, which is nothing.
                scene.Lights.Add(new PbrLight { Direction = Vector3.Normalize(new Vector3(0f, 0.3f, 1f)), Intensity = 3f, Specular = 0f });
                // Probes on both sides of the leaf: a volume fitted to the scene would end at its front.
                rig.Pbr.Pipeline.Find<ProbeGiFeature>()!.Settings = new PbrGi
                {
                    Enabled = probes, Volume = new PbrProbeVolume(new Vector3(-3f, -2f, -2.5f), Vector3.One, 7, 5, 6),
                };
                rig.Pbr.BuildTraceGeometry();
                return rig.Render(scene, 12)[Middle].Y;
            }

            var lit = Render(probes: true, translucent: true);
            var unprobed = Render(probes: false, translucent: true);
            var opaque = Render(probes: true, translucent: false);
            await Assert.That(lit).IsGreaterThan(0.02f).Because($"{lit} with the probes, {unprobed} without them, {opaque} without the extension");
            await Assert.That(unprobed).IsLessThan(lit / 20f);
            await Assert.That(opaque).IsLessThan(lit / 20f);
        }
    }

    /// <summary>A surface returns no more than it receives: in a white furnace, what it lets through is what it no longer
    /// reflects. A colour that is the base colour leaves the image as it was, a darker one darkens it, and a white surface
    /// without reflection returns exactly what it receives at any factor.</summary>
    [Test]
    public async Task in_a_white_furnace_a_translucent_surface_returns_no_more_than_the_same_surface_without_the_extension()
    {
        var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        using (backend)
        {
            using var rig = new Rig(backend, null);
            var (vertices, indices) = Sphere();
            Vector4[] Render(PbrMaterialDesc desc)
            {
                var scene = Furnace(new Vector3(0f, 0f, 3f));
                scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([rig.Pbr.UploadPrimitive(vertices, indices, rig.Material(desc))]) });
                return rig.Render(scene);
            }

            const float slack = 0.005f; // the scene target's precision and the BRDF table's
            static float Most(Vector4 c) => MathF.Max(c.X, MathF.Max(c.Y, c.Z));
            foreach (var roughness in new[] { 0.04f, 0.5f, 1f })
            {
                foreach (var under in new[]
                {
                    new PbrMaterialDesc { BaseColorFactor = Vector4.One, RoughnessFactor = roughness },
                    s_plain with { RoughnessFactor = roughness, MetallicFactor = 0.3f },
                    s_plain with { RoughnessFactor = roughness, Sheen = new PbrSheen { ColorFactor = new Vector3(0.5f), RoughnessFactor = 0.5f } },
                })
                {
                    var bare = Render(under);
                    var color = new Vector3(under.BaseColorFactor.X, under.BaseColorFactor.Y, under.BaseColorFactor.Z);
                    foreach (var factor in new[] { 0.3f, 1f })
                    {
                        var same = Render(under with { DiffuseTransmission = new PbrDiffuseTransmission { Factor = factor, ColorFactor = color } });
                        await Assert.That(Differing(bare, same, slack)).IsEqualTo(0)
                            .Because($"roughness {roughness}, factor {factor}: letting through what it reflected changes nothing in a furnace");
                        var darker = Render(under with { DiffuseTransmission = new PbrDiffuseTransmission { Factor = factor, ColorFactor = color * 0.5f } });
                        await Assert.That(Enumerable.Range(0, bare.Length).Count(i => Most(darker[i]) > Most(bare[i]) + slack)).IsEqualTo(0);
                    }
                    // A factor and a colour past 1 are cut to it: no more comes through than arrives.
                    var whole = Render(under with { DiffuseTransmission = new PbrDiffuseTransmission { Factor = 1f } });
                    var over = Render(under with { DiffuseTransmission = new PbrDiffuseTransmission { Factor = 3f, ColorFactor = new Vector3(4f) } });
                    await Assert.That(Differing(whole, over, slack)).IsEqualTo(0);
                    // All of the diffuse light let through, in white, beside the reflection: no more than arrives (#593).
                    await Assert.That(whole.Max(Most)).IsLessThanOrEqualTo(1f + slack).Because($"roughness {roughness}, {under}");
                }
                var matte = new PbrMaterialDesc { BaseColorFactor = Vector4.One, RoughnessFactor = roughness, Specular = new PbrSpecular { Factor = 0f } };
                foreach (var factor in new[] { 0f, 0.3f, 1f })
                {
                    var image = Render(matte with { DiffuseTransmission = new PbrDiffuseTransmission { Factor = factor } });
                    await Assert.That(image.Max(Most)).IsLessThanOrEqualTo(1f + slack);
                    await Assert.That(image[Middle].Y).IsGreaterThan(0.98f);
                }
            }
            await Assert.That(rig.Errors()).IsEmpty();
        }
    }

    /// <summary>A material with the extension and nothing to let through draws, through each translucent program, what the
    /// material without it draws through the program of the same lobes.</summary>
    [Test]
    [Arguments(PbrMaterialVariant.CoatedTranslucent)]
    [Arguments(PbrMaterialVariant.LayeredTranslucent)]
    [Arguments(PbrMaterialVariant.ExtendedCoatedTranslucent)]
    [Arguments(PbrMaterialVariant.ExtendedTranslucent)]
    public async Task a_translucent_program_with_nothing_to_let_through_draws_what_the_program_without_the_term_draws(PbrMaterialVariant variant)
    {
        var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        using (backend)
        {
            var info = PbrMaterialVariants.Of(variant);
            if (info.BindsExtended && SkipWithoutTranslucentExtended(backend)) return;
            using var rig = new Rig(backend, null);
            var desc = s_plain with { Ior = 1.8f, Clearcoat = new PbrClearcoat { Factor = 0.7f, RoughnessFactor = 0.2f } };
            if (!info.Defines.Contains("PARADISE_PBR_COATED_MATERIAL"))
                desc = desc with { Sheen = new PbrSheen { ColorFactor = new Vector3(0.3f, 0.1f, 0.5f), RoughnessFactor = 0.5f } };
            if (info.BindsExtended) desc = desc with { Detail = new PbrDetail { ColorStrength = 0.5f } };
            var textures = info.BindsExtended ? new PbrMaterialTextures { DetailColor = TexelRow() } : default;
            var without = rig.Material(desc, textures: textures);
            var with = rig.Material(desc with { DiffuseTransmission = new PbrDiffuseTransmission() }, textures: textures);
            await Assert.That(rig.Pbr.Materials.VariantOf(with)).IsEqualTo(variant);
            await Assert.That(PbrMaterialVariants.IsTranslucent(rig.Pbr.Materials.VariantOf(without))).IsFalse();
            var expected = rig.Render(Studio(rig, without));
            await Assert.That(expected.Any(static c => c.Y > 0.1f)).IsTrue();
            await AssertSame(expected, rig.Render(Studio(rig, with))).ConfigureAwait(false);
            // And with something to let through, the side of the sphere the light does not reach is lit.
            var lit = rig.Render(Studio(rig, rig.Material(desc with { DiffuseTransmission = new PbrDiffuseTransmission { Factor = 0.8f } }, textures: textures)));
            await Assert.That(Differing(expected, lit, 5e-3f)).IsGreaterThan(100);
            await Assert.That(rig.Errors()).IsEmpty();
        }
    }

    /// <summary>The extension's texture scales the colour by its RGB and the factor by its alpha, at the texel its own transform
    /// puts it on: the image is that of a material with those factors and no texture.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task the_diffuse_transmission_texture_scales_the_colour_and_the_factor(bool everyLobe)
    {
        var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        using (backend)
        {
            if (SkipWithoutTranslucentExtended(backend)) return;
            using var rig = new Rig(backend, null);
            var factors = everyLobe ? s_leaf with { Sheen = new PbrSheen { ColorFactor = new Vector3(0.2f), RoughnessFactor = 0.6f } } : s_leaf;
            var transmission = factors.DiffuseTransmission!;
            var textures = new PbrMaterialTextures { DiffuseTransmission = TexelRow() };
            var images = new List<Vector4[]>();
            for (var texel = 0; texel < 4; texel++)
            {
                var at = new PbrUvTransform(new Vector2((texel + 0.5f) / 4f, 0.5f), Vector2.Zero, 0f);
                var material = rig.Material(factors with { DiffuseTransmission = transmission with { UvTransform = at } }, textures: textures);
                await Assert.That(rig.Pbr.Materials.VariantOf(material))
                    .IsEqualTo(everyLobe ? PbrMaterialVariant.ExtendedTranslucent : PbrMaterialVariant.ExtendedCoatedTranslucent);
                var read = Texel(texel);
                var expected = factors with
                {
                    DiffuseTransmission = transmission with
                    {
                        ColorFactor = transmission.ColorFactor * new Vector3(read.X, read.Y, read.Z), Factor = transmission.Factor * read.W,
                    },
                };
                images.Add(rig.Render(Studio(rig, material)));
                await AssertSame(rig.Render(Studio(rig, rig.Material(expected))), images[^1]).ConfigureAwait(false);

                var scene = Dark(new Vector3(0f, 0f, 3f));
                var light = new PbrLight { Direction = Vector3.Normalize(new Vector3(0.3f, 0.2f, -0.8f)), Intensity = 2f };
                scene.Lights.Add(light);
                scene.Instances.Add(new PbrInstance { Mesh = Quad(rig, material) });
                var behind = rig.Render(scene)[Middle];
                var formula = MaterialModels.Shade(expected, Vector3.UnitZ, Vector3.UnitX, Vector3.UnitZ, light, 0f);
                await Assert.That(Within(behind, formula)).IsTrue().Because($"texel {texel}: {behind}, the formula gives {formula}");
            }
            await Assert.That(rig.Errors()).IsEmpty();
            for (var texel = 1; texel < 4; texel++) await Assert.That(Differing(images[0], images[texel], 5e-3f)).IsGreaterThan(50);
        }
    }

    /// <summary>A translucent material draws instanced, GPU-driven, skinned and alpha-masked what a plain draw of it draws.</summary>
    [Test]
    [Arguments(DrawPath.Instanced)]
    [Arguments(DrawPath.GpuDriven)]
    [Arguments(DrawPath.Skinned)]
    [Arguments(DrawPath.Masked)]
    public async Task every_path_draws_a_translucent_material_as_a_plain_draw_does(DrawPath path)
    {
        var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        using (backend)
        {
            var desc = s_plain with { DiffuseTransmission = new PbrDiffuseTransmission { Factor = 0.7f, ColorFactor = new Vector3(0.3f, 0.9f, 0.4f) } };
            Vector4[] Draw(DrawPath? path, PbrMaterialDesc desc, out PbrPathReport report)
            {
                using var rig = new Rig(backend, null);
                if (path == DrawPath.Masked) desc = desc with { AlphaMode = PbrAlphaMode.Mask };
                var material = rig.Material(desc);
                var (vertices, indices) = Sphere(24, 48);
                var joints = new float[vertices.Length / 12 * 8];
                for (var i = 0; i < joints.Length; i += 8) joints[i + 4] = 1f;
                var mesh = new PbrMesh([path == DrawPath.Skinned
                    ? rig.Pbr.UploadSkinnedPrimitive(vertices, joints, indices, material)
                    : rig.Pbr.UploadPrimitive(vertices, indices, material)]);
                if (path == DrawPath.Skinned) rig.Pbr.SetJointPalette(0, [Matrix4x4.Identity]);
                var scene = Studio(rig, material);
                scene.Instances.Clear();
                for (var i = 0; i < 3; i++)
                    scene.Instances.Add(new PbrInstance
                    {
                        Mesh = mesh, JointOffset = path == DrawPath.Skinned ? 0 : -1,
                        Model = Matrix4x4.CreateScale(0.4f) * Matrix4x4.CreateTranslation(i * 0.7f - 0.7f, 0f, 0f),
                    });
                scene.Instancing.Enabled = path is DrawPath.Instanced or DrawPath.GpuDriven;
                scene.Visibility.GpuDriven = path == DrawPath.GpuDriven;
                var image = rig.Render(scene, 2);
                report = rig.Pbr.LastPathReport;
                return image;
            }

            var plain = Draw(null, desc, out _);
            var drawn = Draw(path, desc, out var report);
            if (path == DrawPath.GpuDriven) await Assert.That(report.Content(PbrPathReason.None).Instances).IsEqualTo(3);
            var opaque = Draw(null, desc with { DiffuseTransmission = null }, out _);
            await Assert.That(Differing(plain, opaque, 5e-3f)).IsGreaterThan(100);
            if (path == DrawPath.Masked && IsMetal(backend))
            {
                // As for the other layered programs: the texels where the stock program's two entries differ on Metal are left out.
                var stockMasked = Draw(path, desc with { DiffuseTransmission = null }, out _);
                for (var i = 0; i < plain.Length; i++)
                    if (opaque[i] != stockMasked[i]) drawn[i] = plain[i];
                await Assert.That(Differing(opaque, stockMasked, 0f)).IsLessThanOrEqualTo(MetalMaskedTexels);
            }
            await AssertSame(plain, drawn).ConfigureAwait(false);
        }
    }

    [Test]
    [Arguments(48u)]
    [Arguments(16u)]
    public async Task a_translucent_material_asks_for_the_narrowest_translucent_variant_and_no_other_material_for_any(uint limit)
    {
        var backend = new ResourceTrackingRenderer { MaxSampledTexturesPerShaderStage = limit };
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        var translucent = s_plain with { DiffuseTransmission = new PbrDiffuseTransmission { Factor = 0.5f } };
        var map = new PbrMaterialTextures { DiffuseTransmission = TexelRow() };
        PbrMaterialVariant Of(PbrMaterialDesc desc, PbrMaterialTextures textures = default, int programId = 0) =>
            pbr.Materials.VariantOf(pbr.Materials.AddMaterial(in desc, textures, programId));
        var extended = limit == 48;

        await Assert.That(Of(translucent)).IsEqualTo(PbrMaterialVariant.CoatedTranslucent);
        await Assert.That(Of(translucent with { Clearcoat = new PbrClearcoat(), Ior = 1.4f, Specular = new PbrSpecular() }))
            .IsEqualTo(PbrMaterialVariant.CoatedTranslucent);
        foreach (var lobes in new[]
        {
            translucent with { Sheen = new PbrSheen() }, translucent with { Anisotropy = new PbrAnisotropy() },
            translucent with { Iridescence = new PbrIridescence() },
        })
        {
            await Assert.That(Of(lobes)).IsEqualTo(PbrMaterialVariant.LayeredTranslucent);
            await Assert.That(Of(lobes, map)).IsEqualTo(extended ? PbrMaterialVariant.ExtendedTranslucent : PbrMaterialVariant.LayeredTranslucent);
        }
        // Its texture, another extension's or a feature asks for the extended one, where the device binds its textures.
        var narrow = extended ? PbrMaterialVariant.ExtendedCoatedTranslucent : PbrMaterialVariant.CoatedTranslucent;
        await Assert.That(Of(translucent, map)).IsEqualTo(narrow);
        await Assert.That(Of(translucent, ExtensionTextures([4]))).IsEqualTo(narrow);
        await Assert.That(Of(translucent with { Triplanar = new PbrTriplanar() })).IsEqualTo(narrow);

        // A material without the extension draws through what it drew through, with the texture or without.
        await Assert.That(Of(s_plain)).IsEqualTo(PbrMaterialVariant.Base);
        await Assert.That(Of(s_plain, map)).IsEqualTo(PbrMaterialVariant.Base);
        await Assert.That(Of(s_plain with { Clearcoat = new PbrClearcoat() }, map)).IsEqualTo(PbrMaterialVariant.Coated);
        await Assert.That(Of(s_plain with { Sheen = new PbrSheen() }, map)).IsEqualTo(PbrMaterialVariant.Layered);
        await Assert.That(Of(s_plain with { Triplanar = new PbrTriplanar() }, map))
            .IsEqualTo(extended ? PbrMaterialVariant.ExtendedPlain : PbrMaterialVariant.Base);
    }

    /// <summary>Only the stock programs have the translucent variants: a surface shader's or a whole program's material draws as
    /// it would without the extension, and the renderer says so once a program, naming the material.</summary>
    [Test]
    public async Task another_programs_translucent_material_draws_without_the_term_and_the_renderer_says_so_once()
    {
        var log = new LogCapture();
        var backend = new ResourceTrackingRenderer { MaxSampledTexturesPerShaderStage = 48 };
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16, logger: log);
        var leaf = s_plain with { Name = "leaf", DiffuseTransmission = new PbrDiffuseTransmission { Factor = 0.5f } };
        var surface = pbr.RegisterSurfaceShader(PbrSurfaceShader.Load(typeof(LayeredMaterialTests).Assembly, "Shaders.plainSurface"));
        var whole = pbr.RegisterMaterialProgram(ShaderProgramLoader.Load(typeof(LayeredMaterialTests).Assembly, "Shaders.surfaceFixture"));

        await Assert.That(VariantOf(pbr, leaf, surface)).IsEqualTo(PbrMaterialVariant.Layered);
        await Assert.That(VariantOf(pbr, leaf with { Triplanar = new PbrTriplanar() }, surface)).IsEqualTo(PbrMaterialVariant.Extended);
        await Assert.That(VariantOf(pbr, leaf with { Name = "second" }, surface)).IsEqualTo(PbrMaterialVariant.Layered);
        await Assert.That(VariantOf(pbr, leaf, whole)).IsEqualTo(PbrMaterialVariant.Base);
        await Assert.That(VariantOf(pbr, leaf)).IsEqualTo(PbrMaterialVariant.CoatedTranslucent);

        var reported = log.Entries.Where(static entry => entry.Contains("KHR_materials_diffuse_transmission", StringComparison.Ordinal)).ToArray();
        await Assert.That(reported.Length).IsEqualTo(2);
        await Assert.That(reported.All(static entry => entry.Contains("'leaf'", StringComparison.Ordinal))).IsTrue();
        await Assert.That(reported[0]).Contains($"material program {surface} draws it without");
        await Assert.That(reported[1]).Contains($"material program {whole} draws it without");
    }

    private sealed class LogCapture : ILogger
    {
        public List<string> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries) Entries.Add(formatter(state, exception));
        }
    }

    /// <summary>The term is compiled into the eight translucent programs and no other of the engine's: a material without the
    /// extension draws through a program that holds none of it. The narrow pair holds none of the lobes it leaves out either.</summary>
    [Test]
    public async Task only_the_translucent_programs_hold_the_term()
    {
        var engine = typeof(PbrRenderer).Assembly;
        string Wgsl(string name)
        {
            using var stream = engine.GetManifestResourceStream($"Shaders.{name}.wgsl")!;
            return new StreamReader(stream).ReadToEnd();
        }
        var programs = engine.GetManifestResourceNames()
            .Where(static resource => resource.EndsWith(".wgsl", StringComparison.Ordinal))
            .Select(static resource => resource["Shaders.".Length..^".wgsl".Length])
            .ToArray();
        await Assert.That(programs.Length).IsGreaterThan(50);
        var holding = programs.Where(name => Wgsl(name).Contains("iffuseTransmission", StringComparison.Ordinal)).Order().ToArray();
        await Assert.That(holding).IsEquivalentTo(s_translucentPrograms);
        foreach (var name in s_translucentPrograms)
        {
            var wgsl = Wgsl(name);
            await Assert.That(wgsl).Contains("backNdotL");
            await Assert.That(wgsl).Contains("@binding(44) @group(2) var<uniform> materialDiffuseTransmission");
            await Assert.That(wgsl.Contains("@binding(43) @group(2) var materialDiffuseTransmissionTexture", StringComparison.Ordinal))
                .IsEqualTo(name.Contains("Extended", StringComparison.Ordinal));
            foreach (var lobe in new[] { "sheenLobe", "ggxAnisotropicLobe", "iridescentSensitivity" })
                await Assert.That(wgsl.Contains(lobe, StringComparison.Ordinal)).IsEqualTo(!name.Contains("Coated", StringComparison.Ordinal));
        }
        foreach (var info in PbrMaterialVariants.All)
        {
            await Assert.That(info.Translucent).IsEqualTo(s_translucentPrograms.Contains(info.Program["Shaders.".Length..]));
            if (info.Translucent) await Assert.That(info.StockOnly).IsTrue();
        }
    }

    /// <summary>Each translucent program declares the extension's block where the engine binds it, laid out as the engine writes
    /// it, and the extended ones its texture as the eleventh; a material binds them, the block's values its factors, and a
    /// material without the extension makes neither.</summary>
    [Test]
    public async Task a_translucent_material_binds_the_extensions_block_and_a_material_without_the_extension_binds_nothing_more()
    {
        foreach (var name in s_translucentPrograms)
        {
            var program = ShaderPrograms.Load("Shaders." + name);
            UniformLayoutValidator.ValidateDiffuseTransmission(program);
            var block = program.UniformBlocks.Single(static block => block.Name == "materialDiffuseTransmission");
            await Assert.That((block.Group, block.Binding, block.SizeBytes)).IsEqualTo((2u, MaterialResourceCache.DiffuseTransmissionBinding, 48u));
            var reserved = ShaderPrograms.FindGroup(program, 2).Entries
                .Where(static entry => entry.Binding >= MaterialResourceCache.ReservedMaterialBindingStart).Select(static entry => entry.Binding).Order().ToArray();
            uint[] expected = name.Contains("Extended", StringComparison.Ordinal) ? [.. Enumerable.Range(32, 13).Select(static b => (uint)b)] : [44u];
            await Assert.That(reserved).IsEquivalentTo(expected);
        }

        var backend = new ResourceTrackingRenderer { MaxSampledTexturesPerShaderStage = 48 };
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        var before = backend.ResourceCount;
        var plain = pbr.Materials.AddMaterial(s_plain, new PbrMaterialTextures { DiffuseTransmission = TexelRow() });
        // The uniform block and the bind group it had before: the texture of an extension it does not use is not uploaded.
        await Assert.That(backend.ResourceCount).IsEqualTo(before + 2);
        await Assert.That(backend.Buffers.Values.Any(static buffer => buffer.Name!.Contains("DiffuseTransmission", StringComparison.Ordinal))).IsFalse();
        await Assert.That(MaterialResourceCache.Uniforms(s_plain).Extensions).IsEqualTo(0u);

        var transmission = new PbrDiffuseTransmission
        {
            Factor = 0.6f, ColorFactor = new Vector3(0.2f, 0.9f, 0.4f), UvTransform = new PbrUvTransform(new Vector2(0.25f, 0.5f), new Vector2(2f, 3f), 0f),
        };
        var desc = s_plain with { DiffuseTransmission = transmission };
        await Assert.That(MaterialResourceCache.Uniforms(desc).Extensions).IsEqualTo((uint)PbrMaterialExtensions.DiffuseTransmission);
        var values = MaterialResourceCache.DiffuseTransmissionUniforms(desc);
        await Assert.That((values.ColorFactor, values.Factor)).IsEqualTo((transmission.ColorFactor, 0.6f));
        await Assert.That(values.Uv).IsEqualTo(UvTransformGpu.From(transmission.UvTransform));
        var none = MaterialResourceCache.DiffuseTransmissionUniforms(s_plain);
        await Assert.That((none.ColorFactor, none.Factor)).IsEqualTo((Vector3.One, 0f));
        var textured = new PbrMaterialTextures { DiffuseTransmission = TexelRow() };
        await Assert.That(MaterialResourceCache.ExtendedUniforms(desc, textured).Textures).IsEqualTo(1u << PbrMaterialTextures.DiffuseTransmissionSlot);
        await Assert.That(MaterialResourceCache.ExtendedUniforms(s_plain, textured).Textures).IsEqualTo(0u);

        var leaf = pbr.Materials.AddMaterial(desc);
        var buffer = backend.Buffers.Single(static buffer => buffer.Value.Name!.Contains("DiffuseTransmission", StringComparison.Ordinal)).Key;
        await Assert.That(MemoryMarshal.Read<DiffuseTransmissionUniformsGpu>(backend.BufferData[buffer])).IsEqualTo(values);
        var group = backend.BindGroups[pbr.Materials.GetBindGroup(leaf)];
        await Assert.That(group.Entries.Span[^1].Binding).IsEqualTo(MaterialResourceCache.DiffuseTransmissionBinding);
        await Assert.That(group.Entries.Length).IsEqualTo(MaterialResourceCache.StandardMaterialEntryCount + 1);
        var extended = pbr.Materials.AddMaterial(desc, textured);
        await Assert.That(pbr.Materials.VariantOf(extended)).IsEqualTo(PbrMaterialVariant.ExtendedCoatedTranslucent);
        await Assert.That(backend.BindGroups[pbr.Materials.GetBindGroup(extended)].Entries.Length).IsEqualTo(MaterialResourceCache.StandardMaterialEntryCount + 13);

        await Assert.That(pbr.Materials.ReleaseMaterial(extended)).IsTrue();
        await Assert.That(pbr.Materials.ReleaseMaterial(leaf)).IsTrue();
        await Assert.That(pbr.Materials.ReleaseMaterial(plain)).IsTrue();
        await Assert.That(backend.ResourceCount).IsEqualTo(before);
    }

    [Test]
    public async Task a_renderer_builds_no_translucent_pipeline_until_a_translucent_material_draws()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        string[] Translucent() => [.. backend.Pipelines.Values.Select(static program => program.Name ?? "")
            .Where(static name => name.Contains("Translucent", StringComparison.Ordinal))];
        var (vertices, indices) = Procedural.UnitCube();
        var scene = Dark(new Vector3(0f, 1f, 3f));
        foreach (var desc in new[] { s_plain, s_plain with { Clearcoat = new PbrClearcoat { Factor = 1f } }, s_plain with { Sheen = new PbrSheen() } })
            scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, pbr.Materials.AddMaterial(desc))]) });
        pbr.RenderFrame(scene);
        var leaf = pbr.Materials.AddMaterial(s_leaf);
        pbr.RenderFrame(scene);
        await Assert.That(Translucent()).IsEmpty();
        scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, leaf)]) });
        pbr.RenderFrame(scene);
        await Assert.That(Translucent()).IsEquivalentTo(["Shaders.pbrCoatedTranslucent"]);
    }
}
