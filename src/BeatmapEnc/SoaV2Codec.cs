using System.Buffers.Binary;

namespace BeatmapEnc;

/// <summary>
/// SOAv2 columnar encoder/decoder/verifier supporting exact_f64, snap_1e4, and keep_converts.
/// </summary>
public static class SoaV2Codec
{
    public static readonly string[] ColNames =
    [
        "hdr", "tp_f", "tp_off_d", "tp_off_f", "tp_bl_t", "tp_bl_i", "tp_bl_f", "tp_m",
        "seg_n", "t_dk", "t_err", "kinds",
        "s_lo", "s_x", "s_y", "j_lo", "j_x", "j_y", "w_lo", "w_x", "w_y", "cx",
        "sl_ct", "sl_np", "sl_red", "sl_lo", "sl_ax", "sl_ay", "sl_sl", "sl_lt", "sl_lk", "sl_lf",
        "sp", "tk_j", "tk_ov", "tk_err", "tk_ds",
        "m_mask", "m_hmask", "m_lndk", "m_lnerr",
        // Appended for keep_converts (indices 41..44):
        "brk", "hs", "sl_esf", "sl_es",
    ];

    public static readonly Dictionary<string, int> ColIdx = BuildColIdx();

    public static readonly string[][] Families6 =
    [
        ["hdr", "tp_f", "tp_off_d", "tp_off_f", "tp_bl_t", "tp_bl_i", "tp_bl_f", "tp_m", "seg_n", "brk"],
        ["t_dk", "t_err", "tk_j", "tk_ov", "tk_err", "tk_ds"],
        ["kinds", "cx", "m_mask", "m_hmask", "m_lndk", "m_lnerr", "sp", "hs", "sl_esf", "sl_es"],
        ["s_lo", "j_lo", "w_lo", "sl_lo"],
        ["s_x", "s_y", "j_x", "j_y", "w_x", "w_y"],
        ["sl_ct", "sl_np", "sl_red", "sl_ax", "sl_ay", "sl_sl", "sl_lt", "sl_lk", "sl_lf"],
    ];

    public static readonly Dictionary<string, int> FamilyIdx = BuildFamilyIdx();

    private static readonly int[] SnapDivisors = [4, 8, 3, 6, 12, 16];
    private static readonly byte[] CtMap = [(byte)'P', (byte)'L', (byte)'P', (byte)'L', (byte)'B', (byte)'C'];

    private static Dictionary<string, int> BuildColIdx()
    {
        var d = new Dictionary<string, int>(ColNames.Length);
        for (int i = 0; i < ColNames.Length; i++) d[ColNames[i]] = i;
        return d;
    }

    private static Dictionary<string, int> BuildFamilyIdx()
    {
        var d = new Dictionary<string, int>(ColNames.Length);
        for (int fi = 0; fi < Families6.Length; fi++)
            foreach (string name in Families6[fi]) d[name] = fi;
        return d;
    }

    private static double SnapMultiplier(byte tag) => SnapDivisors[tag - 3];

    public static Dictionary<string, byte[]> Encode(ParsedBeatmap bm, bool snap1e4 = false, bool keepConverts = false)
    {
        if (keepConverts && snap1e4)
            throw new ArgumentException("keepConverts requires exact_f64 (snap1e4 must be false).");

        int mode = bm.Mode;
        var cols = new Dictionary<string, byte[]>();

        // --- Header ---
        var hdr = new List<byte>(48);
        byte flags = (byte)(mode & 3);
        if (bm.StackLeniency != 0.7f) flags |= 4;
        if (keepConverts) flags |= 8;
        hdr.Add((byte)(bm.FormatVersion & 0xFF));
        hdr.Add(flags);
        BitPrimitives.WriteSingleLE(hdr, bm.DrainRate);
        BitPrimitives.WriteSingleLE(hdr, bm.CircleSize);
        BitPrimitives.WriteSingleLE(hdr, bm.OverallDifficulty);
        BitPrimitives.WriteSingleLE(hdr, bm.ApproachRate);
        double smUsed;
        if (keepConverts)
        {
            BitPrimitives.WriteDoubleLE(hdr, bm.SliderMultiplier);
            BitPrimitives.WriteDoubleLE(hdr, bm.SliderTickRate);
            smUsed = bm.SliderMultiplier;
        }
        else
        {
            float smF = (float)bm.SliderMultiplier;
            float stF = (float)bm.SliderTickRate;
            BitPrimitives.WriteSingleLE(hdr, smF);
            BitPrimitives.WriteSingleLE(hdr, stF);
            smUsed = smF;
        }
        if ((flags & 4) != 0)
            BitPrimitives.WriteSingleLE(hdr, bm.StackLeniency);
        BitPrimitives.WriteUvar(hdr, (uint)bm.TimingPoints.Count);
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

        // --- TimingPoints ---
        int nTp = bm.TimingPoints.Count;
        byte[] tpF = new byte[nTp];
        var tpOffD = new List<long>(nTp);
        var tpOffF = new List<byte>();
        byte[] tpBlT = new byte[nTp];
        var tpBlI = new List<byte>();
        var tpBlF = new List<byte>();
        var tpM = new List<byte>();
        var decTps = new TimingPoint[nTp];

        long prevOff = 0;
        for (int i = 0; i < nTp; i++)
        {
            var tp = bm.TimingPoints[i];
            byte f = tp.Uninherited ? (byte)1 : (byte)0;
            if (tp.Offset == Math.Truncate(tp.Offset) && tp.Offset > -2e9 && tp.Offset < 2e9)
            {
                long io = (long)tp.Offset;
                tpOffD.Add(io - prevOff);
                prevOff = io;
            }
            else
            {
                f |= 2;
                BitPrimitives.WriteDoubleLE(tpOffF, tp.Offset);
            }
            if (tp.Uninherited && tp.Meter != 4)
            {
                f |= 4;
                BitPrimitives.WriteUvar(tpM, (uint)tp.Meter);
            }
            if (keepConverts && tp.Kiai)
                f |= 8;
            tpF[i] = f;

            double bl = tp.BeatLength;
            double blEnc;
            if (bl == -100.0)
            {
                tpBlT[i] = 0;
                blEnc = -100.0;
            }
            else if (bl == Math.Truncate(bl) && bl >= -1000 && bl <= 10000)
            {
                int iv = (int)bl;
                tpBlT[i] = 1;
                BitPrimitives.WriteSvar(tpBlI, iv);
                blEnc = iv;
            }
            else if (!tp.Uninherited && bl < 0)
            {
                long svPct = (long)Math.Round((-100.0 / bl) * 100.0);
                double cand = svPct > 0 ? (-100.0 / (svPct / 100.0)) : double.NaN;
                bool ok = keepConverts
                    ? (svPct > 0 && BitConverter.DoubleToInt64Bits(cand) == BitConverter.DoubleToInt64Bits(bl))
                    : (svPct > 0 && Math.Abs(bl - cand) <= Math.Abs(bl) * 1e-11);
                if (ok)
                {
                    tpBlT[i] = 2;
                    BitPrimitives.WriteSvar(tpBlI, svPct);
                    blEnc = cand;
                }
                else
                {
                    tpBlT[i] = 4;
                    BitPrimitives.WriteDoubleLE(tpBlF, bl);
                    blEnc = bl;
                }
            }
            else if (tp.Uninherited && bl > 0)
            {
                long bpm10 = (long)Math.Round((60000.0 / bl) * 10.0);
                double cand = bpm10 > 0 ? (60000.0 / (bpm10 / 10.0)) : double.NaN;
                bool ok = keepConverts
                    ? (bpm10 > 0 && BitConverter.DoubleToInt64Bits(cand) == BitConverter.DoubleToInt64Bits(bl))
                    : (bpm10 > 0 && Math.Abs(bl - cand) <= Math.Abs(bl) * 1e-11);
                if (ok)
                {
                    tpBlT[i] = 3;
                    BitPrimitives.WriteSvar(tpBlI, bpm10);
                    blEnc = cand;
                }
                else
                {
                    tpBlT[i] = 4;
                    BitPrimitives.WriteDoubleLE(tpBlF, bl);
                    blEnc = bl;
                }
            }
            else
            {
                tpBlT[i] = 4;
                BitPrimitives.WriteDoubleLE(tpBlF, bl);
                blEnc = bl;
            }
            decTps[i] = new TimingPoint(tp.Offset, blEnc, tp.Uninherited ? tp.Meter : 4, tp.Uninherited, keepConverts && tp.Kiai);
        }

        if (nTp > 0) cols["tp_f"] = tpF;
        if (tpOffD.Count > 0) cols["tp_off_d"] = BitPrimitives.EncodeZz1(tpOffD.ToArray());
        if (tpOffF.Count > 0) cols["tp_off_f"] = tpOffF.ToArray();
        if (nTp > 0) cols["tp_bl_t"] = tpBlT;
        if (tpBlI.Count > 0) cols["tp_bl_i"] = tpBlI.ToArray();
        if (tpBlF.Count > 0) cols["tp_bl_f"] = tpBlF.ToArray();
        if (tpM.Count > 0) cols["tp_m"] = tpM.ToArray();

        var redList = new List<(double Off, double Bl)>();
        foreach (var tp in decTps)
            if (tp.Uninherited) redList.Add((tp.Offset, tp.BeatLength));
        if (redList.Count == 0)
            redList.Add((0.0, 500.0));

        // --- MODE 3: MANIA ---
        if (mode == 3)
        {
            var groups = new List<(int Time, List<ParsedHitObject> Ch)>();
            int idx = 0, no = bm.HitObjects.Count;
            while (idx < no)
            {
                int t = bm.HitObjects[idx].Time;
                var ch = new List<ParsedHitObject>(4);
                while (idx < no && bm.HitObjects[idx].Time == t)
                    ch.Add(bm.HitObjects[idx++]);
                groups.Add((t, ch));
            }
            int[] segN = SplitByRed(groups.Select(g => g.Time), redList);
            var tDk = new long[groups.Count];
            var tErr = new long[groups.Count];
            bool anyErr = false;
            var masks = new List<byte>(groups.Count);
            var hmasks = new List<byte>(groups.Count);
            bool anyHold = false;
            var lnDk = new List<long>();
            var lnErr = new List<long>();
            bool anyLnErr = false;
            int gi = 0;
            for (int ri = 0; ri < segN.Length; ri++)
            {
                var (ro, rb) = redList[ri];
                long pk = 0;
                for (int c = 0; c < segN[ri]; c++)
                {
                    var (t, ch) = groups[gi];
                    long k = (long)Math.Round((t - ro) * 4.0 / rb);
                    int tp = (int)(ro + k * rb / 4.0);
                    tDk[gi] = k - pk;
                    long err = t - tp;
                    tErr[gi] = err;
                    if (err != 0) anyErr = true;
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
                            long ek = (long)Math.Round((o.EndTime - ro) * 4.0 / rb);
                            int ep = (int)(ro + ek * rb / 4.0);
                            lnDk.Add(ek - pk);
                            long le = o.EndTime - ep;
                            lnErr.Add(le);
                            if (le != 0) anyLnErr = true;
                        }
                    }
                    if (bm.KeyCount <= 8)
                    {
                        masks.Add((byte)mask);
                        hmasks.Add((byte)hmask);
                    }
                    else
                    {
                        BitPrimitives.WriteUvar(masks, mask);
                        BitPrimitives.WriteUvar(hmasks, hmask);
                    }
                }
            }
            var segB = new List<byte>(segN.Length * 2 + 4);
            BitPrimitives.WriteUvar(segB, (uint)groups.Count);
            foreach (int sn in segN) BitPrimitives.WriteUvar(segB, (uint)sn);
            cols["seg_n"] = segB.ToArray();
            cols["t_dk"] = BitPrimitives.EncodeZz1(tDk);
            if (anyErr) cols["t_err"] = BitPrimitives.EncodeZz1(tErr);
            cols["m_mask"] = masks.ToArray();
            if (anyHold)
            {
                cols["m_hmask"] = hmasks.ToArray();
                if (lnDk.Count > 0) cols["m_lndk"] = BitPrimitives.EncodeZz1(lnDk.ToArray());
                if (anyLnErr) cols["m_lnerr"] = BitPrimitives.EncodeZz1(lnErr.ToArray());
            }
            return cols;
        }

        // --- MODE 1: TAIKO ---
        if (mode == 1)
        {
            int nObj = bm.HitObjects.Count;
            int[] segN = SplitByRed(bm.HitObjects.Select(o => o.Time), redList);
            byte[] tkJ = new byte[nObj];
            var tkOv = new List<long>();
            long[] tkErr = new long[nObj];
            bool anyErr = false;
            var tkDs = new List<byte>();
            int oi = 0;
            for (int ri = 0; ri < segN.Length; ri++)
            {
                var (ro, rb) = redList[ri];
                long pk = 0;
                for (int c = 0; c < segN[ri]; c++)
                {
                    var o = bm.HitObjects[oi];
                    long k = (long)Math.Round((o.Time - ro) * 4.0 / rb);
                    int tp = (int)(ro + k * rb / 4.0);
                    long dk = k - pk;
                    pk = k;
                    long err = o.Time - tp;
                    tkErr[oi] = err;
                    if (err != 0) anyErr = true;
                    if (o.Kind == ObjectKind.Circle)
                    {
                        int kt = ((o.HitSound & 10) != 0 ? 1 : 0) | ((o.HitSound & 4) != 0 ? 2 : 0);
                        if (dk >= 0 && dk < 60)
                            tkJ[oi] = (byte)(kt * 60 + dk);
                        else
                        {
                            tkJ[oi] = (byte)(240 + kt);
                            tkOv.Add(dk);
                        }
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
            if (anyErr) cols["tk_err"] = BitPrimitives.EncodeZz1(tkErr);
            if (tkDs.Count > 0) cols["tk_ds"] = tkDs.ToArray();
            return cols;
        }

        // --- MODE 0: STD & MODE 2: CATCH ---
        {
            int nObj = bm.HitObjects.Count;
            int[] segN = SplitByRed(bm.HitObjects.Select(o => o.Time), redList);
            long[] tDk = new long[nObj];
            long[] tErr = new long[nObj];
            bool anyErr = false;
            byte[] kinds = new byte[nObj];
            byte[]? hsNibs = (keepConverts && mode == 0) ? new byte[nObj] : null;
            var slEsfBits = new List<byte>();
            var slEsNibs = new List<byte>();

            var sDx = new List<int>();
            var sDy = new List<int>();
            var jDx = new List<int>();
            var jDy = new List<int>();
            var wX = new List<int>();
            var wY = new List<int>();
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

            double prevLen = double.NaN;
            int px = 0, py = 0, pt = 0, gti = 0, oi = 0;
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
                    long k = (long)Math.Round((o.Time - ro) * 4.0 / rb);
                    int tp = (int)(ro + k * rb / 4.0);
                    tDk[oi] = k - pk;
                    long err = o.Time - tp;
                    tErr[oi] = err;
                    if (err != 0) anyErr = true;
                    pk = k;
                    int dt = o.Time - pt;
                    pt = o.Time;
                    kinds[oi] = (byte)o.Kind;
                    if (hsNibs != null)
                        hsNibs[oi] = (byte)((o.HitSound & 14) >> 1);

                    int xObj, yObj;
                    if (mode == 2)
                    {
                        if (o.Kind is ObjectKind.Circle or ObjectKind.Slider)
                        {
                            cxDx.Add(o.X - px);
                            px = o.X;
                            yObj = o.Y;
                        }
                        else yObj = 192;
                        xObj = px;
                    }
                    else
                    {
                        if (o.Kind is ObjectKind.Circle or ObjectKind.Slider)
                        {
                            xObj = o.X;
                            yObj = o.Y;
                        }
                        else
                        {
                            xObj = 256;
                            yObj = 192;
                        }
                        if (dt <= 115) { sDx.Add(xObj - px); sDy.Add(yObj - py); }
                        else if (dt <= 250) { jDx.Add(xObj - px); jDy.Add(yObj - py); }
                        else { wX.Add(xObj); wY.Add(yObj); }
                        if (o.Kind is ObjectKind.Circle or ObjectKind.Slider) { px = xObj; py = yObj; }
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

                        int ax = xObj, ay = yObj, adx = 0, ady = 0;
                        bool isB = o.CurveType == (byte)'B';
                        foreach (var np in pts)
                        {
                            int ndx = np.X - ax, ndy = np.Y - ay;
                            if (isB)
                            {
                                if (ndx == 0 && ndy == 0)
                                {
                                    slRed.Add(1);
                                    continue;
                                }
                                slRed.Add(0);
                            }
                            slAdx.Add(ndx - adx);
                            slAdy.Add(ndy - ady);
                            adx = ndx;
                            ady = ndy;
                            ax = np.X;
                            ay = np.Y;
                        }

                        if (o.Slides < 255) slSl.Add((byte)o.Slides);
                        else { slSl.Add(255); BitPrimitives.WriteUvar(slLk, (uint)o.Slides); }

                        bool sameLen = keepConverts
                            ? (!double.IsNaN(prevLen) && BitConverter.DoubleToInt64Bits(o.Length) == BitConverter.DoubleToInt64Bits(prevLen))
                            : (o.Length == prevLen);
                        if (sameLen)
                        {
                            slLt.Add(0);
                        }
                        else if (!snap1e4)
                        {
                            if (o.Length == Math.Truncate(o.Length) && o.Length >= 0 && o.Length < 100000)
                            {
                                double lv = (long)o.Length;
                                if (!keepConverts || BitConverter.DoubleToInt64Bits(lv) == BitConverter.DoubleToInt64Bits(o.Length))
                                {
                                    slLt.Add(1);
                                    BitPrimitives.WriteUvar(slLk, (uint)(long)o.Length);
                                }
                                else
                                {
                                    slLt.Add(2);
                                    BitPrimitives.WriteDoubleLE(slLf, o.Length);
                                }
                            }
                            else
                            {
                                slLt.Add(2);
                                BitPrimitives.WriteDoubleLE(slLf, o.Length);
                            }
                        }
                        else
                        {
                            double denom = smUsed * 100.0 * greenSv;
                            double beats = o.Length / denom;
                            bool matched = false;
                            if (Math.Abs(beats) < 1e6)
                            {
                                for (int di = 0; di < SnapDivisors.Length; di++)
                                {
                                    int d = SnapDivisors[di];
                                    long ks = (long)Math.Round(beats * d);
                                    if (ks >= 0 && Math.Abs(o.Length - (ks / (double)d) * denom) < 1e-4)
                                    {
                                        slLt.Add((byte)(3 + di));
                                        BitPrimitives.WriteUvar(slLk, (uint)ks);
                                        matched = true;
                                        break;
                                    }
                                }
                            }
                            if (!matched)
                            {
                                slLt.Add(2);
                                BitPrimitives.WriteDoubleLE(slLf, o.Length);
                            }
                        }
                        prevLen = o.Length;

                        if (keepConverts && mode == 0)
                        {
                            byte hsWfc = (byte)(o.HitSound & 14);
                            bool diff = false;
                            if (o.HasEdgeSounds && o.EdgeSounds != null)
                            {
                                for (int ei = 0; ei < o.EdgeSounds.Length; ei++)
                                    if (o.EdgeSounds[ei] != hsWfc) { diff = true; break; }
                            }
                            slEsfBits.Add(diff ? (byte)1 : (byte)0);
                            if (diff)
                            {
                                foreach (byte ev in o.EdgeSounds!)
                                    slEsNibs.Add((byte)(ev >> 1));
                            }
                        }
                    }
                    else if (o.Kind == ObjectKind.Spinner)
                    {
                        spDur.Add(o.EndTime - o.Time);
                    }
                    oi++;
                }
            }

            var segB = new List<byte>(segN.Length * 2 + 2);
            foreach (int sn in segN) BitPrimitives.WriteUvar(segB, (uint)sn);
            cols["seg_n"] = segB.ToArray();
            cols["t_dk"] = BitPrimitives.EncodeZz1(tDk);
            if (anyErr) cols["t_err"] = BitPrimitives.EncodeZz1(tErr);
            cols["kinds"] = kinds;
            if (hsNibs != null) cols["hs"] = BitPrimitives.PackNibbles(hsNibs);

            if (mode == 2)
            {
                if (cxDx.Count > 0) cols["cx"] = BitPrimitives.EncodeZz2(cxDx.ToArray());
            }
            else
            {
                if (sDx.Count > 0)
                {
                    BitPrimitives.SplitCf2(sDx.ToArray(), sDy.ToArray(), out var lo, out var cx, out var cy);
                    cols["s_lo"] = lo; cols["s_x"] = cx; cols["s_y"] = cy;
                }
                if (jDx.Count > 0)
                {
                    BitPrimitives.SplitCf2(jDx.ToArray(), jDy.ToArray(), out var lo, out var cx, out var cy);
                    cols["j_lo"] = lo; cols["j_x"] = cx; cols["j_y"] = cy;
                }
                if (wX.Count > 0)
                {
                    BitPrimitives.SplitCf2(wX.ToArray(), wY.ToArray(), out var lo, out var cx, out var cy);
                    cols["w_lo"] = lo; cols["w_x"] = cx; cols["w_y"] = cy;
                }
            }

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
                if (slEsfBits.Count > 0) cols["sl_esf"] = BitPrimitives.PackBits(slEsfBits.ToArray());
                if (slEsNibs.Count > 0) cols["sl_es"] = BitPrimitives.PackNibbles(slEsNibs.ToArray());
            }
            if (spDur.Count > 0) cols["sp"] = BitPrimitives.EncodeZz1(spDur.ToArray());
            return cols;
        }
    }

    private static int[] SplitByRed(IEnumerable<int> times, List<(double Off, double Bl)> redList)
    {
        int[] counts = new int[redList.Count];
        int ri = 0, nr = redList.Count;
        foreach (int t in times)
        {
            while (ri + 1 < nr && redList[ri + 1].Off <= t + 0.01)
                ri++;
            counts[ri]++;
        }
        return counts;
    }

    public static DecodedBeatmap Decode(Dictionary<string, byte[]> cols)
    {
        ReadOnlySpan<byte> hdr = cols["hdr"];
        int ver = hdr[0];
        byte flags = hdr[1];
        int mode = flags & 3;
        bool hasSl = (flags & 4) != 0;
        bool keepConverts = (flags & 8) != 0;
        int pos = 2;
        float hp = BinaryPrimitives.ReadSingleLittleEndian(hdr[pos..]); pos += 4;
        float cs = BinaryPrimitives.ReadSingleLittleEndian(hdr[pos..]); pos += 4;
        float od = BinaryPrimitives.ReadSingleLittleEndian(hdr[pos..]); pos += 4;
        float ar = BinaryPrimitives.ReadSingleLittleEndian(hdr[pos..]); pos += 4;
        double sm, st;
        if (keepConverts)
        {
            sm = BinaryPrimitives.ReadDoubleLittleEndian(hdr[pos..]); pos += 8;
            st = BinaryPrimitives.ReadDoubleLittleEndian(hdr[pos..]); pos += 8;
        }
        else
        {
            sm = BinaryPrimitives.ReadSingleLittleEndian(hdr[pos..]); pos += 4;
            st = BinaryPrimitives.ReadSingleLittleEndian(hdr[pos..]); pos += 4;
        }
        float stackLen = 0.7f;
        if (hasSl)
        {
            stackLen = BinaryPrimitives.ReadSingleLittleEndian(hdr[pos..]); pos += 4;
        }
        int nTp = (int)BitPrimitives.ReadUvar(hdr, ref pos);
        int nObj = (int)BitPrimitives.ReadUvar(hdr, ref pos);
        int kKeys = (mode == 3 && cs > 0) ? Math.Max(1, (int)Math.Round(cs)) : 4;

        var bm = new DecodedBeatmap
        {
            FormatVersion = ver,
            Mode = mode,
            KeepConverts = keepConverts,
            StackLeniency = stackLen,
            DrainRate = hp,
            CircleSize = cs,
            OverallDifficulty = od,
            ApproachRate = ar,
            SliderMultiplier = sm,
            SliderTickRate = st,
        };

        if (cols.TryGetValue("brk", out byte[]? brkBuf))
        {
            int bp = 0;
            int nb = (int)BitPrimitives.ReadUvar(brkBuf, ref bp);
            long prevEnd = 0;
            for (int i = 0; i < nb; i++)
            {
                long s = prevEnd + BitPrimitives.ReadSvar(brkBuf, ref bp);
                long dur = BitPrimitives.ReadSvar(brkBuf, ref bp);
                long e = s + dur;
                bm.Breaks.Add(new BreakPeriod((int)s, (int)e));
                prevEnd = e;
            }
        }

        // Decode TimingPoints
        if (nTp > 0)
        {
            byte[] tpF = cols["tp_f"];
            int nOffD = 0;
            foreach (byte f in tpF) if ((f & 2) == 0) nOffD++;
            long[] offD = nOffD > 0 ? BitPrimitives.DecodeZz1(cols["tp_off_d"], nOffD) : [];
            byte[] offFb = cols.GetValueOrDefault("tp_off_f", []);
            byte[] blT = cols["tp_bl_t"];
            byte[] blIb = cols.GetValueOrDefault("tp_bl_i", []);
            byte[] blFb = cols.GetValueOrDefault("tp_bl_f", []);
            byte[] tpMb = cols.GetValueOrDefault("tp_m", []);
            int di = 0, fi = 0, bip = 0, bfp = 0, mi = 0;
            long prevOff = 0;
            for (int i = 0; i < nTp; i++)
            {
                byte f = tpF[i];
                bool uninh = (f & 1) != 0;
                double off;
                if ((f & 2) != 0)
                {
                    off = BinaryPrimitives.ReadDoubleLittleEndian(offFb.AsSpan(fi)); fi += 8;
                }
                else
                {
                    prevOff += offD[di++]; off = prevOff;
                }
                int meter = (f & 4) != 0 ? (int)BitPrimitives.ReadUvar(tpMb, ref mi) : 4;
                bool kiai = (f & 8) != 0;
                double bl = blT[i] switch
                {
                    0 => -100.0,
                    1 => BitPrimitives.ReadSvar(blIb, ref bip),
                    2 => -100.0 / (BitPrimitives.ReadSvar(blIb, ref bip) / 100.0),
                    3 => 60000.0 / (BitPrimitives.ReadSvar(blIb, ref bip) / 10.0),
                    _ => ReadDoubleAdvance(blFb, ref bfp),
                };
                bm.TimingPoints.Add(new DecodedTimingPoint(off, bl, meter, uninh, kiai));
            }
        }

        var redList = new List<(double Off, double Bl)>();
        foreach (var tp in bm.TimingPoints)
            if (tp.Uninherited) redList.Add((tp.Offset, tp.BeatLength));
        if (redList.Count == 0)
            redList.Add((0.0, 500.0));

        // --- MODE 3: MANIA ---
        if (mode == 3)
        {
            byte[] segBuf = cols["seg_n"];
            int sp = 0;
            int nGrp = (int)BitPrimitives.ReadUvar(segBuf, ref sp);
            int[] segN = new int[redList.Count];
            for (int i = 0; i < segN.Length; i++) segN[i] = (int)BitPrimitives.ReadUvar(segBuf, ref sp);
            long[] tDk = BitPrimitives.DecodeZz1(cols["t_dk"], nGrp);
            long[]? tErr = cols.TryGetValue("t_err", out var teb) ? BitPrimitives.DecodeZz1(teb, nGrp) : null;
            byte[] maskB = cols["m_mask"];
            byte[]? hmaskB = cols.GetValueOrDefault("m_hmask");
            uint[] masks = new uint[nGrp];
            uint[] hmasks = new uint[nGrp];
            int mp = 0, hpPos = 0, nHolds = 0;
            for (int i = 0; i < nGrp; i++)
            {
                if (kKeys <= 8)
                {
                    masks[i] = maskB[i];
                    if (hmaskB != null) hmasks[i] = hmaskB[i];
                }
                else
                {
                    masks[i] = BitPrimitives.ReadUvar(maskB, ref mp);
                    if (hmaskB != null) hmasks[i] = BitPrimitives.ReadUvar(hmaskB, ref hpPos);
                }
                nHolds += System.Numerics.BitOperations.PopCount(hmasks[i]);
            }
            long[]? lnDk = (nHolds > 0 && cols.TryGetValue("m_lndk", out var ldb)) ? BitPrimitives.DecodeZz1(ldb, nHolds) : null;
            long[]? lnErr = (nHolds > 0 && cols.TryGetValue("m_lnerr", out var leb)) ? BitPrimitives.DecodeZz1(leb, nHolds) : null;

            bm.HitObjects.Capacity = nObj;
            int gi = 0, hi = 0;
            for (int ri = 0; ri < segN.Length; ri++)
            {
                var (ro, rb) = redList[ri];
                long pk = 0;
                for (int c = 0; c < segN[ri]; c++)
                {
                    pk += tDk[gi];
                    int t = (int)(ro + pk * rb / 4.0) + (int)(tErr?[gi] ?? 0);
                    uint mk = masks[gi], hm = hmasks[gi];
                    gi++;
                    while (mk != 0)
                    {
                        uint lsb = mk & (~mk + 1);
                        int col = System.Numerics.BitOperations.TrailingZeroCount(lsb);
                        mk ^= lsb;
                        if ((hm & lsb) != 0)
                        {
                            long ek = pk + lnDk![hi];
                            int endT = (int)(ro + ek * rb / 4.0) + (int)(lnErr?[hi] ?? 0);
                            hi++;
                            bm.HitObjects.Add(new DecodedHitObject { Kind = ObjectKind.Hold, Time = t, X = col, EndTime = endT });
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

        // --- MODE 1: TAIKO ---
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
            long[]? tkErr = cols.TryGetValue("tk_err", out var teb) ? BitPrimitives.DecodeZz1(teb, nObj) : null;
            byte[] tkDs = cols.GetValueOrDefault("tk_ds", []);
            int ovi = 0, dsp = 0, oi = 0;
            bm.HitObjects.Capacity = nObj;
            for (int ri = 0; ri < segN.Length; ri++)
            {
                var (ro, rb) = redList[ri];
                long pk = 0;
                for (int c = 0; c < segN[ri]; c++)
                {
                    byte v = tkJ[oi];
                    long dk;
                    int kind, kt = 0;
                    if (v < 240) { kt = v / 60; dk = v % 60; kind = 0; }
                    else if (v < 244) { kt = v - 240; dk = tkOv[ovi++]; kind = 0; }
                    else if (v == 244 || v == 246) { dk = tkOv[ovi++]; kind = 1; kt = v == 246 ? 2 : 0; }
                    else { dk = tkOv[ovi++]; kind = 2; }
                    pk += dk;
                    int t = (int)(ro + pk * rb / 4.0) + (int)(tkErr?[oi] ?? 0);
                    oi++;
                    if (kind == 0)
                        bm.HitObjects.Add(new DecodedHitObject { Kind = ObjectKind.Circle, Time = t, TaikoFlags = (byte)kt });
                    else if (kind == 1)
                    {
                        int slides = tkDs[dsp++];
                        double len = ReadDoubleAdvance(tkDs, ref dsp);
                        if (slides == 255) slides = (int)BitPrimitives.ReadUvar(tkDs, ref dsp);
                        bm.HitObjects.Add(new DecodedHitObject { Kind = ObjectKind.Slider, Time = t, TaikoFlags = (byte)kt, Slides = slides, Length = len });
                    }
                    else
                    {
                        long dur = BitPrimitives.ReadSvar(tkDs, ref dsp);
                        bm.HitObjects.Add(new DecodedHitObject { Kind = ObjectKind.Spinner, Time = t, EndTime = t + (int)dur });
                    }
                }
            }
            return bm;
        }

        // --- MODE 0: STD & MODE 2: CATCH ---
        {
            byte[] segBuf = cols["seg_n"];
            int sp = 0;
            int[] segN = new int[redList.Count];
            for (int i = 0; i < segN.Length; i++) segN[i] = (int)BitPrimitives.ReadUvar(segBuf, ref sp);
            long[] tDk = BitPrimitives.DecodeZz1(cols["t_dk"], nObj);
            long[]? tErr = cols.TryGetValue("t_err", out var teb) ? BitPrimitives.DecodeZz1(teb, nObj) : null;
            byte[] kinds = cols["kinds"];
            byte[]? hsPacked = cols.GetValueOrDefault("hs");

            int[] ts = new int[nObj];
            int[] dts = new int[nObj];
            int pt = 0, oi = 0;
            for (int ri = 0; ri < segN.Length; ri++)
            {
                var (ro, rb) = redList[ri];
                long pk = 0;
                for (int c = 0; c < segN[ri]; c++)
                {
                    pk += tDk[oi];
                    int t = (int)(ro + pk * rb / 4.0) + (int)(tErr?[oi] ?? 0);
                    ts[oi] = t;
                    dts[oi] = t - pt;
                    pt = t;
                    oi++;
                }
            }

            int[]? cxDx = null;
            int[] sx = [], sy = [], jx = [], jy = [], wx = [], wy = [];
            if (mode == 2)
            {
                int nCx = 0;
                foreach (byte k in kinds) if (k <= 1) nCx++;
                cxDx = nCx > 0 ? BitPrimitives.DecodeZz2(cols["cx"], nCx) : [];
            }
            else
            {
                int ns = 0, nj = 0, nw = 0;
                for (int i = 0; i < nObj; i++)
                {
                    if (dts[i] <= 115) ns++;
                    else if (dts[i] <= 250) nj++;
                    else nw++;
                }
                if (ns > 0) BitPrimitives.JoinCf2(cols["s_lo"], cols["s_x"], cols["s_y"], ns, out sx, out sy);
                if (nj > 0) BitPrimitives.JoinCf2(cols["j_lo"], cols["j_x"], cols["j_y"], nj, out jx, out jy);
                if (nw > 0) BitPrimitives.JoinCf2(cols["w_lo"], cols["w_x"], cols["w_y"], nw, out wx, out wy);
            }

            int nSl = 0, nSp = 0;
            foreach (byte k in kinds) { if (k == 1) nSl++; else if (k == 2) nSp++; }
            byte[] slCt = [], slSl = [], slLt = [], slLk = [], slLf = [], slRed = [], slEsf = [], slEs = [];
            int[] ptCounts = [], adxArr = [], adyArr = [];
            if (nSl > 0)
            {
                slCt = cols["sl_ct"];
                byte[] slNp = cols.GetValueOrDefault("sl_np", []);
                int npp = 0, totB = 0, totPts = 0;
                ptCounts = new int[nSl];
                for (int i = 0; i < nSl; i++)
                {
                    byte c = slCt[i];
                    int cnt = c == 0 ? 2 : (c == 1 ? 1 : (int)BitPrimitives.ReadUvar(slNp, ref npp));
                    ptCounts[i] = cnt;
                    totPts += cnt;
                    if (c == 4) totB += cnt;
                }
                slRed = cols.GetValueOrDefault("sl_red", []);
                int nRed = 0;
                for (int i = 0; i < totB; i++) if (BitPrimitives.GetBit(slRed, i)) nRed++;
                int nAn = totPts - nRed;
                if (nAn > 0) BitPrimitives.JoinCf2(cols["sl_lo"], cols["sl_ax"], cols["sl_ay"], nAn, out adxArr, out adyArr);
                slSl = cols["sl_sl"];
                slLt = cols["sl_lt"];
                slLk = cols.GetValueOrDefault("sl_lk", []);
                slLf = cols.GetValueOrDefault("sl_lf", []);
                slEsf = cols.GetValueOrDefault("sl_esf", []);
                slEs = cols.GetValueOrDefault("sl_es", []);
            }
            long[] spDur = nSp > 0 ? BitPrimitives.DecodeZz1(cols["sp"], nSp) : [];

            bm.HitObjects.Capacity = nObj;
            int si = 0, ji = 0, wi = 0, cxi = 0, sli = 0, rbi = 0, ai = 0, lkp = 0, lfp = 0, spi = 0, esp = 0;
            int gti = 0, px = 0, py = 0;
            double greenSv = 1.0, prevLen = 0.0;

            for (int i = 0; i < nObj; i++)
            {
                int t = ts[i], dt = dts[i];
                byte k = kinds[i];
                byte hsWfc = hsPacked != null ? (byte)(BitPrimitives.GetNibble(hsPacked, i) << 1) : (byte)0;
                while (gti < bm.TimingPoints.Count && bm.TimingPoints[gti].Offset <= t + 0.01)
                {
                    var tpItem = bm.TimingPoints[gti++];
                    greenSv = tpItem.Uninherited ? 1.0 : (-100.0 / Math.Clamp(tpItem.BeatLength, -1000.0, -10.0));
                }

                int x, y;
                if (mode == 2)
                {
                    if (k <= 1) px += cxDx![cxi++];
                    x = px; y = 0;
                }
                else
                {
                    if (dt <= 115) { x = px + sx[si]; y = py + sy[si]; si++; }
                    else if (dt <= 250) { x = px + jx[ji]; y = py + jy[ji]; ji++; }
                    else { x = wx[wi]; y = wy[wi]; wi++; }
                    if (k <= 1) { px = x; py = y; }
                }

                if (k == 0)
                {
                    bm.HitObjects.Add(new DecodedHitObject { Kind = ObjectKind.Circle, Time = t, X = x, Y = y, HitSoundWfc = hsWfc });
                }
                else if (k == 1)
                {
                    byte c = slCt[sli];
                    byte ct = CtMap[c];
                    int cnt = ptCounts[sli];
                    bool isB = c == 4;
                    var pts = new PointI[cnt];
                    int ax = x, ay = y, adx = 0, ady = 0;
                    for (int q = 0; q < cnt; q++)
                    {
                        if (isB && BitPrimitives.GetBit(slRed, rbi++))
                        {
                            pts[q] = new PointI(ax, ay);
                            continue;
                        }
                        adx += adxArr[ai]; ady += adyArr[ai]; ai++;
                        ax += adx; ay += ady;
                        pts[q] = new PointI(ax, ay);
                    }
                    int slides = slSl[sli];
                    if (slides == 255) slides = (int)BitPrimitives.ReadUvar(slLk, ref lkp);
                    byte lt = slLt[sli];
                    sli++;
                    double len;
                    if (lt == 0) len = prevLen;
                    else if (lt == 1) len = BitPrimitives.ReadUvar(slLk, ref lkp);
                    else if (lt == 2) len = ReadDoubleAdvance(slLf, ref lfp);
                    else len = (BitPrimitives.ReadUvar(slLk, ref lkp) / SnapMultiplier(lt)) * sm * 100.0 * greenSv;
                    prevLen = len;

                    byte[]? esArr = null;
                    if (keepConverts && mode == 0)
                    {
                        esArr = new byte[slides + 1];
                        if (BitPrimitives.GetBit(slEsf, sli - 1))
                        {
                            for (int ei = 0; ei < esArr.Length; ei++)
                                esArr[ei] = (byte)(BitPrimitives.GetNibble(slEs, esp++) << 1);
                        }
                        else
                        {
                            Array.Fill(esArr, hsWfc);
                        }
                    }

                    bm.HitObjects.Add(new DecodedHitObject
                    {
                        Kind = ObjectKind.Slider,
                        Time = t,
                        X = x,
                        Y = y,
                        HitSoundWfc = hsWfc,
                        CurveType = ct,
                        Points = pts,
                        Slides = slides,
                        Length = len,
                        EdgeSoundsWfc = esArr,
                    });
                }
                else
                {
                    bm.HitObjects.Add(new DecodedHitObject { Kind = ObjectKind.Spinner, Time = t, EndTime = t + (int)spDur[spi++], HitSoundWfc = hsWfc });
                }
            }
            return bm;
        }
    }

    private static double ReadDoubleAdvance(byte[] buf, ref int pos)
    {
        double v = BinaryPrimitives.ReadDoubleLittleEndian(buf.AsSpan(pos));
        pos += 8;
        return v;
    }

    public static double Verify(ParsedBeatmap orig, DecodedBeatmap dec, bool snap1e4 = false, bool keepConverts = false)
    {
        if (dec.FormatVersion != (orig.FormatVersion & 0xFF)) throw new InvalidDataException($"ver mismatch {orig.BeatmapId}");
        if (dec.Mode != orig.Mode) throw new InvalidDataException($"mode mismatch {orig.BeatmapId}");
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
}
