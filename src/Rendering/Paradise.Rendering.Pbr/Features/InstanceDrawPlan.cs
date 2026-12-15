using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>A main-pass instance run and its prepared pipeline.</summary>
/// <param name="Count">The draws the run spans from its first, which the bucket's walk steps over.</param>
/// <param name="Pipeline">The run's instanced pipeline.</param>
/// <param name="Instances">The span's draws the camera sees, which the run draws: one primitive, skinning and
/// winding. Draws the camera culled do not end a run (#541), so a run's instances need not be consecutive
/// draws; their slots are listed in the plan's <see cref="InstanceDrawPlan.Group"/>'s visible instances from
/// the run's first slot on.</param>
public readonly record struct InstanceBatch(int Count, PipelineHandle Pipeline, int Instances);

/// <summary>Opaque instance batches that occlusion culling compacts on the GPU.</summary>
/// <remarks>The draw slots of a batch's survivors, starting at draw slot <c>first</c>, are listed in
/// <see cref="Group"/>'s visible instances from that slot on, and the batch draws through the
/// indexed-indirect record at <see cref="Command"/>, whose first instance is that slot.</remarks>
public readonly record struct CulledInstanceBatches(
    GraphBuffer Arguments,
    BufferHandle IndirectBuffer,
    GraphBuffer VisibleInstances,
    BindGroupHandle Group)
{
    public bool Active => IndirectBuffer.IsValid;

    /// <summary>The indirect draw of the batch that starts at opaque draw <paramref name="first"/>.</summary>
    public DrawIndexedIndirectCommand Command(int first) =>
        new(IndirectBuffer, (ulong)first * OcclusionCullingFeature.IndirectStride);
}

/// <summary>Prepared main-pass instance batches in the current frame's draw order.</summary>
/// <remarks>Only multi-instance run starts contain entries; other draws use the ordinary draw
/// path. The backing storage belongs to this frame and must not be retained across renders.
/// While <see cref="Culled"/> is active every opaque batch draws through it.</remarks>
public readonly record struct InstanceDrawPlan(
    ReadOnlyMemory<InstanceBatch> Opaque,
    ReadOnlyMemory<InstanceBatch> Blend,
    BindGroupHandle Group,
    CulledInstanceBatches Culled = default)
{
    public static FrameDataKey<InstanceDrawPlan> Key { get; } = new("Pbr.InstanceDrawPlan");

    public InstanceBatch Batch(bool opaque, int index)
    {
        var batches = opaque ? Opaque.Span : Blend.Span;
        var batch = batches.IsEmpty ? default : batches[index];
        return batch.Count > 1 ? batch : new InstanceBatch(1, default, 1);
    }

    /// <summary>The group 0 a multi-instance batch of the bucket binds.</summary>
    public BindGroupHandle GroupFor(bool opaque) => opaque && Culled.Active ? Culled.Group : Group;
}
