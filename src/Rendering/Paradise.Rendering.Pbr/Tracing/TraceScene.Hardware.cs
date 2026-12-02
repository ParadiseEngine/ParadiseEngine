using System.Numerics;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>Hardware acceleration structures over the same meshes and visible instances as the compute tracer,
/// for passes that trace with ray queries where the backend has them (<see cref="IRenderer.SupportsRayQuery"/>).</summary>
/// <remarks>Each traced mesh gets a bottom-level structure from the geometry its BVH was built from, and the
/// visible hierarchy a top-level one rebuilt whenever its instances change. Meshes the compute tracer leaves out
/// (empty, or too deep for its stack) are left out here too, so both tracers see one scene.</remarks>
internal sealed partial class TraceScene
{
    private readonly Dictionary<int, AccelerationStructureHandle> _bottomLevels = [];
    private readonly GraphBinding[] _hardwareBindings = new GraphBinding[1];
    private AccelerationStructureInstanceDesc[] _topLevelInstances = [];
    private AccelerationStructureHandle _topLevel;
    private uint _topLevelCapacity;
    private bool _topLevelStale;

    /// <summary>Lets tracing passes use the backend's acceleration structures; off, they use the compute tracer.</summary>
    internal bool HardwareEnabled { get; set; } = true;

    /// <summary>Whether ray queries can trace this frame's visible instances.</summary>
    public bool HasHardwareScene => HardwareEnabled && _topLevel.IsValid;

    /// <summary>The trace group rtaoRayQuery.slang declares: the visible instances' top-level structure.</summary>
    public ReadOnlySpan<GraphBinding> HardwareBindings()
    {
        _hardwareBindings[0] = GraphBinding.AccelerationStructure(0, _topLevel);
        return _hardwareBindings;
    }

    /// <summary>Creates the structures of meshes new since the last call and rebuilds the top level when the visible
    /// instances or their meshes changed.</summary>
    private void BuildHardware(bool visibleChanged)
    {
        if (!HardwareEnabled || !_renderer.SupportsRayQuery)
        {
            _topLevelStale |= visibleChanged;
            return;
        }
        var added = false;
        foreach (var (id, mesh) in _meshes)
        {
            if (!mesh.IsBuilt || mesh.Bounds.IsEmpty || _bottomLevels.ContainsKey(id)) continue;
            _bottomLevels.Add(id, CreateBottomLevel(mesh));
            added = true;
        }
        if (_topLevel.IsValid && !visibleChanged && !added && !_topLevelStale) return;
        _topLevelStale = false;

        var count = _visible.Sources.Count;
        if (!_topLevel.IsValid || (uint)count > _topLevelCapacity)
        {
            if (_topLevel.IsValid) _renderer.DestroyAccelerationStructure(_topLevel);
            _topLevelCapacity = (uint)Math.Max(16, count + count / 2);
            _topLevel = _renderer.CreateTopLevelAccelerationStructure("PbrTraceScene", _topLevelCapacity);
            _topLevelInstances = new AccelerationStructureInstanceDesc[_topLevelCapacity];
        }
        for (var i = 0; i < count; i++)
        {
            var source = _visible.Sources[i];
            _topLevelInstances[i] = new AccelerationStructureInstanceDesc(source.Model, (uint)i, _bottomLevels[source.TraceMesh]);
        }
        _renderer.BuildTopLevelAccelerationStructure(_topLevel, _topLevelInstances.AsSpan(0, count));
    }

    private AccelerationStructureHandle CreateBottomLevel(MeshGeometry mesh)
    {
        var indices = new uint[mesh.Triangles.Length * 3];
        for (var t = 0; t < mesh.Triangles.Length; t++)
        {
            indices[t * 3] = mesh.Triangles[t].V0;
            indices[t * 3 + 1] = mesh.Triangles[t].V1;
            indices[t * 3 + 2] = mesh.Triangles[t].V2;
        }
        // The packed vertices interleave a position and a normal, each a float4.
        var vertices = _renderer.CreateBufferWithData(new BufferDesc("PbrTraceBuildVertices", 0, BufferUsage.Storage),
            (ReadOnlySpan<Vector4>)mesh.Vertices);
        var indexBuffer = _renderer.CreateBufferWithData(new BufferDesc("PbrTraceBuildIndices", 0, BufferUsage.Storage),
            (ReadOnlySpan<uint>)indices);
        try
        {
            return _renderer.CreateBottomLevelAccelerationStructure(new BottomLevelAccelerationStructureDesc(
                "PbrTraceMesh", vertices, 0, 32, (uint)(mesh.Vertices.Length / 2), indexBuffer, 0, (uint)indices.Length, IndexFormat.Uint32));
        }
        finally
        {
            _renderer.DestroyBuffer(vertices);
            _renderer.DestroyBuffer(indexBuffer);
        }
    }

    private void ReleaseBottomLevel(int meshId)
    {
        if (_bottomLevels.Remove(meshId, out var bottom)) _renderer.DestroyAccelerationStructure(bottom);
    }

    private void DisposeHardware()
    {
        foreach (var bottom in _bottomLevels.Values) _renderer.DestroyAccelerationStructure(bottom);
        _bottomLevels.Clear();
        if (_topLevel.IsValid) _renderer.DestroyAccelerationStructure(_topLevel);
        _topLevel = default;
    }
}
