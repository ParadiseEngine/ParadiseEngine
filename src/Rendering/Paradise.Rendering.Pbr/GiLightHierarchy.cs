using System.Numerics;
using System.Runtime.InteropServices;

namespace Paradise.Rendering.Pbr;

/// <summary>One node of the probes' light tree, as <c>nextGiLight</c> (giLights.slang) reads its four <c>int2</c> words.</summary>
[StructLayout(LayoutKind.Sequential, Size = 32)]
internal struct GiLightNodeGpu
{
    public Vector3 MinBounds;

    /// <summary>The node to go on from when the box does not hold the point.</summary>
    public uint Escape;
    public Vector3 MaxBounds;

    /// <summary>A leaf's scene light slot, or <see cref="GiLightHierarchy.Branch"/>.</summary>
    public uint Light;
}

/// <summary>Conservatively selects lights for arbitrary world-space GI ray hits.</summary>
/// <remarks>Directionals and local lights with nonpositive range are unbounded in lighting.slang.
/// Each is a leaf whose box holds every point, ahead of the tree; finite local lights form a balanced BVH;
/// preorder escape links avoid a traversal stack. A walk names scene slots, in the tree's order.</remarks>
internal sealed class GiLightHierarchy
{
    /// <summary>The <c>int2</c> words a node takes in the buffer the shader reads.</summary>
    public const int WordsPerNode = 4;
    public const uint Branch = uint.MaxValue;
    private const int InitialLights = 64;

    private struct LightBounds
    {
        public Vector3 Min;
        public Vector3 Max;
        public Vector3 Centre;
        public uint Slot;
    }

    // Span.Sort with an IComparer struct boxes it and wraps a delegate on every call; the tree is
    // rebuilt every frame, so each axis keeps one comparison instead.
    private static readonly Comparison<LightBounds>[] s_byAxis = [ByAxis(0), ByAxis(1), ByAxis(2)];

    private static Comparison<LightBounds> ByAxis(int axis) => (x, y) =>
    {
        var comparison = x.Centre[axis].CompareTo(y.Centre[axis]);
        return comparison != 0 ? comparison : x.Slot.CompareTo(y.Slot);
    };

    private LightBounds[] _lights = new LightBounds[InitialLights];
    private GiLightNodeGpu[] _nodes = new GiLightNodeGpu[InitialLights * 2 - 1];
    private int _nodeCount;

    /// <summary>The nodes in use, in preorder.</summary>
    public ReadOnlySpan<GiLightNodeGpu> Nodes => _nodes.AsSpan(0, _nodeCount);

    /// <summary>The words <see cref="Upload"/> writes for the tree as it is.</summary>
    public int Words => _nodeCount * WordsPerNode;

    /// <summary>Writes the nodes in use to <paramref name="words"/>, a buffer of <c>int2</c>s, from
    /// <paramref name="firstWord"/> on, and where they are to <paramref name="tree"/>, a <c>GiLightTree</c>.</summary>
    public void Upload(IRenderer renderer, BufferHandle tree, BufferHandle words, int firstWord)
    {
        var header = new GiLightTreeGpu { NodeCount = (uint)_nodeCount, FirstWord = (uint)firstWord };
        renderer.UpdateBuffer<GiLightTreeGpu>(tree, 0, MemoryMarshal.CreateReadOnlySpan(ref header, 1));
        if (_nodeCount > 0) renderer.UpdateBuffer(words, (ulong)firstWord * 8, Nodes);
    }

    /// <summary>Rebuilds the tree from the first <paramref name="count"/> of <paramref name="lights"/>, at most
    /// <see cref="FrameUniformsGpu.MaxSceneLights"/>.</summary>
    public void Build(IReadOnlyList<PbrLight> lights, int count, bool spatialCulling = true)
    {
        if (count > _lights.Length)
        {
            var capacity = _lights.Length;
            while (capacity < count) capacity *= 2;
            _lights = new LightBounds[capacity];
            _nodes = new GiLightNodeGpu[capacity * 2 - 1];
        }
        _nodeCount = 0;
        var bounded = 0;
        for (var slot = 0; slot < count; slot++)
        {
            var light = lights[slot];
            // ToGpu clamps negative indirect energy to zero. Intensity and colour may be signed;
            // retain their contributions rather than assuming physically positive authored data.
            if (light.IndirectEnergy <= 0f || light.Intensity == 0f || light.Color == Vector3.Zero) continue;
            if (!spatialCulling || light.Type == PbrLightType.Directional || light.Range <= 0f || !float.IsFinite(light.Range)
                || !Finite(light.Position))
            {
                // Finite, for shader compilers that assume finite arithmetic.
                _nodes[_nodeCount] = new GiLightNodeGpu
                {
                    MinBounds = new Vector3(float.MinValue),
                    MaxBounds = new Vector3(float.MaxValue),
                    Escape = (uint)++_nodeCount,
                    Light = (uint)slot,
                };
                continue;
            }

            var min = light.Position - new Vector3(light.Range);
            var max = light.Position + new Vector3(light.Range);
            // Round outward: a float subtraction used for a bound must not reject a point whose
            // independently rounded shader distance is still inside the light's range.
            _lights[bounded++] = new LightBounds
            {
                Min = new Vector3(MathF.BitDecrement(min.X), MathF.BitDecrement(min.Y), MathF.BitDecrement(min.Z)),
                Max = new Vector3(MathF.BitIncrement(max.X), MathF.BitIncrement(max.Y), MathF.BitIncrement(max.Z)),
                Centre = light.Position,
                Slot = (uint)slot,
            };
        }
        if (bounded > 0) BuildNode(_lights.AsSpan(0, bounded));
    }

    private void BuildNode(Span<LightBounds> lights)
    {
        var index = _nodeCount++;
        var min = lights[0].Min;
        var max = lights[0].Max;
        var centreMin = lights[0].Centre;
        var centreMax = centreMin;
        foreach (var light in lights[1..])
        {
            min = Vector3.Min(min, light.Min);
            max = Vector3.Max(max, light.Max);
            centreMin = Vector3.Min(centreMin, light.Centre);
            centreMax = Vector3.Max(centreMax, light.Centre);
        }
        if (lights.Length > 1)
        {
            var extent = centreMax - centreMin;
            var axis = extent.X >= extent.Y && extent.X >= extent.Z ? 0 : extent.Y >= extent.Z ? 1 : 2;
            lights.Sort(s_byAxis[axis]);
            var middle = lights.Length / 2;
            BuildNode(lights[..middle]);
            BuildNode(lights[middle..]);
        }
        _nodes[index] = new GiLightNodeGpu
        {
            MinBounds = min,
            MaxBounds = max,
            Escape = (uint)_nodeCount,
            Light = lights.Length == 1 ? lights[0].Slot : Branch,
        };
    }

    /// <summary>The CPU twin of a walk with <c>nextGiLight</c>: fills <paramref name="slots"/> with the lights it finds,
    /// in the order it finds them.</summary>
    /// <returns>The number of nodes inspected.</returns>
    public int Query(Vector3 position, List<int> slots)
    {
        slots.Clear();
        var index = 0;
        var visited = 0;
        while (index < _nodeCount)
        {
            ref readonly var node = ref _nodes[index];
            visited++;
            if (position.X < node.MinBounds.X || position.Y < node.MinBounds.Y || position.Z < node.MinBounds.Z
                || position.X > node.MaxBounds.X || position.Y > node.MaxBounds.Y || position.Z > node.MaxBounds.Z)
            {
                index = (int)node.Escape;
                continue;
            }
            if (node.Light != Branch) slots.Add((int)node.Light);
            index++;
        }
        return visited;
    }

    private static bool Finite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
}
