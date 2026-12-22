using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace BeatmapEnc;

/// <summary>
/// Static corpus-trained CABAC prior probabilities (1-byte quantized per context, expanded to 12-bit [16..4080]).
/// Stored once (~8-16 KiB Brotli-compressed) in the BME3 archive header so every map or group starts warm.
/// </summary>
public sealed class CabacPrior
{
    public const int NumContexts = 81920;
    public readonly ushort[] Probs;

    public CabacPrior()
    {
        Probs = new ushort[NumContexts];
        Array.Fill(Probs, (ushort)CabacTables.HalfProb);
    }

    public CabacPrior(ReadOnlySpan<byte> quantizedBytes)
    {
        Probs = new ushort[NumContexts];
        int n = Math.Min(NumContexts, quantizedBytes.Length);
        for (int i = 0; i < n; i++)
            Probs[i] = (ushort)Math.Clamp(quantizedBytes[i] * 16, 1, CabacTables.ProbScale - 1);
        for (int i = n; i < NumContexts; i++)
            Probs[i] = CabacTables.HalfProb;
    }

    private static readonly Lazy<CabacPrior> _rankedPretrained = new(LoadRankedPretrained, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>
    /// Built-in CABAC prior calibrated on all 135,919 clean pre-2024 Ranked Mode 0 beatmaps
    /// (60.39M objects, 3.45B binary decisions; 13,153 B Brotli-11 embedded resource).
    /// </summary>
    public static CabacPrior RankedPretrained => _rankedPretrained.Value;

    private static CabacPrior LoadRankedPretrained()
    {
        using var stream = typeof(CabacPrior).Assembly.GetManifestResourceStream("BeatmapEnc.ranked_prior_v3.br")
            ?? throw new InvalidOperationException("Embedded resource BeatmapEnc.ranked_prior_v3.br not found.");
        using var ms = new MemoryStream(16384);
        stream.CopyTo(ms);
        byte[] raw = new byte[NumContexts];
        if (!BrotliDecoder.TryDecompress(ms.GetBuffer().AsSpan(0, (int)ms.Length), raw, out int written) || written != NumContexts)
            throw new InvalidDataException("Failed to decompress embedded ranked_prior_v3.br.");
        return new CabacPrior(raw);
    }

    public static byte[] BuildQuantized(long[] ones, long[] counts)
    {
        byte[] q = new byte[NumContexts];
        for (int i = 0; i < NumContexts; i++)
        {
            double pf = (ones[i] + 1.0) / (counts[i] + 2.0);
            q[i] = (byte)Math.Clamp((int)Math.Round(pf * 256.0), 1, 255);
        }
        return q;
    }
}

/// <summary>
/// SOAv3 high-compression codec:
/// - Split Red/Green TimingPoints (order-preserving) with Redline D=4 grid + 16-LRU exact green BeatLength
/// - Adaptive-D beat grid (D in {4, 3, 6, 8, 12, 16}) + sparse timing error stream
/// - Exact-f64 32-entry LRU + exact f64/f32 snap slider lengths
/// - Mania KeyCount grouping + subset hold bits (1 bit per active lane)
/// - Mode 0 unified 32-bit Binary Range Coder (CABAC) with PAQ logistic context mixing,
///   per-map LZ point/delta hashes, true P(2)/L(1) slider tail & exit tangent,
///   D4-256 canonical slider shape LRU, L(1) octant circle-shell, P(2) chord-octant + Paeth 3-shear arc sagitta,
///   B red-anchor velocity reset, and Markov kinds/hitSound/edgeSound coding.
/// </summary>
public static class BeatmapCodec
{
    public static readonly string[] ColNames =
    [
        // Header & Breaks (0..1)
        "hdr", "brk",
        // TimingPoints split red/green (2..19)
        "tp_r", "tp_k", "r_off_f", "r_off_d", "r_off_fl", "r_mf", "r_m", "r_bl_t", "r_bl_i", "r_bl_f",
        "g_seg", "g_ef", "g_dk", "g_ev", "g_of", "g_bl_t", "g_bl_i", "g_bl_f",
        // HitObject Timing (19..22)
        "seg_n", "t_dk", "t_ef", "t_ev",
        // Mode 0 Std (23..28)
        "sl_sl", "sl_lt", "sl_lk", "sl_lf", "sp", "std_cabac",
        // Mode 1 Taiko (29..33)
        "tk_j", "tk_ov", "tk_ef", "tk_ev", "tk_ds",
        // Mode 2 Catch (34..42)
        "kinds", "cx", "sl_ct", "sl_np", "sl_red", "sl_lo", "sl_ax", "sl_ay",
        // Mode 3 Mania (42..46)
        "m_mask", "m_hbits", "m_lndk", "m_lnef", "m_lnev",
        // KeepConverts metadata (47)
        "nc",
    ];

    public static readonly Dictionary<string, int> ColIdx = BuildColIdx();
    public static readonly int[] SnapDChoices = [4, 3, 6, 8, 12, 16];
    private static readonly int[] LenSnapDivisors = [4, 8, 3, 6, 12, 16, 24, 32];
    private static readonly byte[] CtMap = [(byte)'P', (byte)'L', (byte)'P', (byte)'L', (byte)'B', (byte)'C'];
    private static readonly int[] InvD4 = [0, 1, 2, 3, 4, 6, 5, 7];

    // P(2) circular-arc sagitta LUT: ratio = sin(theta)/theta in [0, 1] -> tan(theta/2)
    private const int SagLutSize = 4096;
    private static readonly double[] TanHalfLut = BuildSagittaLut();

    private static Dictionary<string, int> BuildColIdx()
    {
        var d = new Dictionary<string, int>(ColNames.Length);
        for (int i = 0; i < ColNames.Length; i++) d[ColNames[i]] = i;
        return d;
    }

    private static double[] BuildSagittaLut()
    {
        const int M = 16384;
        double[] th = new double[M];
        double[] rat = new double[M]; // decreasing from ~1 to ~0
        double[] tanH = new double[M];
        for (int i = 0; i < M; i++)
        {
            double t = 1e-6 + (Math.PI - 1e-4 - 1e-6) * i / (M - 1);
            th[i] = t;
            rat[i] = DetMath.Sin(t) / t;
            tanH[i] = DetMath.Tan(t * 0.5);
        }
        double[] lut = new double[SagLutSize];
        for (int k = 0; k < SagLutSize; k++)
        {
            double r = k / (double)(SagLutSize - 1);
            // Binary search in decreasing rat[]
            int lo = 0, hi = M - 1;
            while (lo + 1 < hi)
            {
                int mid = (lo + hi) >> 1;
                if (rat[mid] >= r) lo = mid;
                else hi = mid;
            }
            double r0 = rat[lo], r1 = rat[hi];
            double frac = Math.Abs(r0 - r1) > 1e-12 ? Math.Clamp((r - r1) / (r0 - r1), 0.0, 1.0) : 0.0;
            lut[k] = tanH[hi] + frac * (tanH[lo] - tanH[hi]);
        }
        return lut;
    }

    // ==================== NON-CABAC COLUMNS + STD PREP ====================

    public readonly struct StdPrep
    {
        public readonly ParsedBeatmap Bm;
        public readonly DecodedTimingPoint[] Tps;
        public readonly (double Off, double Bl)[] Reds;
        public readonly int[] SegN;
        public readonly int SnapD;
        public readonly double SmUsed;
        public readonly int[] SlSlides;
        public readonly byte[] SlTags;
        public readonly double[] SlLens;
        public readonly int[] SpDurs;
        public readonly bool KeepConverts;

        public StdPrep(ParsedBeatmap bm, DecodedTimingPoint[] tps, (double, double)[] reds, int[] segN,
            int snapD, double smUsed, int[] slSlides, byte[] slTags, double[] slLens, int[] spDurs, bool keepConverts)
        {
            Bm = bm; Tps = tps; Reds = reds; SegN = segN; SnapD = snapD; SmUsed = smUsed;
            SlSlides = slSlides; SlTags = slTags; SlLens = slLens; SpDurs = spDurs; KeepConverts = keepConverts;
        }
    }

    private static int PickBestSnapD(IReadOnlyList<int> times, List<(double Off, double Bl)> reds)
    {
        if (times.Count == 0) return 0; // D=4
        int bestIdx = 0;
        double bestScore = double.MaxValue;
        int nr = reds.Count;
        for (int di = 0; di < SnapDChoices.Length; di++)
        {
            int d = SnapDChoices[di];
            int ri = 0, nz = 0;
            for (int i = 0; i < times.Count; i++)
            {
                int t = times[i];
                while (ri + 1 < nr && reds[ri + 1].Off <= t + 0.01) ri++;
                var (ro, rb) = reds[ri];
                long k = (long)Math.Round((t - ro) * d / rb);
                if (t != (int)(ro + k * rb / d)) nz++;
            }
            double score = nz * 12.0 + DetMath.Log2(d) * times.Count * 0.25;
            if (score < bestScore) { bestScore = score; bestIdx = di; }
        }
        return bestIdx;
    }

    /// <summary>
    /// Encode all non-CABAC columns (and for Mode 0, return StdPrep so CABAC can be run either per-map or per-group).
    /// If encodeStdCabacNow is true and mode == 0, encodes std_cabac immediately using the provided prior.
    /// </summary>
    public static Dictionary<string, byte[]> EncodeBase(
        ParsedBeatmap bm,
        bool snap1e4,
        bool keepConverts,
        out StdPrep? stdPrep,
        CabacPrior? perMapPrior = null)
    {
        if (keepConverts && snap1e4)
            throw new ArgumentException("keepConverts requires exact_f64 (snap1e4 must be false).");

        stdPrep = null;
        int mode = bm.Mode;
        var cols = new Dictionary<string, byte[]>(24);

        // --- TimingPoints (split Red / Green, order-exact!) ---
        int nTp = bm.TimingPoints.Count;
        var decTps = new DecodedTimingPoint[nTp];
        var redList = new List<(double Off, double Bl)>();
        if (nTp > 0)
        {
            byte[] tpR = new byte[nTp];
            byte[]? tpK = keepConverts ? new byte[nTp] : null;
            bool anyKiai = false;

            var rOffF = new List<byte>();
            var rOffD = new List<long>();
            var rOffFl = new List<byte>();
            var rMf = new List<byte>();
            var rM = new List<byte>();
            var rBlT = new List<byte>();
            var rBlI = new List<byte>();
            var rBlF = new List<byte>();
            bool anyRFloat = false, anyRNon4 = false;

            var gEf = new List<byte>();
            var gDk = new List<long>();
            var gEv = new List<long>();
            var gOf = new List<byte>();
            var gBlT = new List<byte>();
            var gBlI = new List<byte>();
            var gBlF = new List<byte>();

            // Pass 1: Red lines first so redList is built for green grid snapping!
            long prevRedOff = 0;
            for (int i = 0; i < nTp; i++)
            {
                var tp = bm.TimingPoints[i];
                if (keepConverts && tp.Kiai) { tpK![i] = 1; anyKiai = true; }
                if (!tp.Uninherited) continue;
                tpR[i] = 1;
                if (tp.Offset == Math.Truncate(tp.Offset) && tp.Offset > -2e9 && tp.Offset < 2e9)
                {
                    rOffF.Add(0);
                    long io = (long)tp.Offset;
                    rOffD.Add(io - prevRedOff);
                    prevRedOff = io;
                }
                else
                {
                    rOffF.Add(1);
                    anyRFloat = true;
                    BitPrimitives.WriteDoubleLE(rOffFl, tp.Offset);
                }
                if (tp.Meter != 4)
                {
                    rMf.Add(1);
                    anyRNon4 = true;
                    BitPrimitives.WriteUvar(rM, (uint)tp.Meter);
                }
                else rMf.Add(0);

                double bl = tp.BeatLength;
                double blEnc;
                if (bl == Math.Truncate(bl) && bl >= -1000 && bl <= 10000 &&
                    (!keepConverts || BitConverter.DoubleToInt64Bits((double)(int)bl) == BitConverter.DoubleToInt64Bits(bl)))
                {
                    int iv = (int)bl;
                    rBlT.Add(0);
                    BitPrimitives.WriteSvar(rBlI, iv);
                    blEnc = iv;
                }
                else if (bl > 0)
                {
                    long bpm10 = (long)Math.Round((60000.0 / bl) * 10.0);
                    double cand = bpm10 > 0 ? 60000.0 / (bpm10 / 10.0) : double.NaN;
                    bool ok = keepConverts
                        ? (bpm10 > 0 && BitConverter.DoubleToInt64Bits(cand) == BitConverter.DoubleToInt64Bits(bl))
                        : (bpm10 > 0 && Math.Abs(bl - cand) <= Math.Abs(bl) * 1e-11);
                    if (ok)
                    {
                        rBlT.Add(1);
                        BitPrimitives.WriteSvar(rBlI, bpm10);
                        blEnc = cand;
                    }
                    else
                    {
                        rBlT.Add(2);
                        BitPrimitives.WriteDoubleLE(rBlF, bl);
                        blEnc = bl;
                    }
                }
                else
                {
                    rBlT.Add(2);
                    BitPrimitives.WriteDoubleLE(rBlF, bl);
                    blEnc = bl;
                }
                decTps[i] = new DecodedTimingPoint(tp.Offset, blEnc, tp.Meter, true, keepConverts && tp.Kiai);
                redList.Add((tp.Offset, blEnc));
            }

            if (redList.Count == 0)
                redList.Add((0.0, 500.0));

            // Pass 2: Green lines snapped to redList + 16-LRU exact BeatLength!
            int[] gSegCounts = new int[redList.Count];
            int ri = 0;
            long pk = 0;
            var blLru = new List<long>(16);
            for (int i = 0; i < nTp; i++)
            {
                var tp = bm.TimingPoints[i];
                if (tp.Uninherited) continue;
                while (ri + 1 < redList.Count && redList[ri + 1].Off <= tp.Offset + 0.01)
                {
                    ri++;
                    pk = 0;
                }
                gSegCounts[ri]++;
                var (ro, rb) = redList[ri];
                if (tp.Offset == Math.Truncate(tp.Offset) && tp.Offset > -2e9 && tp.Offset < 2e9)
                {
                    long io = (long)tp.Offset;
                    long k = (long)Math.Round((io - ro) * 4.0 / rb);
                    int tpPred = (int)(ro + k * rb / 4.0);
                    gDk.Add(k - pk);
                    pk = k;
                    long err = io - tpPred;
                    if (err == 0) gEf.Add(0);
                    else { gEf.Add(1); gEv.Add(err); }
                }
                else
                {
                    gEf.Add(2);
                    BitPrimitives.WriteDoubleLE(gOf, tp.Offset);
                }

                double bl = tp.BeatLength;
                double blEnc;
                long bits = BitConverter.DoubleToInt64Bits(bl);
                int lruIdx = bl == -100.0 ? -2 : blLru.IndexOf(bits);
                if (lruIdx == -2 && (!keepConverts || bits == BitConverter.DoubleToInt64Bits(-100.0)))
                {
                    gBlT.Add(0);
                    blEnc = -100.0;
                }
                else if (lruIdx >= 0)
                {
                    gBlT.Add((byte)(1 + lruIdx));
                    blLru.RemoveAt(lruIdx);
                    blLru.Insert(0, bits);
                    blEnc = BitConverter.Int64BitsToDouble(bits);
                }
                else
                {
                    if (bl == Math.Truncate(bl) && bl >= -1000 && bl <= 10000 &&
                        (!keepConverts || BitConverter.DoubleToInt64Bits((double)(int)bl) == bits))
                    {
                        int iv = (int)bl;
                        gBlT.Add(17);
                        BitPrimitives.WriteSvar(gBlI, iv);
                        blEnc = iv;
                    }
                    else if (bl < 0)
                    {
                        long svPct = (long)Math.Round((-100.0 / bl) * 100.0);
                        double cand = svPct > 0 ? -100.0 / (svPct / 100.0) : double.NaN;
                        bool ok = keepConverts
                            ? (svPct > 0 && BitConverter.DoubleToInt64Bits(cand) == bits)
                            : (svPct > 0 && Math.Abs(bl - cand) <= Math.Abs(bl) * 1e-11);
                        if (ok)
                        {
                            gBlT.Add(18);
                            BitPrimitives.WriteSvar(gBlI, svPct);
                            blEnc = cand;
                        }
                        else
                        {
                            gBlT.Add(19);
                            BitPrimitives.WriteDoubleLE(gBlF, bl);
                            blEnc = bl;
                        }
                    }
                    else
                    {
                        gBlT.Add(19);
                        BitPrimitives.WriteDoubleLE(gBlF, bl);
                        blEnc = bl;
                    }
                    long encBits = BitConverter.DoubleToInt64Bits(blEnc);
                    int dup = blLru.IndexOf(encBits);
                    if (dup >= 0) blLru.RemoveAt(dup);
                    blLru.Insert(0, encBits);
                    if (blLru.Count > 16) blLru.RemoveAt(16);
                }
                decTps[i] = new DecodedTimingPoint(tp.Offset, blEnc, 4, false, keepConverts && tp.Kiai);
            }

            cols["tp_r"] = BitPrimitives.PackBits(tpR);
            if (anyKiai) cols["tp_k"] = BitPrimitives.PackBits(tpK!);
            if (anyRFloat) cols["r_off_f"] = BitPrimitives.PackBits(rOffF.ToArray());
            if (rOffD.Count > 0) cols["r_off_d"] = BitPrimitives.EncodeZz1(rOffD.ToArray());
            if (rOffFl.Count > 0) cols["r_off_fl"] = rOffFl.ToArray();
            if (anyRNon4) { cols["r_mf"] = BitPrimitives.PackBits(rMf.ToArray()); cols["r_m"] = rM.ToArray(); }
            if (rBlT.Count > 0) cols["r_bl_t"] = rBlT.ToArray();
            if (rBlI.Count > 0) cols["r_bl_i"] = rBlI.ToArray();
            if (rBlF.Count > 0) cols["r_bl_f"] = rBlF.ToArray();
            if (gEf.Count > 0)
            {
                var gSegB = new List<byte>(gSegCounts.Length * 2 + 2);
                foreach (int gs in gSegCounts) BitPrimitives.WriteUvar(gSegB, (uint)gs);
                cols["g_seg"] = gSegB.ToArray();
                cols["g_ef"] = gEf.ToArray();
            }
            if (gDk.Count > 0) cols["g_dk"] = BitPrimitives.EncodeZz1(gDk.ToArray());
            if (gEv.Count > 0) cols["g_ev"] = BitPrimitives.EncodeZz1(gEv.ToArray());
            if (gOf.Count > 0) cols["g_of"] = gOf.ToArray();
            if (gBlT.Count > 0) cols["g_bl_t"] = gBlT.ToArray();
            if (gBlI.Count > 0) cols["g_bl_i"] = gBlI.ToArray();
            if (gBlF.Count > 0) cols["g_bl_f"] = gBlF.ToArray();
        }
        else
        {
            redList.Add((0.0, 500.0));
        }

        // Choose optimal adaptive snapD for this map's HitObjects!
        int snapDIdx;
        if (mode == 3)
        {
            var grpTimes = new List<int>(bm.HitObjects.Count);
            int ptPrev = int.MinValue;
            foreach (var o in bm.HitObjects)
                if (o.Time != ptPrev) { grpTimes.Add(o.Time); ptPrev = o.Time; }
            snapDIdx = PickBestSnapD(grpTimes, redList);
        }
        else
        {
            int[] allTimes = new int[bm.HitObjects.Count];
            for (int i = 0; i < allTimes.Length; i++) allTimes[i] = bm.HitObjects[i].Time;
            snapDIdx = PickBestSnapD(allTimes, redList);
        }
        int snapD = SnapDChoices[snapDIdx];

        // --- Header ---
        var hdr = new List<byte>(48);
        byte flags = (byte)(
            (mode & 3) |
            (bm.StackLeniency != 0.7f ? 4 : 0) |
            (keepConverts ? 8 : 0) |
            ((snapDIdx & 7) << 4) |
            (bm.IsRushCrafted ? 128 : 0));
        hdr.Add((byte)(bm.FormatVersion & 0xFF));
        hdr.Add(flags);
        BitPrimitives.WriteSingleLE(hdr, bm.DrainRate);
        BitPrimitives.WriteSingleLE(hdr, bm.CircleSize);
        BitPrimitives.WriteSingleLE(hdr, bm.OverallDifficulty);
        BitPrimitives.WriteSingleLE(hdr, bm.ApproachRate);
        double smUsed = bm.SliderMultiplier;
        BitPrimitives.WriteDoubleLE(hdr, bm.SliderMultiplier);
        if (keepConverts)
            BitPrimitives.WriteDoubleLE(hdr, bm.SliderTickRate);
        else
            BitPrimitives.WriteSingleLE(hdr, (float)bm.SliderTickRate);
        if ((flags & 4) != 0) BitPrimitives.WriteSingleLE(hdr, bm.StackLeniency);
        BitPrimitives.WriteUvar(hdr, (uint)nTp);
        BitPrimitives.WriteUvar(hdr, (uint)bm.HitObjects.Count);
        cols["hdr"] = hdr.ToArray();

        // --- Breaks (always kept so std LegacyScoreBaseMultiplier & converts match) ---
        if (bm.Breaks.Count > 0)
        {
            var brk = new List<byte>(bm.Breaks.Count * 6 + 4);
            BitPrimitives.WriteUvar(brk, (uint)bm.Breaks.Count);
            long prevEnd = 0;
            foreach (var br in bm.Breaks)
            {
                BitPrimitives.WriteSvar(brk, br.StartTime - prevEnd);
                BitPrimitives.WriteSvar(brk, br.EndTime - br.StartTime);
                prevEnd = br.EndTime;
            }
            cols["brk"] = brk.ToArray();
        }

        // ==================== MODE 3: MANIA ====================
        if (mode == 3)
        {
            var groups = new List<(int Time, List<ParsedHitObject> Ch)>();
            int idx = 0, no = bm.HitObjects.Count;
            while (idx < no)
            {
                int t = bm.HitObjects[idx].Time;
                var ch = new List<ParsedHitObject>(4);
                while (idx < no && bm.HitObjects[idx].Time == t) ch.Add(bm.HitObjects[idx++]);
                groups.Add((t, ch));
            }
            int[] segN = SplitByRed(groups.Select(g => g.Time), redList);
            var tDk = new long[groups.Count];
            var tEf = new byte[groups.Count];
            var tEv = new List<long>();
            var masks = new List<byte>(groups.Count);
            var hbits = new List<byte>(bm.HitObjects.Count);
            bool anyHold = false;
            var lnDk = new List<long>();
            var lnEf = new List<byte>();
            var lnEv = new List<long>();
            int gi = 0;
            for (int ri = 0; ri < segN.Length; ri++)
            {
                var (ro, rb) = redList[ri];
                long pk = 0;
                for (int c = 0; c < segN[ri]; c++)
                {
                    var (t, ch) = groups[gi];
                    long k = (long)Math.Round((t - ro) * snapD / rb);
                    int tpPred = (int)(ro + k * rb / snapD);
                    tDk[gi] = k - pk;
                    long err = t - tpPred;
                    if (err != 0) { tEf[gi] = 1; tEv.Add(err); }
                    pk = k;
                    gi++;

                    uint mask = 0, hmask = 0;
                    ch.Sort((a, b) => a.X.CompareTo(b.X));
                    foreach (var o in ch)
                    {
                        uint bit = 1u << o.X;
                        mask |= bit;
                        if (o.Kind == ObjectKind.Hold)
                        {
                            hmask |= bit;
                            anyHold = true;
                            long ek = (long)Math.Round((o.EndTime - ro) * snapD / rb);
                            int ep = (int)(ro + ek * rb / snapD);
                            lnDk.Add(ek - pk);
                            long le = o.EndTime - ep;
                            if (le != 0) { lnEf.Add(1); lnEv.Add(le); }
                            else lnEf.Add(0);
                        }
                    }
                    if (bm.KeyCount <= 8) masks.Add((byte)mask);
                    else BitPrimitives.WriteUvar(masks, mask);

                    // Emit 1 subset hold bit per active lane in ascending lane order!
                    uint tmp = mask;
                    while (tmp != 0)
                    {
                        uint lsb = tmp & (~tmp + 1);
                        hbits.Add((hmask & lsb) != 0 ? (byte)1 : (byte)0);
                        tmp ^= lsb;
                    }
                }
            }
            var segB = new List<byte>(segN.Length * 2 + 4);
            BitPrimitives.WriteUvar(segB, (uint)groups.Count);
            foreach (int sn in segN) BitPrimitives.WriteUvar(segB, (uint)sn);
            cols["seg_n"] = segB.ToArray();
            cols["t_dk"] = BitPrimitives.EncodeZz1(tDk);
            if (tEv.Count > 0) { cols["t_ef"] = BitPrimitives.PackBits(tEf); cols["t_ev"] = BitPrimitives.EncodeZz1(tEv.ToArray()); }
            cols["m_mask"] = masks.ToArray();
            if (anyHold)
            {
                cols["m_hbits"] = BitPrimitives.PackBits(hbits.ToArray());
                if (lnDk.Count > 0) cols["m_lndk"] = BitPrimitives.EncodeZz1(lnDk.ToArray());
                if (lnEv.Count > 0) { cols["m_lnef"] = BitPrimitives.PackBits(lnEf.ToArray()); cols["m_lnev"] = BitPrimitives.EncodeZz1(lnEv.ToArray()); }
            }
            return cols;
        }

        // ==================== MODE 1: TAIKO ====================
        if (mode == 1)
        {
            int nObj = bm.HitObjects.Count;
            int[] segN = SplitByRed(bm.HitObjects.Select(o => o.Time), redList);
            byte[] tkJ = new byte[nObj];
            var tkOv = new List<long>();
            byte[] tkEf = new byte[nObj];
            var tkEv = new List<long>();
            var tkDs = new List<byte>();
            int oi = 0;
            for (int ri = 0; ri < segN.Length; ri++)
            {
                var (ro, rb) = redList[ri];
                long pk = 0;
                for (int c = 0; c < segN[ri]; c++)
                {
                    var o = bm.HitObjects[oi];
                    long k = (long)Math.Round((o.Time - ro) * snapD / rb);
                    int tpPred = (int)(ro + k * rb / snapD);
                    long dk = k - pk;
                    pk = k;
                    long err = o.Time - tpPred;
                    if (err != 0) { tkEf[oi] = 1; tkEv.Add(err); }
                    if (o.Kind == ObjectKind.Circle)
                    {
                        int kt = ((o.HitSound & 10) != 0 ? 1 : 0) | ((o.HitSound & 4) != 0 ? 2 : 0);
                        if (dk >= 0 && dk < 60) tkJ[oi] = (byte)(kt * 60 + dk);
                        else { tkJ[oi] = (byte)(240 + kt); tkOv.Add(dk); }
                    }
                    else if (o.Kind == ObjectKind.Slider)
                    {
                        tkJ[oi] = (byte)((o.HitSound & 4) != 0 ? 246 : 244);
                        tkOv.Add(dk);
                        tkDs.Add((byte)Math.Min(255, o.Slides));
                        BitPrimitives.WriteDoubleLE(tkDs, o.Length);
                        if (o.Slides >= 255) BitPrimitives.WriteUvar(tkDs, (uint)o.Slides);
                    }
                    else
                    {
                        tkJ[oi] = 245;
                        tkOv.Add(dk);
                        BitPrimitives.WriteSvar(tkDs, o.EndTime - o.Time);
                    }
                    oi++;
                }
            }
            var segB = new List<byte>(segN.Length * 2 + 2);
            foreach (int sn in segN) BitPrimitives.WriteUvar(segB, (uint)sn);
            cols["seg_n"] = segB.ToArray();
            cols["tk_j"] = tkJ;
            if (tkOv.Count > 0) cols["tk_ov"] = BitPrimitives.EncodeZz1(tkOv.ToArray());
            if (tkEv.Count > 0) { cols["tk_ef"] = BitPrimitives.PackBits(tkEf); cols["tk_ev"] = BitPrimitives.EncodeZz1(tkEv.ToArray()); }
            if (tkDs.Count > 0) cols["tk_ds"] = tkDs.ToArray();
            if (keepConverts && EncodeNewCombo(bm.HitObjects) is { } nc1) cols["nc"] = nc1;
            return cols;
        }

        // ==================== MODE 2: CATCH ====================
        if (mode == 2)
        {
            int nObj = bm.HitObjects.Count;
            int[] segN = SplitByRed(bm.HitObjects.Select(o => o.Time), redList);
            long[] tDk = new long[nObj];
            byte[] tEf = new byte[nObj];
            var tEv = new List<long>();
            byte[] kinds = new byte[nObj];
            var cxDx = new List<int>();
            var slCt = new List<byte>();
            var slNp = new List<byte>();
            var slRed = new List<byte>();
            var slAdx = new List<int>();
            var slAdy = new List<int>();
            var slSl = new List<byte>();
            var slLt = new List<byte>();
            var slLk = new List<byte>();
            var slLf = new List<byte>();
            var spDur = new List<long>();
            var lenLru = new List<long>(32);

            int px = 0, gti = 0, oi = 0;
            double greenSv = 1.0;
            for (int ri = 0; ri < segN.Length; ri++)
            {
                var (ro, rb) = redList[ri];
                long pk = 0;
                for (int c = 0; c < segN[ri]; c++)
                {
                    var o = bm.HitObjects[oi];
                    while (gti < decTps.Length && decTps[gti].Offset <= o.Time + 0.01)
                    {
                        var tpItem = decTps[gti++];
                        greenSv = tpItem.Uninherited ? 1.0 : (-100.0 / Math.Clamp(tpItem.BeatLength, -1000.0, -10.0));
                    }
                    long k = (long)Math.Round((o.Time - ro) * snapD / rb);
                    int tpPred = (int)(ro + k * rb / snapD);
                    tDk[oi] = k - pk;
                    long err = o.Time - tpPred;
                    if (err != 0) { tEf[oi] = 1; tEv.Add(err); }
                    pk = k;
                    kinds[oi] = (byte)o.Kind;
                    int yObj = 192;
                    if (o.Kind is ObjectKind.Circle or ObjectKind.Slider)
                    {
                        cxDx.Add(o.X - px);
                        px = o.X;
                        yObj = o.Y;
                    }
                    if (o.Kind == ObjectKind.Slider)
                    {
                        var pts = o.Points!;
                        if (o.CurveType == (byte)'P' && pts.Length == 2) slCt.Add(0);
                        else if (o.CurveType == (byte)'L' && pts.Length == 1) slCt.Add(1);
                        else
                        {
                            byte code = o.CurveType switch { (byte)'P' => 2, (byte)'L' => 3, (byte)'B' => 4, _ => 5 };
                            slCt.Add(code);
                            BitPrimitives.WriteUvar(slNp, (uint)pts.Length);
                        }
                        int ax = px, ay = yObj, adx = 0, ady = 0;
                        bool isB = o.CurveType == (byte)'B';
                        foreach (var np in pts)
                        {
                            int ndx = np.X - ax, ndy = np.Y - ay;
                            if (isB)
                            {
                                if (ndx == 0 && ndy == 0) { slRed.Add(1); adx = 0; ady = 0; continue; }
                                slRed.Add(0);
                            }
                            slAdx.Add(ndx - adx); slAdy.Add(ndy - ady);
                            adx = ndx; ady = ndy; ax = np.X; ay = np.Y;
                        }
                        if (o.Slides < 255) slSl.Add((byte)o.Slides);
                        else { slSl.Add(255); BitPrimitives.WriteUvar(slLk, (uint)o.Slides); }
                        EncodeSliderLength(o.Length, smUsed, greenSv, snap1e4, keepConverts, lenLru, slLt, slLk, slLf);
                    }
                    else if (o.Kind == ObjectKind.Spinner) spDur.Add(o.EndTime - o.Time);
                    oi++;
                }
            }
            var segB = new List<byte>(segN.Length * 2 + 2);
            foreach (int sn in segN) BitPrimitives.WriteUvar(segB, (uint)sn);
            cols["seg_n"] = segB.ToArray();
            cols["t_dk"] = BitPrimitives.EncodeZz1(tDk);
            if (tEv.Count > 0) { cols["t_ef"] = BitPrimitives.PackBits(tEf); cols["t_ev"] = BitPrimitives.EncodeZz1(tEv.ToArray()); }
            cols["kinds"] = kinds;
            if (cxDx.Count > 0) cols["cx"] = BitPrimitives.EncodeZz2(cxDx.ToArray());
            if (slCt.Count > 0)
            {
                cols["sl_ct"] = slCt.ToArray();
                if (slNp.Count > 0) cols["sl_np"] = slNp.ToArray();
                if (slRed.Count > 0) cols["sl_red"] = BitPrimitives.PackBits(slRed.ToArray());
                if (slAdx.Count > 0)
                {
                    BitPrimitives.SplitCf2(slAdx.ToArray(), slAdy.ToArray(), out var lo, out var cx, out var cy);
                    cols["sl_lo"] = lo; cols["sl_ax"] = cx; cols["sl_ay"] = cy;
                }
                cols["sl_sl"] = slSl.ToArray();
                cols["sl_lt"] = slLt.ToArray();
                if (slLk.Count > 0) cols["sl_lk"] = slLk.ToArray();
                if (slLf.Count > 0) cols["sl_lf"] = slLf.ToArray();
            }
            if (spDur.Count > 0)
            {
                var spB = new List<byte>(spDur.Count * 3 + 2);
                BitPrimitives.WriteUvar(spB, (uint)spDur.Count);
                foreach (long d in spDur) BitPrimitives.WriteSvar(spB, d);
                cols["sp"] = spB.ToArray();
            }
            if (keepConverts && EncodeNewCombo(bm.HitObjects) is { } nc2) cols["nc"] = nc2;
            return cols;
        }

        // ==================== MODE 0: STD (Timing + Slider Tags/Slides + Geometry ALL in CABAC!) ====================
        {
            int nObj = bm.HitObjects.Count;
            int[] segN = SplitByRed(bm.HitObjects.Select(o => o.Time), redList);
            var slLt = new List<byte>();
            var slLk = new List<byte>();
            var slLf = new List<byte>();
            var spDur = new List<long>();
            var slSlidesList = new List<int>();
            var slLensList = new List<double>();
            var spDursList = new List<int>();
            var lenLru = new List<long>(32);

            int gti = 0, oi = 0;
            double greenSv = 1.0;
            for (int ri = 0; ri < segN.Length; ri++)
            {
                for (int c = 0; c < segN[ri]; c++)
                {
                    var o = bm.HitObjects[oi];
                    while (gti < decTps.Length && decTps[gti].Offset <= o.Time + 0.01)
                    {
                        var tpItem = decTps[gti++];
                        greenSv = tpItem.Uninherited ? 1.0 : (-100.0 / Math.Clamp(tpItem.BeatLength, -1000.0, -10.0));
                    }
                    if (o.Kind == ObjectKind.Slider)
                    {
                        double encLen = EncodeSliderLength(o.Length, smUsed, greenSv, snap1e4, keepConverts, lenLru, slLt, slLk, slLf);
                        slSlidesList.Add(o.Slides);
                        slLensList.Add(encLen);
                    }
                    else if (o.Kind == ObjectKind.Spinner)
                    {
                        int dur = o.EndTime - o.Time;
                        spDur.Add(dur);
                        spDursList.Add(dur);
                    }
                    oi++;
                }
            }
            var segB = new List<byte>(segN.Length * 2 + 2);
            foreach (int sn in segN) BitPrimitives.WriteUvar(segB, (uint)sn);
            cols["seg_n"] = segB.ToArray();
            if (slLk.Count > 0) cols["sl_lk"] = slLk.ToArray();
            if (slLf.Count > 0) cols["sl_lf"] = slLf.ToArray();
            if (spDur.Count > 0)
            {
                var spB = new List<byte>(spDur.Count * 3 + 2);
                BitPrimitives.WriteUvar(spB, (uint)spDur.Count);
                foreach (long d in spDur) BitPrimitives.WriteSvar(spB, d);
                cols["sp"] = spB.ToArray();
            }

            var prep = new StdPrep(bm, decTps, redList.ToArray(), segN, snapD, smUsed,
                slSlidesList.ToArray(), slLt.ToArray(), slLensList.ToArray(), spDursList.ToArray(), keepConverts);
            stdPrep = prep;
            if (perMapPrior != null)
            {
                cols["std_cabac"] = StdCabacState.EncodeIndependent(prep, perMapPrior);
            }
            if (keepConverts && EncodeNewCombo(bm.HitObjects) is { } nc0) cols["nc"] = nc0;
            return cols;
        }
    }

    private static void PromoteLength(List<long> lru, int rank, long bits)
    {
        if (rank == 0) return;
        var values = CollectionsMarshal.AsSpan(lru);
        values[..rank].CopyTo(values[1..]);
        values[0] = bits;
    }

    private static double EncodeSliderLength(
        double length, double smUsed, double greenSv, bool snap1e4, bool keepConverts,
        List<long> lru, List<byte> slLt, List<byte> slLk, List<byte> slLf)
    {
        long lb = BitConverter.DoubleToInt64Bits(length);
        int hit = lru.IndexOf(lb);
        if (hit >= 0)
        {
            slLt.Add((byte)hit); // 0..31
            PromoteLength(lru, hit, lb);
            return BitConverter.Int64BitsToDouble(lb);
        }

        double encLen;
        if (length == Math.Truncate(length) && length >= 0 && length < 100000 &&
            (!keepConverts || BitConverter.DoubleToInt64Bits((double)(long)length) == lb))
        {
            slLt.Add(32);
            BitPrimitives.WriteUvar(slLk, (uint)(long)length);
            encLen = (long)length;
        }
        else
        {
            double denom = smUsed * 100.0 * greenSv;
            double beats = denom > 0 ? length / denom : 1e9;
            bool matched = false;
            encLen = length;
            if (Math.Abs(beats) < 1e6)
            {
                for (int di = 0; di < LenSnapDivisors.Length; di++)
                {
                    int d = LenSnapDivisors[di];
                    long ks = (long)Math.Round(beats * d);
                    if (ks < 0) continue;
                    double cand = (ks / (double)d) * denom;
                    if (snap1e4)
                    {
                        if (Math.Abs(length - cand) < 1e-4)
                        {
                            slLt.Add((byte)(33 + di));
                            BitPrimitives.WriteUvar(slLk, (uint)ks);
                            encLen = cand;
                            matched = true;
                            break;
                        }
                    }
                    else
                    {
                        if (BitConverter.DoubleToInt64Bits(cand) == lb)
                        {
                            slLt.Add((byte)(33 + di));
                            BitPrimitives.WriteUvar(slLk, (uint)ks);
                            encLen = cand;
                            matched = true;
                            break;
                        }
                        double c32 = (float)cand;
                        if (BitConverter.DoubleToInt64Bits(c32) == lb)
                        {
                            slLt.Add((byte)(41 + di));
                            BitPrimitives.WriteUvar(slLk, (uint)ks);
                            encLen = c32;
                            matched = true;
                            break;
                        }
                    }
                }
            }
            if (!matched)
            {
                slLt.Add(49);
                BitPrimitives.WriteDoubleLE(slLf, length);
                encLen = length;
            }
        }
        long encBits = BitConverter.DoubleToInt64Bits(encLen);
        int dup = lru.IndexOf(encBits);
        if (dup >= 0) lru.RemoveAt(dup);
        lru.Insert(0, encBits);
        if (lru.Count > 32) lru.RemoveAt(32);
        return encLen;
    }

    private static double DecodeSliderLength(
        byte tag, double smUsed, double greenSv, List<long> lru,
        ReadOnlySpan<byte> slLk, ref int lkPos, ReadOnlySpan<byte> slLf, ref int lfPos)
    {
        if (tag < 32)
        {
            long lb = lru[tag];
            PromoteLength(lru, tag, lb);
            return BitConverter.Int64BitsToDouble(lb);
        }
        double val;
        if (tag == 32)
        {
            val = BitPrimitives.ReadUvar(slLk, ref lkPos);
        }
        else if (tag >= 33 && tag <= 40)
        {
            uint ks = BitPrimitives.ReadUvar(slLk, ref lkPos);
            val = (ks / (double)LenSnapDivisors[tag - 33]) * (smUsed * 100.0 * greenSv);
        }
        else if (tag >= 41 && tag <= 48)
        {
            uint ks = BitPrimitives.ReadUvar(slLk, ref lkPos);
            val = (float)((ks / (double)LenSnapDivisors[tag - 41]) * (smUsed * 100.0 * greenSv));
        }
        else
        {
            val = BinaryPrimitives.ReadDoubleLittleEndian(slLf[lfPos..]);
            lfPos += 8;
        }
        long bits = BitConverter.DoubleToInt64Bits(val);
        int dup = lru.IndexOf(bits);
        if (dup >= 0) lru.RemoveAt(dup);
        lru.Insert(0, bits);
        if (lru.Count > 32) lru.RemoveAt(32);
        return val;
    }

    private static int[] SplitByRed(IEnumerable<int> times, List<(double Off, double Bl)> redList)
    {
        int[] counts = new int[redList.Count];
        int ri = 0, nr = redList.Count;
        foreach (int t in times)
        {
            while (ri + 1 < nr && redList[ri + 1].Off <= t + 0.01) ri++;
            counts[ri]++;
        }
        return counts;
    }

    // ==================== FULL DECODER ====================

    public static DecodedBeatmap Decode(Dictionary<string, byte[]> cols, CabacPrior? prior = null)
    {
        ReadOnlySpan<byte> hdr = cols["hdr"];
        int ver = hdr[0];
        byte flags = hdr[1];
        int mode = flags & 3;
        bool hasSl = (flags & 4) != 0;
        bool keepConverts = (flags & 8) != 0;
        int snapD = SnapDChoices[(flags >> 4) & 7];
        bool isRushCrafted = (flags & 128) != 0;
        int pos = 2;
        float hp = BinaryPrimitives.ReadSingleLittleEndian(hdr[pos..]); pos += 4;
        float cs = BinaryPrimitives.ReadSingleLittleEndian(hdr[pos..]); pos += 4;
        float od = BinaryPrimitives.ReadSingleLittleEndian(hdr[pos..]); pos += 4;
        float ar = BinaryPrimitives.ReadSingleLittleEndian(hdr[pos..]); pos += 4;
        double sm = BinaryPrimitives.ReadDoubleLittleEndian(hdr[pos..]); pos += 8;
        double st;
        if (keepConverts)
        {
            st = BinaryPrimitives.ReadDoubleLittleEndian(hdr[pos..]); pos += 8;
        }
        else
        {
            st = BinaryPrimitives.ReadSingleLittleEndian(hdr[pos..]); pos += 4;
        }
        float stackLen = 0.7f;
        if (hasSl) { stackLen = BinaryPrimitives.ReadSingleLittleEndian(hdr[pos..]); pos += 4; }
        int nTp = (int)BitPrimitives.ReadUvar(hdr, ref pos);
        int nObj = (int)BitPrimitives.ReadUvar(hdr, ref pos);
        int kKeys = (mode == 3 && cs > 0) ? Math.Max(1, (int)Math.Round(cs)) : 4;

        var bm = new DecodedBeatmap
        {
            FormatVersion = ver, Mode = mode, KeepConverts = keepConverts, IsRushCrafted = isRushCrafted,
            StackLeniency = stackLen,
            DrainRate = hp, CircleSize = cs, OverallDifficulty = od, ApproachRate = ar,
            SliderMultiplier = sm, SliderTickRate = st,
        };

        if (cols.TryGetValue("brk", out byte[]? brkBuf))
        {
            int bp = 0, nb = (int)BitPrimitives.ReadUvar(brkBuf, ref bp);
            long prevEnd = 0;
            for (int i = 0; i < nb; i++)
            {
                long s = prevEnd + BitPrimitives.ReadSvar(brkBuf, ref bp);
                long e = s + BitPrimitives.ReadSvar(brkBuf, ref bp);
                bm.Breaks.Add(new BreakPeriod((int)s, (int)e));
                prevEnd = e;
            }
        }

        // Decode split Red/Green TimingPoints in exact original order
        var redList = new List<(double Off, double Bl)>();
        if (nTp > 0)
        {
            byte[] tpR = cols["tp_r"];
            byte[]? tpK = cols.GetValueOrDefault("tp_k");
            int nRed = 0;
            for (int i = 0; i < nTp; i++) if (BitPrimitives.GetBit(tpR, i)) nRed++;
            int nGrn = nTp - nRed;

            // Decode all Red TPs
            var redsDec = new DecodedTimingPoint[nRed];
            if (nRed > 0)
            {
                byte[]? rOffF = cols.GetValueOrDefault("r_off_f");
                int nIntR = 0;
                for (int i = 0; i < nRed; i++) if (rOffF == null || !BitPrimitives.GetBit(rOffF, i)) nIntR++;
                long[] rOffD = nIntR > 0 ? BitPrimitives.DecodeZz1(cols["r_off_d"], nIntR) : [];
                byte[] rOffFl = cols.GetValueOrDefault("r_off_fl", []);
                byte[]? rMf = cols.GetValueOrDefault("r_mf");
                byte[] rM = cols.GetValueOrDefault("r_m", []);
                byte[] rBlT = cols["r_bl_t"];
                byte[] rBlI = cols.GetValueOrDefault("r_bl_i", []);
                byte[] rBlF = cols.GetValueOrDefault("r_bl_f", []);
                int di = 0, fi = 0, mi = 0, bip = 0, bfp = 0;
                long prevOff = 0;
                for (int i = 0; i < nRed; i++)
                {
                    double off;
                    if (rOffF != null && BitPrimitives.GetBit(rOffF, i))
                    {
                        off = BinaryPrimitives.ReadDoubleLittleEndian(rOffFl.AsSpan(fi)); fi += 8;
                    }
                    else { prevOff += rOffD[di++]; off = prevOff; }
                    int meter = (rMf != null && BitPrimitives.GetBit(rMf, i)) ? (int)BitPrimitives.ReadUvar(rM, ref mi) : 4;
                    double bl = rBlT[i] switch
                    {
                        0 => BitPrimitives.ReadSvar(rBlI, ref bip),
                        1 => 60000.0 / (BitPrimitives.ReadSvar(rBlI, ref bip) / 10.0),
                        _ => ReadDoubleAdvance(rBlF, ref bfp),
                    };
                    redsDec[i] = new DecodedTimingPoint(off, bl, meter, true, false);
                    redList.Add((off, bl));
                }
            }
            if (redList.Count == 0) redList.Add((0.0, 500.0));

            // Decode all Green TPs using g_seg (exact segment count per redline!)
            var grnsDec = new DecodedTimingPoint[nGrn];
            if (nGrn > 0)
            {
                byte[] gSegBuf = cols["g_seg"];
                int gsp = 0;
                int[] gSegCounts = new int[redList.Count];
                for (int r = 0; r < redList.Count; r++) gSegCounts[r] = (int)BitPrimitives.ReadUvar(gSegBuf, ref gsp);

                byte[] gEf = cols["g_ef"];
                int nGInt = 0, nGErr = 0;
                for (int i = 0; i < nGrn; i++)
                {
                    if (gEf[i] != 2) nGInt++;
                    if (gEf[i] == 1) nGErr++;
                }
                long[] gDk = nGInt > 0 ? BitPrimitives.DecodeZz1(cols["g_dk"], nGInt) : [];
                long[] gEv = nGErr > 0 ? BitPrimitives.DecodeZz1(cols["g_ev"], nGErr) : [];
                byte[] gOf = cols.GetValueOrDefault("g_of", []);
                byte[] gBlT = cols["g_bl_t"];
                byte[] gBlI = cols.GetValueOrDefault("g_bl_i", []);
                byte[] gBlF = cols.GetValueOrDefault("g_bl_f", []);
                int gi = 0, dki = 0, evi = 0, ofi = 0, bip = 0, bfp = 0;
                var blLru = new List<long>(16);

                for (int r = 0; r < redList.Count; r++)
                {
                    var (ro, rb) = redList[r];
                    long pk = 0;
                    for (int c = 0; c < gSegCounts[r]; c++)
                    {
                        double off;
                        byte ef = gEf[gi];
                        if (ef == 2)
                        {
                            off = BinaryPrimitives.ReadDoubleLittleEndian(gOf.AsSpan(ofi));
                            ofi += 8;
                        }
                        else
                        {
                            pk += gDk[dki++];
                            int pred = (int)(ro + pk * rb / 4.0);
                            off = pred + (ef == 1 ? gEv[evi++] : 0);
                        }
                        byte bt = gBlT[gi];
                        double bl;
                        if (bt == 0)
                        {
                            bl = -100.0;
                        }
                        else if (bt >= 1 && bt <= 16)
                        {
                            int li = bt - 1;
                            long lb = blLru[li];
                            blLru.RemoveAt(li);
                            blLru.Insert(0, lb);
                            bl = BitConverter.Int64BitsToDouble(lb);
                        }
                        else
                        {
                            bl = bt switch
                            {
                                17 => BitPrimitives.ReadSvar(gBlI, ref bip),
                                18 => -100.0 / (BitPrimitives.ReadSvar(gBlI, ref bip) / 100.0),
                                _ => ReadDoubleAdvance(gBlF, ref bfp),
                            };
                            long lb = BitConverter.DoubleToInt64Bits(bl);
                            int dup = blLru.IndexOf(lb);
                            if (dup >= 0) blLru.RemoveAt(dup);
                            blLru.Insert(0, lb);
                            if (blLru.Count > 16) blLru.RemoveAt(16);
                        }
                        grnsDec[gi++] = new DecodedTimingPoint(off, bl, 4, false, false);
                    }
                }
            }

            // Merge back in exact original TP order with Kiai flags
            bm.TimingPoints.Capacity = nTp;
            int riMerge = 0, giMerge = 0;
            for (int i = 0; i < nTp; i++)
            {
                bool kiai = tpK != null && BitPrimitives.GetBit(tpK, i);
                if (BitPrimitives.GetBit(tpR, i))
                {
                    var d = redsDec[riMerge++];
                    bm.TimingPoints.Add(d with { Kiai = kiai });
                }
                else
                {
                    var d = grnsDec[giMerge++];
                    bm.TimingPoints.Add(d with { Kiai = kiai });
                }
            }
        }
        else
        {
            redList.Add((0.0, 500.0));
        }

        // ==================== MODE 3: MANIA ====================
        if (mode == 3)
        {
            byte[] segBuf = cols["seg_n"];
            int sp = 0;
            int nGrp = (int)BitPrimitives.ReadUvar(segBuf, ref sp);
            int[] segN = new int[redList.Count];
            for (int i = 0; i < segN.Length; i++) segN[i] = (int)BitPrimitives.ReadUvar(segBuf, ref sp);
            long[] tDk = BitPrimitives.DecodeZz1(cols["t_dk"], nGrp);
            byte[]? tEf = cols.GetValueOrDefault("t_ef");
            int nTErr = 0;
            if (tEf != null) for (int i = 0; i < nGrp; i++) if (BitPrimitives.GetBit(tEf, i)) nTErr++;
            long[]? tEv = nTErr > 0 ? BitPrimitives.DecodeZz1(cols["t_ev"], nTErr) : null;

            byte[] maskB = cols["m_mask"];
            byte[]? hbitsB = cols.GetValueOrDefault("m_hbits");
            uint[] masks = new uint[nGrp];
            uint[] hmasks = new uint[nGrp];
            int mp = 0, hbitPos = 0, nHolds = 0;
            for (int i = 0; i < nGrp; i++)
            {
                uint mk = kKeys <= 8 ? maskB[i] : BitPrimitives.ReadUvar(maskB, ref mp);
                masks[i] = mk;
                if (hbitsB != null)
                {
                    uint hm = 0, tmp = mk;
                    while (tmp != 0)
                    {
                        uint lsb = tmp & (~tmp + 1);
                        if (BitPrimitives.GetBit(hbitsB, hbitPos++)) { hm |= lsb; nHolds++; }
                        tmp ^= lsb;
                    }
                    hmasks[i] = hm;
                }
            }
            long[]? lnDk = (nHolds > 0 && cols.TryGetValue("m_lndk", out var ldb)) ? BitPrimitives.DecodeZz1(ldb, nHolds) : null;
            byte[]? lnEf = cols.GetValueOrDefault("m_lnef");
            int nLnErr = 0;
            if (lnEf != null) for (int i = 0; i < nHolds; i++) if (BitPrimitives.GetBit(lnEf, i)) nLnErr++;
            long[]? lnEv = nLnErr > 0 ? BitPrimitives.DecodeZz1(cols["m_lnev"], nLnErr) : null;

            bm.HitObjects.Capacity = nObj;
            int gi = 0, tei = 0, hi = 0, lei = 0;
            for (int ri = 0; ri < segN.Length; ri++)
            {
                var (ro, rb) = redList[ri];
                long pk = 0;
                for (int c = 0; c < segN[ri]; c++)
                {
                    pk += tDk[gi];
                    int t = (int)(ro + pk * rb / snapD) + (tEf != null && BitPrimitives.GetBit(tEf, gi) ? (int)tEv![tei++] : 0);
                    uint mk = masks[gi], hm = hmasks[gi];
                    gi++;
                    uint tmp = mk;
                    while (tmp != 0)
                    {
                        uint lsb = tmp & (~tmp + 1);
                        int col = BitOperations.TrailingZeroCount(lsb);
                        tmp ^= lsb;
                        if ((hm & lsb) != 0)
                        {
                            long ek = pk + lnDk![hi];
                            int et = (int)(ro + ek * rb / snapD) + (lnEf != null && BitPrimitives.GetBit(lnEf, hi) ? (int)lnEv![lei++] : 0);
                            hi++;
                            bm.HitObjects.Add(new DecodedHitObject { Kind = ObjectKind.Hold, Time = t, X = col, EndTime = et });
                        }
                        else
                        {
                            bm.HitObjects.Add(new DecodedHitObject { Kind = ObjectKind.Circle, Time = t, X = col });
                        }
                    }
                }
            }
            return bm;
        }

        // ==================== MODE 1: TAIKO ====================
        if (mode == 1)
        {
            byte[] segBuf = cols["seg_n"];
            int sp = 0;
            int[] segN = new int[redList.Count];
            for (int i = 0; i < segN.Length; i++) segN[i] = (int)BitPrimitives.ReadUvar(segBuf, ref sp);
            byte[] tkJ = cols["tk_j"];
            int nOv = 0;
            foreach (byte v in tkJ) if (v >= 240) nOv++;
            long[] tkOv = nOv > 0 ? BitPrimitives.DecodeZz1(cols["tk_ov"], nOv) : [];
            byte[]? tkEf = cols.GetValueOrDefault("tk_ef");
            int nErr = 0;
            if (tkEf != null) for (int i = 0; i < nObj; i++) if (BitPrimitives.GetBit(tkEf, i)) nErr++;
            long[]? tkEv = nErr > 0 ? BitPrimitives.DecodeZz1(cols["tk_ev"], nErr) : null;
            byte[] tkDs = cols.GetValueOrDefault("tk_ds", []);

            bm.HitObjects.Capacity = nObj;
            int oi = 0, ovi = 0, evi = 0, dsp = 0;
            for (int ri = 0; ri < segN.Length; ri++)
            {
                var (ro, rb) = redList[ri];
                long pk = 0;
                for (int c = 0; c < segN[ri]; c++)
                {
                    byte j = tkJ[oi];
                    long dk = j < 240 ? (j % 60) : tkOv[ovi++];
                    pk += dk;
                    int t = (int)(ro + pk * rb / snapD) + (tkEf != null && BitPrimitives.GetBit(tkEf, oi) ? (int)tkEv![evi++] : 0);
                    oi++;
                    if (j < 244)
                    {
                        byte tf = j < 240 ? (byte)(j / 60) : (byte)(j - 240);
                        bm.HitObjects.Add(new DecodedHitObject { Kind = ObjectKind.Circle, Time = t, TaikoFlags = tf });
                    }
                    else if (j == 244 || j == 246)
                    {
                        int sl = tkDs[dsp++];
                        double len = BinaryPrimitives.ReadDoubleLittleEndian(tkDs.AsSpan(dsp)); dsp += 8;
                        if (sl == 255) sl = (int)BitPrimitives.ReadUvar(tkDs, ref dsp);
                        bm.HitObjects.Add(new DecodedHitObject { Kind = ObjectKind.Slider, Time = t, TaikoFlags = (byte)(j == 246 ? 2 : 0), Slides = sl, Length = len });
                    }
                    else
                    {
                        long dur = BitPrimitives.ReadSvar(tkDs, ref dsp);
                        bm.HitObjects.Add(new DecodedHitObject { Kind = ObjectKind.Spinner, Time = t, EndTime = (int)(t + dur) });
                    }
                }
            }
            ApplyNewCombo(bm, cols);
            return bm;
        }

        // ==================== MODE 2: CATCH ====================
        if (mode == 2)
        {
            byte[] segBuf = cols["seg_n"];
            int sp = 0;
            int[] segN = new int[redList.Count];
            for (int i = 0; i < segN.Length; i++) segN[i] = (int)BitPrimitives.ReadUvar(segBuf, ref sp);
            long[] tDk = BitPrimitives.DecodeZz1(cols["t_dk"], nObj);
            byte[]? tEf = cols.GetValueOrDefault("t_ef");
            int nErr = 0;
            if (tEf != null) for (int i = 0; i < nObj; i++) if (BitPrimitives.GetBit(tEf, i)) nErr++;
            long[]? tEv = nErr > 0 ? BitPrimitives.DecodeZz1(cols["t_ev"], nErr) : null;
            byte[] kinds = cols["kinds"];

            int nCx = 0, nSl = 0, nSp = 0;
            foreach (byte kv in kinds)
            {
                if (kv == 0 || kv == 1) nCx++;
                if (kv == 1) nSl++;
                else if (kv == 2) nSp++;
            }
            int[] cxDx = nCx > 0 ? BitPrimitives.DecodeZz2(cols["cx"], nCx) : [];
            int[] spDur = nSp > 0 ? DecodeSpDurs(cols["sp"]) : [];

            byte[] slCt = cols.GetValueOrDefault("sl_ct", []);
            byte[] slNp = cols.GetValueOrDefault("sl_np", []);
            byte[] slRed = cols.GetValueOrDefault("sl_red", []);
            byte[] slSl = cols.GetValueOrDefault("sl_sl", []);
            byte[] slLt = cols.GetValueOrDefault("sl_lt", []);
            byte[] slLk = cols.GetValueOrDefault("sl_lk", []);
            byte[] slLf = cols.GetValueOrDefault("sl_lf", []);

            int[] slPtsCnt = new int[nSl];
            int npPos = 0, redBitPos = 0, nNonRed = 0;
            for (int s = 0; s < nSl; s++)
            {
                byte code = slCt[s];
                int np = code == 0 ? 2 : (code == 1 ? 1 : (int)BitPrimitives.ReadUvar(slNp, ref npPos));
                slPtsCnt[s] = np;
                if (code == 4)
                {
                    for (int q = 0; q < np; q++)
                        if (!BitPrimitives.GetBit(slRed, redBitPos++)) nNonRed++;
                }
                else nNonRed += np;
            }
            int[] slAdx = [], slAdy = [];
            if (nNonRed > 0)
                BitPrimitives.JoinCf2(cols["sl_lo"], cols["sl_ax"], cols["sl_ay"], nNonRed, out slAdx, out slAdy);

            bm.HitObjects.Capacity = nObj;
            int oi = 0, evi = 0, cxi = 0, sli = 0, spi = 0, ai = 0, rbPos = 0, lkp = 0, lfp = 0, gti = 0, px = 0;
            double greenSv = 1.0;
            var lenLru = new List<long>(32);

            for (int ri = 0; ri < segN.Length; ri++)
            {
                var (ro, rb) = redList[ri];
                long pk = 0;
                for (int c = 0; c < segN[ri]; c++)
                {
                    pk += tDk[oi];
                    int t = (int)(ro + pk * rb / snapD) + (tEf != null && BitPrimitives.GetBit(tEf, oi) ? (int)tEv![evi++] : 0);
                    while (gti < bm.TimingPoints.Count && bm.TimingPoints[gti].Offset <= t + 0.01)
                    {
                        var tpItem = bm.TimingPoints[gti++];
                        greenSv = tpItem.Uninherited ? 1.0 : (-100.0 / Math.Clamp(tpItem.BeatLength, -1000.0, -10.0));
                    }
                    byte kv = kinds[oi++];
                    if (kv == 0)
                    {
                        px += cxDx[cxi++];
                        bm.HitObjects.Add(new DecodedHitObject { Kind = ObjectKind.Circle, Time = t, X = px });
                    }
                    else if (kv == 1)
                    {
                        px += cxDx[cxi++];
                        byte code = slCt[sli];
                        byte ct = CtMap[code];
                        int np = slPtsCnt[sli];
                        var pts = new PointI[np];
                        int ax = px, ay = 0, adx = 0, ady = 0;
                        bool isB = code == 4;
                        for (int q = 0; q < np; q++)
                        {
                            if (isB && BitPrimitives.GetBit(slRed, rbPos++))
                            {
                                pts[q] = new PointI(ax, ay);
                                adx = 0; ady = 0;
                                continue;
                            }
                            adx += slAdx[ai]; ady += slAdy[ai]; ai++;
                            ax += adx; ay += ady;
                            pts[q] = new PointI(ax, ay);
                        }
                        int slides = slSl[sli];
                        if (slides == 255) slides = (int)BitPrimitives.ReadUvar(slLk, ref lkp);
                        double len = DecodeSliderLength(slLt[sli], sm, greenSv, lenLru, slLk, ref lkp, slLf, ref lfp);
                        sli++;
                        bm.HitObjects.Add(new DecodedHitObject
                        {
                            Kind = ObjectKind.Slider, Time = t, X = px, CurveType = ct, Points = pts, Slides = slides, Length = len,
                        });
                    }
                    else
                    {
                        long dur = spDur[spi++];
                        bm.HitObjects.Add(new DecodedHitObject { Kind = ObjectKind.Spinner, Time = t, X = 256, Y = 192, EndTime = (int)(t + dur) });
                    }
                }
            }
            ApplyNewCombo(bm, cols);
            return bm;
        }

        // ==================== MODE 0: STD (Decode timing + lengths + geometry in ONE CABAC pass!) ====================
        {
            byte[] segBuf = cols["seg_n"];
            int sp = 0;
            int[] segN = new int[redList.Count];
            for (int i = 0; i < segN.Length; i++) segN[i] = (int)BitPrimitives.ReadUvar(segBuf, ref sp);

            byte[] slLk = cols.GetValueOrDefault("sl_lk", []);
            byte[] slLf = cols.GetValueOrDefault("sl_lf", []);
            int[] spDurs = cols.TryGetValue("sp", out var spBuf) ? DecodeSpDurs(spBuf) : [];

            var cabState = StdCabacState.RentIndependent(prior ?? new CabacPrior());
            var dec = new BinaryRangeDecoder(cols["std_cabac"]);
            cabState.DecodeMapFull(bm, nObj, segN, redList.ToArray(), snapD, slLk, slLf, spDurs, sm, keepConverts, -1, ref dec, false);
            cabState.ReleaseIndependent();
            ApplyNewCombo(bm, cols);
            return bm;
        }
    }

    internal static byte[]? EncodeNewCombo(List<ParsedHitObject> objs)
    {
        int n = objs.Count;
        if (n == 0) return null;
        bool any = false;
        byte[] flags = new byte[n];
        for (int i = 0; i < n; i++)
        {
            if ((objs[i].TypeFlags & 4) != 0)
            {
                flags[i] = 1;
                any = true;
            }
        }
        return any ? BitPrimitives.PackBits(flags) : null;
    }

    internal static void ApplyNewCombo(DecodedBeatmap bm, Dictionary<string, byte[]> cols)
    {
        if (!cols.TryGetValue("nc", out byte[]? ncBuf)) return;
        int n = bm.HitObjects.Count;
        for (int i = 0; i < n; i++)
            bm.HitObjects[i].NewCombo = BitPrimitives.GetBit(ncBuf, i);
    }

    public static double Verify(ParsedBeatmap orig, DecodedBeatmap dec, bool snap1e4 = false, bool keepConverts = false)
    {
        if (dec.FormatVersion != (orig.FormatVersion & 0xFF)) throw new InvalidDataException($"ver mismatch {orig.BeatmapId}");
        if (dec.Mode != orig.Mode) throw new InvalidDataException($"mode mismatch {orig.BeatmapId}");
        if (dec.IsRushCrafted != orig.IsRushCrafted) throw new InvalidDataException($"crafted tag mismatch {orig.BeatmapId}");
        if (MathF.Abs(dec.StackLeniency - orig.StackLeniency) > 1e-6f) throw new InvalidDataException($"stackLen mismatch {orig.BeatmapId}");
        if (BitConverter.SingleToInt32Bits(dec.DrainRate) != BitConverter.SingleToInt32Bits(orig.DrainRate)) throw new InvalidDataException($"HP mismatch {orig.BeatmapId}");
        if (BitConverter.SingleToInt32Bits(dec.CircleSize) != BitConverter.SingleToInt32Bits(orig.CircleSize)) throw new InvalidDataException($"CS mismatch {orig.BeatmapId}");
        if (BitConverter.SingleToInt32Bits(dec.OverallDifficulty) != BitConverter.SingleToInt32Bits(orig.OverallDifficulty)) throw new InvalidDataException($"OD mismatch {orig.BeatmapId}");
        if (BitConverter.SingleToInt32Bits(dec.ApproachRate) != BitConverter.SingleToInt32Bits(orig.ApproachRate)) throw new InvalidDataException($"AR mismatch {orig.BeatmapId}");
        if (dec.Breaks.Count != orig.Breaks.Count) throw new InvalidDataException($"Breaks count mismatch {orig.BeatmapId}");
        for (int i = 0; i < orig.Breaks.Count; i++)
            if (dec.Breaks[i] != orig.Breaks[i]) throw new InvalidDataException($"Break mismatch {orig.BeatmapId}");
        if (keepConverts)
        {
            if (BitConverter.DoubleToInt64Bits(dec.SliderMultiplier) != BitConverter.DoubleToInt64Bits(orig.SliderMultiplier)) throw new InvalidDataException($"SM mismatch {orig.BeatmapId}");
            if (BitConverter.DoubleToInt64Bits(dec.SliderTickRate) != BitConverter.DoubleToInt64Bits(orig.SliderTickRate)) throw new InvalidDataException($"ST mismatch {orig.BeatmapId}");
        }
        else
        {
            if (BitConverter.SingleToInt32Bits((float)dec.SliderMultiplier) != BitConverter.SingleToInt32Bits((float)orig.SliderMultiplier)) throw new InvalidDataException($"SM mismatch {orig.BeatmapId}");
            if (BitConverter.SingleToInt32Bits((float)dec.SliderTickRate) != BitConverter.SingleToInt32Bits((float)orig.SliderTickRate)) throw new InvalidDataException($"ST mismatch {orig.BeatmapId}");
        }

        if (dec.TimingPoints.Count != orig.TimingPoints.Count) throw new InvalidDataException($"TP count mismatch {orig.BeatmapId}");
        for (int i = 0; i < orig.TimingPoints.Count; i++)
        {
            var a = dec.TimingPoints[i];
            var b = orig.TimingPoints[i];
            if (a.Offset != b.Offset || a.Uninherited != b.Uninherited) throw new InvalidDataException($"TP off/u mismatch {orig.BeatmapId}");
            if (a.Uninherited && a.Meter != b.Meter) throw new InvalidDataException($"TP meter mismatch {orig.BeatmapId}");
            if (keepConverts && a.Kiai != b.Kiai) throw new InvalidDataException($"TP kiai mismatch {orig.BeatmapId}");
            if (keepConverts)
            {
                if (BitConverter.DoubleToInt64Bits(a.BeatLength) != BitConverter.DoubleToInt64Bits(b.BeatLength))
                    throw new InvalidDataException($"TP bl bits mismatch {orig.BeatmapId}: {a.BeatLength} vs {b.BeatLength}");
            }
            else if (Math.Abs(a.BeatLength - b.BeatLength) > Math.Max(1e-11, Math.Abs(b.BeatLength) * 1e-10))
                throw new InvalidDataException($"TP bl mismatch {orig.BeatmapId}");
        }

        if (dec.HitObjects.Count != orig.HitObjects.Count) throw new InvalidDataException($"HO count mismatch {orig.BeatmapId}");
        double maxErr = 0.0;
        if (orig.Mode == 3)
        {
            var oS = orig.HitObjects.Select(o => (o.Time, o.X, o.Kind, o.Kind == ObjectKind.Hold ? o.EndTime : -1)).OrderBy(x => x).ToArray();
            var dS = dec.HitObjects.Select(o => (o.Time, o.X, o.Kind, o.Kind == ObjectKind.Hold ? o.EndTime : -1)).OrderBy(x => x).ToArray();
            for (int i = 0; i < oS.Length; i++)
                if (oS[i] != dS[i]) throw new InvalidDataException($"Mania mismatch {orig.BeatmapId} at {i}");
        }
        else if (orig.Mode == 1)
        {
            for (int i = 0; i < orig.HitObjects.Count; i++)
            {
                var o = orig.HitObjects[i];
                var d = dec.HitObjects[i];
                if (d.Kind != o.Kind || d.Time != o.Time) throw new InvalidDataException($"Taiko mismatch {orig.BeatmapId}");
                if (keepConverts && d.NewCombo != ((o.TypeFlags & 4) != 0))
                    throw new InvalidDataException($"NC mismatch {orig.BeatmapId} at {i}");
                if (o.Kind == ObjectKind.Circle)
                {
                    byte kt = (byte)(((o.HitSound & 10) != 0 ? 1 : 0) | ((o.HitSound & 4) != 0 ? 2 : 0));
                    if (d.TaikoFlags != kt) throw new InvalidDataException($"Taiko flags mismatch {orig.BeatmapId}");
                }
                else if (o.Kind == ObjectKind.Slider)
                {
                    byte expBig = (byte)((o.HitSound & 4) != 0 ? 2 : 0);
                    if (d.TaikoFlags != expBig) throw new InvalidDataException($"Taiko drumroll strong mismatch {orig.BeatmapId}");
                    if (d.Slides != o.Slides || d.Length != o.Length) throw new InvalidDataException($"Taiko drumroll mismatch {orig.BeatmapId}");
                }
                else if (d.EndTime != o.EndTime) throw new InvalidDataException($"Taiko swell mismatch {orig.BeatmapId}");
            }
        }
        else
        {
            for (int i = 0; i < orig.HitObjects.Count; i++)
            {
                var o = orig.HitObjects[i];
                var d = dec.HitObjects[i];
                if (d.Kind != o.Kind || d.Time != o.Time) throw new InvalidDataException($"HO mismatch {orig.BeatmapId} at {i}");
                if (keepConverts && d.NewCombo != ((o.TypeFlags & 4) != 0))
                    throw new InvalidDataException($"NC mismatch {orig.BeatmapId} at {i}");
                if (keepConverts && orig.Mode == 0 && d.HitSoundWfc != (o.HitSound & 14))
                    throw new InvalidDataException($"HS mismatch {orig.BeatmapId} at {i}");
                if (o.Kind == ObjectKind.Circle)
                {
                    if (d.X != o.X || (orig.Mode == 0 && d.Y != o.Y)) throw new InvalidDataException($"Circle xy mismatch {orig.BeatmapId}");
                }
                else if (o.Kind == ObjectKind.Slider)
                {
                    if (d.X != o.X || (orig.Mode == 0 && d.Y != o.Y) || d.CurveType != o.CurveType || d.Slides != o.Slides)
                        throw new InvalidDataException($"Slider header mismatch {orig.BeatmapId}");
                    if (d.Points!.Length != o.Points!.Length) throw new InvalidDataException($"Slider pts len mismatch {orig.BeatmapId}");
                    int yOff = orig.Mode == 0 ? 0 : o.Y;
                    for (int q = 0; q < o.Points.Length; q++)
                        if (d.Points[q].X != o.Points[q].X || d.Points[q].Y != o.Points[q].Y - yOff)
                            throw new InvalidDataException($"Slider pt mismatch {orig.BeatmapId}");
                    double err = Math.Abs(d.Length - o.Length);
                    if (err > maxErr) maxErr = err;
                    if (snap1e4)
                    {
                        if (err >= 1e-4) throw new InvalidDataException($"Slider len err {err} >= 1e-4 in {orig.BeatmapId}");
                    }
                    else if (BitConverter.DoubleToInt64Bits(d.Length) != BitConverter.DoubleToInt64Bits(o.Length))
                        throw new InvalidDataException($"Slider len bits mismatch {orig.BeatmapId}");

                    if (keepConverts && orig.Mode == 0)
                    {
                        byte hsWfc = (byte)(o.HitSound & 14);
                        for (int ei = 0; ei < o.Slides + 1; ei++)
                        {
                            byte exp = (o.HasEdgeSounds && o.EdgeSounds != null) ? o.EdgeSounds[ei] : hsWfc;
                            if (d.EdgeSoundsWfc![ei] != exp) throw new InvalidDataException($"EdgeSound mismatch {orig.BeatmapId}");
                        }
                    }
                }
                else if (d.EndTime != o.EndTime) throw new InvalidDataException($"Spinner mismatch {orig.BeatmapId}");
            }
        }
        return maxErr;
    }

    public static DecodedBeatmap DecodeStdHeaderAndTiming(
        Dictionary<string, byte[]> cols,
        out int nObj,
        out int[] segN,
        out (double Off, double Bl)[] reds,
        out int snapD,
        out byte[] slLk,
        out byte[] slLf,
        out int[] spDurs)
    {
        ReadOnlySpan<byte> hdr = cols["hdr"];
        int ver = hdr[0];
        byte flags = hdr[1];
        bool hasSl = (flags & 4) != 0;
        bool keepConverts = (flags & 8) != 0;
        snapD = SnapDChoices[(flags >> 4) & 7];
        bool isRushCrafted = (flags & 128) != 0;
        int pos = 2;
        float hp = BinaryPrimitives.ReadSingleLittleEndian(hdr[pos..]); pos += 4;
        float cs = BinaryPrimitives.ReadSingleLittleEndian(hdr[pos..]); pos += 4;
        float od = BinaryPrimitives.ReadSingleLittleEndian(hdr[pos..]); pos += 4;
        float ar = BinaryPrimitives.ReadSingleLittleEndian(hdr[pos..]); pos += 4;
        double sm = BinaryPrimitives.ReadDoubleLittleEndian(hdr[pos..]); pos += 8;
        double st = keepConverts ? BinaryPrimitives.ReadDoubleLittleEndian(hdr[pos..]) : BinaryPrimitives.ReadSingleLittleEndian(hdr[pos..]);
        pos += keepConverts ? 8 : 4;
        float stackLen = 0.7f;
        if (hasSl) { stackLen = BinaryPrimitives.ReadSingleLittleEndian(hdr[pos..]); pos += 4; }
        int nTp = (int)BitPrimitives.ReadUvar(hdr, ref pos);
        nObj = (int)BitPrimitives.ReadUvar(hdr, ref pos);

        var bm = new DecodedBeatmap
        {
            FormatVersion = ver, Mode = 0, KeepConverts = keepConverts, IsRushCrafted = isRushCrafted,
            StackLeniency = stackLen,
            DrainRate = hp, CircleSize = cs, OverallDifficulty = od, ApproachRate = ar,
            SliderMultiplier = sm, SliderTickRate = st,
        };

        if (cols.TryGetValue("brk", out byte[]? brkBuf))
        {
            int bp = 0, nb = (int)BitPrimitives.ReadUvar(brkBuf, ref bp);
            long prevEnd = 0;
            for (int i = 0; i < nb; i++)
            {
                long s = prevEnd + BitPrimitives.ReadSvar(brkBuf, ref bp);
                long e = s + BitPrimitives.ReadSvar(brkBuf, ref bp);
                bm.Breaks.Add(new BreakPeriod((int)s, (int)e));
                prevEnd = e;
            }
        }

        var redList = new List<(double Off, double Bl)>();
        DecodeTimingPointsInto(cols, nTp, bm.TimingPoints, redList);
        reds = redList.ToArray();

        byte[] segBuf = cols["seg_n"];
        int sp = 0;
        segN = new int[reds.Length];
        for (int i = 0; i < segN.Length; i++) segN[i] = (int)BitPrimitives.ReadUvar(segBuf, ref sp);

        slLk = cols.GetValueOrDefault("sl_lk", []);
        slLf = cols.GetValueOrDefault("sl_lf", []);
        spDurs = cols.TryGetValue("sp", out var spBuf) ? DecodeSpDurs(spBuf) : [];
        return bm;
    }

    private static void DecodeTimingPointsInto(
        Dictionary<string, byte[]> cols, int nTp,
        List<DecodedTimingPoint> dst, List<(double Off, double Bl)> redList)
    {
        if (nTp == 0) { redList.Add((0.0, 500.0)); return; }
        byte[] tpR = cols["tp_r"];
        byte[]? tpK = cols.GetValueOrDefault("tp_k");
        int nRed = 0;
        for (int i = 0; i < nTp; i++) if (BitPrimitives.GetBit(tpR, i)) nRed++;
        int nGrn = nTp - nRed;

        var redsDec = new DecodedTimingPoint[nRed];
        if (nRed > 0)
        {
            byte[]? rOffF = cols.GetValueOrDefault("r_off_f");
            int nIntR = 0;
            for (int i = 0; i < nRed; i++) if (rOffF == null || !BitPrimitives.GetBit(rOffF, i)) nIntR++;
            long[] rOffD = nIntR > 0 ? BitPrimitives.DecodeZz1(cols["r_off_d"], nIntR) : [];
            byte[] rOffFl = cols.GetValueOrDefault("r_off_fl", []);
            byte[]? rMf = cols.GetValueOrDefault("r_mf");
            byte[] rM = cols.GetValueOrDefault("r_m", []);
            byte[] rBlT = cols["r_bl_t"];
            byte[] rBlI = cols.GetValueOrDefault("r_bl_i", []);
            byte[] rBlF = cols.GetValueOrDefault("r_bl_f", []);
            int di = 0, fi = 0, mi = 0, bip = 0, bfp = 0;
            long prevOff = 0;
            for (int i = 0; i < nRed; i++)
            {
                double off;
                if (rOffF != null && BitPrimitives.GetBit(rOffF, i))
                {
                    off = BinaryPrimitives.ReadDoubleLittleEndian(rOffFl.AsSpan(fi)); fi += 8;
                }
                else { prevOff += rOffD[di++]; off = prevOff; }
                int meter = (rMf != null && BitPrimitives.GetBit(rMf, i)) ? (int)BitPrimitives.ReadUvar(rM, ref mi) : 4;
                double bl = rBlT[i] switch
                {
                    0 => BitPrimitives.ReadSvar(rBlI, ref bip),
                    1 => 60000.0 / (BitPrimitives.ReadSvar(rBlI, ref bip) / 10.0),
                    _ => ReadDoubleAdvance(rBlF, ref bfp),
                };
                redsDec[i] = new DecodedTimingPoint(off, bl, meter, true, false);
                redList.Add((off, bl));
            }
        }
        if (redList.Count == 0) redList.Add((0.0, 500.0));

        var grnsDec = new DecodedTimingPoint[nGrn];
        if (nGrn > 0)
        {
            byte[] gSegBuf = cols["g_seg"];
            int gsp = 0;
            int[] gSegCounts = new int[redList.Count];
            for (int r = 0; r < redList.Count; r++) gSegCounts[r] = (int)BitPrimitives.ReadUvar(gSegBuf, ref gsp);

            byte[] gEf = cols["g_ef"];
            int nGInt = 0, nGErr = 0;
            for (int i = 0; i < nGrn; i++)
            {
                if (gEf[i] != 2) nGInt++;
                if (gEf[i] == 1) nGErr++;
            }
            long[] gDk = nGInt > 0 ? BitPrimitives.DecodeZz1(cols["g_dk"], nGInt) : [];
            long[] gEv = nGErr > 0 ? BitPrimitives.DecodeZz1(cols["g_ev"], nGErr) : [];
            byte[] gOf = cols.GetValueOrDefault("g_of", []);
            byte[] gBlT = cols["g_bl_t"];
            byte[] gBlI = cols.GetValueOrDefault("g_bl_i", []);
            byte[] gBlF = cols.GetValueOrDefault("g_bl_f", []);
            int gi = 0, dki = 0, evi = 0, ofi = 0, bip = 0, bfp = 0;
            var blLru = new List<long>(16);

            for (int r = 0; r < redList.Count; r++)
            {
                var (ro, rb) = redList[r];
                long pk = 0;
                for (int c = 0; c < gSegCounts[r]; c++)
                {
                    double off;
                    byte ef = gEf[gi];
                    if (ef == 2)
                    {
                        off = BinaryPrimitives.ReadDoubleLittleEndian(gOf.AsSpan(ofi));
                        ofi += 8;
                    }
                    else
                    {
                        pk += gDk[dki++];
                        int pred = (int)(ro + pk * rb / 4.0);
                        off = pred + (ef == 1 ? gEv[evi++] : 0);
                    }
                    byte bt = gBlT[gi];
                    double bl;
                    if (bt == 0) bl = -100.0;
                    else if (bt >= 1 && bt <= 16)
                    {
                        int li = bt - 1;
                        long lb = blLru[li];
                        blLru.RemoveAt(li);
                        blLru.Insert(0, lb);
                        bl = BitConverter.Int64BitsToDouble(lb);
                    }
                    else
                    {
                        bl = bt switch
                        {
                            17 => BitPrimitives.ReadSvar(gBlI, ref bip),
                            18 => -100.0 / (BitPrimitives.ReadSvar(gBlI, ref bip) / 100.0),
                            _ => ReadDoubleAdvance(gBlF, ref bfp),
                        };
                        long lb = BitConverter.DoubleToInt64Bits(bl);
                        int dup = blLru.IndexOf(lb);
                        if (dup >= 0) blLru.RemoveAt(dup);
                        blLru.Insert(0, lb);
                        if (blLru.Count > 16) blLru.RemoveAt(16);
                    }
                    grnsDec[gi++] = new DecodedTimingPoint(off, bl, 4, false, false);
                }
            }
        }

        dst.Capacity = nTp;
        int riMerge = 0, giMerge = 0;
        for (int i = 0; i < nTp; i++)
        {
            bool kiai = tpK != null && BitPrimitives.GetBit(tpK, i);
            if (BitPrimitives.GetBit(tpR, i)) dst.Add(redsDec[riMerge++] with { Kiai = kiai });
            else dst.Add(grnsDec[giMerge++] with { Kiai = kiai });
        }
    }

    private static int[] DecodeSpDurs(ReadOnlySpan<byte> buf)
    {
        if (buf.Length == 0) return [];
        int p = 0;
        int n = (int)BitPrimitives.ReadUvar(buf, ref p);
        int[] res = new int[n];
        for (int i = 0; i < n; i++) res[i] = (int)BitPrimitives.ReadSvar(buf, ref p);
        return res;
    }


    private static double ReadDoubleAdvance(byte[] buf, ref int pos)
    {
        double v = BinaryPrimitives.ReadDoubleLittleEndian(buf.AsSpan(pos));
        pos += 8;
        return v;
    }

    // ==================== STD CABAC STATE & ENGINE (BIT-EXACT ENCODE / DECODE / COUNT) ====================

    public sealed class StdCabacState
    {
        // Independent maps never share adaptive probabilities or LRU entries.
        // Check the workspace out exclusively, including on nested calls.
        [ThreadStatic]
        private static StdCabacState? spare;

        internal static StdCabacState RentIndependent(CabacPrior prior)
        {
            var state = spare;
            if (state == null) return new StdCabacState(prior);
            spare = null;
            prior.Probs.CopyTo(state.GProbs, 0);
            return state;
        }

        internal void ReleaseIndependent()
        {
            _slLru.Clear();
            spare = this;
        }

        internal static byte[] EncodeIndependent(StdPrep prep, CabacPrior prior)
        {
            var state = RentIndependent(prior);
            var enc = new BinaryRangeEncoder(Math.Max(256, prep.Bm.HitObjects.Count * 3));
            state.EncodeMap(prep, enc, shareLruSameSet: false);
            state.ReleaseIndependent();
            return enc.Finish();
        }

        public readonly ushort[] GProbs;
        public readonly ushort[] MProbs = new ushort[2048];
        public readonly byte[] MInit = new byte[2048];
        private readonly long[]? _countOnes;
        private readonly long[]? _countTotals;
        private readonly bool _countMode;

        // Per-map multi-object D4-LZ77 hashes (4096 entries -> tiny L1/L2 cache)
        private const int HashSz = 4096;
        private readonly int[] _hPtTag = new int[HashSz];
        private readonly int[] _hPtIdx = new int[HashSz];
        private readonly int[] _hPtFTag = new int[HashSz];
        private readonly int[] _hPtFIdx = new int[HashSz];
        private readonly byte[] _hPtFFlags = new byte[HashSz];
        private readonly int[] _hDelTag = new int[HashSz];
        private readonly int[] _hDelIdx = new int[HashSz];
        private readonly int[] _hDelFTag = new int[HashSz];
        private readonly int[] _hDelFIdx = new int[HashSz];
        private readonly byte[] _hDelFFlags = new byte[HashSz];

        // D4-256 canonical slider shape LRU
        private readonly ShapeLru _slLru = new();

        // Move only byte-sized slot indices and hashes. Keys own point arrays
        // and stay in place until their slot is evicted.
        private sealed class ShapeLru
        {
            private readonly SliderShapeKey[] keys = new SliderShapeKey[256];
            private readonly byte[] slots = new byte[256];
            private readonly int[] hashes = new int[256];
            public int Count { get; private set; }

            public void Clear()
            {
                Array.Clear(keys, 0, Count);
                Count = 0;
            }

            public int IndexOf(SliderShapeKey key)
            {
                int start = 0;
                while (start < Count)
                {
                    int offset = hashes.AsSpan(start, Count - start).IndexOf(key.GetHashCode());
                    if (offset < 0) break;
                    int rank = start + offset;
                    if (keys[slots[rank]].Equals(key)) return rank;
                    start = rank + 1;
                }
                return -1;
            }

            public void Add(SliderShapeKey key)
            {
                if (Count < slots.Length)
                {
                    slots[Count] = (byte)Count;
                    Count++;
                }
                int rank = Count - 1;
                keys[slots[rank]] = key;
                hashes[rank] = key.GetHashCode();
                Promote(rank);
            }

            public SliderShapeKey Promote(int rank)
            {
                if ((uint)rank >= Count) throw new InvalidDataException("Invalid slider shape rank.");
                byte slot = slots[rank];
                if (rank != 0)
                {
                    slots.AsSpan(0, rank).CopyTo(slots.AsSpan(1));
                    hashes.AsSpan(0, rank).CopyTo(hashes.AsSpan(1));
                    slots[0] = slot;
                    hashes[0] = keys[slot].GetHashCode();
                }
                return keys[slot];
            }
        }
        private int _lastSetId = int.MinValue;

        public StdCabacState(CabacPrior prior, long[]? countOnes = null, long[]? countTotals = null)
        {
            GProbs = (ushort[])prior.Probs.Clone();
            _countOnes = countOnes;
            _countTotals = countTotals;
            _countMode = countOnes != null;
        }

        private readonly struct SliderShapeKey : IEquatable<SliderShapeKey>
        {
            public readonly byte CurveType;
            public readonly PointI[] RelPts;
            private readonly int _hash;

            public SliderShapeKey(byte ct, PointI[] relPts)
            {
                CurveType = ct;
                RelPts = relPts;
                int h = ct * 31 + relPts.Length;
                for (int i = 0; i < relPts.Length; i++)
                    h = unchecked(h * 16777619 ^ (relPts[i].X * 4099 + relPts[i].Y));
                _hash = h;
            }

            public bool Equals(SliderShapeKey other)
            {
                if (_hash != other._hash || CurveType != other.CurveType || RelPts.Length != other.RelPts.Length)
                    return false;
                for (int i = 0; i < RelPts.Length; i++)
                    if (RelPts[i] != other.RelPts[i]) return false;
                return true;
            }

            public override bool Equals(object? obj) => obj is SliderShapeKey k && Equals(k);
            public override int GetHashCode() => _hash;
        }

        private static PointI ApplyD4(PointI p, int tf) => tf switch
        {
            0 => p,
            1 => new(-p.X, p.Y),
            2 => new(p.X, -p.Y),
            3 => new(-p.X, -p.Y),
            4 => new(p.Y, p.X),
            5 => new(-p.Y, p.X),
            6 => new(p.Y, -p.X),
            _ => new(-p.Y, -p.X),
        };

        private static (SliderShapeKey Canon, int DecodeTf) Canonicalize(byte ct, PointI[] pts, int x0, int y0)
        {
            int n = pts.Length;
            var rel = new PointI[n];
            for (int i = 0; i < n; i++) rel[i] = new PointI(pts[i].X - x0, pts[i].Y - y0);
            // Compare lazily: most transforms differ at the first control point.
            // Strict comparison preserves the first transform on symmetric shapes.
            int bestTf = 0;
            for (int tf = 1; tf < 8; tf++)
            {
                foreach (var point in rel)
                {
                    var a = ApplyD4(point, tf);
                    var b = ApplyD4(point, bestTf);
                    if (a == b) continue;
                    if (a.X < b.X || (a.X == b.X && a.Y < b.Y)) bestTf = tf;
                    break;
                }
            }
            if (bestTf != 0)
                for (int i = 0; i < n; i++) rel[i] = ApplyD4(rel[i], bestTf);
            return (new SliderShapeKey(ct, rel), InvD4[bestTf]);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void PaethRotFwd(int x, int y, double ang, out int rx, out int ry)
        {
            int s = 1;
            if (ang > Math.PI * 0.5) { ang -= Math.PI; s = -1; }
            else if (ang < -Math.PI * 0.5) { ang += Math.PI; s = -1; }
            x *= s; y *= s;
            double th = DetMath.Tan(ang * 0.5);
            double sn = DetMath.Sin(ang);
            int x1 = x - (int)Math.Floor(th * y + 0.5);
            int y1 = y + (int)Math.Floor(sn * x1 + 0.5);
            int x2 = x1 - (int)Math.Floor(th * y1 + 0.5);
            rx = x2; ry = y1;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void PaethRotInv(int x2, int y1, double ang, out int x, out int y)
        {
            int s = 1;
            if (ang > Math.PI * 0.5) { ang -= Math.PI; s = -1; }
            else if (ang < -Math.PI * 0.5) { ang += Math.PI; s = -1; }
            double th = DetMath.Tan(ang * 0.5);
            double sn = DetMath.Sin(ang);
            int x1 = x2 + (int)Math.Floor(th * y1 + 0.5);
            int y0 = y1 - (int)Math.Floor(sn * x1 + 0.5);
            int x0 = x1 + (int)Math.Floor(th * y0 + 0.5);
            x = x0 * s; y = y0 * s;
        }

        private static void ComputeSliderTailAndTan(
            int x0, int y0, byte ct, PointI[] pts, int slides, double L,
            out int tailX, out int tailY, out int tanX, out int tanY)
        {
            if (pts.Length == 0)
            {
                tailX = x0; tailY = y0; tanX = 0; tanY = 0; return;
            }
            if ((slides & 1) == 0)
            {
                tailX = x0; tailY = y0;
                double d = Math.Sqrt((double)(pts[0].X - x0) * (pts[0].X - x0) + (double)(pts[0].Y - y0) * (pts[0].Y - y0));
                if (d > 1e-6)
                {
                    tanX = (int)Math.Round(-(pts[0].X - x0) / d * 32.0);
                    tanY = (int)Math.Round(-(pts[0].Y - y0) / d * 32.0);
                }
                else { tanX = 0; tanY = 0; }
                return;
            }
            if (ct == (byte)'L' && pts.Length == 1)
            {
                double dx = pts[0].X - x0, dy = pts[0].Y - y0;
                double d = Math.Sqrt(dx * dx + dy * dy);
                if (d > 1e-6)
                {
                    double r = Math.Min(1.0, L / d);
                    tailX = (int)Math.Round(x0 + dx * r);
                    tailY = (int)Math.Round(y0 + dy * r);
                    tanX = (int)Math.Round(dx / d * 32.0);
                    tanY = (int)Math.Round(dy / d * 32.0);
                }
                else { tailX = x0; tailY = y0; tanX = 0; tanY = 0; }
                return;
            }
            if (ct == (byte)'P' && pts.Length == 2)
            {
                double ax = x0, ay = y0, bx = pts[0].X, by = pts[0].Y, cx = pts[1].X, cy = pts[1].Y;
                double d = 2.0 * (ax * (by - cy) + bx * (cy - ay) + cx * (ay - by));
                if (Math.Abs(d) >= 1e-5)
                {
                    double a2 = ax * ax + ay * ay, b2 = bx * bx + by * by, c2 = cx * cx + cy * cy;
                    double ux = (a2 * (by - cy) + b2 * (cy - ay) + c2 * (ay - by)) / d;
                    double uy = (a2 * (cx - bx) + b2 * (ax - cx) + c2 * (bx - ax)) / d;
                    double r = Math.Sqrt((ax - ux) * (ax - ux) + (ay - uy) * (ay - uy));
                    if (r >= 1e-3 && r <= 1e5)
                    {
                        double a0 = DetMath.Atan2(ay - uy, ax - ux);
                        double cross = (bx - ax) * (cy - ay) - (by - ay) * (cx - ax);
                        double sgn = cross > 0 ? 1.0 : -1.0;
                        double aEnd = a0 + sgn * (L / r);
                        var (sinEnd, cosEnd) = DetMath.SinCos(aEnd);
                        tailX = (int)Math.Round(ux + r * cosEnd);
                        tailY = (int)Math.Round(uy + r * sinEnd);
                        tanX = (int)Math.Round(-sgn * sinEnd * 32.0);
                        tanY = (int)Math.Round(sgn * cosEnd * 32.0);
                        return;
                    }
                }
                tailX = pts[1].X; tailY = pts[1].Y;
                double d2 = Math.Sqrt((double)(pts[1].X - pts[0].X) * (pts[1].X - pts[0].X) + (double)(pts[1].Y - pts[0].Y) * (pts[1].Y - pts[0].Y));
                if (d2 > 1e-6) { tanX = (int)Math.Round((pts[1].X - pts[0].X) / d2 * 32.0); tanY = (int)Math.Round((pts[1].Y - pts[0].Y) / d2 * 32.0); }
                else { tanX = 0; tanY = 0; }
                return;
            }
            // B / C / other
            var last = pts[^1];
            tailX = last.X; tailY = last.Y;
            var prevA = pts.Length >= 2 ? pts[^2] : new PointI(x0, y0);
            double db = Math.Sqrt((double)(last.X - prevA.X) * (last.X - prevA.X) + (double)(last.Y - prevA.Y) * (last.Y - prevA.Y));
            if (db > 1e-6) { tanX = (int)Math.Round((last.X - prevA.X) / db * 32.0); tanY = (int)Math.Round((last.Y - prevA.Y) / db * 32.0); }
            else { tanX = 0; tanY = 0; }
        }

        public void ResetPerMap(bool shareLruSameSet = false, int setId = -1)
        {
            Array.Clear(MInit);
            Array.Fill(_hPtTag, -1);
            Array.Fill(_hPtFTag, -1);
            Array.Fill(_hDelTag, -1);
            Array.Fill(_hDelFTag, -1);
            if (!shareLruSameSet || setId <= 0 || setId != _lastSetId)
                _slLru.Clear();
            _lastSetId = setId;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void EncG(BinaryRangeEncoder? enc, int gc, int bit, int rate = 5)
        {
            if (_countMode)
            {
                _countTotals![gc]++;
                if (bit != 0) _countOnes![gc]++;
                return;
            }
            ushort p = GProbs[gc];
            enc!.EncodeBit(p, bit);
            GProbs[gc] = CabacTables.UpdateProb(p, bit, rate);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int DecG(ref BinaryRangeDecoder dec, int gc, int rate = 5)
        {
            ushort p = GProbs[gc];
            int bit = dec.DecodeBit(p);
            GProbs[gc] = CabacTables.UpdateProb(p, bit, rate);
            return bit;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void EncMix(BinaryRangeEncoder? enc, int gc, int mc, int bit, int gr, int mr, int mw16)
        {
            if (_countMode)
            {
                _countTotals![gc]++;
                if (bit != 0) _countOnes![gc]++;
                return;
            }
            ushort pg = GProbs[gc];
            ushort pm = MInit[mc] != 0 ? MProbs[mc] : pg;
            int p = MInit[mc] != 0 ? CabacTables.MixLogit(pg, pm, mw16) : pg;
            enc!.EncodeBit(p, bit);
            GProbs[gc] = CabacTables.UpdateProb(pg, bit, gr);
            MInit[mc] = 1;
            MProbs[mc] = CabacTables.UpdateProb(pm, bit, mr);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int DecMix(ref BinaryRangeDecoder dec, int gc, int mc, int gr, int mr, int mw16)
        {
            ushort pg = GProbs[gc];
            ushort pm = MInit[mc] != 0 ? MProbs[mc] : pg;
            int p = MInit[mc] != 0 ? CabacTables.MixLogit(pg, pm, mw16) : pg;
            int bit = dec.DecodeBit(p);
            GProbs[gc] = CabacTables.UpdateProb(pg, bit, gr);
            MInit[mc] = 1;
            MProbs[mc] = CabacTables.UpdateProb(pm, bit, mr);
            return bit;
        }

        // Fixed-width raw bits (prob = 2048) for rare OOB escapes
        private void EncRaw(BinaryRangeEncoder? enc, int val, int bits)
        {
            if (_countMode) return;
            for (int b = bits - 1; b >= 0; b--)
                enc!.EncodeBit(CabacTables.HalfProb, (val >> b) & 1);
        }

        private static int DecRaw(ref BinaryRangeDecoder dec, int bits)
        {
            int v = 0;
            for (int b = bits - 1; b >= 0; b--)
                v = (v << 1) | dec.DecodeBit(CabacTables.HalfProb);
            return v;
        }

        // Signed integer bounded by [-maxNeg, +maxPos] with optional per-map grid-4 mixing on bottom 2 bits!
        private void EncSigned(BinaryRangeEncoder? enc, int val, int maxPos, int maxNeg,
            int cZ, int cS, int cM, int cMant, int mGridBase, bool useGrid, int baseCoord, int rate = 5)
        {
            int isZ = val == 0 ? 1 : 0;
            EncG(enc, cZ, isZ, rate);
            if (isZ != 0) return;
            int neg = val < 0 ? 1 : 0;
            if (maxPos > 0 && maxNeg > 0) EncG(enc, cS, neg, rate);
            int av = neg != 0 ? -val : val;
            int maxAv = neg != 0 ? maxNeg : maxPos;
            int maxMsb = maxAv > 1 ? BitOperations.Log2((uint)maxAv) : 0;
            int msb = av > 1 ? BitOperations.Log2((uint)av) : 0;
            for (int b = 0; b < maxMsb; b++)
            {
                int ig = msb > b ? 1 : 0;
                EncG(enc, cM + b, ig, rate);
                if (ig == 0) break;
            }
            int prefix = 1 << msb;
            for (int bp = msb - 1; bp >= 0; bp--)
            {
                int bv = (av >> bp) & 1;
                if ((prefix | (1 << bp)) <= maxAv)
                {
                    if (bp >= 2 || !useGrid)
                        EncG(enc, cMant + msb * 14 + bp, bv, rate);
                    else
                    {
                        int cand0 = neg != 0 ? baseCoord - prefix : baseCoord + prefix;
                        int mask = (1 << (bp + 1)) - 1;
                        int al0 = (cand0 & mask) == 0 ? 1 : 0;
                        int mc = mGridBase + bp * 4 + al0 * 2 + ((baseCoord & 3) == 0 ? 1 : 0);
                        EncMix(enc, cMant + msb * 14 + bp, mc, bv, rate, 3, 9);
                    }
                }
                if (bv != 0) prefix |= 1 << bp;
            }
        }

        private int DecSigned(ref BinaryRangeDecoder dec, int maxPos, int maxNeg,
            int cZ, int cS, int cM, int cMant, int mGridBase, bool useGrid, int baseCoord, int rate = 5)
        {
            if (DecG(ref dec, cZ, rate) != 0) return 0;
            int neg = (maxPos > 0 && maxNeg > 0) ? DecG(ref dec, cS, rate) : (maxPos == 0 ? 1 : 0);
            int maxAv = neg != 0 ? maxNeg : maxPos;
            int maxMsb = maxAv > 1 ? BitOperations.Log2((uint)maxAv) : 0;
            int msb = 0;
            for (int b = 0; b < maxMsb; b++)
            {
                if (DecG(ref dec, cM + b, rate) == 0) break;
                msb++;
            }
            int prefix = 1 << msb;
            for (int bp = msb - 1; bp >= 0; bp--)
            {
                int bv = 0;
                if ((prefix | (1 << bp)) <= maxAv)
                {
                    if (bp >= 2 || !useGrid)
                        bv = DecG(ref dec, cMant + msb * 14 + bp, rate);
                    else
                    {
                        int cand0 = neg != 0 ? baseCoord - prefix : baseCoord + prefix;
                        int mask = (1 << (bp + 1)) - 1;
                        int al0 = (cand0 & mask) == 0 ? 1 : 0;
                        int mc = mGridBase + bp * 4 + al0 * 2 + ((baseCoord & 3) == 0 ? 1 : 0);
                        bv = DecMix(ref dec, cMant + msb * 14 + bp, mc, rate, 3, 9);
                    }
                }
                if (bv != 0) prefix |= 1 << bp;
            }
            return neg != 0 ? -prefix : prefix;
        }

        private void EncUvarSmall(BinaryRangeEncoder? enc, int val, int cBase)
        {
            // Eleven prefix bits can describe at most eleven payload bits.
            if ((uint)val > 4095)
                throw new InvalidDataException($"SOAv3 small integer out of range: {val}.");
            int isZ = val == 0 ? 1 : 0;
            EncG(enc, cBase, isZ, 5);
            if (isZ != 0) return;
            int msb = BitOperations.Log2((uint)val);
            for (int b = 0; b < 11; b++)
            {
                int ig = msb > b ? 1 : 0;
                EncG(enc, cBase + 1 + b, ig, 5);
                if (ig == 0) break;
            }
            for (int bp = msb - 1; bp >= 0; bp--)
                EncG(enc, cBase + 13 + msb * 11 + bp, (val >> bp) & 1, 5);
        }

        private int DecUvarSmall(ref BinaryRangeDecoder dec, int cBase)
        {
            if (DecG(ref dec, cBase, 5) != 0) return 0;
            int msb = 0;
            for (int b = 0; b < 11; b++)
            {
                if (DecG(ref dec, cBase + 1 + b, 5) == 0) break;
                msb++;
            }
            int v = 1 << msb;
            for (int bp = msb - 1; bp >= 0; bp--)
                if (DecG(ref dec, cBase + 13 + msb * 11 + bp, 5) != 0) v |= 1 << bp;
            return v;
        }

        private void Enc3Bit(BinaryRangeEncoder? enc, int val, int cBase)
        {
            int b2 = (val >> 2) & 1, b1 = (val >> 1) & 1, b0 = val & 1;
            EncG(enc, cBase + 0, b2, 5);
            EncG(enc, cBase + 1 + b2, b1, 5);
            EncG(enc, cBase + 3 + b2 * 2 + b1, b0, 5);
        }

        private int Dec3Bit(ref BinaryRangeDecoder dec, int cBase)
        {
            int b2 = DecG(ref dec, cBase + 0, 5);
            int b1 = DecG(ref dec, cBase + 1 + b2, 5);
            int b0 = DecG(ref dec, cBase + 3 + b2 * 2 + b1, 5);
            return (b2 << 2) | (b1 << 1) | b0;
        }

        // Context layout (all < 65536!):
        // [0..999]       : kinds (order-3 + dtb + bp)
        // [1000..3047]   : hs & edgeSounds (keepConverts)
        // [3100..3299]   : std (x,y) special hits + OOB flag
        // [3300..13999]  : std (x,y) X & Y CABAC v4
        // [14000..14599] : slider LRU hit / rank / tf / ct
        // [15000..21999] : L(1) octant circle-shell
        // [22000..44999] : P(2) chord octant + Paeth sagitta
        // [45000..64999] : Other (B/C/L2+/P3+) anchors + npts + red

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int DtBucket(int dt) =>
            dt <= 45 ? 0 : dt <= 85 ? 1 : dt <= 115 ? 2 : dt <= 160 ? 3 :
            dt <= 220 ? 4 : dt <= 320 ? 5 : dt <= 550 ? 6 : 7;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int RBucket(double r) =>
            r < 12 ? 0 : r < 28 ? 1 : r < 52 ? 2 : r < 85 ? 3 :
            r < 125 ? 4 : r < 175 ? 5 : r < 240 ? 6 : 7;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int LenBucket(double L) =>
            L < 45 ? 0 : L < 80 ? 1 : L < 120 ? 2 : L < 170 ? 3 :
            L < 230 ? 4 : L < 320 ? 5 : L < 450 ? 6 : 7;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int ExpDyBucket(double e) =>
            e < 5 ? 0 : e < 12 ? 1 : e < 22 ? 2 : e < 36 ? 3 : e < 54 ? 4 :
            e < 76 ? 5 : e < 102 ? 6 : e < 132 ? 7 : e < 168 ? 8 : e < 210 ? 9 : 10;

        private void EncBigPos(BinaryRangeEncoder? enc, ulong val, int cBase)
        {
            // val >= 1, up to 31 bits
            int msb = BitOperations.Log2(val);
            for (int b = 0; b < 31; b++)
            {
                int ig = msb > b ? 1 : 0;
                EncG(enc, cBase + b, ig, 5);
                if (ig == 0) break;
            }
            for (int bp = msb - 1; bp >= 0; bp--)
            {
                int bv = (int)((val >> bp) & 1UL);
                if (msb < 16) EncG(enc, cBase + 32 + msb * 16 + bp, bv, 5);
                else EncRaw(enc, bv, 1);
            }
        }

        private ulong DecBigPos(ref BinaryRangeDecoder dec, int cBase)
        {
            int msb = 0;
            for (int b = 0; b < 31; b++)
            {
                if (DecG(ref dec, cBase + b, 5) == 0) break;
                msb++;
            }
            ulong v = 1UL << msb;
            for (int bp = msb - 1; bp >= 0; bp--)
            {
                int bv = msb < 16 ? DecG(ref dec, cBase + 32 + msb * 16 + bp, 5) : DecRaw(ref dec, 1);
                if (bv != 0) v |= 1UL << bp;
            }
            return v;
        }

        private void EncTiming(BinaryRangeEncoder? enc, long dk, long err, ref long prevDk1, ref long prevDk2, ref int pe1, ref int pe2)
        {
            int c1 = (prevDk1 >= 0 && prevDk1 <= 15) ? (int)prevDk1 : 15;
            int c2 = (prevDk2 >= 0 && prevDk2 <= 15) ? (int)prevDk2 : 15;
            int isEq = dk == prevDk1 ? 1 : 0;
            EncMix(enc, 65000 + c1 * 16 + c2, 1300 + c1 * 4 + Math.Min(3, c2), isEq, 5, 4, 5);
            if (isEq == 0)
            {
                int cb = 65300 + (c1 * 8 + Math.Min(7, c2)) * 8;
                int neg = dk < 0 ? 1 : 0;
                EncG(enc, cb, neg, 5);
                ulong av = neg != 0 ? (ulong)(-dk) : (ulong)dk;
                if (av == 0) EncG(enc, cb + 1, 1, 5);
                else
                {
                    EncG(enc, cb + 1, 0, 5);
                    ulong v = av - 1;
                    if (v < 4)
                    {
                        EncG(enc, cb + 2, 1, 5);
                        int hi = (int)((v >> 1) & 1);
                        EncG(enc, cb + 3, hi, 5);
                        EncG(enc, cb + 4 + hi, (int)(v & 1), 5);
                    }
                    else
                    {
                        EncG(enc, cb + 2, 0, 5);
                        EncBigPos(enc, v - 3, 67000);
                    }
                }
            }

            int ef = err != 0 ? 1 : 0;
            EncMix(enc, 68000 + pe2 * 8 + pe1 * 4 + (c1 <= 2 ? 2 : 0) + isEq, 1400 + pe1 * 2 + isEq, ef, 5, 4, 6);
            if (ef != 0)
            {
                ulong aerr = err < 0 ? (ulong)(-err) : (ulong)err;
                int isPm1 = aerr == 1 ? 1 : 0;
                EncG(enc, 68040 + pe1, isPm1, 5);
                EncG(enc, 68050 + pe1, err < 0 ? 1 : 0, 5);
                if (isPm1 == 0) EncBigPos(enc, aerr - 1, 68100);
            }

            prevDk2 = prevDk1; prevDk1 = dk;
            pe2 = pe1; pe1 = ef;
        }

        private void DecTiming(ref BinaryRangeDecoder dec, out long dk, out long err, ref long prevDk1, ref long prevDk2, ref int pe1, ref int pe2)
        {
            int c1 = (prevDk1 >= 0 && prevDk1 <= 15) ? (int)prevDk1 : 15;
            int c2 = (prevDk2 >= 0 && prevDk2 <= 15) ? (int)prevDk2 : 15;
            int isEq = DecMix(ref dec, 65000 + c1 * 16 + c2, 1300 + c1 * 4 + Math.Min(3, c2), 5, 4, 5);
            if (isEq != 0)
            {
                dk = prevDk1;
            }
            else
            {
                int cb = 65300 + (c1 * 8 + Math.Min(7, c2)) * 8;
                int neg = DecG(ref dec, cb, 5);
                ulong av;
                if (DecG(ref dec, cb + 1, 5) != 0) av = 0;
                else if (DecG(ref dec, cb + 2, 5) != 0)
                {
                    int hi = DecG(ref dec, cb + 3, 5);
                    int lo = DecG(ref dec, cb + 4 + hi, 5);
                    av = (ulong)(1 + (hi << 1) + lo);
                }
                else
                {
                    av = DecBigPos(ref dec, 67000) + 4;
                }
                dk = neg != 0 ? -(long)av : (long)av;
            }

            int ef = DecMix(ref dec, 68000 + pe2 * 8 + pe1 * 4 + (c1 <= 2 ? 2 : 0) + isEq, 1400 + pe1 * 2 + isEq, 5, 4, 6);
            if (ef == 0)
            {
                err = 0;
            }
            else
            {
                int isPm1 = DecG(ref dec, 68040 + pe1, 5);
                int neg = DecG(ref dec, 68050 + pe1, 5);
                ulong aerr = isPm1 != 0 ? 1UL : (DecBigPos(ref dec, 68100) + 1UL);
                err = neg != 0 ? -(long)aerr : (long)aerr;
            }

            prevDk2 = prevDk1; prevDk1 = dk;
            pe2 = pe1; pe1 = ef;
        }

        private void EncSlSlidesAndTag(BinaryRangeEncoder? enc, int slides, byte slTag, ref int prevSlides1, ref int prevSlTag)
        {
            // slides (>= 1): 1 bit for == 1!
            int isOne = slides == 1 ? 1 : 0;
            EncMix(enc, 78100 + prevSlides1, 1450 + prevSlides1, isOne, 5, 4, 5);
            if (isOne == 0) EncUvarSmall(enc, slides - 2, 78110);
            prevSlides1 = isOne;

            // slTag (0..49): 0=LRU[0] (~50.5%), 1..31=LRU[1..31], 32=int, 33..40=f64 snap, 41..48=f32 snap, 49=raw f64
            int pCtx = prevSlTag == 0 ? 0 : (prevSlTag < 32 ? 1 : 2);
            int isLru0 = slTag == 0 ? 1 : 0;
            EncMix(enc, 78300 + pCtx, 1460 + pCtx, isLru0, 5, 4, 5);
            if (isLru0 == 0)
            {
                int isLru = slTag < 32 ? 1 : 0;
                EncMix(enc, 78310 + pCtx, 1470 + pCtx, isLru, 5, 4, 5);
                if (isLru != 0)
                {
                    int rank = slTag - 1; // 0..30
                    EncUvarSmall(enc, rank, 78320);
                }
                else
                {
                    // 32..49 -> 0..17: 0=int, 1..8=f64 snap, 9..16=f32 snap, 17=raw f64
                    int isRaw = slTag == 49 ? 1 : 0;
                    EncG(enc, 78500, isRaw, 5);
                    if (isRaw == 0)
                    {
                        int isInt = slTag == 32 ? 1 : 0;
                        EncG(enc, 78501, isInt, 5);
                        if (isInt == 0)
                        {
                            int isF32 = slTag >= 41 ? 1 : 0;
                            EncG(enc, 78502, isF32, 5);
                            int di = isF32 != 0 ? (slTag - 41) : (slTag - 33);
                            Enc3Bit(enc, di, 78510 + isF32 * 8);
                        }
                    }
                }
            }
            prevSlTag = slTag;
        }

        private void DecSlSlidesAndTag(ref BinaryRangeDecoder dec, out int slides, out byte slTag, ref int prevSlides1, ref int prevSlTag)
        {
            int isOne = DecMix(ref dec, 78100 + prevSlides1, 1450 + prevSlides1, 5, 4, 5);
            slides = isOne != 0 ? 1 : (DecUvarSmall(ref dec, 78110) + 2);
            prevSlides1 = isOne;

            int pCtx = prevSlTag == 0 ? 0 : (prevSlTag < 32 ? 1 : 2);
            if (DecMix(ref dec, 78300 + pCtx, 1460 + pCtx, 5, 4, 5) != 0)
            {
                slTag = 0;
            }
            else if (DecMix(ref dec, 78310 + pCtx, 1470 + pCtx, 5, 4, 5) != 0)
            {
                slTag = (byte)(DecUvarSmall(ref dec, 78320) + 1);
            }
            else if (DecG(ref dec, 78500, 5) != 0)
            {
                slTag = 49;
            }
            else if (DecG(ref dec, 78501, 5) != 0)
            {
                slTag = 32;
            }
            else
            {
                int isF32 = DecG(ref dec, 78502, 5);
                int di = Dec3Bit(ref dec, 78510 + isF32 * 8);
                slTag = (byte)((isF32 != 0 ? 41 : 33) + di);
            }
            prevSlTag = slTag;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int Hash2(int a, int b) => (int)((uint)((a * 73856093) ^ (b * 19349663)) & (HashSz - 1));

        public void EncodeMap(StdPrep prep, BinaryRangeEncoder? enc, bool shareLruSameSet = false)
        {
            ResetPerMap(shareLruSameSet, prep.Bm.BeatmapSetId);
            var objs = prep.Bm.HitObjects;
            int nObj = objs.Count;
            var tps = prep.Tps;
            var reds = prep.Reds;
            var segN = prep.SegN;
            int snapD = prep.SnapD;
            double sm = prep.SmUsed;
            bool kc = prep.KeepConverts;

            int[] histX = new int[nObj];
            int[] histY = new int[nObj];
            int objPos = 0;
            int activeJ = -1, activeMode = 0, activeFx = 0, activeFy = 0, streakLen = 0;

            int gti = 0, oi = 0, slIdx = 0, spIdx = 0;
            double curBl = reds[0].Bl, greenSv = 1.0;

            int px = 256, py = 192, p2x = 256, p2y = 192;
            int pEndT = nObj > 0 ? objs[0].Time : 0;
            int prevDt = 500, prevWasSl = 0;
            double rEmaS = 32.0, rEmaJ = 120.0, rEmaW = 180.0;
            int prevDx = 0, prevDy = 0, prevTx = 0, prevTy = 0;
            int pk1 = 0, pk2 = 0, pk3 = 0, ph1 = 0;
            long prevDk1 = 0, prevDk2 = 0;
            int pe1 = 0, pe2 = 0;
            int prevSlides1 = 1, prevSlTag = 0;

            for (int ri = 0; ri < segN.Length; ri++)
            {
                var (ro, rb) = reds[ri];
                long pk = 0;
                for (int c = 0; c < segN[ri]; c++)
                {
                    var o = objs[oi];
                    int t = o.Time;
                    long kGrid = (long)Math.Round((t - ro) * snapD / rb);
                    int tpPred = (int)(ro + kGrid * rb / snapD);
                    EncTiming(enc, kGrid - pk, t - tpPred, ref prevDk1, ref prevDk2, ref pe1, ref pe2);
                    pk = kGrid;
                    if (oi == 0) pEndT = t;
                    oi++;

                    while (gti < tps.Length && tps[gti].Offset <= t + 0.01)
                    {
                        var tp = tps[gti++];
                        if (tp.Uninherited) { curBl = tp.BeatLength; greenSv = 1.0; }
                        else greenSv = -100.0 / Math.Clamp(tp.BeatLength, -1000.0, -10.0);
                    }
                    int bph = (int)Math.Round((t - ro) * 4.0 / rb) & 15;
                    int dt = Math.Max(0, t - pEndT);
                    int dtb = DtBucket(dt);
                    int dtb4 = dt <= 85 ? 0 : dt <= 160 ? 1 : dt <= 320 ? 2 : 3;

                    // 1) Kind (0=Circle, 1=Slider, 2=Spinner)
                    int k = (int)o.Kind;
                    int ck = ((pk3 * 3 + pk2) * 3 + pk1) * 16 + dtb4 * 4 + (bph & 3);
                    int isC = k == 0 ? 1 : 0;
                    EncG(enc, ck * 2, isC, 5);
                    if (isC == 0) EncG(enc, ck * 2 + 1, k == 1 ? 1 : 0, 5);

                    // 2) HitSound (keepConverts)
                    int hs3 = 0;
                    if (kc)
                    {
                        hs3 = (o.HitSound & 14) >> 1;
                        int cHs = 1000 + (ph1 * 16 + (bph & 7) * 2 + (k == 1 ? 1 : 0)) * 8;
                        Enc3Bit(enc, hs3, cHs);
                        ph1 = hs3;
                    }
                    pk3 = pk2; pk2 = pk1; pk1 = k;

                    if (k == 2)
                    {
                        pEndT = t + prep.SpDurs[spIdx++];
                        prevWasSl = 0;
                        activeJ = -1; streakLen = 0;
                        continue;
                    }

                    // 3) (x, y) Multi-object D4-LZ77 + CABAC v4
                    int x = o.X, y = o.Y;
                    double rEst = dtb <= 2 ? rEmaS : (dtb <= 4 ? rEmaJ : rEmaW);
                    int rbkt = RBucket(rEst);
                    int cpx = Math.Clamp(px, 0, 512), cpy = Math.Clamp(py, 0, 384);
                    int trueDx = x - cpx, trueDy = y - cpy;

                    bool coded = false;
                    bool isSt = (x == px && y == py);
                    EncMix(enc, 3100 + dtb * 2 + prevWasSl, 16 + dtb * 2 + prevWasSl, isSt ? 1 : 0, 5, 4, 6);
                    if (isSt) { coded = true; activeJ = -1; streakLen = 0; }

                    // (b) Active multi-object LZ continuation!
                    if (!coded && activeJ >= 0 && activeJ < objPos)
                    {
                        int cx, cy;
                        if (activeMode == 1)
                        {
                            cx = activeFx != 0 ? 512 - histX[activeJ] : histX[activeJ];
                            cy = activeFy != 0 ? 384 - histY[activeJ] : histY[activeJ];
                        }
                        else
                        {
                            int odx = histX[activeJ] - histX[activeJ - 1];
                            int ody = histY[activeJ] - histY[activeJ - 1];
                            cx = histX[objPos - 1] + (activeFx != 0 ? -odx : odx);
                            cy = histY[objPos - 1] + (activeFy != 0 ? -ody : ody);
                        }
                        if (!(cx == px && cy == py))
                        {
                            bool hitC = (x == cx && y == cy);
                            int cIdx = (activeMode - 1) * 4 + Math.Min(3, streakLen);
                            EncMix(enc, 78000 + cIdx, 1250 + cIdx, hitC ? 1 : 0, 5, 4, 8);
                            if (hitC) { coded = true; activeJ++; streakLen++; }
                            else { activeJ = -1; streakLen = 0; }
                        }
                        else { activeJ = -1; streakLen = 0; }
                    }

                    // (c) Initiate new D4-LZ77 match from previous object point / delta!
                    if (!coded && objPos >= 1)
                    {
                        int pOx = histX[objPos - 1], pOy = histY[objPos - 1];
                        int ptTag = ((pOx + 1024) << 12) | (pOy + 1024);
                        int ptSl = Hash2(pOx, pOy);
                        if (_hPtTag[ptSl] == ptTag)
                        {
                            int j = _hPtIdx[ptSl];
                            if (j + 1 < objPos)
                            {
                                int cx = histX[j + 1], cy = histY[j + 1];
                                if (!(cx == px && cy == py))
                                {
                                    bool hit = (x == cx && y == cy);
                                    EncMix(enc, 3120 + dtb, 40 + dtb, hit ? 1 : 0, 5, 4, 8);
                                    if (hit) { coded = true; activeJ = j + 2; activeMode = 1; activeFx = 0; activeFy = 0; streakLen = 1; }
                                }
                            }
                        }
                        if (!coded)
                        {
                            int fx0 = pOx > 256 ? 1 : 0, fy0 = pOy > 192 ? 1 : 0;
                            int mpx = fx0 != 0 ? 512 - pOx : pOx, mpy = fy0 != 0 ? 384 - pOy : pOy;
                            int ptfTag = ((mpx + 1024) << 12) | (mpy + 1024);
                            int ptfSl = Hash2(mpx, mpy);
                            if (_hPtFTag[ptfSl] == ptfTag)
                            {
                                int j = _hPtFIdx[ptfSl];
                                byte fl = _hPtFFlags[ptfSl];
                                int fx = fx0 ^ (fl & 1), fy = fy0 ^ ((fl >> 1) & 1);
                                if ((fx != 0 || fy != 0) && j + 1 < objPos)
                                {
                                    int cx = fx != 0 ? 512 - histX[j + 1] : histX[j + 1];
                                    int cy = fy != 0 ? 384 - histY[j + 1] : histY[j + 1];
                                    if (!(cx == px && cy == py))
                                    {
                                        bool hit = (x == cx && y == cy);
                                        EncMix(enc, 78020 + dtb, 1260 + dtb, hit ? 1 : 0, 5, 4, 7);
                                        if (hit) { coded = true; activeJ = j + 2; activeMode = 1; activeFx = fx; activeFy = fy; streakLen = 1; }
                                    }
                                }
                            }
                        }
                        if (!coded && objPos >= 2)
                        {
                            int pOdx = pOx - histX[objPos - 2], pOdy = pOy - histY[objPos - 2];
                            int dTag = ((Math.Clamp(pOdx, -1024, 1024) + 1024) << 12) | (Math.Clamp(pOdy, -1024, 1024) + 1024);
                            int dSl = Hash2(pOdx, pOdy);
                            if (_hDelTag[dSl] == dTag)
                            {
                                int j = _hDelIdx[dSl];
                                if (j + 1 < objPos)
                                {
                                    int cx = pOx + (histX[j + 1] - histX[j]);
                                    int cy = pOy + (histY[j + 1] - histY[j]);
                                    if (!(cx == px && cy == py))
                                    {
                                        bool hit = (x == cx && y == cy);
                                        EncMix(enc, 3130 + dtb, 50 + dtb, hit ? 1 : 0, 5, 4, 8);
                                        if (hit) { coded = true; activeJ = j + 2; activeMode = 2; activeFx = 0; activeFy = 0; streakLen = 1; }
                                    }
                                }
                            }
                            if (!coded)
                            {
                                int sx0 = pOdx < 0 ? 1 : 0, sy0 = pOdy < 0 ? 1 : 0;
                                int adx0 = sx0 != 0 ? -pOdx : pOdx, ady0 = sy0 != 0 ? -pOdy : pOdy;
                                int dfTag = (Math.Min(2047, adx0) << 12) | Math.Min(2047, ady0);
                                int dfSl = Hash2(adx0, ady0);
                                if (_hDelFTag[dfSl] == dfTag)
                                {
                                    int j = _hDelFIdx[dfSl];
                                    byte fl = _hDelFFlags[dfSl];
                                    int fx = sx0 ^ (fl & 1), fy = sy0 ^ ((fl >> 1) & 1);
                                    if ((fx != 0 || fy != 0) && j + 1 < objPos)
                                    {
                                        int odx = histX[j + 1] - histX[j], ody = histY[j + 1] - histY[j];
                                        int cx = pOx + (fx != 0 ? -odx : odx);
                                        int cy = pOy + (fy != 0 ? -ody : ody);
                                        if (!(cx == px && cy == py))
                                        {
                                            bool hit = (x == cx && y == cy);
                                            EncMix(enc, 78030 + dtb, 1270 + dtb, hit ? 1 : 0, 5, 4, 7);
                                            if (hit) { coded = true; activeJ = j + 2; activeMode = 2; activeFx = fx; activeFy = fy; streakLen = 1; }
                                        }
                                    }
                                }
                            }
                        }
                    }

                    // (d) Bounce p2 & (e) Mirror
                    if (!coded && !(p2x == px && p2y == py))
                    {
                        bool isP2 = (x == p2x && y == p2y);
                        EncMix(enc, 3140 + dtb, 60 + dtb, isP2 ? 1 : 0, 5, 4, 7);
                        if (isP2) coded = true;
                    }
                    if (!coded)
                    {
                        int mx = 512 - cpx, my = 384 - cpy;
                        bool isMx = (x == mx && y == cpy), isMy = (x == cpx && y == my), isMxy = (x == mx && y == my);
                        bool isMir = isMx || isMy || isMxy;
                        EncMix(enc, 3150 + dtb, 70 + dtb, isMir ? 1 : 0, 5, 4, 7);
                        if (isMir)
                        {
                            EncG(enc, 3160, isMx ? 1 : 0, 5);
                            if (!isMx) EncG(enc, 3161, isMy ? 1 : 0, 5);
                            coded = true;
                        }
                    }
                    if (!coded)
                    {
                        bool inB = (x >= 0 && x <= 512 && y >= 0 && y <= 384);
                        EncG(enc, 3165, inB ? 1 : 0, 6);
                        if (!inB) { EncRaw(enc, x + 1024, 12); EncRaw(enc, y + 1024, 12); }
                        else
                        {
                            ComputeXyPred(dtb, prevWasSl, prevDt, cpx, cpy, prevDx, prevDy, prevTx, prevTy, rEst, out int predX, out int predY);
                            EncodeXyMain(enc, x, y, predX, predY, cpx, cpy, prevDx, prevDy, dtb, rbkt, rEst);
                        }
                    }

                    // Update D4-LZ77 hashes with objPos - 1!
                    if (objPos >= 1)
                    {
                        int pOx = histX[objPos - 1], pOy = histY[objPos - 1];
                        int ptSl = Hash2(pOx, pOy);
                        _hPtTag[ptSl] = ((pOx + 1024) << 12) | (pOy + 1024); _hPtIdx[ptSl] = objPos - 1;
                        int fx0 = pOx > 256 ? 1 : 0, fy0 = pOy > 192 ? 1 : 0;
                        int mpx = fx0 != 0 ? 512 - pOx : pOx, mpy = fy0 != 0 ? 384 - pOy : pOy;
                        int ptfSl = Hash2(mpx, mpy);
                        _hPtFTag[ptfSl] = ((mpx + 1024) << 12) | (mpy + 1024);
                        _hPtFIdx[ptfSl] = objPos - 1; _hPtFFlags[ptfSl] = (byte)(fx0 | (fy0 << 1));
                        if (objPos >= 2)
                        {
                            int pOdx = pOx - histX[objPos - 2], pOdy = pOy - histY[objPos - 2];
                            int dSl = Hash2(pOdx, pOdy);
                            _hDelTag[dSl] = ((Math.Clamp(pOdx, -1024, 1024) + 1024) << 12) | (Math.Clamp(pOdy, -1024, 1024) + 1024);
                            _hDelIdx[dSl] = objPos - 1;
                            int sx0 = pOdx < 0 ? 1 : 0, sy0 = pOdy < 0 ? 1 : 0;
                            int adx0 = sx0 != 0 ? -pOdx : pOdx, ady0 = sy0 != 0 ? -pOdy : pOdy;
                            int dfSl = Hash2(adx0, ady0);
                            _hDelFTag[dfSl] = (Math.Min(2047, adx0) << 12) | Math.Min(2047, ady0);
                            _hDelFIdx[dfSl] = objPos - 1; _hDelFFlags[dfSl] = (byte)(sx0 | (sy0 << 1));
                        }
                    }
                    histX[objPos] = x; histY[objPos] = y; objPos++;

                    double dist = Math.Sqrt((double)trueDx * trueDx + (double)trueDy * trueDy);
                    if (!isSt)
                    {
                        if (dtb <= 2) rEmaS = 0.75 * rEmaS + 0.25 * dist;
                        else if (dtb <= 4) rEmaJ = 0.75 * rEmaJ + 0.25 * dist;
                        else rEmaW = 0.75 * rEmaW + 0.25 * dist;
                    }

                    // 4) Slider: slides + sl_lt + geometry + edgeSounds!
                    int nextPx = x, nextPy = y, nextTanX = 0, nextTanY = 0, nextEndT = t;
                    if (k == 1)
                    {
                        int slides = prep.SlSlides[slIdx];
                        byte slTag = prep.SlTags[slIdx];
                        double L = prep.SlLens[slIdx];
                        slIdx++;
                        EncSlSlidesAndTag(enc, slides, slTag, ref prevSlides1, ref prevSlTag);
                        EncodeSliderGeo(enc, x, y, o.CurveType, o.Points!, L, trueDx, trueDy);

                        if (kc)
                        {
                            byte hsWfc = (byte)(hs3 << 1);
                            bool diff = false;
                            if (o.HasEdgeSounds && o.EdgeSounds != null)
                            {
                                for (int ei = 0; ei < o.EdgeSounds.Length; ei++)
                                    if (o.EdgeSounds[ei] != hsWfc) { diff = true; break; }
                            }
                            EncG(enc, 2900 + hs3, diff ? 1 : 0, 5);
                            if (diff)
                            {
                                int pes = hs3;
                                for (int ei = 0; ei < o.EdgeSounds!.Length; ei++)
                                {
                                    int ev = o.EdgeSounds[ei] >> 1;
                                    Enc3Bit(enc, ev, 2912 + pes * 8);
                                    pes = ev;
                                }
                            }
                        }

                        double dur = L / (sm * 100.0 * greenSv) * curBl * slides;
                        nextEndT = (int)Math.Round(t + dur);
                        ComputeSliderTailAndTan(x, y, o.CurveType, o.Points!, slides, L, out nextPx, out nextPy, out nextTanX, out nextTanY);
                    }

                    prevDx = trueDx; prevDy = trueDy;
                    prevTx = nextTanX; prevTy = nextTanY;
                    p2x = px; p2y = py;
                    px = nextPx; py = nextPy;
                    pEndT = nextEndT; prevDt = dt; prevWasSl = k == 1 ? 1 : 0;
                }
            }
        }

        public void DecodeMapFull(
            DecodedBeatmap bm,
            int nObj,
            int[] segN,
            (double Off, double Bl)[] reds,
            int snapD,
            byte[] slLk,
            byte[] slLf,
            int[] spDurs,
            double sm,
            bool kc,
            int setId,
            ref BinaryRangeDecoder dec,
            bool shareLruSameSet = false)
        {
            ResetPerMap(shareLruSameSet, setId);
            bm.HitObjects.Capacity = nObj;
            var tps = bm.TimingPoints;

            int[] histX = new int[nObj];
            int[] histY = new int[nObj];
            int objPos = 0;
            int activeJ = -1, activeMode = 0, activeFx = 0, activeFy = 0, streakLen = 0;

            int gti = 0, oi = 0, spIdx = 0, lkPos = 0, lfPos = 0;
            double curBl = reds[0].Bl, greenSv = 1.0;
            var lenLru = new List<long>(32);

            int px = 256, py = 192, p2x = 256, p2y = 192;
            int pEndT = 0;
            int prevDt = 500, prevWasSl = 0;
            double rEmaS = 32.0, rEmaJ = 120.0, rEmaW = 180.0;
            int prevDx = 0, prevDy = 0, prevTx = 0, prevTy = 0;
            int pk1 = 0, pk2 = 0, pk3 = 0, ph1 = 0;
            long prevDk1 = 0, prevDk2 = 0;
            int pe1 = 0, pe2 = 0;
            int prevSlides1 = 1, prevSlTag = 0;

            for (int ri = 0; ri < segN.Length; ri++)
            {
                var (ro, rb) = reds[ri];
                long pk = 0;
                for (int c = 0; c < segN[ri]; c++)
                {
                    DecTiming(ref dec, out long dk, out long err, ref prevDk1, ref prevDk2, ref pe1, ref pe2);
                    pk += dk;
                    int t = (int)(ro + pk * rb / snapD) + (int)err;
                    if (oi == 0) pEndT = t;
                    oi++;

                    while (gti < tps.Count && tps[gti].Offset <= t + 0.01)
                    {
                        var tp = tps[gti++];
                        if (tp.Uninherited) { curBl = tp.BeatLength; greenSv = 1.0; }
                        else greenSv = -100.0 / Math.Clamp(tp.BeatLength, -1000.0, -10.0);
                    }
                    int bph = (int)Math.Round((t - ro) * 4.0 / rb) & 15;
                    int dt = Math.Max(0, t - pEndT);
                    int dtb = DtBucket(dt);
                    int dtb4 = dt <= 85 ? 0 : dt <= 160 ? 1 : dt <= 320 ? 2 : 3;

                    // 1) Kind
                    int ck = ((pk3 * 3 + pk2) * 3 + pk1) * 16 + dtb4 * 4 + (bph & 3);
                    int k = DecG(ref dec, ck * 2, 5) != 0 ? 0 : (DecG(ref dec, ck * 2 + 1, 5) != 0 ? 1 : 2);

                    // 2) HitSound
                    int hs3 = 0;
                    if (kc)
                    {
                        int cHs = 1000 + (ph1 * 16 + (bph & 7) * 2 + (k == 1 ? 1 : 0)) * 8;
                        hs3 = Dec3Bit(ref dec, cHs);
                        ph1 = hs3;
                    }
                    byte hsWfc = (byte)(hs3 << 1);
                    pk3 = pk2; pk2 = pk1; pk1 = k;

                    if (k == 2)
                    {
                        int endT = t + spDurs[spIdx++];
                        bm.HitObjects.Add(new DecodedHitObject
                        {
                            Kind = ObjectKind.Spinner, Time = t, X = 256, Y = 192, HitSoundWfc = hsWfc, EndTime = endT,
                        });
                        pEndT = endT;
                        prevWasSl = 0;
                        activeJ = -1; streakLen = 0;
                        continue;
                    }

                    // 3) (x, y)
                    double rEst = dtb <= 2 ? rEmaS : (dtb <= 4 ? rEmaJ : rEmaW);
                    int rbkt = RBucket(rEst);
                    int cpx = Math.Clamp(px, 0, 512), cpy = Math.Clamp(py, 0, 384);

                    int x = 0, y = 0;
                    bool coded = false;
                    bool isSt = DecMix(ref dec, 3100 + dtb * 2 + prevWasSl, 16 + dtb * 2 + prevWasSl, 5, 4, 6) != 0;
                    if (isSt) { x = px; y = py; coded = true; activeJ = -1; streakLen = 0; }

                    if (!coded && activeJ >= 0 && activeJ < objPos)
                    {
                        int cx, cy;
                        if (activeMode == 1)
                        {
                            cx = activeFx != 0 ? 512 - histX[activeJ] : histX[activeJ];
                            cy = activeFy != 0 ? 384 - histY[activeJ] : histY[activeJ];
                        }
                        else
                        {
                            int odx = histX[activeJ] - histX[activeJ - 1];
                            int ody = histY[activeJ] - histY[activeJ - 1];
                            cx = histX[objPos - 1] + (activeFx != 0 ? -odx : odx);
                            cy = histY[objPos - 1] + (activeFy != 0 ? -ody : ody);
                        }
                        if (!(cx == px && cy == py))
                        {
                            int cIdx = (activeMode - 1) * 4 + Math.Min(3, streakLen);
                            if (DecMix(ref dec, 78000 + cIdx, 1250 + cIdx, 5, 4, 8) != 0)
                            {
                                x = cx; y = cy; coded = true; activeJ++; streakLen++;
                            }
                            else { activeJ = -1; streakLen = 0; }
                        }
                        else { activeJ = -1; streakLen = 0; }
                    }

                    if (!coded && objPos >= 1)
                    {
                        int pOx = histX[objPos - 1], pOy = histY[objPos - 1];
                        int ptTag = ((pOx + 1024) << 12) | (pOy + 1024);
                        int ptSl = Hash2(pOx, pOy);
                        if (_hPtTag[ptSl] == ptTag)
                        {
                            int j = _hPtIdx[ptSl];
                            if (j + 1 < objPos)
                            {
                                int cx = histX[j + 1], cy = histY[j + 1];
                                if (!(cx == px && cy == py))
                                {
                                    if (DecMix(ref dec, 3120 + dtb, 40 + dtb, 5, 4, 8) != 0)
                                    {
                                        x = cx; y = cy; coded = true; activeJ = j + 2; activeMode = 1; activeFx = 0; activeFy = 0; streakLen = 1;
                                    }
                                }
                            }
                        }
                        if (!coded)
                        {
                            int fx0 = pOx > 256 ? 1 : 0, fy0 = pOy > 192 ? 1 : 0;
                            int mpx = fx0 != 0 ? 512 - pOx : pOx, mpy = fy0 != 0 ? 384 - pOy : pOy;
                            int ptfTag = ((mpx + 1024) << 12) | (mpy + 1024);
                            int ptfSl = Hash2(mpx, mpy);
                            if (_hPtFTag[ptfSl] == ptfTag)
                            {
                                int j = _hPtFIdx[ptfSl];
                                byte fl = _hPtFFlags[ptfSl];
                                int fx = fx0 ^ (fl & 1), fy = fy0 ^ ((fl >> 1) & 1);
                                if ((fx != 0 || fy != 0) && j + 1 < objPos)
                                {
                                    int cx = fx != 0 ? 512 - histX[j + 1] : histX[j + 1];
                                    int cy = fy != 0 ? 384 - histY[j + 1] : histY[j + 1];
                                    if (!(cx == px && cy == py))
                                    {
                                        if (DecMix(ref dec, 78020 + dtb, 1260 + dtb, 5, 4, 7) != 0)
                                        {
                                            x = cx; y = cy; coded = true; activeJ = j + 2; activeMode = 1; activeFx = fx; activeFy = fy; streakLen = 1;
                                        }
                                    }
                                }
                            }
                        }
                        if (!coded && objPos >= 2)
                        {
                            int pOdx = pOx - histX[objPos - 2], pOdy = pOy - histY[objPos - 2];
                            int dTag = ((Math.Clamp(pOdx, -1024, 1024) + 1024) << 12) | (Math.Clamp(pOdy, -1024, 1024) + 1024);
                            int dSl = Hash2(pOdx, pOdy);
                            if (_hDelTag[dSl] == dTag)
                            {
                                int j = _hDelIdx[dSl];
                                if (j + 1 < objPos)
                                {
                                    int cx = pOx + (histX[j + 1] - histX[j]);
                                    int cy = pOy + (histY[j + 1] - histY[j]);
                                    if (!(cx == px && cy == py))
                                    {
                                        if (DecMix(ref dec, 3130 + dtb, 50 + dtb, 5, 4, 8) != 0)
                                        {
                                            x = cx; y = cy; coded = true; activeJ = j + 2; activeMode = 2; activeFx = 0; activeFy = 0; streakLen = 1;
                                        }
                                    }
                                }
                            }
                            if (!coded)
                            {
                                int sx0 = pOdx < 0 ? 1 : 0, sy0 = pOdy < 0 ? 1 : 0;
                                int adx0 = sx0 != 0 ? -pOdx : pOdx, ady0 = sy0 != 0 ? -pOdy : pOdy;
                                int dfTag = (Math.Min(2047, adx0) << 12) | Math.Min(2047, ady0);
                                int dfSl = Hash2(adx0, ady0);
                                if (_hDelFTag[dfSl] == dfTag)
                                {
                                    int j = _hDelFIdx[dfSl];
                                    byte fl = _hDelFFlags[dfSl];
                                    int fx = sx0 ^ (fl & 1), fy = sy0 ^ ((fl >> 1) & 1);
                                    if ((fx != 0 || fy != 0) && j + 1 < objPos)
                                    {
                                        int odx = histX[j + 1] - histX[j], ody = histY[j + 1] - histY[j];
                                        int cx = pOx + (fx != 0 ? -odx : odx);
                                        int cy = pOy + (fy != 0 ? -ody : ody);
                                        if (!(cx == px && cy == py))
                                        {
                                            if (DecMix(ref dec, 78030 + dtb, 1270 + dtb, 5, 4, 7) != 0)
                                            {
                                                x = cx; y = cy; coded = true; activeJ = j + 2; activeMode = 2; activeFx = fx; activeFy = fy; streakLen = 1;
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }

                    if (!coded && !(p2x == px && p2y == py))
                    {
                        if (DecMix(ref dec, 3140 + dtb, 60 + dtb, 5, 4, 7) != 0) { x = p2x; y = p2y; coded = true; }
                    }
                    if (!coded)
                    {
                        if (DecMix(ref dec, 3150 + dtb, 70 + dtb, 5, 4, 7) != 0)
                        {
                            int mx = 512 - cpx, my = 384 - cpy;
                            if (DecG(ref dec, 3160, 5) != 0) { x = mx; y = cpy; }
                            else if (DecG(ref dec, 3161, 5) != 0) { x = cpx; y = my; }
                            else { x = mx; y = my; }
                            coded = true;
                        }
                    }
                    if (!coded)
                    {
                        if (DecG(ref dec, 3165, 6) == 0)
                        {
                            x = DecRaw(ref dec, 12) - 1024;
                            y = DecRaw(ref dec, 12) - 1024;
                        }
                        else
                        {
                            ComputeXyPred(dtb, prevWasSl, prevDt, cpx, cpy, prevDx, prevDy, prevTx, prevTy, rEst, out int predX, out int predY);
                            DecodeXyMain(ref dec, predX, predY, cpx, cpy, prevDx, prevDy, dtb, rbkt, rEst, out x, out y);
                        }
                    }

                    if (objPos >= 1)
                    {
                        int pOx = histX[objPos - 1], pOy = histY[objPos - 1];
                        int ptSl = Hash2(pOx, pOy);
                        _hPtTag[ptSl] = ((pOx + 1024) << 12) | (pOy + 1024); _hPtIdx[ptSl] = objPos - 1;
                        int fx0 = pOx > 256 ? 1 : 0, fy0 = pOy > 192 ? 1 : 0;
                        int mpx = fx0 != 0 ? 512 - pOx : pOx, mpy = fy0 != 0 ? 384 - pOy : pOy;
                        int ptfSl = Hash2(mpx, mpy);
                        _hPtFTag[ptfSl] = ((mpx + 1024) << 12) | (mpy + 1024);
                        _hPtFIdx[ptfSl] = objPos - 1; _hPtFFlags[ptfSl] = (byte)(fx0 | (fy0 << 1));
                        if (objPos >= 2)
                        {
                            int pOdx = pOx - histX[objPos - 2], pOdy = pOy - histY[objPos - 2];
                            int dSl = Hash2(pOdx, pOdy);
                            _hDelTag[dSl] = ((Math.Clamp(pOdx, -1024, 1024) + 1024) << 12) | (Math.Clamp(pOdy, -1024, 1024) + 1024);
                            _hDelIdx[dSl] = objPos - 1;
                            int sx0 = pOdx < 0 ? 1 : 0, sy0 = pOdy < 0 ? 1 : 0;
                            int adx0 = sx0 != 0 ? -pOdx : pOdx, ady0 = sy0 != 0 ? -pOdy : pOdy;
                            int dfSl = Hash2(adx0, ady0);
                            _hDelFTag[dfSl] = (Math.Min(2047, adx0) << 12) | Math.Min(2047, ady0);
                            _hDelFIdx[dfSl] = objPos - 1; _hDelFFlags[dfSl] = (byte)(sx0 | (sy0 << 1));
                        }
                    }
                    histX[objPos] = x; histY[objPos] = y; objPos++;

                    int trueDx = x - cpx, trueDy = y - cpy;
                    double dist = Math.Sqrt((double)trueDx * trueDx + (double)trueDy * trueDy);
                    if (!isSt)
                    {
                        if (dtb <= 2) rEmaS = 0.75 * rEmaS + 0.25 * dist;
                        else if (dtb <= 4) rEmaJ = 0.75 * rEmaJ + 0.25 * dist;
                        else rEmaW = 0.75 * rEmaW + 0.25 * dist;
                    }

                    int nextPx = x, nextPy = y, nextTanX = 0, nextTanY = 0, nextEndT = t;
                    if (k == 0)
                    {
                        bm.HitObjects.Add(new DecodedHitObject { Kind = ObjectKind.Circle, Time = t, X = x, Y = y, HitSoundWfc = hsWfc });
                    }
                    else
                    {
                        DecSlSlidesAndTag(ref dec, out int slides, out byte slTag, ref prevSlides1, ref prevSlTag);
                        double L = DecodeSliderLength(slTag, sm, greenSv, lenLru, slLk, ref lkPos, slLf, ref lfPos);
                        DecodeSliderGeo(ref dec, x, y, L, trueDx, trueDy, out byte ct, out PointI[] pts);

                        byte[]? esArr = null;
                        if (kc)
                        {
                            esArr = new byte[slides + 1];
                            if (DecG(ref dec, 2900 + hs3, 5) != 0)
                            {
                                int pes = hs3;
                                for (int ei = 0; ei < esArr.Length; ei++)
                                {
                                    int ev = Dec3Bit(ref dec, 2912 + pes * 8);
                                    esArr[ei] = (byte)(ev << 1);
                                    pes = ev;
                                }
                            }
                            else Array.Fill(esArr, hsWfc);
                        }

                        bm.HitObjects.Add(new DecodedHitObject
                        {
                            Kind = ObjectKind.Slider, Time = t, X = x, Y = y, HitSoundWfc = hsWfc,
                            CurveType = ct, Points = pts, Slides = slides, Length = L, EdgeSoundsWfc = esArr,
                        });

                        double dur = L / (sm * 100.0 * greenSv) * curBl * slides;
                        nextEndT = (int)Math.Round(t + dur);
                        ComputeSliderTailAndTan(x, y, ct, pts, slides, L, out nextPx, out nextPy, out nextTanX, out nextTanY);
                    }

                    prevDx = trueDx; prevDy = trueDy;
                    prevTx = nextTanX; prevTy = nextTanY;
                    p2x = px; p2y = py;
                    px = nextPx; py = nextPy;
                    pEndT = nextEndT; prevDt = dt; prevWasSl = k == 1 ? 1 : 0;
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ComputeXyPred(
            int dtb, int prevWasSl, int prevDt, int cpx, int cpy,
            int prevDx, int prevDy, int prevTx, int prevTy, double rEst,
            out int predX, out int predY)
        {
            if (dtb <= 2)
            {
                if (prevWasSl != 0 && (Math.Abs(prevTx) + Math.Abs(prevTy)) > 0)
                {
                    double sc = Math.Min(rEst, 36.0) / 32.0 * 0.65;
                    predX = Math.Clamp(cpx + (int)Math.Round(prevTx * sc), 0, 512);
                    predY = Math.Clamp(cpy + (int)Math.Round(prevTy * sc), 0, 384);
                }
                else if (prevDt <= 115 && (Math.Abs(prevDx) + Math.Abs(prevDy)) <= 70)
                {
                    predX = Math.Clamp(cpx + (prevDx * 3) / 8, 0, 512);
                    predY = Math.Clamp(cpy + (prevDy * 3) / 8, 0, 384);
                }
                else { predX = cpx; predY = cpy; }
            }
            else if (dtb == 7)
            {
                predX = (cpx + 256) >> 1;
                predY = (cpy + 192) >> 1;
            }
            else { predX = cpx; predY = cpy; }
        }

        private void EncodeXyMain(BinaryRangeEncoder? enc, int x, int y, int predX, int predY,
            int cpx, int cpy, int prevDx, int prevDy, int dtb, int rb, double rEst)
        {
            // --- X in [0..512] ---
            int dx = x - predX;
            EncMix(enc, 3300 + dtb * 8 + rb, 100 + dtb * 8 + rb, dx == 0 ? 1 : 0, 5, 4, 4);
            if (dx != 0)
            {
                int xz = Math.Min(7, predX >> 6);
                int psx = prevDx < 0 ? 0 : (prevDx > 0 ? 2 : 1);
                int neg = dx < 0 ? 1 : 0;
                if (predX > 0 && predX < 512) EncG(enc, 3400 + xz * 24 + dtb * 3 + psx, neg, 5);
                int adx = neg != 0 ? -dx : dx;
                int maxAdx = neg != 0 ? predX : (512 - predX);
                int maxMsb = maxAdx > 1 ? BitOperations.Log2((uint)maxAdx) : 0;
                int msb = adx > 1 ? BitOperations.Log2((uint)adx) : 0;
                int bmg = 3700 + (dtb * 8 + rb) * 10;
                int bmm = 200 + dtb * 10;
                for (int b = 0; b < maxMsb; b++)
                {
                    int ig = msb > b ? 1 : 0;
                    EncMix(enc, bmg + b, bmm + b, ig, 5, 4, 4);
                    if (ig == 0) break;
                }
                int prefix = 1 << msb;
                for (int bp = msb - 1; bp >= 0; bp--)
                {
                    int bv = (adx >> bp) & 1;
                    if ((prefix | (1 << bp)) <= maxAdx)
                    {
                        if (bp >= 3) EncG(enc, 4500 + dtb * 72 + msb * 8 + bp, bv, 5);
                        else
                        {
                            int cand0 = neg != 0 ? predX - prefix : predX + prefix;
                            int mask = (1 << (bp + 1)) - 1;
                            int alAbs = (cand0 & mask) == 0 ? 1 : 0;
                            int alDel = ((cand0 - cpx) & mask) == 0 ? 1 : 0;
                            int idx = bp * 8 + alAbs * 4 + alDel * 2 + (dtb <= 2 ? 1 : 0);
                            EncMix(enc, 5200 + idx, 400 + idx, bv, 5, 3, 10);
                        }
                    }
                    if (bv != 0) prefix |= 1 << bp;
                }
            }

            // --- Y in [0..384] conditioned on |x - cpx| and R_est ---
            int trueDx = x - cpx;
            double remR2 = rEst * rEst - (double)trueDx * trueDx;
            int eyb = ExpDyBucket(remR2 > 0.0 ? Math.Sqrt(remR2) : 0.0);
            int dy = y - predY;
            EncMix(enc, 5400 + dtb * 24 + eyb * 2 + (dx == 0 ? 1 : 0), 500 + dtb * 12 + eyb, dy == 0 ? 1 : 0, 5, 4, 4);
            if (dy != 0)
            {
                int yz = Math.Min(7, predY / 49);
                int psy = prevDy < 0 ? 0 : (prevDy > 0 ? 2 : 1);
                int neg = dy < 0 ? 1 : 0;
                if (predY > 0 && predY < 384) EncG(enc, 5700 + yz * 24 + dtb * 3 + psy, neg, 5);
                int ady = neg != 0 ? -dy : dy;
                int maxAdy = neg != 0 ? predY : (384 - predY);
                int maxMsb = maxAdy > 1 ? BitOperations.Log2((uint)maxAdy) : 0;
                int msb = ady > 1 ? BitOperations.Log2((uint)ady) : 0;
                int bmg = 6000 + (dtb * 11 + eyb) * 10;
                int bmm = 700 + dtb * 10;
                for (int b = 0; b < maxMsb; b++)
                {
                    int ig = msb > b ? 1 : 0;
                    EncMix(enc, bmg + b, bmm + b, ig, 5, 4, 3);
                    if (ig == 0) break;
                }
                int prefix = 1 << msb;
                int xg4 = (x & 3) == 0 ? 1 : 0;
                for (int bp = msb - 1; bp >= 0; bp--)
                {
                    int bv = (ady >> bp) & 1;
                    if ((prefix | (1 << bp)) <= maxAdy)
                    {
                        if (bp >= 3) EncG(enc, 7100 + eyb * 72 + msb * 8 + bp, bv, 5);
                        else
                        {
                            int cand0 = neg != 0 ? predY - prefix : predY + prefix;
                            int mask = (1 << (bp + 1)) - 1;
                            int alAbs = (cand0 & mask) == 0 ? 1 : 0;
                            int alDel = ((cand0 - cpy) & mask) == 0 ? 1 : 0;
                            int idx = bp * 16 + alAbs * 8 + alDel * 4 + xg4 * 2 + (dtb <= 2 ? 1 : 0);
                            EncMix(enc, 8200 + idx, 800 + idx, bv, 5, 3, 10);
                        }
                    }
                    if (bv != 0) prefix |= 1 << bp;
                }
            }
        }

        private void DecodeXyMain(ref BinaryRangeDecoder dec, int predX, int predY,
            int cpx, int cpy, int prevDx, int prevDy, int dtb, int rb, double rEst,
            out int x, out int y)
        {
            // --- X ---
            int dx;
            if (DecMix(ref dec, 3300 + dtb * 8 + rb, 100 + dtb * 8 + rb, 5, 4, 4) != 0)
            {
                dx = 0;
            }
            else
            {
                int xz = Math.Min(7, predX >> 6);
                int psx = prevDx < 0 ? 0 : (prevDx > 0 ? 2 : 1);
                int neg = (predX > 0 && predX < 512) ? DecG(ref dec, 3400 + xz * 24 + dtb * 3 + psx, 5) : (predX == 512 ? 1 : 0);
                int maxAdx = neg != 0 ? predX : (512 - predX);
                int maxMsb = maxAdx > 1 ? BitOperations.Log2((uint)maxAdx) : 0;
                int bmg = 3700 + (dtb * 8 + rb) * 10;
                int bmm = 200 + dtb * 10;
                int msb = 0;
                for (int b = 0; b < maxMsb; b++)
                {
                    if (DecMix(ref dec, bmg + b, bmm + b, 5, 4, 4) == 0) break;
                    msb++;
                }
                int prefix = 1 << msb;
                for (int bp = msb - 1; bp >= 0; bp--)
                {
                    int bv = 0;
                    if ((prefix | (1 << bp)) <= maxAdx)
                    {
                        if (bp >= 3) bv = DecG(ref dec, 4500 + dtb * 72 + msb * 8 + bp, 5);
                        else
                        {
                            int cand0 = neg != 0 ? predX - prefix : predX + prefix;
                            int mask = (1 << (bp + 1)) - 1;
                            int alAbs = (cand0 & mask) == 0 ? 1 : 0;
                            int alDel = ((cand0 - cpx) & mask) == 0 ? 1 : 0;
                            int idx = bp * 8 + alAbs * 4 + alDel * 2 + (dtb <= 2 ? 1 : 0);
                            bv = DecMix(ref dec, 5200 + idx, 400 + idx, 5, 3, 10);
                        }
                    }
                    if (bv != 0) prefix |= 1 << bp;
                }
                dx = neg != 0 ? -prefix : prefix;
            }
            x = predX + dx;

            // --- Y ---
            int trueDx = x - cpx;
            double remR2 = rEst * rEst - (double)trueDx * trueDx;
            int eyb = ExpDyBucket(remR2 > 0.0 ? Math.Sqrt(remR2) : 0.0);
            int dy;
            if (DecMix(ref dec, 5400 + dtb * 24 + eyb * 2 + (dx == 0 ? 1 : 0), 500 + dtb * 12 + eyb, 5, 4, 4) != 0)
            {
                dy = 0;
            }
            else
            {
                int yz = Math.Min(7, predY / 49);
                int psy = prevDy < 0 ? 0 : (prevDy > 0 ? 2 : 1);
                int neg = (predY > 0 && predY < 384) ? DecG(ref dec, 5700 + yz * 24 + dtb * 3 + psy, 5) : (predY == 384 ? 1 : 0);
                int maxAdy = neg != 0 ? predY : (384 - predY);
                int maxMsb = maxAdy > 1 ? BitOperations.Log2((uint)maxAdy) : 0;
                int bmg = 6000 + (dtb * 11 + eyb) * 10;
                int bmm = 700 + dtb * 10;
                int msb = 0;
                for (int b = 0; b < maxMsb; b++)
                {
                    if (DecMix(ref dec, bmg + b, bmm + b, 5, 4, 3) == 0) break;
                    msb++;
                }
                int prefix = 1 << msb;
                int xg4 = (x & 3) == 0 ? 1 : 0;
                for (int bp = msb - 1; bp >= 0; bp--)
                {
                    int bv = 0;
                    if ((prefix | (1 << bp)) <= maxAdy)
                    {
                        if (bp >= 3) bv = DecG(ref dec, 7100 + eyb * 72 + msb * 8 + bp, 5);
                        else
                        {
                            int cand0 = neg != 0 ? predY - prefix : predY + prefix;
                            int mask = (1 << (bp + 1)) - 1;
                            int alAbs = (cand0 & mask) == 0 ? 1 : 0;
                            int alDel = ((cand0 - cpy) & mask) == 0 ? 1 : 0;
                            int idx = bp * 16 + alAbs * 8 + alDel * 4 + xg4 * 2 + (dtb <= 2 ? 1 : 0);
                            bv = DecMix(ref dec, 8200 + idx, 800 + idx, 5, 3, 10);
                        }
                    }
                    if (bv != 0) prefix |= 1 << bp;
                }
                dy = neg != 0 ? -prefix : prefix;
            }
            y = predY + dy;
        }

        // ==================== SLIDER GEOMETRY CABAC ====================

        private void EncodeSliderGeo(BinaryRangeEncoder? enc, int x0, int y0, byte ct, PointI[] pts, double L, int incDx, int incDy)
        {
            var (canon, decTf) = Canonicalize(ct, pts, x0, y0);
            int lruHit = _slLru.IndexOf(canon);
            if (_slLru.Count > 0)
            {
                EncMix(enc, 14000, 1000, lruHit >= 0 ? 1 : 0, 5, 4, 6);
            }
            if (lruHit >= 0)
            {
                EncUvarSmall(enc, lruHit, 14010);
                Enc3Bit(enc, decTf, 14200);
                _slLru.Promote(lruHit);
                return;
            }

            // Encode curve type code: 0=P(2), 1=L(1), 2=B, 3=P(other), 4=L(other), 5=C
            int ctCode = (ct == (byte)'P' && pts.Length == 2) ? 0
                : (ct == (byte)'L' && pts.Length == 1) ? 1
                : (ct == (byte)'B') ? 2
                : (ct == (byte)'P') ? 3
                : (ct == (byte)'L') ? 4 : 5;
            Enc3Bit(enc, ctCode, 14220);

            int lb = LenBucket(L);
            if (ctCode == 1) // L(1): octant-stable circle-shell
            {
                int dx = pts[0].X - x0, dy = pts[0].Y - y0;
                int swap = Math.Abs(dx) > Math.Abs(dy) ? 1 : 0;
                EncG(enc, 15000 + (Math.Abs(incDx) > Math.Abs(incDy) ? 1 : 0), swap, 5);
                int minor = swap != 0 ? dy : dx;
                int major = swap != 0 ? dx : dy;
                int baseMin = swap != 0 ? y0 : x0;
                int baseMaj = swap != 0 ? x0 : y0;
                int incMin = swap != 0 ? incDy : incDx;
                int incMaj = swap != 0 ? incDx : incDy;
                int ms = major < 0 ? 1 : 0;
                int mz = Math.Clamp(baseMaj >> 6, 0, 7);
                int isgn = incMaj < 0 ? 0 : (incMaj > 0 ? 2 : 1);
                EncG(enc, 15010 + swap * 24 + mz * 3 + isgn, ms, 5);

                int isgnMin = incMin < 0 ? 0 : (incMin > 0 ? 2 : 1);
                EncSigned(enc, minor, 4095, 4095,
                    15100 + lb, 15110 + lb * 3 + isgnMin, 15150 + lb * 14, 15300 + lb * 196,
                    1024, true, baseMin, 5);

                int minReq = Math.Abs(minor) + swap;
                int predMaj = Math.Clamp((int)Math.Round(Math.Sqrt(Math.Max(0.0, L * L - (double)minor * minor))), minReq, 4095);
                int emaj = Math.Abs(major) - predMaj;
                EncSigned(enc, emaj, 4095, Math.Max(0, predMaj - minReq),
                    17000 + lb, 17010 + lb, 17030 + lb * 14, 17200 + lb * 196,
                    1056, true, ms != 0 ? baseMaj - predMaj : baseMaj + predMaj, 5);
            }
            else if (ctCode == 0) // P(2): chord-octant + Paeth 3-shear rotated arc-sagitta
            {
                int x1 = pts[0].X, y1 = pts[0].Y, x2 = pts[1].X, y2 = pts[1].Y;
                int ex = x2 - x0, ey = y2 - y0;
                int swap = Math.Abs(ex) > Math.Abs(ey) ? 1 : 0;
                EncG(enc, 22000 + (Math.Abs(incDx) > Math.Abs(incDy) ? 1 : 0), swap, 5);
                int minor = swap != 0 ? ey : ex;
                int major = swap != 0 ? ex : ey;
                int baseMin = swap != 0 ? y0 : x0;
                int baseMaj = swap != 0 ? x0 : y0;
                int incMaj = swap != 0 ? incDx : incDy;
                int ms = major < 0 ? 1 : 0;
                int mz = Math.Clamp(baseMaj >> 6, 0, 7);
                int isgn = incMaj < 0 ? 0 : (incMaj > 0 ? 2 : 1);
                EncG(enc, 22010 + swap * 24 + mz * 3 + isgn, ms, 5);

                EncSigned(enc, minor, 4095, 4095,
                    22100 + lb, 22110 + lb, 22130 + lb * 14, 22300 + lb * 196,
                    1088, true, baseMin, 5);

                double leff = 0.92 * L;
                int minReq = Math.Abs(minor) + swap;
                int predMaj = Math.Clamp((int)Math.Round(Math.Sqrt(Math.Max(0.0, leff * leff - (double)minor * minor))), minReq, 4095);
                int emaj = Math.Abs(major) - predMaj;
                EncSigned(enc, emaj, 4095, Math.Max(0, predMaj - minReq),
                    24000 + lb, 24010 + lb, 24030 + lb * 14, 24200 + lb * 196,
                    1120, true, ms != 0 ? baseMaj - predMaj : baseMaj + predMaj, 5);

                // Bend side + Paeth 3-shear rotated residual around arc sagitta!
                double c = Math.Sqrt((double)ex * ex + (double)ey * ey);
                long cross = (long)ex * (y1 - y0) - (long)ey * (x1 - x0);
                int side = cross >= 0 ? 1 : 0;
                long incCross = (long)incDx * ey - (long)incDy * ex;
                EncG(enc, 26000 + (incCross >= 0 ? 1 : 0), side, 5);

                ComputeP2ArcHat(x0, y0, x2, y2, ex, ey, c, L, side, out int hx, out int hy, out double ang);
                int rx = x1 - hx, ry = y1 - hy;
                PaethRotFwd(rx, ry, ang, out int rt, out int rn);
                double cr = c / Math.Max(1.0, L);
                int crb = cr < 0.5 ? 0 : (cr < 0.8 ? 1 : (cr < 0.95 ? 2 : 3));
                int cb = lb * 4 + crb;
                EncSigned(enc, rt, 16383, 16383,
                    26100 + cb, 26140 + cb, 26200 + cb * 14, 26700 + cb * 196,
                    0, false, 0, 5);
                int rtb = Math.Abs(rt) <= 2 ? 0 : (Math.Abs(rt) <= 8 ? 1 : (Math.Abs(rt) <= 20 ? 2 : 3));
                int cby = lb * 4 + rtb;
                EncSigned(enc, rn, 16383, 16383,
                    33000 + cby, 33040 + cby, 33100 + cby * 14, 33600 + cby * 196,
                    0, false, 0, 5);
            }
            else // B / C / L(2+) / P(other)
            {
                EncUvarSmall(enc, pts.Length, 45000);
                int ax = x0, ay = y0, pdx = incDx, pdy = incDy;
                int afterRed = 0, q = 0;
                bool isB = ct == (byte)'B';
                double step = L / Math.Max(1.0, pts.Length);
                int sb = step < 15 ? 0 : (step < 35 ? 1 : (step < 70 ? 2 : (step < 130 ? 3 : 4)));
                for (int pi = 0; pi < pts.Length; pi++)
                {
                    int dx = pts[pi].X - ax, dy = pts[pi].Y - ay;
                    if (isB)
                    {
                        int isRed = (dx == 0 && dy == 0) ? 1 : 0;
                        EncG(enc, 45200 + afterRed * 2 + (q == 0 ? 1 : 0), isRed, 5);
                        if (isRed != 0) { afterRed = 1; pdx = 0; pdy = 0; continue; }
                    }
                    int pxd, pyd, st;
                    if (q == 0 || afterRed != 0) { pxd = 0; pyd = 0; st = q == 0 ? 0 : 1; }
                    else { pxd = (pdx * 5) / 8; pyd = (pdy * 5) / 8; st = 2; }
                    int cb = st * 5 + sb;
                    int rx = dx - pxd, ry = dy - pyd;
                    EncSigned(enc, rx, 16383, 16383,
                        45300 + cb, 45320 + cb, 45350 + cb * 14, 45600 + cb * 196,
                        1152, true, ax + pxd, 5);
                    int rxb = Math.Abs(rx) <= 4 ? 0 : (Math.Abs(rx) <= 16 ? 1 : (Math.Abs(rx) <= 48 ? 2 : 3));
                    int cby = cb * 4 + rxb;
                    EncSigned(enc, ry, 16383, 16383,
                        49000 + cby, 49080 + cby, 49160 + cby * 14, 50100 + cby * 196,
                        1184, true, ay + pyd, 5);
                    pdx = dx; pdy = dy; ax = pts[pi].X; ay = pts[pi].Y;
                    afterRed = 0; q++;
                }
            }

            _slLru.Add(canon);
        }

        private void DecodeSliderGeo(ref BinaryRangeDecoder dec, int x0, int y0, double L, int incDx, int incDy,
            out byte ct, out PointI[] pts)
        {
            if (_slLru.Count > 0 && DecMix(ref dec, 14000, 1000, 5, 4, 6) != 0)
            {
                int rank = DecUvarSmall(ref dec, 14010);
                int tf = Dec3Bit(ref dec, 14200);
                var key = _slLru.Promote(rank);
                ct = key.CurveType;
                pts = new PointI[key.RelPts.Length];
                for (int i = 0; i < pts.Length; i++)
                {
                    var rp = ApplyD4(key.RelPts[i], tf);
                    pts[i] = new PointI(x0 + rp.X, y0 + rp.Y);
                }
                return;
            }

            int ctCode = Dec3Bit(ref dec, 14220);
            int lb = LenBucket(L);
            if (ctCode == 1)
            {
                ct = (byte)'L';
                int swap = DecG(ref dec, 15000 + (Math.Abs(incDx) > Math.Abs(incDy) ? 1 : 0), 5);
                int baseMin = swap != 0 ? y0 : x0;
                int baseMaj = swap != 0 ? x0 : y0;
                int incMin = swap != 0 ? incDy : incDx;
                int incMaj = swap != 0 ? incDx : incDy;
                int mz = Math.Clamp(baseMaj >> 6, 0, 7);
                int isgn = incMaj < 0 ? 0 : (incMaj > 0 ? 2 : 1);
                int ms = DecG(ref dec, 15010 + swap * 24 + mz * 3 + isgn, 5);
                int isgnMin = incMin < 0 ? 0 : (incMin > 0 ? 2 : 1);
                int minor = DecSigned(ref dec, 4095, 4095,
                    15100 + lb, 15110 + lb * 3 + isgnMin, 15150 + lb * 14, 15300 + lb * 196,
                    1024, true, baseMin, 5);
                int minReq = Math.Abs(minor) + swap;
                int predMaj = Math.Clamp((int)Math.Round(Math.Sqrt(Math.Max(0.0, L * L - (double)minor * minor))), minReq, 4095);
                int emaj = DecSigned(ref dec, 4095, Math.Max(0, predMaj - minReq),
                    17000 + lb, 17010 + lb, 17030 + lb * 14, 17200 + lb * 196,
                    1056, true, ms != 0 ? baseMaj - predMaj : baseMaj + predMaj, 5);
                int absMaj = predMaj + emaj;
                int major = ms != 0 ? -absMaj : absMaj;
                int dx = swap != 0 ? major : minor;
                int dy = swap != 0 ? minor : major;
                pts = [new PointI(x0 + dx, y0 + dy)];
            }
            else if (ctCode == 0)
            {
                ct = (byte)'P';
                int swap = DecG(ref dec, 22000 + (Math.Abs(incDx) > Math.Abs(incDy) ? 1 : 0), 5);
                int baseMin = swap != 0 ? y0 : x0;
                int baseMaj = swap != 0 ? x0 : y0;
                int incMaj = swap != 0 ? incDx : incDy;
                int mz = Math.Clamp(baseMaj >> 6, 0, 7);
                int isgn = incMaj < 0 ? 0 : (incMaj > 0 ? 2 : 1);
                int ms = DecG(ref dec, 22010 + swap * 24 + mz * 3 + isgn, 5);
                int minor = DecSigned(ref dec, 4095, 4095,
                    22100 + lb, 22110 + lb, 22130 + lb * 14, 22300 + lb * 196,
                    1088, true, baseMin, 5);
                double leff = 0.92 * L;
                int minReq = Math.Abs(minor) + swap;
                int predMaj = Math.Clamp((int)Math.Round(Math.Sqrt(Math.Max(0.0, leff * leff - (double)minor * minor))), minReq, 4095);
                int emaj = DecSigned(ref dec, 4095, Math.Max(0, predMaj - minReq),
                    24000 + lb, 24010 + lb, 24030 + lb * 14, 24200 + lb * 196,
                    1120, true, ms != 0 ? baseMaj - predMaj : baseMaj + predMaj, 5);
                int absMaj = predMaj + emaj;
                int major = ms != 0 ? -absMaj : absMaj;
                int ex = swap != 0 ? major : minor;
                int ey = swap != 0 ? minor : major;
                int x2 = x0 + ex, y2 = y0 + ey;

                double c = Math.Sqrt((double)ex * ex + (double)ey * ey);
                long incCross = (long)incDx * ey - (long)incDy * ex;
                int side = DecG(ref dec, 26000 + (incCross >= 0 ? 1 : 0), 5);
                ComputeP2ArcHat(x0, y0, x2, y2, ex, ey, c, L, side, out int hx, out int hy, out double ang);
                double cr = c / Math.Max(1.0, L);
                int crb = cr < 0.5 ? 0 : (cr < 0.8 ? 1 : (cr < 0.95 ? 2 : 3));
                int cb = lb * 4 + crb;
                int rt = DecSigned(ref dec, 16383, 16383,
                    26100 + cb, 26140 + cb, 26200 + cb * 14, 26700 + cb * 196,
                    0, false, 0, 5);
                int rtb = Math.Abs(rt) <= 2 ? 0 : (Math.Abs(rt) <= 8 ? 1 : (Math.Abs(rt) <= 20 ? 2 : 3));
                int cby = lb * 4 + rtb;
                int rn = DecSigned(ref dec, 16383, 16383,
                    33000 + cby, 33040 + cby, 33100 + cby * 14, 33600 + cby * 196,
                    0, false, 0, 5);
                PaethRotInv(rt, rn, ang, out int rx, out int ry);
                pts = [new PointI(hx + rx, hy + ry), new PointI(x2, y2)];
            }
            else
            {
                ct = ctCode switch { 2 => (byte)'B', 3 => (byte)'P', 4 => (byte)'L', _ => (byte)'C' };
                int npts = DecUvarSmall(ref dec, 45000);
                pts = new PointI[npts];
                int ax = x0, ay = y0, pdx = incDx, pdy = incDy;
                int afterRed = 0, q = 0;
                bool isB = ct == (byte)'B';
                double step = L / Math.Max(1.0, npts);
                int sb = step < 15 ? 0 : (step < 35 ? 1 : (step < 70 ? 2 : (step < 130 ? 3 : 4)));
                for (int pi = 0; pi < npts; pi++)
                {
                    if (isB && DecG(ref dec, 45200 + afterRed * 2 + (q == 0 ? 1 : 0), 5) != 0)
                    {
                        pts[pi] = new PointI(ax, ay);
                        afterRed = 1; pdx = 0; pdy = 0;
                        continue;
                    }
                    int pxd, pyd, st;
                    if (q == 0 || afterRed != 0) { pxd = 0; pyd = 0; st = q == 0 ? 0 : 1; }
                    else { pxd = (pdx * 5) / 8; pyd = (pdy * 5) / 8; st = 2; }
                    int cb = st * 5 + sb;
                    int rx = DecSigned(ref dec, 16383, 16383,
                        45300 + cb, 45320 + cb, 45350 + cb * 14, 45600 + cb * 196,
                        1152, true, ax + pxd, 5);
                    int rxb = Math.Abs(rx) <= 4 ? 0 : (Math.Abs(rx) <= 16 ? 1 : (Math.Abs(rx) <= 48 ? 2 : 3));
                    int cby = cb * 4 + rxb;
                    int ry = DecSigned(ref dec, 16383, 16383,
                        49000 + cby, 49080 + cby, 49160 + cby * 14, 50100 + cby * 196,
                        1184, true, ay + pyd, 5);
                    int dx = pxd + rx, dy = pyd + ry;
                    ax += dx; ay += dy;
                    pts[pi] = new PointI(ax, ay);
                    pdx = dx; pdy = dy;
                    afterRed = 0; q++;
                }
            }

            var (canon, _) = Canonicalize(ct, pts, x0, y0);
            _slLru.Add(canon);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ComputeP2ArcHat(
            int x0, int y0, int x2, int y2, int ex, int ey, double c, double L, int side,
            out int hx, out int hy, out double ang)
        {
            double mx = (x0 + x2) * 0.5, my = (y0 + y2) * 0.5;
            double lArc = L + 8.0;
            if (c > 1e-6 && lArc > c)
            {
                int il = Math.Clamp((int)((c / lArc) * (SagLutSize - 1)), 0, SagLutSize - 1);
                double h = Math.Min(1024.0, 0.5 * c * TanHalfLut[il]);
                double sgn = side != 0 ? 1.0 : -1.0;
                double nx = sgn * (-ey / c), ny = sgn * (ex / c);
                hx = (int)Math.Round(mx + h * nx);
                hy = (int)Math.Round(my + h * ny);
                ang = -DetMath.Atan2(ey, ex);
            }
            else
            {
                hx = (int)Math.Round(mx);
                hy = (int)Math.Round(my);
                ang = 0.0;
            }
        }
    }
}
