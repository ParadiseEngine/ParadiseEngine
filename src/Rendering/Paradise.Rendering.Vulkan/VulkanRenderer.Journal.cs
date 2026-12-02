using System;
using System.Collections.Generic;
using Paradise.Rendering.Vulkan.Internal;

namespace Paradise.Rendering.Vulkan;

/// <summary>Undoes what a failed recording did to the tracked resource states.</summary>
/// <remarks>Recording a stream advances each resource's <see cref="HazardState"/> as it records the barriers. A recording
/// that throws is discarded, and its barriers never run, so the states it advanced no longer describe the GPU: the
/// next frame's barriers would name the wrong old layouts and miss hazards. The journal keeps each resource's state
/// as it was before the recording first touched it and restores it when the recording is discarded. A segment
/// submitted mid-frame (around an async pass, or joining one) did run, so submitting commits the journal.</remarks>
public sealed partial class VulkanRenderer
{
    private readonly List<(BufferResource Buffer, HazardState State)> _bufferJournal = [];
    private readonly List<(TextureResource Texture, int Offset)> _textureJournal = [];
    // Every journaled texture's states end to end; grown, never shrunk, so steady frames allocate nothing.
    private HazardState[] _journalStates = new HazardState[64];
    private int _journalStateCount;
    private readonly List<(AccelerationStructureResource Structure, HazardState State)> _structureJournal = [];
    private uint _journalStamp;
    private bool _journaling;

    private void BeginJournal()
    {
        CommitJournal();
        _journaling = true;
    }

    /// <summary>Accepts every state recorded so far: its commands were submitted, or the recording completed.</summary>
    private void CommitJournal()
    {
        _bufferJournal.Clear();
        _textureJournal.Clear();
        _structureJournal.Clear();
        _journalStateCount = 0;
        _journalStamp++;
    }

    private void EndJournal()
    {
        CommitJournal();
        _journaling = false;
    }

    /// <summary>Restores the states the discarded recording changed since the last submission.</summary>
    private void RollBackJournal()
    {
        foreach (var (buffer, state) in _bufferJournal) buffer.State = state;
        foreach (var (texture, offset) in _textureJournal) _journalStates.AsSpan(offset, texture.States.Length).CopyTo(texture.States);
        foreach (var (structure, state) in _structureJournal) structure.State = state;
        EndJournal();
    }

    private void Journal(BufferResource buffer)
    {
        if (!_journaling || buffer.JournalStamp == _journalStamp) return;
        buffer.JournalStamp = _journalStamp;
        _bufferJournal.Add((buffer, buffer.State));
    }

    private void Journal(TextureResource texture)
    {
        if (!_journaling || texture.JournalStamp == _journalStamp) return;
        texture.JournalStamp = _journalStamp;
        var count = texture.States.Length;
        if (_journalStateCount + count > _journalStates.Length)
            Array.Resize(ref _journalStates, Math.Max(_journalStates.Length * 2, _journalStateCount + count));
        texture.States.CopyTo(_journalStates, _journalStateCount);
        _textureJournal.Add((texture, _journalStateCount));
        _journalStateCount += count;
    }

    private void Journal(AccelerationStructureResource structure)
    {
        if (!_journaling || structure.JournalStamp == _journalStamp) return;
        structure.JournalStamp = _journalStamp;
        _structureJournal.Add((structure, structure.State));
    }
}
