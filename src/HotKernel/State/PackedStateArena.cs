using System.Buffers;

namespace CombatSolver.HotKernel;

internal readonly record struct HotStateHandle(int BlockIndex, int Offset, int Length);

/// <summary>
/// Slab arena renting 2 MiB byte[] blocks with reserve/commit/discard semantics.
/// Zero managed GC pressure during search.
/// </summary>
internal sealed class PackedStateArena : IDisposable
{
    private readonly int _blockPayloadBytes;
    private byte[][] _blocks = new byte[16][];
    private int _blockCount;
    private int _currentBlock;
    private int _tailOffset;
    private int _reservedLength;

    public PackedStateArena(int blockPayloadBytes = HotLimits.ArenaSlabBytes)
    {
        _blockPayloadBytes = blockPayloadBytes;
        _blocks[0] = RentBlock();
        _blockCount = 1;
    }

    public long TotalCommittedBytes { get; private set; }

    public Span<byte> Reserve(int maxBytes)
    {
        int stride = Align8(maxBytes);
        byte[] block = _blocks[_currentBlock];
        if (_tailOffset + stride > block.Length)
        {
            _currentBlock++;
            if (_currentBlock == _blockCount)
                AppendRentedBlock();
            _tailOffset = 0;
            block = _blocks[_currentBlock];
        }
        _reservedLength = stride;
        return block.AsSpan(_tailOffset, maxBytes);
    }

    public HotStateHandle CommitReserved(int actualBytes)
    {
        int aligned = Align8(actualBytes);
        if (aligned > _reservedLength)
            throw new InvalidOperationException($"Committed {aligned} bytes exceeding reserved {_reservedLength}.");
        HotStateHandle handle = new(_currentBlock, _tailOffset, actualBytes);
        _tailOffset += aligned;
        _reservedLength = 0;
        TotalCommittedBytes += aligned;
        return handle;
    }

    public void DiscardReserved() => _reservedLength = 0;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<byte> GetSpan(HotStateHandle handle)
        => _blocks[handle.BlockIndex].AsSpan(handle.Offset, handle.Length);

    public void Reset() => Reset(retainBlocks: false);

    public void Reset(bool retainBlocks)
    {
        while (!retainBlocks && _blockCount > 1)
        {
            int last = --_blockCount;
            byte[] tail = _blocks[last];
            _blocks[last] = null!;
            ArrayPool<byte>.Shared.Return(tail);
        }
        _currentBlock = 0;
        _tailOffset = 0;
        _reservedLength = 0;
        TotalCommittedBytes = 0;
    }

    public void Dispose()
    {
        for (int i = 0; i < _blockCount; i++)
        {
            ArrayPool<byte>.Shared.Return(_blocks[i]);
            _blocks[i] = null!;
        }
        _blockCount = 0;
    }

    // Each new slab accepts at least its payload even when the final reservation spills to the next slab.
    public void PrepareAdditionalBytes(long bytes)
    {
        if (bytes <= _blocks[_currentBlock].Length - _tailOffset)
            return;
        long usableTail = Math.Max(0, _blockPayloadBytes - _tailOffset);
        int required = _currentBlock + 1 + (int)((bytes - usableTail + _blockPayloadBytes - 1) / _blockPayloadBytes);
        while (_blockCount < required)
            AppendRentedBlock();
    }

    private void AppendRentedBlock()
    {
        byte[][] blocks = _blocks;
        int idx = _blockCount;
        if (idx >= blocks.Length)
        {
            byte[][] grown = new byte[blocks.Length * 2][];
            Array.Copy(blocks, 0, grown, 0, idx);
            grown[idx] = RentBlock();
            _blocks = grown;
        }
        else
        {
            blocks[idx] = RentBlock();
        }
        _blockCount = idx + 1;
    }

    private byte[] RentBlock() => ArrayPool<byte>.Shared.Rent(_blockPayloadBytes + HotLimits.MaxPackedStateBytes);

    private static int Align8(int value) => (value + 7) & ~7;
}
