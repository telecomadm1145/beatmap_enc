using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace BeatmapEnc.Replay;

/// <summary>
/// Folded-key delta-table adaptive PAQ-v3 clock coder (0 B neural weights)
/// with automatic fallback to classic RPF6 events range coder.
/// </summary>
internal static class Rpf9ClockCoder
{
    private const int TabSize = 1 << 16;
    private const int TabMask = TabSize - 1;
    private const int NumCtx = 6;

    private static readonly int[] Squash = BuildSquash();
    private static readonly int[] Stretch = BuildStretch(Squash);
    private static readonly int[] Rates = BuildRates();

    private static int[] BuildSquash()
    {
        ReadOnlySpan<int> anchor =
        [
            1, 2, 3, 6, 10, 16, 27, 45, 73, 120, 194, 310, 488, 747, 1101, 1546, 2047,
            2549, 2994, 3348, 3607, 3785, 3901, 3975, 4022, 4050, 4068, 4079, 4085, 4089, 4092, 4093, 4094,
        ];
        int[] sq = new int[4095];
        for (int idx = 0; idx < 4095; idx++)
        {
            int d = idx - 2047;
            int i = (d >> 7) + 16;
            int r = d - ((d >> 7) << 7);
            sq[idx] = i >= 32
                ? anchor[32]
                : (i < 0 ? anchor[0] : (anchor[i] * (128 - r) + anchor[i + 1] * r + 64) >> 7);
        }
        return sq;
    }

    private static int[] BuildStretch(int[] sq)
    {
        int[] st = new int[4096];
        int p = 0;
        for (int d = 0; d < 4095; d++)
        {
            while (p < 4096 && p <= sq[d])
                st[p++] = d - 2047;
        }
        while (p < 4096)
            st[p++] = 2047;
        return st;
    }

    private static int[] BuildRates()
    {
        int[] r = new int[32];
        for (int n = 0; n < 32; n++)
            r[n] = Math.Min(32768, 196608 / (2 * n + 3));
        return r;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int HashMix(long a, long b)
    {
        unchecked
        {
            ulong x = (ulong)a * 0x9E3779B97F4A7C15UL ^ (ulong)b * 0xD6E8FEB86659FD93UL;
            x ^= x >> 29;
            x *= 0xBF58476D1CE4E5B9UL;
            x ^= x >> 32;
            return (int)(x & TabMask);
        }
    }

    public static (uint[] Table, byte[] Km, uint[] RareRes, bool HasRare) BuildFoldedKeyMap(ReadOnlySpan<ReplayFrame> frames)
    {
        int n = frames.Length;
        uint[] kf = ArrayPool<uint>.Shared.Rent(n);
        try
        {
            var counts = new Dictionary<uint, int>(8);
            for (int i = 0; i < n; i++)
            {
                uint k = frames[i].Keys;
                uint f = k ^ ((k >> 2) & 3u);
                kf[i] = f;
                counts.TryGetValue(f, out int c);
                counts[f] = c + 1;
            }

            var topList = new List<KeyValuePair<uint, int>>(counts);
            topList.Sort(static (a, b) =>
            {
                int cmp = b.Value.CompareTo(a.Value);
                return cmp != 0 ? cmp : a.Key.CompareTo(b.Key);
            });
            int m = Math.Min(4, topList.Count);
            uint[] table = new uint[m];
            for (int i = 0; i < m; i++)
                table[i] = topList[i].Key;
            Array.Sort(table);

            var stateToId = new Dictionary<uint, byte>(m);
            for (int i = 0; i < m; i++)
                stateToId[table[i]] = (byte)i;

            byte[] km = new byte[n];
            uint[] rareRes = new uint[n];
            bool hasRare = false;
            for (int i = 0; i < n; i++)
            {
                uint f = kf[i];
                if (stateToId.TryGetValue(f, out byte id))
                {
                    km[i] = id;
                }
                else
                {
                    km[i] = 0;
                    uint r = f ^ table[0];
                    rareRes[i] = r;
                    hasRare = true;
                }
            }
            return (table, km, hasRare ? rareRes : [], hasRare);
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(kf);
        }
    }

    public static byte[] EncodeClock(
        ReadOnlySpan<int> times,
        ReadOnlySpan<byte> km,
        int period,
        bool tryRpf6Fallback,
        out bool usedRpf6)
    {
        int n = times.Length;
        byte[] paqBlob = EncodePaqV3(times, km, period);
        if (!tryRpf6Fallback)
        {
            usedRpf6 = false;
            return paqBlob;
        }
        byte[] r6Blob = EncodeRpf6Events(times, km, period);
        if (r6Blob.Length < paqBlob.Length)
        {
            usedRpf6 = true;
            return r6Blob;
        }
        usedRpf6 = false;
        return paqBlob;
    }

    public static void DecodeClock(
        ReadOnlySpan<byte> blob,
        bool usedRpf6,
        int period,
        int keyTableLen,
        Span<int> outTimes,
        Span<byte> outKm)
    {
        if (usedRpf6)
            DecodeRpf6Events(blob, period, keyTableLen, outTimes, outKm);
        else
            DecodePaqV3(blob, period, keyTableLen, outTimes, outKm);
    }

    private static byte[] EncodePaqV3(ReadOnlySpan<int> times, ReadOnlySpan<byte> km, int period)
    {
        int n = times.Length;
        long[] dtAll = ArrayPool<long>.Shared.Rent(n);
        int[] symIdx = ArrayPool<int>.Shared.Rent(n);
        int[] kc = ArrayPool<int>.Shared.Rent(n);
        byte[] outBuf = ArrayPool<byte>.Shared.Rent(Math.Max(256, n * 12 + 64));
        try
        {
            var freq = new Dictionary<long, int>(Math.Min(n, 256));
            long prevT = 0;
            for (int i = 0; i < n; i++)
            {
                long d = times[i] - prevT;
                prevT = times[i];
                dtAll[i] = d;
                freq.TryGetValue(d, out int c);
                freq[d] = c + 1;
            }

            var ordered = new List<KeyValuePair<long, int>>(freq);
            ordered.Sort(static (a, b) =>
            {
                int cmp = b.Value.CompareTo(a.Value);
                return cmp != 0 ? cmp : a.Key.CompareTo(b.Key);
            });

            int nSyms = ordered.Count;
            long[] dtVals = new long[nSyms];
            var rankMap = new Dictionary<long, int>(nSyms);
            for (int i = 0; i < nSyms; i++)
            {
                dtVals[i] = ordered[i].Key;
                rankMap[dtVals[i]] = i;
            }

            for (int i = 0; i < n; i++)
                symIdx[i] = rankMap[dtAll[i]];

            int prevK = 0;
            for (int i = 0; i < n; i++)
            {
                int k = km[i];
                kc[i] = k ^ prevK;
                prevK = k;
            }

            var hdr = new List<byte>(4 + nSyms * 2);
            BitPrimitives.WriteUvar(hdr, (uint)nSyms);
            for (int i = 0; i < nSyms; i++)
                BitPrimitives.WriteSvar(hdr, dtVals[i]);

            int sz = PaqCodeV3(symIdx.AsSpan(0, n), kc.AsSpan(0, n), dtVals, period, outBuf, decode: false);
            byte[] res = new byte[hdr.Count + sz];
            hdr.CopyTo(res, 0);
            outBuf.AsSpan(0, sz).CopyTo(res.AsSpan(hdr.Count));
            return res;
        }
        finally
        {
            ArrayPool<long>.Shared.Return(dtAll);
            ArrayPool<int>.Shared.Return(symIdx);
            ArrayPool<int>.Shared.Return(kc);
            ArrayPool<byte>.Shared.Return(outBuf);
        }
    }

    private static void DecodePaqV3(ReadOnlySpan<byte> blob, int period, int keyTableLen, Span<int> outTimes, Span<byte> outKm)
    {
        int n = outTimes.Length;
        int p = 0;
        uint nSymsU = BitPrimitives.ReadUvar(blob, ref p);
        if (nSymsU == 0 || nSymsU > (uint)Math.Max(1, n))
            throw new InvalidDataException($"Invalid PAQ-v3 symbol table size: {nSymsU}.");
        int nSyms = (int)nSymsU;
        long[] dtVals = new long[nSyms];
        for (int i = 0; i < nSyms; i++)
            dtVals[i] = BitPrimitives.ReadSvar(blob, ref p);

        ReadOnlySpan<byte> payload = blob.Slice(p);
        if (payload.Length < 4)
            throw new InvalidDataException("Truncated PAQ-v3 payload.");

        int[] symIdx = ArrayPool<int>.Shared.Rent(n);
        int[] kc = ArrayPool<int>.Shared.Rent(n);
        byte[] payBuf = ArrayPool<byte>.Shared.Rent(payload.Length);
        try
        {
            payload.CopyTo(payBuf);
            int used = PaqCodeV3(symIdx.AsSpan(0, n), kc.AsSpan(0, n), dtVals, period, payBuf.AsSpan(0, payload.Length), decode: true);
            if (used != payload.Length)
                throw new InvalidDataException($"PAQ-v3 consumed {used} bytes, expected {payload.Length}.");

            long curT = 0;
            int state = 0;
            for (int i = 0; i < n; i++)
            {
                int si = symIdx[i];
                if ((uint)si >= (uint)nSyms)
                    throw new InvalidDataException("PAQ-v3 symbol index out of range.");
                curT += dtVals[si];
                if (curT < int.MinValue || curT > int.MaxValue)
                    throw new InvalidDataException("Decoded timestamp out of int32 range.");
                outTimes[i] = (int)curT;
                state ^= kc[i];
                if ((uint)state >= (uint)keyTableLen)
                    throw new InvalidDataException("Decoded key index out of range.");
                outKm[i] = (byte)state;
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(symIdx);
            ArrayPool<int>.Shared.Return(kc);
            ArrayPool<byte>.Shared.Return(payBuf);
        }
    }

    private static int PaqCodeV3(
        Span<int> symIdx,
        Span<int> kcArr,
        ReadOnlySpan<long> dtVals,
        int period,
        Span<byte> buf,
        bool decode)
    {
        ushort[] cqArr = ArrayPool<ushort>.Shared.Rent(NumCtx * TabSize);
        byte[] cnArr = ArrayPool<byte>.Shared.Rent(NumCtx * TabSize);
        long[] wArr = ArrayPool<long>.Shared.Rent(256 * NumCtx);
        try
        {
            cqArr.AsSpan(0, NumCtx * TabSize).Fill((ushort)1024);
            cnArr.AsSpan(0, NumCtx * TabSize).Clear();
            wArr.AsSpan(0, 256 * NumCtx).Fill(13107L);

            ref ushort cqRef = ref MemoryMarshal.GetArrayDataReference(cqArr);
            ref byte cnRef = ref MemoryMarshal.GetArrayDataReference(cnArr);
            ref long wRef = ref MemoryMarshal.GetArrayDataReference(wArr);
            ref int sqRef = ref MemoryMarshal.GetArrayDataReference(Squash);
            ref int stRef = ref MemoryMarshal.GetArrayDataReference(Stretch);
            ref int ratesRef = ref MemoryMarshal.GetArrayDataReference(Rates);
            ref byte bufRef = ref MemoryMarshal.GetReference(buf);
            int bufLen = buf.Length;

            ulong low = 0UL;
            ulong high = 0xFFFFFFFFUL;
            ulong code = 0UL;
            int pos = 0;
            if (decode)
            {
                for (int k = 0; k < 4; k++)
                    code = (code << 8) | Unsafe.Add(ref bufRef, pos++);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            int StepBit(int bit, int grp, int c0, int c1, int c2, int c3, int c4, int c5,
                        ref ushort cqR, ref byte cnR, ref long wR,
                        ref int sqR, ref int stR, ref int rtR, ref byte bR, int bLen)
            {
                int gOff = grp * NumCtx;
                int i0 = c0;
                int i1 = TabSize + c1;
                int i2 = 2 * TabSize + c2;
                int i3 = 3 * TabSize + c3;
                int i4 = 4 * TabSize + c4;
                int i5 = 5 * TabSize + c5;

                int q0 = Unsafe.Add(ref cqR, i0) << 1; if (q0 > 4095) q0 = 4095;
                int q1 = Unsafe.Add(ref cqR, i1) << 1; if (q1 > 4095) q1 = 4095;
                int q2 = Unsafe.Add(ref cqR, i2) << 1; if (q2 > 4095) q2 = 4095;
                int q3 = Unsafe.Add(ref cqR, i3) << 1; if (q3 > 4095) q3 = 4095;
                int q4 = Unsafe.Add(ref cqR, i4) << 1; if (q4 > 4095) q4 = 4095;
                int q5 = Unsafe.Add(ref cqR, i5) << 1; if (q5 > 4095) q5 = 4095;

                long x0 = Unsafe.Add(ref stR, q0);
                long x1 = Unsafe.Add(ref stR, q1);
                long x2 = Unsafe.Add(ref stR, q2);
                long x3 = Unsafe.Add(ref stR, q3);
                long x4 = Unsafe.Add(ref stR, q4);
                long x5 = Unsafe.Add(ref stR, q5);

                long s = x0 * Unsafe.Add(ref wR, gOff)
                       + x1 * Unsafe.Add(ref wR, gOff + 1)
                       + x2 * Unsafe.Add(ref wR, gOff + 2)
                       + x3 * Unsafe.Add(ref wR, gOff + 3)
                       + x4 * Unsafe.Add(ref wR, gOff + 4)
                       + x5 * Unsafe.Add(ref wR, gOff + 5);

                int d = (int)(s >> 16);
                if (d < -2047) d = -2047;
                else if (d > 2047) d = 2047;
                int pm = Unsafe.Add(ref sqR, d + 2047);
                int p16 = pm << 4;
                if (p16 < 32) p16 = 32;
                else if (p16 > 65504) p16 = 65504;

                ulong mid = low + (((high - low) * (uint)p16) >> 16);
                if (decode)
                    bit = code <= mid ? 1 : 0;
                if (bit != 0) high = mid;
                else low = mid + 1UL;

                long err = (bit << 12) - pm;
                int target = bit != 0 ? 2047 : 0;

                UpdateCtx(ref cqR, ref cnR, ref wR, ref rtR, i0, gOff + 0, x0, err, target);
                UpdateCtx(ref cqR, ref cnR, ref wR, ref rtR, i1, gOff + 1, x1, err, target);
                UpdateCtx(ref cqR, ref cnR, ref wR, ref rtR, i2, gOff + 2, x2, err, target);
                UpdateCtx(ref cqR, ref cnR, ref wR, ref rtR, i3, gOff + 3, x3, err, target);
                UpdateCtx(ref cqR, ref cnR, ref wR, ref rtR, i4, gOff + 4, x4, err, target);
                UpdateCtx(ref cqR, ref cnR, ref wR, ref rtR, i5, gOff + 5, x5, err, target);

                while (((low ^ high) & 0xFF000000UL) == 0UL)
                {
                    if (decode)
                    {
                        byte nb = pos < bLen ? Unsafe.Add(ref bR, pos) : (byte)0;
                        code = ((code << 8) & 0xFFFFFFFFUL) | nb;
                    }
                    else
                    {
                        if (pos >= bLen) throw new InvalidOperationException("PAQ-v3 output buffer overflow.");
                        Unsafe.Add(ref bR, pos) = (byte)(high >> 24);
                    }
                    pos++;
                    low = (low << 8) & 0xFFFFFFFFUL;
                    high = ((high << 8) & 0xFFFFFFFFUL) | 0xFFUL;
                }
                return bit;
            }

            int n = symIdx.Length;
            int nSyms = dtVals.Length;
            int state = 0, prevKc = 0, age = 0, ageMs = 0;
            int s1 = 0, s2 = 0, s3 = 0, s4 = 0, s5 = 0;
            long d1 = 0, d2 = 0;
            int pAcc = 0;

            for (int i = 0; i < n; i++)
            {
                int kc = decode ? 0 : kcArr[i];
                int chg = kc != 0 ? 1 : 0;
                int ab = age == 0 ? 0 : age == 1 ? 1 : age < 4 ? 2 : age < 8 ? 3 : age < 16 ? 4 : age < 32 ? 5 : 6;
                int msB = Math.Min(15, ageMs >> 4);
                int chgB = StepBit(
                    chg, 0,
                    HashMix(1, (state << 5) | (ab << 2) | prevKc),
                    HashMix(2, (state << 6) | (msB << 2) | prevKc),
                    HashMix(3, (state << 4) | (ab << 1) | (d1 < (period >> 1) + 1 ? 1 : 0)),
                    HashMix(4, (Math.Min(15, s1) << 5) | (Math.Min(15, s2) << 1) | (state != 0 ? 1 : 0)),
                    HashMix(5, (ab << 4) | msB),
                    HashMix(6, state),
                    ref cqRef, ref cnRef, ref wRef, ref sqRef, ref stRef, ref ratesRef, ref bufRef, bufLen);

                if (chgB != 0)
                {
                    int b0 = StepBit(
                        kc == 3 ? 1 : 0, 1,
                        HashMix(10, (state << 2) | prevKc), HashMix(11, (state << 4) | (prevKc << 2) | ab),
                        HashMix(12, prevKc), HashMix(13, state), HashMix(14, ab), HashMix(15, 1),
                        ref cqRef, ref cnRef, ref wRef, ref sqRef, ref stRef, ref ratesRef, ref bufRef, bufLen);
                    if (b0 != 0)
                    {
                        kc = 3;
                    }
                    else
                    {
                        int b1 = StepBit(
                            kc == 2 ? 1 : 0, 2,
                            HashMix(20, (state << 2) | prevKc), HashMix(21, (state << 4) | (prevKc << 2) | ab),
                            HashMix(22, prevKc), HashMix(23, state), HashMix(24, ab), HashMix(25, 1),
                            ref cqRef, ref cnRef, ref wRef, ref sqRef, ref stRef, ref ratesRef, ref bufRef, bufLen);
                        kc = b1 != 0 ? 2 : 1;
                    }
                }
                else
                {
                    kc = 0;
                }
                if (decode) kcArr[i] = kc;

                int si = decode ? 0 : symIdx[i];
                long h2 = ((long)s1 << 7) | (long)s2;
                long h3 = ((long)s1 << 14) | ((long)s2 << 7) | (long)s3;
                long h4 = ((long)s1 << 21) | ((long)s2 << 14) | ((long)s3 << 7) | (long)s4;
                long h5 = (h4 << 7) | (long)s5;
                long dp1 = Math.Clamp(d1 - period, -5L, 5L) + 5L;
                long dp2 = Math.Clamp(d2 - period, -5L, 5L) + 5L;
                long paB = Math.Clamp(pAcc, -4, 4) + 4;
                long hPh = ((long)chgB << 16) | (paB << 10) | (dp1 << 5) | dp2;
                long d1C = Math.Clamp(d1, 0L, 63L);
                long hD = ((long)chgB << 12) | (d1C << 6) | Math.Clamp(d2, 0L, 63L);

                int val = 0;
                if (nSyms > 1)
                {
                    int bLt2 = StepBit(
                        !decode && si < 2 ? 1 : 0, 10 + chgB,
                        HashMix(100, ((long)chgB << 36) | h5), HashMix(101, ((long)chgB << 29) | h4),
                        HashMix(102, ((long)chgB << 22) | h3), HashMix(103, hPh),
                        HashMix(104, hD), HashMix(105, (chgB << 8) | s1),
                        ref cqRef, ref cnRef, ref wRef, ref sqRef, ref stRef, ref ratesRef, ref bufRef, bufLen);

                    if (bLt2 != 0)
                    {
                        val = StepBit(
                            !decode && si == 1 ? 1 : 0, 12 + chgB,
                            HashMix(110, ((long)chgB << 36) | h5), HashMix(111, ((long)chgB << 29) | h4),
                            HashMix(112, ((long)chgB << 22) | h3), HashMix(113, hPh),
                            HashMix(114, hD), HashMix(115, ((long)chgB << 15) | h2),
                            ref cqRef, ref cnRef, ref wRef, ref sqRef, ref stRef, ref ratesRef, ref bufRef, bufLen);
                    }
                    else
                    {
                        int bLt4 = StepBit(
                            !decode && si < 4 ? 1 : 0, 14 + chgB,
                            HashMix(120, ((long)chgB << 29) | h4), HashMix(121, ((long)chgB << 22) | h3),
                            HashMix(122, hPh), HashMix(123, hD),
                            HashMix(124, ((long)chgB << 15) | h2), HashMix(125, (chgB << 8) | s1),
                            ref cqRef, ref cnRef, ref wRef, ref sqRef, ref stRef, ref ratesRef, ref bufRef, bufLen);

                        if (bLt4 != 0)
                        {
                            int b0 = StepBit(
                                !decode && si == 3 ? 1 : 0, 16 + chgB,
                                HashMix(130, ((long)chgB << 29) | h4), HashMix(131, ((long)chgB << 22) | h3),
                                HashMix(132, hPh), HashMix(133, hD),
                                HashMix(134, ((long)chgB << 15) | h2), HashMix(135, (chgB << 8) | s1),
                                ref cqRef, ref cnRef, ref wRef, ref sqRef, ref stRef, ref ratesRef, ref bufRef, bufLen);
                            val = 2 + b0;
                        }
                        else
                        {
                            int cHit = 3;
                            for (int t = 0; t < 3; t++)
                            {
                                int isT = StepBit(
                                    !decode && si >= (4 << t) && si < (8 << t) ? 1 : 0,
                                    20 + t * 2 + chgB,
                                    HashMix(140 + t, ((long)chgB << 22) | h3), HashMix(150 + t, hPh),
                                    HashMix(160 + t, hD), HashMix(170 + t, ((long)chgB << 15) | h2),
                                    HashMix(180 + t, (chgB << 8) | s1), HashMix(190 + t, (ab << 2) | chgB),
                                    ref cqRef, ref cnRef, ref wRef, ref sqRef, ref stRef, ref ratesRef, ref bufRef, bufLen);
                                if (isT != 0)
                                {
                                    cHit = t;
                                    break;
                                }
                            }
                            if (cHit < 3)
                            {
                                int nb = cHit + 2;
                                int bBase = 1 << nb;
                                int rem = 0;
                                for (int bpos = nb - 1; bpos >= 0; bpos--)
                                {
                                    int gb = Math.Min(149, 30 + cHit * 32 + bpos * 8 + (rem & 7));
                                    int bt = StepBit(
                                        !decode ? ((si - bBase) >> bpos) & 1 : 0, gb,
                                        HashMix(300 + cHit * 16 + bpos, ((long)chgB << 22) | (h3 << 4) | (long)rem),
                                        HashMix(360 + cHit * 16 + bpos, ((long)chgB << 15) | (h2 << 4) | (long)rem),
                                        HashMix(420 + cHit * 16 + bpos, (hD << 4) | (long)rem),
                                        HashMix(480 + cHit * 16 + bpos, (hPh << 4) | (long)rem),
                                        HashMix(540 + cHit * 16 + bpos, (chgB << 11) | (s1 << 4) | rem),
                                        HashMix(600 + cHit * 16 + bpos, (rem << 2) | cHit),
                                        ref cqRef, ref cnRef, ref wRef, ref sqRef, ref stRef, ref ratesRef, ref bufRef, bufLen);
                                    rem = (rem << 1) | bt;
                                }
                                val = bBase + rem;
                            }
                            else
                            {
                                int u = si - 32;
                                int bl = 0;
                                if (!decode)
                                {
                                    int tmp = u + 1;
                                    while (tmp > 1) { tmp >>= 1; bl++; }
                                }
                                int k = 0;
                                while (true)
                                {
                                    int more = StepBit(
                                        k < bl ? 1 : 0, 160 + Math.Min(15, k),
                                        HashMix(700 + k, ((long)chgB << 15) | h2), HashMix(720 + k, (chgB << 8) | s1),
                                        HashMix(740 + k, hPh), HashMix(760 + k, hD),
                                        HashMix(780 + k, k), HashMix(800 + k, 1),
                                        ref cqRef, ref cnRef, ref wRef, ref sqRef, ref stRef, ref ratesRef, ref bufRef, bufLen);
                                    if (more == 0) break;
                                    k++;
                                    if (k > 28) throw new InvalidDataException("PAQ-v3 escape exponent overflow.");
                                }
                                int rem = 1 << k;
                                for (int bpos = k - 1; bpos >= 0; bpos--)
                                {
                                    int gr = 180 + Math.Min(60, k * 4 + Math.Min(3, k - 1 - bpos));
                                    int bt = StepBit(
                                        !decode ? ((u + 1) >> bpos) & 1 : 0, gr,
                                        HashMix(850 + k * 8 + bpos, (chgB << 8) | s1),
                                        HashMix(900 + k * 8 + bpos, (chgB << 10) | (k << 4) | (rem & 15)),
                                        HashMix(950 + k * 8 + bpos, rem & 63),
                                        HashMix(1000 + k * 8 + bpos, hPh),
                                        HashMix(1050 + k * 8 + bpos, k),
                                        HashMix(1100 + k * 8 + bpos, 1),
                                        ref cqRef, ref cnRef, ref wRef, ref sqRef, ref stRef, ref ratesRef, ref bufRef, bufLen);
                                    if (bt != 0) rem |= 1 << bpos;
                                }
                                val = rem - 1 + 32;
                            }
                        }
                    }
                }

                if (decode) symIdx[i] = val;
                long dv = (uint)val < (uint)dtVals.Length ? dtVals[val] : 0L;
                s5 = s4; s4 = s3; s3 = s2; s2 = s1; s1 = Math.Min(127, val);
                d2 = d1; d1 = dv;
                if (Math.Abs(dv - period) <= 4)
                    pAcc = Math.Clamp(pAcc + (int)(dv - period), -8, 8);
                else
                    pAcc = 0;

                if (chgB != 0)
                {
                    age = 0;
                    ageMs = 0;
                    prevKc = kc;
                }
                else
                {
                    age++;
                    ageMs = (int)Math.Min(2000L, ageMs + Math.Max(0L, dv));
                }
                state ^= kc;
            }

            if (!decode)
            {
                if (pos + 4 > bufLen) throw new InvalidOperationException("PAQ-v3 output buffer overflow.");
                Unsafe.Add(ref bufRef, pos++) = (byte)(low >> 24);
                Unsafe.Add(ref bufRef, pos++) = (byte)(low >> 16);
                Unsafe.Add(ref bufRef, pos++) = (byte)(low >> 8);
                Unsafe.Add(ref bufRef, pos++) = (byte)low;
            }
            return pos;
        }
        finally
        {
            ArrayPool<ushort>.Shared.Return(cqArr);
            ArrayPool<byte>.Shared.Return(cnArr);
            ArrayPool<long>.Shared.Return(wArr);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void UpdateCtx(
        ref ushort cqRef, ref byte cnRef, ref long wRef, ref int ratesRef,
        int idx, int wIdx, long xk, long err, int target)
    {
        int qv = Unsafe.Add(ref cqRef, idx);
        int nv = Unsafe.Add(ref cnRef, idx);
        qv += ((target - qv) * Unsafe.Add(ref ratesRef, nv) + 32768) >> 16;
        if (qv < 0) qv = 0;
        else if (qv > 2047) qv = 2047;
        Unsafe.Add(ref cqRef, idx) = (ushort)qv;
        if (nv < 31) Unsafe.Add(ref cnRef, idx) = (byte)(nv + 1);

        long nw = Unsafe.Add(ref wRef, wIdx) + ((64L * xk * err + 32768L) >> 16);
        if (nw < -131072L) nw = -131072L;
        else if (nw > 262144L) nw = 262144L;
        Unsafe.Add(ref wRef, wIdx) = nw;
    }

    private static byte[] EncodeRpf6Events(ReadOnlySpan<int> times, ReadOnlySpan<byte> km, int period)
    {
        int n = times.Length;
        byte[] buf = ArrayPool<byte>.Shared.Rent(Math.Max(256, n * 8 + 64));
        int[] tCopy = ArrayPool<int>.Shared.Rent(n);
        byte[] kCopy = ArrayPool<byte>.Shared.Rent(n);
        try
        {
            times.CopyTo(tCopy);
            km.CopyTo(kCopy);
            int sz = Rpf6Events(tCopy.AsSpan(0, n), kCopy.AsSpan(0, n), period, buf, decode: false);
            return buf.AsSpan(0, sz).ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
            ArrayPool<int>.Shared.Return(tCopy);
            ArrayPool<byte>.Shared.Return(kCopy);
        }
    }

    private static void DecodeRpf6Events(ReadOnlySpan<byte> blob, int period, int keyTableLen, Span<int> outTimes, Span<byte> outKm)
    {
        if (blob.Length < 4)
            throw new InvalidDataException("Truncated RPF6 clock stream.");
        byte[] buf = ArrayPool<byte>.Shared.Rent(blob.Length);
        try
        {
            blob.CopyTo(buf);
            int used = Rpf6Events(outTimes, outKm, period, buf.AsSpan(0, blob.Length), decode: true);
            if (used != blob.Length)
                throw new InvalidDataException($"RPF6 clock consumed {used} bytes, expected {blob.Length}.");
            for (int i = 0; i < outKm.Length; i++)
                if (outKm[i] >= keyTableLen)
                    throw new InvalidDataException("RPF6 decoded key index out of range.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    private static int Rpf6Events(Span<int> t, Span<byte> keys, int period, Span<byte> buf, bool decode)
    {
        int[] counts = ArrayPool<int>.Shared.Rent(5000 * 2);
        try
        {
            counts.AsSpan(0, 5000 * 2).Fill(1);
            ulong low = 0UL, high = 0xFFFFFFFFUL, code = 0UL;
            int pos = 0;
            if (decode)
            {
                for (int k = 0; k < 4; k++)
                    code = (code << 8) | buf[pos++];
            }

            long last = 0;
            int state = 0, history = 0, age = 0, previous = 0;
            for (int i = 0; i < t.Length; i++)
            {
                long dt = decode ? 0L : t[i] - last;
                int change = decode ? 0 : keys[i] ^ state;
                int stage = 0, prefix = 1;
                int elapsed = Math.Min(15, age);

                while (true)
                {
                    int idx, bit;
                    if (stage == 0)
                    {
                        idx = elapsed + 16 * state;
                        bit = change != 0 ? 1 : 0;
                    }
                    else if (stage == 1)
                    {
                        idx = 64 + previous * 4 + state;
                        bit = change == 3 ? 1 : 0;
                    }
                    else if (stage == 2)
                    {
                        idx = 80 + previous * 4 + state;
                        bit = change == 2 ? 1 : 0;
                    }
                    else if (stage == 3)
                    {
                        idx = change != 0 ? 400 + prefix : 100 + history * 4 + prefix;
                        long target = prefix < 3 ? period + prefix - 1 : period - 1;
                        bit = dt != target ? 1 : 0;
                    }
                    else if (stage == 4)
                    {
                        idx = 500 + (change != 0 ? 256 : 0) + prefix;
                        int log2p = System.Numerics.BitOperations.Log2((uint)prefix);
                        long cdt = dt >= 0 && dt < 63 ? dt : 63;
                        bit = (int)((cdt >> (5 - log2p)) & 1);
                    }
                    else
                    {
                        idx = 1200 + stage;
                        bit = (int)((dt >> (37 - stage)) & 1);
                    }

                    long c0 = counts[idx * 2];
                    long c1 = counts[idx * 2 + 1];
                    ulong mid = low + (high - low) * (ulong)c0 / (ulong)(c0 + c1);
                    if (decode)
                        bit = code > mid ? 1 : 0;
                    if (bit != 0) low = mid + 1UL;
                    else high = mid;
                    counts[idx * 2 + bit] += 2;

                    while ((low ^ high) < 0x01000000UL)
                    {
                        if (pos >= buf.Length)
                            throw new InvalidDataException("RPF6 clock stream overflow/truncation.");
                        if (decode)
                            code = ((code << 8) & 0xFFFFFFFFUL) | buf[pos];
                        else
                            buf[pos] = (byte)(high >> 24);
                        pos++;
                        low = (low << 8) & 0xFFFFFFFFUL;
                        high = ((high << 8) & 0xFFFFFFFFUL) | 0xFFUL;
                    }

                    if (stage == 0)
                    {
                        if (bit != 0) stage = 1;
                        else { change = 0; stage = 3; }
                    }
                    else if (stage == 1)
                    {
                        if (bit != 0) { change = 3; stage = 3; }
                        else stage = 2;
                    }
                    else if (stage == 2)
                    {
                        change = 1 + bit;
                        stage = 3;
                    }
                    else if (stage == 3)
                    {
                        if (bit == 0)
                        {
                            if (decode)
                                dt = prefix < 3 ? period + prefix - 1 : period - 1;
                            break;
                        }
                        prefix++;
                        if (prefix == 4) { prefix = 1; stage = 4; }
                    }
                    else if (stage == 4)
                    {
                        prefix = (prefix << 1) | bit;
                        if (prefix >= 64)
                        {
                            int d4 = prefix - 64;
                            if (d4 != 63)
                            {
                                if (decode) dt = d4;
                                break;
                            }
                            if (decode) dt = 0;
                            stage = 5;
                        }
                    }
                    else
                    {
                        if (decode) dt = (dt << 1) | (uint)bit;
                        stage++;
                        if (stage == 38)
                        {
                            if (decode && dt >= (1L << 32)) dt -= (1L << 33);
                            break;
                        }
                    }
                }

                if (change != 0) { age = 0; previous = change; }
                else age++;
                state ^= change;
                last += dt;
                long hCode = dt == period ? 0 : dt == period + 1 ? 1 : dt == period - 1 ? 2 : 3;
                history = (history % 16) * 4 + (int)hCode;
                if (decode)
                {
                    if (Math.Abs(last) > int.MaxValue)
                        throw new InvalidDataException("RPF6 decoded timestamp overflow.");
                    t[i] = (int)last;
                    keys[i] = (byte)state;
                }
            }

            if (!decode)
            {
                buf[pos++] = (byte)(low >> 24);
                buf[pos++] = (byte)(low >> 16);
                buf[pos++] = (byte)(low >> 8);
                buf[pos++] = (byte)low;
            }
            return pos;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(counts);
        }
    }
}
