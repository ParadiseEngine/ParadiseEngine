using System.Numerics;

namespace Paradise.Rendering.Pbr.Benchmarks;

/// <summary>The stress scene: a ground plane and instances of displaced spheres at three tessellations
/// over eight shared materials, scattered over a 400 m square under a shadowing sun.</summary>
internal static class StressScene
{
    private static readonly Vector3 s_eye = new(0, 14, 160);

    public static PbrScene Build(PbrRenderer pbr, Options options, int instanceCount)
    {
        var random = new Random(457);
        var materials = Enumerable.Range(0, 8).Select(i => pbr.Materials.AddMaterial(new PbrMaterialDesc
        {
            Name = $"stress{i}",
            BaseColorFactor = new Vector4(0.3f + 0.08f * i, 0.8f - 0.06f * i, 0.4f + (i % 3) * 0.2f, 1f),
            RoughnessFactor = 0.4f + 0.06f * i,
        })).ToArray();
        var meshes = new PbrMesh[options.Meshes];
        for (var m = 0; m < meshes.Length; m++)
        {
            var shape = new Vector4(2 + m % 5, 1 + m % 4, (float)random.NextDouble() * 6f, 0.1f + (float)random.NextDouble() * 0.25f);
            var material = materials[m % materials.Length];
            PbrPrimitive Level(int rings) { var (v, ix) = Sphere(rings, rings * 2, shape); return pbr.UploadPrimitive(v, ix, material); }
            meshes[m] = new PbrMesh([Level(32)])
            {
                Lods = [new PbrMeshLod([Level(16)], 0.08f), new PbrMeshLod([Level(7)], 0.025f)],
            };
        }
        var (cubeVertices, cubeIndices) = Procedural.UnitCube();
        var ground = new PbrMesh([pbr.UploadPrimitive(cubeVertices, cubeIndices, materials[0])]);
        var scene = new PbrScene
        {
            Camera = new PbrCamera
            {
                View = PbrMath.LookAt(s_eye, new Vector3(0, 0, 40), Vector3.UnitY),
                Position = s_eye,
                Projection = PbrMath.Perspective(MathF.PI / 3f, options.Width / (float)options.Height, 0.1f, 600f),
            },
            ClearColor = new ColorRgba(0.4f, 0.55f, 0.75f, 1f),
        };
        scene.Lights.Add(new PbrLight
        {
            Type = PbrLightType.Directional, Direction = Vector3.Normalize(new Vector3(0.4f, 1f, 0.3f)),
            Intensity = 3f, CastsShadows = true, SoftShadows = (options.With & SceneFeatures.SoftShadows) != 0,
        });
        scene.Instances.Add(new PbrInstance { Mesh = ground, Model = Matrix4x4.CreateScale(420f, 0.5f, 420f) * Matrix4x4.CreateTranslation(0, -1f, 0) });
        for (var i = 0; i < instanceCount; i++)
        {
            var scale = 0.5f + (float)random.NextDouble() * 1.5f;
            scene.Instances.Add(new PbrInstance
            {
                Mesh = meshes[random.Next(meshes.Length)],
                Model = Matrix4x4.CreateRotationY((float)random.NextDouble() * MathF.Tau) * Matrix4x4.CreateScale(scale)
                    * Matrix4x4.CreateTranslation((float)random.NextDouble() * 400f - 200f, scale * 0.8f, (float)random.NextDouble() * 400f - 200f),
            });
        }
        AddPointLights(scene, options);
        ApplyFeatures(pbr, scene, options);
        return scene;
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
                var x = columns == 1 ? 0f : -30f + 60f * column / (columns - 1);
                var z = rows == 1 ? (nearZ + farZ) / 2f : nearZ + (farZ - nearZ) * row / (rows - 1);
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

    private static void ApplyFeatures(PbrRenderer pbr, PbrScene scene, Options options)
    {
        var with = options.With;
        scene.Visibility.DepthPrimingEnabled = options.DepthPriming;
        if ((with & SceneFeatures.Ssao) != 0) scene.Ssao.Enabled = true;
        if ((with & SceneFeatures.ContactShadows) != 0) scene.ContactShadows.Enabled = true;
        if ((with & SceneFeatures.Taa) != 0) scene.Taa.Enabled = true;
        if ((with & SceneFeatures.Bloom) != 0) scene.Bloom.Enabled = true;
        if ((with & SceneFeatures.Ssr) != 0) scene.Ssr.Enabled = true;
        if ((with & SceneFeatures.RayTracedAo) != 0) scene.RayTracedAo.Enabled = true;
        if ((with & SceneFeatures.Regroup) != 0) scene.Instancing.PackAndRegroup = true;
        if ((with & SceneFeatures.Fog) != 0)
        {
            // Thin enough that the field stays visible to its far edge.
            scene.Fog.Enabled = true;
            scene.Fog.Density = 0.004f;
            scene.Fog.MaxDistance = 300f;
        }
        if ((with & SceneFeatures.Gi) != 0)
        {
            var gi = pbr.Pipeline.Find<ProbeGiFeature>()!;
            gi.Settings = new PbrGi { Enabled = true, ProbesPerFrame = options.GiProbesPerFrame };
        }
    }

    /// <summary>A sphere of <paramref name="rings"/> by <paramref name="segments"/> quads with its radius rippled by
    /// <paramref name="shape"/>, in the renderer's 12-float vertex layout.</summary>
    private static (float[] Vertices, uint[] Indices) Sphere(int rings, int segments, Vector4 shape)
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
                indices.AddRange([a, b, a + 1, a + 1, b, b + 1]);
            }
        return ([.. vertices], [.. indices]);
    }
}
