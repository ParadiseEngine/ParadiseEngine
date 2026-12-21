using Microsoft.Coyote.Specifications;
using Microsoft.Coyote.SystematicTesting;

namespace Paradise.Rendering.ShaderReload.CoyoteTest;

/// <summary>Systematically checks the hand-over of compiled programs from compile workers to the frame thread (#557):
/// an edit that races a compile of its program is never lost, the frame thread takes each result once, and a close
/// leaves no worker and hands nothing over after it.</summary>
public static class ShaderReloadQueueTests
{
    private sealed record Compiled(int Key, int Edit);

    /// <summary>The last edit of each key, which a compile reads as it starts, as slangc reads the file.</summary>
    private sealed class Sources
    {
        private readonly object _gate = new();
        private readonly int[] _edits = new int[3];

        public void Edit(int key)
        {
            lock (_gate) _edits[key]++;
        }

        public int Read(int key)
        {
            lock (_gate) return _edits[key];
        }

        public Compiled Compile(int key, CancellationToken cancellation) => new(key, Read(key));
    }

    /// <summary>
    /// Edits land while their program compiles, as a save during a compile does. Once the workers are done, the
    /// result handed over for the key compiled its last edit: the compile that started before it handed nothing.
    /// </summary>
    [Test]
    public static async Task EnqueueRacingRun_HandsOverAResultOfTheLastEdit()
    {
        var sources = new Sources();
        using var queue = new ShaderReloadQueue<Compiled>(sources.Compile, maxWorkers: 2);
        var editor = Task.Run(() =>
        {
            for (var i = 0; i < 3; i++)
            {
                sources.Edit(1);
                queue.Enqueue(1);
            }
        });
        var other = Task.Run(() =>
        {
            sources.Edit(2);
            queue.Enqueue(2);
        });
        await Task.WhenAll(new[] { editor, other }).ConfigureAwait(false);

        queue.WaitForWorkers();
        var taken = new List<Compiled>();
        queue.TakeFinished(taken);
        Specification.Assert(queue.Outstanding == 0, "Work is outstanding with no worker left to run it.");
        Specification.Assert(taken.Count(static result => result.Key == 1) == 1, "Key 1 was not handed over exactly once.");
        Specification.Assert(taken.Single(static result => result.Key == 1).Edit == 3, "Key 1's last edit was lost.");
        Specification.Assert(taken.Single(static result => result.Key == 2).Edit == 1, "Key 2's edit was lost.");
    }

    /// <summary>
    /// The frame thread takes results between frames while workers publish them. Between its takes it sees every key
    /// once, and nothing it took is handed over again.
    /// </summary>
    [Test]
    public static async Task TakeRacingWorkers_SeesEachResultOnce()
    {
        var sources = new Sources();
        using var queue = new ShaderReloadQueue<Compiled>(sources.Compile, maxWorkers: 2);
        for (var key = 0; key < 3; key++) queue.Enqueue(key);
        var taken = new List<Compiled>();
        var frame = Task.Run(() =>
        {
            for (var join = 0; join < 3; join++) queue.TakeFinished(taken);
        });
        await frame.ConfigureAwait(false);

        queue.WaitForWorkers();
        queue.TakeFinished(taken);
        Specification.Assert(taken.Count == 3, $"The takes saw {taken.Count} results of 3.");
        Specification.Assert(taken.Select(static result => result.Key).Distinct().Count() == 3, "A result was handed over twice.");
    }

    /// <summary>
    /// A program unwatched while it compiles, as a host releasing it does: whether the compile is queued, running or
    /// done, nothing of it is handed over. Watched and edited again after, it is.
    /// </summary>
    [Test]
    public static async Task ForgetRacingRun_HandsOverOnlyWhatFollowsIt()
    {
        var sources = new Sources();
        using var queue = new ShaderReloadQueue<Compiled>(sources.Compile, maxWorkers: 2);
        sources.Edit(1);
        queue.Enqueue(1);
        var host = Task.Run(() => queue.Forget(1));
        await host.ConfigureAwait(false);

        queue.WaitForWorkers();
        var taken = new List<Compiled>();
        queue.TakeFinished(taken);
        Specification.Assert(taken.Count == 0, "A forgotten key's compile was handed over.");
        Specification.Assert(queue.Outstanding == 0, "Work is outstanding with no worker left to run it.");

        sources.Edit(1);
        queue.Enqueue(1);
        queue.WaitForWorkers();
        queue.TakeFinished(taken);
        Specification.Assert(taken.Count == 1 && taken[0].Edit == 2, "The edit after the forget was not handed over.");
    }

    /// <summary>
    /// The reloader disposed while compiles run and an edit arrives: nothing is handed over after the close, the
    /// workers all exit, and nothing is left outstanding.
    /// </summary>
    [Test]
    public static async Task CloseRacingWorkersAndEnqueue_HandsOverNothingAfterAndLeavesNoWorker()
    {
        var sources = new Sources();
        var queue = new ShaderReloadQueue<Compiled>(sources.Compile, maxWorkers: 2);
        queue.Enqueue(0);
        queue.Enqueue(1);
        var editor = Task.Run(() => queue.Enqueue(2));
        var dispose = Task.Run(queue.Close);
        await Task.WhenAll(new[] { editor, dispose }).ConfigureAwait(false);

        queue.WaitForWorkers();
        var afterClose = new List<Compiled>();
        queue.TakeFinished(afterClose);
        Specification.Assert(afterClose.Count == 0, "A result was handed over after the close.");
        Specification.Assert(queue.Outstanding == 0, "Work is outstanding after the close.");
        queue.Enqueue(0);
        Specification.Assert(queue.Outstanding == 0, "A closed queue took work.");
        queue.Dispose();
    }
}
