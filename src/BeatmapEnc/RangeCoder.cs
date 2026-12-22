using System.Runtime.CompilerServices;

namespace BeatmapEnc;

/// <summary>
/// Fast, bit-exact 32-bit binary range coder (LZMA-style carry-propagating byte renormalization)
/// with 12-bit probabilities p in [1..4095] (representing P(bit == 1) = p / 4096)
/// and integer PAQ-style logistic context mixing tables.
/// </summary>
public static class CabacTables
{
    public const int ProbBits = 12;
    public const int ProbScale = 1 << ProbBits; // 4096
    public const int HalfProb = ProbScale >> 1; // 2048

    /// <summary>logit(p / 4096) * 256, clamped to [-2176..+2176].</summary>
    public static readonly short[] Stretch = BuildStretch();

    /// <summary>sigmoid((idx - 2048) / 256) * 4096, clamped to [1..4095].</summary>
    public static readonly ushort[] Squash = BuildSquash();

    private static short[] BuildStretch()
    {
        var t = new short[ProbScale];
        t[0] = -2176;
        for (int i = 1; i < ProbScale; i++)
            t[i] = (short)Math.Clamp((int)Math.Round(DetMath.LogExact(i / (double)(ProbScale - i)) * 256.0), -2176, 2176);
        return t;
    }

    private static ushort[] BuildSquash()
    {
        var t = new ushort[ProbScale];
        for (int i = 0; i < ProbScale; i++)
        {
            double z = (i - 2048) / 256.0;
            int p = (int)Math.Round(ProbScale / (1.0 + DetMath.ExpExact(-z)));
            t[i] = (ushort)Math.Clamp(p, 1, ProbScale - 1);
        }
        return t;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int MixLogit(int pg, int pm, int mwNum16)
    {
        int z = ((16 - mwNum16) * Stretch[pg] + mwNum16 * Stretch[pm]) >> 4;
        int zi = z + 2048;
        if ((uint)zi >= ProbScale) zi = zi < 0 ? 0 : ProbScale - 1;
        return Squash[zi];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ushort UpdateProb(ushort p, int bit, int rate)
    {
        int pi = p;
        if (bit != 0)
        {
            pi += (ProbScale - pi) >> rate;
            return (ushort)(pi > ProbScale - 1 ? ProbScale - 1 : pi);
        }
        pi -= pi >> rate;
        return (ushort)(pi < 1 ? 1 : pi);
    }
}

/// <summary>
/// Carry-propagating 32-bit binary range encoder (LZMA exact renormalization).
/// </summary>
public sealed class BinaryRangeEncoder
{
    private readonly List<byte> _out;
    private ulong _low;
    private uint _range;
    private byte _cache;
    private long _cacheSize;

    public BinaryRangeEncoder(int initialCapacity = 2048)
    {
        _out = new List<byte>(initialCapacity);
        _low = 0;
        _range = 0xFFFFFFFFu;
        _cache = 0;
        _cacheSize = 1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void EncodeBit(int prob1, int bit)
    {
        // Note: prob1 is P(bit == 1) in [1..4095].
        // Split range into [0, bound) for bit=0 (prob0 = 4096 - prob1) and [bound, range) for bit=1.
        uint prob0 = (uint)(CabacTables.ProbScale - prob1);
        uint bound = (_range >> CabacTables.ProbBits) * prob0;
        if (bit == 0)
        {
            _range = bound;
        }
        else
        {
            _low += bound;
            _range -= bound;
        }
        if (_range < 0x01000000u)
        {
            _range <<= 8;
            ShiftLow();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ShiftLow()
    {
        uint lowHi = (uint)(_low >> 32);
        if (lowHi != 0 || _low < 0xFF000000UL)
        {
            byte temp = _cache;
            do
            {
                _out.Add((byte)(temp + lowHi));
                temp = 0xFF;
            } while (--_cacheSize != 0);
            _cache = (byte)((uint)_low >> 24);
        }
        _cacheSize++;
        _low = ((uint)_low) << 8;
    }

    public byte[] Finish()
    {
        for (int i = 0; i < 5; i++)
            ShiftLow();
        return _out.ToArray();
    }
}

/// <summary>
/// Exact counterpart to BinaryRangeEncoder.
/// </summary>
public ref struct BinaryRangeDecoder
{
    private readonly ReadOnlySpan<byte> _src;
    private int _pos;
    private uint _range;
    private uint _code;

    public BinaryRangeDecoder(ReadOnlySpan<byte> src)
    {
        _src = src;
        _pos = 0;
        _range = 0xFFFFFFFFu;
        _code = 0;
        // Skip leading 0 byte emitted by initial ShiftLow cache
        _ = ReadByte();
        for (int i = 0; i < 4; i++)
            _code = (_code << 8) | ReadByte();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private byte ReadByte() => _pos < _src.Length ? _src[_pos++] : (byte)0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int DecodeBit(int prob1)
    {
        uint prob0 = (uint)(CabacTables.ProbScale - prob1);
        uint bound = (_range >> CabacTables.ProbBits) * prob0;
        int bit;
        if (_code < bound)
        {
            _range = bound;
            bit = 0;
        }
        else
        {
            _code -= bound;
            _range -= bound;
            bit = 1;
        }
        if (_range < 0x01000000u)
        {
            _code = (_code << 8) | ReadByte();
            _range <<= 8;
        }
        return bit;
    }
}
