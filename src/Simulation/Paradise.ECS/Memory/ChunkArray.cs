using System.Numerics;
using System.Runtime.CompilerServices;

namespace Paradise.ECS;

/// <summary>Stores unmanaged elements in lazily allocated native blocks with O(1) indexed access.</summary>
/// <remarks>Blocks avoid large contiguous allocations; callers must allocate a block before reading it.</remarks>
public sealed unsafe class ChunkArray<T> : IDisposable where T : unmanaged
{
    private readonly IAllocator _allocator;
    private readonly nint[] _blocks;
    private readonly int _entriesPerBlock;
    private readonly int _entriesPerBlockShift;
    private readonly int _entriesPerBlockMask;
    private readonly int _blockByteSize;
    private bool _disposed;

    /// <summary>The maximum number of blocks.</summary>
    public int MaxBlocks => _blocks.Length;

    /// <summary>The number of entries per block.</summary>
    public int EntriesPerBlock => _entriesPerBlock;

    /// <summary>The maximum capacity (MaxBlocks * EntriesPerBlock).</summary>
    public int MaxCapacity => _blocks.Length * _entriesPerBlock;

    /// <summary>Creates a new ChunkArray with the specified configuration.</summary>
    /// <param name="allocator">The memory allocator to use.</param>
    /// <param name="blockByteSize">The size of each block in bytes; its quotient by sizeof(T) must be a positive power of two.</param>
    /// <param name="maxBlocks">The maximum number of blocks.</param>
    /// <param name="initialBlocks">The number of blocks to pre-allocate (0 for lazy allocation).</param>
    /// <exception cref="ArgumentOutOfRangeException">The block holds no element, or a number of elements that is
    /// not a power of two, or <paramref name="maxBlocks"/> is negative or too large for an int capacity.</exception>
    public ChunkArray(IAllocator allocator, int blockByteSize, int maxBlocks, int initialBlocks = 0)
    {
        ArgumentNullException.ThrowIfNull(allocator);
        // Indexing shifts and masks by the entries per block, so any other count silently aliases elements.
        int entriesPerBlock = blockByteSize > 0 ? blockByteSize / sizeof(T) : 0;
        if (entriesPerBlock <= 0 || !BitOperations.IsPow2(entriesPerBlock))
            throw new ArgumentOutOfRangeException(nameof(blockByteSize), blockByteSize,
                $"A block must hold a positive power-of-two number of {sizeof(T)}-byte elements.");
        ArgumentOutOfRangeException.ThrowIfNegative(maxBlocks);
        if ((long)maxBlocks * entriesPerBlock > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(maxBlocks), maxBlocks,
                $"{maxBlocks} blocks of {entriesPerBlock} elements exceed an int capacity.");
        _allocator = allocator;
        _blocks = new nint[maxBlocks];
        _blockByteSize = blockByteSize;
        _entriesPerBlock = entriesPerBlock;
        _entriesPerBlockShift = BitOperations.Log2((uint)_entriesPerBlock);
        _entriesPerBlockMask = _entriesPerBlock - 1;

        int blocksToAllocate = Math.Min(initialBlocks, maxBlocks);
        for (int i = 0; i < blocksToAllocate; i++)
        {
            _blocks[i] = (nint)_allocator.AllocateZeroed((nuint)blockByteSize);
        }
    }

    /// <summary>A pointer to the block at the given index, or null if not allocated.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private T* GetBlock(int blockIndex) => (T*)_blocks[blockIndex];

    /// <summary>Checks if the block at the given index is allocated.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsBlockAllocated(int blockIndex) => _blocks[blockIndex] != 0;

    /// <summary>Ensures the block for the given element index is allocated.</summary>
    /// <param name="index">The element index.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void EnsureCapacity(int index)
    {
        int blockIndex = index >> _entriesPerBlockShift;
        EnsureBlockAllocated(blockIndex);
    }

    /// <summary>Ensures the block at the given index is allocated.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void EnsureBlockAllocated(int blockIndex)
    {
        if (_blocks[blockIndex] == 0)
        {
            _blocks[blockIndex] = (nint)_allocator.AllocateZeroed((nuint)_blockByteSize);
        }
    }

    /// <summary>
    /// Gets a reference to the element at the given index.
    /// The block must already be allocated.
    /// </summary>
    /// <param name="index">The element index.</param>
    /// <returns>A reference to the element.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref T GetRef(int index)
    {
        int blockIndex = index >> _entriesPerBlockShift;
        int indexInBlock = index & _entriesPerBlockMask;
        return ref GetBlock(blockIndex)[indexInBlock];
    }

    /// <summary>A reference to the element at the given index, allocating the block if needed.</summary>
    /// <param name="index">The element index.</param>
    /// <returns>A reference to the element.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref T GetOrCreateRef(int index)
    {
        int blockIndex = index >> _entriesPerBlockShift;
        int indexInBlock = index & _entriesPerBlockMask;
        EnsureBlockAllocated(blockIndex);
        return ref GetBlock(blockIndex)[indexInBlock];
    }

    /// <summary>
    /// Tries to get the value at the given index.
    /// Returns default if the block is not allocated.
    /// </summary>
    /// <param name="index">The element index.</param>
    /// <returns>The value, or default if block not allocated.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T GetValueOrDefault(int index)
    {
        int blockIndex = index >> _entriesPerBlockShift;
        int indexInBlock = index & _entriesPerBlockMask;
        var block = GetBlock(blockIndex);
        return block == null ? default : block[indexInBlock];
    }

    /// <summary>Sets the value at the given index, allocating the block if needed.</summary>
    /// <param name="index">The element index.</param>
    /// <param name="value">The value to set.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetValue(int index, T value)
    {
        ref var slot = ref GetOrCreateRef(index);
        slot = value;
    }

    /// <summary>
    /// Clears all allocated blocks by zeroing their memory.
    /// Does not deallocate the blocks.
    /// </summary>
    public void Clear()
    {
        for (int i = 0; i < _blocks.Length; i++)
        {
            if (_blocks[i] != 0)
            {
                _allocator.Clear((void*)_blocks[i], (nuint)_blockByteSize);
            }
        }
    }

    /// <summary>Disposes of all native memory used by this list.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        for (int i = 0; i < _blocks.Length; i++)
        {
            if (_blocks[i] != 0)
            {
                _allocator.Free((void*)_blocks[i]);
                _blocks[i] = 0;
            }
        }
    }
}
