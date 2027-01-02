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
}
