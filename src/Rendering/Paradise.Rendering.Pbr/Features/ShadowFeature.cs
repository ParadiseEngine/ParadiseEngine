using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Paradise.Features;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>Stabilized directional cascades and a dynamic atlas shared with local lights.
/// Each tile is rendered through its own viewport in one depth pass. A whole light's faces are
/// admitted together; atlas pressure lowers their resolution before dropping the light.</summary>
public sealed class ShadowFeature : IRenderFeature
{
    private const uint DefaultMapSize = 1024;
    // Metadata and texture budgets are independent of the number of unshadowed lights.
    private const int MaxViews = FrameUniformsGpu.MaxShadowViews;

    private readonly PbrContext _ctx;
    private readonly DepthBatching _batches = new();
    private readonly DepthInstanceBuffer<ShadowDrawUniformsGpu> _instances;
    private ShaderProgramDesc? _instancedProgram;
    private PipelineHandle _instancedPipeline;
    private PipelineHandle _instancedSkinnedPipeline;
    private readonly ShaderProgramDesc _program;
    private readonly PipelineHandle _pipeline;
    private PipelineHandle _skinnedPipeline;
    // Alpha-tested casters, by [instanced, skinned]: they bind the material in group 2 and discard.
    private ShaderProgramDesc? _cutoutProgram;
    private ShaderProgramDesc? _cutoutInstancedProgram;
    private readonly PipelineHandle[] _cutoutPipelines = new PipelineHandle[4];
    private readonly DrawRing _drawUniforms;
    private readonly JointBinding _jointGroup;
    private uint _mapSize = DefaultMapSize;
    private float _blurTexels = 3f;
    private uint _allocatedAtlasSize;
    private uint _atlasSize = 4096;
    private readonly ShadowAtlasAllocator _atlas = new();
    private readonly List<ShadowAtlasRequest> _requests = [];
    private int _stagedDraws;

    private readonly List<ShadowView> _views = [];
    private GpuDrivenFrameData _gpu;
    private ShaderProgramDesc? _gpuProgram;
    private PipelineHandle _gpuPipeline;
    private BufferHandle _gpuViews;
    private int _gpuViewCapacity;
    private byte[] _gpuViewStaging = [];
    private Matrix4x4[] _gpuViewMatrices = [];
    private BindGroupLayoutDesc? _gpuCullGroup;
    private ComputePipelineHandle _gpuReset;
    private ComputePipelineHandle _gpuCull;
    private BufferHandle _gpuCullUniforms;
    private ShadowCullUniformsGpu _gpuCullCounts;
    private GrowableBuffer _gpuViewProjections;
    private GrowableBuffer _gpuArguments;
    private GrowableBuffer _gpuVisible;

    [StructLayout(LayoutKind.Sequential, Size = 48)]
    private struct ShadowCullUniformsGpu
    {
        public uint Slots;
        public uint Groups;
        public uint Views;
        public uint VisibleCapacity;
        public GpuTableOffsets Tables;
        public uint Culling;
    }
    private readonly int[] _firstView = new int[FrameUniformsGpu.MaxSceneLights];
    private readonly int[] _viewCount = new int[FrameUniformsGpu.MaxSceneLights];
    // Retained in the light record for custom shaders; built-ins use per-view texel sizes.
    private readonly float[] _texelWorld = new float[FrameUniformsGpu.MaxSceneLights];

    internal ShadowFeature(PbrContext ctx)
    {
        _ctx = ctx;
        var renderer = ctx.Renderer;
        _instances = new DepthInstanceBuffer<ShadowDrawUniformsGpu>(renderer, "PbrShadowInstances");

        // Shader taps clamp to tile texel centers before hardware comparison filtering.
        Sampler = renderer.CreateSampler(new SamplerDesc(
            "PbrShadowSampler",
            SamplerAddressMode.ClampToEdge, SamplerAddressMode.ClampToEdge, SamplerAddressMode.ClampToEdge,
            SamplerFilterMode.Linear, SamplerFilterMode.Linear, SamplerFilterMode.Nearest,
            MaxAnisotropy: 1, Compare: CompareFunction.LessEqual));

        // Preserve the one-layer array layout used by raster, GI and custom shader bindings.
        EnsureAtlas();
        // Plan() is where "no light has a tile" is normally established, and a build with shadows
        // switched off never runs one — so the invariant is established here too, rather than
        // resting on _firstView's zeroes, which mean "view 0" and not "no view".
        ClearPlan();

        // Depth-only caster pipeline. Its group-0 draw UBO is a dynamic-offset ring like the main
        // one; the vertex layout reads position from the full interleaved mesh stride (shadow.slang
        // declares only location 0).
        _program = ShaderPrograms.WithDynamicDrawRing(ShaderPrograms.Load("Shaders.shadow"));
        var draw = default(ShadowDrawUniformsGpu);
        ShadowDrawFields(ShaderMirror.Uniform(_program, "draw", ref draw), ref draw);
        _pipeline = renderer.CreateDepthOnlyPipeline(_program, TextureFormat.Depth32Float,
            ShaderPrograms.PositionOnlyLayout(ctx.Programs.MeshStride));

        _drawUniforms = new DrawRing(renderer, "PbrShadowDrawRing", ShaderPrograms.FindGroup(_program, 0),
            (uint)Unsafe.SizeOf<ShadowDrawUniformsGpu>());
        _jointGroup = new JointBinding(ctx, "PbrShadowJointGroup", ShaderPrograms.FindGroup(_program, 1));
    }

    public FeatureDefinition Definition => PbrFeatures.Shadows;
    public FrameRequirements Requires => FrameRequirements.None;

    /// <summary>Rejects rigid casters outside each light view, independently of camera visibility.</summary>
    public bool CasterCullingEnabled { get; set; } = true;
    public int DrawCalls { get; private set; }
    public int SavedDrawCalls { get; private set; }
    public int CulledDrawCount { get; private set; }

    /// <summary>Number of parallel camera-depth slices for a directional light, 1..4.</summary>
    public int CascadeCount { get; set; } = 4;
    /// <summary>Practical split blend: 0 is uniform, 1 logarithmic.</summary>
    public float CascadeSplitLambda { get; set; } = 0.65f;
    /// <summary>Maximum camera depth receiving directional shadows, in metres.</summary>
    public float MaxDistance { get; set; } = 100f;
    /// <summary>Fraction of a cascade blended into the following cascade, 0..0.3.</summary>
    public float CascadeBlend { get; set; } = 0.1f;
    /// <summary>Shared atlas extent (power of two, 512..8192). Memory is bounded by this value,
    /// irrespective of the number of lights. Local lights and directional cascades share it.</summary>
    public uint AtlasSize
    {
        get => _atlasSize;
        set => _atlasSize = Math.Clamp(ShadowAtlasAllocator.RoundResolution(value), 512u, 8192u);
    }
    /// <summary>The most recent frame's admitted views, for diagnostics and atlas inspection.</summary>
    public IReadOnlyList<ShadowView> Views => _views;

    /// <summary>Requested directional tile resolution and automatic local-light ceiling, rounded
    /// up to a power of two within 256..8192; atlas pressure may reduce it.</summary>
    public uint MapSize
    {
        get => _mapSize;
        set
        {
            var clamped = Math.Clamp(ShadowAtlasAllocator.RoundResolution(value), 256u, 8192u);
            if (clamped == _mapSize) return;
            _mapSize = clamped;
        }
    }

    /// <summary>Maximum PCSS search and filter radius in shadow texels, clamped to 0.5..32.</summary>
    public float BlurTexels
    {
        get => _blurTexels;
        set => _blurTexels = Math.Clamp(value, 0.5f, 32f);
    }

    /// <summary>Compatibility alias for half of <see cref="MaxDistance"/>.</summary>
    public float DirectionalRadius
    {
        get => MaxDistance * 0.5f;
        set => MaxDistance = value > 0 ? value * 2f : float.MaxValue;
    }

    /// <summary>The comparison sampler the scene pass reads the array with.</summary>
    public SamplerHandle Sampler { get; }

    public void Resize(uint width, uint height)
    {
        // AtlasSize controls texture allocation; MapSize controls tile requests, independent of frame size.
    }

    /// <summary>Clears retained diagnostics when the feature stops publishing its frame plan.</summary>
    public void OnEnabledChanged(bool enabled)
    {
        if (!enabled) ClearPlan();
    }

    private void ClearPlan()
    {
        DrawCalls = SavedDrawCalls = CulledDrawCount = 0;
        _views.Clear();
        Array.Fill(_firstView, -1);
        Array.Clear(_viewCount);
    }

    public void Setup(in FrameContext frame)
    {
        _gpu = frame.Blackboard.GetOrDefault(GpuDrivenFrameData.Key, default);
        Plan(_ctx.Scene, _ctx.View);
        EnsureAtlas();

        _stagedDraws = 0;
        _instances.Count = 0;
        var array = frame.Graph.Texture(PbrTargets.ShadowArray);
        frame.Blackboard.Publish(ShadowFrameData.Key, new ShadowFrameData(
            array, Sampler, _atlasSize, BlurTexels, CascadeBlend,
            _views, _firstView, _viewCount, _texelWorld));
        if (_views.Count == 0) return;
        var atlas = frame.Graph.AddRasterPass("Shadow.Atlas", RenderPassEvent.Shadows)
            .DepthLayer(array, 0, LoadOp.Clear, clear: 1f);
        if (_gpu.Active) DeclareGpuCasters(frame.Graph, atlas);
        atlas.Record(this, RecordAtlas);
    }

    /// <summary>Culls the GPU-driven instances against every admitted view on the GPU and declares
    /// group 0 of the caster program: the instance store, the views' visible lists and every view's
    /// projection, selected per view by dynamic offset.</summary>
    private void DeclareGpuCasters(FrameGraph graph, FrameGraph.PassBuilder atlas)
    {
        var (arguments, visible) = DeclareGpuCull(graph);
        if (_gpuProgram is null)
        {
            _gpuProgram = ShaderPrograms.WithDynamicBinding(ShaderPrograms.Load("Shaders.shadowGpu"), 0, 2);
            var view = default(Matrix4x4);
            ShaderMirror.Uniform(_gpuProgram, "shadowView", ref view).Field("viewProj", ref view).End();
            _gpuPipeline = _ctx.Renderer.CreateDepthOnlyPipeline(_gpuProgram, TextureFormat.Depth32Float,
                ShaderPrograms.PositionOnlyLayout(_ctx.Programs.MeshStride));
        }
        var stride = (int)_ctx.DrawStride;
        if (_gpuViewCapacity < _views.Count)
        {
            if (_gpuViews.IsValid) _ctx.Renderer.DestroyBuffer(_gpuViews);
            _gpuViewCapacity = DrawBufferCapacity.Grow(_gpuViewCapacity, _views.Count);
            _gpuViews = _ctx.Renderer.CreateBuffer(new BufferDesc("PbrGpuShadowViews", (ulong)(_gpuViewCapacity * stride),
                BufferUsage.Uniform | BufferUsage.CopyDst));
            _gpuViewStaging = new byte[_gpuViewCapacity * stride];
        }
        for (var view = 0; view < _views.Count; view++)
            MemoryMarshal.Write(_gpuViewStaging.AsSpan(view * stride), _views[view].Vp);
        _ctx.Renderer.UpdateBuffer<byte>(_gpuViews, 0, _gpuViewStaging.AsSpan(0, _views.Count * stride));
        atlas.Reads(arguments)
            .BindGroup(0, "PbrGpuShadow", ShaderPrograms.FindGroup(_gpuProgram, 0),
            [
                GraphBinding.TrackedBuffer(0, _gpu.Draws, 0, _gpu.DrawBytes),
                GraphBinding.TrackedBuffer(1, visible, 0, _gpuVisible.Bytes),
                GraphBinding.Buffer(2, _gpuViews, 0, (ulong)Unsafe.SizeOf<Matrix4x4>()),
            ]);
    }

    /// <summary>The compute pass listing, per admitted view, the GPU-driven instances inside it in the groups
    /// of their shadow level: the GPU twin of <see cref="CasterVisible"/>.</summary>
    private (GraphBuffer Arguments, GraphBuffer Visible) DeclareGpuCull(FrameGraph graph)
    {
        if (!_gpuReset.IsValid)
        {
            var program = ShaderPrograms.Load("Shaders.gpuShadowCull");
            var uniforms = default(ShadowCullUniformsGpu);
            ShaderMirror.Uniform(program, "cull", ref uniforms)
                .Field("counts", ref uniforms.Slots, trailingPadding: 12)
                .Field("tables", ref uniforms.Tables)
                .Field("flags", ref uniforms.Culling, trailingPadding: 12)
                .End();
            GpuDrivenFeature.ValidateInstances(program);
            _gpuCullGroup = ShaderPrograms.FindGroup(program, 0);
            _gpuReset = _ctx.Renderer.CreateComputePipeline(program, "resetArguments");
            _gpuCull = _ctx.Renderer.CreateComputePipeline(program, "cullShadowViews");
            _gpuCullUniforms = _ctx.Renderer.CreateBuffer(new BufferDesc("PbrGpuShadowCullUniforms",
                (ulong)Unsafe.SizeOf<ShadowCullUniformsGpu>(), BufferUsage.Uniform | BufferUsage.CopyDst));
        }
        var views = _views.Count;
        var renderer = _ctx.Renderer;
        _gpuCullCounts = new ShadowCullUniformsGpu
        {
            Slots = (uint)_gpu.SlotCount,
            Groups = (uint)_gpu.GroupCount,
            Views = (uint)views,
            VisibleCapacity = (uint)_gpu.VisibleCapacity,
            Tables = _gpu.Tables.Offsets,
            Culling = CasterCullingEnabled ? 1u : 0u,
        };
        renderer.UpdateBuffer<ShadowCullUniformsGpu>(_gpuCullUniforms, 0, MemoryMarshal.CreateReadOnlySpan(ref _gpuCullCounts, 1));
        if (_gpuViewMatrices.Length < views) _gpuViewMatrices = new Matrix4x4[DrawBufferCapacity.Grow(_gpuViewMatrices.Length, views)];
        for (var view = 0; view < views; view++) _gpuViewMatrices[view] = _views[view].Vp;
        _gpuViewProjections.Write<Matrix4x4>(renderer, "PbrGpuShadowViewProjections", _gpuViewMatrices.AsSpan(0, views));
        var argumentBytes = (ulong)(views * _gpu.GroupCount) * OcclusionCullingFeature.IndirectStride;
        var visibleBytes = (ulong)(views * _gpu.VisibleCapacity) * sizeof(uint);
        _gpuArguments.Ensure(renderer, "PbrGpuShadowArguments", argumentBytes, BufferUsage.Indirect);
        _gpuVisible.Ensure(renderer, "PbrGpuShadowVisible", visibleBytes);
        var arguments = graph.ImportBuffer(_gpuArguments.Buffer, GraphResourceScope.GraphOnly);
        var visible = graph.ImportBuffer(_gpuVisible.Buffer, GraphResourceScope.GraphOnly);
        var tables = _gpu.Tables;
        graph.AddComputePass("Shadow.CullGpu", RenderPassEvent.BeforeShadows, 10)
            .BindGroup(0, "PbrGpuShadowCull", _gpuCullGroup!,
            [
                GraphBinding.Buffer(0, _gpuCullUniforms, 0, (ulong)Unsafe.SizeOf<ShadowCullUniformsGpu>()),
                GraphBinding.Buffer(1, _gpu.InstanceBuffer, 0, _gpu.InstanceBytes),
                GraphBinding.Buffer(2, tables.Buffer, 0, tables.Bytes),
                GraphBinding.TrackedBuffer(3, _gpu.Draws, 0, _gpu.DrawBytes),
                GraphBinding.Buffer(4, _gpuViewProjections.Buffer, 0, _gpuViewProjections.Bytes),
                GraphBinding.TrackedBuffer(5, arguments, 0, argumentBytes, write: true),
                GraphBinding.TrackedBuffer(6, visible, 0, visibleBytes, write: true),
                GraphBinding.TrackedBuffer(7, _gpu.LodStates, 0, _gpu.LodStateBytes),
            ])
            .Record(this, RecordGpuCull);
        return (arguments, visible);
    }

    private static void RecordGpuCull(ShadowFeature self, ref PassRecording pass, int _)
    {
        ref var encoder = ref pass.Encoder;
        pass.SetBindGroup(0);
        var counts = self._gpuCullCounts;
        encoder.SetComputePipeline(self._gpuReset);
        encoder.Dispatch(new DispatchCommand((counts.Groups * counts.Views + 63) / 64, 1, 1));
        encoder.SetComputePipeline(self._gpuCull);
        encoder.Dispatch(new DispatchCommand((counts.Slots + 63) / 64, counts.Views, 1));
    }

    /// <summary>The GPU-driven shadow casters' indirect records, one per view and group.</summary>
    internal BufferHandle GpuArgumentBuffer => _gpuArguments.Buffer;

    /// <summary>The GPU-driven shadow casters' visible lists, one per view.</summary>
    internal BufferHandle GpuVisibleBuffer => _gpuVisible.Buffer;

    private void RecordGpuGroups(ref PassRecording pass, int view)
    {
        if (!_gpu.Active) return;
        ref var encoder = ref pass.Encoder;
        encoder.SetPipeline(_gpuPipeline);
        encoder.SetBindGroup(0, pass.BindGroup(0), dynamicOffset: (uint)view * _ctx.DrawStride);
        foreach (var group in _gpu.Groups.Span)
        {
            var primitive = group.Primitive;
            encoder.SetVertexBuffer(0, primitive.VertexBuffer, 0, primitive.VertexByteLength);
            encoder.SetIndexBuffer(primitive.IndexBuffer, IndexFormat.Uint32, 0, primitive.IndexByteLength);
            encoder.DrawIndexedIndirect(new DrawIndexedIndirectCommand(_gpuArguments.Buffer,
                ((ulong)view * (ulong)_gpu.GroupCount + (ulong)group.Index) * OcclusionCullingFeature.IndirectStride));
            DrawCalls++;
        }
    }

    /// <summary>Upload the caster uniforms the recorders staged. Here rather than at the end of
    /// <see cref="Setup"/> because staging happens while the graph RECORDS, which is inside the
    /// compile — and before the submit, because that is when the GPU reads the ring.</summary>
    public void BeforeSubmit()
    {
        _instances.Upload();
        if (_stagedDraws > 0)
            _ctx.Renderer.UpdateBuffer<byte>(_drawUniforms.Buffer, 0, _drawUniforms.Staging.AsSpan(0, _stagedDraws * (int)_ctx.DrawStride));
    }

    // Matrix indices remain compact regardless of where the allocator places the tiles.
    private void Plan(PbrScene scene, in Matrix4x4 view)
    {
        ClearPlan();
        if (CasterCount == 0 && !_gpu.Active) return;

        ComputeWorldBounds(out var center, out var extent);
        // Camera distance selects local-light tile resolution; use scene center if the view is singular.
        var cameraPosition = Matrix4x4.Invert(view, out var viewInverse)
            ? viewInverse.Translation
            : center;
        var requests = _requests;
        requests.Clear();
        var cascadeCount = Math.Clamp(CascadeCount, 1, 4);
        for (var i = 0; i < scene.Lights.Count && i < FrameUniformsGpu.MaxSceneLights; i++)
        {
            var light = scene.Lights[i];
            if (!light.CastsShadows) continue;
            var count = light.Type == PbrLightType.Directional ? cascadeCount : light.Type == PbrLightType.Point ? 6 : 1;
            var resolution = light.Type == PbrLightType.Directional ? _mapSize : light.ShadowResolution;
            if (resolution == 0)
            {
                // Projected angular extent chooses local-light resolution. Quantized powers of
                // two and retained rectangles avoid needless movement on steady scenes.
                var distance = MathF.Max(1f, Vector3.Distance(cameraPosition, light.Position));
                resolution = (uint)Math.Clamp(_mapSize * light.Range / distance, 128f, _mapSize);
            }
            requests.Add(new ShadowAtlasRequest(i, count, resolution, light.ShadowPriority));
        }
        _atlas.Allocate(_atlasSize, CollectionsMarshal.AsSpan(requests));
        var (cameraNear, cameraFar) = CascadedShadowMath.CameraRange(scene.Camera.Projection);
        var shadowFar = MathF.Max(cameraNear + 0.01f, MathF.Min(cameraFar, MathF.Max(MaxDistance, cameraNear + 0.01f)));
        foreach (var request in requests)
        {
            var lightTiles = _atlas.Tiles(request.Light);
            if (lightTiles.IsEmpty || _views.Count + lightTiles.Length > MaxViews) continue;
            var light = scene.Lights[request.Light];
            _firstView[request.Light] = _views.Count; // matrix/view index, distinct from physical layer
            _viewCount[request.Light] = lightTiles.Length;
            for (var f = 0; f < lightTiles.Length; f++)
            {
                var tile = lightTiles[f];
                var resolution = tile.Size - 2; // a clear one-texel guard around every viewport
                float texelWorld, splitNear = 0, splitFar = 0;
                Vector2 depth;
                Matrix4x4 vp;
                if (light.Type == PbrLightType.Directional)
                {
                    splitNear = CascadedShadowMath.Split(cameraNear, shadowFar, f, cascadeCount, CascadeSplitLambda);
                    splitFar = CascadedShadowMath.Split(cameraNear, shadowFar, f + 1, cascadeCount, CascadeSplitLambda);
                    var overlapNear = f == 0 ? splitNear : splitNear -
                        (splitNear - CascadedShadowMath.Split(cameraNear, shadowFar, f - 1, cascadeCount, CascadeSplitLambda)) * Math.Clamp(CascadeBlend, 0, 0.3f);
                    vp = CascadedShadowMath.Fit(scene.Camera, light.Direction, overlapNear, splitFar,
                        center, extent, resolution, out texelWorld, out depth);
                }
                else
                {
                    vp = ComputeLocalLightMatrix(light, f, resolution, out texelWorld);
                    depth = new Vector2(0.05f, MathF.Max(light.Range, 1f));
                }
                _views.Add(new ShadowView(request.Light, f, tile, vp, texelWorld, splitNear, splitFar,
                    depth, light.Type != PbrLightType.Directional));
                if (f == 0) _texelWorld[request.Light] = texelWorld;
            }
        }
    }

    private void EnsureAtlas()
    {
        if (_allocatedAtlasSize == _atlasSize) return;
        // Keep the array binding contract used by raster, GI and game shaders, with one layer.
        _ctx.Targets.Ensure(PbrTargets.ShadowArray,
            PbrTargets.RenderTarget(_atlasSize, _atlasSize, TextureFormat.Depth32Float, 1));
        _allocatedAtlasSize = _atlasSize;
    }

    private static void RecordAtlas(ShadowFeature self, ref PassRecording pass, int _)
    {
        if (!self._ctx.Frame.InstancingEnabled)
            self._drawUniforms.EnsureCapacity(checked(self._views.Count * self.CasterCount));
        for (var view = 0; view < self._views.Count; view++) RecordView(self, ref pass, view);
    }

    private static void RecordView(ShadowFeature self, ref PassRecording pass, int view)
    {
        if (self._ctx.Frame.InstancingEnabled) self.RecordInstanced(ref pass, view);
        else self.RecordDraws(ref pass, view);
        self.RecordGpuGroups(ref pass, view);
    }

    private void RecordDraws(ref PassRecording pass, int view)
    {
        ref var encoder = ref pass.Encoder;
        var item = _views[view];
        var vp = item.Vp;
        // Clip-space clipping confines geometry to this integer-aligned viewport; the empty
        // border and shader tap clamping keep hardware PCF from reaching adjacent tiles.
        encoder.SetViewport(item.Tile.X + 1, item.Tile.Y + 1, item.Tile.Size - 2, item.Tile.Size - 2);
        encoder.SetBindGroup(1, _jointGroup.Group);
        var activePipeline = -1;
        var boundMaterial = -1;
        var objects = CollectionsMarshal.AsSpan(_ctx.Frame.Objects);
        for (var i = 0; i < CasterCount; i++)
        {
            var draw = Caster(i);
            if (!draw.CastsShadow) continue;
            var primitive = draw.Primitive;
            ref readonly var data = ref objects[draw.ObjectIndex];
            if (!CasterVisible(primitive, data.Model * vp)) continue;
            var skinned = primitive.Skinned;
            var cutout = _ctx.Materials.IsCutout(primitive.MaterialId);
            var pipelineKey = (cutout ? 2 : 0) + (skinned ? 1 : 0);
            if (activePipeline != pipelineKey)
            {
                encoder.SetPipeline(cutout ? CutoutPipeline(instanced: false, skinned)
                    : skinned ? SkinnedPipeline() : _pipeline);
                activePipeline = pipelineKey;
            }
            if (cutout && boundMaterial != primitive.MaterialId)
            {
                encoder.SetBindGroup(2, _ctx.Materials.GetBindGroup(primitive.MaterialId));
                boundMaterial = primitive.MaterialId;
            }
            // RecordAtlas reserves every view's worst-case ring space before encoding.
            var uniforms = new ShadowDrawUniformsGpu
            {
                LightMvp = data.Model * vp,
                // The caster poses from the same palette slice its mesh does, so the shadow
                // tracks the animation instead of staying in bind pose.
                Params = new Vector4(skinned ? data.Highlight.Y : -1f, 0f, 0f, 0f),
            };
            var slot = _stagedDraws;
            MemoryMarshal.Write(_drawUniforms.Staging.AsSpan(slot * (int)_ctx.DrawStride), in uniforms);
            encoder.SetBindGroup(0, _drawUniforms.Group, dynamicOffset: (uint)(slot * _ctx.DrawStride));
            encoder.SetVertexBuffer(0, primitive.VertexBuffer, 0, primitive.VertexByteLength);
            encoder.SetIndexBuffer(primitive.IndexBuffer, IndexFormat.Uint32, 0, primitive.IndexByteLength);
            encoder.DrawIndexed(new DrawIndexedCommand(primitive.IndexCount, 1, 0, 0, 0));
            _stagedDraws++;
            DrawCalls++;
        }
    }

    /// <summary>The camera's opaque draws followed by the shadow-only ones: every draw this pass renders,
    /// except camera draws whose <see cref="FrameDraw.CastsShadow"/> leaves the shadow to another level of detail.</summary>
    private int CasterCount => _ctx.Opaque.Count + _ctx.Frame.ShadowsOnly.Count;

    private FrameDraw Caster(int index) =>
        index < _ctx.Opaque.Count ? _ctx.Opaque[index] : _ctx.Frame.ShadowsOnly[index - _ctx.Opaque.Count];

    private bool CasterVisible(PbrPrimitive primitive, in Matrix4x4 lightMvp)
    {
        // This pass always uses the common caster vertex shader, even for custom materials.
        // Animated and mutable streams lack conservative posed bounds and remain visible.
        var visible = !CasterCullingEnabled || primitive.Skinned || primitive.Dynamic
            || (primitive.LocalMin == default && primitive.LocalMax == default)
            || Visibility.IntersectsFrustum(primitive.LocalMin, primitive.LocalMax, lightMvp);
        if (!visible) CulledDrawCount++;
        return visible;
    }

    private static void ShadowDrawFields(ShaderMirror<ShadowDrawUniformsGpu> mirror, ref ShadowDrawUniformsGpu draw) => mirror
        .Field("lightMvp", ref draw.LightMvp)
        .Field("params", ref draw.Params)
        .End();

    private void RecordInstanced(ref PassRecording pass, int view)
    {
        if (_instancedProgram is null)
        {
            _instancedProgram = ShaderPrograms.Load("Shaders.shadowInstanced");
            var draw = default(ShadowDrawUniformsGpu);
            ShadowDrawFields(ShaderMirror.Storage(_instancedProgram, "instances", ref draw), ref draw);
        }
        _instances.EnsureCapacity(checked(_views.Count * CasterCount), _instancedProgram);
        _batches.Clear(CasterCount);
        var item = _views[view];
        var objects = CollectionsMarshal.AsSpan(_ctx.Frame.Objects);
        for (var i = 0; i < CasterCount; i++)
        {
            var draw = Caster(i);
            if (!draw.CastsShadow) continue;
            ref readonly var data = ref objects[draw.ObjectIndex];
            if (!CasterVisible(draw.Primitive, data.Model * item.Vp)) continue;
            // Casters render both sides whatever the material says: a single-sided wall still
            // blocks light arriving from behind it.
            var materialId = draw.Primitive.MaterialId;
            _batches.Add(i, DepthGeometry.From(draw.Primitive, _ctx.Frame.IsSkinned(draw), default,
                _ctx.Materials.IsCutout(materialId) ? materialId : -1), reorder: true);
        }

        ref var encoder = ref pass.Encoder;
        encoder.SetViewport(item.Tile.X + 1, item.Tile.Y + 1, item.Tile.Size - 2, item.Tile.Size - 2);
        encoder.SetBindGroup(1, _jointGroup.Group);
        var activePipeline = -1;
        foreach (var batch in _batches.Batches)
        {
            var geometry = batch.Geometry;
            var pipelineKey = (geometry.IsCutout ? 2 : 0) + (geometry.SkinnedStream ? 1 : 0);
            if (activePipeline != pipelineKey)
            {
                encoder.SetPipeline(geometry.IsCutout ? CutoutPipeline(instanced: true, geometry.SkinnedStream)
                    : InstancedPipeline(geometry.SkinnedStream));
                activePipeline = pipelineKey;
            }
            if (geometry.IsCutout) encoder.SetBindGroup(2, _ctx.Materials.GetBindGroup(geometry.Cutout));
            var first = _instances.Count;
            for (var index = batch.First; index >= 0; index = _batches.Next(index))
            {
                ref readonly var data = ref objects[Caster(index).ObjectIndex];
                _instances.Staging[_instances.Count++] = new ShadowDrawUniformsGpu
                {
                    LightMvp = data.Model * item.Vp,
                    Params = new Vector4(geometry.Skinned ? data.Highlight.Y : -1f, 0f, 0f, 0f),
                };
            }
            encoder.SetBindGroup(0, _instances.Group);
            encoder.SetVertexBuffer(0, geometry.VertexBuffer, 0, geometry.VertexByteLength);
            encoder.SetIndexBuffer(geometry.IndexBuffer, IndexFormat.Uint32, 0, geometry.IndexByteLength);
            encoder.DrawIndexed(new DrawIndexedCommand(geometry.IndexCount, (uint)batch.Count, 0, 0, (uint)first));
            DrawCalls++;
            SavedDrawCalls += batch.Count - 1;
        }
    }

    private PipelineHandle InstancedPipeline(bool skinned)
    {
        ref var pipeline = ref (skinned ? ref _instancedSkinnedPipeline : ref _instancedPipeline);
        if (pipeline.IsValid) return pipeline;
        var layout = skinned
            ? _instancedProgram!.VertexBuffersByEntryPoint["vertexMainSkinned"]
            : ShaderPrograms.PositionOnlyLayout(_ctx.Programs.MeshStride);
        pipeline = _ctx.Renderer.CreateDepthOnlyPipeline(_instancedProgram!, TextureFormat.Depth32Float,
            layout, vertexEntryPoint: skinned ? "vertexMainSkinned" : "vertexMain");
        return pipeline;
    }

    /// <summary>The alpha-tested caster pipeline. It reads the full vertex stream for texture
    /// coordinates and keeps a fragment stage that only discards.</summary>
    private PipelineHandle CutoutPipeline(bool instanced, bool skinned)
    {
        ref var pipeline = ref _cutoutPipelines[(instanced ? 2 : 0) + (skinned ? 1 : 0)];
        if (pipeline.IsValid) return pipeline;
        var program = instanced
            ? _cutoutInstancedProgram ??= ShaderPrograms.WithMaterialGroup(ShaderPrograms.Load("Shaders.shadowCutoutInstanced"), _ctx.Programs.Group(2))
            : _cutoutProgram ??= ShaderPrograms.WithMaterialGroup(
                ShaderPrograms.WithDynamicDrawRing(ShaderPrograms.Load("Shaders.shadowCutout")), _ctx.Programs.Group(2));
        var entry = skinned ? "vertexMainSkinned" : "vertexMain";
        pipeline = _ctx.Renderer.CreateDepthOnlyPipeline(program, TextureFormat.Depth32Float,
            program.VertexBuffersByEntryPoint[entry], vertexEntryPoint: entry, fragmentEntryPoint: "fragmentCutout");
        return pipeline;
    }

    private PipelineHandle SkinnedPipeline()
    {
        if (_skinnedPipeline.IsValid) return _skinnedPipeline;
        var layout = _program.VertexBuffersByEntryPoint.TryGetValue("vertexMainSkinned", out var vb)
            ? vb
            : throw new InvalidOperationException("shadow.slang reflects no vertexMainSkinned layout.");
        _skinnedPipeline = _ctx.Renderer.CreateDepthOnlyPipeline(
            _program, TextureFormat.Depth32Float, layout, vertexEntryPoint: "vertexMainSkinned");
        return _skinnedPipeline;
    }

    // Perspective texel sizes are metres per metre of receiver distance.
    private static Matrix4x4 ComputeLocalLightMatrix(
        PbrLight light, int face, uint resolution, out float texelWorld)
    {
        switch (light.Type)
        {
            case PbrLightType.Spot:
            {
                var aim = light.Direction.LengthSquared() > 1e-6f ? Vector3.Normalize(-light.Direction) : -Vector3.UnitY;
                var up = MathF.Abs(aim.Y) > 0.95f ? Vector3.UnitZ : Vector3.UnitY;
                var view = PbrMath.LookAt(light.Position, light.Position + aim, up);
                var fov = Math.Clamp(light.SpotOuterDegrees * (MathF.PI / 180f) * 1.05f, 0.1f, 3.0f);
                var proj = PbrMath.Perspective(fov, 1f, 0.05f, MathF.Max(light.Range, 1f));
                texelWorld = 2f * MathF.Tan(fov * 0.5f) / resolution; // per metre of distance
                return PbrMath.ViewProjection(view, proj);
            }
            case PbrLightType.Point:
            {
                var (dir, up) = CubeFace(face);
                var view = PbrMath.LookAt(light.Position, light.Position + dir, up);
                var proj = PbrMath.Perspective(MathF.PI / 2f, 1f, 0.05f, MathF.Max(light.Range, 1f));
                texelWorld = 2f / resolution; // tan(90°/2) = 1; per metre of distance
                return PbrMath.ViewProjection(view, proj);
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(light), "Expected a point or spot light.");
        }
    }

    // Standard cube-face direction/up (RH), indexed to match the shader's getPointShadowFace:
    // +X, -X, +Y, -Y, +Z, -Z.
    private static (Vector3 Dir, Vector3 Up) CubeFace(int face) => face switch
    {
        0 => (Vector3.UnitX, -Vector3.UnitY),
        1 => (-Vector3.UnitX, -Vector3.UnitY),
        2 => (Vector3.UnitY, Vector3.UnitZ),
        3 => (-Vector3.UnitY, -Vector3.UnitZ),
        4 => (Vector3.UnitZ, -Vector3.UnitY),
        _ => (-Vector3.UnitZ, -Vector3.UnitY),
    };

    // World-space AABB over every caster (their object-space bounds transformed by Model).
    private void ComputeWorldBounds(out Vector3 center, out Vector3 extent)
    {
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        var objects = CollectionsMarshal.AsSpan(_ctx.Frame.Objects);
        for (var i = 0; i < CasterCount; i++)
        {
            var draw = Caster(i);
            if (!draw.CastsShadow) continue;
            var primitive = draw.Primitive;
            ref readonly var data = ref objects[draw.ObjectIndex];
            for (var c = 0; c < 8; c++)
            {
                var corner = new Vector3(
                    (c & 1) == 0 ? primitive.LocalMin.X : primitive.LocalMax.X,
                    (c & 2) == 0 ? primitive.LocalMin.Y : primitive.LocalMax.Y,
                    (c & 4) == 0 ? primitive.LocalMin.Z : primitive.LocalMax.Z);
                var wp = Vector3.Transform(corner, data.Model);
                min = Vector3.Min(min, wp);
                max = Vector3.Max(max, wp);
            }
        }
        if (_gpu.Active)
        {
            min = Vector3.Min(min, _gpu.WorldMin);
            max = Vector3.Max(max, _gpu.WorldMax);
        }
        if (min.X > max.X) { min = max = Vector3.Zero; }
        center = (min + max) * 0.5f;
        extent = (max - min) * 0.5f;
    }

    public void Dispose()
    {
        var renderer = _ctx.Renderer;
        if (_instancedPipeline.IsValid) renderer.DestroyPipeline(_instancedPipeline);
        if (_gpuPipeline.IsValid) renderer.DestroyPipeline(_gpuPipeline);
        if (_gpuViews.IsValid) renderer.DestroyBuffer(_gpuViews);
        if (_gpuReset.IsValid) renderer.DestroyComputePipeline(_gpuReset);
        if (_gpuCull.IsValid) renderer.DestroyComputePipeline(_gpuCull);
        if (_gpuCullUniforms.IsValid) renderer.DestroyBuffer(_gpuCullUniforms);
        _gpuViewProjections.Dispose(renderer);
        _gpuArguments.Dispose(renderer);
        _gpuVisible.Dispose(renderer);
        if (_instancedSkinnedPipeline.IsValid) renderer.DestroyPipeline(_instancedSkinnedPipeline);
        foreach (var pipeline in _cutoutPipelines)
            if (pipeline.IsValid) renderer.DestroyPipeline(pipeline);
        _instances.Dispose();
        if (_skinnedPipeline.IsValid) renderer.DestroyPipeline(_skinnedPipeline);
        renderer.DestroyPipeline(_pipeline);
        _drawUniforms.Dispose();
        _jointGroup.Dispose();
        renderer.DestroySampler(Sampler);
    }
}

/// <summary>One admitted shadow view. Split depths are positive camera-space distances.
/// The tile includes a one-texel clear guard; Vp maps into its inset viewport.</summary>
public readonly record struct ShadowView(int LightIndex, int Face, ShadowAtlasTile Tile, Matrix4x4 Vp,
    float TexelWorld, float SplitNear, float SplitFar, Vector2 DepthRange, bool Perspective);
