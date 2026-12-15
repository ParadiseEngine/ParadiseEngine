using System.Numerics;

namespace Paradise.Rendering.Pbr;

/// <summary>What bounds a skinned primitive's posed vertices, built once at upload: for each joint its vertices name,
/// the box of the vertices that give it a positive weight, in the mesh's space.</summary>
/// <remarks>
/// <para>The skinned vertex shaders place a vertex at <c>Σ wᵢ·(p·Mᵢ).xyz</c>, the weights as uploaded (nothing
/// normalises them), or leave it at <c>p</c> where they sum to 0.0001 or less or the instance has no palette. Only
/// the first three columns of a joint matrix reach the position, so a joint's projective column changes nothing.
/// With weights of zero or more summing to <c>s</c>, the vertex is <c>s</c> times a convex combination of its
/// joints' transforms of it, each inside that joint's box under its matrix, so it lies inside <c>s</c> times the
/// box of their union. Hence the box <see cref="TryPose"/> returns: the union of the joints' boxes under the palette,
/// scaled by the least and the greatest sum of any vertex, joined with the box of the vertices that stay in place.</para>
/// <para>A primitive with a negative or non-finite weight, a non-finite position, or a joint index that is not a whole
/// number in the palette's range is never bounded, and neither is a palette that names a non-finite matrix or
/// reaches past the palette's end: the shaders' output there is not something a box can promise.</para>
/// </remarks>
internal sealed class SkinBounds
{
    // The shaders compare the weights' sum with 0.0001, adding them in their own order: a vertex near it is
    // counted both as skinned and as left in place.
    private const double RestAtMost = 0.00011;
    private const double SkinnedAbove = 0.00009;

    // Rounding in the shaders' blend and transform, relative to the size of the terms they add: about 84 ulps.
    private const float Tolerance = 1e-5f;

    /// <summary>One joint's vertices: their box's center, and its half extent grown by the rounding pad the largest
    /// coordinate of each axis needs; <see cref="Empty"/> for a joint named only with weight zero.</summary>
    private readonly record struct JointBox(int Joint, Vector3 Center, Vector3 Half, bool Empty);

    private readonly JointBox[] _boxes;
    private readonly Vector3 _restMin;
    private readonly Vector3 _restMax;
    private readonly float _leastSum;
    private readonly float _greatestSum;

    private SkinBounds(JointBox[] boxes, Vector3 restMin, Vector3 restMax, float leastSum, float greatestSum, bool bounded)
    {
        _boxes = boxes;
        _restMin = restMin;
        _restMax = restMax;
        _leastSum = leastSum;
        _greatestSum = greatestSum;
        Bounded = bounded;
        foreach (var box in boxes) JointSpan = Math.Max(JointSpan, box.Joint + 1);
    }

    private static SkinBounds Unbounded { get; } = new([], default, default, 0f, 0f, bounded: false);

    /// <summary>Whether any palette can bound the primitive; false for the weights or joints described in the remarks.</summary>
    public bool Bounded { get; }

    /// <summary>One past the highest joint index the primitive's skinned vertices name.</summary>
    public int JointSpan { get; }

    /// <summary>The joints the primitive's skinned vertices name, each read for every pose.</summary>
    public int JointCount => _boxes.Length;

    /// <param name="vertices">The interleaved skinned stream: 12 vertex floats, four joint indices, four weights.</param>
    /// <param name="stride">Floats per vertex.</param>
    /// <param name="paletteLimit">Joint indices from here on are out of any palette's range.</param>
    public static SkinBounds Build(ReadOnlySpan<float> vertices, int stride, int paletteLimit)
    {
        const int JointsAt = 12;
        const int WeightsAt = 16;
        var slots = new Dictionary<int, int>();
        var min = new List<Vector3>();
        var max = new List<Vector3>();
        var restMin = new Vector3(float.PositiveInfinity);
        var restMax = new Vector3(float.NegativeInfinity);
        var leastSum = double.PositiveInfinity;
        var greatestSum = double.NegativeInfinity;
        for (var v = 0; v + stride <= vertices.Length; v += stride)
        {
            var position = new Vector3(vertices[v], vertices[v + 1], vertices[v + 2]);
            if (!float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(position.Z)) return Unbounded;
            var sum = 0.0;
            for (var k = 0; k < 4; k++)
            {
                var weight = vertices[v + WeightsAt + k];
                if (!float.IsFinite(weight) || weight < 0f) return Unbounded;
                sum += weight;
            }
            if (sum <= RestAtMost)
            {
                restMin = Vector3.Min(restMin, position);
                restMax = Vector3.Max(restMax, position);
            }
            if (sum <= SkinnedAbove) continue;
            leastSum = Math.Min(leastSum, sum);
            greatestSum = Math.Max(greatestSum, sum);
            for (var k = 0; k < 4; k++)
            {
                var index = vertices[v + JointsAt + k];
                // The shaders truncate the index; a whole number in range is the only one whose matrix is known.
                if (!(index >= 0f && index < paletteLimit) || index != MathF.Floor(index)) return Unbounded;
                if (!slots.TryGetValue((int)index, out var slot))
                {
                    slot = slots.Count;
                    slots.Add((int)index, slot);
                    min.Add(new Vector3(float.PositiveInfinity));
                    max.Add(new Vector3(float.NegativeInfinity));
                }
                // A joint named with weight zero adds nothing, as long as its matrix is finite.
                if (vertices[v + WeightsAt + k] == 0f) continue;
                min[slot] = Vector3.Min(min[slot], position);
                max[slot] = Vector3.Max(max[slot], position);
            }
        }
        var boxes = new JointBox[slots.Count];
        foreach (var (joint, slot) in slots)
        {
            var empty = !(min[slot].X <= max[slot].X);
            var center = empty ? Vector3.Zero : (min[slot] + max[slot]) * 0.5f;
            var half = empty ? Vector3.Zero : (max[slot] - min[slot]) * 0.5f;
            // |A|ᵀ·half + tolerance·(|A|ᵀ·reach + |t|), with the translation's share added when posing.
            boxes[slot] = new JointBox(joint, center, half + (Vector3.Abs(center) + half) * Tolerance, empty);
        }
        // Rounded outward, so the float sums hold the exact ones.
        return new SkinBounds(boxes, restMin, restMax,
            slots.Count == 0 ? 0f : MathF.BitDecrement((float)leastSum),
            slots.Count == 0 ? 0f : MathF.BitIncrement((float)greatestSum),
            bounded: true);
    }

    /// <summary>The box, in the instance's object space, holding every vertex the skinned shaders place under the
    /// palette slice at <paramref name="offset"/>; false where nothing bounds them.</summary>
    /// <param name="palette">The whole palette, as the shaders read it.</param>
    /// <remarks>Works on the matrices' rows as four-lane vectors; the fourth lane, the projective column the shaders
    /// drop, is carried along and ignored.</remarks>
    public bool TryPose(ReadOnlySpan<Matrix4x4> palette, int offset, out Vector3 min, out Vector3 max)
    {
        min = max = new Vector3(float.NaN);
        if (!Bounded || offset < 0 || offset > palette.Length - JointSpan) return false;
        var low = new Vector4(float.PositiveInfinity);
        var high = new Vector4(float.NegativeInfinity);
        // Finite rows add up to a finite sum; one that overflows only leaves the instance unbounded.
        var rows = Vector4.Zero;
        foreach (ref readonly var box in _boxes.AsSpan())
        {
            ref readonly var m = ref palette[offset + box.Joint];
            var (x, y, z, w) = (m.X, m.Y, m.Z, m.W);
            rows += x + y + z + w;
            if (box.Empty) continue;
            var center = w + x * box.Center.X + y * box.Center.Y + z * box.Center.Z;
            var spread = Vector4.Abs(x) * box.Half.X + Vector4.Abs(y) * box.Half.Y + Vector4.Abs(z) * box.Half.Z
                + Vector4.Abs(w) * Tolerance;
            low = Vector4.Min(low, center - spread);
            high = Vector4.Max(high, center + spread);
        }
        if (!(float.IsFinite(rows.X) && float.IsFinite(rows.Y) && float.IsFinite(rows.Z))) return false;
        var posedMin = new Vector3(low.X, low.Y, low.Z);
        var posedMax = new Vector3(high.X, high.Y, high.Z);
        if (posedMin.X <= posedMax.X)
        {
            // Unnormalised weights scale the blend about the origin, by any sum between the least and the greatest.
            (posedMin, posedMax) = (Vector3.Min(posedMin * _leastSum, posedMin * _greatestSum),
                Vector3.Max(posedMax * _leastSum, posedMax * _greatestSum));
        }
        posedMin = Vector3.Min(posedMin, _restMin);
        posedMax = Vector3.Max(posedMax, _restMax);
        if (!(float.IsFinite(posedMin.X) && float.IsFinite(posedMin.Y) && float.IsFinite(posedMin.Z)
            && float.IsFinite(posedMax.X) && float.IsFinite(posedMax.Y) && float.IsFinite(posedMax.Z))) return false;
        min = posedMin;
        max = posedMax;
        return true;
    }
}
