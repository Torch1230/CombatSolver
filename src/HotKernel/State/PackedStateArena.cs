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
    private readonly List<byte[]> _blocks = [];
    private int _currentBlock;
    private int _tailOffset;
    private int _reservedLength;

    public PackedStateArena(int blockPayloadBytes = HotLimits.ArenaSlabBytes)
    {
        _blockPayloadBytes = blockPayloadBytes;
        _blocks.Add(RentBlock());
    }

    public long TotalCommittedBytes { get; private set; }

    public Span<byte> Reserve(int maxBytes)
    {
        int stride = Align8(maxBytes);
        byte[] block = _blocks[_currentBlock];
        if (_tailOffset + stride > block.Length)
        {
            _currentBlock++;
            if (_currentBlock == _blocks.Count)
                _blocks.Add(RentBlock());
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

    public ReadOnlySpan<byte> GetSpan(HotStateHandle handle)
        => _blocks[handle.BlockIndex].AsSpan(handle.Offset, handle.Length);

    public void Reset() => Reset(retainBlocks: false);

    public void Reset(bool retainBlocks)
    {
        while (!retainBlocks && _blocks.Count > 1)
        {
            byte[] tail = _blocks[^1];
            _blocks.RemoveAt(_blocks.Count - 1);
            ArrayPool<byte>.Shared.Return(tail);
        }
        _currentBlock = 0;
        _tailOffset = 0;
        _reservedLength = 0;
        TotalCommittedBytes = 0;
    }

    public void Dispose()
    {
        for (int i = 0; i < _blocks.Count; i++)
            ArrayPool<byte>.Shared.Return(_blocks[i]);
        _blocks.Clear();
    }

    // Each new slab accepts at least its payload even when the final reservation spills to the next slab.
    public void PrepareAdditionalBytes(long bytes)
    {
        if (bytes <= _blocks[_currentBlock].Length - _tailOffset)
            return;
        long usableTail = Math.Max(0, _blockPayloadBytes - _tailOffset);
        int required = _currentBlock + 1 + (int)((bytes - usableTail + _blockPayloadBytes - 1) / _blockPayloadBytes);
        while (_blocks.Count < required)
            _blocks.Add(RentBlock());
    }

    private byte[] RentBlock() => ArrayPool<byte>.Shared.Rent(_blockPayloadBytes + HotLimits.MaxPackedStateBytes);

    private static int Align8(int value) => (value + 7) & ~7;
}
