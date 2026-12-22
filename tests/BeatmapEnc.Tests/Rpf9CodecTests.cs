using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using System.Security.Cryptography;
using BeatmapEnc.Replay;
using NUnit.Framework;

namespace BeatmapEnc.Tests;

[TestFixture]
public sealed class Rpf9CodecTests
{
    // Frozen from the scalar FFT with natural-order input before bin reversal
    // moved to the histogram. Hash every bit of both halves of the spectrum.
    [TestCase(16, "DEF48AB45AA39ED88460F4947BF022EC52E73A1D076CF98D17708D28B90C03B2")]
    [TestCase(18, "2EE87979911325E339B4829F0C72C10AC16776CCBF4459BBECA882B6E79CAA1A")]
    public void RealSpectrumMatchesOriginalFft(int bits, string expected)
    {
        int n = 1 << bits;
        var spectrum = new double[2 * n];
        var rng = new Random(2026);
        for (int i = 0; i < n / 12; i++)
            spectrum[Rpf9TailCoder.ReverseBin(rng.Next(n), bits)] += rng.NextDouble() - 0.5;
        spectrum.AsSpan(n).Fill(double.NaN);
        Rpf9TailCoder.FftInPlace(spectrum.AsSpan(0, n), spectrum.AsSpan(n));
        var hash = SHA256.HashData(MemoryMarshal.AsBytes(spectrum.AsSpan()));
        Assert.That(Convert.ToHexString(hash), Is.EqualTo(expected));
    }

    [Test]
    public void PackedRowsCheckLastRowBeforeMutatingStorage()
    {
        const int rows = 64, cols = 5;
        var weights = new short[rows * 16];
        var transposed = new int[rows * cols];
        weights[0] = 7;
        transposed[0] = 7;
        for (int c = 0; c < 4; c++)
            transposed[c * rows + rows - 1] = weights[(rows - 1) * 16 + c] = short.MinValue;
        var original = (short[])weights.Clone();
        Assert.That(ReplayModel.PackRows(transposed, weights, rows, cols, 16384), Is.Zero);
        Assert.That(weights, Is.EqualTo(original));
        // Exact boundary: reduce the absolute sum from 131072 to 131071.
        transposed[rows - 1] = ++weights[(rows - 1) * 16];
        int width = ReplayModel.PackRows(transposed, weights, rows, cols, 16384);
        Assert.That(width, Is.EqualTo(Avx2.IsSupported ? 6 : AdvSimd.Arm64.IsSupported ? 5 : 0));
    }

    [TestCase(32, false)]
    [TestCase(32, true)]
    [TestCase(33, false)]
    public void TwoLayerMotionMatchesScalarWithMixedMatrixLayouts(int h, bool heavyInput)
    {
        var rng = new Random(42);
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data);
        writer.Write("M9I8"u8);
        writer.Write(new byte[] { 52, (byte)h, 2, 4 });
        void Matrix(int rows, int cols, bool heavy = false)
        {
            for (int r = 0; r < rows; r++)
                writer.Write((Half)(heavy && r == rows - 1 ? 0.0625 : 0.00390625));
            for (int i = 0; i < rows * cols; i++)
                writer.Write((sbyte)rng.Next(-128, 128));
        }
        void Bias(int rows)
        {
            for (int i = 0; i < rows; i++) writer.Write((Half)(rng.NextDouble() - 0.5));
        }
        for (int layer = 0; layer < 2; layer++)
        {
            Matrix(3 * h, layer == 0 ? 52 : h, heavyInput && layer == 0);
            Matrix(3 * h, h);
            Bias(3 * h);
            Bias(3 * h);
        }
        Matrix(1, h); Bias(1);
        Matrix(15, h); Bias(15);
        Matrix(h, h + 7); Bias(h);
        Matrix(15, h); Bias(15);
        var model = ReplayModel.Load(Rpf9Brotli.Compress(data.ToArray()));
        bool tiled = h == 32 && (Avx2.IsSupported || AdvSimd.Arm64.IsSupported);
        Assert.That(model.Wih0PackedWidth != 0, Is.EqualTo(tiled && !heavyInput));
        Assert.That(model.Whh1PackedWidth != 0, Is.EqualTo(tiled));
        var x = Enumerable.Range(0, 128).Select(_ => rng.Next(200, 300)).ToArray();
        var y = Enumerable.Range(0, 128).Select(_ => rng.Next(100, 200)).ToArray();
        var times = Enumerable.Range(0, 128).Select(i => 16 * i).ToArray();
        byte[] Encode() => Rpf9MotionCoder.Encode(model, x, y, times, new byte[128], 16, 1, 1);
        byte[] encoded = Encode();
        try
        {
            Rpf9MotionCoder.ForceScalarFallback = true;
            Assert.That(Encode(), Is.EqualTo(encoded));
        }
        finally
        {
            Rpf9MotionCoder.ForceScalarFallback = false;
        }
    }

    [Test]
    public void BatchLimitBoundsBothSignedExtremes()
    {
        Assert.That(ReplayModel.BatchLimit([short.MinValue]), Is.EqualTo(8191));
        Assert.That(ReplayModel.BatchLimit([short.MaxValue]), Is.EqualTo(8192));
        Assert.That(ReplayModel.BatchLimit([-16384, 1]), Is.LessThan(16384));
        Assert.That(ReplayModel.BatchLimit([0, 16383]), Is.GreaterThanOrEqualTo(16384));
        Assert.That(ReplayModel.Default.BatchInput && ReplayModel.Default.BatchYInput, Is.True);
    }

    [Test]
    public void GeluLimitCoversBothVectorLayoutsAndResetsAtRowBoundary()
    {
        var weights = new short[128];
        foreach (int i in new[] { 0, 1, 16, 17, 32, 33, 48, 49 })
            weights[i] = short.MinValue;
        Assert.That(ReplayModel.OutputLimit(weights, 64), Is.EqualTo(8191));
        Array.Clear(weights);
        for (int i = 64; i < 96; i += 4) weights[i] = short.MaxValue;
        Assert.That(ReplayModel.OutputLimit(weights, 64), Is.EqualTo(8192));
        Array.Clear(weights);
        weights[0] = weights[16] = weights[32] = weights[48] = short.MinValue;
        Assert.That(ReplayModel.OutputLimit(weights, 16), Is.EqualTo(short.MaxValue));
        Assert.That(ReplayModel.Default.YOutputLimit, Is.EqualTo(short.MaxValue));
    }

    // Pre-change x64 streams. A zero displacement before each probe puts
    // the prediction back at zero, testing both edges and the escape bin.
    [TestCase(16, 1024, "014A72D3AD08010000E87A0000C1362C0000B7E4F0A66AA757000047002A0000CBE70100006CE41AA200")]
    [TestCase(40, 2048, "028668BBBE010000C032020000E830A10000E1AABB8AA4F374F4000069059000006B3A01000071D529D28F0000")]
    [TestCase(96, 4096, "68EF32E2250100007D5D0000F9580CF00000EB5DDDCBFADE979B00009F6ADE020000DCAA01000028D0037F0000")]
    [TestCase(97, 8192, "05EEEEAB8F400100000EAA020000E9170551000082432BFB89B5F38B000000A2D01E0000C3EA010000CA1079C05C00")]
    public void MotionWindowAndEscapeMatchPreviousStreams(int scale, int w, string hex)
    {
        int[] x = [0, -w - 1, -w - 1, -2 * w - 1, -2 * w - 1, -w - 2, -w - 2, -2, -2, w - 1, w - 1, 7];
        int[] y = x.Select(v => -v).ToArray();
        int[] times = [-4, 0, 16, 32, 48, 64, 80, 96, 112, 128, 144, 2200];
        byte[] keys = [0, 0, 1, 1, 1, 5, 5, 0, 0, 1, 0, 0];
        byte[] previous = Convert.FromHexString(hex);
        var model = ReplayModel.Default;
        Assert.That(Rpf9MotionCoder.Encode(model, x, y, times, keys, 16, scale, scale), Is.EqualTo(previous));
        var decodedX = new int[x.Length];
        var decodedY = new int[y.Length];
        Rpf9MotionCoder.Decode(model, previous, decodedX, decodedY, times, keys, 16, scale, scale);
        Assert.That(decodedX, Is.EqualTo(x));
        Assert.That(decodedY, Is.EqualTo(y));
    }

    [Test]
    public void MedianPartitionsHandlePartialVectorsAndTiedPivots()
    {
        var rng = new Random(441);
        for (int n = 32; n <= 512; n++)
        {
            var a = new float[n];
            for (int i = 0; i < n; i++) a[i] = rng.Next(-11, 12);
            // Force a first partition of length n-1, including all remainders.
            a[n / 2] = 12;
            var sorted = (float[])a.Clone();
            Array.Sort(sorted);
            Assert.That(Rpf9TailCoder.MedianFloat(a), Is.EqualTo(sorted[n / 2]), $"n={n}");
            Array.Fill(a, -0.25f);
            Assert.That(Rpf9TailCoder.MedianFloat(a), Is.EqualTo(-0.25f));
        }
    }

    [Test]
    public void UpperMedianMatchesSortOnFiniteOffsets()
    {
        var rng = new Random(2026);
        for (int n = 1; n <= 512; n++)
        {
            var values = new float[n];
            for (int i = 0; i < n; i++)
                values[i] = (n % 5) switch
                {
                    0 => i,
                    1 => n - i,
                    2 => rng.Next(4),
                    3 => i % 2 == 0 ? -0f : 0f,
                    _ => rng.NextSingle()
                };
            var sorted = (float[])values.Clone();
            Array.Sort(sorted);
            Assert.That(BitConverter.SingleToInt32Bits(Rpf9TailCoder.MedianFloat(values)),
                Is.EqualTo(BitConverter.SingleToInt32Bits(sorted[n / 2])));
        }
    }

    [Test]
    public void LargeMotionDoesNotWrapQuantizedFeatures()
    {
        int[] x = [0, 20000000, 100, 120, 130, 135, 140, 90];
        int[] y = [0, 300, 250, 240, 230, 200, 190, 180];
        byte[] Encode() => Rpf9MotionCoder.Encode(ReplayModel.Default, x, y,
            [0, 16, 32, 48, 64, 80, 96, 112], new byte[8], 16, 1, 1);
        byte[] accelerated = Encode();
        try
        {
            Rpf9MotionCoder.ForceScalarFallback = true;
            Assert.That(Encode(), Is.EqualTo(accelerated));
        }
        finally
        {
            Rpf9MotionCoder.ForceScalarFallback = false;
        }
    }

    [Test]
    public void GeometryAndCabacMatchReference()
    {
        for (int i = -4096; i <= 4096; i++)
        {
            double x = i * Math.PI / 512;
            var (s, c) = DetMath.SinCos(x);
            Assert.That(s, Is.EqualTo(Math.Sin(x)).Within(5e-16));
            Assert.That(c, Is.EqualTo(Math.Cos(x)).Within(5e-16));
            Assert.That(DetMath.Atan2(s, c), Is.EqualTo(Math.Atan2(s, c)).Within(1e-15));
        }
        for (int i = 0; i < 4096; i++)
        {
            int stretch = i == 0 ? -2176 : (int)Math.Round(Math.Log(i / (4096.0 - i)) * 256);
            int squash = (int)Math.Round(4096 / (1 + Math.Exp((2048 - i) / 256.0)));
            Assert.That(CabacTables.Stretch[i], Is.EqualTo(stretch));
            Assert.That(CabacTables.Squash[i], Is.EqualTo(squash));
        }
    }

    [Test]
    public void EmbeddedDefaultModelLoads()
    {
        var m = ReplayModel.Default;
        Assert.That(m.Hidden, Is.EqualTo(64));
        Assert.That(m.Layers, Is.EqualTo(1));
        Assert.That(m.Components, Is.EqualTo(4));
        Assert.That(m.PackedByteSize, Is.EqualTo(27769));
    }

    [TestCase(0)]
    [TestCase(1)]
    public void EmptyAndSingleFrameRoundTrip(int count)
    {
        var frames = new ReplayFrame[count];
        if (count == 1)
            frames[0] = new ReplayFrame(100.0, 256.5f, 192.25f, 5u);
        var src = new ReplayData(0, 12345u, frames);
        byte[] blob = ReplayCodec.EncodeWithStats(src, out var st);
        Assert.That(st.UsedRawFallback, Is.True);
        var dst = ReplayCodec.Decode(blob);
        Assert.That(dst.BitEquals(src), Is.True);
    }

    [Test]
    public void SpecialIEEE754ValuesRoundTripViaFallbackAndGlf32()
    {
        var frames = new[]
        {
            new ReplayFrame(0.0, -0.0f, 0.0f, 0u),
            new ReplayFrame(16.0, float.NaN, float.PositiveInfinity, 1u),
            new ReplayFrame(32.0, 250000.0f, -150000.0f, 2u),
            new ReplayFrame(48.5, 100.0f, 200.0f, 16u),
        };
        var src = new ReplayData(0, 999u, frames);
        byte[] blob = ReplayCodec.Encode(src);
        var dst = ReplayCodec.Decode(blob);
        Assert.That(dst.BitEquals(src), Is.True);
    }

    [Test]
    public void SyntheticDeviceTabletReplayRoundTripsBitExact()
    {
        var rng = new Random(42);
        int n = 1000;
        var frames = new ReplayFrame[n];
        int t = 0, gx = 1000, gy = 700;
        uint k = 0;
        for (int i = 0; i < n; i++)
        {
            t += rng.Next(0, 4) == 0 ? 17 : 16;
            if (rng.Next(0, 12) == 0) k ^= rng.Next(0, 2) == 0 ? 5u : 10u;
            if (rng.Next(0, 4) != 0)
            {
                gx += rng.Next(-15, 16);
                gy += rng.Next(-15, 16);
            }
            float x = gx * 0.29999998f - 127.99996948242188f;
            float y = gy * 0.29999998f - 55.99998474121094f;
            frames[i] = new ReplayFrame(t, x, y, k);
        }
        var src = new ReplayData(0, 777u, frames);
        byte[] blob = ReplayCodec.EncodeWithStats(src, out var st);
        Assert.That(st.UsedRawFallback, Is.False);
        Assert.That(blob.Length, Is.LessThan(n * 3));
        var dst = ReplayCodec.Decode(blob);
        Assert.That(dst.BitEquals(src), Is.True);
    }

    [Test]
    public void SyntheticGridlessFloat32AndRareKeysRoundTripViaGlf32OrNeural()
    {
        var rng = new Random(123);
        int n = 800;
        var frames = new ReplayFrame[n];
        int t = 0;
        float x = 256.12344f, y = 192.56789f;
        uint[] palette = [0u, 5u, 10u, 15u, 16u, 31u];
        uint k = 0u;
        for (int i = 0; i < n; i++)
        {
            t += rng.Next(0, 5) == 0 ? 8 : 16;
            if (rng.Next(0, 20) == 0) k = palette[rng.Next(palette.Length)];
            if (rng.Next(0, 3) != 0)
            {
                x += (float)(rng.NextDouble() * 40.0 - 20.0);
                y += (float)(rng.NextDouble() * 40.0 - 20.0);
            }
            frames[i] = new ReplayFrame(t, x, y, k);
        }
        var src = new ReplayData(0, 1u, frames);
        byte[] blob = ReplayCodec.EncodeWithStats(src, out var st, options: new ReplayOptions { IsTouchDeviceHint = true });
        Assert.That(st.UsedRawFallback, Is.False);
        var dst = ReplayCodec.Decode(blob);
        Assert.That(dst.BitEquals(src), Is.True);

        // Also test forced non-GLF32 path
        byte[] blobNoGlf = ReplayCodec.Encode(src, options: new ReplayOptions { TryGlf32 = false });
        Assert.That(ReplayCodec.Decode(blobNoGlf).BitEquals(src), Is.True);
    }

    [Test]
    public void SyntheticMouseDriftRoundTripsBitExact()
    {
        var rng = new Random(7);
        int n = 600;
        var frames = new ReplayFrame[n];
        int t = 0;
        float x = 256f, y = 192f;
        const float pf = 2.25f, offX = 120f, offY = 48f, sens = 1.15f;
        for (int i = 0; i < n; i++)
        {
            t += 16;
            int dx = rng.Next(-12, 13);
            int dy = rng.Next(-12, 13);
            if (dx != 0) x = ((x * pf + offX) + dx * sens - offX) / pf;
            if (dy != 0) y = ((y * pf + offY) + dy * sens - offY) / pf;
            frames[i] = new ReplayFrame(t, x, y, (i % 15 == 0) ? 5u : 0u);
        }
        var src = new ReplayData(0, 55u, frames);
        byte[] blob = ReplayCodec.EncodeWithStats(src, out var st, options: new ReplayOptions { TryGlf32 = false });
        Assert.That(st.UsedRawFallback, Is.False);
        Assert.That(ReplayCodec.Decode(blob).BitEquals(src), Is.True);
    }

    [Test]
    public void Rpf6ClockFallbackPathRoundTripsBitExact()
    {
        var rng = new Random(99);
        int n = 200;
        var frames = new ReplayFrame[n];
        int t = 0;
        for (int i = 0; i < n; i++)
        {
            t += rng.Next(0, 3) == 0 ? 15 : 16;
            frames[i] = new ReplayFrame(t, 100f + (i % 10), 200f - (i % 10), (uint)(i & 1));
        }
        var src = new ReplayData(0, 0u, frames);
        byte[] blob = ReplayCodec.EncodeWithStats(src, out var st);
        Assert.That(ReplayCodec.Decode(blob).BitEquals(src), Is.True);
    }

    [Test]
    public void NegativeInitialTimestampAndLargeJumpRoundTripBitExact()
    {
        var frames = new ReplayFrame[120];
        int t = -1641;
        for (int i = 0; i < frames.Length; i++)
        {
            if (i > 0) t += (i == 60) ? 5000 : (i % 4 == 0 ? 17 : 16);
            frames[i] = new ReplayFrame(t, 128f + i * 1.5f, 96f + i * 0.75f, (uint)((i / 10) & 3));
        }
        var src = new ReplayData(0, 42u, frames);
        byte[] blob = ReplayCodec.EncodeWithStats(src, out var st);
        Assert.That(ReplayCodec.Decode(blob).BitEquals(src), Is.True);
    }

    [Test]
    public void CorruptBlobIsRejectedByCrc()
    {
        var frames = new ReplayFrame[64];
        for (int i = 0; i < 64; i++)
            frames[i] = new ReplayFrame(i * 16, i * 2.0f, i * 1.5f, 0u);
        byte[] blob = ReplayCodec.Encode(new ReplayData(0, 0u, frames));
        blob[18] ^= 0xFF; // flip CRC byte
        Assert.Throws<InvalidDataException>(() => ReplayCodec.Decode(blob));
        Assert.Throws<InvalidDataException>(() => ReplayCodec.Decode(blob.AsSpan(0, 12)));
    }

    [Test]
    public void SyntheticAffineScreenCoordsAndHighScaleRoundTripBitExact()
    {
        var rng = new Random(314);
        int n = 900;
        var frames = new ReplayFrame[n];
        int t = 0;
        int gx = 400, gy = 300;
        float step = (float)(1.0 / 2.25); // 1080p playfield scale
        float offX = -120f, offY = -48f;
        for (int i = 0; i < n; i++)
        {
            t += rng.Next(0, 4) == 0 ? 17 : 16;
            if (rng.Next(0, 5) != 0)
            {
                gx += rng.Next(-10, 11);
                gy += rng.Next(-10, 11);
            }
            float x = gx * step + offX;
            float y = gy * step + offY;
            frames[i] = new ReplayFrame(t, x, y, (uint)(rng.Next(0, 10) == 0 ? 5 : 0));
        }
        var src = new ReplayData(0, 271u, frames);
        byte[] blob = ReplayCodec.EncodeWithStats(src, out var st);
        Assert.That(st.UsedRawFallback, Is.False);
        Assert.That(st.TailBytes, Is.LessThan(64));
        Assert.That(ReplayCodec.Decode(blob).BitEquals(src), Is.True);
    }

    [Test]
    public void DetMathMatchesSystemMathWithinTightTolerance()
    {
        for (int i = -160; i <= 160; i++)
        {
            double x = i * 0.25;
            double refExp = Math.Exp(x);
            double gotExp = DetMath.Exp(x);
            Assert.That(Math.Abs(gotExp - refExp) / Math.Max(1.0, refExp), Is.LessThan(1e-10), $"Exp({x})");

            double refTanh = Math.Tanh(x * 0.2);
            double gotTanh = DetMath.Tanh(x * 0.2);
            Assert.That(Math.Abs(gotTanh - refTanh), Is.LessThan(1e-13), $"Tanh({x * 0.2})");
        }
        double[] logInputs = [1e-6, 0.01, 0.5, 0.70710678, 1.0, 1.41421356, 2.0, 3.14159, 100.0, 1e6];
        foreach (double x in logInputs)
        {
            double refLog = Math.Log(x);
            double gotLog = DetMath.Log(x);
            Assert.That(Math.Abs(gotLog - refLog), Is.LessThan(1e-10), $"Log({x})");
        }
        Assert.That(DetMath.Exp(0.0), Is.EqualTo(1.0));
        Assert.That(DetMath.Log(1.0), Is.EqualTo(0.0));
        Assert.That(DetMath.Tanh(0.0), Is.EqualTo(0.0));
    }

    [Test]
    public void SimdAndScalarFallbackProduceIdenticalBytes()
    {
        var rng = new Random(2026);
        int n = 400;
        var frames = new ReplayFrame[n];
        int t = 0, gx = 800, gy = 600;
        for (int i = 0; i < n; i++)
        {
            t += rng.Next(0, 4) == 0 ? 17 : 16;
            if (rng.Next(0, 4) != 0) { gx += rng.Next(-12, 13); gy += rng.Next(-12, 13); }
            frames[i] = new ReplayFrame(t, gx * 0.29999998f - 127.99996948242188f, gy * 0.29999998f - 55.99998474121094f, (uint)(i % 17 == 0 ? 5 : 0));
        }
        var src = new ReplayData(0, 42u, frames);
        byte[] simdBlob;
        byte[] scalarBlob;
        try
        {
            Rpf9MotionCoder.ForceScalarFallback = false;
            simdBlob = ReplayCodec.EncodeWithStats(src, out var stats);
            Assert.That(stats.MotionBytes, Is.Positive);
            Assert.That(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(simdBlob)),
                Is.EqualTo("EB5B0351DD57EA77FDFB5CCC2DA49C9F39B928E5475C9FB3BADA7CF4F9C2ABB8"));
            Rpf9MotionCoder.ForceScalarFallback = true;
            scalarBlob = ReplayCodec.Encode(src);
            Assert.That(scalarBlob, Is.EqualTo(simdBlob));
            Assert.That(ReplayCodec.Decode(simdBlob).BitEquals(src), Is.True);
            Rpf9MotionCoder.ForceScalarFallback = false;
            Assert.That(ReplayCodec.Decode(scalarBlob).BitEquals(src), Is.True);
        }
        finally
        {
            Rpf9MotionCoder.ForceScalarFallback = false;
        }
    }

    [Test]
    public void OsrEnvelopeSplitsAndRoundTripsMetadata()
    {
        var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms))
        {
            bw.Write((byte)0);          // mode
            bw.Write(30000019);         // lazer version
            WriteOsrString(bw, "0123456789abcdef0123456789abcdef"); // bm md5
            WriteOsrString(bw, "tester");         // username
            WriteOsrString(bw, "fedcba9876543210fedcba9876543210"); // score md5
            for (int i = 0; i < 6; i++) bw.Write((ushort)10);
            bw.Write(1000000);          // total score
            bw.Write((ushort)500);      // max combo
            bw.Write(true);             // perfect
            bw.Write(4u);               // TD mod bit
            WriteOsrString(bw, "");               // hp graph
            bw.Write(123456789L);       // DateTime ticks
            byte[] fakeFrame = new byte[32];
            fakeFrame[0] = 0x5D;
            bw.Write(fakeFrame.Length);
            bw.Write(fakeFrame);
            bw.Write(42L);              // LegacyOnlineID
            byte[] fakeJson = "{\"online_id\":42,\"pauses\":[]}"u8.ToArray();
            bw.Write(fakeJson.Length);
            bw.Write(fakeJson);
        }
        byte[] raw = ms.ToArray();
        var parts = OsrEnvelope.Split(raw);
        Assert.That(parts.IsTouchDevice, Is.True);
        Assert.That(parts.HasScoreInfo, Is.True);
        Assert.That(parts.Version, Is.EqualTo(30000019));
        byte[] env = OsrEnvelope.CompressMetadata(in parts);
        var restored = OsrEnvelope.DecompressMetadata(env, parts.FrameLzma);
        Assert.That(restored.Assemble(), Is.EqualTo(raw));
    }

    private static void WriteOsrString(BinaryWriter bw, string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            bw.Write((byte)0x00);
            return;
        }
        bw.Write((byte)0x0B);
        bw.Write(value);
    }
}
