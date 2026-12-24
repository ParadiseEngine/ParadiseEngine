using System.Numerics;
using Microsoft.Extensions.Logging;
using Paradise.Features;
using Paradise.Rendering.Graph;
using Paradise.Rendering.Pbr.Test.Baseline;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>The shading of detail maps, triplanar mapping and parallax (#590): each against its definition in C#
/// (<see cref="MaterialMapping"/>) or against a plain material that says the same with ordinary texture coordinates.</summary>
[NotInParallel]
public class MaterialFeatureTests
{
    private const uint Size = 128;

    private static readonly uint[] s_quad = [0, 1, 2, 0, 2, 3];

    /// <summary>Smooth, periodic and unlike itself mirrored or turned, so that a coordinate off by a little shows by a little.</summary>
    private static readonly TestImage s_pattern = TestImage.Of(64, 64, static (u, v) => new Vector4(
        0.5f + 0.4f * MathF.Sin(MathF.Tau * u), 0.5f + 0.4f * MathF.Sin(MathF.Tau * v), 0.5f + 0.4f * MathF.Cos(MathF.Tau * (u + 2 * v)), 1f));

    private static readonly TestImage s_other = TestImage.Of(64, 64, static (u, v) => new Vector4(
        0.5f + 0.3f * MathF.Cos(MathF.Tau * v), 0.4f + 0.3f * MathF.Sin(MathF.Tau * (u - v)), 0.3f + 0.2f * MathF.Sin(MathF.Tau * u), 1f));

    private static readonly TestImage s_height = TestImage.Of(64, 64, static (u, v) =>
        new Vector4(0.55f + 0.25f * MathF.Sin(MathF.Tau * u) + 0.15f * MathF.Cos(MathF.Tau * 2 * v)));

    private static TestImage NormalMap(Func<float, float, Vector2> slope) => TestImage.Of(64, 64, (u, v) =>
    {
        var xy = slope(u, v);
        return new Vector4(xy.X * 0.5f + 0.5f, xy.Y * 0.5f + 0.5f, 1f, 1f);
    });

    private static readonly TestImage s_bumps = NormalMap(static (u, v) => new Vector2(0.4f * MathF.Sin(MathF.Tau * u), 0.3f * MathF.Cos(MathF.Tau * v)));

    private static IReadbackRenderer? Backend(uint? limit = null)
    {
        IReadbackRenderer backend;
        try
        {
            backend = limit is { } held ? TestBackend.CreateHeadlessWithTextureLimit(held, Size, Size) : TestBackend.CreateHeadless(Size, Size);
        }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No GPU adapter: {error.Message}");
            return null;
        }
        if (limit is not null || backend.MaxSampledTexturesPerShaderStage >= 25) return backend;
        var allowed = backend.MaxSampledTexturesPerShaderStage;
        backend.Dispose();
        Skip.Test($"The device allows {allowed} sampled textures a stage; the extended programs bind 25.");
        return null;
    }

    private static PbrCamera Camera(Vector3 eye, Vector3 target, Vector3 up, float height) => new()
    {
        Position = eye,
        View = PbrMath.LookAt(eye, target, up),
        Projection = PbrMath.Orthographic(height, 1f, 0.1f, 1000f),
    };

    private const float Fov = MathF.PI / 3f;

    private static PbrCamera Perspective(Vector3 eye, Vector3 target) => new()
    {
        Position = eye,
        View = PbrMath.LookAt(eye, target, Vector3.UnitY),
        Projection = PbrMath.Perspective(Fov, 1f, 0.1f, 100f),
    };

    /// <summary>The world direction through the centre of a pixel of <see cref="Perspective"/>.</summary>
    private static Vector3 Ray(Vector3 eye, Vector3 target, int x, int y)
    {
        var forward = Vector3.Normalize(target - eye);
        var right = Vector3.Normalize(Vector3.Cross(forward, Vector3.UnitY));
        var up = Vector3.Cross(right, forward);
        var extent = MathF.Tan(Fov / 2f);
        return Vector3.Normalize(forward + right * (((x + 0.5f) / Size * 2f - 1f) * extent) + up * ((1f - (y + 0.5f) / Size * 2f) * extent));
    }

    /// <summary>A scene that shows a material's emission alone, or that and one light's.</summary>
    private static PbrScene Scene(PbrCamera camera, bool lit = false)
    {
        var scene = new PbrScene
        {
            Camera = camera,
            Ambient = new PbrAmbient { Sky = Vector3.Zero, Equator = Vector3.Zero, Ground = Vector3.Zero },
            Tonemap = new PbrTonemap { Mode = PbrTonemapMode.Linear },
        };
        if (lit) scene.Lights.Add(new PbrLight { Direction = Vector3.Normalize(new Vector3(0.5f, 0.6f, 0.7f)), Intensity = 2f });
        return scene;
    }

    private static byte[] Render(IReadbackRenderer backend, PbrRenderer pbr, PbrScene scene, string name = "")
    {
        pbr.RenderFrame(scene);
        var pixels = (byte[])backend.ReadbackColor(out var width, out var height).Clone();
        if (name.Length > 0 && Environment.GetEnvironmentVariable("PARADISE_FEATURE_ARTIFACTS") is { Length: > 0 } directory)
        {
            Directory.CreateDirectory(directory);
            using var output = File.Create(Path.Combine(directory, name + ".png"));
            PngWriter.Write(output, new ColorReadback(pixels, width, height), backend.ColorFormat);
        }
        return pixels;
    }

    /// <summary>An interleaved vertex.</summary>
    private static float[] Vertex(Vector3 p, Vector3 n, Vector2 uv, Vector3 t, float w = 1f) => [p.X, p.Y, p.Z, n.X, n.Y, n.Z, uv.X, uv.Y, t.X, t.Y, t.Z, w];

    /// <summary>A square of half-size <paramref name="half"/> about <paramref name="centre"/>, its texture upright to one who looks at it
    /// from outside with <paramref name="up"/> up; <paramref name="uv"/> maps its positions.</summary>
    private static float[] Square(Vector3 centre, Vector3 normal, Vector3 up, float half, Func<Vector3, Vector2> uv)
    {
        var right = Vector3.Cross(up, normal);
        float[] Corner(float x, float y)
        {
            var p = centre + right * (x * half) + up * (y * half);
            return Vertex(p, normal, uv(p), right);
        }
        return [.. Corner(-1, -1), .. Corner(1, -1), .. Corner(1, 1), .. Corner(-1, 1)];
    }

    private static readonly PbrMaterialDesc s_emissive = new() { BaseColorFactor = new Vector4(0, 0, 0, 1), RoughnessFactor = 1f, EmissiveFactor = Vector3.One };

    private static float Encode(float linear) =>
        255f * (linear <= 0.0031308f ? linear * 12.92f : 1.055f * MathF.Pow(linear, 1f / 2.4f) - 0.055f);

    /// <summary>The pixels of <paramref name="actual"/> further than <paramref name="tolerance"/> levels from a predicted linear color, and how
    /// many were predicted; null skips one.</summary>
    private static (int Wrong, int Checked, float Worst) Against(IReadbackRenderer backend, byte[] actual, Func<int, int, Vector4?> predicted, float tolerance)
    {
        var bgra = backend.ColorFormat is TextureFormat.Bgra8Unorm or TextureFormat.Bgra8UnormSrgb;
        var (wrong, count, worst) = (0, 0, 0f);
        for (var y = 0; y < Size; y++)
            for (var x = 0; x < Size; x++)
            {
                if (predicted(x, y) is not { } color) continue;
                count++;
                var at = (y * (int)Size + x) * 4;
                var difference = 0f;
                for (var c = 0; c < 3; c++)
                    difference = MathF.Max(difference, MathF.Abs(actual[at + (bgra ? 2 - c : c)] - Encode(color[c])));
                worst = MathF.Max(worst, difference);
                if (difference > tolerance) wrong++;
            }
        return (wrong, count, worst);
    }

    private static int Differing(byte[] a, byte[] b, int tolerance)
    {
        var count = 0;
        for (var i = 0; i < a.Length; i += 4)
            if (Math.Abs(a[i] - b[i]) > tolerance || Math.Abs(a[i + 1] - b[i + 1]) > tolerance || Math.Abs(a[i + 2] - b[i + 2]) > tolerance) count++;
        return count;
    }

    // ---- Parallax ----

    /// <summary>Each pixel shows the texture where the same search in C# finds the view ray to meet the height map; the map's own
    /// transform moves the map and not what is read through it. A mirrored texture turns the search with its tangent.</summary>
    [Test]
    [Arguments(0f, 0f, false)]
    [Arguments(1.6f, 0.6f, false)]
    [Arguments(-1.2f, 1.7f, false)]
    [Arguments(1.6f, 0.6f, true)]
    [Arguments(-1.2f, -1.4f, true)]
    public async Task a_height_map_shifts_the_textures_as_the_same_search_in_csharp_does(float eyeX, float eyeY, bool mirrored)
    {
        using var backend = Backend();
        if (backend is null) return;
        TestBackend.PushValidationScope(backend);
        var eye = new Vector3(eyeX, eyeY, 1.9f);
        var tangent = mirrored ? -Vector3.UnitX : Vector3.UnitX;
        Vector2 Uv(Vector3 p) => new(mirrored ? 0.5f - p.X * 0.5f : 0.5f + p.X * 0.5f, 0.5f - p.Y * 0.5f);
        var transform = new PbrUvTransform(new Vector2(0.1f, 0.2f), new Vector2(1.5f, 1f), 0.4f);
        var height = new PbrHeight { Scale = 0.12f, Steps = 24, UvTransform = transform };

        // Without anisotropic filtering, whose taps along a slanted footprint the bilinear prediction does not take.
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size, maxAnisotropy: 1);
        PbrInstance Card(PbrHeight? search) => new()
        {
            Mesh = new PbrMesh([pbr.UploadPrimitive(
                [.. new[] { new Vector3(-1, -1, 0), new Vector3(1, -1, 0), new Vector3(1, 1, 0), new Vector3(-1, 1, 0) }
                    .SelectMany(p => Vertex(p, Vector3.UnitZ, Uv(p), tangent, mirrored ? -1f : 1f))],
                s_quad, pbr.Materials.AddMaterial(s_emissive with { Height = search }, new PbrMaterialTextures { Emissive = s_pattern.Data, Height = s_height.Data }))]),
        };
        var scene = Scene(Perspective(eye, Vector3.Zero));
        scene.Instances.Add(Card(height));
        var shifted = Render(backend, pbr, scene, $"parallax-{eyeX}-{mirrored}");
        scene.Instances[0] = Card(height with { Steps = 0 });
        var unsearched = Render(backend, pbr, scene);
        scene.Instances[0] = Card(null);
        var plain = Render(backend, pbr, scene);

        Vector4? Predict(int x, int y, bool search)
        {
            var ray = Ray(eye, Vector3.Zero, x, y);
            var hit = eye - ray * (eye.Z / ray.Z);
            if (MathF.Abs(hit.X) > 0.97f || MathF.Abs(hit.Y) > 0.97f) return null;
            var uv = Uv(hit);
            if (search)
                uv = MaterialMapping.Parallax(uv, -ray, tangent, Vector3.UnitY, Vector3.UnitZ, height.Scale, height.Steps,
                    at => s_height.Sample(Vector2.Transform(at, transform.ToMatrix())).X);
            return s_pattern.Sample(uv);
        }

        var found = Against(backend, shifted, (x, y) => Predict(x, y, search: true), 4f);
        var control = Against(backend, shifted, (x, y) => Predict(x, y, search: false), 4f);
        Console.WriteLine($"{found.Wrong} of {found.Checked} pixels off the search, worst {found.Worst:F1}; {control.Wrong} off the plain coordinate; {TestBackend.Describe(backend)}");
        await Assert.That(TestBackend.PopValidationScope(backend)).IsEmpty();
        await Assert.That(found.Checked).IsGreaterThan(3000);
        // Where the ray grazes a slope, a rounding step picks the next layer.
        await Assert.That(found.Wrong).IsLessThan(found.Checked / 200);
        await Assert.That(control.Wrong).IsGreaterThan(found.Checked / 3);
        await Assert.That(Against(backend, plain, (x, y) => Predict(x, y, search: false), 4f).Wrong).IsLessThan(found.Checked / 200);
        await Assert.That(unsearched.AsSpan().SequenceEqual(plain)).IsTrue().Because("no steps are no search");
    }

    // ---- Triplanar mapping ----

    /// <summary>A face looking along each axis shows the pattern upright and unmirrored, the same on all six, and as a plain material
    /// shows it whose texture coordinates are laid out so, normal map and lighting included.</summary>
    [Test]
    public async Task a_triplanar_material_shows_one_pattern_on_faces_of_every_orientation()
    {
        using var backend = Backend();
        if (backend is null) return;
        TestBackend.PushValidationScope(backend);
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var triplanar = new PbrTriplanar { Scale = 0.8f, Sharpness = 4f };
        var textures = new PbrMaterialTextures { BaseColor = s_other.Data, Normal = s_bumps.Data, Emissive = s_pattern.Data };
        var lit = new PbrMaterialDesc { RoughnessFactor = 0.6f, EmissiveFactor = new Vector3(0.2f) };
        byte[]? first = null;
        (Vector3 Normal, Vector3 Up)[] faces =
        [
            (Vector3.UnitZ, Vector3.UnitY), (-Vector3.UnitZ, Vector3.UnitY), (Vector3.UnitX, Vector3.UnitY), (-Vector3.UnitX, Vector3.UnitY),
            (Vector3.UnitY, -Vector3.UnitZ), (-Vector3.UnitY, Vector3.UnitZ),
        ];
        foreach (var (normal, up) in faces)
        {
            var right = Vector3.Cross(up, normal);
            Vector2 Upright(Vector3 p) => new Vector2(Vector3.Dot(p, right), -Vector3.Dot(p, up)) * triplanar.Scale;
            byte[] Draw(PbrMaterialDesc desc, PbrMaterialTextures maps, Func<Vector3, Vector2> uv, bool light)
            {
                var scene = Scene(Camera(normal * 5f, Vector3.Zero, up, 2f), light);
                if (light) scene.Lights[0].Direction = Vector3.Normalize(normal + 0.6f * right + 0.4f * up);
                scene.Instances.Add(new PbrInstance
                {
                    Mesh = new PbrMesh([pbr.UploadPrimitive(Square(Vector3.Zero, normal, up, 1.2f, uv), s_quad, pbr.Materials.AddMaterial(desc, maps))]),
                });
                return Render(backend, pbr, scene, $"triplanar-{normal}-{light}-{desc.Triplanar is not null}");
            }

            var emission = Draw(s_emissive with { Triplanar = triplanar }, new PbrMaterialTextures { Emissive = s_pattern.Data }, static _ => Vector2.Zero, light: false);
            first ??= emission;
            await Assert.That(Differing(emission, first, 2)).IsEqualTo(0).Because($"the face along {normal} shows what the first does");

            var mapped = Draw(lit with { Triplanar = triplanar }, textures, static _ => Vector2.Zero, light: true);
            var plain = Draw(lit, textures, Upright, light: true);
            Console.WriteLine($"{normal}: {Differing(mapped, plain, 2)} pixels over 2 levels");
            await Assert.That(Differing(mapped, plain, 3)).IsEqualTo(0).Because($"the face along {normal} is an upright texture");
            await Assert.That(Differing(mapped, new byte[mapped.Length], 20)).IsGreaterThan(10000);
        }
        await Assert.That(TestBackend.PopValidationScope(backend)).IsEmpty();
    }

    /// <summary>Over normals that turn through all three axes, 45 degrees between them included, each pixel is the blend the definition
    /// gives, so there is no seam but the blend; the pattern is the world's, not the turned and moved object's.</summary>
    [Test]
    [Arguments(1f)]
    [Arguments(4f)]
    [Arguments(64f)]
    public async Task a_triplanar_blend_follows_the_normal_and_the_world(float sharpness)
    {
        using var backend = Backend();
        if (backend is null) return;
        TestBackend.PushValidationScope(backend);
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size, maxAnisotropy: 1);
        var triplanar = new PbrTriplanar { Scale = 0.7f, Sharpness = sharpness };
        // Turned about z and moved, so the object's axes are not the world's.
        var turn = Matrix4x4.CreateRotationZ(0.7f);
        var model = turn * Matrix4x4.CreateTranslation(0.3f, -0.2f, 0.4f);
        Matrix4x4.Invert(turn, out var back);
        // Linear in position, so interpolation across the two triangles is exact: normals to 45 degrees and past it.
        static Vector3 Normal(Vector3 world) => new(world.X, world.Y, 0.6f);
        float[] Corner(float x, float y)
        {
            var world = Vector3.Transform(new Vector3(x, y, 0), model);
            return Vertex(new Vector3(x, y, 0), Vector3.TransformNormal(Normal(world), back), Vector2.Zero, Vector3.UnitX);
        }
        var scene = Scene(Camera(new Vector3(0, 0, 5), Vector3.Zero, Vector3.UnitY, 2.4f));
        scene.Instances.Add(new PbrInstance
        {
            Mesh = new PbrMesh([pbr.UploadPrimitive([.. Corner(-2.5f, -2.5f), .. Corner(2.5f, -2.5f), .. Corner(2.5f, 2.5f), .. Corner(-2.5f, 2.5f)], s_quad,
                pbr.Materials.AddMaterial(s_emissive with { Triplanar = triplanar }, new PbrMaterialTextures { Emissive = s_pattern.Data }))]),
            Model = model,
        });
        var drawn = Render(backend, pbr, scene, $"triplanar-blend-{sharpness}");

        var result = Against(backend, drawn, (x, y) =>
        {
            var world = new Vector3(((x + 0.5f) / Size - 0.5f) * 2.4f, (0.5f - (y + 0.5f) / Size) * 2.4f, 0.4f);
            // The texture mirrors where the normal crosses an axis plane, whose projection then weighs nothing, but at the lowest exponent.
            if (sharpness < 2f && (MathF.Abs(world.X) < 0.02f || MathF.Abs(world.Y) < 0.02f)) return null;
            return MaterialMapping.Triplanar(world, Normal(world), triplanar, s_pattern.Sample);
        }, 3f);
        Console.WriteLine($"{result.Wrong} of {result.Checked} pixels off the blend, worst {result.Worst:F1}");
        await Assert.That(TestBackend.PopValidationScope(backend)).IsEmpty();
        await Assert.That(result.Wrong).IsLessThan(result.Checked / 500);
    }

    // ---- Detail maps ----

    public enum Mapping
    {
        Plain,
        Triplanar,
        Parallax,
    }

    private static PbrMaterialDesc Mapped(PbrMaterialDesc desc, Mapping mapping) => mapping switch
    {
        Mapping.Triplanar => desc with { Triplanar = new PbrTriplanar { Scale = 0.6f } },
        Mapping.Parallax => desc with { Height = new PbrHeight { Scale = 0.1f } },
        _ => desc,
    };

    private static PbrMaterialTextures Mapped(PbrMaterialTextures textures, Mapping mapping) =>
        mapping == Mapping.Parallax ? textures with { Height = s_height.Data } : textures;

    private static byte[] DrawCube(IReadbackRenderer backend, PbrRenderer pbr, PbrMaterialDesc desc, PbrMaterialTextures textures, string name = "")
    {
        var (vertices, indices) = Procedural.UnitCube();
        var scene = Scene(Perspective(new Vector3(0.9f, 0.8f, 1.2f), Vector3.Zero), lit: true);
        scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, pbr.Materials.AddMaterial(desc, textures))]) });
        return Render(backend, pbr, scene, name);
    }

    /// <summary>A detail color over a plain base is the base color texture that holds their mix at the detail's tiling, at each strength and
    /// under each mapping, which moves the detail as it moves the material's own textures.</summary>
    [Test]
    [Arguments(Mapping.Plain)]
    [Arguments(Mapping.Triplanar)]
    [Arguments(Mapping.Parallax)]
    public async Task a_detail_color_appears_at_its_tiling_by_its_strength(Mapping mapping)
    {
        using var backend = Backend();
        if (backend is null) return;
        TestBackend.PushValidationScope(backend);
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var factor = new Vector4(0.7f, 0.5f, 0.3f, 1f);
        var tiling = new PbrUvTransform(new Vector2(0.2f, 0.1f), new Vector2(3f, 3f), 0.3f);
        byte[]? last = null;
        foreach (var strength in new[] { 0f, 0.5f, 1f })
        {
            var detailed = DrawCube(backend, pbr, Mapped(new PbrMaterialDesc { BaseColorFactor = factor, Detail = new PbrDetail { UvTransform = tiling, ColorStrength = strength } }, mapping),
                Mapped(new PbrMaterialTextures { DetailColor = s_pattern.Data }, mapping), $"detail-{mapping}-{strength}");
            var mix = TestImage.Of(64, 64, (u, v) => Vector4.Lerp(factor, s_pattern.Sample(new Vector2(u, v)), strength) with { W = 1f });
            var expected = DrawCube(backend, pbr, Mapped(new PbrMaterialDesc { BaseColorUvTransform = tiling }, mapping),
                Mapped(new PbrMaterialTextures { BaseColor = mix.Data }, mapping));
            var off = Differing(detailed, expected, 3);
            Console.WriteLine($"{mapping} at {strength}: {off} pixels over 3 levels");
            await Assert.That(off).IsLessThan(20);
            if (last is not null) await Assert.That(Differing(detailed, last, 6)).IsGreaterThan(1500);
            last = detailed;
        }
        await Assert.That(TestBackend.PopValidationScope(backend)).IsEmpty();
    }

    /// <summary>Over a flat normal map the detail normal is a normal map of its tiling and scale; over a sloped one it stands on the
    /// slope, so two tilts about one axis add up, where a blend of the two would lose part of both.</summary>
    [Test]
    [Arguments(Mapping.Plain)]
    [Arguments(Mapping.Triplanar)]
    [Arguments(Mapping.Parallax)]
    public async Task a_detail_normal_stands_on_the_normal_map(Mapping mapping)
    {
        using var backend = Backend();
        if (backend is null) return;
        TestBackend.PushValidationScope(backend);
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var tiling = new PbrUvTransform(Vector2.Zero, new Vector2(2f, 2f), 0f);
        var gray = new PbrMaterialDesc { BaseColorFactor = new Vector4(0.6f, 0.6f, 0.6f, 1f), RoughnessFactor = 0.9f };
        byte[] Draw(PbrMaterialDesc desc, PbrMaterialTextures textures, string name = "") =>
            DrawCube(backend, pbr, Mapped(desc, mapping), Mapped(textures, mapping), name);

        var flat = Draw(gray, default);
        var detail = Draw(gray with { Detail = new PbrDetail { UvTransform = tiling, NormalStrength = 0.7f } }, new PbrMaterialTextures { DetailNormal = s_bumps.Data }, $"detail-normal-{mapping}");
        var expected = Draw(gray with { NormalUvTransform = tiling, NormalScale = 0.7f }, new PbrMaterialTextures { Normal = s_bumps.Data });
        Console.WriteLine($"{mapping}: {Differing(detail, expected, 3)} pixels over 3 levels, {Differing(detail, flat, 6)} from flat");
        await Assert.That(Differing(detail, expected, 3)).IsLessThan(20);
        await Assert.That(Differing(detail, flat, 6)).IsGreaterThan(1500);

        var off = Draw(gray with { Detail = new PbrDetail { NormalStrength = 0f } }, new PbrMaterialTextures { DetailNormal = s_bumps.Data });
        await Assert.That(Differing(off, flat, 1)).IsEqualTo(0);

        TestImage Tilt(float degrees) => NormalMap((_, _) => new Vector2(MathF.Sin(degrees * MathF.PI / 180f), 0f));
        var stacked = Draw(gray with { Detail = new PbrDetail() }, new PbrMaterialTextures { Normal = Tilt(25).Data, DetailNormal = Tilt(20).Data });
        var sum = Draw(gray, new PbrMaterialTextures { Normal = Tilt(45).Data });
        await Assert.That(Differing(stacked, sum, 3)).IsLessThan(20);
        await Assert.That(TestBackend.PopValidationScope(backend)).IsEmpty();
    }

    // ---- The extensions' textures ----

    public enum ExtensionMap
    {
        Clearcoat,
        ClearcoatNormal,
        Sheen,
        Anisotropy,
        Specular,
        Iridescence,
        Transmission,
    }

    private static readonly TestImage s_channels = TestImage.Of(64, 64, static (u, v) => new Vector4(
        0.5f + 0.4f * MathF.Sin(MathF.Tau * u), 0.5f + 0.4f * MathF.Sin(MathF.Tau * (v + 0.2f)), 0.6f + 0.3f * MathF.Cos(MathF.Tau * (u + v)),
        0.5f + 0.4f * MathF.Cos(MathF.Tau * (u - v))));

    private static PbrMaterialTextures With(ExtensionMap map) => map switch
    {
        ExtensionMap.Clearcoat => new() { Clearcoat = s_channels.Data },
        ExtensionMap.ClearcoatNormal => new() { ClearcoatNormal = s_bumps.Data },
        ExtensionMap.Sheen => new() { Sheen = s_channels.Data },
        ExtensionMap.Anisotropy => new() { Anisotropy = s_channels.Data },
        ExtensionMap.Specular => new() { Specular = s_channels.Data },
        ExtensionMap.Iridescence => new() { Iridescence = s_channels.Data },
        _ => new() { Transmission = s_channels.Data },
    };

    /// <summary>A material strong in the extension <paramref name="map"/> belongs to, whose texture has <paramref name="uv"/> for its transform.</summary>
    private static PbrMaterialDesc Extended(ExtensionMap map, PbrUvTransform uv)
    {
        var desc = new PbrMaterialDesc { BaseColorFactor = new Vector4(0.35f, 0.3f, 0.25f, 1f), RoughnessFactor = 0.45f };
        return map switch
        {
            ExtensionMap.Clearcoat => desc with { Clearcoat = new PbrClearcoat { Factor = 1f, RoughnessFactor = 0.9f, UvTransform = uv } },
            ExtensionMap.ClearcoatNormal => desc with { Clearcoat = new PbrClearcoat { Factor = 1f, RoughnessFactor = 0.5f, NormalUvTransform = uv } },
            ExtensionMap.Sheen => desc with { Sheen = new PbrSheen { ColorFactor = new Vector3(0.9f, 0.7f, 1f), RoughnessFactor = 0.9f, UvTransform = uv } },
            ExtensionMap.Anisotropy => desc with { MetallicFactor = 1f, Anisotropy = new PbrAnisotropy { Strength = 1f, Rotation = 0.6f, UvTransform = uv } },
            ExtensionMap.Specular => desc with { Specular = new PbrSpecular { Factor = 1f, ColorFactor = new Vector3(8f, 6f, 9f), UvTransform = uv } },
            ExtensionMap.Iridescence => desc with { MetallicFactor = 1f, Iridescence = new PbrIridescence { Factor = 1f, Ior = 1.8f, UvTransform = uv } },
            _ => desc with { TransmissionFactor = 0.9f, TransmissionUvTransform = uv },
        };
    }

    private static byte[] DrawCard(IReadbackRenderer backend, PbrRenderer pbr, float[] vertices, PbrMaterialDesc desc, PbrMaterialTextures textures,
        PbrCamera camera, Vector3 toLight, string name = "")
    {
        var scene = Scene(camera, lit: true);
        scene.Ambient = new PbrAmbient { Sky = new Vector3(0.5f), Flat = true };
        scene.ClearColor = new ColorRgba(0.2f, 0.5f, 0.8f, 1f);
        scene.Lights[0].Direction = Vector3.Normalize(toLight);
        var material = pbr.Materials.AddMaterial(desc, textures);
        if (!pbr.Materials.IsExtended(material)) throw new InvalidOperationException("The material does not draw extended.");
        scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, s_quad, material)]) });
        return Render(backend, pbr, scene, name);
    }

    /// <summary>Under a level height map seen from far off every point moves alike: the image is that of the material whose texture has the
    /// shift for its transform's offset.</summary>
    [Test]
    [MatrixDataSource]
    public async Task an_extensions_texture_is_read_where_parallax_puts_it(
        [Matrix(ExtensionMap.Clearcoat, ExtensionMap.ClearcoatNormal, ExtensionMap.Sheen, ExtensionMap.Anisotropy, ExtensionMap.Specular, ExtensionMap.Iridescence, ExtensionMap.Transmission)] ExtensionMap map)
    {
        using var backend = Backend();
        if (backend is null) return;
        TestBackend.PushValidationScope(backend);
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size, maxAnisotropy: 1);
        var toward = Vector3.Normalize(new Vector3(0.5f, 0.4f, 1f));
        // So far that the rays are parallel to a film's thickness too, whose colors show a shift of a thousandth.
        var camera = Camera(toward * 5000f, Vector3.Zero, Vector3.UnitY, 1.8f) with { Projection = PbrMath.Orthographic(1.8f, 1f, 4990f, 5010f) };
        var level = TestImage.Of(1, 1, static (_, _) => new Vector4(0.25f));
        const float scale = 0.5f;
        var shift = new Vector2(-toward.X, toward.Y) / toward.Z * scale * (1f - level.Sample(Vector2.Zero).X);
        var card = Square(Vector3.Zero, Vector3.UnitZ, Vector3.UnitY, 1.2f, static p => new Vector2(p.X, -p.Y));
        var toLight = new Vector3(-0.3f, -0.2f, 1f);

        var searched = DrawCard(backend, pbr, card, Extended(map, PbrUvTransform.Identity) with { Height = new PbrHeight { Scale = scale } }, With(map) with { Height = level.Data },
            camera, toLight, $"extension-parallax-{map}");
        var moved = DrawCard(backend, pbr, card, Extended(map, PbrUvTransform.Identity with { Offset = shift }), With(map), camera, toLight);
        var still = DrawCard(backend, pbr, card, Extended(map, PbrUvTransform.Identity), With(map), camera, toLight);
        var (off, control) = (Differing(searched, moved, 3), Differing(searched, still, 3));
        Console.WriteLine($"{map}: {off} pixels off the moved texture, {control} off the unmoved one");
        await Assert.That(TestBackend.PopValidationScope(backend)).IsEmpty();
        await Assert.That(off).IsLessThan(40);
        await Assert.That(control).IsGreaterThan(1500);
    }

    /// <summary>On a face along each axis the image is that of a plain material with upright texture coordinates, tangents along them:
    /// whatever the triplanar mesh's own tangents are, mirrored ones included.</summary>
    [Test]
    [MatrixDataSource]
    public async Task an_extensions_texture_is_read_along_the_projections(
        [Matrix(ExtensionMap.Clearcoat, ExtensionMap.ClearcoatNormal, ExtensionMap.Sheen, ExtensionMap.Anisotropy, ExtensionMap.Specular, ExtensionMap.Iridescence, ExtensionMap.Transmission)] ExtensionMap map)
    {
        using var backend = Backend();
        if (backend is null) return;
        TestBackend.PushValidationScope(backend);
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size, maxAnisotropy: 1);
        (Vector3 Normal, Vector3 Up)[] faces =
        [
            (Vector3.UnitZ, Vector3.UnitY), (-Vector3.UnitZ, Vector3.UnitY), (Vector3.UnitX, Vector3.UnitY), (-Vector3.UnitX, Vector3.UnitY),
            (Vector3.UnitY, -Vector3.UnitZ), (-Vector3.UnitY, Vector3.UnitZ),
        ];
        foreach (var (normal, up) in faces)
        {
            var right = Vector3.Cross(up, normal);
            var upright = Square(Vector3.Zero, normal, up, 1.2f, p => new Vector2(Vector3.Dot(p, right), -Vector3.Dot(p, up)));
            var camera = Camera(normal * 5f, Vector3.Zero, up, 1.8f);
            var toLight = normal + 0.3f * right + 0.2f * up;
            var expected = DrawCard(backend, pbr, upright, Extended(map, PbrUvTransform.Identity), With(map), camera, toLight);
            foreach (var mirrored in new[] { false, true })
            {
                var mapped = DrawCard(backend, pbr, Turned(upright, normal, right, up, mirrored), Extended(map, PbrUvTransform.Identity) with { Triplanar = new PbrTriplanar() },
                    With(map), camera, toLight, $"extension-triplanar-{map}-{normal}");
                var off = Differing(mapped, expected, 3);
                if (off > 0) Console.WriteLine($"{map} along {normal}, mirrored {mirrored}: {off} pixels over 3 levels");
                await Assert.That(off).IsLessThan(40).Because($"{map} along {normal}, mirrored {mirrored}");
            }
            var flat = DrawCard(backend, pbr, upright, Extended(map, new PbrUvTransform(new Vector2(0.3f, 0.6f), Vector2.Zero, 0f)), With(map), camera, toLight);
            await Assert.That(Differing(expected, flat, 3)).IsGreaterThan(1500).Because("the texture shows");
        }
        await Assert.That(TestBackend.PopValidationScope(backend)).IsEmpty();
    }

    /// <summary>The square with no texture coordinates and its tangents turned 50 degrees from its right.</summary>
    private static float[] Turned(float[] square, Vector3 normal, Vector3 right, Vector3 up, bool mirrored)
    {
        var (sin, cos) = MathF.SinCos(50f * MathF.PI / 180f);
        var tangent = right * cos + up * sin;
        return [.. square.Chunk(12).SelectMany(v => Vertex(new Vector3(v[0], v[1], v[2]), normal, Vector2.Zero, tangent, mirrored ? -1f : 1f))];
    }

    /// <summary>An anisotropy with an angle and no texture runs along the projections too, on a face 45 degrees between two as on a card whose
    /// tangent is its right, where their u agree and where they run against each other; a mesh without tangents stays isotropic.</summary>
    [Test]
    [Arguments(1f, 0f, 1f)]
    [Arguments(-1f, 0f, 1f)]
    [Arguments(0f, 1f, 1f)]
    [Arguments(0f, 1f, -1f)]
    [Arguments(0f, -1f, -1f)]
    public async Task a_triplanar_anisotropy_follows_a_slanted_face(float x, float y, float z)
    {
        using var backend = Backend();
        if (backend is null) return;
        TestBackend.PushValidationScope(backend);
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size, maxAnisotropy: 1);
        var normal = Vector3.Normalize(new Vector3(x, y, z));
        // Both projections' u along the surface, whichever way they run.
        var right = y == 0f ? Vector3.Cross(Vector3.UnitY, normal) : Vector3.UnitX;
        var up = Vector3.Cross(normal, right);
        var square = Square(Vector3.Zero, normal, up, 1.2f, static _ => Vector2.Zero);
        var eye = normal * 2f;
        byte[] Draw(float[] vertices, PbrMaterialDesc desc) => DrawCard(backend, pbr, vertices, desc, new PbrMaterialTextures { Clearcoat = s_channels.Data },
            Perspective(eye, Vector3.Zero), normal + 0.2f * right);
        var brushed = new PbrMaterialDesc { MetallicFactor = 1f, RoughnessFactor = 0.4f, Anisotropy = new PbrAnisotropy { Strength = 0.9f, Rotation = 0.6f } };

        var expected = Draw(square, brushed);
        foreach (var mirrored in new[] { false, true })
            await Assert.That(Differing(Draw(Turned(square, normal, right, up, mirrored), brushed with { Triplanar = new PbrTriplanar() }), expected, 3)).IsLessThan(20);
        var isotropic = Draw(square, brushed with { Anisotropy = null });
        await Assert.That(Differing(expected, isotropic, 6)).IsGreaterThan(1500);
        float[] bare = [.. square.Chunk(12).SelectMany(v => Vertex(new Vector3(v[0], v[1], v[2]), normal, Vector2.Zero, Vector3.Zero))];
        // Exactly: the default normal map's half step from flat leans along the projections, so the reference is triplanar too.
        var bareBrushed = Draw(bare, brushed with { Triplanar = new PbrTriplanar() });
        var barePlain = Draw(bare, brushed with { Triplanar = new PbrTriplanar(), Anisotropy = null });
        await Assert.That(bareBrushed.AsSpan().SequenceEqual(barePlain)).IsTrue();
        await Assert.That(Differing(bareBrushed, isotropic, 6)).IsLessThan(20);
        await Assert.That(TestBackend.PopValidationScope(backend)).IsEmpty();
    }

    // ---- Every path ----

    public enum Feature
    {
        Detail,
        Triplanar,
        Parallax,
    }

    private static PbrMaterialDesc Featured(Feature feature) => new PbrMaterialDesc { RoughnessFactor = 0.7f, EmissiveFactor = new Vector3(0.3f) } with
    {
        Detail = feature == Feature.Detail ? new PbrDetail { UvTransform = new PbrUvTransform(Vector2.Zero, new Vector2(3f), 0f), ColorStrength = 0.6f } : null,
        Triplanar = feature == Feature.Triplanar ? new PbrTriplanar { Scale = 0.9f } : null,
        Height = feature == Feature.Parallax ? new PbrHeight { Scale = 0.1f } : null,
    };

    private static readonly PbrMaterialTextures s_every = new()
    {
        BaseColor = s_other.Data, Normal = s_bumps.Data, Emissive = s_pattern.Data, DetailColor = s_pattern.Data, DetailNormal = s_bumps.Data, Height = s_height.Data,
    };

    /// <summary>Four turned cubes drawn by <paramref name="path"/> with the material <paramref name="material"/> makes.</summary>
    private static (byte[] Image, bool Extended, int GpuDriven) DrawPath(IReadbackRenderer backend, ExtendedMaterialTests.DrawPath path, Func<PbrRenderer, int> material, string name = "")
    {
        var recording = new RecordingRenderer(backend);
        using var pbr = new PbrRenderer(recording, new FeatureSwitches(), Size, Size);
        var skinned = path is ExtendedMaterialTests.DrawPath.Skinned or ExtendedMaterialTests.DrawPath.SkinnedInstanced;
        var (vertices, indices) = Procedural.UnitCube();
        var joints = new float[vertices.Length / 12 * 8];
        for (var i = 0; i < joints.Length; i += 8) joints[i + 4] = 1;
        var id = material(pbr);
        var mesh = new PbrMesh([skinned ? pbr.UploadSkinnedPrimitive(vertices, joints, indices, id) : pbr.UploadPrimitive(vertices, indices, id)]);
        var scene = Scene(Perspective(new Vector3(1.2f, 1.4f, 2.6f), Vector3.Zero), lit: true);
        scene.Instancing.Enabled = path is not (ExtendedMaterialTests.DrawPath.Single or ExtendedMaterialTests.DrawPath.Skinned);
        scene.Visibility.GpuDriven = path == ExtendedMaterialTests.DrawPath.GpuDriven;
        for (var i = 0; i < 4; i++)
            scene.Instances.Add(new PbrInstance
            {
                Mesh = mesh,
                JointOffset = skinned ? 0 : -1,
                Model = Matrix4x4.CreateRotationY(0.4f * i) * Matrix4x4.CreateTranslation(i % 2 * 1.3f - 0.65f, i / 2 * 1.3f - 0.65f, 0f),
            });
        for (var i = 0; i < 2; i++)
        {
            pbr.SetJointPalette(0, [Matrix4x4.Identity]);
            pbr.RenderFrame(scene);
        }
        var image = Render(backend, pbr, scene, name);
        return (image, pbr.Materials.IsExtended(id), pbr.LastPathReport.Content(PbrPathReason.None).Instances);
    }

    [Test]
    [MatrixDataSource]
    public async Task each_feature_draws_the_same_on_every_path(
        [Matrix(Feature.Detail, Feature.Triplanar, Feature.Parallax)] Feature feature,
        [Matrix(false, true)] bool surface)
    {
        using var backend = Backend();
        if (backend is null) return;
        TestBackend.PushValidationScope(backend);
        int Material(PbrRenderer pbr) => pbr.Materials.AddMaterial(Featured(feature), s_every,
            surface ? pbr.RegisterSurfaceShader(PbrSurfaceShader.Load(typeof(MaterialFeatureTests).Assembly, "Shaders.plainSurface")) : 0);
        var single = DrawPath(backend, ExtendedMaterialTests.DrawPath.Single, pbr => pbr.Materials.AddMaterial(Featured(feature), s_every), $"path-{feature}");
        var without = DrawPath(backend, ExtendedMaterialTests.DrawPath.Single,
            pbr => pbr.Materials.AddMaterial(Featured(feature) with { Detail = null, Triplanar = null, Height = null }, s_every with { DetailColor = null, DetailNormal = null, Height = null }));
        await Assert.That(Differing(single.Image, without.Image, 6)).IsGreaterThan(1500);
        foreach (var path in Enum.GetValues<ExtendedMaterialTests.DrawPath>())
        {
            var drawn = DrawPath(backend, path, Material);
            await Assert.That(drawn.Extended).IsTrue();
            var off = Differing(drawn.Image, single.Image, 1);
            Console.WriteLine($"{feature}, surface {surface}, {path}: {off} pixels over 1 level");
            await Assert.That(off).IsLessThan(4).Because($"{path} draws what one draw does");
            if (path == ExtendedMaterialTests.DrawPath.GpuDriven) await Assert.That(drawn.GpuDriven).IsEqualTo(4);
        }
        await Assert.That(TestBackend.PopValidationScope(backend)).IsEmpty();
    }

    /// <summary>A surface shader that reads the stock normal map again and, for the emission, a texture of its own that holds the same
    /// picture, both through the helpers, draws the stock image with each feature and, through its base program, without.</summary>
    [Test]
    [Arguments(null)]
    [Arguments(Feature.Triplanar)]
    [Arguments(Feature.Parallax)]
    public async Task a_surface_shader_reads_its_own_texture_where_the_material_reads_its(Feature? feature)
    {
        using var backend = Backend();
        if (backend is null) return;
        TestBackend.PushValidationScope(backend);
        var desc = feature is { } used ? Featured(used) with { EmissiveFactor = Vector3.One } : new PbrMaterialDesc { EmissiveFactor = Vector3.One };
        var textures = s_every with { DetailColor = null, DetailNormal = null, Height = feature == Feature.Parallax ? s_height.Data : null };
        var texture = backend.CreateTexture(new TextureDesc("stamp", 64, 64, 1, 1, 1, TextureDimension.D2, TextureFormat.Rgba8Unorm,
            TextureUsage.TextureBinding | TextureUsage.CopyDst));
        backend.WriteTexture(texture, 0, s_pattern.Data.Data, 64 * 4, 64, 64, 64);

        var stock = DrawPath(backend, ExtendedMaterialTests.DrawPath.Single, pbr => pbr.Materials.AddMaterial(desc, textures));
        var stamped = DrawPath(backend, ExtendedMaterialTests.DrawPath.Single, pbr => pbr.Materials.AddMaterial(desc, textures with { Emissive = null },
            pbr.RegisterSurfaceShader(PbrSurfaceShader.Load(typeof(MaterialFeatureTests).Assembly, "Shaders.stampSurface")),
            [BindGroupEntryDesc.ForTexture(7, texture)]), $"stamp-{feature}");
        backend.DestroyTexture(texture);

        await Assert.That(stamped.Extended).IsEqualTo(feature is not null);
        await Assert.That(TestBackend.PopValidationScope(backend)).IsEmpty();
        await Assert.That(Differing(stamped.Image, stock.Image, 1)).IsLessThan(4);
    }

    /// <summary>A surface shader that resolves the stock surface a second time gets the material's features again, and draws a material
    /// without one as before.</summary>
    [Test]
    [Arguments(null)]
    [Arguments(Feature.Detail)]
    [Arguments(Feature.Triplanar)]
    [Arguments(Feature.Parallax)]
    public async Task a_surface_shader_that_resolves_again_keeps_the_features(Feature? feature)
    {
        using var backend = Backend();
        if (backend is null) return;
        TestBackend.PushValidationScope(backend);
        // Without a feature, extended for its maps alone.
        var desc = feature is { } used ? Featured(used) : Featured(Feature.Detail) with { Detail = null };
        var stock = DrawPath(backend, ExtendedMaterialTests.DrawPath.Single, pbr => pbr.Materials.AddMaterial(desc, s_every));
        var again = DrawPath(backend, ExtendedMaterialTests.DrawPath.Single, pbr => pbr.Materials.AddMaterial(desc, s_every,
            pbr.RegisterSurfaceShader(PbrSurfaceShader.Load(typeof(MaterialFeatureTests).Assembly, "Shaders.resolvedAgainSurface"))));

        await Assert.That(again.Extended).IsTrue();
        await Assert.That(TestBackend.PopValidationScope(backend)).IsEmpty();
        var off = Differing(again.Image, stock.Image, 2);
        Console.WriteLine($"{feature}: {off} pixels over 2 levels");
        await Assert.That(off).IsLessThan(20);
    }

    // ---- Masked materials ----

    private static readonly TestImage s_holes = TestImage.Of(256, 256, static (u, v) =>
        new Vector4(1f, 1f, 1f, MathF.Sin(MathF.Tau * 2 * u) + MathF.Sin(MathF.Tau * 2 * v) > -0.2f ? 1f : 0f));

    private const float FloorTop = 0f;

    /// <summary>Copies the depth + normal prepass's targets into a buffer after the frame drew.</summary>
    private sealed class PrepassCapture : IRenderFeature
    {
        private const ulong Bytes = (ulong)Size * Size * 16;
        private readonly IReadbackRenderer _backend;
        private readonly ShaderProgramDesc _program = ShaderProgramLoader.Load(typeof(MaterialFeatureTests).Assembly, "Shaders.prepassReadbackFixture");
        private readonly ComputePipelineHandle _pipeline;
        private readonly BufferHandle _texels;

        public PrepassCapture(IReadbackRenderer backend)
        {
            _backend = backend;
            _pipeline = backend.CreateComputePipeline(_program);
            _texels = backend.CreateBuffer(new BufferDesc("PrepassReadback", Bytes, BufferUsage.Storage | BufferUsage.CopySrc));
        }

        public FeatureDefinition Definition { get; } = new("test.featurePrepassCapture", true);
        public FrameRequirements Requires => FrameRequirements.DepthNormalPrepass;
        public void Resize(uint width, uint height) { }
        public Vector4[] Texels() => System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Vector4>(_backend.ReadbackBuffer(_texels, 0, Bytes)).ToArray();

        public void Setup(in FrameContext frame)
        {
            if (!frame.Blackboard.TryGet(PbrResults.PrepassNormal, out var normal) || !frame.Blackboard.TryGet(PbrResults.PrepassDepth, out var depth)) return;
            frame.Graph.AddComputePass("Test.FeaturePrepass", RenderPassEvent.Overlay)
                .BindGroup(0, "Test.FeaturePrepass", ShaderPrograms.FindGroup(_program, 0),
                    [GraphBinding.Texture(0, normal), GraphBinding.Texture(1, depth), GraphBinding.Buffer(2, _texels, 0, Bytes)])
                .NeverCull()
                .Record(this, static (PrepassCapture self, ref PassRecording pass, int _) =>
                {
                    pass.Encoder.SetComputePipeline(self._pipeline);
                    pass.SetBindGroup(0);
                    pass.Encoder.Dispatch(new DispatchCommand((Size + 7) / 8, (Size + 7) / 8, 1));
                });
        }

        public void Release()
        {
            _backend.DestroyComputePipeline(_pipeline);
            _backend.DestroyBuffer(_texels);
        }

        public void Dispose() { }
    }

    /// <summary>Renders the scene twice, for an image that nothing of the first frame's setup shows in, and reads its prepass with it.</summary>
    private static (byte[] Image, Vector4[] Prepass) RenderCutouts(IReadbackRenderer backend, PbrRenderer pbr, PbrScene scene, string name)
    {
        pbr.Pipeline.Find<ShadowFeature>()!.MaxDistance = 1000f;
        var capture = new PrepassCapture(backend);
        pbr.Pipeline.Add(capture);
        pbr.SetJointPalette(0, [Matrix4x4.Identity]);
        pbr.RenderFrame(scene);
        pbr.SetJointPalette(0, [Matrix4x4.Identity]);
        var image = Render(backend, pbr, scene, name);
        var prepass = capture.Texels();
        capture.Release();
        return (image, prepass);
    }

    private static int Differing(Vector4[] a, Vector4[] b)
    {
        var count = 0;
        for (var i = 0; i < a.Length; i++)
            if (Vector4.Distance(a[i], b[i]) > 1e-3f) count++;
        return count;
    }

    /// <summary>A masked card upright over a floor, lit from behind so that its shadow falls into view, with occlusion from the
    /// prepass: an image of all three cutouts.</summary>
    private static PbrScene CutoutScene(PbrRenderer pbr, int material, Func<Vector3, Vector2> uv, bool instancing, bool skinned, PbrCamera camera)
    {
        var (vertices, indices) = Procedural.UnitCube();
        var card = Square(new Vector3(0, 1f, 0), Vector3.UnitZ, Vector3.UnitY, 0.8f, uv);
        var joints = new float[4 * 8];
        for (var i = 0; i < joints.Length; i += 8) joints[i + 4] = 1;
        var scene = new PbrScene
        {
            Camera = camera,
            Ambient = new PbrAmbient { Sky = new Vector3(0.3f), Flat = true },
            Tonemap = new PbrTonemap { Mode = PbrTonemapMode.Linear },
            Ssao = new PbrSsao { Enabled = true, Intensity = 1f },
            Instancing = new PbrInstancing { Enabled = instancing },
        };
        scene.Instances.Add(new PbrInstance
        {
            Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, pbr.Materials.AddDefaultMaterial(new Vector4(0.5f, 0.5f, 0.5f, 1), roughness: 1))]),
            Model = Matrix4x4.CreateScale(12, 0.1f, 12) * Matrix4x4.CreateTranslation(0, FloorTop - 0.05f, 0),
        });
        var mesh = new PbrMesh([skinned ? pbr.UploadSkinnedPrimitive(card, joints, s_quad, material) : pbr.UploadPrimitive(card, s_quad, material)]);
        for (var i = 0; i < 2; i++)
            scene.Instances.Add(new PbrInstance { Mesh = mesh, JointOffset = skinned ? 0 : -1, Model = Matrix4x4.CreateTranslation(i * 1.9f - 0.95f, 0, 0) });
        scene.Lights.Add(new PbrLight { Direction = Vector3.Normalize(new Vector3(-0.3f, 0.7f, -0.6f)), Intensity = 1.5f, CastsShadows = true });
        return scene;
    }

    private static PbrMaterialDesc Masked(Mapping mapping) => new PbrMaterialDesc { AlphaMode = PbrAlphaMode.Mask, BaseColorFactor = new Vector4(0.9f, 0.3f, 0.2f, 1f), RoughnessFactor = 1f } with
    {
        Triplanar = mapping == Mapping.Triplanar ? new PbrTriplanar { Scale = 0.6f } : null,
        Height = mapping == Mapping.Parallax ? new PbrHeight { Scale = 0.3f, Steps = 16 } : null,
    };

    /// <summary>From far off a level height map shifts every point alike, so a masked card under it is a plain card with moved
    /// texture coordinates, and a triplanar one a plain card laid out in the world: the image with shading, shadow and occlusion
    /// must be that card's. One that shades by its feature and cuts its depth or shadow without is another image.</summary>
    [Test]
    [MatrixDataSource]
    public async Task a_masked_materials_depth_and_shadow_are_cut_out_where_its_shading_is(
        [Matrix(Mapping.Triplanar, Mapping.Parallax)] Mapping mapping,
        [Matrix(false, true)] bool instancing, [Matrix(false, true)] bool surface, [Matrix(false, true)] bool skinned)
    {
        using var backend = Backend();
        if (backend is null) return;
        TestBackend.PushValidationScope(backend);
        var toward = Vector3.Normalize(new Vector3(1.6f, 2.2f, 2.6f));
        // Its range is tight about the scene, for the depth the occlusion reads and the cascades.
        var camera = Camera(new Vector3(0, 0.8f, 0) + toward * 500f, new Vector3(0, 0.8f, 0), Vector3.UnitY, 4.4f) with
        {
            Projection = PbrMath.Orthographic(4.4f, 1f, 490f, 510f),
        };
        // Constant, so the search ends where the ray is as deep as the map.
        var level = TestImage.Of(1, 1, static (_, _) => new Vector4(0.4f));
        Vector2 Uv(Vector3 p) => new(p.X / 1.6f + 0.5f, 0.5f - (p.Y - 1f) / 1.6f);
        var depth = 1f - level.Sample(Vector2.Zero).X;
        var shift = new Vector2(-toward.X, toward.Y) / toward.Z * (0.3f * depth);

        (byte[] Image, Vector4[] Prepass) Draw(PbrMaterialDesc desc, bool height, Func<Vector3, Vector2> uv, bool asSurface, string name)
        {
            using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
            var program = asSurface ? pbr.RegisterSurfaceShader(PbrSurfaceShader.Load(typeof(MaterialFeatureTests).Assembly, "Shaders.plainSurface")) : 0;
            var material = pbr.Materials.AddMaterial(desc, new PbrMaterialTextures { BaseColor = s_holes.Data, Height = height ? level.Data : null }, program);
            var scene = CutoutScene(pbr, material, uv, instancing, skinned, camera);
            return RenderCutouts(backend, pbr, scene, $"cutout-{mapping}-{instancing}-{surface}-{name}");
        }

        var parallax = mapping == Mapping.Parallax;
        var featured = Draw(Masked(mapping), parallax, Uv, surface, "featured");
        var expected = parallax
            ? Draw(Masked(Mapping.Plain) with { BaseColorUvTransform = PbrUvTransform.Identity with { Offset = shift } }, false, Uv, false, "expected")
            : DrawWorldLaidOut(backend, camera, instancing, skinned);
        var unmoved = Draw(Masked(Mapping.Plain), false, Uv, false, "unmoved");

        var off = Differing(featured.Image, expected.Image, 6);
        var offPrepass = Differing(featured.Prepass, expected.Prepass);
        Console.WriteLine($"{mapping}, instancing {instancing}, surface {surface}, skinned {skinned}: {off} pixels and {offPrepass} prepass texels off, "
            + $"{Differing(featured.Image, unmoved.Image, 6)} and {Differing(featured.Prepass, unmoved.Prepass)} from the unmoved card");
        await Assert.That(TestBackend.PopValidationScope(backend)).IsEmpty();
        // The edge texels where the search's rounding and the camera's not quite parallel rays decide. With the shadow alone cut out
        // where it is without the feature, 791 (triplanar) and 1,184 (parallax) pixels differ.
        await Assert.That(off).IsLessThan(80);
        await Assert.That(offPrepass).IsLessThan(80);
        await Assert.That(Differing(featured.Image, unmoved.Image, 6)).IsGreaterThan(1000);
        await Assert.That(Differing(featured.Prepass, unmoved.Prepass)).IsGreaterThan(500);
    }

    /// <summary>The triplanar card's twin: each instance a mesh of its own with the world's coordinates for its texture's.</summary>
    private static (byte[] Image, Vector4[] Prepass) DrawWorldLaidOut(IReadbackRenderer backend, PbrCamera camera, bool instancing, bool skinned)
    {
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var material = pbr.Materials.AddMaterial(Masked(Mapping.Plain), new PbrMaterialTextures { BaseColor = s_holes.Data });
        var scene = CutoutScene(pbr, material, static _ => Vector2.Zero, instancing, skinned, camera);
        for (var i = 1; i <= 2; i++)
        {
            var x = scene.Instances[i].Model.Translation.X;
            var card = Square(new Vector3(0, 1f, 0), Vector3.UnitZ, Vector3.UnitY, 0.8f, p => new Vector2(p.X + x, -p.Y) * 0.6f);
            scene.Instances[i] = new PbrInstance { Mesh = new PbrMesh([pbr.UploadPrimitive(card, s_quad, material)]), Model = scene.Instances[i].Model };
        }
        return RenderCutouts(backend, pbr, scene, "cutout-triplanar-expected");
    }

    /// <summary>The shadow of a card cut out under parallax is what the camera sees of it, so a local light's kept view is drawn again
    /// when the camera moves, and kept while it stands; a view the card does not reach is kept, as is every view of a card whose
    /// coverage stands still.</summary>
    [Test]
    [Arguments(Mapping.Parallax)]
    [Arguments(Mapping.Triplanar)]
    public async Task a_kept_shadow_view_follows_the_camera_only_under_parallax(Mapping mapping)
    {
        using var backend = Backend();
        if (backend is null) return;
        using var kept = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        using var forced = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        forced.Pipeline.Find<ShadowFeature>()!.ForceRedraw = true;
        PbrScene Build(PbrRenderer pbr)
        {
            var material = pbr.Materials.AddMaterial(Masked(mapping), new PbrMaterialTextures { BaseColor = s_holes.Data, Height = mapping == Mapping.Parallax ? s_height.Data : null });
            var scene = CutoutScene(pbr, material, static p => new Vector2(p.X / 1.6f + 0.5f, 0.5f - (p.Y - 1f) / 1.6f), instancing: true, skinned: false, Perspective(new Vector3(1, 2.4f, 3), new Vector3(0, 0.6f, 0)));
            // Before the cards in the casters' list, and in reach of neither light.
            scene.Instances.Insert(1, new PbrInstance { Mesh = scene.Instances[0].Mesh, Model = Matrix4x4.CreateScale(0.5f) * Matrix4x4.CreateTranslation(-40f, 0.5f, 0f) });
            scene.Lights.Clear();
            // A resolution of its own, so that the camera's distance does not change the view's tile.
            scene.Lights.Add(new PbrLight
            {
                Type = PbrLightType.Spot, Position = new Vector3(-0.8f, 3f, -2.4f), Direction = Vector3.Normalize(new Vector3(-0.3f, 0.7f, -0.8f)), Range = 12f,
                Intensity = 30f, SpotOuterDegrees = 50f, CastsShadows = true, ShadowResolution = 512,
            });
            // Straight down on the floor beside the cards, over neither.
            scene.Lights.Add(new PbrLight
            {
                Type = PbrLightType.Spot, Position = new Vector3(4.5f, 3f, 2f), Direction = Vector3.UnitY, Range = 6f,
                Intensity = 20f, SpotOuterDegrees = 25f, CastsShadows = true, ShadowResolution = 256,
            });
            return scene;
        }
        var scenes = new[] { Build(kept), Build(forced) };
        var shadows = kept.Pipeline.Find<ShadowFeature>()!;
        (int KeptViews, bool Same) Frame()
        {
            var image = Render(backend, kept, scenes[0]);
            var views = shadows.CacheStatistics.KeptViews;
            return (views, image.AsSpan().SequenceEqual(Render(backend, forced, scenes[1])));
        }

        await Assert.That(Frame()).IsEqualTo((0, true));
        await Assert.That(Frame()).IsEqualTo((2, true));
        foreach (var scene in scenes) scene.Camera = Perspective(new Vector3(-1.4f, 1.8f, 3), new Vector3(0, 0.6f, 0));
        await Assert.That(Frame()).IsEqualTo((mapping == Mapping.Parallax ? 1 : 2, true));
        await Assert.That(Frame()).IsEqualTo((2, true));
        // With the list shifted in the same frame by a caster no view holds, the cards are matched by identity instead of by place.
        foreach (var scene in scenes)
        {
            scene.Instances.RemoveAt(1);
            scene.Camera = Perspective(new Vector3(0.4f, 2.2f, 3), new Vector3(0, 0.6f, 0));
        }
        await Assert.That(Frame()).IsEqualTo((mapping == Mapping.Parallax ? 1 : 2, true));
        await Assert.That(Frame()).IsEqualTo((2, true));
    }

    /// <summary>A material extended for its extension textures alone draws through fragment entries that hold none of the features'
    /// code, on every path: as branches it never takes, that code cost it 17% of the Main pass on the Vulkan backend.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task only_a_material_with_a_feature_draws_through_the_entries_that_hold_them(bool surface)
    {
        var backend = new ResourceTrackingRenderer { MaxSampledTexturesPerShaderStage = 48 };
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        var program = surface ? pbr.RegisterSurfaceShader(PbrSurfaceShader.Load(typeof(MaterialFeatureTests).Assembly, "Shaders.plainSurface")) : 0;
        var (vertices, indices) = Procedural.UnitCube();
        var joints = new float[vertices.Length / 12 * 8];
        string[] Entries(PbrMaterialDesc desc, PbrMaterialTextures textures)
        {
            var before = backend.PipelineFragmentEntry.Keys.ToHashSet();
            var material = pbr.Materials.AddMaterial(desc, textures, program);
            if (!pbr.Materials.IsExtended(material)) throw new InvalidOperationException("The material does not draw extended.");
            var rigid = new PbrMesh([pbr.UploadPrimitive(vertices, indices, material)]);
            var skinned = new PbrMesh([pbr.UploadSkinnedPrimitive(vertices, joints, indices, material)]);
            foreach (var instancing in new[] { false, true })
            {
                var scene = Scene(Perspective(new Vector3(0, 0, 6), Vector3.Zero));
                scene.Instancing.Enabled = instancing;
                for (var i = 0; i < 2; i++)
                {
                    scene.Instances.Add(new PbrInstance { Mesh = rigid, Model = Matrix4x4.CreateTranslation(i, 0, 0) });
                    scene.Instances.Add(new PbrInstance { Mesh = skinned, JointOffset = 0, Model = Matrix4x4.CreateTranslation(i, 1, 0) });
                }
                pbr.RenderFrame(scene);
            }
            return [.. backend.PipelineFragmentEntry.Where(entry => !before.Contains(entry.Key)).Select(static entry => entry.Value ?? "")
                .Where(static entry => entry.StartsWith("fragmentMain", StringComparison.Ordinal)).Distinct()];
        }

        // With a coat, so that each of them draws through one program, a surface's or the stock one for coats.
        var plain = new PbrMaterialDesc { Clearcoat = new PbrClearcoat() };
        await Assert.That(Entries(plain, new PbrMaterialTextures { Clearcoat = s_other.Data })).IsEquivalentTo(["fragmentMainUnmasked"]);
        await Assert.That(Entries(plain with { Detail = new PbrDetail() }, default)).IsEmpty().Because("a detail without maps draws with the same pipelines");
        await Assert.That(Entries(plain with { Triplanar = new PbrTriplanar() }, default)).IsEquivalentTo(["fragmentMainUnmaskedFeatured"]);
        await Assert.That(Entries(plain with { Detail = new PbrDetail() }, s_every)).IsEmpty().Because("the features share their pipelines");
        var masked = Entries(plain with { AlphaMode = PbrAlphaMode.Mask, Height = new PbrHeight() }, s_every);
        await Assert.That(masked).Contains("fragmentMainFeatured");
        await Assert.That(masked).DoesNotContain("fragmentMain");
    }

    // ---- What does not apply ----

    /// <summary>The features' maps without their records: bound, and neutral.</summary>
    [Test]
    public async Task a_map_without_its_feature_draws_nothing()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        var plain = Featured(Feature.Detail) with { Detail = null };
        var bare = DrawCube(backend, pbr, plain, s_every with { DetailColor = null, DetailNormal = null, Height = null });
        var mapped = DrawCube(backend, pbr, plain, s_every);
        await Assert.That(Differing(mapped, bare, 1)).IsEqualTo(0);
        await Assert.That(Differing(DrawCube(backend, pbr, Featured(Feature.Detail), s_every), bare, 6)).IsGreaterThan(1500);
    }

    private sealed class Capture : ILogger
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }

    [Test]
    public async Task a_triplanar_material_ignores_its_height_map_and_is_named()
    {
        using var backend = Backend();
        if (backend is null) return;
        var log = new Capture();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size, logger: log);
        var triplanar = Featured(Feature.Triplanar) with { Name = "cliff" };
        var alone = DrawCube(backend, pbr, triplanar, s_every with { Height = null });
        await Assert.That(log.Messages).IsEmpty();
        var both = DrawCube(backend, pbr, triplanar with { Height = new PbrHeight { Scale = 0.2f } }, s_every);
        await Assert.That(both.AsSpan().SequenceEqual(alone)).IsTrue();
        await Assert.That(log.Messages.Count).IsEqualTo(1);
        await Assert.That(log.Messages[0]).Contains("'cliff' is triplanar and has a height map");
    }

    /// <summary>Held to WebGPU's default 16 textures, a device draws each material as it is without the feature, cut out alike in every pass.</summary>
    [Test]
    [Arguments(PbrAlphaMode.Opaque)]
    [Arguments(PbrAlphaMode.Mask)]
    public async Task at_the_default_texture_limit_each_feature_is_left_out(PbrAlphaMode mode)
    {
        using var backend = Backend(limit: 16);
        if (backend is null) return;
        TestBackend.PushValidationScope(backend);
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        byte[] Draw(PbrMaterialDesc desc, PbrMaterialTextures textures) => Render(backend, pbr, CutoutScene(pbr, pbr.Materials.AddMaterial(desc, textures),
            static p => new Vector2(p.X, -p.Y), instancing: true, skinned: false, Perspective(new Vector3(1, 2.4f, 3), new Vector3(0, 0.6f, 0))));
        var plain = Masked(Mapping.Plain) with { AlphaMode = mode };
        var expected = Draw(plain, new PbrMaterialTextures { BaseColor = s_holes.Data });
        foreach (var desc in new[] { plain with { Detail = new PbrDetail() }, plain with { Triplanar = new PbrTriplanar() }, plain with { Height = new PbrHeight { Scale = 0.3f } } })
            await Assert.That(Draw(desc, s_every with { BaseColor = s_holes.Data, Normal = null, Emissive = null }).AsSpan().SequenceEqual(expected)).IsTrue();
        await Assert.That(TestBackend.PopValidationScope(backend)).IsEmpty();
    }
}
