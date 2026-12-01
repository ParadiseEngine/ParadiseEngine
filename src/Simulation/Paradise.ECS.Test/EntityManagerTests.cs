namespace Paradise.ECS.Test;

/// <summary>Tests for EntityManager.</summary>
public sealed class EntityManagerTests
{
    [Test]
    public async Task Create_ReturnsValidEntity()
    {
        var manager = new EntityManager(1024);

        var entity = manager.Create();

        await Assert.That(entity.IsValid).IsTrue();
        await Assert.That(entity.Id).IsGreaterThanOrEqualTo(0);
        await Assert.That(entity.Version).IsEqualTo(1u);
    }

    [Test]
    public async Task Create_MultipleEntities_HaveUniqueIds()
    {
        var manager = new EntityManager(1024);

        var entity1 = manager.Create();
        var entity2 = manager.Create();
        var entity3 = manager.Create();

        await Assert.That(entity1.Id).IsNotEqualTo(entity2.Id);
        await Assert.That(entity2.Id).IsNotEqualTo(entity3.Id);
        await Assert.That(entity1.Id).IsNotEqualTo(entity3.Id);
    }

    [Test]
    public async Task Create_ConsecutiveIds()
    {
        var manager = new EntityManager(1024);

        var e1 = manager.Create();
        var e2 = manager.Create();
        var e3 = manager.Create();

        await Assert.That(e1.Id).IsEqualTo(0);
        await Assert.That(e2.Id).IsEqualTo(1);
        await Assert.That(e3.Id).IsEqualTo(2);
    }

    [Test]
    public async Task IsAlive_NewEntity_ReturnsTrue()
    {
        var manager = new EntityManager(1024);
        var entity = manager.Create();

        var isAlive = manager.IsAlive(entity);

        await Assert.That(isAlive).IsTrue();
    }

    [Test]
    public async Task IsAlive_InvalidEntity_ReturnsFalse()
    {
        var manager = new EntityManager(1024);

        var isAlive = manager.IsAlive(Entity.Invalid);

        await Assert.That(isAlive).IsFalse();
    }

    [Test]
    public async Task IsAlive_DefaultEntity_ReturnsFalse()
    {
        var manager = new EntityManager(1024);

        var isAlive = manager.IsAlive(default);

        await Assert.That(isAlive).IsFalse();
    }

    [Test]
    public async Task Destroy_MakesEntityNotAlive()
    {
        var manager = new EntityManager(1024);
        var entity = manager.Create();

        manager.Destroy(entity);

        var isAlive = manager.IsAlive(entity);
        await Assert.That(isAlive).IsFalse();
    }

    [Test]
    public async Task Destroy_InvalidEntity_DoesNotThrow()
    {
        var manager = new EntityManager(1024);

        manager.Destroy(Entity.Invalid);

        await Assert.That(manager.AliveCount).IsEqualTo(0);
    }

    [Test]
    public async Task Destroy_AlreadyDestroyedEntity_DoesNotThrow()
    {
        var manager = new EntityManager(1024);
        var entity = manager.Create();
        manager.Destroy(entity);

        manager.Destroy(entity); // Double destroy should be safe

        await Assert.That(manager.AliveCount).IsEqualTo(0);
    }

    [Test]
    public async Task Destroy_IncreasesVersion()
    {
        var manager = new EntityManager(1024);
        var entity1 = manager.Create();
        int firstId = entity1.Id;
        uint firstVersion = entity1.Version;

        manager.Destroy(entity1);
        var entity2 = manager.Create(); // Should reuse the slot

        // Same ID (recycled), version should be incremented
        await Assert.That(entity2.Id).IsEqualTo(firstId);
        await Assert.That(entity2.Version).IsGreaterThan(firstVersion);
    }

    [Test]
    public async Task Create_AfterDestroy_ReusesSlot()
    {
        var manager = new EntityManager(1024);
        var entity1 = manager.Create();
        int id1 = entity1.Id;

        manager.Destroy(entity1);
        var entity2 = manager.Create();

        await Assert.That(entity2.Id).IsEqualTo(id1);
        await Assert.That(entity2.Version).IsGreaterThan(entity1.Version);
    }

    /// <summary>A handle at a destroyed slot's pending version is neither alive nor destroyable: the ID is
    /// released once and the alive count stays put (#429).</summary>
    [Test]
    public async Task Destroy_AtADestroyedSlotsPendingVersion_IsANoOp()
    {
        var manager = new EntityManager(1024);
        var entity = manager.Create();
        _ = manager.Create();
        manager.Destroy(entity);
        var pending = new Entity(entity.Id, entity.Version + 1);

        await Assert.That(manager.IsAlive(pending)).IsFalse();
        manager.Destroy(pending);

        await Assert.That(manager.AliveCount).IsEqualTo(1);
        await Assert.That(manager.Create()).IsEqualTo(pending);
        await Assert.That(manager.Create().Id).IsEqualTo(2);
        await Assert.That(manager.IsAlive(pending)).IsTrue();
    }

    [Test]
    public async Task AliveCount_IncrementsOnCreate()
    {
        var manager = new EntityManager(1024);
        int initialCount = manager.AliveCount;

        manager.Create();
        manager.Create();

        await Assert.That(manager.AliveCount).IsEqualTo(initialCount + 2);
    }

    [Test]
    public async Task AliveCount_DecrementsOnDestroy()
    {
        var manager = new EntityManager(1024);
        var entity1 = manager.Create();
        _ = manager.Create();
        int countAfterCreate = manager.AliveCount;

        manager.Destroy(entity1);

        await Assert.That(manager.AliveCount).IsEqualTo(countAfterCreate - 1);
    }

    [Test]
    public async Task AliveCount_ConsistentAfterCreateAndDestroy()
    {
        var manager = new EntityManager(1024);
        int initialCount = manager.AliveCount;

        var entity = manager.Create();
        manager.Destroy(entity);

        await Assert.That(manager.AliveCount).IsEqualTo(initialCount);
    }

    [Test]
    public async Task Create_BeyondInitialCapacity_ExpandsAutomatically()
    {
        var manager = new EntityManager(initialCapacity: 4);

        for (int i = 0; i < 100; i++)
        {
            var entity = manager.Create();
            await Assert.That(entity.IsValid).IsTrue();
        }

        await Assert.That(manager.AliveCount).IsEqualTo(100);
    }

    [Test]
    public async Task Capacity_GrowsAsNeeded()
    {
        var manager = new EntityManager(initialCapacity: 4);
        int initialCapacity = manager.Capacity;

        for (int i = 0; i < 100; i++)
        {
            manager.Create();
        }

        await Assert.That(manager.Capacity).IsGreaterThan(initialCapacity);
        await Assert.That(manager.AliveCount).IsEqualTo(100);
    }

    [Test]
    public async Task IsAlive_StaleHandle_ReturnsFalse()
    {
        var manager = new EntityManager(1024);
        var entity1 = manager.Create();
        manager.Destroy(entity1);
        var entity2 = manager.Create();

        await Assert.That(manager.IsAlive(entity1)).IsFalse();
        await Assert.That(manager.IsAlive(entity2)).IsTrue();
    }

    [Test]
    public async Task Create_ManyEntities_AllValid()
    {
        var manager = new EntityManager(1024);
        const int count = 1000;
        var entities = new Entity[count];

        for (int i = 0; i < count; i++)
        {
            entities[i] = manager.Create();
        }

        for (int i = 0; i < count; i++)
        {
            await Assert.That(entities[i].IsValid).IsTrue();
            await Assert.That(manager.IsAlive(entities[i])).IsTrue();
        }
    }

    [Test]
    public async Task Destroy_ManyEntities_AllDestroyed()
    {
        var manager = new EntityManager(1024);
        const int count = 100;
        var entities = new Entity[count];

        for (int i = 0; i < count; i++)
        {
            entities[i] = manager.Create();
        }

        for (int i = 0; i < count; i++)
        {
            manager.Destroy(entities[i]);
        }

        for (int i = 0; i < count; i++)
        {
            await Assert.That(manager.IsAlive(entities[i])).IsFalse();
        }
        await Assert.That(manager.AliveCount).IsEqualTo(0);
    }

    /// <summary>Spawn-and-despawn churn takes turns through every free ID, so no single slot's version
    /// races toward wrapping while the others sit idle (#349).</summary>
    [Test]
    public async Task CreateDestroyChurn_SpreadsVersionsOverEveryFreeId()
    {
        var manager = new EntityManager(1024);
        var entities = new Entity[4];
        for (int i = 0; i < entities.Length; i++) entities[i] = manager.Create();
        foreach (var entity in entities) manager.Destroy(entity);

        for (int i = 0; i < entities.Length * 3; i++)
            manager.Destroy(manager.Create());

        // Each slot was destroyed once, then reused and destroyed three times: version 1 + 4.
        for (int id = 0; id < entities.Length; id++)
            await Assert.That(manager.GetLocation(id).Version).IsEqualTo(5u);
        await Assert.That(manager.Capacity).IsEqualTo(entities.Length);
    }

    [Test]
    public async Task Clear_DestroysEverythingAndRestartsIdsAtAdvancedVersions()
    {
        var manager = new EntityManager(1024);
        var first = manager.Create();
        manager.Create();

        manager.Clear();

        await Assert.That(manager.AliveCount).IsEqualTo(0);
        // The slots stay, holding the versions that keep old handles dead.
        await Assert.That(manager.Capacity).IsEqualTo(2);
        await Assert.That(manager.IsAlive(first)).IsFalse();
        await Assert.That(manager.PeekNextId()).IsEqualTo(0);
        var reused = manager.Create();
        await Assert.That(reused.Id).IsEqualTo(first.Id);
        await Assert.That(reused.Version).IsEqualTo(EntityLocation.NextVersion(first.Version));
    }

    /// <summary>Gives a live entity's slot the given version, as if it had been reused that many times.</summary>
    private static Entity AtVersion(EntityManager manager, Entity entity, uint version)
    {
        manager.SetLocation(entity.Id, new EntityLocation(version, -1, -1));
        return new Entity(entity.Id, version);
    }

    /// <summary>Destroying an entity at the last version retires its slot: no handle from any cycle
    /// matches it, and its ID is never handed out again (#431).</summary>
    [Test]
    public async Task Destroy_AtTheLastVersion_RetiresTheSlotForGood()
    {
        var manager = new EntityManager(16);
        var last = AtVersion(manager, manager.Create(), EntityLocation.MaxVersion);
        var other = manager.Create();

        manager.Destroy(last);

        await Assert.That(manager.GetLocation(last.Id).IsRetired).IsTrue();
        await Assert.That(manager.IsAlive(last)).IsFalse();
        await Assert.That(manager.IsAlive(new Entity(last.Id, 1))).IsFalse();
        await Assert.That(manager.AliveCount).IsEqualTo(1);
        await Assert.That(manager.PeekNextId()).IsEqualTo(2);

        manager.Destroy(last);
        await Assert.That(manager.AliveCount).IsEqualTo(1);

        manager.Destroy(other);
        var ids = new HashSet<int>();
        for (int i = 0; i < 8; i++)
        {
            var entity = manager.Create();
            ids.Add(entity.Id);
            manager.Destroy(entity);
        }
        await Assert.That(ids.Contains(last.Id)).IsFalse();
        await Assert.That(manager.GetLocation(last.Id).IsRetired).IsTrue();
    }

    /// <summary>Clear retires a slot whose next version would wrap, whether its entity was alive or already
    /// destroyed at the last version, keeps retired slots retired, and restarts IDs over the rest (#431).</summary>
    [Test]
    public async Task Clear_RetiresSlotsAtTheLastVersionAndRestartsIdsOverTheRest()
    {
        var manager = new EntityManager(16);
        var aliveAtLast = AtVersion(manager, manager.Create(), EntityLocation.MaxVersion);
        var destroyedBeforeLast = AtVersion(manager, manager.Create(), EntityLocation.MaxVersion - 1);
        var retiredEarlier = AtVersion(manager, manager.Create(), EntityLocation.MaxVersion);
        var ordinary = manager.Create();
        manager.Destroy(destroyedBeforeLast); // Its slot waits at the last version
        manager.Destroy(retiredEarlier);

        manager.Clear();

        for (int id = 0; id < 3; id++)
            await Assert.That(manager.GetLocation(id).IsRetired).IsTrue();
        await Assert.That(manager.IsAlive(aliveAtLast)).IsFalse();
        await Assert.That(manager.PeekNextId()).IsEqualTo(ordinary.Id);
        var reused = manager.Create();
        await Assert.That(reused).IsEqualTo(new Entity(ordinary.Id, 2));
        await Assert.That(manager.Create()).IsEqualTo(new Entity(4, 1));

        manager.Clear();

        for (int id = 0; id < 3; id++)
            await Assert.That(manager.GetLocation(id).IsRetired).IsTrue();
        await Assert.That(manager.Create()).IsEqualTo(new Entity(ordinary.Id, 3));
        await Assert.That(manager.Create()).IsEqualTo(new Entity(4, 2));
        await Assert.That(manager.Create()).IsEqualTo(new Entity(5, 1));
    }

    /// <summary>A snapshot copy keeps retired slots retired: the copy never hands one out, before or after
    /// its own clear (#431).</summary>
    [Test]
    public async Task CopyFrom_KeepsRetiredSlotsRetired()
    {
        var source = new EntityManager(16);
        source.Destroy(AtVersion(source, source.Create(), EntityLocation.MaxVersion));
        source.Create();

        var copy = new EntityManager(16);
        for (int i = 0; i < 3; i++) copy.Create();
        copy.CopyFrom(source);

        await Assert.That(copy.GetLocation(0).IsRetired).IsTrue();
        await Assert.That(copy.PeekNextId()).IsEqualTo(2);
        await Assert.That(copy.Create().Id).IsEqualTo(2);

        copy.Clear();
        await Assert.That(copy.GetLocation(0).IsRetired).IsTrue();
        await Assert.That(copy.Create().Id).IsEqualTo(1);
    }

    /// <summary>A retired ID counts against the ID limit: once every other ID is taken, the next one is past
    /// the limit, and both the peek and the allocation say so (#431).</summary>
    [Test]
    public async Task RetiredIds_StayUsedUpAtTheIdLimit()
    {
        var manager = new EntityManager(16, maxEntityId: 2);
        var entities = new[] { manager.Create(), manager.Create(), manager.Create() };
        manager.Destroy(AtVersion(manager, entities[1], EntityLocation.MaxVersion));

        await Assert.That(manager.PeekNextId()).IsEqualTo(3);
        await Assert.That(manager.Create).Throws<InvalidOperationException>();

        manager.Clear();

        await Assert.That(manager.Create().Id).IsEqualTo(0);
        await Assert.That(manager.Create().Id).IsEqualTo(2);
        await Assert.That(manager.PeekNextId()).IsEqualTo(3);
        await Assert.That(manager.Create).Throws<InvalidOperationException>();
        await Assert.That(manager.AliveCount).IsEqualTo(2);
    }

    [Test]
    public async Task GetLocation_ReturnsStoredLocation()
    {
        var manager = new EntityManager(1024);
        var entity = manager.Create();
        var location = new EntityLocation(entity.Version, 5, 10);

        manager.SetLocation(entity.Id, location);
        var retrieved = manager.GetLocation(entity.Id);

        await Assert.That(retrieved.Version).IsEqualTo(entity.Version);
        await Assert.That(retrieved.ArchetypeId).IsEqualTo(5);
        await Assert.That(retrieved.GlobalIndex).IsEqualTo(10);
    }

    [Test]
    public async Task SetLocation_UpdatesLocation()
    {
        var manager = new EntityManager(1024);
        var entity = manager.Create();

        manager.SetLocation(entity.Id, new EntityLocation(entity.Version, 1, 2));
        manager.SetLocation(entity.Id, new EntityLocation(entity.Version, 3, 4));

        var location = manager.GetLocation(entity.Id);
        await Assert.That(location.ArchetypeId).IsEqualTo(3);
        await Assert.That(location.GlobalIndex).IsEqualTo(4);
    }

    [Test]
    public async Task Constructor_InvalidCapacity_Throws()
    {
        await Assert.That(() => new EntityManager(0)).ThrowsExactly<ArgumentOutOfRangeException>();
        await Assert.That(() => new EntityManager(-1)).ThrowsExactly<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task Destroy_EntityIdBeyondRange_DoesNotThrow()
    {
        var manager = new EntityManager(1024);
        var fakeEntity = new Entity(9999, 1);

        manager.Destroy(fakeEntity);

        await Assert.That(manager.AliveCount).IsEqualTo(0);
    }

    [Test]
    public async Task IsAlive_EntityIdBeyondRange_ReturnsFalse()
    {
        var manager = new EntityManager(1024);
        var fakeEntity = new Entity(9999, 1);

        await Assert.That(manager.IsAlive(fakeEntity)).IsFalse();
    }
}
