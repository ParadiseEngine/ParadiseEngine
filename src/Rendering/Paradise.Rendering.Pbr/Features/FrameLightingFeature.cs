using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Paradise.Features;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>Publishes shared camera, light and shadow uniforms for all lighting consumers.</summary>
/// <remarks>The camera and frame constants go in a uniform block; the lights and shadow views in the
/// <c>frameLights</c> storage buffer, which grows between frames to what a frame holds.</remarks>
public sealed class FrameLightingFeature : IRenderFeature
{
    internal const int InitialLightCapacity = 16;
    private static readonly ulong LightStride = (ulong)Unsafe.SizeOf<FrameLightGpu>();

    private readonly PbrContext _ctx;
    private ShadowFrameData _shadows;
    private LightGridFrameData _lightCulling;
    private FrameLightGpu[] _lights = new FrameLightGpu[InitialLightCapacity];
    private BufferHandle _lightBuffer;
    private int _lightCount;
    private uint _sunLight = FrameUniformsGpu.NoSunLight;

    internal FrameLightingFeature(PbrContext ctx)
    {
        _ctx = ctx;
        _lightBuffer = CreateLightBuffer();
    }

    public FeatureDefinition Definition => PbrFeatures.FrameLighting;
    public FrameRequirements Requires => FrameRequirements.None;

    public void Setup(in FrameContext frame)
    {
        _shadows = frame.Blackboard.TryGet(ShadowFrameData.Key, out var shadows)
            ? shadows : _ctx.Fallbacks.Shadows(frame.Graph);
        _lightCulling = frame.Blackboard.TryGet(LightGridFrameData.Key, out var grid)
            ? grid : _ctx.Fallbacks.LightGrid(frame.Graph);
        UploadLights();
        UploadFrameUniforms(_ctx.Scene, frame.Blackboard.TryGet(ContactShadowFeature.Result, out _));
        frame.Blackboard.Publish(FrameLightingData.Key, new FrameLightingData(
            frame.Graph.ImportBuffer(_ctx.FrameUniformBuffer), PbrContext.FrameUniformBytes,
            frame.Graph.ImportBuffer(_lightBuffer), LightBufferBytes));
    }

    public void Resize(uint width, uint height) { }

    public void Dispose() => _ctx.Renderer.DestroyBuffer(_lightBuffer);

    /// <summary>Elements the light buffer holds; it grows, never shrinks.</summary>
    internal int LightCapacity => _lights.Length;

    /// <summary>Elements the last frame uploaded: its lights, then its shadow views, then a dark sun where it has one.</summary>
    internal int LightCount => _lightCount;

    /// <summary>The element the last frame's first shadow view went to: just past its lights.</summary>
    internal int FirstViewElement => _firstView;

    private int _firstView;

    private ulong LightBufferBytes => (ulong)_lights.Length * LightStride;

    private BufferHandle CreateLightBuffer() => _ctx.Renderer.CreateBuffer(new BufferDesc(
        "PbrFrameLights", LightBufferBytes, BufferUsage.Storage | BufferUsage.CopyDst));

    // The frame UBO's CPU mirror lives in a field and is filled in place, never through a local: when
    // it held the lights and shadow views it was 49 KB, and Mono's wasm interpreter aborts the whole
    // runtime when it tiers up a method whose locals exceed its frame budget ("locals size too big"),
    // seconds into steady rendering. Keep it a field should the block grow again.
    private FrameUniformsGpu _frameUniforms;

    /// <summary>The light in slot <paramref name="lightIndex"/> as the last frame uploaded it, for tests.</summary>
    internal SceneLightGpu LightForTest(int lightIndex) => _lights[lightIndex].Light;

    // World-space camera forward from the row-vector view matrix (third column is -forward).
    private static Vector3 CameraForward(in Matrix4x4 view) =>
        Vector3.Normalize(new Vector3(-view.M13, -view.M23, -view.M33));

    private void UploadFrameUniforms(PbrScene scene, bool contactActive)
    {
        // Filled in place through a ref to the field (see _frameUniforms).
        ref var frame = ref _frameUniforms;
        // The field persists between frames, so start from zero to keep the semantics of the fresh
        // struct this used to allocate. AmbientSh is the one that would actually bite: it is written
        // only when the scene carries SH coefficients, and its [0].w is the flag that switches the
        // shader onto the SH ambient path — a stale one keeps that path on after a scene drops it.
        frame = default;
        frame.Time = new Vector4(scene.ElapsedSeconds, _ctx.TemporalSample, 0f, 0f);
        frame.CameraPos = new Vector4(scene.Camera.Position, 0f);
        frame.Ambient = new Vector4(scene.Ambient.Sky, scene.Ambient.Exposure);
        frame.AmbientEquator = new Vector4(scene.Ambient.Equator, _ctx.Lights.Count);
        frame.AmbientGround = new Vector4(scene.Ambient.Ground, scene.Ambient.Flat ? 1f : 0f);
        // x: sky-reflection specular enabled (Godot reflected_light_source = Sky).
        frame.AaSettings = new Vector4(
            scene.HasSkyBackground && scene.SkyReflections ? 1f : 0f,
            _ctx.SpecularAaVariance, _ctx.SpecularAaClamp, _ctx.RenderSize.Height / (float)_ctx.OutputSize.Height);
        // The froxel grid, as the fragment shader's cluster lookup needs it. Retracted to zero
        // while light culling is switched off: clusterParams.x < 1 is the shader's "test every
        // light" fallback, and without it a stale mask buffer would keep culling lights that
        // nothing is binning any more.
        frame.CameraForward = new Vector4(CameraForward(_ctx.View), _lightCulling.Near);
        frame.ClusterParams = _lightCulling.TilesX > 0
            ? new Vector4(_lightCulling.TilesX, _lightCulling.TilesY, _lightCulling.ZSlices, _lightCulling.Far)
            : default;
        // x: 1/atlasSize. yzw: tone mapping — mode, exposure, white point.
        frame.ShadowSettings = new Vector4(
            1f / _shadows.AtlasSize,
            (float)scene.Tonemap.Mode,
            scene.Tonemap.Exposure,
            scene.Tonemap.White);
        frame.ShadowFilter = new Vector4(_shadows.BlurTexels, Math.Clamp(_shadows.CascadeBlend, 0, 0.3f), _firstView, _shadows.Views.Count);
        // Identity on a singular view-projection (degenerate camera) rather than NaN — the same
        // precedent as the sky's unprojection.
        frame.InvViewProj = Matrix4x4.Invert(_ctx.ViewProjection, out var invViewProj) ? invViewProj : Matrix4x4.Identity;
        // L2 sky-SH ambient: coefficients pass through verbatim; [0].w flags the SH path on.
        if (scene.Ambient.Sh is { Length: 9 } sh)
        {
            frame.AmbientSh[0] = new Vector4(sh[0], 1f);
            for (var i = 1; i < 9; i++)
            {
                frame.AmbientSh[i] = new Vector4(sh[i], 0f);
            }
        }
        frame.LightSets = FrameLightSetsGpu.For(_sunLight, _lightCulling.HasLists, (int)frame.AmbientEquator.W);
        frame.ViewProj = _ctx.ViewProjection;
        var contact = scene.ContactShadows;
        frame.ContactShadowSettings = new Vector4(Math.Clamp(contact.Length, 0.001f, 10f),
            Math.Clamp(contact.Thickness, 0.001f, 1f), Math.Clamp(contact.Steps, 4, 64),
            contactActive ? Math.Clamp(contact.Strength, 0, 1) : 0);
        _ctx.Renderer.UpdateBuffer<FrameUniformsGpu>(_ctx.FrameUniformBuffer, 0, MemoryMarshal.CreateReadOnlySpan(ref frame, 1));
    }

    /// <summary>Fills and uploads the frame's lights, then its shadow views, growing the buffer first if they do
    /// not fit.</summary>
    /// <remarks>A dark first directional light (<see cref="FrameLights.DarkSun"/>) goes past them all, where nothing but the
    /// sky's reflection, by <c>lightSets.sun</c>, reads it.</remarks>
    private void UploadLights()
    {
        var frameLights = _ctx.Lights;
        var lights = frameLights.Count;
        var views = _shadows.Views.Count;
        var darkSun = frameLights.DarkSun;
        _firstView = lights;
        _lightCount = Math.Max(lights + views + (darkSun is null ? 0 : 1), 1);
        EnsureLightCapacity(_lightCount);
        var records = _lights.AsSpan(0, _lightCount);
        // A light leaves its element's last word unused; cleared so the upload is the frame's alone.
        records.Clear();
        _sunLight = FrameUniformsGpu.NoSunLight;
        if (darkSun is not null)
        {
            _sunLight = (uint)(lights + views);
            records[lights + views].Light = darkSun.ToGpu();
        }
        for (var i = 0; i < lights; i++)
        {
            var source = frameLights[i];
            ref var light = ref records[i].Light;
            light = source.ToGpu();
            light.SpotAngles.W = source.CastsShadows ? Math.Clamp(source.ShadowStrength, 0, 1) : 0;
            // The shader's own test for a directional light, so the two cannot disagree.
            if (light.PositionAndType.W < 0.5f && _sunLight == FrameUniformsGpu.NoSunLight) _sunLight = (uint)i;
            // Per-light shadow params: base view index (spotAngles.z), strength (spotAngles.w),
            // face count (shadowAtlas.y), soft-shadow flag (shadowAtlas.w) and shadow texel world
            // size (sizeParams.y — the bias scale, see ShadowFeature). shadowAtlas.x carries
            // the distance-attenuation decay, .z the LIGHT_PARAM_SPECULAR amount and sizeParams.x
            // the light's angular/world size (all set by ToGpu) and must be preserved here.
            var sceneIndex = frameLights.SceneIndex(i);
            if (_shadows.FirstView(sceneIndex) < 0) continue;
            light.SpotAngles.Z = _shadows.FirstView(sceneIndex);
            light.SpotAngles.W = Math.Clamp(source.ShadowStrength, 0f, 1f);
            light.ShadowAtlas = new Vector4(light.ShadowAtlas.X, _shadows.ViewCount(sceneIndex), light.ShadowAtlas.Z, source.SoftShadows ? 1f : 0f);
            light.SizeParams.Y = _shadows.TexelWorld(sceneIndex);
            light.SizeParams.W = source.Type == PbrLightType.Directional
                ? MathF.Tan(Math.Clamp(source.ShadowAngularDiameter, 0, 45) * MathF.PI / 360f)
                : Math.Clamp(source.ShadowSourceRadius, 0, 100f);
        }

        // Compact view indices address matrices and tile metadata together; physical atlas
        // allocation can move without changing a light's identity or its cube-face order.
        var atlasSize = (float)_shadows.AtlasSize;
        for (var index = 0; index < views; index++)
        {
            var view = _shadows.Views[index];
            var tile = view.Tile;
            ref var record = ref records[lights + index].View;
            record.ViewProj = view.Vp;
            record.Rect = new Vector4(tile.X + 1, tile.Y + 1, tile.Size - 2, tile.Size - 2) / atlasSize;
            record.Data = new Vector4(view.TexelWorld, view.SplitNear, view.SplitFar, 0);
            record.Depth = new Vector4(view.DepthRange, view.Perspective ? 1 : 0, tile.Size - 2);
        }
        _ctx.Renderer.UpdateBuffer<FrameLightGpu>(_lightBuffer, 0, records);
    }

    /// <summary>Doubles the light buffer until it holds <paramref name="required"/> elements. Runs in
    /// setup, before any pass of the frame binds it; work already submitted keeps the old one alive.</summary>
    private void EnsureLightCapacity(int required)
    {
        if (required <= _lights.Length) return;
        var capacity = _lights.Length;
        while (capacity < required) capacity *= 2;
        _lights = new FrameLightGpu[capacity];
        _ctx.Renderer.DestroyBuffer(_lightBuffer);
        _lightBuffer = CreateLightBuffer();
    }
}

/// <summary>The frame's uploaded camera and frame constants (<paramref name="Uniforms"/>) and its lights and
/// shadow views (<paramref name="Lights"/>, elements of <see cref="FrameLightGpu"/>).</summary>
/// <remarks><paramref name="LightBytes"/> is the light buffer's capacity, which changes only when it grows, so a
/// group that binds it is rebuilt only then.</remarks>
public readonly record struct FrameLightingData(GraphBuffer Uniforms, ulong BufferBytes, GraphBuffer Lights, ulong LightBytes)
{
    public static FrameDataKey<FrameLightingData> Key { get; } = new("Pbr.FrameLighting");
}
