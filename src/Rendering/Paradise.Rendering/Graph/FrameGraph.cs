using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Paradise.Rendering.Graph;

/// <summary>Records one pass's commands during <see cref="FrameGraph.Compile"/>.
///
/// <para>The signature carries state instead of capturing it: <paramref name="context"/> is the
/// object that declared the pass and <paramref name="argument"/> the integer it supplied — a shadow
/// layer or bloom mip. Explicit state allows cached static callbacks without allocating a closure
/// per pass per frame.</para></summary>
public delegate void PassRecorder(object context, ref PassRecording pass, int argument);

/// <summary>The typed form of <see cref="PassRecorder"/>: the feature that declared the pass
/// arrives as itself, so a recorder reads its own fields instead of opening with a cast. The
/// integer stays for the one thing it is genuinely the argument of — a shadow layer, a bloom mip.</summary>
public delegate void PassRecorder<TFeature>(TFeature feature, ref PassRecording pass, int argument)
    where TFeature : class;

/// <summary>Who can observe a resource, which is what decides whether writing it is worth
/// doing.</summary>
public enum GraphResourceScope
{
    /// <summary>Something outside the graph reads this — it is presented, sampled by a host, or
    /// handed to game code. Writing it is observable, so a pass that writes it is never culled.
    /// The default, because it is the assumption that cannot silently lose work.</summary>
    External,

    /// <summary>Only passes in this graph consume it. A write nobody declares a
    /// <see cref="FrameGraph.PassBuilder.Reads(GraphTexture)"/> for is dead, and the pass producing it is culled.
    ///
    /// <para>This is information the declaring code has and the graph cannot derive: the read
    /// usually lives inside a bind group built once at resize, where nothing in the frame's
    /// declaration mentions it. Marking a resource graph-only is a promise that every consumer of
    /// it declares that read.</para></summary>
    GraphOnly,
}

/// <summary>A texture the graph can route a pass's attachment to. Opaque by design: it is an index
/// into the graph's resource table, not a GPU handle, so the same declaration can later resolve to
/// a pooled transient without the declaring code changing.</summary>
public readonly record struct GraphTexture(int Index)
{
    internal bool IsValid => Index >= 0;
    public static readonly GraphTexture Invalid = new(-1);
}

/// <summary>A buffer the graph tracks reads and writes of, so a compute pass that fills it and
/// the pass that consumes it are ordered and culled by the same rules as textures. The graph
/// never allocates it; a feature imports the buffer it owns.</summary>
public readonly record struct GraphBuffer(int Index)
{
    internal bool IsValid => Index >= 0;
    public static readonly GraphBuffer Invalid = new(-1);
}

/// <summary>Builds, sorts and culls passes before recording a frame command stream.</summary>
/// <remarks>Pass events replace manual index arithmetic. Unread graph-only outputs are culled;
/// store operations are inferred from later reads and external visibility. Reset reuses storage for
/// allocation-free steady-state frames.</remarks>
public sealed partial class FrameGraph
{
    private const int MaxColorAttachments = RenderPassDesc.MaxColorAttachments;
    private const int MaxBindGroups = 4;

    private readonly List<Resource> _resources = [];
    private readonly Dictionary<string, int> _owned = new(StringComparer.Ordinal);
    private readonly List<Pass> _passes = [];
    private readonly List<ReadEdge> _reads = [];
    private readonly List<WriteEdge> _writes = [];
    private readonly List<GraphBinding> _bindings = [];
    private readonly Stack<int> _liveStack = new();
    private readonly ILogger _log;
    private int[] _order = [];
    private readonly ConditionalWeakTable<ArrayBufferWriter<RenderCommand>, CompiledTables> _compiledTables = new();

    private sealed class CompiledTables
    {
        public RenderPassDesc[] Descriptions { get; set; } = [];
        public HostPassInvocation[] HostPasses { get; set; } = [];
    }

    /// <param name="textures">The targets this graph owns. Null for a graph that only routes
    /// imported resources.</param>
    /// <param name="bindGroups">Where a pass's declared bind groups are resolved. Null for a
    /// graph whose passes bind nothing through it.</param>
    /// <param name="logger">Where compile-time findings go. Null discards them.</param>
    public FrameGraph(GraphTextureRegistry? textures = null, BindGroupCache? bindGroups = null, ILogger? logger = null)
    {
        Textures = textures;
        BindGroups = bindGroups;
        _log = logger ?? NullLogger.Instance;
        // Index 0 is always the backbuffer, so Reset never has to re-add it and Backbuffer needs
        // no null check at a declaration site.
        _resources.Add(new Resource(ResourceKind.Backbuffer, GraphResourceScope.External, default, default, null, default));
    }

    /// <summary>The targets this graph owns, or null.</summary>
    public GraphTextureRegistry? Textures { get; }

    /// <summary>The cache declared bind groups resolve through, or null.</summary>
    public BindGroupCache? BindGroups { get; }

    /// <summary>The frame's presentation target. Always <see cref="GraphResourceScope.External"/>:
    /// the whole point of the frame is that somebody sees it.</summary>
    public static GraphTexture Backbuffer => new(0);

    /// <summary>How many passes the last <see cref="Compile"/> dropped as unreachable.</summary>
    public int CulledPassCount { get; private set; }

    /// <summary>The passes the last <see cref="Compile"/> recorded, in the order they were begun
    /// — raster, compute and host callbacks alike. The k-th name is the k-th pass a backend's per-pass timing
    /// reports, which is how a profiler puts a name to a number.</summary>
    public IReadOnlyList<string> LivePassNames => _livePassNames;

    private readonly List<string> _livePassNames = [];

    /// <summary>Drop the previous frame's declarations. Capacity is kept.</summary>
    public void Reset()
    {
        _passes.Clear();
        _reads.Clear();
        _writes.Clear();
        _bindings.Clear();
        _owned.Clear();
        _resources.RemoveRange(1, _resources.Count - 1);
    }

    /// <summary>Route a color attachment to a texture view the caller owns.</summary>
    public GraphTexture ImportColor(TextureViewHandle view, GraphResourceScope scope = GraphResourceScope.External)
    {
        _resources.Add(new Resource(ResourceKind.ImportedColor, scope, view, default, null, default));
        return new GraphTexture(_resources.Count - 1);
    }

    /// <summary>Route a depth attachment to a texture the caller owns. <paramref name="view"/>
    /// selects one slice of an array (a shadow-map layer); default takes the texture's own view.</summary>
    public GraphTexture ImportDepth(TextureHandle texture, TextureViewHandle view = default,
        GraphResourceScope scope = GraphResourceScope.External)
    {
        _resources.Add(new Resource(ResourceKind.ImportedDepth, scope, view, texture, null, default));
        return new GraphTexture(_resources.Count - 1);
    }

    /// <summary>Track a buffer the caller owns. A compute pass that binds it for writing becomes
    /// its producer; a pass that binds it for reading depends on that producer, and a
    /// <see cref="GraphResourceScope.GraphOnly"/> buffer nobody reads culls whoever fills it —
    /// which is how a ray-trace pass whose only output is a hit buffer is switched off from the
    /// consumer's side, the way a texture producer already is.</summary>
    public GraphBuffer ImportBuffer(BufferHandle buffer, GraphResourceScope scope = GraphResourceScope.External)
    {
        if (!buffer.IsValid) throw new ArgumentException("Buffer handle is invalid.", nameof(buffer));
        _resources.Add(new Resource(ResourceKind.ImportedBuffer, scope, default, default, null, buffer));
        return new GraphBuffer(_resources.Count - 1);
    }

    /// <summary>A target the graph owns, by its <see cref="GraphTextureRegistry"/> name. One
    /// resource per name per frame, however many passes ask — which is what lets a read of the
    /// whole shadow array find the passes that each wrote one layer of it. Its scope is derived:
    /// private unless the registry exported it.</summary>
    public GraphTexture Texture(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (_owned.TryGetValue(name, out var index)) return new GraphTexture(index);

        var textures = Textures ?? throw new InvalidOperationException(
            "This graph owns no textures; import the resource instead.");
        var scope = textures.IsExported(name) ? GraphResourceScope.External : GraphResourceScope.GraphOnly;
        _resources.Add(new Resource(ResourceKind.Owned, scope, textures.View(name), textures.Texture(name), name, default));
        index = _resources.Count - 1;
        _owned.Add(name, index);
        return new GraphTexture(index);
    }

    /// <summary>Declare a raster pass. <paramref name="offset"/> shifts it within the event's gap —
    /// <c>Opaque + 1</c> runs immediately after the built-in opaque pass and still before anything
    /// at <see cref="RenderPassEvent.AfterOpaque"/>.</summary>
    public PassBuilder AddRasterPass(string name, RenderPassEvent when, int offset = 0) =>
        AddPass(name, when, offset, PassKind.Raster);

    /// <summary>Declare a compute pass. It has no attachments, so what it produces is declared
    /// through its bind groups — a <see cref="GraphBinding.StorageTexture"/> or a
    /// <see cref="GraphBinding.TrackedBuffer"/> bound for writing
    /// — or with <see cref="PassBuilder.Writes(GraphTexture)"/> when the write goes through a
    /// group the graph does not build. It is sorted, culled and ordered exactly like a raster
    /// pass; only the lowering differs, and it takes no slot in the pass table.</summary>
    public PassBuilder AddComputePass(string name, RenderPassEvent when, int offset = 0) =>
        AddPass(name, when, offset, PassKind.Compute);

    /// <summary>Declare a native host callback that loads and stores one color target.</summary>
    /// <remarks>The callback runs at submission, outside any stream render or compute pass.
    /// Declare additional native resource dependencies with Reads and Writes. Browsers skip it.</remarks>
    public PassBuilder AddHostPass(string name, RenderPassEvent when, HostRenderPass callback,
        GraphTexture target, int offset = 0)
    {
        ArgumentNullException.ThrowIfNull(callback);
        if (!target.IsValid || target.Index >= _resources.Count)
            throw new ArgumentException("Host target is not a graph resource.", nameof(target));
        if (_resources[target.Index].Kind is ResourceKind.ImportedDepth or ResourceKind.ImportedBuffer)
            throw new ArgumentException("Host target must be a color texture.", nameof(target));
        var builder = AddPass(name, when, offset, PassKind.Host);
        ref var pass = ref PassAt(_passes.Count - 1);
        pass.HostCallback = callback;
        pass.ColorCount = 1;
        pass.Colors[0] = new Attachment { Target = target, Load = LoadOp.Load, Store = StoreOp.Store, Resolve = GraphTexture.Invalid };
        return builder;
    }

    private PassBuilder AddPass(string name, RenderPassEvent when, int offset, PassKind kind)
    {
        ArgumentNullException.ThrowIfNull(name);
        _passes.Add(new Pass
        {
            Name = name,
            Kind = kind,
            SortKey = (int)when + offset,
        });
        return new PassBuilder(this, _passes.Count - 1);
    }

    /// <summary>Sort, cull, resolve attachments, and record every surviving pass into
    /// <paramref name="writer"/>. The returned stream borrows the writer's memory, so it is valid
    /// until the writer is next reset.</summary>
    /// <remarks>The concrete <see cref="ArrayBufferWriter{T}"/> rather than
    /// <see cref="IBufferWriter{T}"/>: the stream has to carry back what was recorded, and the
    /// interface has no way to read that. Pretending otherwise would only move the cast to a
    /// runtime failure. Appended to a writer that already holds commands, the stream holds only
    /// this compilation's: the earlier ones index the pass and host tables of their own stream.</remarks>
    public RenderCommandStream Compile(ArrayBufferWriter<RenderCommand> writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        var start = writer.WrittenCount;

        var tables = _compiledTables.GetValue(writer, static _ => new CompiledTables());
        // Only a reset writer releases its previous stream's tables. Another writer gets its
        // own storage, and appending without a reset leaves the earlier arrays untouched.
        if (writer.WrittenCount != 0)
        {
            tables.Descriptions = [];
            tables.HostPasses = [];
        }
        Array.Clear(tables.HostPasses);
        var declared = _passes.Count;
        if (tables.HostPasses.Length < declared) tables.HostPasses = new HostPassInvocation[Math.Max(declared, 16)];
        if (_order.Length < declared) _order = new int[Math.Max(declared, 16)];
        if (tables.Descriptions.Length < declared) tables.Descriptions = new RenderPassDesc[Math.Max(declared, 16)];

        var passes = CollectionsMarshal.AsSpan(_passes);
        Validate(passes, declared);
        MarkLive(passes, declared);

        var count = 0;
        for (var i = 0; i < declared; i++)
            if (passes[i].Live)
                _order[count++] = i;
        CulledPassCount = declared - count;

        // Stable sorting preserves declaration order for equal events without allocating a comparer.
        for (var i = 1; i < count; i++)
        {
            var current = _order[i];
            var key = passes[current].SortKey;
            var j = i - 1;
            while (j >= 0 && passes[_order[j]].SortKey > key)
            {
                _order[j + 1] = _order[j];
                j--;
            }
            _order[j + 1] = current;
        }
        CheckReadsFollowWrites(passes, count);

        // Only raster passes occupy the pass table: a compute pass has no attachments, so the
        // table index a BeginPass carries counts raster passes in sorted order and skips compute.
        var rasterCount = 0;
        for (var slot = 0; slot < count; slot++)
        {
            ref var pass = ref passes[_order[slot]];
            if (pass.Kind != PassKind.Raster) continue;
            ref var desc = ref tables.Descriptions[rasterCount++];
            desc = new RenderPassDesc(pass.ColorCount, ResolveDepth(passes, slot, count));
            for (var c = 0; c < pass.ColorCount; c++)
                desc[c] = ResolveColor(passes, slot, count, c);
        }

        // Bind groups resolve only for passes that survived culling: a culled feature's groups
        // are never requested, so the cache lets them go instead of holding views nobody samples.
        for (var slot = 0; slot < count; slot++)
            ResolveBindGroups(ref passes[_order[slot]]);

        var encoder = new RenderCommandEncoder(writer);
        var rasterSlot = 0;
        var hostSlot = 0;
        _livePassNames.Clear();
        for (var slot = 0; slot < count; slot++)
        {
            ref var pass = ref passes[_order[slot]];
            _livePassNames.Add(pass.Name);
            var recording = new PassRecording(encoder, pass.Groups, pass.Name);
            if (pass.Kind == PassKind.Host)
            {
                var target = ResolveColor(passes, slot, count, 0).ColorView;
                tables.HostPasses[hostSlot] = new HostPassInvocation(pass.HostCallback!, target);
                encoder.HostPass(hostSlot++);
            }
            else if (pass.Kind == PassKind.Compute)
            {
                encoder.BeginComputePass(pass.Async);
                pass.Invoke!(pass.Recorder!, pass.Context!, ref recording, pass.Argument);
                encoder.EndComputePass();
            }
            else
            {
                encoder.BeginPass(rasterSlot++);
                pass.Invoke!(pass.Recorder!, pass.Context!, ref recording, pass.Argument);
                encoder.EndPass();
            }
        }

        return new RenderCommandStream(writer.WrittenMemory[start..], tables.Descriptions.AsMemory(0, rasterCount))
        {
            HostPasses = tables.HostPasses.AsMemory(0, hostSlot),
            PassNames = _livePassNames,
        };
    }

    private void ResolveBindGroups(ref Pass pass)
    {
        Span<BindGroupEntryDesc> entries = stackalloc BindGroupEntryDesc[BindGroupCache.MaxEntries];
        for (var g = 0; g < MaxBindGroups; g++)
        {
            ref var group = ref pass.GroupDecls[g];
            if (group.Layout is null) continue;

            for (var i = 0; i < group.Count; i++)
                entries[i] = Resolve(_bindings[group.Start + i]);
            pass.Groups[g] = BindGroups!.Get(group.Name, group.Layout, entries[..group.Count]);
        }
    }

    private BindGroupEntryDesc Resolve(in GraphBinding binding)
    {
        switch (binding.Kind)
        {
            case GraphBindingKind.Raw:
                return binding.Raw;
            case GraphBindingKind.BufferRead:
            case GraphBindingKind.BufferWrite:
            {
                var buffer = _resources[binding.TargetBuffer.Index];
                // The declaration carried the window; the handle is the graph's to supply.
                return BindGroupEntryDesc.ForBuffer(binding.Binding, buffer.Buffer, binding.Raw.Offset, binding.Raw.Size);
            }
        }

        var resource = _resources[binding.Target.Index];
        if (resource.Kind != ResourceKind.Owned)
            throw new InvalidOperationException("A bind group can name only textures the graph owns; bind an imported view with GraphBinding.View.");
        var view = binding.Kind == GraphBindingKind.TextureArrayView
            ? Textures!.ArrayView(resource.Name!)
            : resource.View;
        return BindGroupEntryDesc.ForTextureView(binding.Binding, view);
    }

    private void Validate(Span<Pass> passes, int count)
    {
        for (var i = 0; i < count; i++)
        {
            ref var pass = ref passes[i];
            if (pass.Kind == PassKind.Raster && pass.ColorCount == 0 && !pass.HasDepth)
                throw new InvalidOperationException(
                    $"Raster pass '{pass.Name}' declares no attachments; it would render nowhere.");
            if (pass.Kind != PassKind.Host && pass.Recorder is null)
                throw new InvalidOperationException(
                    $"Pass '{pass.Name}' was declared but never given a recorder.");
            RequireResolvesApart(in pass);
        }

        // Reject graph-declared feedback with the pass and resource names. This graph models
        // separate producers and consumers, not in-place read/write storage dependencies.
        foreach (var edge in _reads)
        {
            if (edge.History) continue;
            if (WritesResource(passes, edge.Pass, edge.Resource))
                throw new InvalidOperationException(
                    $"Pass '{passes[edge.Pass].Name}' reads '{NameOf(edge.Resource)}' while writing it.");
        }
    }

    /// <summary>Rejects a resolve target that the same pass also renders into or resolves another slot into.</summary>
    /// <remarks>Checked here, over the finished pass, so the order of its declarations does not matter. A backend
    /// would refuse it too, without the pass's and the texture's names.</remarks>
    private void RequireResolvesApart(in Pass pass)
    {
        for (var c = 0; c < pass.ColorCount; c++)
        {
            var target = pass.Colors[c].Resolve;
            if (!target.IsValid) continue;
            var taken = pass.HasDepth && pass.Depth.Target.Index == target.Index;
            for (var other = 0; other < pass.ColorCount && !taken; other++)
                taken = pass.Colors[other].Target.Index == target.Index
                    || (other != c && pass.Colors[other].Resolve.Index == target.Index);
            if (taken)
                throw new InvalidOperationException(
                    $"Pass '{pass.Name}' resolves color attachment {c} into '{NameOf(target.Index)}', which it also renders or resolves into.");
        }
    }

    /// <summary>Marks passes reachable from externally visible outputs by following their input
    /// dependencies.</summary>
    /// <remarks>Writes to external resources root a pass because consumers may exist outside this
    /// graph; importing every target intentionally prevents culling.</remarks>
    private void MarkLive(Span<Pass> passes, int count)
    {
        for (var i = 0; i < count; i++) passes[i].Live = false;

        _liveStack.Clear();
        for (var i = 0; i < count; i++)
            if (passes[i].NeverCull || WritesObservable(passes, i))
                _liveStack.Push(i);

        while (_liveStack.Count > 0)
        {
            var index = _liveStack.Pop();
            if (passes[index].Live) continue;
            passes[index].Live = true;

            foreach (var edge in _reads)
                if (edge.Pass == index)
                    PushProducers(passes, count, edge.Resource);

            // An attachment loaded rather than cleared is a read of whatever wrote it, and the
            // one kind the declaring code cannot forget to mention: it is in the attachment.
            ref var live = ref passes[index];
            for (var c = 0; c < live.ColorCount; c++)
                if (live.Colors[c].Load == LoadOp.Load)
                    PushProducers(passes, count, live.Colors[c].Target.Index);
            if (live.HasDepth && live.Depth.Load == LoadOp.Load)
                PushProducers(passes, count, live.Depth.Target.Index);
        }
    }

    private void PushProducers(Span<Pass> passes, int count, int resourceIndex)
    {
        for (var producer = 0; producer < count; producer++)
            if (!passes[producer].Live && WritesResource(passes, producer, resourceIndex))
                _liveStack.Push(producer);
    }

    private bool WritesObservable(Span<Pass> passes, int passIndex)
    {
        ref var pass = ref passes[passIndex];
        for (var c = 0; c < pass.ColorCount; c++)
            if (_resources[pass.Colors[c].Target.Index].Scope == GraphResourceScope.External)
                return true;
        if (pass.HasDepth && _resources[pass.Depth.Target.Index].Scope == GraphResourceScope.External)
            return true;
        foreach (var edge in _writes)
            if (edge.Pass == passIndex && _resources[edge.Resource].Scope == GraphResourceScope.External)
                return true;
        return false;
    }

    /// <summary>Whether <paramref name="passIndex"/> writes <paramref name="resourceIndex"/>, as
    /// an attachment or through a declared storage write.</summary>
    private bool WritesResource(Span<Pass> passes, int passIndex, int resourceIndex)
    {
        ref var pass = ref passes[passIndex];
        for (var c = 0; c < pass.ColorCount; c++)
            if (pass.Colors[c].Target.Index == resourceIndex)
                return true;
        if (pass.HasDepth && pass.Depth.Target.Index == resourceIndex)
            return true;
        foreach (var edge in _writes)
            if (edge.Pass == passIndex && edge.Resource == resourceIndex)
                return true;
        return false;
    }

    private ColorAttachmentDesc ResolveColor(Span<Pass> passes, int slot, int count, int color)
    {
        ref var a = ref passes[_order[slot]].Colors[color];
        var resource = _resources[a.Target.Index];
        var store = StoreOf(passes, slot, count, in a);
        var resolve = a.Resolve.IsValid ? _resources[a.Resolve.Index].View : default;
        return resource.Kind == ResourceKind.Backbuffer
            ? new ColorAttachmentDesc(RenderViewHandle.Invalid, a.Load, store, a.Clear)
            : new ColorAttachmentDesc(RenderViewHandle.Invalid, a.Load, store, a.Clear, resource.View, resolve);
    }

    private DepthAttachmentDesc? ResolveDepth(Span<Pass> passes, int slot, int count)
    {
        ref var pass = ref passes[_order[slot]];
        if (!pass.HasDepth) return null;
        ref var a = ref pass.Depth;
        var resource = _resources[a.Target.Index];
        var store = StoreOf(passes, slot, count, in a);
        // An owned depth target renders through the texture's own default view unless a layer was
        // chosen; an imported one renders through whatever view it was imported with.
        var view = resource.Kind switch
        {
            ResourceKind.Owned when a.Layer >= 0 => Textures!.SliceView(resource.Name!, (uint)a.Layer),
            ResourceKind.Owned => default,
            _ => resource.View,
        };
        return new DepthAttachmentDesc(resource.Texture, a.Load, store, a.ClearDepth, view);
    }

    /// <summary>Rejects reads ordered before the graph's first write.</summary>
    /// <remarks>Exempt history reads, resources with no writer, imported textures and backbuffers.
    /// Owned textures and tracked buffers remain checked, even when externally visible.</remarks>
    private void CheckReadsFollowWrites(Span<Pass> passes, int count)
    {
        for (var slot = 0; slot < count; slot++)
        {
            var index = _order[slot];
            foreach (var edge in _reads)
                if (edge.Pass == index && !edge.History)
                    RequireNoLaterWriter(passes, slot, count, edge.Resource);

            ref var pass = ref passes[index];
            for (var c = 0; c < pass.ColorCount; c++)
                if (pass.Colors[c].Load == LoadOp.Load)
                    RequireNoLaterWriter(passes, slot, count, pass.Colors[c].Target.Index);
            if (pass.HasDepth && pass.Depth.Load == LoadOp.Load)
                RequireNoLaterWriter(passes, slot, count, pass.Depth.Target.Index);
        }
    }

    private void RequireNoLaterWriter(Span<Pass> passes, int slot, int count, int resourceIndex)
    {
        // Owned textures and tracked buffers have all their writers in this graph; an imported
        // texture or the backbuffer may have been written by the host before the frame.
        var kind = _resources[resourceIndex].Kind;
        if (kind != ResourceKind.Owned && kind != ResourceKind.ImportedBuffer) return;
        if (WrittenBefore(passes, slot, resourceIndex)) return;
        for (var later = slot + 1; later < count; later++)
        {
            if (!WritesResource(passes, _order[later], resourceIndex)) continue;
            ref var writer = ref passes[_order[later]];
            ref var reader = ref passes[_order[slot]];
            throw new InvalidOperationException(
                $"Pass '{reader.Name}' (event {reader.SortKey}) reads '{NameOf(resourceIndex)}' before " +
                $"'{writer.Name}' (event {writer.SortKey}) writes it this frame. Move the reader after the " +
                "writer's event, or the writer before the reader's.");
        }
    }

    /// <summary>The declared store op, or the inferred one: keep the contents if anything after
    /// this pass consumes them or something outside the graph might, else discard.</summary>
    private StoreOp StoreOf(Span<Pass> passes, int slot, int count, in Attachment a)
    {
        var resourceIndex = a.Target.Index;
        // Owned only: a host may well have written an imported target before the frame.
        if (a.Load == LoadOp.Load && _resources[resourceIndex].Kind == ResourceKind.Owned
            && !WrittenBefore(passes, slot, resourceIndex))
            LogLoadOfUnwritten(_log, passes[_order[slot]].Name, NameOf(resourceIndex));

        if (a.Store is { } declared) return declared;
        if (_resources[resourceIndex].Scope == GraphResourceScope.External) return StoreOp.Store;
        return ReadAfter(passes, slot, count, resourceIndex) || ReadAsHistory(resourceIndex)
            ? StoreOp.Store
            : StoreOp.Discard;
    }

    // A history reader consumes the write next frame, wherever it sits in this one.
    private bool ReadAsHistory(int resourceIndex)
    {
        foreach (var edge in _reads)
            if (edge.History && edge.Resource == resourceIndex) return true;
        return false;
    }

    private bool ReadAfter(Span<Pass> passes, int slot, int count, int resourceIndex)
    {
        for (var later = slot + 1; later < count; later++)
        {
            var index = _order[later];
            if (Loads(in passes[index], resourceIndex)) return true;
            foreach (var edge in _reads)
                if (edge.Pass == index && edge.Resource == resourceIndex) return true;
        }
        return false;
    }

    private bool WrittenBefore(Span<Pass> passes, int slot, int resourceIndex)
    {
        for (var earlier = 0; earlier < slot; earlier++)
            if (WritesResource(passes, _order[earlier], resourceIndex)) return true;
        return false;
    }

    private static bool Loads(in Pass pass, int resourceIndex)
    {
        for (var c = 0; c < pass.ColorCount; c++)
            if (pass.Colors[c].Target.Index == resourceIndex && pass.Colors[c].Load == LoadOp.Load)
                return true;
        return pass.HasDepth && pass.Depth.Target.Index == resourceIndex && pass.Depth.Load == LoadOp.Load;
    }

    private string NameOf(int resourceIndex)
    {
        var resource = _resources[resourceIndex];
        return resource.Name ?? resource.Kind switch
        {
            ResourceKind.Backbuffer => "backbuffer",
            ResourceKind.ImportedBuffer => $"buffer#{resourceIndex}",
            _ => $"imported#{resourceIndex}",
        };
    }

    /// <summary>Loading what nothing wrote reads last frame's contents — or, after a resize,
    /// whatever the new allocation holds. Sometimes intended (a history buffer), never silent.</summary>
    [LoggerMessage(EventId = 1, Level = LogLevel.Debug,
        Message = "Pass '{Pass}' loads '{Resource}', which no earlier pass wrote this frame.")]
    private static partial void LogLoadOfUnwritten(ILogger logger, string pass, string resource);

    private enum ResourceKind : byte { Backbuffer, ImportedColor, ImportedDepth, Owned, ImportedBuffer }

    private enum PassKind : byte { Raster, Compute, Host }

    private readonly record struct Resource(
        ResourceKind Kind, GraphResourceScope Scope, TextureViewHandle View, TextureHandle Texture, string? Name, BufferHandle Buffer);

    private readonly record struct ReadEdge(int Pass, int Resource, bool History);

    private readonly record struct WriteEdge(int Pass, int Resource);

    private struct Attachment
    {
        public GraphTexture Target;
        public LoadOp Load;
        public StoreOp? Store;
        public ColorRgba Clear;
        public float ClearDepth;
        public int Layer;
        public GraphTexture Resolve;
    }

    [InlineArray(MaxColorAttachments)]
    private struct ColorSlots
    {
        private Attachment _slot0;
    }

    private struct GroupDecl
    {
        public string Name;
        public BindGroupLayoutDesc? Layout;
        public int Start;
        public int Count;
    }

    [InlineArray(MaxBindGroups)]
    private struct GroupDecls
    {
        private GroupDecl _slot0;
    }

    [InlineArray(MaxBindGroups)]
    private struct GroupHandles
    {
        private BindGroupHandle _slot0;
    }

    /// <summary>How a stored recorder is called. Typed and untyped recorders are both kept as a
    /// <see cref="Delegate"/> plus a cached adapter, avoiding a new adapter closure per declaration.</summary>
    private delegate void PassInvoker(Delegate recorder, object context, ref PassRecording pass, int argument);

    private static readonly PassInvoker s_invokeUntyped =
        static (Delegate recorder, object context, ref PassRecording pass, int argument) =>
            ((PassRecorder)recorder)(context, ref pass, argument);

    private static class Typed<TFeature> where TFeature : class
    {
        public static readonly PassInvoker Invoke =
            static (Delegate recorder, object context, ref PassRecording pass, int argument) =>
                ((PassRecorder<TFeature>)recorder)((TFeature)context, ref pass, argument);
    }

    private struct Pass
    {
        public string Name;
        public PassKind Kind;
        public int SortKey;
        public object? Context;
        public Delegate? Recorder;
        public HostRenderPass? HostCallback;
        public PassInvoker? Invoke;
        public int Argument;
        public int ColorCount;
        public ColorSlots Colors;
        public bool HasDepth;
        public Attachment Depth;
        public GroupDecls GroupDecls;
        public GroupHandles Groups;
        public bool NeverCull;
        public bool Async;
        public bool Live;
    }

    private ref Pass PassAt(int index) => ref CollectionsMarshal.AsSpan(_passes)[index];

    /// <summary>Fluent handle to the pass just declared. A struct over <c>(graph, index)</c> — it
    /// holds no state of its own, so passing it around copies nothing that matters.</summary>
    public readonly struct PassBuilder
    {
        private readonly FrameGraph _graph;
        private readonly int _index;

        internal PassBuilder(FrameGraph graph, int index)
        {
            _graph = graph;
            _index = index;
        }

        /// <summary>Bind a color attachment. Slots must be filled from 0 upward. A null
        /// <paramref name="store"/> lets the graph infer it.</summary>
        public PassBuilder Color(int slot, GraphTexture target, LoadOp load, StoreOp? store = null, ColorRgba clear = default)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(slot);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(slot, MaxColorAttachments);
            if (!target.IsValid) throw new ArgumentException("Attachment target is not a graph resource.", nameof(target));

            ref var pass = ref _graph.PassAt(_index);
            RequireRaster(in pass, "a color attachment");
            if (slot > pass.ColorCount)
                throw new ArgumentOutOfRangeException(nameof(slot),
                    $"Color slot {slot} skips slot {pass.ColorCount}; attachments must be bound in order.");
            // Binding it anew would drop the resolve and leave the pass the producer of a texture it never writes.
            if (slot < pass.ColorCount && pass.Colors[slot].Resolve.IsValid)
                throw new InvalidOperationException(
                    $"Pass '{pass.Name}' already resolves color attachment {slot}; it cannot be bound again.");
            pass.Colors[slot] = new Attachment { Target = target, Load = load, Store = store, Clear = clear, Resolve = GraphTexture.Invalid };
            if (slot == pass.ColorCount) pass.ColorCount++;
            return this;
        }

        /// <summary>Average the multisampled color attachment at <paramref name="slot"/> into
        /// <paramref name="target"/>, a single-sampled texture of its size and format, as the pass ends.</summary>
        /// <remarks>The pass becomes the target's producer, as if it rendered into it. The samples themselves are
        /// stored by the attachment's own rule: discarded unless a later pass loads or reads them.</remarks>
        public PassBuilder Resolve(int slot, GraphTexture target)
        {
            if (!target.IsValid) throw new ArgumentException("Resolve target is not a graph resource.", nameof(target));
            if (_graph._resources[target.Index].Kind == ResourceKind.Backbuffer)
                throw new ArgumentException("The backbuffer cannot be a resolve target; resolve into a texture and present that.", nameof(target));

            ref var pass = ref _graph.PassAt(_index);
            RequireRaster(in pass, "a resolve target");
            if ((uint)slot >= (uint)pass.ColorCount)
                throw new ArgumentOutOfRangeException(nameof(slot), $"Pass '{pass.Name}' has no color attachment {slot} to resolve.");
            if (pass.Colors[slot].Target.Index == target.Index)
                throw new ArgumentException("A color attachment cannot be resolved into itself.", nameof(target));
            if (_graph._resources[pass.Colors[slot].Target.Index].Kind == ResourceKind.Backbuffer)
                throw new InvalidOperationException($"Pass '{pass.Name}' draws slot {slot} into the backbuffer, which has one sample per pixel.");
            if (pass.Colors[slot].Resolve.IsValid)
                throw new InvalidOperationException($"Pass '{pass.Name}' already resolves color attachment {slot}.");
            pass.Colors[slot].Resolve = target;
            return Writes(target);
        }

        /// <summary>Bind the depth attachment. A null <paramref name="store"/> lets the graph
        /// infer it.</summary>
        public PassBuilder Depth(GraphTexture target, LoadOp load, StoreOp? store = null, float clear = 1f) =>
            DepthAttachment(target, -1, load, store, clear);

        /// <summary>Bind one layer of an owned depth array as the depth attachment. The pass still
        /// counts as writing the whole array, so a reader of the array keeps every layer's pass.</summary>
        public PassBuilder DepthLayer(GraphTexture target, uint layer, LoadOp load, StoreOp? store = null, float clear = 1f)
        {
            if (_graph._resources[target.Index].Kind != ResourceKind.Owned)
                throw new ArgumentException("Only a texture the graph owns can be rendered by layer; import the layer's view instead.", nameof(target));
            return DepthAttachment(target, (int)layer, load, store, clear);
        }

        private PassBuilder DepthAttachment(GraphTexture target, int layer, LoadOp load, StoreOp? store, float clear)
        {
            if (!target.IsValid) throw new ArgumentException("Attachment target is not a graph resource.", nameof(target));

            ref var pass = ref _graph.PassAt(_index);
            RequireRaster(in pass, "a depth attachment");
            pass.HasDepth = true;
            pass.Depth = new Attachment { Target = target, Load = load, Store = store, ClearDepth = clear, Layer = layer, Resolve = GraphTexture.Invalid };
            return this;
        }

        /// <summary>Declare a bind group the pass will bind at <paramref name="groupIndex"/>. Every
        /// tracked binding declares a read or write according to its kind, and the
        /// group is resolved after culling through the graph's <see cref="BindGroupCache"/>, so the
        /// recorder binds it by index with <see cref="PassRecording.SetBindGroup"/>.</summary>
        public PassBuilder BindGroup(uint groupIndex, string name, BindGroupLayoutDesc layout, ReadOnlySpan<GraphBinding> bindings)
        {
            if (_graph.PassAt(_index).Kind == PassKind.Host)
                throw new InvalidOperationException("Host callbacks own their native bind groups.");
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(groupIndex, (uint)MaxBindGroups);
            ArgumentNullException.ThrowIfNull(name);
            ArgumentNullException.ThrowIfNull(layout);
            if (_graph.BindGroups is null)
                throw new InvalidOperationException("This graph has no bind group cache; bind groups cannot be declared on its passes.");
            if (bindings.Length > BindGroupCache.MaxEntries)
                throw new ArgumentOutOfRangeException(nameof(bindings),
                    $"Pass '{_graph.PassAt(_index).Name}' declares {bindings.Length} entries in group {groupIndex}; the cache holds at most {BindGroupCache.MaxEntries}.");
            // A second declaration would replace the group but leave the first one's read edges on
            // the pass — a target swapped for black would keep its producer alive.
            if (_graph.PassAt(_index).GroupDecls[(int)groupIndex].Layout is not null)
                throw new InvalidOperationException(
                    $"Pass '{_graph.PassAt(_index).Name}' already declared bind group {groupIndex}.");

            var start = _graph._bindings.Count;
            foreach (var binding in bindings)
            {
                _graph._bindings.Add(binding);
                switch (binding.Kind)
                {
                    case GraphBindingKind.TextureView:
                    case GraphBindingKind.TextureArrayView:
                        Reads(binding.Target);
                        break;
                    case GraphBindingKind.StorageTextureView:
                        Writes(binding.Target);
                        break;
                    case GraphBindingKind.BufferRead:
                        Reads(binding.TargetBuffer);
                        break;
                    case GraphBindingKind.BufferWrite:
                        Writes(binding.TargetBuffer);
                        break;
                }
            }
            _graph.PassAt(_index).GroupDecls[(int)groupIndex] = new GroupDecl
            {
                Name = name, Layout = layout, Start = start, Count = bindings.Length,
            };
            return this;
        }

        /// <summary>Declare that this pass samples <paramref name="source"/> through a bind group
        /// the graph does not build — a material's, a host's. The escape hatch: a read declared on
        /// the pass with <see cref="BindGroup"/> cannot be forgotten, and this one can, and
        /// forgetting it on a private target culls the producer while the pass samples stale
        /// contents.</summary>
        public PassBuilder Reads(GraphTexture source)
        {
            if (!source.IsValid) throw new ArgumentException("Read source is not a graph resource.", nameof(source));
            _graph._reads.Add(new ReadEdge(_index, source.Index, History: false));
            return this;
        }

        /// <summary>Declare that this pass reads <paramref name="source"/> through a group the graph
        /// does not build. The buffer twin of <see cref="Reads(GraphTexture)"/>.</summary>
        public PassBuilder Reads(GraphBuffer source)
        {
            if (!source.IsValid) throw new ArgumentException("Read source is not a graph resource.", nameof(source));
            _graph._reads.Add(new ReadEdge(_index, source.Index, History: false));
            return this;
        }

        /// <summary>Declare that this pass writes <paramref name="target"/> other than as an
        /// attachment — a storage texture bound through a group the graph does not build. The pass
        /// becomes the target's producer for culling and ordering, exactly as if it rendered into
        /// it. Bound through <see cref="BindGroup"/> with <see cref="GraphBinding.StorageTexture"/>
        /// the declaration is derived and this call is unnecessary.</summary>
        public PassBuilder Writes(GraphTexture target)
        {
            if (!target.IsValid) throw new ArgumentException("Write target is not a graph resource.", nameof(target));
            _graph._writes.Add(new WriteEdge(_index, target.Index));
            return this;
        }

        /// <summary>Declare that this pass writes <paramref name="target"/>. The buffer twin of
        /// <see cref="Writes(GraphTexture)"/>.</summary>
        public PassBuilder Writes(GraphBuffer target)
        {
            if (!target.IsValid) throw new ArgumentException("Write target is not a graph resource.", nameof(target));
            _graph._writes.Add(new WriteEdge(_index, target.Index));
            return this;
        }

        private static void RequireRaster(in Pass pass, string what)
        {
            if (pass.Kind != PassKind.Raster)
                throw new InvalidOperationException($"Compute pass '{pass.Name}' cannot declare {what}; it has no attachments.");
        }

        /// <summary>Declare a previous-frame dependency on <paramref name="source"/>.</summary>
        /// <remarks>Keeps producers live and their output stored while exempting this read from
        /// same-frame ordering and feedback checks. This does not snapshot the texture; callers
        /// must order the read before overwriting its history or use separate history storage.</remarks>
        public PassBuilder ReadsHistory(GraphTexture source)
        {
            if (!source.IsValid) throw new ArgumentException("Read source is not a graph resource.", nameof(source));
            _graph._reads.Add(new ReadEdge(_index, source.Index, History: true));
            return this;
        }

        /// <summary>Keep this pass even when nothing reads its output — for work whose effect the
        /// graph cannot see, such as a readback or a side effect on a host-owned resource.</summary>
        public PassBuilder NeverCull()
        {
            _graph.PassAt(_index).NeverCull = true;
            return this;
        }

        /// <summary>Let this compute pass run on an asynchronous compute queue, overlapping the graphics passes
        /// around it that touch none of its resources (<see cref="IRenderer.SupportsAsyncCompute"/>).</summary>
        /// <remarks>A hint for work that depends on nothing rendered earlier in the frame, such as light binning
        /// from uploaded data; elsewhere the pass runs in order.</remarks>
        public PassBuilder AsyncCompute()
        {
            ref var pass = ref _graph.PassAt(_index);
            if (pass.Kind != PassKind.Compute)
                throw new InvalidOperationException($"Pass '{pass.Name}' is not a compute pass; only compute passes run asynchronously.");
            pass.Async = true;
            return this;
        }

        /// <summary>Supply the callback that records this pass's commands. See
        /// <see cref="PassRecorder"/> for why the state travels as parameters.</summary>
        public PassBuilder Record(object context, PassRecorder recorder, int argument = 0)
        {
            ArgumentNullException.ThrowIfNull(context);
            ArgumentNullException.ThrowIfNull(recorder);
            return Record(context, recorder, s_invokeUntyped, argument);
        }

        /// <summary>Supply the recorder as a method of the declaring feature's own type.</summary>
        public PassBuilder Record<TFeature>(TFeature feature, PassRecorder<TFeature> recorder, int argument = 0)
            where TFeature : class
        {
            ArgumentNullException.ThrowIfNull(feature);
            ArgumentNullException.ThrowIfNull(recorder);
            return Record(feature, recorder, Typed<TFeature>.Invoke, argument);
        }

        private PassBuilder Record(object context, Delegate recorder, PassInvoker invoke, int argument)
        {
            ref var pass = ref _graph.PassAt(_index);
            if (pass.Kind == PassKind.Host)
                throw new InvalidOperationException("Host passes already have a submission callback.");
            pass.Context = context;
            pass.Recorder = recorder;
            pass.Invoke = invoke;
            pass.Argument = argument;
            return this;
        }
    }
}
