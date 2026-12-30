using System.Numerics;
using System.Runtime.InteropServices;
using Paradise.Features;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>The posed box of a skinned primitive (#541) holds every vertex the skinned shaders place, under palettes a
/// host can set: scaled, sheared, mirrored and non-affine joints, weights that do not sum to one or to anything.</summary>
public class SkinBoundsTests
{
    private const int Stride = 20;

    /// <summary>A vertex as <c>pbr.slang</c>'s <c>skinMatrix</c> and its twins place it, in single precision.</summary>
    private static Vector3 ShaderPosition(ReadOnlySpan<float> vertex, ReadOnlySpan<Matrix4x4> palette, int offset)
    {
        var position = new Vector3(vertex[0], vertex[1], vertex[2]);
        var total = vertex[16] + vertex[17] + vertex[18] + vertex[19];
        if (total <= 0.0001f || offset < 0) return position;
        var skin = palette[offset + (int)vertex[12]] * vertex[16]
            + palette[offset + (int)vertex[13]] * vertex[17]
            + palette[offset + (int)vertex[14]] * vertex[18]
            + palette[offset + (int)vertex[15]] * vertex[19];
        var posed = Vector4.Transform(new Vector4(position, 1f), skin);
        return new Vector3(posed.X, posed.Y, posed.Z);
    }

    private static float[] RandomMesh(Random random, int vertices, int joints, Func<Random, float> weightSum)
    {
        var data = new float[vertices * Stride];
        for (var v = 0; v < vertices; v++)
        {
            var at = v * Stride;
            for (var k = 0; k < 3; k++) data[at + k] = (float)(random.NextDouble() * 4 - 2);
            var sum = weightSum(random);
            var raw = new float[4];
            var used = random.Next(1, 5);
            for (var k = 0; k < used; k++) raw[k] = (float)random.NextDouble();
            var rawSum = raw.Sum();
            for (var k = 0; k < 4; k++)
            {
                data[at + 12 + k] = random.Next(joints);
                data[at + 16 + k] = rawSum > 0 ? raw[k] / rawSum * sum : 0f;
            }
        }
        return data;
    }

    private static Matrix4x4 RandomJoint(Random random)
    {
        float Next(float low, float high) => low + (float)random.NextDouble() * (high - low);
        var m = Matrix4x4.CreateScale(Next(0.2f, 3f), Next(0.2f, 3f), Next(-3f, 3f))
            * Matrix4x4.CreateFromYawPitchRoll(Next(0, MathF.Tau), Next(0, MathF.Tau), Next(0, MathF.Tau))
            * new Matrix4x4(1, Next(-1, 1), 0, 0, Next(-1, 1), 1, 0, 0, 0, Next(-1, 1), 1, 0, 0, 0, 0, 1)
            * Matrix4x4.CreateTranslation(Next(-50, 50), Next(-50, 50), Next(-50, 50));
        // The shaders drop the blend's w, so a projective column moves nothing.
        m.M14 = Next(-2, 2);
        m.M24 = Next(-2, 2);
        m.M34 = Next(-2, 2);
        m.M44 = Next(-2, 2);
        return m;
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    public async Task the_posed_box_holds_every_vertex_the_shaders_place(int weights)
    {
        var random = new Random(541 + weights);
        Func<Random, float> sum = weights switch
        {
            0 => static _ => 1f,
            // Weights a tool left unnormalised, both ways.
            1 => static r => 0.5f + (float)r.NextDouble() * 1.5f,
            // Vertices the shaders leave in place, or blend with a sum at their threshold.
            _ => static r => r.Next(4) switch { 0 => 0f, 1 => 0.0001f, 2 => 0.00011f, _ => 1f },
        };
        const int Joints = 9;
        const int Offset = 5;
        var palette = new Matrix4x4[Offset + Joints + 3];
        var checkedVertices = 0;
        for (var trial = 0; trial < 200; trial++)
        {
            var mesh = RandomMesh(random, 64, Joints, sum);
            var bounds = SkinBounds.Build(mesh, Stride, PbrRenderer.MaxSkinnedJoints);
            await Assert.That(bounds.Bounded).IsTrue();
            for (var j = 0; j < palette.Length; j++) palette[j] = RandomJoint(random);
            if (!bounds.TryPose(palette, Offset, out var min, out var max))
                throw new InvalidOperationException("A finite palette left a bounded primitive unbounded.");
            for (var v = 0; v < mesh.Length; v += Stride)
            {
                var p = ShaderPosition(mesh.AsSpan(v, Stride), palette, Offset);
                if (!(p.X >= min.X && p.Y >= min.Y && p.Z >= min.Z && p.X <= max.X && p.Y <= max.Y && p.Z <= max.Z))
                    throw new InvalidOperationException($"Trial {trial}: vertex {v / Stride} at {p} lies outside {min}..{max}.");
                checkedVertices++;
            }
        }
        await Assert.That(checkedVertices).IsEqualTo(200 * 64);
    }

    [Test]
    public async Task the_posed_box_follows_the_joints_rather_than_the_bind_pose()
    {
        // Two vertices a metre apart, each on a joint of its own.
        float[] mesh =
        [
            0, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0,
            0, 1, 0, 0, 1, 0, 0, 0, 1, 0, 0, 1, 1, 0, 0, 0, 1, 0, 0, 0,
        ];
        var bounds = SkinBounds.Build(mesh, Stride, PbrRenderer.MaxSkinnedJoints);
        Matrix4x4[] palette = [Matrix4x4.Identity, Matrix4x4.CreateTranslation(10, -1, 0)];
        await Assert.That(bounds.TryPose(palette, 0, out var min, out var max)).IsTrue();
        await Assert.That(min.X).IsEqualTo(0f).Within(1e-3f);
        await Assert.That(max.X).IsEqualTo(10f).Within(1e-3f);
        await Assert.That(max.Y).IsEqualTo(0f).Within(1e-3f);
        await Assert.That(max.Y - min.Y).IsLessThan(1e-3f);
        await Assert.That(bounds.JointCount).IsEqualTo(2);
    }

    [Test]
    public async Task weights_and_joints_no_box_can_promise_leave_the_primitive_unbounded()
    {
        float[] Vertex(float joint, float weight, float x = 0f) =>
            [x, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 1, joint, 0, 0, 0, weight, 1 - weight, 0, 0];
        await Assert.That(SkinBounds.Build(Vertex(0, -0.5f), Stride, 64).Bounded).IsFalse();
        await Assert.That(SkinBounds.Build(Vertex(0, float.NaN), Stride, 64).Bounded).IsFalse();
        await Assert.That(SkinBounds.Build(Vertex(1.5f, 0.5f), Stride, 64).Bounded).IsFalse();
        await Assert.That(SkinBounds.Build(Vertex(-1f, 0.5f), Stride, 64).Bounded).IsFalse();
        await Assert.That(SkinBounds.Build(Vertex(64f, 0.5f), Stride, 64).Bounded).IsFalse();
        await Assert.That(SkinBounds.Build(Vertex(0, 0.5f, float.PositiveInfinity), Stride, 64).Bounded).IsFalse();

        var bounds = SkinBounds.Build(Vertex(3, 1f), Stride, 64);
        await Assert.That(bounds.Bounded).IsTrue();
        await Assert.That(bounds.JointSpan).IsEqualTo(4);
        var palette = Enumerable.Repeat(Matrix4x4.Identity, 8).ToArray();
        await Assert.That(bounds.TryPose(palette, 4, out _, out _)).IsTrue();
        // The slice reaches past the palette, or starts before it: the shaders read what no box knows.
        await Assert.That(bounds.TryPose(palette, 5, out _, out _)).IsFalse();
        await Assert.That(bounds.TryPose(palette, -1, out _, out _)).IsFalse();
        // A non-finite matrix the vertex names, even with weight zero, turns its blend into NaN.
        palette[4 + 3].M42 = float.NaN;
        await Assert.That(bounds.TryPose(palette, 4, out _, out _)).IsFalse();
        palette[4].M11 = float.PositiveInfinity;
        await Assert.That(bounds.TryPose(palette, 1, out _, out _)).IsFalse();
        // The projective column never reaches a position.
        palette[4 + 3] = Matrix4x4.Identity;
        palette[4].M11 = 1f;
        palette[4 + 3].M44 = float.NaN;
        await Assert.That(bounds.TryPose(palette, 4, out _, out _)).IsTrue();
    }

    [Test]
    public async Task a_vertex_without_weights_stays_where_it_was_uploaded()
    {
        float[] mesh =
        [
            5, 5, 5, 0, 1, 0, 0, 0, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0,
            0, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0,
        ];
        var bounds = SkinBounds.Build(mesh, Stride, 64);
        await Assert.That(bounds.TryPose([Matrix4x4.CreateTranslation(-3, 0, 0)], 0, out var min, out var max)).IsTrue();
        await Assert.That(min.X).IsEqualTo(-3f).Within(1e-3f);
        await Assert.That(max).IsEqualTo(new Vector3(5f));
    }

    [Test]
    public async Task posing_a_frame_s_skinned_draws_allocates_nothing()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        var mesh = RandomMesh(new Random(5), 200, 16, static _ => 1f);
        var indices = Enumerable.Range(0, 198).Select(i => (uint)i).ToArray();
        var skinned = new PbrMesh([pbr.UploadSkinnedPrimitive(mesh, indices, pbr.Materials.AddDefaultMaterial(Vector4.One))]);
        var scene = new PbrScene();
        for (var i = 0; i < 64; i++)
            scene.Instances.Add(new PbrInstance { Mesh = skinned, Model = Matrix4x4.CreateTranslation(i, 0, 0), JointOffset = i * 16 });
        var palettes = Enumerable.Range(0, 64 * 16).Select(i => Matrix4x4.CreateRotationZ(i * 0.01f)).ToArray();
        var frame = new PbrFrameData();
        var view = Matrix4x4.Identity;
        frame.Extract(scene, pbr.Materials, view, view, palettes, instancingEnabled: true, viewHeight: 16);

        var before = GC.GetAllocatedBytesForCurrentThread();
        frame.Extract(scene, pbr.Materials, view, view, palettes, instancingEnabled: true, viewHeight: 16);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        await Assert.That(allocated).IsEqualTo(0L);
        await Assert.That(frame.Opaque.Count).IsEqualTo(64);
        foreach (var draw in frame.Opaque) await Assert.That(frame.TryPosedBounds(draw, out _, out _)).IsTrue();
    }

    /// <summary>A palette write made during a frame, after extraction posed its boxes, reaches the next frame: the frame
    /// uploads the palette its culling bounded.</summary>
    [Test]
    public async Task a_palette_written_during_a_frame_waits_for_the_next()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        var (vertices, indices) = Procedural.UnitCube();
        var scene = new PbrScene();
        scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([pbr.UploadPrimitive(vertices, indices, pbr.Materials.AddDefaultMaterial(Vector4.One))]) });
        var late = Matrix4x4.CreateTranslation(4, 5, 6);
        var writer = new PaletteWriter(pbr, late);
        pbr.Pipeline.Add(writer);
        var palette = backend.Buffers.Single(pair => pair.Value.Name == "PbrJointPalettes").Key;

        pbr.SetJointPalette(1, [Matrix4x4.CreateScale(2)]);
        pbr.RenderFrame(scene);
        await Assert.That(MemoryMarshal.Read<Matrix4x4>(backend.BufferData[palette].AsSpan(64))).IsEqualTo(Matrix4x4.CreateScale(2));
        await Assert.That(MemoryMarshal.Read<Matrix4x4>(backend.BufferData[palette])).IsEqualTo(Matrix4x4.Identity);

        writer.Enabled = false;
        pbr.RenderFrame(scene);
        await Assert.That(MemoryMarshal.Read<Matrix4x4>(backend.BufferData[palette])).IsEqualTo(late);
    }

    public enum FrameFault { None, Extraction, Setup, BeforeSubmit, EndFrame }

    /// <summary>A frame that throws after extraction captured the palette, extraction included, still applies the
    /// writes it held and stops holding: a write between frames reaches the next frame, as it would have without it.</summary>
    [Test]
    [Arguments(FrameFault.Extraction)]
    [Arguments(FrameFault.Setup)]
    [Arguments(FrameFault.BeforeSubmit)]
    [Arguments(FrameFault.EndFrame)]
    public async Task a_frame_that_throws_still_applies_the_palette_writes_it_held(FrameFault fault)
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        var (vertices, indices) = Procedural.UnitCube();
        var primitive = pbr.UploadPrimitive(vertices, indices, pbr.Materials.AddDefaultMaterial(Vector4.One));
        var scene = new PbrScene();
        scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([primitive]) });
        // Extraction asks every draw's material whether it blends; an unknown one throws there.
        var unknownMaterial = new PbrInstance { Mesh = new PbrMesh([primitive with { MaterialId = 999 }]) };
        if (fault == FrameFault.Extraction) scene.Instances.Add(unknownMaterial);
        var held = Matrix4x4.CreateTranslation(4, 5, 6);
        var writer = new FaultingWriter(pbr, held, fault);
        pbr.Pipeline.Add(writer);
        var palette = backend.Buffers.Single(pair => pair.Value.Name == "PbrJointPalettes").Key;

        var error = await Assert.That(() => pbr.RenderFrame(scene)).Throws<Exception>();
        await Assert.That(writer.Held).IsEqualTo(fault != FrameFault.Extraction);
        if (fault == FrameFault.Extraction) await Assert.That(error!.StackTrace).Contains("PbrFrameData.Extract");

        var between = Matrix4x4.CreateScale(3);
        pbr.SetJointPalette(2, [between]);
        writer.Fault = FrameFault.None;
        writer.Enabled = false;
        scene.Instances.Remove(unknownMaterial);
        pbr.RenderFrame(scene);
        var uploaded = backend.BufferData[palette];
        await Assert.That(MemoryMarshal.Read<Matrix4x4>(uploaded)).IsEqualTo(writer.Held ? held : Matrix4x4.Identity);
        await Assert.That(MemoryMarshal.Read<Matrix4x4>(uploaded.AsSpan(128))).IsEqualTo(between);
    }

    /// <summary>Writes a palette during Setup, which the frame holds, then throws where it is told to.</summary>
    private sealed class FaultingWriter(PbrRenderer pbr, Matrix4x4 matrix, FrameFault fault) : IRenderFeature
    {
        public bool Enabled = true;
        public FrameFault Fault = fault;
        public bool Held;
        public FeatureDefinition Definition { get; } = new("test.faultingWriter", true, "Writes a palette during Setup, then throws.");
        public FrameRequirements Requires => FrameRequirements.None;
        public void Resize(uint width, uint height) { }
        public void Setup(in FrameContext frame)
        {
            if (!Enabled) return;
            pbr.SetJointPalette(0, [matrix]);
            Held = true;
            if (Fault == FrameFault.Setup) throw new InvalidOperationException("Setup failed.");
        }
        public void BeforeSubmit()
        {
            if (Fault == FrameFault.BeforeSubmit) throw new InvalidOperationException("BeforeSubmit failed.");
        }
        public void EndFrame(bool submitted)
        {
            if (Fault == FrameFault.EndFrame) throw new InvalidOperationException("EndFrame failed.");
        }
        public void Dispose() { }
    }

    private sealed class PaletteWriter(PbrRenderer pbr, Matrix4x4 matrix) : IRenderFeature
    {
        public bool Enabled = true;
        public FeatureDefinition Definition { get; } = new("test.paletteWriter", true, "Writes a palette during Setup.");
        public FrameRequirements Requires => FrameRequirements.None;
        public void Resize(uint width, uint height) { }
        public void Setup(in FrameContext frame)
        {
            if (Enabled) pbr.SetJointPalette(0, [matrix]);
        }
        public void Dispose() { }
    }
}
