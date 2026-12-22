using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace BeatmapEnc.Replay;

/// <summary>
/// High-performance exact integer Q12/Q20/Q22 rANS joint motion coder (RPF9-v2).
/// Uses tiled AVX2/VNNI or ARM64 NEON integer GEMV with widening fallback,
/// deterministic <see cref="DetMath"/> (zero platform libm calls), hoisted constants, and bracketed CDF search.
/// </summary>
internal static class Rpf9MotionCoder
{
    private const ulong RansL = 1UL << 31;
    private const long Total = 1L << 22;
    private const ulong TotalU = 1UL << 22;
    private const ulong MaskU = (1UL << 22) - 1UL;
    private const int Q = ReplayModel.Q; // 4096
    private const long EscFloor = 64L;

    // A pair of signed products must fit int32 before widening.
    private static unsafe bool TryPackWide(long* input, short* packed, int count)
    {
        for (int i = 0; i < count; i++)
        {
            long v = input[i];
            if (v < -16384 || v > 16384) return false;
            packed[i] = (short)v;
        }
        return true;
    }

    [ThreadStatic]
    internal static bool ForceScalarFallback;

    public static byte[] Encode(
        ReplayModel model,
        ReadOnlySpan<int> gx,
        ReadOnlySpan<int> gy,
        ReadOnlySpan<int> times,
        ReadOnlySpan<byte> km,
        int period,
        double scxIn,
        double scyIn)
    {
        int n = times.Length;
        byte[] buf = ArrayPool<byte>.Shared.Rent(Math.Max(256, n * 12 + 128));
        int[] gxCopy = ArrayPool<int>.Shared.Rent(n);
        int[] gyCopy = ArrayPool<int>.Shared.Rent(n);
        try
        {
            gx.CopyTo(gxCopy);
            gy.CopyTo(gyCopy);
            int start = MotionCodeV2(
                model, gxCopy.AsSpan(0, n), gyCopy.AsSpan(0, n),
                times, km, period, scxIn, scyIn, buf, decode: false);
            return buf.AsSpan(start, buf.Length - start).ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
            ArrayPool<int>.Shared.Return(gxCopy);
            ArrayPool<int>.Shared.Return(gyCopy);
        }
    }

    public static void Decode(
        ReplayModel model,
        ReadOnlySpan<byte> blob,
        Span<int> gx,
        Span<int> gy,
        ReadOnlySpan<int> times,
        ReadOnlySpan<byte> km,
        int period,
        double scxIn,
        double scyIn)
    {
        if (blob.Length < 5)
            throw new InvalidDataException("Truncated RPF9 motion stream.");
        byte[] buf = ArrayPool<byte>.Shared.Rent(blob.Length);
        try
        {
            blob.CopyTo(buf);
            int used = MotionCodeV2(
                model, gx, gy, times, km, period, scxIn, scyIn,
                buf.AsSpan(0, blob.Length), decode: true);
            if (used != blob.Length)
                throw new InvalidDataException($"RPF9 motion consumed {used} bytes, expected {blob.Length}.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long WinHalfForScale(double sc)
    {
        if (sc <= 16.0) return 1024L;
        if (sc <= 40.0) return 2048L;
        if (sc <= 96.0) return 4096L;
        return 8192L;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double SlogF(double z)
    {
        double az = Math.Abs(z);
        double v = DetMath.Log(1.0 + az);
        return z >= 0.0 ? v : -v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Lut12(long zQ24, ref int lutRef)
    {
        long idx = (zQ24 + 8192L) >> 14;
        if (idx < -12288L) idx = -12288L;
        else if (idx > 12288L) idx = 12288L;
        return Unsafe.Add(ref lutRef, 12288 + (int)idx);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long Sigmoid20Q10(long uQ10, ref int sig20Ref)
    {
        if (uQ10 <= -16384L) return 0L;
        if (uQ10 >= 16384L) return 1L << 20;
        return Unsafe.Add(ref sig20Ref, 16384 + (int)uQ10);
    }

    // One output row per lane. Packing proves the full dot fits in int32.
    // The bias and Q24 result always use int64, as in the scalar path.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void GemvQ24(short* x, int stride, short* weights, long* bias, long* dst,
        int rows, int packedWidth, bool batch)
    {
        if (packedWidth != 0)
        {
            if (Avx2.IsSupported) GemvPackedAvx2(x, packedWidth, weights, bias, dst, rows);
            else GemvPackedNeon(x, packedWidth, weights, bias, dst, rows);
        }
        else if (Avx2.IsSupported) GemvI16Wide(x, stride, weights, bias, dst, rows, batch);
        else GemvI16WideNeon(x, stride, weights, bias, dst, rows, batch);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> DotPair(Vector256<int> acc, Vector256<short> x, Vector256<short> w)
        => AvxVnni.IsSupported ? AvxVnni.MultiplyWideningAndAdd(acc, x, w)
            : Avx2.Add(acc, Avx2.MultiplyAddAdjacent(x, w));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void StoreQ24(Vector256<int> a, long* bias, long* dst)
    {
        var lo = Avx2.ConvertToVector256Int64(a.GetLower());
        var hi = Avx2.ConvertToVector256Int64(a.GetUpper());
        Avx.Store(dst, lo + (Avx.LoadVector256(bias) << 12));
        Avx.Store(dst + 4, hi + (Avx.LoadVector256(bias + 4) << 12));
    }

    private static unsafe void GemvPackedAvx2(short* x, int width, short* w, long* bias, long* dst, int rows)
    {
        for (int r = 0; r < rows; r += 32)
        {
            Vector256<int> a = default, b = default, c = default, d = default;
            for (int k = 0; k < width; k += 2, w += 64)
            {
                var v = Vector256.Create(Unsafe.ReadUnaligned<int>(x + k)).AsInt16();
                a = DotPair(a, v, Avx.LoadVector256(w));
                b = DotPair(b, v, Avx.LoadVector256(w + 16));
                c = DotPair(c, v, Avx.LoadVector256(w + 32));
                d = DotPair(d, v, Avx.LoadVector256(w + 48));
            }
            StoreQ24(a, bias + r, dst + r);
            StoreQ24(b, bias + r + 8, dst + r + 8);
            StoreQ24(c, bias + r + 16, dst + r + 16);
            StoreQ24(d, bias + r + 24, dst + r + 24);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void StoreQ24(Vector128<int> a, long* bias, long* dst)
    {
        var (lo, hi) = Vector128.Widen(a);
        AdvSimd.Store(dst, lo + (AdvSimd.LoadVector128(bias) << 12));
        AdvSimd.Store(dst + 2, hi + (AdvSimd.LoadVector128(bias + 2) << 12));
    }

    private static unsafe void GemvPackedNeon(short* x, int width, short* w, long* bias, long* dst, int rows)
    {
        for (int r = 0; r < rows; r += 32)
        {
            Vector128<int> a = default, b = default, c = default, d = default;
            Vector128<int> e = default, f = default, g = default, h = default;
            for (int k = 0; k < width; k++, w += 32)
            {
                var v = Vector128.Create(x[k]);
                var w0 = AdvSimd.LoadVector128(w);
                var w1 = AdvSimd.LoadVector128(w + 8);
                var w2 = AdvSimd.LoadVector128(w + 16);
                var w3 = AdvSimd.LoadVector128(w + 24);
                a = AdvSimd.MultiplyWideningLowerAndAdd(a, v.GetLower(), w0.GetLower());
                b = AdvSimd.MultiplyWideningUpperAndAdd(b, v, w0);
                c = AdvSimd.MultiplyWideningLowerAndAdd(c, v.GetLower(), w1.GetLower());
                d = AdvSimd.MultiplyWideningUpperAndAdd(d, v, w1);
                e = AdvSimd.MultiplyWideningLowerAndAdd(e, v.GetLower(), w2.GetLower());
                f = AdvSimd.MultiplyWideningUpperAndAdd(f, v, w2);
                g = AdvSimd.MultiplyWideningLowerAndAdd(g, v.GetLower(), w3.GetLower());
                h = AdvSimd.MultiplyWideningUpperAndAdd(h, v, w3);
            }
            StoreQ24(a, bias + r, dst + r);
            StoreQ24(b, bias + r + 4, dst + r + 4);
            StoreQ24(c, bias + r + 8, dst + r + 8);
            StoreQ24(d, bias + r + 12, dst + r + 12);
            StoreQ24(e, bias + r + 16, dst + r + 16);
            StoreQ24(f, bias + r + 20, dst + r + 20);
            StoreQ24(g, bias + r + 24, dst + r + 24);
            StoreQ24(h, bias + r + 28, dst + r + 28);
        }
    }

    // ==================== Exact AVX2 VPMADDWD (int16 -> int32 -> int64) GEMV ====================

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe long HSum256I64(Vector256<long> v)
    {
        Vector128<long> s = Sse2.Add(v.GetLower(), v.GetUpper());
        return s.GetElement(0) + s.GetElement(1);
    }

    /// <summary>
    /// Exact GEMV for hidden inputs or features within the model-specific BatchLimit.
    /// Accumulates up to 4 VPMADDWD chunks (8 terms/lane, hidden bound 8 * 4096 * 32768 = 1.07e9 &lt; int.MaxValue) in int32
    /// before widening to int64, running 16 exact MACs per cycle across 4 output rows simultaneously.
    /// </summary>
    private static unsafe void GemvI16Hidden(
        short* xS, int stride16, short* wMat, long* bias, long* dst, int rows, bool shiftQ12)
    {
        int r = 0;
        for (; r + 4 <= rows; r += 4)
        {
            short* w0 = wMat + r * stride16;
            short* w1 = w0 + stride16;
            short* w2 = w1 + stride16;
            short* w3 = w2 + stride16;

            Vector256<long> l0 = Vector256<long>.Zero;
            Vector256<long> l1 = Vector256<long>.Zero;
            Vector256<long> l2 = Vector256<long>.Zero;
            Vector256<long> l3 = Vector256<long>.Zero;

            int k = 0;
            for (; k + 64 <= stride16; k += 64)
            {
                Vector256<short> vx0 = Avx.LoadVector256(xS + k);
                Vector256<short> vx1 = Avx.LoadVector256(xS + k + 16);
                Vector256<short> vx2 = Avx.LoadVector256(xS + k + 32);
                Vector256<short> vx3 = Avx.LoadVector256(xS + k + 48);

                Vector256<int> p0 = Avx2.Add(
                    Avx2.Add(Avx2.MultiplyAddAdjacent(vx0, Avx.LoadVector256(w0 + k)),
                             Avx2.MultiplyAddAdjacent(vx1, Avx.LoadVector256(w0 + k + 16))),
                    Avx2.Add(Avx2.MultiplyAddAdjacent(vx2, Avx.LoadVector256(w0 + k + 32)),
                             Avx2.MultiplyAddAdjacent(vx3, Avx.LoadVector256(w0 + k + 48))));
                l0 = Avx2.Add(l0, Avx2.Add(Avx2.ConvertToVector256Int64(p0.GetLower()), Avx2.ConvertToVector256Int64(p0.GetUpper())));

                Vector256<int> p1 = Avx2.Add(
                    Avx2.Add(Avx2.MultiplyAddAdjacent(vx0, Avx.LoadVector256(w1 + k)),
                             Avx2.MultiplyAddAdjacent(vx1, Avx.LoadVector256(w1 + k + 16))),
                    Avx2.Add(Avx2.MultiplyAddAdjacent(vx2, Avx.LoadVector256(w1 + k + 32)),
                             Avx2.MultiplyAddAdjacent(vx3, Avx.LoadVector256(w1 + k + 48))));
                l1 = Avx2.Add(l1, Avx2.Add(Avx2.ConvertToVector256Int64(p1.GetLower()), Avx2.ConvertToVector256Int64(p1.GetUpper())));

                Vector256<int> p2 = Avx2.Add(
                    Avx2.Add(Avx2.MultiplyAddAdjacent(vx0, Avx.LoadVector256(w2 + k)),
                             Avx2.MultiplyAddAdjacent(vx1, Avx.LoadVector256(w2 + k + 16))),
                    Avx2.Add(Avx2.MultiplyAddAdjacent(vx2, Avx.LoadVector256(w2 + k + 32)),
                             Avx2.MultiplyAddAdjacent(vx3, Avx.LoadVector256(w2 + k + 48))));
                l2 = Avx2.Add(l2, Avx2.Add(Avx2.ConvertToVector256Int64(p2.GetLower()), Avx2.ConvertToVector256Int64(p2.GetUpper())));

                Vector256<int> p3 = Avx2.Add(
                    Avx2.Add(Avx2.MultiplyAddAdjacent(vx0, Avx.LoadVector256(w3 + k)),
                             Avx2.MultiplyAddAdjacent(vx1, Avx.LoadVector256(w3 + k + 16))),
                    Avx2.Add(Avx2.MultiplyAddAdjacent(vx2, Avx.LoadVector256(w3 + k + 32)),
                             Avx2.MultiplyAddAdjacent(vx3, Avx.LoadVector256(w3 + k + 48))));
                l3 = Avx2.Add(l3, Avx2.Add(Avx2.ConvertToVector256Int64(p3.GetLower()), Avx2.ConvertToVector256Int64(p3.GetUpper())));
            }
            for (; k < stride16; k += 16)
            {
                Vector256<short> vx = Avx.LoadVector256(xS + k);
                Vector256<int> q0 = Avx2.MultiplyAddAdjacent(vx, Avx.LoadVector256(w0 + k));
                Vector256<int> q1 = Avx2.MultiplyAddAdjacent(vx, Avx.LoadVector256(w1 + k));
                Vector256<int> q2 = Avx2.MultiplyAddAdjacent(vx, Avx.LoadVector256(w2 + k));
                Vector256<int> q3 = Avx2.MultiplyAddAdjacent(vx, Avx.LoadVector256(w3 + k));
                l0 = Avx2.Add(l0, Avx2.Add(Avx2.ConvertToVector256Int64(q0.GetLower()), Avx2.ConvertToVector256Int64(q0.GetUpper())));
                l1 = Avx2.Add(l1, Avx2.Add(Avx2.ConvertToVector256Int64(q1.GetLower()), Avx2.ConvertToVector256Int64(q1.GetUpper())));
                l2 = Avx2.Add(l2, Avx2.Add(Avx2.ConvertToVector256Int64(q2.GetLower()), Avx2.ConvertToVector256Int64(q2.GetUpper())));
                l3 = Avx2.Add(l3, Avx2.Add(Avx2.ConvertToVector256Int64(q3.GetLower()), Avx2.ConvertToVector256Int64(q3.GetUpper())));
            }

            long a0 = bias[r] * Q + HSum256I64(l0);
            long a1 = bias[r + 1] * Q + HSum256I64(l1);
            long a2 = bias[r + 2] * Q + HSum256I64(l2);
            long a3 = bias[r + 3] * Q + HSum256I64(l3);
            if (shiftQ12)
            {
                dst[r] = (a0 + 2048L) >> 12;
                dst[r + 1] = (a1 + 2048L) >> 12;
                dst[r + 2] = (a2 + 2048L) >> 12;
                dst[r + 3] = (a3 + 2048L) >> 12;
            }
            else
            {
                dst[r] = a0; dst[r + 1] = a1; dst[r + 2] = a2; dst[r + 3] = a3;
            }
        }
        for (; r < rows; r++)
        {
            short* wr = wMat + r * stride16;
            Vector256<long> lr = Vector256<long>.Zero;
            for (int k = 0; k < stride16; k += 16)
            {
                Vector256<int> q = Avx2.MultiplyAddAdjacent(Avx.LoadVector256(xS + k), Avx.LoadVector256(wr + k));
                lr = Avx2.Add(lr, Avx2.Add(Avx2.ConvertToVector256Int64(q.GetLower()), Avx2.ConvertToVector256Int64(q.GetUpper())));
            }
            long ar = bias[r] * Q + HSum256I64(lr);
            dst[r] = shiftQ12 ? ((ar + 2048L) >> 12) : ar;
        }
    }

    /// <summary>
    /// Exact GEMV for wide inputs (|x| &lt;= 16384, e.g., xQ or yIn). Unless batching is safe, widen each VPMADDWD chunk
    /// to int64 (max 2 * 16384 * 32768 = 1.07e9 &lt; int.MaxValue), provably overflow-free for all int16 weights.
    /// </summary>
    private static unsafe void GemvI16Wide(
        short* xS, int stride16, short* wMat, long* bias, long* dst, int rows, bool batch)
    {
        if (batch)
        {
            GemvI16Hidden(xS, stride16, wMat, bias, dst, rows, shiftQ12: false);
            return;
        }
        int r = 0;
        for (; r + 4 <= rows; r += 4)
        {
            short* w0 = wMat + r * stride16;
            short* w1 = w0 + stride16;
            short* w2 = w1 + stride16;
            short* w3 = w2 + stride16;

            Vector256<long> l0 = Vector256<long>.Zero;
            Vector256<long> l1 = Vector256<long>.Zero;
            Vector256<long> l2 = Vector256<long>.Zero;
            Vector256<long> l3 = Vector256<long>.Zero;

            for (int k = 0; k < stride16; k += 16)
            {
                Vector256<short> vx = Avx.LoadVector256(xS + k);
                Vector256<int> q0 = Avx2.MultiplyAddAdjacent(vx, Avx.LoadVector256(w0 + k));
                Vector256<int> q1 = Avx2.MultiplyAddAdjacent(vx, Avx.LoadVector256(w1 + k));
                Vector256<int> q2 = Avx2.MultiplyAddAdjacent(vx, Avx.LoadVector256(w2 + k));
                Vector256<int> q3 = Avx2.MultiplyAddAdjacent(vx, Avx.LoadVector256(w3 + k));
                l0 = Avx2.Add(l0, Avx2.Add(Avx2.ConvertToVector256Int64(q0.GetLower()), Avx2.ConvertToVector256Int64(q0.GetUpper())));
                l1 = Avx2.Add(l1, Avx2.Add(Avx2.ConvertToVector256Int64(q1.GetLower()), Avx2.ConvertToVector256Int64(q1.GetUpper())));
                l2 = Avx2.Add(l2, Avx2.Add(Avx2.ConvertToVector256Int64(q2.GetLower()), Avx2.ConvertToVector256Int64(q2.GetUpper())));
                l3 = Avx2.Add(l3, Avx2.Add(Avx2.ConvertToVector256Int64(q3.GetLower()), Avx2.ConvertToVector256Int64(q3.GetUpper())));
            }
            dst[r] = bias[r] * Q + HSum256I64(l0);
            dst[r + 1] = bias[r + 1] * Q + HSum256I64(l1);
            dst[r + 2] = bias[r + 2] * Q + HSum256I64(l2);
            dst[r + 3] = bias[r + 3] * Q + HSum256I64(l3);
        }
        for (; r < rows; r++)
        {
            short* wr = wMat + r * stride16;
            Vector256<long> lr = Vector256<long>.Zero;
            for (int k = 0; k < stride16; k += 16)
            {
                Vector256<int> q = Avx2.MultiplyAddAdjacent(Avx.LoadVector256(xS + k), Avx.LoadVector256(wr + k));
                lr = Avx2.Add(lr, Avx2.Add(Avx2.ConvertToVector256Int64(q.GetLower()), Avx2.ConvertToVector256Int64(q.GetUpper())));
            }
            dst[r] = bias[r] * Q + HSum256I64(lr);
        }
    }

    // ==================== Exact ARM64 NEON SMLAL/SADALP (int16 -> int32 -> int64) GEMV ====================

    /// <summary>
    /// Exact ARM64 NEON GEMV for hidden inputs or features within the model-specific BatchLimit.
    /// Processes 32 elements per loop iteration (8 products/int32 lane, hidden bound 8 * 4096 * 32768 = 1.07e9 &lt; int.MaxValue)
    /// via <c>smlal/smlal2</c> and folds into int64 with a single <c>sadalp</c>, unrolled 4 rows simultaneously.
    /// </summary>
    private static unsafe void GemvI16HiddenNeon(
        short* xS, int stride16, short* wMat, long* bias, long* dst, int rows, bool shiftQ12)
    {
        int r = 0;
        for (; r + 4 <= rows; r += 4)
        {
            short* w0 = wMat + r * stride16;
            short* w1 = w0 + stride16;
            short* w2 = w1 + stride16;
            short* w3 = w2 + stride16;

            Vector128<long> l0 = Vector128<long>.Zero;
            Vector128<long> l1 = Vector128<long>.Zero;
            Vector128<long> l2 = Vector128<long>.Zero;
            Vector128<long> l3 = Vector128<long>.Zero;

            int k = 0;
            for (; k + 32 <= stride16; k += 32)
            {
                Vector128<short> vx0 = AdvSimd.LoadVector128(xS + k);
                Vector128<short> vx1 = AdvSimd.LoadVector128(xS + k + 8);
                Vector128<short> vx2 = AdvSimd.LoadVector128(xS + k + 16);
                Vector128<short> vx3 = AdvSimd.LoadVector128(xS + k + 24);
                Vector64<short> vx0L = vx0.GetLower(), vx1L = vx1.GetLower(), vx2L = vx2.GetLower(), vx3L = vx3.GetLower();

                Vector128<short> vw;
                Vector128<int> acc;

                vw = AdvSimd.LoadVector128(w0 + k);
                acc = AdvSimd.MultiplyWideningLower(vx0L, vw.GetLower());
                acc = AdvSimd.MultiplyWideningUpperAndAdd(acc, vx0, vw);
                vw = AdvSimd.LoadVector128(w0 + k + 8);
                acc = AdvSimd.MultiplyWideningLowerAndAdd(acc, vx1L, vw.GetLower());
                acc = AdvSimd.MultiplyWideningUpperAndAdd(acc, vx1, vw);
                vw = AdvSimd.LoadVector128(w0 + k + 16);
                acc = AdvSimd.MultiplyWideningLowerAndAdd(acc, vx2L, vw.GetLower());
                acc = AdvSimd.MultiplyWideningUpperAndAdd(acc, vx2, vw);
                vw = AdvSimd.LoadVector128(w0 + k + 24);
                acc = AdvSimd.MultiplyWideningLowerAndAdd(acc, vx3L, vw.GetLower());
                acc = AdvSimd.MultiplyWideningUpperAndAdd(acc, vx3, vw);
                l0 = AdvSimd.AddPairwiseWideningAndAdd(l0, acc);

                vw = AdvSimd.LoadVector128(w1 + k);
                acc = AdvSimd.MultiplyWideningLower(vx0L, vw.GetLower());
                acc = AdvSimd.MultiplyWideningUpperAndAdd(acc, vx0, vw);
                vw = AdvSimd.LoadVector128(w1 + k + 8);
                acc = AdvSimd.MultiplyWideningLowerAndAdd(acc, vx1L, vw.GetLower());
                acc = AdvSimd.MultiplyWideningUpperAndAdd(acc, vx1, vw);
                vw = AdvSimd.LoadVector128(w1 + k + 16);
                acc = AdvSimd.MultiplyWideningLowerAndAdd(acc, vx2L, vw.GetLower());
                acc = AdvSimd.MultiplyWideningUpperAndAdd(acc, vx2, vw);
                vw = AdvSimd.LoadVector128(w1 + k + 24);
                acc = AdvSimd.MultiplyWideningLowerAndAdd(acc, vx3L, vw.GetLower());
                acc = AdvSimd.MultiplyWideningUpperAndAdd(acc, vx3, vw);
                l1 = AdvSimd.AddPairwiseWideningAndAdd(l1, acc);

                vw = AdvSimd.LoadVector128(w2 + k);
                acc = AdvSimd.MultiplyWideningLower(vx0L, vw.GetLower());
                acc = AdvSimd.MultiplyWideningUpperAndAdd(acc, vx0, vw);
                vw = AdvSimd.LoadVector128(w2 + k + 8);
                acc = AdvSimd.MultiplyWideningLowerAndAdd(acc, vx1L, vw.GetLower());
                acc = AdvSimd.MultiplyWideningUpperAndAdd(acc, vx1, vw);
                vw = AdvSimd.LoadVector128(w2 + k + 16);
                acc = AdvSimd.MultiplyWideningLowerAndAdd(acc, vx2L, vw.GetLower());
                acc = AdvSimd.MultiplyWideningUpperAndAdd(acc, vx2, vw);
                vw = AdvSimd.LoadVector128(w2 + k + 24);
                acc = AdvSimd.MultiplyWideningLowerAndAdd(acc, vx3L, vw.GetLower());
                acc = AdvSimd.MultiplyWideningUpperAndAdd(acc, vx3, vw);
                l2 = AdvSimd.AddPairwiseWideningAndAdd(l2, acc);

                vw = AdvSimd.LoadVector128(w3 + k);
                acc = AdvSimd.MultiplyWideningLower(vx0L, vw.GetLower());
                acc = AdvSimd.MultiplyWideningUpperAndAdd(acc, vx0, vw);
                vw = AdvSimd.LoadVector128(w3 + k + 8);
                acc = AdvSimd.MultiplyWideningLowerAndAdd(acc, vx1L, vw.GetLower());
                acc = AdvSimd.MultiplyWideningUpperAndAdd(acc, vx1, vw);
                vw = AdvSimd.LoadVector128(w3 + k + 16);
                acc = AdvSimd.MultiplyWideningLowerAndAdd(acc, vx2L, vw.GetLower());
                acc = AdvSimd.MultiplyWideningUpperAndAdd(acc, vx2, vw);
                vw = AdvSimd.LoadVector128(w3 + k + 24);
                acc = AdvSimd.MultiplyWideningLowerAndAdd(acc, vx3L, vw.GetLower());
                acc = AdvSimd.MultiplyWideningUpperAndAdd(acc, vx3, vw);
                l3 = AdvSimd.AddPairwiseWideningAndAdd(l3, acc);
            }
            for (; k < stride16; k += 8)
            {
                Vector128<short> vx = AdvSimd.LoadVector128(xS + k);
                Vector64<short> vxL = vx.GetLower();
                Vector128<short> vw;
                Vector128<int> acc;

                vw = AdvSimd.LoadVector128(w0 + k);
                acc = AdvSimd.MultiplyWideningUpperAndAdd(AdvSimd.MultiplyWideningLower(vxL, vw.GetLower()), vx, vw);
                l0 = AdvSimd.AddPairwiseWideningAndAdd(l0, acc);

                vw = AdvSimd.LoadVector128(w1 + k);
                acc = AdvSimd.MultiplyWideningUpperAndAdd(AdvSimd.MultiplyWideningLower(vxL, vw.GetLower()), vx, vw);
                l1 = AdvSimd.AddPairwiseWideningAndAdd(l1, acc);

                vw = AdvSimd.LoadVector128(w2 + k);
                acc = AdvSimd.MultiplyWideningUpperAndAdd(AdvSimd.MultiplyWideningLower(vxL, vw.GetLower()), vx, vw);
                l2 = AdvSimd.AddPairwiseWideningAndAdd(l2, acc);

                vw = AdvSimd.LoadVector128(w3 + k);
                acc = AdvSimd.MultiplyWideningUpperAndAdd(AdvSimd.MultiplyWideningLower(vxL, vw.GetLower()), vx, vw);
                l3 = AdvSimd.AddPairwiseWideningAndAdd(l3, acc);
            }

            long a0 = bias[r] * Q + l0.GetElement(0) + l0.GetElement(1);
            long a1 = bias[r + 1] * Q + l1.GetElement(0) + l1.GetElement(1);
            long a2 = bias[r + 2] * Q + l2.GetElement(0) + l2.GetElement(1);
            long a3 = bias[r + 3] * Q + l3.GetElement(0) + l3.GetElement(1);
            if (shiftQ12)
            {
                dst[r] = (a0 + 2048L) >> 12;
                dst[r + 1] = (a1 + 2048L) >> 12;
                dst[r + 2] = (a2 + 2048L) >> 12;
                dst[r + 3] = (a3 + 2048L) >> 12;
            }
            else
            {
                dst[r] = a0; dst[r + 1] = a1; dst[r + 2] = a2; dst[r + 3] = a3;
            }
        }
        for (; r < rows; r++)
        {
            short* wr = wMat + r * stride16;
            Vector128<long> lr = Vector128<long>.Zero;
            for (int k = 0; k < stride16; k += 8)
            {
                Vector128<short> vx = AdvSimd.LoadVector128(xS + k);
                Vector128<short> vw = AdvSimd.LoadVector128(wr + k);
                Vector128<int> acc = AdvSimd.MultiplyWideningUpperAndAdd(
                    AdvSimd.MultiplyWideningLower(vx.GetLower(), vw.GetLower()), vx, vw);
                lr = AdvSimd.AddPairwiseWideningAndAdd(lr, acc);
            }
            long ar = bias[r] * Q + lr.GetElement(0) + lr.GetElement(1);
            dst[r] = shiftQ12 ? ((ar + 2048L) >> 12) : ar;
        }
    }

    /// <summary>
    /// Exact ARM64 NEON GEMV for wide inputs (|x| &lt;= 16384, e.g., xQ or yIn). Unless batching is safe, widen each 8-element chunk
    /// (2 products/int32 lane, max 2 * 16384 * 32768 = 1.07e9 &lt; int.MaxValue) directly into int64 via <c>sadalp</c>.
    /// </summary>
    private static unsafe void GemvI16WideNeon(
        short* xS, int stride16, short* wMat, long* bias, long* dst, int rows, bool batch)
    {
        if (batch)
        {
            GemvI16HiddenNeon(xS, stride16, wMat, bias, dst, rows, shiftQ12: false);
            return;
        }
        int r = 0;
        for (; r + 4 <= rows; r += 4)
        {
            short* w0 = wMat + r * stride16;
            short* w1 = w0 + stride16;
            short* w2 = w1 + stride16;
            short* w3 = w2 + stride16;

            Vector128<long> l0 = Vector128<long>.Zero;
            Vector128<long> l1 = Vector128<long>.Zero;
            Vector128<long> l2 = Vector128<long>.Zero;
            Vector128<long> l3 = Vector128<long>.Zero;

            for (int k = 0; k < stride16; k += 8)
            {
                Vector128<short> vx = AdvSimd.LoadVector128(xS + k);
                Vector64<short> vxL = vx.GetLower();
                Vector128<short> vw;

                vw = AdvSimd.LoadVector128(w0 + k);
                l0 = AdvSimd.AddPairwiseWideningAndAdd(l0,
                    AdvSimd.MultiplyWideningUpperAndAdd(AdvSimd.MultiplyWideningLower(vxL, vw.GetLower()), vx, vw));

                vw = AdvSimd.LoadVector128(w1 + k);
                l1 = AdvSimd.AddPairwiseWideningAndAdd(l1,
                    AdvSimd.MultiplyWideningUpperAndAdd(AdvSimd.MultiplyWideningLower(vxL, vw.GetLower()), vx, vw));

                vw = AdvSimd.LoadVector128(w2 + k);
                l2 = AdvSimd.AddPairwiseWideningAndAdd(l2,
                    AdvSimd.MultiplyWideningUpperAndAdd(AdvSimd.MultiplyWideningLower(vxL, vw.GetLower()), vx, vw));

                vw = AdvSimd.LoadVector128(w3 + k);
                l3 = AdvSimd.AddPairwiseWideningAndAdd(l3,
                    AdvSimd.MultiplyWideningUpperAndAdd(AdvSimd.MultiplyWideningLower(vxL, vw.GetLower()), vx, vw));
            }
            dst[r] = bias[r] * Q + l0.GetElement(0) + l0.GetElement(1);
            dst[r + 1] = bias[r + 1] * Q + l1.GetElement(0) + l1.GetElement(1);
            dst[r + 2] = bias[r + 2] * Q + l2.GetElement(0) + l2.GetElement(1);
            dst[r + 3] = bias[r + 3] * Q + l3.GetElement(0) + l3.GetElement(1);
        }
        for (; r < rows; r++)
        {
            short* wr = wMat + r * stride16;
            Vector128<long> lr = Vector128<long>.Zero;
            for (int k = 0; k < stride16; k += 8)
            {
                Vector128<short> vx = AdvSimd.LoadVector128(xS + k);
                Vector128<short> vw = AdvSimd.LoadVector128(wr + k);
                lr = AdvSimd.AddPairwiseWideningAndAdd(lr,
                    AdvSimd.MultiplyWideningUpperAndAdd(AdvSimd.MultiplyWideningLower(vx.GetLower(), vw.GetLower()), vx, vw));
            }
            dst[r] = bias[r] * Q + lr.GetElement(0) + lr.GetElement(1);
        }
    }

    // ==================== Fallback int32 -> int64 sparse saxpy ====================

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void SaxpyRow(long* dst, int scalar, int* wRow, int cols)
    {
        int j = 0;
        if (!ForceScalarFallback && Avx2.IsSupported && cols >= 4)
        {
            Vector256<int> vS = Vector256.Create((long)scalar).AsInt32();
            int end = cols - 3;
            for (; j < end; j += 4)
            {
                Vector128<int> w4 = Sse2.LoadVector128(wRow + j);
                Vector256<long> w64 = Avx2.ConvertToVector256Int64(w4);
                Vector256<long> prod = Avx2.Multiply(w64.AsInt32(), vS);
                Vector256<long> acc = Avx.LoadVector256(dst + j);
                Avx.Store(dst + j, Avx2.Add(acc, prod));
            }
        }
        else if (!ForceScalarFallback && AdvSimd.Arm64.IsSupported)
        {
            var factor = Vector128.Create(scalar);
            for (; j <= cols - 4; j += 4)
            {
                var w = AdvSimd.LoadVector128(wRow + j);
                var lo = AdvSimd.LoadVector128(dst + j);
                var hi = AdvSimd.LoadVector128(dst + j + 2);
                AdvSimd.Store(dst + j, AdvSimd.MultiplyWideningLowerAndAdd(lo, w.GetLower(), factor.GetLower()));
                AdvSimd.Store(dst + j + 2, AdvSimd.MultiplyWideningUpperAndAdd(hi, w, factor));
            }
        }
        long sl = scalar;
        for (; j < cols; j++)
            dst[j] += sl * wRow[j];
    }

    private static unsafe void GruStepFallback(
        long* x, int xLen, long* h,
        int[] wihArr, int[] whhArr, long[] bihArr, long[] bhhArr,
        long* u, long* v, int H,
        ref int sig12Ref, ref int tan12Ref)
    {
        int H3 = 3 * H;
        for (int j = 0; j < H3; j++) { u[j] = bihArr[j] * Q; v[j] = bhhArr[j] * Q; }
        fixed (int* pWih = wihArr)
        fixed (int* pWhh = whhArr)
        {
            for (int i = 0; i < xLen; i++)
                if (x[i] != 0L) SaxpyRow(u, (int)x[i], pWih + i * H3, H3);
            for (int i = 0; i < H; i++)
                if (h[i] != 0L) SaxpyRow(v, (int)h[i], pWhh + i * H3, H3);
        }
        for (int i = 0; i < H; i++)
        {
            long r = Lut12(u[i] + v[i], ref sig12Ref);
            long z = Lut12(u[i + H] + v[i + H], ref sig12Ref);
            long g = Lut12(u[i + 2 * H] + ((r * v[i + 2 * H]) >> 12), ref tan12Ref);
            h[i] = (z * h[i] + (Q - z) * g + 2048L) >> 12;
        }
    }

    private static unsafe void LinearQ12Fallback(long* x, int inCols, int[] wArr, long[] bArr, long* outPtr, int outRows)
    {
        for (int j = 0; j < outRows; j++) outPtr[j] = bArr[j] * Q;
        fixed (int* pW = wArr)
        {
            for (int i = 0; i < inCols; i++)
                if (x[i] != 0L) SaxpyRow(outPtr, (int)x[i], pW + i * outRows, outRows);
        }
        for (int j = 0; j < outRows; j++) outPtr[j] = (outPtr[j] + 2048L) >> 12;
    }

    // ==================== Gate / DML / CDF ====================

    private static unsafe void PrepMergedGates(
        long* oQ12, long veR, long v1, bool forbid0, long* gcdf, long nbins, ref int exp20Ref)
    {
        long l0 = oQ12[0], lve = oQ12[1], lv1 = oQ12[2];
        bool act0 = !forbid0;
        bool act1 = veR != 0L;
        bool act2 = v1 != 0L && v1 != veR;

        long top = 0L;
        if (act0 && l0 > top) top = l0;
        if (act1 && lve > top) top = lve;
        if (act2 && lv1 > top) top = lv1;

        long p0 = 0, p1 = 0, p2 = 0;
        if (act0) { long d = (l0 - top) >> 2; p0 = Unsafe.Add(ref exp20Ref, 16384 + (int)(d < -16384L ? -16384L : d)); }
        if (act1) { long d = (lve - top) >> 2; p1 = Unsafe.Add(ref exp20Ref, 16384 + (int)(d < -16384L ? -16384L : d)); }
        if (act2) { long d = (lv1 - top) >> 2; p2 = Unsafe.Add(ref exp20Ref, 16384 + (int)(d < -16384L ? -16384L : d)); }
        long d3 = (0L - top) >> 2;
        long p3 = Unsafe.Add(ref exp20Ref, 16384 + (int)(d3 < -16384L ? -16384L : d3));
        long psum = p0 + p1 + p2 + p3;

        int nAct = (act0 ? 1 : 0) + (act1 ? 1 : 0) + (act2 ? 1 : 0) + 1;
        long scale = Total - nAct;
        long fg0 = act0 ? 1L + (p0 * scale) / psum : 0L;
        long fg1 = act1 ? 1L + (p1 * scale) / psum : 0L;
        long fg2 = act2 ? 1L + (p2 * scale) / psum : 0L;
        long fg3 = Total - fg0 - fg1 - fg2;

        long avail = Total - nbins;
        long s0 = (fg0 * avail) >> 22;
        long s1 = (fg1 * avail) >> 22;
        long s2 = (fg2 * avail) >> 22;
        long s3 = avail - s0 - s1 - s2;
        gcdf[0] = 0L;
        gcdf[1] = s0;
        gcdf[2] = s0 + s1;
        gcdf[3] = s0 + s1 + s2;
        gcdf[4] = s0 + s1 + s2 + s3;
    }

    private static unsafe void PrepDmlParams(
        long* oQ12, long veR, double scC, double logScc, int K,
        long* wk, long* muQ12, long* invsQ12, ref int exp20Ref)
    {
        long top = oQ12[3];
        for (int k = 1; k < K; k++)
        {
            long val = oQ12[3 + 3 * k];
            if (val > top) top = val;
        }
        long wsum = 0L;
        for (int k = 0; k < K; k++)
        {
            long d = (oQ12[3 + 3 * k] - top) >> 2;
            if (d < -16384L) d = -16384L;
            long w = Unsafe.Add(ref exp20Ref, 16384 + (int)d);
            wk[k] = w;
            wsum += w;
        }
        long used = 0L;
        for (int k = 0; k < K; k++)
        {
            long w = (wk[k] << 16) / wsum;
            wk[k] = w;
            used += w;
        }
        wk[0] += 65536L - used;

        int half = K >> 1;
        for (int k = 0; k < K; k++)
        {
            long anc = k < half ? veR : 0L;
            double muOff = (oQ12[3 + 3 * k + 1] / 4096.0) * scC;
            muQ12[k] = (long)Math.Round((anc + muOff) * 4096.0);
            double ls = (oQ12[3 + 3 * k + 2] / 4096.0) + logScc;
            if (ls < -3.5) ls = -3.5;
            else if (ls > 10.0) ls = 10.0;
            double invS = DetMath.Exp(-ls);
            long iv = (long)Math.Round(invS * 4096.0);
            if (iv < 1L) iv = 1L;
            else if (iv > (1L << 17)) iv = 1L << 17;
            invsQ12[k] = iv;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe long TotalCdfAt(
        long binIdx, long veR, long winHalf, long nbins, long dmlScale,
        long fg0, long fg1, long fg2, long fg3, long i0, long i2,
        bool act0, bool act1, bool act2,
        long* wk, long* muQ12, long* invsQ12, int K, ref int sig20Ref)
    {
        if (binIdx <= 0L) return 0L;
        if (binIdx >= nbins) return Total;

        long zQ12 = ((veR + binIdx - winHalf) << 12) - 2048L;
        long acc;
        if (K == 4)
        {
            long d0 = zQ12 - muQ12[0];
            long s0 = (ulong)(d0 + (1L << 28)) > (1UL << 29) ? (d0 > 0L ? 1L << 20 : 0L) : Sigmoid20Q10((d0 * invsQ12[0]) >> 14, ref sig20Ref);
            long d1 = zQ12 - muQ12[1];
            long s1 = (ulong)(d1 + (1L << 28)) > (1UL << 29) ? (d1 > 0L ? 1L << 20 : 0L) : Sigmoid20Q10((d1 * invsQ12[1]) >> 14, ref sig20Ref);
            long d2 = zQ12 - muQ12[2];
            long s2 = (ulong)(d2 + (1L << 28)) > (1UL << 29) ? (d2 > 0L ? 1L << 20 : 0L) : Sigmoid20Q10((d2 * invsQ12[2]) >> 14, ref sig20Ref);
            long d3 = zQ12 - muQ12[3];
            long s3 = (ulong)(d3 + (1L << 28)) > (1UL << 29) ? (d3 > 0L ? 1L << 20 : 0L) : Sigmoid20Q10((d3 * invsQ12[3]) >> 14, ref sig20Ref);
            acc = wk[0] * s0 + wk[1] * s1 + wk[2] * s2 + wk[3] * s3;
        }
        else
        {
            acc = 0L;
            for (int k = 0; k < K; k++)
            {
                long diff = zQ12 - muQ12[k];
                long s = (ulong)(diff + (1L << 28)) > (1UL << 29)
                    ? (diff > 0L ? 1L << 20 : 0L)
                    : Sigmoid20Q10((diff * invsQ12[k]) >> 14, ref sig20Ref);
                acc += wk[k] * s;
            }
        }
        long fQ20 = acc >> 16;
        long dmlC = binIdx + ((dmlScale * fQ20) >> 20);
        long c = ((dmlC * fg3) >> 22) + binIdx;
        if (act0 && binIdx > i0) c += fg0;
        if (act1 && binIdx > winHalf) c += fg1;
        if (act2 && binIdx > i2) c += fg2;
        return c;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void FindBin(
        long slot, long winHalf,
        long veR, long nbins, long dmlScale,
        long fg0, long fg1, long fg2, long fg3, long i0, long i2,
        bool act0, bool act1, bool act2,
        long* wk, long* muQ12, long* invsQ12, int K, ref int sig20Ref,
        out long outBin, out long outLoC, out long outHiC)
    {
        long mid0 = winHalf;
        long cMid = TotalCdfAt(mid0, veR, winHalf, nbins, dmlScale, fg0, fg1, fg2, fg3, i0, i2, act0, act1, act2, wk, muQ12, invsQ12, K, ref sig20Ref);
        long loI, hiI, loC, hiC;
        if (slot >= cMid)
        {
            loI = mid0; loC = cMid;
            // Treat escape as the last bin. Its right edge is Total, so a
            // near-centre symbol never needs a CDF lookup at the far edge.
            hiI = nbins; hiC = Total;
            long step = 1L;
            while (loI + step < nbins)
            {
                long probe = loI + step;
                long cp = TotalCdfAt(probe, veR, winHalf, nbins, dmlScale, fg0, fg1, fg2, fg3, i0, i2, act0, act1, act2, wk, muQ12, invsQ12, K, ref sig20Ref);
                if (slot < cp) { hiI = probe; hiC = cp; break; }
                loI = probe; loC = cp;
                step <<= 2;
            }
        }
        else
        {
            loI = 0L; loC = 0L;
            hiI = mid0; hiC = cMid;
            long step = 1L;
            while (hiI - step > 0L)
            {
                long probe = hiI - step;
                long cp = TotalCdfAt(probe, veR, winHalf, nbins, dmlScale, fg0, fg1, fg2, fg3, i0, i2, act0, act1, act2, wk, muQ12, invsQ12, K, ref sig20Ref);
                if (slot >= cp) { loI = probe; loC = cp; break; }
                hiI = probe; hiC = cp;
                step <<= 2;
            }
        }
        while (loI + 1L < hiI)
        {
            long m = (loI + hiI) >> 1;
            long mc = TotalCdfAt(m, veR, winHalf, nbins, dmlScale, fg0, fg1, fg2, fg3, i0, i2, act0, act1, act2, wk, muQ12, invsQ12, K, ref sig20Ref);
            if (slot >= mc) { loI = m; loC = mc; }
            else { hiI = m; hiC = mc; }
        }
        outBin = loI; outLoC = loC; outHiC = hiC;
    }

    private static unsafe long DecodeAxis(ref ulong ans, ReadOnlySpan<byte> buf, ref int p,
        long winHalf, long veR, long nbins, long dmlScale,
        long fg0, long fg1, long fg2, long fg3, long i0, long i2,
        bool act0, bool act1, bool act2,
        long* wk, long* muQ12, long* invsQ12, int K, ref int sig20Ref)
    {
        FindBin((long)(ans & MaskU), winHalf, veR, nbins, dmlScale,
            fg0, fg1, fg2, fg3, i0, i2, act0, act1, act2, wk, muQ12, invsQ12, K, ref sig20Ref,
            out long bin, out long loC, out long hiC);
        ans = RansPop(ans, loC, hiC - loC, buf, ref p);
        if (bin != nbins - 1) return bin + (veR - winHalf);

        uint zz = 0;
        for (int sh = 0; sh < 32; sh += 16)
        {
            zz |= (uint)((ans & 0xFFFFUL) << sh);
            ans >>= 16;
            while (ans < RansL) ans = (ans << 8) | buf[p++];
        }
        return (zz & 1u) == 0u ? (long)(zz >> 1) : -(long)((zz >> 1) + 1u);
    }

    // Key ages are integer millisecond differences clamped to [0,1000].
    private static readonly int[] KeyAgeQ12 = Enumerable.Range(0, 1001)
        .Select(ms => (int)Math.Round((DetMath.Log(1.0 + ms) / 7.0) * Q)).ToArray();

    private static unsafe (double Vex, double Vey) BuildFrameX(
        int j, int n, ReadOnlySpan<int> t, ReadOnlySpan<byte> km,
        double invPer, double perOver20Q, double logScxQ, double logScyQ,
        double invScx, double invScy, long* dxh, long* dyh,
        double px1, double py1, int mss, int mst, long* xQ)
    {
        double dt = j > 0 ? (double)((long)t[j] - t[j - 1]) : 0.0;
        double dtP1 = j > 1 ? (double)((long)t[j - 1] - t[j - 2]) : 0.0;
        double dtP2 = j > 2 ? (double)((long)t[j - 2] - t[j - 3]) : 0.0;
        double dtP3 = j > 3 ? (double)((long)t[j - 3] - t[j - 4]) : 0.0;
        double dtF1 = j + 1 < n ? (double)((long)t[j + 1] - t[j]) : 0.0;
        double dtF2 = j + 2 < n ? (double)((long)t[j + 2] - t[j + 1]) : 0.0;
        double dtF3 = j + 3 < n ? (double)((long)t[j + 3] - t[j + 2]) : 0.0;

        double dx1 = dxh[0], dx2 = dxh[1];
        double dy1 = dyh[0], dy2 = dyh[1];
        double vx1 = dx1 * invScx, vx2 = dx2 * invScx;
        double vy1 = dy1 * invScy, vy2 = dy2 * invScy;
        double sp1 = Math.Sqrt(vx1 * vx1 + vy1 * vy1);
        double sp2 = Math.Sqrt(vx2 * vx2 + vy2 * vy2);

        double ratio = dtP1 > 0.0 ? Math.Min(2.5, Math.Max(0.0, dt / (dtP1 > 1.0 ? dtP1 : 1.0))) : 1.0;
        double ratio2 = dtP2 > 0.0 ? Math.Min(2.5, Math.Max(0.0, dtP1 / (dtP2 > 1.0 ? dtP2 : 1.0))) : 1.0;
        double cos12 = (vx1 * vx2 + vy1 * vy2) / (sp1 * sp2 + 1e-4);
        if (cos12 > 1.0) cos12 = 1.0;
        else if (cos12 < -1.0) cos12 = -1.0;

        xQ[0] = (long)Math.Round(Math.Min(4.0, Math.Max(0.0, dt * invPer)) * Q);
        xQ[1] = (long)Math.Round(Math.Min(4.0, Math.Max(0.0, dtP1 * invPer)) * Q);
        xQ[2] = (long)Math.Round(Math.Min(4.0, Math.Max(0.0, dtP2 * invPer)) * Q);
        xQ[3] = (long)Math.Round(Math.Min(4.0, Math.Max(0.0, dtP3 * invPer)) * Q);
        xQ[4] = (long)Math.Round(Math.Min(4.0, Math.Max(0.0, dtF1 * invPer)) * Q);
        xQ[5] = (long)Math.Round(Math.Min(4.0, Math.Max(0.0, dtF2 * invPer)) * Q);
        xQ[6] = (long)Math.Round(Math.Min(4.0, Math.Max(0.0, dtF3 * invPer)) * Q);
        xQ[7] = dt == 0.0 ? Q : 0L;
        xQ[8] = dtP1 == 0.0 ? Q : 0L;
        xQ[9] = dtF1 == 0.0 ? Q : 0L;
        xQ[10] = (long)Math.Round(Math.Min(1.5, Math.Max(-1.0, ratio - 1.0)) * Q);
        xQ[11] = (long)Math.Round(Math.Min(1.5, Math.Max(-1.0, ratio2 - 1.0)) * Q);
        xQ[12] = (long)perOver20Q;
        xQ[13] = (long)logScxQ;
        xQ[14] = (long)logScyQ;
        xQ[15] = km[j] != 0 ? Q : 0L;
        xQ[16] = j > 0 && km[j] != km[j - 1] ? Q : 0L;
        xQ[17] = j > 1 && km[j - 1] != km[j - 2] ? Q : 0L;
        xQ[18] = j + 1 < n && km[j + 1] != km[j] ? Q : 0L;
        xQ[19] = j + 2 < n && km[j + 2] != km[j + 1] ? Q : 0L;
        xQ[20] = KeyAgeQ12[mss];
        xQ[21] = KeyAgeQ12[mst];
        xQ[22] = mss == 0 ? Q : 0L;
        xQ[23] = mst <= 20 ? Q : 0L;
        xQ[24] = mst <= 50 ? Q : 0L;
        xQ[25] = (long)Math.Round(Math.Min(2.0, Math.Max(-2.0, (px1 - 256.0) / 256.0)) * Q);
        xQ[26] = (long)Math.Round(Math.Min(2.0, Math.Max(-2.0, (py1 - 192.0) / 192.0)) * Q);
        xQ[27] = dx1 == 0.0 ? Q : 0L;
        xQ[28] = dy1 == 0.0 ? Q : 0L;
        xQ[29] = (dx1 == 0.0 && dy1 == 0.0) ? Q : 0L;
        xQ[30] = dx2 == 0.0 ? Q : 0L;
        xQ[31] = dy2 == 0.0 ? Q : 0L;
        const double halfQ = 0.5 * Q;
        // The previous frame already rounded these history features.
        // At j=0 the displacement history and xQ are both zero. The first
        // absolute position is not a displacement, so j=1 also sees zeros.
        xQ[35] = xQ[34]; xQ[34] = xQ[33]; xQ[33] = xQ[32];
        xQ[39] = xQ[38]; xQ[38] = xQ[37]; xQ[37] = xQ[36];
        xQ[42] = xQ[41]; xQ[41] = xQ[40];
        xQ[45] = xQ[43]; xQ[46] = xQ[44];
        xQ[32] = (long)Math.Round(SlogF(vx1) * halfQ);
        xQ[36] = (long)Math.Round(SlogF(vy1) * halfQ);
        xQ[40] = (long)Math.Round(SlogF(sp1) * halfQ);
        xQ[43] = (long)Math.Round(SlogF(vx1 - vx2) * halfQ);
        xQ[44] = (long)Math.Round(SlogF(vy1 - vy2) * halfQ);
        xQ[47] = (long)Math.Round(SlogF((dx1 - dx2 * ratio2) * invScx) * halfQ);
        xQ[48] = (long)Math.Round(SlogF((dy1 - dy2 * ratio2) * invScy) * halfQ);
        xQ[49] = (long)Math.Round(cos12 * Q);
        long sx1 = vx1 > 0 ? 1L : vx1 < 0 ? -1L : 0L;
        long sx2 = vx2 > 0 ? 1L : vx2 < 0 ? -1L : 0L;
        long sy1 = vy1 > 0 ? 1L : vy1 < 0 ? -1L : 0L;
        long sy2 = vy2 > 0 ? 1L : vy2 < 0 ? -1L : 0L;
        xQ[50] = sx1 * sx2 * Q;
        xQ[51] = sy1 * sy2 * Q;
        return (dx1 * ratio, dy1 * ratio);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong RansPush(ulong x, long lo, long freq, Span<byte> buf, ref int p)
    {
        ulong f = (ulong)freq;
        ulong lim = f << 17;
        while (x >= lim) { buf[--p] = (byte)x; x >>= 8; }
        return (x / f) * TotalU + (x % f) + (ulong)lo;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong RansPop(ulong x, long lo, long freq, ReadOnlySpan<byte> buf, ref int p)
    {
        x = (x >> 22) * (ulong)freq + (x & MaskU) - (ulong)lo;
        while (x < RansL)
        {
            if ((uint)p >= (uint)buf.Length)
                throw new InvalidDataException($"RPF9 motion RansPop OOB: p={p}/{buf.Length}.");
            x = (x << 8) | buf[p++];
        }
        return x;
    }

    private static unsafe int MotionCodeV2(
        ReplayModel model,
        Span<int> gx,
        Span<int> gy,
        ReadOnlySpan<int> t,
        ReadOnlySpan<byte> km,
        int period,
        double scxIn,
        double scyIn,
        Span<byte> buf,
        bool decode)
    {
        int n = t.Length;
        int H = model.Hidden;
        int layers = model.Layers;
        int K = model.Components;
        int outD = model.OutDim;
        bool useAvx2 = !ForceScalarFallback && Avx2.IsSupported && model.UseInt16FastPath;
        bool useNeon = !ForceScalarFallback && !useAvx2 && AdvSimd.Arm64.IsSupported && model.UseInt16FastPath;
        bool useFast = useAvx2 || useNeon;
        int inSt = model.InStride16;
        int hSt = model.HStride16;
        int ySt = model.YInStride16;

        double scx = scxIn > 0.1 ? scxIn : 0.1;
        double scy = scyIn > 0.1 ? scyIn : 0.1;
        double invScx = 1.0 / scx, invScy = 1.0 / scy;
        double scxC = Math.Clamp((long)Math.Round(scx * Q) / 4096.0, 0.5, 50.0);
        double scyC = Math.Clamp((long)Math.Round(scy * Q) / 4096.0, 0.5, 50.0);
        double logScxC = DetMath.Log(scxC), logScyC = DetMath.Log(scyC);
        double per = period > 1 ? period : 1;
        double invPer = 1.0 / per;
        double perOver20Q = Math.Round(Math.Min(3.0, per / 20.0) * Q);
        double logScxQ = Math.Round(Math.Min(2.0, Math.Max(-1.0, DetMath.Log(scx) / 3.0)) * Q);
        double logScyQ = Math.Round(Math.Min(2.0, Math.Max(-1.0, DetMath.Log(scy) / 3.0)) * Q);

        long whx = WinHalfForScale(scx), nbx = 2L * whx + 1L, dsx = Total - nbx - EscFloor, wsx = nbx - 1L;
        long why = WinHalfForScale(scy), nby = 2L * why + 1L, dsy = Total - nby - EscFloor, wsy = nby - 1L;

        int[] mss = ArrayPool<int>.Shared.Rent(n);
        int[] mst = ArrayPool<int>.Shared.Rent(n);
        int cap = decode ? 0 : (3 * n + 16);
        uint[] evLo = cap > 0 ? ArrayPool<uint>.Shared.Rent(cap) : [];
        uint[] evFr = cap > 0 ? ArrayPool<uint>.Shared.Rent(cap) : [];
        byte[] evEw = cap > 0 ? ArrayPool<byte>.Shared.Rent(cap) : [];
        uint[] evEv = cap > 0 ? ArrayPool<uint>.Shared.Rent(cap) : [];
        try
        {
            long lastT = 0; bool hasL = false;
            for (int j = 0; j < n; j++)
            {
                if (j > 0 && km[j] != km[j - 1]) { mss[j] = 0; lastT = t[j]; hasL = true; }
                else if (hasL) { long d = (long)t[j] - lastT; mss[j] = (int)Math.Clamp(d, 0L, 1000L); }
                else mss[j] = 1000;
            }
            long nextT = 0; bool hasN = false;
            for (int j = n - 1; j >= 0; j--)
            {
                if (j > 0 && km[j] != km[j - 1]) { mst[j] = 0; nextT = t[j]; hasN = true; }
                else if (hasN) { long d = nextT - t[j]; mst[j] = (int)Math.Clamp(d, 0L, 1000L); }
                else mst[j] = 1000;
            }

            int H3 = 3 * H;
            long* h0 = stackalloc long[H];
            long* h1 = stackalloc long[H];
            long* u = stackalloc long[H3];
            long* v = stackalloc long[H3];
            long* xQ = stackalloc long[52];
            new Span<long>(xQ, 52).Clear();
            long* ox = stackalloc long[outD];
            long* oy = stackalloc long[outD];
            long* yIn = stackalloc long[H + 7];
            long* yh = stackalloc long[H];
            long* gcdf = stackalloc long[5];
            long* wk = stackalloc long[K];
            long* muQ12 = stackalloc long[K];
            long* invsQ12 = stackalloc long[K];
            long* dxh = stackalloc long[2];
            long* dyh = stackalloc long[2];

            short* xS = stackalloc short[inSt];
            short* h0S = stackalloc short[hSt];
            short* h1S = stackalloc short[hSt];
            short* yInS = stackalloc short[ySt];
            short* yhS = stackalloc short[hSt];
            new Span<short>(xS, inSt).Clear();
            new Span<short>(h0S, hSt).Clear();
            new Span<short>(h1S, hSt).Clear();
            new Span<short>(yInS, ySt).Clear();
            new Span<short>(yhS, hSt).Clear();
            new Span<long>(h0, H).Clear();
            new Span<long>(h1, H).Clear();
            new Span<long>(dxh, 2).Clear();
            new Span<long>(dyh, 2).Clear();
            long bo = 0;

            ref int sig12Ref = ref MemoryMarshal.GetArrayDataReference(ReplayModel.Sig12Lut);
            ref int tan12Ref = ref MemoryMarshal.GetArrayDataReference(ReplayModel.Tan12Lut);
            ref int gelu12Ref = ref MemoryMarshal.GetArrayDataReference(ReplayModel.Gelu12Lut);
            ref int exp20Ref = ref MemoryMarshal.GetArrayDataReference(ReplayModel.Exp20Lut);
            ref int sig20Ref = ref MemoryMarshal.GetArrayDataReference(ReplayModel.Sig20Lut);

            fixed (short* pWih0S = model.Wih0I16)
            fixed (short* pWhh0S = model.Whh0I16)
            fixed (short* pWih1S = model.Wih1I16)
            fixed (short* pWhh1S = model.Whh1I16)
            fixed (short* pWbS = model.WbI16)
            fixed (short* pWxS = model.WxI16)
            fixed (short* pWy0S = model.Wy0I16)
            fixed (short* pWy2S = model.Wy2I16)
            fixed (long* pBih0 = model.Bih0)
            fixed (long* pBhh0 = model.Bhh0)
            fixed (long* pBih1 = model.Bih1)
            fixed (long* pBhh1 = model.Bhh1)
            fixed (long* pBb = model.Bb)
            fixed (long* pBx = model.Bx)
            fixed (long* pBy0 = model.By0)
            fixed (long* pBy2 = model.By2)
            {
                ulong ans = 0UL;
                int p = 0;
                if (decode)
                {
                    for (int k = 0; k < 5; k++) ans = (ans << 8) | buf[p++];
                }

                int ne = 0;
                long pxCur = 0L, pyCur = 0L;

                for (int j = 0; j < n; j++)
                {
                    double px1 = pxCur * invScx, py1 = pyCur * invScy;
                    var (vex, vey) = BuildFrameX(j, n, t, km, invPer, perOver20Q, logScxQ, logScyQ, invScx, invScy, dxh, dyh, px1, py1, mss[j], mst[j], xQ);
                    long vexR = (long)Math.Round(vex);
                    long veyR = (long)Math.Round(vey);

                    long* ht;
                    short* htS;
                    // Long hidden states stay current on both paths. Once the
                    // short mirrors become stale, keep using the long path.
                    if (useFast && !TryPackWide(xQ, xS, 52))
                        useFast = useAvx2 = useNeon = false;
                    if (useFast)
                    {
                        GemvQ24(xS, inSt, pWih0S, pBih0, u, H3, model.Wih0PackedWidth, model.BatchInput);
                        GemvQ24(h0S, hSt, pWhh0S, pBhh0, v, H3, model.Whh0PackedWidth, true);
                        for (int i = 0; i < H; i++)
                        {
                            long r = Lut12(u[i] + v[i], ref sig12Ref);
                            long z = Lut12(u[i + H] + v[i + H], ref sig12Ref);
                            long g = Lut12(u[i + 2 * H] + ((r * v[i + 2 * H]) >> 12), ref tan12Ref);
                            long nh = (z * h0[i] + (Q - z) * g + 2048L) >> 12;
                            h0[i] = nh;
                            h0S[i] = (short)nh;
                        }
                        ht = h0;
                        htS = h0S;
                        if (layers == 2)
                        {
                            GemvQ24(h0S, hSt, pWih1S, pBih1, u, H3, model.Wih1PackedWidth, true);
                            GemvQ24(h1S, hSt, pWhh1S, pBhh1, v, H3, model.Whh1PackedWidth, true);
                            for (int i = 0; i < H; i++)
                            {
                                long r = Lut12(u[i] + v[i], ref sig12Ref);
                                long z = Lut12(u[i + H] + v[i + H], ref sig12Ref);
                                long g = Lut12(u[i + 2 * H] + ((r * v[i + 2 * H]) >> 12), ref tan12Ref);
                                long nh = (z * h1[i] + (Q - z) * g + 2048L) >> 12;
                                h1[i] = nh;
                                h1S[i] = (short)nh;
                            }
                            ht = h1;
                            htS = h1S;
                        }
                        if (useAvx2) GemvI16Hidden(htS, hSt, pWbS, pBb, &bo, 1, shiftQ12: true);
                        else GemvI16HiddenNeon(htS, hSt, pWbS, pBb, &bo, 1, shiftQ12: true);
                    }
                    else
                    {
                        GruStepFallback(xQ, 52, h0, model.Wih0, model.Whh0, model.Bih0, model.Bhh0, u, v, H, ref sig12Ref, ref tan12Ref);
                        ht = h0; htS = h0S;
                        if (layers == 2)
                        {
                            GruStepFallback(h0, H, h1, model.Wih1, model.Whh1, model.Bih1, model.Bhh1, u, v, H, ref sig12Ref, ref tan12Ref);
                            ht = h1; htS = h1S;
                        }
                        LinearQ12Fallback(ht, H, model.Wb, model.Bb, &bo, 1);
                    }

                    long pB1 = Sigmoid20Q10(bo >> 2, ref sig20Ref);
                    long fB1 = 1L + ((pB1 * (Total - 2L)) >> 20);
                    long fB0 = Total - fB1;

                    long dx = 0L, dy = 0L;
                    bool both;
                    if (!decode)
                    {
                        dx = j > 0 ? (long)gx[j] - pxCur : gx[0];
                        dy = j > 0 ? (long)gy[j] - pyCur : gy[0];
                        both = dx == 0L && dy == 0L;
                        evLo[ne] = (uint)(both ? fB0 : 0L);
                        evFr[ne] = (uint)(both ? fB1 : fB0);
                        evEw[ne] = 0;
                        ne++;
                    }
                    else
                    {
                        long slot = (long)(ans & MaskU);
                        both = slot >= fB0;
                        ans = both ? RansPop(ans, fB0, fB1, buf, ref p) : RansPop(ans, 0L, fB0, buf, ref p);
                    }

                    if (!both)
                    {
                        // X axis
                        if (useAvx2) GemvI16Hidden(htS, hSt, pWxS, pBx, ox, outD, shiftQ12: true);
                        else if (useNeon) GemvI16HiddenNeon(htS, hSt, pWxS, pBx, ox, outD, shiftQ12: true);
                        else LinearQ12Fallback(ht, H, model.Wx, model.Bx, ox, outD);
                        PrepMergedGates(ox, vexR, dxh[0], false, gcdf, nbx, ref exp20Ref);
                        PrepDmlParams(ox, vexR, scxC, logScxC, K, wk, muQ12, invsQ12, ref exp20Ref);
                        long xFg0 = gcdf[1], xFg1 = gcdf[2] - gcdf[1], xFg2 = gcdf[3] - gcdf[2], xFg3 = gcdf[4] - gcdf[3];
                        long xI0 = whx - vexR, xI2 = dxh[0] - (vexR - whx);
                        bool xAct0 = xFg0 > 0L && xI0 >= 0L && xI0 < wsx;
                        bool xAct1 = vexR != 0L && xFg1 > 0L;
                        bool xAct2 = dxh[0] != 0L && dxh[0] != vexR && xFg2 > 0L && xI2 >= 0L && xI2 < wsx;

                        if (!decode)
                        {
                            long b = dx - (vexR - whx);
                            if (b >= 0L && b < wsx)
                            {
                                long loC = TotalCdfAt(b, vexR, whx, nbx, dsx, xFg0, xFg1, xFg2, xFg3, xI0, xI2, xAct0, xAct1, xAct2, wk, muQ12, invsQ12, K, ref sig20Ref);
                                long hiC = TotalCdfAt(b + 1L, vexR, whx, nbx, dsx, xFg0, xFg1, xFg2, xFg3, xI0, xI2, xAct0, xAct1, xAct2, wk, muQ12, invsQ12, K, ref sig20Ref);
                                evLo[ne] = (uint)loC; evFr[ne] = (uint)(hiC - loC); evEw[ne] = 0; ne++;
                            }
                            else
                            {
                                long loC = TotalCdfAt(wsx, vexR, whx, nbx, dsx, xFg0, xFg1, xFg2, xFg3, xI0, xI2, xAct0, xAct1, xAct2, wk, muQ12, invsQ12, K, ref sig20Ref);
                                uint zz = dx >= 0L ? (uint)(dx << 1) : (uint)((-dx << 1) - 1L);
                                evLo[ne] = (uint)loC; evFr[ne] = (uint)(Total - loC); evEw[ne] = 32; evEv[ne] = zz; ne++;
                            }
                        }
                        else
                        {
                            dx = DecodeAxis(ref ans, buf, ref p, whx, vexR, nbx, dsx,
                                xFg0, xFg1, xFg2, xFg3, xI0, xI2, xAct0, xAct1, xAct2,
                                wk, muQ12, invsQ12, K, ref sig20Ref);
                        }

                        // Y axis conditioned on decoded dx
                        double dPx = dx * invScx;
                        double exN = (dx - vex) * invScx;
                        double dx1f = dxh[0];
                        double parR = Math.Abs(dx1f) >= 1.0 ? Math.Max(-2.0, Math.Min(3.0, dx / dx1f)) : 1.0;
                        const double halfQ = 0.5 * Q;
                        yIn[H + 0] = (long)Math.Round(SlogF(dPx) * halfQ);
                        yIn[H + 1] = (long)Math.Round(SlogF(exN) * halfQ);
                        yIn[H + 2] = dx == 0L ? Q : 0L;
                        yIn[H + 3] = dx == vexR ? Q : 0L;
                        yIn[H + 4] = (long)Math.Round(Math.Max(-2.0, Math.Min(2.0, parR - 1.0)) * Q);
                        yIn[H + 5] = (long)Math.Round(SlogF(dyh[0] * parR * invScy) * halfQ);
                        yIn[H + 6] = (long)Math.Round(Math.Max(-2.0, Math.Min(2.0, (px1 + dPx - 256.0) / 256.0)) * Q);
                        if (useFast && TryPackWide(yIn + H, yInS + H, 7))
                        {
                            new Span<short>(htS, H).CopyTo(new Span<short>(yInS, H));
                            GemvQ24(yInS, ySt, pWy0S, pBy0, yh, H, model.Wy0PackedWidth, model.BatchYInput);
                            // GELU table inputs are clamped to [-12,12], so
                            // |gv| <= 12*Q. A negative difference on either
                            // side sets the sign bit without a per-lane branch.
                            int limit = model.YOutputLimit, overflow = 0;
                            for (int i = 0; i < H; i++)
                            {
                                int gv = Lut12(yh[i], ref gelu12Ref);
                                yh[i] = gv;
                                overflow |= (limit - gv) | (limit + gv);
                                yhS[i] = unchecked((short)gv);
                            }
                            if (overflow >= 0)
                            {
                                if (useAvx2) GemvI16Hidden(yhS, hSt, pWy2S, pBy2, oy, outD, shiftQ12: true);
                                else GemvI16HiddenNeon(yhS, hSt, pWy2S, pBy2, oy, outD, shiftQ12: true);
                            }
                            else LinearQ12Fallback(yh, H, model.Wy2, model.By2, oy, outD);
                        }
                        else
                        {
                            for (int i = 0; i < H; i++) yIn[i] = ht[i];
                            for (int i = 0; i < H; i++) yh[i] = model.By0[i] * Q;
                            fixed (int* pWy0 = model.Wy0)
                            {
                                for (int k = 0; k < H + 7; k++)
                                    if (yIn[k] != 0L) SaxpyRow(yh, (int)yIn[k], pWy0 + k * H, H);
                            }
                            for (int i = 0; i < H; i++) yh[i] = Lut12(yh[i], ref gelu12Ref);
                            LinearQ12Fallback(yh, H, model.Wy2, model.By2, oy, outD);
                        }

                        bool forbidY0 = dx == 0L;
                        PrepMergedGates(oy, veyR, dyh[0], forbidY0, gcdf, nby, ref exp20Ref);
                        PrepDmlParams(oy, veyR, scyC, logScyC, K, wk, muQ12, invsQ12, ref exp20Ref);
                        long yFg0 = gcdf[1], yFg1 = gcdf[2] - gcdf[1], yFg2 = gcdf[3] - gcdf[2], yFg3 = gcdf[4] - gcdf[3];
                        long yI0 = why - veyR, yI2 = dyh[0] - (veyR - why);
                        bool yAct0 = !forbidY0 && yFg0 > 0L && yI0 >= 0L && yI0 < wsy;
                        bool yAct1 = veyR != 0L && yFg1 > 0L;
                        bool yAct2 = dyh[0] != 0L && dyh[0] != veyR && yFg2 > 0L && yI2 >= 0L && yI2 < wsy;

                        if (!decode)
                        {
                            long b = dy - (veyR - why);
                            if (b >= 0L && b < wsy)
                            {
                                long loC = TotalCdfAt(b, veyR, why, nby, dsy, yFg0, yFg1, yFg2, yFg3, yI0, yI2, yAct0, yAct1, yAct2, wk, muQ12, invsQ12, K, ref sig20Ref);
                                long hiC = TotalCdfAt(b + 1L, veyR, why, nby, dsy, yFg0, yFg1, yFg2, yFg3, yI0, yI2, yAct0, yAct1, yAct2, wk, muQ12, invsQ12, K, ref sig20Ref);
                                evLo[ne] = (uint)loC; evFr[ne] = (uint)(hiC - loC); evEw[ne] = 0; ne++;
                            }
                            else
                            {
                                long loC = TotalCdfAt(wsy, veyR, why, nby, dsy, yFg0, yFg1, yFg2, yFg3, yI0, yI2, yAct0, yAct1, yAct2, wk, muQ12, invsQ12, K, ref sig20Ref);
                                uint zz = dy >= 0L ? (uint)(dy << 1) : (uint)((-dy << 1) - 1L);
                                evLo[ne] = (uint)loC; evFr[ne] = (uint)(Total - loC); evEw[ne] = 32; evEv[ne] = zz; ne++;
                            }
                        }
                        else
                        {
                            dy = DecodeAxis(ref ans, buf, ref p, why, veyR, nby, dsy,
                                yFg0, yFg1, yFg2, yFg3, yI0, yI2, yAct0, yAct1, yAct2,
                                wk, muQ12, invsQ12, K, ref sig20Ref);
                        }
                    }

                    if (decode)
                    {
                        gx[j] = (int)(pxCur + dx);
                        gy[j] = (int)(pyCur + dy);
                    }
                    pxCur += dx;
                    pyCur += dy;
                    if (j > 0)
                    {
                        dxh[1] = dxh[0]; dxh[0] = dx;
                        dyh[1] = dyh[0]; dyh[0] = dy;
                    }
                }

                if (decode)
                {
                    if (ans != RansL || p != buf.Length)
                        throw new InvalidDataException($"RPF9 motion rANS final state mismatch (ans=0x{ans:X}, pos={p}/{buf.Length}).");
                    return p;
                }

                p = buf.Length;
                ans = RansL;
                const ulong escLim = (RansL >> 16) << 8;
                for (int i = ne - 1; i >= 0; i--)
                {
                    if (evEw[i] == 32)
                    {
                        uint ev = evEv[i];
                        for (int sh = 16; sh >= 0; sh -= 16)
                        {
                            ulong val = (ev >> sh) & 0xFFFFUL;
                            while (ans >= escLim) { buf[--p] = (byte)ans; ans >>= 8; }
                            ans = (ans << 16) | val;
                        }
                    }
                    ans = RansPush(ans, evLo[i], evFr[i], buf, ref p);
                }
                for (int k = 0; k < 5; k++) { buf[--p] = (byte)ans; ans >>= 8; }
                return p;
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(mss);
            ArrayPool<int>.Shared.Return(mst);
            if (cap > 0)
            {
                ArrayPool<uint>.Shared.Return(evLo);
                ArrayPool<uint>.Shared.Return(evFr);
                ArrayPool<byte>.Shared.Return(evEw);
                ArrayPool<uint>.Shared.Return(evEv);
            }
        }
    }
}
