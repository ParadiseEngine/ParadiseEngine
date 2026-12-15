using System.Numerics;
using System.Runtime.InteropServices;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>Skinned draws culled by their posed boxes (#541) against the same frames with no culling at all: two
/// renderers on one device draw the same steps, and every texel of their images and motion targets must match.</summary>
/// <remarks>The characters bend out of their bind boxes, cross the cascades, stand half outside the camera, mirror,
/// drop their palettes, come into view by their pose and from behind the camera, under a sun, a spot light and a
/// point light that all cast shadows.</remarks>
public class SkinnedCullingTests
{
    private const uint Size = 96;
    private const int Segments = 4;
    private const float SegmentHeight = 0.45f;

    private static IReadbackRenderer? Backend()
    {
        try { return TestBackend.CreateHeadless(Size, Size); }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter available: {error.Message}");
            return null;
        }
    }

    /// <summary>A column of <see cref="Segments"/> boxes, each following a joint, each seam blended half and half
    /// between the joints below and above it.</summary>
    /// <param name="weightScale">Multiplies every weight, as a tool that does not normalise them would leave them.</param>
    /// <param name="unweightedBase">Leaves the lowest box's vertices without weights, so the shaders keep them in place.</param>
    private static (float[] Vertices, float[] JointsWeights, uint[] Indices) Column(float weightScale = 1f, bool unweightedBase = false)
    {
        var (cube, cubeIndices) = Procedural.UnitCube();
        var count = cube.Length / 12;
        var vertices = new float[Segments * cube.Length];
        var skin = new float[Segments * count * 8];
        var indices = new uint[Segments * cubeIndices.Length];
        for (var s = 0; s < Segments; s++)
        {
            for (var v = 0; v < count; v++)
            {
                var at = (s * count + v) * 12;
                cube.AsSpan(v * 12, 12).CopyTo(vertices.AsSpan(at));
                var top = cube[v * 12 + 1] > 0f;
                vertices[at] *= 0.3f;
                vertices[at + 1] = (cube[v * 12 + 1] + 0.5f + s) * SegmentHeight;
                vertices[at + 2] *= 0.3f;
                var weights = at / 12 * 8;
                var seam = top && s < Segments - 1;
                skin[weights] = s;
                skin[weights + 1] = seam ? s + 1 : 0;
                var scale = unweightedBase && s == 0 ? 0f : weightScale;
                skin[weights + 4] = (seam ? 0.5f : 1f) * scale;
                skin[weights + 5] = (seam ? 0.5f : 0f) * scale;
            }
            for (var i = 0; i < cubeIndices.Length; i++) indices[s * cubeIndices.Length + i] = cubeIndices[i] + (uint)(s * count);
        }
        return (vertices, skin, indices);
    }

    /// <summary>Each joint bent about its pivot and carrying the joints above it, then the whole moved by <paramref name="root"/>.</summary>
    private static Matrix4x4[] Bend(float angle, float twist, Matrix4x4 root)
    {
        var palette = new Matrix4x4[Segments];
        var parent = root;
        for (var j = 0; j < Segments; j++)
        {
            var pivot = new Vector3(0f, j * SegmentHeight, 0f);
            // Row vectors: the joint's own bend about its rest pivot, then its parent's.
            parent = Matrix4x4.CreateRotationZ(angle, pivot) * Matrix4x4.CreateRotationX(twist, pivot) * parent;
            palette[j] = parent;
        }
        return palette;
    }

    private sealed class World : IDisposable
    {
        public readonly PbrRenderer Pbr;
        public readonly MotionCapture Capture;
        public readonly PbrScene Scene;
        public readonly ShadowFeature Shadows;
        public readonly FrustumCullingFeature Frustum;
        public readonly OcclusionCullingFeature Occlusion;
        public readonly List<PbrInstance> Characters = [];
        public readonly PbrInstance Bent;
        public readonly PbrInstance EntersByPose;
        public readonly PbrInstance HalfOutside;
        public readonly PbrInstance Unposed;
        public readonly PbrInstance Behind;
        public readonly PbrInstance CrossesCascades;
        public readonly PbrInstance Sheared;
        public readonly PbrInstance Hidden;
        private readonly int _unposedOffset;

        public World(IReadbackRenderer backend, bool culling, bool instancing, bool occlusion)
        {
            var switches = new FeatureSwitches();
            switches.Set(PbrFeatures.Instancing.Id, instancing);
            Pbr = new PbrRenderer(backend, switches, Size, Size);
            Capture = new MotionCapture(backend, Size);
            Pbr.Pipeline.Add(Capture);
            Shadows = Pbr.Pipeline.Find<ShadowFeature>()!;
            Frustum = Pbr.Pipeline.Find<FrustumCullingFeature>()!;
            Occlusion = Pbr.Pipeline.Find<OcclusionCullingFeature>()!;
            Shadows.CascadeCount = 4;
            Shadows.MaxDistance = 30f;
            Shadows.CasterCullingEnabled = culling;

            var eye = new Vector3(0f, 2.5f, 8f);
            Scene = new PbrScene
            {
                Camera = new PbrCamera
                {
                    Position = eye,
                    View = PbrMath.LookAt(eye, new Vector3(0f, 0.6f, 0f), Vector3.UnitY),
                    Projection = PbrMath.Perspective(MathF.PI / 3f, 1f, 0.1f, 60f),
                },
                Ambient = new PbrAmbient { Sky = new Vector3(0.25f), Flat = true },
                Ssao = new PbrSsao { Enabled = true },
                Tonemap = new PbrTonemap { Mode = PbrTonemapMode.Linear },
                Visibility = new PbrVisibility { FrustumEnabled = culling, OcclusionEnabled = culling && occlusion },
            };
            Scene.Lights.Add(new PbrLight
            {
                Type = PbrLightType.Directional, Direction = Vector3.Normalize(new Vector3(0.4f, 1f, 0.35f)),
                Intensity = 2.5f, CastsShadows = true,
            });
            Scene.Lights.Add(new PbrLight
            {
                Type = PbrLightType.Spot, Position = new Vector3(2.5f, 4f, -1f), Direction = Vector3.UnitY,
                Range = 7f, SpotOuterDegrees = 35f, SpotInnerDegrees = 25f, Intensity = 6f, CastsShadows = true,
            });
            Scene.Lights.Add(new PbrLight
            {
                Type = PbrLightType.Point, Position = new Vector3(-2.5f, 1.8f, -2f), Range = 3.5f, Intensity = 5f,
                Color = new Vector3(1f, 0.7f, 0.5f), CastsShadows = true,
            });

            var materials = Pbr.Materials;
            var grey = materials.AddDefaultMaterial(new Vector4(0.7f, 0.7f, 0.7f, 1f));
            var skinColour = materials.AddDefaultMaterial(new Vector4(0.8f, 0.45f, 0.3f, 1f));
            var (cube, cubeIndices) = Procedural.UnitCube();
            var box = new PbrMesh([Pbr.UploadPrimitive(cube, cubeIndices, grey)]);
            Scene.Instances.Add(new PbrInstance { Mesh = box, Model = Matrix4x4.CreateScale(40f, 0.2f, 40f) * Matrix4x4.CreateTranslation(0f, -0.1f, 0f) });
            // The wall the hidden character stands behind.
            Scene.Instances.Add(new PbrInstance { Mesh = box, Model = Matrix4x4.CreateScale(3.5f, 3f, 0.2f) * Matrix4x4.CreateTranslation(3f, 1.5f, -6f) });

            PbrMesh Skinned((float[] Vertices, float[] JointsWeights, uint[] Indices) column) =>
                new([Pbr.UploadSkinnedPrimitive(column.Vertices, column.JointsWeights, column.Indices, skinColour)]);
            var plain = Skinned(Column());
            PbrInstance Add(PbrMesh mesh, Matrix4x4 model)
            {
                var instance = new PbrInstance { Mesh = mesh, Model = model, JointOffset = Characters.Count * Segments };
                Characters.Add(instance);
                Scene.Instances.Add(instance);
                return instance;
            }

            Bent = Add(plain, Matrix4x4.CreateTranslation(-1.5f, 0f, 0f));
            // Out of the camera's frustum in its bind pose; its palette carries it in.
            EntersByPose = Add(plain, Matrix4x4.CreateTranslation(-6.6f, 0f, 0f));
            HalfOutside = Add(plain, Matrix4x4.CreateTranslation(4.55f, 0f, 0f));
            Unposed = Add(plain, Matrix4x4.CreateTranslation(1.2f, 0f, -1.5f));
            _unposedOffset = Unposed.JointOffset;
            Unposed.JointOffset = -1;
            Add(plain, Matrix4x4.CreateScale(-1f, 1f, 1f) * Matrix4x4.CreateTranslation(0.3f, 0f, -2.5f));
            Behind = Add(plain, Matrix4x4.CreateTranslation(0f, 0f, 11f));
            CrossesCascades = Add(plain, Matrix4x4.CreateTranslation(0.8f, 0f, -4f));
            Sheared = Add(plain, Matrix4x4.CreateTranslation(2.5f, 0f, -1f));
            Add(Skinned(Column(weightScale: 1.3f)), Matrix4x4.CreateTranslation(-2.8f, 0f, -3f));
            Add(Skinned(Column(unweightedBase: true)), Matrix4x4.CreateTranslation(-0.5f, 0f, -4f));
            Hidden = Add(plain, Matrix4x4.CreateTranslation(3f, 0f, -8f));
            Add(plain, Matrix4x4.CreateTranslation(30f, 0f, -10f));
        }

        public void Pose(int step)
        {
            foreach (var character in Characters)
            {
                var offset = character == Unposed ? _unposedOffset : character.JointOffset;
                if (offset < 0) continue;
                var index = offset / Segments;
                var palette = Bend(0.35f + 0.05f * step + 0.03f * index, 0.1f * MathF.Sin(step + index), Matrix4x4.Identity);
                if (character == EntersByPose)
                    palette = Bend(-0.2f, 0f, Matrix4x4.CreateTranslation(step >= 2 ? 2.8f : 0f, 0f, 0f));
                if (character == Sheared)
                {
                    for (var j = 0; j < palette.Length; j++)
                    {
                        var shear = new Matrix4x4(1.2f, 0.3f, 0f, 0.4f, 0.25f, 0.8f, 0.1f, -0.2f, 0f, 0.2f, 1.1f, 0.3f, 0f, 0f, 0f, 1.7f);
                        palette[j] = shear * palette[j];
                        palette[j].M44 = 2.5f;
                    }
                }
                Pbr.SetJointPalette(offset, palette);
            }
        }

        public (byte[] Color, byte[] Motion) Render(IReadbackRenderer backend)
        {
            Pbr.RenderFrame(Scene);
            return (backend.ReadbackColor(out _, out _).ToArray(), Capture.Read());
        }

        public void Dispose() => Pbr.Dispose();
    }

    private static string FirstDifference(byte[] culled, byte[] unculled, int texelBytes)
    {
        var differing = 0;
        var first = -1;
        for (var i = 0; i < culled.Length; i += texelBytes)
        {
            if (culled.AsSpan(i, texelBytes).SequenceEqual(unculled.AsSpan(i, texelBytes))) continue;
            differing++;
            if (first < 0) first = i / texelBytes;
        }
        return differing == 0 ? string.Empty : $"{differing} texels differ; first at ({first % Size}, {first / Size})";
    }

    /// <summary>A row of instances of one primitive, every other one behind the camera.</summary>
    private sealed class Row : IDisposable
    {
        public const int Count = 16;
        public readonly PbrRenderer Pbr;
        public readonly PbrScene Scene;

        public Row(IReadbackRenderer backend, bool skinned, bool occlusion, bool culling)
        {
            Pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
            var eye = new Vector3(0f, 1f, 6f);
            Scene = new PbrScene
            {
                Camera = new PbrCamera
                {
                    Position = eye,
                    View = PbrMath.LookAt(eye, new Vector3(0f, 0.8f, 0f), Vector3.UnitY),
                    Projection = PbrMath.Perspective(MathF.PI / 3f, 1f, 0.1f, 60f),
                },
                Ambient = new PbrAmbient { Sky = new Vector3(0.25f), Flat = true },
                Tonemap = new PbrTonemap { Mode = PbrTonemapMode.Linear },
                Visibility = new PbrVisibility { FrustumEnabled = culling, OcclusionEnabled = culling && occlusion },
            };
            Scene.Lights.Add(new PbrLight
            {
                Type = PbrLightType.Directional, Direction = Vector3.Normalize(new Vector3(0.4f, 1f, 0.35f)), Intensity = 2.5f,
            });
            var material = Pbr.Materials.AddDefaultMaterial(new Vector4(0.8f, 0.45f, 0.3f, 1f));
            PbrMesh mesh;
            if (skinned)
            {
                var column = Column();
                mesh = new PbrMesh([Pbr.UploadSkinnedPrimitive(column.Vertices, column.JointsWeights, column.Indices, material)]);
            }
            else
            {
                var (cube, cubeIndices) = Procedural.UnitCube();
                mesh = new PbrMesh([Pbr.UploadPrimitive(cube, cubeIndices, material)]);
            }
            for (var i = 0; i < Count; i++)
            {
                // Behind the camera, for odd i, the instance's place in the row moved 12 m back.
                var at = Matrix4x4.CreateTranslation(-3f + i * 0.4f, 0f, i % 2 == 0 ? 0f : 12f);
                var instance = new PbrInstance
                {
                    Mesh = mesh,
                    Model = skinned ? at : Matrix4x4.CreateScale(0.3f, 1.5f, 0.3f) * Matrix4x4.CreateTranslation(0f, 0.75f, 0f) * at,
                    JointOffset = skinned ? i * Segments : -1,
                };
                Scene.Instances.Add(instance);
                if (skinned) Pbr.SetJointPalette(instance.JointOffset, Bend(0.2f + 0.02f * i, 0.05f * i, Matrix4x4.Identity));
            }
        }

        public byte[] Render(IReadbackRenderer backend)
        {
            Pbr.RenderFrame(Scene);
            return backend.ReadbackColor(out _, out _).ToArray();
        }

        public void Dispose() => Pbr.Dispose();
    }

    /// <summary>Visible instances of one primitive batch into one call however many culled ones lie between them
    /// (#541): culled draws do not end a run, and the run lists the slots of the visible ones.</summary>
    [Test]
    [Arguments(true, false)]
    [Arguments(true, true)]
    [Arguments(false, false)]
    [Arguments(false, true)]
    public async Task visible_instances_between_culled_ones_draw_in_one_call(bool skinned, bool occlusion)
    {
        using var backend = Backend();
        if (backend is null) return;
        using var culled = new Row(backend, skinned, occlusion, culling: true);
        using var unculled = new Row(backend, skinned, occlusion, culling: false);
        for (var frame = 0; frame < 2; frame++)
        {
            var image = culled.Render(backend);
            var instancing = culled.Pbr.Pipeline.Find<InstancingFeature>()!;
            var (calls, batched) = (instancing.DrawCalls, instancing.BatchedInstances);
            var reference = unculled.Render(backend);

            await Assert.That(culled.Pbr.Pipeline.Find<FrustumCullingFeature>()!.CulledDrawCount).IsEqualTo(Row.Count / 2);
            // Occlusion without a first instance for indirect draws draws every draw on its own, culled or not.
            var batches = !occlusion || backend.SupportsIndirectFirstInstance;
            await Assert.That(calls).IsEqualTo(batches ? 1 : Row.Count / 2);
            await Assert.That(batched).IsEqualTo(batches ? Row.Count / 2 : 0);
            await Assert.That(unculled.Pbr.Pipeline.Find<InstancingFeature>()!.DrawCalls).IsEqualTo(1);
            await Assert.That(FirstDifference(image, reference, 4)).IsEqualTo(string.Empty);
        }
    }

    [Test]
    [Arguments(true, true)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    public async Task culling_by_posed_boxes_draws_what_drawing_everything_draws(bool instancing, bool occlusion)
    {
        using var backend = Backend();
        if (backend is null) return;
        using var culled = new World(backend, culling: true, instancing, occlusion);
        using var unculled = new World(backend, culling: false, instancing, occlusion);
        World[] worlds = [culled, unculled];

        (string Name, Action<World> Change)[] steps =
        [
            ("first frame", static _ => { }),
            ("the palettes change", static _ => { }),
            ("a pose carries a character into view", static _ => { }),
            ("a character comes from behind the camera", static w => w.Behind.Model = Matrix4x4.CreateTranslation(-0.6f, 0f, 3f)),
            ("a character walks through the cascades", static w => w.CrossesCascades.Model *= Matrix4x4.CreateTranslation(0f, 0f, -5f)),
            // The palette the unposed character takes is no longer written: it keeps its last matrices.
            ("an unposed character takes a posed one's palette, and that one drops it", static w =>
                (w.Unposed.JointOffset, w.Bent.JointOffset) = (w.Bent.JointOffset, -1)),
            ("a character walks farther and half out of the camera", static w =>
            {
                w.CrossesCascades.Model *= Matrix4x4.CreateTranslation(0f, 0f, -9f);
                w.HalfOutside.Model *= Matrix4x4.CreateTranslation(0.2f, 0f, 0f);
            }),
            ("steady", static _ => { }),
        ];

        var cameraCulled = 0;
        var shadowCulled = 0;
        var differences = new List<string>();
        for (var s = 0; s < steps.Length; s++)
        {
            var results = new (byte[] Color, byte[] Motion)[2];
            for (var w = 0; w < worlds.Length; w++)
            {
                steps[s].Change(worlds[w]);
                worlds[w].Pose(s);
                results[w] = worlds[w].Render(backend);
            }
            foreach (var (what, difference) in new[] { ("color", FirstDifference(results[0].Color, results[1].Color, 4)),
                ("motion", FirstDifference(results[0].Motion, results[1].Motion, 16)) })
                if (difference.Length > 0) differences.Add($"{steps[s].Name}, {what}: {difference}");
            cameraCulled += culled.Frustum.CulledDrawCount;
            shadowCulled += culled.Shadows.CulledDrawCount;
            await Assert.That(unculled.Frustum.CulledDrawCount + unculled.Shadows.CulledDrawCount).IsEqualTo(0);
        }
        if (differences.Count > 0) throw new InvalidOperationException("Culling changed the frames: " + string.Join("; ", differences));

        // Skinned draws were culled, not merely drawn: the camera's culls are all characters', since the ground
        // and the wall are in view; and the characters' boxes reached the occlusion test.
        await Assert.That(cameraCulled).IsGreaterThanOrEqualTo(steps.Length);
        if (occlusion)
        {
            var frame = culled.Pbr.FrameForTest;
            var bounds = culled.Occlusion.Bounds;
            var projected = 0;
            for (var i = 0; i < bounds.Length; i++)
                if (frame.Opaque[i].Primitive.Skinned && bounds[i].Projected != 0) projected++;
            await Assert.That(projected).IsGreaterThan(4);
        }

        // Without the ground and the wall, every shadow cull is a character's.
        culled.Scene.Instances.RemoveAll(instance => !instance.Mesh.Primitives[0].Skinned);
        culled.Pose(steps.Length);
        culled.Render(backend);
        await Assert.That(culled.Shadows.CulledDrawCount).IsGreaterThan(0);
        await Assert.That(shadowCulled).IsGreaterThan(0);
    }
}
