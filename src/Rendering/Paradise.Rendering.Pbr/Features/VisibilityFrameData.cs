using System.Numerics;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>Camera visibility indexed by the final opaque and blended draw slots.</summary>
public readonly record struct VisibilityFrameData(ReadOnlyMemory<bool> Opaque, ReadOnlyMemory<bool> Blend)
{
    public static FrameDataKey<VisibilityFrameData> Key { get; } = new("Pbr.Visibility");
    public bool OpaqueVisible(int index) => Opaque.IsEmpty || Opaque.Span[index];
    public bool BlendVisible(int index) => Blend.IsEmpty || Blend.Span[index];

    /// <summary>Whether the frustum was not tested: the lists hold what the camera culled by size alone.</summary>
    internal bool FrustumSkipped { get; init; }

    /// <summary>The rule the camera culled by size with.</summary>
    internal SizeCulling Size { get; init; }
}

/// <summary>GPU-written indirect arguments for the frame's opaque draw slots.</summary>
public readonly record struct OcclusionFrameData(GraphBuffer Arguments, BufferHandle IndirectBuffer, uint Stride)
{
    public static FrameDataKey<OcclusionFrameData> Key { get; } = new("Pbr.Occlusion");
    public bool Active => IndirectBuffer.IsValid;
}

/// <summary>Lighting parameters uploaded after the depth pass and dependent effects are recorded.</summary>
public readonly record struct PrepassFrameData(BufferHandle SsaoUniformBuffer)
{
    public static FrameDataKey<PrepassFrameData> Key { get; } = new("Pbr.Prepass");
}

internal static class DrawVisibility
{
    /// <summary>The object-space box of every vertex the draw's stock vertex shaders place this frame; false where none
    /// is known.</summary>
    /// <remarks>A skinned draw's is the box extraction posed under the frame's palette (<see cref="PbrFrameData.TryPosedBounds"/>).</remarks>
    public static bool TryStockBounds(PbrFrameData frame, in FrameDraw draw, out Vector3 min, out Vector3 max)
    {
        var primitive = draw.Primitive;
        if (primitive.Dynamic)
        {
            min = max = new Vector3(float.NaN);
            return false;
        }
        if (primitive.Skinned) return frame.TryPosedBounds(in draw, out min, out max);
        min = primitive.LocalMin;
        max = primitive.LocalMax;
        return !(min == default && max == default);
    }

    /// <summary>The object-space box of every vertex a shadow caster places this frame: the stock one, which casts the
    /// shadow of every material but a surface shader's that moves its vertices, which has none.</summary>
    public static bool TryCasterBounds(PbrFrameData frame, MaterialResourceCache materials, in FrameDraw draw,
        out Vector3 min, out Vector3 max)
    {
        if (!materials.Displaces(draw.Primitive.MaterialId)) return TryStockBounds(frame, in draw, out min, out max);
        min = max = new Vector3(float.NaN);
        return false;
    }

    /// <summary>The object-space box of every vertex the draw's material places this frame, for the camera's culling;
    /// false where none is known, as for a program that may move vertices beyond its mesh's bounds.</summary>
    public static bool TryCameraBounds(PbrFrameData frame, MaterialResourceCache materials, in FrameDraw draw,
        out Vector3 min, out Vector3 max)
    {
        if (materials.PreservesMeshBounds(draw.Primitive.MaterialId)) return TryStockBounds(frame, in draw, out min, out max);
        min = max = new Vector3(float.NaN);
        return false;
    }

    /// <summary>Why the primitive's uploaded bounds may not hold what it draws, the first that applies; <see cref="PbrPathReason.None"/> where they hold it.</summary>
    /// <remarks>The GPU-driven path's test, which takes no skinned primitive: the CPU path culls those by their posed boxes.</remarks>
    public static PbrPathReason UnreliableBounds(in PbrPrimitive primitive, MaterialResourceCache materials) =>
        primitive.Skinned ? PbrPathReason.Skinned
        : primitive.Dynamic ? PbrPathReason.DynamicGeometry
        : primitive.LocalMin == default && primitive.LocalMax == default ? PbrPathReason.MissingBounds
        : !materials.PreservesMeshBounds(primitive.MaterialId) ? PbrPathReason.Deforming
        : PbrPathReason.None;
}

internal sealed class DrawStatistics
{
    public int DrawCalls { get; private set; }
    public int BatchedInstances { get; private set; }
    public int SavedDrawCalls { get; private set; }

    public void Reset() => DrawCalls = BatchedInstances = SavedDrawCalls = 0;

    /// <summary>Counts a draw whose instance count only the GPU knows.</summary>
    public void CountIndirectDraw() => DrawCalls++;

    public void CountDraw(int instances)
    {
        DrawCalls++;
        if (instances < 2) return;
        BatchedInstances += instances;
        SavedDrawCalls += instances - 1;
    }
}
