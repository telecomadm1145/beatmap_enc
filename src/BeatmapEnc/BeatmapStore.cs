using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace BeatmapEnc;

public readonly record struct Md5Key(ulong Lo, ulong Hi) : IComparable<Md5Key>
{
    public static Md5Key FromSpan(ReadOnlySpan<byte> md5)
    {
        if (md5.Length != 16) throw new ArgumentException("MD5 must be 16 bytes.", nameof(md5));
        return new Md5Key(
            BinaryPrimitives.ReadUInt64LittleEndian(md5),
            BinaryPrimitives.ReadUInt64LittleEndian(md5[8..]));
    }

    public static Md5Key FromHex(string hex) => FromSpan(Convert.FromHexString(hex.Trim()));

    public byte[] ToBytes()
    {
        byte[] b = new byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(b, Lo);
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(8), Hi);
        return b;
    }

    public void WriteTo(Span<byte> dst)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(dst, Lo);
        BinaryPrimitives.WriteUInt64LittleEndian(dst[8..], Hi);
    }

    public string ToHex() => Convert.ToHexString(ToBytes()).ToLowerInvariant();

    public int CompareTo(Md5Key other)
    {
        Span<byte> a = stackalloc byte[16];
        Span<byte> b = stackalloc byte[16];
        WriteTo(a);
        other.WriteTo(b);
        return a.SequenceCompareTo(b);
    }
}

public enum PutStatus : byte
{
    InsertedGameplay = 0,
    InsertedAspireRaw = 1,
    AlreadyExists = 2,
}

public sealed record BeatmapStoreOptions
{
    public BmeBackend Backend { get; init; } = BmeBackend.Zstd;
    public int Quality { get; init; } = 15;
    public int GroupSize { get; init; } = 64;
    public bool KeepConverts { get; init; } = false;
    public bool Snap1e4 { get; init; } = false;
    public int AutoFlushWalMaps { get; init; } = 0; // 0 = manual FlushWalToShard()
    public int HotCacheCapacity { get; init; } = 0; // 0 = disabled (pure storage read)
}

public readonly record struct BeatmapStoreStatus(
    string RootDir,
    BmeBackend Backend,
    int Quality,
    int GroupSize,
    bool KeepConverts,
    bool Snap1e4,
    int WalLiveGameplay,
    int WalLiveAspire,
    int WalTombstones,
    long WalFileBytes,
    int ShardCount,
    int ShardTotalGameplay,
    int ShardTotalAspire,
    long ShardTotalBytes,
    int TruncatedWalRecordsOnOpen);

public readonly record struct CompactionStats(
    bool IsMajor,
    int InputShards,
    int LiveGameplay,
    int LiveAspire,
    int ReclaimedTombstones,
    string? OutputShardName,
    long OutputShardBytes,
    double ElapsedSeconds);

/// <summary>
/// Tiered LSM beatmap storage engine:
/// - L0 (Hot/Writable): CRC32-framed append-only WAL (delta.wal) storing stateless single-map SOAv3 blobs
///   encoded with the built-in 135k-Ranked calibrated CABAC prior (0 B prior header, ~1.5-3 KiB/map)
///   plus tombstones and Aspire fallback payloads. Crash-safe torn-tail recovery on Open().
/// - L1 (Warm/Cold Immutable): Standard BME2 solid-grouped shards (shards/shard_NNNNNN.bme), including
///   zero-reencode import of existing 200k+ Ranked archives.
/// - Atomic manifest.json swaps, ReaderWriterLockSlim concurrent reads, minor (WAL->L1) and major
///   (all shards + WAL -> 1 shard) streaming compactions with full tombstone preservation/reclamation.
/// </summary>
public sealed class BeatmapStore : IDisposable
{
    private static readonly byte[] WalMagic = "BMW1"u8.ToArray();
    private const int WalRecordHeaderSize = 16 + 1 + 1 + 1 + 4 + 4 + 4; // 31 bytes

    private const byte FlagAspireRaw = 1;
    private const byte FlagBrotli = 2;
    private const byte FlagTombstone = 4;
    private const byte FlagKeepConverts = 8;

    private sealed class ManifestModel
    {
        public int Version { get; set; } = 1;
        public string Backend { get; set; } = "Zstd";
        public int Quality { get; set; } = 15;
        public int GroupSize { get; set; } = 64;
        public bool KeepConverts { get; set; }
        public bool Snap1e4 { get; set; }
        public int NextShardId { get; set; } = 1;
        public List<string> Shards { get; set; } = new();
    }

    private sealed class ShardHandle : IDisposable
    {
        public string FileName { get; }
        public string FullPath { get; }
        public BmeV2Archive Archive { get; }
        public ShardHandle(string fileName, string fullPath)
        {
            FileName = fileName;
            FullPath = fullPath;
            Archive = new BmeV2Archive(fullPath);
        }
        public void Dispose() => Archive.Dispose();
    }

    private readonly record struct WalEntry(
        long PayloadOffset,
        int PayloadLength,
        byte Flags,
        byte Mode,
        byte KeyCount,
        int SetId,
        int Bid);

    private readonly string _rootDir;
    private readonly string _shardsDir;
    private readonly string _manifestPath;
    private readonly string _walPath;
    private readonly BeatmapStoreOptions _options;
    private readonly ReaderWriterLockSlim _rwLock = new(LockRecursionPolicy.NoRecursion);

    private ManifestModel _manifest;
    private readonly List<ShardHandle> _shards = new(); // oldest .. newest
    private readonly Dictionary<Md5Key, WalEntry> _walIndex = new();
    private FileStream _walStream;
    private SafeFileHandle _walReadHandle;
    private long _walLength;
    private int _truncatedTailRecords;
    private bool _disposed;

    // Optional bounded hot decoded cache (simple clock/FIFO eviction when HotCacheCapacity > 0)
    private readonly ConcurrentDictionary<Md5Key, DecodedBeatmap>? _hotCache;
    private readonly ConcurrentQueue<Md5Key>? _hotCacheOrder;

    private BeatmapStore(string rootDir, ManifestModel manifest, BeatmapStoreOptions options)
    {
        _rootDir = Path.GetFullPath(rootDir);
        _shardsDir = Path.Combine(_rootDir, "shards");
        _manifestPath = Path.Combine(_rootDir, "manifest.json");
        _walPath = Path.Combine(_rootDir, "delta.wal");
        _manifest = manifest;
        _options = options;

        if (options.HotCacheCapacity > 0)
        {
            _hotCache = new ConcurrentDictionary<Md5Key, DecodedBeatmap>();
            _hotCacheOrder = new ConcurrentQueue<Md5Key>();
        }

        Directory.CreateDirectory(_shardsDir);
        foreach (string name in _manifest.Shards)
        {
            string fp = Path.Combine(_shardsDir, name);
            if (!File.Exists(fp))
                throw new FileNotFoundException($"Manifest shard missing: {fp}", fp);
            _shards.Add(new ShardHandle(name, fp));
        }

        OpenAndReplayWal(out _walStream, out _walReadHandle, out _walLength, out _truncatedTailRecords);
    }

    public static BeatmapStore OpenOrCreate(string rootDir, BeatmapStoreOptions? options = null)
    {
        string full = Path.GetFullPath(rootDir);
        Directory.CreateDirectory(full);
        string manifestPath = Path.Combine(full, "manifest.json");
        if (File.Exists(manifestPath))
        {
            var m = JsonSerializer.Deserialize<ManifestModel>(File.ReadAllText(manifestPath))
                ?? throw new InvalidDataException("Invalid manifest.json");
            var effective = new BeatmapStoreOptions
            {
                Backend = Enum.Parse<BmeBackend>(m.Backend, ignoreCase: true),
                Quality = m.Quality,
                GroupSize = m.GroupSize,
                KeepConverts = m.KeepConverts,
                Snap1e4 = m.Snap1e4,
                AutoFlushWalMaps = options?.AutoFlushWalMaps ?? 0,
                HotCacheCapacity = options?.HotCacheCapacity ?? 0,
            };
            return new BeatmapStore(full, m, effective);
        }

        var opt = options ?? new BeatmapStoreOptions();
        if (opt.KeepConverts && opt.Snap1e4)
            throw new ArgumentException("KeepConverts requires Snap1e4 == false.");

        var fresh = new ManifestModel
        {
            Version = 1,
            Backend = opt.Backend.ToString(),
            Quality = opt.Quality,
            GroupSize = opt.GroupSize,
            KeepConverts = opt.KeepConverts,
            Snap1e4 = opt.Snap1e4,
            NextShardId = 1,
            Shards = new List<string>(),
        };
        WriteManifestAtomic(manifestPath, fresh);
        return new BeatmapStore(full, fresh, opt);
    }

    /// <summary>
    /// Attach an existing immutable BME2 archive directly as an L1 shard (zero re-encoding!).
    /// </summary>
    public string ImportBaseShard(string existingBmePath, bool moveFile = false)
    {
        if (!File.Exists(existingBmePath))
            throw new FileNotFoundException("Base BME2 archive not found.", existingBmePath);
        // Validate header before locking
        using (var probe = new BmeV2Archive(existingBmePath))
        {
            if (_options.KeepConverts && !probe.KeepConverts)
                throw new InvalidOperationException("Cannot import non-keep_converts archive into a keep_converts store.");
        }

        _rwLock.EnterWriteLock();
        try
        {
            string shardName = $"shard_{_manifest.NextShardId:D6}.bme";
            string dstPath = Path.Combine(_shardsDir, shardName);
            if (moveFile)
                File.Move(existingBmePath, dstPath);
            else
                File.Copy(existingBmePath, dstPath, overwrite: false);

            var handle = new ShardHandle(shardName, dstPath);
            _shards.Add(handle);
            _manifest.Shards.Add(shardName);
            _manifest.NextShardId++;
            WriteManifestAtomic(_manifestPath, _manifest);
            return shardName;
        }
        finally
        {
            _rwLock.ExitWriteLock();
        }
    }

    public BeatmapStoreStatus GetStatus()
    {
        _rwLock.EnterReadLock();
        try
        {
            int walGp = 0, walAsp = 0, walTomb = 0;
            foreach (var e in _walIndex.Values)
            {
                if ((e.Flags & FlagTombstone) != 0) walTomb++;
                else if ((e.Flags & FlagAspireRaw) != 0) walAsp++;
                else walGp++;
            }
            int shGp = 0, shAsp = 0;
            long shBytes = 0;
            foreach (var s in _shards)
            {
                shGp += s.Archive.MapCount;
                shAsp += s.Archive.AspireCount;
                shBytes += s.Archive.FileBytes;
            }
            return new BeatmapStoreStatus(
                _rootDir, _options.Backend, _options.Quality, _options.GroupSize,
                _options.KeepConverts, _options.Snap1e4,
                walGp, walAsp, walTomb, _walLength,
                _shards.Count, shGp, shAsp, shBytes, _truncatedTailRecords);
        }
        finally
        {
            _rwLock.ExitReadLock();
        }
    }

    public bool Contains(ReadOnlySpan<byte> md5)
    {
        var key = Md5Key.FromSpan(md5);
        _rwLock.EnterReadLock();
        try
        {
            if (_walIndex.TryGetValue(key, out var we))
                return (we.Flags & FlagTombstone) == 0;
            for (int i = _shards.Count - 1; i >= 0; i--)
                if (_shards[i].Archive.Contains(md5))
                    return true;
            return false;
        }
        finally
        {
            _rwLock.ExitReadLock();
        }
    }

    public bool TryGetGameplay(ReadOnlySpan<byte> md5, out DecodedBeatmap? beatmap)
    {
        var key = Md5Key.FromSpan(md5);
        if (_hotCache != null && _hotCache.TryGetValue(key, out var cached))
        {
            beatmap = cached;
            return true;
        }

        _rwLock.EnterReadLock();
        try
        {
            if (_walIndex.TryGetValue(key, out var we))
            {
                if ((we.Flags & (FlagTombstone | FlagAspireRaw)) != 0)
                {
                    beatmap = null;
                    return false;
                }
                byte[] payload = ReadWalPayload(we);
                beatmap = BmeV2Archive.DecodeSingleMap(payload);
                CachePut(key, beatmap);
                return true;
            }

            for (int i = _shards.Count - 1; i >= 0; i--)
            {
                if (_shards[i].Archive.TryGetGameplay(md5, out beatmap))
                {
                    if (beatmap != null) CachePut(key, beatmap);
                    return true;
                }
                if (_shards[i].Archive.ContainsAspire(md5))
                {
                    beatmap = null;
                    return false;
                }
            }
            beatmap = null;
            return false;
        }
        finally
        {
            _rwLock.ExitReadLock();
        }
    }

    public bool TryGetAspireRaw(ReadOnlySpan<byte> md5, out byte[]? rawOsu)
    {
        var key = Md5Key.FromSpan(md5);
        _rwLock.EnterReadLock();
        try
        {
            if (_walIndex.TryGetValue(key, out var we))
            {
                if ((we.Flags & FlagTombstone) != 0 || (we.Flags & FlagAspireRaw) == 0)
                {
                    rawOsu = null;
                    return false;
                }
                byte[] payload = ReadWalPayload(we);
                var backend = (we.Flags & FlagBrotli) != 0 ? BmeBackend.Brotli : BmeBackend.Zstd;
                rawOsu = BmeV2Archive.DecompressRawPayload(payload, backend);
                return true;
            }

            for (int i = _shards.Count - 1; i >= 0; i--)
            {
                if (_shards[i].Archive.TryGetAspireRaw(md5, out rawOsu))
                    return true;
                if (_shards[i].Archive.ContainsGameplay(md5))
                {
                    rawOsu = null;
                    return false;
                }
            }
            rawOsu = null;
            return false;
        }
        finally
        {
            _rwLock.ExitReadLock();
        }
    }

    /// <summary>
    /// Ingest a single raw .osu file into L0 WAL in real time (stateless encoding using built-in Ranked prior).
    /// </summary>
    public PutStatus Put(ReadOnlySpan<byte> rawOsu, int beatmapId = 0, bool overwrite = false, bool flushToDisk = true)
    {
        byte[] md5Bytes = MD5.HashData(rawOsu);
        var key = Md5Key.FromSpan(md5Bytes);

        if (!overwrite && Contains(md5Bytes))
            return PutStatus.AlreadyExists;

        // Parse & compress OUTSIDE the write lock so concurrent readers never stall!
        var bm = OsuParser.Parse(rawOsu, beatmapId, _options.KeepConverts);
        string? aspireReason = OsuParser.AspireReason(bm);

        byte flags = (byte)(
            (_options.Backend == BmeBackend.Brotli ? FlagBrotli : 0) |
            (_options.KeepConverts ? FlagKeepConverts : 0));
        byte[] payload;
        byte mode, keyCount;
        int setId, bid;
        PutStatus resultStatus;

        if (aspireReason != null)
        {
            flags |= FlagAspireRaw;
            payload = BmeV2Archive.CompressRawPayload(rawOsu, _options.Backend, _options.Quality);
            mode = 255;
            keyCount = 0;
            setId = -1;
            bid = beatmapId;
            resultStatus = PutStatus.InsertedAspireRaw;
        }
        else
        {
            payload = BmeV2Archive.EncodeSingleMap(bm, _options.Backend, _options.Quality, _options.Snap1e4, _options.KeepConverts);
            mode = (byte)Math.Clamp(bm.Mode, 0, 254);
            keyCount = (byte)Math.Clamp(bm.KeyCount, 0, 255);
            setId = bm.BeatmapSetId;
            bid = bm.BeatmapId;
            resultStatus = PutStatus.InsertedGameplay;
        }

        bool needAutoFlush = false;
        _rwLock.EnterWriteLock();
        try
        {
            if (!overwrite && ContainsUnsafe(key, md5Bytes))
                return PutStatus.AlreadyExists;

            AppendWalRecordUnsafe(key, md5Bytes, flags, mode, keyCount, setId, bid, payload, flushToDisk);
            _hotCache?.TryRemove(key, out _);
            if (_options.AutoFlushWalMaps > 0 && CountLiveWalUnsafe() >= _options.AutoFlushWalMaps)
                needAutoFlush = true;
        }
        finally
        {
            _rwLock.ExitWriteLock();
        }

        if (needAutoFlush)
            FlushWalToShard();

        return resultStatus;
    }

    /// <summary>
    /// High-throughput parallel batch ingest into L0 WAL (encodes on all cores, appends sequentially, flushes once).
    /// </summary>
    public (int InsertedGameplay, int InsertedAspire, int Duplicates) PutBatch(
        IReadOnlyList<(byte[] Raw, int Bid)> items,
        bool overwrite = false)
    {
        int n = items.Count;
        if (n == 0) return (0, 0, 0);

        var prepared = new (Md5Key Key, byte[] Md5, byte Flags, byte Mode, byte KeyCount, int SetId, int Bid, byte[] Payload, bool Skip)[n];
        Parallel.For(0, n, i =>
        {
            var (raw, bidIn) = items[i];
            byte[] md5Bytes = MD5.HashData(raw);
            var key = Md5Key.FromSpan(md5Bytes);
            if (!overwrite && Contains(md5Bytes))
            {
                prepared[i] = (key, md5Bytes, 0, 0, 0, -1, bidIn, [], true);
                return;
            }
            var bm = OsuParser.Parse(raw, bidIn, _options.KeepConverts);
            string? aspire = OsuParser.AspireReason(bm);
            byte flags = (byte)(
                (_options.Backend == BmeBackend.Brotli ? FlagBrotli : 0) |
                (_options.KeepConverts ? FlagKeepConverts : 0));
            if (aspire != null)
            {
                flags |= FlagAspireRaw;
                byte[] payload = BmeV2Archive.CompressRawPayload(raw, _options.Backend, _options.Quality);
                prepared[i] = (key, md5Bytes, flags, 255, 0, -1, bidIn, payload, false);
            }
            else
            {
                byte[] payload = BmeV2Archive.EncodeSingleMap(bm, _options.Backend, _options.Quality, _options.Snap1e4, _options.KeepConverts);
                prepared[i] = (key, md5Bytes, flags, (byte)Math.Clamp(bm.Mode, 0, 254), (byte)Math.Clamp(bm.KeyCount, 0, 255), bm.BeatmapSetId, bm.BeatmapId, payload, false);
            }
        });

        int insGp = 0, insAsp = 0, dups = 0;
        bool needAutoFlush = false;
        _rwLock.EnterWriteLock();
        try
        {
            for (int i = 0; i < n; i++)
            {
                var p = prepared[i];
                if (p.Skip || (!overwrite && ContainsUnsafe(p.Key, p.Md5)))
                {
                    dups++;
                    continue;
                }
                AppendWalRecordUnsafe(p.Key, p.Md5, p.Flags, p.Mode, p.KeyCount, p.SetId, p.Bid, p.Payload, flushToDisk: false);
                _hotCache?.TryRemove(p.Key, out _);
                if ((p.Flags & FlagAspireRaw) != 0) insAsp++;
                else insGp++;
            }
            _walStream.Flush(flushToDisk: false);
            if (_options.AutoFlushWalMaps > 0 && CountLiveWalUnsafe() >= _options.AutoFlushWalMaps)
                needAutoFlush = true;
        }
        finally
        {
            _rwLock.ExitWriteLock();
        }

        if (needAutoFlush)
            FlushWalToShard();

        return (insGp, insAsp, dups);
    }

    /// <summary>
    /// Logically delete a beatmap by MD5 (writes a tombstone to L0 WAL; physically reclaimed on Major Compaction).
    /// </summary>
    public bool Delete(ReadOnlySpan<byte> md5, bool flushToDisk = true)
    {
        byte[] md5Bytes = md5.ToArray();
        var key = Md5Key.FromSpan(md5Bytes);
        _rwLock.EnterWriteLock();
        try
        {
            if (!ContainsUnsafe(key, md5Bytes))
                return false;
            AppendWalRecordUnsafe(key, md5Bytes, FlagTombstone, 255, 0, -1, 0, [], flushToDisk);
            _hotCache?.TryRemove(key, out _);
            return true;
        }
        finally
        {
            _rwLock.ExitWriteLock();
        }
    }

    /// <summary>
    /// Minor Compaction: flush all live L0 WAL records into a brand-new solid-grouped L1 BME2 shard.
    /// Any tombstones masking keys in older L1 shards are preserved in the freshly compacted WAL.
    /// </summary>
    public CompactionStats FlushWalToShard()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _rwLock.EnterWriteLock();
        try
        {
            var gpEntries = new List<BmeV2Archive.StreamEntry>();
            var aspEntries = new List<(byte[] Md5, Func<byte[]> LoadRaw)>();
            var keepTombstones = new List<Md5Key>();
            int droppedTombstones = 0;

            int orderIdx = 0;
            foreach (var (key, we) in _walIndex)
            {
                if ((we.Flags & FlagTombstone) != 0)
                {
                    byte[] kBytes = key.ToBytes();
                    bool masksOlder = false;
                    for (int i = _shards.Count - 1; i >= 0; i--)
                    {
                        if (_shards[i].Archive.Contains(kBytes))
                        {
                            masksOlder = true;
                            break;
                        }
                    }
                    if (masksOlder) keepTombstones.Add(key);
                    else droppedTombstones++;
                    continue;
                }

                byte[] payloadCopy = ReadWalPayload(we);
                byte[] md5Bytes = key.ToBytes();
                if ((we.Flags & FlagAspireRaw) != 0)
                {
                    var backend = (we.Flags & FlagBrotli) != 0 ? BmeBackend.Brotli : BmeBackend.Zstd;
                    aspEntries.Add((md5Bytes, () => BmeV2Archive.DecompressRawPayload(payloadCopy, backend)));
                }
                else
                {
                    int bid = we.Bid, setId = we.SetId;
                    gpEntries.Add(new BmeV2Archive.StreamEntry(
                        md5Bytes, we.Mode, we.KeyCount, setId, bid, orderIdx++,
                        () => BmeV2Archive.DecodeSingleMap(payloadCopy).ToParsed(bid, setId)));
                }
            }

            if (gpEntries.Count == 0 && aspEntries.Count == 0)
            {
                if (droppedTombstones > 0)
                    RewriteWalWithTombstonesUnsafe(keepTombstones);
                return new CompactionStats(false, 0, 0, 0, droppedTombstones, null, 0, sw.Elapsed.TotalSeconds);
            }

            string shardName = $"shard_{_manifest.NextShardId:D6}.bme";
            string shardPath = Path.Combine(_shardsDir, shardName);
            var stats = BmeV2Archive.WriteStreaming(
                shardPath, gpEntries, aspEntries,
                BmeLayout.GroupPcol, _options.Backend, _options.Quality, _options.GroupSize,
                _options.Snap1e4, _options.KeepConverts, groupCabac: false);

            var handle = new ShardHandle(shardName, shardPath);
            _shards.Add(handle);
            _manifest.Shards.Add(shardName);
            _manifest.NextShardId++;
            WriteManifestAtomic(_manifestPath, _manifest);

            RewriteWalWithTombstonesUnsafe(keepTombstones);

            return new CompactionStats(false, 0, gpEntries.Count, aspEntries.Count, droppedTombstones,
                shardName, stats.TotalBytes, sw.Elapsed.TotalSeconds);
        }
        finally
        {
            _rwLock.ExitWriteLock();
        }
    }

    /// <summary>
    /// Major Compaction: merge ALL L1 shards + live L0 WAL records into ONE fresh, optimally grouped BME2 shard,
    /// physically reclaiming all tombstones and shadowed duplicates, then atomically swapping manifest.json.
    /// </summary>
    public CompactionStats CompactAll()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _rwLock.EnterWriteLock();
        try
        {
            int inputShards = _shards.Count;
            var seen = new HashSet<Md5Key>();
            var gpEntries = new List<BmeV2Archive.StreamEntry>();
            var aspEntries = new List<(byte[] Md5, Func<byte[]> LoadRaw)>();
            int tombstonesReclaimed = 0;

            // 1. Newest source first: L0 WAL
            int sourceOrder = 0;
            foreach (var (key, we) in _walIndex)
            {
                seen.Add(key);
                if ((we.Flags & FlagTombstone) != 0)
                {
                    tombstonesReclaimed++;
                    continue;
                }
                byte[] payloadCopy = ReadWalPayload(we);
                byte[] md5Bytes = key.ToBytes();
                if ((we.Flags & FlagAspireRaw) != 0)
                {
                    var backend = (we.Flags & FlagBrotli) != 0 ? BmeBackend.Brotli : BmeBackend.Zstd;
                    aspEntries.Add((md5Bytes, () => BmeV2Archive.DecompressRawPayload(payloadCopy, backend)));
                }
                else
                {
                    int bid = we.Bid, setId = we.SetId;
                    gpEntries.Add(new BmeV2Archive.StreamEntry(
                        md5Bytes, we.Mode, we.KeyCount, setId, bid, sourceOrder++,
                        () => BmeV2Archive.DecodeSingleMap(payloadCopy).ToParsed(bid, setId)));
                }
            }

            // 2. Existing L1 shards from newest to oldest, preserving each shard's (Gid, Slot) set clustering!
            for (int si = _shards.Count - 1; si >= 0; si--)
            {
                var arch = _shards[si].Archive;

                // Sort shard map indices by (Gid, Slot) to preserve original (Mode, KeyCount, SetId, Bid) order
                var shardMaps = new (int Idx, uint Gid, ushort Slot)[arch.MapCount];
                for (int i = 0; i < arch.MapCount; i++)
                {
                    var (g, s) = arch.GetIndexedLoc(i);
                    shardMaps[i] = (i, g, s);
                }
                Array.Sort(shardMaps, (a, b) =>
                {
                    int c = a.Gid.CompareTo(b.Gid);
                    return c != 0 ? c : a.Slot.CompareTo(b.Slot);
                });

                foreach (var (idx, _, _) in shardMaps)
                {
                    var md5Span = arch.GetIndexedMd5Span(idx);
                    var key = Md5Key.FromSpan(md5Span);
                    if (!seen.Add(key)) continue;

                    byte[] md5Bytes = md5Span.ToArray();
                    // Read minimal mode/keyCount? Avoid decoding everything upfront by reading lazily only if needed —
                    // Wait: WriteStreaming needs (Mode, KeyCount) for grouping! Decode once cheaply?
                    // Better: decode header-only OR decode in parallel? For Compaction, decoding 1 shard is fast,
                    // let's peek Mode/KeyCount via TryGetGameplay on demand if small, or batch-scan!
                    // Here we decode lightweight metadata via arch.TryGetGameplay inside batch? Wait: we only need Mode/KeyCount
                    // to keep groups homogeneous by Mode! Let's decode Mode/KeyCount in parallel across shardMaps below.
                    gpEntries.Add(new BmeV2Archive.StreamEntry(
                        md5Bytes, -1, 0, -1, 0, sourceOrder++,
                        () =>
                        {
                            if (!arch.TryGetGameplay(md5Bytes, out var dm) || dm == null)
                                throw new InvalidDataException("Shard missing gameplay entry during compaction.");
                            return dm.ToParsed();
                        }));
                }

                for (int ai = 0; ai < arch.AspireCount; ai++)
                {
                    var md5Span = arch.GetAspireMd5Span(ai);
                    var key = Md5Key.FromSpan(md5Span);
                    if (!seen.Add(key)) continue;
                    byte[] md5Bytes = md5Span.ToArray();
                    aspEntries.Add((md5Bytes, () =>
                    {
                        if (!arch.TryGetAspireRaw(md5Bytes, out var raw) || raw == null)
                            throw new InvalidDataException("Shard missing aspire entry during compaction.");
                        return raw;
                    }));
                }
            }

            // Fill Mode & KeyCount for L1 entries in parallel (keeps Mode groups 100% homogeneous!)
            var l1Indices = new List<int>();
            for (int i = 0; i < gpEntries.Count; i++)
                if (gpEntries[i].Mode < 0) l1Indices.Add(i);

            if (l1Indices.Count > 0)
            {
                Parallel.For(0, l1Indices.Count, k =>
                {
                    int idx = l1Indices[k];
                    var e = gpEntries[idx];
                    var pm = e.LoadMap();
                    gpEntries[idx] = e with { Mode = pm.Mode, KeyCount = pm.KeyCount };
                });
            }

            if (gpEntries.Count == 0 && aspEntries.Count == 0)
            {
                var oldShardsEmpty = _shards.ToList();
                _shards.Clear();
                _manifest.Shards.Clear();
                WriteManifestAtomic(_manifestPath, _manifest);
                RewriteWalWithTombstonesUnsafe([]);
                foreach (var os in oldShardsEmpty) { os.Dispose(); File.Delete(os.FullPath); }
                _hotCache?.Clear();
                return new CompactionStats(true, inputShards, 0, 0, tombstonesReclaimed, null, 0, sw.Elapsed.TotalSeconds);
            }

            string newShardName = $"shard_{_manifest.NextShardId:D6}.bme";
            string newShardPath = Path.Combine(_shardsDir, newShardName);
            var stats = BmeV2Archive.WriteStreaming(
                newShardPath, gpEntries, aspEntries,
                BmeLayout.GroupPcol, _options.Backend, _options.Quality, _options.GroupSize,
                _options.Snap1e4, _options.KeepConverts, groupCabac: false);

            var oldShards = _shards.ToList();
            var newHandle = new ShardHandle(newShardName, newShardPath);
            _shards.Clear();
            _shards.Add(newHandle);
            _manifest.Shards.Clear();
            _manifest.Shards.Add(newShardName);
            _manifest.NextShardId++;
            WriteManifestAtomic(_manifestPath, _manifest);

            RewriteWalWithTombstonesUnsafe([]);
            _hotCache?.Clear();

            foreach (var os in oldShards)
            {
                os.Dispose();
                if (File.Exists(os.FullPath)) File.Delete(os.FullPath);
            }

            return new CompactionStats(true, inputShards, gpEntries.Count, aspEntries.Count, tombstonesReclaimed,
                newShardName, stats.TotalBytes, sw.Elapsed.TotalSeconds);
        }
        finally
        {
            _rwLock.ExitWriteLock();
        }
    }

    public List<byte[]> SampleAllMd5s(int maxCount, int seed = 2026)
    {
        _rwLock.EnterReadLock();
        try
        {
            var live = new List<byte[]>();
            var seen = new HashSet<Md5Key>();
            foreach (var (k, we) in _walIndex)
            {
                seen.Add(k);
                if ((we.Flags & (FlagTombstone | FlagAspireRaw)) == 0)
                    live.Add(k.ToBytes());
            }
            for (int si = _shards.Count - 1; si >= 0; si--)
            {
                var arch = _shards[si].Archive;
                for (int i = 0; i < arch.MapCount; i++)
                {
                    var sp = arch.GetIndexedMd5Span(i);
                    var k = Md5Key.FromSpan(sp);
                    if (seen.Add(k)) live.Add(sp.ToArray());
                }
            }
            if (live.Count <= maxCount) return live;
            var rng = new Random(seed);
            var res = new List<byte[]>(maxCount);
            for (int i = 0; i < maxCount; i++)
                res.Add(live[rng.Next(live.Count)]);
            return res;
        }
        finally
        {
            _rwLock.ExitReadLock();
        }
    }

    private bool ContainsUnsafe(Md5Key key, ReadOnlySpan<byte> md5)
    {
        if (_walIndex.TryGetValue(key, out var we))
            return (we.Flags & FlagTombstone) == 0;
        for (int i = _shards.Count - 1; i >= 0; i--)
            if (_shards[i].Archive.Contains(md5))
                return true;
        return false;
    }

    private int CountLiveWalUnsafe()
    {
        int c = 0;
        foreach (var e in _walIndex.Values)
            if ((e.Flags & FlagTombstone) == 0) c++;
        return c;
    }

    private void CachePut(Md5Key key, DecodedBeatmap bm)
    {
        if (_hotCache == null || _hotCacheOrder == null) return;
        if (_hotCache.TryAdd(key, bm))
        {
            _hotCacheOrder.Enqueue(key);
            while (_hotCache.Count > _options.HotCacheCapacity && _hotCacheOrder.TryDequeue(out var old))
                _hotCache.TryRemove(old, out _);
        }
    }

    private byte[] ReadWalPayload(WalEntry we)
    {
        if (we.PayloadLength == 0) return [];
        byte[] buf = new byte[we.PayloadLength];
        int total = 0;
        while (total < buf.Length)
        {
            int n = RandomAccess.Read(_walReadHandle, buf.AsSpan(total), we.PayloadOffset + total);
            if (n == 0) throw new EndOfStreamException("Unexpected EOF reading WAL payload.");
            total += n;
        }
        return buf;
    }

    private void AppendWalRecordUnsafe(
        Md5Key key, ReadOnlySpan<byte> md5, byte flags, byte mode, byte keyCount,
        int setId, int bid, ReadOnlySpan<byte> payload, bool flushToDisk)
    {
        int recLen = WalRecordHeaderSize + payload.Length + 4;
        byte[] frame = new byte[recLen];
        md5.CopyTo(frame);
        frame[16] = flags;
        frame[17] = mode;
        frame[18] = keyCount;
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(19), setId);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(23), bid);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(27), payload.Length);
        payload.CopyTo(frame.AsSpan(WalRecordHeaderSize));
        uint crc = ComputeCrc32(frame.AsSpan(0, WalRecordHeaderSize + payload.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(WalRecordHeaderSize + payload.Length), crc);

        long payloadOff = _walLength + WalRecordHeaderSize;
        _walStream.Seek(_walLength, SeekOrigin.Begin);
        _walStream.Write(frame);
        if (flushToDisk) _walStream.Flush(flushToDisk: false);
        _walLength += recLen;

        _walIndex[key] = new WalEntry(payloadOff, payload.Length, flags, mode, keyCount, setId, bid);
    }

    private void RewriteWalWithTombstonesUnsafe(List<Md5Key> tombstones)
    {
        _walReadHandle.Dispose();
        _walStream.Dispose();

        string tmpWal = _walPath + ".tmp";
        using (var fs = new FileStream(tmpWal, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
        {
            fs.Write(WalMagic);
            Span<byte> frame = stackalloc byte[WalRecordHeaderSize + 4];
            foreach (var tk in tombstones)
            {
                frame.Clear();
                tk.WriteTo(frame);
                frame[16] = FlagTombstone;
                frame[17] = 255;
                BinaryPrimitives.WriteInt32LittleEndian(frame[19..], -1);
                uint crc = ComputeCrc32(frame[..WalRecordHeaderSize]);
                BinaryPrimitives.WriteUInt32LittleEndian(frame[WalRecordHeaderSize..], crc);
                fs.Write(frame);
            }
            fs.Flush(flushToDisk: false);
        }

        File.Move(tmpWal, _walPath, overwrite: true);
        _walIndex.Clear();
        OpenAndReplayWal(out _walStream, out _walReadHandle, out _walLength, out _);
    }

    private void OpenAndReplayWal(out FileStream writeStream, out SafeFileHandle readHandle, out long validLength, out int truncatedCount)
    {
        truncatedCount = 0;
        if (!File.Exists(_walPath) || new FileInfo(_walPath).Length < WalMagic.Length)
        {
            using var init = new FileStream(_walPath, FileMode.Create, FileAccess.Write, FileShare.Read);
            init.Write(WalMagic);
        }

        writeStream = new FileStream(_walPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 65536);
        long fileLen = writeStream.Length;
        byte[] magic = new byte[4];
        writeStream.ReadExactly(magic);
        if (!magic.AsSpan().SequenceEqual(WalMagic))
            throw new InvalidDataException($"Invalid WAL magic in {_walPath}");

        long pos = 4;
        byte[] hdr = new byte[WalRecordHeaderSize];
        byte[] crcBuf = new byte[4];

        while (pos < fileLen)
        {
            if (fileLen - pos < WalRecordHeaderSize + 4)
            {
                truncatedCount++;
                break;
            }
            writeStream.Seek(pos, SeekOrigin.Begin);
            writeStream.ReadExactly(hdr);
            int payloadLen = BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(27));
            if (payloadLen < 0 || payloadLen > 64 * 1024 * 1024 || pos + WalRecordHeaderSize + payloadLen + 4 > fileLen)
            {
                truncatedCount++;
                break;
            }

            byte[] payload = payloadLen > 0 ? new byte[payloadLen] : [];
            if (payloadLen > 0) writeStream.ReadExactly(payload);
            writeStream.ReadExactly(crcBuf);

            uint expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(crcBuf);
            uint actualCrc = UpdateCrc32(UpdateCrc32(0xFFFFFFFFu, hdr), payload) ^ 0xFFFFFFFFu;
            if (actualCrc != expectedCrc)
            {
                truncatedCount++;
                break;
            }

            var key = Md5Key.FromSpan(hdr.AsSpan(0, 16));
            byte flags = hdr[16];
            byte mode = hdr[17];
            byte keyCount = hdr[18];
            int setId = BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(19));
            int bid = BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(23));
            _walIndex[key] = new WalEntry(pos + WalRecordHeaderSize, payloadLen, flags, mode, keyCount, setId, bid);
            pos += WalRecordHeaderSize + payloadLen + 4;
        }

        if (pos < fileLen)
        {
            writeStream.SetLength(pos);
            writeStream.Flush(flushToDisk: false);
        }

        validLength = pos;
        writeStream.Seek(validLength, SeekOrigin.Begin);
        readHandle = File.OpenHandle(_walPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, FileOptions.RandomAccess);
    }

    private static void WriteManifestAtomic(string path, ManifestModel manifest)
    {
        string tmp = path + ".tmp";
        string json = JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(tmp, json);
        File.Move(tmp, path, overwrite: true);
    }

    private static readonly uint[] CrcTable = BuildCrcTable();
    private static uint[] BuildCrcTable()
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

    private static uint UpdateCrc32(uint crc, ReadOnlySpan<byte> data)
    {
        for (int i = 0; i < data.Length; i++)
            crc = CrcTable[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data) => UpdateCrc32(0xFFFFFFFFu, data) ^ 0xFFFFFFFFu;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _rwLock.EnterWriteLock();
        try
        {
            _walReadHandle.Dispose();
            _walStream.Dispose();
            foreach (var s in _shards) s.Dispose();
            _shards.Clear();
        }
        finally
        {
            _rwLock.ExitWriteLock();
            _rwLock.Dispose();
        }
    }
}
