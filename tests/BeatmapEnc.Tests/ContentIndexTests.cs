using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using NUnit.Framework;

namespace BeatmapEnc.Tests;

public sealed class ContentIndexTests
{
    private string root = null!;
    private string StoreDir => Path.Combine(root, "store");
    private string Bundle => Path.Combine(root, "maps.bme");
    private static readonly BeatmapStoreOptions Options = new() { KeepConverts = true, HotCacheCapacity = 8 };

    [SetUp]
    public void SetUp() => root = Directory.CreateTempSubdirectory("beatmap-enc-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(root, recursive: true);

    private static byte[] Map(int x, string time = "1000") => Encoding.UTF8.GetBytes($"""
        osu file format v14
        [General]
        Mode: 0
        [Metadata]
        BeatmapID:42
        BeatmapSetID:10
        [Difficulty]
        CircleSize:4
        OverallDifficulty:5
        SliderMultiplier:1.4
        SliderTickRate:1
        [TimingPoints]
        0,500,4,2,0,100,1,0
        [HitObjects]
        {x},192,{time},1,0,0:0:0:0:
        """);

    [Test]
    public void ArcPredictionMatchesReference()
    {
        string input = Encoding.UTF8.GetString(Map(100)) +
            "\n100,192,1500,2,0,P|150:90|310:120,1,256.25" +
            "\n310,120,2500,2,0,P|180:256|90:120,2,375" +
            "\n300,200,4500,2,0,P|300:100|300:50,1,150" +
            "\n200,100,5500,1,0";
        var map = OsuParser.Parse(Encoding.UTF8.GetBytes(input), 42, keepConverts: true);
        byte[] blob = BeatmapArchive.EncodeSingleMap(map, keepConverts: true);
        BeatmapCodec.Verify(map, BeatmapArchive.DecodeSingleMap(blob), keepConverts: true);
        Assert.That(Convert.ToHexString(SHA256.HashData(blob)),
            Is.EqualTo("975C9E3F212F781D22F7FCD08C269C62EFE3EA039A2D24869CAE4592F9E7A36A"));
    }

    [Test]
    public void IndependentCabacMapsResetAcrossPriorsAndEvictions()
    {
        var input = new StringBuilder(Encoding.UTF8.GetString(Map(100)));
        for (int i = 0; i < 600; i++)
        {
            int end = 110 + ((i / 300 == 0 ? i : 599 - i) % 300);
            input.Append($"\r100,192,{1500 + 500 * i},2,0,L|{end}:192,1,{end - 100},2|4,0:0|0:0,0:0:0:0:");
        }
        var map = OsuParser.Parse(Encoding.UTF8.GetBytes(input.ToString()), 42, keepConverts: true);
        Assert.That(map.HitObjects.Count, Is.EqualTo(601));
        Assert.That(map.HitObjects[1].EdgeSounds, Is.EqualTo(new byte[] { 2, 4 }));
        byte[] first = BeatmapArchive.EncodeSingleMap(map, keepConverts: true);
        var neutral = new CabacPrior();
        var cols = BeatmapCodec.EncodeBase(map, false, true, out _, neutral);
        BeatmapCodec.Verify(map, BeatmapCodec.Decode(cols, neutral), keepConverts: true);
        BeatmapCodec.Verify(map, BeatmapArchive.DecodeSingleMap(first), keepConverts: true);
        Assert.That(BeatmapArchive.EncodeSingleMap(map, keepConverts: true), Is.EqualTo(first));
    }

    [Test]
    public void UnrepresentablePointCountFailsBeforeProducingAnInvalidStream()
    {
        string input = Encoding.UTF8.GetString(Map(100)) + "\n100,192,1500,2,0,B" +
            string.Concat(Enumerable.Repeat("|110:192", 4096)) + ",1,100";
        var map = OsuParser.Parse(Encoding.UTF8.GetBytes(input), 42, keepConverts: true);
        Assert.That(OsuParser.AspireReason(map), Is.EqualTo("sl_bomb_pts"));
        Assert.Throws<InvalidDataException>(() => BeatmapArchive.EncodeSingleMap(map, keepConverts: true));
    }

    private static void AssertNote(BeatmapStore store, byte[] key, int x)
    {
        Assert.That(store.TryGetGameplay(key, out var result), Is.True);
        Assert.That(result!.HitObjects.Single().X, Is.EqualTo(x));
    }

    [Test]
    public void VersionsStayIndependentAcrossRestartAndCompaction()
    {
        var first = Map(100);
        var second = Map(200);
        var fallback = Map(300, "1000.5");
        var a = SHA256.HashData(first);
        var b = SHA256.HashData(second);
        var c = SHA256.HashData(fallback);
        using (var store = BeatmapStore.OpenOrCreate(StoreDir, Options))
        {
            Assert.That(store.Put(first, 42, flushToDisk: false), Is.EqualTo(PutStatus.InsertedGameplay));
            AssertNote(store, a, 100);
            Assert.That(store.PutBatch([(first, 42), (second, 42), (fallback, 42), (second, 42)]),
                Is.EqualTo((1, 1, 2)));
            Assert.Throws<ArgumentException>(() => store.Delete(new byte[16]));
            Assert.Throws<ArgumentException>(() => store.Contains(new byte[16]));
        }
        using (var store = BeatmapStore.OpenOrCreate(StoreDir, Options))
        {
            AssertNote(store, a, 100);
            AssertNote(store, b, 200);
            Assert.That(store.TryGetAspireRaw(c, out var raw), Is.True);
            Assert.That(raw, Is.EqualTo(fallback));
            store.FlushWalToShard();
            Assert.That(store.Delete(a), Is.True);
            Assert.That(store.TryGetGameplay(a, out _), Is.False);
            store.Put(Map(400), 42);
            store.FlushWalToShard();
        }
        using (var store = BeatmapStore.OpenOrCreate(StoreDir, Options))
        {
            Assert.That(store.Contains(a), Is.False);
            AssertNote(store, b, 200);
            var compact = store.CompactAll();
            Assert.That(compact.ReclaimedTombstones, Is.EqualTo(1));
        }
        using (var store = BeatmapStore.OpenOrCreate(StoreDir, Options))
        {
            Assert.That(store.Contains(a), Is.False);
            AssertNote(store, b, 200);
            Assert.That(store.TryGetAspireRaw(c, out var raw), Is.True);
            Assert.That(raw, Is.EqualTo(fallback));
            Assert.That(store.SampleGameplayKeys(100), Has.Count.EqualTo(2));
        }
    }

    [Test]
    public void FullKeyUsedEvenWhenOnlyLastByteDiffers()
    {
        // Synthetic index keys model a shared 16-byte identifier, without constructing a hash collision.
        byte[] a = new byte[32], b = new byte[32];
        b[^1] = 1;
        Assert.That(Sha256Key.FromSpan(a), Is.Not.EqualTo(Sha256Key.FromSpan(b)));
        Assert.That(Sha256Key.FromHex(Convert.ToHexString(b)).ToBytes(), Is.EqualTo(b));
        BeatmapArchive.Write(Bundle, [(b, OsuParser.Parse(Map(200))), (a, OsuParser.Parse(Map(100)))]);
        using (var store = BeatmapStore.OpenOrCreate(StoreDir, new() { HotCacheCapacity = 2 }))
        {
            store.ImportBaseShard(Bundle);
            AssertNote(store, a, 100);
            AssertNote(store, b, 200);
            Assert.That(store.Delete(b), Is.True);
        }
        using var reopened = BeatmapStore.OpenOrCreate(StoreDir);
        Assert.That(reopened.Contains(b), Is.False);
        AssertNote(reopened, a, 100);
    }

    [TestCase(BmeLayout.GroupPcol, BmeBackend.Zstd)]
    [TestCase(BmeLayout.PerMap, BmeBackend.Brotli)]
    public void ZipIndexesOriginalBytesIncludingLineEndings(BmeLayout layout, BmeBackend backend)
    {
        var zip = Path.Combine(root, "maps.zip");
        var first = Map(100);
        var second = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(first).ReplaceLineEndings("\n") + "\n");
        var raw = Map(200, "1000.5");
        using (var output = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            int id = 0;
            foreach (var bytes in new[] { first, second, raw })
            {
                using var stream = output.CreateEntry($"{++id}.osu").Open();
                stream.Write(bytes);
            }
        }
        var stats = BeatmapArchive.WriteFromZip(zip, Bundle, layout, backend, aspireFallback: true).Stats;
        Assert.That(stats.GameplayIndexBytes, Is.EqualTo(2 * 38));
        using var archive = new BeatmapArchive(Bundle);
        Assert.That(archive.Format, Is.EqualTo("BME3"));
        Assert.That(archive.ContainsGameplay(SHA256.HashData(first)), Is.True);
        Assert.That(archive.ContainsGameplay(SHA256.HashData(second)), Is.True);
        Assert.That(archive.TryGetAspireRaw(SHA256.HashData(raw), out var restored), Is.True);
        Assert.That(restored, Is.EqualTo(raw));
        Assert.Throws<ArgumentException>(() => archive.Contains(new byte[16]));
    }

    [Test]
    public void LegacyArchiveMagicAndOldWalRejectedWithoutModifyingFiles()
    {
        // Legacy BME2 magic is rejected directly by BeatmapArchive (no MD5 compatibility layer).
        var raw = Map(100, "1000.5");
        var key = MD5.HashData(raw);
        var payload = BeatmapArchive.CompressRawPayload(raw, BmeBackend.Zstd, 3);
        using (var w = new BinaryWriter(File.Create(Bundle)))
        {
            w.Write("BME2"u8);
            w.Write((byte)BmeLayout.PerMap);
            w.Write((byte)0);
            w.Write((ushort)1);
            foreach (var i in new[] { 0, 0, 1, 0, 40, 40, 48, 76 }) w.Write(i);
            w.Write(0L);
            w.Write(key);
            w.Write(0L);
            w.Write(payload.Length);
            w.Write(payload);
        }
        Assert.Throws<InvalidDataException>(() => { using var _ = new BeatmapArchive(Bundle); });
        using (var store = BeatmapStore.OpenOrCreate(StoreDir))
            Assert.Throws<InvalidDataException>(() => store.ImportBaseShard(Bundle, moveFile: true));
        Assert.That(File.Exists(Bundle), Is.True);
        string wal = Path.Combine(StoreDir, "delta.wal");
        byte[] legacy = "BMW1old-record"u8.ToArray();
        File.WriteAllBytes(wal, legacy);
        Assert.Throws<InvalidDataException>(() => BeatmapStore.OpenOrCreate(StoreDir));
        Assert.That(File.ReadAllBytes(wal), Is.EqualTo(legacy));
        File.WriteAllText(Path.Combine(StoreDir, "manifest.json"), """{"Version":1}""");
        Assert.Throws<InvalidDataException>(() => BeatmapStore.OpenOrCreate(StoreDir));
    }

    [TestCase(BmeLayout.PerMap, false)]
    [TestCase(BmeLayout.GroupPcol, false)]
    [TestCase(BmeLayout.GroupPcol, true)]
    public void NewComboAndRushCraftedRoundTripAcrossFormatsAndToOsuText(BmeLayout layout, bool groupCabac)
    {
        byte[] stdRaw = Encoding.UTF8.GetBytes(
            "\r\n\r\nosu file format v14\r" +
            "[General]\rMode: 0\r" +
            "[Metadata]\rBeatmapID:1\rBeatmapSetID:10\rTags: alpha CRAFTED beta\r" +
            "[Difficulty]\rCircleSize:4\rOverallDifficulty:5\rSliderMultiplier:1.4\rSliderTickRate:1\r" +
            "[TimingPoints]\r0,500,4,2,0,100,1,0\r" +
            "[HitObjects]\r" +
            "100,192,1000,5,0,0:0:0:0:\r" +
            "200,192,1500,1,2,0:0:0:0:\r" +
            "256,192,2000,6,4,L|356:192,1,100,4|0\r" +
            "256,192,3000,12,0,4000,0:0:0:0:\r");
        byte[] taikoRaw = Encoding.UTF8.GetBytes("""
            osu file format v14
            [General]
            Mode: 1
            [Metadata]
            BeatmapID:2
            BeatmapSetID:20
            Tags: handcrafted uncrafted crafted-map
            [Difficulty]
            CircleSize:4
            OverallDifficulty:5
            SliderMultiplier:1.4
            SliderTickRate:1
            [TimingPoints]
            0,500,4,2,0,100,1,0
            [HitObjects]
            256,192,1000,5,0,0:0:0:0:
            256,192,1500,1,8,0:0:0:0:
            """);
        byte[] catchRaw = Encoding.UTF8.GetBytes("""
            osu file format v14
            [General]
            Mode: 2
            [Metadata]
            BeatmapID:3
            BeatmapSetID:30
            Tags: crafted
            [Difficulty]
            CircleSize:4
            OverallDifficulty:5
            SliderMultiplier:1.4
            SliderTickRate:1
            [TimingPoints]
            0,500,4,2,0,100,1,0
            [HitObjects]
            120,192,1000,1,0,0:0:0:0:
            240,192,1500,5,0,0:0:0:0:
            """);

        var stdOrig = OsuParser.Parse(stdRaw, 1, keepConverts: true);
        var taikoOrig = OsuParser.Parse(taikoRaw, 2, keepConverts: true);
        var catchOrig = OsuParser.Parse(catchRaw, 3, keepConverts: true);
        Assert.That(stdOrig.FormatVersion, Is.EqualTo(14));
        Assert.That(stdOrig.IsRushCrafted, Is.True);
        Assert.That(taikoOrig.IsRushCrafted, Is.False);
        Assert.That(catchOrig.IsRushCrafted, Is.True);

        var entries = new List<(byte[] Sha256, ParsedBeatmap Bm)>
        {
            (SHA256.HashData(stdRaw), stdOrig),
            (SHA256.HashData(taikoRaw), taikoOrig),
            (SHA256.HashData(catchRaw), catchOrig),
        };
        BeatmapArchive.Write(Bundle, entries, layout, BmeBackend.Brotli, quality: 5, keepConverts: true, groupCabac: groupCabac);
        using var arch = new BeatmapArchive(Bundle);

        foreach (var (key, orig) in entries)
        {
            Assert.That(arch.TryGetGameplay(key, out var dec), Is.True);
            BeatmapCodec.Verify(orig, dec!, snap1e4: false, keepConverts: true);
            byte[] retext = Encoding.UTF8.GetBytes(OsuParser.ToOsuText(dec!));
            var reparsed = OsuParser.Parse(retext, orig.BeatmapId, keepConverts: true);
            BeatmapCodec.Verify(orig, reparsed.Mode == 0 ? BeatmapArchive.DecodeSingleMap(BeatmapArchive.EncodeSingleMap(reparsed, keepConverts: true)) : dec!, snap1e4: false, keepConverts: true);
            Assert.That(reparsed.IsRushCrafted, Is.EqualTo(orig.IsRushCrafted));
            Assert.That(reparsed.HitObjects.Select(o => (o.TypeFlags & 4) != 0),
                Is.EqualTo(orig.HitObjects.Select(o => (o.TypeFlags & 4) != 0)));
        }

        // Single-map + BeatmapStore compaction round-trip
        var single = BeatmapArchive.DecodeSingleMap(BeatmapArchive.EncodeSingleMap(stdOrig, keepConverts: true));
        BeatmapCodec.Verify(stdOrig, single, keepConverts: true);

        using (var store = BeatmapStore.OpenOrCreate(StoreDir, Options))
        {
            Assert.That(store.Put(stdRaw, 1), Is.EqualTo(PutStatus.InsertedGameplay));
            Assert.That(store.Put(taikoRaw, 2), Is.EqualTo(PutStatus.InsertedGameplay));
            store.FlushWalToShard();
            store.CompactAll();
            Assert.That(store.TryGetGameplay(SHA256.HashData(stdRaw), out var fromStore), Is.True);
            BeatmapCodec.Verify(stdOrig, fromStore!, keepConverts: true);
        }

        // Core mode (keepConverts=false) still keeps IsRushCrafted in hdr flag bit, drops nc column.
        var stdCoreOrig = OsuParser.Parse(stdRaw, 1, keepConverts: false);
        var stdCoreDec = BeatmapArchive.DecodeSingleMap(BeatmapArchive.EncodeSingleMap(stdCoreOrig, keepConverts: false));
        BeatmapCodec.Verify(stdCoreOrig, stdCoreDec, keepConverts: false);
        Assert.That(stdCoreDec.IsRushCrafted, Is.True);
        Assert.That(stdCoreDec.HitObjects.All(o => !o.NewCombo), Is.True);

        // Verify catches IsRushCrafted and NewCombo mismatches.
        single.IsRushCrafted = false;
        Assert.Throws<InvalidDataException>(() => BeatmapCodec.Verify(stdOrig, single, keepConverts: true));
        single.IsRushCrafted = true;
        single.HitObjects[0].NewCombo = false;
        Assert.Throws<InvalidDataException>(() => BeatmapCodec.Verify(stdOrig, single, keepConverts: true));
    }

    [Test]
    public void WrongKeyWidthsAndMislabeledFallbacksFailBeforePublishing()
    {
        var raw = Map(100);
        Assert.Throws<ArgumentException>(() =>
            BeatmapArchive.Write(Bundle, [(new byte[16], OsuParser.Parse(raw))]));
        Assert.That(File.Exists(Bundle), Is.False);
        Assert.Throws<InvalidDataException>(() =>
            BeatmapArchive.Write(Bundle, [(SHA256.HashData(raw), OsuParser.Parse(raw))],
                aspireFallback: [(new byte[32], Map(200, "1000.5"))]));
        Assert.That(File.Exists(Bundle), Is.False);
    }

    [Test]
    public void ConcurrentIngestDeduplicatesOnlyIdenticalBytes()
    {
        var maps = Enumerable.Range(1, 12).Select(i => Map(20 * i)).ToArray();
        using var store = BeatmapStore.OpenOrCreate(StoreDir, Options);
        Parallel.For(0, 48, i =>
        {
            var raw = maps[i % maps.Length];
            store.Put(raw, 42, flushToDisk: false);
            AssertNote(store, SHA256.HashData(raw), (i % maps.Length + 1) * 20);
        });
        Assert.That(store.GetStatus().WalLiveGameplay, Is.EqualTo(maps.Length));
        store.FlushWalToShard();
        Assert.That(store.GetStatus().ShardTotalGameplay, Is.EqualTo(maps.Length));
    }

    [Test]
    public void TruncatedLastWalRecordKeepsEarlierKeys()
    {
        using (var store = BeatmapStore.OpenOrCreate(StoreDir))
        {
            store.Put(Map(100));
            store.Put(Map(200));
        }
        string wal = Path.Combine(StoreDir, "delta.wal");
        using (var stream = File.OpenWrite(wal))
            stream.SetLength(stream.Length - 2);
        using var reopened = BeatmapStore.OpenOrCreate(StoreDir);
        Assert.That(reopened.GetStatus().TruncatedWalRecordsOnOpen, Is.EqualTo(1));
        AssertNote(reopened, SHA256.HashData(Map(100)), 100);
        Assert.That(reopened.Contains(SHA256.HashData(Map(200))), Is.False);
    }
}
