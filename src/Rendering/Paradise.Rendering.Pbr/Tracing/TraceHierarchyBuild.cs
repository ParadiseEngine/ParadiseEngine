using System.Numerics;
using System.Runtime.ExceptionServices;
using Paradise.Geometry;

namespace Paradise.Rendering.Pbr;

/// <summary>One traced instance as a frame gathered it. Copy values: scene instances and primitive arrays may be
/// edited in place by the host.</summary>
internal readonly record struct TraceInstanceSource(Matrix4x4 Model, int TraceMesh, int MaterialId, int MaterialSlot);

/// <summary>An instance hierarchy built off the frame thread over a snapshot of a frame's instances, while meshes
/// join (#540): the frame thread keeps tracing the last hierarchy it applied until this one finishes.</summary>
/// <remarks>Everything it reads is its own copy, taken on the frame thread before it is queued; a worker writes the
/// results and publishes the build through <see cref="TraceBuilds{T}"/>'s lock, and the frame thread reads them only
/// after taking it from the same lock. Node child indices start at zero and instance roots are left for the frame
/// thread, which knows where the hierarchy and the meshes sit in the merged buffer when it applies them.</remarks>
internal sealed class TraceHierarchyBuild(int slot, TraceInstanceSource[] sources, Aabb[] meshBounds) : ITraceBuild
{
    private volatile bool _cancelled;

    /// <summary>Which of the scene's hierarchies this rebuilds.</summary>
    public int Slot { get; } = slot;

    /// <summary>The instances it was built over, in gather order.</summary>
    public TraceInstanceSource[] Sources { get; } = sources;

    public bool Cancelled => _cancelled;
    public bool Ran { get; private set; }
    public BvhNode[] Nodes { get; private set; } = [];
    public Aabb Bounds { get; private set; } = Aabb.Empty;
    public int RequiredStackDepth { get; private set; }

    /// <summary>Instances in leaf order, without their mesh's root node.</summary>
    public TraceInstanceGpu[] Instances { get; private set; } = [];

    /// <summary>Per instance in leaf order: its index in <see cref="Sources"/>.</summary>
    public int[] ItemOrder { get; private set; } = [];

    public ExceptionDispatchInfo? Error { get; private set; }

    public void Cancel() => _cancelled = true;

    public void Run()
    {
        try
        {
            if (_cancelled) return;
            var bounds = new Aabb[Sources.Length];
            for (var i = 0; i < bounds.Length; i++) bounds[i] = Aabb.Transform(meshBounds[i], Sources[i].Model);
            var tlas = BvhBuilder.Build(bounds, maxLeafItems: 1);
            var instances = new TraceInstanceGpu[tlas.ItemOrder.Length];
            for (var i = 0; i < instances.Length; i++)
                instances[i] = TraceScene.Instance(Sources[tlas.ItemOrder[i]], rootNode: 0);
            Nodes = tlas.Nodes;
            Bounds = tlas.Bounds;
            RequiredStackDepth = tlas.RequiredStackDepth;
            ItemOrder = tlas.ItemOrder;
            Instances = instances;
            Ran = true;
        }
        catch (Exception error)
        {
            Error = ExceptionDispatchInfo.Capture(error);
        }
    }
}
