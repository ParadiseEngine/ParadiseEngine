using TUnit.Assertions.Enums;
using System.Buffers;
using Paradise.Features;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Test;

/// <summary>The feature seam: features run in the order their slots put them in, see each other
/// only through the blackboard and the frame's requirements, and are skipped entirely when the
/// engine's feature configuration says they are off.</summary>
public class RenderPipelineTests
{
    private sealed class Probe(string name, FrameRequirements requires = FrameRequirements.None, bool enabledByDefault = true) : IRenderFeature
    {
        // Per test, not static: TUnit runs tests in parallel.
        public List<string> Log { get; init; } = [];

        public FeatureDefinition Definition { get; } = new($"test.{name}", enabledByDefault);
        public FrameRequirements Requires { get; } = requires;
        public FrameRequirements SeenRequirements { get; private set; }
        public bool SawTexture { get; private set; }
        public bool Disposed { get; private set; }
        public string? Publishes { get; init; }
        public string? Consumes { get; init; }
        public int Resized { get; private set; }
        public FrameSize Size { get; private set; }
        public (FrameSize Own, FrameSize Render, FrameSize Output) SeenSizes { get; private set; }
        public List<bool> EnabledChanges { get; } = [];

        public void Resize(uint width, uint height)
        {
            Resized++;
            Size = new FrameSize(width, height);
        }

        public void PrepareFrame() => Log.Add("prepare " + Definition.Name);

        public void BeforeSubmit() => Log.Add("submit " + Definition.Name);

        public void OnEnabledChanged(bool enabled)
        {
            EnabledChanges.Add(enabled);
            Log.Add((enabled ? "on " : "off ") + Definition.Name);
        }

        /// <summary>Flipped by a probe that has to change a switch from inside the frame — the
        /// deterministic stand-in for a debug panel doing it on another thread.</summary>
        public Action? DuringSetup { get; init; }

        public void Setup(in FrameContext frame)
        {
            Log.Add(Definition.Name);
            SeenRequirements = frame.Requirements;
            SeenSizes = (new FrameSize(frame.Width, frame.Height), frame.RenderSize, frame.OutputSize);
            DuringSetup?.Invoke();
            if (Publishes is not null)
            {
                frame.Textures.Ensure(Publishes, new TextureDesc(null, 4, 4, 1, 1, 1, TextureDimension.D2,
                    TextureFormat.Rgba16Float, TextureUsage.RenderAttachment | TextureUsage.TextureBinding));
                frame.Blackboard.Publish(Publishes, frame.Graph.Texture(Publishes));
            }
            if (Consumes is not null)
                SawTexture = frame.Blackboard.TryGet(Consumes, out _);
        }

        public bool ThrowOnDispose { get; init; }
        public bool ThrowOnEndFrame { get; init; }

        public void EndFrame(bool submitted)
        {
            Log.Add((submitted ? "commit " : "discard ") + Definition.Name);
            if (ThrowOnEndFrame) throw new InvalidOperationException("end frame " + Definition.Name + " failed");
        }

        public void Dispose()
        {
            Log.Add("dispose " + Definition.Name);
            Disposed = true;
            if (ThrowOnDispose) throw new InvalidOperationException("dispose " + Definition.Name + " failed");
        }
    }

    private static FrameGraph GraphWithTextures() => new(new GraphTextureRegistry(new FakeTextureFactory()));

    [Test]
    public async Task preparation_runs_in_feature_order_and_keeps_the_setup_switch_snapshot()
    {
        var log = new List<string>();
        var a = new Probe("a") { Log = log };
        var b = new Probe("b") { Log = log };
        var c = new Probe("c", enabledByDefault: false) { Log = log };
        using var pipeline = new RenderPipeline(8, 8, new FeatureSwitches())
            .Add(b, 200).Add(a, 100).Add(c, 300);
        log.Clear();
        pipeline.BeginFrame();
        pipeline.Switches.Set(a.Definition.Id, false);
        pipeline.Switches.Set(c.Definition.Id, true);
        pipeline.PrepareFrame();
        pipeline.Setup(GraphWithTextures());
        await Assert.That(log).IsEquivalentTo(
            ["prepare test.a", "prepare test.b", "test.a", "test.b"], CollectionOrdering.Matching);
        log.Clear();
        pipeline.PrepareFrame();
        pipeline.Setup(GraphWithTextures());
        await Assert.That(log).IsEquivalentTo(
            ["off test.a", "on test.c", "prepare test.b", "prepare test.c", "test.b", "test.c"],
            CollectionOrdering.Matching);
    }

    /// <summary>A pipeline of two sizes tells a feature the one of its place; every feature hears of a change of either.</summary>
    [Test]
    public async Task a_feature_is_told_the_size_of_its_side_of_the_output_order()
    {
        FrameSize render = new(6, 4), output = new(9, 7);
        Probe before = new("before"), at = new("at"), last = new("last"), late = new("late");
        using var pipeline = new RenderPipeline(9, 7, new FeatureSwitches()) { OutputSizeOrder = 100 }
            .Add(last).Add(before, 99).Add(at, 100);
        pipeline.Resize(render, output);
        pipeline.Add(late, 50);
        pipeline.Setup(GraphWithTextures());
        foreach (var probe in new[] { before, late })
            await Assert.That((probe.Size, probe.SeenSizes)).IsEqualTo((render, (render, render, output)));
        foreach (var probe in new[] { at, last })
            await Assert.That((probe.Size, probe.SeenSizes)).IsEqualTo((output, (output, render, output)));
        foreach (var probe in new[] { before, at, last }) await Assert.That(probe.Resized).IsEqualTo(2);
        await Assert.That((pipeline.Width, pipeline.Height)).IsEqualTo((9u, 7u));

        pipeline.Resize(5, 3);
        foreach (var probe in new[] { before, late, at, last }) await Assert.That(probe.Size).IsEqualTo(new FrameSize(5, 3));
    }

    [Test]
    public async Task features_set_up_in_list_order_and_skip_the_disabled()
    {
        var log = new List<string>();
        var a = new Probe("a") { Log = log };
        var b = new Probe("b") { Log = log };
        var c = new Probe("c") { Log = log };
        using var pipeline = new RenderPipeline(8, 8, new FeatureSwitches()).Add(a).Add(b).Add(c);
        pipeline.Switches.Set(b.Definition.Id, false);
        log.Clear();

        pipeline.Setup(GraphWithTextures());

        // "off test.b" leads: the frame adopts the switch when it begins, which is also where the
        // feature is told — not on the thread that flipped it.
        await Assert.That(log).IsEquivalentTo(["off test.b", "test.a", "test.c"], CollectionOrdering.Matching);
    }

    /// <summary>The switch is read every frame, so a host, a debug panel or a hot-reloaded config
    /// changes the frame without rebuilding anything.</summary>
    [Test]
    public async Task a_switch_flipped_between_frames_changes_the_next_frame()
    {
        var log = new List<string>();
        var a = new Probe("a") { Log = log };
        using var pipeline = new RenderPipeline(8, 8, new FeatureSwitches()).Add(a);

        pipeline.Setup(GraphWithTextures());
        pipeline.Switches.Set(a.Definition.Id, false);
        pipeline.Setup(GraphWithTextures());
        pipeline.Switches.Set(a.Definition.Id, true);
        pipeline.Setup(GraphWithTextures());

        // Each transition is announced by the frame that adopts it, immediately before the setups.
        await Assert.That(log).IsEquivalentTo(["test.a", "off test.a", "on test.a", "test.a"], CollectionOrdering.Matching);
    }

    /// <summary>The hook a feature that fills a buffer while RECORDING needs: after every setup,
    /// on the enabled features only, in the order they set up. A game's feature gets it on the
    /// same terms as the shadow pass — which is the whole reason it is on the interface rather
    /// than a call the frame loop makes into the one built-in it happened to know about.</summary>
    [Test]
    public async Task before_submit_reaches_every_enabled_feature_in_order()
    {
        var log = new List<string>();
        var a = new Probe("a") { Log = log };
        var b = new Probe("b") { Log = log };
        var c = new Probe("c") { Log = log };
        using var pipeline = new RenderPipeline(8, 8, new FeatureSwitches()).Add(a).Add(b).Add(c);
        pipeline.Switches.Set(b.Definition.Id, false);
        log.Clear();

        pipeline.Setup(GraphWithTextures());
        pipeline.BeforeSubmit();

        await Assert.That(log)
            .IsEquivalentTo(["off test.b", "test.a", "test.c", "submit test.a", "submit test.c"], CollectionOrdering.Matching);
    }

    /// <summary>A switch changed during a frame applies to the next frame.</summary>
    /// <remarks>Requirements, setup and BeforeSubmit must share one snapshot, or recorded data may
    /// never be uploaded.</remarks>
    [Test]
    public async Task a_switch_flipped_during_a_frame_lands_on_the_next_one()
    {
        var log = new List<string>();
        var b = new Probe("b", FrameRequirements.SceneColorCapture) { Log = log };
        FeatureSwitches? switches = null;
        var a = new Probe("a") { Log = log, DuringSetup = () => switches!.Set(b.Definition.Id, false) };
        switches = new FeatureSwitches();
        using var pipeline = new RenderPipeline(8, 8, switches).Add(a).Add(b);

        pipeline.Setup(GraphWithTextures());
        pipeline.BeforeSubmit();
        var seenByA = a.SeenRequirements;

        var duringTheFrame = new List<string>(log);
        log.Clear();
        pipeline.Setup(GraphWithTextures());
        pipeline.BeforeSubmit();

        // b was switched off midway through the first frame and still finished it, start to end.
        await Assert.That(seenByA).IsEqualTo(FrameRequirements.SceneColorCapture);
        await Assert.That(duringTheFrame)
            .IsEquivalentTo(["test.a", "test.b", "submit test.a", "submit test.b"], CollectionOrdering.Matching);
        // The second frame is the one that adopts it — and the transition is announced there,
        // on the thread that begins the frame, not on the one that flipped the switch.
        await Assert.That(log).IsEquivalentTo(["off test.b", "test.a", "submit test.a"], CollectionOrdering.Matching);
    }

    /// <summary>The renderer decides things before any feature sets up — whether to build the
    /// trace hierarchy, for one — so it can begin the frame itself and get the same answer setup
    /// will use.</summary>
    [Test]
    public async Task beginning_the_frame_early_fixes_the_answer_setup_uses()
    {
        var switches = new FeatureSwitches();
        var a = new Probe("a");
        using var pipeline = new RenderPipeline(8, 8, switches).Add(a);

        pipeline.BeginFrame();
        var beforeFlip = pipeline.IsEnabled(a);
        switches.Set(a.Definition.Id, false);
        var afterFlip = pipeline.IsEnabled(a);
        pipeline.Setup(GraphWithTextures());

        await Assert.That(beforeFlip).IsTrue();
        await Assert.That(afterFlip).IsTrue();          // the frame already began
        await Assert.That(a.Log).IsEquivalentTo(["test.a"], CollectionOrdering.Matching);
        await Assert.That(switches.IsEnabled(a.Definition.Id)).IsFalse(); // the switch did move
    }

    /// <summary>The transition, not the state: a feature that must retract something it left
    /// behind hears about it exactly once, and hears nothing while the switch does not move.</summary>
    [Test]
    public async Task on_enabled_changed_fires_on_the_transition_only()
    {
        var a = new Probe("a");
        using var pipeline = new RenderPipeline(8, 8, new FeatureSwitches()).Add(a);

        pipeline.Setup(GraphWithTextures());
        pipeline.Switches.Set(a.Definition.Id, false);
        pipeline.Switches.Set(a.Definition.Id, false);
        pipeline.Setup(GraphWithTextures());

        await Assert.That(a.EnabledChanges).IsEquivalentTo([false], CollectionOrdering.Matching);
    }

    /// <summary>A config file is read before the renderer is built, so the override lands on a
    /// name nothing has declared yet — and must still be in force when the feature turns up.</summary>
    [Test]
    public async Task an_override_applied_before_the_feature_exists_still_takes_effect()
    {
        var switches = new FeatureSwitches(FeatureOverrides.Parse("-test.a"));
        var a = new Probe("a");
        using var pipeline = new RenderPipeline(8, 8, switches).Add(a);

        pipeline.Setup(GraphWithTextures());

        await Assert.That(pipeline.IsEnabled(a)).IsFalse();
        await Assert.That(a.Log).IsEquivalentTo(["off test.a"], CollectionOrdering.Matching);
        await Assert.That(a.SeenRequirements).IsEqualTo(FrameRequirements.None);
    }

    /// <summary>A feature that ships off is off without anybody configuring anything, and is not
    /// told about a state it was born in.</summary>
    [Test]
    public async Task a_feature_that_ships_disabled_stays_off_and_is_not_notified()
    {
        var a = new Probe("a", enabledByDefault: false);
        using var pipeline = new RenderPipeline(8, 8, new FeatureSwitches()).Add(a);

        pipeline.Setup(GraphWithTextures());

        await Assert.That(pipeline.IsEnabled(a)).IsFalse();
        await Assert.That(a.EnabledChanges).IsEmpty();
    }

    /// <summary>The slot, not the call order: a feature added last can still set up first, which
    /// is what lets a game publish something an engine feature reads.</summary>
    [Test]
    public async Task order_places_a_late_addition_between_two_earlier_ones()
    {
        var log = new List<string>();
        var first = new Probe("first") { Log = log };
        var last = new Probe("last") { Log = log };
        var between = new Probe("between") { Log = log };
        using var pipeline = new RenderPipeline(8, 8, new FeatureSwitches()).Add(first, 100).Add(last, 300).Add(between, 200);

        pipeline.Setup(GraphWithTextures());

        await Assert.That(log).IsEquivalentTo(["test.first", "test.between", "test.last"], CollectionOrdering.Matching);
        await Assert.That(pipeline.Features.Select(f => f.Definition.Name))
            .IsEquivalentTo(["test.first", "test.between", "test.last"], CollectionOrdering.Matching);
    }

    /// <summary>Two features in the same slot keep the order they were added in — the tie-break
    /// a composer relies on when it adds a group of features that belong together.</summary>
    [Test]
    public async Task an_equal_order_keeps_insertion_order()
    {
        var log = new List<string>();
        using var pipeline = new RenderPipeline(8, 8, new FeatureSwitches())
            .Add(new Probe("a") { Log = log }, 100)
            .Add(new Probe("b") { Log = log }, 100)
            .Add(new Probe("c") { Log = log }, 100);

        pipeline.Setup(GraphWithTextures());

        await Assert.That(log).IsEquivalentTo(["test.a", "test.b", "test.c"], CollectionOrdering.Matching);
    }

    /// <summary>The mechanism by which one feature reshapes a pass another owns: the requirement
    /// is visible to every feature, before any of them sets up.</summary>
    [Test]
    public async Task requirements_are_the_union_over_enabled_features_and_every_feature_sees_them()
    {
        var scene = new Probe("scene");
        var capture = new Probe("capture", FrameRequirements.SceneColorCapture);
        using var pipeline = new RenderPipeline(8, 8, new FeatureSwitches()).Add(scene).Add(capture);

        pipeline.Setup(GraphWithTextures());
        var seenBySceneFirst = scene.SeenRequirements;

        pipeline.Switches.Set(capture.Definition.Id, false);
        pipeline.Setup(GraphWithTextures());
        var seenAfterDisable = scene.SeenRequirements;

        await Assert.That(seenBySceneFirst).IsEqualTo(FrameRequirements.SceneColorCapture);
        await Assert.That(seenAfterDisable).IsEqualTo(FrameRequirements.None);
    }

    [Test]
    public async Task a_result_published_earlier_in_the_list_is_visible_later_and_gone_next_frame()
    {
        var producer = new Probe("producer") { Publishes = "result" };
        var consumer = new Probe("consumer") { Consumes = "result" };
        using var pipeline = new RenderPipeline(8, 8, new FeatureSwitches()).Add(producer).Add(consumer);
        var graph = GraphWithTextures();

        pipeline.Setup(graph);
        var seenWhenOn = consumer.SawTexture;

        pipeline.Switches.Set(producer.Definition.Id, false);
        graph.Reset();
        pipeline.Setup(graph);
        var seenWhenOff = consumer.SawTexture;

        await Assert.That(seenWhenOn).IsTrue();
        await Assert.That(seenWhenOff).IsFalse();
    }

    [Test]
    public async Task publishing_a_name_twice_in_one_frame_is_refused()
    {
        var blackboard = new FrameBlackboard();
        blackboard.Publish("hdr", new GraphTexture(1));

        await Assert.That(() => blackboard.Publish("hdr", new GraphTexture(2))).Throws<InvalidOperationException>()
            .WithMessageContaining("hdr");
    }

    [Test]
    public async Task advancing_a_texture_chain_requires_the_current_input_and_a_distinct_valid_output()
    {
        var blackboard = new FrameBlackboard();
        var first = new GraphTexture(1);
        var second = new GraphTexture(2);
        await Assert.That(() => blackboard.Advance("hdr", first, second)).Throws<InvalidOperationException>();
        blackboard.Publish("hdr", first);
        blackboard.Advance("hdr", first, second);
        await Assert.That(blackboard.GetOrDefault("hdr", GraphTexture.Invalid)).IsEqualTo(second);
        await Assert.That(() => blackboard.Advance("hdr", first, new GraphTexture(3))).Throws<InvalidOperationException>();
        await Assert.That(() => blackboard.Advance("hdr", second, second)).Throws<ArgumentException>();
        await Assert.That(() => blackboard.Advance("hdr", second, GraphTexture.Invalid)).Throws<ArgumentException>();
        await Assert.That(() => blackboard.Publish("hdr", first)).Throws<InvalidOperationException>();
        blackboard.Clear();
        await Assert.That(blackboard.TryGet("hdr", out _)).IsFalse();
    }

    /// <summary>Including the features that are off: one switched back on after a resize would
    /// otherwise hand out a target sized for the old frame.</summary>
    [Test]
    public async Task resize_reaches_every_feature_and_dispose_runs_in_reverse()
    {
        var log = new List<string>();
        var a = new Probe("a") { Log = log };
        var b = new Probe("b") { Log = log };
        var pipeline = new RenderPipeline(8, 8, new FeatureSwitches()).Add(a).Add(b);
        pipeline.Switches.Set(b.Definition.Id, false);
        log.Clear();

        pipeline.Resize(16, 16);
        pipeline.Dispose();

        // Once from Add, once from Resize: a feature declares its targets through one call.
        await Assert.That(a.Resized).IsEqualTo(2);
        await Assert.That(b.Resized).IsEqualTo(2);
        await Assert.That(log).IsEquivalentTo(["dispose test.b", "dispose test.a"], CollectionOrdering.Matching);
    }

    /// <summary>Changing shared switches after pipeline disposal does not notify disposed features.</summary>
    [Test]
    public async Task dispose_stops_the_pipeline_listening_to_a_shared_switchboard()
    {
        var switches = new FeatureSwitches();
        var a = new Probe("a");
        var pipeline = new RenderPipeline(8, 8, switches).Add(a);

        pipeline.Dispose();
        switches.Set(a.Definition.Id, false);

        await Assert.That(a.EnabledChanges).IsEmpty();
    }

    /// <summary>One feature failing to dispose does not leak the others: every feature is disposed, and the
    /// failures surface afterwards, together when there are several (#349).</summary>
    [Test]
    public async Task dispose_disposes_every_feature_even_when_some_throw()
    {
        var log = new List<string>();
        var a = new Probe("a") { Log = log };
        var b = new Probe("b") { Log = log, ThrowOnDispose = true };
        var c = new Probe("c") { Log = log };
        var d = new Probe("d") { Log = log, ThrowOnDispose = true };
        var pipeline = new RenderPipeline(8, 8, new FeatureSwitches()).Add(a).Add(b).Add(c).Add(d);

        var error = await Assert.That(pipeline.Dispose).Throws<AggregateException>();

        await Assert.That(new[] { a, b, c, d }.All(probe => probe.Disposed)).IsTrue();
        await Assert.That(log.Where(entry => entry.StartsWith("dispose", StringComparison.Ordinal)))
            .IsEquivalentTo(["dispose test.d", "dispose test.c", "dispose test.b", "dispose test.a"], CollectionOrdering.Matching);
        await Assert.That(error!.InnerExceptions.Count).IsEqualTo(2);
        pipeline.Dispose();
    }

    /// <summary>One feature failing to end the frame does not leave the others holding uncommitted state: every
    /// enabled feature is told, and the failures surface afterwards (#439 review).</summary>
    [Test]
    public async Task end_frame_reaches_every_feature_even_when_some_throw()
    {
        var log = new List<string>();
        var a = new Probe("a") { Log = log, ThrowOnEndFrame = true };
        var b = new Probe("b") { Log = log };
        var c = new Probe("c") { Log = log, ThrowOnEndFrame = true };
        using var pipeline = new RenderPipeline(8, 8, new FeatureSwitches()).Add(a).Add(b).Add(c);
        pipeline.Setup(GraphWithTextures());
        log.Clear();

        var several = await Assert.That(() => pipeline.EndFrame(submitted: true)).Throws<AggregateException>();
        await Assert.That(log).IsEquivalentTo(["commit test.a", "commit test.b", "commit test.c"], CollectionOrdering.Matching);
        await Assert.That(several!.InnerExceptions.Count).IsEqualTo(2);

        var d = new Probe("d") { Log = log, ThrowOnEndFrame = true };
        var e = new Probe("e") { Log = log };
        using var single = new RenderPipeline(8, 8, new FeatureSwitches()).Add(d).Add(e);
        single.Setup(GraphWithTextures());
        log.Clear();

        await Assert.That(() => single.EndFrame(submitted: false)).Throws<InvalidOperationException>()
            .WithMessageContaining("end frame test.d", StringComparison.Ordinal);
        await Assert.That(log).IsEquivalentTo(["discard test.d", "discard test.e"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task a_single_dispose_failure_is_rethrown_as_itself()
    {
        var a = new Probe("a");
        var b = new Probe("b") { ThrowOnDispose = true };
        var pipeline = new RenderPipeline(8, 8, new FeatureSwitches()).Add(a).Add(b);

        await Assert.That(pipeline.Dispose).Throws<InvalidOperationException>().WithMessageContaining("dispose test.b", StringComparison.Ordinal);
        await Assert.That(a.Disposed).IsTrue();
    }

    [Test]
    public async Task find_returns_the_first_feature_of_a_type()
    {
        var a = new Probe("a");
        using var pipeline = new RenderPipeline(8, 8, new FeatureSwitches()).Add(a).Add(new Probe("b"));

        await Assert.That(pipeline.Find<Probe>()).IsSameReferenceAs(a);
    }

    private sealed class TypedFeature
    {
        public int Argument = -1;

        public static void Record(TypedFeature self, ref PassRecording pass, int argument)
        {
            self.Argument = argument;
            pass.Encoder.Draw(new DrawCommand(3, 1, 0, 0));
        }
    }

    /// <summary>The typed recorder arrives as itself, with the argument, and costs no closure.</summary>
    [Test]
    public async Task a_typed_recorder_receives_its_own_feature()
    {
        var graph = new FrameGraph();
        var target = graph.ImportColor(new TextureViewHandle(3, 1));
        var feature = new TypedFeature();
        var writer = new ArrayBufferWriter<RenderCommand>(16);

        graph.AddRasterPass("p", RenderPassEvent.Opaque)
            .Color(0, target, LoadOp.Clear).Record(feature, TypedFeature.Record, 7);
        var commands = graph.Compile(writer).Commands.Length;

        await Assert.That(feature.Argument).IsEqualTo(7);
        await Assert.That(commands).IsEqualTo(3);
    }

    /// <summary>A feature added after construction is told the size it was added at, so it
    /// need not create targets in its constructor to survive frame one.</summary>
    [Test]
    public async Task add_tells_the_feature_the_current_size()
    {
        var a = new Probe("a");
        using var pipeline = new RenderPipeline(320, 200, new FeatureSwitches());

        pipeline.Add(a);

        await Assert.That(a.Resized).IsEqualTo(1);
        await Assert.That(pipeline.Width).IsEqualTo(320u);
        await Assert.That(pipeline.Height).IsEqualTo(200u);
    }
}
