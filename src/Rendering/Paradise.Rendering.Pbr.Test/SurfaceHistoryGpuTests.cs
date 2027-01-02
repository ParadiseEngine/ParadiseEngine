using System.Numerics;
using System.Runtime.InteropServices;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>What the surface history says of a surface (#654, step 4), read back from the GPU.</summary>
public class SurfaceHistoryGpuTests
{
    private const uint Size = 128;

    private static IReadbackRenderer? Backend()
    {
        try { return TestBackend.CreateHeadless(Size, Size); }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter available: {error.Message}");
            return null;
        }
    }

    /// <summary>How a quad says that its picture moved.</summary>
    public enum Says
    {
        TextureShift,
        TexcoordHook,
        WorldHook,
    }

    private static readonly float[] s_quad =
    [
        -0.5f, -0.5f, 0f, 0, 0, 1, 0, 1, 1, 0, 0, 1,
         0.5f, -0.5f, 0f, 0, 0, 1, 1, 1, 1, 0, 0, 1,
         0.5f, 0.5f, 0f, 0, 0, 1, 1, 0, 1, 0, 0, 1,
        -0.5f, 0.5f, 0f, 0, 0, 1, 0, 0, 1, 0, 0, 1,
    ];

    private sealed class World : IDisposable
    {
        private readonly IReadbackRenderer _backend;
        public readonly PbrRenderer Pbr;
        public readonly MotionCapture Motion;
        public readonly MotionCapture History;
        public readonly PbrScene Scene;

        public World(IReadbackRenderer backend, bool gpuDriven = false, bool instancing = true)
        {
            _backend = backend;
            Pbr = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
            Motion = new MotionCapture(backend, Size);
            History = new MotionCapture(backend, Size, PbrResults.SurfaceHistory);
            Pbr.Pipeline.Add(Motion).Add(History);
            Scene = new PbrScene
            {
                Visibility = new PbrVisibility { GpuDriven = gpuDriven },
                Instancing = new PbrInstancing { Enabled = instancing },
            };
            Scene.Taa.Enabled = true;
            Look(Vector3.Zero);
        }

        public void Look(Vector3 eye) => Scene.Camera = new PbrCamera
        {
            View = Matrix4x4.CreateTranslation(-eye),
            Projection = PbrMath.Perspective(MathF.PI / 3f, 1f, 0.1f, 50f),
            Position = eye,
        };

        public PbrMesh Quad(int material, bool skinned = false)
        {
            uint[] indices = [0, 1, 2, 0, 2, 3];
            if (!skinned) return new PbrMesh([Pbr.UploadPrimitive(s_quad, indices, material)]);
            var joints = new float[32];
            for (var i = 4; i < joints.Length; i += 8) joints[i] = 1f;
            return new PbrMesh([Pbr.UploadSkinnedPrimitive(s_quad, joints, indices, material)]);
        }

        public PbrInstance Add(PbrMesh mesh, Matrix4x4 model)
        {
            var instance = new PbrInstance { Mesh = mesh, Model = model, JointOffset = mesh.Primitives[0].Skinned ? 0 : -1 };
            Scene.Instances.Add(instance);
            return instance;
        }

        public void Render()
        {
            TestBackend.PushValidationScope(_backend);
            Pbr.RenderFrame(Scene);
            var error = TestBackend.PopValidationScope(_backend);
            if (error.Length > 0 || !Pbr.LastFrameSubmitted) throw new InvalidOperationException("The frame was not drawn: " + error);
        }

        public void Dispose()
        {
            Motion.Dispose();
            History.Dispose();
            Pbr.Dispose();
        }
    }

    private static PbrSurfaceShader Surface(string name) => PbrSurfaceShader.Load(typeof(SurfaceHistoryGpuTests).Assembly, "Shaders." + name);

    private static Vector4[] Texels(MotionCapture capture) => MemoryMarshal.Cast<byte, Vector4>(capture.Read()).ToArray();

    /// <summary>A picture that moves over a still quad is where it is when the quad moves with it: the surface history of the one is the
    /// motion of the other, at every pixel both cover, while the camera moves, in perspective and under the jitter.</summary>
    [Test]
    [Arguments(Says.TextureShift, false, true, false)]
    [Arguments(Says.TextureShift, false, false, false)]
    [Arguments(Says.TextureShift, true, true, false)]
    [Arguments(Says.TextureShift, false, true, true)]
    [Arguments(Says.TexcoordHook, false, true, false)]
    [Arguments(Says.TexcoordHook, true, true, false)]
    [Arguments(Says.TexcoordHook, false, true, true)]
    [Arguments(Says.WorldHook, false, true, false)]
    [Arguments(Says.WorldHook, true, true, false)]
    public async Task a_moving_picture_has_the_motion_of_a_moving_surface(Says says, bool gpuDriven, bool instancing, bool skinned)
    {
        using var backend = Backend();
        if (backend is null) return;
        using var world = new World(backend, gpuDriven, instancing);
        using var moving = new World(backend);
        var program = says switch
        {
            Says.TexcoordHook => world.Pbr.RegisterSurfaceShader(Surface("signSurface")),
            Says.WorldHook => world.Pbr.RegisterSurfaceShader(Surface("waterSurface")),
            _ => 0,
        };
        var material = world.Pbr.Materials.AddMaterial(new PbrMaterialDesc(), default, program);
        // Steep enough that depth and scale change a lot over it; the water's pattern is laid out in X and Z, so it lies flat.
        var turn = says == Says.WorldHook ? Matrix4x4.CreateRotationX(-MathF.PI / 2f) : Matrix4x4.CreateRotationY(0.9f) * Matrix4x4.CreateRotationX(-0.5f);
        var model = Matrix4x4.CreateScale(6f, 5f, 1f) * turn * Matrix4x4.CreateTranslation(0.3f, says == Says.WorldHook ? -1f : 0f, -5f);
        world.Add(world.Quad(material, skinned), model);
        var mover = moving.Add(moving.Quad(moving.Pbr.Materials.AddDefaultMaterial(Vector4.One)), model);
        for (var frame = 0; frame < 4; frame++)
        {
            var seconds = frame / 30f;
            world.Scene.ElapsedSeconds = seconds;
            // How far the picture is from where it started, in the quad's own units or in the world.
            var shift = new Vector2(0.021f, -0.013f) * frame;
            if (says == Says.TextureShift) world.Pbr.Materials.SetTextureShift(material, shift);
            mover.Model = says switch
            {
                Says.TextureShift => Matrix4x4.CreateTranslation(shift.X, -shift.Y, 0f) * model,
                Says.TexcoordHook => Matrix4x4.CreateTranslation(-seconds / 2f, 0f, 0f) * model,
                _ => model * Matrix4x4.CreateTranslation(0.5f * seconds, 0f, 0.12f * seconds),
            };
            foreach (var each in new[] { world, moving })
            {
                each.Look(new Vector3(frame * 0.02f, 0.01f * frame, 0f));
                each.Render();
            }
        }
        var (said, still, expected) = (Texels(world.History), Texels(world.Motion), Texels(moving.Motion));
        int compared = 0;
        float worst = 0f, worstDepth = 0f, moves = 0f;
        for (var i = 0; i < said.Length; i++)
        {
            if (expected[i].W < 0.5f || still[i].W < 0.5f) continue;
            compared++;
            worst = Math.Max(worst, Math.Max(Math.Abs(said[i].X - expected[i].X), Math.Abs(said[i].Y - expected[i].Y)) * Size);
            worstDepth = Math.Max(worstDepth, Math.Abs(said[i].Z - expected[i].Z) / expected[i].Z);
            moves = Math.Max(moves, Math.Abs(still[i].X - expected[i].X) * Size);
        }
        TestContext.Current?.Output.WriteLine($"HISTORY {says} gpu {gpuDriven} instancing {instancing} skinned {skinned}: {compared} texels, off by {worst:0.0000} pixels and {worstDepth:0.00000} of the depth at most; the picture moves {moves:0.00} pixels");
        await Assert.That(compared).IsGreaterThan(3000);
        await Assert.That(moves).IsGreaterThan(0.5f);
        await Assert.That(worst).IsLessThan(0.05f);
        await Assert.That(worstDepth).IsLessThan(0.002f);
    }

    /// <summary>What each kind of material writes, and what it leaves in the motion vectors, at the middle of a quad that fills the view.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task each_kind_of_material_says_its_own(bool gpuDriven)
    {
        using var backend = Backend();
        if (backend is null) return;
        var blended = new PbrMaterialDesc { AlphaMode = PbrAlphaMode.Blend, BaseColorFactor = new Vector4(1f, 1f, 1f, 0.05f) };
        var opacity = new PbrHistory();
        // The quads from the nearest on, before a wall that says nothing; then the reactivity, whether the history is placed, and whether the motion is valid.
        (string Name, (PbrMaterialDesc Description, string? Program)[] Quads, float Reactivity, bool Placed, bool Moves)[] cases =
        [
            ("nothing said", [(new PbrMaterialDesc(), null)], 0f, false, true),
            ("opaque", [(new PbrMaterialDesc { History = new PbrHistory { Reactivity = 0.4f } }, null)], 0.4f, false, true),
            ("opaque, behind another", [(new PbrMaterialDesc(), null), (new PbrMaterialDesc { History = new PbrHistory { Reactivity = 0.4f } }, null)], 0f, false, true),
            ("blended, nothing said", [(blended, null)], 0f, false, false),
            ("blended, its opacity", [(blended with { History = opacity }, null)], 0.3f, false, true),
            ("blended twice", [(blended with { History = opacity }, null), (blended with { History = opacity }, null)], 0.6f, false, true),
            ("blended, told", [(blended with { History = new PbrHistory { Reactivity = 0f } }, null)], 0f, false, true),
            ("blended, followed", [(blended with { History = new PbrHistory { FollowsSurface = true } }, null)], 0f, true, true),
            ("blended over followed", [(blended with { History = opacity }, null), (blended with { History = new PbrHistory { FollowsSurface = true } }, null)], 0.3f, true, true),
            ("cut out here", [(blended with { AlphaMode = PbrAlphaMode.Mask, History = new PbrHistory { Reactivity = 1f } }, null)], 0f, false, true),
            ("masked and there", [(new PbrMaterialDesc { AlphaMode = PbrAlphaMode.Mask, History = new PbrHistory { Reactivity = 1f } }, null)], 1f, false, true),
            ("extended", [(new PbrMaterialDesc { Detail = new PbrDetail(), History = new PbrHistory { Reactivity = 0.4f } }, null)], 0.4f, false, true),
            ("whole program", [(new PbrMaterialDesc { History = new PbrHistory { Reactivity = 0.7f } }, "visibilityFixture")], 0.7f, false, true),
            ("surface without the hook", [(new PbrMaterialDesc { History = new PbrHistory { Reactivity = 0.7f } }, "plainSurface")], 0.7f, false, true),
            ("surface that displaces", [(new PbrMaterialDesc { History = new PbrHistory { Reactivity = 0.7f } }, "slideSurface")], 0.7f, false, true),
            ("surface with the hook", [(new PbrMaterialDesc(), "signSurface")], 0f, true, true),
        ];
        foreach (var (name, quads, reactivity, placed, moves) in cases)
        {
            using var world = new World(backend, gpuDriven);
            world.Add(world.Quad(world.Pbr.Materials.AddDefaultMaterial(Vector4.One)), Matrix4x4.CreateScale(20f) * Matrix4x4.CreateTranslation(0f, 0f, -8f));
            for (var i = 0; i < quads.Length; i++)
            {
                var program = quads[i].Program is not { } file ? 0
                    : file == "visibilityFixture" ? world.Pbr.RegisterMaterialProgram(ShaderProgramLoader.Load(typeof(SurfaceHistoryGpuTests).Assembly, "Shaders." + file), new MaterialProgramOptions { PreservesMeshBounds = true })
                    : world.Pbr.RegisterSurfaceShader(Surface(file));
                world.Add(world.Quad(world.Pbr.Materials.AddMaterial(quads[i].Description, default, program)),
                    Matrix4x4.CreateScale(12f) * Matrix4x4.CreateTranslation(0f, 0f, -4f - i));
            }
            for (var frame = 0; frame < 3; frame++) world.Render();
            var middle = (int)(Size / 2 * Size + Size / 2);
            var drawn = world.Pbr.Pipeline.Find<MotionVectorsFeature>()!.SurfaceHistoryDrawn;
            await Assert.That(drawn).IsEqualTo(!name.EndsWith("nothing said", StringComparison.Ordinal) && name != "nothing said").Because(name);
            await Assert.That(Texels(world.Motion)[middle].W).IsEqualTo(moves ? 1f : 0f).Because(name);
            if (!drawn) continue;
            var said = Texels(world.History)[middle];
            await Assert.That(MathF.Abs(said.W - reactivity)).IsLessThan(0.002f).Because($"{name} says {said}");
            await Assert.That(said.Z > 0f).IsEqualTo(placed).Because($"{name} says {said}");
        }
    }

    /// <summary>A blended surface that is followed has a motion of its own from the second frame on, and none of what is behind it.</summary>
    [Test]
    public async Task a_followed_pane_moves_with_itself()
    {
        using var backend = Backend();
        if (backend is null) return;
        using var world = new World(backend);
        world.Scene.Taa.JitterScale = 0f;
        world.Add(world.Quad(world.Pbr.Materials.AddDefaultMaterial(Vector4.One)), Matrix4x4.CreateScale(20f) * Matrix4x4.CreateTranslation(0f, 0f, -8f));
        var pane = world.Add(world.Quad(world.Pbr.Materials.AddMaterial(new PbrMaterialDesc
        {
            AlphaMode = PbrAlphaMode.Blend, BaseColorFactor = new Vector4(1f, 1f, 1f, 0.8f), History = new PbrHistory { FollowsSurface = true },
        })), Matrix4x4.Identity);
        for (var frame = 0; frame < 3; frame++)
        {
            pane.Model = Matrix4x4.CreateScale(6f) * Matrix4x4.CreateTranslation(0.1f * frame, 0f, -4f);
            world.Render();
        }
        var middle = (int)(Size / 2 * Size + Size / 2);
        // A tenth of a metre, four metres away, in a view as wide as it is high.
        var expected = 0.1f / (2f * 4f * MathF.Tan(MathF.PI / 6f));
        await Assert.That(MathF.Abs(Texels(world.History)[middle].X - expected)).IsLessThan(1e-3f);
        await Assert.That(Texels(world.Motion)[middle].X).IsEqualTo(0f);
    }
}
