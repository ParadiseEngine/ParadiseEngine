using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>Holds renderer resources and frame data shared by PBR features.</summary>
/// <remarks>Features publish frame results through the blackboard; this context owns common resources.</remarks>
internal sealed class PbrContext : IDisposable
{
    private readonly DrawRing _drawRing;

    public PbrContext(IRenderer renderer, ILogger log, MaterialPrograms programs, EnginePrograms shaders, FrameSize outputSize)
    {
        Renderer = renderer;
        Log = log;
        Programs = programs;
        Shaders = shaders;
        RenderSize = OutputSize = outputSize;
        Targets = new GraphTextureRegistry(renderer);
        BindGroups = new BindGroupCache(renderer);
        Fallbacks = new PbrFallbackResources(renderer, Targets);

        DrawStride = renderer.UniformBufferOffsetAlignment;
        _drawRing = new DrawRing(renderer, "PbrDrawRing", programs.Group(0), (uint)Unsafe.SizeOf<DrawUniformsGpu>());
        _drawRing.EnsureCapacity(DrawBufferCapacity.Initial);

        // Joint palettes start small and grow (EnsureJointCapacity) as skinned instances need them.
        JointCapacity = PbrRenderer.InitialSkinnedJoints;
        JointPalettes = new Matrix4x4[JointCapacity];
        JointPalettes.AsSpan().Fill(Matrix4x4.Identity);
        JointBuffer = CreateJointBuffer();

        Trace = new TraceScene(renderer, log);
        FrameUniformBuffer = renderer.CreateBuffer(new BufferDesc(
            "PbrFrameUniforms", (ulong)Unsafe.SizeOf<FrameUniformsGpu>(), BufferUsage.Uniform | BufferUsage.CopyDst));

        LinearClampSampler = renderer.CreateSampler(new SamplerDesc(
            "PbrCompositeSampler",
            SamplerAddressMode.ClampToEdge, SamplerAddressMode.ClampToEdge, SamplerAddressMode.ClampToEdge,
            SamplerFilterMode.Linear, SamplerFilterMode.Linear, SamplerFilterMode.Nearest));
    }

    public IRenderer Renderer { get; }
    public ILogger Log { get; }
    public MaterialPrograms Programs { get; }

    /// <summary>The engine's own programs, as they are now; every part of the renderer loads them here.</summary>
    public EnginePrograms Shaders { get; }

    public GraphTextureRegistry Targets { get; }
    public BindGroupCache BindGroups { get; }
    public PbrFallbackResources Fallbacks { get; }
    public MaterialResourceCache Materials { get; set; } = null!;
    public float SpecularAaVariance { get; set; }
    public float SpecularAaClamp { get; set; }
    public bool TraceGlobalIllumination { get; set; }

    /// <summary>The size the scene is drawn at: every pass and target before <see cref="PbrFeatureOrder.Upscaling"/>.</summary>
    public FrameSize RenderSize { get; private set; }

    /// <summary>The size of the finished frame: every pass and target from <see cref="PbrFeatureOrder.Upscaling"/> on.</summary>
    public FrameSize OutputSize { get; private set; }

    /// <summary>Byte stride of the per-draw uniform ring in the final frame draw order.</summary>
    public uint DrawStride { get; }
    public BufferHandle DrawUniformRing => _drawRing.Buffer;
    public BindGroupHandle DrawGroup => _drawRing.Group;
    public byte[] DrawStaging => _drawRing.Staging;
    public int DrawCapacity => _drawRing.Capacity;

    public void EnsureDrawCapacity(int required) => _drawRing.EnsureCapacity(required);

    public PbrFrameData Frame { get; } = new();
    public List<FrameDraw> Opaque => Frame.Opaque;
    public List<FrameDraw> Blend => Frame.Blend;

    /// <summary>Joint palettes for skinned instances, packed end to end and indexed by
    /// <see cref="PbrInstance.JointOffset"/>. Bound unconditionally wherever a program declares
    /// it: WebGPU requires every declared binding to be present, so a scene with no skinned mesh
    /// still binds this at its minimum size.</summary>
    public BufferHandle JointBuffer { get; private set; }
    public Matrix4x4[] JointPalettes { get; private set; }
    public int JointCapacity { get; private set; }
    public ulong JointBufferBytes => (ulong)JointCapacity * (ulong)Unsafe.SizeOf<Matrix4x4>();
    public int JointHighWater;

    /// <summary>Bumped whenever <see cref="JointBuffer"/> is replaced. A bind group built over the
    /// palette outside the frame graph rebuilds when this changes (<see cref="JointBinding"/>).</summary>
    public int JointGeneration { get; private set; }

    /// <summary>Grows the palette to hold at least <paramref name="required"/> matrices, doubling up to
    /// <see cref="PbrRenderer.MaxSkinnedJoints"/>. Staged matrices are kept; new slots are identity.
    /// Call between frames: bind groups recorded this frame name the buffer being replaced.</summary>
    /// <returns>False when <paramref name="required"/> is beyond the maximum.</returns>
    public bool EnsureJointCapacity(int required)
    {
        if (required <= JointCapacity) return true;
        if (required > PbrRenderer.MaxSkinnedJoints) return false;
        var capacity = JointCapacity;
        while (capacity < required) capacity = (int)Math.Min((long)capacity * 2, PbrRenderer.MaxSkinnedJoints);

        var palettes = new Matrix4x4[capacity];
        JointPalettes.CopyTo(palettes, 0);
        palettes.AsSpan(JointCapacity).Fill(Matrix4x4.Identity);
        Renderer.DestroyBuffer(JointBuffer);
        JointPalettes = palettes;
        JointCapacity = capacity;
        JointBuffer = CreateJointBuffer();
        JointGeneration++;
        return true;
    }

    private BufferHandle CreateJointBuffer()
    {
        var buffer = Renderer.CreateBuffer(new BufferDesc(
            "PbrJointPalettes", JointBufferBytes, BufferUsage.Storage | BufferUsage.CopyDst));
        Renderer.UpdateBuffer<Matrix4x4>(buffer, 0, JointPalettes);
        return buffer;
    }

    /// <summary>Shared linear-clamp sampler for filtered fullscreen inputs.</summary>
    public SamplerHandle LinearClampSampler { get; }

    /// <summary>The scene as the compute tracer sees it: merged hierarchies and the frame's
    /// instances. Built by the renderer before features set up, in frames something traces.</summary>
    public TraceScene Trace { get; }

    /// <summary>The camera and lighting uniforms uploaded by frame lighting and shared with raster and compute passes.</summary>
    public BufferHandle FrameUniformBuffer { get; }
    public static ulong FrameUniformBytes => (ulong)Unsafe.SizeOf<FrameUniformsGpu>();

    /// <summary><see cref="PbrRenderer.LightBudget"/>.</summary>
    public int LightBudget { get; set; } = PbrRenderer.DefaultLightBudget;

    /// <summary>The scene lights the frame shades. Chosen after every feature's <c>PrepareFrame</c>, which may still change
    /// the scene, and before any feature sets up.</summary>
    public FrameLights Lights { get; } = new();

    public void SelectLights() => Lights.Select(Scene.Lights, LightBudget);

    /// <summary><see cref="PbrRenderer.DecalBudget"/>.</summary>
    public int DecalBudget { get; set; } = PbrRenderer.DefaultDecalBudget;

    /// <summary><see cref="PbrRenderer.FogVolumeBudget"/>.</summary>
    public int FogVolumeBudget { get; set; } = PbrRenderer.DefaultFogVolumeBudget;

    /// <summary>The frame's decals, in slot order: packed by <see cref="DecalFeature"/> in <c>PrepareFrame</c>, before
    /// any feature sets up, because light culling, which bins them, sets up before the decals do.</summary>
    public FroxelBoxes Decals { get; } = new();

    /// <summary>The frame's fog volumes, in slot order, left by the fog feature that integrates the frame as
    /// <see cref="Decals"/> are.</summary>
    public FroxelBoxes FogVolumes { get; } = new();

    // Frame-local: set by RenderFrame before any feature runs, read by every recorder.
    public PbrScene Scene { get; private set; } = null!;
    public Matrix4x4 View { get; private set; }

    /// <summary>The frame's [0, 1] projection, jittered when temporal AA runs.</summary>
    public Matrix4x4 Projection { get; private set; }

    /// <summary>The reversed-Z form of <see cref="Projection"/> the camera is drawn with.</summary>
    public Matrix4x4 DeviceProjection { get; private set; }
    private Vector2 _previousProjectionJitterUv;
    private Vector2 _submittedProjectionJitterUv;
    public Vector2 ProjectionJitterUv { get; private set; }
    public Vector2 MotionJitterDelta => ProjectionJitterUv - _previousProjectionJitterUv;
    public Matrix4x4 ViewProjection { get; private set; }

    /// <summary>Which temporal sample this frame is, from 1, while TAA accumulates; zero otherwise.</summary>
    /// <remarks>Screen-space noise varies with it, so TAA averages a pattern that would otherwise stay fixed.</remarks>
    public uint TemporalSample { get; set; }

    /// <summary>Whether this frame's scene is upscaled from several frames, which then does what temporal antialiasing would.</summary>
    /// <remarks>Decided once a frame, before any feature prepares, so that only one of the two jitters the camera.</remarks>
    public bool TemporalUpscaling { get; set; }

    public void BeginFrame(PbrScene scene)
    {
        Scene = scene;
        TemporalSample = 0;
        TraceGlobalIllumination = false;
        Decals.Clear();
        FogVolumes.Clear();
        Lights.Clear();
        Frame.DrawStatistics.Reset();
        View = scene.Camera.View;
        _previousProjectionJitterUv = _submittedProjectionJitterUv;
        SetProjection(scene.Camera.Projection);
    }

    /// <summary>Keeps this frame's jitter as the previous one only when the frame was submitted.</summary>
    /// <remarks>Motion vectors measure against the last frame the GPU drew; a dropped frame drew nothing.</remarks>
    public void EndFrame(bool submitted)
    {
        if (submitted) _submittedProjectionJitterUv = ProjectionJitterUv;
    }

    /// <summary>Sets the frame's projection without changing the authored camera.</summary>
    public void SetProjection(in Matrix4x4 projection, Vector2 jitterUv = default)
    {
        Projection = projection;
        ProjectionJitterUv = jitterUv;
        DeviceProjection = PbrMath.ReverseDepth(projection);
        ViewProjection = PbrMath.ViewProjection(View, DeviceProjection);
    }

    public void Resize(FrameSize renderSize, FrameSize outputSize)
    {
        RenderSize = renderSize;
        OutputSize = outputSize;
    }

    public TextureDesc RenderSizeTarget(TextureFormat format) => PbrTargets.RenderTarget(RenderSize.Width, RenderSize.Height, format);

    public TextureDesc OutputSizeTarget(TextureFormat format) => PbrTargets.RenderTarget(OutputSize.Width, OutputSize.Height, format);

    /// <summary>Group 1 of surface shaders' depth programs (<see cref="MaterialPrograms.SurfaceFrameGroup"/>), over the
    /// frame uniforms and the current joint palette, as the prepass and the shadow casters bind it.</summary>
    public BindGroupHandle SurfaceFrameGroup => (_surfaceFrame ??= new FrameBinding(this, "PbrSurfaceDepthFrame", Programs.SurfaceFrameGroup)).Group;

    private FrameBinding? _surfaceFrame;

    public void Dispose()
    {
        _surfaceFrame?.Dispose();
        _drawRing.Dispose();
        Renderer.DestroyBuffer(JointBuffer);
        Renderer.DestroySampler(LinearClampSampler);
        Renderer.DestroyBuffer(FrameUniformBuffer);
        Trace.Dispose();
        BindGroups.Dispose();
        Fallbacks.Dispose();
        Targets.Dispose();
    }
}

/// <summary>The unit cubes of one kind that a frame bins in the light grid's froxels (#621), decals or fog volumes, by
/// their transforms and in slot order, and how many of the scene's the frame's budget left out.</summary>
internal sealed class FroxelBoxes
{
    private Matrix4x4[] _transforms = new Matrix4x4[16];

    public int Count { get; private set; }

    /// <summary>What the frame left out of the scene's: past the budget, or for another limit.</summary>
    public int Dropped { get; set; }

    /// <summary>How many of <see cref="Dropped"/> the budget left out.</summary>
    public int PastBudget { get; set; }

    /// <summary>Whether the sets are wanted a screen tile's column, for a fog that is marched, rather than a froxel.</summary>
    public bool Columns { get; set; }

    public ReadOnlySpan<Matrix4x4> Transforms => _transforms.AsSpan(0, Count);

    public void Clear()
    {
        Count = 0;
        Dropped = 0;
        PastBudget = 0;
        Columns = false;
    }

    public void Add(in Matrix4x4 transform)
    {
        if (Count == _transforms.Length) Array.Resize(ref _transforms, Count * 2);
        _transforms[Count++] = transform;
    }
}

/// <summary>What every post pass is: one fullscreen triangle with the pass's declared group 0.</summary>
internal static class Fullscreen
{
    public static void Record(ref PassRecording pass, PipelineHandle pipeline)
    {
        pass.Encoder.SetPipeline(pipeline);
        pass.SetBindGroup(0);
        pass.Encoder.Draw(new DrawCommand(3, 1, 0, 0));
    }
}

/// <summary>A bind group over the frame uniforms (binding 0), the joint palette (4) and, where the layout has it, another
/// palette-sized buffer (10), which follows the palette when <see cref="PbrContext.EnsureJointCapacity"/> replaces it.</summary>
/// <remarks>Group 1 of a surface shader's depth and motion programs, which hold the main program's binding numbers.</remarks>
internal sealed class FrameBinding(PbrContext ctx, string name, BindGroupLayoutDesc layout) : IDisposable
{
    private BindGroupHandle _group;
    private int _generation = -1;
    private BufferHandle _previous;

    /// <summary>The group over the current palette, and <paramref name="previousJoints"/> at binding 10.</summary>
    public BindGroupHandle GroupWith(BufferHandle previousJoints)
    {
        if (_generation == ctx.JointGeneration && _previous == previousJoints) return _group;
        if (_group.IsValid) ctx.Renderer.DestroyBindGroup(_group);
        var entries = new List<BindGroupEntryDesc>
        {
            BindGroupEntryDesc.ForBuffer(0, ctx.FrameUniformBuffer, 0, PbrContext.FrameUniformBytes),
            BindGroupEntryDesc.ForBuffer(4, ctx.JointBuffer, 0, ctx.JointBufferBytes),
        };
        if (previousJoints.IsValid) entries.Add(BindGroupEntryDesc.ForBuffer(10, previousJoints, 0, ctx.JointBufferBytes));
        _group = ctx.Renderer.CreateBindGroup(new BindGroupDesc(name, layout, entries.ToArray()));
        _generation = ctx.JointGeneration;
        _previous = previousJoints;
        return _group;
    }

    public BindGroupHandle Group => GroupWith(default);

    public void Dispose()
    {
        if (_group.IsValid) ctx.Renderer.DestroyBindGroup(_group);
        _group = default;
    }
}

/// <summary>A one-entry bind group over the joint palette (binding 0) that follows the palette when
/// <see cref="PbrContext.EnsureJointCapacity"/> replaces it.</summary>
/// <remarks>For bind groups a feature holds across frames; frame-graph bindings resolve the current
/// buffer each frame on their own.</remarks>
internal sealed class JointBinding(PbrContext ctx, string name, BindGroupLayoutDesc layout) : IDisposable
{
    private BindGroupHandle _group;
    private int _generation = -1;

    /// <summary>The group over the current palette, rebuilt if the palette grew since it was made.</summary>
    public BindGroupHandle Group
    {
        get
        {
            if (_generation == ctx.JointGeneration) return _group;
            if (_group.IsValid) ctx.Renderer.DestroyBindGroup(_group);
            _group = ctx.Renderer.CreateBindGroup(new BindGroupDesc(name, layout, new[]
            {
                BindGroupEntryDesc.ForBuffer(0, ctx.JointBuffer, 0, ctx.JointBufferBytes),
            }));
            _generation = ctx.JointGeneration;
            return _group;
        }
    }

    public void Dispose()
    {
        if (_group.IsValid) ctx.Renderer.DestroyBindGroup(_group);
        _group = default;
    }
}
