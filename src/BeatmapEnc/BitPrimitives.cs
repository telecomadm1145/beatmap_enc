using System.Buffers.Binary;

namespace BeatmapEnc;

/// <summary>
/// Fast span-based binary primitives matching the SOAv3 wire format.
/// </summary>
public static class BitPrimitives
{
    public static void WriteUvar(List<byte> dst, uint v)
    {
        while (v >= 0x80)
        {
            dst.Add((byte)((v & 0x7F) | 0x80));
            v >>= 7;
        }
        dst.Add((byte)v);
    }

    public static void WriteUvar64(List<byte> dst, ulong v)
    {
        while (v >= 0x80)
        {
            dst.Add((byte)((v & 0x7F) | 0x80));
            v >>= 7;
        }
        dst.Add((byte)v);
    }

    public static uint ReadUvar(ReadOnlySpan<byte> buf, ref int pos)
    {
        uint val = 0;
        int shift = 0;
        while (true)
        {
            byte b = buf[pos++];
            val |= (uint)(b & 0x7F) << shift;
            if (b < 0x80) return val;
            shift += 7;
        }
    }

    public static ulong ReadUvar64(ReadOnlySpan<byte> buf, ref int pos)
    {
        ulong val = 0;
        int shift = 0;
        while (true)
        {
            byte b = buf[pos++];
            val |= (ulong)(b & 0x7F) << shift;
            if (b < 0x80) return val;
            shift += 7;
        }
    }

    public static void WriteSvar(List<byte> dst, long v)
    {
        ulong u = (ulong)((v << 1) ^ (v >> 63));
        WriteUvar64(dst, u);
    }

    public static long ReadSvar(ReadOnlySpan<byte> buf, ref int pos)
    {
        ulong u = ReadUvar64(buf, ref pos);
        return (long)(u >> 1) ^ -((long)(u & 1));
    }

    public static void WriteInt32LE(List<byte> dst, int v)
    {
        Span<byte> tmp = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(tmp, v);
        dst.AddRange(tmp);
    }

    public static void WriteSingleLE(List<byte> dst, float v)
    {
        Span<byte> tmp = stackalloc byte[4];
        BinaryPrimitives.WriteSingleLittleEndian(tmp, v);
        dst.AddRange(tmp);
    }

    public static void WriteDoubleLE(List<byte> dst, double v)
    {
        Span<byte> tmp = stackalloc byte[8];
        BinaryPrimitives.WriteDoubleLittleEndian(tmp, v);
        dst.AddRange(tmp);
    }

    /// <summary>
    /// Zigzag 1-byte fast path with optional overflow uvarint stream.
    /// </summary>
    public static byte[] EncodeZz1(ReadOnlySpan<long> vals)
    {
        int n = vals.Length;
        byte[] lo = new byte[n];
        List<byte>? ov = null;
        for (int i = 0; i < n; i++)
        {
            ulong u = (ulong)((vals[i] << 1) ^ (vals[i] >> 63));
            if (u < 255)
            {
                lo[i] = (byte)u;
            }
            else
            {
                lo[i] = 255;
                ov ??= new List<byte>();
                WriteUvar64(ov, u - 255);
            }
        }
        int ovLen = ov?.Count ?? 0;
        byte[] res = new byte[1 + n + ovLen];
        res[0] = ov == null ? (byte)0 : (byte)1;
        lo.CopyTo(res, 1);
        ov?.CopyTo(res, 1 + n);
        return res;
    }

    public static long[] DecodeZz1(ReadOnlySpan<byte> buf, int n)
    {
        byte flag = buf[0];
        int ovPos = 1 + n;
        long[] res = new long[n];
        if (flag == 0)
        {
            for (int i = 0; i < n; i++)
            {
                ulong u = buf[1 + i];
                res[i] = (long)(u >> 1) ^ -((long)(u & 1));
            }
            return res;
        }
        for (int i = 0; i < n; i++)
        {
            ulong u = buf[1 + i];
            if (u == 255)
                u = 255 + ReadUvar64(buf, ref ovPos);
            res[i] = (long)(u >> 1) ^ -((long)(u & 1));
        }
        return res;
    }

    /// <summary>
    /// Zigzag byte-transposed (lo plane, optional hi plane, optional overflow uvarint).
    /// </summary>
    public static byte[] EncodeZz2(ReadOnlySpan<int> vals)
    {
        int n = vals.Length;
        byte[] lo = new byte[n];
        byte[] hi = new byte[n];
        bool anyHi = false;
        List<byte>? ov = null;
        for (int i = 0; i < n; i++)
        {
            long v = vals[i];
            ulong u = (ulong)((v << 1) ^ (v >> 63));
            lo[i] = (byte)(u & 0xFF);
            ulong h = u >> 8;
            if (h != 0)
            {
                anyHi = true;
                if (h < 255)
                {
                    hi[i] = (byte)h;
                }
                else
                {
                    hi[i] = 255;
                    ov ??= new List<byte>();
                    WriteUvar64(ov, h - 255);
                }
            }
        }
        if (!anyHi)
        {
            byte[] r0 = new byte[1 + n];
            r0[0] = 0;
            lo.CopyTo(r0, 1);
            return r0;
        }
        int ovLen = ov?.Count ?? 0;
        byte[] res = new byte[1 + 2 * n + ovLen];
        res[0] = ov == null ? (byte)1 : (byte)2;
        lo.CopyTo(res, 1);
        hi.CopyTo(res, 1 + n);
        ov?.CopyTo(res, 1 + 2 * n);
        return res;
    }

    public static int[] DecodeZz2(ReadOnlySpan<byte> buf, int n)
    {
        byte flag = buf[0];
        int[] res = new int[n];
        if (flag == 0)
        {
            for (int i = 0; i < n; i++)
            {
                uint u = buf[1 + i];
                res[i] = (int)(u >> 1) ^ -(int)(u & 1);
            }
            return res;
        }
        int hiBase = 1 + n;
        if (flag == 1)
        {
            for (int i = 0; i < n; i++)
            {
                uint u = (uint)(buf[1 + i] | (buf[hiBase + i] << 8));
                res[i] = (int)(u >> 1) ^ -(int)(u & 1);
            }
            return res;
        }
        int ovPos = 1 + 2 * n;
        for (int i = 0; i < n; i++)
        {
            ulong h = buf[hiBase + i];
            if (h == 255)
                h = 255 + ReadUvar64(buf, ref ovPos);
            ulong u = buf[1 + i] | (h << 8);
            res[i] = (int)((long)(u >> 1) ^ -((long)(u & 1)));
        }
        return res;
    }

    public static byte[] PackBits(ReadOnlySpan<byte> bits)
    {
        byte[] res = new byte[(bits.Length + 7) >> 3];
        for (int i = 0; i < bits.Length; i++)
            if (bits[i] != 0)
                res[i >> 3] |= (byte)(1 << (i & 7));
        return res;
    }

    public static bool GetBit(ReadOnlySpan<byte> packed, int idx) =>
        ((packed[idx >> 3] >> (idx & 7)) & 1) != 0;

    public static byte[] PackNibbles(ReadOnlySpan<byte> vals)
    {
        int n = vals.Length;
        byte[] res = new byte[(n + 1) >> 1];
        for (int i = 0; i < n; i += 2)
        {
            byte hi = i + 1 < n ? vals[i + 1] : (byte)0;
            res[i >> 1] = (byte)((vals[i] & 0xF) | ((hi & 0xF) << 4));
        }
        return res;
    }

    public static byte GetNibble(ReadOnlySpan<byte> packed, int idx)
    {
        byte b = packed[idx >> 1];
        return (byte)((idx & 1) == 0 ? (b & 0xF) : (b >> 4));
    }

    public static void SplitCf2(ReadOnlySpan<int> xs, ReadOnlySpan<int> ys, out byte[] lo, out byte[] cxEnc, out byte[] cyEnc)
    {
        int n = xs.Length;
        int[] cx = new int[n];
        int[] cy = new int[n];
        byte[] nibs = new byte[n];
        for (int i = 0; i < n; i++)
        {
            cx[i] = xs[i] >> 2;
            cy[i] = ys[i] >> 2;
            nibs[i] = (byte)((xs[i] & 3) | ((ys[i] & 3) << 2));
        }
        lo = PackNibbles(nibs);
        cxEnc = EncodeZz2(cx);
        cyEnc = EncodeZz2(cy);
    }

    public static void JoinCf2(ReadOnlySpan<byte> lo, ReadOnlySpan<byte> cxEnc, ReadOnlySpan<byte> cyEnc, int n, out int[] xs, out int[] ys)
    {
        int[] cx = DecodeZz2(cxEnc, n);
        int[] cy = DecodeZz2(cyEnc, n);
        xs = new int[n];
        ys = new int[n];
        for (int i = 0; i < n; i++)
        {
            byte nb = GetNibble(lo, i);
            xs[i] = (cx[i] << 2) | (nb & 3);
            ys[i] = (cy[i] << 2) | ((nb >> 2) & 3);
        }
    }
}
