using System.Globalization;
using System.Numerics;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>No surface returns more than it receives (#593): the diffuse of a dielectric loses what its reflection returns.</summary>
public partial class LayeredMaterialTests
{
    /// <summary>The scene target's precision and the BRDF table's.</summary>
    private const float FurnaceSlack = 0.005f;

    private static readonly float[] s_furnaceRoughnesses = [0.04f, 0.3f, 0.6f, 1f];

    private static PbrMaterialDesc White(float roughness, float metallic = 0f) =>
        new() { BaseColorFactor = Vector4.One, MetallicFactor = metallic, RoughnessFactor = roughness };

    private static float Brightest(Vector4[] image) => image.Max(static c => MathF.Max(c.X, MathF.Max(c.Y, c.Z)));

    private static float Darkest(Vector4[] image) => image.Min(static c => MathF.Min(c.X, MathF.Min(c.Y, c.Z)));

    /// <summary>In a white furnace no surface returns more than it receives: white metal and a white dielectric, bare and
    /// under each layered model.</summary>
    /// <remarks>The base's diffuse loses what its reflection returns. A coat and a sheen take from the layers under them
    /// what they return, a film stands in the base's reflection's place, and a dielectric's strength, color and IOR change
    /// how much the diffuse loses with how much is reflected.</remarks>
    [Test]
    public async Task in_a_white_furnace_no_surface_returns_more_than_it_receives()
    {
        var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        using (backend)
        {
            using var rig = new Rig(backend, Layered());
            var (vertices, indices) = Sphere();
            Vector4[] Render(PbrMaterialDesc desc)
            {
                var scene = Furnace(new Vector3(0f, 0f, 3f));
                scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([rig.Pbr.UploadPrimitive(vertices, indices, rig.Material(desc))]) });
                return rig.Render(scene);
            }

            var over = new List<string>();
            foreach (var roughness in s_furnaceRoughnesses)
                foreach (var under in new[] { White(roughness, 1f), White(roughness), White(roughness, 0.5f) })
                {
                    var models = new List<(string Name, PbrMaterialDesc Desc)> { ("bare", under) };
                    foreach (var coatRoughness in new[] { 0f, 0.5f, 1f })
                        models.Add(($"coat {coatRoughness}", under with { Clearcoat = new PbrClearcoat { Factor = 1f, RoughnessFactor = coatRoughness } }));
                    foreach (var (strength, ior) in new[] { (0f, 1.5f), (1f, 1.5f), (0.5f, 1.5f), (1f, 0f), (1f, 2.4f) })
                        models.Add(($"specular {strength}, IOR {ior}",
                            under with { Ior = ior, Specular = new PbrSpecular { Factor = strength, ColorFactor = new Vector3(4f) } }));
                    models.Add(("specular color", under with { Ior = 1.8f, Specular = new PbrSpecular { ColorFactor = new Vector3(6f, 2f, 0.1f) } }));
                    foreach (var sheenRoughness in new[] { 0f, 0.3f, 1f })
                        models.Add(($"sheen {sheenRoughness}", under with { Sheen = new PbrSheen { ColorFactor = Vector3.One, RoughnessFactor = sheenRoughness } }));
                    models.Add(("anisotropy", under with { Anisotropy = new PbrAnisotropy { Strength = 1f, Rotation = 0.5f } }));
                    foreach (var (ior, thickness) in new[] { (1.3f, 400f), (1.8f, 250f), (2.4f, 600f) })
                        models.Add(($"film {ior}, {thickness} nm", under with { Iridescence = new PbrIridescence { Factor = 1f, Ior = ior, ThicknessMaximum = thickness } }));
                    models.Add(("every model", under with
                    {
                        Ior = 1.7f, Clearcoat = new PbrClearcoat { Factor = 0.8f, RoughnessFactor = 0.2f },
                        Specular = new PbrSpecular { Factor = 0.9f, ColorFactor = new Vector3(1f, 0.7f, 0.4f) },
                        Sheen = new PbrSheen { ColorFactor = new Vector3(0.1f, 0.3f, 0.6f), RoughnessFactor = 0.6f },
                        Anisotropy = new PbrAnisotropy { Strength = 0.6f, Rotation = 2.2f },
                        Iridescence = new PbrIridescence { Factor = 0.5f, ThicknessMaximum = 320f },
                    }));
                    foreach (var (name, desc) in models)
                    {
                        var most = Brightest(Render(desc));
                        if (!(most <= 1f + FurnaceSlack))
                            over.Add(string.Create(CultureInfo.InvariantCulture, $"{name} over metallic {under.MetallicFactor}, roughness {roughness}: {most}"));
                    }
                }
            await Assert.That(over).IsEmpty();
            // The furnace lights what it holds: a white surface that reflects nothing of its own returns all of it.
            var matte = Render(White(0.6f) with { Specular = new PbrSpecular { Factor = 0f } });
            await Assert.That(Darkest(matte)).IsGreaterThanOrEqualTo(1f - FurnaceSlack);
            await Assert.That(rig.Errors()).IsEmpty();
        }
    }

    public enum FurnaceProgram
    {
        Stock,
        PlainSurface,
        LayeredSurface,
    }

    /// <summary>#593's table as a test: a white sphere under uniform light of 1 returns 1 at every texel, a dielectric at each
    /// roughness and white metal, through every variant of the program and on every path that draws it.</summary>
    /// <remarks>Before the diffuse lost what the reflection returns, a dielectric of roughness 0.04 returned 1.04 facing the
    /// viewer and 1.46 at its brightest texel.</remarks>
    [Test]
    [Arguments(FurnaceProgram.Stock)]
    [Arguments(FurnaceProgram.PlainSurface)]
    [Arguments(FurnaceProgram.LayeredSurface)]
    public async Task a_white_sphere_returns_what_it_receives_on_every_path(FurnaceProgram program)
    {
        var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        using (backend)
        {
            using var rig = new Rig(backend, program switch
            {
                FurnaceProgram.PlainSurface => PbrSurfaceShader.Load(typeof(LayeredMaterialTests).Assembly, "Shaders.plainSurface"),
                FurnaceProgram.LayeredSurface => Layered(),
                _ => null,
            });
            var (vertices, indices) = Sphere(24, 48);
            var joints = new float[vertices.Length / 12 * 8];
            for (var i = 0; i < joints.Length; i += 8) joints[i + 4] = 1f;
            rig.Pbr.SetJointPalette(0, [Matrix4x4.Identity]);

            // Three spheres, the middle one on the camera's axis: an instanced path has a batch to draw.
            Vector4[] Render(PbrMaterialDesc desc, DrawPath? path, PbrMaterialVariant variant)
            {
                if (path == DrawPath.Masked) desc = desc with { AlphaMode = PbrAlphaMode.Mask };
                var material = rig.Material(desc);
                if (rig.Pbr.Materials.VariantOf(material) != variant)
                    throw new InvalidOperationException($"Drawn through {rig.Pbr.Materials.VariantOf(material)}, not {variant}.");
                var mesh = new PbrMesh([path == DrawPath.Skinned
                    ? rig.Pbr.UploadSkinnedPrimitive(vertices, joints, indices, material)
                    : rig.Pbr.UploadPrimitive(vertices, indices, material)]);
                var scene = Furnace(new Vector3(0f, 0f, 3f));
                for (var i = 0; i < 3; i++)
                    scene.Instances.Add(new PbrInstance
                    {
                        Mesh = mesh, JointOffset = path == DrawPath.Skinned ? 0 : -1,
                        Model = Matrix4x4.CreateScale(0.4f) * Matrix4x4.CreateTranslation(i * 0.7f - 0.7f, 0f, 0f),
                    });
                scene.Instancing.Enabled = path is DrawPath.Instanced or DrawPath.GpuDriven;
                scene.Visibility.GpuDriven = path == DrawPath.GpuDriven;
                var image = rig.Render(scene, 2);
                if (path == DrawPath.GpuDriven && rig.Pbr.LastPathReport.Content(PbrPathReason.None).Instances != 3)
                    throw new InvalidOperationException("Not drawn GPU-driven.");
                return image;
            }

            // What makes a material ask for each variant without changing what it shades.
            var variants = new List<(PbrMaterialVariant Variant, Func<PbrMaterialDesc, PbrMaterialDesc> Of)>
            {
                (PbrMaterialVariant.Base, static desc => desc), (PbrMaterialVariant.Layered, static desc => desc with { Sheen = new PbrSheen() }),
            };
            if (program == FurnaceProgram.Stock)
            {
                variants.Add((PbrMaterialVariant.Coated, static desc => desc with { Ior = 1.5f }));
                if (rig.Pbr.SupportsExtendedMaterials())
                {
                    var noDetail = new PbrDetail { ColorStrength = 0f, NormalStrength = 0f };
                    variants.Add((PbrMaterialVariant.ExtendedPlain, desc => desc with { Detail = noDetail }));
                    variants.Add((PbrMaterialVariant.ExtendedCoated, desc => desc with { Detail = noDetail, Ior = 1.5f }));
                    variants.Add((PbrMaterialVariant.Extended, desc => desc with { Detail = noDetail, Sheen = new PbrSheen() }));
                }
            }

            var wrong = new List<string>();
            var table = new List<string>();
            foreach (var (variant, of) in variants)
                foreach (var path in new DrawPath?[] { null, DrawPath.Instanced, DrawPath.GpuDriven, DrawPath.Skinned, DrawPath.Masked })
                {
                    var where = $"{variant}, {path?.ToString() ?? "one draw each"}";
                    // The spheres are drawn: a grey one is grey where the white sky is not.
                    var grey = Render(of(White(0.6f) with { BaseColorFactor = new Vector4(0.5f, 0.5f, 0.5f, 1f) }), path, variant);
                    if (grey[Middle].Y is not (> 0.45f and < 0.6f)) wrong.Add($"{where}: a grey sphere's middle is {grey[Middle].Y}");
                    foreach (var metallic in new[] { 0f, 1f })
                        foreach (var roughness in s_furnaceRoughnesses)
                        {
                            var image = Render(of(White(roughness, metallic)), path, variant);
                            var (facing, most, least) = (image[Middle].Y, Brightest(image), Darkest(image));
                            var line = string.Create(CultureInfo.InvariantCulture,
                                $"metallic {metallic}, roughness {roughness}: {facing:0.000} facing the viewer, {most:0.000} brightest, {least:0.000} darkest");
                            if (variant == PbrMaterialVariant.Base && path is null) table.Add(line);
                            if (!(most <= 1f + FurnaceSlack && least >= 1f - 2f * FurnaceSlack)) wrong.Add($"{where}, {line}");
                        }
                }
            var report = $"A white sphere under uniform light of 1 (#593), {program} on {TestBackend.Describe(backend)}:\n  " + string.Join("\n  ", table);
            Console.WriteLine(report);
            if (Environment.GetEnvironmentVariable("PARADISE_GPU_REPORT") is { Length: > 0 } file)
                File.AppendAllText(file, report + "\n");
            await Assert.That(wrong).IsEmpty();
            await Assert.That(rig.Errors()).IsEmpty();
        }
    }

    /// <summary>The formula in C# returns no more of a uniform environment than arrived, for materials drawn at random
    /// over every factor at once: partly metallic, colored, with any of the layered models. And no less than all of it,
    /// in the channel it reflects most, for a white dielectric whose reflection a specular color or a film tints.</summary>
    /// <remarks>A film is the case that needs it: its reflectance is worked out over the whole surface's F0, so what the
    /// diffuse of a partly metallic surface loses to it is bounded rather than known. The last check is a white surface,
    /// half metal, under a thin film that lowers its F0 from 0.52 to about 0.32: less than the metal share alone could
    /// reflect, so the diffuse stays whole and the surface returns 0.82. Charged with the whole filmed F0 the diffuse
    /// would leave 0.5 · (1 - 0.32) + 0.32, about 0.66.</remarks>
    [Test]
    public async Task the_formula_returns_no_more_than_it_receives_for_any_material()
    {
        var random = new Random(593);
        float Next(float from, float to) => from + (to - from) * random.NextSingle();
        Vector3 Color() => new(random.NextSingle(), random.NextSingle(), random.NextSingle());
        float[] cosines = [1f, 0.8f, 0.5f, 0.25f, 0.1f];
        var over = new List<string>();
        for (var i = 0; i < 4000; i++)
        {
            var white = random.Next(3) == 0;
            var desc = new PbrMaterialDesc
            {
                BaseColorFactor = white ? Vector4.One : new Vector4(Color(), 1f), NormalScale = 0f,
                MetallicFactor = random.Next(4) switch { 0 => 0f, 1 => 1f, _ => random.NextSingle() },
                RoughnessFactor = s_furnaceRoughnesses[random.Next(s_furnaceRoughnesses.Length)],
                Ior = random.Next(2) == 0 ? null : Next(1f, 2.6f),
                Specular = random.Next(2) == 0 ? null : new PbrSpecular { Factor = random.NextSingle(), ColorFactor = Color() * Next(0f, 6f) },
                Clearcoat = random.Next(2) == 0 ? null : new PbrClearcoat { Factor = random.NextSingle(), RoughnessFactor = random.NextSingle() },
                Sheen = random.Next(2) == 0 ? null : new PbrSheen { ColorFactor = Color(), RoughnessFactor = random.NextSingle() },
                Iridescence = random.Next(2) == 0 ? null
                    : new PbrIridescence { Factor = random.NextSingle(), Ior = Next(1f, 2.4f), ThicknessMaximum = Next(50f, 800f) },
            };
            var ndv = cosines[random.Next(cosines.Length)];
            var returned = MaterialModels.Shade(desc, Vector3.UnitZ, Vector3.UnitX, new Vector3(MathF.Sqrt(1f - ndv * ndv), 0f, ndv), null, 1f);
            if (!(MathF.Max(returned.X, MathF.Max(returned.Y, returned.Z)) <= 1f + 1e-3f)) over.Add($"{desc} at N.V {ndv}: {returned}");
        }
        await Assert.That(over).IsEmpty();

        // With one share the loss is known: a white dielectric returns all of what it receives in the channel it
        // reflects most, whatever tints its reflection, a specular color or a film or both.
        var darker = new List<string>();
        for (var i = 0; i < 1000; i++)
        {
            var desc = White(s_furnaceRoughnesses[random.Next(s_furnaceRoughnesses.Length)]) with
            {
                NormalScale = 0f, Ior = Next(1f, 2.6f), Specular = new PbrSpecular { Factor = random.NextSingle(), ColorFactor = Color() * Next(0f, 6f) },
                Iridescence = random.Next(3) == 0 ? null
                    : new PbrIridescence { Factor = random.NextSingle(), Ior = Next(1f, 2.4f), ThicknessMaximum = Next(50f, 800f) },
            };
            var ndv = cosines[random.Next(cosines.Length)];
            var returned = MaterialModels.Shade(desc, Vector3.UnitZ, Vector3.UnitX, new Vector3(MathF.Sqrt(1f - ndv * ndv), 0f, ndv), null, 1f);
            if (!(MathF.Abs(MathF.Max(returned.X, MathF.Max(returned.Y, returned.Z)) - 1f) <= 2e-3f)) darker.Add($"{desc} at N.V {ndv}: {returned}");
        }
        await Assert.That(darker).IsEmpty();

        var filmed = White(0.3f, 0.5f) with { Iridescence = new PbrIridescence { Factor = 1f, Ior = 1.3f, ThicknessMaximum = 100f } };
        var halfMetal = MaterialModels.Shade(filmed, Vector3.UnitZ, Vector3.UnitX, Vector3.UnitZ, null, 1f);
        await Assert.That(MathF.Min(halfMetal.X, MathF.Min(halfMetal.Y, halfMetal.Z))).IsGreaterThan(0.8f);
    }

    /// <summary>What a white dielectric returns of light of 1 arriving from every direction as directional lights of specular
    /// amount <paramref name="specular"/>, by the formula in C#: the diffuse, and the highlight integrated over half vectors
    /// drawn from its distribution.</summary>
    private static float LightFurnace(float roughness, float ndv, float specular)
    {
        const int steps = 192;
        var v = new Vector3(MathF.Sqrt(1f - ndv * ndv), 0f, ndv);
        var light = new PbrLight { Direction = Vector3.UnitZ, Specular = specular };
        var white = White(roughness);
        var black = white with { BaseColorFactor = new Vector4(0f, 0f, 0f, 1f) };
        // A dielectric's reflection is the same over any base color: the black one's light is the highlight alone.
        float Lit(PbrMaterialDesc desc) => MaterialModels.Shade(desc, Vector3.UnitZ, Vector3.UnitX, v, light, 0f).Y;
        var diffuse = Lit(white) - Lit(black);
        var alpha2 = MathF.Pow(MathF.Max(roughness, 0.04f), 4f);
        var highlight = 0.0;
        for (var i = 0; i < steps; i++)
            for (var j = 0; j < steps; j++)
            {
                var u = (i + 0.5f) / steps;
                var cosine = MathF.Sqrt((1f - u) / (1f + (alpha2 - 1f) * u));
                var sine = MathF.Sqrt(MathF.Max(1f - cosine * cosine, 0f));
                var (sin, cos) = MathF.SinCos(MathF.Tau * (j + 0.5f) / steps);
                var h = new Vector3(sine * cos, sine * sin, cosine);
                var vdh = Vector3.Dot(v, h);
                var l = 2f * vdh * h - v;
                if (vdh <= 0f || l.Z <= 0f) continue;
                light.Direction = l;
                double d = (double)cosine * cosine * (alpha2 - 1.0) + 1.0;
                var density = alpha2 / (Math.PI * d * d) * cosine / (4.0 * vdh);
                highlight += Lit(black) / (Math.PI * density);
            }
        return diffuse + (float)(highlight / (steps * steps));
    }

    /// <summary>The lights' share of #593, in the formula alone: light from every direction returns no more of a white
    /// dielectric than arrived, at any specular amount of the lights, to within 1.5%.</summary>
    /// <remarks>The diffuse loses the environment table's value, not the integral of the lights' own lobe, which has another
    /// visibility term: at a roughness of 1 near grazing that lobe returns 1% more than the table says (1.0104 in all). It
    /// returns less on a smooth surface, whose highlight is cut where the distribution's denominator is floored and the
    /// visibility is held to 1: there the sum falls short of 1, which the test leaves alone.</remarks>
    [Test]
    public async Task lights_from_every_direction_return_no_more_than_arrived()
    {
        var lines = new List<string>();
        var most = 0f;
        foreach (var specular in new[] { 0f, 0.5f, 1f })
            foreach (var roughness in s_furnaceRoughnesses)
                foreach (var ndv in new[] { 1f, 0.7f, 0.4f, 0.15f, 0.05f })
                {
                    var returned = LightFurnace(roughness, ndv, specular);
                    most = MathF.Max(most, returned);
                    lines.Add(string.Create(CultureInfo.InvariantCulture, $"specular {specular}, roughness {roughness}, N.V {ndv}: {returned:0.0000}"));
                }
        Console.WriteLine(string.Join("\n", lines));
        await Assert.That(most).IsLessThanOrEqualTo(1.015f);
        await Assert.That(LightFurnace(0.6f, 1f, 0f)).IsEqualTo(1f).Within(1e-4f);
    }

    /// <summary>Where the environment has no reflection, nothing is taken from the diffuse to pay for one: under an ambient
    /// light alone a white dielectric returns all of it, as it did before #593.</summary>
    [Test]
    public async Task under_an_environment_with_no_reflection_the_diffuse_stays_whole()
    {
        var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        using (backend)
        {
            using var rig = new Rig(backend, null);
            var (vertices, indices) = Sphere();
            foreach (var roughness in s_furnaceRoughnesses)
            {
                var scene = Dark(new Vector3(0f, 0f, 3f));
                scene.Ambient = new PbrAmbient { Flat = true, Sky = Vector3.One };
                scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([rig.Pbr.UploadPrimitive(vertices, indices, rig.Material(White(roughness)))]) });
                var sphere = rig.Render(scene).Where(static c => c.Y > 0f).ToArray();
                await Assert.That(sphere.Length).IsGreaterThan(500);
                await Assert.That(Darkest(sphere)).IsGreaterThanOrEqualTo(1f - FurnaceSlack);
                await Assert.That(Brightest(sphere)).IsLessThanOrEqualTo(1f + FurnaceSlack);
            }
            await Assert.That(rig.Errors()).IsEmpty();
        }
    }

    /// <summary>Where the screen-space reflection is the environment's only one, the diffuse loses that pass's weight of
    /// the albedo: a white floor under white ambient light that reflects a wall as bright returns what it receives, and
    /// loses to a black wall's reflection what it no longer gets from the ambient.</summary>
    [Test]
    public async Task a_screen_space_reflection_alone_takes_its_weight_of_the_diffuse()
    {
        var backend = TryCreateHeadlessOrSkip();
        if (backend is null) return;
        using (backend)
        {
            using var rig = new Rig(backend, null);
            var (vertices, indices) = Procedural.UnitCube();
            Vector4[] Floor(float wallRadiance, bool reflections)
            {
                var scene = Dark(new Vector3(0f, 0.3f, 3f));
                scene.Ambient = new PbrAmbient { Flat = true, Sky = Vector3.One };
                scene.Ssr.Enabled = reflections;
                scene.Instances.Add(new PbrInstance
                {
                    Mesh = new PbrMesh([rig.Pbr.UploadPrimitive(vertices, indices, rig.Material(White(0.1f)))]),
                    Model = Matrix4x4.CreateScale(6f, 0.1f, 6f) * Matrix4x4.CreateTranslation(0f, -0.55f, 0f),
                });
                // A wall that sends its emission alone, whatever lights it.
                var wall = new PbrMaterialDesc
                {
                    BaseColorFactor = new Vector4(0f, 0f, 0f, 1f), RoughnessFactor = 1f, Specular = new PbrSpecular { Factor = 0f },
                    EmissiveFactor = new Vector3(wallRadiance),
                };
                scene.Instances.Add(new PbrInstance
                {
                    Mesh = new PbrMesh([rig.Pbr.UploadPrimitive(vertices, indices, rig.Material(wall))]),
                    Model = Matrix4x4.CreateScale(5f, 2f, 0.2f) * Matrix4x4.CreateTranslation(0f, 0.5f, -1.5f),
                });
                // The floor below the wall's foot: the lower part of the frame.
                return rig.Render(scene, 3)[(int)(Size * Size * 3 / 4)..];
            }

            var unreflecting = Floor(1f, reflections: false);
            await Assert.That(Darkest(unreflecting)).IsGreaterThanOrEqualTo(1f - FurnaceSlack);
            await Assert.That(Brightest(unreflecting)).IsLessThanOrEqualTo(1f + FurnaceSlack);
            var bright = Floor(1f, reflections: true);
            await Assert.That(Darkest(bright)).IsGreaterThanOrEqualTo(1f - 2f * FurnaceSlack);
            await Assert.That(Brightest(bright)).IsLessThanOrEqualTo(1f + FurnaceSlack);
            // The pass does reflect the wall there: a black one takes from the floor what the diffuse gave up for it.
            await Assert.That(Floor(0f, reflections: true).Count(static c => c.Y < 0.97f)).IsGreaterThan(100);
            await Assert.That(rig.Errors()).IsEmpty();
        }
    }
}
