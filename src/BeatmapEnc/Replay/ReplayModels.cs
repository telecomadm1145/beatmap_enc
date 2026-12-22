using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace BeatmapEnc.Replay;

/// <summary>
/// Parsed replay frame matching the 20-byte little-endian <c>&lt;d f f I</c> layout.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct ReplayFrame : IEquatable<ReplayFrame>
{
    public double Time;
    public float X;
    public float Y;
    public uint Keys;

    public ReplayFrame(double time, float x, float y, uint keys)
    {
        Time = time;
        X = x;
        Y = y;
        Keys = keys;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly bool BitEquals(ReplayFrame other) =>
        BitConverter.DoubleToUInt64Bits(Time) == BitConverter.DoubleToUInt64Bits(other.Time) &&
        BitConverter.SingleToUInt32Bits(X) == BitConverter.SingleToUInt32Bits(other.X) &&
        BitConverter.SingleToUInt32Bits(Y) == BitConverter.SingleToUInt32Bits(other.Y) &&
        Keys == other.Keys;

    public readonly bool Equals(ReplayFrame other) => BitEquals(other);
    public override readonly bool Equals(object? obj) => obj is ReplayFrame other && BitEquals(other);
    public override readonly int GetHashCode() => HashCode.Combine(
        BitConverter.DoubleToUInt64Bits(Time),
        BitConverter.SingleToUInt32Bits(X),
        BitConverter.SingleToUInt32Bits(Y),
        Keys);
}

/// <summary>
/// Complete parsed replay payload (mode, RNG seed, and exact IEEE-754 frame sequence).
/// </summary>
public sealed class ReplayData
{
    public const int FrameByteSize = 20;

    public byte Mode { get; }
    public uint Seed { get; }
    public ReplayFrame[] Frames { get; }

    public ReplayData(byte mode, uint seed, ReplayFrame[] frames)
    {
        Mode = mode;
        Seed = seed;
        Frames = frames ?? throw new ArgumentNullException(nameof(frames));
    }

    public static ReplayData FromRawRecords(ReadOnlySpan<byte> records, byte mode, uint seed)
    {
        if (records.Length % FrameByteSize != 0)
            throw new InvalidDataException($"Raw replay record buffer length {records.Length} is not a multiple of {FrameByteSize}.");
        int n = records.Length / FrameByteSize;
        var frames = new ReplayFrame[n];
        if (n > 0)
            MemoryMarshal.Cast<byte, ReplayFrame>(records).CopyTo(frames);
        return new ReplayData(mode, seed, frames);
    }

    public ReadOnlySpan<byte> AsRawRecords() => MemoryMarshal.AsBytes(Frames.AsSpan());

    public bool BitEquals(ReplayData other)
    {
        if (Mode != other.Mode || Seed != other.Seed || Frames.Length != other.Frames.Length)
            return false;
        return MemoryMarshal.AsBytes(Frames.AsSpan()).SequenceEqual(MemoryMarshal.AsBytes(other.Frames.AsSpan()));
    }
}

/// <summary>
/// Options controlling RPF9 encoding trade-offs.
/// </summary>
public sealed class ReplayOptions
{
    public static ReplayOptions Default { get; } = new();

    /// <summary>Try gridless float32 coder (GLF32-v2) when an axis fails lattice fitting (big win on Touch Device).</summary>
    public bool TryGlf32 { get; init; } = true;

    /// <summary>Try adaptive mouse-step + sig7 residual coder (v2) on tag=9 axes.</summary>
    public bool TryMouseTail { get; init; } = true;

    /// <summary>Try RPF6 classic clock coder fallback alongside PAQ-v3.</summary>
    public bool TryEventClockFallback { get; init; } = true;

    /// <summary>Brotli quality for side/tail planes and raw fallback (0..11).</summary>
    public int BrotliQuality { get; init; } = 8;

    /// <summary>Hint whether this replay used Touch Device mod (still auto-detected on gridless axes).</summary>
    public bool IsTouchDeviceHint { get; init; }
}

/// <summary>
/// Encoding size breakdown returned by <see cref="ReplayCodec.EncodeWithStats"/>.
/// </summary>
public readonly record struct ReplayEncodeStats(
    int FrameCount,
    int TotalBytes,
    int HeaderBytes,
    int ClockBytes,
    int MotionBytes,
    int TailBytes,
    bool UsedGlf32,
    bool UsedEventClock,
    bool UsedRawFallback);

/// <summary>
/// Standard IEEE 802.3 CRC-32 (matches Python zlib.crc32).
/// </summary>
internal static class Rpf9Crc32
{
    private static readonly uint[] Table = BuildTable();

    private static uint[] BuildTable()
    {
        var t = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
            t[i] = c;
        }
        return t;
    }

    public static uint Update(uint crc, ReadOnlySpan<byte> data)
    {
        uint c = ~crc;
        for (int i = 0; i < data.Length; i++)
            c = Table[(c ^ data[i]) & 0xFF] ^ (c >> 8);
        return ~c;
    }

    public static uint Compute(ReadOnlySpan<byte> data) => Update(0u, data);
}

/// <summary>
/// Native .NET 10 Brotli helpers with zero external dependencies.
/// </summary>
internal static class Rpf9Brotli
{
    public static byte[] Compress(ReadOnlySpan<byte> src, int quality = 8)
    {
        if (src.IsEmpty)
            return [];
        int window = quality >= 10 ? 22 : 20;
        int maxLen = BrotliEncoder.GetMaxCompressedLength(src.Length);
        byte[] buf = new byte[Math.Max(64, maxLen)];
        if (BrotliEncoder.TryCompress(src, buf, out int written, quality, window))
            return buf.AsSpan(0, written).ToArray();

        using var ms = new MemoryStream(Math.Max(64, src.Length / 2));
        using (var bs = new BrotliStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            bs.Write(src);
        return ms.ToArray();
    }

    public static byte[] Decompress(ReadOnlySpan<byte> src, int maxOutputBytes = 256 * 1024 * 1024)
    {
        if (src.IsEmpty)
            return [];
        using var dec = new BrotliDecoder();
        int cap = Math.Clamp(src.Length * 4, 256, maxOutputBytes);
        byte[] outBuf = new byte[cap];
        int srcOff = 0, dstOff = 0;
        while (true)
        {
            var status = dec.Decompress(
                src.Slice(srcOff),
                outBuf.AsSpan(dstOff),
                out int consumed,
                out int written);
            srcOff += consumed;
            dstOff += written;
            if (status == System.Buffers.OperationStatus.Done)
                return outBuf.AsSpan(0, dstOff).ToArray();
            if (status == System.Buffers.OperationStatus.DestinationTooSmall)
            {
                if (outBuf.Length >= maxOutputBytes)
                    throw new InvalidDataException("Brotli stream exceeded maximum allowed output size.");
                int newLen = (int)Math.Min((long)outBuf.Length * 2, maxOutputBytes);
                Array.Resize(ref outBuf, newLen);
                continue;
            }
            if (status == System.Buffers.OperationStatus.NeedMoreData)
                throw new InvalidDataException("Truncated Brotli stream.");
            throw new InvalidDataException("Invalid Brotli stream.");
        }
    }
}

/// <summary>
/// Byte-plane transposition and delta prediction (RPF2 compatible).
/// </summary>
internal static class Rpf9Planes
{
    public static byte[] PackU32(ReadOnlySpan<uint> data, int order = 0)
    {
        int n = data.Length;
        byte[] dst = new byte[n * 4];
        if (n == 0)
            return dst;

        if (order == 0)
        {
            for (int i = 0; i < n; i++)
            {
                uint v = data[i];
                dst[i] = (byte)v;
                dst[n + i] = (byte)(v >> 8);
                dst[2 * n + i] = (byte)(v >> 16);
                dst[3 * n + i] = (byte)(v >> 24);
            }
        }
        else if (order == 1)
        {
            uint prev = 0;
            for (int i = 0; i < n; i++)
            {
                uint v = data[i];
                uint d = v - prev;
                prev = v;
                dst[i] = (byte)d;
                dst[n + i] = (byte)(d >> 8);
                dst[2 * n + i] = (byte)(d >> 16);
                dst[3 * n + i] = (byte)(d >> 24);
            }
        }
        else
        {
            uint p1 = 0, p2 = 0;
            for (int i = 0; i < n; i++)
            {
                uint v = data[i];
                uint d = v - (2u * p1 - p2);
                p2 = p1;
                p1 = v;
                dst[i] = (byte)d;
                dst[n + i] = (byte)(d >> 8);
                dst[2 * n + i] = (byte)(d >> 16);
                dst[3 * n + i] = (byte)(d >> 24);
            }
        }
        return dst;
    }

    public static void UnpackU32(ReadOnlySpan<byte> src, Span<uint> dst, int order = 0)
    {
        int n = dst.Length;
        if (src.Length < n * 4)
            throw new InvalidDataException("Truncated byte-plane buffer.");
        if (n == 0)
            return;

        if (order == 0)
        {
            for (int i = 0; i < n; i++)
                dst[i] = (uint)(src[i] | (src[n + i] << 8) | (src[2 * n + i] << 16) | (src[3 * n + i] << 24));
        }
        else if (order == 1)
        {
            uint acc = 0;
            for (int i = 0; i < n; i++)
            {
                uint d = (uint)(src[i] | (src[n + i] << 8) | (src[2 * n + i] << 16) | (src[3 * n + i] << 24));
                acc += d;
                dst[i] = acc;
            }
        }
        else
        {
            uint p1 = 0, p2 = 0;
            for (int i = 0; i < n; i++)
            {
                uint d = (uint)(src[i] | (src[n + i] << 8) | (src[2 * n + i] << 16) | (src[3 * n + i] << 24));
                uint v = d + (2u * p1 - p2);
                p2 = p1;
                p1 = v;
                dst[i] = v;
            }
        }
    }

    /// <summary>Packs sparse XOR mask efficiently: 1B kind (0=all-zero, 1=full planes, 2=sparse index+value).</summary>
    public static void AppendSparseOrPlanes(List<byte> dst, ReadOnlySpan<uint> data, int order = 0)
    {
        int n = data.Length;
        int nz = 0;
        if (order == 0)
        {
            for (int i = 0; i < n; i++)
                if (data[i] != 0) nz++;
            if (nz == 0)
            {
                dst.Add(0);
                return;
            }
            if (nz * 8 < n) // sparse wins clearly
            {
                dst.Add(2);
                BitPrimitives.WriteUvar(dst, (uint)nz);
                int prev = 0;
                for (int i = 0; i < n; i++)
                {
                    if (data[i] != 0)
                    {
                        BitPrimitives.WriteUvar(dst, (uint)(i - prev));
                        prev = i;
                        BitPrimitives.WriteUvar(dst, data[i]);
                    }
                }
                return;
            }
        }
        dst.Add((byte)(10 + order));
        dst.AddRange(PackU32(data, order));
    }

    public static uint[] ReadSparseOrPlanes(ReadOnlySpan<byte> src, ref int pos, int n)
    {
        byte kind = src[pos++];
        var outArr = new uint[n];
        if (kind == 0)
            return outArr;
        if (kind == 2)
        {
            uint nz = BitPrimitives.ReadUvar(src, ref pos);
            if (nz > (uint)n)
                throw new InvalidDataException("Invalid sparse count.");
            int idx = 0;
            for (uint k = 0; k < nz; k++)
            {
                idx += (int)BitPrimitives.ReadUvar(src, ref pos);
                if ((uint)idx >= (uint)n)
                    throw new InvalidDataException("Sparse index out of bounds.");
                outArr[idx] = BitPrimitives.ReadUvar(src, ref pos);
            }
            return outArr;
        }
        if (kind is >= 10 and <= 12)
        {
            int len = n * 4;
            if (pos + len > src.Length)
                throw new InvalidDataException("Truncated plane array.");
            UnpackU32(src.Slice(pos, len), outArr, kind - 10);
            pos += len;
            return outArr;
        }
        throw new InvalidDataException($"Unknown plane encoding tag {kind}.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint ZigZag32(int v) => (uint)((v << 1) ^ (v >> 31));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int UnZigZag32(uint z) => (int)(z >> 1) ^ -(int)(z & 1u);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong ZigZag64(long v) => (ulong)((v << 1) ^ (v >> 63));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long UnZigZag64(ulong z) => (long)(z >> 1) ^ -(long)(z & 1UL);
}
