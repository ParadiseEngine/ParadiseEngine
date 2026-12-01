using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Paradise.ECS;

/// <summary>
/// The central ECS world that coordinates entities, components, and systems.
/// Owns entity, archetype and event state while borrowing shared metadata and the chunk manager.
/// Structural operations require owner coordination; scheduled component access follows the declared system access masks.
/// </summary>
/// <typeparam name="TMask">The component mask type implementing IBitSet.</typeparam>
/// <typeparam name="TConfig">The world configuration type.</typeparam>
public sealed class World<TMask, TConfig> : IWorld<TMask, TConfig>
    where TMask : unmanaged, IBitSet<TMask>
    where TConfig : IConfig, new()
{
    private readonly ChunkManager _chunkManager;
    private readonly ArchetypeRegistry<TMask, TConfig> _archetypeRegistry;
    private readonly EntityManager _entityManager;
    private readonly ImmutableArray<ComponentTypeInfo> _typeInfos;
    private readonly WorldEventStore _events = new();
    private Archetype<TMask, TConfig> _emptyArchetype;

    /// <summary>
    /// True while a <see cref="SystemSchedule{TMask,TConfig}"/> is executing waves against this
    /// world. The schedule thread publishes this flag with a volatile write before dispatch and
    /// clears it after workers complete. DEBUG structural-change guards read it with volatile
    /// semantics; it does not provide general synchronization for world access.
    /// </summary>
    private bool _systemRunInProgress;

    /// <summary>The number of currently alive entities.</summary>
    public int EntityCount
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _entityManager.AliveCount;
    }

    /// <summary>Gets all archetypes in this world.</summary>
    internal IReadOnlyList<Archetype<TMask, TConfig>?> Archetypes => _archetypeRegistry.Archetypes;

    /// <summary>
    /// Creates a new ECS world using the specified configuration and shared archetype metadata.
    /// The caller is responsible for disposing the shared metadata and chunk manager.
    /// </summary>
    /// <param name="config">The configuration instance with runtime settings.</param>
    /// <param name="sharedMetadata">The shared archetype metadata to use.</param>
    /// <param name="chunkManager">The chunk manager for memory allocation.</param>
    public World(TConfig config,
                 SharedArchetypeMetadata<TMask, TConfig> sharedMetadata,
                 ChunkManager chunkManager)
    {
        ArgumentNullException.ThrowIfNull(sharedMetadata);
        ArgumentNullException.ThrowIfNull(chunkManager);

        _chunkManager = chunkManager;
        _typeInfos = sharedMetadata.TypeInfos;
        _archetypeRegistry = new ArchetypeRegistry<TMask, TConfig>(sharedMetadata, chunkManager);
        _entityManager = new EntityManager(config.DefaultEntityCapacity, Config<TConfig>.MaxEntityId);

        // Create the empty archetype for componentless entities
        _emptyArchetype = _archetypeRegistry.GetOrCreate(
            (HashedKey<TMask>)TMask.Empty);
    }

    /// <inheritdoc/>
    public void SetSystemRunInProgress(bool running) => Volatile.Write(ref _systemRunInProgress, running);

    void IWorld<TMask, TConfig>.AssertStructuralChangesAllowed(string operation)
        => AssertStructuralChangesAllowed(operation);

    /// <summary>
    /// DEBUG-only guard (same mechanism as <see cref="ThreadAffinity"/>): throws if a structural
    /// change is attempted while a schedule run is in progress. Immediate archetype mutations
    /// mid-run would silently corrupt the chunk iteration of executing systems, so they must go
    /// through an <see cref="EntityCommandBuffer"/> instead. Completely removed in Release builds.
    /// </summary>
    /// <param name="operation">The name of the attempted structural operation, for the error message.</param>
    [Conditional("DEBUG")]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void AssertStructuralChangesAllowed(string operation)
    {
        if (Volatile.Read(ref _systemRunInProgress))
            ThrowStructuralChangeDuringRun(operation);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowStructuralChangeDuringRun(string operation) =>
        throw new InvalidOperationException(
            $"World.{operation} was called while a SystemSchedule run is in progress; " +
            "immediate structural changes would corrupt the iteration of executing systems. " +
            "Structural changes during a schedule run must be recorded on an injected " +
            "EntityCommandBuffer (or deferred to a post-pass).");

    /// <summary>
    /// DEBUG-only guard: throws if a deferred-spawn placeholder from
    /// <see cref="EntityCommandBuffer.Spawn"/> escapes into World methods. Placeholders are only
    /// valid as arguments to commands on the buffer that created them; the real entity exists
    /// only after playback (use <see cref="EntityCommandBuffer.Resolve"/>). Compiled out in
    /// Release builds, where placeholder handles simply fail alive/validation checks.
    /// </summary>
    /// <param name="entity">The entity handle to check.</param>
    [Conditional("DEBUG")]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AssertNotPlaceholder(Entity entity)
    {
        if (entity.IsPlaceholder)
            ThrowPlaceholderEscaped(entity);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowPlaceholderEscaped(Entity entity) =>
        throw new InvalidOperationException(
            $"{entity} is a deferred-spawn placeholder from EntityCommandBuffer.Spawn() and " +
            "cannot be passed to World methods. Placeholders are only valid as arguments to " +
            "commands recorded on the SAME buffer; use EntityCommandBuffer.Resolve() after " +
            "playback to obtain the real entity.");

    /// <summary>
    /// Creates a new entity with no components.
    /// The entity is placed in the empty archetype.
    /// </summary>
    /// <returns>The created entity handle.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Entity Spawn()
    {
        AssertStructuralChangesAllowed(nameof(Spawn));
        // Validate before creating to avoid inconsistent state if limit exceeded
        ThrowHelper.ThrowIfEntityIdExceedsLimit(_entityManager.PeekNextId(), Config<TConfig>.MaxEntityId, TConfig.EntityIdByteSize);
        ThrowHelper.ThrowIfArchetypeFull(_emptyArchetype.EntityCount);
        var entity = _entityManager.Create();
        int globalIndex = _emptyArchetype.AllocateEntity(entity);
        _entityManager.SetLocation(entity.Id, new EntityLocation(entity.Version, _emptyArchetype.Id, globalIndex));
        return entity;
    }

    /// <inheritdoc/>
    public Entity CreateEntity<TBuilder>(TBuilder builder)
        where TBuilder : unmanaged, IComponentsBuilder
    {
        AssertStructuralChangesAllowed(nameof(CreateEntity));

        var mask = TMask.Empty;
        builder.CollectTypes(ref mask);

        // Validate before creating to avoid inconsistent state if limit exceeded
        ThrowHelper.ThrowIfEntityIdExceedsLimit(_entityManager.PeekNextId(), Config<TConfig>.MaxEntityId, TConfig.EntityIdByteSize);

        // Find the target archetype (the empty one for an empty mask) before creating the entity, so a
        // full archetype or registry refuses without leaving an entity behind.
        var archetype = _archetypeRegistry.GetOrCreate((HashedKey<TMask>)mask);
        ThrowHelper.ThrowIfArchetypeFull(archetype.EntityCount);
        var entity = _entityManager.Create();
        PlaceEntityWithComponents(entity, archetype, builder);

        return entity;
    }

    /// <inheritdoc/>
    public Entity CreateEntity(in TMask mask)
    {
        AssertStructuralChangesAllowed(nameof(CreateEntity));

        // Validate before creating to avoid inconsistent state if limit exceeded
        ThrowHelper.ThrowIfEntityIdExceedsLimit(_entityManager.PeekNextId(), Config<TConfig>.MaxEntityId, TConfig.EntityIdByteSize);

        var archetype = _archetypeRegistry.GetOrCreate((HashedKey<TMask>)mask);
        ThrowHelper.ThrowIfArchetypeFull(archetype.EntityCount);
        var entity = _entityManager.Create();
        int globalIndex = archetype.AllocateEntity(entity);
        var (chunkIndex, indexInChunk) = archetype.GetChunkLocation(globalIndex);
        var bytes = _chunkManager.GetBytes(archetype.GetChunk(chunkIndex));
        var layout = archetype.Layout;

        // A live chunk can retain the previous occupant's tail row after despawn or swap-remove.
        // Only default construction clears the stored columns; builders initialize their own values.
        for (int id = layout.MinComponentId; id <= layout.MaxComponentId; id++)
        {
            int baseOffset = layout.GetBaseOffset(new ComponentId(id));
            if (baseOffset < 0)
                continue;

            int size = _typeInfos[id].Size;
            if (size > 0)
                bytes.GetBytesAt(baseOffset + indexInChunk * size, size).Clear();
        }

        _entityManager.SetLocation(entity.Id, new EntityLocation(entity.Version, archetype.Id, globalIndex));

        return entity;
    }

    /// <inheritdoc/>
    public Entity OverwriteEntity<TBuilder>(Entity entity, TBuilder builder)
        where TBuilder : unmanaged, IComponentsBuilder
    {
        AssertStructuralChangesAllowed(nameof(OverwriteEntity));
        var location = GetValidatedLocation(entity);

        var mask = TMask.Empty;
        builder.CollectTypes(ref mask);

        // Refuse a full target before the entity leaves its current row; staying put frees that row first.
        var archetype = _archetypeRegistry.GetOrCreate((HashedKey<TMask>)mask);
        if (archetype.Id != location.ArchetypeId)
            ThrowHelper.ThrowIfArchetypeFull(archetype.EntityCount);

        RemoveFromCurrentArchetype(location);

        PlaceEntityWithComponents(entity, archetype, builder);

        return entity;
    }

    /// <inheritdoc/>
    public Entity AddComponents<TBuilder>(Entity entity, TBuilder builder)
        where TBuilder : unmanaged, IComponentsBuilder
    {
        AssertStructuralChangesAllowed(nameof(AddComponents));
        var location = GetValidatedLocation(entity);

        var newMask = TMask.Empty;
        builder.CollectTypes(ref newMask);

        if (newMask.IsEmpty)
            return entity;

        var sourceArchetype = _archetypeRegistry.GetById(location.ArchetypeId)!;
        var currentMask = sourceArchetype.Layout.ComponentMask;

        var targetMask = currentMask.Or(newMask);

        // If all components already exist, just update values in place
        if (targetMask.Equals(currentMask))
        {
            var (chunkIndex, indexInChunk) = sourceArchetype.GetChunkLocation(location.GlobalIndex);
            var chunkHandle = sourceArchetype.GetChunk(chunkIndex);
            builder.WriteComponents(_chunkManager, sourceArchetype.Layout, chunkHandle, indexInChunk);
            return entity;
        }

        var targetArchetype = _archetypeRegistry.GetOrCreate((HashedKey<TMask>)targetMask);

        int newGlobalIndex = targetArchetype.AllocateEntity(entity);

        var (srcChunkIndex, srcIndexInChunk) = sourceArchetype.GetChunkLocation(location.GlobalIndex);
        var srcChunkHandle = sourceArchetype.GetChunk(srcChunkIndex);

        var (dstChunkIndex, dstIndexInChunk) = targetArchetype.GetChunkLocation(newGlobalIndex);
        var dstChunkHandle = targetArchetype.GetChunk(dstChunkIndex);

        CopySharedComponents(sourceArchetype, targetArchetype, srcChunkHandle, srcIndexInChunk, dstChunkHandle, dstIndexInChunk);
        RemoveFromCurrentArchetype(location);

        var newLocation = new EntityLocation(entity.Version, targetArchetype.Id, newGlobalIndex);
        _entityManager.SetLocation(entity.Id, newLocation);

        // Write new component data (overwrites any duplicates)
        builder.WriteComponents(_chunkManager, targetArchetype.Layout, dstChunkHandle, dstIndexInChunk);

        return entity;
    }

    /// <summary>Places an entity in the specified archetype and writes component data from the builder.</summary>
    private void PlaceEntityWithComponents<TBuilder>(
        Entity entity,
        Archetype<TMask, TConfig> archetype,
        TBuilder builder)
        where TBuilder : IComponentsBuilder
    {
        int globalIndex = archetype.AllocateEntity(entity);
        _entityManager.SetLocation(entity.Id, new EntityLocation(entity.Version, archetype.Id, globalIndex));

        var (chunkIndex, indexInChunk) = archetype.GetChunkLocation(globalIndex);
        var chunkHandle = archetype.GetChunk(chunkIndex);
        builder.WriteComponents(_chunkManager, archetype.Layout, chunkHandle, indexInChunk);
    }

    /// <summary>
    /// Removes an entity from its current archetype.
    /// Updates the moved entity's location if a swap-remove occurred.
    /// </summary>
    private void RemoveFromCurrentArchetype(EntityLocation location)
    {
        var archetype = _archetypeRegistry.GetById(location.ArchetypeId)!;
        int movedEntityId = archetype.RemoveEntity(location.GlobalIndex);

        // If an entity was moved during swap-remove, update its location
        if (movedEntityId >= 0)
        {
            var movedLocation = _entityManager.GetLocation(movedEntityId);
            _entityManager.SetLocation(movedEntityId, new EntityLocation(movedLocation.Version, movedLocation.ArchetypeId, location.GlobalIndex));
        }
    }

    /// <summary>Destroys an entity and removes it from its archetype.</summary>
    /// <param name="entity">The entity to destroy.</param>
    /// <returns>True if the entity was destroyed, false if it was already dead or invalid.</returns>
    public bool Despawn(Entity entity)
    {
        AssertStructuralChangesAllowed(nameof(Despawn));
        if (!IsAlive(entity))
            return false;

        var location = _entityManager.GetLocation(entity.Id);
        if (location.MatchesEntity(entity) && location.ArchetypeId >= 0)
        {
            RemoveFromCurrentArchetype(location);
        }

        _entityManager.Destroy(entity);

        return true;
    }

    /// <summary>Checks if an entity is currently alive.</summary>
    /// <param name="entity">The entity to check.</param>
    /// <returns>True if the entity is alive.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsAlive(Entity entity)
    {
        AssertNotPlaceholder(entity);
        if (!entity.IsValid)
            return false;

        return _entityManager.IsAlive(entity);
    }

    /// <summary>A reference to a component on an entity.</summary>
    /// <typeparam name="T">The component type.</typeparam>
    /// <param name="entity">The entity.</param>
    /// <returns>A reference to the component.</returns>
    /// <exception cref="InvalidOperationException">Entity doesn't have the component.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref T GetComponent<T>(Entity entity) where T : unmanaged, IComponent
    {
        var location = GetValidatedLocation(entity);
        if (!TryGetComponentLocation<T>(location, out var handle, out var offset))
            throw new InvalidOperationException($"Entity {entity} does not have component {typeof(T).Name}.");

        return ref _chunkManager.GetBytes(handle).GetRef<T>(offset);
    }

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetComponent<T>(Entity entity, out T value) where T : unmanaged, IComponent
    {
        value = default;
        if (entity.IsPlaceholder || !IsAlive(entity) ||
            !TryGetComponentLocation<T>(_entityManager.GetLocation(entity.Id), out var handle, out var offset))
        {
            return false;
        }

        value = _chunkManager.GetBytes(handle).GetRef<T>(offset);
        return true;
    }

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TrySetComponent<T>(Entity entity, T value) where T : unmanaged, IComponent
    {
        if (entity.IsPlaceholder || !IsAlive(entity) ||
            !TryGetComponentLocation<T>(_entityManager.GetLocation(entity.Id), out var handle, out var offset))
        {
            return false;
        }

        _chunkManager.GetBytes(handle).GetRef<T>(offset) = value;
        return true;
    }

    /// <summary>Attempts to resolve an entity location to a component storage location.</summary>
    /// <typeparam name="T">The component type.</typeparam>
    /// <param name="location">The validated entity location.</param>
    /// <param name="handle">The chunk handle containing the component.</param>
    /// <param name="offset">The byte offset of the component.</param>
    /// <returns>True if the archetype contains the component.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryGetComponentLocation<T>(EntityLocation location, out ChunkHandle handle, out int offset)
        where T : unmanaged, IComponent
    {
        var archetype = _archetypeRegistry.GetById(location.ArchetypeId);
        if (archetype is null)
        {
            handle = default;
            offset = 0;
            return false;
        }

        var layout = archetype.Layout;
        if (!layout.HasComponent(T.TypeId))
        {
            handle = default;
            offset = 0;
            return false;
        }

        var (chunkIndex, indexInChunk) = archetype.GetChunkLocation(location.GlobalIndex);
        var chunkHandle = archetype.GetChunk(chunkIndex);
        handle = chunkHandle;
        offset = layout.GetBaseOffset(T.TypeId) + indexInChunk * T.Size;
        return true;
    }

    /// <summary>Checks if an entity has a specific component.</summary>
    /// <typeparam name="T">The component type.</typeparam>
    /// <param name="entity">The entity.</param>
    /// <returns>True if the entity has the component.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool HasComponent<T>(Entity entity) where T : unmanaged, IComponent
    {
        if (!IsAlive(entity))
            return false;

        var location = _entityManager.GetLocation(entity.Id);
        var archetype = _archetypeRegistry.GetById(location.ArchetypeId)!;
        return archetype.Layout.HasComponent(T.TypeId);
    }

    /// <summary>Adds a component to an entity. This is a structural change that may move the entity.</summary>
    /// <typeparam name="T">The component type.</typeparam>
    /// <param name="entity">The entity.</param>
    /// <param name="value">The component value.</param>
    /// <exception cref="InvalidOperationException">Entity is not alive or already has the component.</exception>
    public void AddComponent<T>(Entity entity, T value = default) where T : unmanaged, IComponent
    {
        AssertStructuralChangesAllowed(nameof(AddComponent));
        var location = GetValidatedLocation(entity);
        var sourceArchetype = _archetypeRegistry.GetById(location.ArchetypeId)!;

        if (sourceArchetype.Layout.HasComponent(T.TypeId))
            throw new InvalidOperationException($"Entity {entity} already has component {typeof(T).Name}.");

        var targetArchetype = _archetypeRegistry.GetOrCreateWithAdd(sourceArchetype, T.TypeId);

        MoveEntity(entity, location, sourceArchetype, targetArchetype);

        // Skip writes for zero-size tag components (same guard as WithComponent.WriteComponents):
        // empty structs have sizeof=1 in C#, so writing default(T) at the tag's zero base offset
        // would clobber the first byte of the chunk's entity-ID array.
        if (T.Size == 0)
            return;

        // Write the new component value - get updated location
        var updatedLocation = _entityManager.GetLocation(entity.Id);
        var (newChunkIndex, newIndexInChunk) = targetArchetype.GetChunkLocation(updatedLocation.GlobalIndex);
        var newChunkHandle = targetArchetype.GetChunk(newChunkIndex);
        int newOffset = targetArchetype.Layout.GetBaseOffset(T.TypeId) + newIndexInChunk * T.Size;
        _chunkManager.GetBytes(newChunkHandle).GetRef<T>(newOffset) = value;
    }

    /// <summary>Removes a component from an entity. This is a structural change that may move the entity.</summary>
    /// <typeparam name="T">The component type.</typeparam>
    /// <param name="entity">The entity.</param>
    /// <exception cref="InvalidOperationException">Entity is not alive or doesn't have the component.</exception>
    public void RemoveComponent<T>(Entity entity) where T : unmanaged, IComponent
    {
        AssertStructuralChangesAllowed(nameof(RemoveComponent));
        var location = GetValidatedLocation(entity);
        var sourceArchetype = _archetypeRegistry.GetById(location.ArchetypeId)!;

        if (!sourceArchetype.Layout.HasComponent(T.TypeId))
            throw new InvalidOperationException($"Entity {entity} does not have component {typeof(T).Name}.");

        var targetArchetype = _archetypeRegistry.GetOrCreateWithRemove(sourceArchetype, T.TypeId);

        MoveEntity(entity, location, sourceArchetype, targetArchetype);
    }

    /// <summary>
    /// Gets the archetype registry for this world.
    /// Used for building queries via <see cref="QueryBuilder{TMask}"/>.
    /// </summary>
    public ArchetypeRegistry<TMask, TConfig> ArchetypeRegistry
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _archetypeRegistry;
    }

    /// <summary>The component type information array for this world.</summary>
    public ImmutableArray<ComponentTypeInfo> TypeInfos
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _typeInfos;
    }

    /// <summary>Last tick's events, preserved by <see cref="CopyFrom"/> snapshots.</summary>
    public WorldEventStore Events
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _events;
    }

    /// <summary>The chunk manager used for direct component access.</summary>
    public ChunkManager ChunkManager
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _chunkManager;
    }

    /// <summary>The entity manager for entity lifecycle and location tracking.</summary>
    public IEntityManager EntityManager
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _entityManager;
    }

    /// <summary>The thread-safe entity ID allocator backing this world's entity manager.</summary>
    public EntityIdAllocator EntityIdAllocator
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _entityManager.Allocator;
    }

    /// <summary>The Entity handle for a given entity ID.</summary>
    /// <param name="entityId">The entity ID.</param>
    /// <returns>
    /// The handle of the entity alive at that ID, or an invalid handle (version 0) where no entity is:
    /// it never names, now or later, an entity that reuses the ID.
    /// </returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Entity GetEntity(int entityId)
    {
        var location = _entityManager.GetLocation(entityId);
        return new Entity(entityId, location.HandleVersion);
    }

    private void MoveEntity(
        Entity entity,
        EntityLocation location,
        Archetype<TMask, TConfig> source,
        Archetype<TMask, TConfig> target)
    {
        int oldGlobalIndex = location.GlobalIndex;
        var (oldChunkIndex, oldIndexInChunk) = source.GetChunkLocation(oldGlobalIndex);
        var oldChunkHandle = source.GetChunk(oldChunkIndex);

        int newGlobalIndex = target.AllocateEntity(entity);
        var (newChunkIndex, newIndexInChunk) = target.GetChunkLocation(newGlobalIndex);
        var newChunkHandle = target.GetChunk(newChunkIndex);

        CopySharedComponents(source, target, oldChunkHandle, oldIndexInChunk, newChunkHandle, newIndexInChunk);

        int movedEntityId = source.RemoveEntity(oldGlobalIndex);

        // If an entity was moved during swap-remove, update its location
        if (movedEntityId >= 0)
        {
            var movedLocation = _entityManager.GetLocation(movedEntityId);
            _entityManager.SetLocation(movedEntityId, new EntityLocation(movedLocation.Version, movedLocation.ArchetypeId, oldGlobalIndex));
        }

        _entityManager.SetLocation(entity.Id, new EntityLocation(location.Version, target.Id, newGlobalIndex));
    }

    private void CopySharedComponents(
        Archetype<TMask, TConfig> source,
        Archetype<TMask, TConfig> target,
        ChunkHandle srcChunkHandle,
        int srcIndexInChunk,
        ChunkHandle dstChunkHandle,
        int dstIndexInChunk)
    {
        var srcLayout = source.Layout;
        var dstLayout = target.Layout;
        var sharedMask = srcLayout.ComponentMask.And(dstLayout.ComponentMask);

        if (sharedMask.IsEmpty)
            return;

        var srcBytes = _chunkManager.GetBytes(srcChunkHandle);
        var dstBytes = _chunkManager.GetBytes(dstChunkHandle);

        var typeInfos = _typeInfos;

        var action = new CopyComponentsAction<TMask, TConfig>
        {
            TypeInfos = typeInfos,
            SrcLayout = srcLayout,
            DstLayout = dstLayout,
            SrcBytes = srcBytes,
            DstBytes = dstBytes,
            SrcIndexInChunk = srcIndexInChunk,
            DstIndexInChunk = dstIndexInChunk
        };
        sharedMask.ForEach(ref action);
    }

    private ref struct CopyComponentsAction<TM, TC> : IBitAction
        where TM : unmanaged, IBitSet<TM>
        where TC : IConfig, new()
    {
        public ImmutableArray<ComponentTypeInfo> TypeInfos;
        public ImmutableArchetypeLayout<TM, TC> SrcLayout;
        public ImmutableArchetypeLayout<TM, TC> DstLayout;
        public Span<byte> SrcBytes;
        public Span<byte> DstBytes;
        public int SrcIndexInChunk;
        public int DstIndexInChunk;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Invoke(int bitIndex)
        {
            var info = TypeInfos[bitIndex];
            if (info.Size == 0)
                return; // Skip tag components

            var componentId = new ComponentId(bitIndex);
            int srcBaseOffset = SrcLayout.GetBaseOffset(componentId);
            int dstBaseOffset = DstLayout.GetBaseOffset(componentId);

            int srcOffset = srcBaseOffset + SrcIndexInChunk * info.Size;
            int dstOffset = dstBaseOffset + DstIndexInChunk * info.Size;

            var srcData = SrcBytes.GetBytesAt(srcOffset, info.Size);
            var dstData = DstBytes.GetBytesAt(dstOffset, info.Size);
            srcData.CopyTo(dstData);
        }
    }

    /// <summary>Adds a component to an entity using raw bytes. This is a structural change that may move the entity.</summary>
    /// <param name="entity">The entity.</param>
    /// <param name="componentId">The component type ID.</param>
    /// <param name="data">The raw component data bytes. Must match the component's size exactly, or be empty for tag components.</param>
    /// <exception cref="InvalidOperationException">Entity is not alive or already has the component.</exception>
    public void AddComponentRaw(Entity entity, ComponentId componentId, ReadOnlySpan<byte> data)
    {
        AssertStructuralChangesAllowed(nameof(AddComponentRaw));
        int expectedSize = _typeInfos[componentId].Size;
        if (data.Length != expectedSize)
            throw new ArgumentException($"Data size {data.Length} does not match component {componentId} size {expectedSize}.", nameof(data));

        var location = GetValidatedLocation(entity);
        var sourceArchetype = _archetypeRegistry.GetById(location.ArchetypeId)!;

        if (sourceArchetype.Layout.HasComponent(componentId))
            throw new InvalidOperationException($"Entity {entity} already has component {componentId}.");

        var targetArchetype = _archetypeRegistry.GetOrCreateWithAdd(sourceArchetype, componentId);
        MoveEntity(entity, location, sourceArchetype, targetArchetype);

        // Write raw component data if non-empty (skip for tag components)
        if (data.Length > 0)
        {
            var updatedLocation = _entityManager.GetLocation(entity.Id);
            var (newChunkIndex, newIndexInChunk) = targetArchetype.GetChunkLocation(updatedLocation.GlobalIndex);
            var newChunkHandle = targetArchetype.GetChunk(newChunkIndex);
            int newOffset = targetArchetype.Layout.GetBaseOffset(componentId) + newIndexInChunk * expectedSize;
            data.CopyTo(_chunkManager.GetBytes(newChunkHandle).GetBytesAt(newOffset, expectedSize));
        }
    }

    /// <summary>Removes a component from an entity using a raw component ID. This is a structural change that may move the entity.</summary>
    /// <param name="entity">The entity.</param>
    /// <param name="componentId">The component type ID.</param>
    /// <exception cref="InvalidOperationException">Entity is not alive or doesn't have the component.</exception>
    public void RemoveComponentRaw(Entity entity, ComponentId componentId)
    {
        AssertStructuralChangesAllowed(nameof(RemoveComponentRaw));
        var location = GetValidatedLocation(entity);
        var sourceArchetype = _archetypeRegistry.GetById(location.ArchetypeId)!;

        if (!sourceArchetype.Layout.HasComponent(componentId))
            throw new InvalidOperationException($"Entity {entity} does not have component {componentId}.");

        var targetArchetype = _archetypeRegistry.GetOrCreateWithRemove(sourceArchetype, componentId);
        MoveEntity(entity, location, sourceArchetype, targetArchetype);
    }

    /// <summary>Sets a component value on an entity using raw bytes. This is NOT a structural change.</summary>
    /// <param name="entity">The entity.</param>
    /// <param name="componentId">The component type ID.</param>
    /// <param name="data">The raw component data bytes. Must match the component's size exactly.</param>
    /// <exception cref="InvalidOperationException">Entity is not alive or doesn't have the component.</exception>
    public void SetComponentRaw(Entity entity, ComponentId componentId, ReadOnlySpan<byte> data)
    {
        int expectedSize = _typeInfos[componentId].Size;
        if (data.Length != expectedSize)
            throw new ArgumentException($"Data size {data.Length} does not match component {componentId} size {expectedSize}.", nameof(data));

        var location = GetValidatedLocation(entity);
        var archetype = _archetypeRegistry.GetById(location.ArchetypeId)!;

        if (!archetype.Layout.HasComponent(componentId))
            throw new InvalidOperationException($"Entity {entity} does not have component {componentId}.");

        // Skip write for tag components (size 0)
        if (data.Length == 0)
            return;

        var (chunkIndex, indexInChunk) = archetype.GetChunkLocation(location.GlobalIndex);
        var chunkHandle = archetype.GetChunk(chunkIndex);
        int offset = archetype.Layout.GetBaseOffset(componentId) + indexInChunk * expectedSize;
        data.CopyTo(_chunkManager.GetBytes(chunkHandle).GetBytesAt(offset, expectedSize));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private EntityLocation GetValidatedLocation(Entity entity)
    {
        AssertNotPlaceholder(entity);
        if (!entity.IsValid)
            throw new InvalidOperationException("Invalid entity handle.");

        if (!_entityManager.IsAlive(entity))
            throw new InvalidOperationException($"Entity {entity} is not alive.");

        return _entityManager.GetLocation(entity.Id);
    }

    /// <summary>The storage location of an entity.</summary>
    /// <param name="entity">The entity to get the location of.</param>
    /// <returns>The entity's location containing archetype ID and global index.</returns>
    /// <exception cref="InvalidOperationException">Thrown if the entity is invalid or not alive.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public EntityLocation GetLocation(Entity entity) => GetValidatedLocation(entity);

    /// <summary>Removes all entities from this world.</summary>
    /// <remarks>Subsequent spawns restart ID allocation from zero, but at advanced versions: a handle
    /// from before the clear reads as dead and never names the entity that reuses its ID. IDs whose
    /// version would wrap are retired and skipped.</remarks>
    public void Clear()
    {
        AssertStructuralChangesAllowed(nameof(Clear));
        _archetypeRegistry.Clear();
        _entityManager.Clear();
        _events.Clear();

        // Re-create the empty archetype for componentless entities
        _emptyArchetype = _archetypeRegistry.GetOrCreate((HashedKey<TMask>)TMask.Empty);
    }

    /// <summary>
    /// Replaces this world's entities, component data and incoming events with copies of the source's.
    /// Both worlds must share the same SharedArchetypeMetadata (created via the same SharedWorld).
    /// </summary>
    /// <remarks>
    /// Snapshot hosts copy into the same pooled worlds every tick, so this world keeps its archetypes,
    /// their chunks, its cached queries and its free entity IDs' storage and overwrites them: once warm,
    /// a copy allocates nothing. A world holding an archetype the source lacks
    /// releases its archetypes and chunks first. Either way, a query resolved on this world before the
    /// copy reads the copied data in a fresh copy's order.
    /// </remarks>
    /// <param name="source">The source world to copy from.</param>
    /// <exception cref="ArgumentNullException">Thrown if source is null.</exception>
    /// <exception cref="InvalidOperationException">Thrown if worlds don't share the same SharedArchetypeMetadata, or if source is the same as this world.</exception>
    public void CopyFrom(World<TMask, TConfig> source)
    {
        // CopyFrom replaces the destination world's contents — never legal while systems iterate it.
        AssertStructuralChangesAllowed(nameof(CopyFrom));
        ArgumentNullException.ThrowIfNull(source);

        // Validate not self-copy (would overwrite the source while reading it)
        if (ReferenceEquals(this, source))
            throw new InvalidOperationException("Cannot copy a world to itself.");

        // Validate same shared metadata
        if (source._archetypeRegistry.SharedMetadata != _archetypeRegistry.SharedMetadata)
            throw new InvalidOperationException("Worlds must share the same SharedArchetypeMetadata.");

        _entityManager.CopyFrom(source._entityManager);

        _archetypeRegistry.CopyFrom(source._archetypeRegistry);

        // Copy deferred event buffers so one-frame-deferred events ride the snapshot
        _events.Clear();
        _events.CopyFrom(source._events);

        // The empty archetype survives the copy unless the registry released its archetypes for a source lacking one of them
        if (_archetypeRegistry.GetById(_emptyArchetype.Id) != _emptyArchetype)
            _emptyArchetype = _archetypeRegistry.GetOrCreate((HashedKey<TMask>)TMask.Empty);
    }
}
