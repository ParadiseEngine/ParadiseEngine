using System;
using Vortice.Vulkan;

namespace Paradise.Rendering.Vulkan.Internal;

/// <summary>Reads what Vulkan enumerates through a call for the count and a call for the entries.</summary>
internal static unsafe class VulkanEnumeration
{
    /// <summary>An enumeration of the Vulkan API: writes the entries there are to <paramref name="count"/> when
    /// <paramref name="items"/> is null, and otherwise up to <paramref name="count"/> entries and how many it wrote.</summary>
    public delegate VkResult Call<T>(uint* count, T* items) where T : unmanaged;

    // The room at least doubles with each try, so the last one fits 32,768 entries.
    private const int MaxTries = 16;

    /// <summary>Every entry of an enumeration, whose two calls may disagree (#588).</summary>
    /// <remarks>On Windows with an AMD card, a call that overlaps another thread's enumeration sometimes returns
    /// <see cref="VkResult.Incomplete"/> with a count of 0, or with entries it did not write. That is not an error to
    /// <c>CheckResult</c>, so a caller that only checks takes them as they are. The array always has room for an
    /// entry: pinning an empty one gives a null pointer, which asks for the count again. A layer that reports more
    /// than it was given room for is asked again too.</remarks>
    /// <exception cref="InvalidOperationException">The entries never fit the room the enumeration asked for.</exception>
    public static T[] Read<T>(Call<T> enumerate) where T : unmanaged
    {
        var room = 0u;
        for (var attempt = 0; attempt < MaxTries; attempt++)
        {
            var count = 0u;
            enumerate(&count, null).CheckResult();
            room = Math.Max(count, Math.Max(1u, room * 2));
            var items = new T[room];
            count = room;
            VkResult result;
            fixed (T* pointer = items) result = enumerate(&count, pointer);
            result.CheckResult();
            if (result == VkResult.Incomplete || count > room) continue;
            return count == room ? items : items[..(int)count];
        }
        throw new InvalidOperationException($"Vulkan's enumeration of {typeof(T).Name} never fit the room it asked for, in {MaxTries} tries.");
    }
}
