using System.Buffers.Binary;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace BeatmapEnc.Replay;

/// <summary>
/// Quantized Q12 integer weights for the RPF9 frame-level joint motion GRU.
/// Supports both <c>M9I8</c> (<c>H &lt; 256</c>) and <c>M9I9</c> (<c>H &gt;= 256</c>) Brotli payloads.
/// Default instance loads the embedded 27.1 KiB <c>h64_L1_K4</c> model.
/// </summary>
public sealed class ReplayModel
{
    public const int Q = 4096;
    public const int InDim = 52;

    // Exact deterministic integer lookup tables shared by encoder & decoder.
    internal static readonly int[] Sig12Lut = BuildSig12();
    internal static readonly int[] Tan12Lut = BuildTan12();
    internal static readonly int[] Gelu12Lut = BuildGelu12();
    internal static readonly int[] Exp20Lut = BuildExp20();
    internal static readonly int[] Sig20Lut = BuildSig20();

    private static readonly Lazy<ReplayModel> LazyDefault = new(LoadEmbeddedDefault);

    public static ReplayModel Default => LazyDefault.Value;

    public int Hidden { get; }
    public int Layers { get; }
    public int Components { get; }
    public int OutDim => 3 + 3 * Components;
    public int PackedByteSize { get; }

    /// <summary>
    /// True when all weights fit in <see cref="short"/> and safe 16-lane AVX2 VPMADDWD accumulation
    /// into <see cref="int"/> (with <see cref="long"/> outer reduction) is provably overflow-free.
    /// </summary>
    internal bool UseInt16FastPath { get; }
    internal bool BatchInput { get; }
    internal bool BatchYInput { get; }
    internal int YOutputLimit { get; }

    // Both unrolled kernels sum eight signed products per int32 lane
    // before widening. Bound the absolute sum even for -32768 weights.
    internal static int BatchLimit(ReadOnlySpan<short> weights)
    {
        int peak = 1;
        foreach (short w in weights) peak = Math.Max(peak, Math.Abs((int)w));
        return Math.Min(short.MaxValue, int.MaxValue / (8 * peak));
    }

    // Wy2 sees GELU outputs, which can be much larger than hidden state.
    // Bound the actual lanes of both hidden kernels, including short rows.
    // Any tail widens after a single pair, so the same bound covers it.
    internal static int OutputLimit(ReadOnlySpan<short> weights, int stride)
    {
        int peak = 1;
        Span<int> avx = stackalloc int[8];
        Span<int> neon = stackalloc int[4];
        for (int r = 0; r < weights.Length; r += stride)
        {
            for (int k = 0; k < stride; k++)
            {
                if ((k & 63) == 0) avx.Clear();
                if ((k & 31) == 0) neon.Clear();
                int w = Math.Abs((int)weights[r + k]);
                peak = Math.Max(peak, avx[(k & 15) >> 1] += w);
                peak = Math.Max(peak, neon[k & 3] += w);
            }
        }
        return Math.Min(short.MaxValue, int.MaxValue / peak);
    }

    internal int InStride16 { get; }
    internal int HStride16 { get; }
    internal int YInStride16 { get; }

    // Nonzero packed widths identify 32-row tiles in the corresponding I16
    // arrays. Other I16 matrices remain row-major [out, inPad16].
    internal int Wih0PackedWidth { get; }
    internal int Whh0PackedWidth { get; }
    internal int Wih1PackedWidth { get; }
    internal int Whh1PackedWidth { get; }
    internal int Wy0PackedWidth { get; }

    internal static int PackRows(int[] transposed, short[] weights, int rows, int cols, int inputLimit)
    {
        if (weights.Length == 0 || rows % 32 != 0 || !(Avx2.IsSupported || AdvSimd.Arm64.IsSupported))
            return 0;

        // Bound every partial dot product, including the -32768 case. Bias
        // is added only after sign extension. Check before changing any row.
        int stride = (cols + 15) & ~15;
        for (int r = 0; r < rows; r++)
        {
            int sum = 0;
            foreach (short w in weights.AsSpan(r * stride, cols)) sum += Math.Abs((int)w);
            if (sum > int.MaxValue / inputLimit) return 0;
        }

        // AVX2 consumes a pair of inputs per lane, NEON consumes one.
        // Read the scalar copy so we can reuse the I16 storage in place.
        int step = Avx2.IsSupported ? 2 : 1;
        int width = (cols + step - 1) & -step;
        int pos = 0;
        for (int r = 0; r < rows; r += 32)
        for (int c = 0; c < width; c += step)
        for (int i = r; i < r + 32; i++)
        {
            weights[pos++] = (short)transposed[c * rows + i];
            if (step == 2)
                weights[pos++] = c + 1 < cols ? (short)transposed[(c + 1) * rows + i] : (short)0;
        }
        return width;
    }

    internal readonly short[] Wih0I16;
    internal readonly short[] Whh0I16;
    internal readonly short[] Wih1I16;
    internal readonly short[] Whh1I16;
    internal readonly short[] WbI16;
    internal readonly short[] WxI16;
    internal readonly short[] Wy0I16;
    internal readonly short[] Wy2I16;

    // Transposed [in * outCols + out] int32 weights (fallback for extreme custom weights or non-AVX2).
    internal readonly int[] Wih0;
    internal readonly int[] Whh0;
    internal readonly long[] Bih0;
    internal readonly long[] Bhh0;

    internal readonly int[] Wih1;
    internal readonly int[] Whh1;
    internal readonly long[] Bih1;
    internal readonly long[] Bhh1;

    internal readonly int[] Wb;
    internal readonly long[] Bb;
    internal readonly int[] Wx;
    internal readonly long[] Bx;
    internal readonly int[] Wy0;
    internal readonly long[] By0;
    internal readonly int[] Wy2;
    internal readonly long[] By2;

    private ReplayModel(
        int h, int layers, int k, int packedSize, bool useI16,
        int[] wih0, int[] whh0, long[] bih0, long[] bhh0,
        int[] wih1, int[] whh1, long[] bih1, long[] bhh1,
        int[] wb, long[] bb, int[] wx, long[] bx,
        int[] wy0, long[] by0, int[] wy2, long[] by2,
        short[] wih0S, short[] whh0S, short[] wih1S, short[] whh1S,
        short[] wbS, short[] wxS, short[] wy0S, short[] wy2S)
    {
        Hidden = h;
        Layers = layers;
        Components = k;
        PackedByteSize = packedSize;
        UseInt16FastPath = useI16;
        BatchInput = useI16 && BatchLimit(wih0S) >= 16384;
        BatchYInput = useI16 && BatchLimit(wy0S) >= 16384;
        InStride16 = (InDim + 15) & ~15;
        HStride16 = (h + 15) & ~15;
        YOutputLimit = OutputLimit(wy2S, HStride16);
        YInStride16 = (h + 7 + 15) & ~15;

        Wih0 = wih0; Whh0 = whh0; Bih0 = bih0; Bhh0 = bhh0;
        Wih1 = wih1; Whh1 = whh1; Bih1 = bih1; Bhh1 = bhh1;
        Wb = wb; Bb = bb; Wx = wx; Bx = bx;
        Wy0 = wy0; By0 = by0; Wy2 = wy2; By2 = by2;

        Wih0PackedWidth = PackRows(wih0, wih0S, 3 * h, InDim, 16384);
        Whh0PackedWidth = PackRows(whh0, whh0S, 3 * h, h, Q);
        Wih1PackedWidth = PackRows(wih1, wih1S, 3 * h, h, Q);
        Whh1PackedWidth = PackRows(whh1, whh1S, 3 * h, h, Q);
        Wy0PackedWidth = PackRows(wy0, wy0S, h, h + 7, 16384);

        Wih0I16 = wih0S; Whh0I16 = whh0S;
        Wih1I16 = wih1S; Whh1I16 = whh1S;
        WbI16 = wbS; WxI16 = wxS; Wy0I16 = wy0S; Wy2I16 = wy2S;
    }

    private static ReplayModel LoadEmbeddedDefault()
    {
        var asm = typeof(ReplayModel).Assembly;
        using Stream? s = asm.GetManifestResourceStream("BeatmapEnc.rpf9_jxy_h64_L1_K4.br")
            ?? throw new InvalidOperationException("Embedded resource BeatmapEnc.rpf9_jxy_h64_L1_K4.br not found.");
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return Load(ms.ToArray());
    }

    public static ReplayModel LoadFromFile(string path) => Load(File.ReadAllBytes(path));

    public static ReplayModel Load(ReadOnlySpan<byte> brotliPacked)
    {
        byte[] data = Rpf9Brotli.Decompress(brotliPacked, 64 * 1024 * 1024);
        if (data.Length < 9)
            throw new InvalidDataException("RPF9 model header too short.");

        int inDim, h, layers, k, pos;
        if (data.AsSpan(0, 4).SequenceEqual("M9I8"u8))
        {
            inDim = data[4];
            h = data[5];
            layers = data[6];
            k = data[7];
            pos = 8;
        }
        else if (data.AsSpan(0, 4).SequenceEqual("M9I9"u8))
        {
            inDim = data[4];
            h = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(5, 2));
            layers = data[7];
            k = data[8];
            pos = 9;
        }
        else
        {
            throw new InvalidDataException("Unknown RPF9 model magic (expected M9I8 or M9I9).");
        }

        if (inDim != InDim || h is < 1 or > 1024 || layers is not (1 or 2) || k is < 1 or > 16)
            throw new InvalidDataException($"Unsupported RPF9 model config: in={inDim}, H={h}, L={layers}, K={k}.");

        bool allFitI16 = true;
        (int[] ColMajor, short[] RowMajor16) ReadMat(int rows, int cols)
        {
            long need = (long)rows * 2 + (long)rows * cols;
            if (pos + need > data.Length)
                throw new InvalidDataException("Truncated RPF9 model matrix.");
            double[] scales = new double[rows];
            for (int r = 0; r < rows; r++)
            {
                scales[r] = (double)BinaryPrimitives.ReadHalfLittleEndian(data.AsSpan(pos, 2));
                pos += 2;
            }
            int colsPad = (cols + 15) & ~15;
            int[] dstT = new int[cols * rows];
            short[] dstR = new short[rows * colsPad];
            for (int r = 0; r < rows; r++)
            {
                double scQ = scales[r] * Q;
                int rOff = r * colsPad;
                for (int c = 0; c < cols; c++)
                {
                    sbyte q = unchecked((sbyte)data[pos++]);
                    long w = (long)Math.Round(q * scQ);
                    int wi = checked((int)w);
                    dstT[c * rows + r] = wi;
                    if (wi >= short.MinValue && wi <= short.MaxValue)
                        dstR[rOff + c] = (short)wi;
                    else
                        allFitI16 = false;
                }
            }
            return (dstT, dstR);
        }

        long[] ReadVec(int len)
        {
            if (pos + (long)len * 2 > data.Length)
                throw new InvalidDataException("Truncated RPF9 model bias vector.");
            long[] v = new long[len];
            for (int i = 0; i < len; i++)
            {
                double val = (double)BinaryPrimitives.ReadHalfLittleEndian(data.AsSpan(pos, 2));
                pos += 2;
                v[i] = (long)Math.Round(val * Q);
            }
            return v;
        }

        int outD = 3 + 3 * k;
        var (wih0, wih0S) = ReadMat(3 * h, inDim);
        var (whh0, whh0S) = ReadMat(3 * h, h);
        long[] bih0 = ReadVec(3 * h);
        long[] bhh0 = ReadVec(3 * h);

        int[] wih1 = [], whh1 = [];
        short[] wih1S = [], whh1S = [];
        long[] bih1 = [], bhh1 = [];
        if (layers == 2)
        {
            (wih1, wih1S) = ReadMat(3 * h, h);
            (whh1, whh1S) = ReadMat(3 * h, h);
            bih1 = ReadVec(3 * h);
            bhh1 = ReadVec(3 * h);
        }

        var (wb, wbS) = ReadMat(1, h);
        long[] bb = ReadVec(1);
        var (wx, wxS) = ReadMat(outD, h);
        long[] bx = ReadVec(outD);
        var (wy0, wy0S) = ReadMat(h, h + 7);
        long[] by0 = ReadVec(h);
        var (wy2, wy2S) = ReadMat(outD, h);
        long[] by2 = ReadVec(outD);

        if (pos != data.Length)
            throw new InvalidDataException($"RPF9 model trailing bytes: consumed {pos} of {data.Length}.");

        // Keep safe bound: with |x_q|,|y_in| <= 16384 and |w| <= 32768, each VPMADDWD lane (pair of 2 products)
        // is bounded by 2 * 16384 * 32768 = 1.07e9 < int.MaxValue (2.14e9), so widening every chunk to long
        // (and 4 chunks for hidden h where |h| <= 4096) is 100% overflow-free.
        return new ReplayModel(
            h, layers, k, brotliPacked.Length, allFitI16,
            wih0, whh0, bih0, bhh0,
            wih1, whh1, bih1, bhh1,
            wb, bb, wx, bx, wy0, by0, wy2, by2,
            allFitI16 ? wih0S : [], allFitI16 ? whh0S : [],
            allFitI16 ? wih1S : [], allFitI16 ? whh1S : [],
            allFitI16 ? wbS : [], allFitI16 ? wxS : [],
            allFitI16 ? wy0S : [], allFitI16 ? wy2S : []);
    }

    private static int[] BuildSig12()
    {
        int[] t = new int[24577];
        for (int i = 0; i < t.Length; i++)
        {
            double z = (i - 12288) / 1024.0;
            t[i] = (int)Math.Round(Q / (1.0 + DetMath.Exp(-z)));
        }
        return t;
    }

    private static int[] BuildTan12()
    {
        int[] t = new int[24577];
        for (int i = 0; i < t.Length; i++)
        {
            double z = (i - 12288) / 1024.0;
            t[i] = (int)Math.Round(Q * DetMath.Tanh(z));
        }
        return t;
    }

    private static int[] BuildGelu12()
    {
        const double invSqrt2 = 0.70710678118654752440;
        int[] t = new int[24577];
        for (int i = 0; i < t.Length; i++)
        {
            double z = (i - 12288) / 1024.0;
            double g = 0.5 * z * (1.0 + ErfApprox(z * invSqrt2));
            t[i] = (int)Math.Round(Q * g);
        }
        return t;
    }

    private static int[] BuildExp20()
    {
        int[] t = new int[16385];
        for (int i = 0; i < t.Length; i++)
        {
            double z = (i - 16384) / 1024.0;
            t[i] = (int)Math.Round((1 << 20) * DetMath.Exp(z));
        }
        return t;
    }

    private static int[] BuildSig20()
    {
        int[] t = new int[32769];
        for (int i = 0; i < t.Length; i++)
        {
            double z = (i - 16384) / 1024.0;
            t[i] = (int)Math.Round((1 << 20) / (1.0 + DetMath.Exp(-z)));
        }
        return t;
    }

    private static double ErfApprox(double x)
    {
        double sign = x < 0 ? -1.0 : 1.0;
        double ax = Math.Abs(x);
        double t = 1.0 / (1.0 + 0.3275911 * ax);
        double y = 1.0 - (((((1.061405429 * t - 1.453152027) * t) + 1.421413741) * t - 0.284496736) * t + 0.254829592) * t * DetMath.Exp(-ax * ax);
        return sign * y;
    }
}
