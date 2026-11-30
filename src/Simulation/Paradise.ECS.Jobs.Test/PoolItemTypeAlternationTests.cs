using System.Runtime.CompilerServices;

namespace Paradise.ECS.Jobs.Test;

/// <summary>A pool fed alternating work-item types reuses one adapter per type instead of allocating per wave.</summary>
/// <remarks>Allocation is measured where nothing blocks: on the cache itself and on pools without
/// worker threads. A threaded pool's first contended wait may create its wait handle at any wave,
/// which is the pool's synchronization, not dispatch, so threaded runs check only that every item ran.</remarks>
public sealed class PoolItemTypeAlternationTests
{
    private const int ItemsPerWave = 64;
    private const int Alternations = 20;

    [Test]
    public async Task the_cache_keeps_one_adapter_per_item_type_and_allocates_nothing_once_warm()
    {
        var cache = new ItemsAdapterCache();
        var first = cache.Get<FirstItem>();
        var second = cache.Get<SecondItem>();

        var before = GC.GetAllocatedBytesForCurrentThread();
        var reused = true;
        for (int i = 0; i < 1000; i++)
            reused &= ReferenceEquals(cache.Get<FirstItem>(), first) & ReferenceEquals(cache.Get<SecondItem>(), second);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(reused).IsTrue();
        await Assert.That(allocated).IsEqualTo(0L);
    }

    [Test]
    public async Task an_inline_job_worker_pool_alternating_item_types_allocates_nothing()
    {
        using var pool = new JobWorkerPool(2, null, null, multithreaded: false);
        var waves = new Waves();

        var allocated = waves.Measure(pool.ExecuteWork, pool.ExecuteWork);

        await Assert.That(waves.EveryItemRan).IsTrue();
        await Assert.That(allocated).IsEqualTo(0L);
    }

    [Test]
    public async Task an_inline_work_stealing_pool_alternating_item_types_allocates_nothing()
    {
        using var pool = new WorkStealingPool(2, multithreaded: false);
        var waves = new Waves();

        var allocated = waves.Measure(pool.ExecuteWork, pool.ExecuteWork);

        await Assert.That(waves.EveryItemRan).IsTrue();
        await Assert.That(allocated).IsEqualTo(0L);
    }

    [Test]
    public async Task threaded_pools_alternating_item_types_run_every_item()
    {
        using var jobs = new JobWorkerPool(2);
        using var stealing = new WorkStealingPool(2);
        var jobWaves = new Waves();
        var stealingWaves = new Waves();

        jobWaves.Measure(jobs.ExecuteWork, jobs.ExecuteWork);
        stealingWaves.Measure(stealing.ExecuteWork, stealing.ExecuteWork);

        await Assert.That(jobWaves.EveryItemRan).IsTrue();
        await Assert.That(stealingWaves.EveryItemRan).IsTrue();
    }

    private sealed class Waves
    {
        private readonly StrongBox<int> _first = new();
        private readonly StrongBox<int> _second = new();
        private readonly FirstItem[] _firstItems;
        private readonly SecondItem[] _secondItems;

        public Waves()
        {
            _firstItems = new FirstItem[ItemsPerWave];
            _secondItems = new SecondItem[ItemsPerWave];
            Array.Fill(_firstItems, new FirstItem(_first));
            Array.Fill(_secondItems, new SecondItem(_second));
        }

        // The first wave of each type creates its adapter; every later wave must reuse it.
        public long Measure(Action<IReadOnlyList<FirstItem>> runFirst, Action<IReadOnlyList<SecondItem>> runSecond)
        {
            runFirst(_firstItems);
            runSecond(_secondItems);

            var before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < Alternations; i++)
            {
                runFirst(_firstItems);
                runSecond(_secondItems);
            }
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        public bool EveryItemRan =>
            _first.Value == ItemsPerWave * (Alternations + 1) && _second.Value == ItemsPerWave * (Alternations + 1);
    }

    private readonly struct FirstItem(StrongBox<int> counter) : IWorkItem
    {
        public void Invoke() => Interlocked.Increment(ref counter.Value);
    }

    private readonly struct SecondItem(StrongBox<int> counter) : IWorkItem
    {
        public void Invoke() => Interlocked.Increment(ref counter.Value);
    }
}
