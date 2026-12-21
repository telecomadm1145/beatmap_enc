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
        BmeV2Archive.Write(Bundle, [(b, OsuParser.Parse(Map(200))), (a, OsuParser.Parse(Map(100)))]);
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
        var stats = BmeV2Archive.WriteFromZip(zip, Bundle, layout, backend, aspireFallback: true).Stats;
        Assert.That(stats.GameplayIndexBytes, Is.EqualTo(2 * 38));
        using var archive = new BmeV2Archive(Bundle);
        Assert.That(archive.Format, Is.EqualTo("BME3"));
        Assert.That(archive.ContainsGameplay(SHA256.HashData(first)), Is.True);
        Assert.That(archive.ContainsGameplay(SHA256.HashData(second)), Is.True);
        Assert.That(archive.TryGetAspireRaw(SHA256.HashData(raw), out var restored), Is.True);
        Assert.That(restored, Is.EqualTo(raw));
        Assert.Throws<ArgumentException>(() => archive.Contains(new byte[16]));
        Assert.Throws<InvalidOperationException>(() => archive.GetIndexedMd5(0));
    }

    [Test]
    public void LegacyArchiveReadOnlyAndOldWalNeverReplayedAsSha256()
    {
        // Legacy BME2 with no gameplay entries, a single fallback row and an embedded payload.
        var raw = Map(100, "1000.5");
        var key = MD5.HashData(raw);
        var payload = BmeV2Archive.CompressRawPayload(raw, BmeBackend.Zstd, 3);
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
        using (var old = new BmeV2Archive(Bundle))
        {
            Assert.That(old.GetAspireMd5(0), Is.EqualTo(key));
            Assert.That(old.TryGetAspireRaw(key, out var result), Is.True);
            Assert.That(result, Is.EqualTo(raw));
        }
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

    [Test]
    public void WrongKeyWidthsAndMislabeledFallbacksFailBeforePublishing()
    {
        var raw = Map(100);
        Assert.Throws<ArgumentException>(() =>
            BmeV2Archive.Write(Bundle, [(new byte[16], OsuParser.Parse(raw))]));
        Assert.That(File.Exists(Bundle), Is.False);
        Assert.Throws<InvalidDataException>(() =>
            BmeV2Archive.Write(Bundle, [(SHA256.HashData(raw), OsuParser.Parse(raw))],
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
