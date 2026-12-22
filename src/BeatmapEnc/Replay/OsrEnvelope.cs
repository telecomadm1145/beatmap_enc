using System.Buffers.Binary;

namespace BeatmapEnc.Replay;

/// <summary>
/// Structural split of an <c>.osr</c> file without decompressing LZMA streams.
/// Allows exact lossless preservation of the header, LegacyOnlineID, and
/// osu!lazer <c>LegacyReplaySoloScoreInfo</c> JSON footer (<c>version &gt;= 30000001</c>).
/// </summary>
public readonly struct OsrParts
{
    public byte Mode { get; init; }
    public int Version { get; init; }
    public uint LegacyMods { get; init; }
    public byte[] Header { get; init; }
    public byte[] FrameLzma { get; init; }
    public byte[] LegacyOnlineIdBytes { get; init; }
    /// <summary>Includes the 4-byte int32 length prefix when <see cref="Version"/> &gt;= 30000001.</summary>
    public byte[] ScoreInfoSection { get; init; }
    public byte[] TrailingExtra { get; init; }

    public bool IsTouchDevice => (LegacyMods & 4u) != 0;
    public bool HasScoreInfo => Version >= 30000001 && ScoreInfoSection.Length > 4;

    public byte[] Assemble()
    {
        int total = Header.Length + FrameLzma.Length + LegacyOnlineIdBytes.Length +
                    ScoreInfoSection.Length + TrailingExtra.Length;
        byte[] outBuf = new byte[total];
        int p = 0;
        Header.CopyTo(outBuf, p); p += Header.Length;
        FrameLzma.CopyTo(outBuf, p); p += FrameLzma.Length;
        LegacyOnlineIdBytes.CopyTo(outBuf, p); p += LegacyOnlineIdBytes.Length;
        ScoreInfoSection.CopyTo(outBuf, p); p += ScoreInfoSection.Length;
        TrailingExtra.CopyTo(outBuf, p);
        return outBuf;
    }
}

/// <summary>
/// Zero-dependency <c>.osr</c> container splitter and Brotli envelope packer.
/// </summary>
public static class OsrEnvelope
{
    private static readonly byte[] Magic = "OSE1"u8.ToArray();

    public static OsrParts Split(ReadOnlySpan<byte> data)
    {
        if (data.Length < 40)
            throw new InvalidDataException("OSR buffer too short.");

        byte mode = data[0];
        int ver = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(1, 4));
        int p = 5;

        SkipDotNetString(data, ref p); // beatmap md5
        SkipDotNetString(data, ref p); // username
        SkipDotNetString(data, ref p); // score md5

        // counts(6 * u16 = 12) + score(i32 = 4) + combo(u16 = 2) + perfect(bool = 1) + mods(u32 = 4)
        if (p + 23 > data.Length)
            throw new InvalidDataException("Truncated OSR header.");
        uint mods = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(p + 19, 4));
        p += 23;

        SkipDotNetString(data, ref p); // hp graph
        if (p + 12 > data.Length)
            throw new InvalidDataException("Truncated OSR timestamp/frame length.");
        p += 8; // DateTime ticks

        int frameLen = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(p, 4));
        p += 4;
        if (frameLen < 0 || p + frameLen > data.Length)
            throw new InvalidDataException($"Invalid OSR frame LZMA length: {frameLen}.");

        byte[] header = data.Slice(0, p).ToArray();
        byte[] frameLzma = data.Slice(p, frameLen).ToArray();
        p += frameLen;

        int idBytesLen = 0;
        if (ver >= 20140721 && data.Length - p >= 8)
            idBytesLen = 8;
        else if (ver >= 20121008 && data.Length - p >= 4)
            idBytesLen = 4;
        byte[] idBytes = data.Slice(p, idBytesLen).ToArray();
        p += idBytesLen;

        byte[] scoreInfoSection = [];
        if (ver >= 30000001 && data.Length - p >= 4)
        {
            int siLen = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(p, 4));
            if (siLen >= 0 && 4 + siLen <= data.Length - p)
            {
                scoreInfoSection = data.Slice(p, 4 + siLen).ToArray();
                p += 4 + siLen;
            }
        }

        byte[] extra = data.Slice(p).ToArray();
        return new OsrParts
        {
            Mode = mode,
            Version = ver,
            LegacyMods = mods,
            Header = header,
            FrameLzma = frameLzma,
            LegacyOnlineIdBytes = idBytes,
            ScoreInfoSection = scoreInfoSection,
            TrailingExtra = extra,
        };
    }

    /// <summary>
    /// Losslessly packs non-frame OSR metadata (header + LegacyOnlineID + LegacyReplaySoloScoreInfo
    /// section + trailing extra) with Brotli. Recombine with reconstructed LZMA frame stream for
    /// byte-exact OSR round-trip.
    /// </summary>
    public static byte[] CompressMetadata(in OsrParts parts, int quality = 9)
    {
        var raw = new List<byte>(parts.Header.Length + parts.LegacyOnlineIdBytes.Length + parts.ScoreInfoSection.Length + parts.TrailingExtra.Length + 24);
        BitPrimitives.WriteUvar(raw, (uint)parts.Header.Length);
        raw.AddRange(parts.Header);
        BitPrimitives.WriteUvar(raw, (uint)parts.LegacyOnlineIdBytes.Length);
        raw.AddRange(parts.LegacyOnlineIdBytes);
        BitPrimitives.WriteUvar(raw, (uint)parts.ScoreInfoSection.Length);
        raw.AddRange(parts.ScoreInfoSection);
        BitPrimitives.WriteUvar(raw, (uint)parts.TrailingExtra.Length);
        raw.AddRange(parts.TrailingExtra);

        byte[] packed = Rpf9Brotli.Compress(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(raw), quality);
        byte[] result = new byte[Magic.Length + packed.Length];
        Magic.CopyTo(result, 0);
        packed.CopyTo(result, Magic.Length);
        return result;
    }

    public static OsrParts DecompressMetadata(ReadOnlySpan<byte> blob, byte[] frameLzma)
    {
        if (blob.Length < Magic.Length || !blob.Slice(0, Magic.Length).SequenceEqual(Magic))
            throw new InvalidDataException("Invalid OSE1 metadata magic.");
        byte[] raw = Rpf9Brotli.Decompress(blob.Slice(Magic.Length));
        int p = 0;

        byte[] ReadBlock()
        {
            uint len = BitPrimitives.ReadUvar(raw, ref p);
            if (p + len > raw.Length)
                throw new InvalidDataException("Truncated OSE1 block.");
            byte[] b = raw.AsSpan(p, (int)len).ToArray();
            p += (int)len;
            return b;
        }

        byte[] header = ReadBlock();
        byte[] idBytes = ReadBlock();
        byte[] siSection = ReadBlock();
        byte[] extra = ReadBlock();
        if (p != raw.Length || header.Length < 5)
            throw new InvalidDataException("Corrupt OSE1 metadata payload.");

        int ver = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(1, 4));
        int hp = 5;
        SkipDotNetString(header, ref hp);
        SkipDotNetString(header, ref hp);
        SkipDotNetString(header, ref hp);
        uint mods = hp + 23 <= header.Length
            ? BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(hp + 19, 4))
            : 0u;

        return new OsrParts
        {
            Mode = header[0],
            Version = ver,
            LegacyMods = mods,
            Header = header,
            FrameLzma = frameLzma,
            LegacyOnlineIdBytes = idBytes,
            ScoreInfoSection = siSection,
            TrailingExtra = extra,
        };
    }

    private static void SkipDotNetString(ReadOnlySpan<byte> data, ref int p)
    {
        if (p >= data.Length)
            throw new InvalidDataException("Truncated OSR string tag.");
        byte tag = data[p++];
        if (tag == 0) return;
        if (tag != 0x0B)
            throw new InvalidDataException($"Invalid OSR string tag: 0x{tag:X2}.");
        int len = 0, shift = 0;
        while (true)
        {
            if (p >= data.Length)
                throw new InvalidDataException("Truncated OSR string length.");
            byte b = data[p++];
            len |= (b & 0x7F) << shift;
            if (b < 0x80) break;
            shift += 7;
            if (shift > 28)
                throw new InvalidDataException("OSR string length overflow.");
        }
        if (len < 0 || p + len > data.Length)
            throw new InvalidDataException("Truncated OSR string payload.");
        p += len;
    }
}
