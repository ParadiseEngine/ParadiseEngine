using System.Numerics;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>What an upscaler is tried on (#654).</summary>
public enum UpscalingSubject
{
    /// <summary>Everything below at once, nothing moving.</summary>
    Still,
    /// <summary>Posts and rails thinner than an output pixel, the camera sliding past them.</summary>
    Fence,
    /// <summary>A pure red ball crossing a detailed wall at twelve output pixels a frame.</summary>
    Silhouette,
    /// <summary>The camera turning by a third of an output pixel a frame over fine texture.</summary>
    SlowPan,
    /// <summary>A still view cut to another one.</summary>
    Cut,
    /// <summary>A still glass pane and a moving one before a detailed wall.</summary>
    Glass,
    /// <summary>Emitters of an output pixel or two, fifty times brighter than what is around, the camera barely moving.</summary>
    Emitters,
    /// <summary>A wall whose texture moves while its geometry does not.</summary>
    Scroll,
    /// <summary>A small light sweeping over a wall that stays as it is, six output pixels a frame.</summary>
    Light,
    /// <summary>The detailed wall moved by a surface shader's vertex hook, 1.3 output pixels a frame.</summary>
    VertexHook,
    /// <summary>The same by a joint of its skin.</summary>
    Skinned,
}

/// <summary>A scene that is a function of the frame's number alone, so that every way of drawing it can be compared frame by frame.</summary>
internal sealed class UpscalingScene
{
    public const int CutFrame = 32;

    private readonly UpscalingSubject _subject;
    private readonly PbrRenderer _pbr;
    private readonly uint _height;
    private readonly PbrInstance? _mover;

    public PbrScene Scene { get; }

    /// <summary>Whether something in it is brighter than white.</summary>
    public bool Bright => _subject is UpscalingSubject.Still or UpscalingSubject.Emitters;

    public UpscalingScene(PbrRenderer pbr, UpscalingSubject subject)
    {
        _pbr = pbr;
        _subject = subject;
        _height = pbr.OutputSize.Height;
        Scene = new PbrScene
        {
            ClearColor = new ColorRgba(0.02f, 0.05f, 0.12f, 1f),
            Tonemap = new PbrTonemap { Mode = PbrTonemapMode.Linear },
            Ambient = new PbrAmbient { Flat = true, Sky = new Vector3(0.35f) },
        };
        Scene.Lights.Add(new PbrLight { Direction = Vector3.Normalize(new Vector3(0.4f, 1f, 0.7f)), Intensity = 0.8f });
        var detail = Detail();
        var still = subject == UpscalingSubject.Still;

        var surface = subject switch { UpscalingSubject.Scroll => "Shaders.scrollSurface", UpscalingSubject.VertexHook => "Shaders.slideSurface", _ => null };
        var program = surface is null ? 0 : pbr.RegisterSurfaceShader(PbrSurfaceShader.Load(typeof(UpscalingScene).Assembly, surface));
        Add(Wall(detail, program), Matrix4x4.CreateScale(14f, 8f, 1f) * Matrix4x4.CreateTranslation(0f, 2f, -6f));
        Add(Unit(new PbrMaterialDesc { BaseColorFactor = new Vector4(0.4f, 0.45f, 0.4f, 1f) }), Matrix4x4.CreateScale(14f, 0.2f, 12f) * Matrix4x4.CreateTranslation(0f, -1.6f, -1f));

        if (still || subject is UpscalingSubject.Fence or UpscalingSubject.Cut)
        {
            var white = Unit(new PbrMaterialDesc { BaseColorFactor = new Vector4(0.9f, 0.9f, 0.85f, 1f) });
            for (var i = 0; i < 40; i++) Add(white, Matrix4x4.CreateScale(0.006f, 1.4f, 0.006f) * Matrix4x4.CreateRotationZ(0.06f) * Matrix4x4.CreateTranslation((i - 20) * 0.16f, -0.8f, 0f));
            for (var i = 0; i < 3; i++) Add(white, Matrix4x4.CreateScale(6.4f, 0.006f, 0.006f) * Matrix4x4.CreateRotationZ(0.03f) * Matrix4x4.CreateTranslation(0f, -1.2f + i * 0.4f, 0f));
        }
        if (still || subject is UpscalingSubject.Silhouette or UpscalingSubject.Cut)
        {
            // Unlit and pure red, which nothing else is: what is red outside the ball is a trail.
            var (vertices, indices) = RenderScaleScene.Sphere();
            var red = pbr.Materials.AddMaterial(new PbrMaterialDesc { BaseColorFactor = new Vector4(0f, 0f, 0f, 1f), RoughnessFactor = 1f, EmissiveFactor = new Vector3(1f, 0f, 0f) });
            _mover = Add(new PbrMesh([pbr.UploadPrimitive(vertices, indices, red)]), Matrix4x4.CreateTranslation(0f, 0.7f, 0f));
        }
        if (still || subject == UpscalingSubject.Emitters)
        {
            var bright = Unit(new PbrMaterialDesc { BaseColorFactor = new Vector4(0f, 0f, 0f, 1f), EmissiveFactor = new Vector3(50f, 42f, 30f) });
            for (var i = 0; i < 24; i++)
                Add(bright, Matrix4x4.CreateScale(0.012f) * Matrix4x4.CreateTranslation((i % 8 - 3.5f) * 0.61f, 0.9f + i / 8 * 0.37f, 0f));
            Add(bright, Matrix4x4.CreateScale(4f, 0.006f, 0.006f) * Matrix4x4.CreateRotationZ(0.05f) * Matrix4x4.CreateTranslation(0f, 0.5f, 0f));
        }
        if (still || subject == UpscalingSubject.Glass)
        {
            var glass = Unit(new PbrMaterialDesc { BaseColorFactor = new Vector4(0.3f, 0.8f, 0.9f, 0.35f), RoughnessFactor = 0.2f, AlphaMode = PbrAlphaMode.Blend });
            Add(glass, Matrix4x4.CreateScale(1.3f, 1.6f, 0.02f) * Matrix4x4.CreateRotationY(0.4f) * Matrix4x4.CreateTranslation(-1.5f, 0.2f, -0.5f));
            if (!still) _mover = Add(glass, Matrix4x4.Identity);
        }
        if (subject == UpscalingSubject.Light)
        {
            Scene.Lights[0].Intensity = 0.15f;
            Scene.Lights.Add(new PbrLight { Type = PbrLightType.Point, Range = 1.3f, Intensity = 6f, Color = Vector3.One });
        }
        Pose(0);
    }

    private PbrInstance Add(PbrMesh mesh, Matrix4x4 model)
    {
        var instance = new PbrInstance { Mesh = mesh, Model = model, JointOffset = _subject == UpscalingSubject.Skinned && Scene.Instances.Count == 0 ? 0 : -1 };
        Scene.Instances.Add(instance);
        return instance;
    }

    private PbrMesh Unit(PbrMaterialDesc material)
    {
        var (vertices, indices) = Procedural.UnitCube();
        return new PbrMesh([_pbr.UploadPrimitive(vertices, indices, _pbr.Materials.AddMaterial(material))]);
    }

    private PbrMesh Wall(CompressedTextureData texture, int program)
    {
        float[] vertices =
        [
            -0.5f, -0.5f, 0f, 0, 0, 1, 0, 1, 1, 0, 0, 1,
             0.5f, -0.5f, 0f, 0, 0, 1, 1, 1, 1, 0, 0, 1,
             0.5f, 0.5f, 0f, 0, 0, 1, 1, 0, 1, 0, 0, 1,
            -0.5f, 0.5f, 0f, 0, 0, 1, 0, 0, 1, 0, 0, 1,
        ];
        var material = new PbrMaterialDesc { RoughnessFactor = 1f, BaseColorUvTransform = new PbrUvTransform(Vector2.Zero, new Vector2(2f, 8f / 7f), 0f) };
        var id = _pbr.Materials.AddMaterial(material, new PbrMaterialTextures { BaseColor = texture }, program);
        uint[] indices = [0, 1, 2, 0, 2, 3];
        if (_subject != UpscalingSubject.Skinned) return new PbrMesh([_pbr.UploadPrimitive(vertices, indices, id)]);
        var joints = new float[32];
        for (var i = 4; i < joints.Length; i += 8) joints[i] = 1f;
        return new PbrMesh([_pbr.UploadSkinnedPrimitive(vertices, joints, indices, id)]);
    }

    /// <summary>Bricks, letters' worth of strokes and grain, in green and blue alone, with mips.</summary>
    private static CompressedTextureData Detail()
    {
        const int Size = 1024;
        var level = new byte[Size * Size * 4];
        var random = new Random(7);
        for (var y = 0; y < Size; y++)
            for (var x = 0; x < Size; x++)
            {
                var row = y / 32;
                var mortar = y % 32 < 3 || (x + row % 2 * 32) % 64 < 3;
                var stroke = ((x * 3 + y * 2) / 7 % 5 == 0 && row % 4 == 1) || (x % 9 < 2 && row % 4 == 3);
                var value = (mortar ? 40 : stroke ? 235 : 130) + random.Next(-18, 19);
                var i = (y * Size + x) * 4;
                level[i] = 0;
                level[i + 1] = (byte)Math.Clamp(value, 0, 255);
                level[i + 2] = (byte)Math.Clamp(value * 3 / 4 + row * 37 % 50, 0, 255);
                level[i + 3] = 255;
            }
        var data = new List<byte>();
        var levels = new List<CompressedTextureMipLevel>();
        for (var size = Size; ; size /= 2)
        {
            levels.Add(new CompressedTextureMipLevel(size, size, data.Count, level.Length, size * 4, size, size, size));
            data.AddRange(level);
            if (size == 1) break;
            var half = new byte[size * size];
            for (var i = 0; i < half.Length; i++)
            {
                var (x, y, c) = (i / 4 % (size / 2) * 2, i / 4 / (size / 2) * 2, i % 4);
                int At(int dx, int dy) => level[((y + dy) * size + x + dx) * 4 + c];
                half[i] = (byte)((At(0, 0) + At(1, 0) + At(0, 1) + At(1, 1) + 2) / 4);
            }
            level = half;
        }
        return new CompressedTextureData([.. data], Size, Size, TextureFormat.Rgba8UnormSrgb, 1, 1, 4, [.. levels]);
    }

    private float WallStep => 1.3f * MetresPerPixel * 11f / 5f / 14f;

    private float MetresPerPixel => 2f * 5f * MathF.Tan(MathF.PI / 6f) / _height;

    /// <summary>Puts everything where it is at a frame.</summary>
    public void Pose(int frame)
    {
        var (eye, target) = (new Vector3(0f, 0f, 5f), new Vector3(0f, 0f, 0f));
        switch (_subject)
        {
            case UpscalingSubject.Fence:
                eye.X = target.X = frame * 1.3f * MetresPerPixel - 0.3f;
                break;
            case UpscalingSubject.SlowPan:
                target.X = frame * 0.33f * MetresPerPixel;
                break;
            case UpscalingSubject.Emitters:
                eye.X = target.X = frame * 0.11f * MetresPerPixel;
                break;
            case UpscalingSubject.Cut when frame >= CutFrame:
                eye = new Vector3(-1.5f, 1f, 3.5f);
                target = new Vector3(0.5f, 0.3f, -1f);
                break;
            case UpscalingSubject.Silhouette:
                _mover!.Model = Matrix4x4.CreateTranslation(-4f + frame * 12f * MetresPerPixel % 8f, 0.5f + 0.3f * MathF.Sin(frame * 0.13f), 0f);
                break;
            case UpscalingSubject.Glass:
                _mover!.Model = Matrix4x4.CreateScale(0.9f, 0.9f, 0.02f) * Matrix4x4.CreateTranslation(-0.3f + frame * 3f * MetresPerPixel, 0.4f, 0.2f);
                break;
            case UpscalingSubject.VertexHook:
                Scene.ElapsedSeconds = frame * WallStep;
                break;
            case UpscalingSubject.Skinned:
                _pbr.SetJointPalette(0, [Matrix4x4.CreateTranslation(frame * WallStep, 0f, 0f)]);
                break;
            case UpscalingSubject.Light:
                Scene.Lights[1].Position = new Vector3(-4f + frame % 64 * 6f * MetresPerPixel * 2.2f, 1.5f, -5.3f);
                break;
            case UpscalingSubject.Scroll:
                Scene.ElapsedSeconds = frame / 256f;
                break;
        }
        if (_subject == UpscalingSubject.Cut && frame == CutFrame) Scene.TemporalHistoryVersion++;
        Scene.Camera = new PbrCamera
        {
            View = PbrMath.LookAt(eye, target, Vector3.UnitY),
            Projection = PbrMath.Perspective(MathF.PI / 3f, _pbr.AspectRatio, 0.1f, 60f),
            Position = eye,
        };
    }
}
