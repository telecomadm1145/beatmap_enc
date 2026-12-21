using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using ZstdSharp;

namespace BeatmapEnc;

public enum BmeBackend : byte
{
    Zstd = 0,
    Brotli = 1,
}

public enum BmePriorMode : byte
{
    Pretrained = 0,
    Train = 1,
}

public readonly record struct BmeV2Stats(
    string Path,
    BmeLayout Layout,
    BmeBackend Backend,
    int Quality,
    int GroupSize,
    bool Snap1e4,
    bool KeepConverts,
    bool GroupCabac,
    int MapCount,
    int GroupCount,
    int AspireCount,
    int PriorBytes,
    int GameplayIndexBytes,
    int TableBytes,
    long PayloadBytes,
    long TotalBytes);

public readonly record struct BmeV2ZipPackResult(
    BmeV2Stats Stats,
    long RawCleanBytes,
    long RawAspireBytes,
    double Pass1Seconds,
    double Pass2Seconds,
    Dictionary<string, int> RejectedReasons);

/// <summary>
/// BME3 SHA-256 indexed (also reads legacy MD5-indexed BME2) container for SOAv3:
/// - Supports Zstd or native .NET 10 Brotli-11 for non-CABAC columns
/// - Stores corpus-trained CabacPrior (~10-15 KiB compressed) once in header
/// - Stores std_cabac RAW (already Shannon-optimal range-coded bits):
///   - PerMapCabac (default): O(1) zero-decompression slice of just the requested map's CABAC stream
///   - GroupCabac (--group-cabac): shared adapting CABAC + same-BeatmapSetId D4-LRU across 64-map group
/// </summary>
public sealed class BmeV2Archive : IDisposable
{
    private static readonly byte[] Magic = "BME3"u8.ToArray();
    private const int KeySize = SHA256.HashSizeInBytes;
    public int KeyLength { get; }
    public bool IsLegacy => KeyLength != KeySize;
    public string Format => IsLegacy ? "BME2" : "BME3";
    private const int HeaderSize = 40;

    private readonly byte[] _data;
    private readonly int _dataOff;
    private readonly CabacPrior _prior;
    private readonly byte[] _keys;
    private readonly uint[] _locGid;
    private readonly ushort[] _locSlot;
    private readonly uint[] _grpFidx;
    private readonly ulong[] _frameOffs;
    private readonly byte[] _aspKeys;
    private readonly ulong[] _aspOffs;
    private readonly uint[] _aspLens;
    private readonly ThreadLocal<Decompressor>? _zdec;

    public BmeLayout Layout { get; }
    public BmeBackend Backend { get; }
    public bool Snap1e4 { get; }
    public bool KeepConverts { get; }
    public bool GroupCabac { get; }
    public bool UsesBuiltInPrior { get; }
    public int GroupSize { get; }
    public int MapCount { get; }
    public int GroupCount { get; }
    public int AspireCount { get; }

    public BmeV2Archive(string path)
    {
        _data = File.ReadAllBytes(path);
        if (_data.Length < HeaderSize) throw new InvalidDataException("Truncated BME header.");
        ReadOnlySpan<byte> h = _data.AsSpan(0, HeaderSize);
        KeyLength = h[..4].SequenceEqual(Magic) ? KeySize :
            h[..4].SequenceEqual("BME2"u8) ? MD5.HashSizeInBytes :
            throw new InvalidDataException("Expected BME3 or BME2.");

        Layout = (BmeLayout)h[4];
        byte flags = h[5];
        Snap1e4 = (flags & 1) != 0;
        bool hasPrior = (flags & 2) != 0;
        KeepConverts = (flags & 4) != 0;
        Backend = (flags & 8) != 0 ? BmeBackend.Brotli : BmeBackend.Zstd;
        GroupCabac = (flags & 16) != 0;
        UsesBuiltInPrior = (flags & 32) != 0;
        GroupSize = BinaryPrimitives.ReadUInt16LittleEndian(h[6..]);
        MapCount = (int)BinaryPrimitives.ReadUInt32LittleEndian(h[8..]);
        GroupCount = (int)BinaryPrimitives.ReadUInt32LittleEndian(h[12..]);
        AspireCount = (int)BinaryPrimitives.ReadUInt32LittleEndian(h[16..]);
        int priorLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(h[20..]);
        int idxOff = (int)BinaryPrimitives.ReadUInt32LittleEndian(h[24..]);
        int blkOff = (int)BinaryPrimitives.ReadUInt32LittleEndian(h[28..]);
        int aspOff = (int)BinaryPrimitives.ReadUInt32LittleEndian(h[32..]);
        _dataOff = (int)BinaryPrimitives.ReadUInt32LittleEndian(h[36..]);

        if (MapCount < 0 || AspireCount < 0 || GroupCount < 0 || GroupCount > MapCount ||
            priorLen < 0 || idxOff != HeaderSize + (long)priorLen ||
            blkOff != idxOff + (long)MapCount * (KeyLength + 6) ||
            aspOff < blkOff + (Layout == BmeLayout.PerMap ? 0 : 4L * (GroupCount + 1L)) + 8 ||
            _dataOff != aspOff + (long)AspireCount * (KeyLength + 12) || _dataOff > _data.Length)
            throw new InvalidDataException("Invalid archive index boundaries.");

        if (Backend == BmeBackend.Zstd || AspireCount > 0)
            _zdec = new ThreadLocal<Decompressor>(() => new Decompressor());

        if (UsesBuiltInPrior)
        {
            _prior = CabacPrior.RankedPretrained;
        }
        else if (hasPrior && priorLen > 0)
        {
            byte[] rawPrior = DecompressBrotli(_data.AsSpan(HeaderSize, priorLen));
            _prior = new CabacPrior(rawPrior);
        }
        else
        {
            _prior = new CabacPrior();
        }

        _keys = new byte[MapCount * KeyLength];
        _locGid = new uint[MapCount];
        _locSlot = new ushort[MapCount];
        int p = idxOff;
        for (int i = 0; i < MapCount; i++)
        {
            Buffer.BlockCopy(_data, p, _keys, i * KeyLength, KeyLength);
            _locGid[i] = BinaryPrimitives.ReadUInt32LittleEndian(_data.AsSpan(p + KeyLength));
            _locSlot[i] = BinaryPrimitives.ReadUInt16LittleEndian(_data.AsSpan(p + KeyLength + 4));
            p += KeyLength + 6;
        }

        int bp = blkOff;
        int nFrames;
        if (Layout != BmeLayout.PerMap)
        {
            _grpFidx = new uint[GroupCount + 1];
            for (int i = 0; i < _grpFidx.Length; i++)
            {
                _grpFidx[i] = BinaryPrimitives.ReadUInt32LittleEndian(_data.AsSpan(bp));
                bp += 4;
            }
            nFrames = (int)_grpFidx[^1];
        }
        else
        {
            _grpFidx = [];
            nFrames = GroupCount;
        }

        if (nFrames < 0 || bp + (nFrames + 1L) * 8 != aspOff)
            throw new InvalidDataException("Invalid frame directory.");
        _frameOffs = new ulong[nFrames + 1];
        for (int i = 0; i < _frameOffs.Length; i++)
        {
            _frameOffs[i] = BinaryPrimitives.ReadUInt64LittleEndian(_data.AsSpan(bp));
            bp += 8;
        }

        _aspKeys = new byte[AspireCount * KeyLength];
        _aspOffs = new ulong[AspireCount];
        _aspLens = new uint[AspireCount];
        int ap = aspOff;
        for (int i = 0; i < AspireCount; i++)
        {
            Buffer.BlockCopy(_data, ap, _aspKeys, i * KeyLength, KeyLength);
            _aspOffs[i] = BinaryPrimitives.ReadUInt64LittleEndian(_data.AsSpan(ap + KeyLength));
            _aspLens[i] = BinaryPrimitives.ReadUInt32LittleEndian(_data.AsSpan(ap + KeyLength + 8));
            ap += KeyLength + 12;
        }
    }

    public byte[] GetIndexedKey(int i) => _keys.AsSpan(i * KeyLength, KeyLength).ToArray();
    public ReadOnlySpan<byte> GetIndexedKeySpan(int i) => _keys.AsSpan(i * KeyLength, KeyLength);
    public (uint Gid, ushort Slot) GetIndexedLoc(int i) => (_locGid[i], _locSlot[i]);
    public byte[] GetAspireKey(int i) => _aspKeys.AsSpan(i * KeyLength, KeyLength).ToArray();
    public ReadOnlySpan<byte> GetAspireKeySpan(int i) => _aspKeys.AsSpan(i * KeyLength, KeyLength);
    public bool ContainsGameplay(ReadOnlySpan<byte> key) => FindKey(_keys, MapCount, key) >= 0;
    public bool ContainsAspire(ReadOnlySpan<byte> key) => FindKey(_aspKeys, AspireCount, key) >= 0;
    public bool Contains(ReadOnlySpan<byte> key) => ContainsGameplay(key) || ContainsAspire(key);
    // These legacy accessors never return a SHA-256 key under an MD5 name.
    public byte[] GetIndexedMd5(int i) => GetIndexedMd5Span(i).ToArray();
    public ReadOnlySpan<byte> GetIndexedMd5Span(int i) => IsLegacy ? GetIndexedKeySpan(i) : throw new InvalidOperationException("Use GetIndexedKeySpan for BME3.");
    public byte[] GetAspireMd5(int i) => GetAspireMd5Span(i).ToArray();
    public ReadOnlySpan<byte> GetAspireMd5Span(int i) => IsLegacy ? GetAspireKeySpan(i) : throw new InvalidOperationException("Use GetAspireKeySpan for BME3.");
    public long FileBytes => _data.Length;

    public static byte[] CompressRawPayload(ReadOnlySpan<byte> raw, BmeBackend backend, int quality)
    {
        if (backend == BmeBackend.Brotli) return CompressBrotli(raw, quality);
        using var comp = new Compressor(quality);
        return comp.Wrap(raw).ToArray();
    }

    public static byte[] DecompressRawPayload(ReadOnlySpan<byte> comp, BmeBackend backend)
    {
        if (backend == BmeBackend.Brotli) return DecompressBrotli(comp);
        using var dec = new Decompressor();
        return dec.Unwrap(comp).ToArray();
    }

    private int FindKey(byte[] table, int count, ReadOnlySpan<byte> key)
    {
        if (key.Length != KeyLength)
            throw new ArgumentException($"{Format} expects a {KeyLength}-byte key.", nameof(key));
        int lo = 0, hi = count - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            int cmp = table.AsSpan(mid * KeyLength, KeyLength).SequenceCompareTo(key);
            if (cmp == 0) return mid;
            if (cmp < 0) lo = mid + 1;
            else hi = mid - 1;
        }
        return -1;
    }

    private static byte[] CompressBrotli(ReadOnlySpan<byte> raw, int quality)
    {
        int maxLen = BrotliEncoder.GetMaxCompressedLength(raw.Length) + 16;
        byte[] tmp = new byte[4 + maxLen];
        BinaryPrimitives.WriteInt32LittleEndian(tmp, raw.Length);
        if (!BrotliEncoder.TryCompress(raw, tmp.AsSpan(4), out int written, quality, window: 22))
        {
            // Fallback to stream if somehow larger
            using var ms = new MemoryStream(raw.Length + 64);
            Span<byte> lenB = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(lenB, raw.Length);
            ms.Write(lenB);
            using (var bs = new BrotliStream(ms, new BrotliCompressionOptions { Quality = quality }, leaveOpen: true))
                bs.Write(raw);
            return ms.ToArray();
        }
        byte[] res = new byte[4 + written];
        Buffer.BlockCopy(tmp, 0, res, 0, res.Length);
        return res;
    }

    private static byte[] DecompressBrotli(ReadOnlySpan<byte> comp)
    {
        int rawLen = BinaryPrimitives.ReadInt32LittleEndian(comp);
        if (rawLen == 0) return [];
        byte[] dst = new byte[rawLen];
        if (!BrotliDecoder.TryDecompress(comp[4..], dst, out int written) || written != rawLen)
            throw new InvalidDataException("Brotli decompression failed.");
        return dst;
    }

    private ReadOnlySpan<byte> FrameSpan(int fi)
    {
        int s = _dataOff + (int)_frameOffs[fi];
        int len = (int)(_frameOffs[fi + 1] - _frameOffs[fi]);
        return _data.AsSpan(s, len);
    }

    private byte[] DecompressFrame(int fi)
    {
        var sp = FrameSpan(fi);
        return Backend == BmeBackend.Brotli ? DecompressBrotli(sp) : _zdec!.Value!.Unwrap(sp).ToArray();
    }

    public bool TryGetGameplay(ReadOnlySpan<byte> key, out DecodedBeatmap? beatmap)
    {
        int j = FindKey(_keys, MapCount, key);
        if (j < 0) { beatmap = null; return false; }
        int gid = (int)_locGid[j];
        int slot = _locSlot[j];

        if (Layout == BmeLayout.PerMap)
        {
            ReadOnlySpan<byte> frame = FrameSpan(gid);
            int cabacLen = BinaryPrimitives.ReadInt32LittleEndian(frame);
            int compLen = frame.Length - 4 - cabacLen;
            var compSpan = frame.Slice(4, compLen);
            byte[] baseBuf = Backend == BmeBackend.Brotli ? DecompressBrotli(compSpan) : _zdec!.Value!.Unwrap(compSpan).ToArray();
            var cols = UnpackSingleFrame(baseBuf);
            if (cabacLen > 0)
                cols["std_cabac"] = frame.Slice(4 + compLen, cabacLen).ToArray();
            beatmap = SoaV3Codec.Decode(cols, _prior);
            return true;
        }

        int f0 = (int)_grpFidx[gid];
        byte[] metaBuf = DecompressFrame(f0);
        int mp = 0;
        int nm = (int)BitPrimitives.ReadUvar(metaBuf, ref mp);
        byte grpFlags = metaBuf[mp++];
        bool isGrpCabac = (grpFlags & 1) != 0;
        ulong present = BinaryPrimitives.ReadUInt64LittleEndian(metaBuf.AsSpan(mp)); mp += 8;

        int[]? setIds = null;
        if (isGrpCabac)
        {
            setIds = new int[nm];
            for (int k = 0; k < nm; k++)
                setIds[k] = (int)BitPrimitives.ReadSvar(metaBuf, ref mp);
        }

        if (!isGrpCabac)
        {
            var colMeta = ReadColMetaSingle(metaBuf, ref mp, nm, slot, present);
            var cols = new Dictionary<string, byte[]>(colMeta.Count);
            for (int ci = 0; ci < colMeta.Count; ci++)
            {
                var (name, off, ln) = colMeta[ci];
                if (ln > 0)
                {
                    if (name == "std_cabac")
                    {
                        // O(1) direct slice from raw frame — ZERO decompression of the other 63 maps!
                        cols[name] = FrameSpan(f0 + 1 + ci).Slice(off, ln).ToArray();
                    }
                    else
                    {
                        byte[] fbuf = DecompressFrame(f0 + 1 + ci);
                        cols[name] = fbuf.AsSpan(off, ln).ToArray();
                    }
                }
            }
            beatmap = SoaV3Codec.Decode(cols, _prior);
            return true;
        }
        else
        {
            // GroupCabac mode: decode slots 0..slot sequentially sharing StdCabacState & D4-LRU!
            var colTables = ReadColMetaAll(metaBuf, ref mp, nm, present);
            int nCols = colTables.Count;
            byte[][] decompCols = new byte[nCols][];
            int cabacFrameIdx = -1;
            for (int ci = 0; ci < nCols; ci++)
            {
                if (colTables[ci].Name == "std_cabac") cabacFrameIdx = f0 + 1 + ci;
                else decompCols[ci] = DecompressFrame(f0 + 1 + ci);
            }

            var st = new SoaV3Codec.StdCabacState(_prior);
            var dec = new BinaryRangeDecoder(FrameSpan(cabacFrameIdx));
            DecodedBeatmap? target = null;
            for (int k = 0; k <= slot; k++)
            {
                var colsK = new Dictionary<string, byte[]>(nCols);
                for (int ci = 0; ci < nCols; ci++)
                {
                    var (name, offs, lens) = colTables[ci];
                    if (name == "std_cabac") continue;
                    int ln = lens[k];
                    if (ln > 0) colsK[name] = decompCols[ci].AsSpan(offs[k], ln).ToArray();
                }
                var bmK = SoaV3Codec.DecodeStdHeaderAndTiming(colsK, out int nObjK, out int[] segNK, out var reds,
                    out int snapDK, out byte[] slLk, out byte[] slLf, out int[] spDurs);
                st.DecodeMapFull(bmK, nObjK, segNK, reds, snapDK, slLk, slLf, spDurs, bmK.SliderMultiplier,
                    bmK.KeepConverts, setIds![k], ref dec, shareLruSameSet: true);
                if (k == slot) target = bmK;
            }
            beatmap = target;
            return true;
        }
    }

    public bool TryGetAspireRaw(ReadOnlySpan<byte> key, out byte[]? rawOsu)
    {
        int j = FindKey(_aspKeys, AspireCount, key);
        if (j < 0) { rawOsu = null; return false; }
        int s = _dataOff + (int)_aspOffs[j];
        var sp = _data.AsSpan(s, (int)_aspLens[j]);
        rawOsu = Backend == BmeBackend.Brotli ? DecompressBrotli(sp) : _zdec!.Value!.Unwrap(sp).ToArray();
        if (!IsLegacy) VerifyRawKey(key, rawOsu);
        return true;
    }

    public void Dispose() => _zdec?.Dispose();

    private static List<(string Name, int Off, int Len)> ReadColMetaSingle(
        ReadOnlySpan<byte> buf, ref int pos, int nm, int slot, ulong present)
    {
        var meta = new List<(string, int, int)>();
        ulong bits = present;
        while (bits != 0)
        {
            ulong lsb = bits & (~bits + 1);
            int ci = BitOperations.TrailingZeroCount(lsb);
            bits ^= lsb;
            int off = 0, ln = 0;
            for (int k = 0; k < nm; k++)
            {
                int v = (int)BitPrimitives.ReadUvar(buf, ref pos);
                if (k < slot) off += v;
                else if (k == slot) ln = v;
            }
            meta.Add((SoaV3Codec.ColNames[ci], off, ln));
        }
        return meta;
    }

    private static List<(string Name, int[] Offs, int[] Lens)> ReadColMetaAll(
        ReadOnlySpan<byte> buf, ref int pos, int nm, ulong present)
    {
        var list = new List<(string, int[], int[])>();
        ulong bits = present;
        while (bits != 0)
        {
            ulong lsb = bits & (~bits + 1);
            int ci = BitOperations.TrailingZeroCount(lsb);
            bits ^= lsb;
            int[] offs = new int[nm];
            int[] lens = new int[nm];
            int cur = 0;
            for (int k = 0; k < nm; k++)
            {
                int v = (int)BitPrimitives.ReadUvar(buf, ref pos);
                offs[k] = cur;
                lens[k] = v;
                cur += v;
            }
            list.Add((SoaV3Codec.ColNames[ci], offs, lens));
        }
        return list;
    }

    private static byte[] PackSingleFrame(Dictionary<string, byte[]> cols, out byte[]? cabac)
    {
        cols.TryGetValue("std_cabac", out cabac);
        ulong present = 0;
        var hdr = new List<byte>(64);
        hdr.AddRange(stackalloc byte[8]);
        var body = new List<byte>();
        for (int i = 0; i < SoaV3Codec.ColNames.Length; i++)
        {
            string name = SoaV3Codec.ColNames[i];
            if (name == "std_cabac") continue;
            if (cols.TryGetValue(name, out var d) && d.Length > 0)
            {
                present |= 1UL << i;
                BitPrimitives.WriteUvar(hdr, (uint)d.Length);
                body.AddRange(d);
            }
        }
        byte[] res = new byte[hdr.Count + body.Count];
        hdr.CopyTo(res, 0);
        BinaryPrimitives.WriteUInt64LittleEndian(res, present);
        body.CopyTo(res, hdr.Count);
        return res;
    }

    private static Dictionary<string, byte[]> UnpackSingleFrame(byte[] buf)
    {
        ulong present = BinaryPrimitives.ReadUInt64LittleEndian(buf);
        int pos = 8;
        var names = new List<string>();
        var lens = new List<int>();
        ulong bits = present;
        while (bits != 0)
        {
            ulong lsb = bits & (~bits + 1);
            int ci = BitOperations.TrailingZeroCount(lsb);
            bits ^= lsb;
            names.Add(SoaV3Codec.ColNames[ci]);
            lens.Add((int)BitPrimitives.ReadUvar(buf, ref pos));
        }
        var cols = new Dictionary<string, byte[]>(names.Count + 1);
        for (int i = 0; i < names.Count; i++)
        {
            cols[names[i]] = buf.AsSpan(pos, lens[i]).ToArray();
            pos += lens[i];
        }
        return cols;
    }

    private static byte[][] CompressFrames(List<(byte[] Data, bool Raw)> items, BmeBackend backend, int quality)
    {
        byte[][] outArr = new byte[items.Count][];
        if (items.Count == 0) return outArr;
        if (backend == BmeBackend.Brotli)
        {
            Parallel.For(0, items.Count, i =>
            {
                outArr[i] = items[i].Raw ? items[i].Data : CompressBrotli(items[i].Data, quality);
            });
            return outArr;
        }
        using var comp = new ThreadLocal<Compressor>(() => new Compressor(quality));
        Parallel.For(0, items.Count, i =>
        {
            outArr[i] = items[i].Raw ? items[i].Data : comp.Value!.Wrap(items[i].Data).ToArray();
        });
        return outArr;
    }

    /// <summary>
    /// Stateless single-beatmap compression using the built-in Ranked CABAC prior (0 B prior header).
    /// Ideal for KV stores, SQLite/PostgreSQL BYTEA columns, Redis, or HTTP caches.
    /// </summary>
    public static byte[] EncodeSingleMap(
        ParsedBeatmap bm,
        BmeBackend backend = BmeBackend.Zstd,
        int quality = 15,
        bool snap1e4 = false,
        bool keepConverts = false)
    {
        if (keepConverts && snap1e4)
            throw new ArgumentException("keepConverts requires exact_f64 (snap1e4 must be false).");
        var prior = CabacPrior.RankedPretrained;
        var cols = SoaV3Codec.EncodeBase(bm, snap1e4, keepConverts, out var prep, perMapPrior: null);
        if (prep.HasValue)
        {
            var st = new SoaV3Codec.StdCabacState(prior);
            var enc = new BinaryRangeEncoder(Math.Max(256, bm.HitObjects.Count * 3));
            st.EncodeMap(prep.Value, enc, shareLruSameSet: false);
            cols["std_cabac"] = enc.Finish();
        }
        byte[] baseRaw = PackSingleFrame(cols, out byte[]? cabac);
        byte[] baseComp;
        if (backend == BmeBackend.Brotli)
            baseComp = CompressBrotli(baseRaw, quality);
        else
        {
            using var comp = new Compressor(quality);
            baseComp = comp.Wrap(baseRaw).ToArray();
        }
        int cabLen = cabac?.Length ?? 0;
        byte[] blob = new byte[5 + baseComp.Length + cabLen];
        blob[0] = (byte)(backend == BmeBackend.Brotli ? 1 : 0);
        BinaryPrimitives.WriteInt32LittleEndian(blob.AsSpan(1), cabLen);
        Buffer.BlockCopy(baseComp, 0, blob, 5, baseComp.Length);
        if (cabLen > 0) Buffer.BlockCopy(cabac!, 0, blob, 5 + baseComp.Length, cabLen);
        return blob;
    }

    /// <summary>
    /// Stateless single-beatmap decompression matching <see cref="EncodeSingleMap"/>.
    /// </summary>
    public static DecodedBeatmap DecodeSingleMap(ReadOnlySpan<byte> blob)
    {
        if (blob.Length < 5) throw new InvalidDataException("Invalid single-map blob.");
        bool isBrotli = (blob[0] & 1) != 0;
        int cabacLen = BinaryPrimitives.ReadInt32LittleEndian(blob[1..]);
        int compLen = blob.Length - 5 - cabacLen;
        var compSpan = blob.Slice(5, compLen);
        byte[] baseBuf;
        if (isBrotli)
            baseBuf = DecompressBrotli(compSpan);
        else
        {
            using var dec = new Decompressor();
            baseBuf = dec.Unwrap(compSpan).ToArray();
        }
        var cols = UnpackSingleFrame(baseBuf);
        if (cabacLen > 0)
            cols["std_cabac"] = blob.Slice(5 + compLen, cabacLen).ToArray();
        return SoaV3Codec.Decode(cols, CabacPrior.RankedPretrained);
    }

    // All writers share the same disk layout. Keys always refer to original .osu bytes.
    private static byte[] GameplayIndex(byte[][] keys, uint[] group, ushort[] slot)
    {
        const int stride = KeySize + 6;
        var data = new byte[checked(keys.Length * stride)];
        int[] order = Enumerable.Range(0, keys.Length).ToArray();
        Array.Sort(order, (x, y) => keys[x].AsSpan().SequenceCompareTo(keys[y]));
        for (int k = 0; k < order.Length; k++)
        {
            int i = order[k];
            if (keys[i].Length != KeySize) throw new ArgumentException("Expected SHA-256 of original .osu bytes.");
            var row = data.AsSpan(k * stride, stride);
            keys[i].CopyTo(row);
            BinaryPrimitives.WriteUInt32LittleEndian(row[KeySize..], group[i]);
            BinaryPrimitives.WriteUInt16LittleEndian(row[(KeySize + 4)..], slot[i]);
        }
        return data;
    }

    internal static void VerifyRawKey(ReadOnlySpan<byte> key, ReadOnlySpan<byte> raw)
    {
        Span<byte> actual = stackalloc byte[KeySize];
        SHA256.HashData(raw, actual);
        if (!actual.SequenceEqual(key))
            throw new InvalidDataException("Fallback bytes do not match their SHA-256 key.");
    }

    private static byte[] FallbackIndex(byte[][] sortedKeys, byte[][] compressed, ref long payloadBytes)
    {
        const int stride = KeySize + 12;
        var data = new byte[checked(sortedKeys.Length * stride)];
        for (int i = 0; i < sortedKeys.Length; i++)
        {
            if (sortedKeys[i].Length != KeySize) throw new ArgumentException("Expected SHA-256 of original .osu bytes.");
            var row = data.AsSpan(i * stride, stride);
            sortedKeys[i].CopyTo(row);
            BinaryPrimitives.WriteUInt64LittleEndian(row[KeySize..], (ulong)payloadBytes);
            BinaryPrimitives.WriteUInt32LittleEndian(row[(KeySize + 8)..], (uint)compressed[i].Length);
            payloadBytes += compressed[i].Length;
        }
        return data;
    }

    /// <summary>Low-level BME3 writer. Supply the SHA-256 of each original file, before parsing.</summary>
    public static BmeV2Stats Write(
        string outPath,
        List<(byte[] Sha256, ParsedBeatmap Bm)> entries,
        BmeLayout layout = BmeLayout.GroupPcol,
        BmeBackend backend = BmeBackend.Brotli,
        int quality = 11,
        int groupSize = 64,
        bool snap1e4 = false,
        bool keepConverts = false,
        bool groupCabac = false,
        List<(byte[] Sha256, byte[] Raw)>? aspireFallback = null,
        BmePriorMode priorMode = BmePriorMode.Pretrained)
    {
        if (keepConverts && snap1e4)
            throw new ArgumentException("keepConverts requires exact_f64 (snap1e4 must be false).");
        if (groupSize is < 1 or > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(groupSize));
        if (layout == BmeLayout.PerMap && groupCabac)
            throw new ArgumentException("groupCabac requires GroupPcol layout.");

        // Sort by (Mode, Mode==3 ? KeyCount : 0, BeatmapSetId, BeatmapId)
        entries.Sort((a, b) =>
        {
            int c = a.Bm.Mode.CompareTo(b.Bm.Mode);
            if (c != 0) return c;
            if (a.Bm.Mode == 3)
            {
                c = a.Bm.KeyCount.CompareTo(b.Bm.KeyCount);
                if (c != 0) return c;
            }
            c = a.Bm.BeatmapSetId.CompareTo(b.Bm.BeatmapSetId);
            return c != 0 ? c : a.Bm.BeatmapId.CompareTo(b.Bm.BeatmapId);
        });

        int nMaps = entries.Count;
        var colList = new Dictionary<string, byte[]>[nMaps];
        var stdPreps = new SoaV3Codec.StdPrep?[nMaps];

        // Stage 1: Encode all non-CABAC columns in parallel
        Parallel.For(0, nMaps, i =>
        {
            colList[i] = SoaV3Codec.EncodeBase(entries[i].Bm, snap1e4, keepConverts, out var prep, perMapPrior: null);
            stdPreps[i] = prep;
        });

        // Stage 2: Train static CabacPrior on Mode 0 maps (fast parallel count pass over up to 4,000 maps!)
        var stdIndices = new List<int>(nMaps);
        for (int i = 0; i < nMaps; i++) if (stdPreps[i].HasValue) stdIndices.Add(i);

        byte[] priorComp = [];
        CabacPrior prior;
        bool useBuiltInPrior = priorMode == BmePriorMode.Pretrained && stdIndices.Count > 0;
        if (useBuiltInPrior)
        {
            prior = CabacPrior.RankedPretrained;
        }
        else if (stdIndices.Count > 0)
        {
            int step = Math.Max(1, stdIndices.Count / 4000);
            var sampleIdx = new List<int>(4000);
            for (int k = 0; k < stdIndices.Count; k += step) sampleIdx.Add(stdIndices[k]);

            long[] totOnes = new long[CabacPrior.NumContexts];
            long[] totCnts = new long[CabacPrior.NumContexts];
            object mergeLock = new();
            var neutral = new CabacPrior();

            Parallel.For(0, sampleIdx.Count,
                () => (Ones: new long[CabacPrior.NumContexts], Cnts: new long[CabacPrior.NumContexts]),
                (k, _, local) =>
                {
                    var st = new SoaV3Codec.StdCabacState(neutral, local.Ones, local.Cnts);
                    st.EncodeMap(stdPreps[sampleIdx[k]]!.Value, null, shareLruSameSet: false);
                    return local;
                },
                local =>
                {
                    lock (mergeLock)
                    {
                        for (int c = 0; c < CabacPrior.NumContexts; c++)
                        {
                            totOnes[c] += local.Ones[c];
                            totCnts[c] += local.Cnts[c];
                        }
                    }
                });

            byte[] qPrior = CabacPrior.BuildQuantized(totOnes, totCnts);
            prior = new CabacPrior(qPrior);
            priorComp = CompressBrotli(qPrior, 11);
        }
        else
        {
            prior = new CabacPrior();
        }

        // Stage 3: Encode Mode 0 CABAC (either PerMapCabac in parallel, or GroupCabac per 64-map group!)
        uint[] locGid = new uint[nMaps];
        ushort[] locSlot = new ushort[nMaps];
        var grpCounts = new List<int>();
        var rawFrames = new List<(byte[] Data, bool Raw)>();

        if (!groupCabac)
        {
            Parallel.For(0, stdIndices.Count, k =>
            {
                int i = stdIndices[k];
                var prep = stdPreps[i]!.Value;
                var st = new SoaV3Codec.StdCabacState(prior);
                var enc = new BinaryRangeEncoder(Math.Max(256, prep.Bm.HitObjects.Count * 3));
                st.EncodeMap(prep, enc, shareLruSameSet: false);
                colList[i]["std_cabac"] = enc.Finish();
            });
        }

        if (layout == BmeLayout.PerMap)
        {
            byte[][] pmFrames = new byte[nMaps][];
            if (backend == BmeBackend.Brotli)
            {
                Parallel.For(0, nMaps, i =>
                {
                    byte[] baseRaw = PackSingleFrame(colList[i], out byte[]? cabac);
                    byte[] baseComp = CompressBrotli(baseRaw, quality);
                    int cabLen = cabac?.Length ?? 0;
                    byte[] f = new byte[4 + baseComp.Length + cabLen];
                    BinaryPrimitives.WriteInt32LittleEndian(f, cabLen);
                    Buffer.BlockCopy(baseComp, 0, f, 4, baseComp.Length);
                    if (cabLen > 0) Buffer.BlockCopy(cabac!, 0, f, 4 + baseComp.Length, cabLen);
                    pmFrames[i] = f;
                });
            }
            else
            {
                using var comp = new ThreadLocal<Compressor>(() => new Compressor(quality));
                Parallel.For(0, nMaps, i =>
                {
                    byte[] baseRaw = PackSingleFrame(colList[i], out byte[]? cabac);
                    byte[] baseComp = comp.Value!.Wrap(baseRaw).ToArray();
                    int cabLen = cabac?.Length ?? 0;
                    byte[] f = new byte[4 + baseComp.Length + cabLen];
                    BinaryPrimitives.WriteInt32LittleEndian(f, cabLen);
                    Buffer.BlockCopy(baseComp, 0, f, 4, baseComp.Length);
                    if (cabLen > 0) Buffer.BlockCopy(cabac!, 0, f, 4 + baseComp.Length, cabLen);
                    pmFrames[i] = f;
                });
            }
            for (int i = 0; i < nMaps; i++)
            {
                rawFrames.Add((pmFrames[i], true)); // Already compressed!
                locGid[i] = (uint)i;
                locSlot[i] = 0;
                grpCounts.Add(1);
            }
        }
        else
        {
            // Build groups (homogeneous by Mode; for Mania also grouped by KeyCount naturally from sort!)
            var groups = new List<List<int>>();
            int idx = 0;
            uint gid = 0;
            while (idx < nMaps)
            {
                int mode = entries[idx].Bm.Mode;
                var g = new List<int>(groupSize);
                while (idx < nMaps && entries[idx].Bm.Mode == mode && g.Count < groupSize)
                {
                    locGid[idx] = gid;
                    locSlot[idx] = (ushort)g.Count;
                    g.Add(idx);
                    idx++;
                }
                groups.Add(g);
                gid++;
            }

            // If groupCabac, encode each Mode 0 group's shared CABAC stream in parallel!
            byte[]?[] grpCabacBufs = new byte[]?[groups.Count];
            if (groupCabac)
            {
                Parallel.For(0, groups.Count, g =>
                {
                    var gm = groups[g];
                    if (entries[gm[0]].Bm.Mode != 0) return;
                    var st = new SoaV3Codec.StdCabacState(prior);
                    var enc = new BinaryRangeEncoder(gm.Count * 2048);
                    foreach (int mi in gm)
                        st.EncodeMap(stdPreps[mi]!.Value, enc, shareLruSameSet: true);
                    grpCabacBufs[g] = enc.Finish();
                });
            }

            ReadOnlySpan<byte> zero8 = [0, 0, 0, 0, 0, 0, 0, 0];
            for (int g = 0; g < groups.Count; g++)
            {
                var gm = groups[g];
                bool useGrpCab = groupCabac && entries[gm[0]].Bm.Mode == 0;
                ulong present = 0;
                foreach (int mi in gm)
                    foreach (string name in colList[mi].Keys)
                        present |= 1UL << SoaV3Codec.ColIdx[name];
                if (useGrpCab)
                    present |= 1UL << SoaV3Codec.ColIdx["std_cabac"];

                var meta = new List<byte>(gm.Count * 16);
                BitPrimitives.WriteUvar(meta, (uint)gm.Count);
                meta.Add(useGrpCab ? (byte)1 : (byte)0);
                int presPos = meta.Count;
                meta.AddRange(zero8);
                if (useGrpCab)
                {
                    foreach (int mi in gm)
                        BitPrimitives.WriteSvar(meta, entries[mi].Bm.BeatmapSetId);
                }

                var colPayloads = new List<(string Name, byte[] Data, bool Raw)>();
                ulong bits = present;
                while (bits != 0)
                {
                    ulong lsb = bits & (~bits + 1);
                    int ci = BitOperations.TrailingZeroCount(lsb);
                    bits ^= lsb;
                    string name = SoaV3Codec.ColNames[ci];
                    if (useGrpCab && name == "std_cabac")
                    {
                        for (int k = 0; k < gm.Count; k++) BitPrimitives.WriteUvar(meta, 0);
                        colPayloads.Add((name, grpCabacBufs[g]!, true));
                    }
                    else
                    {
                        int total = 0;
                        foreach (int mi in gm)
                        {
                            int ln = colList[mi].TryGetValue(name, out var d) ? d.Length : 0;
                            BitPrimitives.WriteUvar(meta, (uint)ln);
                            total += ln;
                        }
                        byte[] cat = new byte[total];
                        int cp = 0;
                        foreach (int mi in gm)
                        {
                            if (colList[mi].TryGetValue(name, out var d))
                            {
                                Buffer.BlockCopy(d, 0, cat, cp, d.Length);
                                cp += d.Length;
                            }
                        }
                        colPayloads.Add((name, cat, name == "std_cabac"));
                    }
                }
                byte[] metaArr = meta.ToArray();
                BinaryPrimitives.WriteUInt64LittleEndian(metaArr.AsSpan(presPos), present);
                rawFrames.Add((metaArr, false));
                foreach (var (_, data, raw) in colPayloads)
                    rawFrames.Add((data, raw));
                grpCounts.Add(1 + colPayloads.Count);
            }
        }

        byte[][] compFrames = CompressFrames(rawFrames, backend, quality);
        int nGroups = grpCounts.Count;

        var aspList = aspireFallback != null
            ? new List<(byte[] Sha256, byte[] Raw)>(aspireFallback)
            : new List<(byte[] Sha256, byte[] Raw)>();
        aspList.Sort((a, b) => a.Sha256.AsSpan().SequenceCompareTo(b.Sha256));
        foreach (var (key, raw) in aspList) VerifyRawKey(key, raw);
        byte[][] aspComp = CompressFrames(aspList.Select(x => (x.Raw, false)).ToList(), backend, quality);

        var idxBlob = GameplayIndex(entries.Select(e => e.Sha256).ToArray(), locGid, locSlot);

        var grpFidx = new uint[layout == BmeLayout.PerMap ? 0 : nGroups + 1];
        if (layout != BmeLayout.PerMap)
            for (int g = 0; g < nGroups; g++) grpFidx[g + 1] = grpFidx[g] + (uint)grpCounts[g];

        ulong[] frameOffs = new ulong[compFrames.Length + 1];
        long payloadBytes = 0;
        for (int fi = 0; fi < compFrames.Length; fi++)
        {
            frameOffs[fi] = (ulong)payloadBytes;
            payloadBytes += compFrames[fi].Length;
        }
        frameOffs[^1] = (ulong)payloadBytes;

        var aspBlob = FallbackIndex(aspList.Select(e => e.Sha256).ToArray(),
            aspComp, ref payloadBytes);

        byte[] blkBlob = new byte[grpFidx.Length * 4 + frameOffs.Length * 8];
        int bp = 0;
        foreach (uint v in grpFidx) { BinaryPrimitives.WriteUInt32LittleEndian(blkBlob.AsSpan(bp), v); bp += 4; }
        foreach (ulong v in frameOffs) { BinaryPrimitives.WriteUInt64LittleEndian(blkBlob.AsSpan(bp), v); bp += 8; }

        int priorLen = priorComp.Length;
        int idxOff = HeaderSize + priorLen;
        int blkOff = idxOff + idxBlob.Length;
        int aspOff = blkOff + blkBlob.Length;
        int dataOff = aspOff + aspBlob.Length;

        byte flags = (byte)(
            (snap1e4 ? 1 : 0) |
            (priorLen > 0 ? 2 : 0) |
            (keepConverts ? 4 : 0) |
            (backend == BmeBackend.Brotli ? 8 : 0) |
            (groupCabac ? 16 : 0) |
            (useBuiltInPrior ? 32 : 0));
        byte[] header = new byte[HeaderSize];
        Magic.CopyTo(header, 0);
        header[4] = (byte)layout;
        header[5] = flags;
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(6), (ushort)groupSize);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), (uint)nMaps);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12), (uint)nGroups);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16), (uint)aspList.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(20), (uint)priorLen);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(24), (uint)idxOff);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(28), (uint)blkOff);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(32), (uint)aspOff);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(36), (uint)dataOff);

        string? dir = Path.GetDirectoryName(Path.GetFullPath(outPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        using (var fs = File.Create(outPath))
        {
            fs.Write(header);
            if (priorLen > 0) fs.Write(priorComp);
            fs.Write(idxBlob);
            fs.Write(blkBlob);
            if (aspBlob.Length > 0) fs.Write(aspBlob);
            foreach (var cf in compFrames) fs.Write(cf);
            foreach (var cf in aspComp) fs.Write(cf);
        }

        long totalBytes = new FileInfo(outPath).Length;
        return new BmeV2Stats(outPath, layout, backend, quality, groupSize, snap1e4, keepConverts, groupCabac,
            nMaps, nGroups, aspList.Count, priorLen, idxBlob.Length, blkBlob.Length + aspBlob.Length, payloadBytes, totalBytes);
    }

    private static ParsedBeatmap ParseChecked(byte[] raw, MapStub stub, bool keepConverts)
    {
        Span<byte> actual = stackalloc byte[KeySize];
        SHA256.HashData(raw, actual);
        if (!actual.SequenceEqual(stub.Sha256))
            throw new InvalidDataException($"ZIP entry {stub.EntryIdx} changed between passes.");
        return OsuParser.Parse(raw, stub.Bid, keepConverts);
    }

    private readonly record struct MapStub(int EntryIdx, int Bid, int Mode, int KeyCount, int SetId, byte[] Sha256);

    /// <summary>
    /// Low-memory two-pass streaming BME3 packer directly from a .zip of .osu files.
    /// Keeps peak RAM under ~300-500 MiB even for 200,000+ beatmaps (5+ GiB raw).
    /// </summary>
    public static BmeV2ZipPackResult WriteFromZip(
        string inZip,
        string outPath,
        BmeLayout layout = BmeLayout.GroupPcol,
        BmeBackend backend = BmeBackend.Brotli,
        int quality = 11,
        int groupSize = 64,
        bool snap1e4 = false,
        bool keepConverts = false,
        bool groupCabac = false,
        bool aspireFallback = false,
        BmePriorMode priorMode = BmePriorMode.Pretrained)
    {
        if (keepConverts && snap1e4)
            throw new ArgumentException("keepConverts requires exact_f64 (snap1e4 must be false).");
        if (groupSize is < 1 or > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(groupSize));
        if (layout == BmeLayout.PerMap && groupCabac)
            throw new ArgumentException("groupCabac requires GroupPcol layout.");

        var sw1 = Stopwatch.StartNew();
        bool trainPrior = priorMode == BmePriorMode.Train;
        int totalOsuEntries = 0;
        if (trainPrior)
        {
            using var zScan = ZipFile.OpenRead(inZip);
            foreach (var e in zScan.Entries)
                if (e.FullName.EndsWith(".osu", StringComparison.OrdinalIgnoreCase))
                    totalOsuEntries++;
        }

        int priorStride = Math.Max(1, totalOsuEntries / 6000);
        var cleanBag = new ConcurrentBag<MapStub>();
        var aspBag = new ConcurrentBag<(byte[] Sha256, byte[] Comp)>();
        var reasons = new ConcurrentDictionary<string, int>();
        long rawClean = 0, rawAspire = 0;
        int stdSeen = 0;

        long[]? totOnes = trainPrior ? new long[CabacPrior.NumContexts] : null;
        long[]? totCnts = trainPrior ? new long[CabacPrior.NumContexts] : null;
        object mergeLock = new();
        var neutral = trainPrior ? new CabacPrior() : null;

        int workers = Math.Max(1, Environment.ProcessorCount);
        using (var queue = new BlockingCollection<(int EntryIdx, int Bid, byte[] Raw)>(256))
        {
            var tasks = Enumerable.Range(0, workers).Select(_ => Task.Run(() =>
            {
                long[]? localOnes = trainPrior ? new long[CabacPrior.NumContexts] : null;
                long[]? localCnts = trainPrior ? new long[CabacPrior.NumContexts] : null;
                bool anyPrior = false;
                using Compressor? zcomp = backend == BmeBackend.Zstd ? new Compressor(quality) : null;

                foreach (var (entryIdx, bid, raw) in queue.GetConsumingEnumerable())
                {
                    byte[] sha256 = SHA256.HashData(raw);
                    var bm = OsuParser.Parse(raw, bid, keepConverts);
                    string? reason = OsuParser.AspireReason(bm);
                    if (reason != null)
                    {
                        reasons.AddOrUpdate(reason, 1, (_, c) => c + 1);
                        Interlocked.Add(ref rawAspire, raw.Length);
                        if (aspireFallback)
                        {
                            byte[] comp = backend == BmeBackend.Brotli
                                ? CompressBrotli(raw, quality)
                                : zcomp!.Wrap(raw).ToArray();
                            aspBag.Add((sha256, comp));
                        }
                    }
                    else
                    {
                        Interlocked.Add(ref rawClean, raw.Length);
                        cleanBag.Add(new MapStub(entryIdx, bid, bm.Mode, bm.KeyCount, bm.BeatmapSetId, sha256));
                        if (bm.Mode == 0)
                        {
                            int sIdx = Interlocked.Increment(ref stdSeen) - 1;
                            if (trainPrior && (sIdx % priorStride) == 0)
                            {
                                SoaV3Codec.EncodeBase(bm, snap1e4, keepConverts, out var prep, perMapPrior: null);
                                if (prep.HasValue)
                                {
                                    var st = new SoaV3Codec.StdCabacState(neutral!, localOnes!, localCnts!);
                                    st.EncodeMap(prep.Value, null, shareLruSameSet: false);
                                    anyPrior = true;
                                }
                            }
                        }
                    }
                }

                if (anyPrior)
                {
                    lock (mergeLock)
                    {
                        for (int c = 0; c < CabacPrior.NumContexts; c++)
                        {
                            totOnes![c] += localOnes![c];
                            totCnts![c] += localCnts![c];
                        }
                    }
                }
            })).ToArray();

            using (var zip = ZipFile.OpenRead(inZip))
            {
                var entries = zip.Entries;
                for (int ei = 0; ei < entries.Count; ei++)
                {
                    var entry = entries[ei];
                    if (!entry.FullName.EndsWith(".osu", StringComparison.OrdinalIgnoreCase))
                        continue;
                    byte[] raw = new byte[entry.Length];
                    using (var es = entry.Open())
                        es.ReadExactly(raw);
                    string stem = Path.GetFileNameWithoutExtension(entry.FullName);
                    int bid = int.TryParse(stem, out int parsedId) ? parsedId : 0;
                    queue.Add((ei, bid, raw));
                }
            }
            queue.CompleteAdding();
            Task.WaitAll(tasks);
        }

        byte[] priorComp = [];
        CabacPrior prior;
        bool useBuiltInPrior = !trainPrior && stdSeen > 0;
        if (useBuiltInPrior)
        {
            prior = CabacPrior.RankedPretrained;
        }
        else if (stdSeen > 0)
        {
            byte[] qPrior = CabacPrior.BuildQuantized(totOnes!, totCnts!);
            prior = new CabacPrior(qPrior);
            priorComp = CompressBrotli(qPrior, 11);
        }
        else
        {
            prior = new CabacPrior();
        }

        var stubs = cleanBag.ToArray();
        Array.Sort(stubs, (a, b) =>
        {
            int c = a.Mode.CompareTo(b.Mode);
            if (c != 0) return c;
            if (a.Mode == 3)
            {
                c = a.KeyCount.CompareTo(b.KeyCount);
                if (c != 0) return c;
            }
            c = a.SetId.CompareTo(b.SetId);
            if (c != 0) return c;
            c = a.Bid.CompareTo(b.Bid);
            return c != 0 ? c : a.EntryIdx.CompareTo(b.EntryIdx);
        });

        int nMaps = stubs.Length;
        uint[] locGid = new uint[nMaps];
        ushort[] locSlot = new ushort[nMaps];
        var groups = new List<(int Start, int Count)>();

        if (layout == BmeLayout.PerMap)
        {
            for (int i = 0; i < nMaps; i++)
            {
                locGid[i] = (uint)i;
                locSlot[i] = 0;
            }
        }
        else
        {
            int idx = 0;
            uint gid = 0;
            while (idx < nMaps)
            {
                int mode = stubs[idx].Mode;
                int start = idx;
                int cnt = 0;
                while (idx < nMaps && stubs[idx].Mode == mode && cnt < groupSize)
                {
                    locGid[idx] = gid;
                    locSlot[idx] = (ushort)cnt;
                    idx++;
                    cnt++;
                }
                groups.Add((start, cnt));
                gid++;
            }
        }

        double pass1Sec = sw1.Elapsed.TotalSeconds;
        var sw2 = Stopwatch.StartNew();

        string? outDir = Path.GetDirectoryName(Path.GetFullPath(outPath));
        if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);
        string tmpPayloadPath = outPath + ".payload.tmp";

        var grpCounts = new List<int>(layout == BmeLayout.PerMap ? nMaps : groups.Count);
        var frameOffsList = new List<ulong>(layout == BmeLayout.PerMap ? nMaps + 1 : groups.Count * 16 + 1);
        long payloadBytes = 0;

        try
        {
            using (var payloadFs = new FileStream(tmpPayloadPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            using (var zip = ZipFile.OpenRead(inZip))
            using (var zcompTls = backend == BmeBackend.Zstd ? new ThreadLocal<Compressor>(() => new Compressor(quality)) : null)
            {
                var zipEntries = zip.Entries;

                if (layout == BmeLayout.PerMap)
                {
                    const int batchSize = 512;
                    for (int bStart = 0; bStart < nMaps; bStart += batchSize)
                    {
                        int bLen = Math.Min(batchSize, nMaps - bStart);
                        var readOrder = new (int EntryIdx, int LocalIdx)[bLen];
                        for (int k = 0; k < bLen; k++)
                            readOrder[k] = (stubs[bStart + k].EntryIdx, k);
                        Array.Sort(readOrder, (a, b) => a.EntryIdx.CompareTo(b.EntryIdx));

                        byte[][] rawBatch = new byte[bLen][];
                        for (int k = 0; k < bLen; k++)
                        {
                            var ze = zipEntries[readOrder[k].EntryIdx];
                            byte[] buf = new byte[ze.Length];
                            using var es = ze.Open();
                            es.ReadExactly(buf);
                            rawBatch[readOrder[k].LocalIdx] = buf;
                        }

                        byte[][] compBatch = new byte[bLen][];
                        Parallel.For(0, bLen, k =>
                        {
                            var stub = stubs[bStart + k];
                            var bm = ParseChecked(rawBatch[k], stub, keepConverts);
                            rawBatch[k] = [];
                            var cols = SoaV3Codec.EncodeBase(bm, snap1e4, keepConverts, out var prep, perMapPrior: null);
                            if (prep.HasValue)
                            {
                                var st = new SoaV3Codec.StdCabacState(prior);
                                var enc = new BinaryRangeEncoder(Math.Max(256, bm.HitObjects.Count * 3));
                                st.EncodeMap(prep.Value, enc, shareLruSameSet: false);
                                cols["std_cabac"] = enc.Finish();
                            }
                            byte[] baseRaw = PackSingleFrame(cols, out byte[]? cabac);
                            byte[] baseComp = backend == BmeBackend.Brotli
                                ? CompressBrotli(baseRaw, quality)
                                : zcompTls!.Value!.Wrap(baseRaw).ToArray();
                            int cabLen = cabac?.Length ?? 0;
                            byte[] f = new byte[4 + baseComp.Length + cabLen];
                            BinaryPrimitives.WriteInt32LittleEndian(f, cabLen);
                            Buffer.BlockCopy(baseComp, 0, f, 4, baseComp.Length);
                            if (cabLen > 0) Buffer.BlockCopy(cabac!, 0, f, 4 + baseComp.Length, cabLen);
                            compBatch[k] = f;
                        });

                        for (int k = 0; k < bLen; k++)
                        {
                            frameOffsList.Add((ulong)payloadBytes);
                            payloadFs.Write(compBatch[k]);
                            payloadBytes += compBatch[k].Length;
                            grpCounts.Add(1);
                        }
                    }
                }
                else
                {
                    int batchGroups = Math.Max(Environment.ProcessorCount, Math.Min(64, 2048 / Math.Max(1, groupSize)));
                    for (int gStart = 0; gStart < groups.Count; gStart += batchGroups)
                    {
                        int gLen = Math.Min(batchGroups, groups.Count - gStart);
                        int mapStart = groups[gStart].Start;
                        int lastG = gStart + gLen - 1;
                        int mapCount = (groups[lastG].Start + groups[lastG].Count) - mapStart;

                        var readOrder = new (int EntryIdx, int LocalIdx)[mapCount];
                        for (int k = 0; k < mapCount; k++)
                            readOrder[k] = (stubs[mapStart + k].EntryIdx, k);
                        Array.Sort(readOrder, (a, b) => a.EntryIdx.CompareTo(b.EntryIdx));

                        byte[][] rawBatch = new byte[mapCount][];
                        for (int k = 0; k < mapCount; k++)
                        {
                            var ze = zipEntries[readOrder[k].EntryIdx];
                            byte[] buf = new byte[ze.Length];
                            using var es = ze.Open();
                            es.ReadExactly(buf);
                            rawBatch[readOrder[k].LocalIdx] = buf;
                        }

                        byte[][][] grpCompFrames = new byte[gLen][][];
                        Parallel.For(0, gLen, bg =>
                        {
                            var (gs, gc) = groups[gStart + bg];
                            int localBase = gs - mapStart;
                            var gCols = new Dictionary<string, byte[]>[gc];
                            var gPreps = new SoaV3Codec.StdPrep?[gc];
                            int mode = stubs[gs].Mode;
                            bool useGrpCab = groupCabac && mode == 0;

                            for (int m = 0; m < gc; m++)
                            {
                                var stub = stubs[gs + m];
                                var bm = ParseChecked(rawBatch[localBase + m], stub, keepConverts);
                                rawBatch[localBase + m] = [];
                                gCols[m] = SoaV3Codec.EncodeBase(bm, snap1e4, keepConverts, out var prep, perMapPrior: null);
                                gPreps[m] = prep;
                                if (!useGrpCab && prep.HasValue)
                                {
                                    var st = new SoaV3Codec.StdCabacState(prior);
                                    var enc = new BinaryRangeEncoder(Math.Max(256, bm.HitObjects.Count * 3));
                                    st.EncodeMap(prep.Value, enc, shareLruSameSet: false);
                                    gCols[m]["std_cabac"] = enc.Finish();
                                    gPreps[m] = null;
                                }
                            }

                            byte[]? grpCabac = null;
                            if (useGrpCab)
                            {
                                var st = new SoaV3Codec.StdCabacState(prior);
                                var enc = new BinaryRangeEncoder(gc * 2048);
                                for (int m = 0; m < gc; m++)
                                    st.EncodeMap(gPreps[m]!.Value, enc, shareLruSameSet: true);
                                grpCabac = enc.Finish();
                            }

                            ulong present = 0;
                            for (int m = 0; m < gc; m++)
                                foreach (string name in gCols[m].Keys)
                                    present |= 1UL << SoaV3Codec.ColIdx[name];
                            if (useGrpCab)
                                present |= 1UL << SoaV3Codec.ColIdx["std_cabac"];

                            Span<byte> zero8 = stackalloc byte[8];
                            zero8.Clear();
                            var meta = new List<byte>(gc * 16);
                            BitPrimitives.WriteUvar(meta, (uint)gc);
                            meta.Add(useGrpCab ? (byte)1 : (byte)0);
                            int presPos = meta.Count;
                            meta.AddRange(zero8);
                            if (useGrpCab)
                            {
                                for (int m = 0; m < gc; m++)
                                    BitPrimitives.WriteSvar(meta, stubs[gs + m].SetId);
                            }

                            var colPayloads = new List<(byte[] Data, bool Raw)>(16);
                            ulong bits = present;
                            while (bits != 0)
                            {
                                ulong lsb = bits & (~bits + 1);
                                int ci = BitOperations.TrailingZeroCount(lsb);
                                bits ^= lsb;
                                string name = SoaV3Codec.ColNames[ci];
                                if (useGrpCab && name == "std_cabac")
                                {
                                    for (int m = 0; m < gc; m++) BitPrimitives.WriteUvar(meta, 0);
                                    colPayloads.Add((grpCabac!, true));
                                }
                                else
                                {
                                    int total = 0;
                                    for (int m = 0; m < gc; m++)
                                    {
                                        int ln = gCols[m].TryGetValue(name, out var d) ? d.Length : 0;
                                        BitPrimitives.WriteUvar(meta, (uint)ln);
                                        total += ln;
                                    }
                                    byte[] cat = new byte[total];
                                    int cp = 0;
                                    for (int m = 0; m < gc; m++)
                                    {
                                        if (gCols[m].TryGetValue(name, out var d))
                                        {
                                            Buffer.BlockCopy(d, 0, cat, cp, d.Length);
                                            cp += d.Length;
                                        }
                                    }
                                    colPayloads.Add((cat, name == "std_cabac"));
                                }
                            }

                            byte[] metaArr = meta.ToArray();
                            BinaryPrimitives.WriteUInt64LittleEndian(metaArr.AsSpan(presPos), present);

                            byte[][] frames = new byte[1 + colPayloads.Count][];
                            frames[0] = backend == BmeBackend.Brotli
                                ? CompressBrotli(metaArr, quality)
                                : zcompTls!.Value!.Wrap(metaArr).ToArray();
                            for (int ci = 0; ci < colPayloads.Count; ci++)
                            {
                                var (data, isRaw) = colPayloads[ci];
                                frames[1 + ci] = isRaw
                                    ? data
                                    : (backend == BmeBackend.Brotli
                                        ? CompressBrotli(data, quality)
                                        : zcompTls!.Value!.Wrap(data).ToArray());
                            }
                            grpCompFrames[bg] = frames;
                        });

                        for (int bg = 0; bg < gLen; bg++)
                        {
                            var frames = grpCompFrames[bg];
                            for (int fi = 0; fi < frames.Length; fi++)
                            {
                                frameOffsList.Add((ulong)payloadBytes);
                                payloadFs.Write(frames[fi]);
                                payloadBytes += frames[fi].Length;
                            }
                            grpCounts.Add(frames.Length);
                        }
                    }
                }
            }

            frameOffsList.Add((ulong)payloadBytes);
            int nGroups = grpCounts.Count;

            var aspList = aspBag.ToList();
            aspList.Sort((a, b) => a.Sha256.AsSpan().SequenceCompareTo(b.Sha256));

            var idxBlob = GameplayIndex(stubs.Select(e => e.Sha256).ToArray(), locGid, locSlot);

            var grpFidx = new uint[layout == BmeLayout.PerMap ? 0 : nGroups + 1];
            if (layout != BmeLayout.PerMap)
                for (int g = 0; g < nGroups; g++) grpFidx[g + 1] = grpFidx[g] + (uint)grpCounts[g];

            var aspBlob = FallbackIndex(aspList.Select(e => e.Sha256).ToArray(),
                aspList.Select(e => e.Comp).ToArray(), ref payloadBytes);

            byte[] blkBlob = new byte[grpFidx.Length * 4 + frameOffsList.Count * 8];
            int bp = 0;
            foreach (uint v in grpFidx) { BinaryPrimitives.WriteUInt32LittleEndian(blkBlob.AsSpan(bp), v); bp += 4; }
            foreach (ulong v in frameOffsList) { BinaryPrimitives.WriteUInt64LittleEndian(blkBlob.AsSpan(bp), v); bp += 8; }

            int priorLen = priorComp.Length;
            int idxOff = HeaderSize + priorLen;
            int blkOff = idxOff + idxBlob.Length;
            int aspOff = blkOff + blkBlob.Length;
            int dataOff = aspOff + aspBlob.Length;

            byte flags = (byte)(
                (snap1e4 ? 1 : 0) |
                (priorLen > 0 ? 2 : 0) |
                (keepConverts ? 4 : 0) |
                (backend == BmeBackend.Brotli ? 8 : 0) |
                (groupCabac ? 16 : 0) |
                (useBuiltInPrior ? 32 : 0));
            byte[] header = new byte[HeaderSize];
            Magic.CopyTo(header, 0);
            header[4] = (byte)layout;
            header[5] = flags;
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(6), (ushort)groupSize);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), (uint)nMaps);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12), (uint)nGroups);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16), (uint)aspList.Count);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(20), (uint)priorLen);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(24), (uint)idxOff);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(28), (uint)blkOff);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(32), (uint)aspOff);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(36), (uint)dataOff);

            using (var fs = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            {
                fs.Write(header);
                if (priorLen > 0) fs.Write(priorComp);
                fs.Write(idxBlob);
                fs.Write(blkBlob);
                if (aspBlob.Length > 0) fs.Write(aspBlob);
                using (var pIn = new FileStream(tmpPayloadPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
                    pIn.CopyTo(fs, 1 << 20);
                foreach (var (_, comp) in aspList) fs.Write(comp);
            }

            double pass2Sec = sw2.Elapsed.TotalSeconds;
            long totalBytes = new FileInfo(outPath).Length;
            var stats = new BmeV2Stats(outPath, layout, backend, quality, groupSize, snap1e4, keepConverts, groupCabac,
                nMaps, nGroups, aspList.Count, priorLen, idxBlob.Length, blkBlob.Length + aspBlob.Length, payloadBytes, totalBytes);
            return new BmeV2ZipPackResult(
                stats, rawClean, rawAspire, pass1Sec, pass2Sec,
                reasons.OrderByDescending(kv => kv.Value).ToDictionary(kv => kv.Key, kv => kv.Value));
        }
        finally
        {
            if (File.Exists(tmpPayloadPath))
                File.Delete(tmpPayloadPath);
        }
    }

    public readonly record struct StreamEntry(
        byte[] Sha256,
        int Mode,
        int KeyCount,
        int SetId,
        int Bid,
        int SourceOrder,
        Func<ParsedBeatmap> LoadMap);

    /// <summary>
    /// Low-memory streaming BME3 writer from arbitrary map loaders (used by BeatmapStore compaction).
    /// Accepts original SHA-256 keys and uses the built-in Ranked pretrained prior.
    /// </summary>
    public static BmeV2Stats WriteStreaming(
        string outPath,
        List<StreamEntry> entries,
        List<(byte[] Sha256, Func<byte[]> LoadRaw)>? aspireFallback = null,
        BmeLayout layout = BmeLayout.GroupPcol,
        BmeBackend backend = BmeBackend.Zstd,
        int quality = 15,
        int groupSize = 64,
        bool snap1e4 = false,
        bool keepConverts = false,
        bool groupCabac = false)
    {
        if (keepConverts && snap1e4)
            throw new ArgumentException("keepConverts requires exact_f64 (snap1e4 must be false).");
        if (groupSize is < 1 or > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(groupSize));
        if (layout == BmeLayout.PerMap && groupCabac)
            throw new ArgumentException("groupCabac requires GroupPcol layout.");

        entries.Sort((a, b) =>
        {
            int c = a.Mode.CompareTo(b.Mode);
            if (c != 0) return c;
            if (a.Mode == 3)
            {
                c = a.KeyCount.CompareTo(b.KeyCount);
                if (c != 0) return c;
            }
            c = a.SetId.CompareTo(b.SetId);
            if (c != 0) return c;
            c = a.Bid.CompareTo(b.Bid);
            return c != 0 ? c : a.SourceOrder.CompareTo(b.SourceOrder);
        });

        int nMaps = entries.Count;
        bool hasStd = entries.Any(e => e.Mode == 0);
        bool useBuiltInPrior = hasStd;
        CabacPrior prior = hasStd ? CabacPrior.RankedPretrained : new CabacPrior();

        uint[] locGid = new uint[nMaps];
        ushort[] locSlot = new ushort[nMaps];
        var groups = new List<(int Start, int Count)>();

        if (layout == BmeLayout.PerMap)
        {
            for (int i = 0; i < nMaps; i++) { locGid[i] = (uint)i; locSlot[i] = 0; }
        }
        else
        {
            int idx = 0;
            uint gid = 0;
            while (idx < nMaps)
            {
                int mode = entries[idx].Mode;
                int start = idx, cnt = 0;
                while (idx < nMaps && entries[idx].Mode == mode && cnt < groupSize)
                {
                    locGid[idx] = gid;
                    locSlot[idx] = (ushort)cnt;
                    idx++;
                    cnt++;
                }
                groups.Add((start, cnt));
                gid++;
            }
        }

        string? outDir = Path.GetDirectoryName(Path.GetFullPath(outPath));
        if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);
        string tmpPayloadPath = outPath + ".payload.tmp";

        var grpCounts = new List<int>(layout == BmeLayout.PerMap ? nMaps : groups.Count);
        var frameOffsList = new List<ulong>(layout == BmeLayout.PerMap ? nMaps + 1 : groups.Count * 16 + 1);
        long payloadBytes = 0;

        try
        {
            using (var payloadFs = new FileStream(tmpPayloadPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            using (var zcompTls = backend == BmeBackend.Zstd ? new ThreadLocal<Compressor>(() => new Compressor(quality)) : null)
            {
                if (layout == BmeLayout.PerMap)
                {
                    const int batchSize = 256;
                    for (int bStart = 0; bStart < nMaps; bStart += batchSize)
                    {
                        int bLen = Math.Min(batchSize, nMaps - bStart);
                        byte[][] compBatch = new byte[bLen][];
                        Parallel.For(0, bLen, k =>
                        {
                            var bm = entries[bStart + k].LoadMap();
                            var cols = SoaV3Codec.EncodeBase(bm, snap1e4, keepConverts, out var prep, perMapPrior: null);
                            if (prep.HasValue)
                            {
                                var st = new SoaV3Codec.StdCabacState(prior);
                                var enc = new BinaryRangeEncoder(Math.Max(256, bm.HitObjects.Count * 3));
                                st.EncodeMap(prep.Value, enc, shareLruSameSet: false);
                                cols["std_cabac"] = enc.Finish();
                            }
                            byte[] baseRaw = PackSingleFrame(cols, out byte[]? cabac);
                            byte[] baseComp = backend == BmeBackend.Brotli
                                ? CompressBrotli(baseRaw, quality)
                                : zcompTls!.Value!.Wrap(baseRaw).ToArray();
                            int cabLen = cabac?.Length ?? 0;
                            byte[] f = new byte[4 + baseComp.Length + cabLen];
                            BinaryPrimitives.WriteInt32LittleEndian(f, cabLen);
                            Buffer.BlockCopy(baseComp, 0, f, 4, baseComp.Length);
                            if (cabLen > 0) Buffer.BlockCopy(cabac!, 0, f, 4 + baseComp.Length, cabLen);
                            compBatch[k] = f;
                        });
                        for (int k = 0; k < bLen; k++)
                        {
                            frameOffsList.Add((ulong)payloadBytes);
                            payloadFs.Write(compBatch[k]);
                            payloadBytes += compBatch[k].Length;
                            grpCounts.Add(1);
                        }
                    }
                }
                else
                {
                    int batchGroups = Math.Max(Environment.ProcessorCount, Math.Min(32, 1024 / Math.Max(1, groupSize)));
                    for (int gStart = 0; gStart < groups.Count; gStart += batchGroups)
                    {
                        int gLen = Math.Min(batchGroups, groups.Count - gStart);
                        byte[][][] grpCompFrames = new byte[gLen][][];
                        Parallel.For(0, gLen, bg =>
                        {
                            var (gs, gc) = groups[gStart + bg];
                            var gCols = new Dictionary<string, byte[]>[gc];
                            var gPreps = new SoaV3Codec.StdPrep?[gc];
                            int mode = entries[gs].Mode;
                            bool useGrpCab = groupCabac && mode == 0;

                            for (int m = 0; m < gc; m++)
                            {
                                var bm = entries[gs + m].LoadMap();
                                gCols[m] = SoaV3Codec.EncodeBase(bm, snap1e4, keepConverts, out var prep, perMapPrior: null);
                                gPreps[m] = prep;
                                if (!useGrpCab && prep.HasValue)
                                {
                                    var st = new SoaV3Codec.StdCabacState(prior);
                                    var enc = new BinaryRangeEncoder(Math.Max(256, bm.HitObjects.Count * 3));
                                    st.EncodeMap(prep.Value, enc, shareLruSameSet: false);
                                    gCols[m]["std_cabac"] = enc.Finish();
                                    gPreps[m] = null;
                                }
                            }

                            byte[]? grpCabac = null;
                            if (useGrpCab)
                            {
                                var st = new SoaV3Codec.StdCabacState(prior);
                                var enc = new BinaryRangeEncoder(gc * 2048);
                                for (int m = 0; m < gc; m++)
                                    st.EncodeMap(gPreps[m]!.Value, enc, shareLruSameSet: true);
                                grpCabac = enc.Finish();
                            }

                            ulong present = 0;
                            for (int m = 0; m < gc; m++)
                                foreach (string name in gCols[m].Keys)
                                    present |= 1UL << SoaV3Codec.ColIdx[name];
                            if (useGrpCab)
                                present |= 1UL << SoaV3Codec.ColIdx["std_cabac"];

                            Span<byte> zero8 = stackalloc byte[8];
                            zero8.Clear();
                            var meta = new List<byte>(gc * 16);
                            BitPrimitives.WriteUvar(meta, (uint)gc);
                            meta.Add(useGrpCab ? (byte)1 : (byte)0);
                            int presPos = meta.Count;
                            meta.AddRange(zero8);
                            if (useGrpCab)
                                for (int m = 0; m < gc; m++)
                                    BitPrimitives.WriteSvar(meta, entries[gs + m].SetId);

                            var colPayloads = new List<(byte[] Data, bool Raw)>(16);
                            ulong bits = present;
                            while (bits != 0)
                            {
                                ulong lsb = bits & (~bits + 1);
                                int ci = BitOperations.TrailingZeroCount(lsb);
                                bits ^= lsb;
                                string name = SoaV3Codec.ColNames[ci];
                                if (useGrpCab && name == "std_cabac")
                                {
                                    for (int m = 0; m < gc; m++) BitPrimitives.WriteUvar(meta, 0);
                                    colPayloads.Add((grpCabac!, true));
                                }
                                else
                                {
                                    int total = 0;
                                    for (int m = 0; m < gc; m++)
                                    {
                                        int ln = gCols[m].TryGetValue(name, out var d) ? d.Length : 0;
                                        BitPrimitives.WriteUvar(meta, (uint)ln);
                                        total += ln;
                                    }
                                    byte[] cat = new byte[total];
                                    int cp = 0;
                                    for (int m = 0; m < gc; m++)
                                    {
                                        if (gCols[m].TryGetValue(name, out var d))
                                        {
                                            Buffer.BlockCopy(d, 0, cat, cp, d.Length);
                                            cp += d.Length;
                                        }
                                    }
                                    colPayloads.Add((cat, name == "std_cabac"));
                                }
                            }

                            byte[] metaArr = meta.ToArray();
                            BinaryPrimitives.WriteUInt64LittleEndian(metaArr.AsSpan(presPos), present);

                            byte[][] frames = new byte[1 + colPayloads.Count][];
                            frames[0] = backend == BmeBackend.Brotli
                                ? CompressBrotli(metaArr, quality)
                                : zcompTls!.Value!.Wrap(metaArr).ToArray();
                            for (int ci = 0; ci < colPayloads.Count; ci++)
                            {
                                var (data, isRaw) = colPayloads[ci];
                                frames[1 + ci] = isRaw
                                    ? data
                                    : (backend == BmeBackend.Brotli
                                        ? CompressBrotli(data, quality)
                                        : zcompTls!.Value!.Wrap(data).ToArray());
                            }
                            grpCompFrames[bg] = frames;
                        });

                        for (int bg = 0; bg < gLen; bg++)
                        {
                            var frames = grpCompFrames[bg];
                            for (int fi = 0; fi < frames.Length; fi++)
                            {
                                frameOffsList.Add((ulong)payloadBytes);
                                payloadFs.Write(frames[fi]);
                                payloadBytes += frames[fi].Length;
                            }
                            grpCounts.Add(frames.Length);
                        }
                    }
                }
            }

            frameOffsList.Add((ulong)payloadBytes);
            int nGroups = grpCounts.Count;

            var aspList = new List<(byte[] Sha256, byte[] Comp)>();
            if (aspireFallback != null && aspireFallback.Count > 0)
            {
                var sortedAsp = new List<(byte[] Sha256, Func<byte[]> LoadRaw)>(aspireFallback);
                sortedAsp.Sort((a, b) => a.Sha256.AsSpan().SequenceCompareTo(b.Sha256));
                byte[][] aspComps = new byte[sortedAsp.Count][];
                Parallel.For(0, sortedAsp.Count, ai =>
                {
                    byte[] raw = sortedAsp[ai].LoadRaw();
                    VerifyRawKey(sortedAsp[ai].Sha256, raw);
                    aspComps[ai] = CompressRawPayload(raw, backend, quality);
                });
                for (int ai = 0; ai < sortedAsp.Count; ai++)
                    aspList.Add((sortedAsp[ai].Sha256, aspComps[ai]));
            }

            var idxBlob = GameplayIndex(entries.Select(e => e.Sha256).ToArray(), locGid, locSlot);

            var grpFidx = new uint[layout == BmeLayout.PerMap ? 0 : nGroups + 1];
            if (layout != BmeLayout.PerMap)
                for (int g = 0; g < nGroups; g++) grpFidx[g + 1] = grpFidx[g] + (uint)grpCounts[g];

            var aspBlob = FallbackIndex(aspList.Select(e => e.Sha256).ToArray(),
                aspList.Select(e => e.Comp).ToArray(), ref payloadBytes);

            byte[] blkBlob = new byte[grpFidx.Length * 4 + frameOffsList.Count * 8];
            int bp = 0;
            foreach (uint v in grpFidx) { BinaryPrimitives.WriteUInt32LittleEndian(blkBlob.AsSpan(bp), v); bp += 4; }
            foreach (ulong v in frameOffsList) { BinaryPrimitives.WriteUInt64LittleEndian(blkBlob.AsSpan(bp), v); bp += 8; }

            int idxOff = HeaderSize;
            int blkOff = idxOff + idxBlob.Length;
            int aspOff = blkOff + blkBlob.Length;
            int dataOff = aspOff + aspBlob.Length;

            byte flags = (byte)(
                (snap1e4 ? 1 : 0) |
                (keepConverts ? 4 : 0) |
                (backend == BmeBackend.Brotli ? 8 : 0) |
                (groupCabac ? 16 : 0) |
                (useBuiltInPrior ? 32 : 0));
            byte[] header = new byte[HeaderSize];
            Magic.CopyTo(header, 0);
            header[4] = (byte)layout;
            header[5] = flags;
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(6), (ushort)groupSize);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), (uint)nMaps);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12), (uint)nGroups);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16), (uint)aspList.Count);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(20), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(24), (uint)idxOff);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(28), (uint)blkOff);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(32), (uint)aspOff);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(36), (uint)dataOff);

            using (var fs = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            {
                fs.Write(header);
                fs.Write(idxBlob);
                fs.Write(blkBlob);
                if (aspBlob.Length > 0) fs.Write(aspBlob);
                using (var pIn = new FileStream(tmpPayloadPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
                    pIn.CopyTo(fs, 1 << 20);
                foreach (var (_, comp) in aspList) fs.Write(comp);
            }

            long totalBytes = new FileInfo(outPath).Length;
            return new BmeV2Stats(outPath, layout, backend, quality, groupSize, snap1e4, keepConverts, groupCabac,
                nMaps, nGroups, aspList.Count, 0, idxBlob.Length, blkBlob.Length + aspBlob.Length, payloadBytes, totalBytes);
        }
        finally
        {
            if (File.Exists(tmpPayloadPath))
                File.Delete(tmpPayloadPath);
        }
    }
}
