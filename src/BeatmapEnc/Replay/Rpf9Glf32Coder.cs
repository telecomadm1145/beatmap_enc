using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace BeatmapEnc.Replay;

/// <summary>
/// Exact bit-for-bit lossless gridless float32 joint (X, Y) codec (GLF32-v2).
/// Excels on Touch Device replays and decodes at multi-million frames/sec.
/// </summary>
internal static class Rpf9Glf32Coder
{
    private const ulong RansL = 1UL << 31;
    private const long Total = 1L << 20;
    private const ulong Mask = (1UL << 20) - 1UL;
    private const int NsBl = 30;
    private const float JumpThrPx = 40.0f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Fflip(uint u) =>
        (u & 0x80000000u) != 0u ? (u ^ 0xFFFFFFFFu) : (u ^ 0x80000000u);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Funflip(uint o) =>
        (o & 0x80000000u) != 0u ? (o ^ 0x80000000u) : (o ^ 0xFFFFFFFFu);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ValBucket(uint u)
    {
        if ((u & 0x80000000u) != 0u) return 0;
        int exp = (int)((u >> 23) & 0xFFu);
        if (exp < 131) return 1;
        if (exp == 131) return 2;
        if (exp == 132) return 3 + (int)((u >> 22) & 1u);
        if (exp == 133) return 5 + (int)((u >> 21) & 3u);
        if (exp == 134) return 9 + (int)((u >> 19) & 15u);
        if (exp == 135) return 25 + (int)((u >> 20) & 7u);
        return 33;
    }

    private static byte[] ComputeBandShifts(ReadOnlySpan<uint> arr)
    {
        Span<uint> orMask = stackalloc uint[34];
        Span<int> cnt = stackalloc int[34];
        for (int i = 0; i < arr.Length; i++)
        {
            int b = ValBucket(arr[i]);
            orMask[b] |= arr[i];
            cnt[b]++;
        }
        byte[] sh = new byte[34];
        for (int b = 0; b < 34; b++)
        {
            if (cnt[b] >= 8)
            {
                uint m = orMask[b];
                int k = 0;
                while (k < 3 && (m & 1u) == 0u) { k++; m >>= 1; }
                sh[b] = (byte)k;
            }
        }
        return sh;
    }

    // Pack 34 x 2-bit shift values (0..3) into 9 bytes (tiny exact header!).
    private static void WriteShifts(Span<byte> dst, ReadOnlySpan<byte> sh)
    {
        dst.Clear();
        for (int i = 0; i < 34; i++)
        {
            int bitPos = i * 2;
            dst[bitPos >> 3] |= (byte)((sh[i] & 3) << (bitPos & 7));
        }
    }

    private static void ReadShifts(ReadOnlySpan<byte> src, Span<byte> sh)
    {
        for (int i = 0; i < 34; i++)
        {
            int bitPos = i * 2;
            sh[i] = (byte)((src[bitPos >> 3] >> (bitPos & 7)) & 3);
        }
    }

    public static byte[] EncodeBest(ReadOnlySpan<uint> xu, ReadOnlySpan<uint> yu, ReadOnlySpan<int> times)
    {
        int n = xu.Length;
        byte[] shX = ComputeBandShifts(xu);
        byte[] shY = ComputeBandShifts(yu);

        // Header: 1B alphaQ8 + 1B dtScaleMode + 4B xu[0] + 4B yu[0] + 9B shX + 9B shY = 28 B!
        ReadOnlySpan<byte> alphaCands = [0, 128, 166];
        byte[]? bestPayload = null;
        byte bestAlpha = 0, bestDtm = 0;

        uint[] xWork = ArrayPool<uint>.Shared.Rent(n);
        uint[] yWork = ArrayPool<uint>.Shared.Rent(n);
        byte[] buf = ArrayPool<byte>.Shared.Rent(Math.Max(256, n * 16 + 64));
        try
        {
            xu.CopyTo(xWork);
            yu.CopyTo(yWork);
            foreach (byte aq in alphaCands)
            {
                int start = Glf32V2Code(
                    xWork.AsSpan(0, n), yWork.AsSpan(0, n), times,
                    aq, 0, shX, shY, buf, decode: false);
                int len = buf.Length - start;
                if (bestPayload == null || len < bestPayload.Length)
                {
                    bestPayload = buf.AsSpan(start, len).ToArray();
                    bestAlpha = aq;
                    bestDtm = 0;
                }
            }
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(xWork);
            ArrayPool<uint>.Shared.Return(yWork);
            ArrayPool<byte>.Shared.Return(buf);
        }

        byte[] res = new byte[28 + bestPayload!.Length];
        res[0] = bestAlpha;
        res[1] = bestDtm;
        BinaryPrimitives.WriteUInt32LittleEndian(res.AsSpan(2, 4), xu[0]);
        BinaryPrimitives.WriteUInt32LittleEndian(res.AsSpan(6, 4), yu[0]);
        WriteShifts(res.AsSpan(10, 9), shX);
        WriteShifts(res.AsSpan(19, 9), shY);
        bestPayload.CopyTo(res, 28);
        return res;
    }

    public static void Decode(ReadOnlySpan<byte> blob, ReadOnlySpan<int> times, Span<uint> xu, Span<uint> yu)
    {
        if (blob.Length < 33)
            throw new InvalidDataException("Truncated GLF32-v2 stream.");
        byte alphaQ8 = blob[0];
        byte dtm = blob[1];
        if (dtm > 1)
            throw new InvalidDataException($"Invalid GLF32-v2 dtScaleMode: {dtm}.");
        xu[0] = BinaryPrimitives.ReadUInt32LittleEndian(blob.Slice(2, 4));
        yu[0] = BinaryPrimitives.ReadUInt32LittleEndian(blob.Slice(6, 4));
        Span<byte> shX = stackalloc byte[34];
        Span<byte> shY = stackalloc byte[34];
        ReadShifts(blob.Slice(10, 9), shX);
        ReadShifts(blob.Slice(19, 9), shY);

        ReadOnlySpan<byte> payload = blob.Slice(28);
        byte[] buf = ArrayPool<byte>.Shared.Rent(payload.Length);
        try
        {
            payload.CopyTo(buf);
            int used = Glf32V2Code(xu, yu, times, alphaQ8, dtm, shX, shY, buf.AsSpan(0, payload.Length), decode: true);
            if (used != payload.Length)
                throw new InvalidDataException($"GLF32-v2 consumed {used} bytes, expected {payload.Length}.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    private static int Glf32V2Code(
        Span<uint> xu, Span<uint> yu, ReadOnlySpan<int> ti,
        byte alphaQ8, byte dtScaleMode, ReadOnlySpan<byte> shX, ReadOnlySpan<byte> shY,
        Span<byte> buf, bool decode)
    {
        int n = xu.Length;
        Span<long> stCnt = stackalloc long[12 * 4];
        stCnt.Fill(1L);
        for (int c = 0; c < 12; c++) { stCnt[c * 4] = 8L; stCnt[c * 4 + 3] = 8L; }

        Span<long> sgnCnt = stackalloc long[8 * 2];
        sgnCnt.Fill(1L);

        long[] blCnt = ArrayPool<long>.Shared.Rent(96 * NsBl);
        Span<long> subCnt = stackalloc long[6 * 8];
        subCnt.Fill(1L);

        Span<long> loCnt = stackalloc long[68 * 8];
        loCnt.Clear();
        for (int ax = 0; ax < 2; ax++)
        {
            ReadOnlySpan<byte> shArr = ax == 0 ? shX : shY;
            for (int b = 0; b < 34; b++)
            {
                int k = Math.Min(3, (int)shArr[b]);
                int step = 1 << k;
                int lOff = (ax * 34 + b) * 8;
                for (int v = 0; v < 8; v += step)
                    loCnt[lOff + v] = 2L;
            }
        }

        int cap = decode ? 0 : (n * 13 + 32);
        byte[] evType = cap > 0 ? ArrayPool<byte>.Shared.Rent(cap) : [];
        uint[] evLo = cap > 0 ? ArrayPool<uint>.Shared.Rent(cap) : [];
        uint[] evFr = cap > 0 ? ArrayPool<uint>.Shared.Rent(cap) : [];
        byte[] evW = cap > 0 ? ArrayPool<byte>.Shared.Rent(cap) : [];
        uint[] evV = cap > 0 ? ArrayPool<uint>.Shared.Rent(cap) : [];
        try
        {
            blCnt.AsSpan(0, 96 * NsBl).Fill(1L);
            for (int c = 0; c < 96; c++) blCnt[c * NsBl] = 4L;

            Span<long> cdfSt = stackalloc long[5];
            Span<long> cdfBl = stackalloc long[NsBl + 1];
            Span<long> cdfSub = stackalloc long[9];
            Span<long> cdfLo = stackalloc long[9];

            int ne = 0;
            ulong ans = 0UL;
            int p = 0;
            if (decode)
            {
                for (int k = 0; k < 5; k++) ans = (ans << 8) | buf[p++];
            }

            double alpha = alphaQ8 / 256.0;
            int prevSt = 3;
            int prevSgnX = 0, prevSgnY = 0;
            int pDxSgnX = 0, pDxSgnY = 0;
            int lastBlX = 0, lastBlY = 0;
            double prevDx = 0.0, prevDy = 0.0;
            long prevDt = 16L;

            float pxF = BitConverter.UInt32BitsToSingle(xu[0]);
            float pyF = BitConverter.UInt32BitsToSingle(yu[0]);
            uint curXu = xu[0], curYu = yu[0];

            for (int i = 1; i < n; i++)
            {
                long dt = (long)ti[i] - ti[i - 1];
                int dtCls = dt == 0L ? 0 : (dt < 25L ? 1 : 2);
                int dtB = (dt > 0L && dt < 25L) ? 0 : 1;
                int stCtx = prevSt * 3 + dtCls;

                bool useV = i >= 2 && dt != 0L && alphaQ8 > 0 && Math.Abs(prevDx) <= JumpThrPx && Math.Abs(prevDy) <= JumpThrPx;
                float prXF, prYF;
                if (useV)
                {
                    double eff = alpha;
                    if (dtScaleMode == 1)
                    {
                        double ratio = (prevDt > 0L && prevDt <= 100L && dt > 0L && dt <= 100L)
                            ? Math.Min(3.0, (double)dt / prevDt)
                            : 1.0;
                        eff = alpha * ratio;
                    }
                    prXF = (float)((double)pxF + eff * prevDx);
                    prYF = (float)((double)pyF + eff * prevDy);
                }
                else
                {
                    prXF = pxF;
                    prYF = pyF;
                }
                uint prXu = BitConverter.SingleToUInt32Bits(prXF);
                uint prYu = BitConverter.SingleToUInt32Bits(prYF);

                int sOff = stCtx * 4;
                cdfSt[0] = 0L;
                for (int j = 0; j < 4; j++) cdfSt[j + 1] = cdfSt[j] + stCnt[sOff + j];
                long tot = cdfSt[4];
                for (int j = 1; j <= 4; j++) cdfSt[j] = j + cdfSt[j] * (Total - 4L) / tot;

                uint tx = curXu, ty = curYu;
                int st;
                if (!decode)
                {
                    tx = xu[i]; ty = yu[i];
                    st = (tx != curXu ? 1 : 0) | (ty != curYu ? 2 : 0);
                    evType[ne] = 0; evLo[ne] = (uint)cdfSt[st]; evFr[ne] = (uint)(cdfSt[st + 1] - cdfSt[st]); ne++;
                }
                else
                {
                    long slot = (long)(ans & Mask);
                    st = 0;
                    while (st < 3 && slot >= cdfSt[st + 1]) st++;
                    long lo = cdfSt[st], fr = cdfSt[st + 1] - lo;
                    ans = (ans >> 20) * (ulong)fr + (ans & Mask) - (ulong)lo;
                    while (ans < RansL) ans = (ans << 8) | buf[p++];
                }
                stCnt[sOff + st] += 8L;
                if (stCnt[sOff + st] > 4096L)
                    for (int j = 0; j < 4; j++) stCnt[sOff + j] = (stCnt[sOff + j] + 1L) >> 1;

                int curBlX = -1;
                for (int ax = 0; ax < 2; ax++)
                {
                    if (ax == 0 && (st & 1) == 0) continue;
                    if (ax == 1 && (st & 2) == 0) continue;

                    int pbl, obl, psgn, pdsgn;
                    uint prU, tU;
                    if (ax == 0)
                    {
                        pbl = lastBlX; obl = (st & 2) != 0 ? lastBlY : -1;
                        psgn = prevSgnX; pdsgn = pDxSgnX; prU = prXu; tU = tx;
                    }
                    else
                    {
                        pbl = lastBlY; obl = curBlX;
                        psgn = prevSgnY; pdsgn = pDxSgnY; prU = prYu; tU = ty;
                    }

                    int pb = pbl == 0 ? 0 : pbl <= 6 ? 1 : pbl <= 10 ? 2 : pbl <= 13 ? 3 : pbl <= 16 ? 4 : 5;
                    int ob = obl < 0 ? 0 : obl <= 10 ? 1 : obl <= 14 ? 2 : 3;
                    int blCtx = ax * 48 + dtB * 24 + pb * 4 + ob;
                    int bOff = blCtx * NsBl;
                    cdfBl[0] = 0L;
                    for (int j = 0; j < NsBl; j++) cdfBl[j + 1] = cdfBl[j] + blCnt[bOff + j];
                    tot = cdfBl[NsBl];
                    for (int j = 1; j <= NsBl; j++) cdfBl[j] = j + cdfBl[j] * (Total - NsBl) / tot;

                    uint prHi = Fflip(prU) >> 3;
                    uint tHi = 0u, mag = 0u;
                    int bl, sgn = 0;
                    if (!decode)
                    {
                        tHi = Fflip(tU) >> 3;
                        long d = ((long)tHi - prHi) & ((1L << 29) - 1L);
                        if (d >= (1L << 28)) d -= 1L << 29;
                        if (d == 0L)
                        {
                            bl = 0; sgn = 0; mag = 0u;
                        }
                        else
                        {
                            sgn = d < 0L ? 1 : 0;
                            mag = (uint)(d < 0L ? -d : d);
                            bl = 32 - BitOperations.LeadingZeroCount(mag);
                        }
                        evType[ne] = 0; evLo[ne] = (uint)cdfBl[bl]; evFr[ne] = (uint)(cdfBl[bl + 1] - cdfBl[bl]); ne++;
                    }
                    else
                    {
                        long slot = (long)(ans & Mask);
                        bl = 0;
                        while (bl < NsBl - 1 && slot >= cdfBl[bl + 1]) bl++;
                        long lo = cdfBl[bl], fr = cdfBl[bl + 1] - lo;
                        ans = (ans >> 20) * (ulong)fr + (ans & Mask) - (ulong)lo;
                        while (ans < RansL) ans = (ans << 8) | buf[p++];
                    }
                    blCnt[bOff + bl] += 16L;
                    if (blCnt[bOff + bl] > 8192L)
                        for (int j = 0; j < NsBl; j++) blCnt[bOff + j] = (blCnt[bOff + j] + 1L) >> 1;

                    if (bl > 0)
                    {
                        int sgnOff = (ax * 4 + psgn * 2 + pdsgn) * 2;
                        long totS = sgnCnt[sgnOff] + sgnCnt[sgnOff + 1];
                        long f0 = 1L + sgnCnt[sgnOff] * (Total - 2L) / totS;
                        if (!decode)
                        {
                            evType[ne] = 0;
                            if (sgn == 0) { evLo[ne] = 0u; evFr[ne] = (uint)f0; }
                            else { evLo[ne] = (uint)f0; evFr[ne] = (uint)(Total - f0); }
                            ne++;
                        }
                        else
                        {
                            long slot = (long)(ans & Mask);
                            long lo, fr;
                            if (slot < f0) { sgn = 0; lo = 0L; fr = f0; }
                            else { sgn = 1; lo = f0; fr = Total - f0; }
                            ans = (ans >> 20) * (ulong)fr + (ans & Mask) - (ulong)lo;
                            while (ans < RansL) ans = (ans << 8) | buf[p++];
                        }
                        sgnCnt[sgnOff + sgn] += 16L;
                        if (sgnCnt[sgnOff + sgn] > 8192L)
                        {
                            sgnCnt[sgnOff] = (sgnCnt[sgnOff] + 1L) >> 1;
                            sgnCnt[sgnOff + 1] = (sgnCnt[sgnOff + 1] + 1L) >> 1;
                        }

                        if (bl > 1)
                        {
                            int w = bl - 1;
                            if (bl >= 4)
                            {
                                int subOff = (ax * 3 + (bl <= 9 ? 0 : bl <= 14 ? 1 : 2)) * 8;
                                cdfSub[0] = 0L;
                                for (int j = 0; j < 8; j++) cdfSub[j + 1] = cdfSub[j] + subCnt[subOff + j];
                                tot = cdfSub[8];
                                for (int j = 1; j <= 8; j++) cdfSub[j] = j + cdfSub[j] * (Total - 8L) / tot;
                                int rw = w - 3;
                                int top3;
                                if (!decode)
                                {
                                    uint remAll = mag & ((1u << w) - 1u);
                                    top3 = (int)(remAll >> rw);
                                    evType[ne] = 0; evLo[ne] = (uint)cdfSub[top3]; evFr[ne] = (uint)(cdfSub[top3 + 1] - cdfSub[top3]); ne++;
                                    if (rw > 0)
                                    {
                                        uint rlow = remAll & ((1u << rw) - 1u);
                                        if (rw <= 16)
                                        {
                                            evType[ne] = 1; evW[ne] = (byte)rw; evV[ne] = rlow; ne++;
                                        }
                                        else
                                        {
                                            evType[ne] = 1; evW[ne] = 16; evV[ne] = rlow & 0xFFFFu; ne++;
                                            evType[ne] = 1; evW[ne] = (byte)(rw - 16); evV[ne] = rlow >> 16; ne++;
                                        }
                                    }
                                }
                                else
                                {
                                    long slot = (long)(ans & Mask);
                                    top3 = 0;
                                    while (top3 < 7 && slot >= cdfSub[top3 + 1]) top3++;
                                    long lo = cdfSub[top3], fr = cdfSub[top3 + 1] - lo;
                                    ans = (ans >> 20) * (ulong)fr + (ans & Mask) - (ulong)lo;
                                    while (ans < RansL) ans = (ans << 8) | buf[p++];
                                    uint rlow = 0u;
                                    if (rw > 0)
                                    {
                                        if (rw <= 16)
                                        {
                                            rlow = (uint)(ans & ((1UL << rw) - 1UL));
                                            ans >>= rw;
                                            while (ans < RansL) ans = (ans << 8) | buf[p++];
                                        }
                                        else
                                        {
                                            uint r0 = (uint)(ans & 0xFFFFUL);
                                            ans >>= 16;
                                            while (ans < RansL) ans = (ans << 8) | buf[p++];
                                            int w2 = rw - 16;
                                            uint r1 = (uint)(ans & ((1UL << w2) - 1UL));
                                            ans >>= w2;
                                            while (ans < RansL) ans = (ans << 8) | buf[p++];
                                            rlow = r0 | (r1 << 16);
                                        }
                                    }
                                    mag = (1u << w) | ((uint)top3 << rw) | rlow;
                                }
                                subCnt[subOff + top3] += 8L;
                                if (subCnt[subOff + top3] > 4096L)
                                    for (int j = 0; j < 8; j++) subCnt[subOff + j] = (subCnt[subOff + j] + 1L) >> 1;
                            }
                            else
                            {
                                if (!decode)
                                {
                                    uint rem = mag & ((1u << w) - 1u);
                                    evType[ne] = 1; evW[ne] = (byte)w; evV[ne] = rem; ne++;
                                }
                                else
                                {
                                    uint rem = (uint)(ans & ((1UL << w) - 1UL));
                                    ans >>= w;
                                    while (ans < RansL) ans = (ans << 8) | buf[p++];
                                    mag = (1u << w) | rem;
                                }
                            }
                        }
                        else if (decode)
                        {
                            mag = 1u;
                        }
                        if (decode)
                        {
                            long d = sgn == 1 ? -(long)mag : (long)mag;
                            tHi = (uint)((prHi + d) & ((1L << 29) - 1L));
                        }
                        if (ax == 0) prevSgnX = sgn; else prevSgnY = sgn;
                    }
                    else
                    {
                        tHi = prHi;
                    }

                    uint tUApprox = Funflip(tHi << 3);
                    int lOff = (ax * 34 + ValBucket(tUApprox)) * 8;
                    cdfLo[0] = 0L;
                    int nzLo = 0;
                    for (int j = 0; j < 8; j++)
                    {
                        long c = loCnt[lOff + j];
                        if (c > 0L) nzLo++;
                        cdfLo[j + 1] = cdfLo[j] + c;
                    }
                    tot = cdfLo[8];
                    long acc = 0L;
                    int remSyms = nzLo;
                    for (int j = 0; j < 8; j++)
                    {
                        long c = loCnt[lOff + j];
                        if (c == 0L)
                        {
                            cdfLo[j + 1] = acc;
                        }
                        else
                        {
                            remSyms--;
                            long nxt = 1L + (cdfLo[j + 1] * (Total - nzLo) / tot) + (nzLo - 1 - remSyms);
                            if (nxt <= acc) nxt = acc + 1L;
                            if (nxt > Total - remSyms) nxt = Total - remSyms;
                            if (remSyms == 0) nxt = Total;
                            acc = nxt;
                            cdfLo[j + 1] = acc;
                        }
                    }

                    int lv;
                    if (!decode)
                    {
                        lv = (int)(tU & 7u);
                        evType[ne] = 0; evLo[ne] = (uint)cdfLo[lv]; evFr[ne] = (uint)(cdfLo[lv + 1] - cdfLo[lv]); ne++;
                    }
                    else
                    {
                        long slot = (long)(ans & Mask);
                        lv = 0;
                        while (lv < 7 && slot >= cdfLo[lv + 1]) lv++;
                        long lo = cdfLo[lv], fr = cdfLo[lv + 1] - lo;
                        ans = (ans >> 20) * (ulong)fr + (ans & Mask) - (ulong)lo;
                        while (ans < RansL) ans = (ans << 8) | buf[p++];
                        tU = (tUApprox & 0xFFFFFFF8u) | (uint)lv;
                    }
                    loCnt[lOff + lv] += 8L;
                    if (loCnt[lOff + lv] > 4096L)
                        for (int j = 0; j < 8; j++)
                            if (loCnt[lOff + j] > 0L)
                                loCnt[lOff + j] = (loCnt[lOff + j] + 1L) >> 1;

                    if (ax == 0) { tx = tU; curBlX = bl; lastBlX = bl; }
                    else { ty = tU; lastBlY = bl; }
                }

                if (decode) { xu[i] = tx; yu[i] = ty; }
                float curXF = BitConverter.UInt32BitsToSingle(tx);
                float curYF = BitConverter.UInt32BitsToSingle(ty);
                prevDx = (double)curXF - pxF;
                prevDy = (double)curYF - pyF;
                if (prevDx != 0.0) pDxSgnX = prevDx < 0.0 ? 1 : 0;
                if (prevDy != 0.0) pDxSgnY = prevDy < 0.0 ? 1 : 0;
                pxF = curXF; pyF = curYF;
                curXu = tx; curYu = ty;
                prevSt = st;
                prevDt = dt;
            }

            if (decode)
            {
                if (ans != RansL || p != buf.Length)
                    throw new InvalidDataException($"GLF32-v2 rANS final state mismatch (ans=0x{ans:X}, pos={p}/{buf.Length}).");
                return p;
            }

            p = buf.Length;
            ans = RansL;
            for (int j = ne - 1; j >= 0; j--)
            {
                if (evType[j] == 0)
                {
                    ulong lo = evLo[j], fr = evFr[j];
                    ulong lim = fr << 19;
                    while (ans >= lim) { buf[--p] = (byte)ans; ans >>= 8; }
                    ans = (ans / fr) * (ulong)Total + (ans % fr) + lo;
                }
                else
                {
                    int w = evW[j];
                    ulong v = evV[j];
                    ulong lim = (RansL >> w) << 8;
                    while (ans >= lim) { buf[--p] = (byte)ans; ans >>= 8; }
                    ans = (ans << w) | v;
                }
            }
            for (int k = 0; k < 5; k++) { buf[--p] = (byte)ans; ans >>= 8; }
            return p;
        }
        finally
        {
            ArrayPool<long>.Shared.Return(blCnt);
            if (cap > 0)
            {
                ArrayPool<byte>.Shared.Return(evType);
                ArrayPool<uint>.Shared.Return(evLo);
                ArrayPool<uint>.Shared.Return(evFr);
                ArrayPool<byte>.Shared.Return(evW);
                ArrayPool<uint>.Shared.Return(evV);
            }
        }
    }
}
