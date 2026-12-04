using System.Numerics;
using System.Runtime.InteropServices;

namespace Paradise.Rendering.Sdf;

/// <summary>A scene's shapes and instances validated and packed once, evaluable on the CPU.</summary>
/// <remarks>The renderer uploads exactly <see cref="Shapes"/> and the packed groups and instances,
/// and <see cref="Distance"/> folds them like the shader does, so picking, collision probes and
/// tests see the field the GPU traces. Storage is reused across <c>Set</c> calls; a field is not
/// thread-safe.</remarks>
public sealed class SdfField
{
    /// <summary>How far a transform's axes may differ in length, relative to their scale, before
    /// it stops counting as a uniform scale.</summary>
    private const float SimilarityTolerance = 1e-3f;

    private SdfShapeGpu[] _shapes = [];
    private float[] _reach = [];
    private SdfBvhNodeGpu[] _nodes = [];
    private int[] _order = [];

    public int Count { get; private set; }

    /// <summary>The packed shapes in fold order, in the layout the shader reads.</summary>
    public ReadOnlySpan<SdfShapeGpu> Shapes => _shapes.AsSpan(0, Count);

    /// <summary>The bounding hierarchy over <see cref="Shapes"/> that the renderer's rays walk to
    /// select their shapes (<see cref="SdfHierarchy"/>).</summary>
    internal ReadOnlySpan<SdfBvhNodeGpu> Hierarchy => _nodes.AsSpan(0, HierarchyCount);

    internal int HierarchyCount { get; private set; }

    /// <summary>The array behind <see cref="Shapes"/>, for builds that work on it from several threads.</summary>
    internal SdfShapeGpu[] Packed => _shapes;

    /// <summary>The instances the field places after its shapes.</summary>
    public int InstanceCount { get; private set; }

    /// <summary>Every group's packed shapes, one group after another, each in its group's own space.</summary>
    internal ReadOnlySpan<SdfShapeGpu> GroupShapes => _groupShapes.AsSpan(0, GroupShapeCount);

    internal int GroupShapeCount { get; private set; }

    /// <summary>The packed instances, in the layout the shader reads.</summary>
    internal ReadOnlySpan<SdfInstanceGpu> Instances => _instances.AsSpan(0, InstanceCount);

    // The arrays behind GroupShapes and Instances, and the instances as the scene placed them, for
    // builds that work on them from several threads.
    internal SdfShapeGpu[] PackedGroupShapes => _groupShapes;
    internal SdfInstanceGpu[] PackedInstances => _instances;
    internal SdfInstance[] PlacedInstances => _placed;

    /// <summary>Whether group <paramref name="group"/> holds an intersection, which reaches
    /// everywhere its instances do.</summary>
    internal bool GroupHasIntersection(int group) => _groupHasIntersection[group];

    private readonly List<SdfField> _groupFields = [];
    private SdfShapeGpu[] _groupShapes = [];
    private Vector4[] _groupReach = [];
    private int[] _groupFirst = [];
    private bool[] _groupHasIntersection = [];
    private SdfInstanceGpu[] _instances = [];
    private SdfInstance[] _placed = [];

    /// <summary>Replaces the field's shapes, and places no instances.</summary>
    /// <inheritdoc cref="Set(ReadOnlySpan{SdfShape}, IReadOnlyList{SdfShapeGroup}, ReadOnlySpan{SdfInstance})"/>
    public void Set(ReadOnlySpan<SdfShape> shapes) => Set(shapes, [], []);

    /// <summary>Replaces the field's shapes, groups and instances with the scene's.</summary>
    /// <inheritdoc cref="Set(ReadOnlySpan{SdfShape}, IReadOnlyList{SdfShapeGroup}, ReadOnlySpan{SdfInstance})"/>
    public void Set(SdfScene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);
        Set(CollectionsMarshal.AsSpan(scene.Shapes), scene.Groups, CollectionsMarshal.AsSpan(scene.Instances));
    }

    /// <summary>Replaces the field's shapes, groups and instances.</summary>
    /// <remarks>Instances fold as <see cref="SdfScene.Instances"/> describes: each group in its
    /// instance's space, unioned hard after every shape. Packing overwrites the previous scene in
    /// place, so a rejected scene leaves the field empty rather than holding half of two scenes.</remarks>
    /// <exception cref="ArgumentException">A shape's transform is not a finite, invertible
    /// rotation, translation and uniform scale, or its size is not finite; a group holds a plane or
    /// more than <see cref="SdfRenderer.MaxGroupShapes"/> shapes; or an instance names no group or
    /// places it by anything but a rotation, translation and uniform scale.</exception>
    public void Set(ReadOnlySpan<SdfShape> shapes, IReadOnlyList<SdfShapeGroup> groups, ReadOnlySpan<SdfInstance> instances)
    {
        ArgumentNullException.ThrowIfNull(groups);
        Count = 0;
        HierarchyCount = 0;
        InstanceCount = 0;
        GroupShapeCount = 0;
        PackGroups(groups);
        PackInstances(groups.Count, instances);
        SetShapes(shapes);
        InstanceCount = instances.Length;
    }

    private void SetShapes(ReadOnlySpan<SdfShape> shapes)
    {
        if (_shapes.Length < shapes.Length) _shapes = new SdfShapeGpu[Math.Max(shapes.Length, _shapes.Length * 2)];
        if (shapes.Length < ParallelPacking)
        {
            for (var i = 0; i < shapes.Length; i++) _shapes[i] = Pack(in shapes[i], i);
        }
        else
        {
            PackInParallel(shapes);
        }

        // A shape's blend, or a later shape's, can carry its influence past its bounds; the margin
        // is how far a ray must stay away before the renderer may leave the shape out of it.
        if (_reach.Length < shapes.Length) _reach = new float[_shapes.Length];
        _blends.Begin(_shapes, shapes.Length);
        for (var i = shapes.Length - 1; i >= 0; i--)
        {
            ref var shape = ref _shapes[i];
            var reach = _blends.Reach(_shapes, _reach, i);
            _reach[i] = reach;
            _blends.Add(_shapes, reach, i);
            // An intersection removes everything outside it, so no ray is beyond its reach.
            var always = (SdfOperation)shape.Params.Y == SdfOperation.Intersection;
            shape.Cull = new Vector4(RayMarginPerBlend * reach, always ? 1f : 0f, 0f, 0f);
        }

        Count = shapes.Length;
    }

    /// <summary>Packs every group as a field of its own, one after another in
    /// <see cref="GroupShapes"/>, with the sphere around its shapes' bounds and blend margins.</summary>
    private void PackGroups(IReadOnlyList<SdfShapeGroup> groups)
    {
        while (_groupFields.Count < groups.Count) _groupFields.Add(new SdfField());
        if (_groupReach.Length < groups.Count)
        {
            var capacity = Math.Max(groups.Count, _groupReach.Length * 2);
            _groupReach = new Vector4[capacity];
            _groupFirst = new int[capacity];
            _groupHasIntersection = new bool[capacity];
        }
        var total = 0;
        for (var g = 0; g < groups.Count; g++)
        {
            var shapes = CollectionsMarshal.AsSpan(groups[g].Shapes);
            if (shapes.Length > SdfRenderer.MaxGroupShapes)
                throw new ArgumentException($"SDF group {g}: a group holds at most {SdfRenderer.MaxGroupShapes} shapes.");
            var field = _groupFields[g];
            try
            {
                field.Set(shapes);
            }
            catch (ArgumentException exception)
            {
                throw new ArgumentException($"SDF group {g}: {exception.Message}", exception);
            }
            var min = new Vector3(float.PositiveInfinity);
            var max = new Vector3(float.NegativeInfinity);
            var intersects = false;
            foreach (ref readonly var shape in field.Shapes)
            {
                if (!(shape.Bounds.W < UnboundedRadius))
                    throw new ArgumentException($"SDF group {g}: a plane has no bounds an instance could place.");
                min = Vector3.Min(min, Center(in shape));
                max = Vector3.Max(max, Center(in shape));
                intersects |= shape.Cull.Y >= 0.5f;
            }
            var center = field.Count > 0 ? (min + max) * 0.5f : Vector3.Zero;
            var reach = 0f;
            foreach (ref readonly var shape in field.Shapes)
                reach = MathF.Max(reach, Vector3.Distance(Center(in shape), center) + shape.Bounds.W + shape.Cull.X);
            _groupReach[g] = new Vector4(center, reach);
            _groupFirst[g] = total;
            _groupHasIntersection[g] = intersects;
            total += field.Count;
        }
        if (_groupShapes.Length < total) _groupShapes = new SdfShapeGpu[Math.Max(total, _groupShapes.Length * 2)];
        for (var g = 0; g < groups.Count; g++) _groupFields[g].Shapes.CopyTo(_groupShapes.AsSpan(_groupFirst[g]));
        GroupShapeCount = total;
    }

    /// <summary>Packs every instance: its inverse transform, its group's shapes and scale, and the
    /// world sphere outside which neither its group's shapes nor their blends reach.</summary>
    private void PackInstances(int groups, ReadOnlySpan<SdfInstance> instances)
    {
        if (_instances.Length < instances.Length)
        {
            _instances = new SdfInstanceGpu[Math.Max(instances.Length, _instances.Length * 2)];
            _placed = new SdfInstance[_instances.Length];
        }
        for (var k = 0; k < instances.Length; k++)
        {
            var instance = instances[k];
            if ((uint)instance.Group >= (uint)groups)
                throw new ArgumentException($"SDF instance {k}: group {instance.Group} does not exist.");
            if (!TryInvertSimilarity(instance.Transform, out var inverse, out var scale))
                throw new ArgumentException($"SDF instance {k}: the transform must be a finite rotation, translation and uniform scale.");
            var reach = _groupReach[instance.Group];
            var count = _groupFields[instance.Group].Count;
            _instances[k] = new SdfInstanceGpu
            {
                WorldToLocal = inverse,
                Bounds = new Vector4(Vector3.Transform(new Vector3(reach.X, reach.Y, reach.Z), instance.Transform), reach.W * scale * 1.001f + 1e-4f),
                Group = new Vector4(_groupFirst[instance.Group], count, scale, 0f),
            };
        }
        instances.CopyTo(_placed);
    }

    private static Vector3 Center(in SdfShapeGpu shape) => new(shape.Bounds.X, shape.Bounds.Y, shape.Bounds.Z);

    /// <summary>Builds <see cref="Hierarchy"/> over the current shapes. The renderer needs it only
    /// for scenes too large to list and too small for its grid, so <c>Set</c> leaves it out.</summary>
    internal void BuildHierarchy()
    {
        if (_nodes.Length < SdfHierarchy.Capacity(Count)) _nodes = new SdfBvhNodeGpu[SdfHierarchy.Capacity(_shapes.Length)];
        if (_order.Length < Count) _order = new int[_shapes.Length];
        HierarchyCount = SdfHierarchy.Build(_shapes, Count, _nodes, _order);
    }

    private readonly BlendGrid _blends = new();

    /// <summary>Shapes from which packing is split across threads.</summary>
    private const int ParallelPacking = 2048;

    private SdfShape[] _input = [];

    /// <summary>Packs each shape on whichever thread is free; every shape packs on its own. A
    /// rejected shape is reported as a sequential pack would: the first one in the list.</summary>
    private void PackInParallel(ReadOnlySpan<SdfShape> shapes)
    {
        if (_input.Length < shapes.Length) _input = new SdfShape[_shapes.Length];
        shapes.CopyTo(_input);
        var count = shapes.Length;
        var chunks = Math.Min(Environment.ProcessorCount * 4, (count + 255) / 256);
        var rejected = int.MaxValue;
        ArgumentException? rejection = null;
        Parallel.For(0, chunks, chunk =>
        {
            for (int i = chunk * count / chunks, end = (chunk + 1) * count / chunks; i < end; i++)
            {
                try
                {
                    _shapes[i] = Pack(in _input[i], i);
                }
                catch (ArgumentException exception)
                {
                    lock (_input)
                    {
                        if (i < rejected) (rejected, rejection) = (i, exception);
                    }
                    return;
                }
            }
        });
        if (rejection is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(rejection);
    }

    /// <summary>The blending shapes after the one being packed, binned in space, so that a shape
    /// finds the blends that reach it among its neighbors rather than the whole list.</summary>
    /// <remarks>
    /// <para>A shape's reach is the largest blend radius that can carry its influence: its own, or
    /// that of a later blending shape whose margin reaches its bounds. A blend acts only where its
    /// two distances are within its radius, so a later shape blends with this one only near both. A
    /// blending shape passes on the reach of the blends that reach it, which covers chains of
    /// blends; a hard one passes on nothing, since a hard union carries no shape's pull past where
    /// that shape is itself the nearest. A blending plane is unbounded and reaches every shape
    /// before it.</para>
    /// <para>Two shapes that blend lie within 2.5 times a blend radius plus both their bounds, which
    /// is at most the cell size, so the blends that reach a shape are all in the 27 cells around
    /// it. The answer is the same maximum the whole list gives.</para>
    /// </remarks>
    private sealed class BlendGrid
    {
        private int[] _heads = [];
        private int[] _next = [];
        private Vector3 _origin;
        private float _cell;
        private (int X, int Y, int Z) _dims;
        private float _unbounded;
        // The largest reach among the bounded blends binned so far, which every unbounded shape
        // before them is within.
        private float _largestBounded;
        private bool _any;

        public void Begin(SdfShapeGpu[] shapes, int count)
        {
            var smoothest = 0f;
            var widest = 0f;
            var min = new Vector3(float.PositiveInfinity);
            var max = new Vector3(float.NegativeInfinity);
            for (var i = 0; i < count; i++)
            {
                smoothest = MathF.Max(smoothest, shapes[i].Params.Z);
                if (!(shapes[i].Bounds.W < UnboundedRadius)) continue;
                widest = MathF.Max(widest, shapes[i].Bounds.W);
                min = Vector3.Min(min, Center(in shapes[i]));
                max = Vector3.Max(max, Center(in shapes[i]));
            }
            _any = smoothest > 0f;
            _unbounded = 0f;
            _largestBounded = 0f;
            // Nothing bounded to bin: no cells, so that nothing reads the last field's.
            _dims = (0, 0, 0);
            if (!_any || !(min.X <= max.X)) return;
            // A dense array of cells over the bounded shapes' centers, widened until it holds no
            // more cells than a few per shape: wider cells still hold every blend that can reach.
            _cell = MathF.Max(RayMarginPerBlend * smoothest + 2f * widest, 1e-3f);
            _origin = min;
            var limit = Math.Max(8L * count, 64L);
            while (true)
            {
                var extent = (max - min) / _cell;
                _dims = ((int)Math.Min(extent.X, 1e6f) + 1, (int)Math.Min(extent.Y, 1e6f) + 1, (int)Math.Min(extent.Z, 1e6f) + 1);
                if ((long)_dims.X * _dims.Y * _dims.Z <= limit) break;
                _cell *= 1.5f;
            }
            var cells = _dims.X * _dims.Y * _dims.Z;
            if (_heads.Length < cells) _heads = new int[Math.Max(cells, _heads.Length * 2)];
            _heads.AsSpan(0, cells).Fill(-1);
            if (_next.Length < count) _next = new int[Math.Max(count, _next.Length * 2)];
        }

        public float Reach(SdfShapeGpu[] shapes, float[] reaches, int index)
        {
            ref readonly var shape = ref shapes[index];
            var reach = MathF.Max(shape.Params.Z, _unbounded);
            if (!_any) return reach;
            if (!(shape.Bounds.W < UnboundedRadius)) return MathF.Max(reach, _largestBounded);
            var center = Center(in shape);
            var (x, y, z) = Cell(center);
            for (var cz = Math.Max(z - 1, 0); cz <= Math.Min(z + 1, _dims.Z - 1); cz++)
            for (var cy = Math.Max(y - 1, 0); cy <= Math.Min(y + 1, _dims.Y - 1); cy++)
            for (var cx = Math.Max(x - 1, 0); cx <= Math.Min(x + 1, _dims.X - 1); cx++)
            {
                for (var later = _heads[cx + _dims.X * (cy + _dims.Y * cz)]; later >= 0; later = _next[later])
                {
                    var carried = reaches[later];
                    if (carried <= reach) continue;
                    ref readonly var other = ref shapes[later];
                    // Within the margin of each other's bounds, compared squared.
                    var within = RayMarginPerBlend * carried + shape.Bounds.W + other.Bounds.W;
                    if ((Center(in other) - center).LengthSquared() <= within * within) reach = carried;
                }
            }
            return reach;
        }

        /// <summary>Bins a blending shape for the shapes before it to find.</summary>
        public void Add(SdfShapeGpu[] shapes, float reach, int index)
        {
            if (!_any || !(shapes[index].Params.Z > 0f)) return;
            if (!(shapes[index].Bounds.W < UnboundedRadius))
            {
                // An unbounded blend reaches everything before it.
                _unbounded = MathF.Max(_unbounded, reach);
                return;
            }
            var (x, y, z) = Cell(Center(in shapes[index]));
            var cell = x + _dims.X * (y + _dims.Y * z);
            _next[index] = _heads[cell];
            _heads[cell] = index;
            _largestBounded = MathF.Max(_largestBounded, reach);
        }

        // Clamped into the array: a bounded center lies inside it, and the clamp keeps rounding at
        // its far faces from stepping out.
        private (int X, int Y, int Z) Cell(Vector3 center)
        {
            var at = (center - _origin) / _cell;
            return (Math.Clamp((int)at.X, 0, _dims.X - 1), Math.Clamp((int)at.Y, 0, _dims.Y - 1), Math.Clamp((int)at.Z, 0, _dims.Z - 1));
        }

        private static Vector3 Center(in SdfShapeGpu shape) => new(shape.Bounds.X, shape.Bounds.Y, shape.Bounds.Z);
    }

    /// <summary>The signed distance from <paramref name="point"/> to the field's surface.</summary>
    public float Distance(Vector3 point)
    {
        var distance = SdfMath.Far;
        foreach (ref readonly var shape in Shapes)
        {
            var smoothness = shape.Params.Z;
            if (CanSkip(in shape, point, distance, smoothness)) continue;
            distance = SdfMath.Combine((SdfOperation)shape.Params.Y, distance, Evaluate(in shape, point), smoothness, out _);
        }
        foreach (ref readonly var instance in Instances) distance = UnionInstance(in instance, point, distance);
        return distance;
    }

    // An instance's group folds in the instance's space, skipping as the shader's run does, and the
    // result, scaled back to world units, unions hard with everything before it.

    private float UnionInstance(in SdfInstanceGpu instance, Vector3 point, float distance)
    {
        if (OutOfReach(in instance, point, distance)) return distance;
        var q = Vector3.Transform(point, instance.WorldToLocal);
        var scale = instance.Group.Z;
        var local = SdfMath.Far;
        foreach (ref readonly var shape in GroupOf(in instance))
        {
            var smoothness = shape.Params.Z;
            if (RunCanSkip(in shape, q, local, distance / scale)) continue;
            local = SdfMath.Combine((SdfOperation)shape.Params.Y, local, Evaluate(in shape, q), smoothness, out _);
        }
        return MathF.Min(distance, local * scale);
    }

    private float SampleInstance(in SdfInstanceGpu instance, Vector3 point, float distance, ref Vector4 albedoRoughness, ref Vector4 emissiveMetallic)
    {
        if (OutOfReach(in instance, point, distance)) return distance;
        var q = Vector3.Transform(point, instance.WorldToLocal);
        var scale = instance.Group.Z;
        var local = SdfMath.Far;
        var runAlbedoRoughness = Vector4.Zero;
        var runEmissiveMetallic = Vector4.Zero;
        foreach (ref readonly var shape in GroupOf(in instance))
        {
            if (RunCanSkip(in shape, q, local, distance / scale)) continue;
            local = CombineMaterial(in shape, q, local, ref runAlbedoRoughness, ref runEmissiveMetallic);
        }
        if (!(local * scale < distance)) return distance;
        albedoRoughness = runAlbedoRoughness;
        emissiveMetallic = runEmissiveMetallic;
        return local * scale;
    }

    private float GradientInstance(in SdfInstanceGpu instance, Vector3 point, float distance, ref Vector3 gradient)
    {
        if (OutOfReach(in instance, point, distance)) return distance;
        var q = Vector3.Transform(point, instance.WorldToLocal);
        var scale = instance.Group.Z;
        var local = SdfMath.Far;
        var runGradient = Vector3.UnitY;
        foreach (ref readonly var shape in GroupOf(in instance))
        {
            if (RunCanSkip(in shape, q, local, distance / scale)) continue;
            local = CombineGradient(in shape, q, local, ref runGradient);
        }
        if (!(local * scale < distance)) return distance;
        gradient = Vector3.TransformNormal(runGradient, Matrix4x4.Transpose(instance.WorldToLocal)) * scale;
        return local * scale;
    }

    /// <summary>Whether a union shape of an instance's group can change neither the group's fold so
    /// far, <paramref name="local"/>, nor the field outside it, <paramref name="outside"/> in the
    /// group's units (sdfField.slang, <c>sdfRunSkips</c>).</summary>
    /// <remarks>Past the outside field by the shape's blend radius is not enough: a shape too far
    /// to beat the scene can still blend into a later sibling that does. Past it by the shape's ray
    /// margin, which covers the blend of every later sibling that can carry the shape, it is, as
    /// far as the grid's own cells rely on that margin.</remarks>
    private static bool RunCanSkip(in SdfShapeGpu shape, Vector3 q, float local, float outside)
    {
        if ((SdfOperation)shape.Params.Y != SdfOperation.Union) return false;
        var center = new Vector3(shape.Bounds.X, shape.Bounds.Y, shape.Bounds.Z);
        return (q - center).Length() - shape.Bounds.W >= MathF.Min(local + shape.Params.Z, outside + shape.Cull.X);
    }

    private ReadOnlySpan<SdfShapeGpu> GroupOf(in SdfInstanceGpu instance) =>
        _groupShapes.AsSpan((int)instance.Group.X, (int)instance.Group.Y);

    /// <summary>Whether the instance cannot come nearer than <paramref name="distance"/>: its group
    /// is empty, or the point lies farther from the sphere its shapes and blends reach within.</summary>
    private static bool OutOfReach(in SdfInstanceGpu instance, Vector3 point, float distance) =>
        (int)instance.Group.Y == 0
        || (point - new Vector3(instance.Bounds.X, instance.Bounds.Y, instance.Bounds.Z)).Length() - instance.Bounds.W >= distance;

    /// <summary>The signed distance and the blended material at <paramref name="point"/>.</summary>
    public float Sample(Vector3 point, out SdfMaterial material)
    {
        var distance = SdfMath.Far;
        var albedoRoughness = Vector4.Zero;
        var emissiveMetallic = Vector4.Zero;
        foreach (ref readonly var shape in Shapes)
        {
            if (CanSkip(in shape, point, distance, shape.Params.Z)) continue;
            distance = CombineMaterial(in shape, point, distance, ref albedoRoughness, ref emissiveMetallic);
        }
        foreach (ref readonly var instance in Instances)
            distance = SampleInstance(in instance, point, distance, ref albedoRoughness, ref emissiveMetallic);
        material = new SdfMaterial(
            new Vector3(albedoRoughness.X, albedoRoughness.Y, albedoRoughness.Z), albedoRoughness.W, emissiveMetallic.W,
            new Vector3(emissiveMetallic.X, emissiveMetallic.Y, emissiveMetallic.Z));
        return distance;
    }

    /// <summary>The field's unit gradient at <paramref name="point"/>, folded in closed form: the
    /// normal the renderer shades a surface hit with.</summary>
    /// <remarks>Each shape's gradient is mixed by the same factor that mixes its distance, which is
    /// exact for the polynomial blends: their correction term adds nothing to the gradient. Unlike
    /// <see cref="Normal"/> it is not filtered over a tap spacing, so at a hard edge it takes one
    /// side or the other.</remarks>
    public Vector3 Gradient(Vector3 point)
    {
        var distance = SdfMath.Far;
        var gradient = Vector3.UnitY;
        foreach (ref readonly var shape in Shapes)
        {
            if (CanSkip(in shape, point, distance, shape.Params.Z)) continue;
            distance = CombineGradient(in shape, point, distance, ref gradient);
        }
        foreach (ref readonly var instance in Instances) distance = GradientInstance(in instance, point, distance, ref gradient);
        var length = gradient.Length();
        return length > 0f ? gradient / length : Vector3.UnitY;
    }

    /// <summary>Folds a shape into the distance and blends its material in.</summary>
    private static float CombineMaterial(in SdfShapeGpu shape, Vector3 point, float distance, ref Vector4 albedoRoughness, ref Vector4 emissiveMetallic)
    {
        var combined = SdfMath.Combine((SdfOperation)shape.Params.Y, distance, Evaluate(in shape, point), shape.Params.Z, out var weight);
        albedoRoughness = albedoRoughness * (1f - weight) + shape.AlbedoRoughness * weight;
        emissiveMetallic = emissiveMetallic * (1f - weight) + shape.EmissiveMetallic * weight;
        return combined;
    }

    /// <summary>Folds a shape into the distance and mixes its gradient in.</summary>
    private static float CombineGradient(in SdfShapeGpu shape, Vector3 point, float distance, ref Vector3 gradient)
    {
        var smoothness = shape.Params.Z;
        var kind = (SdfShapeKind)shape.Params.X;
        var operation = (SdfOperation)shape.Params.Y;
        var local = Vector3.Transform(point, shape.WorldToLocal);
        var value = SdfMath.Primitive(kind, local, shape.Size) * shape.Params.W;
        // The transpose of WorldToLocal's linear part turns a local gradient back; it carries
        // 1 / scale, which the uniform scale undoes.
        var shapeGradient = Vector3.TransformNormal(SdfMath.PrimitiveGradient(kind, local, shape.Size), Matrix4x4.Transpose(shape.WorldToLocal)) * shape.Params.W;
        var combined = SdfMath.Combine(operation, distance, value, smoothness, out var weight);
        var toward = SdfMath.GradientWeight(operation, distance, value, smoothness, weight);
        gradient = Vector3.Lerp(gradient, operation == SdfOperation.Subtraction ? -shapeGradient : shapeGradient, toward);
        return combined;
    }

    /// <summary>The field's unit gradient at <paramref name="point"/>, from four tetrahedral taps.</summary>
    public Vector3 Normal(Vector3 point, float epsilon = 1e-3f)
    {
        var a = new Vector3(1f, -1f, -1f);
        var b = new Vector3(-1f, -1f, 1f);
        var c = new Vector3(-1f, 1f, -1f);
        var d = Vector3.One;
        var gradient = a * Distance(point + a * epsilon) + b * Distance(point + b * epsilon)
            + c * Distance(point + c * epsilon) + d * Distance(point + d * epsilon);
        var length = gradient.Length();
        return length > 0f ? gradient / length : Vector3.UnitY;
    }

    /// <summary>Sphere-traces a ray with the renderer's stepping and hit rule.</summary>
    /// <param name="direction">Unit length.</param>
    /// <param name="distance">Distance along the ray to the hit.</param>
    public bool TryRaycast(
        Vector3 origin, Vector3 direction, float maxDistance, out float distance,
        int maxSteps = 128, float surfaceEpsilon = 1e-3f)
    {
        var travelled = 0f;
        for (var step = 0; step < maxSteps; step++)
        {
            var toSurface = Distance(origin + direction * travelled);
            if (toSurface < surfaceEpsilon * (1f + travelled))
            {
                distance = travelled;
                return true;
            }
            travelled += toSurface;
            if (travelled > maxDistance) break;
        }
        distance = 0f;
        return false;
    }

    /// <summary>A union cannot change the result while the shape's bounding sphere is farther
    /// than the accumulated distance plus the blend radius.</summary>
    private static bool CanSkip(in SdfShapeGpu shape, Vector3 point, float distance, float smoothness)
    {
        if ((SdfOperation)shape.Params.Y != SdfOperation.Union) return false;
        var center = new Vector3(shape.Bounds.X, shape.Bounds.Y, shape.Bounds.Z);
        return (point - center).Length() - shape.Bounds.W >= distance + smoothness;
    }

    private static float Evaluate(in SdfShapeGpu shape, Vector3 point)
    {
        var local = Vector3.Transform(point, shape.WorldToLocal);
        return SdfMath.Primitive((SdfShapeKind)shape.Params.X, local, shape.Size) * shape.Params.W;
    }

    private static SdfShapeGpu Pack(in SdfShape shape, int index)
    {
        var transform = shape.Transform;
        if (!TryInvertSimilarity(transform, out var inverse, out var scale))
        {
            throw new ArgumentException(
                $"SDF shape {index}: the transform must be a finite rotation, translation and uniform scale; " +
                "shear or non-uniform scale would no longer yield a distance.");
        }

        var size = shape.Size;
        if (!float.IsFinite(size.X) || !float.IsFinite(size.Y) || !float.IsFinite(size.Z) || !float.IsFinite(size.W))
            throw new ArgumentException($"SDF shape {index}: the size must be finite.");
        size = Vector4.Max(size, Vector4.Zero);
        float localRadius;
        switch (shape.Kind)
        {
            case SdfShapeKind.Sphere:
                size = new Vector4(size.X, 0f, 0f, 0f);
                localRadius = size.X;
                break;
            case SdfShapeKind.Box:
                size.W = MathF.Min(size.W, MathF.Min(size.X, MathF.Min(size.Y, size.Z)));
                localRadius = new Vector3(size.X, size.Y, size.Z).Length();
                break;
            case SdfShapeKind.Capsule:
                size = new Vector4(size.X, size.Y, 0f, 0f);
                localRadius = size.X + size.Y;
                break;
            case SdfShapeKind.Cylinder:
                size = new Vector4(size.X, size.Y, 0f, MathF.Min(size.W, MathF.Min(size.X, size.Y)));
                localRadius = new Vector2(size.X, size.Y).Length();
                break;
            case SdfShapeKind.Torus:
                size = new Vector4(size.X, size.Y, 0f, 0f);
                localRadius = size.X + size.Y;
                break;
            case SdfShapeKind.Plane:
                size = Vector4.Zero;
                localRadius = UnboundedRadius;
                break;
            case SdfShapeKind.RoundCone:
                size = new Vector4(size.X, size.Y, size.Z, 0f);
                // Otherwise one sphere holds the other and the tangent cone does not exist.
                if (!(MathF.Abs(size.X - size.Y) < 2f * size.Z))
                    throw new ArgumentException($"SDF shape {index}: a round cone's radii must differ by less than the distance between its spheres.");
                localRadius = size.Z + MathF.Max(size.X, size.Y);
                break;
            case SdfShapeKind.RevolvedRectangle:
                size.W = MathF.Min(size.W, MathF.Min(size.Y, size.Z));
                localRadius = new Vector2(size.X + size.Y, size.Z).Length();
                break;
            default:
                throw new ArgumentException($"SDF shape {index}: unknown kind {shape.Kind}.");
        }
        if (shape.Operation > SdfOperation.Intersection)
            throw new ArgumentException($"SDF shape {index}: unknown operation {shape.Operation}.");

        var material = shape.Material;
        var smoothness = float.IsFinite(shape.Smoothness) ? MathF.Max(shape.Smoothness, 0f) : 0f;
        // Padded so rounding in the bound can never exceed the shape's true distance.
        var worldRadius = MathF.Min(localRadius * scale * 1.001f + 1e-4f, UnboundedRadius);
        return new SdfShapeGpu
        {
            WorldToLocal = inverse,
            Size = size,
            Params = new Vector4((float)shape.Kind, (float)shape.Operation, smoothness, scale),
            Bounds = new Vector4(transform.Translation, worldRadius),
            AlbedoRoughness = new Vector4(
                Vector3.Clamp(Finite(material.Albedo), Vector3.Zero, Vector3.One),
                float.IsFinite(material.Roughness) ? Math.Clamp(material.Roughness, MinRoughness, 1f) : 1f),
            EmissiveMetallic = new Vector4(
                Vector3.Max(Finite(material.Emissive), Vector3.Zero),
                float.IsFinite(material.Metallic) ? Math.Clamp(material.Metallic, 0f, 1f) : 0f),
        };
    }

    /// <summary>Inverts a finite rotation, translation and uniform scale, and gives the scale;
    /// false for any other transform, under which a distance would no longer be one.</summary>
    internal static bool TryInvertSimilarity(in Matrix4x4 transform, out Matrix4x4 inverse, out float scale)
    {
        var x = new Vector3(transform.M11, transform.M12, transform.M13);
        var y = new Vector3(transform.M21, transform.M22, transform.M23);
        var z = new Vector3(transform.M31, transform.M32, transform.M33);
        scale = x.Length();
        var skew = SimilarityTolerance * scale * scale;
        inverse = default;
        return SdfMath.IsFinite(transform) && transform.M14 == 0f && transform.M24 == 0f && transform.M34 == 0f && transform.M44 == 1f
            && scale > 0f
            && MathF.Abs(y.Length() - scale) <= SimilarityTolerance * scale
            && MathF.Abs(z.Length() - scale) <= SimilarityTolerance * scale
            && MathF.Abs(Vector3.Dot(x, y)) <= skew && MathF.Abs(Vector3.Dot(y, z)) <= skew && MathF.Abs(Vector3.Dot(z, x)) <= skew
            && Matrix4x4.Invert(transform, out inverse) && SdfMath.IsFinite(inverse);
    }

    /// <summary>Blend radii a ray must clear a shape's bounds by before the shape cannot reach it.</summary>
    /// <remarks>A blend of radius k lowers the field by at most k/4 and acts only while its two
    /// distances are within k. At 2.5 k a shape is too far to blend onto a surface directly, and
    /// too far for one later shape to bridge the gap. Longer chains of blends can still carry a
    /// trace of it: under a thousandth of k in the stress test that guards this constant, where
    /// half this margin moves surfaces by a hundredth.</remarks>
    internal const float RayMarginPerBlend = 2.5f;

    /// <summary>Large enough that a plane is never skipped, small enough to stay finite in the shader.</summary>
    private const float UnboundedRadius = 1e30f;

    /// <summary>Keeps the GGX lobe's denominator away from zero.</summary>
    private const float MinRoughness = 0.03f;

    private static Vector3 Finite(Vector3 value) => new(
        float.IsFinite(value.X) ? value.X : 0f, float.IsFinite(value.Y) ? value.Y : 0f, float.IsFinite(value.Z) ? value.Z : 0f);
}
