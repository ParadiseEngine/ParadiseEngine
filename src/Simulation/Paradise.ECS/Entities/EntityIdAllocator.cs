using System.Runtime.CompilerServices;

namespace Paradise.ECS;

/// <summary>
/// Thread-safe entity ID allocator using atomic operations.
/// Backs <see cref="EntityManager"/> entity creation with fresh-ID and free-slot reuse.
/// </summary>
/// <remarks>
/// Released IDs are a FIFO ring buffer guarded by a monitor: the ID freed longest ago is reused first.
/// Reusing the newest instead would cycle a few hot slots through their versions under churn, so a
/// slot's 24-bit version would wrap, and a long-kept stale handle could match again, far sooner.
/// A concurrent collection allocated a node per release and per copied slot, and snapshot hosts copy
/// every freed ID into a world each tick.
/// </remarks>
public sealed class EntityIdAllocator
{
    private int _nextFreshId;
    private readonly object _freeGate = new();
    private (int Id, uint Version)[] _freeSlots = [];
    private int _freeHead; // Index of the oldest free slot, reused next
    private int _freeCount;
    private readonly int _maxEntityId;

    /// <summary>Creates a new EntityIdAllocator with the specified maximum entity ID.</summary>
    /// <param name="maxEntityId">The maximum entity ID that can be allocated.
    /// Use <see cref="int.MaxValue"/> for no practical limit.</param>
    public EntityIdAllocator(int maxEntityId = int.MaxValue)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxEntityId);
        _maxEntityId = maxEntityId;
    }

    /// <summary>
    /// Atomically reserves an entity ID with its version. Thread-safe.
    /// Fresh IDs get version 1. Reused IDs, the one released longest ago first, get their pre-computed next version.
    /// </summary>
    /// <returns>An entity with a reserved ID and version.</returns>
    /// <exception cref="InvalidOperationException">Thrown if the next fresh ID would exceed the maximum entity ID.</exception>
    public Entity Reserve()
    {
        // With nothing free (read without the monitor) the fresh path stays lock-free; a release racing
        // the read may be missed, as a pop racing a push could miss it.
        if (Volatile.Read(ref _freeCount) > 0)
        {
            lock (_freeGate)
            {
                if (_freeCount > 0)
                {
                    var slot = _freeSlots[_freeHead];
                    if (++_freeHead == _freeSlots.Length) _freeHead = 0;
                    _freeCount--;
                    return new Entity(slot.Id, slot.Version);
                }
            }
        }

        int id = Interlocked.Increment(ref _nextFreshId) - 1;
        if (id > _maxEntityId)
        {
            // Roll back the increment so the allocator stays consistent
            Interlocked.Decrement(ref _nextFreshId);
            throw new InvalidOperationException(
                $"Entity ID {id} exceeds the maximum allowed entity ID {_maxEntityId}.");
        }
        return new Entity(id, 1);
    }

    /// <summary>
    /// Returns a reserved or destroyed entity ID to the free pool.
    /// The caller must provide the next version to use when the ID is reused.
    /// </summary>
    /// <param name="id">The entity ID to release.</param>
    /// <param name="nextVersion">The version to assign when this ID is next reserved.</param>
    public void Release(int id, uint nextVersion)
    {
        lock (_freeGate)
        {
            if (_freeCount == _freeSlots.Length)
            {
                var grown = new (int Id, uint Version)[Math.Max(16, _freeSlots.Length * 2)];
                CopyFreeSlotsInOrder(_freeSlots, _freeHead, _freeCount, grown);
                _freeSlots = grown;
                _freeHead = 0;
            }
            int tail = _freeHead + _freeCount;
            if (tail >= _freeSlots.Length) tail -= _freeSlots.Length;
            _freeSlots[tail] = (id, nextVersion);
            _freeCount++;
        }
    }

    /// <summary>Copies a ring's free slots, oldest first, to the start of <paramref name="destination"/>.</summary>
    private static void CopyFreeSlotsInOrder((int Id, uint Version)[] ring, int head, int count, (int Id, uint Version)[] destination)
    {
        int firstRun = Math.Min(count, ring.Length - head);
        Array.Copy(ring, head, destination, 0, firstRun);
        Array.Copy(ring, 0, destination, firstRun, count - firstRun);
    }

    /// <summary>
    /// Returns the ID that would be assigned to the next fresh entity,
    /// without actually reserving it. Not reliable under concurrent access.
    /// </summary>
    /// <returns>The next fresh entity ID.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int PeekNextFreshId() => Volatile.Read(ref _nextFreshId);

    /// <summary>
    /// Returns the ID that would be assigned by the next <see cref="Reserve"/> call,
    /// considering free slots. Not reliable under concurrent access.
    /// </summary>
    /// <returns>The next entity ID that would be reserved.</returns>
    public int PeekNextId()
    {
        lock (_freeGate)
        {
            if (_freeCount > 0) return _freeSlots[_freeHead].Id;
        }
        return Volatile.Read(ref _nextFreshId);
    }

    /// <summary>Resets the allocator to its initial state.</summary>
    /// <remarks>Call only when no reservations or releases can run concurrently.</remarks>
    public void Clear()
    {
        lock (_freeGate)
        {
            _freeHead = 0;
            _freeCount = 0;
        }
        Volatile.Write(ref _nextFreshId, 0);
    }

    /// <summary>
    /// Empties the free list, sized for <paramref name="freeCapacity"/> releases, and continues fresh IDs at
    /// <paramref name="nextFreshId"/>. A manager clearing its slots then releases each reusable one, in ID order.
    /// </summary>
    /// <remarks>Call only when no reservations or releases can run concurrently.</remarks>
    internal void Restart(int nextFreshId, int freeCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(nextFreshId);
        lock (_freeGate)
        {
            if (_freeSlots.Length < freeCapacity) _freeSlots = new (int, uint)[Math.Max(16, freeCapacity)];
            _freeHead = 0;
            _freeCount = 0;
        }
        Volatile.Write(ref _nextFreshId, nextFreshId);
    }

    /// <summary>
    /// Copies state from the source allocator to this allocator.
    /// Not thread-safe — must be called when no concurrent access is occurring.
    /// </summary>
    /// <param name="source">The source allocator to copy from.</param>
    internal void CopyFrom(EntityIdAllocator source)
    {
        ArgumentNullException.ThrowIfNull(source);
        _nextFreshId = source._nextFreshId;
        // The slots keep their order, so the copy reuses IDs in the order the source would.
        if (_freeSlots.Length < source._freeCount) _freeSlots = new (int, uint)[source._freeSlots.Length];
        CopyFreeSlotsInOrder(source._freeSlots, source._freeHead, source._freeCount, _freeSlots);
        _freeHead = 0;
        _freeCount = source._freeCount;
    }
}
