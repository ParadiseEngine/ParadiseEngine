using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Paradise.Rendering.Graph;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

public class GiLightHierarchyTests
{
    private const int QueryCount = 256;

    private static PbrLight[] Lights(int count = 64) => Enumerable.Range(0, count).Select(slot => new PbrLight
    {
        Type = slot % 3 == 0 ? PbrLightType.Spot : PbrLightType.Point,
        Position = new Vector3((slot % 8) * 20 - 80, slot / 8 % 8 * 15 - 60, slot % 5 * 18 - 36 + slot / 64 * 90),
        Range = 4 + slot % 4,
        IndirectEnergy = slot % 11 == 0 ? 0 : 1,
    }).ToArray();

    private static Vector4[] Positions(PbrLight[] lights)
    {
        var random = new Random(71);
        return Enumerable.Range(0, QueryCount).Select(index =>
        {
            var light = lights[index % lights.Length];
            var offset = new Vector3((float)random.NextDouble() * 2 - 1,
                (float)random.NextDouble() * 2 - 1, (float)random.NextDouble() * 2 - 1);
            return new Vector4(light.Position + offset * light.Range * (index < 128 ? 0.5f : 5f), 0);
        }).ToArray();
    }

    /// <summary>The slots a walk of the tree finds, sorted.</summary>
    private static int[] Query(GiLightHierarchy hierarchy, Vector3 position, out int visited)
    {
        var slots = new List<int>();
        visited = hierarchy.Query(position, slots);
        slots.Sort();
        return [.. slots];
    }

    private static List<int> BruteForce(IReadOnlyList<PbrLight> lights, Vector3 position)
    {
        var slots = new List<int>();
        for (var slot = 0; slot < lights.Count; slot++)
        {
            var light = lights[slot];
            if (light.IndirectEnergy <= 0 || light.Intensity == 0 || light.Color == Vector3.Zero) continue;
            if (light.Type == PbrLightType.Directional || light.Range <= 0
                || Vector3.Distance(position, light.Position) <= light.Range)
                slots.Add(slot);
        }
        return slots;
    }

    [Test]
    [Arguments(64)]
    [Arguments(FrameUniformsGpu.MaxSceneLights)]
    public async Task world_space_queries_retain_every_contributing_light_and_prune_distant_subtrees(int count)
    {
        var lights = Lights(count);
        var hierarchy = new GiLightHierarchy();
        hierarchy.Build(lights, count);
        var contributing = 0;
        var candidates = 0;
        var visited = 0;
        foreach (var query in Positions(lights))
        {
            var position = new Vector3(query.X, query.Y, query.Z);
            var expected = BruteForce(lights, position);
            var found = Query(hierarchy, position, out var nodes);
            if (expected.Except(found).Any() || found.Distinct().Count() != found.Length)
                throw new InvalidOperationException($"Query at {position}: expected [{string.Join(", ", expected)}] once each, got [{string.Join(", ", found)}].");
            contributing += expected.Count;
            candidates += found.Length;
            visited += nodes;
        }
        await Assert.That(contributing).IsGreaterThan(100);
        await Assert.That(candidates).IsLessThan(QueryCount * 3);
        await Assert.That(visited).IsLessThan(QueryCount * lights.Length / 2);
    }

    [Test]
    public async Task rebuilding_the_tree_every_frame_allocates_nothing()
    {
        var lights = Lights();
        var hierarchy = new GiLightHierarchy();
        hierarchy.Build(lights, lights.Length);
        var before = GC.GetAllocatedBytesForCurrentThread();
        hierarchy.Build(lights, lights.Length);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        await Assert.That(allocated).IsEqualTo(0L);
    }

    [Test]
    public async Task directionals_unlimited_local_ranges_and_signed_energy_preserve_their_slots()
    {
        PbrLight[] lights =
        [
            new() { Type = PbrLightType.Directional },
            new() { Type = PbrLightType.Point, Range = 0 },
            new() { Type = PbrLightType.Spot, Range = -2 },
            new() { Type = PbrLightType.Directional, IndirectEnergy = -1 },
            new() { Type = PbrLightType.Directional, IndirectEnergy = 0 },
            new() { Type = PbrLightType.Directional, Intensity = 0 },
            new() { Type = PbrLightType.Directional, Color = Vector3.Zero },
            new() { Type = PbrLightType.Directional, Intensity = -2 },
            new() { Type = PbrLightType.Directional, Color = -Vector3.One },
        ];
        var hierarchy = new GiLightHierarchy();
        hierarchy.Build(lights, lights.Length);
        int[] expected = [0, 1, 2, 7, 8];
        await Assert.That(Query(hierarchy, new Vector3(1_000_000), out var visited).SequenceEqual(expected)).IsTrue();
        await Assert.That(visited).IsEqualTo(expected.Length);
        hierarchy.Build([], 0);
        await Assert.That(Query(hierarchy, Vector3.Zero, out _)).IsEmpty();
        // A light that reaches everywhere is one node; bounded ones take a branch between any two subtrees as well.
        var most = Lights(FrameUniformsGpu.MaxSceneLights).Select(light => light with { IndirectEnergy = 1 }).ToArray();
        hierarchy.Build(most, most.Length, spatialCulling: false);
        await Assert.That(hierarchy.Nodes.Length).IsEqualTo(most.Length);
        hierarchy.Build(most, most.Length);
        await Assert.That(hierarchy.Nodes.Length).IsEqualTo(most.Length * 2 - 1);
    }

    [Test]
    public async Task range_boundaries_and_large_world_coordinates_are_conservative()
    {
        foreach (var centre in new[] { Vector3.Zero, new Vector3(10000, -70000, 1000000) })
        {
            var hierarchy = new GiLightHierarchy();
            var light = new PbrLight { Type = PbrLightType.Point, Position = centre, Range = 3.7f };
            hierarchy.Build([light], 1);
            foreach (var axis in new[] { Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ })
            {
                await Assert.That(Query(hierarchy, centre + axis * light.Range, out _).Length).IsEqualTo(1);
                await Assert.That(Query(hierarchy, centre - axis * light.Range, out _).Length).IsEqualTo(1);
                await Assert.That(Query(hierarchy, centre + axis * light.Range * 2, out _)).IsEmpty();
            }
        }
    }

    [Test]
    public async Task rebuilding_updates_moving_lights_and_obeys_the_frame_admission_limit()
    {
        var lights = Enumerable.Range(0, 65).Select(slot => new PbrLight
        {
            Type = PbrLightType.Point, Position = new Vector3(slot * 10, 0, 0), Range = 1,
        }).ToArray();
        var hierarchy = new GiLightHierarchy();
        hierarchy.Build(lights, 64);
        await Assert.That(Query(hierarchy, lights[63].Position, out _).Single()).IsEqualTo(63);
        await Assert.That(Query(hierarchy, lights[64].Position, out _)).IsEmpty();
        hierarchy.Build(lights, 65);
        await Assert.That(Query(hierarchy, lights[64].Position, out _).Single()).IsEqualTo(64);
        lights[63] = lights[63] with { Position = new Vector3(-100) };
        hierarchy.Build(lights, 64);
        await Assert.That(Query(hierarchy, new Vector3(630, 0, 0), out _)).IsEmpty();
        await Assert.That(Query(hierarchy, lights[63].Position, out _).Single()).IsEqualTo(63);
    }

    [Test]
    public async Task culling_preserves_the_rendered_gi_picture_exactly()
    {
        IReadbackRenderer backend;
        try { backend = TestBackend.CreateHeadless(96, 96); }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter available: {error.Message}");
            return;
        }
        using var lifetime = backend;
        var culled = RenderRoom(backend, culling: true, intensity: 1);
        var unculled = RenderRoom(backend, culling: false, intensity: 1);
        var noBounce = RenderRoom(backend, culling: true, intensity: 0);
        await Assert.That(culled.SequenceEqual(unculled)).IsTrue();
        await Assert.That(culled.SequenceEqual(noBounce)).IsFalse();
        await Assert.That(culled.Where((_, index) => index % 4 != 3).Any(channel => channel > 20)).IsTrue();
    }

    /// <summary>The room's shadowed light in slot 150, past the froxel masks, bounces what it does in slot 0: the lights
    /// ahead of it are dark.</summary>
    [Test]
    public async Task a_light_far_down_the_scene_bounces_as_it_does_first()
    {
        IReadbackRenderer backend;
        try { backend = TestBackend.CreateHeadless(96, 96); }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter available: {error.Message}");
            return;
        }
        using var lifetime = backend;
        var first = RenderRoom(backend, culling: true, intensity: 1);
        var later = RenderRoom(backend, culling: true, intensity: 1, darkLightsFirst: 150);
        var noBounce = RenderRoom(backend, culling: true, intensity: 0, darkLightsFirst: 150);
        await Assert.That(later.SequenceEqual(first)).IsTrue();
        await Assert.That(later.SequenceEqual(noBounce)).IsFalse();
    }

    /// <summary>One light makes the buffer the tree shares with the probe updates grow by a few words alone, and a second
    /// frame's lights by many: it holds what its bindings name either way, or the device refuses the frame.</summary>
    [Test]
    public async Task a_tree_of_one_light_or_of_many_fits_the_buffer_it_shares()
    {
        IReadbackRenderer backend;
        try { backend = TestBackend.CreateHeadless(96, 96); }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter available: {error.Message}");
            return;
        }
        using var lifetime = backend;
        var tracked = new ResourceTrackingRenderer();
        using (var pbr = new PbrRenderer(tracked, new FeatureSwitches(), 96, 96))
        {
            var scene = LitRoom(pbr);
            var others = scene.Lights.Skip(1).ToArray();
            pbr.BuildTraceGeometry();
            foreach (var count in (int[])[1, 3, 40, 63])
            {
                scene.Lights.RemoveRange(1, scene.Lights.Count - 1);
                scene.Lights.AddRange(others.Take(count - 1));
                pbr.RenderFrame(scene);
                var updates = tracked.Buffers.Values.Single(buffer => buffer.Name == "PbrProbeUpdates");
                await Assert.That(updates.Size).IsEqualTo(pbr.Pipeline.Find<ProbeGiFeature>()!.UpdateBufferBytes);
            }
        }
        var bounce = RenderRoom(backend, culling: true, intensity: 1, lights: 1);
        var noBounce = RenderRoom(backend, culling: true, intensity: 0, lights: 1);
        await Assert.That(bounce.SequenceEqual(noBounce)).IsFalse();
        await Assert.That(bounce.Where((_, index) => index % 4 != 3).Any(channel => channel > 20)).IsTrue();
    }

    private static byte[] RenderRoom(IReadbackRenderer backend, bool culling, float intensity, int darkLightsFirst = 0, int lights = 64)
    {
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 96, 96);
        var scene = LitRoom(pbr);
        scene.Lights.RemoveRange(lights, scene.Lights.Count - lights);
        for (var i = 0; i < darkLightsFirst; i++)
            scene.Lights.Insert(0, new PbrLight { Type = PbrLightType.Point, Position = new Vector3(0, 50, 0), Range = 0.1f, Intensity = 0 });
        var gi = pbr.Pipeline.Find<ProbeGiFeature>()!;
        gi.Settings = gi.Settings with { LightCullingEnabled = culling, Intensity = intensity };
        pbr.BuildTraceGeometry();
        for (var frame = 0; frame < 8; frame++) pbr.RenderFrame(scene);
        return (byte[])backend.ReadbackColor(out _, out _).Clone();
    }

    private static PbrScene LitRoom(PbrRenderer pbr)
    {
        var eye = new Vector3(0, 1, 3);
        var scene = new PbrScene
        {
            Camera = new PbrCamera
            {
                View = PbrMath.LookAt(eye, new Vector3(0, 1, -3), Vector3.UnitY),
                Projection = PbrMath.Perspective(MathF.PI / 3, 1, 0.1f, 100),
                Position = eye,
            },
            Ambient = new PbrAmbient { Flat = true, Sky = Vector3.Zero },
            Tonemap = new PbrTonemap { Mode = PbrTonemapMode.Linear },
        };
        var (vertices, indices) = Procedural.UnitCube();
        var material = pbr.Materials.AddDefaultMaterial(new Vector4(0.6f, 0.6f, 0.6f, 1));
        var mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, material)]);
        foreach (var (scale, position) in new[]
        {
            (new Vector3(8, 0.2f, 8), new Vector3(0, -0.1f, 0)),
            (new Vector3(8, 4, 0.2f), new Vector3(0, 2, -4)),
            (new Vector3(0.2f, 4, 8), new Vector3(-4, 2, 0)),
            (new Vector3(0.2f, 4, 8), new Vector3(4, 2, 0)),
        })
            scene.Instances.Add(new PbrInstance { Mesh = mesh, Model = Matrix4x4.CreateScale(scale) * Matrix4x4.CreateTranslation(position) });
        scene.Lights.Add(new PbrLight
        {
            Type = PbrLightType.Point, Position = new Vector3(0, 2, 0), Range = 6, Intensity = 4,
            Color = new Vector3(0.7f, 0.5f, 0.3f), CastsShadows = true,
        });
        for (var slot = 1; slot < 64; slot++)
            scene.Lights.Add(new PbrLight
            {
                Type = slot % 2 == 0 ? PbrLightType.Spot : PbrLightType.Point,
                Position = new Vector3((slot % 8 - 4) * 12, 2, (slot / 8 - 4) * 12),
                Range = 5, Intensity = 3,
            });
        pbr.Pipeline.Find<ProbeGiFeature>()!.Settings = new PbrGi
        {
            Enabled = true, RaysPerProbe = 64, Hysteresis = 0.4f,
            Volume = new PbrProbeVolume(new Vector3(-3, 0.5f, -3), new Vector3(1.5f, 1, 1.5f), 5, 3, 5),
        };
        return scene;
    }

    [Test]
    public async Task gpu_queries_match_the_cpu_tree_at_offscreen_world_positions()
    {
        IReadbackRenderer backend;
        try { backend = TestBackend.CreateHeadless(16, 16); }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter available: {error.Message}");
            return;
        }
        using var lifetime = backend;
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        var lights = Lights(QueryCount);
        lights[11] = lights[11] with { Type = PbrLightType.Directional, IndirectEnergy = 1 };
        lights[33] = lights[33] with { Range = 0, IndirectEnergy = 1 };
        var queries = Positions(lights);
        var hierarchy = new GiLightHierarchy();
        hierarchy.Build(lights, lights.Length);
        var feature = new QueryFeature(backend, hierarchy, queries);
        pbr.Pipeline.Add(feature, PbrFeatureOrder.GlobalIllumination + 1);
        pbr.RenderFrame(new PbrScene
        {
            Camera = new PbrCamera { View = Matrix4x4.Identity, Projection = Matrix4x4.Identity },
        });
        var actual = MemoryMarshal.Cast<byte, uint>(backend.ReadbackBuffer(feature.Output, 0, QueryCount * QueryFeature.Words * 4)).ToArray();
        var several = 0;
        for (var index = 0; index < queries.Length; index++)
        {
            var query = queries[index];
            // In the order the walk found them: a count, then the slots.
            var expected = new List<int>();
            hierarchy.Query(new Vector3(query.X, query.Y, query.Z), expected);
            var words = actual.AsSpan(index * QueryFeature.Words, QueryFeature.Words);
            var found = words[1..(1 + Math.Min((int)words[0], QueryFeature.Words - 1))].ToArray().Select(slot => (int)slot).ToArray();
            if (words[0] != expected.Count || !found.SequenceEqual(expected))
                throw new InvalidOperationException($"GPU query {index}: expected [{string.Join(", ", expected)}], got {words[0]} [{string.Join(", ", found)}].");
            if (expected.Count > 2) several++;
        }
        await Assert.That(several).IsGreaterThan(0);
        await Assert.That(Unsafe.SizeOf<GiLightNodeGpu>()).IsEqualTo(32);
    }

    private sealed class QueryFeature : IRenderFeature
    {
        private readonly IReadbackRenderer _renderer;
        private readonly ShaderProgramDesc _program;
        private readonly ComputePipelineHandle _pipeline;
        private readonly BufferHandle _tree;
        private readonly BufferHandle _positions;
        private readonly BufferHandle _nodes;
        // As in the probes' buffer, the nodes start past other words.
        private const int FirstWord = 5;
        private readonly ulong _nodeBytes;
        public BufferHandle Output { get; }

        /// <summary>Words a query writes: how many lights it found, then their slots.</summary>
        public const int Words = 16;
        private static readonly ulong s_treeBytes = (ulong)Unsafe.SizeOf<GiLightTreeGpu>();

        public QueryFeature(IReadbackRenderer renderer, GiLightHierarchy hierarchy, Vector4[] positions)
        {
            _renderer = renderer;
            _program = ShaderProgramLoader.Load(typeof(GiLightHierarchyTests).Assembly, "Shaders.giLightFixture");
            _pipeline = renderer.CreateComputePipeline(_program);
            _tree = renderer.CreateBuffer(new BufferDesc("Test.GiLightTree", s_treeBytes, BufferUsage.Uniform | BufferUsage.CopyDst));
            _positions = renderer.CreateBuffer(new BufferDesc("Test.GiLightPositions", QueryCount * 16, BufferUsage.Storage | BufferUsage.CopyDst));
            Output = renderer.CreateBuffer(new BufferDesc("Test.GiLightSlots", QueryCount * Words * 4, BufferUsage.Storage | BufferUsage.CopySrc));
            _nodeBytes = (ulong)(FirstWord + hierarchy.Words) * 8;
            _nodes = renderer.CreateBuffer(new BufferDesc("Test.GiLightNodes", _nodeBytes, BufferUsage.Storage | BufferUsage.CopyDst));
            hierarchy.Upload(renderer, _tree, _nodes, FirstWord);
            renderer.UpdateBuffer<Vector4>(_positions, 0, positions);
        }

        public FeatureDefinition Definition { get; } = new("test.giLightQueries", true);
        public FrameRequirements Requires => FrameRequirements.None;
        public void Resize(uint width, uint height) { }
        public void Setup(in FrameContext frame)
        {
            frame.Graph.AddComputePass("Test.GiLightQueries", RenderPassEvent.GlobalIllumination)
                .BindGroup(0, "Test.GiLightQueries", ShaderPrograms.FindGroup(_program, 0),
                [
                    GraphBinding.Buffer(0, Output, 0, QueryCount * Words * 4),
                    GraphBinding.Buffer(1, _tree, 0, s_treeBytes),
                    GraphBinding.Buffer(2, _positions, 0, QueryCount * 16),
                    GraphBinding.Buffer(3, _nodes, 0, _nodeBytes),
                ])
                .NeverCull()
                .Record(this, Record);
        }

        private static void Record(QueryFeature self, ref PassRecording pass, int _)
        {
            pass.Encoder.SetComputePipeline(self._pipeline);
            pass.SetBindGroup(0);
            pass.Encoder.Dispatch(new DispatchCommand(QueryCount / 64, 1, 1));
        }

        public void Dispose()
        {
            _renderer.DestroyComputePipeline(_pipeline);
            _renderer.DestroyBuffer(_tree);
            _renderer.DestroyBuffer(_positions);
            _renderer.DestroyBuffer(_nodes);
            _renderer.DestroyBuffer(Output);
        }
    }
}
