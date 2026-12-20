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
    _ => PrintUsage(),
};

static int PrintUsage()
{
    Console.Error.WriteLine("""
        Usage:
          BeatmapEnc.Cli pack <input.zip> <output.bme> [--format v2|v3] [--layout per_map|group_1frame|group_6fam|group_pcol]
                                                       [--backend zstd|brotli] [--quality 11] [--group-size 64]
                                                       [--group-cabac] [--snap-1e4] [--keep-converts]
                                                       [--zstd-level 15] [--aspire reject|fallback]
          BeatmapEnc.Cli verify <archive.bme> [--zip <input.zip>] [--queries 3000]
        """);
    return 1;
}

static BmeLayout ParseLayout(string s) => s switch
{
    "per_map" => BmeLayout.PerMap,
    "group_1frame" => BmeLayout.Group1Frame,
    "group_6fam" => BmeLayout.Group6Fam,
    "group_pcol" => BmeLayout.GroupPcol,
    _ => throw new ArgumentException($"Unknown layout: {s}"),
};

static int RunPack(string[] argv)
{
    if (argv.Length < 2) return PrintUsage();
    string inZip = argv[0];
    string outBme = argv[1];
    string format = "v3";
    var layout = BmeLayout.Group6Fam;
    bool layoutSet = false;
    var backend = BmeBackend.Brotli;
    int quality = 11;
    bool qualitySet = false;
    int groupSize = 64;
    bool snap1e4 = false;
    bool keepConverts = false;
    bool groupCabac = false;
    int zstdLevel = 15;
    bool aspireFallback = false;

    for (int i = 2; i < argv.Length; i++)
    {
        switch (argv[i])
        {
            case "--format": format = argv[++i]; break;
            case "--layout": layout = ParseLayout(argv[++i]); layoutSet = true; break;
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
    if (format == "v3" && !layoutSet) layout = BmeLayout.GroupPcol;
    if (format == "v3" && !qualitySet) quality = backend == BmeBackend.Brotli ? 11 : zstdLevel;

    var sw = Stopwatch.StartNew();
    var clean = new List<(byte[] Md5, ParsedBeatmap Bm)>();
    var fallback = new List<(byte[] Md5, byte[] Raw)>();
    var reasons = new Dictionary<string, int>();
    long rawClean = 0, rawAspire = 0;

    using (var zip = ZipFile.OpenRead(inZip))
    {
        foreach (var entry in zip.Entries)
        {
            if (!entry.FullName.EndsWith(".osu", StringComparison.OrdinalIgnoreCase))
                continue;
            byte[] raw;
            using (var es = entry.Open())
            using (var ms = new MemoryStream((int)entry.Length))
            {
                es.CopyTo(ms);
                raw = ms.ToArray();
            }
            string stem = Path.GetFileNameWithoutExtension(entry.FullName);
            int bid = int.TryParse(stem, out int parsedId) ? parsedId : 0;
            byte[] md5 = MD5.HashData(raw);
            var bm = OsuParser.Parse(raw, bid, keepConverts);
            string? reason = OsuParser.AspireReason(bm);
            if (reason != null)
            {
                reasons[reason] = reasons.GetValueOrDefault(reason) + 1;
                rawAspire += raw.Length;
                if (aspireFallback) fallback.Add((md5, raw));
            }
            else
            {
                rawClean += raw.Length;
                clean.Add((md5, bm));
            }
        }
    }
    double parseSec = sw.Elapsed.TotalSeconds;

    sw.Restart();
    const double MiB = 1024.0 * 1024.0;
    if (format == "v3")
    {
        var stats3 = BmeV2Archive.Write(outBme, clean, layout, backend, quality, groupSize, snap1e4, keepConverts, groupCabac, fallback);
        double packSec3 = sw.Elapsed.TotalSeconds;
        var report3 = new
        {
            format = "BME2/SOAv3",
            stats3.Path,
            layout = stats3.Layout.ToString(),
            backend = stats3.Backend.ToString(),
            stats3.Quality,
            stats3.GroupSize,
            stats3.Snap1e4,
            stats3.KeepConverts,
            stats3.GroupCabac,
            stats3.MapCount,
            stats3.GroupCount,
            stats3.AspireCount,
            stats3.PriorBytes,
            stats3.Md5IndexBytes,
            stats3.TableBytes,
            stats3.PayloadBytes,
            stats3.TotalBytes,
            total_mib = Math.Round(stats3.TotalBytes / MiB, 3),
            raw_clean_bytes = rawClean,
            raw_clean_mib = Math.Round(rawClean / MiB, 3),
            raw_aspire_bytes = rawAspire,
            ratio_clean_vs_raw = Math.Round(rawClean / (double)stats3.TotalBytes, 3),
            parse_seconds = Math.Round(parseSec, 3),
            pack_seconds = Math.Round(packSec3, 3),
            rejected_reasons = reasons.OrderByDescending(kv => kv.Value).ToDictionary(kv => kv.Key, kv => kv.Value),
        };
        Console.WriteLine(JsonSerializer.Serialize(report3, new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    var stats = BmeArchive.Write(outBme, clean, layout, groupSize, snap1e4, keepConverts, zstdLevel, fallback);
    double packSec = sw.Elapsed.TotalSeconds;

    var report = new
    {
        stats.Path,
        layout = stats.Layout.ToString(),
        stats.GroupSize,
        stats.Snap1e4,
        stats.KeepConverts,
        stats.ZstdLevel,
        stats.MapCount,
        stats.GroupCount,
        stats.AspireCount,
        stats.DictBytes,
        stats.Md5IndexBytes,
        stats.TableBytes,
        stats.PayloadBytes,
        stats.TotalBytes,
        total_mib = Math.Round(stats.TotalBytes / MiB, 3),
        raw_clean_bytes = rawClean,
        raw_clean_mib = Math.Round(rawClean / MiB, 3),
        raw_aspire_bytes = rawAspire,
        ratio_clean_vs_raw = Math.Round(rawClean / (double)stats.TotalBytes, 3),
        parse_seconds = Math.Round(parseSec, 3),
        pack_seconds = Math.Round(packSec, 3),
        rejected_reasons = reasons.OrderByDescending(kv => kv.Value).ToDictionary(kv => kv.Key, kv => kv.Value),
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

    byte[] magic4 = new byte[4];
    using (var fs = File.OpenRead(bmePath)) fs.ReadExactly(magic4);
    if (magic4.SequenceEqual("BME2"u8))
        return RunVerifyV2(bmePath, zipPath, queries);

    var sw = Stopwatch.StartNew();
    using var arch = new BmeArchive(bmePath);
    double openSec = sw.Elapsed.TotalSeconds;
    long fileSize = new FileInfo(bmePath).Length;
    Console.WriteLine(
        $"Opened {bmePath} ({fileSize / (1024.0 * 1024.0):F3} MiB) in {openSec:F3}s | " +
        $"layout={arch.Layout} grp={arch.GroupSize} snap_1e4={arch.Snap1e4} keep_converts={arch.KeepConverts} " +
        $"clean={arch.MapCount:N0} aspire={arch.AspireCount:N0} groups={arch.GroupCount:N0}");

    if (zipPath != null)
    {
        sw.Restart();
        int nClean = 0, nAsp = 0;
        double maxErr = 0.0;
        using var zip = ZipFile.OpenRead(zipPath);
        foreach (var entry in zip.Entries)
        {
            if (!entry.FullName.EndsWith(".osu", StringComparison.OrdinalIgnoreCase)) continue;
            byte[] raw;
            using (var es = entry.Open())
            using (var ms = new MemoryStream((int)entry.Length))
            {
                es.CopyTo(ms);
                raw = ms.ToArray();
            }
            string stem = Path.GetFileNameWithoutExtension(entry.FullName);
            int bid = int.TryParse(stem, out int parsedId) ? parsedId : 0;
            byte[] md5 = MD5.HashData(raw);
            var orig = OsuParser.Parse(raw, bid, arch.KeepConverts);
            if (OsuParser.IsAspire(orig))
            {
                if (arch.AspireCount > 0)
                {
                    if (!arch.TryGetAspireRaw(md5, out var gotRaw) || !gotRaw!.AsSpan().SequenceEqual(raw))
                        throw new InvalidDataException($"Aspire fallback mismatch bid={bid}");
                    nAsp++;
                }
                continue;
            }
            if (!arch.TryGetGameplay(md5, out var dec) || dec == null)
                throw new InvalidDataException($"Missing clean map bid={bid}");
            double err = SoaV2Codec.Verify(orig, dec, arch.Snap1e4, arch.KeepConverts);
            if (err > maxErr) maxErr = err;
            nClean++;
        }
        Console.WriteLine($"Verified {nClean:N0} clean (+{nAsp:N0} aspire) in {sw.Elapsed.TotalSeconds:F2}s (max_slider_len_err={maxErr:E3} px)");
    }

    // Random MD5 lookup benchmark (after 1 warmup pass)
    var rng = new Random(2026);
    int qn = Math.Min(queries, arch.MapCount);
    byte[][] qMd5 = new byte[qn][];
    for (int i = 0; i < qn; i++)
        qMd5[i] = arch.GetIndexedMd5(rng.Next(arch.MapCount));

    long[] tCols = new long[qn];
    long[] tFull = new long[qn];
    double tickToUs = 1_000_000.0 / Stopwatch.Frequency;
    for (int rep = 0; rep < 2; rep++)
    {
        for (int i = 0; i < qn; i++)
        {
            long s0 = Stopwatch.GetTimestamp();
            var cols = arch.GetRawCols(qMd5[i])!;
            long s1 = Stopwatch.GetTimestamp();
            _ = SoaV2Codec.Decode(cols);
            long s2 = Stopwatch.GetTimestamp();
            if (rep == 1)
            {
                tCols[i] = s1 - s0;
                tFull[i] = s2 - s0;
            }
        }
    }
    Array.Sort(tCols);
    Array.Sort(tFull);
    Console.WriteLine(
        $"MD5 lookup bench ({qn:N0} queries, C# Release): " +
        $"cols(zdec+slice) p50={tCols[qn / 2] * tickToUs:F1}us p95={tCols[(int)(qn * 0.95)] * tickToUs:F1}us p99={tCols[(int)(qn * 0.99)] * tickToUs:F1}us | " +
        $"full(C# decode) p50={tFull[qn / 2] * tickToUs:F1}us p95={tFull[(int)(qn * 0.95)] * tickToUs:F1}us p99={tFull[(int)(qn * 0.99)] * tickToUs:F1}us");
    return 0;
}

static int RunVerifyV2(string bmePath, string? zipPath, int queries)
{
    var sw = Stopwatch.StartNew();
    using var arch = new BmeV2Archive(bmePath);
    double openSec = sw.Elapsed.TotalSeconds;
    long fileSize = new FileInfo(bmePath).Length;
    Console.WriteLine(
        $"Opened BME2 {bmePath} ({fileSize / (1024.0 * 1024.0):F3} MiB) in {openSec:F3}s | " +
        $"layout={arch.Layout} backend={arch.Backend} grp={arch.GroupSize} group_cabac={arch.GroupCabac} " +
        $"snap_1e4={arch.Snap1e4} keep_converts={arch.KeepConverts} clean={arch.MapCount:N0} aspire={arch.AspireCount:N0} groups={arch.GroupCount:N0}");

    if (zipPath != null)
    {
        sw.Restart();
        int nClean = 0, nAsp = 0;
        double maxErr = 0.0;
        using var zip = ZipFile.OpenRead(zipPath);
        foreach (var entry in zip.Entries)
        {
            if (!entry.FullName.EndsWith(".osu", StringComparison.OrdinalIgnoreCase)) continue;
            byte[] raw;
            using (var es = entry.Open())
            using (var ms = new MemoryStream((int)entry.Length))
            {
                es.CopyTo(ms);
                raw = ms.ToArray();
            }
            string stem = Path.GetFileNameWithoutExtension(entry.FullName);
            int bid = int.TryParse(stem, out int parsedId) ? parsedId : 0;
            byte[] md5 = MD5.HashData(raw);
            var orig = OsuParser.Parse(raw, bid, arch.KeepConverts);
            if (OsuParser.IsAspire(orig))
            {
                if (arch.AspireCount > 0)
                {
                    if (!arch.TryGetAspireRaw(md5, out var gotRaw) || !gotRaw!.AsSpan().SequenceEqual(raw))
                        throw new InvalidDataException($"Aspire fallback mismatch bid={bid}");
                    nAsp++;
                }
                continue;
            }
            if (!arch.TryGetGameplay(md5, out var dec) || dec == null)
                throw new InvalidDataException($"Missing clean map bid={bid}");
            double err = SoaV2Codec.Verify(orig, dec, arch.Snap1e4, arch.KeepConverts);
            if (err > maxErr) maxErr = err;
            nClean++;
        }
        Console.WriteLine($"Verified {nClean:N0} clean (+{nAsp:N0} aspire) in {sw.Elapsed.TotalSeconds:F2}s (max_slider_len_err={maxErr:E3} px)");
    }

    var rng = new Random(2026);
    int qn = Math.Min(queries, arch.MapCount);
    byte[][] qMd5 = new byte[qn][];
    for (int i = 0; i < qn; i++)
        qMd5[i] = arch.GetIndexedMd5(rng.Next(arch.MapCount));

    long[] tFull = new long[qn];
    double tickToUs = 1_000_000.0 / Stopwatch.Frequency;
    for (int rep = 0; rep < 2; rep++)
    {
        for (int i = 0; i < qn; i++)
        {
            long s0 = Stopwatch.GetTimestamp();
            _ = arch.TryGetGameplay(qMd5[i], out _);
            long s1 = Stopwatch.GetTimestamp();
            if (rep == 1) tFull[i] = s1 - s0;
        }
    }
    Array.Sort(tFull);
    Console.WriteLine(
        $"MD5 lookup bench ({qn:N0} queries, C# Release BME2): " +
        $"full(C# decode) p50={tFull[qn / 2] * tickToUs:F1}us p95={tFull[(int)(qn * 0.95)] * tickToUs:F1}us p99={tFull[(int)(qn * 0.99)] * tickToUs:F1}us");
    return 0;
}
