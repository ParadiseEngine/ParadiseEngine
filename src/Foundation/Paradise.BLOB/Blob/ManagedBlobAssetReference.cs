using System;
using System.Runtime.InteropServices;

namespace Paradise.BLOB;

/// <summary>Owns a pinned managed blob.</summary>
/// <remarks>A pointer or <c>ref</c> from this owner stays valid only while it is undisposed and reachable;
/// <see cref="Borrow{T}"/> keeps it so for a scope.</remarks>
public unsafe class ManagedBlobAssetReference : IDisposable, IBlobBorrowOwner
{
    private readonly byte[] _blob;
    private GCHandle _handle;
    private bool _disposed;
    private BorrowCount _borrows;

    /// <summary>The blob's root, valid only while this owner is undisposed and reachable; read through <see cref="Borrow{T}"/> to keep it so.</summary>
    public ref T GetValue<T>() where T : unmanaged => ref *GetUnsafePtr<T>();
    public T* GetUnsafePtr<T>() where T : unmanaged
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_blob.Length < sizeof(T)) throw new ArgumentException("invalid generic parameter");
        return (T*)_handle.AddrOfPinnedObject().ToPointer();
    }

    /// <summary>Views the blob as <typeparamref name="T"/>, keeping this owner reachable until the view is disposed.</summary>
    public BlobBorrow<T> Borrow<T>() where T : unmanaged
    {
        var ptr = GetUnsafePtr<T>();
        _borrows.Begin();
        return new BlobBorrow<T>(this, ptr);
    }

    void IBlobBorrowOwner.EndBorrow() => _borrows.End();

    public int Length => _blob.Length;
    public byte[] Blob => _blob;

    public ManagedBlobAssetReference(byte[] blob)
    {
        ArgumentNullException.ThrowIfNull(blob);
        if (blob.Length == 0) throw new ArgumentException("BLOB cannot be empty");
        _blob = blob;
        _handle = GCHandle.Alloc(_blob, GCHandleType.Pinned);
    }

    /// <summary>Unpins the blob.</summary>
    /// <exception cref="InvalidOperationException">Debug builds only: a borrow is still open; the blob stays pinned.</exception>
    public void Dispose()
    {
        if (_disposed) return;
        _borrows.ThrowIfOpen(this);
        _disposed = true;
        _handle.Free();
        GC.SuppressFinalize(this);
    }

    ~ManagedBlobAssetReference()
    {
        if (_disposed || !_handle.IsAllocated) return;
        _disposed = true;
        _handle.Free();
    }
}

/// <summary>Typed variant of <see cref="ManagedBlobAssetReference"/>.</summary>
public unsafe class ManagedBlobAssetReference<T> : IDisposable, IBlobBorrowOwner where T : unmanaged
{
    private readonly byte[] _blob;
    private GCHandle _handle;
    private bool _disposed;
    private BorrowCount _borrows;

    /// <summary>The blob's root, valid only while this owner is undisposed and reachable; read through <see cref="Borrow"/> to keep it so.</summary>
    public ref T Value => ref *UnsafePtr;
    /// <summary>The blob's root, valid only while this owner is undisposed and reachable; read through <see cref="Borrow"/> to keep it so.</summary>
    public T* UnsafePtr
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return (T*)_handle.AddrOfPinnedObject().ToPointer();
        }
    }

    /// <summary>Views the blob, keeping this owner reachable until the view is disposed.</summary>
    public BlobBorrow<T> Borrow()
    {
        var ptr = UnsafePtr;
        _borrows.Begin();
        return new BlobBorrow<T>(this, ptr);
    }

    void IBlobBorrowOwner.EndBorrow() => _borrows.End();

    public int Length => _blob.Length;
    public byte[] Blob => _blob;

    public ManagedBlobAssetReference(byte[] blob)
    {
        ArgumentNullException.ThrowIfNull(blob);
        if (blob.Length == 0) throw new ArgumentException("BLOB cannot be empty");
        if (blob.Length < sizeof(T)) throw new ArgumentException($"BLOB smaller than {typeof(T).Name}", nameof(blob));
        _blob = blob;
        _handle = GCHandle.Alloc(_blob, GCHandleType.Pinned);
    }

    // The finalizer must not run Dispose's open-borrow check: a finalizer that throws ends the process.
    ~ManagedBlobAssetReference() => Unpin();

    /// <summary>Unpins the blob.</summary>
    /// <exception cref="InvalidOperationException">Debug builds only: a borrow is still open; the blob stays pinned.</exception>
    public void Dispose()
    {
        if (_disposed) return;
        _borrows.ThrowIfOpen(this);
        Unpin();
        GC.SuppressFinalize(this);
    }

    private void Unpin()
    {
        if (_disposed) return;
        _disposed = true;
        if (_handle.IsAllocated) _handle.Free();
    }
}
