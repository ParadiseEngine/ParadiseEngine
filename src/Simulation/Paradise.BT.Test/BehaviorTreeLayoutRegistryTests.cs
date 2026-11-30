using Paradise.BT.Builder;
using Paradise.BT.Nodes.Builder;

namespace Paradise.BT.Test;

/// <summary>The tuning <see cref="ProfiledRepeatTree"/> is built from.</summary>
public sealed record RepeatProfile(int Times);

/// <summary>A tree built from a <see cref="RepeatProfile"/>, as a weapon or item tree is built from its profile.</summary>
public readonly struct ProfiledRepeatTree : IBehaviorTreeBuilder<RepeatProfile>
{
    public static BTreeNode Build(RepeatProfile args) => new Repeat(args.Times, new Success());
}

public class BehaviorTreeLayoutRegistryTests
{
    [Test]
    public async Task a_tree_type_compiles_once_and_every_request_shares_its_layout()
    {
        using var registry = new BehaviorTreeLayoutRegistry();

        var first = registry.Get<CountTree>();
        var second = registry.Get<CountTree>();

        await Assert.That(second.Untyped).IsSameReferenceAs(first.Untyped);
        await Assert.That(registry.Count).IsEqualTo(1);
    }

    [Test]
    public async Task argument_built_trees_share_a_layout_per_equal_arguments()
    {
        using var registry = new BehaviorTreeLayoutRegistry();

        var three = registry.Get<ProfiledRepeatTree, RepeatProfile>(new RepeatProfile(3));
        var threeAgain = registry.Get<ProfiledRepeatTree, RepeatProfile>(new RepeatProfile(3));
        var five = registry.Get<ProfiledRepeatTree, RepeatProfile>(new RepeatProfile(5));
        registry.Get<CountTree>();

        await Assert.That(threeAgain.Untyped).IsSameReferenceAs(three.Untyped);
        await Assert.That(five.Untyped).IsNotSameReferenceAs(three.Untyped);
        await Assert.That(five.Untyped.Blob.DefaultData.ToArray())
            .IsNotEquivalentTo(three.Untyped.Blob.DefaultData.ToArray());
        await Assert.That(registry.Count).IsEqualTo(3);
    }

    [Test]
    public async Task disposing_the_registry_disposes_every_layout_and_ends_lookups()
    {
        var registry = new BehaviorTreeLayoutRegistry();
        var plain = registry.Get<CountTree>().Untyped;
        var profiled = registry.Get<ProfiledRepeatTree, RepeatProfile>(new RepeatProfile(2)).Untyped;
        var count = plain.Blob.Count;

        registry.Dispose();
        registry.Dispose();

        await Assert.That(count).IsGreaterThan(0);
        await Assert.That(() => plain.Blob.Count).Throws<ObjectDisposedException>();
        await Assert.That(() => profiled.Blob.Count).Throws<ObjectDisposedException>();
        await Assert.That(() => registry.Get<CountTree>()).Throws<ObjectDisposedException>();
        await Assert.That(() => registry.Get<ProfiledRepeatTree, RepeatProfile>(new RepeatProfile(2))).Throws<ObjectDisposedException>();
        await Assert.That(registry.Count).IsEqualTo(0);
    }
}
