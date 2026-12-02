using System;
using System.Collections.Generic;
using Vortice.Vulkan;

namespace Paradise.Rendering.Vulkan.Internal;

/// <summary>Recycles one-time command buffers of a queue family once the timeline passes the submission that used them.</summary>
/// <remarks>Each buffer has a transient pool of its own, so recycling is one pool reset and no buffer is freed or
/// allocated in steady state.</remarks>
internal sealed unsafe class CommandRing : IDisposable
{
    private readonly VkDeviceApi _api;
    private readonly uint _family;
    private readonly Queue<Entry> _inFlight = new();
    private readonly Stack<Entry> _free = new();
    private readonly List<Entry> _recording = [];

    private sealed class Entry
    {
        public VkCommandPool Pool;
        public VkCommandBuffer Buffer;
        public ulong Value;
    }

    public CommandRing(VkDeviceApi api, uint family)
    {
        _api = api;
        _family = family;
    }

    /// <summary>A command buffer in the recording state, retired by the next <see cref="Submitted"/>.</summary>
    public VkCommandBuffer Begin(Timeline timeline)
    {
        while (_inFlight.Count > 0 && timeline.IsComplete(_inFlight.Peek().Value))
        {
            var done = _inFlight.Dequeue();
            _api.vkResetCommandPool(done.Pool, VkCommandPoolResetFlags.None).CheckResult();
            _free.Push(done);
        }

        if (!_free.TryPop(out var entry))
        {
            entry = new Entry();
            var poolInfo = new VkCommandPoolCreateInfo { flags = VkCommandPoolCreateFlags.Transient, queueFamilyIndex = _family };
            VkCommandPool pool;
            _api.vkCreateCommandPool(&poolInfo, &pool).CheckResult();
            entry.Pool = pool;
            _api.vkAllocateCommandBuffer(pool, out entry.Buffer).CheckResult();
        }

        var begin = new VkCommandBufferBeginInfo { flags = VkCommandBufferUsageFlags.OneTimeSubmit };
        _api.vkBeginCommandBuffer(entry.Buffer, &begin).CheckResult();
        _recording.Add(entry);
        return entry.Buffer;
    }

    /// <summary>Drops a buffer whose recording failed; it is never submitted.</summary>
    public void Discard(VkCommandBuffer buffer)
    {
        for (var i = 0; i < _recording.Count; i++)
        {
            if (_recording[i].Buffer.Handle != buffer.Handle) continue;
            var entry = _recording[i];
            _recording.RemoveAt(i);
            _api.vkResetCommandPool(entry.Pool, VkCommandPoolResetFlags.None).CheckResult();
            _free.Push(entry);
            return;
        }
    }

    /// <summary>Records that every buffer begun since the last call retires with <paramref name="value"/>.</summary>
    public void Submitted(ulong value)
    {
        foreach (var entry in _recording)
        {
            entry.Value = value;
            _inFlight.Enqueue(entry);
        }
        _recording.Clear();
    }

    public void Dispose()
    {
        foreach (var entry in _inFlight) _api.vkDestroyCommandPool(entry.Pool);
        foreach (var entry in _free) _api.vkDestroyCommandPool(entry.Pool);
        foreach (var entry in _recording) _api.vkDestroyCommandPool(entry.Pool);
        _inFlight.Clear();
        _free.Clear();
        _recording.Clear();
    }
}
