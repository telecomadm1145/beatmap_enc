using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace BeatmapEnc.Replay;

/// <summary>
/// Public entry point for the high-performance lossless RPF9 replay codec.
/// Embeds a 27.1 KiB quantized <c>h64_L1_K4</c> motion prior and automatically selects
/// PAQ-v3/RPF6 clock coding, neural motion + mouse_tail_v2, or GLF32-v2 (Touch Device / gridless float32),
/// with CRC-32 integrity and raw-Brotli fallback for arbitrary IEEE-754 edge cases.
/// </summary>
public static class ReplayCodec
{
    public const byte FormatVersion = 1;
    public const int MaxFrames = 10_000_000;

    private const byte FlagRawFallback = 0x01;
    private const byte FlagGlf32 = 0x02;
    private const byte FlagRpf6Clock = 0x04;
    private const byte FlagHasRareKeys = 0x08;

    private static readonly byte[] Magic = "RPF9"u8.ToArray();

    public static byte[] Encode(ReplayData replay, ReplayModel? model = null, ReplayOptions? options = null) =>
        EncodeWithStats(replay, out _, model, options);

    public static byte[] EncodeWithStats(
        ReplayData replay,
        out ReplayEncodeStats stats,
        ReplayModel? model = null,
        ReplayOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(replay);
        model ??= ReplayModel.Default;
        options ??= ReplayOptions.Default;

        ReadOnlySpan<ReplayFrame> frames = replay.Frames;
        int n = frames.Length;
        if (n > MaxFrames)
            throw new ArgumentOutOfRangeException(nameof(replay), $"Frame count {n} exceeds limit {MaxFrames}.");

        ReadOnlySpan<byte> rawRecords = replay.AsRawRecords();
        bool canStructured = n >= 2;
        int[]? times = canStructured ? new int[n] : null;
        uint[]? xu = canStructured ? new uint[n] : null;
        uint[]? yu = canStructured ? new uint[n] : null;

        if (canStructured)
        {
            for (int i = 0; i < n; i++)
            {
                double t = frames[i].Time;
                if (!double.IsFinite(t) || Math.Abs(t) > int.MaxValue)
                {
                    canStructured = false;
                    break;
                }
                int ti = (int)t;
                if (BitConverter.DoubleToUInt64Bits((double)ti) != BitConverter.DoubleToUInt64Bits(t))
                {
                    canStructured = false;
                    break;
                }
                float xf = frames[i].X;
                float yf = frames[i].Y;
                if (!float.IsFinite(xf) || !float.IsFinite(yf) || Math.Abs(xf) >= 100000f || Math.Abs(yf) >= 100000f)
                {
                    canStructured = false;
                    break;
                }
                times![i] = ti;
                xu![i] = BitConverter.SingleToUInt32Bits(xf);
                yu![i] = BitConverter.SingleToUInt32Bits(yf);
            }
        }

        if (!canStructured)
            return EncodeRawFallback(replay, rawRecords, options.BrotliQuality, out stats);

        int period = ComputePeriod(times!);
        var (keyTable, km, rareRes, hasRare) = Rpf9ClockCoder.BuildFoldedKeyMap(frames);
        byte[] clockBlob = Rpf9ClockCoder.EncodeClock(times!, km, period, options.TryEventClockFallback, out bool usedRpf6);

        var fitX = Rpf9TailCoder.FitAxis(xu!, 0, options.TryMouseTail, options.BrotliQuality);
        var fitY = Rpf9TailCoder.FitAxis(yu!, 1, options.TryMouseTail, options.BrotliQuality);

        // Shared side buffer for non-tag9 neural path
        var sideList = new List<byte>();
        if (hasRare)
            Rpf9Planes.AppendSparseOrPlanes(sideList, rareRes, 0);
        int rareSideLen = sideList.Count;
        byte[] rareSideComp = hasRare
            ? Rpf9Brotli.Compress(CollectionsMarshal.AsSpan(sideList), options.BrotliQuality)
            : [];

        if (fitX.Tag != 9) sideList.AddRange(fitX.SideRaw);
        if (fitY.Tag != 9) sideList.AddRange(fitY.SideRaw);
        byte[] sideComp = sideList.Count > 0
            ? Rpf9Brotli.Compress(CollectionsMarshal.AsSpan(sideList), options.BrotliQuality)
            : [];

        byte[] neuralMotion = Rpf9MotionCoder.Encode(
            model, fitX.Grid, fitY.Grid, times!, km, period, fitX.MotionScale, fitY.MotionScale);

        int axisMetaBytes = AxisHeaderSize(fitX) + AxisHeaderSize(fitY);
        int neuralTotal = axisMetaBytes + neuralMotion.Length + sideComp.Length;

        bool usedGlf32 = false;
        byte[] chosenMotion = neuralMotion;
        byte[] chosenSide = sideComp;

        bool shouldTryGlf = options.TryGlf32 &&
            (options.IsTouchDeviceHint || fitX.Tag is 9 or 10 || fitY.Tag is 9 or 10);
        if (shouldTryGlf)
        {
            byte[] glfMotion = Rpf9Glf32Coder.EncodeBest(xu!, yu!, times!);
            int glfTotal = glfMotion.Length + rareSideComp.Length;
            if (glfTotal < neuralTotal)
            {
                usedGlf32 = true;
                chosenMotion = glfMotion;
                chosenSide = rareSideComp;
            }
        }

        byte flags = 0;
        if (usedGlf32) flags |= FlagGlf32;
        if (usedRpf6) flags |= FlagRpf6Clock;
        if (hasRare) flags |= FlagHasRareKeys;

        var outBytes = new List<byte>(32 + keyTable.Length * 4 + clockBlob.Length + chosenMotion.Length + chosenSide.Length + 64);
        outBytes.AddRange(Magic);
        outBytes.Add(FormatVersion);
        outBytes.Add(replay.Mode);
        BitPrimitives.WriteInt32LE(outBytes, n);
        BitPrimitives.WriteInt32LE(outBytes, unchecked((int)replay.Seed));
        outBytes.Add(flags);
        outBytes.Add((byte)period);
        outBytes.Add((byte)keyTable.Length);

        uint crc = Rpf9Crc32.Update(Rpf9Crc32.Compute(CollectionsMarshal.AsSpan(outBytes)), rawRecords);
        BitPrimitives.WriteInt32LE(outBytes, unchecked((int)crc));

        for (int i = 0; i < keyTable.Length; i++)
            BitPrimitives.WriteInt32LE(outBytes, unchecked((int)keyTable[i]));

        int tailExtra = 0;
        if (!usedGlf32)
        {
            WriteAxisHeader(outBytes, in fitX, ref tailExtra);
            WriteAxisHeader(outBytes, in fitY, ref tailExtra);
        }

        int hdrBytes = outBytes.Count - tailExtra;
        BitPrimitives.WriteUvar(outBytes, (uint)clockBlob.Length);
        outBytes.AddRange(clockBlob);
        BitPrimitives.WriteUvar(outBytes, (uint)chosenMotion.Length);
        outBytes.AddRange(chosenMotion);
        outBytes.AddRange(chosenSide);

        stats = new ReplayEncodeStats(
            FrameCount: n,
            TotalBytes: outBytes.Count,
            HeaderBytes: hdrBytes,
            ClockBytes: clockBlob.Length,
            MotionBytes: chosenMotion.Length,
            TailBytes: chosenSide.Length + tailExtra,
            UsedGlf32: usedGlf32,
            UsedEventClock: usedRpf6,
            UsedRawFallback: false);

        return outBytes.ToArray();
    }

    public static ReplayData Decode(ReadOnlySpan<byte> blob, ReplayModel? model = null)
    {
        if (blob.Length < 21 || !blob.Slice(0, 4).SequenceEqual(Magic))
            throw new InvalidDataException("Invalid RPF9 magic or truncated header.");

        byte version = blob[4];
        if (version != FormatVersion)
            throw new InvalidDataException($"Unsupported RPF9 format version: {version}.");

        byte mode = blob[5];
        uint nU = BinaryPrimitives.ReadUInt32LittleEndian(blob.Slice(6, 4));
        if (nU > MaxFrames)
            throw new InvalidDataException($"Invalid RPF9 frame count: {nU}.");
        int n = (int)nU;
        uint seed = BinaryPrimitives.ReadUInt32LittleEndian(blob.Slice(10, 4));
        byte flags = blob[14];
        if ((flags & ~0x0Fu) != 0)
            throw new InvalidDataException($"Unknown RPF9 header flags: 0x{flags:X2}.");

        int period = blob[15];
        int keyTableLen = blob[16];
        uint expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(blob.Slice(17, 4));
        int p = 21;

        if ((flags & FlagRawFallback) != 0)
        {
            byte[] raw = Rpf9Brotli.Decompress(blob.Slice(p), Math.Max(256, n * ReplayData.FrameByteSize + 64));
            if (raw.Length != n * ReplayData.FrameByteSize)
                throw new InvalidDataException($"RPF9 raw fallback length mismatch: got {raw.Length}, expected {n * ReplayData.FrameByteSize}.");
            uint actualRawCrc = Rpf9Crc32.Update(Rpf9Crc32.Compute(blob.Slice(0, 17)), raw);
            if (actualRawCrc != expectedCrc)
                throw new InvalidDataException("RPF9 raw fallback CRC-32 mismatch.");
            return ReplayData.FromRawRecords(raw, mode, seed);
        }

        if (n < 2 || period is < 1 or > 100 || keyTableLen is < 1 or > 4)
            throw new InvalidDataException("Invalid RPF9 stream parameters.");
        if (p + keyTableLen * 4 > blob.Length)
            throw new InvalidDataException("Truncated RPF9 key table.");

        model ??= ReplayModel.Default;
        bool usedGlf32 = (flags & FlagGlf32) != 0;
        bool usedRpf6 = (flags & FlagRpf6Clock) != 0;
        bool hasRare = (flags & FlagHasRareKeys) != 0;

        uint[] keyTable = new uint[keyTableLen];
        for (int i = 0; i < keyTableLen; i++)
        {
            keyTable[i] = BinaryPrimitives.ReadUInt32LittleEndian(blob.Slice(p, 4));
            p += 4;
        }

        byte tagX = 0, tagY = 0;
        double scX = 1.0, phX = 0.0, scY = 1.0, phY = 0.0;
        int mOffX = 0, mLenX = 0, mOffY = 0, mLenY = 0;
        if (!usedGlf32)
        {
            ReadAxisHeader(blob, ref p, out tagX, out scX, out phX, out mOffX, out mLenX);
            ReadAxisHeader(blob, ref p, out tagY, out scY, out phY, out mOffY, out mLenY);
        }
        ReadOnlySpan<byte> mouseBlobX = mLenX > 0 ? blob.Slice(mOffX, mLenX) : default;
        ReadOnlySpan<byte> mouseBlobY = mLenY > 0 ? blob.Slice(mOffY, mLenY) : default;

        int clockLen = (int)BitPrimitives.ReadUvar(blob, ref p);
        if (clockLen < 4 || p + clockLen > blob.Length)
            throw new InvalidDataException("Invalid RPF9 clock block length.");
        ReadOnlySpan<byte> clockBlob = blob.Slice(p, clockLen);
        p += clockLen;

        int motionLen = (int)BitPrimitives.ReadUvar(blob, ref p);
        if (motionLen < 5 || p + motionLen > blob.Length)
            throw new InvalidDataException("Invalid RPF9 motion block length.");
        ReadOnlySpan<byte> motionBlob = blob.Slice(p, motionLen);
        p += motionLen;

        byte[] sideRaw = p < blob.Length
            ? Rpf9Brotli.Decompress(blob.Slice(p))
            : [];

        int[] times = new int[n];
        byte[] km = new byte[n];
        Rpf9ClockCoder.DecodeClock(clockBlob, usedRpf6, period, keyTableLen, times, km);

        int sidePos = 0;
        uint[]? rareRes = hasRare
            ? Rpf9Planes.ReadSparseOrPlanes(sideRaw, ref sidePos, n)
            : null;

        uint[] xu, yu;
        if (usedGlf32)
        {
            xu = new uint[n];
            yu = new uint[n];
            Rpf9Glf32Coder.Decode(motionBlob, times, xu, yu);
        }
        else
        {
            int[] gx = new int[n];
            int[] gy = new int[n];
            double motScX = tagX == 1 ? 1.0 / scX : scX;
            double motScY = tagY == 1 ? 1.0 / scY : scY;
            Rpf9MotionCoder.Decode(model, motionBlob, gx, gy, times, km, period, motScX, motScY);
            xu = Rpf9TailCoder.DecodeAxis(tagX, scX, phX, gx, 0, sideRaw, ref sidePos, mouseBlobX);
            yu = Rpf9TailCoder.DecodeAxis(tagY, scY, phY, gy, 1, sideRaw, ref sidePos, mouseBlobY);
        }

        if (sidePos != sideRaw.Length)
            throw new InvalidDataException($"RPF9 side stream trailing bytes: consumed {sidePos} of {sideRaw.Length}.");

        var frames = new ReplayFrame[n];
        for (int i = 0; i < n; i++)
        {
            uint kf = keyTable[km[i]];
            if (rareRes != null) kf ^= rareRes[i];
            uint keys = kf ^ ((kf >> 2) & 3u);
            frames[i] = new ReplayFrame(
                times[i],
                BitConverter.UInt32BitsToSingle(xu[i]),
                BitConverter.UInt32BitsToSingle(yu[i]),
                keys);
        }

        var result = new ReplayData(mode, seed, frames);
        uint actualCrc = Rpf9Crc32.Update(Rpf9Crc32.Compute(blob.Slice(0, 17)), result.AsRawRecords());
        if (actualCrc != expectedCrc)
            throw new InvalidDataException("RPF9 CRC-32 mismatch.");

        return result;
    }

    private static byte[] EncodeRawFallback(ReplayData replay, ReadOnlySpan<byte> rawRecords, int quality, out ReplayEncodeStats stats)
    {
        byte[] comp = Rpf9Brotli.Compress(rawRecords, quality);
        var outBytes = new List<byte>(21 + comp.Length);
        outBytes.AddRange(Magic);
        outBytes.Add(FormatVersion);
        outBytes.Add(replay.Mode);
        BitPrimitives.WriteInt32LE(outBytes, replay.Frames.Length);
        BitPrimitives.WriteInt32LE(outBytes, unchecked((int)replay.Seed));
        outBytes.Add(FlagRawFallback);
        outBytes.Add(0);
        outBytes.Add(0);
        uint crc = Rpf9Crc32.Update(Rpf9Crc32.Compute(CollectionsMarshal.AsSpan(outBytes)), rawRecords);
        BitPrimitives.WriteInt32LE(outBytes, unchecked((int)crc));
        outBytes.AddRange(comp);

        stats = new ReplayEncodeStats(
            FrameCount: replay.Frames.Length,
            TotalBytes: outBytes.Count,
            HeaderBytes: 21,
            ClockBytes: 0,
            MotionBytes: 0,
            TailBytes: comp.Length,
            UsedGlf32: false,
            UsedEventClock: false,
            UsedRawFallback: true);
        return outBytes.ToArray();
    }

    private static int ComputePeriod(ReadOnlySpan<int> times)
    {
        int n = times.Length;
        Span<int> hist = stackalloc int[101];
        int total = 0;
        for (int i = 1; i < n; i++)
        {
            long d = (long)times[i] - times[i - 1];
            if (d > 0 && d <= 100) { hist[(int)d]++; total++; }
        }
        if (total == 0) return 16;
        int half = (total - 1) >> 1;
        int acc = 0;
        for (int d = 1; d <= 100; d++)
        {
            acc += hist[d];
            if (acc > half) return d;
        }
        return 16;
    }

    private static int AxisHeaderSize(in Rpf9TailCoder.AxisFit fit) => fit.Tag switch
    {
        5 or 10 => 1,
        1 or 3 or 4 or 6 or 7 => 17,
        9 => 9 + 4 + fit.MouseTailBlob!.Length,
        _ => throw new InvalidOperationException($"Unexpected axis tag {fit.Tag}."),
    };

    private static void WriteAxisHeader(List<byte> dst, in Rpf9TailCoder.AxisFit fit, ref int tailExtra)
    {
        dst.Add(fit.Tag);
        // Note: tag == 1 stores (step_f32, off_f32) in Scale/Phase; pass MotionScale to motion coder!
        if (fit.Tag is 1 or 3 or 4 or 6 or 7)
        {
            BitPrimitives.WriteDoubleLE(dst, fit.Scale);
            BitPrimitives.WriteDoubleLE(dst, fit.Phase);
        }
        else if (fit.Tag == 9)
        {
            BitPrimitives.WriteDoubleLE(dst, fit.Scale);
            byte[] mb = fit.MouseTailBlob!;
            int before = dst.Count;
            BitPrimitives.WriteUvar(dst, (uint)mb.Length);
            dst.AddRange(mb);
            tailExtra += dst.Count - before;
        }
    }

    private static void ReadAxisHeader(
        ReadOnlySpan<byte> blob, ref int p,
        out byte tag, out double scale, out double phase, out int mouseOff, out int mouseLen)
    {
        if (p >= blob.Length)
            throw new InvalidDataException("Truncated RPF9 axis header.");
        tag = blob[p++];
        phase = 0.0;
        mouseOff = 0;
        mouseLen = 0;
        if (tag == 5)
        {
            scale = 10.0 / 3.0;
        }
        else if (tag == 10)
        {
            scale = 1.0;
        }
        else if (tag is 1 or 3 or 4 or 6 or 7)
        {
            if (p + 16 > blob.Length)
                throw new InvalidDataException("Truncated RPF9 lattice parameters.");
            scale = BinaryPrimitives.ReadDoubleLittleEndian(blob.Slice(p, 8)); p += 8;
            phase = BinaryPrimitives.ReadDoubleLittleEndian(blob.Slice(p, 8)); p += 8;
            if (!double.IsFinite(scale) || scale <= 0.0 || scale >= 1000.0 || !double.IsFinite(phase))
                throw new InvalidDataException($"Invalid RPF9 lattice parameters: scale={scale}, phase={phase}.");
        }
        else if (tag == 9)
        {
            if (p + 8 > blob.Length)
                throw new InvalidDataException("Truncated RPF9 mouse axis scale.");
            scale = BinaryPrimitives.ReadDoubleLittleEndian(blob.Slice(p, 8)); p += 8;
            if (!double.IsFinite(scale) || scale <= 0.0 || scale >= 1000.0)
                throw new InvalidDataException($"Invalid RPF9 mouse axis scale: {scale}.");
            int len = (int)BitPrimitives.ReadUvar(blob, ref p);
            if (len < 13 || p + len > blob.Length)
                throw new InvalidDataException($"Invalid RPF9 mouse tail length: {len}.");
            mouseOff = p;
            mouseLen = len;
            p += len;
        }
        else
        {
            throw new InvalidDataException($"Unknown RPF9 axis tag: {tag}.");
        }
    }
}
