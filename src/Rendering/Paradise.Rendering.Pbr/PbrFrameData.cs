using System.Numerics;
using System.Runtime.InteropServices;

namespace Paradise.Rendering.Pbr;

/// <param name="Mirrored">Whether the instance's model matrix mirrors (negative determinant), reversing its winding.</param>
/// <param name="CastsShadow">False for a camera draw whose instance casts its shadow from another level of detail.</param>
/// <param name="Pose">Where <see cref="PbrFrameData.TryPosedBounds"/> keeps a skinned draw's box this frame; -1 for none.</param>
internal readonly record struct FrameDraw(
    PbrInstance Instance, PbrPrimitive Primitive, float ViewDepth, int ObjectIndex = -1, bool Mirrored = false,
    bool CastsShadow = true, int Pose = -1)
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
    private long[] _pipelineKeys = new long[16];
    private readonly LodSelection _lods = new();
    private readonly Dictionary<PbrMesh, MeshSize> _meshSizes = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<PbrMesh, MeshPath> _meshPaths = new(ReferenceEqualityComparer.Instance);
    private readonly ContentTally[] _content = new ContentTally[PbrPathReport.ReasonCount];
    private FrameDraw[] _sortScratch = [];
    private int[] _batchForDraw = [];
    private int[] _batchOffsets = [];
    private Vector3[] _poseMin = [];
    private Vector3[] _poseMax = [];
    private int _poseCount;

    public List<DrawUniformsGpu> Objects { get; } = [];

    /// <summary>How large each of <see cref="Objects"/> is, while the scene culls by size.</summary>
    public ObjectSizes Sizes { get; } = new();
    public List<FrameDraw> Opaque { get; } = [];
    public List<FrameDraw> Blend { get; } = [];
    /// <summary>Shadow casters that no camera pass reads: the opaque draws of <see cref="PbrInstance.ShadowsOnly"/>
    /// instances, and those of a shadow level of detail the camera does not draw.</summary>
    public List<FrameDraw> ShadowsOnly { get; } = [];
    /// <summary>The instances the GPU-driven path draws instead of these lists, when <see cref="GpuDriven"/>.</summary>
    /// <remarks>Their levels of detail are selected on the GPU, so <see cref="LodSelection"/> never sees them.</remarks>
    public List<PbrInstance> GpuInstances { get; } = [];
    public bool GpuDriven { get; private set; }

    /// <summary>Why the frame leaves every instance off the GPU-driven path, or <see cref="PbrPathReason.None"/> where it runs the path.</summary>
    public PbrPathReason PathOff { get; private set; }

    /// <summary>The runs the GPU-driven path's draw loop formed this frame.</summary>
    public GpuRunStatistics GpuRuns { get; } = new();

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

    /// <param name="jointPalettes">The whole joint palette, as the frame uploads it, which poses the skinned draws' boxes.</param>
    /// <param name="viewHeight">The finished frame's height in pixels, not the render size's, which projected errors are measured on.</param>
    /// <param name="gpuPath"><see cref="PbrPathReason.None"/> where the scene asks for the GPU-driven path and the
    /// backend can draw it, or why not: <see cref="PbrPathReason.PathOff"/> or <see cref="PbrPathReason.NoIndirectFirstInstance"/>.</param>
    public void Extract(PbrScene scene, MaterialResourceCache materials, in Matrix4x4 view, in Matrix4x4 viewProjection,
        ReadOnlySpan<Matrix4x4> jointPalettes, bool instancingEnabled, float viewHeight, PbrPathReason gpuPath = PbrPathReason.PathOff,
        bool gpuOcclusion = false)
    {
        Instancing = scene.Instancing;
        InstancingEnabled = instancingEnabled && Instancing.Enabled;
        PathOff = gpuPath != PbrPathReason.None ? gpuPath
            : InstancingEnabled ? PbrPathReason.None : PbrPathReason.InstancingOff;
        GpuDriven = PathOff == PbrPathReason.None;
        GpuOcclusion = GpuDriven && gpuOcclusion;
        Objects.Clear();
        Opaque.Clear();
        Blend.Clear();
        ShadowsOnly.Clear();
        GpuInstances.Clear();
        GpuRuns.Reset();
        _poseCount = 0;
        _meshPaths.Clear();
        Array.Clear(_content);
        _lods.Begin(scene);
        var projectionScaleY = scene.Camera.Projection.M22;
        var pixelScale = LodSelection.PixelScale(projectionScaleY, viewHeight);
        _meshSizes.Clear();
        Sizes.Begin(scene, SizeCulling.Of(scene.Visibility.MinScreenPixels, scene.Lod), SizeCulling.Of(scene.Visibility.MinShadowTexels, scene.Lod));
        foreach (var instance in scene.Instances)
        {
            var mesh = instance.Mesh;
            if (mesh.Primitives.Length == 0)
            {
                _content[(int)PbrPathReason.NoPrimitives].Instances++;
                continue;
            }
            var reason = PathOff != PbrPathReason.None ? PathOff
                : instance.ShadowsOnly ? PbrPathReason.ShadowsOnly : PbrPathReason.None;
            if (reason == PbrPathReason.None)
            {
                var path = MeshPathOf(mesh, materials);
                reason = path.Reason;
                if (reason == PbrPathReason.None)
                {
                    ref var drawn = ref _content[(int)PbrPathReason.None];
                    drawn.Instances++;
                    drawn.Add(path.Primitives, path.Triangles);
                    GpuInstances.Add(instance);
                    continue;
                }
            }
            ref var content = ref _content[(int)reason];
            content.Instances++;
            var objectIndex = Objects.Count;
            Objects.Add(new DrawUniformsGpu
            {
                Mvp = instance.Model * viewProjection,
                Model = instance.Model,
                NormalMatrix = PbrMath.NormalMatrix(instance.Model),
                Highlight = new Vector4(instance.Highlight, instance.JointOffset,
                    instance.GiMode == PbrGiMode.Disabled ? 1f : 0f, instance.ReceivesDecals ? 0f : 1f),
            });
            var firstPose = _poseCount;
            var depth = Vector3.Transform(instance.Model.Translation, view).Z;
            var mirrored = instance.Model.GetDeterminant() < 0f;
            var levels = mesh.Lods.Length == 0 ? default
                : _lods.Select(instance, scene.Lod, viewProjection, projectionScaleY, viewHeight);
            if (!instance.ShadowsOnly)
            {
                foreach (var primitive in mesh.Level(levels.Camera))
                {
                    var draw = new FrameDraw(instance, primitive, depth, objectIndex, mirrored, levels.Shared,
                        Pose(primitive, instance.JointOffset, jointPalettes));
                    if (materials.IsBlend(primitive.MaterialId)) Blend.Add(draw);
                    else Opaque.Add(draw);
                    content.Add(1, primitive.IndexCount / 3);
                }
            }
            if (instance.ShadowsOnly || !levels.Shared)
            {
                // A blended draw casts no shadow, so a shadow-only one draws nowhere.
                foreach (var primitive in mesh.Level(levels.Shadow))
                {
                    if (materials.IsBlend(primitive.MaterialId)) continue;
                    ShadowsOnly.Add(new FrameDraw(instance, primitive, depth, objectIndex, mirrored,
                        Pose: Pose(primitive, instance.JointOffset, jointPalettes)));
                    if (instance.ShadowsOnly) content.Add(1, primitive.IndexCount / 3);
                }
            }
            if (Sizes.Active) Sizes.Add(instance, SizeOf(instance, materials, firstPose), viewProjection, pixelScale);
        }
        if (Sizes.Active) Sizes.End();
        // RH view space looks down -Z, so ascending depth is back-to-front.
        Blend.Sort(static (a, b) => a.ViewDepth.CompareTo(b.ViewDepth));
    }

    /// <summary>The sphere <paramref name="instance"/> is measured by: level 0's, as the GPU-driven path has it, or for a skinned
    /// mesh the one around the poses from <paramref name="firstPose"/> on, which are the instance's draws'.</summary>
    private SizeSphere SizeOf(PbrInstance instance, MaterialResourceCache materials, int firstPose)
    {
        if (!instance.CullWhenSmall) return default;
        if (!_meshSizes.TryGetValue(instance.Mesh, out var mesh))
        {
            mesh = MeshSizeOf(instance.Mesh, materials);
            _meshSizes.Add(instance.Mesh, mesh);
        }
        if (!(mesh.Camera || mesh.Shadow)) return default;
        var sphere = mesh.Sphere;
        if (mesh.Skinned)
        {
            var min = mesh.RigidMin;
            var max = mesh.RigidMax;
            for (var pose = firstPose; pose < _poseCount; pose++)
            {
                if (float.IsNaN(_poseMin[pose].X)) return default;
                min = Vector3.Min(min, _poseMin[pose]);
                max = Vector3.Max(max, _poseMax[pose]);
            }
            if (!(min.X <= max.X)) return default;
            sphere = new Vector4((min + max) * 0.5f, (max - min).Length() * 0.5f);
        }
        LodSelection.WorldSphere(sphere, instance.Model, out var center, out var radius, out _);
        return new SizeSphere(center, radius, mesh.Camera, mesh.Shadow);
    }

    /// <summary>What <paramref name="mesh"/>'s size is measured by, and which views may trust it: those where no primitive of
    /// any level is placed beyond its uploaded bounds, or has none.</summary>
    private static MeshSize MeshSizeOf(PbrMesh mesh, MaterialResourceCache materials)
    {
        var size = new MeshSize { Camera = true, Shadow = true, RigidMin = new Vector3(float.PositiveInfinity), RigidMax = new Vector3(float.NegativeInfinity) };
        for (var level = 0; level <= mesh.Lods.Length; level++)
        {
            foreach (var primitive in mesh.Level(level))
            {
                if (primitive.Dynamic || (!primitive.Skinned && primitive.LocalMin == default && primitive.LocalMax == default)) return default;
                size.Camera &= materials.PreservesMeshBounds(primitive.MaterialId);
                size.Shadow &= !materials.Displaces(primitive.MaterialId);
                size.Skinned |= primitive.Skinned;
                if (primitive.Skinned || level > 0) continue;
                size.RigidMin = Vector3.Min(size.RigidMin, primitive.LocalMin);
                size.RigidMax = Vector3.Max(size.RigidMax, primitive.LocalMax);
            }
        }
        return size.Skinned || LodSelection.TryLocalSphere(mesh.Primitives, out size.Sphere) ? size : default;
    }

    private struct MeshSize
    {
        public Vector4 Sphere;
        public Vector3 RigidMin;
        public Vector3 RigidMax;
        public bool Camera;
        public bool Shadow;
        public bool Skinned;
    }

    /// <summary>The object-space box of every vertex the stock shaders place for a skinned draw this frame; false where
    /// nothing bounds them, and for a draw extraction did not pose.</summary>
    /// <remarks>An instance without a palette draws its bind pose, the primitive's own bounds.</remarks>
    public bool TryPosedBounds(in FrameDraw draw, out Vector3 min, out Vector3 max)
    {
        if (draw.Pose < 0 || draw.Pose >= _poseCount)
        {
            min = max = new Vector3(float.NaN);
            return false;
        }
        min = _poseMin[draw.Pose];
        max = _poseMax[draw.Pose];
        return !float.IsNaN(min.X);
    }

    /// <summary>Poses a skinned draw's box under the palette slice at <paramref name="jointOffset"/>, and says where
    /// it is kept; -1 for a rigid draw.</summary>
    private int Pose(PbrPrimitive primitive, int jointOffset, ReadOnlySpan<Matrix4x4> jointPalettes)
    {
        if (!primitive.Skinned) return -1;
        if (_poseCount == _poseMin.Length)
        {
            var capacity = DrawBufferCapacity.Grow(_poseMin.Length, _poseCount + 1);
            Array.Resize(ref _poseMin, capacity);
            Array.Resize(ref _poseMax, capacity);
        }
        var index = _poseCount++;
        Vector3 min, max;
        if (jointOffset < 0)
        {
            min = primitive.LocalMin;
            max = primitive.LocalMax;
            if (min == default && max == default) min = max = new Vector3(float.NaN);
        }
        else if (primitive.SkinBounds is not { } skin || !skin.TryPose(jointPalettes, jointOffset, out min, out max))
        {
            min = max = new Vector3(float.NaN);
        }
        _poseMin[index] = min;
        _poseMax[index] = max;
        return index;
    }

    /// <summary>The content extraction gave <paramref name="reason"/> this frame.</summary>
    public PbrContentCounts Content(PbrPathReason reason)
    {
        var content = _content[(int)reason];
        return new PbrContentCounts(content.Instances, content.Primitives, content.Triangles);
    }

    /// <summary>Why <paramref name="mesh"/> cannot be drawn by the GPU-driven path, and its level 0's size.</summary>
    /// <remarks>Its reason is the earliest of any primitive of any level, so every level must be one the path draws.</remarks>
    private MeshPath MeshPathOf(PbrMesh mesh, MaterialResourceCache materials)
    {
        if (_meshPaths.TryGetValue(mesh, out var path)) return path;
        var reason = mesh.Lods.Length > GpuScene.MaxLevel ? PbrPathReason.TooManyLevels : PbrPathReason.None;
        for (var level = 0; level <= mesh.Lods.Length && reason != PbrPathReason.TooManyLevels; level++)
        {
            foreach (var primitive in mesh.Level(level))
            {
                var primitiveReason = PrimitivePathOf(primitive, materials);
                if (primitiveReason != PbrPathReason.None && (reason == PbrPathReason.None || primitiveReason < reason))
                    reason = primitiveReason;
            }
        }
        var triangles = 0L;
        foreach (var primitive in mesh.Primitives) triangles += primitive.IndexCount / 3;
        path = new MeshPath(reason, mesh.Primitives.Length, triangles);
        _meshPaths.Add(mesh, path);
        return path;
    }

    /// <summary>Why the GPU-driven path cannot draw <paramref name="primitive"/>, the first that applies.</summary>
    private static PbrPathReason PrimitivePathOf(PbrPrimitive primitive, MaterialResourceCache materials)
    {
        var bounds = DrawVisibility.UnreliableBounds(primitive, materials);
        if (bounds != PbrPathReason.None) return bounds;
        var material = primitive.MaterialId;
        return materials.IsBlend(material) ? PbrPathReason.Blended
            : materials.IsCutout(material) ? PbrPathReason.Cutout
            : !materials.SupportsInstancing(material) ? PbrPathReason.NoInstancedProgram
            : PbrPathReason.None;
    }

    private readonly record struct MeshPath(PbrPathReason Reason, int Primitives, long Triangles);

    private struct ContentTally
    {
        public int Instances;
        public int Primitives;
        public long Triangles;

        public void Add(int primitives, long triangles)
        {
            Primitives += primitives;
            Triangles += triangles;
        }
    }

    /// <summary>Orders the opaque draws by pipeline where <see cref="PbrInstancing.OrderByProgram"/> asks or
    /// <paramref name="regroup"/> groups them by primitive, inside each run of draws whose materials allow reordering.</summary>
    /// <remarks>Grouping after ordering keeps each pipeline's groups together, in the order they first appear.</remarks>
    public void ReorderOpaque(MaterialResourceCache materials, bool regroup)
    {
        if (Opaque.Count < 2 || !(Instancing.OrderByProgram || regroup)) return;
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
            OrderSegment(materials, start, end);
            if (regroup) GroupSegment(start, end);
            start = end;
        }
        _batches.Clear();
    }

    /// <summary>Sorts the draws from <paramref name="start"/> to <paramref name="end"/> by main-pass pipeline: pipelines in
    /// the order they first appear, and each one's draws in the order they came.</summary>
    private void OrderSegment(MaterialResourceCache materials, int start, int end)
    {
        var draws = CollectionsMarshal.AsSpan(Opaque);
        var pipelines = 0;
        var previous = 0L;
        var pipeline = 0;
        var reorder = false;
        for (var i = start; i < end; i++)
        {
            ref readonly var draw = ref draws[i];
            var key = materials.OpaquePipelineKey(draw.Primitive.MaterialId, draw.Primitive.Skinned, draw.Mirrored);
            if (i == start || key != previous)
            {
                // A frame has few pipelines, so a scan of their keys beats hashing each draw's.
                pipeline = _pipelineKeys.AsSpan(0, pipelines).IndexOf(key);
                if (pipeline < 0)
                {
                    if (pipelines == _pipelineKeys.Length) Array.Resize(ref _pipelineKeys, pipelines * 2);
                    pipeline = pipelines++;
                    _pipelineKeys[pipeline] = key;
                    _batchOffsets[pipeline] = 0;
                }
                previous = key;
            }
            if (i > start && pipeline < _batchForDraw[i - 1]) reorder = true;
            _batchForDraw[i] = pipeline;
            _batchOffsets[pipeline]++;
        }
        if (reorder) PlaceByBucket(start, end, pipelines);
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
        if (reorder) PlaceByBucket(start, end, _batches.Count);
    }

    /// <summary>Moves each draw from <paramref name="start"/> to <paramref name="end"/> to its bucket's place, given each
    /// draw's bucket in <see cref="_batchForDraw"/> and each bucket's size in <see cref="_batchOffsets"/>.</summary>
    /// <remarks>A counting sort: buckets keep their numbering's order, and a bucket's draws the order they came in.</remarks>
    private void PlaceByBucket(int start, int end, int buckets)
    {
        var offset = start;
        for (var b = 0; b < buckets; b++)
        {
            var count = _batchOffsets[b];
            _batchOffsets[b] = offset;
            offset += count;
        }
        var draws = CollectionsMarshal.AsSpan(Opaque);
        for (var i = start; i < end; i++) _sortScratch[_batchOffsets[_batchForDraw[i]]++] = draws[i];
        _sortScratch.AsSpan(start, end - start).CopyTo(draws[start..end]);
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
        ReorderOpaque(materials, regroup: true);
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
