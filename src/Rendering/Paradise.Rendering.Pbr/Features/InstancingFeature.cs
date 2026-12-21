using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Paradise.Features;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>Batches consecutive compatible draws using a storage buffer of per-instance transforms.</summary>
/// <remarks>Opaque regrouping and custom shader instancing require explicit opt-in.
/// Main-pass batches use frame draw slots; instanced prepasses build their own compact order.
/// Instanced shaders read <c>instanceDraws[visibleInstances[SV_InstanceID]]</c>: a run's own slots in
/// order here. A draw the camera culled does not end a run (#541): the run draws the visible draws around it,
/// and their slots are listed, in order, from the run's first slot on. With occlusion culling active and <see cref="IRenderer.SupportsIndirectFirstInstance"/>,
/// opaque batches stay batched: a compute pass lists each batch's surviving slots in a culled visible
/// list and counts them into the batch's indirect draw.</remarks>
public sealed class InstancingFeature : IRenderFeature, IEngineProgramUser
{
    private const uint NotBatched = uint.MaxValue;
    private const int IndirectWords = (int)(OcclusionCullingFeature.IndirectStride / sizeof(uint));

    [StructLayout(LayoutKind.Sequential, Size = 16)]
    private struct CompactUniformsGpu
    {
        public uint DrawCount;
    }

    private readonly PbrContext _ctx;
    private int _capacity;
    private BufferHandle _buffer;
    private BufferHandle _slots;
    private BindGroupHandle _group;
    private ShaderProgramDesc? _program;
    private bool _uploadPrepared;
    private InstanceBatch[] _opaqueBatches = [];
    private InstanceBatch[] _blendBatches = [];
    /// <summary>What <see cref="_slots"/> holds: each slot itself, but where a run with culled draws in its span
    /// lists its visible draws' slots.</summary>
    private uint[] _slotData = [];
    /// <summary>The slots, from low to high, that list a run's draws rather than themselves.</summary>
    private (int Low, int High) _listed;
    /// <summary>The slots this frame changes in <see cref="_slots"/>: those it lists and those the last frame listed.</summary>
    private (int Low, int High) _changed;

    private ComputePipelineHandle _compactPipeline;
    private BindGroupLayoutDesc? _compactGroup;
    private BufferHandle _compactUniforms;
    private int _culledCapacity;
    private BufferHandle _batchStarts;
    private BufferHandle _batchArguments;
    private BufferHandle _culledVisible;
    private BindGroupHandle _culledGroup;
    private uint[] _batchStartData = [];
    private uint[] _batchArgumentData = [];
    private int _compactDraws;

    internal InstancingFeature(PbrContext ctx) => _ctx = ctx;

    public FeatureDefinition Definition => PbrFeatures.Instancing;
    public FrameRequirements Requires => FrameRequirements.None;

    /// <summary>Number of geometry draw calls submitted by the scene pass this frame.</summary>
    public int DrawCalls => _ctx.Frame.DrawStatistics.DrawCalls;

    /// <summary>Number of primitive instances submitted through multi-instance draw calls this frame.</summary>
    /// <remarks>A GPU-culled batch counts every instance submitted to culling, drawn or not.</remarks>
    public int BatchedInstances => _ctx.Frame.DrawStatistics.BatchedInstances;

    /// <summary>Number of scene draw calls saved by instancing this frame.</summary>
    public int SavedDrawCalls => _ctx.Frame.DrawStatistics.SavedDrawCalls;

    internal BufferHandle InstanceBuffer => _buffer;
    internal BufferHandle CulledVisibleBuffer => _culledVisible;
    internal BufferHandle CulledBatchArguments => _batchArguments;

    public void Resize(uint width, uint height) { }

    public void Setup(in FrameContext frame)
    {
        _uploadPrepared = false;
        if (!_ctx.Frame.InstancingEnabled) return;
        frame.Blackboard.TryGet(VisibilityFrameData.Key, out var visibility);
        frame.Blackboard.TryGet(OcclusionFrameData.Key, out var occlusion);
        // A culled batch's indirect draw starts at the batch's slot; without the feature it would
        // draw nothing, so occlusion falls back to one indirect draw per original draw.
        var culled = occlusion.Active && _ctx.Renderer.SupportsIndirectFirstInstance;
        var resourcesPrepared = false;
        UnlistSlots();
        // GPU-culled opaque batches list their survivors themselves, in the culled group.
        var opaque = PrepareBucket(_ctx.Opaque, ref _opaqueBatches, visibility,
            occlusion.Active && !culled, BlendMode.Opaque, 0, listSlots: !culled, ref resourcesPrepared);
        var blend = PrepareBucket(_ctx.Blend, ref _blendBatches, visibility,
            false, BlendMode.AlphaBlend, _ctx.Opaque.Count, listSlots: true, ref resourcesPrepared);
        UploadListedSlots();
        _uploadPrepared = resourcesPrepared;
        var culledBatches = culled && !opaque.IsEmpty ? DeclareCulledBatches(frame, occlusion, opaque.Span) : default;
        frame.Blackboard.Publish(InstanceDrawPlan.Key,
            new InstanceDrawPlan(opaque, blend, resourcesPrepared ? _group : default, culledBatches));
    }

    /// <param name="slotBase">The draw slot of the bucket's first draw.</param>
    /// <param name="listSlots">Whether a run with culled draws in its span lists its visible draws' slots in <see cref="_slots"/>.</param>
    private ReadOnlyMemory<InstanceBatch> PrepareBucket(List<FrameDraw> bucket, ref InstanceBatch[] batches,
        in VisibilityFrameData visibility, bool indirect, BlendMode blend, int slotBase, bool listSlots, ref bool resourcesPrepared)
    {
        var hasBatches = false;
        var opaque = blend == BlendMode.Opaque;
        for (var first = 0; first < bucket.Count;)
        {
            var visible = opaque ? visibility.OpaqueVisible(first) : visibility.BlendVisible(first);
            var (count, instances) = !visible || indirect ? (1, 1) : Run(bucket, first, visibility, opaque);
            if (count > 1)
            {
                var primitive = bucket[first].Primitive;
                var programId = _ctx.Materials.GetProgramId(primitive.MaterialId);
                if (primitive.Skinned && !_ctx.Programs.SupportsSkinning(programId))
                    throw new InvalidOperationException(
                        $"Material program {programId} is rigid-only, but it is assigned to a skinned primitive. " +
                        "Whole material programs do not support the skinned vertex path; a surface shader does.");
                if (!resourcesPrepared)
                {
                    EnsureResources();
                    resourcesPrepared = true;
                }
                if (!hasBatches)
                {
                    if (batches.Length < bucket.Count)
                        batches = new InstanceBatch[DrawBufferCapacity.Grow(batches.Length, bucket.Count)];
                    else
                        Array.Clear(batches, 0, bucket.Count);
                    hasBatches = true;
                }
                // A run shares one primitive and one winding, so one material and one facing.
                batches[first] = new InstanceBatch(count, _ctx.Programs.GetInstancedPipeline(
                    programId, primitive.Skinned, blend, _ctx.Materials.FacingOf(bucket[first]), _ctx.Materials.IsCutout(primitive.MaterialId)),
                    instances);
                if (instances < count && listSlots) ListSlots(first, count, slotBase, visibility, opaque);
            }
            first += count;
        }
        return hasBatches ? batches.AsMemory(0, bucket.Count) : ReadOnlyMemory<InstanceBatch>.Empty;
    }

    /// <summary>The draws a run from <paramref name="first"/> spans, and the visible ones among them it draws.</summary>
    /// <remarks>A culled draw draws nothing, so it ends no run: the run goes on to the next visible draw that
    /// shares its primitive, skinning and winding, and ends at the first that does not. A run of one draws as
    /// an ordinary draw.</remarks>
    private (int Count, int Instances) Run(List<FrameDraw> bucket,
        int first, in VisibilityFrameData visibility, bool opaque)
    {
        var draw = bucket[first];
        var primitive = draw.Primitive;
        if (!_ctx.Materials.SupportsInstancing(primitive.MaterialId)) return (1, 1);
        var skinned = _ctx.Frame.IsSkinned(draw);
        var end = first + 1;
        var instances = 1;
        for (var index = first + 1; index < bucket.Count; index++)
        {
            if (!(opaque ? visibility.OpaqueVisible(index) : visibility.BlendVisible(index))) continue;
            var next = bucket[index];
            if (next.Primitive != primitive || _ctx.Frame.IsSkinned(next) != skinned || next.Mirrored != draw.Mirrored) break;
            instances++;
            end = index + 1;
        }
        return instances > 1 ? (end - first, instances) : (1, 1);
    }

    /// <summary>Lists the slots of the visible draws of the run from <paramref name="first"/>, in order, from its
    /// own slot on.</summary>
    private void ListSlots(int first, int count, int slotBase, in VisibilityFrameData visibility, bool opaque)
    {
        var at = slotBase + first;
        var low = at;
        for (var index = first; index < first + count; index++)
            if (opaque ? visibility.OpaqueVisible(index) : visibility.BlendVisible(index))
                _slotData[at++] = (uint)(slotBase + index);
        _listed = Join(_listed, (low, at));
        _changed = Join(_changed, (low, at));
    }

    /// <summary>Gives the slots the last frame listed back to themselves, to be uploaded with this frame's lists.</summary>
    private void UnlistSlots()
    {
        var (low, high) = _listed;
        for (var slot = low; slot < high; slot++) _slotData[slot] = (uint)slot;
        _changed = _listed;
        _listed = default;
    }

    private void UploadListedSlots()
    {
        var (low, high) = _changed;
        _changed = default;
        if (high <= low || !_slots.IsValid) return;
        _ctx.Renderer.UpdateBuffer<uint>(_slots, (ulong)low * sizeof(uint), _slotData.AsSpan(low, high - low));
    }

    private static (int Low, int High) Join((int Low, int High) range, (int Low, int High) more) =>
        range.High <= range.Low ? more : (Math.Min(range.Low, more.Low), Math.Max(range.High, more.High));

    private void EnsureResources()
    {
        if (_buffer.IsValid && _capacity >= _ctx.DrawCapacity) return;
        if (_program is null)
        {
            _program = _ctx.Programs.Instanced;
            UniformLayoutValidator.Validate(_program);
            UniformLayoutValidator.ValidateInstanceDraws(_program, "instanceDraws");
        }
        var capacity = _ctx.DrawCapacity;
        var buffer = _ctx.Renderer.CreateBuffer(new BufferDesc("PbrInstances", InstanceBytes(capacity),
            BufferUsage.Storage | BufferUsage.CopyDst | BufferUsage.CopySrc));
        var slots = default(BufferHandle);
        BindGroupHandle group;
        var identity = new uint[capacity];
        try
        {
            for (var i = 0; i < identity.Length; i++) identity[i] = (uint)i;
            slots = _ctx.Renderer.CreateBufferWithData<uint>(new BufferDesc("PbrInstanceSlots", 0, BufferUsage.Storage | BufferUsage.CopyDst), identity);
            group = CreateInstanceGroup("PbrInstances", buffer, capacity, slots);
        }
        catch
        {
            if (slots.IsValid) _ctx.Renderer.DestroyBuffer(slots);
            _ctx.Renderer.DestroyBuffer(buffer);
            throw;
        }
        DestroyInstanceResources();
        _capacity = capacity;
        _buffer = buffer;
        _slots = slots;
        _group = group;
        // The new buffer holds every slot itself; this frame lists its runs from here on.
        _slotData = identity;
        _listed = default;
    }

    private static ulong InstanceBytes(int count) => (ulong)count * (ulong)Unsafe.SizeOf<DrawUniformsGpu>();

    private BindGroupHandle CreateInstanceGroup(string name, BufferHandle instances, int capacity, BufferHandle visible) =>
        _ctx.Renderer.CreateBindGroup(new BindGroupDesc(name, ShaderPrograms.FindGroup(_program!, 0),
        new[]
        {
            BindGroupEntryDesc.ForBuffer(0, _ctx.DrawUniformRing, 0, (ulong)Unsafe.SizeOf<DrawUniformsGpu>()),
            BindGroupEntryDesc.ForBuffer(1, instances, 0, InstanceBytes(capacity)),
            BindGroupEntryDesc.ForBuffer(2, visible, 0, (ulong)capacity * sizeof(uint)),
        }));

    /// <summary>Fills each opaque batch's indirect record and slot map and declares the compaction pass.</summary>
    /// <remarks>The records are written whole every frame, which also resets their instance counts
    /// before the pass counts survivors into them.</remarks>
    private CulledInstanceBatches DeclareCulledBatches(in FrameContext frame, in OcclusionFrameData occlusion,
        ReadOnlySpan<InstanceBatch> batches)
    {
        EnsureCulledResources();
        var draws = batches.Length;
        var starts = _batchStartData.AsSpan(0, draws);
        var arguments = _batchArgumentData.AsSpan(0, draws * IndirectWords);
        starts.Fill(NotBatched);
        for (var first = 0; first < draws;)
        {
            var count = batches[first].Count;
            if (count < 2)
            {
                first++;
                continue;
            }
            starts.Slice(first, count).Fill((uint)first);
            var record = arguments.Slice(first * IndirectWords, IndirectWords);
            record.Clear();
            record[0] = _ctx.Opaque[first].Primitive.IndexCount;
            record[4] = (uint)first;
            first += count;
        }
        _compactDraws = draws;
        var uniforms = new CompactUniformsGpu { DrawCount = (uint)draws };
        _ctx.Renderer.UpdateBuffer<CompactUniformsGpu>(_compactUniforms, 0, MemoryMarshal.CreateReadOnlySpan(ref uniforms, 1));
        _ctx.Renderer.UpdateBuffer<uint>(_batchStarts, 0, starts);
        _ctx.Renderer.UpdateBuffer<uint>(_batchArguments, 0, arguments);

        var argumentBytes = (ulong)draws * OcclusionCullingFeature.IndirectStride;
        var batchArguments = frame.Graph.ImportBuffer(_batchArguments, GraphResourceScope.GraphOnly);
        var culledVisible = frame.Graph.ImportBuffer(_culledVisible, GraphResourceScope.GraphOnly);
        frame.Graph.AddComputePass("Instancing.CompactCulled", RenderPassEvent.BeforeOpaque, -5)
            .BindGroup(0, "PbrInstanceCompact", _compactGroup!,
            [
                GraphBinding.Buffer(0, _compactUniforms, 0, (ulong)Unsafe.SizeOf<CompactUniformsGpu>()),
                GraphBinding.Buffer(1, _batchStarts, 0, (ulong)draws * sizeof(uint)),
                GraphBinding.TrackedBuffer(2, occlusion.Arguments, 0, argumentBytes),
                GraphBinding.TrackedBuffer(3, batchArguments, 0, argumentBytes, write: true),
                GraphBinding.TrackedBuffer(4, culledVisible, 0, (ulong)draws * sizeof(uint), write: true),
            ])
            .Record(this, RecordCompact);
        return new CulledInstanceBatches(batchArguments, _batchArguments, culledVisible, _culledGroup);
    }

    private static void RecordCompact(InstancingFeature self, ref PassRecording pass, int _)
    {
        pass.Encoder.SetComputePipeline(self._compactPipeline);
        pass.SetBindGroup(0);
        pass.Encoder.Dispatch(new DispatchCommand((uint)(self._compactDraws + 63) / 64, 1, 1));
    }

    private void EnsureCulledResources()
    {
        if (!_compactPipeline.IsValid)
        {
            var program = _ctx.Shaders.Load(CompactProgram);
            var uniforms = default(CompactUniformsGpu);
            ShaderMirror.Uniform(program, "compact", ref uniforms)
                .Field("counts", ref uniforms.DrawCount, trailingPadding: 12)
                .End();
            _compactGroup = ShaderPrograms.FindGroup(program, 0);
            _compactPipeline = _ctx.Renderer.CreateComputePipeline(program);
        }
        if (!_compactUniforms.IsValid)
            _compactUniforms = _ctx.Renderer.CreateBuffer(new BufferDesc("PbrInstanceCompactUniforms",
                (ulong)Unsafe.SizeOf<CompactUniformsGpu>(), BufferUsage.Uniform | BufferUsage.CopyDst));
        // The culled group binds the draw ring and matches the instance buffer's capacity, so both
        // are rebuilt whenever EnsureResources rebuilt that buffer.
        if (_culledGroup.IsValid && _culledCapacity == _capacity) return;
        DestroyCulledResources();
        var capacity = _capacity;
        _batchStarts = _ctx.Renderer.CreateBuffer(new BufferDesc("PbrInstanceBatchStarts",
            (ulong)capacity * sizeof(uint), BufferUsage.Storage | BufferUsage.CopyDst));
        _batchArguments = _ctx.Renderer.CreateBuffer(new BufferDesc("PbrInstanceBatchArguments",
            (ulong)capacity * OcclusionCullingFeature.IndirectStride,
            BufferUsage.Storage | BufferUsage.Indirect | BufferUsage.CopyDst | BufferUsage.CopySrc));
        _culledVisible = _ctx.Renderer.CreateBuffer(new BufferDesc("PbrCulledVisibleInstances",
            (ulong)capacity * sizeof(uint), BufferUsage.Storage | BufferUsage.CopySrc));
        _culledGroup = CreateInstanceGroup("PbrCulledInstances", _buffer, capacity, _culledVisible);
        if (_batchStartData.Length < capacity)
        {
            _batchStartData = new uint[capacity];
            _batchArgumentData = new uint[capacity * IndirectWords];
        }
        _culledCapacity = capacity;
    }

    private const string CompactProgram = "Shaders.instanceCompact";

    /// <summary>Destroys the compaction pipeline, which the next frame that culls instances builds from the replacement.</summary>
    void IEngineProgramUser.ProgramReplaced(string name, ShaderProgramDesc program)
    {
        if (name != CompactProgram || !_compactPipeline.IsValid) return;
        _ctx.Renderer.DestroyComputePipeline(_compactPipeline);
        _compactPipeline = default;
    }

    private void DestroyCulledResources()
    {
        if (_culledGroup.IsValid) _ctx.Renderer.DestroyBindGroup(_culledGroup);
        if (_culledVisible.IsValid) _ctx.Renderer.DestroyBuffer(_culledVisible);
        if (_batchArguments.IsValid) _ctx.Renderer.DestroyBuffer(_batchArguments);
        if (_batchStarts.IsValid) _ctx.Renderer.DestroyBuffer(_batchStarts);
        _culledGroup = default;
        _culledVisible = default;
        _batchArguments = default;
        _batchStarts = default;
        _culledCapacity = 0;
    }

    public void BeforeSubmit()
    {
        if (!_uploadPrepared) return;
        var data = _ctx.Frame.InstanceData(_ctx.DrawCapacity, _ctx.DrawStaging, (int)_ctx.DrawStride);
        _ctx.Renderer.UpdateBuffer<DrawUniformsGpu>(_buffer, 0, data);
    }

    public void Dispose()
    {
        DestroyCulledResources();
        if (_compactPipeline.IsValid) _ctx.Renderer.DestroyComputePipeline(_compactPipeline);
        if (_compactUniforms.IsValid) _ctx.Renderer.DestroyBuffer(_compactUniforms);
        _compactPipeline = default;
        _compactUniforms = default;
        DestroyInstanceResources();
        _uploadPrepared = false;
    }

    private void DestroyInstanceResources()
    {
        if (_group.IsValid) _ctx.Renderer.DestroyBindGroup(_group);
        if (_slots.IsValid) _ctx.Renderer.DestroyBuffer(_slots);
        if (_buffer.IsValid) _ctx.Renderer.DestroyBuffer(_buffer);
        _group = default;
        _slots = default;
        _buffer = default;
        _slotData = [];
        _listed = default;
        _changed = default;
    }
}
