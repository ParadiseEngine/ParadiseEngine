using System.Runtime.CompilerServices;

namespace Paradise.ECS.Concurrent;

/// <summary>
/// Manages entity identities and atomically reads and writes packed locations.
/// Handles entity creation, destruction, validation, and archetype location using version-based handles.
/// Uses a contiguous array for entity metadata indexed by Entity.Id for O(1) lookups.
/// Array growth uses a lock to prevent wasted allocations.
/// Destroy operations use CAS; callers must coordinate location writes and destruction with array growth.
/// </summary>
public sealed class EntityManager : IEntityManager, IDisposable
{
    private ulong[] _packedLocations; // Uses packed EntityLocation format for lock-free CAS
    private readonly EntityIdAllocator _allocator;
    private readonly MonitorLock _growLock = new();
    private readonly OperationGuard _operationGuard = new();
    private int _disposed; // 0 = not disposed, 1 = disposed
    private int _aliveCount; // Number of currently alive entities (atomic)

    /// <summary>Creates a new EntityManager.</summary>
    /// <param name="initialCapacity">Initial capacity for entity storage.</param>
    /// <param name="maxEntityId">The maximum entity ID that can be allocated.</param>
    public EntityManager(int initialCapacity, int maxEntityId = int.MaxValue)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(initialCapacity, 0);
        _packedLocations = new ulong[initialCapacity];
        _allocator = new EntityIdAllocator(maxEntityId);
    }

    /// <summary>The number of currently alive entities.</summary>
    public int AliveCount => Volatile.Read(ref _aliveCount);

    /// <summary>The current capacity of the entity storage.</summary>
    public int Capacity => Volatile.Read(ref _packedLocations).Length;

    /// <summary>The thread-safe entity ID allocator used by this manager.</summary>
    public EntityIdAllocator Allocator
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _allocator;
    }

    /// <summary>
    /// Returns the ID that would be assigned to the next created entity,
    /// without actually creating it. Used for validation before creation.
    /// Another thread may reserve this ID before creation; the allocator enforces the limit when reserving.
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
    /// Reserves an ID atomically; growing the location array takes a lock.
    /// </summary>
    /// <returns>A valid entity handle.</returns>
    public Entity Create()
    {
        using var _ = _operationGuard.EnterScope();
        ThrowHelper.ThrowIfDisposed(_disposed != 0, this);

        var entity = _allocator.Reserve();
        WriteReservedLocation(entity);
        Interlocked.Increment(ref _aliveCount);
        return entity;
    }

    /// <summary>Ensures capacity and writes the initial location for a reserved entity.</summary>
    private void WriteReservedLocation(Entity entity)
    {
        EnsureCapacity(entity.Id);

        // Write location with retry in case array grows while we're writing.
        while (true)
        {
            var locations = Volatile.Read(ref _packedLocations);
            Volatile.Write(ref locations[entity.Id], new EntityLocation(entity.Version, -1, -1).Packed);

            if (Volatile.Read(ref _packedLocations) == locations)
                break;
        }
    }

    /// <summary>
    /// Destroys the entity associated with the handle.
    /// Increments the version to invalidate the handle and returns the ID to the free pool, or, where
    /// the version would wrap, retires the slot for good so no handle to it can ever match again.
    /// Safe to call multiple times or with invalid/stale handles (no-op).
    /// Uses lock-free CAS for minimal contention.
    /// </summary>
    /// <param name="entity">The entity to destroy.</param>
    public void Destroy(Entity entity)
    {
        if (!entity.IsValid)
            return;

        using var _ = _operationGuard.EnterScope();
        if (_disposed != 0) return;

        // Unsigned compare also rejects negative IDs (deferred-spawn placeholders)
        if ((uint)entity.Id >= (uint)Volatile.Read(ref _packedLocations).Length)
            return;

        // Lock-free CAS loop for atomic read-modify-write
        while (true)
        {
            var locations = Volatile.Read(ref _packedLocations);
            ulong currentPacked = Volatile.Read(ref locations[entity.Id]);
            var current = EntityLocation.FromPacked(currentPacked);

            // A destroyed slot holds its next entity's version; destroying it again would release the ID twice.
            if (!current.MatchesEntity(entity))
                return;

            // Prepare new location with incremented version and invalid archetype, or retire the slot
            var newLocation = EntityLocation.AfterDestroy(current.Version);

            // Atomic compare-and-swap
            ulong original = Interlocked.CompareExchange(
                ref locations[entity.Id],
                newLocation.Packed,
                currentPacked);

            if (original == currentPacked)
            {
                // Successfully destroyed — release to allocator's free pool; a retired slot is never reused
                if (!newLocation.IsRetired)
                    _allocator.Release(entity.Id, newLocation.Version);
                Interlocked.Decrement(ref _aliveCount);
                return;
            }

            // Another writer changed this slot; retry with fresh reads.
        }
    }

    /// <summary>Checks if the entity is currently alive.</summary>
    /// <param name="entity">The entity to check.</param>
    /// <returns>True if the entity is alive, false if destroyed or invalid.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsAlive(Entity entity)
    {
        if (!entity.IsValid)
            return false;

        ThrowHelper.ThrowIfDisposed(_disposed != 0, this);

        var locations = Volatile.Read(ref _packedLocations);
        // Unsigned compare also rejects negative IDs (deferred-spawn placeholders)
        if ((uint)entity.Id >= (uint)locations.Length)
            return false;

        var packed = EntityLocation.FromPacked(Volatile.Read(ref locations[entity.Id]));
        return packed.MatchesEntity(entity);
    }

    /// <summary>
    /// Gets the location data for the specified entity.
    /// The caller must validate the entity is alive before calling this method.
    /// </summary>
    /// <param name="entity">The entity to get location for.</param>
    /// <returns>The entity's location data.</returns>
    /// <exception cref="ObjectDisposedException">Thrown if the manager is disposed.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EntityLocation GetLocation(Entity entity)
    {
        ThrowHelper.ThrowIfDisposed(_disposed != 0, this);
        var locations = Volatile.Read(ref _packedLocations);
        return EntityLocation.FromPacked(Volatile.Read(ref locations[entity.Id]));
    }

    /// <summary>The location for the specified entity ID.</summary>
    /// <param name="entityId">The entity ID.</param>
    /// <returns>The entity location containing version and archetype info.</returns>
    /// <exception cref="ObjectDisposedException">Thrown if the manager is disposed.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EntityLocation GetLocation(int entityId)
    {
        ThrowHelper.ThrowIfDisposed(_disposed != 0, this);
        var locations = Volatile.Read(ref _packedLocations);
        return EntityLocation.FromPacked(Volatile.Read(ref locations[entityId]));
    }

    /// <summary>
    /// Sets the location data for the specified entity.
    /// The caller must validate the entity is alive before calling this method.
    /// </summary>
    /// <param name="entity">The entity to set location for.</param>
    /// <param name="location">The new location data.</param>
    /// <exception cref="ObjectDisposedException">Thrown if the manager is disposed.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetLocation(Entity entity, EntityLocation location)
    {
        ThrowHelper.ThrowIfDisposed(_disposed != 0, this);
        var locations = Volatile.Read(ref _packedLocations);
        Volatile.Write(ref locations[entity.Id], location.Packed);
    }

    /// <summary>The location data for the specified entity if it is alive.</summary>
    /// <param name="entity">The entity to get location for.</param>
    /// <param name="location">The location data if the entity is alive.</param>
    /// <returns>True if the entity is alive and location was retrieved.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetLocation(Entity entity, out EntityLocation location)
    {
        if (!entity.IsValid)
        {
            location = EntityLocation.Invalid;
            return false;
        }

        ThrowHelper.ThrowIfDisposed(_disposed != 0, this);

        var locations = Volatile.Read(ref _packedLocations);
        // Unsigned compare also rejects negative IDs (deferred-spawn placeholders)
        if ((uint)entity.Id >= (uint)locations.Length)
        {
            location = EntityLocation.Invalid;
            return false;
        }

        location = EntityLocation.FromPacked(Volatile.Read(ref locations[entity.Id]));
        if (!location.MatchesEntity(entity))
        {
            location = EntityLocation.Invalid;
            return false;
        }

        return true;
    }

    /// <summary>
    /// Ensures the array has capacity for the given entity id.
    /// Uses lock for thread-safe array growth.
    /// </summary>
    private void EnsureCapacity(int id)
    {
        if (id < Volatile.Read(ref _packedLocations).Length)
            return;

        using var _ = _growLock.EnterScope();

        // Double-check after acquiring lock
        var locations = _packedLocations;
        if (id < locations.Length)
            return;

        // Grow by doubling, ensuring we have room for the new id
        int newCapacity = Math.Max(locations.Length * 2, id + 1);
        var newLocations = new ulong[newCapacity];
        Array.Copy(locations, newLocations, locations.Length);
        Volatile.Write(ref _packedLocations, newLocations);
    }

    /// <summary>Releases all resources used by this instance.</summary>
    public void Dispose()
    {
        if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
            return;

        // Wait for counted create/destroy operations; other accesses must already have stopped.
        _operationGuard.WaitForCompletion();

        _allocator.Clear();
        _packedLocations = [];
        _aliveCount = 0;
    }
}
