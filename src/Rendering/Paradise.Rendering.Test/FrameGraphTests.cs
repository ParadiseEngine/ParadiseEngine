using TUnit.Assertions.Enums;
using System.Buffers;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Test;

/// <summary>The graph's ordering and lowering rules, without a GPU. These are the claims the
/// renderer's pass declarations rest on, so they are worth asserting where nothing can skip.</summary>
public class FrameGraphTests
{
    private static readonly PassRecorder Nothing = static (object _, ref PassRecording _, int _) => { };

    private static PassRecorder MarkWith(int vertexCount) =>
        (object _, ref PassRecording pass, int argument) =>
            pass.Encoder.Draw(new DrawCommand((uint)(vertexCount + argument), 1, 0, 0));

    private static FrameGraph GraphWithOneColorTarget(out GraphTexture target)
    {
        var graph = new FrameGraph();
        target = graph.ImportColor(new TextureViewHandle(7, 1));
        return graph;
    }

    /// <summary>The reason the event values are spaced: a pass can be placed between two named
    /// stops without the engine having to mint a slot for it.</summary>
    [Test]
    public async Task an_offset_places_a_pass_between_two_named_events()
    {
        var graph = GraphWithOneColorTarget(out var target);
        var writer = new ArrayBufferWriter<RenderCommand>(64);

        // Declared out of order on purpose — the sort, not the declaration order, decides.
        graph.AddRasterPass("after", RenderPassEvent.AfterOpaque)
            .Color(0, target, LoadOp.Load, StoreOp.Store).Record(graph, MarkWith(30));
        graph.AddRasterPass("built-in", RenderPassEvent.Opaque)
            .Color(0, target, LoadOp.Load, StoreOp.Store).Record(graph, MarkWith(10));
        graph.AddRasterPass("injected", RenderPassEvent.Opaque, offset: 1)
            .Color(0, target, LoadOp.Load, StoreOp.Store).Record(graph, MarkWith(20));

        var stream = graph.Compile(writer);

        // Draw vertex counts stand in for identity: 10 (Opaque), 20 (Opaque+1), 30 (AfterOpaque).
        await Assert.That(DrawCounts(stream)).IsEquivalentTo(new uint[] { 10, 20, 30 }, CollectionOrdering.Matching);
    }

    /// <summary>Ties keep declaration order, so two features registered at the same event run in
    /// the order they were registered rather than an order the sort happens to produce.</summary>
    [Test]
    public async Task passes_at_the_same_event_keep_declaration_order()
    {
        var graph = GraphWithOneColorTarget(out var target);
        var writer = new ArrayBufferWriter<RenderCommand>(64);

        for (var i = 0; i < 8; i++)
        {
            graph.AddRasterPass($"p{i}", RenderPassEvent.Post)
                .Color(0, target, LoadOp.Load, StoreOp.Store)
                .Record(graph, MarkWith(100), argument: i);
        }

        var stream = graph.Compile(writer);
        await Assert.That(DrawCounts(stream)).IsEquivalentTo(new uint[] { 100, 101, 102, 103, 104, 105, 106, 107 }, CollectionOrdering.Matching);
    }

    /// <summary>BeginPass indices must address the SORTED table, not the declaration order — the
    /// bug the whole design exists to make unrepresentable.</summary>
    [Test]
    public async Task begin_pass_indices_address_the_sorted_pass_table()
    {
        var graph = new FrameGraph();
        var late = graph.ImportColor(new TextureViewHandle(1, 1));
        var early = graph.ImportColor(new TextureViewHandle(2, 1));
        var writer = new ArrayBufferWriter<RenderCommand>(64);

        graph.AddRasterPass("late", RenderPassEvent.Composite)
            .Color(0, late, LoadOp.Load, StoreOp.Store).Record(graph, Nothing);
        graph.AddRasterPass("early", RenderPassEvent.Shadows)
            .Color(0, early, LoadOp.Clear, StoreOp.Discard).Record(graph, Nothing);

        var stream = graph.Compile(writer);

        // Spans cannot cross an await, so everything asserted is lifted out first.
        var passCount = stream.Passes.Length;
        var slot0View = stream.Passes.Span[0][0].ColorView;
        var slot0Store = stream.Passes.Span[0][0].Store;
        var slot1View = stream.Passes.Span[1][0].ColorView;
        var firstKind = stream.Commands.Span[0].Kind;
        var firstIndex = stream.Commands.Span[0].BeginPass.PassIndex;
        var thirdKind = stream.Commands.Span[2].Kind;
        var thirdIndex = stream.Commands.Span[2].BeginPass.PassIndex;

        await Assert.That(passCount).IsEqualTo(2);
        // Slot 0 is the shadow-event pass, and its BeginPass says 0.
        await Assert.That(slot0View).IsEqualTo(new TextureViewHandle(2, 1));
        await Assert.That(slot0Store).IsEqualTo(StoreOp.Discard);
        await Assert.That(slot1View).IsEqualTo(new TextureViewHandle(1, 1));
        await Assert.That(firstKind).IsEqualTo(RenderCommandKind.BeginPass);
        await Assert.That(firstIndex).IsEqualTo(0);
        await Assert.That(thirdKind).IsEqualTo(RenderCommandKind.BeginPass);
        await Assert.That(thirdIndex).IsEqualTo(1);
    }

    /// <summary>The backbuffer resolves to an attachment with no explicit view — which is how the
    /// backend tells "present here" from "render to my texture".</summary>
    [Test]
    public async Task the_backbuffer_resolves_to_an_attachment_without_a_view()
    {
        var graph = new FrameGraph();
        var offscreen = graph.ImportColor(new TextureViewHandle(3, 1));
        var writer = new ArrayBufferWriter<RenderCommand>(32);

        graph.AddRasterPass("offscreen", RenderPassEvent.Post)
            .Color(0, offscreen, LoadOp.Clear, StoreOp.Store).Record(graph, Nothing);
        graph.AddRasterPass("present", RenderPassEvent.Composite)
            .Color(0, FrameGraph.Backbuffer, LoadOp.Clear, StoreOp.Store).Record(graph, Nothing);

        var stream = graph.Compile(writer);
        var offscreenHasView = stream.Passes.Span[0][0].ColorView.IsValid;
        var presentHasView = stream.Passes.Span[1][0].ColorView.IsValid;

        await Assert.That(offscreenHasView).IsTrue();
        await Assert.That(presentHasView).IsFalse();
    }

    /// <summary>A multisampled attachment names the view its samples are averaged into, and drops the samples
    /// themselves unless somebody reads them.</summary>
    [Test]
    public async Task a_resolved_attachment_carries_its_resolve_view_and_discards_its_samples()
    {
        var graph = new FrameGraph();
        var samples = graph.ImportColor(new TextureViewHandle(3, 1), GraphResourceScope.GraphOnly);
        var resolved = graph.ImportColor(new TextureViewHandle(4, 1));
        var writer = new ArrayBufferWriter<RenderCommand>(32);

        graph.AddRasterPass("multisampled", RenderPassEvent.Opaque)
            .Color(0, samples, LoadOp.Clear).Resolve(0, resolved).Record(graph, Nothing);

        var stream = graph.Compile(writer);
        var color = stream.Passes.Span[0][0];

        await Assert.That(color.ColorView).IsEqualTo(new TextureViewHandle(3, 1));
        await Assert.That(color.ResolveView).IsEqualTo(new TextureViewHandle(4, 1));
        await Assert.That(color.Store).IsEqualTo(StoreOp.Discard);
    }

    [Test]
    public async Task an_attachment_that_is_not_resolved_has_no_resolve_view()
    {
        var graph = GraphWithOneColorTarget(out var target);
        var writer = new ArrayBufferWriter<RenderCommand>(32);

        graph.AddRasterPass("plain", RenderPassEvent.Opaque).Color(0, target, LoadOp.Clear).Record(graph, Nothing);

        var stream = graph.Compile(writer);
        var hasResolve = stream.Passes.Span[0][0].ResolveView.IsValid;

        await Assert.That(hasResolve).IsFalse();
    }

    /// <summary>The resolve target is what the pass is for: reading it keeps the pass, though its own attachment is
    /// private and unread.</summary>
    [Test]
    public async Task reading_the_resolve_target_keeps_the_pass_that_resolves_into_it()
    {
        var graph = new FrameGraph();
        var samples = graph.ImportColor(new TextureViewHandle(3, 1), GraphResourceScope.GraphOnly);
        var resolved = graph.ImportColor(new TextureViewHandle(4, 1), GraphResourceScope.GraphOnly);
        var writer = new ArrayBufferWriter<RenderCommand>(32);

        graph.AddRasterPass("multisampled", RenderPassEvent.Opaque)
            .Color(0, samples, LoadOp.Clear).Resolve(0, resolved).Record(graph, Nothing);
        graph.AddRasterPass("present", RenderPassEvent.Composite)
            .Color(0, FrameGraph.Backbuffer, LoadOp.Clear, StoreOp.Store).Reads(resolved).Record(graph, Nothing);

        var stream = graph.Compile(writer);
        var passCount = stream.Passes.Length;

        await Assert.That(passCount).IsEqualTo(2);
        await Assert.That(graph.CulledPassCount).IsEqualTo(0);
    }

    [Test]
    public async Task a_resolve_needs_a_color_attachment_and_a_texture_other_than_it()
    {
        var graph = GraphWithOneColorTarget(out var target);
        var other = graph.ImportColor(new TextureViewHandle(8, 1));

        await Assert.That(() => graph.AddRasterPass("none", RenderPassEvent.Opaque).Resolve(0, other))
            .ThrowsExactly<ArgumentOutOfRangeException>();
        await Assert.That(() => graph.AddRasterPass("itself", RenderPassEvent.Opaque).Color(0, target, LoadOp.Clear).Resolve(0, target))
            .ThrowsExactly<ArgumentException>();
        await Assert.That(() => graph.AddRasterPass("present", RenderPassEvent.Opaque).Color(0, target, LoadOp.Clear).Resolve(0, FrameGraph.Backbuffer))
            .ThrowsExactly<ArgumentException>();
        await Assert.That(() => graph.AddRasterPass("backbuffer", RenderPassEvent.Opaque).Color(0, FrameGraph.Backbuffer, LoadOp.Clear).Resolve(0, other))
            .ThrowsExactly<InvalidOperationException>();
        await Assert.That(() => graph.AddRasterPass("twice", RenderPassEvent.Opaque).Color(0, target, LoadOp.Clear).Resolve(0, other).Resolve(0, other))
            .ThrowsExactly<InvalidOperationException>();
    }

    /// <summary>Whatever order a pass was declared in, its resolve target is a texture it writes in no other way.</summary>
    [Test]
    public async Task a_resolve_target_the_pass_also_renders_or_resolves_into_is_rejected_by_name()
    {
        static FrameGraph Declare(Action<FrameGraph, GraphTexture, GraphTexture, GraphTexture> pass)
        {
            var graph = new FrameGraph();
            pass(graph, graph.ImportColor(new TextureViewHandle(3, 1)), graph.ImportColor(new TextureViewHandle(4, 1)),
                graph.ImportColor(new TextureViewHandle(5, 1)));
            return graph;
        }

        var laterAttachment = Declare((graph, samples, more, resolved) => graph.AddRasterPass("later", RenderPassEvent.Opaque)
            .Color(0, samples, LoadOp.Clear).Resolve(0, resolved).Color(1, resolved, LoadOp.Clear).Record(graph, Nothing));
        var earlierAttachment = Declare((graph, samples, more, resolved) => graph.AddRasterPass("earlier", RenderPassEvent.Opaque)
            .Color(0, samples, LoadOp.Clear).Color(1, resolved, LoadOp.Clear).Resolve(0, resolved).Record(graph, Nothing));
        var twoSlots = Declare((graph, samples, more, resolved) => graph.AddRasterPass("twice", RenderPassEvent.Opaque)
            .Color(0, samples, LoadOp.Clear).Color(1, more, LoadOp.Clear).Resolve(0, resolved).Resolve(1, resolved).Record(graph, Nothing));
        var depth = new FrameGraph();
        var depthTarget = depth.ImportDepth(new TextureHandle(6, 1));
        depth.AddRasterPass("depth", RenderPassEvent.Opaque)
            .Color(0, depth.ImportColor(new TextureViewHandle(3, 1)), LoadOp.Clear).Resolve(0, depthTarget).Depth(depthTarget, LoadOp.Clear).Record(depth, Nothing);

        foreach (var (graph, name) in new[] { (laterAttachment, "later"), (earlierAttachment, "earlier"), (twoSlots, "twice"), (depth, "depth") })
        {
            await Assert.That(() => graph.Compile(new ArrayBufferWriter<RenderCommand>(32)))
                .ThrowsExactly<InvalidOperationException>().WithMessageContaining($"'{name}'");
        }
    }

    /// <summary>Binding a resolved slot again would drop its resolve and keep the pass as the target's producer.</summary>
    [Test]
    public async Task a_resolved_color_slot_cannot_be_bound_again()
    {
        var graph = GraphWithOneColorTarget(out var target);
        var resolved = graph.ImportColor(new TextureViewHandle(8, 1));

        await Assert.That(() => graph.AddRasterPass("rebound", RenderPassEvent.Opaque)
                .Color(0, target, LoadOp.Clear).Resolve(0, resolved).Color(0, target, LoadOp.Load))
            .ThrowsExactly<InvalidOperationException>().WithMessageContaining("'rebound'");
    }

    /// <summary>A depth attachment carries the texture AND the slice view, because one shadow-map
    /// layer is a view into an array the pass must still name as a whole.</summary>
    [Test]
    public async Task a_depth_attachment_carries_both_the_texture_and_its_slice_view()
    {
        var graph = new FrameGraph();
        var layer = graph.ImportDepth(new TextureHandle(5, 1), new TextureViewHandle(9, 1));
        var writer = new ArrayBufferWriter<RenderCommand>(32);

        graph.AddRasterPass("shadow", RenderPassEvent.Shadows)
            .Depth(layer, LoadOp.Clear, StoreOp.Store, clear: 1f).Record(graph, Nothing);

        var stream = graph.Compile(writer);
        var depth = stream.Passes.Span[0].Depth;
        var colorCount = stream.Passes.Span[0].ColorAttachmentCount;

        await Assert.That(depth.HasValue).IsTrue();
        await Assert.That(depth!.Value.DepthTexture).IsEqualTo(new TextureHandle(5, 1));
        await Assert.That(depth.Value.DepthView).IsEqualTo(new TextureViewHandle(9, 1));
        await Assert.That(colorCount).IsEqualTo(0);
    }

    /// <summary>Reset must leave the backbuffer addressable — it is resource 0 and no declaration
    /// site re-imports it.</summary>
    [Test]
    public async Task reset_clears_passes_and_imports_but_keeps_the_backbuffer()
    {
        var graph = new FrameGraph();
        var writer = new ArrayBufferWriter<RenderCommand>(32);

        graph.AddRasterPass("a", RenderPassEvent.Post)
            .Color(0, graph.ImportColor(new TextureViewHandle(1, 1)), LoadOp.Clear, StoreOp.Store).Record(graph, Nothing);
        _ = graph.Compile(writer);

        graph.Reset();
        writer.ResetWrittenCount();
        graph.AddRasterPass("b", RenderPassEvent.Composite)
            .Color(0, FrameGraph.Backbuffer, LoadOp.Clear, StoreOp.Store).Record(graph, Nothing);

        var stream = graph.Compile(writer);
        var passCount = stream.Passes.Length;
        var isBackbuffer = !stream.Passes.Span[0][0].ColorView.IsValid;

        await Assert.That(passCount).IsEqualTo(1);
        await Assert.That(isBackbuffer).IsTrue();
    }

    /// <summary>A pass that would render nowhere is a declaration mistake, and the message names
    /// it — the whole reason passes carry a name.</summary>
    [Test]
    public async Task a_pass_with_no_attachments_is_rejected_by_name()
    {
        var graph = new FrameGraph();
        var writer = new ArrayBufferWriter<RenderCommand>(16);
        graph.AddRasterPass("Ghost", RenderPassEvent.Post).Record(graph, Nothing);

        await Assert.That(() => graph.Compile(writer))
            .Throws<InvalidOperationException>()
            .WithMessageContaining("Ghost");
    }

    /// <summary>A pass declared but never given a recorder would emit an empty Begin/End pair, so
    /// it is a mistake rather than a no-op.</summary>
    [Test]
    public async Task a_pass_without_a_recorder_is_rejected_by_name()
    {
        var graph = GraphWithOneColorTarget(out var target);
        var writer = new ArrayBufferWriter<RenderCommand>(16);
        graph.AddRasterPass("Forgotten", RenderPassEvent.Post).Color(0, target, LoadOp.Clear, StoreOp.Store);

        await Assert.That(() => graph.Compile(writer))
            .Throws<InvalidOperationException>()
            .WithMessageContaining("Forgotten");
    }

    /// <summary>Color slots must be filled from zero up: a gap would leave an unbound attachment
    /// the backend reads as garbage.</summary>
    [Test]
    public async Task a_skipped_color_slot_is_rejected()
    {
        var graph = GraphWithOneColorTarget(out var target);
        await Assert.That(() => graph.AddRasterPass("gap", RenderPassEvent.Post).Color(2, target, LoadOp.Clear, StoreOp.Store))
            .Throws<ArgumentOutOfRangeException>();
    }


    /// <summary>The rule the whole design turns on: a producer whose output nobody asks for does
    /// not run, so a feature is switched off at its consumer rather than at every pass that feeds
    /// it.</summary>
    [Test]
    public async Task a_graph_only_target_nobody_reads_culls_its_producer()
    {
        var graph = new FrameGraph();
        var scratch = graph.ImportColor(new TextureViewHandle(4, 1), GraphResourceScope.GraphOnly);
        var writer = new ArrayBufferWriter<RenderCommand>(32);

        graph.AddRasterPass("producer", RenderPassEvent.Post)
            .Color(0, scratch, LoadOp.Clear, StoreOp.Store).Record(graph, Nothing);
        graph.AddRasterPass("present", RenderPassEvent.Composite)
            .Color(0, FrameGraph.Backbuffer, LoadOp.Clear, StoreOp.Store).Record(graph, Nothing);

        var stream = graph.Compile(writer);
        var passCount = stream.Passes.Length;

        await Assert.That(passCount).IsEqualTo(1);
        await Assert.That(graph.CulledPassCount).IsEqualTo(1);
    }

    /// <summary>...and the same graph keeps the producer once somebody declares the read. The read
    /// is the only thing that changed.</summary>
    [Test]
    public async Task declaring_the_read_keeps_the_producer()
    {
        var graph = new FrameGraph();
        var scratch = graph.ImportColor(new TextureViewHandle(4, 1), GraphResourceScope.GraphOnly);
        var writer = new ArrayBufferWriter<RenderCommand>(32);

        graph.AddRasterPass("producer", RenderPassEvent.Post)
            .Color(0, scratch, LoadOp.Clear, StoreOp.Store).Record(graph, Nothing);
        graph.AddRasterPass("present", RenderPassEvent.Composite)
            .Color(0, FrameGraph.Backbuffer, LoadOp.Clear, StoreOp.Store)
            .Reads(scratch)
            .Record(graph, Nothing);

        var stream = graph.Compile(writer);
        var passCount = stream.Passes.Length;

        await Assert.That(passCount).IsEqualTo(2);
        await Assert.That(graph.CulledPassCount).IsEqualTo(0);
    }

    /// <summary>Reachability is transitive: keeping the last link of a chain keeps all of it, which
    /// is what lets the composite's single read revive a seven-pass bloom chain.</summary>
    [Test]
    public async Task culling_walks_a_whole_producer_chain()
    {
        var graph = new FrameGraph();
        var writer = new ArrayBufferWriter<RenderCommand>(64);
        var mips = new GraphTexture[4];
        for (var i = 0; i < mips.Length; i++)
            mips[i] = graph.ImportColor(new TextureViewHandle((uint)(10 + i), 1), GraphResourceScope.GraphOnly);

        graph.AddRasterPass("mip0", RenderPassEvent.Post)
            .Color(0, mips[0], LoadOp.Clear, StoreOp.Store).Record(graph, Nothing);
        for (var i = 1; i < mips.Length; i++)
        {
            graph.AddRasterPass($"mip{i}", RenderPassEvent.Post)
                .Color(0, mips[i], LoadOp.Clear, StoreOp.Store)
                .Reads(mips[i - 1])
                .Record(graph, Nothing);
        }

        // One consumer at the end of the chain.
        graph.AddRasterPass("present", RenderPassEvent.Composite)
            .Color(0, FrameGraph.Backbuffer, LoadOp.Clear, StoreOp.Store)
            .Reads(mips[^1])
            .Record(graph, Nothing);

        var stream = graph.Compile(writer);
        var passCount = stream.Passes.Length;

        await Assert.That(passCount).IsEqualTo(5);
        await Assert.That(graph.CulledPassCount).IsEqualTo(0);
    }

    /// <summary>Writing an External resource roots the pass, because the graph cannot know who else
    /// reads it. This is why a renderer that imports every target culls nothing — correct, rather
    /// than useless.</summary>
    [Test]
    public async Task an_external_write_is_never_culled()
    {
        var graph = new FrameGraph();
        var observed = graph.ImportColor(new TextureViewHandle(4, 1)); // External by default
        var writer = new ArrayBufferWriter<RenderCommand>(32);

        graph.AddRasterPass("producer", RenderPassEvent.Post)
            .Color(0, observed, LoadOp.Clear, StoreOp.Store).Record(graph, Nothing);
        graph.AddRasterPass("present", RenderPassEvent.Composite)
            .Color(0, FrameGraph.Backbuffer, LoadOp.Clear, StoreOp.Store).Record(graph, Nothing);

        var stream = graph.Compile(writer);
        var passCount = stream.Passes.Length;

        await Assert.That(passCount).IsEqualTo(2);
        await Assert.That(graph.CulledPassCount).IsEqualTo(0);
    }

    /// <summary>NeverCull is the escape hatch for a pass whose effect the graph cannot see.</summary>
    [Test]
    public async Task never_cull_keeps_a_pass_nothing_reads()
    {
        var graph = new FrameGraph();
        var scratch = graph.ImportColor(new TextureViewHandle(4, 1), GraphResourceScope.GraphOnly);
        var writer = new ArrayBufferWriter<RenderCommand>(32);

        graph.AddRasterPass("side-effect", RenderPassEvent.Post)
            .Color(0, scratch, LoadOp.Clear, StoreOp.Store).NeverCull().Record(graph, Nothing);
        graph.AddRasterPass("present", RenderPassEvent.Composite)
            .Color(0, FrameGraph.Backbuffer, LoadOp.Clear, StoreOp.Store).Record(graph, Nothing);

        var stream = graph.Compile(writer);
        var passCount = stream.Passes.Length;

        await Assert.That(passCount).IsEqualTo(2);
        await Assert.That(graph.CulledPassCount).IsEqualTo(0);
    }

    /// <summary>Pass indices must stay contiguous over the SURVIVING passes — a culled pass that
    /// left a hole in the table would point every later BeginPass at the wrong attachments.</summary>
    [Test]
    public async Task culling_renumbers_the_surviving_passes_contiguously()
    {
        var graph = new FrameGraph();
        var scratch = graph.ImportColor(new TextureViewHandle(4, 1), GraphResourceScope.GraphOnly);
        var kept = graph.ImportColor(new TextureViewHandle(5, 1));
        var writer = new ArrayBufferWriter<RenderCommand>(64);

        graph.AddRasterPass("dead-early", RenderPassEvent.Shadows)
            .Color(0, scratch, LoadOp.Clear, StoreOp.Store).Record(graph, Nothing);
        graph.AddRasterPass("live-middle", RenderPassEvent.Opaque)
            .Color(0, kept, LoadOp.Clear, StoreOp.Store).Record(graph, Nothing);
        graph.AddRasterPass("live-last", RenderPassEvent.Composite)
            .Color(0, FrameGraph.Backbuffer, LoadOp.Clear, StoreOp.Store).Record(graph, Nothing);

        var stream = graph.Compile(writer);
        var passCount = stream.Passes.Length;
        var firstTarget = stream.Passes.Span[0][0].ColorView;
        var beginIndices = BeginPassIndices(stream);

        await Assert.That(passCount).IsEqualTo(2);
        await Assert.That(firstTarget).IsEqualTo(new TextureViewHandle(5, 1));
        await Assert.That(beginIndices).IsEquivalentTo(new[] { 0, 1 }, CollectionOrdering.Matching);
    }

    private static int[] BeginPassIndices(in RenderCommandStream stream)
    {
        var indices = new List<int>();
        foreach (var cmd in stream.Commands.Span)
            if (cmd.Kind == RenderCommandKind.BeginPass)
                indices.Add(cmd.BeginPass.PassIndex);
        return [.. indices];
    }

    private static uint[] DrawCounts(in RenderCommandStream stream)
    {
        var counts = new List<uint>();
        foreach (var cmd in stream.Commands.Span)
            if (cmd.Kind == RenderCommandKind.Draw)
                counts.Add(cmd.Draw.VertexCount);
        return [.. counts];
    }

    private static (FrameGraph Graph, GraphTextureRegistry Textures) OwnedGraph()
    {
        var textures = new GraphTextureRegistry(new FakeTextureFactory());
        return (new FrameGraph(textures), textures);
    }

    private static TextureDesc DepthArray(uint layers) => new(
        null, 16, 16, layers, 1, 1, TextureDimension.D2, TextureFormat.Depth32Float,
        TextureUsage.RenderAttachment | TextureUsage.TextureBinding);

    /// <summary>A read of an interned array target retains all passes writing its individual layers.</summary>
    [Test]
    public async Task a_read_of_an_owned_array_keeps_the_passes_that_wrote_its_layers()
    {
        var (graph, textures) = OwnedGraph();
        textures.Ensure("shadows", DepthArray(2));
        textures.Ensure("hdr", DepthArray(1));
        textures.Export("hdr");
        var writer = new ArrayBufferWriter<RenderCommand>(64);

        var shadows = graph.Texture("shadows");
        graph.AddRasterPass("layer0", RenderPassEvent.Shadows)
            .DepthLayer(shadows, 0, LoadOp.Clear, StoreOp.Store).Record(graph, Nothing);
        graph.AddRasterPass("layer1", RenderPassEvent.Shadows)
            .DepthLayer(graph.Texture("shadows"), 1, LoadOp.Clear, StoreOp.Store).Record(graph, Nothing);
        graph.AddRasterPass("main", RenderPassEvent.Opaque)
            .Depth(graph.Texture("hdr"), LoadOp.Clear, StoreOp.Store).Reads(shadows).Record(graph, Nothing);

        var passes = graph.Compile(writer).Passes.Length;
        var culled = graph.CulledPassCount;
        var layer1View = graph.Compile(writer).Passes.Span[1].Depth!.Value.DepthView;
        var expectedLayer1 = textures.SliceView("shadows", 1);

        await Assert.That(passes).IsEqualTo(3);
        await Assert.That(culled).IsEqualTo(0);
        await Assert.That(layer1View).IsEqualTo(expectedLayer1);
    }

    [Test]
    public async Task an_owned_target_nobody_exported_or_read_culls_its_producer()
    {
        var (graph, textures) = OwnedGraph();
        textures.Ensure("private", DepthArray(1));
        var writer = new ArrayBufferWriter<RenderCommand>(64);

        graph.AddRasterPass("dead", RenderPassEvent.Prepass)
            .Depth(graph.Texture("private"), LoadOp.Clear, StoreOp.Store).Record(graph, Nothing);

        var passes = graph.Compile(writer).Passes.Length;
        await Assert.That(passes).IsEqualTo(0);
    }

    [Test]
    public async Task exporting_a_target_makes_writing_it_observable()
    {
        var (graph, textures) = OwnedGraph();
        textures.Ensure("scene", DepthArray(1));
        textures.Export("scene");
        var writer = new ArrayBufferWriter<RenderCommand>(64);

        graph.AddRasterPass("capture", RenderPassEvent.SceneColorCapture)
            .Depth(graph.Texture("scene"), LoadOp.Clear, StoreOp.Store).Record(graph, Nothing);

        var passes = graph.Compile(writer).Passes.Length;
        await Assert.That(passes).IsEqualTo(1);
    }

    /// <summary>Loading an attachment is a read the declaring code cannot forget, because it is
    /// spelled on the attachment itself.</summary>
    [Test]
    public async Task loading_an_attachment_keeps_the_pass_that_wrote_it()
    {
        var (graph, textures) = OwnedGraph();
        textures.Ensure("mip", DepthArray(1));
        textures.Ensure("out", DepthArray(1));
        textures.Export("out");
        var writer = new ArrayBufferWriter<RenderCommand>(64);

        graph.AddRasterPass("fill", RenderPassEvent.Post)
            .Depth(graph.Texture("mip"), LoadOp.Clear, StoreOp.Store).Record(graph, Nothing);
        graph.AddRasterPass("accumulate", RenderPassEvent.Post, offset: 1)
            .Depth(graph.Texture("mip"), LoadOp.Load, StoreOp.Store).Record(graph, Nothing);
        graph.AddRasterPass("present", RenderPassEvent.Composite)
            .Depth(graph.Texture("out"), LoadOp.Clear, StoreOp.Store).Reads(graph.Texture("mip")).Record(graph, Nothing);

        var passes = graph.Compile(writer).Passes.Length;
        await Assert.That(passes).IsEqualTo(3);
    }

    [Test]
    public async Task rendering_by_layer_needs_an_owned_texture()
    {
        var graph = GraphWithOneColorTarget(out var imported);

        await Assert.That(() => graph.AddRasterPass("p", RenderPassEvent.Shadows)
            .DepthLayer(imported, 0, LoadOp.Clear, StoreOp.Store)).Throws<ArgumentException>();
    }

    [Test]
    public async Task a_graph_without_a_registry_refuses_names()
    {
        var graph = new FrameGraph();

        await Assert.That(() => graph.Texture("hdr")).Throws<InvalidOperationException>();
    }

    private static (FrameGraph Graph, GraphTextureRegistry Textures, FakeBindGroupFactory Groups) BindingGraph()
    {
        var textures = new GraphTextureRegistry(new FakeTextureFactory());
        var groups = new FakeBindGroupFactory();
        return (new FrameGraph(textures, new BindGroupCache(groups)), textures, groups);
    }

    private static readonly BindGroupLayoutDesc SomeLayout = new(0, []);

    private static readonly PassRecorder BindGroupZero =
        static (object _, ref PassRecording pass, int _) => pass.SetBindGroup(0);

    /// <summary>The point of declaring bindings on the pass: the read is derived from the
    /// binding, so it cannot be left out.</summary>
    [Test]
    public async Task binding_an_owned_texture_is_a_read_of_it()
    {
        var (graph, textures, _) = BindingGraph();
        textures.Ensure("source", DepthArray(1));
        textures.Ensure("out", DepthArray(1));
        textures.Export("out");
        var writer = new ArrayBufferWriter<RenderCommand>(64);

        graph.AddRasterPass("produce", RenderPassEvent.Prepass)
            .Depth(graph.Texture("source"), LoadOp.Clear, StoreOp.Store).Record(graph, Nothing);
        graph.AddRasterPass("consume", RenderPassEvent.Opaque)
            .Depth(graph.Texture("out"), LoadOp.Clear, StoreOp.Store)
            .BindGroup(0, "g", SomeLayout, [GraphBinding.Texture(0, graph.Texture("source"))])
            .Record(graph, BindGroupZero);

        var passes = graph.Compile(writer).Passes.Length;
        await Assert.That(passes).IsEqualTo(2);
    }

    /// <summary>How a feature is switched off at its consumer: bind the fallback instead of the
    /// result, and the passes that would have produced the result are unreachable.</summary>
    [Test]
    public async Task binding_the_black_fallback_reads_nothing_and_culls_the_producer()
    {
        var (graph, textures, _) = BindingGraph();
        textures.Ensure("source", DepthArray(1));
        textures.Ensure("out", DepthArray(1));
        textures.Export("out");
        var writer = new ArrayBufferWriter<RenderCommand>(64);

        graph.AddRasterPass("produce", RenderPassEvent.Prepass)
            .Depth(graph.Texture("source"), LoadOp.Clear, StoreOp.Store).Record(graph, Nothing);
        graph.AddRasterPass("consume", RenderPassEvent.Opaque)
            .Depth(graph.Texture("out"), LoadOp.Clear, StoreOp.Store)
            .BindGroup(0, "g", SomeLayout, [GraphBinding.Texture(0, graph.Texture(textures.Black))])
            .Record(graph, BindGroupZero);

        var passes = graph.Compile(writer).Passes.Length;
        var culled = graph.CulledPassCount;
        await Assert.That(passes).IsEqualTo(1);
        await Assert.That(culled).IsEqualTo(1);
    }

    [Test]
    public async Task the_recorder_binds_the_resolved_group_by_index()
    {
        var (graph, textures, groups) = BindingGraph();
        textures.Ensure("shadows", DepthArray(2));
        textures.Ensure("out", DepthArray(1));
        textures.Export("out");
        var writer = new ArrayBufferWriter<RenderCommand>(64);
        var sampler = new SamplerHandle(9, 1);

        graph.AddRasterPass("main", RenderPassEvent.Opaque)
            .Depth(graph.Texture("out"), LoadOp.Clear, StoreOp.Store)
            .BindGroup(0, "frame", SomeLayout,
                [GraphBinding.TextureArray(0, graph.Texture("shadows")), GraphBinding.Sampler(1, sampler)])
            .Record(graph, BindGroupZero);

        var stream = graph.Compile(writer);
        var bound = stream.Commands.Span[1];
        var kind = bound.Kind;
        var desc = groups.Groups[bound.SetBindGroup.Group];
        var entries = desc.Entries.ToArray();
        var expectedArrayView = textures.ArrayView("shadows");

        await Assert.That(kind).IsEqualTo(RenderCommandKind.SetBindGroup);
        await Assert.That(desc.Name).IsEqualTo("frame");
        await Assert.That(entries[0].View).IsEqualTo(expectedArrayView);
        await Assert.That(entries[1].Sampler).IsEqualTo(sampler);
    }

    /// <summary>A culled pass never resolves its groups, so a feature that is off costs no bind
    /// groups — and its groups are what the cache lets go.</summary>
    [Test]
    public async Task a_culled_pass_resolves_no_bind_group()
    {
        var (graph, textures, groups) = BindingGraph();
        textures.Ensure("dead", DepthArray(1));
        textures.Ensure("other", DepthArray(1));
        var writer = new ArrayBufferWriter<RenderCommand>(64);

        graph.AddRasterPass("culled", RenderPassEvent.Post)
            .Depth(graph.Texture("dead"), LoadOp.Clear, StoreOp.Store)
            .BindGroup(0, "g", SomeLayout, [GraphBinding.Texture(0, graph.Texture("other"))])
            .Record(graph, BindGroupZero);
        graph.Compile(writer);

        await Assert.That(groups.Created).IsEqualTo(0);
    }

    [Test]
    public async Task binding_a_group_the_pass_did_not_declare_is_an_error_naming_the_pass()
    {
        var (graph, textures, _) = BindingGraph();
        textures.Ensure("out", DepthArray(1));
        textures.Export("out");
        var writer = new ArrayBufferWriter<RenderCommand>(64);

        graph.AddRasterPass("forgetful", RenderPassEvent.Opaque)
            .Depth(graph.Texture("out"), LoadOp.Clear, StoreOp.Store)
            .Record(graph, BindGroupZero);

        await Assert.That(() => graph.Compile(writer)).Throws<InvalidOperationException>()
            .WithMessageContaining("forgetful");
    }

    [Test]
    public async Task a_graph_without_a_cache_refuses_bind_group_declarations()
    {
        var graph = GraphWithOneColorTarget(out var target);

        await Assert.That(() => graph.AddRasterPass("p", RenderPassEvent.Opaque)
            .Color(0, target, LoadOp.Load, StoreOp.Store)
            .BindGroup(0, "g", SomeLayout, [])).Throws<InvalidOperationException>();
    }

    private static StoreOp DepthStoreOf(FrameGraph graph, ArrayBufferWriter<RenderCommand> writer, int slot) =>
        graph.Compile(writer).Passes.Span[slot].Depth!.Value.DepthStore;

    /// <summary>The inference: an owned attachment nothing after the pass reads is discarded.</summary>
    [Test]
    public async Task an_attachment_nothing_reads_afterwards_is_discarded()
    {
        var (graph, textures) = OwnedGraph();
        textures.Ensure("aux", DepthArray(1));
        textures.Ensure("out", DepthArray(1));
        textures.Export("out");
        var writer = new ArrayBufferWriter<RenderCommand>(64);

        graph.AddRasterPass("prepass", RenderPassEvent.Prepass)
            .Depth(graph.Texture("aux"), LoadOp.Clear).NeverCull().Record(graph, Nothing);
        graph.AddRasterPass("main", RenderPassEvent.Opaque)
            .Depth(graph.Texture("out"), LoadOp.Clear).Record(graph, Nothing);

        var store = DepthStoreOf(graph, writer, 0);
        await Assert.That(store).IsEqualTo(StoreOp.Discard);
    }

    [Test]
    public async Task an_attachment_a_later_pass_reads_is_stored()
    {
        var (graph, textures) = OwnedGraph();
        textures.Ensure("aux", DepthArray(1));
        textures.Ensure("out", DepthArray(1));
        textures.Export("out");
        var writer = new ArrayBufferWriter<RenderCommand>(64);

        graph.AddRasterPass("prepass", RenderPassEvent.Prepass)
            .Depth(graph.Texture("aux"), LoadOp.Clear).Record(graph, Nothing);
        graph.AddRasterPass("main", RenderPassEvent.Opaque)
            .Depth(graph.Texture("out"), LoadOp.Clear).Reads(graph.Texture("aux")).Record(graph, Nothing);

        var store = DepthStoreOf(graph, writer, 0);
        await Assert.That(store).IsEqualTo(StoreOp.Store);
    }

    [Test]
    public async Task an_attachment_a_later_pass_loads_is_stored_and_the_last_write_is_not()
    {
        var (graph, textures) = OwnedGraph();
        textures.Ensure("hdr", DepthArray(1));
        textures.Ensure("out", DepthArray(1));
        textures.Export("out");
        var writer = new ArrayBufferWriter<RenderCommand>(64);

        graph.AddRasterPass("opaque", RenderPassEvent.Opaque)
            .Depth(graph.Texture("hdr"), LoadOp.Clear).Record(graph, Nothing);
        graph.AddRasterPass("blend", RenderPassEvent.Transparent)
            .Depth(graph.Texture("hdr"), LoadOp.Load).Record(graph, Nothing);
        graph.AddRasterPass("present", RenderPassEvent.Composite)
            .Depth(graph.Texture("out"), LoadOp.Clear).Reads(graph.Texture("hdr")).Record(graph, Nothing);

        var opaqueStore = DepthStoreOf(graph, writer, 0);
        var blendStore = DepthStoreOf(graph, writer, 1);
        await Assert.That(opaqueStore).IsEqualTo(StoreOp.Store);
        await Assert.That(blendStore).IsEqualTo(StoreOp.Store);
    }

    /// <summary>A history read runs before its writer on purpose and still consumes the write —
    /// next frame — so the writer stays stored however the two are ordered.</summary>
    [Test]
    public async Task a_history_read_keeps_the_writer_stored_even_though_the_reader_runs_first()
    {
        var (graph, textures) = OwnedGraph();
        textures.Ensure("history", DepthArray(1));
        textures.Ensure("out", DepthArray(1));
        textures.Export("out");
        var writer = new ArrayBufferWriter<RenderCommand>(64);

        graph.AddRasterPass("reader", RenderPassEvent.Prepass)
            .Depth(graph.Texture("out"), LoadOp.Clear).ReadsHistory(graph.Texture("history")).Record(graph, Nothing);
        graph.AddRasterPass("writer", RenderPassEvent.Post)
            .Depth(graph.Texture("history"), LoadOp.Clear).Record(graph, Nothing);

        var passes = graph.Compile(writer).Passes.Length;
        var store = DepthStoreOf(graph, writer, 1);
        await Assert.That(passes).IsEqualTo(2);
        await Assert.That(store).IsEqualTo(StoreOp.Store);
    }

    [Test]
    public async Task an_exported_or_imported_attachment_is_always_stored()
    {
        var (graph, textures) = OwnedGraph();
        textures.Ensure("scene", DepthArray(1));
        textures.Export("scene");
        var imported = graph.ImportDepth(new TextureHandle(5, 1));
        var writer = new ArrayBufferWriter<RenderCommand>(64);

        graph.AddRasterPass("capture", RenderPassEvent.SceneColorCapture)
            .Depth(graph.Texture("scene"), LoadOp.Clear).Record(graph, Nothing);
        graph.AddRasterPass("host", RenderPassEvent.Overlay)
            .Depth(imported, LoadOp.Clear).Record(graph, Nothing);

        var exportedStore = DepthStoreOf(graph, writer, 0);
        var importedStore = DepthStoreOf(graph, writer, 1);
        await Assert.That(exportedStore).IsEqualTo(StoreOp.Store);
        await Assert.That(importedStore).IsEqualTo(StoreOp.Store);
    }

    [Test]
    public async Task a_declared_store_op_is_not_second_guessed()
    {
        var (graph, textures) = OwnedGraph();
        textures.Ensure("aux", DepthArray(1));
        var writer = new ArrayBufferWriter<RenderCommand>(64);

        graph.AddRasterPass("kept", RenderPassEvent.Prepass)
            .Depth(graph.Texture("aux"), LoadOp.Clear, StoreOp.Store).NeverCull().Record(graph, Nothing);

        var store = DepthStoreOf(graph, writer, 0);
        await Assert.That(store).IsEqualTo(StoreOp.Store);
    }

    [Test]
    public async Task loading_what_nothing_wrote_this_frame_is_reported_by_pass_and_resource()
    {
        var textures = new GraphTextureRegistry(new FakeTextureFactory());
        var log = new CapturingLogger();
        var graph = new FrameGraph(textures, logger: log);
        textures.Ensure("history", DepthArray(1));
        textures.Export("history");
        var writer = new ArrayBufferWriter<RenderCommand>(64);

        graph.AddRasterPass("accumulate", RenderPassEvent.Post)
            .Depth(graph.Texture("history"), LoadOp.Load).Record(graph, Nothing);
        graph.Compile(writer);

        await Assert.That(log.Messages).HasSingleItem();
        await Assert.That(log.Messages[0]).Contains("accumulate").And.Contains("history");
    }

    [Test]
    public async Task loading_what_an_earlier_pass_wrote_is_not_reported()
    {
        var textures = new GraphTextureRegistry(new FakeTextureFactory());
        var log = new CapturingLogger();
        var graph = new FrameGraph(textures, logger: log);
        textures.Ensure("hdr", DepthArray(1));
        textures.Export("hdr");
        var writer = new ArrayBufferWriter<RenderCommand>(64);

        graph.AddRasterPass("opaque", RenderPassEvent.Opaque)
            .Depth(graph.Texture("hdr"), LoadOp.Clear).Record(graph, Nothing);
        graph.AddRasterPass("blend", RenderPassEvent.Transparent)
            .Depth(graph.Texture("hdr"), LoadOp.Load).Record(graph, Nothing);
        graph.Compile(writer);

        await Assert.That(log.Messages).IsEmpty();
    }

    /// <summary>The edges checking the events. The event key decides order and nothing else
    /// does; this is what catches a key that put a reader ahead of its writer.</summary>
    [Test]
    public async Task reading_what_a_later_pass_writes_is_an_error_naming_both()
    {
        var (graph, textures) = OwnedGraph();
        textures.Ensure("mips", DepthArray(1));
        textures.Ensure("out", DepthArray(1));
        textures.Export("out");
        var writer = new ArrayBufferWriter<RenderCommand>(64);

        graph.AddRasterPass("composite", RenderPassEvent.Composite)
            .Depth(graph.Texture("out"), LoadOp.Clear).Reads(graph.Texture("mips")).Record(graph, Nothing);
        graph.AddRasterPass("bloom", RenderPassEvent.AfterComposite)
            .Depth(graph.Texture("mips"), LoadOp.Clear).Record(graph, Nothing);

        await Assert.That(() => graph.Compile(writer)).Throws<InvalidOperationException>()
            .WithMessageContaining("composite").And.WithMessageContaining("bloom").And.WithMessageContaining("mips");
    }

    [Test]
    public async Task loading_what_a_later_pass_writes_is_the_same_error()
    {
        var (graph, textures) = OwnedGraph();
        textures.Ensure("hdr", DepthArray(1));
        var writer = new ArrayBufferWriter<RenderCommand>(64);

        // Private target, so the check applies; NeverCull keeps the reader (and through its
        // load, the writer) alive without exporting anything.
        graph.AddRasterPass("blend", RenderPassEvent.Opaque)
            .Depth(graph.Texture("hdr"), LoadOp.Load).NeverCull().Record(graph, Nothing);
        graph.AddRasterPass("opaque", RenderPassEvent.Transparent)
            .Depth(graph.Texture("hdr"), LoadOp.Clear).Record(graph, Nothing);

        await Assert.That(() => graph.Compile(writer)).Throws<InvalidOperationException>()
            .WithMessageContaining("blend").And.WithMessageContaining("opaque");
    }

    /// <summary>A bound resource nothing writes this frame is allowed: the shadow array in a
    /// frame with no shadowed light is bound and never sampled.</summary>
    [Test]
    public async Task reading_what_nothing_writes_this_frame_is_allowed()
    {
        var (graph, textures) = OwnedGraph();
        textures.Ensure("shadows", DepthArray(1));
        textures.Ensure("out", DepthArray(1));
        textures.Export("out");
        var writer = new ArrayBufferWriter<RenderCommand>(64);

        graph.AddRasterPass("main", RenderPassEvent.Opaque)
            .Depth(graph.Texture("out"), LoadOp.Clear).Reads(graph.Texture("shadows")).Record(graph, Nothing);

        var passes = graph.Compile(writer).Passes.Length;
        await Assert.That(passes).IsEqualTo(1);
    }

    /// <summary>An imported target may have been initialized by the host before the graph runs.</summary>
    [Test]
    public async Task loading_an_external_target_before_any_writer_is_allowed()
    {
        var graph = GraphWithOneColorTarget(out var imported);
        var writer = new ArrayBufferWriter<RenderCommand>(64);

        graph.AddRasterPass("first", RenderPassEvent.Opaque)
            .Color(0, imported, LoadOp.Load).Record(graph, Nothing);
        graph.AddRasterPass("second", RenderPassEvent.Post)
            .Color(0, imported, LoadOp.Clear).Record(graph, Nothing);

        var passes = graph.Compile(writer).Passes.Length;
        await Assert.That(passes).IsEqualTo(2);
    }

    [Test]
    public async Task declaring_a_group_index_twice_on_one_pass_is_refused()
    {
        var (graph, textures, _) = BindingGraph();
        textures.Ensure("a", DepthArray(1));
        textures.Ensure("out", DepthArray(1));
        textures.Export("out");

        var pass = graph.AddRasterPass("p", RenderPassEvent.Opaque)
            .Depth(graph.Texture("out"), LoadOp.Clear)
            .BindGroup(0, "g", SomeLayout, [GraphBinding.Texture(0, graph.Texture("a"))]);

        await Assert.That(() => pass.BindGroup(0, "g2", SomeLayout, [])).Throws<InvalidOperationException>()
            .WithMessageContaining("p").And.WithMessageContaining("0");
    }

    [Test]
    public async Task a_group_with_more_entries_than_the_cache_holds_is_refused_by_name()
    {
        var (graph, textures, _) = BindingGraph();
        textures.Ensure("out", DepthArray(1));
        textures.Export("out");
        var entries = new GraphBinding[17];
        for (var i = 0; i < entries.Length; i++) entries[i] = GraphBinding.Sampler((uint)i, new SamplerHandle(1, 1));

        var pass = graph.AddRasterPass("wide", RenderPassEvent.Opaque).Depth(graph.Texture("out"), LoadOp.Clear);

        await Assert.That(() => pass.BindGroup(0, "g", SomeLayout, entries)).Throws<ArgumentOutOfRangeException>()
            .WithMessageContaining("wide");
    }

    /// <summary>Every backend rejects sampling the attachment being rendered into, at draw time
    /// and with a message about a bind group. The graph names the pass and the resource.</summary>
    [Test]
    public async Task reading_what_the_same_pass_renders_into_is_an_error()
    {
        var (graph, textures) = OwnedGraph();
        textures.Ensure("hdr", DepthArray(1));
        textures.Export("hdr");
        var writer = new ArrayBufferWriter<RenderCommand>(64);

        graph.AddRasterPass("main", RenderPassEvent.Opaque)
            .Depth(graph.Texture("hdr"), LoadOp.Clear).Reads(graph.Texture("hdr")).Record(graph, Nothing);

        await Assert.That(() => graph.Compile(writer)).Throws<InvalidOperationException>()
            .WithMessageContaining("main").And.WithMessageContaining("hdr");
    }

    /// <summary>An exported target's writers are all in this graph, so reading it before its
    /// writer is the same mistake as for a private one — a material on the opaque bucket
    /// sampling the scene color, say.</summary>
    [Test]
    public async Task reading_an_exported_target_before_its_writer_is_still_an_error()
    {
        var (graph, textures) = OwnedGraph();
        textures.Ensure("scene", DepthArray(1));
        textures.Ensure("out", DepthArray(1));
        textures.Export("scene");
        textures.Export("out");
        var writer = new ArrayBufferWriter<RenderCommand>(64);

        graph.AddRasterPass("opaque", RenderPassEvent.Opaque)
            .Depth(graph.Texture("out"), LoadOp.Clear).Reads(graph.Texture("scene")).Record(graph, Nothing);
        graph.AddRasterPass("capture", RenderPassEvent.SceneColorCapture)
            .Depth(graph.Texture("scene"), LoadOp.Clear).Record(graph, Nothing);

        await Assert.That(() => graph.Compile(writer)).Throws<InvalidOperationException>()
            .WithMessageContaining("opaque").And.WithMessageContaining("capture");
    }
}
