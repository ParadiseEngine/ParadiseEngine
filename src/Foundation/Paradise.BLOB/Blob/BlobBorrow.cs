using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Paradise.BLOB;

/// <summary>A scoped view of a blob that keeps its owner reachable until the view is disposed.</summary>
/// <remarks>
/// Take one with <c>owner.Borrow()</c> in a <c>using</c> declaration and read through it, not through
/// a pointer kept after the owner's last use: that owner's finalizer could free the memory under you.
/// It is a <c>ref struct</c>, so it cannot reach the heap or cross an <c>await</c>. Dispose it once.
/// Debug builds count open borrows and refuse to dispose a borrowed owner; Release builds only keep
/// the owner alive. See <c>docs/development/ownership.md</c>.
/// </remarks>
public readonly unsafe ref struct BlobBorrow<T> where T : unmanaged
{
    private readonly IBlobBorrowOwner? _owner;
    private readonly T* _ptr;

    internal BlobBorrow(IBlobBorrowOwner owner, T* ptr)
    {
        _owner = owner;
        _ptr = ptr;
    }

    /// <summary>The blob's root value.</summary>
    public ref T Value => ref *_ptr;

    /// <summary>The blob's root address, valid until this borrow is disposed.</summary>
    public T* UnsafePtr => _ptr;

    /// <summary>Ends the borrow, keeping the owner reachable until this call.</summary>
    /// <exception cref="InvalidOperationException">Debug builds only: the owner has no borrow left to end, as when a
    /// copy of this borrow was disposed as well.</exception>
    public void Dispose()
    {
        if (_owner is null) return;
        _owner.EndBorrow();
        GC.KeepAlive(_owner);
    }
}

/// <summary>An owner that hands out <see cref="BlobBorrow{T}"/> views.</summary>
internal interface IBlobBorrowOwner
{
    void EndBorrow();
}

/// <summary>Counts an owner's open borrows in Debug builds.</summary>
internal struct BorrowCount
{
    private int _open;

    [Conditional("DEBUG")]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Begin() => Interlocked.Increment(ref _open);

    /// <summary>Ends one borrow; ending more than were begun throws and leaves the count at zero.</summary>
    /// <remarks>A copy of a borrow disposed as well as the original would otherwise drive the count below
    /// zero, where a later open borrow would read as none and the owner could be disposed under it.</remarks>
    [Conditional("DEBUG")]
    public void End()
    {
        int open = Volatile.Read(ref _open);
        while (true)
        {
            if (open == 0) ThrowOverEnded();
            int seen = Interlocked.CompareExchange(ref _open, open - 1, open);
            if (seen == open) return;
            open = seen;
        }
    }

    /// <summary>Throws, before anything is released, if the owner still has open borrows.</summary>
    [Conditional("DEBUG")]
    public readonly void ThrowIfOpen(object owner)
    {
        int open = Volatile.Read(in _open);
        if (open > 0) Throw(owner, open);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowOverEnded() =>
        throw new InvalidOperationException(
            "A blob borrow was disposed more often than it was taken; dispose each Borrow() once, not its copies.");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Throw(object owner, int open) =>
        throw new InvalidOperationException(
            $"{owner.GetType().Name} was disposed while {open} borrow(s) of it were open; " +
            "dispose every Borrow() before disposing its owner.");
}
