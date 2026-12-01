using Microsoft.Coyote.Specifications;
using Microsoft.Coyote.SystematicTesting;

namespace Paradise.ECS.Concurrent.ConcurrentTest;

/// <summary>Systematic tests of slot retirement in the concurrent <see cref="Concurrent.EntityManager"/> (#431).</summary>
public static class EntityRetirementTests
{
    /// <summary>
    /// Two threads destroy one entity at the last version while others churn create and destroy:
    /// the slot is retired exactly once, its ID is never handed out, and no ID goes to two holders.
    /// </summary>
    [Test]
    public static void RetirementRacingChurn_NeverReusesTheRetiredId()
    {
        using var manager = new Concurrent.EntityManager(4);
        var created = manager.Create();
        manager.SetLocation(created, new EntityLocation(EntityLocation.MaxVersion, -1, -1));
        var last = new Entity(created.Id, EntityLocation.MaxVersion);
        // Free IDs for the churn to reuse alongside the retirement
        var spare = new[] { manager.Create(), manager.Create() };
        foreach (var entity in spare) manager.Destroy(entity);

        const int churnThreads = 2;
        const int rounds = 3;
        var held = new int[8];
        int retiredIdHandedOut = 0;

        var tasks = new List<Task>
        {
            Task.Run(() => manager.Destroy(last)),
            Task.Run(() => manager.Destroy(last)),
        };
        for (int t = 0; t < churnThreads; t++)
        {
            tasks.Add(Task.Run(() =>
            {
                for (int r = 0; r < rounds; r++)
                {
                    var entity = manager.Create();
                    if (entity.Id == last.Id) Interlocked.Exchange(ref retiredIdHandedOut, 1);
                    Specification.Assert(entity.Id < held.Length, $"Fresh ID {entity.Id} reserved while {held.Length} suffice.");
                    Specification.Assert(Interlocked.Exchange(ref held[entity.Id], 1) == 0,
                        $"Entity ID {entity.Id} created while another thread held it.");
                    Volatile.Write(ref held[entity.Id], 0);
                    manager.Destroy(entity);
                }
            }));
        }

        Task.WaitAll(tasks.ToArray());

        Specification.Assert(retiredIdHandedOut == 0, $"Retired ID {last.Id} was handed out again.");
        Specification.Assert(manager.GetLocation(last.Id).IsRetired, $"Slot {last.Id} is {manager.GetLocation(last.Id)}, not retired.");
        Specification.Assert(manager.AliveCount == 0, $"Expected no live entities, got {manager.AliveCount}.");
        Specification.Assert(manager.PeekNextId() != last.Id, "The retired ID is next to be reserved.");
    }
}
