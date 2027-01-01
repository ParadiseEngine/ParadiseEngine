using System;
using System.Collections.Generic;
using Paradise.Features;

namespace Paradise.Rendering.Graph;

/// <summary>Orders render features and drives them using frame-scoped configuration
/// switches.</summary>
/// <remarks>Spaced integer orders express setup dependencies; equal orders preserve insertion
/// order. Add declares each feature in the shared switchboard. Features with persistent state
/// implement OnEnabledChanged.</remarks>
public sealed class RenderPipeline : IDisposable
{
    /// <summary>Where a feature lands when its composer names no slot: after every built-in, in
    /// the order the features were added. What a host feature that consumes the finished frame
    /// wants, and the only sensible answer for one that says nothing.</summary>
    public const int DefaultOrder = int.MaxValue;

    private sealed class Entry(IRenderFeature feature, int order)
    {
        public IRenderFeature Feature { get; } = feature;
        public int Order { get; } = order;

        /// <summary>Whether this feature runs in the frame being built. Read from the switchboard
        /// ONCE per frame, by <see cref="BeginFrame"/>, and used by every phase after it.</summary>
        public bool EnabledThisFrame;

        /// <summary>The state the feature has been told about through
        /// <see cref="IRenderFeature.OnEnabledChanged"/>. Kept apart from
        /// <see cref="EnabledThisFrame"/> so the notification happens exactly on a transition,
        /// on the thread that begins the frame, however many times the switch was flipped in
        /// between.</summary>
        public bool Applied;
    }

    /// <summary>The features of <see cref="_entries"/>, without a second list to keep in step
    /// with it.</summary>
    private sealed class FeatureView(List<Entry> entries) : IReadOnlyList<IRenderFeature>
    {
        public IRenderFeature this[int index] => entries[index].Feature;
        public int Count => entries.Count;
        public IEnumerator<IRenderFeature> GetEnumerator()
        {
            foreach (var entry in entries) yield return entry.Feature;
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private readonly List<Entry> _entries = [];
    private readonly FrameBlackboard _blackboard = new();
    private bool _snapshotFresh;
    private bool _disposed;

    /// <param name="width">The frame size features are told on <see cref="Add"/>, before any
    /// resize, so a feature declares its targets once through the same call either way.</param>
    /// <param name="height">The frame height, as <paramref name="width"/>.</param>
    /// <param name="switches">The engine's feature configuration — REQUIRED, and required to be
    /// the one the rest of the process reads. A default here would mean a pipeline that quietly
    /// got a private switchboard, ran every feature at its declared default and ignored the config
    /// file with nothing to notice: the frame just renders, wrongly. A caller that genuinely
    /// configures nothing writes <c>new FeatureSwitches()</c> and has said so.</param>
    public RenderPipeline(uint width, uint height, FeatureSwitches switches)
    {
        ArgumentNullException.ThrowIfNull(switches);
        RenderSize = OutputSize = FrameSize.AtLeastOne(width, height);
        Switches = switches;
        Features = new FeatureView(_entries);
    }

    /// <summary>The width of the finished frame: <see cref="OutputSize"/>'s.</summary>
    public uint Width => OutputSize.Width;

    /// <summary>The height of the finished frame: <see cref="OutputSize"/>'s.</summary>
    public uint Height => OutputSize.Height;

    /// <summary>The size the scene is drawn at.</summary>
    public FrameSize RenderSize { get; private set; }

    /// <summary>The size of the finished frame.</summary>
    public FrameSize OutputSize { get; private set; }

    /// <summary>The setup order from which features work at <see cref="OutputSize"/>; those before it work at <see cref="RenderSize"/>.</summary>
    /// <remarks>It decides what <see cref="IRenderFeature.Resize"/>, <see cref="FrameContext.Width"/> and <see cref="FrameContext.Height"/>
    /// tell a feature, and matters only to a renderer that gives the pipeline two sizes.</remarks>
    public int OutputSizeOrder { get; init; } = int.MinValue;

    /// <summary>The engine's feature configuration, which this pipeline's features are declared
    /// into and read from. Flip a switch here and the next frame is different.</summary>
    public FeatureSwitches Switches { get; }

    /// <summary>Every feature, in setup order, including the ones currently switched off.</summary>
    public IReadOnlyList<IRenderFeature> Features { get; }

    /// <summary>Adds a feature at <paramref name="order"/> and tells it the current frame size there.
    /// Its declaration is registered with <see cref="Switches"/>, so it is listable and
    /// switchable from that moment — including by a config layer that was applied before the
    /// feature existed.</summary>
    public RenderPipeline Add(IRenderFeature feature, int order = DefaultOrder)
    {
        ArgumentNullException.ThrowIfNull(feature);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var definition = Switches.Declare(feature.Definition);
        var entry = new Entry(feature, order);
        var index = _entries.Count;
        while (index > 0 && _entries[index - 1].Order > order) index--;
        _entries.Insert(index, entry);

        Resize(entry);
        // Apply preexisting configuration immediately when it differs from the feature's default;
        // later notifications are driven by transitions in BeginFrame.
        var enabled = Switches.IsEnabled(definition.Id);
        entry.EnabledThisFrame = enabled;
        entry.Applied = enabled;
        if (enabled != definition.EnabledByDefault) feature.OnEnabledChanged(enabled);
        return this;
    }

    /// <summary>The first feature of type <typeparamref name="T"/>, for a host that configures
    /// one it did not construct.</summary>
    public T? Find<T>() where T : class, IRenderFeature
    {
        foreach (var entry in _entries)
            if (entry.Feature is T match) return match;
        return null;
    }

    /// <summary>Whether <paramref name="feature"/> runs in the frame being built — this frame's
    /// answer, not the switchboard's current one. <see cref="Switches"/> is where to ask what a
    /// switch says right now.</summary>
    public bool IsEnabled(IRenderFeature feature)
    {
        ArgumentNullException.ThrowIfNull(feature);
        return IsEnabled(feature.Definition.Id);
    }

    /// <inheritdoc cref="IsEnabled(IRenderFeature)"/>
    public bool IsEnabled(FeatureId id)
    {
        foreach (var entry in _entries)
            if (entry.Feature.Definition.Id == id) return entry.EnabledThisFrame;
        return false;
    }

    /// <summary>Snapshots feature switches and applies transitions for the next frame.</summary>
    /// <remarks>Setup calls this automatically; call earlier when frame preparation depends on
    /// feature state. All later phases use that snapshot, captured once so a configuration layer
    /// applied concurrently is in the frame whole or not at all. Transitions stay on this thread so
    /// configuration writers cannot release resources while rendering records them.</remarks>
    public void BeginFrame()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var snapshot = Switches.Capture();
        foreach (var entry in _entries)
        {
            entry.EnabledThisFrame = snapshot.IsEnabled(entry.Feature.Definition.Id);
            if (entry.EnabledThisFrame == entry.Applied) continue;
            entry.Applied = entry.EnabledThisFrame;
            entry.Feature.OnEnabledChanged(entry.EnabledThisFrame);
        }
        _snapshotFresh = true;
    }

    /// <summary>Prepare enabled features in order using the same switch snapshot as setup.</summary>
    public void PrepareFrame()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_snapshotFresh) BeginFrame();
        foreach (var entry in _entries)
            if (entry.EnabledThisFrame) entry.Feature.PrepareFrame();
    }

    /// <summary>The union of the requirements of the features running this frame.</summary>
    public FrameRequirements Requirements()
    {
        var requirements = FrameRequirements.None;
        foreach (var entry in _entries)
            if (entry.EnabledThisFrame) requirements |= entry.Feature.Requires;
        return requirements;
    }

    public void Resize(uint width, uint height)
    {
        var size = FrameSize.AtLeastOne(width, height);
        Resize(size, size);
    }

    /// <summary>Changes the size the scene is drawn at and the size of the finished frame together.</summary>
    public void Resize(FrameSize renderSize, FrameSize outputSize)
    {
        RenderSize = FrameSize.AtLeastOne(renderSize.Width, renderSize.Height);
        OutputSize = FrameSize.AtLeastOne(outputSize.Width, outputSize.Height);
        // Every feature, switched off ones included: a feature that skipped the resize would
        // hand out a stale target the frame it is switched back on. And those whose own size stays: what they keep
        // from earlier frames, a history or a depth they read, may be of the other.
        foreach (var entry in _entries) Resize(entry);
    }

    private FrameSize SizeAt(int order) => order < OutputSizeOrder ? RenderSize : OutputSize;

    private void Resize(Entry entry)
    {
        var size = SizeAt(entry.Order);
        entry.Feature.Resize(size.Width, size.Height);
    }

    /// <summary>Run every enabled feature's setup in order against <paramref name="graph"/>,
    /// which the caller has already reset for this frame.</summary>
    public void Setup(FrameGraph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ObjectDisposedException.ThrowIf(_disposed, this);

        // A caller that began the frame itself keeps that snapshot; one that did not gets it
        // here. Either way the flag is consumed, so the NEXT setup takes a fresh one.
        if (!_snapshotFresh) BeginFrame();
        _snapshotFresh = false;

        _blackboard.Clear();
        var requirements = Requirements();
        foreach (var entry in _entries)
        {
            if (!entry.EnabledThisFrame) continue;
            var frame = new FrameContext(graph, SizeAt(entry.Order), RenderSize, OutputSize, requirements, _blackboard);
            entry.Feature.Setup(in frame);
        }
    }

    /// <summary>Tell every enabled feature the frame is compiled and about to be submitted, in
    /// the same order they set up. The caller runs this between its compile and its submit; a
    /// feature that filled a buffer while recording uploads it here.</summary>
    public void BeforeSubmit()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        // This frame's answer, not the switchboard's: a feature that staged a buffer during
        // recording uploads it even if its switch went off while the graph was compiling.
        foreach (var entry in _entries)
            if (entry.EnabledThisFrame) entry.Feature.BeforeSubmit();
    }

    /// <summary>Tell every enabled feature whether the frame was submitted, in setup order.</summary>
    /// <remarks>The caller runs this after its submit, and also when the frame failed before it, with
    /// false: features commit state carried into the next frame only for a frame the GPU ran. Every
    /// feature is told even if some throw; failures are rethrown afterwards, as <see cref="Dispose"/> does.</remarks>
    public void EndFrame(bool submitted)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        List<Exception>? failures = null;
        foreach (var entry in _entries)
        {
            if (!entry.EnabledThisFrame) continue;
            try
            {
                entry.Feature.EndFrame(submitted);
            }
            catch (Exception error)
            {
                (failures ??= []).Add(error);
            }
        }
        Rethrow(failures, "Ending the frame failed in several render features.");
    }

    /// <summary>Features are disposed in reverse order, so a consumer goes before what it consumed.</summary>
    /// <remarks>Every feature is disposed even if some throw; one failure is rethrown as itself, several
    /// together as an <see cref="AggregateException"/>.</remarks>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        List<Exception>? failures = null;
        for (var i = _entries.Count - 1; i >= 0; i--)
        {
            try
            {
                _entries[i].Feature.Dispose();
            }
            catch (Exception error)
            {
                (failures ??= []).Add(error);
            }
        }
        _entries.Clear();
        Rethrow(failures, "Disposing render features failed.");
    }

    private static void Rethrow(List<Exception>? failures, string message)
    {
        if (failures is null) return;
        if (failures.Count == 1) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failures[0]);
        throw new AggregateException(message, failures);
    }
}
