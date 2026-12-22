using System.Runtime.CompilerServices;

namespace BeatmapEnc;

/// <summary>
/// Pure IEEE-754 basic-arithmetic (<c>+ - * /</c> and integer bit operations) math routines
/// with zero platform <c>libm</c> calls (<c>Math.Exp</c>, <c>Math.Log</c>, <c>Math.Tanh</c>).
/// RyuJIT does not contract standard operators into FMA, so results are bit-for-bit identical
/// across Windows/Linux/macOS on both x64 and ARM64 (accurate to &lt; 1e-11, fast table reduction).
/// </summary>
internal static class DetMath
{
    public static double Log2(double x) => LogExact(x) * InvLn2;

    // Reduce to [-pi/4, pi/4]. Split pi/2 keeps the residual near odd
    // quadrants accurate even for long sliders. Encoder phases are bounded.
    public static (double Sin, double Cos) SinCos(double x)
    {
        if (!double.IsFinite(x)) return (double.NaN, double.NaN);
        if (Math.Abs(x) > 1048576) x %= 2 * Math.PI;
        int n = (int)Math.Round(x * (2 / Math.PI));
        double r = (x - n * 1.57079632673412561417) - n * 6.07710050650619224932e-11;
        double z = -r * r;
        double s = 1.0 / 355687428096000.0;
        double c = 1.0 / 20922789888000.0;
        s = s * z + 1.0 / 1307674368000.0;
        c = c * z + 1.0 / 87178291200.0;
        s = s * z + 1.0 / 6227020800.0;
        c = c * z + 1.0 / 479001600.0;
        s = s * z + 1.0 / 39916800.0;
        c = c * z + 1.0 / 3628800.0;
        s = s * z + 1.0 / 362880.0;
        c = c * z + 1.0 / 40320.0;
        s = s * z + 1.0 / 5040.0;
        c = c * z + 1.0 / 720.0;
        s = s * z + 1.0 / 120.0;
        c = c * z + 1.0 / 24.0;
        s = r + r * z * (s * z + 1.0 / 6.0);
        c = 1 + z * (c * z + 0.5);
        return (n & 3) switch
        {
            0 => (s, c),
            1 => (c, -s),
            2 => (-s, -c),
            _ => (-c, s)
        };
    }

    public static double Sin(double x) => SinCos(x).Sin;
    public static double Tan(double x)
    {
        var (s, c) = SinCos(x);
        return s / c;
    }

    // Finite geometry and circular means. Two half-angle reductions
    // bound the alternating series argument by tan(pi/16).
    public static double Atan2(double y, double x)
    {
        double a = Math.Abs(x), b = Math.Abs(y);
        if (b == 0) return Math.CopySign(double.IsNegative(x) ? Math.PI : 0, y);
        double t = a < b ? a / b : b / a;
        t /= 1 + Math.Sqrt(1 + t * t);
        t /= 1 + Math.Sqrt(1 + t * t);
        double z = -t * t;
        double p = 1.0 / 23;
        for (int i = 21; i >= 1; i -= 2)
            p = p * z + 1.0 / i;
        double angle = 4 * t * p;
        if (a < b) angle = Math.PI / 2 - angle;
        if (x < 0) angle = Math.PI - angle;
        return Math.CopySign(angle, y);
    }

    private const double Ln2 = 6.93147180559945309417e-01;     // 0x3FE62E42FEFA39EF
    private const double Ln2Hi = 6.93147180369123816490e-01;   // 0x3FE62E42FEE00000
    private const double Ln2Lo = 1.90821492927058770002e-10;   // 0x3DEA39EF35793C76
    private const double InvLn2 = 1.44269504088896338700e+00;  // 0x3FF71547652B82FE
    private const double InvLn2x32 = InvLn2 * 32.0;
    private const double Ln2Over32Hi = Ln2Hi / 32.0;
    private const double Ln2Over32Lo = Ln2Lo / 32.0;
    private const double Sqrt2 = 1.41421356237309504880e+00;

    // Tiny static tables initialized deterministically via high-precision pure IEEE-754 series (no libm!).
    private static readonly double[] ExpFrac32 = BuildExpFrac32();
    private static readonly double[] LogInvC64;
    private static readonly double[] LogC64;

    static DetMath() => LogInvC64 = BuildLogInvC64(out LogC64);

    private static double[] BuildExpFrac32()
    {
        var t = new double[32];
        for (int i = 0; i < 32; i++)
            t[i] = ExpExact(i * (Ln2 / 32.0));
        return t;
    }

    private static double[] BuildLogInvC64(out double[] lnC)
    {
        var inv = new double[64];
        lnC = new double[64];
        for (int i = 0; i < 64; i++)
        {
            double c = 1.0 + (i + 0.5) / 64.0;
            inv[i] = 1.0 / c;
            lnC[i] = LogExact(c);
        }
        return inv;
    }

    /// <summary>Fast deterministic <c>exp(x)</c> via 32-entry table reduction + degree-4 Taylor (zero libm, err &lt; 1e-11).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double Exp(double x)
    {
        if (double.IsNaN(x)) return x;
        if (x > 709.78271289338397) return double.PositiveInfinity;
        if (x < -745.13321910194122) return 0.0;

        int n = (int)Math.Round(x * InvLn2x32);
        int k = n >> 5;
        int idx = n & 31;
        double dn = n;
        double r = (x - dn * Ln2Over32Hi) - dn * Ln2Over32Lo;

        // |r| <= ln(2)/64 = 0.01083 -> r^5 / 120 < 1.3e-12; 4 multiplies, no division.
        double p = (((1.0 / 24.0) * r + (1.0 / 6.0)) * r + 0.5) * r + 1.0;
        p = (p * r + 1.0) * ExpFrac32[idx];

        if (k >= -1022 && k <= 1023)
            return p * BitConverter.Int64BitsToDouble(((long)k + 1023L) << 52);

        if (k < -1022)
        {
            p *= BitConverter.Int64BitsToDouble((-1022L + 1023L) << 52);
            int k2 = k + 1022;
            if (k2 < -1022) return 0.0;
            return p * BitConverter.Int64BitsToDouble(((long)k2 + 1023L) << 52);
        }
        p *= BitConverter.Int64BitsToDouble((1023L + 1023L) << 52);
        return p * BitConverter.Int64BitsToDouble(((long)(k - 1023) + 1023L) << 52);
    }

    /// <summary>Fast deterministic <c>log(x)</c> via 64-entry reciprocal table + degree-4 Taylor (zero libm, zero division, err &lt; 1e-11).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double Log(double x)
    {
        if (double.IsNaN(x) || x < 0.0) return double.NaN;
        if (x == 1.0) return 0.0;
        if (x == 0.0) return double.NegativeInfinity;
        if (double.IsPositiveInfinity(x)) return x;

        long bits = BitConverter.DoubleToInt64Bits(x);
        int e = (int)((bits >> 52) & 0x7FFL) - 1023;
        if (e == -1023)
        {
            x *= 4503599627370496.0;
            bits = BitConverter.DoubleToInt64Bits(x);
            e = (int)((bits >> 52) & 0x7FFL) - 1023 - 52;
        }
        int idx = (int)((bits >> 46) & 63L);
        double m = BitConverter.Int64BitsToDouble((bits & 0x000FFFFFFFFFFFFFL) | 0x3FF0000000000000L);
        double r = m * LogInvC64[idx] - 1.0;

        // |r| <= 1/128 = 0.0078125 -> r^5 / 5 < 6e-12; 4 multiplies, no division!
        double poly = ((((-0.25) * r + (1.0 / 3.0)) * r - 0.5) * r + 1.0) * r;
        double de = e;
        return (poly + LogC64[idx] + de * Ln2Lo) + de * Ln2Hi;
    }

    /// <summary>Deterministic <c>tanh(x)</c> built purely on <see cref="ExpExact"/> (used only at LUT init).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double Tanh(double x)
    {
        if (double.IsNaN(x)) return x;
        double ax = Math.Abs(x);
        if (ax >= 20.0) return x > 0.0 ? 1.0 : -1.0;
        if (ax < 1e-4)
        {
            double x2 = x * x;
            return x * (1.0 - x2 / 3.0);
        }
        double e2 = ExpExact(-2.0 * ax);
        double r = (1.0 - e2) / (1.0 + e2);
        return x >= 0.0 ? r : -r;
    }

    internal static double ExpExact(double x)
    {
        if (double.IsNaN(x)) return x;
        if (x > 709.78271289338397) return double.PositiveInfinity;
        if (x < -745.13321910194122) return 0.0;

        int k = (int)Math.Round(x * InvLn2);
        double dk = k;
        double r = (x - dk * Ln2Hi) - dk * Ln2Lo;
        double p = 1.0 / 6227020800.0;
        p = p * r + 1.0 / 479001600.0;
        p = p * r + 1.0 / 39916800.0;
        p = p * r + 1.0 / 3628800.0;
        p = p * r + 1.0 / 362880.0;
        p = p * r + 1.0 / 40320.0;
        p = p * r + 1.0 / 5040.0;
        p = p * r + 1.0 / 720.0;
        p = p * r + 1.0 / 120.0;
        p = p * r + 1.0 / 24.0;
        p = p * r + 1.0 / 6.0;
        p = p * r + 0.5;
        p = p * r + 1.0;
        p = p * r + 1.0;

        if (k >= -1022 && k <= 1023)
            return p * BitConverter.Int64BitsToDouble(((long)k + 1023L) << 52);
        if (k < -1022)
        {
            p *= BitConverter.Int64BitsToDouble((-1022L + 1023L) << 52);
            int k2 = k + 1022;
            return k2 < -1022 ? 0.0 : p * BitConverter.Int64BitsToDouble(((long)k2 + 1023L) << 52);
        }
        p *= BitConverter.Int64BitsToDouble((1023L + 1023L) << 52);
        return p * BitConverter.Int64BitsToDouble(((long)(k - 1023) + 1023L) << 52);
    }

    internal static double LogExact(double x)
    {
        if (double.IsNaN(x) || x < 0.0) return double.NaN;
        if (x == 1.0) return 0.0;
        if (x == 0.0) return double.NegativeInfinity;
        if (double.IsPositiveInfinity(x)) return x;

        long bits = BitConverter.DoubleToInt64Bits(x);
        int e = (int)((bits >> 52) & 0x7FFL) - 1023;
        if (e == -1023)
        {
            x *= 4503599627370496.0;
            bits = BitConverter.DoubleToInt64Bits(x);
            e = (int)((bits >> 52) & 0x7FFL) - 1023 - 52;
        }
        double m = BitConverter.Int64BitsToDouble((bits & 0x000FFFFFFFFFFFFFL) | 0x3FF0000000000000L);
        if (m > Sqrt2) { m *= 0.5; e++; }
        double t = (m - 1.0) / (m + 1.0);
        double t2 = t * t;
        double s = 1.0 / 17.0;
        s = s * t2 + 1.0 / 15.0;
        s = s * t2 + 1.0 / 13.0;
        s = s * t2 + 1.0 / 11.0;
        s = s * t2 + 1.0 / 9.0;
        s = s * t2 + 1.0 / 7.0;
        s = s * t2 + 1.0 / 5.0;
        s = s * t2 + 1.0 / 3.0;
        s = s * t2 + 1.0;
        double de = e;
        return ((2.0 * t) * s + de * Ln2Lo) + de * Ln2Hi;
    }
}
