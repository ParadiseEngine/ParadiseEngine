namespace Paradise.ECS.Managed.Test;

[ManagedComponent(Snapshot = ManagedSnapshot.Clone)]
public sealed partial class ManagedSingletonCatalog : IManagedClone<ManagedSingletonCatalog>
{
    public int Capacity { get; set; }
    public static ManagedSingletonCatalog Clone(ManagedSingletonCatalog source) => new() { Capacity = source.Capacity };
}

[Component]
public partial struct ManagedSingletonObservation
{
    public int Previous;
    public int Current;
    public Entity Carrier;
}

[Queryable(Singleton = true), With<ManagedSingletonObservation>]
public readonly ref partial struct ManagedSingletonObservationQuery;

public ref partial struct ManagedSingletonGrower : IWorldSystem
{
    public ManagedSingleton<ManagedSingletonCatalog> Catalog;

    public void Execute() => Catalog.Value = new ManagedSingletonCatalog { Capacity = Catalog.Value!.Capacity + 1 };
}

public ref partial struct ManagedSingletonObserver : IWorldSystem
{
    public ManagedSingletonObservationQuery.Singleton Observation;
    public ReadOnlyManagedSingleton<ManagedSingletonCatalog> Previous;
    [CurrentTick] public ReadOnlyManagedSingleton<ManagedSingletonCatalog> Current;

    public void Execute()
    {
        ref var observation = ref Observation.ManagedSingletonObservation;
        observation.Previous = Previous.Value?.Capacity ?? -1;
        observation.Current = Current.Value?.Capacity ?? -1;
        observation.Carrier = Current.Entity;
    }
}

/// <summary>World systems reach a per-world managed object through a singleton field, without a
/// self-handle component (#422).</summary>
public sealed class ManagedSingletonTests
{
    [Test]
    public async Task The_world_finds_the_one_entity_carrying_a_managed_component_null_or_not()
    {
        using var shared = SharedWorldFactory.Create();
        var world = shared.CreateWorld();
        world.Spawn();
        var carrier = world.Spawn();
        world.AddManaged<ManagedSingletonCatalog>(carrier, null);

        await Assert.That(world.GetManagedSingleton<ManagedSingletonCatalog>()).IsEqualTo(carrier);
        await Assert.That(new ReadOnlyManagedSingleton<ManagedSingletonCatalog>(world).Value).IsNull();

        var singleton = new ManagedSingleton<ManagedSingletonCatalog>(world);
        singleton.Set(new ManagedSingletonCatalog { Capacity = 4 });
        await Assert.That(world.GetManaged<ManagedSingletonCatalog>(carrier)!.Capacity).IsEqualTo(4);
        await Assert.That(singleton.Entity).IsEqualTo(carrier);
    }

    [Test]
    [Arguments(0)]
    [Arguments(2)]
    public async Task A_singleton_carried_by_no_entity_or_by_several_fails_to_resolve(int carriers)
    {
        using var shared = SharedWorldFactory.Create();
        var world = shared.CreateWorld();
        for (var i = 0; i < carriers; i++)
            world.AddManaged(world.Spawn(), new ManagedSingletonCatalog());

        await Assert.That(world.GetManagedSingleton<ManagedSingletonCatalog>)
            .Throws<InvalidOperationException>().WithMessageContaining($"{carriers} entities carry it", StringComparison.Ordinal);
        await Assert.That(() => new ManagedSingleton<ManagedSingletonCatalog>(world))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task A_system_writes_through_its_singleton_and_a_snapshot_reader_sees_both_ticks()
    {
        using var shared = SharedWorldFactory.Create();
        var world = shared.CreateWorld();
        var previous = shared.CreateWorld();
        var carrier = world.Spawn();
        world.AddManaged(carrier, new ManagedSingletonCatalog { Capacity = 10 });
        var observer = world.Spawn();
        world.AddComponent(observer, new ManagedSingletonObservation());
        previous.CopyFrom(world);

        using var schedule = SystemSchedule.Create()
            .AddWorld<ManagedSingletonGrower>()
            .AddWorld<ManagedSingletonObserver>()
            .Build(new SnapshotDagScheduler(), new ParallelWaveScheduler());
        schedule.Run(world, previous);

        var observed = world.GetComponent<ManagedSingletonObservation>(observer);
        await Assert.That(world.GetManaged<ManagedSingletonCatalog>(carrier)!.Capacity).IsEqualTo(11);
        await Assert.That(observed.Previous).IsEqualTo(10);
        await Assert.That(observed.Current).IsEqualTo(11);
        await Assert.That(observed.Carrier).IsEqualTo(carrier);
    }

    [Test]
    public async Task A_system_whose_singleton_has_no_carrier_fails_when_it_runs()
    {
        using var shared = SharedWorldFactory.Create();
        var world = shared.CreateWorld();
        using var schedule = SystemSchedule.Create()
            .AddWorld<ManagedSingletonGrower>()
            .Build<ParallelWaveScheduler>();

        await Assert.That(() => schedule.Run(world)).Throws<InvalidOperationException>();
    }
}
