using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Paradise.ECS;

/// <summary>
/// Manager for entity lifecycle and location tracking.
/// Handles entity creation, destruction, validation, and archetype location using version-based handles.
/// Uses a contiguous list for packed entity metadata indexed by Entity.Id for O(1) lookups.
/// Single-threaded version without concurrent access support.
/// </summary>
public sealed class EntityManager : IEntityManager
{
    private readonly List<ulong> _packedLocations; // Uses packed EntityLocation format for memory efficiency
    private readonly EntityIdAllocator _allocator;
    private int _aliveCount; // Number of currently alive entities

    /// <summary>Creates a new EntityManager.</summary>
    /// <param name="initialCapacity">Initial capacity for entity storage.</param>
    /// <param name="maxEntityId">The maximum entity ID that can be allocated.</param>
    public EntityManager(int initialCapacity, int maxEntityId = int.MaxValue)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(initialCapacity, 0);
        _packedLocations = new List<ulong>(initialCapacity);
        _allocator = new EntityIdAllocator(maxEntityId);
    }

    /// <summary>The number of currently alive entities.</summary>
    public int AliveCount
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _aliveCount;
    }

    /// <summary>The number of initialized entity metadata slots.</summary>
    public int Capacity
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _packedLocations.Count;
    }

    /// <summary>The thread-safe entity ID allocator used by this manager.</summary>
    public EntityIdAllocator Allocator
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _allocator;
    }

    /// <summary>
    /// Returns the ID that would be assigned to the next created entity,
    /// without actually creating it. Used for validation before creation.
    /// </summary>
    /// <returns>The next entity ID that would be allocated.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int PeekNextId()
    {
        return _allocator.PeekNextId();
    }

    /// <summary>
    /// Creates a new entity and returns a handle to it.
    /// The entity has no archetype until components are added.
    /// </summary>
    /// <returns>A valid entity handle.</returns>
    public Entity Create()
    {
        var entity = _allocator.Reserve();
        EnsureCapacity(entity.Id);
        // A reused ID comes with the version its destroyed slot was left at; a fresh one has an unused slot.
        // A retired slot is never released, so the allocator never hands it out.
        Debug.Assert(_packedLocations[entity.Id] == 0
            || EntityLocation.FromPacked(_packedLocations[entity.Id]) is { IsDestroyed: true, IsRetired: false } left
                && left.Version == entity.Version,
            "A reserved ID's slot must be unused or destroyed at the reserved version.");
        _packedLocations[entity.Id] = new EntityLocation(entity.Version, -1, -1).Packed;
        _aliveCount++;
        return entity;
    }

    /// <summary>
    /// Destroys the entity associated with the handle.
    /// Increments the version to invalidate the handle and returns the ID to the free pool, or, where
    /// the version would wrap, retires the slot for good so no handle to it can ever match again.
    /// Safe to call multiple times or with invalid/stale handles (no-op).
    /// </summary>
    /// <param name="entity">The entity to destroy.</param>
    public void Destroy(Entity entity)
    {
        if (!entity.IsValid)
            return;

        // Unsigned compare also rejects negative IDs (deferred-spawn placeholders)
        if ((uint)entity.Id >= (uint)_packedLocations.Count)
            return;

        var location = EntityLocation.FromPacked(_packedLocations[entity.Id]);

        // A destroyed slot holds the version its next entity will take, which a forged or
        // ill-gotten handle could carry; destroying it again would release the ID twice.
        if (!location.MatchesEntity(entity))
            return;

        // Increment version to invalidate all existing handles, clear archetype info
        var destroyed = EntityLocation.AfterDestroy(location.Version);
        _packedLocations[entity.Id] = destroyed.Packed;

        // Release to allocator's free pool; a retired slot is never reused
        if (!destroyed.IsRetired)
            _allocator.Release(entity.Id, destroyed.Version);
        _aliveCount--;
    }

    /// <summary>Checks if the entity is currently alive.</summary>
    /// <param name="entity">The entity to check.</param>
    /// <returns>True if the entity is alive, false if destroyed or invalid.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsAlive(Entity entity)
    {
        if (!entity.IsValid)
            return false;

        // Unsigned compare also rejects negative IDs (deferred-spawn placeholders)
        if ((uint)entity.Id >= (uint)_packedLocations.Count)
            return false;

        return EntityLocation.FromPacked(_packedLocations[entity.Id]).MatchesEntity(entity);
    }

    /// <summary>The location for the specified entity ID.</summary>
    /// <param name="entityId">The entity ID.</param>
    /// <returns>The entity location.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EntityLocation GetLocation(int entityId)
    {
        return EntityLocation.FromPacked(_packedLocations[entityId]);
    }

    /// <summary>Sets the location for the specified entity ID.</summary>
    /// <param name="entityId">The entity ID.</param>
    /// <param name="location">The new location.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetLocation(int entityId, in EntityLocation location)
    {
        _packedLocations[entityId] = location.Packed;
    }

    /// <summary>Ensures the list has enough elements for the given entity id.</summary>
    private void EnsureCapacity(int id)
    {
        int requiredCount = id + 1;
        if (requiredCount <= _packedLocations.Count)
            return;

        _packedLocations.EnsureCapacity(requiredCount);
        for (int i = _packedLocations.Count; i < requiredCount; i++)
        {
            _packedLocations.Add(default);
        }
    }

    /// <summary>Destroys every entity and restarts ID allocation from zero.</summary>
    /// <remarks>
    /// Each slot moves to its next version, as <see cref="Destroy"/> does, so a handle from before the clear
    /// never names the entity that later reuses its ID. A slot whose version would wrap is retired, and
    /// retired slots stay retired. The reusable slots go back to the allocator in ID order, so IDs restart
    /// from zero, stepping over retired ones, and fresh IDs continue past the slots.
    /// </remarks>
    public void Clear()
    {
        var locations = CollectionsMarshal.AsSpan(_packedLocations);
        _allocator.Restart(nextFreshId: locations.Length, freeCapacity: locations.Length);
        for (int i = 0; i < locations.Length; i++)
        {
            var location = EntityLocation.FromPacked(locations[i]);
            if (location.IsRetired)
                continue;
            if (location.Version == 0)
            {
                // An unused slot: its ID would have come fresh, at version 1.
                _allocator.Release(i, 1);
                continue;
            }
            var cleared = EntityLocation.AfterDestroy(location.Version);
            locations[i] = cleared.Packed;
            if (!cleared.IsRetired)
                _allocator.Release(i, cleared.Version);
        }
        _aliveCount = 0;
    }

    /// <summary>Copies all entity state from the source manager to this manager.</summary>
    /// <param name="source">The source EntityManager to copy from.</param>
    internal void CopyFrom(EntityManager source)
    {
        ArgumentNullException.ThrowIfNull(source);

        CollectionsMarshal.SetCount(_packedLocations, source._packedLocations.Count);
        CollectionsMarshal.AsSpan(source._packedLocations).CopyTo(CollectionsMarshal.AsSpan(_packedLocations));

        _allocator.CopyFrom(source._allocator);

        _aliveCount = source._aliveCount;
    }
}
