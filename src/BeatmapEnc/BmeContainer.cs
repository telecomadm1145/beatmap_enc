using System.Buffers.Binary;
using ZstdSharp;

namespace BeatmapEnc;

public enum BmeLayout : byte
{
    PerMap = 0,
    Group1Frame = 1,
    Group6Fam = 2,
    GroupPcol = 3,
}

public readonly record struct BmeStats(
    string Path,
    BmeLayout Layout,
    int GroupSize,
    bool Snap1e4,
    bool KeepConverts,
    int ZstdLevel,
    int MapCount,
    int GroupCount,
    int AspireCount,
    int DictBytes,
    int Md5IndexBytes,
    int TableBytes,
    long PayloadBytes,
    long TotalBytes);

/// <summary>
/// Single-file MD5-indexed BME1 container writer and reader using ZstdSharp.Port.
/// Header (40B LE):
///   [0..4)   magic "BME1"
///   [4]      layout (0=per_map, 1=group_1frame, 2=group_6fam, 3=group_pcol)
///   [5]      flags (bit0=snap_1e4, bit1=has_dict, bit2=keep_converts)
///   [6..8)   group_size (u16)
///   [8..12)  n_maps (u32)
///   [12..16) n_groups (u32)
///   [16..20) n_aspire (u32)
///   [20..24) dict_len (u32)
///   [24..28) idx_off (u32)
///   [28..32) blk_off (u32)
///   [32..36) asp_off (u32)
///   [36..40) data_off (u32)
/// </summary>
public sealed class BmeArchive : IDisposable
{
    private static readonly byte[] Magic = "BME1"u8.ToArray();
    private const int HeaderSize = 40;

    private readonly byte[] _data;
    private readonly int _dataOff;
    private readonly byte[]? _dict;
    private readonly byte[] _md5s; // nMaps * 16 sorted contiguous bytes
    private readonly uint[] _locGid;
    private readonly ushort[] _locSlot;
    private readonly uint[] _grpFidx;
    private readonly ulong[] _frameOffs;
    private readonly byte[] _aspMd5s;
    private readonly ulong[] _aspOffs;
    private readonly uint[] _aspLens;
    private readonly ThreadLocal<Decompressor> _dec;

    public BmeLayout Layout { get; }
    public bool Snap1e4 { get; }
    public bool KeepConverts { get; }
    public int GroupSize { get; }
    public int MapCount { get; }
    public int GroupCount { get; }
    public int AspireCount { get; }

    public BmeArchive(string path)
    {
        _data = File.ReadAllBytes(path);
        ReadOnlySpan<byte> h = _data.AsSpan(0, HeaderSize);
        if (!h[..4].SequenceEqual(Magic))
            throw new InvalidDataException("Invalid BME1 magic header.");

        Layout = (BmeLayout)h[4];
        byte flags = h[5];
        Snap1e4 = (flags & 1) != 0;
        bool hasDict = (flags & 2) != 0;
        KeepConverts = (flags & 4) != 0;
        GroupSize = BinaryPrimitives.ReadUInt16LittleEndian(h[6..]);
        MapCount = (int)BinaryPrimitives.ReadUInt32LittleEndian(h[8..]);
        GroupCount = (int)BinaryPrimitives.ReadUInt32LittleEndian(h[12..]);
        AspireCount = (int)BinaryPrimitives.ReadUInt32LittleEndian(h[16..]);
        int dictLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(h[20..]);
        int idxOff = (int)BinaryPrimitives.ReadUInt32LittleEndian(h[24..]);
        int blkOff = (int)BinaryPrimitives.ReadUInt32LittleEndian(h[28..]);
        int aspOff = (int)BinaryPrimitives.ReadUInt32LittleEndian(h[32..]);
        _dataOff = (int)BinaryPrimitives.ReadUInt32LittleEndian(h[36..]);

        _dict = (hasDict && dictLen > 0) ? _data.AsSpan(HeaderSize, dictLen).ToArray() : null;
        _dec = new ThreadLocal<Decompressor>(() =>
        {
            var d = new Decompressor();
            if (_dict != null) d.LoadDictionary(_dict);
            return d;
        });

        _md5s = new byte[MapCount * 16];
        _locGid = new uint[MapCount];
        _locSlot = new ushort[MapCount];
        int p = idxOff;
        for (int i = 0; i < MapCount; i++)
        {
            Buffer.BlockCopy(_data, p, _md5s, i * 16, 16);
            _locGid[i] = BinaryPrimitives.ReadUInt32LittleEndian(_data.AsSpan(p + 16));
            _locSlot[i] = BinaryPrimitives.ReadUInt16LittleEndian(_data.AsSpan(p + 20));
            p += 22;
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

        _frameOffs = new ulong[nFrames + 1];
        for (int i = 0; i < _frameOffs.Length; i++)
        {
            _frameOffs[i] = BinaryPrimitives.ReadUInt64LittleEndian(_data.AsSpan(bp));
            bp += 8;
        }

        _aspMd5s = new byte[AspireCount * 16];
        _aspOffs = new ulong[AspireCount];
        _aspLens = new uint[AspireCount];
        int ap = aspOff;
        for (int i = 0; i < AspireCount; i++)
        {
            Buffer.BlockCopy(_data, ap, _aspMd5s, i * 16, 16);
            _aspOffs[i] = BinaryPrimitives.ReadUInt64LittleEndian(_data.AsSpan(ap + 16));
            _aspLens[i] = BinaryPrimitives.ReadUInt32LittleEndian(_data.AsSpan(ap + 24));
            ap += 28;
        }
    }

    public byte[] GetIndexedMd5(int i) => _md5s.AsSpan(i * 16, 16).ToArray();

    private static int BinarySearchMd5(byte[] table, int count, ReadOnlySpan<byte> key)
    {
        int lo = 0, hi = count - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            int cmp = table.AsSpan(mid * 16, 16).SequenceCompareTo(key);
            if (cmp == 0) return mid;
            if (cmp < 0) lo = mid + 1;
            else hi = mid - 1;
        }
        return -1;
    }

    private byte[] ReadFrame(int fi)
    {
        int s = _dataOff + (int)_frameOffs[fi];
        int len = (int)(_frameOffs[fi + 1] - _frameOffs[fi]);
        return _dec.Value!.Unwrap(_data.AsSpan(s, len)).ToArray();
    }

    public Dictionary<string, byte[]>? GetRawCols(ReadOnlySpan<byte> md5)
    {
        int j = BinarySearchMd5(_md5s, MapCount, md5);
        if (j < 0) return null;
        int gid = (int)_locGid[j];
        int slot = _locSlot[j];

        if (Layout == BmeLayout.PerMap)
        {
            byte[] buf = ReadFrame(gid);
            return UnpackSingleFrame(buf);
        }

        int f0 = (int)_grpFidx[gid];
        int f1 = (int)_grpFidx[gid + 1];

        if (Layout == BmeLayout.Group1Frame)
        {
            byte[] buf = ReadFrame(f0);
            int pos = 0;
            int nm = (int)BitPrimitives.ReadUvar(buf, ref pos);
            ulong present = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(pos)); pos += 8;
            var meta = ReadColMeta(buf, ref pos, nm, slot, present);
            var cols = new Dictionary<string, byte[]>();
            int bOff = pos;
            foreach (var (name, off, ln, tot) in meta)
            {
                if (ln > 0) cols[name] = buf.AsSpan(bOff + off, ln).ToArray();
                bOff += tot;
            }
            return cols;
        }

        byte[] metaBuf = ReadFrame(f0);
        int mp = 0;
        int nm2 = (int)BitPrimitives.ReadUvar(metaBuf, ref mp);
        ulong presentAll = BinaryPrimitives.ReadUInt64LittleEndian(metaBuf.AsSpan(mp)); mp += 8;
        var colMeta = ReadColMeta(metaBuf, ref mp, nm2, slot, presentAll);

        if (Layout == BmeLayout.GroupPcol)
        {
            var cols = new Dictionary<string, byte[]>();
            for (int ci = 0; ci < colMeta.Count; ci++)
            {
                var (name, off, ln, _) = colMeta[ci];
                if (ln > 0)
                {
                    byte[] fbuf = ReadFrame(f0 + 1 + ci);
                    cols[name] = fbuf.AsSpan(off, ln).ToArray();
                }
            }
            return cols;
        }

        // Group6Fam: decompress only families containing at least one non-empty column for this map
        var famMap = new SortedDictionary<int, List<(string Name, int Off, int Len, int Tot)>>();
        foreach (var item in colMeta)
        {
            int fi = SoaV2Codec.FamilyIdx[item.Name];
            if (!famMap.TryGetValue(fi, out var list))
            {
                list = new List<(string, int, int, int)>();
                famMap[fi] = list;
            }
            list.Add(item);
        }
        if (famMap.Count != f1 - f0 - 1)
            throw new InvalidDataException("Corrupt group_6fam frame count.");
        var result = new Dictionary<string, byte[]>();
        int ord = 0;
        foreach (var (_, items) in famMap)
        {
            bool needed = false;
            foreach (var it in items) if (it.Len > 0) { needed = true; break; }
            if (needed)
            {
                byte[] fbuf = ReadFrame(f0 + 1 + ord);
                int baseOff = 0;
                foreach (var (name, off, ln, tot) in items)
                {
                    if (ln > 0) result[name] = fbuf.AsSpan(baseOff + off, ln).ToArray();
                    baseOff += tot;
                }
            }
            ord++;
        }
        return result;
    }

    public bool TryGetGameplay(ReadOnlySpan<byte> md5, out DecodedBeatmap? beatmap)
    {
        var cols = GetRawCols(md5);
        if (cols == null) { beatmap = null; return false; }
        beatmap = SoaV2Codec.Decode(cols);
        return true;
    }

    public bool TryGetAspireRaw(ReadOnlySpan<byte> md5, out byte[]? rawOsu)
    {
        if (AspireCount == 0) { rawOsu = null; return false; }
        int j = BinarySearchMd5(_aspMd5s, AspireCount, md5);
        if (j < 0) { rawOsu = null; return false; }
        int s = _dataOff + (int)_aspOffs[j];
        rawOsu = _dec.Value!.Unwrap(_data.AsSpan(s, (int)_aspLens[j])).ToArray();
        return true;
    }

    public void Dispose() => _dec.Dispose();

    private static List<(string Name, int Off, int Len, int Tot)> ReadColMeta(
        ReadOnlySpan<byte> buf, ref int pos, int nm, int slot, ulong present)
    {
        var meta = new List<(string, int, int, int)>();
        ulong bits = present;
        while (bits != 0)
        {
            ulong lsb = bits & (~bits + 1);
            int ci = System.Numerics.BitOperations.TrailingZeroCount(lsb);
            bits ^= lsb;
            int off = 0, ln = 0, tot = 0;
            for (int k = 0; k < nm; k++)
            {
                int v = (int)BitPrimitives.ReadUvar(buf, ref pos);
                if (k < slot) off += v;
                else if (k == slot) ln = v;
                tot += v;
            }
            meta.Add((SoaV2Codec.ColNames[ci], off, ln, tot));
        }
        return meta;
    }

    private static byte[] PackSingleFrame(Dictionary<string, byte[]> cols)
    {
        ulong present = 0;
        var hdr = new List<byte>(64);
        hdr.AddRange(stackalloc byte[8]);
        var body = new List<byte>();
        for (int i = 0; i < SoaV2Codec.ColNames.Length; i++)
        {
            string name = SoaV2Codec.ColNames[i];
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
            int ci = System.Numerics.BitOperations.TrailingZeroCount(lsb);
            bits ^= lsb;
            names.Add(SoaV2Codec.ColNames[ci]);
            lens.Add((int)BitPrimitives.ReadUvar(buf, ref pos));
        }
        var cols = new Dictionary<string, byte[]>(names.Count);
        for (int i = 0; i < names.Count; i++)
        {
            cols[names[i]] = buf.AsSpan(pos, lens[i]).ToArray();
            pos += lens[i];
        }
        return cols;
    }

    private static byte[][] CompressAll(List<byte[]> items, int level, byte[]? dict)
    {
        byte[][] outArr = new byte[items.Count][];
        if (items.Count == 0) return outArr;
        using var comp = new ThreadLocal<Compressor>(() =>
        {
            var c = new Compressor(level);
            if (dict != null) c.LoadDictionary(dict);
            return c;
        });
        Parallel.For(0, items.Count, i =>
        {
            outArr[i] = comp.Value!.Wrap(items[i]).ToArray();
        });
        return outArr;
    }

    public static BmeStats Write(
        string outPath,
        List<(byte[] Md5, ParsedBeatmap Bm)> entries,
        BmeLayout layout = BmeLayout.Group6Fam,
        int groupSize = 64,
        bool snap1e4 = false,
        bool keepConverts = false,
        int zstdLevel = 15,
        List<(byte[] Md5, byte[] Raw)>? aspireFallback = null)
    {
        if (keepConverts && snap1e4)
            throw new ArgumentException("keepConverts requires exact_f64 (snap1e4 must be false).");

        entries.Sort((a, b) =>
        {
            int c = a.Bm.Mode.CompareTo(b.Bm.Mode);
            if (c != 0) return c;
            c = a.Bm.BeatmapSetId.CompareTo(b.Bm.BeatmapSetId);
            return c != 0 ? c : a.Bm.BeatmapId.CompareTo(b.Bm.BeatmapId);
        });

        int nMaps = entries.Count;
        var colList = new Dictionary<string, byte[]>[nMaps];
        Parallel.For(0, nMaps, i => colList[i] = SoaV2Codec.Encode(entries[i].Bm, snap1e4, keepConverts));

        byte[]? dictBytes = null;
        uint[] locGid = new uint[nMaps];
        ushort[] locSlot = new ushort[nMaps];
        var grpCounts = new List<int>();
        var rawFrames = new List<byte[]>();

        if (layout == BmeLayout.PerMap)
        {
            for (int i = 0; i < nMaps; i++)
            {
                rawFrames.Add(PackSingleFrame(colList[i]));
                locGid[i] = (uint)i;
                locSlot[i] = 0;
                grpCounts.Add(1);
            }
            var rng = new Random(10);
            int nSamp = Math.Min(2000, nMaps);
            var samples = new List<byte[]>(nSamp);
            for (int k = 0; k < nSamp; k++)
            {
                byte[] f = rawFrames[rng.Next(nMaps)];
                samples.Add(f.Length > 32768 ? f[..32768] : f);
            }
            dictBytes = DictBuilder.TrainFromBuffer(samples, 112640);
        }
        else
        {
            int i = 0;
            uint gid = 0;
            while (i < nMaps)
            {
                int mode = entries[i].Bm.Mode;
                var gc = new List<Dictionary<string, byte[]>>(groupSize);
                while (i < nMaps && entries[i].Bm.Mode == mode && gc.Count < groupSize)
                {
                    locGid[i] = gid;
                    locSlot[i] = (ushort)gc.Count;
                    gc.Add(colList[i]);
                    i++;
                }
                int frms = EmitGroupFrames(gc, layout, rawFrames);
                grpCounts.Add(frms);
                gid++;
            }
        }

        byte[][] compFrames = CompressAll(rawFrames, zstdLevel, dictBytes);
        int nGroups = grpCounts.Count;

        var aspList = aspireFallback != null
            ? new List<(byte[] Md5, byte[] Raw)>(aspireFallback)
            : new List<(byte[] Md5, byte[] Raw)>();
        aspList.Sort((a, b) => a.Md5.AsSpan().SequenceCompareTo(b.Md5));
        byte[][] aspComp = CompressAll(aspList.Select(x => x.Raw).ToList(), zstdLevel, null);

        // MD5 index sorted by 16B MD5
        int[] order = Enumerable.Range(0, nMaps).ToArray();
        Array.Sort(order, (a, b) => entries[a].Md5.AsSpan().SequenceCompareTo(entries[b].Md5));
        byte[] idxBlob = new byte[nMaps * 22];
        for (int k = 0; k < nMaps; k++)
        {
            int i = order[k];
            int p = k * 22;
            Buffer.BlockCopy(entries[i].Md5, 0, idxBlob, p, 16);
            BinaryPrimitives.WriteUInt32LittleEndian(idxBlob.AsSpan(p + 16), locGid[i]);
            BinaryPrimitives.WriteUInt16LittleEndian(idxBlob.AsSpan(p + 20), locSlot[i]);
        }

        // Block/frame offset tables
        var grpFidx = new uint[layout == BmeLayout.PerMap ? 0 : nGroups + 1];
        if (layout != BmeLayout.PerMap)
        {
            for (int g = 0; g < nGroups; g++) grpFidx[g + 1] = grpFidx[g] + (uint)grpCounts[g];
        }

        ulong[] frameOffs = new ulong[compFrames.Length + 1];
        long payloadBytes = 0;
        for (int fi = 0; fi < compFrames.Length; fi++)
        {
            frameOffs[fi] = (ulong)payloadBytes;
            payloadBytes += compFrames[fi].Length;
        }
        frameOffs[^1] = (ulong)payloadBytes;

        byte[] aspBlob = new byte[aspList.Count * 28];
        for (int ai = 0; ai < aspList.Count; ai++)
        {
            int p = ai * 28;
            Buffer.BlockCopy(aspList[ai].Md5, 0, aspBlob, p, 16);
            BinaryPrimitives.WriteUInt64LittleEndian(aspBlob.AsSpan(p + 16), (ulong)payloadBytes);
            BinaryPrimitives.WriteUInt32LittleEndian(aspBlob.AsSpan(p + 24), (uint)aspComp[ai].Length);
            payloadBytes += aspComp[ai].Length;
        }

        byte[] blkBlob = new byte[grpFidx.Length * 4 + frameOffs.Length * 8];
        int bp = 0;
        foreach (uint v in grpFidx) { BinaryPrimitives.WriteUInt32LittleEndian(blkBlob.AsSpan(bp), v); bp += 4; }
        foreach (ulong v in frameOffs) { BinaryPrimitives.WriteUInt64LittleEndian(blkBlob.AsSpan(bp), v); bp += 8; }

        int dictLen = dictBytes?.Length ?? 0;
        int idxOff = HeaderSize + dictLen;
        int blkOff = idxOff + idxBlob.Length;
        int aspOff = blkOff + blkBlob.Length;
        int dataOff = aspOff + aspBlob.Length;

        byte flags = (byte)((snap1e4 ? 1 : 0) | (dictLen > 0 ? 2 : 0) | (keepConverts ? 4 : 0));
        byte[] header = new byte[HeaderSize];
        Magic.CopyTo(header, 0);
        header[4] = (byte)layout;
        header[5] = flags;
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(6), (ushort)groupSize);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), (uint)nMaps);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12), (uint)nGroups);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16), (uint)aspList.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(20), (uint)dictLen);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(24), (uint)idxOff);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(28), (uint)blkOff);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(32), (uint)aspOff);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(36), (uint)dataOff);

        string? dir = Path.GetDirectoryName(Path.GetFullPath(outPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        using (var fs = File.Create(outPath))
        {
            fs.Write(header);
            if (dictBytes != null) fs.Write(dictBytes);
            fs.Write(idxBlob);
            fs.Write(blkBlob);
            if (aspBlob.Length > 0) fs.Write(aspBlob);
            foreach (var cf in compFrames) fs.Write(cf);
            foreach (var cf in aspComp) fs.Write(cf);
        }

        long totalBytes = new FileInfo(outPath).Length;
        return new BmeStats(outPath, layout, groupSize, snap1e4, keepConverts, zstdLevel,
            nMaps, nGroups, aspList.Count, dictLen, idxBlob.Length, blkBlob.Length + aspBlob.Length, payloadBytes, totalBytes);
    }

    private static int EmitGroupFrames(List<Dictionary<string, byte[]>> gc, BmeLayout layout, List<byte[]> outFrames)
    {
        ulong present = 0;
        foreach (var c in gc)
            foreach (string name in c.Keys)
                present |= 1UL << SoaV2Codec.ColIdx[name];

        var meta = new List<byte>(gc.Count * 12);
        BitPrimitives.WriteUvar(meta, (uint)gc.Count);
        meta.AddRange(stackalloc byte[8]);
        var colPayloads = new List<(string Name, byte[] Data)>();

        ulong bits = present;
        while (bits != 0)
        {
            ulong lsb = bits & (~bits + 1);
            int ci = System.Numerics.BitOperations.TrailingZeroCount(lsb);
            bits ^= lsb;
            string name = SoaV2Codec.ColNames[ci];
            int total = 0;
            foreach (var c in gc)
            {
                int ln = c.TryGetValue(name, out var d) ? d.Length : 0;
                BitPrimitives.WriteUvar(meta, (uint)ln);
                total += ln;
            }
            byte[] cat = new byte[total];
            int p = 0;
            foreach (var c in gc)
            {
                if (c.TryGetValue(name, out var d))
                {
                    Buffer.BlockCopy(d, 0, cat, p, d.Length);
                    p += d.Length;
                }
            }
            colPayloads.Add((name, cat));
        }
        byte[] metaArr = meta.ToArray();
        int uLen = 0;
        {
            uint nmTmp = (uint)gc.Count;
            do { uLen++; nmTmp >>= 7; } while (nmTmp != 0);
        }
        BinaryPrimitives.WriteUInt64LittleEndian(metaArr.AsSpan(uLen), present);

        if (layout == BmeLayout.Group1Frame)
        {
            int bodyLen = colPayloads.Sum(x => x.Data.Length);
            byte[] one = new byte[metaArr.Length + bodyLen];
            Buffer.BlockCopy(metaArr, 0, one, 0, metaArr.Length);
            int p = metaArr.Length;
            foreach (var (_, data) in colPayloads)
            {
                Buffer.BlockCopy(data, 0, one, p, data.Length);
                p += data.Length;
            }
            outFrames.Add(one);
            return 1;
        }

        outFrames.Add(metaArr);
        if (layout == BmeLayout.GroupPcol)
        {
            foreach (var (_, data) in colPayloads) outFrames.Add(data);
            return 1 + colPayloads.Count;
        }

        // Group6Fam
        var famBufs = new List<byte>[SoaV2Codec.Families6.Length];
        foreach (var (name, data) in colPayloads)
        {
            int fi = SoaV2Codec.FamilyIdx[name];
            famBufs[fi] ??= new List<byte>();
            famBufs[fi].AddRange(data);
        }
        int added = 1;
        foreach (var fb in famBufs)
        {
            if (fb != null && fb.Count > 0)
            {
                outFrames.Add(fb.ToArray());
                added++;
            }
        }
        return added;
    }
}
