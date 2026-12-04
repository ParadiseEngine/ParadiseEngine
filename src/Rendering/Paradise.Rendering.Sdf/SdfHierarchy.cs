using System.Numerics;
using System.Runtime.InteropServices;

namespace Paradise.Rendering.Sdf;

/// <summary>Mirror of sdfField.slang <c>SdfBvhNode</c> (32 B, storage-buffer stride 32).</summary>
/// <remarks>One node of the bounding hierarchy a ray walks to select its shapes. Nodes are stored
/// depth first, so a node's first child follows it, and <see cref="SdfBvhLink.Next"/> is the node
/// after its subtree: the walk needs no stack.</remarks>
[StructLayout(LayoutKind.Sequential, Size = 32)]
internal struct SdfBvhNodeGpu
{
    /// <summary>A leaf: its shape's bounds, exactly. An inner node: a center, and a radius within
    /// which every shape below lies together with its ray margin (<c>cull.x</c>).</summary>
    public Vector4 Sphere;

    /// <summary>Where the walk goes from here (the shader's <c>link</c>, an int4).</summary>
    public SdfBvhLink Link;

    public SdfBvhNodeGpu(Vector4 sphere, int next, int shape)
    {
        Sphere = sphere;
        Link = new SdfBvhLink { Next = next, Shape = shape };
    }
}

[StructLayout(LayoutKind.Sequential, Size = 16)]
internal struct SdfBvhLink
{
    /// <summary>The node after this one's subtree, or -1 after the last.</summary>
    public int Next;

    /// <summary>The leaf's shape, or -1 for an inner node.</summary>
    public int Shape;
}

/// <summary>Builds the bounding hierarchy over a field's packed shapes.</summary>
/// <remarks>
/// <para>A ray selects the shapes it can come near (sdfSelectCandidates). With a list of shapes
/// that is one bounds test per shape per ray, which past a few hundred shapes is most of a frame.
/// The hierarchy finds the same shapes: a subtree is left out only when every shape in it would
/// be, and each leaf runs the list's own test on its shape's own bounds.</para>
/// <para>Shapes every ray keeps (intersections, which clip everything, and unbounded planes) are
/// leaves before the tree, so that no inner sphere has to hold an infinite one.</para>
/// <para>The tree splits the shapes' centers at the median along their widest axis, down to one
/// shape a leaf. An inner sphere is centered on its shapes' centers' box and reaches the farthest
/// of them, bounds and margin included, padded against rounding.</para>
/// </remarks>
internal static class SdfHierarchy
{
    /// <summary>Radii at or past this are unbounded: a plane's.</summary>
    private const float Unbounded = 1e29f;

    /// <summary>The nodes a field of <paramref name="count"/> shapes can need.</summary>
    public static int Capacity(int count) => Math.Max(2 * count - 1, 1);

    /// <summary>Writes the hierarchy over the first <paramref name="count"/> of <paramref name="shapes"/>
    /// into <paramref name="nodes"/> and returns how many nodes it used.</summary>
    /// <param name="order">Scratch of at least <paramref name="count"/> elements.</param>
    public static int Build(SdfShapeGpu[] shapes, int count, Span<SdfBvhNodeGpu> nodes, Span<int> order)
    {
        var used = 0;
        var bounded = 0;
        for (var i = 0; i < count; i++)
        {
            if (IsAlways(in shapes[i]))
            {
                nodes[used] = new SdfBvhNodeGpu(shapes[i].Bounds, used + 1, i);
                used++;
            }
            else
            {
                order[bounded++] = i;
            }
        }
        if (bounded > 0) used = Subtree(shapes, nodes, order[..bounded], used);
        // The last node of the walk ends it.
        for (var n = 0; n < used; n++)
            if (nodes[n].Link.Next >= used) nodes[n].Link.Next = -1;
        return used;
    }

    private static bool IsAlways(in SdfShapeGpu shape) => shape.Cull.Y >= 0.5f || !(shape.Bounds.W < Unbounded);

    /// <summary>Writes the subtree over <paramref name="indices"/> from node <paramref name="at"/>
    /// on and returns the node after it.</summary>
    private static int Subtree(SdfShapeGpu[] shapes, Span<SdfBvhNodeGpu> nodes, Span<int> indices, int at)
    {
        if (indices.Length == 1)
        {
            nodes[at] = new SdfBvhNodeGpu(shapes[indices[0]].Bounds, at + 1, indices[0]);
            return at + 1;
        }

        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        foreach (var i in indices)
        {
            var center = Center(in shapes[i]);
            min = Vector3.Min(min, center);
            max = Vector3.Max(max, center);
        }
        var middle = (min + max) * 0.5f;
        var radius = 0f;
        foreach (var i in indices)
            radius = MathF.Max(radius, Vector3.Distance(Center(in shapes[i]), middle) + shapes[i].Bounds.W + shapes[i].Cull.X);

        var extent = max - min;
        var axis = extent.X >= extent.Y && extent.X >= extent.Z ? 0 : extent.Y >= extent.Z ? 1 : 2;
        var half = indices.Length / 2;
        // Only the median is needed, not the order: each half is split again below.
        Partition(indices, half, new AlongAxis(shapes, axis));

        // Padded like a shape's bounds, so rounding in the shader's test never leaves out a shape
        // the list would keep.
        var node = at;
        var next = Subtree(shapes, nodes, indices[..half], at + 1);
        next = Subtree(shapes, nodes, indices[half..], next);
        nodes[node] = new SdfBvhNodeGpu(new Vector4(middle, radius * 1.001f + 1e-4f), next, -1);
        return next;
    }

    private static Vector3 Center(in SdfShapeGpu shape) => new(shape.Bounds.X, shape.Bounds.Y, shape.Bounds.Z);

    /// <summary>Reorders <paramref name="items"/> so that the first <paramref name="k"/> come before
    /// the rest in <paramref name="order"/>, in linear time on average.</summary>
    private static void Partition(Span<int> items, int k, AlongAxis order)
    {
        var low = 0;
        var high = items.Length - 1;
        while (low < high)
        {
            var pivot = items[low + (high - low) / 2];
            var i = low;
            var j = high;
            while (i <= j)
            {
                while (order.Compare(items[i], pivot) < 0) i++;
                while (order.Compare(items[j], pivot) > 0) j--;
                if (i > j) break;
                (items[i], items[j]) = (items[j], items[i]);
                i++;
                j--;
            }
            if (k <= j) high = j;
            else if (k >= i) low = i;
            else return;
        }
    }

    /// <summary>Orders shapes by their centers along one axis, then by index, so a build is the
    /// same for the same shapes.</summary>
    private readonly struct AlongAxis(SdfShapeGpu[] shapes, int axis) : IComparer<int>
    {
        public int Compare(int a, int b)
        {
            var order = shapes[a].Bounds[axis].CompareTo(shapes[b].Bounds[axis]);
            return order != 0 ? order : a.CompareTo(b);
        }
    }
}
