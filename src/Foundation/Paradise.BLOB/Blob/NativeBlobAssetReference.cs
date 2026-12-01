using System;
using System.Runtime.InteropServices;

namespace Paradise.BLOB;

/// <summary>Owns blob storage allocated by NativeMemory.AlignedAlloc.</summary>
/// <remarks>Dispose frees the allocation; a finalizer handles abandoned owners without GC-heap pinning.
/// A pointer or <c>ref</c> from this owner stays valid only while it is undisposed and reachable;
/// <see cref="Borrow{T}"/> keeps it so for a scope.</remarks>
public unsafe class NativeBlobAssetReference : IDisposable, IBlobBorrowOwner
{
    private void* _ptr;
    private BorrowCount _borrows;

    public int Length { get; }

    /// <summary>The blob's root, valid only while this owner is undisposed and reachable; read through <see cref="Borrow{T}"/> to keep it so.</summary>
    public ref T GetValue<T>() where T : unmanaged => ref *GetUnsafePtr<T>();

    public T* GetUnsafePtr<T>() where T : unmanaged
    {
        ObjectDisposedException.ThrowIf(_ptr is null, this);
        if (Length < sizeof(T)) throw new ArgumentException("invalid generic parameter");
        return (T*)_ptr;
    }

    /// <summary>Views the blob as <typeparamref name="T"/>, keeping this owner reachable until the view is disposed.</summary>
    public BlobBorrow<T> Borrow<T>() where T : unmanaged
    {
        var ptr = GetUnsafePtr<T>();
        _borrows.Begin();
        return new BlobBorrow<T>(this, ptr);
    }

    void IBlobBorrowOwner.EndBorrow() => _borrows.End();

    public NativeBlobAssetReference(ReadOnlySpan<byte> blob, int alignment = 16)
    {
        if (blob.Length == 0) throw new ArgumentException("BLOB cannot be empty");
        if (alignment <= 0 || (alignment & (alignment - 1)) != 0)
            throw new ArgumentException("alignment must be a positive power of two", nameof(alignment));
        Length = blob.Length;
        _ptr = NativeMemory.AlignedAlloc((nuint)blob.Length, (nuint)alignment);
        blob.CopyTo(new Span<byte>(_ptr, blob.Length));
    }

    /// <summary>Frees the blob.</summary>
    /// <exception cref="InvalidOperationException">Debug builds only: a borrow is still open; the blob is left intact.</exception>
    public void Dispose()
    {
        _borrows.ThrowIfOpen(this);
        Free();
        GC.SuppressFinalize(this);
    }

    ~NativeBlobAssetReference() => Free();

    private void Free()
    {
        if (_ptr is null) return;
        NativeMemory.AlignedFree(_ptr);
        _ptr = null;
    }
}

/// <summary>Typed variant of <see cref="NativeBlobAssetReference"/>.</summary>
public unsafe class NativeBlobAssetReference<T> : IDisposable, IBlobBorrowOwner where T : unmanaged
{
    private void* _ptr;
    private BorrowCount _borrows;

    public int Length { get; }

    /// <summary>The blob's root, valid only while this owner is undisposed and reachable; read through <see cref="Borrow"/> to keep it so.</summary>
    public ref T Value => ref *UnsafePtr;

    /// <summary>The blob's root, valid only while this owner is undisposed and reachable; read through <see cref="Borrow"/> to keep it so.</summary>
    public T* UnsafePtr
    {
        get
        {
            ObjectDisposedException.ThrowIf(_ptr is null, this);
            return (T*)_ptr;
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

    public NativeBlobAssetReference(ReadOnlySpan<byte> blob, int alignment = 16)
    {
        if (blob.Length == 0) throw new ArgumentException("BLOB cannot be empty");
        if (blob.Length < sizeof(T)) throw new ArgumentException($"BLOB smaller than {typeof(T).Name}");
        if (alignment <= 0 || (alignment & (alignment - 1)) != 0)
            throw new ArgumentException("alignment must be a positive power of two", nameof(alignment));
        Length = blob.Length;
        _ptr = NativeMemory.AlignedAlloc((nuint)blob.Length, (nuint)alignment);
        blob.CopyTo(new Span<byte>(_ptr, blob.Length));
    }

    /// <summary>Frees the blob.</summary>
    /// <exception cref="InvalidOperationException">Debug builds only: a borrow is still open; the blob is left intact.</exception>
    public void Dispose()
    {
        _borrows.ThrowIfOpen(this);
        Free();
        GC.SuppressFinalize(this);
    }

    ~NativeBlobAssetReference() => Free();

    private void Free()
    {
        if (_ptr is null) return;
        NativeMemory.AlignedFree(_ptr);
        _ptr = null;
    }
}
