using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using BeatmapEnc;

if (args.Length == 0)
{
    PrintUsage();
    return 1;
}

return args[0] switch
{
    "pack" => RunPack(args[1..]),
    "verify" => RunVerify(args[1..]),
    "store" => RunStore(args[1..]),
    "gameplay-hash" => RunGameplayHash(args[1..]),
    "replay" => args is [_, "bench-bin", _, ..] ? ReplayBenchmark.Run(args[2..]) : PrintUsage(),
    _ => PrintUsage(),
};

static int PrintUsage()
{
    Console.Error.WriteLine("""
        Usage:
          BeatmapEnc.Cli pack <input.zip> <output.bme> [--layout per_map|group_pcol]
                                                       [--backend zstd|brotli] [--quality 11] [--group-size 64]
                                                       [--group-cabac] [--snap-1e4] [--keep-converts]
                                                       [--prior pretrained|train] [--zstd-level 15] [--aspire reject|fallback]
          BeatmapEnc.Cli verify <archive.bme> [--zip <input.zip>] [--queries 3000]
          BeatmapEnc.Cli store init <dir> [--base <existing.bme>] [--move-base] [--backend zstd|brotli] [--quality 15] [--group-size 64] [--keep-converts]
          BeatmapEnc.Cli store put <dir> <file.osu|folder|input.zip> [--limit N]
          BeatmapEnc.Cli store get <dir> <sha256_hex> [--out <out.osu>]
          BeatmapEnc.Cli store delete <dir> <sha256_hex>
          BeatmapEnc.Cli store compact <dir> [--major]
          BeatmapEnc.Cli store status <dir>
          BeatmapEnc.Cli store bench <dir> [--queries 5000] [--cache 0]
          BeatmapEnc.Cli gameplay-hash <file.osu|input.zip> [--compare <other.zip>]
          BeatmapEnc.Cli replay bench-bin <dir> [--model <model.br>] [--iters 3] [--no-glf] [--dump-tags]
        """);
    return 1;
}

static BmeLayout ParseLayout(string s) => s switch
{
    "per_map" => BmeLayout.PerMap,
    "group_pcol" => BmeLayout.GroupPcol,
    _ => throw new ArgumentException($"Unknown layout: {s}"),
};

static int RunPack(string[] argv)
{
    if (argv.Length < 2) return PrintUsage();
    string inZip = argv[0];
    string outBme = argv[1];
    var layout = BmeLayout.GroupPcol;
    var backend = BmeBackend.Brotli;
    int quality = 11;
    bool qualitySet = false;
    int groupSize = 64;
    bool snap1e4 = false;
    bool keepConverts = false;
    bool groupCabac = false;
    int zstdLevel = 15;
    bool aspireFallback = false;
    var priorMode = BmePriorMode.Pretrained;

    for (int i = 2; i < argv.Length; i++)
    {
        switch (argv[i])
        {
            case "--layout": layout = ParseLayout(argv[++i]); break;
            case "--backend":
                backend = argv[++i] switch
                {
                    "zstd" => BmeBackend.Zstd,
                    "brotli" => BmeBackend.Brotli,
                    var s => throw new ArgumentException($"Unknown backend: {s}"),
                };
                break;
            case "--quality": quality = int.Parse(argv[++i]); qualitySet = true; break;
            case "--group-size": groupSize = int.Parse(argv[++i]); break;
            case "--group-cabac": groupCabac = true; break;
            case "--snap-1e4": snap1e4 = true; break;
            case "--keep-converts": keepConverts = true; break;
            case "--prior":
                priorMode = argv[++i] switch
                {
                    "pretrained" => BmePriorMode.Pretrained,
                    "train" => BmePriorMode.Train,
                    var s => throw new ArgumentException($"Unknown --prior mode: {s}"),
                };
                break;
            case "--zstd-level": zstdLevel = int.Parse(argv[++i]); break;
            case "--aspire":
                string m = argv[++i];
                if (m == "fallback") aspireFallback = true;
                else if (m != "reject") throw new ArgumentException($"Unknown --aspire mode: {m}");
                break;
            default:
                throw new ArgumentException($"Unknown option: {argv[i]}");
        }
    }
    if (!qualitySet) quality = backend == BmeBackend.Brotli ? 11 : zstdLevel;

    const double MiB = 1024.0 * 1024.0;
    var res = BeatmapArchive.WriteFromZip(
        inZip, outBme, layout, backend, quality, groupSize, snap1e4, keepConverts, groupCabac, aspireFallback, priorMode);
    var stats = res.Stats;
    var report = new
    {
        format = "BME3/SOAv3",
        stats.Path,
        layout = stats.Layout.ToString(),
        backend = stats.Backend.ToString(),
        prior_mode = priorMode.ToString(),
        stats.Quality,
        stats.GroupSize,
        stats.Snap1e4,
        stats.KeepConverts,
        stats.GroupCabac,
        stats.MapCount,
        stats.GroupCount,
        stats.AspireCount,
        stats.PriorBytes,
        stats.GameplayIndexBytes,
        stats.TableBytes,
        stats.PayloadBytes,
        stats.TotalBytes,
        total_mib = Math.Round(stats.TotalBytes / MiB, 3),
        raw_clean_bytes = res.RawCleanBytes,
        raw_clean_mib = Math.Round(res.RawCleanBytes / MiB, 3),
        raw_aspire_bytes = res.RawAspireBytes,
        ratio_clean_vs_raw = Math.Round(res.RawCleanBytes / (double)stats.TotalBytes, 3),
        ratio_total_vs_raw = Math.Round((res.RawCleanBytes + res.RawAspireBytes) / (double)stats.TotalBytes, 3),
        parse_seconds = Math.Round(res.Pass1Seconds, 3),
        pack_seconds = Math.Round(res.Pass2Seconds, 3),
        peak_working_set_mib = Math.Round(Process.GetCurrentProcess().PeakWorkingSet64 / MiB, 1),
        rejected_reasons = res.RejectedReasons,
    };
    Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
    return 0;
}

static int RunVerify(string[] argv)
{
    if (argv.Length < 1) return PrintUsage();
    string bmePath = argv[0];
    string? zipPath = null;
    int queries = 3000;
    for (int i = 1; i < argv.Length; i++)
    {
        switch (argv[i])
        {
            case "--zip": zipPath = argv[++i]; break;
            case "--queries": queries = int.Parse(argv[++i]); break;
            default: throw new ArgumentException($"Unknown option: {argv[i]}");
        }
    }

    var sw = Stopwatch.StartNew();
    using var arch = new BeatmapArchive(bmePath);
    double openSec = sw.Elapsed.TotalSeconds;
    long fileSize = new FileInfo(bmePath).Length;
    Console.WriteLine(
        $"Opened {arch.Format} {bmePath} ({fileSize / (1024.0 * 1024.0):F3} MiB) in {openSec:F3}s | " +
        $"layout={arch.Layout} backend={arch.Backend} grp={arch.GroupSize} group_cabac={arch.GroupCabac} builtin_prior={arch.UsesBuiltInPrior} " +
        $"snap_1e4={arch.Snap1e4} keep_converts={arch.KeepConverts} clean={arch.MapCount:N0} aspire={arch.AspireCount:N0} groups={arch.GroupCount:N0}");

    if (zipPath != null)
    {
        sw.Restart();
        int nClean = 0, nAsp = 0;
        double maxErr = 0.0;
        object errLock = new();
        int workers = Math.Max(1, Environment.ProcessorCount);
        using (var queue = new BlockingCollection<(int Bid, byte[] Raw)>(256))
        {
            var tasks = Enumerable.Range(0, workers).Select(_ => Task.Run(() =>
            {
                double localMax = 0.0;
                foreach (var (bid, raw) in queue.GetConsumingEnumerable())
                {
                    byte[] key = SHA256.HashData(raw);
                    var orig = OsuParser.Parse(raw, bid, arch.KeepConverts);
                    if (OsuParser.IsAspire(orig))
                    {
                        if (arch.AspireCount > 0)
                        {
                            if (!arch.TryGetAspireRaw(key, out var gotRaw) || !gotRaw!.AsSpan().SequenceEqual(raw))
                                throw new InvalidDataException($"Aspire fallback mismatch bid={bid}");
                            Interlocked.Increment(ref nAsp);
                        }
                        continue;
                    }
                    if (!arch.TryGetGameplay(key, out var dec) || dec == null)
                        throw new InvalidDataException($"Missing clean map bid={bid}");
                    double err = BeatmapCodec.Verify(orig, dec, arch.Snap1e4, arch.KeepConverts);
                    if (err > localMax) localMax = err;
                    Interlocked.Increment(ref nClean);
                }
                lock (errLock) { if (localMax > maxErr) maxErr = localMax; }
            })).ToArray();

            using (var zip = ZipFile.OpenRead(zipPath))
            {
                foreach (var entry in zip.Entries)
                {
                    if (!entry.FullName.EndsWith(".osu", StringComparison.OrdinalIgnoreCase)) continue;
                    byte[] raw = new byte[entry.Length];
                    using (var es = entry.Open())
                        es.ReadExactly(raw);
                    string stem = Path.GetFileNameWithoutExtension(entry.FullName);
                    int bid = int.TryParse(stem, out int parsedId) ? parsedId : 0;
                    queue.Add((bid, raw));
                }
            }
            queue.CompleteAdding();
            Task.WaitAll(tasks);
        }
        Console.WriteLine($"Verified {nClean:N0} clean (+{nAsp:N0} aspire) in {sw.Elapsed.TotalSeconds:F2}s (max_slider_len_err={maxErr:E3} px)");
    }

    var rng = new Random(2026);
    int qn = Math.Min(queries, arch.MapCount);
    if (qn <= 0) return 0;
    byte[][] queryKeys = new byte[qn][];
    for (int i = 0; i < qn; i++)
        queryKeys[i] = arch.GetIndexedKey(rng.Next(arch.MapCount));

    long[] tFull = new long[qn];
    double tickToUs = 1_000_000.0 / Stopwatch.Frequency;
    for (int rep = 0; rep < 2; rep++)
    {
        for (int i = 0; i < qn; i++)
        {
            long s0 = Stopwatch.GetTimestamp();
            _ = arch.TryGetGameplay(queryKeys[i], out _);
            long s1 = Stopwatch.GetTimestamp();
            if (rep == 1) tFull[i] = s1 - s0;
        }
    }
    Array.Sort(tFull);
    Console.WriteLine(
        $"SHA-256 lookup bench ({qn:N0} queries, C# Release {arch.Format}): " +
        $"full(C# decode) p50={tFull[qn / 2] * tickToUs:F1}us p95={tFull[(int)(qn * 0.95)] * tickToUs:F1}us p99={tFull[(int)(qn * 0.99)] * tickToUs:F1}us");
    return 0;
}

static int RunStore(string[] argv)
{
    if (argv.Length < 2) return PrintUsage();
    string cmd = argv[0];
    string dir = argv[1];
    const double MiB = 1024.0 * 1024.0;
    var jsonOpt = new JsonSerializerOptions { WriteIndented = true };

    switch (cmd)
    {
        case "init":
        {
            string? baseBme = null;
            bool moveBase = false;
            var backend = BmeBackend.Zstd;
            int quality = 15, groupSize = 64;
            bool keepConverts = false, snap1e4 = false;
            for (int i = 2; i < argv.Length; i++)
            {
                switch (argv[i])
                {
                    case "--base": baseBme = argv[++i]; break;
                    case "--move-base": moveBase = true; break;
                    case "--backend": backend = argv[++i].Equals("brotli", StringComparison.OrdinalIgnoreCase) ? BmeBackend.Brotli : BmeBackend.Zstd; break;
                    case "--quality": quality = int.Parse(argv[++i]); break;
                    case "--group-size": groupSize = int.Parse(argv[++i]); break;
                    case "--keep-converts": keepConverts = true; break;
                    case "--snap-1e4": snap1e4 = true; break;
                    default: throw new ArgumentException($"Unknown option: {argv[i]}");
                }
            }
            var sw = Stopwatch.StartNew();
            using var store = BeatmapStore.OpenOrCreate(dir, new BeatmapStoreOptions
            {
                Backend = backend, Quality = quality, GroupSize = groupSize,
                KeepConverts = keepConverts, Snap1e4 = snap1e4,
            });
            string? imported = baseBme != null ? store.ImportBaseShard(baseBme, moveBase) : null;
            var st = store.GetStatus();
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                action = "init",
                elapsed_s = Math.Round(sw.Elapsed.TotalSeconds, 3),
                imported_shard = imported,
                status = st,
            }, jsonOpt));
            return 0;
        }
        case "put":
        {
            if (argv.Length < 3) return PrintUsage();
            string srcPath = argv[2];
            int limit = 0;
            for (int i = 3; i < argv.Length; i++)
            {
                if (argv[i] == "--limit") limit = int.Parse(argv[++i]);
                else throw new ArgumentException($"Unknown option: {argv[i]}");
            }
            var sw = Stopwatch.StartNew();
            using var store = BeatmapStore.OpenOrCreate(dir);
            int insGp = 0, insAsp = 0, dups = 0;
            if (File.Exists(srcPath) && srcPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                var batch = new List<(byte[] Raw, int Bid)>(512);
                int seen = 0;
                using var zip = ZipFile.OpenRead(srcPath);
                foreach (var e in zip.Entries)
                {
                    if (!e.FullName.EndsWith(".osu", StringComparison.OrdinalIgnoreCase)) continue;
                    byte[] buf = new byte[e.Length];
                    using (var es = e.Open()) es.ReadExactly(buf);
                    int.TryParse(Path.GetFileNameWithoutExtension(e.FullName), out int bid);
                    batch.Add((buf, bid));
                    seen++;
                    if (batch.Count >= 512)
                    {
                        var r = store.PutBatch(batch);
                        insGp += r.InsertedGameplay; insAsp += r.InsertedAspire; dups += r.Duplicates;
                        batch.Clear();
                    }
                    if (limit > 0 && seen >= limit) break;
                }
                if (batch.Count > 0)
                {
                    var r = store.PutBatch(batch);
                    insGp += r.InsertedGameplay; insAsp += r.InsertedAspire; dups += r.Duplicates;
                }
            }
            else if (Directory.Exists(srcPath))
            {
                var batch = new List<(byte[] Raw, int Bid)>(512);
                int seen = 0;
                foreach (string f in Directory.EnumerateFiles(srcPath, "*.osu", SearchOption.AllDirectories))
                {
                    int.TryParse(Path.GetFileNameWithoutExtension(f), out int bid);
                    batch.Add((File.ReadAllBytes(f), bid));
                    seen++;
                    if (batch.Count >= 512)
                    {
                        var r = store.PutBatch(batch);
                        insGp += r.InsertedGameplay; insAsp += r.InsertedAspire; dups += r.Duplicates;
                        batch.Clear();
                    }
                    if (limit > 0 && seen >= limit) break;
                }
                if (batch.Count > 0)
                {
                    var r = store.PutBatch(batch);
                    insGp += r.InsertedGameplay; insAsp += r.InsertedAspire; dups += r.Duplicates;
                }
            }
            else
            {
                byte[] buf = File.ReadAllBytes(srcPath);
                int.TryParse(Path.GetFileNameWithoutExtension(srcPath), out int bid);
                var stPut = store.Put(buf, bid);
                if (stPut == PutStatus.InsertedGameplay) insGp = 1;
                else if (stPut == PutStatus.InsertedAspireRaw) insAsp = 1;
                else dups = 1;
            }
            var st = store.GetStatus();
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                action = "put",
                elapsed_s = Math.Round(sw.Elapsed.TotalSeconds, 3),
                inserted_gameplay = insGp,
                inserted_aspire = insAsp,
                duplicates = dups,
                wal_mib = Math.Round(st.WalFileBytes / MiB, 3),
                wal_live_total = st.WalLiveGameplay + st.WalLiveAspire,
            }, jsonOpt));
            return 0;
        }
        case "get":
        {
            if (argv.Length < 3) return PrintUsage();
            byte[] key = Sha256Key.FromHex(argv[2]).ToBytes();
            string? outPath = null;
            for (int i = 3; i < argv.Length; i++)
                if (argv[i] == "--out") outPath = argv[++i];
            using var store = BeatmapStore.OpenOrCreate(dir);
            var sw = Stopwatch.StartNew();
            if (store.TryGetGameplay(key, out var bm) && bm != null)
            {
                double us = sw.Elapsed.TotalMicroseconds;
                if (outPath != null) File.WriteAllText(outPath, OsuParser.ToOsuText(bm));
                Console.WriteLine($"HIT gameplay ({us:F1}us): mode={bm.Mode} ver=v{bm.FormatVersion} objs={bm.HitObjects.Count} tps={bm.TimingPoints.Count} breaks={bm.Breaks.Count}");
                return 0;
            }
            if (store.TryGetAspireRaw(key, out var raw) && raw != null)
            {
                double us = sw.Elapsed.TotalMicroseconds;
                if (outPath != null) File.WriteAllBytes(outPath, raw);
                Console.WriteLine($"HIT aspire_raw ({us:F1}us): {raw.Length:N0} bytes");
                return 0;
            }
            Console.WriteLine("MISS");
            return 2;
        }
        case "delete":
        {
            if (argv.Length < 3) return PrintUsage();
            byte[] key = Sha256Key.FromHex(argv[2]).ToBytes();
            using var store = BeatmapStore.OpenOrCreate(dir);
            bool ok = store.Delete(key);
            Console.WriteLine(ok ? "DELETED (tombstone written)" : "NOT_FOUND");
            return ok ? 0 : 2;
        }
        case "compact":
        {
            bool major = argv.Skip(2).Any(a => a == "--major");
            using var store = BeatmapStore.OpenOrCreate(dir);
            var cs = major ? store.CompactAll() : store.FlushWalToShard();
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                action = major ? "compact_major" : "compact_minor",
                cs.InputShards,
                cs.LiveGameplay,
                cs.LiveAspire,
                cs.ReclaimedTombstones,
                cs.OutputShardName,
                output_shard_mib = Math.Round(cs.OutputShardBytes / MiB, 3),
                elapsed_s = Math.Round(cs.ElapsedSeconds, 3),
            }, jsonOpt));
            return 0;
        }
        case "status":
        {
            using var store = BeatmapStore.OpenOrCreate(dir);
            var st = store.GetStatus();
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                st.RootDir,
                backend = st.Backend.ToString(),
                st.Quality,
                st.GroupSize,
                st.KeepConverts,
                st.Snap1e4,
                l0_wal_gameplay = st.WalLiveGameplay,
                l0_wal_aspire = st.WalLiveAspire,
                l0_wal_tombstones = st.WalTombstones,
                l0_wal_mib = Math.Round(st.WalFileBytes / MiB, 3),
                l1_shards = st.ShardCount,
                l1_gameplay = st.ShardTotalGameplay,
                l1_aspire = st.ShardTotalAspire,
                l1_total_mib = Math.Round(st.ShardTotalBytes / MiB, 3),
                total_mib = Math.Round((st.WalFileBytes + st.ShardTotalBytes) / MiB, 3),
                st.TruncatedWalRecordsOnOpen,
            }, jsonOpt));
            return 0;
        }
        case "bench":
        {
            int queries = 5000, cacheCap = 0;
            for (int i = 2; i < argv.Length; i++)
            {
                if (argv[i] == "--queries") queries = int.Parse(argv[++i]);
                else if (argv[i] == "--cache") cacheCap = int.Parse(argv[++i]);
            }
            var swOpen = Stopwatch.StartNew();
            using var store = BeatmapStore.OpenOrCreate(dir, new BeatmapStoreOptions { HotCacheCapacity = cacheCap });
            double openSec = swOpen.Elapsed.TotalSeconds;
            var keys = store.SampleGameplayKeys(queries, seed: 2026);
            int qn = keys.Count;
            long[] times = new long[qn];
            double tickToUs = 1_000_000.0 / Stopwatch.Frequency;
            for (int rep = 0; rep < 2; rep++)
            {
                for (int i = 0; i < qn; i++)
                {
                    long t0 = Stopwatch.GetTimestamp();
                    if (!store.TryGetGameplay(keys[i], out _))
                        throw new InvalidDataException("Bench key missing!");
                    long t1 = Stopwatch.GetTimestamp();
                    if (rep == 1) times[i] = t1 - t0;
                }
            }
            Array.Sort(times);
            var st = store.GetStatus();
            Console.WriteLine(
                $"Store bench ({qn:N0} queries, open={openSec:F3}s, cache={cacheCap}, L0={st.WalLiveGameplay:N0}, L1={st.ShardTotalGameplay:N0} in {st.ShardCount} shards): " +
                $"p50={times[qn / 2] * tickToUs:F1}us p95={times[(int)(qn * 0.95)] * tickToUs:F1}us p99={times[(int)(qn * 0.99)] * tickToUs:F1}us");
            return 0;
        }
        default:
            return PrintUsage();
    }
}

static int RunGameplayHash(string[] argv)
{
    if (argv.Length < 1) return PrintUsage();
    string target = argv[0];
    string? compareZip = null;
    for (int i = 1; i < argv.Length; i++)
    {
        if (argv[i] == "--compare" && i + 1 < argv.Length)
            compareZip = argv[++i];
        else
            throw new ArgumentException($"Unknown option: {argv[i]}");
    }

    if (!target.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
    {
        if (compareZip != null) throw new ArgumentException("--compare requires a .zip input.");
        byte[] raw = File.ReadAllBytes(target);
        Console.WriteLine($"{GameplayHash.FormatTag}:{GameplayHash.ComputeHex(raw)}  raw_sha256={Convert.ToHexStringLower(SHA256.HashData(raw))}  raw_md5={Convert.ToHexStringLower(MD5.HashData(raw))}");
        return 0;
    }

    var sw = Stopwatch.StartNew();
    var primaryByName = HashZipByName(target, out int primaryCount, out int primaryErrors);
    int distinctPrimary = primaryByName.Values.Select(static v => v.Gp1).Distinct(StringComparer.Ordinal).Count();
    Console.WriteLine($"Hashed {primaryCount:N0} maps from {Path.GetFileName(target)} in {sw.Elapsed.TotalSeconds:F2}s (distinct GP1={distinctPrimary:N0}, errors={primaryErrors})");

    if (compareZip == null)
        return primaryErrors == 0 ? 0 : 1;

    var sw2 = Stopwatch.StartNew();
    var other = HashZipByName(compareZip, out int otherCount, out int otherErrors);

    int common = 0, exactRaw = 0, gpMatch = 0, gpMismatch = 0;
    var mismatches = new List<string>();
    foreach (var (name, infoB) in other)
    {
        if (!primaryByName.TryGetValue(name, out var infoA)) continue;
        common++;
        if (infoA.RawSha256 == infoB.RawSha256) exactRaw++;
        if (infoA.Gp1 == infoB.Gp1) gpMatch++;
        else
        {
            gpMismatch++;
            if (mismatches.Count < 10)
                mismatches.Add($"{name}: A={infoA.Gp1[..12]} B={infoB.Gp1[..12]}");
        }
    }
    Console.WriteLine(
        $"Compare {Path.GetFileName(target)} vs {Path.GetFileName(compareZip)} ({sw2.Elapsed.TotalSeconds:F2}s, other_maps={otherCount:N0}, errors={otherErrors}): " +
        $"common={common:N0}, exact_raw={exactRaw:N0}, gp1_match={gpMatch:N0}, gp1_mismatch={gpMismatch:N0}");
    foreach (var m in mismatches)
        Console.WriteLine($"  MISMATCH {m}");
    return (primaryErrors == 0 && otherErrors == 0 && gpMismatch == 0) ? 0 : 1;

    static Dictionary<string, (string Gp1, string RawSha256)> HashZipByName(string zipPath, out int count, out int errors)
    {
        var map = new ConcurrentDictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);
        int localCount = 0, localErrors = 0;
        var batch = new List<(string Name, byte[] Data)>(1024);
        using var zip = ZipFile.OpenRead(zipPath);
        foreach (var entry in zip.Entries)
        {
            if (!entry.Name.EndsWith(".osu", StringComparison.OrdinalIgnoreCase)) continue;
            byte[] buf = new byte[entry.Length];
            using (var s = entry.Open()) s.ReadExactly(buf);
            batch.Add((entry.Name, buf));
            if (batch.Count >= 2048) Flush();
        }
        Flush();
        count = localCount;
        errors = localErrors;
        return new Dictionary<string, (string, string)>(map, StringComparer.OrdinalIgnoreCase);

        void Flush()
        {
            var chunk = batch.ToArray();
            batch.Clear();
            Parallel.ForEach(chunk, item =>
            {
                try
                {
                    string gp = GameplayHash.ComputeHex(item.Data);
                    string raw = Convert.ToHexStringLower(SHA256.HashData(item.Data));
                    map[item.Name] = (gp, raw);
                    Interlocked.Increment(ref localCount);
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref localErrors);
                    Console.Error.WriteLine($"  ERR {item.Name}: {ex.GetType().Name}: {ex.Message}");
                }
            });
        }
    }
}
