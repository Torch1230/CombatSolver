using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace CombatSolver.HotKernel;

internal readonly record struct HotHash128(ulong Lo, ulong Hi)
{
    public override string ToString() => $"{Hi:X16}{Lo:X16}";
}

internal struct HotHash128Accumulator
{
    private const ulong P1 = 0x9E3779B185EBCA87UL;
    private const ulong P2 = 0xC2B2AE3D27D4EB4FUL;
    private const ulong P3 = 0x165667B19E3779F9UL;
    private const ulong P4 = 0x85EBCA77C2B2AE63UL;
    private const ulong P5 = 0x27D4EB2F165667C5UL;

    private ulong _v0;
    private ulong _v1;
    private ulong _v2;
    private ulong _v3;
    private ulong _len;

    public static HotHash128Accumulator Create(ulong seed = 0) => new()
    {
        _v0 = seed + P1 + P2,
        _v1 = seed + P2,
        _v2 = seed,
        _v3 = seed - P1,
        _len = 0,
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Round(ulong acc, ulong lane)
    {
        acc += lane * P2;
        acc = BitOperations.RotateLeft(acc, 31);
        return acc * P1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Avalanche(ulong x)
    {
        x ^= x >> 33;
        x *= 0xFF51AFD7ED558CCDUL;
        x ^= x >> 33;
        x *= 0xC4CEB9FE1A85EC53UL;
        x ^= x >> 33;
        return x;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void MixUInt64(ulong val)
    {
        _v0 = Round(_v0, val);
        _v1 = Round(_v1, val ^ P3);
        _len += 8;
    }

    public unsafe void MixBytes(ReadOnlySpan<byte> data)
    {
        _len += (ulong)data.Length;
        fixed (byte* pBase = data)
        {
            byte* p = pBase;
            int remaining = data.Length;
            ulong v0 = _v0, v1 = _v1, v2 = _v2, v3 = _v3;

            while (remaining >= 32)
            {
                v0 = Round(v0, Unsafe.ReadUnaligned<ulong>(p));
                v1 = Round(v1, Unsafe.ReadUnaligned<ulong>(p + 8));
                v2 = Round(v2, Unsafe.ReadUnaligned<ulong>(p + 16));
                v3 = Round(v3, Unsafe.ReadUnaligned<ulong>(p + 24));
                p += 32;
                remaining -= 32;
            }

            if (remaining >= 8)
            {
                v0 = Round(v0, Unsafe.ReadUnaligned<ulong>(p));
                p += 8;
                remaining -= 8;
            }
            if (remaining >= 8)
            {
                v1 = Round(v1, Unsafe.ReadUnaligned<ulong>(p));
                p += 8;
                remaining -= 8;
            }
            if (remaining >= 8)
            {
                v2 = Round(v2, Unsafe.ReadUnaligned<ulong>(p));
                p += 8;
                remaining -= 8;
            }
            if (remaining > 0)
            {
                ulong tail = 0;
                for (int i = 0; i < remaining; i++)
                    tail |= (ulong)p[i] << (i * 8);
                v3 = Round(v3, tail ^ ((ulong)remaining << 56));
            }

            _v0 = v0;
            _v1 = v1;
            _v2 = v2;
            _v3 = v3;
        }
    }

    public readonly HotHash128 Finish()
    {
        ulong lo = BitOperations.RotateLeft(_v0, 1)
            + BitOperations.RotateLeft(_v1, 7)
            + BitOperations.RotateLeft(_v2, 12)
            + BitOperations.RotateLeft(_v3, 18)
            + _len * P5;
        ulong hi = BitOperations.RotateLeft(_v0 ^ P3, 13)
            + BitOperations.RotateLeft(_v1 ^ P4, 29)
            + BitOperations.RotateLeft(_v2 + P1, 37)
            + BitOperations.RotateLeft(_v3 + P2, 47)
            + (_len ^ P4);
        lo = Avalanche(lo ^ hi);
        hi = Avalanche(hi ^ BitOperations.RotateLeft(lo, 23));
        return new HotHash128(lo, hi);
    }
}

internal static class HotHash
{
    public static HotHash128 ComputeHash(ReadOnlySpan<byte> packed, HotColdSidecar? cold)
    {
        HotHash128Accumulator acc = HotHash128Accumulator.Create();
        acc.MixBytes(packed);
        if (cold != null && !cold.IsEmpty)
        {
            acc.MixUInt64(0x5349444543415231UL);
            cold.MixInto(ref acc);
        }
        return acc.Finish();
    }

    public static bool PackedEquals(
        ReadOnlySpan<byte> left,
        HotColdSidecar? leftCold,
        ReadOnlySpan<byte> right,
        HotColdSidecar? rightCold)
        => left.SequenceEqual(right) && HotColdSidecar.StructuralEquals(leftCold, rightCold);

    /// <summary>
    /// Computes a deterministic, zero-RNG, order-invariant structural hash directly from a canonicalized
    /// packed state buffer + optional cold sidecar without unpacking <see cref="CombatHotState"/>.
    /// Skips RNG streams (<c>480..880</c>) and internal ID counters (<c>NextCreatureId</c>, <c>NextCardUid</c>);
    /// hashes <c>Powers</c>, <c>Hand</c>, <c>DiscardPile</c>, and <c>ExhaustPile</c> as commutative multisets
    /// (collapsing k! play-order permutation clones) while keeping <c>Enemies</c>, <c>Orbs</c>, <c>Fool</c>,
    /// <c>RelicStates</c>, <c>DrawPile</c>, <c>PlayPile</c>, and <c>Cold</c> exact and order-sensitive.
    /// Guaranteed non-zero (<c>0UL</c> is reserved as the lazy-cache unset sentinel).
    /// </summary>
    public static unsafe ulong ComputeStructuralHash(ReadOnlySpan<byte> packed, HotColdSidecar? cold)
    {
        if (packed.Length < CombatHotState.FixedCoreSize)
            return 0UL;

        const int OffsetNextCreatureId = 8;
        const int OffsetRoundNumber = 12;
        const int OffsetHandCount = 168;
        const int OffsetNextCardUid = 178;
        const int OffsetHistoryCourseUid = 180;
        const int OffsetEnemyCount = 213;
        const int OffsetPowerCount = 215;
        const int OffsetRelicStateCount = 216;
        const int OffsetRng = 480;
        const int OffsetPotions = 880;

        HotHash128Accumulator acc = HotHash128Accumulator.Create(0x517CC1B727220A95UL);

        // 1. FixedCore excluding NextCreatureId (8..12), NextCardUid (178..180), and Rng (480..880).
        acc.MixBytes(packed.Slice(0, OffsetNextCreatureId));
        acc.MixBytes(packed.Slice(OffsetRoundNumber, OffsetNextCardUid - OffsetRoundNumber));
        acc.MixBytes(packed.Slice(OffsetHistoryCourseUid, OffsetRng - OffsetHistoryCourseUid));
        acc.MixBytes(packed.Slice(OffsetPotions, CombatHotState.FixedCoreSize - OffsetPotions));

        ref byte baseRef = ref MemoryMarshal.GetReference(packed);
        int handCount = Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref baseRef, OffsetHandCount));
        int drawCount = Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref baseRef, OffsetHandCount + 2));
        int discardCount = Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref baseRef, OffsetHandCount + 4));
        int exhaustCount = Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref baseRef, OffsetHandCount + 6));
        int playCount = Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref baseRef, OffsetHandCount + 8));

        int enemyCount = Unsafe.Add(ref baseRef, OffsetEnemyCount);
        int powerCount = Unsafe.Add(ref baseRef, OffsetPowerCount);
        int relicStateCount = Unsafe.Add(ref baseRef, OffsetRelicStateCount);

        int offset = CombatHotState.FixedCoreSize;

        // 2. Active Enemies (order-sensitive per slot: HP, Block, Intent, SteamPhase, AiRegs, etc.)
        int enemyBytes = enemyCount * sizeof(HotEnemy);
        if (enemyBytes > 0)
        {
            if (offset + enemyBytes > packed.Length)
                return 0UL;
            acc.MixBytes(packed.Slice(offset, enemyBytes));
            offset += enemyBytes;
        }

        // 3. Active Powers (commutative multiset so equivalent buffs/debuffs applied in different orders merge,
        //    while preserving exact OwnerSlot, PowerDefId, Amount, AuxCardUid, Aux0/1).
        int powerBytes = powerCount * sizeof(HotPower);
        if (powerBytes > 0)
        {
            if (offset + powerBytes > packed.Length)
                return 0UL;
            ulong pSum = 0, pXor = 0;
            for (int i = 0; i < powerCount; i++)
            {
                ref byte pr = ref Unsafe.Add(ref baseRef, offset + i * sizeof(HotPower));
                ulong u0 = Unsafe.ReadUnaligned<ulong>(ref pr);
                ulong u1 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref pr, 8));
                ulong u2 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref pr, 16));
                ulong pk = SplitMix64(u0 ^ SplitMix64(u1 ^ SplitMix64(u2)));
                pSum += pk;
                pXor ^= BitOperations.RotateLeft(pk, 13);
            }
            acc.MixUInt64(pSum);
            acc.MixUInt64(pXor);
            offset += powerBytes;
        }

        // 4. Active RelicStates (order-sensitive per relic index)
        int relicBytes = relicStateCount * sizeof(HotRelicState);
        if (relicBytes > 0)
        {
            if (offset + relicBytes > packed.Length)
                return 0UL;
            acc.MixBytes(packed.Slice(offset, relicBytes));
            offset += relicBytes;
        }

        // 5. Cards: Hand / Discard / Exhaust as commutative multisets; DrawPile / PlayPile order-sensitive.
        int totalCardBytes = (handCount + drawCount + discardCount + exhaustCount + playCount) * sizeof(HotCard);
        if (offset + totalCardBytes > packed.Length)
            return 0UL;

        if (handCount > 0)
        {
            MixCardMultiset(ref acc, ref baseRef, offset, handCount, rot: 17);
            offset += handCount * sizeof(HotCard);
        }

        int drawBytes = drawCount * sizeof(HotCard);
        if (drawBytes > 0)
        {
            acc.MixBytes(packed.Slice(offset, drawBytes));
            offset += drawBytes;
        }

        if (discardCount > 0)
        {
            MixCardMultiset(ref acc, ref baseRef, offset, discardCount, rot: 23);
            offset += discardCount * sizeof(HotCard);
        }

        if (exhaustCount > 0)
        {
            MixCardMultiset(ref acc, ref baseRef, offset, exhaustCount, rot: 29);
            offset += exhaustCount * sizeof(HotCard);
        }

        int playBytes = playCount * sizeof(HotCard);
        if (playBytes > 0)
            acc.MixBytes(packed.Slice(offset, playBytes));

        // 6. Cold sidecar (DetachedCards e.g. Nightmare/Stasis, DecimalVars, CostOverflow, etc.)
        if (cold != null && !cold.IsEmpty)
        {
            acc.MixUInt64(0x5349444543415231UL);
            cold.MixInto(ref acc);
        }

        ulong h = acc.Finish().Lo;
        return h == 0UL ? 1UL : h;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void MixCardMultiset(
        ref HotHash128Accumulator acc,
        ref byte baseRef,
        int startOffset,
        int count,
        int rot)
    {
        unchecked
        {
            ulong sum = 0, xor = 0;
            for (int i = 0; i < count; i++)
            {
                ref byte cr = ref Unsafe.Add(ref baseRef, startOffset + i * sizeof(HotCard));
                ulong c0 = Unsafe.ReadUnaligned<ulong>(ref cr);
                ulong c1 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref cr, 8));
                ulong c2 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref cr, 16));
                ulong c3 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref cr, 24));
                ulong c4 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref cr, 32));
                ulong c5 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref cr, 40));
                ulong ck = SplitMix64(c0 ^ 0x9E3779B97F4A7C15UL);
                ck = SplitMix64(ck ^ c1);
                ck = SplitMix64(ck ^ c2);
                ck = SplitMix64(ck ^ c3);
                ck = SplitMix64(ck ^ c4);
                ck = SplitMix64(ck ^ c5);
                sum += ck;
                xor ^= BitOperations.RotateLeft(ck, rot);
            }
            acc.MixUInt64(sum);
            acc.MixUInt64(xor);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong SplitMix64(ulong x)
    {
        unchecked
        {
            x += 0x9E3779B97F4A7C15UL;
            x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
            x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
            return x ^ (x >> 31);
        }
    }
}
