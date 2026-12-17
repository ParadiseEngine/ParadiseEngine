using System.Numerics;
using Microsoft.Coyote.Specifications;
using Microsoft.Coyote.SystematicTesting;
using Paradise.Geometry;

namespace Paradise.Rendering.Pbr.CoyoteTest;

/// <summary>Systematically checks the hand-over of instance hierarchies rebuilt on a worker while meshes join (#540):
/// the frame thread takes a rebuild whole or not at all, and one it cancelled carries nothing.</summary>
public static class TraceHierarchyBuildsTests
{
    private static TraceHierarchyBuild Over(int slot, int instances)
    {
        var sources = new TraceInstanceSource[instances];
        var bounds = new Aabb[instances];
        for (var i = 0; i < instances; i++)
        {
            sources[i] = new TraceInstanceSource(Matrix4x4.CreateTranslation(2f * i, 0f, 0f), i, MaterialId: 0, MaterialSlot: 0);
            bounds[i] = new Aabb(new Vector3(-0.5f), new Vector3(0.5f));
        }
        return new TraceHierarchyBuild(slot, sources, bounds);
    }

    /// <summary>What the frame thread may rely on in a rebuild it took: a run one's results are all there.</summary>
    private static void AssertWhole(TraceHierarchyBuild build)
    {
        if (!build.Ran)
        {
            Specification.Assert(build.Nodes.Length == 0 && build.Instances.Length == 0, "A rebuild that did not run carries results.");
            return;
        }
        Specification.Assert(build.Nodes.Length > 0 && build.Instances.Length == build.Sources.Length
            && build.ItemOrder.Length == build.Sources.Length && !build.Bounds.IsEmpty,
            $"Hierarchy {build.Slot} was taken with part of its results.");
    }

    /// <summary>
    /// Each frame takes finished rebuilds while the worker publishes them, and queues the next hierarchy's: whatever a
    /// take sees is whole, and between them the takes see every rebuild once.
    /// </summary>
    [Test]
    public static async Task TakeRacingPublish_SeesWholeHierarchiesOnce()
    {
        var builds = new TraceBuilds<TraceHierarchyBuild>(maxWorkers: 1);
        var taken = new List<TraceHierarchyBuild>();
        var frame = Task.Run(() =>
        {
            for (var slot = 0; slot < 2; slot++)
            {
                builds.Enqueue(Over(slot, 3 + slot));
                var before = taken.Count;
                builds.TakeFinished(taken);
                for (var i = before; i < taken.Count; i++) AssertWhole(taken[i]);
            }
        });
        await frame.ConfigureAwait(false);

        builds.WaitForWorkers();
        builds.TakeFinished(taken);
        Specification.Assert(taken.Count == 2, $"The takes saw {taken.Count} rebuilds of 2.");
        Specification.Assert(taken.Select(build => build.Slot).Distinct().Count() == 2, "A rebuild was handed over twice.");
        foreach (var build in taken)
        {
            Specification.Assert(build.Ran, $"Hierarchy {build.Slot} was handed over without running.");
            AssertWhole(build);
        }
    }

    /// <summary>
    /// A frame that lays the meshes out again, or the load-time call, cancels the rebuild in flight as the worker takes
    /// it: it either ran or skipped its work, and is handed over whole either way, for the frame to drop.
    /// </summary>
    [Test]
    public static async Task CancelRacingRun_HandsOverAWholeHierarchyOrNone()
    {
        var builds = new TraceBuilds<TraceHierarchyBuild>(maxWorkers: 1);
        var cancelled = Over(0, 4);
        builds.Enqueue(cancelled);
        var frame = Task.Run(cancelled.Cancel);
        await frame.ConfigureAwait(false);

        builds.WaitForWorkers();
        var taken = new List<TraceHierarchyBuild>();
        builds.TakeFinished(taken);
        Specification.Assert(taken.Count == 1, $"{taken.Count} rebuilds of 1 were handed over.");
        AssertWhole(taken[0]);
        Specification.Assert(builds.Outstanding == 0, "A cancelled rebuild is still outstanding.");
    }
}
