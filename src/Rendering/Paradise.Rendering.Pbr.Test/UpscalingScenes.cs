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
    /// <summary>A sign of small letters that scroll up it, two output pixels a frame.</summary>
    Text,
    /// <summary>A screen that shows another picture every eighth frame.</summary>
    Screen,
    /// <summary>A fence thinner than an output pixel behind a still pane of glass, the camera sliding past both.</summary>
    GlassFence,
    /// <summary>Flowing water that the bottom shows through.</summary>
    Water,
    /// <summary>Soft blended cards over each other, drifting and turning before a detailed wall.</summary>
    Smoke,
    /// <summary>A lamp beside a wall that flickers, a brightness of its own every third frame.</summary>
    Flicker,
}

/// <summary>What the materials of a subject say of their past (<see cref="PbrHistory"/>).</summary>
public enum UpscalingSays
{
    Nothing,
    /// <summary>How far to trust it.</summary>
    Reactivity,
    /// <summary>All that the material knows: where its picture was, or for clear glass that little of it changes.</summary>
    Motion,
}

/// <summary>A scene that is a function of the frame's number alone, so that every way of drawing it can be compared frame by frame.</summary>
internal sealed class UpscalingScene
{
    public const int CutFrame = 32;
    public const float ClearGlass = 0f;

    private readonly UpscalingSubject _subject;
    private readonly PbrRenderer _pbr;
    private readonly uint _height;
    private readonly PbrInstance? _mover;
    private readonly List<PbrInstance> _cards = [];
    private readonly int _sign = -1;

    public PbrScene Scene { get; }

    /// <summary>Whether something in it is brighter than white.</summary>
    public bool Bright => _subject is UpscalingSubject.Still or UpscalingSubject.Emitters;

    /// <summary>Whether a subject has a material with something to say.</summary>
    public static bool HasSay(UpscalingSubject subject) => subject is UpscalingSubject.Still or UpscalingSubject.Glass or UpscalingSubject.Scroll or >= UpscalingSubject.Text;

    public UpscalingScene(PbrRenderer pbr, UpscalingSubject subject, UpscalingSays says = UpscalingSays.Nothing)
    {
        var opacity = says == UpscalingSays.Nothing ? null : new PbrHistory();
        // Glass that stands still, or nearly, and shows one color: most of what is seen with it is what is behind it.
        var clear = says == UpscalingSays.Motion ? new PbrHistory { Reactivity = ClearGlass } : opacity;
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

        var surface = subject switch
        {
            UpscalingSubject.Scroll => says == UpscalingSays.Motion ? "Shaders.signSurface" : "Shaders.scrollSurface",
            UpscalingSubject.VertexHook => "Shaders.slideSurface",
            _ => null,
        };
        var wall = says == UpscalingSays.Nothing ? null : subject switch
        {
            UpscalingSubject.Scroll when says == UpscalingSays.Reactivity => new PbrHistory { Reactivity = 1f },
            UpscalingSubject.Flicker => new PbrHistory { Reactivity = 0.5f },
            _ => null,
        };
        Add(Wall(detail, Program(surface), wall), Matrix4x4.CreateScale(14f, 8f, 1f) * Matrix4x4.CreateTranslation(0f, 2f, -6f));
        Add(Unit(new PbrMaterialDesc { BaseColorFactor = new Vector4(0.4f, 0.45f, 0.4f, 1f) }), Matrix4x4.CreateScale(14f, 0.2f, 12f) * Matrix4x4.CreateTranslation(0f, -1.6f, -1f));

        if (still || subject is UpscalingSubject.Fence or UpscalingSubject.Cut or UpscalingSubject.GlassFence)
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
            var glass = Unit(new PbrMaterialDesc { BaseColorFactor = new Vector4(0.3f, 0.8f, 0.9f, 0.35f), RoughnessFactor = 0.2f, AlphaMode = PbrAlphaMode.Blend, History = clear });
            Add(glass, Matrix4x4.CreateScale(1.3f, 1.6f, 0.02f) * Matrix4x4.CreateRotationY(0.4f) * Matrix4x4.CreateTranslation(-1.5f, 0.2f, -0.5f));
            if (!still) _mover = Add(glass, Matrix4x4.Identity);
        }
        if (subject == UpscalingSubject.Light)
        {
            Scene.Lights[0].Intensity = 0.15f;
            Scene.Lights.Add(new PbrLight { Type = PbrLightType.Point, Range = 1.3f, Intensity = 6f, Color = Vector3.One });
        }
        switch (subject)
        {
            case UpscalingSubject.GlassFence:
                var pane = Unit(new PbrMaterialDesc { BaseColorFactor = new Vector4(0.3f, 0.8f, 0.9f, 0.2f), RoughnessFactor = 0.2f, AlphaMode = PbrAlphaMode.Blend, History = clear });
                Add(pane, Matrix4x4.CreateScale(4.6f, 2.2f, 0.02f) * Matrix4x4.CreateTranslation(0f, -0.5f, 0.6f));
                break;
            case UpscalingSubject.Text:
                var text = new PbrMaterialDesc
                {
                    BaseColorFactor = new Vector4(0f, 0f, 0f, 1f), RoughnessFactor = 1f, EmissiveFactor = Vector3.One,
                    EmissiveUvTransform = new PbrUvTransform(Vector2.Zero, new Vector2(1f, 0.6f), 0f),
                    History = says == UpscalingSays.Reactivity ? new PbrHistory { Reactivity = 1f } : null,
                };
                // Its frame, and the sign a little before it.
                Add(Unit(new PbrMaterialDesc { BaseColorFactor = new Vector4(0.5f, 0.4f, 0.3f, 1f) }), Matrix4x4.CreateScale(4.2f, 2.7f, 0.1f) * Matrix4x4.CreateTranslation(0f, 0.4f, -2.1f));
                _sign = pbr.Materials.AddMaterial(text, new PbrMaterialTextures { Emissive = Letters() });
                _signPrimitives = [Quad(_sign).Primitives[0]];
                Add(new PbrMesh(_signPrimitives), Matrix4x4.CreateScale(4f, 2.4f, 1f) * Matrix4x4.CreateTranslation(0f, 0.4f, -2f));
                _says = says;
                break;
            case UpscalingSubject.Screen:
                // Without the hook the same picture: the fixture's own, which says nothing to a renderer told that it has none.
                var screen = pbr.RegisterSurfaceShader(Load("Shaders.screenSurface") is var loaded && says == UpscalingSays.Nothing ? loaded with { Reprojects = false } : loaded);
                Add(Quad(pbr.Materials.AddMaterial(new PbrMaterialDesc { RoughnessFactor = 1f }, new PbrMaterialTextures { BaseColor = detail }, screen)),
                    Matrix4x4.CreateScale(4f, 2.4f, 1f) * Matrix4x4.CreateTranslation(0f, 0.4f, -2f));
                break;
            case UpscalingSubject.Water:
                var flows = Load("Shaders.waterSurface");
                var water = pbr.Materials.AddMaterial(new PbrMaterialDesc
                {
                    RoughnessFactor = 0.9f, AlphaMode = PbrAlphaMode.Blend,
                    History = says == UpscalingSays.Nothing ? null : new PbrHistory { FollowsSurface = says == UpscalingSays.Motion },
                }, new PbrMaterialTextures { BaseColor = detail }, pbr.RegisterSurfaceShader(says == UpscalingSays.Motion ? flows : flows with { Reprojects = false }));
                Add(Quad(water), Matrix4x4.CreateScale(14f, 9f, 1f) * Matrix4x4.CreateRotationX(-MathF.PI / 2f) * Matrix4x4.CreateTranslation(0f, -1f, -1f));
                break;
            case UpscalingSubject.Smoke:
                var smoke = pbr.Materials.AddMaterial(new PbrMaterialDesc
                {
                    BaseColorFactor = new Vector4(0.75f, 0.72f, 0.7f, 0.45f), RoughnessFactor = 1f, AlphaMode = PbrAlphaMode.Blend, History = opacity,
                }, new PbrMaterialTextures { BaseColor = Puff() });
                for (var i = 0; i < 24; i++) _cards.Add(Add(Quad(smoke), Matrix4x4.Identity));
                break;
            case UpscalingSubject.Flicker:
                Scene.Lights[0].Intensity = 0.2f;
                Scene.Lights.Add(new PbrLight { Type = PbrLightType.Point, Range = 9f, Intensity = 6f, Color = new Vector3(1f, 0.8f, 0.5f), Position = new Vector3(0.5f, 1.5f, -3.5f) });
                break;
        }
        Pose(0);
    }

    private readonly UpscalingSays _says;

    private static PbrSurfaceShader Load(string name) => PbrSurfaceShader.Load(typeof(UpscalingScene).Assembly, name);

    private int Program(string? surface) => surface is null ? 0 : _pbr.RegisterSurfaceShader(Load(surface));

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

    private PbrMesh Quad(int material) => new([_pbr.UploadPrimitive(s_quad, [0, 1, 2, 0, 2, 3], material)]);

    private static readonly float[] s_quad =
    [
        -0.5f, -0.5f, 0f, 0, 0, 1, 0, 1, 1, 0, 0, 1,
         0.5f, -0.5f, 0f, 0, 0, 1, 1, 1, 1, 0, 0, 1,
         0.5f, 0.5f, 0f, 0, 0, 1, 1, 0, 1, 0, 0, 1,
        -0.5f, 0.5f, 0f, 0, 0, 1, 0, 0, 1, 0, 0, 1,
    ];

    private PbrMesh Wall(CompressedTextureData texture, int program, PbrHistory? history)
    {
        var vertices = s_quad;
        var material = new PbrMaterialDesc
        {
            RoughnessFactor = 1f, BaseColorUvTransform = new PbrUvTransform(Vector2.Zero, new Vector2(2f, 8f / 7f), 0f), History = history,
        };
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
        return WithMips(level, Size);
    }

    /// <summary>Lines of letters of five by seven dots, each four texels, in a few colors on black.</summary>
    private static CompressedTextureData Letters()
    {
        const int Size = 1024;
        var level = new byte[Size * Size * 4];
        var random = new Random(11);
        var glyphs = new bool[26, 35];
        for (var g = 0; g < 26; g++)
            for (var i = 0; i < 35; i++) glyphs[g, i] = i % 5 == 0 || (i / 5 % 3 == 0 && random.Next(4) > 0) || (i % 5 == 4 && random.Next(3) > 0);
        for (var row = 0; row * 40 < Size; row++)
            for (var column = 0; column * 24 < Size; column++)
            {
                var (glyph, color) = (random.Next(30), row % 5);
                if (glyph >= 26) continue;
                for (var i = 0; i < 35 * 16; i++)
                {
                    var (x, y) = (i % 20, i / 20);
                    if (!glyphs[glyph, y / 4 * 5 + x / 4] || column * 24 + x >= Size || row * 40 + y >= Size) continue;
                    var at = ((row * 40 + y) * Size + column * 24 + x) * 4;
                    level[at] = (byte)(color is 1 or 4 ? 60 : 240);
                    level[at + 1] = (byte)(color == 3 ? 120 : 235);
                    level[at + 2] = (byte)(color == 2 ? 50 : 225);
                }
            }
        for (var i = 3; i < level.Length; i += 4) level[i] = 255;
        return WithMips(level, Size);
    }

    /// <summary>A soft, lumpy puff that is gone at the edges.</summary>
    private static CompressedTextureData Puff()
    {
        const int Size = 256;
        var level = new byte[Size * Size * 4];
        for (var y = 0; y < Size; y++)
            for (var x = 0; x < Size; x++)
            {
                var (u, v) = ((x + 0.5f) / Size * 2f - 1f, (y + 0.5f) / Size * 2f - 1f);
                var lumps = 0.5f + 0.25f * MathF.Sin(u * 9f + MathF.Sin(v * 7f) * 2f) + 0.25f * MathF.Sin(v * 11f + MathF.Sin(u * 5f) * 2f);
                var i = (y * Size + x) * 4;
                level[i] = level[i + 1] = level[i + 2] = (byte)(180 + 60 * lumps);
                level[i + 3] = (byte)(255f * Math.Clamp(1.2f - MathF.Sqrt(u * u + v * v) * 1.3f, 0f, 1f) * (0.4f + 0.6f * lumps));
            }
        return WithMips(level, Size);
    }

    private static CompressedTextureData WithMips(byte[] level, int whole)
    {
        var data = new List<byte>();
        var levels = new List<CompressedTextureMipLevel>();
        for (var size = whole; ; size /= 2)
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
        return new CompressedTextureData([.. data], whole, whole, TextureFormat.Rgba8UnormSrgb, 1, 1, 4, [.. levels]);
    }

    private readonly PbrPrimitive[]? _signPrimitives;
    private int _signAt = -1;

    /// <summary>The sign's picture where it is at a frame: moved, or, where it says nothing, by a material made again each frame, which
    /// is how a stock material's was before it could be moved.</summary>
    private void ScrollSign(Vector2 shift)
    {
        if (_says == UpscalingSays.Motion)
        {
            _pbr.Materials.SetTextureShift(_sign, shift);
            return;
        }
        var description = new PbrMaterialDesc
        {
            BaseColorFactor = new Vector4(0f, 0f, 0f, 1f), RoughnessFactor = 1f, EmissiveFactor = Vector3.One,
            EmissiveUvTransform = new PbrUvTransform(-shift * new Vector2(1f, 0.6f), new Vector2(1f, 0.6f), 0f),
            History = _says == UpscalingSays.Reactivity ? new PbrHistory { Reactivity = 1f } : null,
        };
        var old = _signAt;
        _letters ??= Letters();
        _signAt = _pbr.Materials.AddMaterial(description, new PbrMaterialTextures { Emissive = _letters });
        // In the mesh's own array: another instance would have no motion history.
        _signPrimitives![0] = _signPrimitives[0] with { MaterialId = _signAt };
        if (old >= 0) _pbr.Materials.ReleaseMaterial(old);
    }

    private CompressedTextureData? _letters;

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
            case UpscalingSubject.GlassFence:
                eye.X = target.X = frame * 0.6f * MetresPerPixel - 0.15f;
                break;
            case UpscalingSubject.Text:
                // Two output pixels of its height, seven metres away.
                ScrollSign(new Vector2(0f, -frame * 2f * MetresPerPixel * 7f / 5f / 2.4f));
                break;
            case UpscalingSubject.Screen or UpscalingSubject.Water:
                Scene.ElapsedSeconds = frame / 64f;
                break;
            case UpscalingSubject.Smoke:
                for (var i = 0; i < _cards.Count; i++)
                {
                    var age = (frame / 90f + i * 0.618f) % 1f;
                    _cards[i].Model = Matrix4x4.CreateScale(0.8f + 1.6f * age) * Matrix4x4.CreateRotationZ(i + age * 1.5f)
                        * Matrix4x4.CreateTranslation(MathF.Sin(i * 2.4f) * 1.4f + age * 0.8f, -1.3f + 3.4f * age, -2.5f + i * 0.08f);
                }
                break;
            case UpscalingSubject.Flicker:
                Scene.Lights[1].Intensity = 2f + 8f * (MathF.Abs(MathF.Sin(frame / 3 * 78.233f) * 43.7f) % 1f);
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
