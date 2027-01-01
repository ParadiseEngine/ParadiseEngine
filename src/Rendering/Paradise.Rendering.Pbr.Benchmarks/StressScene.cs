using System.Numerics;

namespace Paradise.Rendering.Pbr.Benchmarks;

/// <summary>The stress scene: a ground plane and instances of displaced spheres at three tessellations
/// over eight shared materials (or <c>--materials</c> of them), scattered over a 400 m square under a shadowing sun.
/// Options add the workloads the #517 items act on: spot lights, skinned characters, transparent instances and debris.</summary>
internal static class StressScene
{
    /// <summary>Joints in each skinned character, a chain up its body.</summary>
    public const int CharacterJoints = 16;

    /// <summary>The materials the field's meshes take in turn unless <c>--materials</c> says otherwise.</summary>
    public const int DefaultMaterials = 8;

    public const float CharacterHeight = 1.8f;

    /// <summary>The levels of detail each of the field's meshes has unless <c>--levels</c> says otherwise.</summary>
    public const int DefaultLevels = 3;
    public const int MaxLevels = 6;
    // Each level's rings, and the authored screen size below which it takes over from the finer one.
    private static readonly int[] s_rings = [32, 16, 7, 5, 4, 3];
    private static readonly float[] s_screenSizes = [float.PositiveInfinity, 0.08f, 0.025f, 0.012f, 0.006f, 0.003f];
    // The ground is a unit cube scaled to half a metre high and lowered a metre.
    private const float GroundTop = -0.75f;
    private static readonly Vector3 s_eye = new(0, 14, 160);

    public static StressSceneContent Build(PbrRenderer pbr, Options options, int instanceCount)
    {
        var random = new Random(457);
        var materials = Enumerable.Range(0, options.Materials).Select(i => Material(pbr, OfMaterial(options, i), i)).ToArray();
        var meshes = new PbrMesh[options.Meshes];
        for (var m = 0; m < meshes.Length; m++)
        {
            var shape = new Vector4(2 + m % 5, 1 + m % 4, (float)random.NextDouble() * 6f, 0.1f + (float)random.NextDouble() * 0.25f);
            var material = materials[m % materials.Length];
            var spheres = s_rings.Take(options.Levels).Select(rings => Sphere(rings, rings * 2, shape)).ToArray();
            var levels = spheres.Select(sphere => pbr.UploadPrimitive(sphere.Vertices, sphere.Indices, material)).ToArray();
            var lods = new PbrMeshLod[levels.Length - 1];
            var error = 0f;
            for (var level = 1; level < levels.Length; level++)
            {
                if (options.LodError is not null) error = MathF.Max(error, GeometricError(spheres[0].Vertices, spheres[level].Vertices, s_rings[level]));
                lods[level - 1] = options.LodError is null
                    ? new PbrMeshLod([levels[level]], s_screenSizes[level])
                    : PbrMeshLod.ByError([levels[level]], error);
            }
            meshes[m] = new PbrMesh([levels[0]]) { Lods = lods };
        }
        var (cubeVertices, cubeIndices) = Procedural.UnitCube();
        var ground = new PbrMesh([pbr.UploadPrimitive(cubeVertices, cubeIndices, materials[0])]);
        var scene = new PbrScene
        {
            Camera = Camera(options),
            ClearColor = new ColorRgba(0.4f, 0.55f, 0.75f, 1f),
        };
        scene.Lights.Add(new PbrLight
        {
            Type = PbrLightType.Directional, Direction = SunDirection(options),
            Intensity = 3f, CastsShadows = true, SoftShadows = (options.With & SceneFeatures.SoftShadows) != 0,
        });
        scene.Instances.Add(new PbrInstance { Mesh = ground, Model = Matrix4x4.CreateScale(420f, 0.5f, 420f) * Matrix4x4.CreateTranslation(0, -1f, 0) });
        var field = new (int Mesh, PbrInstance Instance)[instanceCount];
        for (var i = 0; i < instanceCount; i++)
        {
            var scale = 0.5f + (float)random.NextDouble() * 1.5f;
            var mesh = random.Next(meshes.Length);
            field[i] = (mesh, new PbrInstance
            {
                Mesh = meshes[mesh],
                Model = Matrix4x4.CreateRotationY((float)random.NextDouble() * MathF.Tau) * Matrix4x4.CreateScale(scale)
                    * Matrix4x4.CreateTranslation((float)random.NextDouble() * 400f - 200f, scale * 0.8f, (float)random.NextDouble() * 400f - 200f),
            });
        }
        // The same instances, the ground's kind first: OfMaterial gives mesh m the kind m % MaterialKinds.
        var ordered = (options.With & SceneFeatures.SortedInstances) != 0 ? field.OrderBy(entry => entry.Mesh % MaterialKinds) : field.AsEnumerable();
        scene.Instances.AddRange(ordered.Select(entry => entry.Instance));
        AddLights(scene, options);
        pbr.LightBudget = Math.Max(pbr.LightBudget, scene.Lights.Count);
        AddDecals(scene, options);
        AddFogVolumes(scene, options);
        pbr.DecalBudget = Math.Max(pbr.DecalBudget, options.Decals);
        pbr.FogVolumeBudget = Math.Max(pbr.FogVolumeBudget, options.FogVolumes);
        AddDebris(pbr, scene, options, materials[3 % materials.Length]);
        AddHighlights(pbr, scene, options);
        AddTransparent(pbr, scene, options, random);
        var characters = AddCharacters(pbr, scene, options, materials[5 % materials.Length]);
        ApplyFeatures(pbr, scene, options);
        if (options.TraceGeometryAtLoad) pbr.BuildTraceGeometry();
        return new StressSceneContent(scene, characters, GeometryBytes(scene));
    }

    private static Vector3 SunDirection(Options options)
    {
        if (options.SunElevation is not { } degrees) return Vector3.Normalize(new Vector3(0.4f, 1f, 0.3f));
        var (up, along) = MathF.SinCos(degrees * (MathF.PI / 180f));
        return new Vector3(0.8f * along, up, 0.6f * along);
    }

    /// <summary>The scene's camera, 14 m above the field's edge and looking down its length.</summary>
    public static PbrCamera Camera(Options options) => new()
    {
        View = PbrMath.LookAt(s_eye, new Vector3(0, 0, 40), Vector3.UnitY),
        Position = s_eye,
        Projection = PbrMath.Perspective(MathF.PI / 3f, options.Width / (float)options.Height, 0.1f, 600f),
    };

    /// <summary>The options' point and spot lights, in the order the scene holds them after its sun. Needs no
    /// renderer, so <see cref="LightGrid"/> places the same lights without drawing anything.</summary>
    public static void AddLights(PbrScene scene, Options options)
    {
        var first = scene.Lights.Count;
        AddPointLights(scene, options);
        AddSpotLights(scene, options);
        for (var i = 0; i < scene.Lights.Count - first; i++)
            if ((i + 1) * options.DarkLights / 100 > i * options.DarkLights / 100) scene.Lights[first + i].Intensity = 0f;
    }

    /// <summary>A light grid's coordinate with the grid grown about <paramref name="centre"/> by
    /// <see cref="Options.LightField"/>; the coordinate itself, to the bit, when the field is not grown.</summary>
    private static float Grown(float value, float centre, float field) =>
        field == 1f ? value : centre + (value - centre) * field;

    /// <summary>Spot lights 6 m above the ground on a grid 25–95 m ahead of the camera, each pointing
    /// straight down at the instances below it.</summary>
    private static void AddSpotLights(PbrScene scene, Options options)
    {
        var count = options.SpotLights;
        if (count == 0) return;
        var columns = (int)MathF.Ceiling(MathF.Sqrt(count));
        var rows = (count + columns - 1) / columns;
        for (var i = 0; i < count; i++)
        {
            var column = i % columns;
            var row = i / columns;
            // Half a cell off the point lights' grid, so a spot light never sits on a point light.
            var x = Grown(columns == 1 ? 5f : -25f + 50f * column / (columns - 1), 0f, options.LightField);
            var z = Grown(rows == 1 ? 100f : 135f - 70f * row / (rows - 1), 100f, options.LightField);
            scene.Lights.Add(new PbrLight
            {
                Type = PbrLightType.Spot,
                Position = new Vector3(x, 6f, z),
                Direction = Vector3.UnitY,
                Color = new Vector3(1f, 0.92f, 0.8f),
                Intensity = 6f,
                Range = 14f,
                SpotOuterDegrees = 40f,
                SpotInnerDegrees = 30f,
                CastsShadows = i < options.ShadowedSpotLights,
                SoftShadows = i < options.ShadowedSpotLights && (options.With & SceneFeatures.SoftShadows) != 0,
            });
        }
    }

    /// <summary>Small objects over the whole field, which project to a pixel or less beyond a few tens of metres.</summary>
    private static void AddDebris(PbrRenderer pbr, PbrScene scene, Options options, int material)
    {
        if (options.Debris == 0) return;
        var random = new Random(517);
        var (vertices, indices) = Sphere(6, 12, new Vector4(3, 2, 0, 0.2f));
        var mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, material)]);
        for (var i = 0; i < options.Debris; i++)
        {
            var size = 0.025f + (float)random.NextDouble() * 0.075f;
            scene.Instances.Add(new PbrInstance
            {
                Mesh = mesh,
                Model = Matrix4x4.CreateScale(size)
                    * Matrix4x4.CreateTranslation((float)random.NextDouble() * 400f - 200f, GroundTop + size, (float)random.NextDouble() * 400f - 200f),
            });
        }
    }

    /// <summary>Small bright spheres between 20 and 130 m ahead of the camera, from the ground to 8 m above it.</summary>
    private static void AddHighlights(PbrRenderer pbr, PbrScene scene, Options options)
    {
        if (options.Highlights == 0) return;
        // The sunlit ground is over white at the default exposure, and hides what falls on it.
        scene.Tonemap.Exposure = 0.3f;
        var random = new Random(655);
        var (vertices, indices) = Sphere(6, 12, default);
        var meshes = Enumerable.Range(0, 3).Select(i => new PbrMesh([pbr.UploadPrimitive(vertices, indices, pbr.Materials.AddMaterial(new PbrMaterialDesc
        {
            Name = $"highlight{i}",
            EmissiveFactor = new Vector3(40f, 30f - 10f * i, 10f + 12f * i),
        }))])).ToArray();
        for (var i = 0; i < options.Highlights; i++)
        {
            var size = 0.025f + (float)random.NextDouble() * 0.075f;
            scene.Instances.Add(new PbrInstance
            {
                Mesh = meshes[i % meshes.Length],
                Model = Matrix4x4.CreateScale(size) * Matrix4x4.CreateTranslation((float)random.NextDouble() * 100f - 50f,
                    GroundTop + size + (float)random.NextDouble() * 8f, 140f - (float)random.NextDouble() * 110f),
            });
        }
    }

    /// <summary>The kinds of material <c>--with mixed-materials</c> takes in turn, each drawn by a program of its own.</summary>
    private const int MaterialKinds = 4;

    /// <summary>The options material <paramref name="i"/> is made by: with <c>--with mixed-materials</c>, one kind in turn.</summary>
    private static Options OfMaterial(Options options, int i) => (options.With & SceneFeatures.MixedMaterials) == 0 ? options : options with
    {
        With = (i % MaterialKinds) switch
        {
            0 => SceneFeatures.None,
            1 => SceneFeatures.DetailMaterials,
            2 => SceneFeatures.CoatTextureMaterials,
            _ => SceneFeatures.ExtendedMaterials | SceneFeatures.SheenMaterials,
        },
    };

    /// <summary>Material <paramref name="i"/>: one of eight looks, tinted from the ninth on by how many times round it is, so
    /// that no two materials draw alike.</summary>
    private static int Material(PbrRenderer pbr, Options options, int i)
    {
        var (look, round) = (i % DefaultMaterials, i / DefaultMaterials);
        var color = new Vector4(0.3f + 0.08f * look, 0.8f - 0.06f * look, 0.4f + (look % 3) * 0.2f, 1f);
        if (round > 0)
        {
            var hue = round * 0.618034f % 1f;
            color *= new Vector4(0.7f + 0.3f * MathF.Cos(MathF.Tau * hue), 0.7f + 0.3f * MathF.Cos(MathF.Tau * (hue - 1f / 3f)),
                0.7f + 0.3f * MathF.Cos(MathF.Tau * (hue + 1f / 3f)), 1f);
        }
        return pbr.Materials.AddMaterial(new PbrMaterialDesc
        {
            Name = $"stress{i}",
            BaseColorFactor = color,
            RoughnessFactor = 0.4f + 0.06f * look,
            Ior = Ior(options), Specular = Specular(options), Clearcoat = Clearcoat(options),
            Sheen = Sheen(options), Anisotropy = Anisotropy(options), Iridescence = Iridescence(options),
            DiffuseTransmission = DiffuseTransmission(options),
            Detail = Detail(options), Triplanar = Triplanar(options), Height = Height(options),
        }, Textures(options));
    }

    private static PbrDiffuseTransmission? DiffuseTransmission(Options options) => (options.With & SceneFeatures.TranslucentMaterials) != 0
        ? new PbrDiffuseTransmission { Factor = 0.5f, ColorFactor = new Vector3(0.6f, 0.9f, 0.3f) }
        : null;

    private static float? Ior(Options options) => (options.With & SceneFeatures.LayeredMaterials) != 0 ? 1.7f : null;

    private static PbrSpecular? Specular(Options options) =>
        (options.With & SceneFeatures.LayeredMaterials) != 0 ? new PbrSpecular { Factor = 0.8f } : null;

    private static PbrClearcoat? Clearcoat(Options options) =>
        (options.With & (SceneFeatures.CoatedMaterials | SceneFeatures.CoatTextureMaterials)) != 0 ? new PbrClearcoat { Factor = 1f, RoughnessFactor = 0.1f } : null;

    private static PbrSheen? Sheen(Options options) =>
        (options.With & SceneFeatures.SheenMaterials) != 0 ? new PbrSheen { ColorFactor = new Vector3(0.5f), RoughnessFactor = 0.4f } : null;

    private static PbrAnisotropy? Anisotropy(Options options) =>
        (options.With & SceneFeatures.AnisotropicMaterials) != 0 ? new PbrAnisotropy { Strength = 0.7f, Rotation = 0.5f } : null;

    private static PbrIridescence? Iridescence(Options options) =>
        (options.With & SceneFeatures.IridescentMaterials) != 0 ? new PbrIridescence { Factor = 1f } : null;

    private static PbrDetail? Detail(Options options) => (options.With & SceneFeatures.DetailMaterials) != 0
        ? new PbrDetail { UvTransform = PbrUvTransform.Identity with { Scale = new Vector2(8f) }, ColorStrength = 0.5f }
        : null;

    private static PbrTriplanar? Triplanar(Options options) =>
        (options.With & SceneFeatures.TriplanarMaterials) != 0 ? new PbrTriplanar { Scale = 0.5f } : null;

    private static PbrHeight? Height(Options options) =>
        (options.With & SceneFeatures.ParallaxMaterials) != 0 ? new PbrHeight { Scale = 0.05f, Steps = 16 } : null;

    /// <summary>A small texture in every extension and feature slot with <c>--with extended-materials</c>, and a map of waves in the
    /// slots of the features turned on.</summary>
    private static PbrMaterialTextures Textures(Options options)
    {
        var textures = SmallTextures(options);
        if ((options.With & SceneFeatures.DetailMaterials) != 0)
            textures = textures with { DetailColor = Waves(TextureFormat.Rgba8UnormSrgb), DetailNormal = Waves(TextureFormat.Rgba8Unorm) };
        if ((options.With & SceneFeatures.ParallaxMaterials) != 0) textures = textures with { Height = Waves(TextureFormat.Rgba8Unorm) };
        if ((options.With & SceneFeatures.CoatTextureMaterials) != 0) textures = textures with { Clearcoat = Waves(TextureFormat.Rgba8Unorm) };
        return textures;
    }

    /// <summary>A 256x256 map with its mips, whose channels wave about their middle.</summary>
    private static CompressedTextureData Waves(TextureFormat format)
    {
        const int size = 256;
        var data = new List<byte>();
        var levels = new List<CompressedTextureMipLevel>();
        for (var width = size; width > 0; width /= 2)
        {
            var offset = data.Count;
            // Waves shorter than a level's texels are gone from it.
            var amplitude = width >= 16 ? 60f : 0f;
            for (var y = 0; y < width; y++)
                for (var x = 0; x < width; x++)
                {
                    var (u, v) = ((x + 0.5f) / width * MathF.Tau, (y + 0.5f) / width * MathF.Tau);
                    data.Add((byte)(128f + amplitude * MathF.Sin(3f * u + MathF.Sin(v))));
                    data.Add((byte)(128f + amplitude * MathF.Sin(4f * v + MathF.Sin(2f * u))));
                    data.Add((byte)(128f + amplitude * MathF.Sin(2f * (u + v))));
                    data.Add(255);
                }
            var length = data.Count - offset;
            levels.Add(new CompressedTextureMipLevel(width, width, offset, length, width * 4, width, width, width));
        }
        return new CompressedTextureData([.. data], size, size, format, 1, 1, 4, [.. levels]);
    }

    private static PbrMaterialTextures SmallTextures(Options options)
    {
        if ((options.With & SceneFeatures.ExtendedMaterials) == 0) return default;
        static CompressedTextureData Texture(byte seed)
        {
            var data = new byte[4 * 4 * 4];
            for (var i = 0; i < data.Length; i++) data[i] = (byte)(seed + i);
            return new CompressedTextureData(data, 4, 4, TextureFormat.Rgba8Unorm, 1, 1, 4,
                [new CompressedTextureMipLevel(4, 4, 0, data.Length, 16, 4, 4, 4)]);
        }
        return new PbrMaterialTextures
        {
            Clearcoat = Texture(0),
            ClearcoatNormal = Texture(10),
            Sheen = Texture(20),
            Anisotropy = Texture(30),
            Specular = Texture(40),
            Iridescence = Texture(50),
            Transmission = Texture(60),
            DetailColor = Texture(70),
            DetailNormal = Texture(80),
            Height = Texture(90),
            DiffuseTransmission = Texture(100),
        };
    }

    /// <summary>Alpha-blended spheres in the near field, 30–130 m ahead of the camera, where they overlap each other and the opaque instances.</summary>
    private static void AddTransparent(PbrRenderer pbr, PbrScene scene, Options options, Random random)
    {
        if (options.Transparent == 0) return;
        var meshes = Enumerable.Range(0, 4).Select(i =>
        {
            var material = pbr.Materials.AddMaterial(new PbrMaterialDesc
            {
                Name = $"glass{i}",
                BaseColorFactor = new Vector4(0.4f + 0.15f * i, 0.7f, 0.9f - 0.15f * i, 0.35f),
                RoughnessFactor = 0.15f,
                Ior = Ior(options), Specular = Specular(options), Clearcoat = Clearcoat(options),
                Sheen = Sheen(options), Anisotropy = Anisotropy(options), Iridescence = Iridescence(options),
                DiffuseTransmission = DiffuseTransmission(options),
                Detail = Detail(options), Triplanar = Triplanar(options), Height = Height(options),
                AlphaMode = PbrAlphaMode.Blend,
            }, Textures(options));
            var (vertices, indices) = Sphere(16, 32, new Vector4(2 + i, 1 + i, 0, 0.1f));
            return new PbrMesh([pbr.UploadPrimitive(vertices, indices, material)]);
        }).ToArray();
        for (var i = 0; i < options.Transparent; i++)
        {
            var scale = 0.5f + (float)random.NextDouble();
            scene.Instances.Add(new PbrInstance
            {
                Mesh = meshes[i % meshes.Length],
                Model = Matrix4x4.CreateScale(scale)
                    * Matrix4x4.CreateTranslation((float)random.NextDouble() * 80f - 40f, scale * 1.5f, 30f + (float)random.NextDouble() * 100f),
            });
        }
    }

    /// <summary>Skinned characters on a grid 30–130 m ahead of the camera, each with a palette of its own; with
    /// <see cref="Options.SkinnedOffView"/>, that share of them, spread evenly through the grid, stand out of view
    /// instead: in turn 15–55 m behind the camera, and 150–190 m to the side of the field, where the camera's
    /// frustum is at most 134 m wide.</summary>
    private static Characters? AddCharacters(PbrRenderer pbr, PbrScene scene, Options options, int material)
    {
        if (options.Skinned == 0) return null;
        var (vertices, jointsWeights, indices) = Character();
        var mesh = new PbrMesh([pbr.UploadSkinnedPrimitive(vertices, jointsWeights, indices, material)]);
        var columns = (int)MathF.Ceiling(MathF.Sqrt(options.Skinned));
        var rows = (options.Skinned + columns - 1) / columns;
        var instances = new PbrInstance[options.Skinned];
        var offView = 0;
        for (var i = 0; i < instances.Length; i++)
        {
            var x = columns == 1 ? 0f : -40f + 80f * (i % columns) / (columns - 1);
            var z = rows == 1 ? 80f : 130f - 100f * (i / columns) / (rows - 1);
            if ((i + 1) * options.SkinnedOffView / 100 > i * options.SkinnedOffView / 100)
            {
                // Behind the camera at z 160, or beside the field: the grid's own place, moved.
                var spot = offView++;
                (x, z) = (spot % 2) == 0
                    ? (x, 175f + 40f * (z - 30f) / 100f)
                    : ((spot / 2 % 2 == 0 ? 1f : -1f) * (150f + (x + 40f) / 2f), z);
            }
            instances[i] = new PbrInstance
            {
                Mesh = mesh,
                Model = Matrix4x4.CreateRotationY(i * 0.7f) * Matrix4x4.CreateTranslation(x, GroundTop, z),
                JointOffset = i * CharacterJoints,
                GiMode = PbrGiMode.Dynamic,
            };
            scene.Instances.Add(instances[i]);
        }
        var characters = new Characters(instances);
        characters.Pose(pbr, 0f);
        return characters;
    }

    /// <summary>Bytes of vertex and index data the scene's distinct primitives hold.</summary>
    private static (long Vertices, long Indices) GeometryBytes(PbrScene scene)
    {
        var primitives = new HashSet<PbrPrimitive>(ReferenceEqualityComparer.Instance);
        foreach (var instance in scene.Instances)
        {
            foreach (var primitive in instance.Mesh.Primitives) primitives.Add(primitive);
            foreach (var lod in instance.Mesh.Lods)
                foreach (var primitive in lod.Primitives) primitives.Add(primitive);
        }
        return (primitives.Sum(p => (long)p.VertexByteLength), primitives.Sum(p => (long)p.IndexByteLength));
    }

    /// <summary>Point lights 2 m above the ground on a grid: in view, between 20 and 100 m ahead of the camera,
    /// or behind it, where their 10 m range reaches no pixel the camera sees.</summary>
    private static void AddPointLights(PbrScene scene, Options options)
    {
        Place(options.PointLights, nearZ: 140f, farZ: 60f, options.ShadowedLights);
        Place(options.OffScreenLights, nearZ: 175f, farZ: 215f, 0);

        void Place(int count, float nearZ, float farZ, int shadowed)
        {
            if (count == 0) return;
            var columns = (int)MathF.Ceiling(MathF.Sqrt(count));
            var rows = (count + columns - 1) / columns;
            for (var i = 0; i < count; i++)
            {
                var column = i % columns;
                var row = i / columns;
                var x = Grown(columns == 1 ? 0f : -30f + 60f * column / (columns - 1), 0f, options.LightField);
                var z = Grown(rows == 1 ? (nearZ + farZ) / 2f : nearZ + (farZ - nearZ) * row / (rows - 1), (nearZ + farZ) / 2f, options.LightField);
                var hue = i * 0.618034f % 1f;
                scene.Lights.Add(new PbrLight
                {
                    Type = PbrLightType.Point,
                    Position = new Vector3(x, 2f, z),
                    Color = new Vector3(0.6f + 0.4f * MathF.Cos(MathF.Tau * hue), 0.6f + 0.4f * MathF.Cos(MathF.Tau * (hue - 1f / 3f)), 0.6f + 0.4f * MathF.Cos(MathF.Tau * (hue + 1f / 3f))),
                    Intensity = 4f,
                    Range = 10f,
                    CastsShadows = i < shadowed,
                    SoftShadows = i < shadowed && (options.With & SceneFeatures.SoftShadows) != 0,
                });
            }
        }
    }

    /// <summary>Where the <paramref name="index"/>-th of <paramref name="count"/> things stands on the point lights' grid:
    /// 60 m across, between 20 and 100 m ahead of the camera.</summary>
    private static (float X, float Z) OnVisibleField(int index, int count)
    {
        var columns = (int)MathF.Ceiling(MathF.Sqrt(count));
        var rows = (count + columns - 1) / columns;
        return (columns == 1 ? 0f : -30f + 60f * (index % columns) / (columns - 1),
            rows == 1 ? 100f : 140f - 80f * (index / columns) / (rows - 1));
    }

    /// <summary>Decals 2.5 m across and 2 m deep projected down onto the ground and the instances standing on it, four
    /// tints by turns, each painted over the one before it where they overlap. Needs no renderer, so
    /// <see cref="VolumeGrid"/> places the same decals without drawing anything.</summary>
    public static void AddDecals(PbrScene scene, Options options)
    {
        var materials = new PbrDecalMaterial[4];
        for (var m = 0; m < materials.Length; m++)
        {
            var hue = m * 0.25f;
            materials[m] = new PbrDecalMaterial
            {
                Color = new Vector4(0.6f + 0.4f * MathF.Cos(MathF.Tau * hue), 0.6f + 0.4f * MathF.Cos(MathF.Tau * (hue - 1f / 3f)),
                    0.6f + 0.4f * MathF.Cos(MathF.Tau * (hue + 1f / 3f)), 0.8f),
                MaterialWeight = 0.5f,
                Roughness = 0.4f,
            };
        }
        // A decal projects along its local -Z: turned to point down.
        var down = Matrix4x4.CreateScale(2.5f, 2.5f, 2f) * Matrix4x4.CreateRotationX(-MathF.PI / 2f);
        for (var i = 0; i < options.Decals; i++)
        {
            var (x, z) = OnVisibleField(i, options.Decals);
            scene.Decals.Volumes.Add(new PbrDecal
            {
                Material = materials[i % materials.Length],
                Model = down * Matrix4x4.CreateRotationY(i * 0.7f) * Matrix4x4.CreateTranslation(x, GroundTop + 0.5f, z),
            });
        }
    }

    /// <summary>Fog volumes 5 m across and 4 m high standing on the ground, in the fog <c>--with fog</c> turns on.</summary>
    public static void AddFogVolumes(PbrScene scene, Options options)
    {
        for (var i = 0; i < options.FogVolumes; i++)
        {
            var (x, z) = OnVisibleField(i, options.FogVolumes);
            scene.FogVolumes.Add(new PbrFogVolume
            {
                Transform = Matrix4x4.CreateScale(5f, 4f, 5f) * Matrix4x4.CreateRotationY(i * 0.7f)
                    * Matrix4x4.CreateTranslation(x, GroundTop + 2f, z),
                Density = 0.15f,
                Albedo = new Vector3(0.9f, 0.95f, 1f),
            });
        }
    }

    private static void ApplyFeatures(PbrRenderer pbr, PbrScene scene, Options options)
    {
        var with = options.With;
        scene.Visibility.DepthPrimingEnabled = options.DepthPriming;
        scene.Lod.MaxErrorPixels = options.LodError ?? scene.Lod.MaxErrorPixels;
        scene.Upscaling.Scale = options.RenderScale;
        scene.Upscaling.Filter = options.Upscaling;
        scene.Visibility.MinScreenPixels = options.MinPixels;
        scene.Visibility.MinShadowTexels = options.MinTexels;
        scene.Visibility.MaterialRecords = options.MaterialRecords;
        scene.Visibility.MaterialRecordThreshold = options.MaterialRecordThreshold;
        var shadows = pbr.Pipeline.Find<ShadowFeature>()!;
        shadows.ShareAtlas = options.ShareShadowAtlas;
        shadows.ViewBudget = options.ShadowViews;
        shadows.AtlasSize = options.ShadowAtlas;
        if ((with & SceneFeatures.Ssao) != 0) scene.Ssao.Enabled = true;
        if ((with & SceneFeatures.ContactShadows) != 0) scene.ContactShadows.Enabled = true;
        if ((with & SceneFeatures.Taa) != 0) scene.Taa.Enabled = true;
        if ((with & SceneFeatures.Bloom) != 0) scene.Bloom.Enabled = true;
        if ((with & SceneFeatures.Ssr) != 0) scene.Ssr.Enabled = true;
        if ((with & SceneFeatures.RayTracedAo) != 0) scene.RayTracedAo.Enabled = true;
        if ((with & SceneFeatures.Regroup) != 0) scene.Instancing.PackAndRegroup = true;
        if ((with & SceneFeatures.SubmissionOrder) != 0) scene.Instancing.OrderByProgram = false;
        if ((with & SceneFeatures.MotionVectors) != 0) scene.MotionVectors.Enabled = true;
        if ((with & SceneFeatures.Fog) != 0 || options.FogVolumes > 0)
        {
            // Thin enough that the field stays visible to its far edge.
            scene.Fog.Enabled = true;
            scene.Fog.Density = 0.004f;
            scene.Fog.MaxDistance = 300f;
            if (options.FogMarch) scene.Fog.Integration = PbrFogIntegration.RayMarch;
        }
        if (options.DofRadius is { } radius)
        {
            scene.DepthOfField.Enabled = true;
            scene.DepthOfField.FocusDistance = 60f;
            (scene.DepthOfField.FocalLengthMm, scene.DepthOfField.FNumber) = options.DofNormalLens ? (50f, 2.8f) : (300f, 0.5f);
            scene.DepthOfField.MaxRadiusPixels = radius;
        }
        if ((with & SceneFeatures.Gi) != 0)
        {
            var gi = pbr.Pipeline.Find<ProbeGiFeature>()!;
            gi.Settings = new PbrGi { Enabled = true, ProbesPerFrame = options.GiProbesPerFrame };
        }
    }

    /// <summary>A capsule-like body 1.8 m tall of 96 rings by 48 segments (4,753 vertices), weighted to a chain
    /// of <see cref="CharacterJoints"/> joints up its height, two joints a vertex.</summary>
    internal static (float[] Vertices, float[] JointsWeights, uint[] Indices) Character()
    {
        const int rings = 96;
        const int segments = 48;
        var (vertices, indices) = Sphere(rings, segments, new Vector4(5, 3, 0, 0.06f));
        var count = vertices.Length / 12;
        var jointsWeights = new float[count * 8];
        for (var v = 0; v < count; v++)
        {
            // Stretch the unit sphere into a body standing on the ground.
            vertices[v * 12] *= 0.35f;
            vertices[v * 12 + 2] *= 0.25f;
            var y = (vertices[v * 12 + 1] + 1f) * 0.5f * CharacterHeight;
            vertices[v * 12 + 1] = y;
            var along = Math.Clamp(y / CharacterHeight * (CharacterJoints - 1), 0f, CharacterJoints - 1);
            var lower = Math.Min((int)along, CharacterJoints - 2);
            var blend = along - lower;
            jointsWeights[v * 8] = lower;
            jointsWeights[v * 8 + 1] = lower + 1;
            jointsWeights[v * 8 + 4] = 1f - blend;
            jointsWeights[v * 8 + 5] = blend;
        }
        return (vertices, jointsWeights, indices);
    }

    /// <summary>The largest distance of a coarser sphere of <paramref name="rings"/> rings from level 0's vertices, each taken to
    /// the point of the coarser surface at its own angles: no less than to the nearest.</summary>
    internal static float GeometricError(float[] fine, float[] coarse, int rings)
    {
        var fineRings = s_rings[0];
        var error = 0f;
        for (var r = 0; r <= fineRings; r++)
            for (var s = 0; s <= fineRings * 2; s++)
            {
                var row = r * rings / (float)fineRings;
                var column = s * rings / (float)fineRings;
                var top = Math.Min((int)row, rings - 1);
                var left = Math.Min((int)column, rings * 2 - 1);
                var (down, right) = (row - top, column - left);
                Vector3 At(int ring, int segment) => Position(coarse, ring * (rings * 2 + 1) + segment);
                // The quad's two triangles meet on the diagonal between its lower left and upper right corners.
                var point = down + right <= 1f
                    ? At(top, left) * (1f - down - right) + At(top, left + 1) * right + At(top + 1, left) * down
                    : At(top + 1, left + 1) * (down + right - 1f) + At(top, left + 1) * (1f - down) + At(top + 1, left) * (1f - right);
                error = MathF.Max(error, Vector3.Distance(point, Position(fine, r * (fineRings * 2 + 1) + s)));
            }
        return error;

        static Vector3 Position(float[] vertices, int vertex) => new(vertices[vertex * 12], vertices[vertex * 12 + 1], vertices[vertex * 12 + 2]);
    }

    /// <summary>A sphere of <paramref name="rings"/> by <paramref name="segments"/> quads with its radius rippled by
    /// <paramref name="shape"/>, in the renderer's 12-float vertex layout.</summary>
    internal static (float[] Vertices, uint[] Indices) Sphere(int rings, int segments, Vector4 shape)
    {
        var vertices = new List<float>((rings + 1) * (segments + 1) * 12);
        for (var r = 0; r <= rings; r++)
        {
            var theta = MathF.PI * r / rings;
            for (var s = 0; s <= segments; s++)
            {
                var phi = MathF.Tau * s / segments;
                var normal = new Vector3(MathF.Sin(theta) * MathF.Cos(phi), MathF.Cos(theta), MathF.Sin(theta) * MathF.Sin(phi));
                var radius = 1f + shape.W * MathF.Sin(shape.X * theta + shape.Z) * MathF.Cos(shape.Y * phi);
                var position = normal * radius;
                vertices.AddRange([position.X, position.Y, position.Z, normal.X, normal.Y, normal.Z,
                    s / (float)segments, r / (float)rings, -MathF.Sin(phi), 0f, MathF.Cos(phi), 1f]);
            }
        }
        var indices = new List<uint>(rings * segments * 6);
        for (var r = 0; r < rings; r++)
            for (var s = 0; s < segments; s++)
            {
                var a = (uint)(r * (segments + 1) + s);
                var b = a + (uint)segments + 1;
                // Counter-clockwise seen from outside, as the vertex normals say: the renderer's front face.
                indices.AddRange([a, a + 1, b, a + 1, b + 1, b]);
            }
        return ([.. vertices], [.. indices]);
    }
}
