namespace Paradise.ECS.Managed.Test;

/// <summary>A managed payload for the event bus: the event names the entity that carries it.</summary>
[ManagedComponent]
public sealed partial class StoryLine
{
    public string Text { get; init; } = "";
}

[Component]
public partial struct StoryVolume;

/// <summary>An unmanaged event that names its payload's entity instead of carrying the payload.</summary>
public readonly record struct StoryRequested(Entity Volume);

public ref partial struct StoryRequester : IEntitySystem
{
    public Entity Entity;
    public ref readonly StoryVolume Volume;
    public SystemEventWriter Events;

    public void Execute() => Events.Append(new StoryRequested(Entity));
}

/// <summary>Resolves each request's payload from the world the events came from.</summary>
public ref partial struct StoryReader : IWorldSystem
{
    public SystemEventReader Events;
    public ReadOnlyManagedLookup<StoryLine> Lines;

    public void Execute()
    {
        foreach (var request in Events.Read<StoryRequested>())
            StorySink.Read.Add(Lines.TryGet(request.Volume, out var line) ? line?.Text : null);
    }
}

internal static class StorySink
{
    [ThreadStatic]
    private static List<string?>? s_read;

    public static List<string?> Read => s_read ??= [];
}

/// <summary>The supported way to send a managed value on the event bus, documented in the README:
/// the event names the entity, and a reader resolves the value through a read-only lookup bound to
/// the world the events came from, a snapshot that keeps both together.</summary>
public sealed class ManagedEventPayloadTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task a_reader_resolves_the_named_payload_from_the_snapshot_that_carried_the_event(bool despawn)
    {
        using var shared = SharedWorldFactory.Create();
        var world = shared.CreateWorld();
        var snapshot = shared.CreateWorld();
        var volume = world.Spawn();
        world.AddComponent(volume, new StoryVolume());
        world.AddManaged(volume, new StoryLine { Text = "The ferryman waits." });

        using (var produce = SystemSchedule.Create().Add<StoryRequester>().Build<SequentialWaveScheduler>())
            produce.Run(world);
        snapshot.CopyFrom(world);

        // The live world moves on before the event is read: the payload is replaced, or its entity is gone.
        if (despawn) world.Despawn(volume);
        else world.SetManaged(volume, new StoryLine { Text = "The ferry has left." });

        StorySink.Read.Clear();
        using (var consume = SystemSchedule.Create().AddWorld<StoryReader>().Build<SequentialWaveScheduler>())
            consume.Run(world, snapshot);

        await Assert.That(StorySink.Read.Count).IsEqualTo(1);
        await Assert.That(StorySink.Read[0]).IsEqualTo("The ferryman waits.");
    }
}
