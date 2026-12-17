using System.Numerics;
using System.Runtime.ExceptionServices;
using Paradise.Geometry;

namespace Paradise.Rendering.Pbr;

/// <summary>One mesh's trace hierarchy, built off the frame thread from the mesh's source arrays.</summary>
/// <remarks>A worker writes the results and then publishes the build through <see cref="TraceMeshBuilds"/>'s lock;
/// the frame thread reads them only after taking the build from the same lock, so it never sees half a result.</remarks>
internal sealed class TraceMeshBuild(int meshId, Vector3[] positions, Vector3[] normals, uint[] indices) : ITraceBuild
{
    private Vector3[]? _positions = positions;
    private Vector3[]? _normals = normals;
    private uint[]? _indices = indices;
    private volatile bool _cancelled;

    public int MeshId { get; } = meshId;
    public int TriangleCount { get; } = indices.Length / 3;
    public int VertexCount { get; } = positions.Length;

    /// <summary>Set by the frame thread when the mesh is released or the scene disposed; a build not yet started skips its work.</summary>
    public bool Cancelled => _cancelled;

    public bool Ran { get; private set; }
    public BvhNode[] Nodes { get; private set; } = [];
    public TraceTriangleGpu[] Triangles { get; private set; } = [];
    public Vector4[] Vertices { get; private set; } = [];
    public Aabb Bounds { get; private set; } = Aabb.Empty;
    public int Height { get; private set; }

    /// <summary>The traversal stack the hierarchy needs; above <see cref="BvhTraversal.StackDepth"/> the mesh is left out.</summary>
    public int RequiredStackDepth { get; private set; }

    public ExceptionDispatchInfo? Error { get; private set; }

    /// <summary>Runs where the build runs, before it starts: a test holds a build in flight with it.</summary>
    public Action<TraceMeshBuild>? BeforeBuildForTest { get; init; }

    public void Cancel() => _cancelled = true;

    /// <summary>Builds the hierarchy, unless cancelled, and lets go of the source arrays either way.</summary>
    public void Run()
    {
        try
        {
            if (_cancelled) return;
            BeforeBuildForTest?.Invoke(this);
            if (_cancelled) return;
            Build(_positions!, _normals!, _indices!);
            Ran = true;
        }
        catch (Exception error)
        {
            Error = ExceptionDispatchInfo.Capture(error);
        }
        finally
        {
            _positions = null;
            _normals = null;
            _indices = null;
        }
    }

    private void Build(Vector3[] positions, Vector3[] normals, uint[] indices)
    {
        var bvh = TriangleBvh.Build(positions, indices);
        Height = bvh.Height;
        RequiredStackDepth = bvh.RequiredStackDepth;
        Bounds = bvh.Bounds;
        if (bvh.RequiredStackDepth > BvhTraversal.StackDepth) return;

        // Triangles in leaf order, so a leaf's run is contiguous.
        var triangles = new TraceTriangleGpu[bvh.ItemOrder.Length];
        for (var slot = 0; slot < triangles.Length; slot++)
        {
            var triangle = bvh.ItemOrder[slot];
            triangles[slot] = new TraceTriangleGpu
            {
                V0 = indices[triangle * 3],
                V1 = indices[triangle * 3 + 1],
                V2 = indices[triangle * 3 + 2],
            };
        }
        var packedVertices = new Vector4[positions.Length * 2];
        for (var v = 0; v < positions.Length; v++)
        {
            packedVertices[v * 2] = new Vector4(positions[v], 0f);
            packedVertices[v * 2 + 1] = new Vector4(normals[v], 0f);
        }
        Nodes = bvh.Nodes;
        Triangles = triangles;
        Vertices = packedVertices;
    }
}

/// <summary>Work a <see cref="TraceBuilds{T}"/> runs on a worker: it publishes the results it wrote once <see cref="Run"/>
/// returns, through the queue's lock.</summary>
internal interface ITraceBuild
{
    void Run();

    /// <summary>A build not yet started skips its work.</summary>
    void Cancel();
}

/// <summary>Runs mesh hierarchy builds.</summary>
internal sealed class TraceMeshBuilds(int maxWorkers) : TraceBuilds<TraceMeshBuild>(maxWorkers)
{
    /// <summary>Workers to use on this machine: every core but the frame thread's.</summary>
    public static int DefaultWorkers => Math.Max(1, Environment.ProcessorCount - 1);
}

/// <summary>Runs builds on worker tasks and hands the finished ones to the frame thread.</summary>
/// <remarks>The frame thread enqueues, takes and closes; workers only run a build and publish it. One lock guards
/// the queue, the finished list and the counts, and no build runs under it. After <see cref="Close"/> queued
/// builds are cancelled, a running one finishes and is dropped, and nothing more is handed over.</remarks>
internal class TraceBuilds<T> where T : class, ITraceBuild
{
    private readonly object _gate = new();
    private readonly Queue<T> _queued = new();
    private readonly List<T> _finished = [];
    private readonly int _maxWorkers;
    private int _workers;
    private int _running;
    private bool _closed;

    public TraceBuilds(int maxWorkers) => _maxWorkers = Math.Max(1, maxWorkers);

    /// <summary>Builds queued or running, not yet finished.</summary>
    public int Outstanding
    {
        get
        {
            lock (_gate) return _queued.Count + _running;
        }
    }

    /// <summary>Queues a build and starts a worker if fewer than the maximum are running; ignored once closed.</summary>
    public void Enqueue(T build)
    {
        lock (_gate)
        {
            if (_closed) return;
            _queued.Enqueue(build);
            if (_workers >= _maxWorkers) return;
            _workers++;
        }
        Task.Run(Work);
    }

    /// <summary>Moves every finished build into <paramref name="into"/>; nothing once closed.</summary>
    public void TakeFinished(List<T> into)
    {
        lock (_gate)
        {
            if (_finished.Count == 0) return;
            into.AddRange(_finished);
            _finished.Clear();
        }
    }

    /// <summary>Runs queued builds on the calling thread as well as the workers', and returns once none is queued or
    /// running, or the builds are closed.</summary>
    public void RunToCompletion()
    {
        while (true)
        {
            T? build;
            lock (_gate)
            {
                if (_closed) return;
                if (!_queued.TryDequeue(out build))
                {
                    if (_running == 0) return;
                    Monitor.Wait(_gate);
                    continue;
                }
                _running++;
            }
            RunAndPublish(build);
        }
    }

    /// <summary>Returns once every worker has exited and nothing runs, whether or not the builds are closed.</summary>
    public void WaitForWorkers()
    {
        lock (_gate)
        {
            while (_workers > 0 || _running > 0) Monitor.Wait(_gate);
        }
    }

    /// <summary>Cancels what is queued and drops what finishes from now on. Running builds are not waited for:
    /// they touch nothing but their own arrays.</summary>
    public void Close()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            foreach (var build in _queued) build.Cancel();
            _queued.Clear();
            _finished.Clear();
            Monitor.PulseAll(_gate);
        }
    }

    private void Work()
    {
        while (true)
        {
            T? build;
            lock (_gate)
            {
                // The decision to exit and the count it lowers share one hold of the lock, so an Enqueue that
                // sees a full complement of workers always has one left that will dequeue its build.
                if (_closed || !_queued.TryDequeue(out build))
                {
                    _workers--;
                    Monitor.PulseAll(_gate);
                    return;
                }
                _running++;
            }
            RunAndPublish(build);
        }
    }

    private void RunAndPublish(T build)
    {
        try
        {
            build.Run();
        }
        finally
        {
            lock (_gate)
            {
                _running--;
                if (!_closed) _finished.Add(build);
                Monitor.PulseAll(_gate);
            }
        }
    }
}
