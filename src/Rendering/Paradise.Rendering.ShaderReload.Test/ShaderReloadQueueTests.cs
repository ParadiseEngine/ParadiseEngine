namespace Paradise.Rendering.ShaderReload.Test;

/// <summary>The hand-over from compile workers to the frame thread, driven step by step; the Coyote runner explores
/// its interleavings.</summary>
public class ShaderReloadQueueTests
{
    private sealed record Result(int Key, int Version);

    /// <summary>Work that waits to be released, reporting the version of its key it saw when it started.</summary>
    private sealed class Gated
    {
        private readonly SemaphoreSlim _started = new(0);
        private readonly SemaphoreSlim _release = new(0);
        public int[] Versions { get; } = new int[4];

        public Result? Run(int key, CancellationToken cancellation)
        {
            var version = Volatile.Read(ref Versions[key]);
            _started.Release();
            _release.Wait(cancellation);
            return new Result(key, version);
        }

        public Task Started() => _started.WaitAsync(TimeSpan.FromSeconds(30));
        public void Release() => _release.Release();
    }

    [Test]
    public async Task an_enqueue_while_its_key_runs_runs_it_again_and_hands_over_only_the_newer_result()
    {
        var work = new Gated();
        using var queue = new ShaderReloadQueue<Result>(work.Run, maxWorkers: 2);
        queue.Enqueue(1);
        await work.Started().ConfigureAwait(false);
        work.Versions[1] = 1;
        queue.Enqueue(1);
        work.Release();
        await work.Started().ConfigureAwait(false);
        var taken = new List<Result>();
        queue.TakeFinished(taken);
        await Assert.That(taken).IsEmpty();

        work.Release();
        queue.WaitForWorkers();
        queue.TakeFinished(taken);
        await Assert.That(taken).IsEquivalentTo([new Result(1, 1)]);
        await Assert.That(queue.Outstanding).IsEqualTo(0);
    }

    [Test]
    public async Task untaken_results_keep_each_keys_newest_in_the_order_keys_first_finished()
    {
        var versions = new int[4];
        using var queue = new ShaderReloadQueue<Result>((key, _) => new Result(key, ++versions[key]), maxWorkers: 1);
        queue.Enqueue(2);
        queue.WaitForWorkers();
        queue.Enqueue(1);
        queue.WaitForWorkers();
        queue.Enqueue(2);
        queue.WaitForWorkers();

        var taken = new List<Result>();
        queue.TakeFinished(taken);
        await Assert.That(taken).IsEquivalentTo([new Result(2, 2), new Result(1, 1)], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task a_forgotten_key_hands_over_neither_its_untaken_result_nor_its_running_one()
    {
        var work = new Gated();
        using var queue = new ShaderReloadQueue<Result>(work.Run, maxWorkers: 2);
        queue.Enqueue(1);
        await work.Started().ConfigureAwait(false);
        work.Release();
        queue.WaitForWorkers();
        queue.Enqueue(2);
        await work.Started().ConfigureAwait(false);
        queue.Forget(1);
        queue.Forget(2);
        work.Release();
        queue.WaitForWorkers();

        var taken = new List<Result>();
        queue.TakeFinished(taken);
        await Assert.That(taken).IsEmpty();
        await Assert.That(queue.Outstanding).IsEqualTo(0);
    }

    [Test]
    public async Task a_close_cancels_what_runs_and_hands_nothing_more_over()
    {
        var work = new Gated();
        var queue = new ShaderReloadQueue<Result>(work.Run, maxWorkers: 1);
        queue.Enqueue(1);
        queue.Enqueue(2);
        await work.Started().ConfigureAwait(false);
        queue.Dispose();

        var taken = new List<Result>();
        queue.TakeFinished(taken);
        queue.Enqueue(3);
        await Assert.That(taken).IsEmpty();
        await Assert.That(queue.Outstanding).IsEqualTo(0);
    }
}
