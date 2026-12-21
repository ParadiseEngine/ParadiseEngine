using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;
using Paradise.Geometry;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr;

/// <summary>Mirror of bvh.slang <c>TraceInstance</c> (144 B).</summary>
[StructLayout(LayoutKind.Sequential, Size = 144)]
public struct TraceInstanceGpu
{
    public Matrix4x4 WorldToObject;
    public Matrix4x4 NormalMatrix;
    public uint RootNode;
    public uint Material;
    public uint Flags;
    private uint _pad;
}

/// <summary>Mirror of bvh.slang <c>TraceMaterial</c> (32 B), two elements of <c>traceVertices</c> past
/// <c>TraceUniforms.materialBase</c>.</summary>
[StructLayout(LayoutKind.Sequential, Size = 32)]
public struct TraceMaterialGpu
{
    public Vector4 BaseColor;
    public Vector4 Emissive;
}

/// <summary>Mirror of bvh.slang <c>TraceUniforms</c> (16 B).</summary>
[StructLayout(LayoutKind.Sequential, Size = 16)]
public struct TraceUniformsGpu
{
    public uint TlasRoot;
    public uint InstanceCount;
    public uint MaterialBase;
    private uint _pad1;
}

/// <summary>One triangle of the merged trace geometry: three absolute vertex indices.</summary>
[StructLayout(LayoutKind.Sequential, Size = 16)]
public struct TraceTriangleGpu
{
    public uint V0;
    public uint V1;
    public uint V2;
    private uint _pad;
}

/// <summary>Merges primitive BVHs and geometry into buffers used by the compute tracer.</summary>
/// <remarks>WebGPU lacks bindless buffers, so upload rebases nodes, triangles and vertices to
/// absolute merged indices. GI and AO share these meshes; differing participating sets append
/// separate instance hierarchies whose leaf order indexes their own instance table.</remarks>
internal sealed partial class TraceScene : IDisposable
{
    private const int NodeSize = 96;
    private static readonly int InstanceSize = Unsafe.SizeOf<TraceInstanceGpu>();
    // Vertex buffer elements (float4) a material takes.
    private static readonly int MaterialElements = Unsafe.SizeOf<TraceMaterialGpu>() / 16;

    /// <summary>Checks the tracer's buffers in a program that includes <c>Common/bvh.slang</c>.</summary>
    public static void ValidateLayout(ShaderProgramDesc program)
    {
        var node = default(BvhNode);
        ShaderMirror.Storage(program, "traceNodes", ref node)
            .Field("origin", ref node.Origin)
            .Field("exponents", ref node.Exponents)
            .Field("childBase", ref node.ChildBase)
            .Field("leafBase", ref node.LeafBase)
            .Padding("pad0")
            .Padding("pad1")
            .Field("meta", ref node.Meta)
            .Field("loXY", ref node.LoXY)
            .Field("hiXY", ref node.HiXY)
            .Field("loZ", ref node.LoZ)
            .Field("hiZ", ref node.HiZ)
            .End();

        var instance = default(TraceInstanceGpu);
        ShaderMirror.Storage(program, "traceInstances", ref instance)
            .Field("worldToObject", ref instance.WorldToObject)
            .Field("normalMatrix", ref instance.NormalMatrix)
            .Field("rootNode", ref instance.RootNode)
            .Field("material", ref instance.Material)
            .Field("flags", ref instance.Flags)
            .Padding("pad")
            .End();

        var uniforms = default(TraceUniformsGpu);
        ShaderMirror.Uniform(program, "trace", ref uniforms)
            .Field("tlasRoot", ref uniforms.TlasRoot)
            .Field("instanceCount", ref uniforms.InstanceCount)
            .Field("materialBase", ref uniforms.MaterialBase)
            .Padding("pad1")
            .End();
    }

    /// <summary>Triangles of finished builds one frame joins, beyond its first: the bound on what a frame copies into
    /// the merged geometry and uploads while meshes join.</summary>
    internal const int JoinTrianglesPerFrame = 1 << 18;

    /// <summary>Time one frame spends joining finished builds, beyond its first: they stop once it is spent.</summary>
    internal const double JoinMillisecondsPerFrame = 1.0;

    // The material slot of instances whose material was released while the hierarchy holding them is still traced.
    private const int ReleasedMaterial = -1;

    private static readonly IComparer<TraceMeshBuild> s_byMesh =
        Comparer<TraceMeshBuild>.Create(static (a, b) => a.MeshId.CompareTo(b.MeshId));

    private readonly IRenderer _renderer;
    private readonly ILogger _log;
    private readonly List<BvhNode> _meshNodes = [];
    private readonly List<TraceTriangleGpu> _triangles = [];
    private readonly List<Vector4> _vertices = [];
    private readonly Dictionary<int, MeshGeometry> _meshes = [];
    private readonly TraceMeshBuilds _builds;
    // One worker: a frame queues at most one rebuild per hierarchy, and applies only the newest.
    private readonly TraceBuilds<TraceHierarchyBuild> _hierarchyBuilds = new(1);
    private readonly List<TraceHierarchyBuild> _finishedHierarchies = [];
    // Finished builds taken from the workers and not yet joined, in mesh order.
    private readonly List<TraceMeshBuild> _joinable = [];
    private int _nextMeshId;
    // BuildFrame calls so far: what MeshGeometry.JoinedFrame compares with.
    private long _frame;
    private bool _buildsStarted;
    // Of meshes whose build has not joined yet: what the merged buffers will grow by.
    private int _buildingTriangles;
    private int _buildingVertices;
    private int _uploadedNodes;
    private int _uploadedTriangles;
    private int _uploadedVertices;
    private readonly Hierarchy _visible;
    private readonly Hierarchy _gi;
    private readonly GraphBinding[] _visibleBindings = new GraphBinding[5];
    private readonly GraphBinding[] _giBindings = new GraphBinding[5];
    private readonly List<Aabb> _instanceBounds = [];
    private readonly Dictionary<int, int> _materialSlots = [];
    private readonly List<int> _materialIds = [];
    private TraceMaterialGpu[] _materials = [];
    // A mesh left the merged geometry: merge the others again.
    private bool _geometryDirty;
    // The merged mesh nodes moved or grew since the instance hierarchies were built over them.
    private bool _layoutChanged = true;
    // The merged mesh nodes were laid out again, which moves meshes an instance hierarchy points at.
    private bool _layoutMoved;
    private bool _separateGi;
    // The GI instances' bounds whose meshes are still building, which GiHierarchy may not have gathered.
    private Aabb _giPendingBounds = Aabb.Empty;
    // The GI instances that joined since the scene last had nothing GI traces left building.
    private Aabb _giJoinedWindow = Aabb.Empty;
    // A frame has traced GI geometry with nothing of it left building: what joins after that streams into a scene
    // the probes have settled against, and before it, into one they never saw whole.
    private bool _giTracedWhole;

    /// <summary>One uploaded mesh: its source until its hierarchy is built and joins, then its hierarchy.</summary>
    /// <remarks>Building waits for the first frame that traces (or <see cref="StartBuilds"/>) because most hosts
    /// never trace: an upload keeps positions, normals and indices (24 B per vertex, 12 B per triangle) and pays for
    /// no hierarchy at all.</remarks>
    private sealed class MeshGeometry(Vector3[] positions, Vector3[] normals, uint[] indices, Aabb sourceBounds)
    {
        public uint RootNode;
        public Vector3[]? Positions = positions;
        public Vector3[]? Normals = normals;
        public uint[]? Indices = indices;
        public TraceMeshBuild? Build;
        // The triangles' bounds, which the hierarchy will have: a mesh still building fits the probe volume already.
        public readonly Aabb SourceBounds = sourceBounds;
        public BvhNode[] Nodes = [];
        public TraceTriangleGpu[] Triangles = [];
        public Vector4[] Vertices = [];
        public Aabb Bounds = Aabb.Empty;
        // The frame whose join took the mesh in; -1 for one the load-time call joined, which no probe saw missing.
        public long JoinedFrame = -1;

        public bool IsBuilt => Positions is null;
    }

    private sealed class Hierarchy(IRenderer renderer, string name)
    {
        public readonly List<TraceInstanceSource> Sources = [];
        public readonly List<TraceInstanceSource> PreviousSources = [];
        public readonly List<TraceInstanceGpu> Instances = [];
        public BvhNode[] Nodes = [];
        public Aabb Bounds = Aabb.Empty;
        // Instances of meshes still building, which this frame's hierarchy leaves out.
        public Aabb PendingBounds = Aabb.Empty;
        // Instances of meshes that joined this frame: traced now, missing from every earlier frame.
        public Aabb JoinedBounds = Aabb.Empty;
        public uint Root;
        // Per instance, in leaf order: its material, which a frame maps to its slot again (see RemapMaterials).
        public readonly List<int> MaterialIds = [];
        // The rebuild running on a worker while meshes join; this hierarchy is traced as it is until it finishes.
        public TraceHierarchyBuild? InFlight;
        // That rebuild, finished and taken from the worker: the frame applies it.
        public TraceHierarchyBuild? Ready;
        // Instances that joined since the applied hierarchy's instances were gathered, which its bounds miss, and
        // those that joined since the rebuild in flight was queued, which its bounds will miss.
        public Aabb Unapplied = Aabb.Empty;
        public Aabb SinceQueued = Aabb.Empty;
        public BufferHandle InstanceBuffer;
        public int InstanceCapacity;
        // The material base its uniforms hold: they are uploaded again when the vertex buffer moves the materials.
        public uint MaterialBase = uint.MaxValue;
        public readonly BufferHandle UniformBuffer = renderer.CreateBuffer(new BufferDesc(
            name, (ulong)Unsafe.SizeOf<TraceUniformsGpu>(), BufferUsage.Uniform | BufferUsage.CopyDst));
    }


    private BufferHandle _nodeBuffer;
    private BufferHandle _triangleBuffer;
    // The merged vertices, then the frame's material table from element _vertexCapacity on.
    private BufferHandle _vertexBuffer;
    private int _nodeCapacity;
    private int _triangleCapacity;
    private int _vertexCapacity;
    private int _materialCapacity;

    /// <param name="renderer">Where the merged geometry is uploaded.</param>
    /// <param name="log">Where a mesh left out of tracing is reported.</param>
    /// <param name="buildWorkers">Worker tasks that build hierarchies; zero for every core but one.</param>
    public TraceScene(IRenderer renderer, ILogger log, int buildWorkers = 0)
    {
        _renderer = renderer;
        _log = log;
        _builds = new TraceMeshBuilds(buildWorkers > 0 ? buildWorkers : TraceMeshBuilds.DefaultWorkers);
        _visible = new Hierarchy(renderer, "PbrTraceUniforms");
        _gi = new Hierarchy(renderer, "PbrGiTraceUniforms");
    }

    /// <summary>Live uploaded meshes; released identifiers are never reused.</summary>
    public int MeshCount => _meshes.Count;

    /// <summary>Meshes whose hierarchy has been built and joined the merged geometry.</summary>
    public int BuiltMeshCount
    {
        get
        {
            var built = 0;
            foreach (var mesh in _meshes.Values)
                if (mesh.IsBuilt) built++;
            return built;
        }
    }

    /// <summary>Instances in the current frame's hierarchy. Zero means every ray misses.</summary>
    public int InstanceCount => _visible.Instances.Count;

    public int GiInstanceCount => GiHierarchy.Instances.Count;
    public uint TlasRoot => _visible.Root;

    private Hierarchy GiHierarchy => _separateGi ? _gi : _visible;

    /// <summary>Meshes whose hierarchy is queued or building on a worker.</summary>
    public int PendingMeshCount => _builds.Outstanding;

    /// <summary>Triangles one frame joins beyond its first mesh; <see cref="JoinTrianglesPerFrame"/> but in tests.</summary>
    internal int JoinTriangleBudget { get; set; } = JoinTrianglesPerFrame;

    /// <summary>Milliseconds one frame joins for beyond its first mesh; <see cref="JoinMillisecondsPerFrame"/> but in tests.</summary>
    internal double JoinTimeBudget { get; set; } = JoinMillisecondsPerFrame;

    /// <summary>Instance hierarchy rebuilds queued or running on the worker.</summary>
    internal int PendingHierarchyCount => _hierarchyBuilds.Outstanding;

    /// <summary>Returns once no instance hierarchy rebuild is queued or running, so a test knows the next frame applies it.</summary>
    internal void WaitForHierarchiesForTest() => _hierarchyBuilds.RunToCompletion();

    /// <summary>Runs where each build runs, before it starts: a test holds builds in flight with it.</summary>
    internal Action<TraceMeshBuild>? BeforeBuildForTest { get; set; }

    /// <summary>Which finished builds a frame may join, by mesh id: a test forces the order meshes join in, and the
    /// frames they join over, with it, without holding a worker. A build it refuses waits for a later frame.</summary>
    internal Func<int, bool>? CanJoinForTest { get; set; }

    /// <summary>Returns once no build is queued or running, joining none, so a test knows the next frame joins them.</summary>
    internal void WaitForBuildsForTest() => _builds.RunToCompletion();

    /// <summary>Returns once every build worker has exited, after <see cref="Dispose"/> too.</summary>
    internal void WaitForWorkersForTest() => _builds.WaitForWorkers();

    /// <summary>World bounds of GI geometry, instances of meshes still building included; empty when there are no
    /// participating instances.</summary>
    public Aabb SceneBounds => Aabb.Union(Aabb.Union(GiHierarchy.Bounds, _giPendingBounds), GiHierarchy.Unapplied);

    /// <summary>World bounds of the GI instances whose meshes joined after a frame had traced the GI geometry whole,
    /// set in the first frame that traces all of them with nothing GI traces left building and held until
    /// <see cref="TakeJoinedGiBounds"/>; empty otherwise. Meshes that join before any such frame set
    /// <see cref="GiStartOver"/> instead.</summary>
    /// <remarks>Probes are traced, relocated and classified against the part of the scene that has joined, and a probe
    /// relocated against a partial scene keeps its offset once the rest joins (#540); the probe volume resets the
    /// probes whose rays reach these bounds so that state lasts no longer than the joining does. Each mesh as it joins
    /// would not do: the probes would only be relocated against a scene still partial again.</remarks>
    public Aabb JoinedGiBounds { get; private set; } = Aabb.Empty;

    /// <summary>Returns <see cref="JoinedGiBounds"/> and clears it: the probe volume calls it once it has a volume to
    /// invalidate.</summary>
    public Aabb TakeJoinedGiBounds()
    {
        var bounds = JoinedGiBounds;
        JoinedGiBounds = Aabb.Empty;
        return bounds;
    }

    /// <summary>Set in the first frame that traces the whole of the GI geometry, when its meshes joined over earlier
    /// frames, and held until <see cref="TakeGiStartOver"/>: the probes never saw this scene whole, so they start over
    /// against it as they do at load (#548).</summary>
    /// <remarks>Which meshes had joined in each earlier frame depends on the machine's timing. Probes relocate and
    /// classify by the rays of their frame, and an inactive probe stays inactive until reset, so any state carried
    /// from those frames, inside the joined bounds or out, would make the converged image depend on that timing. The
    /// load-time call joins everything before the first frame and never sets it.</remarks>
    public bool GiStartOver { get; private set; }

    /// <summary>Returns <see cref="GiStartOver"/> and clears it, with <see cref="JoinedGiBounds"/>, which a start
    /// over covers.</summary>
    public bool TakeGiStartOver()
    {
        var startOver = GiStartOver;
        GiStartOver = false;
        if (startOver) JoinedGiBounds = Aabb.Empty;
        return startOver;
    }

    /// <summary>Registers an interleaved vertex stream (position in floats 0..2, normal in 3..5 of each
    /// <paramref name="stride"/>-float vertex) for tracing and returns the mesh id a
    /// <see cref="PbrPrimitive"/> carries. Its hierarchy is built on a worker once builds have started (the first
    /// frame that traces, or <see cref="StartBuilds"/>) and joins a frame after; a mesh the shader walk could not
    /// hold is logged then and renders without taking part in tracing.</summary>
    public int AddMesh(ReadOnlySpan<float> vertices, int stride, ReadOnlySpan<uint> indices)
    {
        if (stride < 6)
            throw new ArgumentException($"A traced vertex needs a position and a normal: stride {stride} holds fewer than six floats.", nameof(stride));
        if (vertices.Length % stride != 0)
            throw new ArgumentException($"{vertices.Length} floats do not divide into {stride}-float vertices.", nameof(vertices));
        var vertexCount = vertices.Length / stride;
        // Validated now, though the hierarchy waits: a malformed upload must fail at upload, not in
        // the first frame that happens to trace.
        if (indices.Length % 3 != 0)
            throw new ArgumentException($"Index count {indices.Length} is not a multiple of three.", nameof(indices));
        for (var i = 0; i < indices.Length; i++)
        {
            if (indices[i] >= (uint)vertexCount)
                throw new ArgumentException($"Index {indices[i]} at {i} is outside {vertexCount} positions.", nameof(indices));
        }

        var positions = new Vector3[vertexCount];
        var normals = new Vector3[vertexCount];
        for (var v = 0; v < vertexCount; v++)
        {
            var at = v * stride;
            positions[v] = new Vector3(vertices[at], vertices[at + 1], vertices[at + 2]);
            var n = new Vector3(vertices[at + 3], vertices[at + 4], vertices[at + 5]);
            normals[v] = n.LengthSquared() > 1e-12f ? Vector3.Normalize(n) : Vector3.UnitY;
        }

        var sourceBounds = Aabb.Empty;
        foreach (var index in indices) sourceBounds.Include(positions[index]);

        var id = _nextMeshId;
        _nextMeshId = checked(id + 1);
        var mesh = new MeshGeometry(positions, normals, indices.ToArray(), sourceBounds);
        _meshes.Add(id, mesh);
        if (_buildsStarted) Schedule(id, mesh);
        return id;
    }

    /// <summary>Starts building every mesh's hierarchy on workers, and each mesh added from now on as it is added.
    /// The first frame that traces calls it; a host that knows it will trace may call it earlier.</summary>
    public void StartBuilds()
    {
        if (_buildsStarted) return;
        _buildsStarted = true;
        foreach (var (id, mesh) in _meshes)
            if (!mesh.IsBuilt && mesh.Build is null) Schedule(id, mesh);
    }

    /// <summary>Builds every mesh's hierarchy now, on this thread and the workers, joins them all and uploads the
    /// merged geometry, so the next frame that traces sees the whole scene and copies nothing.</summary>
    public void CompleteBuilds()
    {
        StartBuilds();
        _builds.RunToCompletion();
        Join(int.MaxValue, double.PositiveInfinity, frame: -1);
        // The next frame builds the instance hierarchies over everything, on its own thread, as one that follows
        // no join does.
        CancelHierarchies();
        if (_geometryDirty) MergeGeometry();
        // The instance hierarchies follow the meshes in the node buffer; room for them spares the next frame
        // replacing the buffer and uploading every mesh's nodes again.
        UploadGeometry(Math.Max(_visible.Nodes.Length + _gi.Nodes.Length, _meshNodes.Count / 8), _materialIds.Count);
    }

    private void Schedule(int id, MeshGeometry mesh)
    {
        var build = new TraceMeshBuild(id, mesh.Positions!, mesh.Normals!, mesh.Indices!) { BeforeBuildForTest = BeforeBuildForTest };
        mesh.Build = build;
        _buildingTriangles += build.TriangleCount;
        _buildingVertices += build.VertexCount;
        _builds.Enqueue(build);
    }

    /// <summary>Joins finished builds in mesh order: the first, then more while <paramref name="triangleBudget"/> and
    /// <paramref name="milliseconds"/> last; a frame overruns the time by at most one mesh's copy. The rest wait for the
    /// next frame. Returns whether any joined.</summary>
    /// <remarks>The merged arrays grow as lists do rather than reserving room for every mesh still building at once:
    /// that reservation took 13 ms in one frame of the benchmark scene.</remarks>
    /// <remarks>The one point where workers' results reach the frame thread's state. A build whose mesh was
    /// released meanwhile is dropped.</remarks>
    private bool Join(int triangleBudget, double milliseconds, long frame)
    {
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        _builds.TakeFinished(_joinable);
        if (_joinable.Count == 0) return false;
        _joinable.Sort(s_byMesh);
        var kept = 0;
        var triangles = 0;
        var spent = false;
        ExceptionDispatchInfo? error = null;
        for (var i = 0; i < _joinable.Count; i++)
        {
            var build = _joinable[i];
            // A build whose mesh was released meanwhile is dropped.
            if (!_meshes.TryGetValue(build.MeshId, out var mesh) || mesh.Build != build) continue;
            if (!spent && triangles > 0 && (triangles + build.TriangleCount > triangleBudget
                || System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds >= milliseconds)) spent = true;
            if (spent || CanJoinForTest is { } canJoin && !canJoin(build.MeshId))
            {
                _joinable[kept++] = build;
                continue;
            }
            triangles += Math.Max(build.TriangleCount, 1);
            error ??= Join(mesh, build, frame);
        }
        _joinable.RemoveRange(kept, _joinable.Count - kept);
        error?.Throw();
        return triangles > 0;
    }

    private ExceptionDispatchInfo? Join(MeshGeometry mesh, TraceMeshBuild build, long frame)
    {
        mesh.Build = null;
        mesh.JoinedFrame = frame;
        mesh.Positions = null;
        mesh.Normals = null;
        mesh.Indices = null;
        _buildingTriangles -= build.TriangleCount;
        _buildingVertices -= build.VertexCount;
        // A mesh whose build failed is left out, as one too deep is: empty bounds keep its instances out of every
        // hierarchy.
        if (build.Error is { } error) return error;
        // The shader walk has a fixed stack; a hierarchy it cannot hold would drop children and
        // miss occluders by direction, so the mesh is left out of tracing rather than traced wrong.
        if (build.RequiredStackDepth > BvhTraversal.StackDepth)
        {
            LogUntraceableMesh(_log, build.TriangleCount, build.Height, build.RequiredStackDepth, BvhTraversal.StackDepth);
            return null;
        }
        mesh.Nodes = build.Nodes;
        mesh.Triangles = build.Triangles;
        mesh.Vertices = build.Vertices;
        mesh.Bounds = build.Bounds;
        // After a release the next merge lays every joined mesh out again, this one included.
        if (!_geometryDirty) Append(mesh);
        return null;
    }

    /// <summary>Reclaims one mesh. A mesh that had joined is merged out with the next trace frame; one still
    /// building is dropped where it is.</summary>
    public bool RemoveMesh(int meshId)
    {
        if (!_meshes.Remove(meshId, out var mesh)) return false;
        if (!mesh.IsBuilt)
        {
            if (mesh.Build is { } build)
            {
                build.Cancel();
                _buildingTriangles -= build.TriangleCount;
                _buildingVertices -= build.VertexCount;
            }
            return true;
        }
        ReleaseBottomLevel(meshId);
        _meshNodes.Clear();
        _triangles.Clear();
        _vertices.Clear();
        _meshNodes.TrimExcess();
        _triangles.TrimExcess();
        _vertices.TrimExcess();
        // Retired geometry must free its GPU storage even while tracing stays disabled.
        ReleaseBuffer(ref _nodeBuffer, ref _nodeCapacity);
        ReleaseBuffer(ref _triangleBuffer, ref _triangleCapacity);
        ReleaseBuffer(ref _vertexBuffer, ref _vertexCapacity);
        _materialCapacity = 0;
        _geometryDirty = true;
        return true;
    }

    private void MergeGeometry()
    {
        _meshNodes.Clear();
        _triangles.Clear();
        _vertices.Clear();
        _uploadedNodes = 0;
        _uploadedTriangles = 0;
        _uploadedVertices = 0;
        foreach (var mesh in _meshes.Values)
            if (mesh.IsBuilt) Append(mesh);
        _geometryDirty = false;
        _layoutChanged = true;
        _layoutMoved = true;
    }

    /// <summary>Lays a joined mesh out after the merged geometry, rebased to its place there.</summary>
    private void Append(MeshGeometry mesh)
    {
        mesh.RootNode = (uint)_meshNodes.Count;
        var triangleBase = (uint)_triangles.Count;
        var vertexBase = (uint)(_vertices.Count / 2);
        var nodes = Extend(_meshNodes, mesh.Nodes.Length);
        for (var i = 0; i < nodes.Length; i++)
        {
            var node = mesh.Nodes[i];
            node.ChildBase += mesh.RootNode;
            node.LeafBase += triangleBase;
            nodes[i] = node;
        }
        var triangles = Extend(_triangles, mesh.Triangles.Length);
        for (var i = 0; i < triangles.Length; i++)
        {
            var triangle = mesh.Triangles[i];
            triangle.V0 += vertexBase;
            triangle.V1 += vertexBase;
            triangle.V2 += vertexBase;
            triangles[i] = triangle;
        }
        mesh.Vertices.CopyTo(Extend(_vertices, mesh.Vertices.Length));
        _layoutChanged = true;
    }

    private static Span<T> Extend<T>(List<T> list, int count)
    {
        var start = list.Count;
        CollectionsMarshal.SetCount(list, start + count);
        return CollectionsMarshal.AsSpan(list).Slice(start, count);
    }

    private void ReleaseBuffer(ref BufferHandle buffer, ref int capacity)
    {
        if (buffer.IsValid) _renderer.DestroyBuffer(buffer);
        buffer = default;
        capacity = 0;
    }

    /// <summary>Join the meshes whose hierarchy is ready, gather the frame's participating instances, build the
    /// hierarchy over them, and upload whatever changed. Call before features set up; they bind through
    /// <see cref="Bindings"/>.</summary>
    /// <remarks>The first call starts every mesh's build (<see cref="StartBuilds"/>). Until a mesh's build joins,
    /// its instances are left out: they occlude nothing and bounce nothing, while the probe volume is already
    /// fitted to them (<see cref="SceneBounds"/>).</remarks>
    /// <param name="gpuInstances">Instances the GPU-driven path draws, which ray-traced AO traces at level 0.</param>
    public void BuildFrame(List<FrameDraw> opaque,
        MaterialResourceCache materials, PbrScene? scene = null, bool rayTracedAo = true, bool globalIllumination = true,
        List<PbrInstance>? gpuInstances = null)
    {
        StartBuilds();
        _frame++;
        var joined = Join(JoinTriangleBudget, JoinTimeBudget, _frame);
        if (_geometryDirty) MergeGeometry();
        _materialSlots.Clear();
        _materialIds.Clear();
        _visible.Sources.Clear();
        _visible.PendingBounds = Aabb.Empty;
        _visible.JoinedBounds = Aabb.Empty;
        if (rayTracedAo)
        {
            foreach (var (instance, primitive, _) in opaque)
                AddInstance(_visible, instance, primitive);
            if (gpuInstances is not null)
                foreach (var instance in gpuInstances)
                    foreach (var primitive in instance.Mesh.Primitives)
                        AddInstance(_visible, instance, primitive);
        }

        _gi.Sources.Clear();
        _gi.PendingBounds = Aabb.Empty;
        _gi.JoinedBounds = Aabb.Empty;
        if (scene is null || !globalIllumination)
        {
            _gi.Sources.AddRange(_visible.Sources);
            _gi.PendingBounds = _visible.PendingBounds;
            _gi.JoinedBounds = _visible.JoinedBounds;
        }
        else
        {
            if (scene.GiGeometry.IncludeSceneInstances)
                GatherGi(scene.Instances, materials);
            GatherGi(scene.GiGeometry.Instances, materials);
        }
        _giPendingBounds = _gi.PendingBounds;

        var wasSeparate = _separateGi;
        _separateGi = !CollectionsMarshal.AsSpan(_gi.Sources)
            .SequenceEqual(CollectionsMarshal.AsSpan(_visible.Sources));
        var visibleSourcesChanged = _layoutChanged || SourcesChanged(_visible);
        bool visibleChanged, giChanged;
        // While meshes join, a frame's instances change each time some do, and rebuilding a hierarchy over all of
        // them costs as much as the join's whole share of the frame; so it is rebuilt on a worker and the last one
        // applied is traced until then. A frame that lays the meshes out again cannot keep it.
        if (!_layoutMoved && (joined || _joinable.Count > 0 || _builds.Outstanding > 0
            || _visible.InFlight is not null || _gi.InFlight is not null || _visible.Ready is not null || _gi.Ready is not null))
        {
            TakeHierarchies();
            visibleChanged = Defer(_visible, 0, (uint)_meshNodes.Count, materials);
            giChanged = _separateGi && Defer(_gi, 1, (uint)(_meshNodes.Count + _visible.Nodes.Length), materials);
        }
        else
        {
            CancelHierarchies();
            visibleChanged = visibleSourcesChanged;
            if (visibleChanged) BuildHierarchy(_visible, (uint)_meshNodes.Count);
            // A changed visible hierarchy can move the GI hierarchy's node range in the shared buffer.
            giChanged = _separateGi && (visibleChanged || !wasSeparate || SourcesChanged(_gi));
            if (giChanged) BuildHierarchy(_gi, (uint)(_meshNodes.Count + _visible.Nodes.Length));
        }
        _layoutChanged = false;
        _layoutMoved = false;

        _giJoinedWindow.Include(_gi.JoinedBounds);
        if (_giPendingBounds.IsEmpty && GiHierarchy.Unapplied.IsEmpty)
        {
            // Kept until the probe volume takes it: a frame without GI, or without a volume, must not lose it.
            if (!_giJoinedWindow.IsEmpty)
            {
                if (_giTracedWhole) JoinedGiBounds = Aabb.Union(JoinedGiBounds, _giJoinedWindow);
                else GiStartOver = true;
                _giJoinedWindow = Aabb.Empty;
            }
            if (GiHierarchy.Instances.Count > 0) _giTracedWhole = true;
        }

        if (_materials.Length < _materialIds.Count) _materials = new TraceMaterialGpu[_materialIds.Count];
        for (var m = 0; m < _materialIds.Count; m++)
        {
            if (_materialIds[m] == ReleasedMaterial)
            {
                _materials[m] = default;
                continue;
            }
            var surface = materials.GetTraceSurface(_materialIds[m]);
            _materials[m] = new TraceMaterialGpu
            {
                BaseColor = new Vector4(surface.BaseColor.X, surface.BaseColor.Y, surface.BaseColor.Z, surface.Metallic),
                Emissive = new Vector4(surface.Emissive, 0f),
            };
        }

        Upload(_materialIds.Count, visibleChanged, giChanged);
        if (rayTracedAo) BuildHardware(visibleSourcesChanged);
    }

    private static bool SourcesChanged(Hierarchy hierarchy) => !CollectionsMarshal.AsSpan(hierarchy.Sources)
        .SequenceEqual(CollectionsMarshal.AsSpan(hierarchy.PreviousSources));

    // Optimised from the first call: every frame runs these once per instance, and tiered compilation would leave the
    // frames meshes join in (often a process's first frames) on unoptimised code, at several times the cost (#540).
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void GatherGi(List<PbrInstance> instances, MaterialResourceCache materials)
    {
        foreach (var instance in instances)
        {
            foreach (var primitive in (instance.GiMesh ?? instance.Mesh).Primitives)
            {
                if (!materials.IsBlend(primitive.MaterialId))
                    AddInstance(_gi, instance, primitive);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void AddInstance(Hierarchy hierarchy, PbrInstance instance, PbrPrimitive primitive)
    {
        if (primitive.TraceMesh < 0 || instance.GiMode != PbrGiMode.Static) return;
        if (!_meshes.TryGetValue(primitive.TraceMesh, out var mesh))
            throw new ArgumentException($"Trace mesh {primitive.TraceMesh} is not live.", nameof(primitive));
        // Empty bounds transform into NaN, while a singular model cannot take a ray into object space.
        if ((mesh.IsBuilt ? mesh.Bounds : mesh.SourceBounds).IsEmpty || !Matrix4x4.Invert(instance.Model, out _)) return;
        if (!mesh.IsBuilt)
        {
            hierarchy.PendingBounds.Include(Aabb.Transform(mesh.SourceBounds, instance.Model));
            return;
        }
        if (mesh.JoinedFrame == _frame) hierarchy.JoinedBounds.Include(Aabb.Transform(mesh.Bounds, instance.Model));
        var materialSlot = MaterialSlot(primitive.MaterialId);
        // Dense slots keep storage bounded by live traced materials; capturing the slot also
        // invalidates cached instance metadata when another participant changes the mapping.
        hierarchy.Sources.Add(new TraceInstanceSource(instance.Model, primitive.TraceMesh, primitive.MaterialId, materialSlot));
    }

    private void BuildHierarchy(Hierarchy hierarchy, uint nodeBase)
    {
        _instanceBounds.Clear();
        foreach (var source in hierarchy.Sources)
            _instanceBounds.Add(Aabb.Transform(_meshes[source.TraceMesh].Bounds, source.Model));
        var tlas = BvhBuilder.Build(CollectionsMarshal.AsSpan(_instanceBounds), maxLeafItems: 1);
        if (tlas.RequiredStackDepth > BvhTraversal.StackDepth)
            throw new InvalidOperationException(
                $"Instance hierarchy over {hierarchy.Sources.Count} instances needs a traversal stack of {tlas.RequiredStackDepth}, above the shader's {BvhTraversal.StackDepth}.");
        hierarchy.Bounds = tlas.Bounds;
        hierarchy.Nodes = tlas.Nodes;
        for (var i = 0; i < hierarchy.Nodes.Length; i++) hierarchy.Nodes[i].ChildBase += nodeBase;
        hierarchy.Root = nodeBase;

        hierarchy.Instances.Clear();
        hierarchy.MaterialIds.Clear();
        foreach (var slot in tlas.ItemOrder)
        {
            var source = hierarchy.Sources[slot];
            hierarchy.Instances.Add(Instance(source, _meshes[source.TraceMesh].RootNode));
            hierarchy.MaterialIds.Add(source.MaterialId);
        }
        hierarchy.PreviousSources.Clear();
        hierarchy.PreviousSources.AddRange(hierarchy.Sources);
    }

    /// <summary>One instance's entry in the tracer's instance table.</summary>
    internal static TraceInstanceGpu Instance(in TraceInstanceSource source, uint rootNode)
    {
        Matrix4x4.Invert(source.Model, out var worldToObject); // singular models are never gathered
        return new TraceInstanceGpu
        {
            WorldToObject = worldToObject,
            NormalMatrix = PbrMath.NormalMatrix(source.Model),
            RootNode = rootNode,
            Material = (uint)source.MaterialSlot,
        };
    }

    /// <summary>A frame's step for one hierarchy while meshes join: applies the rebuild that finished, queues one
    /// over this frame's instances unless one is running, and keeps what it traces placed after the meshes' nodes
    /// and mapped to this frame's material slots. Returns whether anything to upload changed.</summary>
    private bool Defer(Hierarchy hierarchy, int slot, uint nodeBase, MaterialResourceCache materials)
    {
        var changed = false;
        hierarchy.Unapplied.Include(hierarchy.JoinedBounds);
        hierarchy.SinceQueued.Include(hierarchy.JoinedBounds);
        if (hierarchy.Ready is { } ready)
        {
            hierarchy.Ready = null;
            changed = Apply(hierarchy, ready);
            if (changed) hierarchy.Unapplied = hierarchy.SinceQueued;
        }
        if (hierarchy.InFlight is null && SourcesChanged(hierarchy))
        {
            hierarchy.SinceQueued = Aabb.Empty;
            var sources = hierarchy.Sources.ToArray();
            var bounds = new Aabb[sources.Length];
            for (var i = 0; i < sources.Length; i++) bounds[i] = _meshes[sources[i].TraceMesh].Bounds;
            hierarchy.InFlight = new TraceHierarchyBuild(slot, sources, bounds);
            _hierarchyBuilds.Enqueue(hierarchy.InFlight);
        }
        if (hierarchy.Root != nodeBase)
        {
            // Meshes joined after the hierarchy's nodes: they move up past them, child offsets with them.
            var delta = nodeBase - hierarchy.Root;
            for (var i = 0; i < hierarchy.Nodes.Length; i++) hierarchy.Nodes[i].ChildBase += delta;
            hierarchy.Root = nodeBase;
            changed = true;
        }
        return RemapMaterials(hierarchy, materials) | changed;
    }

    /// <summary>Marks finished rebuilds ready; a rebuild a hierarchy no longer waits for is dropped.</summary>
    private void TakeHierarchies()
    {
        _hierarchyBuilds.TakeFinished(_finishedHierarchies);
        foreach (var build in _finishedHierarchies)
        {
            var hierarchy = build.Slot == 0 ? _visible : _gi;
            if (hierarchy.InFlight != build) continue;
            hierarchy.InFlight = null;
            // A build that failed is reported here, on the frame thread; one cancelled never ran, and the hierarchy
            // queues another.
            if (build.Error is { } error)
            {
                _finishedHierarchies.Clear();
                error.Throw();
            }
            if (build.Ran) hierarchy.Ready = build;
        }
        _finishedHierarchies.Clear();
    }

    private bool Apply(Hierarchy hierarchy, TraceHierarchyBuild build)
    {
        if (build.RequiredStackDepth > BvhTraversal.StackDepth)
            throw new InvalidOperationException(
                $"Instance hierarchy over {build.Sources.Length} instances needs a traversal stack of {build.RequiredStackDepth}, above the shader's {BvhTraversal.StackDepth}.");
        // Joined meshes stay where they are until a release lays them out again, which applies nothing.
        foreach (var source in build.Sources)
            if (!_meshes.TryGetValue(source.TraceMesh, out var mesh) || !mesh.IsBuilt) return false;
        hierarchy.Nodes = build.Nodes;
        hierarchy.Root = 0;
        hierarchy.Bounds = build.Bounds;
        hierarchy.Instances.Clear();
        hierarchy.MaterialIds.Clear();
        for (var i = 0; i < build.Instances.Length; i++)
        {
            var source = build.Sources[build.ItemOrder[i]];
            var instance = build.Instances[i];
            instance.RootNode = _meshes[source.TraceMesh].RootNode;
            hierarchy.Instances.Add(instance);
            hierarchy.MaterialIds.Add(source.MaterialId);
        }
        hierarchy.PreviousSources.Clear();
        hierarchy.PreviousSources.AddRange(build.Sources);
        return true;
    }

    /// <summary>Points a hierarchy's instances at this frame's material slots, which change as instances join.</summary>
    /// <remarks>The hierarchy traced can hold instances the host has removed since, whose material it may have released
    /// too: those trace as a black, unlit surface until the next hierarchy is applied, which no longer holds them.</remarks>
    private bool RemapMaterials(Hierarchy hierarchy, MaterialResourceCache materials)
    {
        var changed = false;
        var instances = CollectionsMarshal.AsSpan(hierarchy.Instances);
        for (var i = 0; i < instances.Length; i++)
        {
            var materialId = hierarchy.MaterialIds[i];
            var slot = (uint)MaterialSlot(materials.IsLive(materialId) ? materialId : ReleasedMaterial);
            if (instances[i].Material == slot) continue;
            instances[i].Material = slot;
            changed = true;
        }
        return changed;
    }

    private int MaterialSlot(int materialId)
    {
        if (!_materialSlots.TryGetValue(materialId, out var slot))
        {
            slot = _materialIds.Count;
            _materialSlots.Add(materialId, slot);
            _materialIds.Add(materialId);
        }
        return slot;
    }

    /// <summary>Drops the rebuilds in flight: the frame builds what it needs itself.</summary>
    private void CancelHierarchies()
    {
        Cancel(_visible);
        Cancel(_gi);

        static void Cancel(Hierarchy hierarchy)
        {
            hierarchy.InFlight?.Cancel();
            hierarchy.InFlight = null;
            hierarchy.Ready = null;
            hierarchy.Unapplied = Aabb.Empty;
            hierarchy.SinceQueued = Aabb.Empty;
        }
    }

    private void Upload(int materialCount, bool visibleChanged, bool giChanged)
    {
        var nodesGrew = UploadGeometry(_visible.Nodes.Length + (_separateGi ? _gi.Nodes.Length : 0), materialCount);
        if (nodesGrew || visibleChanged)
            _renderer.UpdateBuffer<BvhNode>(_nodeBuffer, (ulong)_visible.Root * NodeSize, _visible.Nodes);
        if (_separateGi && (nodesGrew || giChanged))
            _renderer.UpdateBuffer<BvhNode>(_nodeBuffer, (ulong)_gi.Root * NodeSize, _gi.Nodes);

        UploadHierarchy(_visible, visibleChanged, "PbrTraceInstances");
        if (_separateGi) UploadHierarchy(_gi, giChanged, "PbrGiTraceInstances");

        if (materialCount > 0)
            _renderer.UpdateBuffer<TraceMaterialGpu>(_vertexBuffer, (ulong)_vertexCapacity * 16, _materials.AsSpan(0, materialCount));
    }

    /// <summary>Uploads what the merged mesh geometry gained since the last upload, or all of it into a buffer that
    /// had to grow, and returns whether the node buffer was replaced.</summary>
    /// <remarks>Buffers grow to hold the meshes still building as well, so they are not replaced while those join.</remarks>
    /// <param name="hierarchyNodes">Instance hierarchy nodes the node buffer holds after the meshes'.</param>
    /// <param name="materials">Materials the vertex buffer holds after the vertices.</param>
    private bool UploadGeometry(int hierarchyNodes, int materials)
    {
        var nodes = _meshNodes.Count + hierarchyNodes;
        // A built mesh has about a tenth as many nodes as triangles; an eighth errs on the side of room.
        var nodesGrew = EnsureBuffer(ref _nodeBuffer, ref _nodeCapacity, nodes, NodeSize, "PbrTraceNodes", nodes + _buildingTriangles / 8);
        if (nodesGrew) _uploadedNodes = 0;
        UploadTail(_nodeBuffer, _meshNodes, ref _uploadedNodes, NodeSize);
        if (EnsureBuffer(ref _triangleBuffer, ref _triangleCapacity, _triangles.Count, 16, "PbrTraceTriangles",
            _triangles.Count + _buildingTriangles)) _uploadedTriangles = 0;
        UploadTail(_triangleBuffer, _triangles, ref _uploadedTriangles, 16);
        if (EnsureVertexBuffer(_vertices.Count, _vertices.Count + 2 * _buildingVertices, materials)) _uploadedVertices = 0;
        UploadTail(_vertexBuffer, _vertices, ref _uploadedVertices, 16);
        return nodesGrew;
    }

    /// <summary>(Re)creates the vertex buffer when the vertices, or the material table after them, outgrow it, each
    /// part growing as <see cref="EnsureBuffer"/> grows a buffer; returns whether it did, which moves the materials and
    /// leaves the vertices to upload again.</summary>
    private bool EnsureVertexBuffer(int vertices, int reserve, int materials)
    {
        var neededVertices = Math.Max(vertices, 1);
        var neededMaterials = Math.Max(materials, 1);
        if (_vertexBuffer.IsValid && neededVertices <= _vertexCapacity && neededMaterials <= _materialCapacity) return false;
        if (_vertexBuffer.IsValid) _renderer.DestroyBuffer(_vertexBuffer);
        if (neededVertices > _vertexCapacity)
            _vertexCapacity = Math.Max(Math.Max(neededVertices, reserve), _vertexCapacity + _vertexCapacity / 2);
        if (neededMaterials > _materialCapacity)
            _materialCapacity = Math.Max(neededMaterials, _materialCapacity + _materialCapacity / 2);
        _vertexBuffer = _renderer.CreateBuffer(new BufferDesc("PbrTraceVertices", VertexBufferBytes, BufferUsage.Storage | BufferUsage.CopyDst));
        return true;
    }

    private ulong VertexBufferBytes => (ulong)(_vertexCapacity + _materialCapacity * MaterialElements) * 16;

    /// <summary>The vertex buffer element the material table starts at, for tests.</summary>
    internal int MaterialBaseForTest => _vertexCapacity;

    /// <summary>Materials the vertex buffer has room for after the vertices, for tests.</summary>
    internal int MaterialCapacityForTest => _materialCapacity;

    private void UploadTail<T>(BufferHandle buffer, List<T> items, ref int uploaded, int elementSize) where T : unmanaged
    {
        if (uploaded >= items.Count) return;
        _renderer.UpdateBuffer<T>(buffer, (ulong)uploaded * (ulong)elementSize, CollectionsMarshal.AsSpan(items)[uploaded..]);
        uploaded = items.Count;
    }

    private void UploadHierarchy(Hierarchy hierarchy, bool changed, string name)
    {
        EnsureBuffer(ref hierarchy.InstanceBuffer, ref hierarchy.InstanceCapacity, hierarchy.Instances.Count, InstanceSize, name);
        if (changed && hierarchy.Instances.Count > 0)
            _renderer.UpdateBuffer<TraceInstanceGpu>(hierarchy.InstanceBuffer, 0, CollectionsMarshal.AsSpan(hierarchy.Instances));
        var materialBase = (uint)_vertexCapacity;
        if (changed || hierarchy.MaterialBase != materialBase)
        {
            var uniforms = new TraceUniformsGpu
            {
                TlasRoot = hierarchy.Root, InstanceCount = (uint)hierarchy.Instances.Count, MaterialBase = materialBase,
            };
            _renderer.UpdateBuffer<TraceUniformsGpu>(hierarchy.UniformBuffer, 0, MemoryMarshal.CreateReadOnlySpan(ref uniforms, 1));
            hierarchy.MaterialBase = materialBase;
        }
    }

    /// <summary>(Re)create <paramref name="buffer"/> when <paramref name="count"/> elements exceed its
    /// capacity, with room for at least <paramref name="reserve"/>. Never below one element: WebGPU rejects a
    /// zero-sized storage binding, and a scene with nothing to trace still binds every buffer.</summary>
    private bool EnsureBuffer(ref BufferHandle buffer, ref int capacity, int count, int elementSize, string name, int reserve = 0)
    {
        var needed = Math.Max(count, 1);
        if (buffer.IsValid && needed <= capacity) return false;
        if (buffer.IsValid) _renderer.DestroyBuffer(buffer);
        capacity = Math.Max(Math.Max(needed, reserve), capacity + capacity / 2);
        buffer = _renderer.CreateBuffer(new BufferDesc(name, (ulong)capacity * (ulong)elementSize, BufferUsage.Storage | BufferUsage.CopyDst));
        return true;
    }

    /// <summary>The five bindings bvh.slang declares, in its order, for a tracing pass's trace group.
    /// Valid after <see cref="BuildFrame"/>; the sizes are the buffers' current capacities, so a
    /// grown buffer is a different group by content and the cache rebuilds it.</summary>
    /// <remarks>Each hierarchy refills its own buffer, so the span stays valid until the next call
    /// for the same hierarchy; bind groups copy it.</remarks>
    public ReadOnlySpan<GraphBinding> Bindings(bool globalIllumination = false)
    {
        var hierarchy = globalIllumination ? GiHierarchy : _visible;
        var bindings = globalIllumination ? _giBindings : _visibleBindings;
        bindings[0] = GraphBinding.Buffer(0, _nodeBuffer, 0, (ulong)_nodeCapacity * NodeSize);
        bindings[1] = GraphBinding.Buffer(1, _triangleBuffer, 0, (ulong)_triangleCapacity * 16);
        bindings[2] = GraphBinding.Buffer(2, _vertexBuffer, 0, VertexBufferBytes);
        bindings[3] = GraphBinding.Buffer(3, hierarchy.InstanceBuffer, 0, (ulong)hierarchy.InstanceCapacity * (ulong)InstanceSize);
        bindings[4] = GraphBinding.Buffer(4, hierarchy.UniformBuffer, 0, (ulong)Unsafe.SizeOf<TraceUniformsGpu>());
        return bindings;
    }

    [LoggerMessage(EventId = 95, Level = LogLevel.Warning,
        Message = "A {Triangles}-triangle mesh builds a hierarchy of height {Height} that needs a traversal stack of {Needed} (the tracer holds {Available}); it renders but neither occludes nor bounces light.")]
    private static partial void LogUntraceableMesh(ILogger logger, int triangles, int height, int needed, int available);

    public void Dispose()
    {
        _builds.Close();
        _hierarchyBuilds.Close();
        if (_nodeBuffer.IsValid) _renderer.DestroyBuffer(_nodeBuffer);
        if (_triangleBuffer.IsValid) _renderer.DestroyBuffer(_triangleBuffer);
        if (_vertexBuffer.IsValid) _renderer.DestroyBuffer(_vertexBuffer);
        if (_visible.InstanceBuffer.IsValid) _renderer.DestroyBuffer(_visible.InstanceBuffer);
        if (_gi.InstanceBuffer.IsValid) _renderer.DestroyBuffer(_gi.InstanceBuffer);
        _renderer.DestroyBuffer(_visible.UniformBuffer);
        _renderer.DestroyBuffer(_gi.UniformBuffer);
        DisposeHardware();
    }
}
