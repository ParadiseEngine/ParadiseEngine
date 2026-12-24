using System;
using Vortice.Vulkan;

namespace Paradise.Rendering.Vulkan.Internal;

/// <summary>Reads what Vulkan enumerates through a call for the count and a call for the entries.</summary>
internal static unsafe class VulkanEnumeration
{
    /// <summary>An enumeration of the Vulkan API: writes the entries there are to <paramref name="count"/> when
    /// <paramref name="items"/> is null, and otherwise up to <paramref name="count"/> entries and how many it wrote.</summary>
    public delegate VkResult Call<T>(uint* count, T* items) where T : unmanaged;

    /// <summary>Every entry of an enumeration, whose count may change between its two calls (#588).</summary>
    /// <remarks><see cref="VkResult.Incomplete"/> is not an error to <c>CheckResult</c>, so a caller that only checks
    /// loses the entries that did not fit. The array always has room for an entry: pinning an empty one gives a null
    /// pointer, which asks for the count again. A layer that reports more than it was given room for is asked again
    /// too, and the room grows with each try, so one that never agrees with its own count cannot hang this.</remarks>
    public static T[] Read<T>(Call<T> enumerate) where T : unmanaged
    {
        var room = 0u;
        while (true)
        {
            var count = 0u;
            enumerate(&count, null).CheckResult();
            room = Math.Max(count, room + 1);
            var items = new T[room];
            count = room;
            VkResult result;
            fixed (T* pointer = items) result = enumerate(&count, pointer);
            result.CheckResult();
            if (result == VkResult.Incomplete || count > room) continue;
            return count == room ? items : items[..(int)count];
        }
    }
}
