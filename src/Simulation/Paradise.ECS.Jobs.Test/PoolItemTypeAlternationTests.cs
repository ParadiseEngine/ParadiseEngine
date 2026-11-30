using System.Runtime.CompilerServices;

namespace Paradise.ECS.Jobs.Test;

/// <summary>A pool fed alternating work-item types reuses one adapter per type instead of allocating per wave.</summary>
public sealed class PoolItemTypeAlternationTests
{
    private const int ItemsPerWave = 64;
    private const int Alternations = 20;

    [Test]
    public async Task JobWorkerPool_AlternatingItemTypes_RunEveryItemWithoutAllocating()
    {
        using var pool = new JobWorkerPool(2);
        var waves = new Waves();

        var allocated = waves.Measure(pool.ExecuteWork, pool.ExecuteWork);

        await Assert.That(waves.First.Value).IsEqualTo(ItemsPerWave * (Alternations + 1));
        await Assert.That(waves.Second.Value).IsEqualTo(ItemsPerWave * (Alternations + 1));
        await Assert.That(allocated).IsEqualTo(0L);
    }

    [Test]
    public async Task WorkStealingPool_AlternatingItemTypes_RunEveryItemWithoutAllocating()
    {
        using var pool = new WorkStealingPool(2);
        var waves = new Waves();

        var allocated = waves.Measure(pool.ExecuteWork, pool.ExecuteWork);

        await Assert.That(waves.First.Value).IsEqualTo(ItemsPerWave * (Alternations + 1));
        await Assert.That(waves.Second.Value).IsEqualTo(ItemsPerWave * (Alternations + 1));
        await Assert.That(allocated).IsEqualTo(0L);
    }

    [Test]
    public async Task SingleThreadedJobWorkerPool_AlternatingItemTypes_RunEveryItemWithoutAllocating()
    {
        using var pool = new JobWorkerPool(2, null, null, multithreaded: false);
        var waves = new Waves();

        var allocated = waves.Measure(pool.ExecuteWork, pool.ExecuteWork);

        await Assert.That(waves.First.Value).IsEqualTo(ItemsPerWave * (Alternations + 1));
        await Assert.That(waves.Second.Value).IsEqualTo(ItemsPerWave * (Alternations + 1));
        await Assert.That(allocated).IsEqualTo(0L);
    }

    private sealed class Waves
    {
        public readonly StrongBox<int> First = new();
        public readonly StrongBox<int> Second = new();
        private readonly FirstItem[] _firstItems;
        private readonly SecondItem[] _secondItems;

        public Waves()
        {
            _firstItems = new FirstItem[ItemsPerWave];
            _secondItems = new SecondItem[ItemsPerWave];
            Array.Fill(_firstItems, new FirstItem(First));
            Array.Fill(_secondItems, new SecondItem(Second));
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
