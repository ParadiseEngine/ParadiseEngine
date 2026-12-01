namespace Paradise.ECS.Test;

/// <summary>Stamps each row's entity into its own position through the world-system entity view:
/// Z takes the id and Y the version.</summary>
public ref partial struct TestWorldEntityStampSystem : IWorldSystem
{
    public WsMovable.Segments Movable;

    public void Execute()
    {
        var entities = Movable.Entities;
        for (int i = 0; i < Movable.Length; i++)
        {
            Movable.TestPosition[i].Z = entities[i].Id;
            Movable.TestPosition[i].Y = entities[i].Version;
        }
    }
}

/// <summary>World systems name each row's entity, and a singleton names its own, without a
/// component that holds a copy of the entity (#401).</summary>
public sealed class WorldSystemEntityTests : IDisposable
{
    private readonly SharedWorld _sharedWorld = SharedWorldFactory.Create();

    public void Dispose() => _sharedWorld.Dispose();

    [Test]
    public async Task segments_name_every_row_entity_including_a_recycled_id()
    {
        var world = _sharedWorld.CreateWorld();
        var entities = new List<Entity>();
        for (int i = 0; i < 600; i++)
        {
            var e = world.Spawn();
            world.AddComponent(e, new TestPosition());
            world.AddComponent(e, new TestVelocity());
            if (i % 3 == 0) world.AddComponent(e, new TestHealth());
            entities.Add(e);
        }
        world.Despawn(entities[5]);
        var recycled = world.Spawn();
        world.AddComponent(recycled, new TestPosition());
        world.AddComponent(recycled, new TestVelocity());
        entities[5] = recycled;

        using var schedule = SystemSchedule.Create()
            .AddWorld<TestWorldEntityStampSystem>()
            .Build<SequentialWaveScheduler>();
        schedule.Run(world);

        await Assert.That(recycled.Id).IsEqualTo(entities[4].Id + 1);
        await Assert.That((int)recycled.Version).IsGreaterThan(1);
        foreach (var entity in entities)
        {
            var position = world.GetComponent<TestPosition>(entity);
            await Assert.That((int)position.Z).IsEqualTo(entity.Id);
            await Assert.That((uint)position.Y).IsEqualTo((uint)entity.Version);
        }
    }

    [Test]
    public async Task the_entity_view_enumerates_every_row_once()
    {
        var world = _sharedWorld.CreateWorld();
        var spawned = new HashSet<Entity>();
        for (int i = 0; i < 300; i++)
        {
            var e = world.Spawn();
            world.AddComponent(e, new TestPosition());
            world.AddComponent(e, new TestVelocity());
            if (i % 2 == 0) world.AddComponent(e, new TestDamage());
            spawned.Add(e);
        }

        var segments = Segments(world);
        var seen = new List<Entity>();
        foreach (var entity in segments.Entities)
            seen.Add(entity);

        await Assert.That(seen.Count).IsEqualTo(segments.Length);
        await Assert.That(seen.ToHashSet().SetEquals(spawned)).IsTrue();
    }

    [Test]
    public async Task segments_built_without_an_entity_manager_refuse_entities()
    {
        var world = _sharedWorld.CreateWorld();

        await Assert.That(() => _ = WsMovable.Segments<ComponentMask, DefaultConfig>.Create(world.ChunkManager, default, default).Entities.Length)
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task a_singleton_names_its_entity()
    {
        var world = _sharedWorld.CreateWorld();
        world.Spawn();
        var decoy = world.Spawn();
        world.Despawn(decoy);
        var only = world.Spawn();
        world.AddComponent(only, new TestPosition { X = 3 });

        // Read the ref struct before the first await: only runtime async (net11.0 tests) may keep it across one.
        var resolved = TestUntaggedSingleton.Singleton<ComponentMask, DefaultConfig>.Resolve(world, null);
        var (entity, x) = (resolved.Entity, resolved.TestPosition.X);

        await Assert.That(entity).IsEqualTo(only);
        await Assert.That(x).IsEqualTo(3f);
    }

    /// <summary>Builds the segment table a world-system dispatch builds, over every matching chunk.</summary>
    private static WsMovable.Segments<ComponentMask, DefaultConfig> Segments(World world)
    {
        var query = world.ArchetypeRegistry.GetOrCreateQuery(QueryableRegistry<ComponentMask>.Descriptions[WsMovable.QueryableId]);
        var table = new List<ComponentSegment>();
        int start = 0;
        foreach (var chunk in query.Chunks)
        {
            table.Add(new ComponentSegment(chunk.Handle, chunk.Archetype.Layout.DataPointer, chunk.EntityCount, start));
            start += chunk.EntityCount;
        }
        var segments = table.ToArray();
        return WsMovable.Segments<ComponentMask, DefaultConfig>.Create(world.ChunkManager, world.EntityManager, segments, segments);
    }
}
