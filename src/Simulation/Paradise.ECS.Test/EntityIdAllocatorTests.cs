namespace Paradise.ECS.Test;

/// <summary>Tests for the order in which <see cref="EntityIdAllocator"/> reuses released IDs.</summary>
public sealed class EntityIdAllocatorTests
{
    /// <summary>The ID released longest ago is reused first, so churn spreads over every free slot
    /// instead of cycling the newest one through its versions (#349).</summary>
    [Test]
    public async Task Reserve_ReusesTheOldestReleasedIdFirst()
    {
        var allocator = new EntityIdAllocator();
        for (int i = 0; i < 4; i++) allocator.Reserve();
        allocator.Release(2, 12);
        allocator.Release(0, 10);
        allocator.Release(3, 13);

        await Assert.That(allocator.PeekNextId()).IsEqualTo(2);
        await Assert.That(allocator.Reserve()).IsEqualTo(new Entity(2, 12));
        await Assert.That(allocator.Reserve()).IsEqualTo(new Entity(0, 10));
        allocator.Release(1, 11);
        await Assert.That(allocator.Reserve()).IsEqualTo(new Entity(3, 13));
        await Assert.That(allocator.Reserve()).IsEqualTo(new Entity(1, 11));
        await Assert.That(allocator.Reserve()).IsEqualTo(new Entity(4, 1));
    }

    /// <summary>Order survives the ring wrapping past its end and then growing while wrapped.</summary>
    [Test]
    public async Task Reserve_KeepsReleaseOrderAcrossWrapAndGrowth()
    {
        var allocator = new EntityIdAllocator();
        const int ids = 40;
        for (int i = 0; i < ids; i++) allocator.Reserve();

        // Fill the initial 16 slots, drain 10 so the head moves on, then release past the end and
        // past capacity so the list grows while its contents wrap.
        var expected = new Queue<int>();
        int next = 0;
        for (; next < 16; next++) { allocator.Release(next, (uint)next + 2); expected.Enqueue(next); }
        for (int i = 0; i < 10; i++)
            await Assert.That(allocator.Reserve().Id).IsEqualTo(expected.Dequeue());
        for (; next < ids; next++) { allocator.Release(next, (uint)next + 2); expected.Enqueue(next); }

        var reserved = new List<Entity>();
        while (expected.Count > 0)
        {
            await Assert.That(allocator.PeekNextId()).IsEqualTo(expected.Peek());
            reserved.Add(allocator.Reserve());
            await Assert.That(reserved[^1].Id).IsEqualTo(expected.Dequeue());
        }
        await Assert.That(reserved.All(e => e.Version == (uint)e.Id + 2)).IsTrue();
        await Assert.That(allocator.Reserve()).IsEqualTo(new Entity(ids, 1));
    }

    /// <summary>A copy of a wrapped ring reuses IDs in the order its source would.</summary>
    [Test]
    public async Task CopyFrom_KeepsTheSourcesReuseOrderWhenItsRingIsWrapped()
    {
        var source = new EntityIdAllocator();
        for (int i = 0; i < 20; i++) source.Reserve();
        for (int i = 0; i < 16; i++) source.Release(i, 2);
        for (int i = 0; i < 12; i++) source.Reserve();
        for (int i = 16; i < 20; i++) source.Release(i, 2); // Wraps to the ring's start

        var copy = new EntityIdAllocator();
        copy.Reserve();
        copy.Release(0, 5);
        copy.CopyFrom(source);

        for (int i = 0; i < 8; i++)
            await Assert.That(copy.Reserve()).IsEqualTo(source.Reserve());
        await Assert.That(copy.Reserve()).IsEqualTo(new Entity(20, 1));
    }

    [Test]
    public async Task Clear_ForgetsFreeSlotsAndRestartsAtZero()
    {
        var allocator = new EntityIdAllocator();
        for (int i = 0; i < 3; i++) allocator.Reserve();
        allocator.Release(1, 2);
        allocator.Release(2, 2);
        allocator.Reserve();

        allocator.Clear();
        allocator.Release(7, 9);

        await Assert.That(allocator.Reserve()).IsEqualTo(new Entity(7, 9));
        await Assert.That(allocator.Reserve()).IsEqualTo(new Entity(0, 1));
    }
}
