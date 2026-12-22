using BeatmapEnc;
using BeatmapEnc.Replay;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length != 3) throw new ArgumentException("Expected maps.zip frames.bin absolute-path-to-liblzma");
var lib = NativeLibrary.Load(Path.GetFullPath(args[2]));
NativeLibrary.SetDllImportResolver(typeof(Xz).Assembly, (name, _, _) => name == "lzma" ? lib : IntPtr.Zero);
Console.WriteLine($"liblzma {Marshal.PtrToStringAnsi(Xz.lzma_version_string())}, .NET {Environment.Version}");
foreach (bool maps in new[] { true, false })
{
    int n = maps ? 500 : 40;
    var raw = new List<byte[]>();
    var frames = new List<ReplayData>();
    if (maps)
    {
        using var zip = ZipFile.OpenRead(args[0]);
        var rng = new Random(2026);
        foreach (var entry in zip.Entries.OrderBy(_ => rng.Next()))
        {
            using var input = entry.Open();
            using var ms = new MemoryStream();
            input.CopyTo(ms);
            var bytes = ms.ToArray();
            try
            {
                var map = Parse(bytes);
                if (map.Mode != 0 || OsuParser.IsAspire(map)) continue;
            }
            catch (FormatException) { continue; }
            raw.Add(bytes);
            if (raw.Count == n) break;
        }
    }
    else
    {
        using var reader = new BinaryReader(File.OpenRead(args[1]));
        while (frames.Count < n)
        {
            int len = reader.ReadInt32();
            uint seed = reader.ReadUInt32();
            var buf = new byte[checked(len + 5)];
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(1), seed);
            reader.BaseStream.ReadExactly(buf.AsSpan(5));
            raw.Add(buf);
            frames.Add(ReadReplay(buf));
        }
    }
    if (raw.Count != n) throw new InvalidDataException("Insufficient input");
    Console.WriteLine($"{(maps ? "maps" : "replays")} {n} bytes {raw.Sum(b => b.Length)} frames {frames.Sum(f => f.Frames.Length)}");
    string[] codecs = ["deflate", "brotli", "zstd", "xz", "beatmap_enc"];
    var blobs = new byte[n][];
    for (int round = -1; round < 3; round++)
    foreach (var codec in round == 1 ? codecs.Reverse() : codecs)
    {
        int count = round < 0 ? (maps ? 20 : 3) : n;
        void Encode(int i) => blobs[i] = codec switch
        {
            "beatmap_enc" => maps ? BeatmapArchive.EncodeSingleMap(Parse(raw[i]), keepConverts: true)
                                  : ReplayCodec.Encode(frames[i]),
            "xz" => Xz.Transform(raw[i], true),
            "deflate" => Deflate(raw[i], true),
            "brotli" => BeatmapArchive.CompressRawPayload(raw[i], BmeBackend.Brotli, 6),
            _ => BeatmapArchive.CompressRawPayload(raw[i], BmeBackend.Zstd, 15)
        };
        void Decode(int i, bool check)
        {
            byte[] restored = codec switch
            {
                "beatmap_enc" => null,
                "xz" => Xz.Transform(blobs[i], false),
                "deflate" => Deflate(blobs[i], false),
                "brotli" => BeatmapArchive.DecompressRawPayload(blobs[i], BmeBackend.Brotli),
                _ => BeatmapArchive.DecompressRawPayload(blobs[i], BmeBackend.Zstd)
            };
            if (check && restored != null && !raw[i].AsSpan().SequenceEqual(restored))
                throw new InvalidDataException("Byte mismatch");
            if (maps)
            {
                if (restored != null) { Parse(restored); return; }
                var decoded = BeatmapArchive.DecodeSingleMap(blobs[i]);
                if (check) BeatmapCodec.Verify(Parse(raw[i]), decoded, keepConverts: true);
            }
            else
            {
                var replay = restored == null ? ReplayCodec.Decode(blobs[i]) : ReadReplay(restored);
                if (check && !frames[i].BitEquals(replay)) throw new InvalidDataException("Replay mismatch");
            }
        }
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < count; i++) Encode(i);
        double enc = sw.Elapsed.TotalMilliseconds;
        sw.Restart();
        for (int j = 0; j < 3; j++)
            for (int i = 0; i < count; i++) Decode(i, false);
        double dec = sw.Elapsed.TotalMilliseconds / 3;
        if (round <= 0)
            for (int i = 0; i < count; i++) Decode(i, true);
        if (round < 0) continue;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var b in blobs) hash.AppendData(b);
        Console.WriteLine($"{round} {codec} {blobs.Sum(b => b.Length)} {enc:F3} {dec:F3} {Convert.ToHexString(hash.GetHashAndReset())}");
    }
}

static ParsedBeatmap Parse(byte[] b) => OsuParser.Parse(b, 42, true);
static ReplayData ReadReplay(byte[] b) => ReplayData.FromRawRecords(b.AsSpan(5), b[0], BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(1)));

static byte[] Deflate(byte[] b, bool encode)
{
    using var ms = new MemoryStream();
    if (encode)
    {
        using var stream = new DeflateStream(ms, CompressionLevel.Optimal, true);
        stream.Write(b);
    }
    else
    {
        using var stream = new DeflateStream(new MemoryStream(b), CompressionMode.Decompress);
        stream.CopyTo(ms);
    }
    return ms.ToArray();
}

static class Xz
{
    [DllImport("lzma")] internal static extern IntPtr lzma_version_string();
    [DllImport("lzma")] static extern int lzma_easy_buffer_encode(uint preset, int check, IntPtr allocator,
        byte[] input, nuint size, [Out] byte[] output, ref nuint pos, nuint cap);
    [DllImport("lzma")] static extern int lzma_stream_buffer_decode(ref ulong limit, uint flags, IntPtr allocator,
        byte[] input, ref nuint offset, nuint size, [Out] byte[] output, ref nuint pos, nuint cap);

    public static byte[] Transform(byte[] input, bool encode)
    {
        nuint pos = 0, offset = 0, size = (nuint)input.Length;
        ulong limit = 128UL << 20;
        // Prefix the uncompressed length so the decoder can allocate its own buffer.
        var output = new byte[encode ? input.Length * 2 + 1024 : BinaryPrimitives.ReadInt32LittleEndian(input)];
        if (encode) { BinaryPrimitives.WriteInt32LittleEndian(output, input.Length); pos = 4; }
        else offset = 4;
        int rc = encode ? lzma_easy_buffer_encode(6, 1, IntPtr.Zero, input, size, output, ref pos, (nuint)output.Length)
                        : lzma_stream_buffer_decode(ref limit, 0, IntPtr.Zero, input, ref offset, size, output, ref pos, (nuint)output.Length);
        if (rc != 0) throw new InvalidDataException($"liblzma error {rc}");
        return encode ? output[..(int)pos] : output;
    }
}
