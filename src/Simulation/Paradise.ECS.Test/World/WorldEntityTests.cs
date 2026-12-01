namespace Paradise.ECS.Test;

/// <summary>Tests for World entity lifecycle operations.</summary>
public sealed class WorldEntityTests : IDisposable
{
    private static readonly DefaultConfig s_config = new();
    private readonly ChunkManager _chunkManager = ChunkManager.Create(s_config);
    private readonly SharedArchetypeMetadata<SmallBitSet<ulong>, DefaultConfig> _sharedMetadata = new(ComponentRegistry.Shared.TypeInfos, s_config);
    private readonly World<SmallBitSet<ulong>, DefaultConfig> _world;

    public WorldEntityTests()
    {
        _world = new World<SmallBitSet<ulong>, DefaultConfig>(s_config, _sharedMetadata, _chunkManager);
    }

    public void Dispose()
    {
        _sharedMetadata.Dispose();
        _chunkManager.Dispose();
    }

    #region Spawn Tests

    [Test]
    public async Task Spawn_ReturnsValidEntity()
    {
        var entity = _world.Spawn();

        await Assert.That(entity.IsValid).IsTrue();
        await Assert.That(_world.EntityCount).IsEqualTo(1);
    }

    [Test]
    public async Task Spawn_MultipleEntities_ReturnsUniqueIds()
    {
        var e1 = _world.Spawn();
        var e2 = _world.Spawn();
        var e3 = _world.Spawn();

        await Assert.That(e1.Id).IsNotEqualTo(e2.Id);
        await Assert.That(e2.Id).IsNotEqualTo(e3.Id);
        await Assert.That(e1.Id).IsNotEqualTo(e3.Id);
        await Assert.That(_world.EntityCount).IsEqualTo(3);
    }

    [Test]
    public async Task Spawn_EntityHasVersion1()
    {
        var entity = _world.Spawn();

        await Assert.That(entity.Version).IsEqualTo(1u);
    }

    [Test]
    public async Task Spawn_ExceedsInitialCapacity_ExpandsAutomatically()
    {
        var config = new DefaultConfig { DefaultEntityCapacity = 4 };
        using var chunkManager = ChunkManager.Create(config);
        using var sharedMetadata = new SharedArchetypeMetadata<SmallBitSet<ulong>, DefaultConfig>(ComponentRegistry.Shared.TypeInfos, config);
        var world = new World<SmallBitSet<ulong>, DefaultConfig>(config, sharedMetadata, chunkManager);

        var entities = new Entity[10];
        for (int i = 0; i < entities.Length; i++)
        {
            entities[i] = world.Spawn();
        }

        await Assert.That(world.EntityCount).IsEqualTo(10);
        foreach (var entity in entities)
        {
            await Assert.That(world.IsAlive(entity)).IsTrue();
        }
    }

    #endregion

    #region IsAlive Tests

    [Test]
    public async Task IsAlive_ValidEntity_ReturnsTrue()
    {
        var entity = _world.Spawn();

        var isAlive = _world.IsAlive(entity);

        await Assert.That(isAlive).IsTrue();
    }

    [Test]
    public async Task IsAlive_InvalidEntity_ReturnsFalse()
    {
        var invalid = default(Entity);

        var isAlive = _world.IsAlive(invalid);

        await Assert.That(isAlive).IsFalse();
    }

    [Test]
    public async Task IsAlive_EntityInvalid_ReturnsFalse()
    {
        var isAlive = _world.IsAlive(Entity.Invalid);

        await Assert.That(isAlive).IsFalse();
    }

    #endregion

    #region Despawn Tests

    [Test]
    public async Task Despawn_ValidEntity_ReturnsTrue()
    {
        var entity = _world.Spawn();

        var result = _world.Despawn(entity);

        await Assert.That(result).IsTrue();
        await Assert.That(_world.EntityCount).IsEqualTo(0);
    }

    [Test]
    public async Task Despawn_SameEntityTwice_SecondReturnsFalse()
    {
        var entity = _world.Spawn();

        var first = _world.Despawn(entity);
        var second = _world.Despawn(entity);

        await Assert.That(first).IsTrue();
        await Assert.That(second).IsFalse();
    }

    [Test]
    public async Task Despawn_InvalidEntity_ReturnsFalse()
    {
        var invalid = default(Entity);

        var result = _world.Despawn(invalid);

        await Assert.That(result).IsFalse();
    }

    [Test]
    public async Task Despawn_MakesEntityNotAlive()
    {
        var entity = _world.Spawn();
        _world.Despawn(entity);

        var isAlive = _world.IsAlive(entity);

        await Assert.That(isAlive).IsFalse();
    }

    [Test]
    public async Task Spawn_AfterDespawn_ReusesId()
    {
        var e1 = _world.Spawn();
        var id1 = e1.Id;
        _world.Despawn(e1);

        var e2 = _world.Spawn();

        await Assert.That(e2.Id).IsEqualTo(id1);
        await Assert.That(e2.Version).IsGreaterThan(e1.Version);
    }

    [Test]
    public async Task Despawn_EntityWithComponents_Succeeds()
    {
        var entity = _world.Spawn();
        _world.AddComponent(entity, new TestPosition { X = 10, Y = 20, Z = 30 });

        var result = _world.Despawn(entity);

        await Assert.That(result).IsTrue();
        await Assert.That(_world.EntityCount).IsEqualTo(0);
    }

    #endregion

    #region Swap-Remove Tests

    [Test]
    public async Task Despawn_SwapRemove_UpdatesMovedEntityLocation()
    {
        // Create 3 entities in the same archetype
        var entityA = _world.Spawn();
        _world.AddComponent(entityA, new TestPosition { X = 100 });

        var entityB = _world.Spawn();
        _world.AddComponent(entityB, new TestPosition { X = 200 });

        var entityC = _world.Spawn();
        _world.AddComponent(entityC, new TestPosition { X = 300 });

        // Despawn entityA (index 0) - entityC should be swapped to index 0
        _world.Despawn(entityA);

        // Add a new entity that will take the old slot
        var entityD = _world.Spawn();
        _world.AddComponent(entityD, new TestPosition { X = 400 });

        // entityB, entityC, and entityD should all be alive
        await Assert.That(_world.IsAlive(entityB)).IsTrue();
        await Assert.That(_world.IsAlive(entityC)).IsTrue();
        await Assert.That(_world.IsAlive(entityD)).IsTrue();

        // The critical test: entityC's location should be updated after swap-remove
        var posB = _world.GetComponent<TestPosition>(entityB).X;
        var posC = _world.GetComponent<TestPosition>(entityC).X;
        var posD = _world.GetComponent<TestPosition>(entityD).X;

        await Assert.That(posB).IsEqualTo(200f);
        await Assert.That(posC).IsEqualTo(300f);
        await Assert.That(posD).IsEqualTo(400f);
    }

    #endregion

    #region Clear Tests

    [Test]
    public async Task Clear_RemovesAllEntities()
    {
        var e1 = _world.Spawn();
        _ = _world.Spawn();
        _world.AddComponent(e1, new TestPosition { X = 1 });

        _world.Clear();

        await Assert.That(_world.EntityCount).IsEqualTo(0);
    }

    [Test]
    public async Task Clear_ThenSpawn_CreatesValidEntity()
    {
        var e1 = _world.Spawn();
        _world.AddComponent(e1, new TestPosition { X = 10 });

        _world.Clear();

        // Spawn new entity after clear - this should work correctly
        var e2 = _world.Spawn();

        await Assert.That(_world.EntityCount).IsEqualTo(1);
        await Assert.That(_world.IsAlive(e2)).IsTrue();
    }

    [Test]
    public async Task Clear_ThenSpawn_CanAddComponents()
    {
        // Spawn initial entity with component
        var e1 = _world.Spawn();
        _world.AddComponent(e1, new TestPosition { X = 10 });

        _world.Clear();

        // Spawn new entity and add component after clear
        var e2 = _world.Spawn();
        _world.AddComponent(e2, new TestPosition { X = 20 });

        await Assert.That(_world.HasComponent<TestPosition>(e2)).IsTrue();
        var pos = _world.GetComponent<TestPosition>(e2);
        await Assert.That(pos.X).IsEqualTo(20f);
    }

    /// <summary>Clear restarts ID allocation but advances versions, so a handle from before it,
    /// bare or wrapped, never names the entity that reuses its ID (#349).</summary>
    [Test]
    public async Task Clear_ThenSpawn_ReusesIdsButOldHandlesNeverAliasTheirSuccessors()
    {
        var kept = _world.Spawn();
        var destroyed = _world.Spawn();
        _world.Despawn(destroyed);
        var wrapped = new WorldEntity(_world, kept);

        _world.Clear();
        var first = _world.Spawn();
        var second = _world.Spawn();

        await Assert.That(first.Id).IsEqualTo(kept.Id);
        await Assert.That(second.Id).IsEqualTo(destroyed.Id);
        await Assert.That(first).IsNotEqualTo(kept);
        await Assert.That(_world.IsAlive(kept)).IsFalse();
        await Assert.That(_world.IsAlive(destroyed)).IsFalse();
        await Assert.That(wrapped.IsAlive).IsFalse();
        await Assert.That(_world.IsAlive(first)).IsTrue();
        await Assert.That(_world.IsAlive(second)).IsTrue();
    }

    /// <summary>Despawning an entity at the last version retires its ID: the handle, wrapped or rebuilt from
    /// the ID, stays dead, and no spawn reuses the ID, before or after a clear (#431).</summary>
    [Test]
    public async Task Despawn_AtTheLastVersion_RetiresTheIdForGood()
    {
        var spawned = _world.Spawn();
        _world.AddComponent(spawned, new TestPosition { X = 1 });
        var location = _world.GetLocation(spawned);
        ((EntityManager)_world.EntityManager).SetLocation(spawned.Id,
            new EntityLocation(EntityLocation.MaxVersion, location.ArchetypeId, location.GlobalIndex));
        var last = new Entity(spawned.Id, EntityLocation.MaxVersion);
        var wrapped = new WorldEntity(_world, last);

        _world.Despawn(last);

        await Assert.That(_world.IsAlive(last)).IsFalse();
        await Assert.That(_world.IsAlive(new Entity(last.Id, 1))).IsFalse();
        await Assert.That(wrapped.IsAlive).IsFalse();
        await Assert.That(_world.GetEntity(last.Id).IsValid).IsFalse();

        var ids = new HashSet<int>();
        for (int i = 0; i < 4; i++)
        {
            var churn = _world.Spawn();
            ids.Add(churn.Id);
            _world.Despawn(churn);
        }
        _world.Clear();
        for (int i = 0; i < 4; i++)
            ids.Add(_world.Spawn().Id);

        await Assert.That(ids.Contains(last.Id)).IsFalse();
        await Assert.That(_world.IsAlive(last)).IsFalse();
        await Assert.That(_world.EntityCount).IsEqualTo(4);
    }

    /// <summary>GetEntity on a dead ID returns an invalid handle, so nothing reaches the dead slot through it,
    /// and despawning it, or a forged handle at the slot's pending version, releases nothing (#429).</summary>
    [Test]
    public async Task GetEntity_OnADeadId_ReturnsAHandleThatIsNotAlive()
    {
        var spawned = _world.Spawn();
        var other = _world.Spawn();
        _world.Despawn(spawned);

        var fromId = _world.GetEntity(spawned.Id);
        var forged = new Entity(spawned.Id, spawned.Version + 1);

        await Assert.That(fromId.IsValid).IsFalse();
        await Assert.That(_world.IsAlive(fromId)).IsFalse();
        await Assert.That(_world.IsAlive(forged)).IsFalse();
        await Assert.That(_world.HasComponent<TestPosition>(forged)).IsFalse();
        await Assert.That(_world.Despawn(fromId)).IsFalse();
        _world.Despawn(forged);
        await Assert.That(_world.EntityCount).IsEqualTo(1);

        // The ID was released once, so it is reused once, at the pending version, and the handle
        // taken while the slot was dead does not come alive with it.
        var reused = _world.Spawn();
        var fresh = _world.Spawn();
        await Assert.That(reused).IsEqualTo(forged);
        await Assert.That(fresh.Id).IsNotEqualTo(reused.Id);
        await Assert.That(fresh.Id).IsNotEqualTo(other.Id);
        await Assert.That(_world.IsAlive(fromId)).IsFalse();
        await Assert.That(_world.GetEntity(reused.Id)).IsEqualTo(reused);
        await Assert.That(_world.EntityCount).IsEqualTo(3);
    }

    /// <summary>After a clear the allocator restarts at ID 0; despawning through GetEntity(0) must not put
    /// that ID on the free list a second time, or the next two spawns would share it (#429).</summary>
    [Test]
    public async Task GetEntity_AfterClear_CannotReleaseAnIdTwice()
    {
        _world.Spawn();
        _world.Spawn();
        _world.Clear();

        _world.Despawn(_world.GetEntity(0));
        var first = _world.Spawn();
        var second = _world.Spawn();

        await Assert.That(first).IsNotEqualTo(second);
        await Assert.That(first.Id).IsNotEqualTo(second.Id);
        await Assert.That(_world.IsAlive(first)).IsTrue();
        await Assert.That(_world.IsAlive(second)).IsTrue();
        await Assert.That(_world.EntityCount).IsEqualTo(2);
        await Assert.That(_world.EntityManager.AliveCount).IsEqualTo(2);
    }

    /// <summary>An archetype fills at the last index a packed location can hold; one more spawn is
    /// refused before an entity is created, instead of wrapping into a corrupt location (#349).</summary>
    [Test]
    public async Task Spawn_IntoAFullArchetype_IsRefusedWithoutCreatingAnEntity()
    {
        for (int i = 0; i <= EntityLocation.MaxGlobalIndex; i++)
            _world.Spawn();
        var last = _world.GetEntity(EntityLocation.MaxGlobalIndex);
        int nextId = _world.EntityManager.PeekNextId();

        await Assert.That(_world.Spawn).Throws<InvalidOperationException>();
        await Assert.That(() => _world.CreateEntity(SmallBitSet<ulong>.Empty)).Throws<InvalidOperationException>();

        await Assert.That(_world.EntityCount).IsEqualTo(EntityLocation.MaxGlobalIndex + 1);
        await Assert.That(_world.EntityManager.PeekNextId()).IsEqualTo(nextId);
        await Assert.That(_world.GetLocation(last).GlobalIndex).IsEqualTo(EntityLocation.MaxGlobalIndex);
        _world.Despawn(last);
        await Assert.That(_world.IsAlive(_world.Spawn())).IsTrue();
    }

    /// <summary>Overwriting an entity into a full archetype is refused while the entity still holds its
    /// own row and components.</summary>
    [Test]
    public async Task OverwriteEntity_IntoAFullArchetype_IsRefusedBeforeTheEntityMoves()
    {
        var mask = SmallBitSet<ulong>.Empty.Set(TestPosition.TypeId);
        for (int i = 0; i <= EntityLocation.MaxGlobalIndex; i++)
            _world.CreateEntity(mask);
        var other = _world.Spawn();
        _world.AddComponent(other, new TestHealth { Current = 7, Max = 9 });
        var before = _world.GetLocation(other);

        await Assert.That(() => _world.OverwriteEntity(other, EntityBuilder.Create().Add(new TestPosition { X = 1 })))
            .Throws<InvalidOperationException>();

        await Assert.That(_world.GetLocation(other)).IsEqualTo(before);
        await Assert.That(_world.GetComponent<TestHealth>(other).Current).IsEqualTo(7);
        await Assert.That(_world.HasComponent<TestPosition>(other)).IsFalse();
    }

    [Test]
    public async Task Clear_ThenSpawn_HasComponentReturnsFalse()
    {
        var e1 = _world.Spawn();
        _world.AddComponent(e1, new TestPosition { X = 10 });

        _world.Clear();

        // Spawn new entity after clear - HasComponent should work
        var e2 = _world.Spawn();

        await Assert.That(_world.HasComponent<TestPosition>(e2)).IsFalse();
    }

    #endregion
}
