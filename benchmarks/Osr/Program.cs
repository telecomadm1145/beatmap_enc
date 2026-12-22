using BeatmapEnc.Replay;
using SharpCompress.Compressors.LZMA;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
if (args.Length is < 1 or > 2)
    throw new ArgumentException("Expected a directory of standard .osr files or a stream bundle, optionally followed by frames.bin");

var originals = ReadStreams(args[0]).ToArray();
if (originals.Length == 0) throw new InvalidDataException("No frame streams");
var data = originals.Select(DecodeOsr).ToArray();
if (args.Length == 2)
{
    using var reader = new BinaryReader(File.OpenRead(args[1]));
    foreach (var item in data)
    {
        int size = reader.ReadInt32();
        uint seed = reader.ReadUInt32();
        if (size != item.Frames.Length * ReplayData.FrameByteSize || seed != item.Seed ||
            !item.AsRawRecords().SequenceEqual(reader.ReadBytes(size)))
            throw new InvalidDataException("Original .osr does not match the reference frames");
    }
    Console.WriteLine($"Reference frames and seeds matched: {data.Length}");
}

int count = data.Length;
long frames = data.Sum(s => (long)s.Frames.Length);
Console.WriteLine($".NET {Environment.Version}, SharpCompress {typeof(LzmaStream).Assembly.GetName().Version}");
Console.WriteLine($"Replays {count}, frames {frames}, original LZMA bytes {originals.Sum(b => (long)b.Length)}");
var output = new byte[count][];
var times = new Dictionary<string, List<double>>();
double Time(string key, int n, int repeat, Action<int> action)
{
    long start = Stopwatch.GetTimestamp();
    for (int j = 0; j < repeat; j++)
        for (int i = 0; i < n; i++) action(i);
    double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds / repeat;
    if (!times.TryGetValue(key, out var values)) times[key] = values = [];
    values.Add(ms);
    return ms;
}

Console.WriteLine("pass codec bytes encode_ms decode_ms original_decode_ms");
for (int pass = -1; pass < 6; pass++)
{
    bool warmup = pass < 0;
    bool reverse = pass % 2 == 1;
    int n = warmup ? Math.Min(3, count) : count;
    if (pass == 0) times.Clear();
    foreach (bool osr in reverse ? new[] { false, true } : new[] { true, false })
    {
        string codec = osr ? "osr" : "beatmap_enc";
        double encode = Time(codec + " encode", n, 1, i => output[i] = osr ? EncodeOsr(data[i]) : ReplayCodec.Encode(data[i]));
        ReplayData Decode(int i) => osr ? DecodeOsr(output[i]) : ReplayCodec.Decode(output[i]);
        double original = 0;
        double ReadOriginals() => Time("original decode", n, 3, i => DecodeOsr(originals[i]));
        if (osr && reverse) original = ReadOriginals();
        double decode = Time(codec + " decode", n, 3, i => Decode(i));
        if (osr && !reverse) original = ReadOriginals();
        for (int i = 0; i < n; i++)
            if (!Decode(i).BitEquals(data[i])) throw new InvalidDataException($"{codec} frame or seed mismatch at index {i}");
        if (warmup) continue;
        string source = osr ? original.ToString("F3") : "-";
        Console.WriteLine($"{pass} {codec} {output.Sum(b => (long)b.Length)} {encode:F3} {decode:F3} {source}");
        if (osr && pass == 0)
        {
            int identical = 0, sameText = 0, commaOnly = 0;
            for (int i = 0; i < count; i++)
            {
                if (output[i].AsSpan().SequenceEqual(originals[i])) { identical++; continue; }
                string before = ReadText(originals[i]);
                string after = ReadText(output[i]);
                if (before == after) sameText++;
                else if (before == after + ",") commaOnly++;
            }
            Console.WriteLine($"LZMA streams: {identical}/{count} identical, {sameText} changed with same text, {commaOnly} dropped trailing comma");
        }
    }
}
foreach (var (key, values) in times)
{
    values.Sort();
    double median = (values[(values.Count - 1) / 2] + values[values.Count / 2]) / 2;
    Console.WriteLine($"{key}: {median:F3} ms, {frames * 1000 / median:F0} frames/s");
}

static IEnumerable<byte[]> ReadStreams(string path)
{
    if (Directory.Exists(path))
    {
        foreach (var file in Directory.EnumerateFiles(path, "*.osr").Order(StringComparer.Ordinal))
        {
            var parts = OsrEnvelope.Split(File.ReadAllBytes(file));
            if (parts.Mode == 0 && parts.FrameLzma.Length > 0) yield return parts.FrameLzma;
        }
        yield break;
    }
    using var source = new BinaryReader(File.OpenRead(path));
    while (source.BaseStream.Position < source.BaseStream.Length)
    {
        int length = source.ReadInt32();
        if (length < 13 || length > source.BaseStream.Length - source.BaseStream.Position)
            throw new InvalidDataException("Invalid LZMA stream length");
        yield return source.ReadBytes(length);
    }
}

// Match LegacyScoreEncoder's standard frame formatting and LZMA settings.
// Preserve the seed so ReplayData.BitEquals covers all fields.
static byte[] EncodeOsr(ReplayData replay)
{
    var text = new StringBuilder();
    int last = 0;
    foreach (var f in replay.Frames)
    {
        int time = checked((int)Math.Round(f.Time));
        text.Append(FormattableString.Invariant($"{time - last}|{f.X}|{f.Y}|{(int)f.Keys},"));
        last = time;
    }
    text.Append("-12345|0|0|").Append((int)replay.Seed);
    byte[] input = Encoding.ASCII.GetBytes(text.ToString());
    using var stream = new MemoryStream();
    using (var lzma = LzmaStream.Create(new LzmaEncoderProperties(false, 1 << 21, 255), false, stream))
    {
        stream.Write(lzma.Properties);
        Span<byte> size = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(size, input.Length);
        stream.Write(size);
        lzma.Write(input);
    }
    return stream.ToArray();
}

static string ReadText(byte[] bytes)
{
    using var stream = new MemoryStream(bytes);
    byte[] properties = new byte[5];
    stream.ReadExactly(properties);
    Span<byte> size = stackalloc byte[8];
    stream.ReadExactly(size);
    using var lzma = LzmaStream.Create(properties, stream, stream.Length - stream.Position, BinaryPrimitives.ReadInt64LittleEndian(size));
    using var reader = new StreamReader(lzma);
    return reader.ReadToEnd();
}

// End at raw frames before gameplay-specific offsets, frame removal or ruleset conversion.
static ReplayData DecodeOsr(byte[] bytes)
{
    var frames = new List<ReplayFrame>();
    long time = 0;
    uint seed = 0;
    foreach (string record in ReadText(bytes).Split(','))
    {
        if (record.Length == 0) continue;
        string[] fields = record.Split('|');
        if (fields.Length != 4) throw new InvalidDataException("Malformed frame");
        if (fields[0] == "-12345")
        {
            seed = unchecked((uint)long.Parse(fields[3], CultureInfo.InvariantCulture));
            continue;
        }
        if (!int.TryParse(fields[0], out int delta))
            delta = checked((int)Math.Round(float.Parse(fields[0], CultureInfo.InvariantCulture)));
        time += delta;
        float x = float.Parse(fields[1], CultureInfo.InvariantCulture);
        float y = float.Parse(fields[2], CultureInfo.InvariantCulture);
        if (!(MathF.Abs(x) <= 131072 && MathF.Abs(y) <= 131072)) throw new InvalidDataException("Invalid coordinates");
        frames.Add(new ReplayFrame(time, x, y, (uint)int.Parse(fields[3], CultureInfo.InvariantCulture)));
    }
    return new ReplayData(0, seed, frames.ToArray());
}
