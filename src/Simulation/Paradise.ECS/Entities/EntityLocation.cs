using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Paradise.ECS;

/// <summary>
/// Tracks where an entity's component data is stored as a 64-bit packed struct.
/// Maps an entity to its archetype and global index within the archetype.
/// </summary>
/// <remarks>
/// Packing format (64 bits total):
/// - Bits 0-23 (24 bits): Version (0 to 16,777,215)
/// - Bits 24-43 (20 bits): ArchetypeId + 1 (0 = invalid/-1, 1-1,048,575 = 0-1,048,574)
/// - Bits 44-63 (20 bits): GlobalIndex + 1 (0 = invalid/-1, 1-1,048,575 = 0-1,048,574)
///
/// The Version field allows detecting stale entity handles. A destroyed slot carries a marker
/// (<see cref="IsDestroyed"/>) next to the version its next entity will take, so no handle matches it
/// until that entity is created. A slot whose version would wrap past <see cref="MaxVersion"/> is
/// <see cref="Retired"/> instead: destroyed at version 0, so no handle ever matches it, and never reused.
/// ChunkIndex and IndexInChunk can be derived from GlobalIndex using the archetype's EntitiesPerChunk.
/// The 64-bit packed format allows using <see cref="Interlocked.CompareExchange(ref long, long, long)"/>
/// for lock-free atomic updates.
/// </remarks>
[StructLayout(LayoutKind.Explicit, Size = 8)]
public readonly struct EntityLocation : IEquatable<EntityLocation>
{
    private const int VersionBits = 24;
    private const int ArchetypeBits = 20;
    private const int IndexBits = 20;

    private const ulong VersionMask = (1UL << VersionBits) - 1;
    private const ulong ArchetypeMask = (1UL << ArchetypeBits) - 1;
    private const ulong IndexMask = (1UL << IndexBits) - 1;

    private const int ArchetypeShift = VersionBits;
    private const int IndexShift = VersionBits + ArchetypeBits;

    /// <summary>Maximum supported version value (16,777,215).</summary>
    public const uint MaxVersion = (1U << VersionBits) - 1;

    /// <summary>Maximum supported archetype ID (1,048,574).</summary>
    public const int MaxArchetypeId = (1 << ArchetypeBits) - 2; // -1 reserved for invalid

    /// <summary>Maximum supported global index (1,048,574).</summary>
    public const int MaxGlobalIndex = (1 << IndexBits) - 2; // -1 reserved for invalid

    [FieldOffset(0)]
    private readonly ulong _packed;

    /// <summary>Creates a new entity location from raw packed value.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private EntityLocation(ulong packed)
    {
        _packed = packed;
    }

    /// <summary>Creates a new entity location.</summary>
    /// <param name="version">The entity version.</param>
    /// <param name="archetypeId">The archetype ID (-1 for invalid).</param>
    /// <param name="globalIndex">The global index within the archetype (-1 for invalid).</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EntityLocation(uint version, int archetypeId, int globalIndex)
    {
        // Keep the low 24 version bits; values outside that range wrap.
        uint clampedVersion = version & (uint)VersionMask;

        // Offset by 1 so -1 becomes 0, 0 becomes 1, etc.
        ulong packedArchetype = (ulong)(archetypeId + 1) & ArchetypeMask;
        ulong packedIndex = (ulong)(globalIndex + 1) & IndexMask;

        _packed = clampedVersion
            | (packedArchetype << ArchetypeShift)
            | (packedIndex << IndexShift);
    }

    /// <summary>The raw packed value for atomic operations.</summary>
    public ulong Packed
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _packed;
    }

    /// <summary>The entity version.</summary>
    public uint Version
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (uint)(_packed & VersionMask);
    }

    /// <summary>The archetype ID (-1 if invalid).</summary>
    public int ArchetypeId
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (int)((_packed >> ArchetypeShift) & ArchetypeMask) - 1;
    }

    /// <summary>The global index within the archetype (-1 if invalid).</summary>
    public int GlobalIndex
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (int)((_packed >> IndexShift) & IndexMask) - 1;
    }

    /// <summary>Whether this location is valid (has a valid archetype).</summary>
    public bool IsValid
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => ArchetypeId >= 0;
    }

    /// <summary>Creates an entity location from a raw packed value.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static EntityLocation FromPacked(ulong packed) => new(packed);

    /// <summary>
    /// Computes the next version, wrapping around to 1 at <see cref="MaxVersion"/>
    /// (version 0 is reserved for invalid entities).
    /// </summary>
    /// <param name="currentVersion">The current version.</param>
    /// <returns>The next version value.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint NextVersion(uint currentVersion)
    {
        return currentVersion < MaxVersion ? currentVersion + 1 : 1;
    }

    /// <summary>An invalid/empty entity location.</summary>
    public static readonly EntityLocation Invalid = new(0, -1, -1);

    /// <summary>The archetype and index bits of a destroyed slot: archetype -1 with every index bit set.</summary>
    /// <remarks>No live location has them (a live entity has an archetype), and neither has one just created (index -1).</remarks>
    private const ulong DestroyedTag = IndexMask << IndexShift;

    /// <summary>
    /// The location of a slot retired for good: one more version would wrap to 1, and a handle kept
    /// from an earlier cycle could then match again. It is destroyed at version 0, so no handle is alive
    /// in it, and its archetype is -1. It differs from <see cref="Invalid"/> (an unused slot) only in its
    /// index bits.
    /// </summary>
    public static readonly EntityLocation Retired = new(DestroyedTag);

    /// <summary>Whether this is the location of a <see cref="Retired"/> slot.</summary>
    public bool IsRetired
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _packed == DestroyedTag;
    }

    /// <summary>Whether this is the location of a destroyed slot, in which no handle is alive.</summary>
    /// <remarks>
    /// Its <see cref="Version"/> is the version the slot's next entity will take, or 0 when it is <see cref="Retired"/>,
    /// kept so a destructive clear can advance it. Without the marker the slot would read like one whose entity was
    /// created at that version, and a handle built from it would pass as alive.
    /// </remarks>
    public bool IsDestroyed
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (_packed & ~VersionMask) == DestroyedTag;
    }

    /// <summary>
    /// The location a slot holding <paramref name="version"/> takes when its entity is destroyed:
    /// <see cref="IsDestroyed"/> awaiting the next version, or <see cref="Retired"/> where that version would wrap.
    /// </summary>
    /// <param name="version">The slot's current, nonzero version.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static EntityLocation AfterDestroy(uint version)
        => version < MaxVersion ? new EntityLocation(DestroyedTag | (version + 1)) : Retired;

    /// <summary>Whether <paramref name="entity"/>'s handle names the entity alive in this slot.</summary>
    /// <param name="entity">The entity to check.</param>
    /// <returns>
    /// True if the versions match, are nonzero, and the slot is not <see cref="IsDestroyed"/>; this does not
    /// compare entity IDs or require an archetype.
    /// </returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool MatchesEntity(Entity entity)
    {
        return Version == entity.Version && Version > 0 && !IsDestroyed;
    }

    /// <summary>The version a handle to this slot's entity carries: its <see cref="Version"/>, or 0 when no entity is alive in it.</summary>
    public uint HandleVersion
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => IsDestroyed ? 0 : Version;
    }

    /// <inheritdoc />
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Equals(EntityLocation other) => _packed == other._packed;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is EntityLocation other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => _packed.GetHashCode();

    /// <summary>Equality operator.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator ==(EntityLocation left, EntityLocation right) => left.Equals(right);

    /// <summary>Inequality operator.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool operator !=(EntityLocation left, EntityLocation right) => !left.Equals(right);

    /// <inheritdoc />
    public override string ToString()
    {
        return IsValid
            ? $"EntityLocation(Ver: {Version}, Arch: {ArchetypeId}, Index: {GlobalIndex})"
            : IsRetired ? "EntityLocation(Retired)"
            : IsDestroyed ? $"EntityLocation(Destroyed, Next: {Version})"
            : "EntityLocation(Invalid)";
    }
}
