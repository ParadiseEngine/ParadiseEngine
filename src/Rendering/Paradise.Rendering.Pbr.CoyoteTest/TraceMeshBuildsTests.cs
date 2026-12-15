using System.Numerics;
using Microsoft.Coyote.Specifications;
using Microsoft.Coyote.SystematicTesting;

namespace Paradise.Rendering.Pbr.CoyoteTest;

/// <summary>Systematically checks the hand-over of trace hierarchies from build workers to the frame thread (#540):
/// every build queued is run and handed over or dropped by a close, never stranded, and the frame thread never
/// takes half a result.</summary>
public static class TraceMeshBuildsTests
{
    private static TraceMeshBuild Triangle(int meshId) => new(
        meshId,
        [Vector3.Zero, Vector3.UnitX, Vector3.UnitY],
        [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ],
        [0, 1, 2]);

    /// <summary>What the frame thread may rely on in a build it took: a run build's results are all there.</summary>
    private static void AssertWhole(TraceMeshBuild build)
    {
        if (!build.Ran) return;
        Specification.Assert(build.Nodes.Length > 0 && build.Triangles.Length == 1 && build.Vertices.Length == 6
            && !build.Bounds.IsEmpty, $"Mesh {build.MeshId} was taken with part of its results.");
    }

    /// <summary>
    /// The frame thread queues builds while workers start and run out of work. A worker that found the queue empty
    /// must not leave a build that arrived as it exited with no worker to run it: once the workers are gone, every
    /// build was handed over.
    /// </summary>
    [Test]
    public static async Task EnqueueRacingWorkersRunningOut_StrandsNoBuild()
    {
        var builds = new TraceMeshBuilds(maxWorkers: 2);
        var frame = Task.Run(() =>
        {
            for (var mesh = 0; mesh < 4; mesh++) builds.Enqueue(Triangle(mesh));
        });
        await frame.ConfigureAwait(false);

        // Waiting runs nothing itself, unlike RunToCompletion, so a stranded build stays stranded.
        builds.WaitForWorkers();
        var taken = new List<TraceMeshBuild>();
        builds.TakeFinished(taken);
        Specification.Assert(taken.Count == 4, $"{4 - taken.Count} queued builds were never run.");
        Specification.Assert(builds.Outstanding == 0, "Builds are outstanding with no worker left to run them.");
        foreach (var build in taken)
        {
            Specification.Assert(build.Ran, $"Mesh {build.MeshId} was handed over without running.");
            AssertWhole(build);
        }
    }

    /// <summary>
    /// The frame thread takes finished builds while workers publish them, as each frame's join does. Whatever a take
    /// sees is whole, and between them the takes see every build once.
    /// </summary>
    [Test]
    public static async Task TakeRacingPublish_SeesWholeResultsOnce()
    {
        var builds = new TraceMeshBuilds(maxWorkers: 2);
        for (var mesh = 0; mesh < 3; mesh++) builds.Enqueue(Triangle(mesh));
        var taken = new List<TraceMeshBuild>();
        var frame = Task.Run(() =>
        {
            for (var join = 0; join < 3; join++)
            {
                var before = taken.Count;
                builds.TakeFinished(taken);
                for (var i = before; i < taken.Count; i++) AssertWhole(taken[i]);
            }
        });
        await frame.ConfigureAwait(false);

        builds.WaitForWorkers();
        builds.TakeFinished(taken);
        Specification.Assert(taken.Count == 3, $"The takes saw {taken.Count} builds of 3.");
        Specification.Assert(taken.Select(build => build.MeshId).Distinct().Count() == 3, "A build was handed over twice.");
        foreach (var build in taken) AssertWhole(build);
    }

    /// <summary>
    /// A mesh released while its build is queued or running: the build is cancelled as a worker takes it. It either
    /// ran or skipped its work, and either way is handed over whole, for the frame thread to drop by its mesh.
    /// </summary>
    [Test]
    public static async Task CancelRacingRun_HandsOverAWholeBuildOrNone()
    {
        var builds = new TraceMeshBuilds(maxWorkers: 1);
        var released = Triangle(0);
        var kept = Triangle(1);
        builds.Enqueue(released);
        builds.Enqueue(kept);
        var frame = Task.Run(released.Cancel);
        await frame.ConfigureAwait(false);

        builds.WaitForWorkers();
        var taken = new List<TraceMeshBuild>();
        builds.TakeFinished(taken);
        Specification.Assert(taken.Count == 2, $"{taken.Count} builds of 2 were handed over.");
        foreach (var build in taken) AssertWhole(build);
        Specification.Assert(kept.Ran, "The kept mesh's build did not run.");
        Specification.Assert(released.Ran || released.Nodes.Length == 0, "A skipped build carries results.");
    }

    /// <summary>
    /// The renderer disposed while builds are queued and running: the close races the workers and a frame's take.
    /// Nothing is handed over after the close, the workers all exit, and nothing is left outstanding.
    /// </summary>
    [Test]
    public static async Task CloseRacingWorkersAndTake_HandsOverNothingAfterAndLeavesNoWorker()
    {
        var builds = new TraceMeshBuilds(maxWorkers: 2);
        for (var mesh = 0; mesh < 3; mesh++) builds.Enqueue(Triangle(mesh));
        var taken = new List<TraceMeshBuild>();
        var frame = Task.Run(() =>
        {
            builds.TakeFinished(taken);
            foreach (var build in taken) AssertWhole(build);
        });
        var dispose = Task.Run(builds.Close);
        await Task.WhenAll(new[] { frame, dispose }).ConfigureAwait(false);

        builds.WaitForWorkers();
        var afterClose = new List<TraceMeshBuild>();
        builds.TakeFinished(afterClose);
        Specification.Assert(afterClose.Count == 0, "A build was handed over after the close.");
        Specification.Assert(builds.Outstanding == 0, "Builds are outstanding after the close.");
        builds.Enqueue(Triangle(3));
        Specification.Assert(builds.Outstanding == 0, "A closed queue took a build.");
        builds.RunToCompletion();
    }

    /// <summary>
    /// The load-time call runs queued builds on the frame thread beside the workers and returns only once none is
    /// queued or running, with every build handed over.
    /// </summary>
    [Test]
    public static async Task RunToCompletionBesideWorkers_ReturnsWithEveryBuildHandedOver()
    {
        var builds = new TraceMeshBuilds(maxWorkers: 2);
        var frame = Task.Run(() =>
        {
            for (var mesh = 0; mesh < 4; mesh++) builds.Enqueue(Triangle(mesh));
            builds.RunToCompletion();
        });
        await frame.ConfigureAwait(false);

        Specification.Assert(builds.Outstanding == 0, "RunToCompletion returned with builds outstanding.");
        var taken = new List<TraceMeshBuild>();
        builds.TakeFinished(taken);
        Specification.Assert(taken.Count == 4, $"{taken.Count} builds of 4 were handed over.");
        foreach (var build in taken)
        {
            Specification.Assert(build.Ran, $"Mesh {build.MeshId} was handed over without running.");
            AssertWhole(build);
        }
        builds.WaitForWorkers();
    }
}
