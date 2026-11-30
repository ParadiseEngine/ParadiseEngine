using System.Globalization;
using System.Text;

namespace Paradise.ECS.Jobs.Test;

/// <summary>Spawns one entity per Health holder through a placeholder chain; spawned entities carry Y = -1.</summary>
/// <remarks>Throws on <see cref="SchedulerEcbCoverageTests.ThrowingHealth"/> so a run can fail mid-wave.</remarks>
public ref partial struct EcbSpawnPerHealthSystem : IEntitySystem
{
    public ref readonly TestHealth Health;
    public EntityCommandBuffer Commands;

    public void Execute()
    {
        if (Health.Current == SchedulerEcbCoverageTests.ThrowingHealth)
            throw new InvalidOperationException("Recording system failed mid-wave.");

        var spawned = Commands.Spawn();
        Commands.AddComponent(spawned, new TestPosition { X = Health.Current, Y = 0 });
        Commands.SetComponent(spawned, new TestPosition { X = Health.Current, Y = -1 });
        Commands.AddComponent<TestTag>(spawned);
    }
}

/// <summary>Despawns every entity a previous run's <see cref="EcbSpawnPerHealthSystem"/> spawned.</summary>
public ref partial struct EcbDespawnSpawnedSystem : IEntitySystem
{
    public Entity Entity;
    public ref readonly TestPosition Position;
    public EntityCommandBuffer Commands;

    public void Execute()
    {
        if (Position.Y < 0)
            Commands.Despawn(Entity);
    }
}

/// <summary>Wave 1: moves an entity from the Health+Velocity archetype to Velocity+Damage through the ECB.</summary>
public ref partial struct EcbConvertHealthToDamageSystem : IEntitySystem
{
    public Entity Entity;
    public ref readonly TestHealth Health;
    public ref readonly TestVelocity Velocity;
    public EntityCommandBuffer Commands;

    public void Execute()
    {
        Commands.RemoveComponent<TestHealth>(Entity);
        Commands.AddComponent(Entity, new TestDamage { Amount = (int)Velocity.X });
    }
}

/// <summary>Wave 2: doubles Damage in place; sees only entities that carried Damage when the run began.</summary>
[After<EcbConvertHealthToDamageSystem>]
public ref partial struct EcbDoubleDamageSystem : IEntitySystem
{
    public ref TestDamage Damage;

    public void Execute() => Damage = new TestDamage { Amount = Damage.Amount * 2 };
}

/// <summary>Wave 1: first of two conflicting deferred writers of Damage.</summary>
public ref partial struct EcbFirstDamageWriterSystem : IEntitySystem
{
    public Entity Entity;
    public ref readonly TestVelocity Velocity;
    public ref readonly TestDamage Damage;
    public EntityCommandBuffer Commands;

    public void Execute() => Commands.SetComponent(Entity, new TestDamage { Amount = 1 });
}

/// <summary>Wave 2: the later writer, whose deferred write must win in playback order.</summary>
[After<EcbFirstDamageWriterSystem>]
public ref partial struct EcbSecondDamageWriterSystem : IEntitySystem
{
    public Entity Entity;
    public ref readonly TestVelocity Velocity;
    public ref readonly TestDamage Damage;
    public EntityCommandBuffer Commands;

    public void Execute() => Commands.SetComponent(Entity, new TestDamage { Amount = 2 });
}

/// <summary>Wave 2: removes Velocity from odd-id entities, interleaving structural changes with spawns.</summary>
[After<EcbSpawnPerHealthSystem>]
public ref partial struct EcbRemoveOddVelocitySystem : IEntitySystem
{
    public Entity Entity;
    public ref readonly TestVelocity Velocity;
    public ref readonly TestDamage Damage;
    public EntityCommandBuffer Commands;

    public void Execute()
    {
        if ((Entity.Id & 1) == 1)
            Commands.RemoveComponent<TestVelocity>(Entity);
    }
}

/// <summary>
/// Command-buffer flows under the job wave schedulers: every work item records into its own rented
/// buffer on a worker thread, and the schedule plays them back in (wave, system, chunk) order after the
/// last wave. These run the same flows as the sequential scheduler and must produce the same world.
/// </summary>
public sealed class SchedulerEcbCoverageTests
{
    internal const int ThrowingHealth = int.MinValue;

    private const int WorkerCount = 3;

    public static IEnumerable<Func<SchedulerKind>> Schedulers()
    {
        yield return () => SchedulerKind.Job;
        yield return () => SchedulerKind.WorkStealing;
    }

    public enum SchedulerKind
    {
        Sequential,
        Job,
        WorkStealing,
    }

    [Test]
    [MethodDataSource(nameof(Schedulers))]
    public async Task EcbHeavyRuns_SpawnAndDespawnEveryEntityExactlyOnce(SchedulerKind kind)
    {
        const int healthCount = 1500;
        const int runs = 6;
        using var harness = new Harness(kind);
        var world = harness.World;
        for (int i = 0; i < healthCount; i++)
        {
            var e = world.Spawn();
            world.AddComponent(e, new TestHealth { Current = i, Max = i });
            if (i % 4 == 0)
                world.AddComponent<TestTag>(e);
        }

        using var schedule = SystemSchedule.Create()
            .Add<EcbSpawnPerHealthSystem>()
            .Add<EcbDespawnSpawnedSystem>()
            .Build(harness.Scheduler);

        for (int run = 0; run < runs; run++)
        {
            schedule.Run(world);

            var spawnedX = SpawnedPositions(world);
            await Assert.That(spawnedX.Count).IsEqualTo(healthCount);
            for (int i = 0; i < healthCount; i++)
                await Assert.That(spawnedX[i]).IsEqualTo((float)i);
        }

        await Assert.That(AliveCount(world)).IsEqualTo(healthCount * 2);
    }

    [Test]
    [MethodDataSource(nameof(Schedulers))]
    public async Task StructuralChangesRecordedInAWave_ReachLaterWavesOnTheNextRun(SchedulerKind kind)
    {
        const int count = 400;
        using var harness = new Harness(kind);
        var world = harness.World;
        var entities = new Entity[count];
        for (int i = 0; i < count; i++)
        {
            entities[i] = world.Spawn();
            world.AddComponent(entities[i], new TestHealth { Current = 1, Max = 1 });
            world.AddComponent(entities[i], new TestVelocity { X = i + 1 });
        }

        using var schedule = SystemSchedule.Create()
            .Add<EcbConvertHealthToDamageSystem>()
            .Add<EcbDoubleDamageSystem>()
            .Build(harness.Scheduler);

        schedule.Run(world);
        for (int i = 0; i < count; i++)
        {
            await Assert.That(world.HasComponent<TestHealth>(entities[i])).IsFalse();
            await Assert.That(world.GetComponent<TestDamage>(entities[i]).Amount).IsEqualTo(i + 1);
        }

        schedule.Run(world);
        for (int i = 0; i < count; i++)
            await Assert.That(world.GetComponent<TestDamage>(entities[i]).Amount).IsEqualTo((i + 1) * 2);
    }

    [Test]
    [MethodDataSource(nameof(Schedulers))]
    public async Task ManyRecordingWorkItems_RentAndRecycleBuffersAcrossRuns(SchedulerKind kind)
    {
        const int archetypes = 16;
        const int perArchetype = 600;
        const int runs = 12;
        using var harness = new Harness(kind);
        var world = harness.World;
        for (int i = 0; i < archetypes * perArchetype; i++)
        {
            var e = world.Spawn();
            world.AddComponent(e, new TestHealth { Current = i, Max = i });
            var shape = i % archetypes;
            if ((shape & 1) != 0) world.AddComponent<TestTag>(e);
            if ((shape & 2) != 0) world.AddComponent(e, new TestVelocity { X = 1 });
            if ((shape & 4) != 0) world.AddComponent(e, new TestDamage { Amount = 3 });
            if ((shape & 8) != 0) world.AddComponent(e, new TestPosition { X = i, Y = 1 });
        }

        using var schedule = SystemSchedule.Create()
            .Add<EcbSpawnPerHealthSystem>()
            .Add<EcbDespawnSpawnedSystem>()
            .Build(harness.Scheduler);

        for (int r = 0; r < runs; r++)
            schedule.Run(world);

        await Assert.That(SpawnedPositions(world).Count).IsEqualTo(archetypes * perArchetype);
    }

    [Test]
    [MethodDataSource(nameof(Schedulers))]
    public async Task ParallelPlayback_MatchesSequential_IncludingEntityIds(SchedulerKind kind)
    {
        var expected = RunDeterminismScenario(SchedulerKind.Sequential);
        await Assert.That(expected.Length).IsGreaterThan(0);

        for (int i = 0; i < 10; i++)
            await Assert.That(RunDeterminismScenario(kind)).IsEqualTo(expected);
    }

    [Test]
    [MethodDataSource(nameof(Schedulers))]
    public async Task FailedRun_DiscardsEveryRecordedCommand_AndTheScheduleRecovers(SchedulerKind kind)
    {
        const int count = 500;
        using var harness = new Harness(kind);
        var world = harness.World;
        var entities = new Entity[count];
        for (int i = 0; i < count; i++)
        {
            entities[i] = world.Spawn();
            world.AddComponent(entities[i], new TestHealth { Current = i, Max = i });
        }
        world.GetComponent<TestHealth>(entities[count / 2]) = new TestHealth { Current = ThrowingHealth };

        using var schedule = SystemSchedule.Create()
            .Add<EcbSpawnPerHealthSystem>()
            .Build(harness.Scheduler);

        await Assert.That(() => schedule.Run(world)).Throws<AggregateException>();
        await Assert.That(SpawnedPositions(world).Count).IsEqualTo(0);
        await Assert.That(AliveCount(world)).IsEqualTo(count);

        world.GetComponent<TestHealth>(entities[count / 2]) = new TestHealth { Current = count / 2 };
        schedule.Run(world);

        await Assert.That(SpawnedPositions(world).Count).IsEqualTo(count);
        await Assert.That(AliveCount(world)).IsEqualTo(count * 2);
    }

    private static string RunDeterminismScenario(SchedulerKind kind)
    {
        using var harness = new Harness(kind);
        var world = harness.World;
        for (int i = 0; i < 300; i++)
        {
            var e = world.Spawn();
            switch (i % 3)
            {
                case 0:
                    world.AddComponent(e, new TestHealth { Current = i, Max = 100 + i });
                    break;
                case 1:
                    world.AddComponent(e, new TestVelocity { X = i, Y = 2 * i });
                    world.AddComponent(e, new TestDamage { Amount = -1 });
                    break;
                default:
                    world.AddComponent(e, new TestHealth { Current = i, Max = 200 + i });
                    world.AddComponent(e, new TestVelocity { X = -i, Z = i });
                    world.AddComponent(e, new TestDamage { Amount = -2 });
                    break;
            }
            if (i % 5 == 0)
                world.AddComponent<TestTag>(e);
        }

        using var schedule = SystemSchedule.Create()
            .Add<EcbSpawnPerHealthSystem>()
            .Add<EcbDespawnSpawnedSystem>()
            .Add<EcbFirstDamageWriterSystem>()
            .Add<EcbSecondDamageWriterSystem>()
            .Add<EcbRemoveOddVelocitySystem>()
            .Build(harness.Scheduler);

        for (int run = 0; run < 3; run++)
            schedule.Run(world);

        return Snapshot(world);
    }

    private static List<float> SpawnedPositions(World world)
    {
        var positions = new List<float>();
        var manager = world.EntityManager;
        for (int id = 0; id < manager.Capacity; id++)
        {
            var location = manager.GetLocation(id);
            if (location.Version == 0 || location.ArchetypeId < 0)
                continue;
            var entity = new Entity(id, location.Version);
            if (world.HasComponent<TestPosition>(entity) && world.GetComponent<TestPosition>(entity) is { Y: < 0 } position)
                positions.Add(position.X);
        }
        positions.Sort();
        return positions;
    }

    private static int AliveCount(World world)
    {
        var alive = 0;
        var manager = world.EntityManager;
        for (int id = 0; id < manager.Capacity; id++)
        {
            var location = manager.GetLocation(id);
            if (location.Version != 0 && location.ArchetypeId >= 0)
                alive++;
        }
        return alive;
    }

    private static string Snapshot(World world)
    {
        var sb = new StringBuilder();
        var manager = world.EntityManager;
        for (int id = 0; id < manager.Capacity; id++)
        {
            var location = manager.GetLocation(id);
            if (location.Version == 0 || location.ArchetypeId < 0)
                continue;

            var entity = new Entity(id, location.Version);
            sb.Append(id).Append(':').Append(location.Version);
            if (world.HasComponent<TestPosition>(entity))
            {
                var p = world.GetComponent<TestPosition>(entity);
                sb.Append(CultureInfo.InvariantCulture, $"|P({p.X},{p.Y},{p.Z})");
            }
            if (world.HasComponent<TestVelocity>(entity))
            {
                var v = world.GetComponent<TestVelocity>(entity);
                sb.Append(CultureInfo.InvariantCulture, $"|V({v.X},{v.Y},{v.Z})");
            }
            if (world.HasComponent<TestHealth>(entity))
            {
                var h = world.GetComponent<TestHealth>(entity);
                sb.Append(CultureInfo.InvariantCulture, $"|H({h.Current},{h.Max})");
            }
            if (world.HasComponent<TestDamage>(entity))
                sb.Append(CultureInfo.InvariantCulture, $"|D({world.GetComponent<TestDamage>(entity).Amount})");
            if (world.HasComponent<TestTag>(entity))
                sb.Append("|T");
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private sealed class Harness : IDisposable
    {
        private readonly SharedWorld _sharedWorld;
        private readonly IDisposable? _pool;

        public Harness(SchedulerKind kind)
        {
            _sharedWorld = SharedWorldFactory.Create();
            World = _sharedWorld.CreateWorld();
            switch (kind)
            {
                case SchedulerKind.Job:
                    var jobPool = new JobWorkerPool(WorkerCount);
                    _pool = jobPool;
                    Scheduler = new JobWaveScheduler(jobPool);
                    break;
                case SchedulerKind.WorkStealing:
                    var stealingPool = new WorkStealingPool(WorkerCount);
                    _pool = stealingPool;
                    Scheduler = new WorkStealingWaveScheduler(stealingPool);
                    break;
                default:
                    Scheduler = new SequentialWaveScheduler();
                    break;
            }
        }

        public World World { get; }

        public IWaveScheduler Scheduler { get; }

        public void Dispose()
        {
            _pool?.Dispose();
            _sharedWorld.Dispose();
        }
    }
}
