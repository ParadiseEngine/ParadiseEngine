namespace Paradise.Rendering.Test;

public class PipelineCreationLogTests
{
    [Test]
    public async Task it_counts_and_times_every_pipeline_and_keeps_records_only_while_recording()
    {
        var log = new PipelineCreationLog();
        log.Record(PipelineKind.Render, "a", "vs", "fs", TimeSpan.FromMilliseconds(2), PipelineCacheOutcome.Miss);
        log.Recording = true;
        var mark = log.Mark();
        log.Record(PipelineKind.Compute, "b", "cs", null, TimeSpan.FromMilliseconds(3), PipelineCacheOutcome.Hit);
        log.Record(PipelineKind.DepthOnly, null, "vs", null, TimeSpan.FromMilliseconds(5), PipelineCacheOutcome.Unknown);

        await Assert.That(log.Count).IsEqualTo(3L);
        await Assert.That(log.Duration).IsEqualTo(TimeSpan.FromMilliseconds(10));
        await Assert.That(log.Records.Length).IsEqualTo(2);
        await Assert.That(log.Records[0]).IsEqualTo(
            new PipelineCreation(1, PipelineKind.Compute, "b", "cs", null, TimeSpan.FromMilliseconds(3), PipelineCacheOutcome.Hit));

        var range = log.Since(mark);
        await Assert.That(range).IsEqualTo(new PipelineCreationRange(1, 2, TimeSpan.FromMilliseconds(8)));
        await Assert.That(log.RecordsOf(range).Length).IsEqualTo(2);
        await Assert.That(log.RecordsOf(new PipelineCreationRange(0, 2, default)).ToArray().Select(r => r.Sequence)).IsEquivalentTo(new[] { 1L });
        await Assert.That(log.RecordsOf(new PipelineCreationRange(2, 1, default))[0].Program).IsNull();
        await Assert.That(log.RecordsOf(new PipelineCreationRange(3, 0, default)).Length).IsEqualTo(0);
    }

    [Test]
    public async Task clearing_drops_the_records_but_not_the_totals()
    {
        var log = new PipelineCreationLog { Recording = true };
        log.Record(PipelineKind.Mesh, "m", "ms", "fs", TimeSpan.FromTicks(7), PipelineCacheOutcome.Partial);
        log.Clear();
        var mark = log.Mark();
        log.Record(PipelineKind.RayTracing, "r", "raygen", null, TimeSpan.FromTicks(4), PipelineCacheOutcome.Hit);

        await Assert.That(log.Count).IsEqualTo(2L);
        await Assert.That(log.Duration).IsEqualTo(TimeSpan.FromTicks(11));
        await Assert.That(log.Records.Length).IsEqualTo(1);
        await Assert.That(log.Records[0].Sequence).IsEqualTo(1L);
        await Assert.That(log.Since(mark).Duration).IsEqualTo(TimeSpan.FromTicks(4));
    }

    [Test]
    public async Task counting_allocates_nothing()
    {
        var log = new PipelineCreationLog();
        log.Record(PipelineKind.Render, "a", "vs", "fs", TimeSpan.FromTicks(1), PipelineCacheOutcome.Miss);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++)
        {
            var mark = log.Mark();
            log.Record(PipelineKind.Render, "a", "vs", "fs", TimeSpan.FromTicks(1), PipelineCacheOutcome.Miss);
            _ = log.Since(mark);
        }
        await Assert.That(GC.GetAllocatedBytesForCurrentThread() - before).IsEqualTo(0L);
    }
}
