using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace BeatmapEnc.Replay;

/// <summary>
/// Exact IEEE-754 float32 axis fitter and lossless residual coder (RPF7/RPF8 parity, zero external tables):
/// - tag 1: affine float32 (g * (float)step + (float)off) + zigzag residual (exact 0-ULP on scaled screen coords!)
/// - tag 3: cyclic phase-sorted lattice unique residual (zigzag) + repeat XOR
/// - tag 4: cyclic phase-sorted lattice unique residual (delta-1) + repeat XOR
/// - tag 5: osu! tablet/device affine transform (10/3)
/// - tag 6: regular lattice unique-point residual with RPF5 conditional exponent/phase prediction + repeat XOR
/// - tag 7: regular lattice frame-wise delta-1 residual
/// - tag 9: mouse_tail_v2 (direct step + optional gamma=0.5 / screen-space RES_LIST + sig7 + NS=59 rANS)
/// - tag 10: raw byte-plane fallback
/// </summary>
internal static class Rpf9TailCoder
{
    private static readonly (int W, int H)[] ResList =
    [
        (1920, 1080), (2560, 1440), (1366, 768), (1600, 900), (1680, 1050), (1024, 768),
        (1440, 900), (1280, 800), (2560, 1080), (1280, 1024), (1920, 1440), (1360, 768),
        (1152, 864), (800, 600), (1280, 960), (1920, 1200), (3840, 2160), (3440, 1440),
        (1400, 1050), (1600, 1200), (2560, 1600), (1600, 1024), (1280, 720), (1536, 864),
    ];

    private static readonly int[] CondPeriods = [0, 1, 4, 5, 16, 31, 93, 165];

    private static readonly double[] KnownScales =
    [
        2.25, 3.0, 1.6, 1.875, 2.1875, 2.0, 1.5, 1.25, 2.5, 1.75, 1.8, 4.5, 3.3333333333333335,
        12.890625, 11.625, 11.6015625, 1.0, 4.0, 16.0, 256.0,
    ];

    public readonly struct AxisFit
    {
        public readonly int[] Grid;
        public readonly byte Tag;
        public readonly double Scale;
        public readonly double Phase;
        public readonly double MotionScale;
        public readonly byte[] SideRaw;
        public readonly byte[]? MouseTailBlob;

        public AxisFit(int[] grid, byte tag, double scale, double phase, double motionScale, byte[] sideRaw, byte[]? mouseTailBlob = null)
        {
            Grid = grid;
            Tag = tag;
            Scale = scale;
            Phase = phase;
            MotionScale = motionScale;
            SideRaw = sideRaw;
            MouseTailBlob = mouseTailBlob;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint DeviceBase(int g, int axis)
    {
        float offset = axis == 0 ? -127.99996948242188f : -55.99998474121094f;
        return BitConverter.SingleToUInt32Bits(g * 0.29999998f + offset);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint LatticeBase(int g, double scale, double phase) =>
        BitConverter.SingleToUInt32Bits((float)((g + phase) / scale));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint AffineBase(int g, float step, float offset) =>
        BitConverter.SingleToUInt32Bits((float)g * step + offset);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Sig7Scale(double x)
    {
        // Pure IEEE-754 comparison table (zero libm Log10/Pow calls) — bit-identical across all OS/CPU targets.
        double ax = Math.Abs(x);
        if (ax == 0.0) return 1e6;
        if (ax >= 1e6) return 1.0;
        if (ax >= 1e5) return 10.0;
        if (ax >= 1e4) return 100.0;
        if (ax >= 1e3) return 1e3;
        if (ax >= 1e2) return 1e4;
        if (ax >= 1e1) return 1e5;
        if (ax >= 1.0) return 1e6;
        if (ax >= 0.1) return 1e7;
        return 1e8;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Sig7Round(float xf)
    {
        double x = xf;
        double sc = Sig7Scale(x);
        return (float)(Math.Round(x * sc) / sc);
    }

    public static AxisFit FitAxis(ReadOnlySpan<uint> a, int axis, bool tryMouseTailV2, int brotliQuality)
    {
        int n = a.Length;
        // 1. Fast path: osu! stable device transform (10/3)
        int[] devGrid = new int[n];
        double devOff = axis == 0 ? 128.0 : 56.0;
        int devExact = 0;
        bool devBoundsOk = true;
        for (int i = 0; i < n; i++)
        {
            double x = BitConverter.UInt32BitsToSingle(a[i]);
            double gf = Math.Round((x + devOff) / 0.29999998);
            if (Math.Abs(gf) > 1_000_000_000.0) { devBoundsOk = false; break; }
            int g = (int)gf;
            devGrid[i] = g;
            if (DeviceBase(g, axis) == a[i]) devExact++;
        }
        if (devBoundsOk && devExact > n * 0.90)
        {
            var xor = new uint[n];
            for (int i = 0; i < n; i++)
                xor[i] = a[i] ^ DeviceBase(devGrid[i], axis);
            var side = new List<byte>();
            Rpf9Planes.AppendSparseOrPlanes(side, xor, 0);
            return new AxisFit(devGrid, 5, 10.0 / 3.0, 0.0, 10.0 / 3.0, side.ToArray());
        }

        double[] xf = ArrayPool<double>.Shared.Rent(n);
        float[] xf32 = ArrayPool<float>.Shared.Rent(n);
        try
        {
            double minX = double.MaxValue, maxX = double.MinValue;
            for (int i = 0; i < n; i++)
            {
                float f = BitConverter.UInt32BitsToSingle(a[i]);
                xf32[i] = f;
                double d = f;
                xf[i] = d;
                if (d < minX) minX = d;
                if (d > maxX) maxX = d;
            }
            ReadOnlySpan<double> xs = xf.AsSpan(0, n);
            ReadOnlySpan<float> xs32 = xf32.AsSpan(0, n);

            // Fast path: check exact affine float32 fit for standard screen playfield scales
            if (maxX - minX >= 1.0 && n >= 64)
            {
                for (int sIdx = 0; sIdx < KnownScales.Length; sIdx++)
                {
                    double sc = KnownScales[sIdx];
                    if (sc > 10.0) continue;
                    var aff = TryFitAffine(xs32, sc);
                    if (aff.HasValue)
                    {
                        var (stepF, offF, hitRate) = aff.Value;
                        if (hitRate >= 0.995)
                        {
                            double inv = 1.0 / stepF;
                            if (TryBuildAffineFit(a, xs, stepF, offF, inv, out var exactAff))
                                return exactAff;
                        }
                    }
                }
            }

            // Collect candidate scales: InferLattice + KnownScales hitting well + exact 262144-pt Spectrum FFT peaks
            var (latScale, latPhase) = InferLattice(xs);
            var candScales = new List<double>(16);
            void AddScale(double s)
            {
                if (!double.IsFinite(s) || s <= 0.1 || s >= 1000.0) return;
                for (int i = 0; i < candScales.Count; i++)
                    if (Math.Abs(candScales[i] - s) <= 0.0001) return;
                candScales.Add(s);
            }

            AddScale(latScale);
            bool needSpectrum = maxX - minX >= 1.0 && n >= 64 &&
                (latScale > 50.0 || ScoreLatticeHit(a, xs, latScale, latPhase) < 0.99);

            if (needSpectrum)
            {
                foreach (double sc in KnownScales)
                {
                    double ph = EstimatePhase(xs, sc);
                    double hit = ScoreLatticeHit(a, xs, sc, ph);
                    if (hit > 0.70) AddScale(sc);
                }
                // Exact RPF7 262144-pt FFT spectrum peaks (finds 1.32, 1.39, 1.93, 2.50, 2.73, 2.92, 69.19, etc.)
                foreach (double sc in FindSpectrumScales(xs))
                    AddScale(sc);
            }

            AxisFit? bestFit = null;
            double bestScore = double.MaxValue;
            int tailQ = Math.Min(brotliQuality, 5);

            void ConsiderFit(in AxisFit fit, int compressedTailLen)
            {
                double motEst = EstimateGridMotionBytes(fit.Grid);
                int hdrCost = fit.Tag == 9 ? 12 : 17;
                double score = motEst + compressedTailLen + hdrCost;
                if (bestFit == null || score < bestScore)
                {
                    bestScore = score;
                    bestFit = fit;
                }
            }

            for (int si = 0; si < candScales.Count; si++)
            {
                double sc = candScales[si];
                double ph = si == 0 ? latPhase : EstimatePhase(xs, sc);

                // (a) Affine float32 candidate (tag 1)
                if (maxX - minX >= 1.0 && n >= 64)
                {
                    var aff = TryFitAffine(xs32, sc);
                    if (aff.HasValue)
                    {
                        var (stepF, offF, _) = aff.Value;
                        double inv = 1.0 / stepF;
                        if (TryBuildAffineFit(a, xs, stepF, offF, inv, out var affFit))
                        {
                            int cLen = Rpf9Brotli.Compress(affFit.SideRaw, tailQ).Length;
                            ConsiderFit(in affFit, cLen);
                            // If nearly 100% exact, skip heavier cyclic/mouse trials for this scale!
                            if (affFit.SideRaw.Length <= 4)
                                continue;
                        }
                    }
                }

                // (b) Lattice grid for tags 6, 7, 3, 4, 9
                int[] grid = new int[n];
                bool ok = true;
                for (int i = 0; i < n; i++)
                {
                    double gf = Math.Round(xs[i] * sc - ph);
                    if (!double.IsFinite(gf) || Math.Abs(gf) > 1_000_000_000.0) { ok = false; break; }
                    grid[i] = (int)gf;
                }
                if (!ok) continue;

                // Unique residual with RPF5 conditional prediction (tag 6)
                var (uSide, uCost) = EncodeUniqueConditional(a, grid, sc, ph, tailQ);
                ConsiderFit(new AxisFit(grid, 6, sc, ph, sc, uSide), uCost);

                // Frame-wise delta-1 (tag 7) only if unique wasn't already tiny
                if (uSide.Length > n / 2)
                {
                    uint[] diff = new uint[n];
                    for (int i = 0; i < n; i++)
                        diff[i] = unchecked(a[i] - LatticeBase(grid[i], sc, ph));
                    byte[] dSide = Rpf9Planes.PackU32(diff, 1);
                    int dCost = Rpf9Brotli.Compress(dSide, tailQ).Length;
                    ConsiderFit(new AxisFit(grid, 7, sc, ph, sc, dSide), dCost);
                }

                // Cyclic phase-sorted unique residual (tags 3 & 4) — huge win on non-affine scaled replays!
                if (uCost > 64 && n >= 64)
                {
                    var cyc = TryBuildCyclicFit(a, grid, xs, sc, ph, tailQ);
                    if (cyc.HasValue)
                    {
                        var cv = cyc.Value;
                        ConsiderFit(in cv.Fit, cv.Cost);
                    }
                }
            }

            // Try tag=9 (mouse_tail_v2 + residual8.drift) on winning candidate AND top non-artifact scales (sc <= 25)!
            if (tryMouseTailV2 && n >= 32 && bestFit.HasValue)
            {
                double bestTailPerFrame = bestFit.Value.SideRaw.Length > 0
                    ? (double)Rpf9Brotli.Compress(bestFit.Value.SideRaw, tailQ).Length / n
                    : 0.0;
                if (bestTailPerFrame > 0.08)
                {
                    // Gather up to 4 distinct (scale, phase) grids to test tag=9 against.
                    // Strongly prefer scales in [0.4, 25.0] (avoid decimal-rounding artifacts like 166.73!).
                    var t9Scales = new List<(double Sc, double Ph, int[] Grid)>(4);
                    void AddT9Grid(double sc, double ph, int[] g)
                    {
                        for (int k = 0; k < t9Scales.Count; k++)
                            if (Math.Abs(t9Scales[k].Sc - sc) <= 0.002) return;
                        t9Scales.Add((sc, ph, g));
                    }

                    var bf = bestFit.Value;
                    AddT9Grid(bf.MotionScale, bf.Tag == 1 ? 0.0 : bf.Phase, bf.Grid);

                    for (int si = 0; si < candScales.Count && t9Scales.Count < 4; si++)
                    {
                        double sc = candScales[si];
                        if (sc > 25.0) continue;
                        double ph = si == 0 ? latPhase : EstimatePhase(xs, sc);
                        int[] g0 = new int[n];
                        bool gOk = true;
                        for (int i = 0; i < n; i++)
                        {
                            double gf = Math.Round(xs[i] * sc - ph);
                            if (!double.IsFinite(gf) || Math.Abs(gf) > 1_000_000_000.0) { gOk = false; break; }
                            g0[i] = (int)gf;
                        }
                        if (gOk) AddT9Grid(sc, ph, g0);
                    }

                    for (int ti = 0; ti < t9Scales.Count; ti++)
                    {
                        var (sc, ph, gr) = t9Scales[ti];
                        byte[]? mb = TryEncodeMouseTailV2(a, gr, axis, brotliQuality);
                        if (mb != null)
                            ConsiderFit(new AxisFit(gr, 9, sc, 0.0, sc, [], mb), mb.Length);
                        // Also evaluate causal ULP drift coder (residual8.drift) on non-artifact lattice!
                        if (n >= 64)
                        {
                            byte[] dr = EncodeDriftTag9(a, gr, sc, ph);
                            if (dr.Length < bestScore)
                                ConsiderFit(new AxisFit(gr, 9, sc, 0.0, sc, [], dr), dr.Length);
                        }
                    }
                }
            }

            if (bestFit.HasValue)
                return bestFit.Value;

            // Raw fallback (tag 10)
            int[] rawGrid = new int[n];
            for (int i = 0; i < n; i++)
                rawGrid[i] = (int)Math.Clamp(Math.Round(xs[i]), -1_000_000_000.0, 1_000_000_000.0);
            return new AxisFit(rawGrid, 10, 1.0, 0.0, 1.0, Rpf9Planes.PackU32(a, 0));
        }
        finally
        {
            ArrayPool<double>.Shared.Return(xf);
            ArrayPool<float>.Shared.Return(xf32);
        }
    }

    public static uint[] DecodeAxis(
        byte tag,
        double scale,
        double phase,
        ReadOnlySpan<int> grid,
        int axis,
        ReadOnlySpan<byte> sideRaw,
        ref int sidePos,
        ReadOnlySpan<byte> mouseTailBlob)
    {
        int n = grid.Length;
        var a = new uint[n];
        if (tag == 1)
        {
            float step = (float)scale;
            float off = (float)phase;
            uint[] zig = Rpf9Planes.ReadSparseOrPlanes(sideRaw, ref sidePos, n);
            for (int i = 0; i < n; i++)
                a[i] = unchecked(AffineBase(grid[i], step, off) + (uint)Rpf9Planes.UnZigZag32(zig[i]));
            return a;
        }
        if (tag == 5)
        {
            uint[] xor = Rpf9Planes.ReadSparseOrPlanes(sideRaw, ref sidePos, n);
            for (int i = 0; i < n; i++)
                a[i] = DeviceBase(grid[i], axis) ^ xor[i];
            return a;
        }
        if (tag == 6)
        {
            DecodeUniqueConditional(grid, scale, phase, sideRaw, ref sidePos, a);
            return a;
        }
        if (tag is 3 or 4)
        {
            DecodeCyclic(grid, scale, phase, tag == 4, sideRaw, ref sidePos, a);
            return a;
        }
        if (tag == 7)
        {
            int len = n * 4;
            if (sidePos + len > sideRaw.Length)
                throw new InvalidDataException("Truncated tag=7 axis residual.");
            uint[] diff = new uint[n];
            Rpf9Planes.UnpackU32(sideRaw.Slice(sidePos, len), diff, 1);
            sidePos += len;
            for (int i = 0; i < n; i++)
                a[i] = unchecked(LatticeBase(grid[i], scale, phase) + diff[i]);
            return a;
        }
        if (tag == 9)
        {
            DecodeMouseTailV2(grid, mouseTailBlob, a);
            return a;
        }
        if (tag == 10)
        {
            int len = n * 4;
            if (sidePos + len > sideRaw.Length)
                throw new InvalidDataException("Truncated tag=10 axis raw planes.");
            Rpf9Planes.UnpackU32(sideRaw.Slice(sidePos, len), a, 0);
            sidePos += len;
            return a;
        }
        throw new InvalidDataException($"Unknown RPF9 axis tag: {tag}.");
    }

    // Fast delta-1 zigzag bitlen proxy for grid motion entropy (matches relative ranking of rpf3.motion).
    private static double EstimateGridMotionBytes(ReadOnlySpan<int> grid)
    {
        double bits = 0.0;
        int prev = 0, pVel = 0;
        for (int i = 0; i < grid.Length; i++)
        {
            int d = grid[i] - prev;
            prev = grid[i];
            int err = d - pVel;
            pVel = d;
            uint zz = Rpf9Planes.ZigZag32(err);
            bits += zz == 0 ? 1.0 : (2.0 + 1.5 * System.Numerics.BitOperations.Log2(zz + 1u));
        }
        return bits * 0.125;
    }

    private static bool TryBuildAffineFit(
        ReadOnlySpan<uint> a, ReadOnlySpan<double> xs, float stepF, float offF, double motionScale, out AxisFit fit)
    {
        int n = a.Length;
        if (!double.IsFinite(motionScale) || motionScale <= 0.0 || motionScale >= 1000.0)
        {
            fit = default;
            return false;
        }
        int[] grid = new int[n];
        uint[] zig = new uint[n];
        for (int i = 0; i < n; i++)
        {
            double gf = Math.Round((xs[i] - offF) / stepF);
            if (!double.IsFinite(gf) || Math.Abs(gf) > 1_000_000_000.0)
            {
                fit = default;
                return false;
            }
            int g = (int)gf;
            grid[i] = g;
            int diff = unchecked((int)(a[i] - AffineBase(g, stepF, offF)));
            zig[i] = Rpf9Planes.ZigZag32(diff);
        }
        var side = new List<byte>();
        Rpf9Planes.AppendSparseOrPlanes(side, zig, 0);
        fit = new AxisFit(grid, 1, stepF, offF, motionScale, side.ToArray());
        return true;
    }

    // Direct C# port of rpf7.fit_affine (checks float32 step neighbours and recovers integer origin).
    private static (float Step, float Offset, double HitRate)? TryFitAffine(ReadOnlySpan<float> x, double scale)
    {
        int n = x.Length;
        int stride = Math.Max(1, n / 512);
        int sn = (n + stride - 1) / stride;
        Span<float> sample = stackalloc float[Math.Min(sn, 512)];
        int sm = 0;
        for (int i = 0; i < n && sm < sample.Length; i += stride)
            sample[sm++] = x[i];
        sample = sample.Slice(0, sm);

        float step0 = (float)(1.0 / scale);
        uint step0u = BitConverter.SingleToUInt32Bits(step0);
        Span<float> steps = stackalloc float[7];
        for (int k = -3; k <= 3; k++)
            steps[k + 3] = BitConverter.UInt32BitsToSingle(unchecked(step0u + (uint)k));

        Span<float> shifted = stackalloc float[sm];
        Span<float> products = stackalloc float[sm];

        // Build candidate integer shifts around screen origin
        int loSh = (int)Math.Round(-32.0 * scale);
        int hiSh = (int)Math.Round(257.0 * scale);
        var shiftSet = new List<int>(64);
        if (hiSh - loSh > 1800)
        {
            for (int v = -32; v <= 256; v += 8)
                shiftSet.Add((int)Math.Round(v * scale));
        }
        else
        {
            int tStride = Math.Max(1, sm / 32);
            Span<float> tiny = stackalloc float[32];
            int tm = 0;
            for (int i = 0; i < sm && tm < 32; i += tStride)
                tiny[tm++] = sample[i];
            tiny = tiny.Slice(0, tm);
            Span<double> q0 = stackalloc double[tm];
            for (int i = 0; i < tm; i++)
                q0[i] = Math.Round((double)tiny[i] * scale);

            var scored = new List<(int Hits, int Shift)>(64);
            Span<float> deltas = stackalloc float[tm];
            for (int sh = loSh; sh <= hiSh; sh += 4)
            {
                int bestH = 0;
                for (int i = 0; i < tm; i++) shifted[i] = (float)(q0[i] + sh);
                for (int si = 0; si < 7; si++)
                {
                    int h = ScoreAffine(tiny, shifted, steps[si], products, deltas, out _);
                    if (h > bestH) bestH = h;
                    if (h == tm) break;
                }
                if (bestH >= tm / 4)
                    scored.Add((bestH, sh));
            }
            // Also check exact neighbours around top hits!
            scored.Sort(static (a, b) => b.Hits.CompareTo(a.Hits));
            var used = new HashSet<int>();
            int lim = Math.Min(6, scored.Count);
            for (int i = 0; i < lim; i++)
                for (int d = -3; d <= 3; d++)
                    if (used.Add(scored[i].Shift + d)) shiftSet.Add(scored[i].Shift + d);
            for (int v = -32; v <= 256; v += 8)
            {
                int s = (int)Math.Round(v * scale);
                if (used.Add(s)) shiftSet.Add(s);
            }
        }

        Span<double> q = stackalloc double[sm];
        for (int i = 0; i < sm; i++)
            q[i] = Math.Round((double)sample[i] * scale);
        Span<float> dBuf = stackalloc float[sm];

        int bestHits = 0;
        float bestStep = 0f, bestOff = 0f;
        for (int si = 0; si < shiftSet.Count; si++)
        {
            int sh = shiftSet[si];
            for (int i = 0; i < sm; i++) shifted[i] = (float)(q[i] + sh);
            for (int k = 0; k < 7; k++)
            {
                float st = steps[k];
                int hits = ScoreAffine(sample, shifted, st, products, dBuf, out float off);
                if (hits > bestHits)
                {
                    if (hits == sm) return (st, off, 1.0);
                    bestHits = hits;
                    bestStep = st;
                    bestOff = off;
                }
            }
        }
        return bestHits > sm * 0.35 ? (bestStep, bestOff, (double)bestHits / sm) : null;
    }

    // Cache the rounded float products for the exact equality test. The
    // candidate order and upper median remain part of the encoding decision.
    private static int ScoreAffine(ReadOnlySpan<float> sample, ReadOnlySpan<float> shifted,
        float step, Span<float> products, Span<float> deltas, out float offset)
    {
        int n = sample.Length;
        var x = MemoryMarshal.Cast<float, Vector<float>>(sample);
        var g = MemoryMarshal.Cast<float, Vector<float>>(shifted[..n]);
        var p = MemoryMarshal.Cast<float, Vector<float>>(products[..n]);
        var d = MemoryMarshal.Cast<float, Vector<float>>(deltas);
        int count = Vector.IsHardwareAccelerated ? x.Length : 0;
        for (int i = 0; i < count; i++)
        {
            var v = g[i] * step;
            p[i] = v;
            d[i] = x[i] - v;
        }
        int tail = count * Vector<float>.Count;
        for (int i = tail; i < n; i++)
        {
            products[i] = shifted[i] * step;
            deltas[i] = sample[i] - products[i];
        }

        offset = MedianFloat(deltas);
        int hits = 0;
        if (Vector.IsHardwareAccelerated)
        {
            var match = Vector<int>.Zero;
            var add = new Vector<float>(offset);
            for (int i = 0; i < count; i++)
                match -= Vector.Equals(x[i], p[i] + add);
            hits = Vector.Sum(match);
        }
        for (int i = tail; i < n; i++)
            if (sample[i] == products[i] + offset) hits++;
        return hits;
    }

    internal static float MedianFloat(Span<float> vals)
    {
        // Select the upper median of finite offsets. Duplicate values are
        // common on screen grids. Cap partition work on adversarial inputs.
        // Preserve the previous sort's tie order if offsets contain -0.
        int target = vals.Length >> 1;
        if (MemoryMarshal.Cast<float, int>(vals).Contains(int.MinValue))
        {
            vals.Sort();
            return vals[target];
        }
        if (Avx2.IsSupported && vals.Length is >= 32 and <= 512)
            return SelectAvx2(vals, target);
        return SelectScalar(vals, target);
    }

    // For each comparison mask, put the smaller lanes at the front and
    // the rest at the back. Only the two outer runs of each store survive.
    private static readonly Vector256<int>[] PartitionOrder = BuildPartitionOrder();

    private static Vector256<int>[] BuildPartitionOrder()
    {
        var table = new Vector256<int>[256];
        Span<int> lanes = stackalloc int[8];
        for (int mask = 0; mask < table.Length; mask++)
        {
            int left = 0, right = 7;
            for (int i = 0; i < 8; i++)
                lanes[(mask & (1 << i)) != 0 ? left++ : right--] = i;
            table[mask] = Vector256.Create(lanes);
        }
        return table;
    }

    private static float SelectAvx2(scoped Span<float> vals, int target)
    {
        Span<float> scratch = stackalloc float[vals.Length];
        int budget = vals.Length * 6;
        while (vals.Length >= 24 && (budget -= vals.Length) >= 0)
        {
            float pivot = vals[vals.Length >> 1];
            var p = Vector256.Create(pivot);
            int lo = 0, hi = vals.Length;
            var matches = Vector256<int>.Zero;
            int i = 0;
            int equal = 0;
            for (; i < (vals.Length & 7); i++)
            {
                float x = vals[i];
                scratch[lo] = scratch[hi - 1] = x;
                int lower = x < pivot ? 1 : 0;
                lo += lower;
                hi -= 1 - lower;
                if (x == pivot) equal++;
            }
            for (; i <= vals.Length - 8; i += 8)
            {
                var v = Vector256.LoadUnsafe(ref vals[0], (nuint)i);
                int mask = Avx.MoveMask(Avx.CompareLessThan(v, p));
                matches -= Avx.CompareEqual(v, p).AsInt32();
                var sorted = Avx2.PermuteVar8x32(v, PartitionOrder[mask]);
                // Processing the scalar remainder first keeps hi - lo divisible by 8.
                // The two stores are either disjoint or identical.
                sorted.StoreUnsafe(ref scratch[0], (nuint)lo);
                sorted.StoreUnsafe(ref scratch[0], (nuint)(hi - 8));
                int lower = BitOperations.PopCount((uint)mask);
                lo += lower;
                hi -= 8 - lower;
            }
            equal += Vector256.Sum(matches);
            if (target >= lo && target < lo + equal) return pivot;
            Span<float> src = vals;
            if (target < lo) vals = scratch[..lo];
            else
            {
                vals = scratch[lo..src.Length];
                target -= lo;
            }
            scratch = src;
        }
        return SelectScalar(vals, target);
    }

    private static float SelectScalar(Span<float> vals, int target)
    {
        int budget = vals.Length * 4;
        while (vals.Length > 12 && (budget -= vals.Length) >= 0)
        {
            float pivot = vals[vals.Length >> 1];
            int lo = 0, hi = vals.Length - 1;
            while (lo <= hi)
            {
                while (vals[lo] < pivot) lo++;
                while (vals[hi] > pivot) hi--;
                if (lo > hi) break;
                (vals[lo], vals[hi]) = (vals[hi], vals[lo]);
                lo++;
                hi--;
            }
            if (target <= hi) vals = vals[..(hi + 1)];
            else if (target >= lo)
            {
                vals = vals[lo..];
                target -= lo;
            }
            else return pivot;
        }
        vals.Sort();
        return vals[target];
    }

    private static double ScoreLatticeHit(ReadOnlySpan<uint> a, ReadOnlySpan<double> xs, double scale, double phase)
    {
        int n = a.Length;
        int stride = Math.Max(1, n / 512);
        int hits = 0, total = 0;
        for (int i = 0; i < n; i += stride)
        {
            double gf = Math.Round(xs[i] * scale - phase);
            if (!double.IsFinite(gf) || Math.Abs(gf) > 1_000_000_000.0) return 0.0;
            if (LatticeBase((int)gf, scale, phase) == a[i]) hits++;
            total++;
        }
        return total > 0 ? (double)hits / total : 0.0;
    }

    private static double EstimatePhase(ReadOnlySpan<double> xs, double scale)
    {
        int n = xs.Length;
        int stride = Math.Max(1, n / 512);
        double cs = 0.0, sn = 0.0;
        const double twoPi = 2.0 * Math.PI;
        for (int i = 0; i < n; i += stride)
        {
            double v = xs[i] * scale;
            double frac = v - Math.Floor(v);
            var (sin, cos) = DetMath.SinCos(twoPi * frac);
            cs += cos;
            sn += sin;
        }
        return DetMath.Atan2(sn, cs) / twoPi;
    }

    // ==================== RPF7 Spectrum FFT (exact 262144-pt real FFT peak finder) ====================

    private static List<double> FindSpectrumScales(ReadOnlySpan<double> xs)
    {
        const int N = 262144;
        const int binsPerUnit = 256; // exact match to rpf7.spectrum (cycles / osu unit = idx / 1024)
        const double idxToScale = 1.0 / 1024.0;
        var freq = new List<double>(8);

        double[] re = ArrayPool<double>.Shared.Rent(N);
        double[] im = ArrayPool<double>.Shared.Rent(N);
        Span<int> peaks = stackalloc int[2];
        try
        {
            for (int mode = 0; mode < 2; mode++)
            {
                re.AsSpan(0, N).Clear();
                int cnt = 0;
                if (mode == 0)
                {
                    for (int i = 0; i < xs.Length; i++)
                    {
                        double v = xs[i];
                        if (Math.Abs(v) < 768.0 && v != 0.0)
                        {
                            int bin = (int)Math.Round(v * binsPerUnit) & (N - 1);
                            re[ReverseBin(bin, 18)] += 1.0;
                            cnt++;
                        }
                    }
                }
                else
                {
                    for (int i = 1; i < xs.Length; i++)
                    {
                        double v = xs[i] - xs[i - 1];
                        if (Math.Abs(v) < 768.0 && v != 0.0)
                        {
                            int bin = (int)Math.Round(v * binsPerUnit) & (N - 1);
                            re[ReverseBin(bin, 18)] += 1.0;
                            cnt++;
                        }
                    }
                }
                if (cnt < 64) continue;

                FftInPlace(re.AsSpan(0, N), im.AsSpan(0, N));

                double invCnt = 1.0 / cnt;
                double maxPow = 0.0;
                int maxIdx = 0;
                const int half = N / 2;
                const int minBin = 512; // exact match to rpf7.spectrum power[:512] = 0 (>= 0.5 cycles / osu unit)
                for (int k = minBin; k < half; k++)
                {
                    double p = Math.Sqrt(re[k] * re[k] + im[k] * im[k]) * invCnt;
                    re[k] = p;
                    if (p > maxPow) { maxPow = p; maxIdx = k; }
                }
                double thr = Math.Max(0.35, 0.78 * maxPow);
                if (maxPow <= 0.35) continue;

                int firstPeak = -1;
                for (int k = minBin + 1; k < half - 1; k++)
                {
                    double p = re[k];
                    if (p > thr && p >= re[k - 1] && p >= re[k + 1])
                    {
                        firstPeak = k;
                        break;
                    }
                }
                int nPeaks = 0;
                if (firstPeak >= 0) peaks[nPeaks++] = firstPeak;
                if (maxIdx != firstPeak) peaks[nPeaks++] = maxIdx;

                for (int pi = 0; pi < nPeaks; pi++)
                {
                    double sc = peaks[pi] * idxToScale;
                    RefineScale(xs, mode == 1, ref sc);
                    if (sc > 0.4 && sc < 130.0)
                    {
                        bool dup = false;
                        foreach (double existing in freq)
                            if (Math.Abs(existing - sc) <= 0.0001) { dup = true; break; }
                        if (!dup) freq.Add(sc);
                    }
                }
            }

            // Check half harmonics
            int origCnt = freq.Count;
            for (int fi = 0; fi < origCnt; fi++)
            {
                double sc = freq[fi];
                if (sc < 2.0) continue;
                int hits = 0, total = 0;
                int stride = Math.Max(1, xs.Length / 1024);
                for (int i = 1; i < xs.Length; i += stride)
                {
                    double v = (xs[i] - xs[i - 1]) * sc * 0.5;
                    if (Math.Abs(v - Math.Round(v)) < 0.015) hits++;
                    total++;
                }
                if (total > 0 && (double)hits / total > 0.85)
                {
                    double h = sc * 0.5;
                    bool dup = false;
                    foreach (double existing in freq)
                        if (Math.Abs(existing - h) <= 0.0001) { dup = true; break; }
                    if (!dup) freq.Add(h);
                }
            }
            return freq;
        }
        finally
        {
            ArrayPool<double>.Shared.Return(re);
            ArrayPool<double>.Shared.Return(im);
        }
    }

    private static void RefineScale(ReadOnlySpan<double> xs, bool useDiff, ref double scale)
    {
        const double twoPi = 2.0 * Math.PI;
        int stride = Math.Max(1, xs.Length / 2048);
        for (int it = 0; it < 4; it++)
        {
            double cs = 0.0, sn = 0.0;
            for (int i = useDiff ? 1 : 0; i < xs.Length; i += stride)
            {
                double v = useDiff ? xs[i] - xs[i - 1] : xs[i];
                if (Math.Abs(v) >= 768.0 || v == 0.0) continue;
                double frac = v * scale;
                frac -= Math.Floor(frac);
                var (sin, cos) = DetMath.SinCos(twoPi * frac);
                cs += cos;
                sn += sin;
            }
            double ph = DetMath.Atan2(sn, cs) / twoPi;
            double sumV = 0.0;
            int cnt = 0;
            for (int i = useDiff ? 1 : 0; i < xs.Length; i += stride)
            {
                double v = useDiff ? xs[i] - xs[i - 1] : xs[i];
                if (Math.Abs(v) >= 768.0 || v == 0.0) continue;
                double e = v * scale - ph;
                e -= Math.Round(e);
                if (Math.Abs(e) < 0.21) { sumV += v; cnt++; }
            }
            if (cnt < 20) break;
            double meanV = sumV / cnt;
            double num = 0.0, den = 0.0;
            for (int i = useDiff ? 1 : 0; i < xs.Length; i += stride)
            {
                double v = useDiff ? xs[i] - xs[i - 1] : xs[i];
                if (Math.Abs(v) >= 768.0 || v == 0.0) continue;
                double e = v * scale - ph;
                e -= Math.Round(e);
                if (Math.Abs(e) < 0.21)
                {
                    double u = v - meanV;
                    num += e * u;
                    den += u * u;
                }
            }
            if (den <= 1e-12) break;
            scale -= num / den;
        }
    }

    // Accumulate the two sparse real histograms directly into bit-reversed
    // bins, preserving the summation order within each bin.
    private static readonly ushort[] Reversed9 = BuildReversed9();

    private static ushort[] BuildReversed9()
    {
        var table = new ushort[512];
        for (int i = 1; i < table.Length; i++)
            table[i] = (ushort)((table[i >> 1] >> 1) | ((i & 1) << 8));
        return table;
    }

    internal static int ReverseBin(int bin, int bits)
        => ((Reversed9[bin & 511] << 9) | Reversed9[bin >> 9]) >> (18 - bits);

    // Start each stage at (1,0) using the original scalar recurrence.
    // Subsampling a larger stage would change the rounding. Both FFT
    // sizes share stages through 65536.
    private static readonly Lazy<(double[] Re, double[] Im)>[] Twiddles =
        Enumerable.Range(0, 18).Select(i => new Lazy<(double[], double[])>(() => BuildStage(1 << i))).ToArray();

    private static (double[], double[]) BuildStage(int half)
    {
        var re = new double[half];
        var im = new double[half];
        var (wi, wr) = DetMath.SinCos(-Math.PI / half);
        double x = 1.0, y = 0.0;
        for (int i = 0; i < half; i++)
        {
            re[i] = x;
            im[i] = y;
            (x, y) = (x * wr - y * wi, x * wi + y * wr);
        }
        return (re, im);
    }

    // Bit-reversed input. Vectorize independent butterflies only, keeping
    // both products separate in each component (no fused multiply-add).
    internal static void FftInPlace(Span<double> re, Span<double> im)
    {
        int n = re.Length;
        if (n is not (65536 or 262144) || im.Length != n)
            throw new ArgumentException("Expected a 65536- or 262144-point spectrum.");

        // Finish the early stages while a whole block fits in L1.
        const int block = 1024;
        for (int i = 0; i < n; i += block)
        {
            // Stage 1 has twiddle (1,0) and finite real input. Its imaginary
            // outputs are all +0, regardless of the pooled buffer contents.
            im.Slice(i, block).Clear();
            for (int j = i; j < i + block; j += 2)
            {
                double a = re[j], b = re[j + 1];
                re[j] = a + b;
                re[j + 1] = a - b;
            }
            FftStages(re.Slice(i, block), im.Slice(i, block), 1);
        }
        FftStages(re, im, BitOperations.Log2(block));
    }

    private static void FftStages(Span<double> re, Span<double> im, int firstStage)
    {
        int n = re.Length;
        ref double real = ref MemoryMarshal.GetReference(re);
        ref double imag = ref MemoryMarshal.GetReference(im);
        for (int stage = firstStage, half = 1 << stage; half < n; stage++, half <<= 1)
        {
            var (wr, wi) = Twiddles[stage].Value;
            if (Vector.IsHardwareAccelerated && half >= Vector<double>.Count)
            {
                // Every half-stage is a power of two, hence no partial vector.
                for (int i = 0; i < n; i += 2 * half)
                for (int j = 0; j < half; j += Vector<double>.Count)
                {
                    nuint a = (nuint)(i + j), b = a + (nuint)half;
                    var uRe = Vector.LoadUnsafe(ref real, a);
                    var uIm = Vector.LoadUnsafe(ref imag, a);
                    var x = Vector.LoadUnsafe(ref real, b);
                    var y = Vector.LoadUnsafe(ref imag, b);
                    var c = Vector.LoadUnsafe(ref wr[0], (nuint)j);
                    var s = Vector.LoadUnsafe(ref wi[0], (nuint)j);
                    var vRe = x * c - y * s;
                    var vIm = x * s + y * c;
                    (uRe - vRe).StoreUnsafe(ref real, b);
                    (uIm - vIm).StoreUnsafe(ref imag, b);
                    (uRe + vRe).StoreUnsafe(ref real, a);
                    (uIm + vIm).StoreUnsafe(ref imag, a);
                }
            }
            else
            {
                for (int i = 0; i < n; i += 2 * half)
                for (int j = 0; j < half; j++)
                {
                    int a = i + j, b = a + half;
                    double vRe = re[b] * wr[j] - im[b] * wi[j];
                    double vIm = re[b] * wi[j] + im[b] * wr[j];
                    re[b] = re[a] - vRe;
                    im[b] = im[a] - vIm;
                    re[a] += vRe;
                    im[a] += vIm;
                }
            }
        }
    }

    private static (double Scale, double Phase) InferLattice(ReadOnlySpan<double> xs)
    {
        int n = xs.Length;
        if (n < 4) return (1.0, 0.0);

        double[] sorted = xs.ToArray();
        Array.Sort(sorted);
        var gaps = new List<double>(Math.Min(n, 4096));
        double prev = sorted[0];
        for (int i = 1; i < n; i++)
        {
            double cur = sorted[i];
            double g = cur - prev;
            prev = cur;
            if (g > 0.005 && g < 4.0)
                gaps.Add(g);
        }
        if (gaps.Count == 0)
            return (1.0, 0.0);

        var tickCounts = new Dictionary<long, int>(Math.Min(gaps.Count, 256));
        for (int i = 0; i < gaps.Count; i++)
        {
            long tk = (long)Math.Round(gaps[i] * 1000.0);
            tickCounts.TryGetValue(tk, out int c);
            tickCounts[tk] = c + 1;
        }
        long bestTick = 0;
        int bestCnt = -1;
        foreach (var kv in tickCounts)
            if (kv.Value > bestCnt) { bestCnt = kv.Value; bestTick = kv.Key; }

        var inTick = new List<double>();
        for (int i = 0; i < gaps.Count; i++)
            if ((long)Math.Round(gaps[i] * 1000.0) == bestTick)
                inTick.Add(gaps[i]);
        inTick.Sort();
        double step = inTick[inTick.Count >> 1];
        if (step <= 1e-6) return (1.0, 0.0);

        for (int it = 0; it < 3; it++)
        {
            double num = 0.0, den = 0.0;
            for (int i = 0; i < gaps.Count; i++)
            {
                double k = Math.Round(gaps[i] / step);
                if (k > 0.0 && k <= 200.0 && Math.Abs(gaps[i] / step - k) < 0.05)
                {
                    num += k * gaps[i];
                    den += k * k;
                }
            }
            if (den <= 0.0) break;
            step = num / den;
        }

        double scale = 1.0 / step;
        if (!double.IsFinite(scale) || scale <= 0.0 || scale >= 1000.0)
            return (1.0, 0.0);

        double centre = sorted[n >> 1];
        double phase = 0.0;
        int stride = Math.Max(1, n / 1024);
        const double twoPi = 2.0 * Math.PI;
        for (int it = 0; it < 4; it++)
        {
            double cs = 0.0, sn = 0.0;
            for (int i = 0; i < n; i += stride)
            {
                double v = (xs[i] - centre) * scale;
                double frac = v - Math.Floor(v);
                var (sin, cos) = DetMath.SinCos(twoPi * frac);
                cs += cos;
                sn += sin;
            }
            phase = DetMath.Atan2(sn, cs) / twoPi;

            double sumX = 0.0;
            int cnt = 0;
            for (int i = 0; i < n; i += stride)
            {
                double v = (xs[i] - centre) * scale;
                double err = v - phase - Math.Round(v - phase);
                if (Math.Abs(err) < 0.2) { sumX += xs[i]; cnt++; }
            }
            if (cnt == 0) break;
            double meanX = sumX / cnt;
            double num = 0.0, den = 0.0;
            for (int i = 0; i < n; i += stride)
            {
                double v = (xs[i] - centre) * scale;
                double err = v - phase - Math.Round(v - phase);
                if (Math.Abs(err) < 0.2)
                {
                    double u = xs[i] - meanX;
                    num += u * err;
                    den += u * u;
                }
            }
            if (den <= 1e-12) break;
            scale -= num / den;
            if (!double.IsFinite(scale) || scale <= 0.0 || scale >= 1000.0)
                return (1.0, 0.0);
        }
        return (scale, phase + centre * scale);
    }

    // ==================== RPF5 conditional unique residual (tag 6) ====================

    private static void CollectUnique(
        ReadOnlySpan<uint> a, ReadOnlySpan<int> grid, double scale, double phase,
        out int[] uGrid, out uint[] uBase, out uint[] uErr, out uint[] repeatXor)
    {
        int n = a.Length;
        var firstMap = new Dictionary<int, uint>(Math.Min(n, 2048));
        repeatXor = new uint[n];
        for (int i = 0; i < n; i++)
        {
            int g = grid[i];
            if (!firstMap.TryGetValue(g, out uint fv))
                firstMap[g] = a[i];
            else
                repeatXor[i] = a[i] ^ fv;
        }
        int nu = firstMap.Count;
        uGrid = new int[nu];
        firstMap.Keys.CopyTo(uGrid, 0);
        Array.Sort(uGrid);

        uBase = new uint[nu];
        uErr = new uint[nu];
        for (int i = 0; i < nu; i++)
        {
            int g = uGrid[i];
            uint b = LatticeBase(g, scale, phase);
            uBase[i] = b;
            uErr[i] = unchecked(firstMap[g] - b);
        }
    }

    private static void ConditionalTransform(
        ReadOnlySpan<int> u, ReadOnlySpan<uint> baseArr, ReadOnlySpan<uint> src,
        int period, bool inverse, Span<uint> dst)
    {
        Span<long> table = stackalloc long[period];
        table.Clear();
        int prevExp = -1;
        for (int i = 0; i < u.Length; i++)
        {
            int exp = (int)(baseArr[i] >> 23);
            if (exp != prevExp) { table.Clear(); prevExp = exp; }
            int slot = (int)(((long)u[i] % period + period) % period);
            long pred = table[slot];
            uint value;
            if (inverse)
            {
                value = unchecked((uint)(src[i] + pred));
                dst[i] = value;
            }
            else
            {
                value = src[i];
                dst[i] = unchecked((uint)(value - pred));
            }
            if (value < 1024u || value > 4294966272u)
                table[slot] = value;
        }
    }

    private static (byte[] SideRaw, int CompressedCost) EncodeUniqueConditional(
        ReadOnlySpan<uint> a, ReadOnlySpan<int> grid, double scale, double phase, int quality)
    {
        CollectUnique(a, grid, scale, phase, out int[] uGrid, out uint[] uBase, out uint[] uErr, out uint[] repeatXor);
        int nu = uGrid.Length;

        var repList = new List<byte>();
        Rpf9Planes.AppendSparseOrPlanes(repList, repeatXor, 0);
        byte[] repBytes = repList.ToArray();

        uint[] diffBuf = new uint[nu];
        uint[] zigBuf = new uint[nu];
        byte[]? bestBody = null;
        int bestPeriod = 0;
        int bestCost = int.MaxValue;
        bool hasAnyNz = false;
        for (int i = 0; i < nu; i++)
            if (uErr[i] != 0u) { hasAnyNz = true; break; }

        if (!hasAnyNz)
        {
            bestBody = [0]; // zero sparse
            bestPeriod = 0;
            bestCost = 1;
        }
        else
        {
            foreach (int period in CondPeriods)
            {
                if (period == 0)
                {
                    uErr.CopyTo(diffBuf, 0);
                }
                else
                {
                    ConditionalTransform(uGrid, uBase, uErr, period, inverse: false, diffBuf);
                }
                for (int i = 0; i < nu; i++)
                    zigBuf[i] = Rpf9Planes.ZigZag32(unchecked((int)diffBuf[i]));
                var cand = new List<byte>();
                Rpf9Planes.AppendSparseOrPlanes(cand, zigBuf, 0);
                byte[] candArr = cand.ToArray();
                int cost = Rpf9Brotli.Compress(candArr, Math.Min(quality, 4)).Length;
                if (cost < bestCost)
                {
                    bestCost = cost;
                    bestPeriod = period;
                    bestBody = candArr;
                }
            }
        }

        byte[] side = new byte[1 + bestBody!.Length + repBytes.Length];
        side[0] = (byte)bestPeriod;
        bestBody.CopyTo(side, 1);
        repBytes.CopyTo(side, 1 + bestBody.Length);
        int totalCost = Rpf9Brotli.Compress(side, quality).Length;
        return (side, totalCost);
    }

    private static void DecodeUniqueConditional(
        ReadOnlySpan<int> grid, double scale, double phase,
        ReadOnlySpan<byte> sideRaw, ref int sidePos, Span<uint> outA)
    {
        int n = grid.Length;
        int[] sorted = grid.ToArray();
        Array.Sort(sorted);
        int nu = 0;
        for (int i = 0; i < n; i++)
            if (i == 0 || sorted[i] != sorted[i - 1])
                sorted[nu++] = sorted[i];
        ReadOnlySpan<int> uGrid = sorted.AsSpan(0, nu);

        if (sidePos >= sideRaw.Length)
            throw new InvalidDataException("Truncated tag=6 conditional header.");
        byte period = sideRaw[sidePos++];
        uint[] uZig = Rpf9Planes.ReadSparseOrPlanes(sideRaw, ref sidePos, nu);
        uint[] repeatXor = Rpf9Planes.ReadSparseOrPlanes(sideRaw, ref sidePos, n);

        uint[] uBase = new uint[nu];
        uint[] uDiff = new uint[nu];
        for (int i = 0; i < nu; i++)
        {
            uBase[i] = LatticeBase(uGrid[i], scale, phase);
            uDiff[i] = unchecked((uint)Rpf9Planes.UnZigZag32(uZig[i]));
        }

        uint[] uErr = uDiff;
        if (period != 0)
        {
            if (period > 165)
                throw new InvalidDataException($"Invalid tag=6 conditional period: {period}.");
            uErr = new uint[nu];
            ConditionalTransform(uGrid, uBase, uDiff, period, inverse: true, uErr);
        }

        var valMap = new Dictionary<int, uint>(nu);
        for (int i = 0; i < nu; i++)
            valMap[uGrid[i]] = unchecked(uBase[i] + uErr[i]);
        for (int i = 0; i < n; i++)
            outA[i] = valMap[grid[i]] ^ repeatXor[i];
    }

    // ==================== RPF7 cyclic phase-sorted residual (tags 3 & 4) ====================

    private static (AxisFit Fit, int Cost)? TryBuildCyclicFit(
        ReadOnlySpan<uint> a, int[] grid, ReadOnlySpan<double> xs, double scale, double phase, int quality)
    {
        CollectUnique(a, grid, scale, phase, out int[] uGrid, out uint[] uBase, out uint[] uErr, out uint[] repeatXor);
        int nu = uGrid.Length;
        if (nu < 64) return null;

        const int N = 65536;
        double[] re = ArrayPool<double>.Shared.Rent(N);
        double[] im = ArrayPool<double>.Shared.Rent(N);
        Span<int> peaks = stackalloc int[2];
        try
        {
            re.AsSpan(0, N).Clear();
            double[] eVals = new double[nu];
            double absSum = 0.0;
            for (int i = 0; i < nu; i++)
            {
                double ev = (double)BitConverter.UInt32BitsToSingle(unchecked(uBase[i] + uErr[i])) - (uGrid[i] + phase) / scale;
                eVals[i] = ev;
            }
            double[] eCopy = (double[])eVals.Clone();
            Array.Sort(eCopy);
            double med = eCopy[nu >> 1];
            for (int i = 0; i < nu; i++)
            {
                double ev = Math.Clamp(eVals[i] - med, -0.0001, 0.0001);
                absSum += Math.Abs(ev);
                int slot = (int)(((long)uGrid[i] & 0xFFFFL));
                re[ReverseBin(slot, 16)] += ev;
            }
            if (absSum <= 0.0) return null;

            FftInPlace(re.AsSpan(0, N), im.AsSpan(0, N));
            double maxPow = 0.0;
            int freq = 0;
            for (int k = 30; k < N / 2; k++)
            {
                double p = Math.Sqrt(re[k] * re[k] + im[k] * im[k]);
                if (p > maxPow) { maxPow = p; freq = k; }
            }
            if (maxPow < 0.15 * absSum || freq == 0)
                return null;

            int[] order = BuildPhaseOrder(uGrid, uBase, (ushort)freq);
            uint[] ordErr = new uint[nu];
            uint[] ordZig = new uint[nu];
            for (int i = 0; i < nu; i++)
            {
                uint e = uErr[order[i]];
                ordErr[i] = e;
                ordZig[i] = Rpf9Planes.ZigZag32(unchecked((int)e));
            }

            var repList = new List<byte>();
            Rpf9Planes.AppendSparseOrPlanes(repList, repeatXor, 0);
            byte[] repBytes = repList.ToArray();

            // Tag 3: zigzag order 0
            var s3 = new List<byte>(2 + nu * 2 + repBytes.Length);
            s3.Add((byte)freq); s3.Add((byte)(freq >> 8));
            Rpf9Planes.AppendSparseOrPlanes(s3, ordZig, 0);
            s3.AddRange(repBytes);
            byte[] b3 = s3.ToArray();
            int c3 = Rpf9Brotli.Compress(b3, quality).Length;

            // Tag 4: delta-1 order 1
            var s4 = new List<byte>(2 + nu * 4 + repBytes.Length);
            s4.Add((byte)freq); s4.Add((byte)(freq >> 8));
            Rpf9Planes.AppendSparseOrPlanes(s4, ordErr, 1);
            s4.AddRange(repBytes);
            byte[] b4 = s4.ToArray();
            int c4 = Rpf9Brotli.Compress(b4, quality).Length;

            return c3 <= c4
                ? (new AxisFit(grid, 3, scale, phase, scale, b3), c3)
                : (new AxisFit(grid, 4, scale, phase, scale, b4), c4);
        }
        finally
        {
            ArrayPool<double>.Shared.Return(re);
            ArrayPool<double>.Shared.Return(im);
        }
    }

    private static int[] BuildPhaseOrder(int[] uGrid, uint[] uBase, ushort freq)
    {
        int nu = uGrid.Length;
        int[] order = new int[nu];
        for (int i = 0; i < nu; i++) order[i] = i;
        Array.Sort(order, (i, j) =>
        {
            uint ei = uBase[i] >> 23;
            uint ej = uBase[j] >> 23;
            int c = ei.CompareTo(ej);
            if (c != 0) return c;
            long pi = ((long)uGrid[i] * freq) & 0xFFFFL;
            long pj = ((long)uGrid[j] * freq) & 0xFFFFL;
            c = pi.CompareTo(pj);
            if (c != 0) return c;
            return uGrid[i].CompareTo(uGrid[j]);
        });
        return order;
    }

    private static void DecodeCyclic(
        ReadOnlySpan<int> grid, double scale, double phase, bool isDelta1,
        ReadOnlySpan<byte> sideRaw, ref int sidePos, Span<uint> outA)
    {
        int n = grid.Length;
        int[] sorted = grid.ToArray();
        Array.Sort(sorted);
        int nu = 0;
        for (int i = 0; i < n; i++)
            if (i == 0 || sorted[i] != sorted[i - 1])
                sorted[nu++] = sorted[i];
        int[] uGrid = sorted.AsSpan(0, nu).ToArray();

        if (sidePos + 2 > sideRaw.Length)
            throw new InvalidDataException("Truncated cyclic freq header.");
        ushort freq = BinaryPrimitives.ReadUInt16LittleEndian(sideRaw.Slice(sidePos, 2));
        sidePos += 2;

        uint[] ordData = Rpf9Planes.ReadSparseOrPlanes(sideRaw, ref sidePos, nu);
        uint[] repeatXor = Rpf9Planes.ReadSparseOrPlanes(sideRaw, ref sidePos, n);

        uint[] uBase = new uint[nu];
        for (int i = 0; i < nu; i++)
            uBase[i] = LatticeBase(uGrid[i], scale, phase);

        int[] order = BuildPhaseOrder(uGrid, uBase, freq);
        uint[] uErr = new uint[nu];
        if (isDelta1)
        {
            for (int i = 0; i < nu; i++)
                uErr[order[i]] = ordData[i];
        }
        else
        {
            for (int i = 0; i < nu; i++)
                uErr[order[i]] = unchecked((uint)Rpf9Planes.UnZigZag32(ordData[i]));
        }

        var valMap = new Dictionary<int, uint>(nu);
        for (int i = 0; i < nu; i++)
            valMap[uGrid[i]] = unchecked(uBase[i] + uErr[i]);
        for (int i = 0; i < n; i++)
            outA[i] = valMap[grid[i]] ^ repeatXor[i];
    }

    // ==================== mouse_tail_v2 (tag 9) ====================

    private static byte[]? TryEncodeMouseTailV2(ReadOnlySpan<uint> a, ReadOnlySpan<int> grid, int axis, int brotliQuality)
    {
        int n = a.Length;
        int[] dg = new int[n];
        dg[0] = 0;
        int nz = 0;
        for (int i = 1; i < n; i++)
        {
            dg[i] = grid[i] - grid[i - 1];
            if (dg[i] != 0) nz++;
        }
        if (nz < 20) return null;

        float[] xf = new float[n];
        int sig7Hits = 0;
        var ratios = new List<double>(nz);
        for (int i = 0; i < n; i++)
        {
            xf[i] = BitConverter.UInt32BitsToSingle(a[i]);
            if (BitConverter.SingleToUInt32Bits(Sig7Round(xf[i])) == a[i]) sig7Hits++;
            if (i > 0 && dg[i] != 0)
                ratios.Add(((double)xf[i] - xf[i - 1]) / dg[i]);
        }
        ratios.Sort();
        double stepMed = ratios[ratios.Count >> 1];
        var inliers = new List<double>(ratios.Count);
        double tol = 0.02 * Math.Max(Math.Abs(stepMed), 1e-6);
        for (int i = 0; i < ratios.Count; i++)
            if (Math.Abs(ratios[i] - stepMed) < tol)
                inliers.Add(ratios[i]);
        double step = inliers.Count >= 20 ? inliers[inliers.Count >> 1] : stepMed;
        bool allowSig7 = (double)sig7Hits / n >= 0.98;

        var stepCands = new List<double> { step };
        if (Math.Abs(step - stepMed) > 1e-7) stepCands.Add(stepMed);

        var screenCands = new List<(double Score, float Pf, float Off, float Sens)>();
        foreach (var (w, h) in ResList)
        {
            double pf = h * 0.8 / 384.0;
            double off = axis == 0 ? (w - 512.0 * pf) * 0.5 : (h - 384.0 * pf) * 0.5;
            double sr = pf * step;
            if (sr >= 0.05 && sr <= 10.0)
            {
                double s0 = Math.Round(sr, 2);
                if (Math.Abs(sr - s0) < 0.002)
                {
                    double candStep = s0 / pf;
                    bool dup = false;
                    foreach (double u in stepCands)
                        if (Math.Abs(u - candStep) <= 1e-7) { dup = true; break; }
                    if (!dup) stepCands.Add(candStep);
                    screenCands.Add((Math.Abs(sr - s0), (float)pf, (float)off, (float)s0));
                }
                double s1 = Math.Round(sr, 3);
                if (s1 != s0 && Math.Abs(sr - s1) < 0.0005)
                    screenCands.Add((Math.Abs(sr - s1) + 0.001, (float)pf, (float)off, (float)s1));
            }
        }
        screenCands.Sort(static (x, y) => x.Score.CompareTo(y.Score));

        int subN = Math.Min(n, 1000);
        ReadOnlySpan<uint> aSub = a.Slice(0, subN);
        ReadOnlySpan<float> xfSub = xf.AsSpan(0, subN);
        ReadOnlySpan<int> dgSub = dg.AsSpan(0, subN);

        byte[]? bestBlob = null;
        void Consider(byte[] cand)
        {
            if (bestBlob == null || cand.Length < bestBlob.Length)
                bestBlob = cand;
        }

        double bestDScore = double.MaxValue;
        double dStep = 0; bool dF64 = true; double dGam = 0;
        int limD = Math.Min(6, stepCands.Count);
        for (int sIdx = 0; sIdx < limD; sIdx++)
        {
            double s = stepCands[sIdx];
            foreach (bool uf64 in (ReadOnlySpan<bool>)[true, false])
                foreach (double gam in (ReadOnlySpan<double>)[0.0, 0.5])
                {
                    double scv = ScoreDirect(aSub, xfSub, dgSub, s, uf64, gam, allowSig7);
                    if (scv < bestDScore) { bestDScore = scv; dStep = s; dF64 = uf64; dGam = gam; }
                }
        }
        if (bestDScore < 6.0)
        {
            if (allowSig7)
                Consider(EncodeMouseDirect(a, xf, dg, dStep, dF64, dGam, useSig7: true, brotliQuality));
            Consider(EncodeMouseDirect(a, xf, dg, dStep, dF64, dGam, useSig7: false, brotliQuality));
        }

        double bestSScore = double.MaxValue;
        float sPf = 0, sOff = 0, sSens = 0; bool sF64 = true; bool sUnsub = false;
        int limS = Math.Min(6, screenCands.Count);
        for (int i = 0; i < limS; i++)
        {
            var c = screenCands[i];
            foreach (bool uf64 in (ReadOnlySpan<bool>)[true, false])
                foreach (bool unsub in (ReadOnlySpan<bool>)[false, true])
                {
                    double scv = ScoreScreen(aSub, xfSub, dgSub, c.Pf, c.Off, c.Sens, uf64, unsub, allowSig7);
                    if (scv < bestSScore) { bestSScore = scv; sPf = c.Pf; sOff = c.Off; sSens = c.Sens; sF64 = uf64; sUnsub = unsub; }
                }
        }
        if (bestSScore < 6.0)
        {
            if (allowSig7)
                Consider(EncodeMouseScreen(a, xf, dg, sPf, sOff, sSens, sF64, sUnsub, useSig7: true, brotliQuality));
            Consider(EncodeMouseScreen(a, xf, dg, sPf, sOff, sSens, sF64, sUnsub, useSig7: false, brotliQuality));
        }

        return bestBlob;
    }

    private static double ScoreDirect(
        ReadOnlySpan<uint> a, ReadOnlySpan<float> xf, ReadOnlySpan<int> dg,
        double step, bool useF64, double gamma, bool sig7)
    {
        int n = a.Length;
        float s32 = (float)step;
        double prevErr = 0.0, sum = 0.0;
        for (int i = 1; i < n; i++)
        {
            int d = dg[i];
            float p;
            if (d == 0) { p = xf[i - 1]; prevErr = 0.0; }
            else
            {
                double baseV = useF64 ? (double)xf[i - 1] + d * step : (double)(xf[i - 1] + d * s32);
                p = gamma > 0.0 ? (float)(baseV + gamma * prevErr) : (float)baseV;
                if (gamma > 0.0) { double e = xf[i] - baseV; prevErr = Math.Abs(e) < 0.02 ? e : 0.0; }
            }
            if (sig7) p = Sig7Round(p);
            int diff = unchecked((int)(a[i] - BitConverter.SingleToUInt32Bits(p)));
            sum += DetMath.Log2(1.0 + Math.Abs((long)diff));
        }
        return n > 1 ? sum / (n - 1) : 100.0;
    }

    private static double ScoreScreen(
        ReadOnlySpan<uint> a, ReadOnlySpan<float> xf, ReadOnlySpan<int> dg,
        float pf, float off, float sens, bool useF64, bool unsub, bool sig7)
    {
        int n = a.Length;
        double invPf = 1.0 / pf, sum = 0.0;
        for (int i = 1; i < n; i++)
        {
            int d = dg[i];
            float p;
            if (d == 0) p = xf[i - 1];
            else
            {
                float p0 = xf[i - 1] * pf + off;
                float p1 = useF64 ? (float)((double)p0 + (double)d * sens) : p0 + (float)((double)d * sens);
                p = unsub ? (float)(((double)p1 - off) * invPf) : (p1 - off) / pf;
            }
            if (sig7) p = Sig7Round(p);
            int diff = unchecked((int)(a[i] - BitConverter.SingleToUInt32Bits(p)));
            sum += DetMath.Log2(1.0 + Math.Abs((long)diff));
        }
        return n > 1 ? sum / (n - 1) : 100.0;
    }

    private static byte[] EncodeMouseDirect(
        ReadOnlySpan<uint> a, ReadOnlySpan<float> xf, ReadOnlySpan<int> dg,
        double step, bool useF64, double gamma, bool useSig7, int brotliQuality)
    {
        int n = a.Length;
        int[] err = new int[n];
        uint[] exc = useSig7 ? new uint[n] : [];
        float s32 = (float)step;
        double prevErr = 0.0;
        for (int i = 1; i < n; i++)
        {
            int d = dg[i];
            double baseV;
            float p;
            if (d == 0) { baseV = xf[i - 1]; p = xf[i - 1]; prevErr = 0.0; }
            else
            {
                baseV = useF64 ? (double)xf[i - 1] + d * step : (double)(xf[i - 1] + d * s32);
                p = gamma > 0.0 ? (float)(baseV + gamma * prevErr) : (float)baseV;
            }
            if (useSig7)
            {
                double scP = Sig7Scale(p);
                long e = (long)Math.Round((double)xf[i] * scP) - (long)Math.Round((double)p * scP);
                err[i] = unchecked((int)e);
                float recF = (float)((Math.Round((double)p * scP) + err[i]) / scP);
                exc[i] = a[i] ^ BitConverter.SingleToUInt32Bits(recF);
            }
            else
            {
                err[i] = unchecked((int)(a[i] - BitConverter.SingleToUInt32Bits(p)));
            }
            if (d != 0 && gamma > 0.0) { double eF = xf[i] - baseV; prevErr = Math.Abs(eF) < 0.02 ? eF : 0.0; }
        }
        byte mode = (byte)((useSig7 ? 2 : 0) | (useF64 ? 4 : 0) | (gamma > 0.0 ? 8 : 0));
        var hdr = new List<byte>(20) { mode };
        BitPrimitives.WriteDoubleLE(hdr, step);
        return FinalizeMouseBlob(hdr, a[0], err, dg, exc, useSig7, brotliQuality);
    }

    private static byte[] EncodeMouseScreen(
        ReadOnlySpan<uint> a, ReadOnlySpan<float> xf, ReadOnlySpan<int> dg,
        float pf, float off, float sens, bool useF64, bool unsub, bool useSig7, int brotliQuality)
    {
        int n = a.Length;
        int[] err = new int[n];
        uint[] exc = useSig7 ? new uint[n] : [];
        double invPf = 1.0 / pf;
        for (int i = 1; i < n; i++)
        {
            int d = dg[i];
            float p;
            if (d == 0) p = xf[i - 1];
            else
            {
                float p0 = xf[i - 1] * pf + off;
                float p1 = useF64 ? (float)((double)p0 + (double)d * sens) : p0 + (float)((double)d * sens);
                p = unsub ? (float)(((double)p1 - off) * invPf) : (p1 - off) / pf;
            }
            if (useSig7)
            {
                double scP = Sig7Scale(p);
                long e = (long)Math.Round((double)xf[i] * scP) - (long)Math.Round((double)p * scP);
                err[i] = unchecked((int)e);
                float recF = (float)((Math.Round((double)p * scP) + err[i]) / scP);
                exc[i] = a[i] ^ BitConverter.SingleToUInt32Bits(recF);
            }
            else
            {
                err[i] = unchecked((int)(a[i] - BitConverter.SingleToUInt32Bits(p)));
            }
        }
        byte mode = (byte)(1 | (useSig7 ? 2 : 0) | (useF64 ? 4 : 0) | (unsub ? 8 : 0));
        var hdr = new List<byte>(24) { mode };
        BitPrimitives.WriteSingleLE(hdr, pf);
        BitPrimitives.WriteSingleLE(hdr, off);
        BitPrimitives.WriteSingleLE(hdr, sens);
        return FinalizeMouseBlob(hdr, a[0], err, dg, exc, useSig7, brotliQuality);
    }

    private static byte[] FinalizeMouseBlob(
        List<byte> hdr, uint firstVal, ReadOnlySpan<int> err, ReadOnlySpan<int> dg, uint[] exc, bool useSig7, int brotliQuality)
    {
        BitPrimitives.WriteInt32LE(hdr, unchecked((int)firstVal));
        byte[] rans = PackResV2Encode(err, dg);
        BitPrimitives.WriteUvar(hdr, (uint)rans.Length);
        hdr.AddRange(rans);
        if (useSig7)
        {
            var excList = new List<byte>();
            Rpf9Planes.AppendSparseOrPlanes(excList, exc, 0);
            if (excList.Count == 1 && excList[0] == 0)
            {
                hdr.Add(0);
            }
            else
            {
                byte[] comp = Rpf9Brotli.Compress(CollectionsMarshal.AsSpan(excList), brotliQuality);
                BitPrimitives.WriteUvar(hdr, (uint)comp.Length);
                hdr.AddRange(comp);
            }
        }
        return hdr.ToArray();
    }

    private static void DecodeMouseTailV2(ReadOnlySpan<int> grid, ReadOnlySpan<byte> blob, Span<uint> outA)
    {
        int n = grid.Length;
        int p = 0;
        byte mode = blob[p++];
        if (mode == 16)
        {
            DecodeDriftTag9(grid, blob.Slice(p), outA);
            return;
        }
        bool isScreen = (mode & 1) != 0;
        bool useSig7 = (mode & 2) != 0;
        bool useF64 = (mode & 4) != 0;
        bool flag8 = (mode & 8) != 0;

        double step = 0.0;
        float pf = 0f, off = 0f, sens = 0f;
        if (!isScreen) { step = BinaryPrimitives.ReadDoubleLittleEndian(blob.Slice(p, 8)); p += 8; }
        else
        {
            pf = BinaryPrimitives.ReadSingleLittleEndian(blob.Slice(p, 4)); p += 4;
            off = BinaryPrimitives.ReadSingleLittleEndian(blob.Slice(p, 4)); p += 4;
            sens = BinaryPrimitives.ReadSingleLittleEndian(blob.Slice(p, 4)); p += 4;
        }
        uint firstVal = BinaryPrimitives.ReadUInt32LittleEndian(blob.Slice(p, 4)); p += 4;
        int ransLen = (int)BitPrimitives.ReadUvar(blob, ref p);
        if (ransLen < 5 || p + ransLen > blob.Length)
            throw new InvalidDataException("Invalid mouse_tail_v2 rANS length.");
        ReadOnlySpan<byte> ransBlob = blob.Slice(p, ransLen);
        p += ransLen;

        int[] dg = ArrayPool<int>.Shared.Rent(n);
        int[] err = ArrayPool<int>.Shared.Rent(n);
        try
        {
            dg[0] = 0;
            for (int i = 1; i < n; i++) dg[i] = grid[i] - grid[i - 1];
            PackResV2Decode(ransBlob, err.AsSpan(0, n), dg.AsSpan(0, n));

            uint[]? exc = null;
            if (useSig7)
            {
                uint excLen = BitPrimitives.ReadUvar(blob, ref p);
                if (excLen > 0)
                {
                    if (p + excLen > blob.Length)
                        throw new InvalidDataException("Truncated mouse_tail_v2 sig7 exception stream.");
                    byte[] rawExc = Rpf9Brotli.Decompress(blob.Slice(p, (int)excLen));
                    p += (int)excLen;
                    int ep = 0;
                    exc = Rpf9Planes.ReadSparseOrPlanes(rawExc, ref ep, n);
                    if (ep != rawExc.Length)
                        throw new InvalidDataException("Corrupt mouse_tail_v2 sig7 exception stream.");
                }
            }
            if (p != blob.Length)
                throw new InvalidDataException("Trailing bytes in mouse_tail_v2 stream.");

            outA[0] = firstVal;
            float prevF = BitConverter.UInt32BitsToSingle(firstVal);
            float s32 = (float)step;
            double gamma = (!isScreen && flag8) ? 0.5 : 0.0;
            double invPf = isScreen ? 1.0 / pf : 0.0;
            double prevErr = 0.0;
            for (int i = 1; i < n; i++)
            {
                int d = dg[i];
                double baseV = 0.0;
                float pred;
                if (d == 0) { baseV = prevF; pred = prevF; prevErr = 0.0; }
                else if (!isScreen)
                {
                    baseV = useF64 ? (double)prevF + d * step : (double)(prevF + d * s32);
                    pred = gamma > 0.0 ? (float)(baseV + gamma * prevErr) : (float)baseV;
                }
                else
                {
                    float p0 = prevF * pf + off;
                    float p1 = useF64 ? (float)((double)p0 + (double)d * sens) : p0 + (float)((double)d * sens);
                    pred = flag8 ? (float)(((double)p1 - off) * invPf) : (p1 - off) / pf;
                }
                uint val;
                if (useSig7)
                {
                    double scP = Sig7Scale(pred);
                    float recF = (float)((Math.Round((double)pred * scP) + err[i]) / scP);
                    val = BitConverter.SingleToUInt32Bits(recF);
                    if (exc != null) val ^= exc[i];
                }
                else
                {
                    val = unchecked(BitConverter.SingleToUInt32Bits(pred) + (uint)err[i]);
                }
                outA[i] = val;
                float curF = BitConverter.UInt32BitsToSingle(val);
                if (!isScreen && d != 0 && gamma > 0.0) { double eF = curF - baseV; prevErr = Math.Abs(eF) < 0.02 ? eF : 0.0; }
                prevF = curF;
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(dg);
            ArrayPool<int>.Shared.Return(err);
        }
    }

    private static byte[] PackResV2Encode(ReadOnlySpan<int> err, ReadOnlySpan<int> dg)
    {
        int n = err.Length;
        const long Total = 1L << 20;
        const ulong RansL = 1UL << 31;
        const int NS = 59;

        long[] cnt = new long[16 * NS];
        cnt.AsSpan().Fill(1L);
        for (int c = 0; c < 16; c++) cnt[c * NS] = 32L;
        Span<long> cdf = stackalloc long[NS + 1];

        int cap = n * 3 + 16;
        byte[] evT = ArrayPool<byte>.Shared.Rent(cap);
        uint[] evLo = ArrayPool<uint>.Shared.Rent(cap);
        uint[] evFr = ArrayPool<uint>.Shared.Rent(cap);
        byte[] evW = ArrayPool<byte>.Shared.Rent(cap);
        uint[] evV = ArrayPool<uint>.Shared.Rent(cap);
        byte[] buf = ArrayPool<byte>.Shared.Rent(Math.Max(256, n * 6 + 64));
        try
        {
            int ne = 0, prevNz = 0, prevBig = 0;
            for (int i = 0; i < n; i++)
            {
                int ad = Math.Abs(dg[i]);
                int dc = ad == 0 ? 0 : ad <= 4 ? 1 : ad <= 32 ? 2 : 3;
                int ctx = dc + 4 * prevNz + 8 * prevBig;
                int cOff = ctx * NS;
                cdf[0] = 0L;
                for (int j = 0; j < NS; j++) cdf[j + 1] = cdf[j] + cnt[cOff + j];
                long tot = cdf[NS];
                for (int j = 1; j <= NS; j++) cdf[j] = j + cdf[j] * (Total - NS) / tot;

                int e = err[i];
                uint zz = Rpf9Planes.ZigZag32(e);
                int sym;
                if (zz < 32u)
                {
                    sym = (int)zz;
                    evT[ne] = 0; evLo[ne] = (uint)cdf[sym]; evFr[ne] = (uint)(cdf[sym + 1] - cdf[sym]); ne++;
                }
                else
                {
                    int bl = 32 - System.Numerics.BitOperations.LeadingZeroCount(zz);
                    sym = 32 + (bl - 6);
                    evT[ne] = 0; evLo[ne] = (uint)cdf[sym]; evFr[ne] = (uint)(cdf[sym + 1] - cdf[sym]); ne++;
                    int w = bl - 1;
                    uint rem = zz & ((1u << w) - 1u);
                    if (w <= 16)
                    {
                        evT[ne] = 1; evW[ne] = (byte)w; evV[ne] = rem; ne++;
                    }
                    else
                    {
                        evT[ne] = 1; evW[ne] = 16; evV[ne] = rem & 0xFFFFu; ne++;
                        evT[ne] = 1; evW[ne] = (byte)(w - 16); evV[ne] = rem >> 16; ne++;
                    }
                }
                prevNz = e != 0 ? 1 : 0;
                cnt[cOff + sym] += 16L;
                if (cnt[cOff + sym] > 8192L)
                    for (int j = 0; j < NS; j++) cnt[cOff + j] = (cnt[cOff + j] + 1L) >> 1;
                prevBig = sym >= 4 ? 1 : 0;
            }
            int p = buf.Length;
            ulong ans = RansL;
            for (int j = ne - 1; j >= 0; j--)
            {
                if (evT[j] == 0)
                {
                    ulong lo = evLo[j], fr = evFr[j], lim = fr << 19;
                    while (ans >= lim) { buf[--p] = (byte)ans; ans >>= 8; }
                    ans = (ans / fr) * (ulong)Total + (ans % fr) + lo;
                }
                else
                {
                    int w = evW[j];
                    ulong v = evV[j], lim = (RansL >> w) << 8;
                    while (ans >= lim) { buf[--p] = (byte)ans; ans >>= 8; }
                    ans = (ans << w) | v;
                }
            }
            for (int k = 0; k < 5; k++) { buf[--p] = (byte)ans; ans >>= 8; }
            return buf.AsSpan(p, buf.Length - p).ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(evT);
            ArrayPool<uint>.Shared.Return(evLo);
            ArrayPool<uint>.Shared.Return(evFr);
            ArrayPool<byte>.Shared.Return(evW);
            ArrayPool<uint>.Shared.Return(evV);
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    private static void PackResV2Decode(ReadOnlySpan<byte> buf, Span<int> err, ReadOnlySpan<int> dg)
    {
        int n = err.Length;
        const long Total = 1L << 20;
        const ulong Mask = (1UL << 20) - 1UL;
        const ulong RansL = 1UL << 31;
        const int NS = 59;

        long[] cnt = new long[16 * NS];
        cnt.AsSpan().Fill(1L);
        for (int c = 0; c < 16; c++) cnt[c * NS] = 32L;
        Span<long> cdf = stackalloc long[NS + 1];

        int p = 0;
        ulong ans = 0UL;
        for (int k = 0; k < 5; k++) ans = (ans << 8) | buf[p++];
        int prevNz = 0, prevBig = 0;
        for (int i = 0; i < n; i++)
        {
            int ad = Math.Abs(dg[i]);
            int dc = ad == 0 ? 0 : ad <= 4 ? 1 : ad <= 32 ? 2 : 3;
            int ctx = dc + 4 * prevNz + 8 * prevBig;
            int cOff = ctx * NS;
            cdf[0] = 0L;
            for (int j = 0; j < NS; j++) cdf[j + 1] = cdf[j] + cnt[cOff + j];
            long tot = cdf[NS];
            for (int j = 1; j <= NS; j++) cdf[j] = j + cdf[j] * (Total - NS) / tot;

            long slot = (long)(ans & Mask);
            int sym = 0;
            while (sym < NS - 1 && slot >= cdf[sym + 1]) sym++;
            long lo = cdf[sym], fr = cdf[sym + 1] - lo;
            ans = (ans >> 20) * (ulong)fr + (ans & Mask) - (ulong)lo;
            while (ans < RansL) ans = (ans << 8) | buf[p++];

            uint zz;
            if (sym < 32) zz = (uint)sym;
            else
            {
                int bl = sym - 32 + 6, w = bl - 1;
                uint rem;
                if (w <= 16)
                {
                    rem = (uint)(ans & ((1UL << w) - 1UL));
                    ans >>= w;
                    while (ans < RansL) ans = (ans << 8) | buf[p++];
                }
                else
                {
                    uint r0 = (uint)(ans & 0xFFFFUL);
                    ans >>= 16;
                    while (ans < RansL) ans = (ans << 8) | buf[p++];
                    int w2 = w - 16;
                    uint r1 = (uint)(ans & ((1UL << w2) - 1UL));
                    ans >>= w2;
                    while (ans < RansL) ans = (ans << 8) | buf[p++];
                    rem = r0 | (r1 << 16);
                }
                zz = (1u << w) | rem;
            }
            int e = Rpf9Planes.UnZigZag32(zz);
            err[i] = e;
            prevNz = e != 0 ? 1 : 0;
            cnt[cOff + sym] += 16L;
            if (cnt[cOff + sym] > 8192L)
                for (int j = 0; j < NS; j++) cnt[cOff + j] = (cnt[cOff + j] + 1L) >> 1;
            prevBig = sym >= 4 ? 1 : 0;
        }
        if (ans != RansL || p != buf.Length)
            throw new InvalidDataException($"mouse_tail_v2 rANS final state mismatch (ans=0x{ans:X}, pos={p}/{buf.Length}).");
    }

    // ==================== residual8.drift fallback (tag 9 sub-mode 4) ====================

    private static byte[] EncodeDriftTag9(ReadOnlySpan<uint> a, ReadOnlySpan<int> grid, double scale, double phase)
    {
        int n = a.Length;
        byte[] buf = ArrayPool<byte>.Shared.Rent(Math.Max(256, n * 8 + 64));
        uint[] baseArr = ArrayPool<uint>.Shared.Rent(n);
        uint[] aWork = ArrayPool<uint>.Shared.Rent(n);
        try
        {
            for (int i = 0; i < n; i++)
            {
                baseArr[i] = LatticeBase(grid[i], scale, phase);
                aWork[i] = a[i];
            }
            int start = DriftCode(grid, baseArr.AsSpan(0, n), aWork.AsSpan(0, n), buf, decode: false);
            int payLen = buf.Length - start;
            var res = new List<byte>(22 + payLen) { 16 };
            BitPrimitives.WriteDoubleLE(res, scale);
            BitPrimitives.WriteDoubleLE(res, phase);
            BitPrimitives.WriteUvar(res, (uint)payLen);
            res.AddRange(buf.AsSpan(start, payLen));
            return res.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
            ArrayPool<uint>.Shared.Return(baseArr);
            ArrayPool<uint>.Shared.Return(aWork);
        }
    }

    private static void DecodeDriftTag9(ReadOnlySpan<int> grid, ReadOnlySpan<byte> payload, Span<uint> outA)
    {
        int n = grid.Length;
        int p = 0;
        if (payload.Length < 21)
            throw new InvalidDataException("Truncated drift tag=9 payload.");
        double scale = BinaryPrimitives.ReadDoubleLittleEndian(payload.Slice(p, 8)); p += 8;
        double phase = BinaryPrimitives.ReadDoubleLittleEndian(payload.Slice(p, 8)); p += 8;
        if (!double.IsFinite(scale) || scale <= 0.0 || scale >= 1000.0 || !double.IsFinite(phase))
            throw new InvalidDataException("Invalid drift lattice params.");
        int len = (int)BitPrimitives.ReadUvar(payload, ref p);
        if (len < 5 || p + len != payload.Length)
            throw new InvalidDataException("Invalid drift rANS length.");

        uint[] baseArr = ArrayPool<uint>.Shared.Rent(n);
        byte[] buf = ArrayPool<byte>.Shared.Rent(len);
        try
        {
            for (int i = 0; i < n; i++)
                baseArr[i] = LatticeBase(grid[i], scale, phase);
            payload.Slice(p, len).CopyTo(buf);
            int used = DriftCode(grid, baseArr.AsSpan(0, n), outA, buf.AsSpan(0, len), decode: true);
            if (used != len)
                throw new InvalidDataException("Drift rANS length mismatch.");
        }
        finally
        {
            ArrayPool<uint>.Shared.Return(baseArr);
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    private static int DriftCode(ReadOnlySpan<int> grid, ReadOnlySpan<uint> baseArr, Span<uint> a, Span<byte> buf, bool decode)
    {
        int n = a.Length;
        const long Total = 1L << 22;
        const ulong Mask = (1UL << 22) - 1UL;
        const ulong RansL = 1UL << 31;
        const int NS = 132;

        long[] counts = ArrayPool<long>.Shared.Rent(64 * NS);
        uint[] hLo = decode ? [] : ArrayPool<uint>.Shared.Rent(n);
        uint[] hFr = decode ? [] : ArrayPool<uint>.Shared.Rent(n);
        byte[] hNd = decode ? [] : ArrayPool<byte>.Shared.Rent(n);
        uint[] hBits = decode ? [] : ArrayPool<uint>.Shared.Rent(n);
        try
        {
            counts.AsSpan(0, 64 * NS).Fill(1L);
            for (int c = 0; c < 64; c++) counts[c * NS] = 12L;
            Span<long> cdf = stackalloc long[NS + 1];

            int pos = 0;
            ulong ans = 0UL;
            if (decode)
            {
                for (int k = 0; k < 5; k++) ans = (ans << 8) | buf[pos++];
            }

            long prev = 0L;
            int oldExp = 0, large = 0;
            for (int i = 0; i < n; i++)
            {
                int exp = (int)((baseArr[i] >> 23) & 255u);
                int shift = Math.Clamp(oldExp - exp, -8, 8);
                long pred = shift >= 0 ? (prev << shift) : (prev >> (-shift));
                long dg = i > 0 ? Math.Abs((long)grid[i] - grid[i - 1]) : 0L;
                int level = dg == 0L ? 0 : dg < 5L ? 1 : dg < 32L ? 2 : 3;
                int expC = Math.Clamp(136 - exp, 0, 7);
                int ctx = level + 4 * expC + 32 * large;
                int cOff = ctx * NS;

                cdf[0] = 0L;
                for (int j = 0; j < NS; j++) cdf[j + 1] = cdf[j] + counts[cOff + j];
                long tot = cdf[NS];
                for (int j = 1; j <= NS; j++) cdf[j] = j + cdf[j] * (Total - NS) / tot;

                int sym;
                if (!decode)
                {
                    uint errU = unchecked((uint)((long)a[i] - baseArr[i] - pred));
                    uint zig = Rpf9Planes.ZigZag32(unchecked((int)errU));
                    uint val = zig;
                    int nd = 0;
                    while (val >= 8u) { val >>= 1; nd++; }
                    sym = (int)val + 4 * nd;
                    hLo[i] = (uint)cdf[sym];
                    hFr[i] = (uint)(cdf[sym + 1] - cdf[sym]);
                    hNd[i] = (byte)nd;
                    hBits[i] = nd >= 32 ? zig : (zig & ((1u << nd) - 1u));
                }
                else
                {
                    long slot = (long)(ans & Mask);
                    int loI = 0, hiI = NS;
                    while (loI + 1 < hiI)
                    {
                        int m = (loI + hiI) >> 1;
                        if (slot >= cdf[m]) loI = m;
                        else hiI = m;
                    }
                    sym = loI;
                    long lo = cdf[sym], fr = cdf[sym + 1] - lo;
                    ans = (ans >> 22) * (ulong)fr + (ans & Mask) - (ulong)lo;
                    while (ans < RansL) ans = (ans << 8) | buf[pos++];
                    int nd = Math.Max(0, sym / 4 - 1);
                    uint val = (uint)(sym - 4 * nd) << nd;
                    for (int k = 0; k < nd; k += 16)
                    {
                        int width = Math.Min(nd - k, 16);
                        val |= (uint)(ans & ((1UL << width) - 1UL)) << k;
                        ans >>= width;
                        while (ans < RansL) ans = (ans << 8) | buf[pos++];
                    }
                    int err = Rpf9Planes.UnZigZag32(val);
                    a[i] = unchecked((uint)((long)baseArr[i] + pred + err));
                }
                counts[cOff + sym] += 32L;
                prev = unchecked((int)(a[i] - baseArr[i]));
                oldExp = exp;
                large = sym >= 24 ? 1 : 0;
            }

            if (decode)
            {
                if (ans != RansL || pos != buf.Length)
                    throw new InvalidDataException($"Drift rANS final state mismatch (ans=0x{ans:X}, pos={pos}/{buf.Length}).");
                return pos;
            }

            pos = buf.Length;
            ans = RansL;
            for (int i = n - 1; i >= 0; i--)
            {
                int nd = hNd[i];
                if (nd > 0)
                {
                    for (int k = ((nd - 1) / 16) * 16; k >= 0; k -= 16)
                    {
                        int width = Math.Min(nd - k, 16);
                        ulong lim = (RansL >> width) << 8;
                        while (ans >= lim) { buf[--pos] = (byte)ans; ans >>= 8; }
                        ans = (ans << width) | ((hBits[i] >> k) & ((1UL << width) - 1UL));
                    }
                }
                ulong lo = hLo[i], fr = hFr[i], limR = fr << 17;
                while (ans >= limR) { buf[--pos] = (byte)ans; ans >>= 8; }
                ans = (ans / fr) * (ulong)Total + (ans % fr) + lo;
            }
            for (int k = 0; k < 5; k++) { buf[--pos] = (byte)ans; ans >>= 8; }
            return pos;
        }
        finally
        {
            ArrayPool<long>.Shared.Return(counts);
            if (!decode)
            {
                ArrayPool<uint>.Shared.Return(hLo);
                ArrayPool<uint>.Shared.Return(hFr);
                ArrayPool<byte>.Shared.Return(hNd);
                ArrayPool<uint>.Shared.Return(hBits);
            }
        }
    }
}
