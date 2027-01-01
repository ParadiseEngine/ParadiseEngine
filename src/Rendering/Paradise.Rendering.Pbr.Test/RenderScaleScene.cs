using System.Numerics;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>What a render scale test turns on.</summary>
[Flags]
public enum ScaleEffects
{
    None = 0,
    Occlusion = 1 << 0,
    GpuDriven = 1 << 1,
    Ssao = 1 << 2,
    ContactShadows = 1 << 3,
    RayTracedAo = 1 << 4,
    Reflections = 1 << 5,
    Lights = 1 << 6,
    Fog = 1 << 7,
    FogMarch = 1 << 8,
    Decals = 1 << 9,
    ProbeGi = 1 << 10,
    Transparent = 1 << 11,
    Taa = 1 << 12,
    Exposure = 1 << 13,
    DepthOfField = 1 << 14,
    MotionBlur = 1 << 15,
    Bloom = 1 << 16,
    Fxaa = 1 << 17,
    Display = 1 << 18,

    /// <summary>Everything that runs together, on the CPU path.</summary>
    All = Occlusion | Ssao | ContactShadows | RayTracedAo | Reflections | Lights | Fog | Decals | ProbeGi | Transparent | Taa | Exposure
        | DepthOfField | MotionBlur | Bloom | Fxaa | Display,
}

/// <summary>A floor with cubes and spheres on it that moves a little each frame where an effect needs motion.</summary>
internal sealed class RenderScaleScene
{
    private readonly PbrInstance _mover;
    private readonly Matrix4x4 _moverStart;
    private readonly bool _moves;
    private int _frame;

    public RenderScaleScene(PbrRenderer pbr, ScaleEffects effects)
    {
        bool Has(ScaleEffects effect) => (effects & effect) != 0;
        var eye = new Vector3(0f, 2.2f, 6f);
        Scene = new PbrScene
        {
            Camera = new PbrCamera
            {
                View = PbrMath.LookAt(eye, new Vector3(0f, 0.6f, 0f), Vector3.UnitY),
                Projection = PbrMath.Perspective(MathF.PI / 3f, pbr.AspectRatio, 0.1f, 60f),
                Position = eye,
            },
            ClearColor = new ColorRgba(0.12f, 0.2f, 0.35f, 1f),
            Tonemap = new PbrTonemap { Mode = PbrTonemapMode.Linear },
        };
        Scene.Lights.Add(new PbrLight { Direction = Vector3.Normalize(new Vector3(0.5f, 1f, 0.4f)), Intensity = 1.1f, CastsShadows = true });
        var cube = Procedural.UnitCube();
        var sphere = Sphere();
        PbrMesh Mesh((float[] Vertices, uint[] Indices) shape, Vector4 color, float roughness = 0.7f) =>
            new([pbr.UploadPrimitive(shape.Vertices, shape.Indices, pbr.Materials.AddMaterial(new PbrMaterialDesc { BaseColorFactor = color, RoughnessFactor = roughness }))]);
        void Add(PbrMesh mesh, Matrix4x4 model) => Scene.Instances.Add(new PbrInstance { Mesh = mesh, Model = model });

        Add(Mesh(cube, new Vector4(0.45f, 0.45f, 0.42f, 1f), Has(ScaleEffects.Reflections) ? 0.1f : 0.8f),
            Matrix4x4.CreateScale(14f, 0.2f, 14f) * Matrix4x4.CreateTranslation(0f, -0.1f, 0f));
        var red = Mesh(cube, new Vector4(0.7f, 0.12f, 0.1f, 1f));
        var blue = Mesh(sphere, new Vector4(0.1f, 0.25f, 0.7f, 1f));
        for (var i = 0; i < 8; i++)
        {
            var x = (i - 3.5f) * 1.1f;
            Add(i % 2 == 0 ? red : blue, Matrix4x4.CreateScale(0.9f) * Matrix4x4.CreateRotationY(i * 0.7f) * Matrix4x4.CreateTranslation(x, 0.5f, -i % 3));
        }
        _moverStart = Matrix4x4.CreateScale(0.8f) * Matrix4x4.CreateTranslation(0f, 1.9f, 0f);
        _mover = new PbrInstance { Mesh = Mesh(sphere, new Vector4(0.15f, 0.6f, 0.2f, 1f)), Model = _moverStart };
        Scene.Instances.Add(_mover);
        _moves = Has(ScaleEffects.MotionBlur);

        Scene.Visibility.OcclusionEnabled = Has(ScaleEffects.Occlusion);
        Scene.Visibility.GpuDriven = Has(ScaleEffects.GpuDriven);
        Scene.Ssao.Enabled = Has(ScaleEffects.Ssao);
        Scene.ContactShadows.Enabled = Has(ScaleEffects.ContactShadows);
        Scene.RayTracedAo.Enabled = Has(ScaleEffects.RayTracedAo);
        Scene.Ssr = new PbrScreenSpaceReflection { Enabled = Has(ScaleEffects.Reflections), ResolutionScale = 0.5f };
        if (Has(ScaleEffects.Lights))
            for (var i = 0; i < 6; i++)
                Scene.Lights.Add(new PbrLight
                {
                    Type = PbrLightType.Point,
                    Position = new Vector3((i - 2.5f) * 1.4f, 1.1f, 1.2f),
                    Color = new Vector3(i % 3 == 0 ? 1f : 0.2f, i % 3 == 1 ? 1f : 0.2f, i % 3 == 2 ? 1f : 0.2f),
                    Intensity = 2f,
                    Range = 2.5f,
                });
        if (Has(ScaleEffects.Fog) || Has(ScaleEffects.FogMarch))
        {
            Scene.Fog = new PbrFog
            {
                Enabled = true,
                Density = 0.05f,
                MaxDistance = 40f,
                Integration = Has(ScaleEffects.FogMarch) ? PbrFogIntegration.RayMarch : PbrFogIntegration.Froxels,
            };
        }
        if (Has(ScaleEffects.Decals))
            for (var i = 0; i < 4; i++)
                Scene.Decals.Volumes.Add(new PbrDecal
                {
                    Material = new PbrDecalMaterial { Color = new Vector4(0.9f, 0.8f, 0.1f, 1f) },
                    Model = Matrix4x4.CreateScale(1.2f) * Matrix4x4.CreateRotationX(-MathF.PI / 2f) * Matrix4x4.CreateTranslation((i - 1.5f) * 1.8f, 0f, 2.2f),
                });
        if (Has(ScaleEffects.ProbeGi))
            pbr.Pipeline.Find<ProbeGiFeature>()!.Settings = new PbrGi { Enabled = true, ProbeSpacing = 2f, RaysPerProbe = 64, Hysteresis = 0.5f };
        if (Has(ScaleEffects.Transparent))
        {
            var glass = pbr.Materials.AddMaterial(new PbrMaterialDesc
            {
                BaseColorFactor = new Vector4(0.2f, 0.8f, 0.9f, 0.4f),
                AlphaMode = PbrAlphaMode.Blend,
            });
            Add(new PbrMesh([pbr.UploadPrimitive(cube.Vertices, cube.Indices, glass)]), Matrix4x4.CreateScale(1.6f, 1.6f, 0.1f) * Matrix4x4.CreateTranslation(1f, 0.9f, 2f));
        }
        Scene.Taa.Enabled = Has(ScaleEffects.Taa);
        Scene.Exposure = new PbrExposure { Enabled = Has(ScaleEffects.Exposure), Automatic = true };
        Scene.DepthOfField = new PbrDepthOfField { Enabled = Has(ScaleEffects.DepthOfField), FocusDistance = 5f, FocalLengthMm = 120f, FNumber = 1.4f, MaxRadiusPixels = 10f };
        Scene.MotionBlur = new PbrMotionBlur { Enabled = Has(ScaleEffects.MotionBlur), ShutterAngle = 360f };
        Scene.Bloom = new PbrBloom { Enabled = Has(ScaleEffects.Bloom), Threshold = 0.5f };
        Scene.Fxaa.Enabled = Has(ScaleEffects.Fxaa);
        if (!Has(ScaleEffects.Display)) return;
        Scene.ColorGrading = new PbrColorGrading { Enabled = true, Contrast = 1.05f };
        Scene.LensDistortion = new PbrLensDistortion { Enabled = true, Strength = 0.03f };
        Scene.ChromaticAberration = new PbrChromaticAberration { Enabled = true };
        Scene.Vignette = new PbrVignette { Enabled = true };
        Scene.FilmGrain = new PbrFilmGrain { Enabled = true, Intensity = 0.02f };
        Scene.Sharpening = new PbrSharpening { Enabled = true };
    }

    public PbrScene Scene { get; }

    /// <summary>Renders frames until temporal effects have a history.</summary>
    public void Render(PbrRenderer pbr, int frames)
    {
        for (var i = 0; i < frames; i++)
        {
            if (_moves) _mover.Model = _moverStart * Matrix4x4.CreateTranslation(0.15f * (++_frame % 2), 0f, 0f);
            pbr.RenderFrame(Scene);
        }
    }

    public static (float[] Vertices, uint[] Indices) Sphere(int rings = 24, int segments = 48)
    {
        var vertices = new List<float>();
        for (var r = 0; r <= rings; r++)
            for (var s = 0; s <= segments; s++)
            {
                var (sinT, cosT) = MathF.SinCos(MathF.PI * r / rings);
                var (sinP, cosP) = MathF.SinCos(MathF.Tau * s / segments);
                var n = new Vector3(sinT * cosP, cosT, sinT * sinP);
                vertices.AddRange([n.X * 0.5f, n.Y * 0.5f, n.Z * 0.5f, n.X, n.Y, n.Z, s / (float)segments, r / (float)rings, -sinP, 0f, cosP, 1f]);
            }
        var indices = new List<uint>();
        for (var r = 0; r < rings; r++)
            for (var s = 0; s < segments; s++)
            {
                var a = (uint)(r * (segments + 1) + s);
                var b = a + (uint)segments + 1;
                indices.AddRange([a, a + 1, b, b, a + 1, b + 1]);
            }
        return ([.. vertices], [.. indices]);
    }
}
