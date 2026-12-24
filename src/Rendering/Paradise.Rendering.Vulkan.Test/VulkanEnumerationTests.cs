using Paradise.Rendering.Vulkan.Internal;
using TUnit.Assertions.Enums;
using Vortice.Vulkan;

namespace Paradise.Rendering.Vulkan.Test;

/// <summary>Two-call enumerations whose calls disagree (#588), on fakes that need no driver.</summary>
public class VulkanEnumerationTests
{
    /// <summary>A fake enumeration of the numbers from 1, with as many entries in each call as <paramref name="counts"/>
    /// says, and as many as in the last afterwards.</summary>
    /// <param name="counts">Entries available in each call.</param>
    /// <param name="reportsIncomplete">Whether a call given too little room says so, as the specification requires, or
    /// returns success with the count it could not write.</param>
    private sealed unsafe class FakeEnumeration(int[] counts, bool reportsIncomplete = true)
    {
        public int Calls { get; private set; }

        public VkResult Enumerate(uint* count, int* items)
        {
            var available = (uint)counts[Math.Min(Calls++, counts.Length - 1)];
            if (items is null)
            {
                *count = available;
                return VkResult.Success;
            }
            var written = Math.Min(*count, available);
            for (var i = 0; i < written; i++) items[i] = i + 1;
            *count = reportsIncomplete ? written : available;
            return reportsIncomplete && written < available ? VkResult.Incomplete : VkResult.Success;
        }

        public int[] Read() => VulkanEnumeration.Read<int>(Enumerate);
    }

    /// <summary>A fake enumeration of the numbers from 1 to 13, one call of which another thread's enumeration spoils as
    /// was seen on the RX 6900 XT: it returns <see cref="VkResult.Incomplete"/>, with a count of 0 where it was asked for
    /// the count, and with the count it was given and no entry written where it was asked for the entries.</summary>
    private sealed unsafe class SpoiledEnumeration(int spoiledCall)
    {
        public const int Available = 13;
        private int _calls;

        public VkResult Enumerate(uint* count, int* items)
        {
            var spoiled = _calls++ == spoiledCall;
            if (items is null)
            {
                *count = spoiled ? 0u : Available;
                return spoiled ? VkResult.Incomplete : VkResult.Success;
            }
            if (spoiled) return VkResult.Incomplete;
            var written = Math.Min(*count, Available);
            for (var i = 0; i < written; i++) items[i] = i + 1;
            *count = written;
            return written < Available ? VkResult.Incomplete : VkResult.Success;
        }

        public int[] Read() => VulkanEnumeration.Read<int>(Enumerate);
    }

    /// <summary>What #588 was. A spoiled count threw: an empty array is pinned as a null pointer, so the second call
    /// counted again, past the array. Spoiled entries were taken as they were, unwritten, without an error.</summary>
    [Test]
    [Arguments(0)]
    [Arguments(1)]
    public async Task a_call_spoiled_by_another_threads_enumeration_is_made_again(int spoiledCall)
    {
        var read = new SpoiledEnumeration(spoiledCall).Read();

        await Assert.That(read).IsEquivalentTo(Enumerable.Range(1, SpoiledEnumeration.Available), CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(0, 3)]
    [Arguments(2, 5)]
    public async Task an_enumeration_that_grows_between_its_calls_returns_every_entry(int counted, int available)
    {
        var read = new FakeEnumeration([counted, available]).Read();

        await Assert.That(read).IsEquivalentTo(Enumerable.Range(1, available), CollectionOrdering.Matching);
    }

    [Test]
    public async Task an_enumeration_that_keeps_growing_is_read_once_it_fits()
    {
        var read = new FakeEnumeration([1, 2, 2, 4, 4]).Read();

        await Assert.That(read).IsEquivalentTo(Enumerable.Range(1, 4), CollectionOrdering.Matching);
    }

    [Test]
    public async Task a_count_past_the_room_given_is_never_read_past_it()
    {
        var read = new FakeEnumeration([2, 5], reportsIncomplete: false).Read();

        await Assert.That(read).IsEquivalentTo(Enumerable.Range(1, 5), CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(5, 2)]
    [Arguments(3, 0)]
    public async Task an_enumeration_that_shrinks_between_its_calls_returns_only_what_was_written(int counted, int available)
    {
        var read = new FakeEnumeration([counted, available]).Read();

        await Assert.That(read).IsEquivalentTo(Enumerable.Range(1, available), CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(0)]
    [Arguments(4)]
    public async Task an_enumeration_that_does_not_change_takes_two_calls(int available)
    {
        var enumeration = new FakeEnumeration([available]);

        await Assert.That(enumeration.Read()).IsEquivalentTo(Enumerable.Range(1, available), CollectionOrdering.Matching);
        await Assert.That(enumeration.Calls).IsEqualTo(2);
    }

    [Test]
    [Arguments(VkResult.Incomplete)]
    [Arguments(VkResult.Success)]
    public async Task an_enumeration_that_never_fits_is_given_up(VkResult whileFilling)
    {
        await Assert.That(() => Overflow(whileFilling)).Throws<InvalidOperationException>();

        static unsafe int[] Overflow(VkResult whileFilling) => VulkanEnumeration.Read<int>((count, items) =>
        {
            *count = items is null ? 1 : *count + 1;
            return items is null ? VkResult.Success : whileFilling;
        });
    }

    /// <summary>A layer that counts fewer entries than it has, every time, is still read whole.</summary>
    [Test]
    public async Task an_enumeration_that_always_undercounts_is_read_whole()
    {
        var counts = Enumerable.Range(0, 32).Select(call => call % 2 == 0 ? 1 : 300).ToArray();
        var read = new FakeEnumeration(counts).Read();

        await Assert.That(read).IsEquivalentTo(Enumerable.Range(1, 300), CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task an_error_from_either_call_is_thrown(bool whileFilling)
    {
        await Assert.That(() => Fail(whileFilling)).Throws<VkException>();

        static unsafe int[] Fail(bool whileFilling) => VulkanEnumeration.Read<int>((count, items) =>
        {
            *count = 1;
            return items is null == whileFilling ? VkResult.Success : VkResult.ErrorOutOfHostMemory;
        });
    }
}
