using System.Numerics;
using System.Runtime.InteropServices;

namespace Paradise.Rendering.Pbr;

/// <param name="Mirrored">Whether the instance's model matrix mirrors (negative determinant), reversing its winding.</param>
/// <param name="CastsShadow">False for a camera draw whose instance casts its shadow from another level of detail.</param>
internal readonly record struct FrameDraw(
    PbrInstance Instance, PbrPrimitive Primitive, float ViewDepth, int ObjectIndex = -1, bool Mirrored = false,
    bool CastsShadow = true)
{
    public void Deconstruct(out PbrInstance instance, out PbrPrimitive primitive, out float viewDepth)
    {
        instance = Instance;
        primitive = Primitive;
        viewDepth = ViewDepth;
    }

    public static implicit operator FrameDraw((PbrInstance Instance, PbrPrimitive Primitive, float ViewDepth) draw) =>
        new(draw.Instance, draw.Primitive, draw.ViewDepth, Mirrored: draw.Instance.Model.GetDeterminant() < 0f);
}

/// <summary>Captures frame transforms and stages direct or optionally packed draw uniforms.</summary>
internal sealed class PbrFrameData
{
    private readonly Dictionary<BatchKey, int> _batches = new(new BatchComparer());
    private readonly LodSelection _lods = new();
    private readonly Dictionary<PbrMesh, bool> _gpuEligible = new(ReferenceEqualityComparer.Instance);
    private FrameDraw[] _sortScratch = [];
    private int[] _batchForDraw = [];
    private int[] _batchOffsets = [];

    public List<DrawUniformsGpu> Objects { get; } = [];
    public List<FrameDraw> Opaque { get; } = [];
    public List<FrameDraw> Blend { get; } = [];
    /// <summary>Shadow casters that no camera pass reads: the opaque draws of <see cref="PbrInstance.ShadowsOnly"/>
    /// instances, and those of a shadow level of detail the camera does not draw.</summary>
    public List<FrameDraw> ShadowsOnly { get; } = [];
    /// <summary>The instances the GPU-driven path draws instead of these lists, when <see cref="GpuDriven"/>.</summary>
    /// <remarks>Their levels of detail are selected on the GPU, so <see cref="LodSelection"/> never sees them.</remarks>
    public List<PbrInstance> GpuInstances { get; } = [];
    public bool GpuDriven { get; private set; }

    /// <summary>Whether the GPU-driven path culls this frame's instances against a depth pyramid.</summary>
    public bool GpuOcclusion { get; private set; }
    public DrawUniformsGpu[] Draws { get; private set; } = [];
    public int DrawCount => checked(Opaque.Count + Blend.Count);
    public bool Packed { get; private set; }
    public PbrInstancing Instancing { get; private set; } = new();
    public bool InstancingEnabled { get; private set; }
    public DrawStatistics DrawStatistics { get; } = new();

    public bool IsSkinned(in FrameDraw draw) =>
        draw.Primitive.Skinned && CollectionsMarshal.AsSpan(Objects)[draw.ObjectIndex].Highlight.Y >= 0;

    public void Extract(PbrScene scene, MaterialResourceCache materials, in Matrix4x4 view, in Matrix4x4 viewProjection,
        bool instancingEnabled, bool gpuDriven = false, bool gpuOcclusion = false)
    {
        Instancing = scene.Instancing;
        InstancingEnabled = instancingEnabled && Instancing.Enabled;
        GpuDriven = gpuDriven && InstancingEnabled;
        GpuOcclusion = GpuDriven && gpuOcclusion;
        Objects.Clear();
        Opaque.Clear();
        Blend.Clear();
        ShadowsOnly.Clear();
        GpuInstances.Clear();
        _gpuEligible.Clear();
        _lods.Begin(scene);
        var projectionScaleY = scene.Camera.Projection.M22;
        foreach (var instance in scene.Instances)
        {
            var mesh = instance.Mesh;
            if (mesh.Primitives.Length == 0) continue;
            if (GpuDriven && !instance.ShadowsOnly && GpuEligible(mesh, materials))
            {
                GpuInstances.Add(instance);
                continue;
            }
            var objectIndex = Objects.Count;
            Objects.Add(new DrawUniformsGpu
            {
                Mvp = instance.Model * viewProjection,
                Model = instance.Model,
                NormalMatrix = PbrMath.NormalMatrix(instance.Model),
                Highlight = new Vector4(instance.Highlight, instance.JointOffset,
                    instance.GiMode == PbrGiMode.Disabled ? 1f : 0f, instance.ReceivesDecals ? 0f : 1f),
            });
            var depth = Vector3.Transform(instance.Model.Translation, view).Z;
            var mirrored = instance.Model.GetDeterminant() < 0f;
            var levels = mesh.Lods.Length == 0 ? default
                : _lods.Select(instance, scene.Lod, viewProjection, projectionScaleY);
            if (!instance.ShadowsOnly)
            {
                foreach (var primitive in mesh.Level(levels.Camera))
                {
                    var draw = new FrameDraw(instance, primitive, depth, objectIndex, mirrored, levels.Shared);
                    if (materials.IsBlend(primitive.MaterialId)) Blend.Add(draw);
                    else Opaque.Add(draw);
                }
                if (levels.Shared) continue;
            }
            // A blended draw casts no shadow, so a shadow-only one draws nowhere.
            foreach (var primitive in mesh.Level(levels.Shadow))
                if (!materials.IsBlend(primitive.MaterialId))
                    ShadowsOnly.Add(new FrameDraw(instance, primitive, depth, objectIndex, mirrored));
        }
        // RH view space looks down -Z, so ascending depth is back-to-front.
        Blend.Sort(static (a, b) => a.ViewDepth.CompareTo(b.ViewDepth));
    }

    /// <summary>Whether every level of <paramref name="mesh"/> can be drawn by the GPU-driven path.</summary>
    private bool GpuEligible(PbrMesh mesh, MaterialResourceCache materials)
    {
        if (_gpuEligible.TryGetValue(mesh, out var eligible)) return eligible;
        eligible = mesh.Lods.Length <= GpuScene.MaxLevel;
        for (var level = 0; level <= mesh.Lods.Length && eligible; level++)
        {
            foreach (var primitive in mesh.Level(level))
            {
                var material = primitive.MaterialId;
                if (DrawVisibility.HasReliableBounds(primitive, materials) && !materials.IsBlend(material)
                    && !materials.IsCutout(material) && materials.SupportsInstancing(material)) continue;
                eligible = false;
                break;
            }
        }
        _gpuEligible.Add(mesh, eligible);
        return eligible;
    }

    private void ReorderOpaque(MaterialResourceCache materials)
    {
        if (Opaque.Count < 2) return;
        if (_sortScratch.Length < Opaque.Count)
        {
            var capacity = DrawBufferCapacity.Grow(_sortScratch.Length, Opaque.Count);
            _sortScratch = new FrameDraw[capacity];
            _batchForDraw = new int[capacity];
            _batchOffsets = new int[capacity];
        }
        var start = 0;
        while (start < Opaque.Count)
        {
            if (!materials.AllowsOpaqueReordering(Opaque[start].Primitive.MaterialId))
            {
                start++;
                continue;
            }
            var end = start + 1;
            while (end < Opaque.Count && materials.AllowsOpaqueReordering(Opaque[end].Primitive.MaterialId)) end++;
            GroupSegment(start, end);
            start = end;
        }
        _batches.Clear();
    }

    private void GroupSegment(int start, int end)
    {
        _batches.Clear();
        var previous = default(BatchKey);
        var batch = 0;
        var reorder = false;
        for (var i = start; i < end; i++)
        {
            var draw = Opaque[i];
            // Mirrored draws wind their front faces the other way, so they never instance with unmirrored ones.
            var key = new BatchKey(draw.Primitive, IsSkinned(draw), draw.Mirrored);
            if (!ReferenceEquals(key.Primitive, previous.Primitive) || key.Skinned != previous.Skinned || key.Mirrored != previous.Mirrored)
            {
                if (!_batches.TryGetValue(key, out batch))
                {
                    batch = _batches.Count;
                    _batches.Add(key, batch);
                    _batchOffsets[batch] = 0;
                }
                previous = key;
            }
            if (i > start && batch < _batchForDraw[i - 1]) reorder = true;
            _batchForDraw[i] = batch;
            _batchOffsets[batch]++;
        }
        if (!reorder) return;

        // Counting sort preserves first-appearance batch order and submission order within a batch.
        var offset = start;
        for (var b = 0; b < _batches.Count; b++)
        {
            var count = _batchOffsets[b];
            _batchOffsets[b] = offset;
            offset += count;
        }
        for (var i = start; i < end; i++) _sortScratch[_batchOffsets[_batchForDraw[i]]++] = Opaque[i];
        _sortScratch.AsSpan(start, end - start).CopyTo(CollectionsMarshal.AsSpan(Opaque)[start..end]);
        // Release scene references from the populated segment of the retained scratch array.
        Array.Clear(_sortScratch, start, end - start);
    }

    private readonly record struct BatchKey(PbrPrimitive? Primitive, bool Skinned, bool Mirrored);

    private sealed class BatchComparer : IEqualityComparer<BatchKey>
    {
        public bool Equals(BatchKey x, BatchKey y) =>
            x.Skinned == y.Skinned && x.Mirrored == y.Mirrored && x.Primitive == y.Primitive;

        // Shared buffer/material handles distinguish common batches without hashing bounds on every draw.
        // Equality still checks the entire primitive descriptor, including any colliding submeshes.
        public int GetHashCode(BatchKey key) =>
            HashCode.Combine(key.Primitive!.VertexBuffer, key.Primitive.IndexBuffer, key.Primitive.MaterialId, key.Skinned, key.Mirrored);
    }

    public DrawUniformsGpu GetUniforms(in FrameDraw draw)
    {
        var uniforms = CollectionsMarshal.AsSpan(Objects)[draw.ObjectIndex];
        if (!draw.Primitive.Skinned) uniforms.Highlight.Y = 0;
        return uniforms;
    }

    public void PrepareDirect(byte[] uniformStaging, int uniformStride)
    {
        Packed = false;
        StageDirectBucket(Opaque, 0, uniformStaging, uniformStride);
        StageDirectBucket(Blend, Opaque.Count, uniformStaging, uniformStride);
    }

    private void StageDirectBucket(List<FrameDraw> bucket, int firstSlot, byte[] uniformStaging, int uniformStride)
    {
        for (var i = 0; i < bucket.Count; i++)
        {
            var uniforms = GetUniforms(bucket[i]);
            var slot = firstSlot + i;
            // Uniform binding alignment is separate from the natural storage-buffer stride.
            MemoryMarshal.Write(uniformStaging.AsSpan(slot * uniformStride), in uniforms);
        }
    }

    public void PreparePackedAndRegrouped(MaterialResourceCache materials, int capacity, byte[] uniformStaging, int uniformStride)
    {
        ReorderOpaque(materials);
        Packed = true;
        if (Draws.Length < capacity) Draws = new DrawUniformsGpu[capacity];
        StagePackedBucket(Opaque, 0, uniformStaging, uniformStride);
        StagePackedBucket(Blend, Opaque.Count, uniformStaging, uniformStride);
    }

    private void StagePackedBucket(List<FrameDraw> bucket, int firstSlot, byte[] uniformStaging, int uniformStride)
    {
        for (var i = 0; i < bucket.Count; i++)
        {
            var uniforms = GetUniforms(bucket[i]);
            var slot = firstSlot + i;
            Draws[slot] = uniforms;
            MemoryMarshal.Write(uniformStaging.AsSpan(slot * uniformStride), in uniforms);
        }
    }

    public ReadOnlySpan<DrawUniformsGpu> InstanceData(int capacity, byte[] uniformStaging, int uniformStride)
    {
        if (!Packed)
        {
            // The direct path pays for instance storage only when a main-pass batch uses it.
            if (Draws.Length < capacity) Draws = new DrawUniformsGpu[capacity];
            for (var i = 0; i < DrawCount; i++)
                Draws[i] = MemoryMarshal.Read<DrawUniformsGpu>(uniformStaging.AsSpan(i * uniformStride));
        }
        return Draws.AsSpan(0, DrawCount);
    }
}
