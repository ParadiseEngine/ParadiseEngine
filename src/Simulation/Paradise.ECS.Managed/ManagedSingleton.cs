namespace Paradise.ECS;

/// <summary>Reads the managed <typeparamref name="T"/> of the one entity that carries it.</summary>
/// <remarks>Resolves its entity when constructed, which a system field does when the system is bound,
/// and throws there unless exactly one entity carries <typeparamref name="T"/>, as a
/// <c>[Queryable(Singleton = true)]</c> view does. Reference-policy objects still require
/// owner-defined mutation discipline.</remarks>
public readonly struct ReadOnlyManagedSingleton<T> where T : class, IManagedComponent
{
    private readonly IManagedWorld _world;

    /// <exception cref="InvalidOperationException">No entity, or more than one, carries <typeparamref name="T"/>.</exception>
    public ReadOnlyManagedSingleton(IManagedWorld world)
    {
        ArgumentNullException.ThrowIfNull(world);
        _world = world;
        Entity = world.GetManagedSingleton<T>();
    }

    /// <summary>The entity that carries <typeparamref name="T"/>.</summary>
    public Entity Entity { get; }

    public T? Value => _world.GetManaged<T>(Entity);
}

/// <summary>Reads and replaces the managed <typeparamref name="T"/> of the one entity that carries it,
/// without structural changes.</summary>
/// <remarks>Resolves its entity when constructed, which a system field does when the system is bound,
/// and throws there unless exactly one entity carries <typeparamref name="T"/>, as a
/// <c>[Queryable(Singleton = true)]</c> view does.</remarks>
public readonly struct ManagedSingleton<T> where T : class, IManagedComponent
{
    private readonly IManagedWorld _world;

    /// <exception cref="InvalidOperationException">No entity, or more than one, carries <typeparamref name="T"/>.</exception>
    public ManagedSingleton(IManagedWorld world)
    {
        ArgumentNullException.ThrowIfNull(world);
        _world = world;
        Entity = world.GetManagedSingleton<T>();
    }

    /// <summary>The entity that carries <typeparamref name="T"/>.</summary>
    public Entity Entity { get; }

    public T? Value
    {
        get => _world.GetManaged<T>(Entity);
        set => _world.SetManaged(Entity, value);
    }

    public void Set(T? value) => _world.SetManaged(Entity, value);
}
