using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace BeatmapEnc;

/// <summary>
/// Versioned, codec-independent canonical SHA-256 over the gameplay-relevant semantics
/// of a .osu beatmap file (format tag <c>GP1\0</c>).
///
/// Covers 100% of parseable beatmaps — both standard/convert maps and Aspire/boundary maps
/// (v128 float coordinates, fractional timestamps, multi-segment curve tokens such as
/// <c>D|I|C|K|S|B</c>, NaN timing points, int32 meter/slides/anchors, negative durations,
/// mania sliders/duplicates, non-finite StackLeniency, NewCombo, and Rush's <c>crafted</c> tag).
///
/// Independent of BOM, CRLF/LF/CR, leading blank lines, trailing newlines/whitespace,
/// comments, [Editor], [Colours], Storyboard/non-Break [Events], audio/sample banks,
/// [Metadata] (except the Rush <c>crafted</c> tag word), BeatmapID/BeatmapSetID, and
/// any compression codec/backend/prior version.
/// </summary>
public static class GameplayHash
{
    public const string FormatTag = "GP1";
    private static readonly byte[] Magic = "GP1\0"u8.ToArray();
    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];
    private const int CanonicalFloatNaNBits = 0x7FC00000;
    private const long CanonicalDoubleNaNBits = 0x7FF8000000000000L;

    public static string ComputeHex(ReadOnlySpan<byte> rawOsuBytes)
        => Convert.ToHexStringLower(Compute(rawOsuBytes));

    public static byte[] Compute(ReadOnlySpan<byte> rawOsuBytes)
    {
        if (rawOsuBytes.StartsWith(Utf8Bom))
            rawOsuBytes = rawOsuBytes[Utf8Bom.Length..];

        // Normalize CRLF and lone CR to LF without allocating unnecessarily when already pure LF.
        string text = Encoding.UTF8.GetString(rawOsuBytes);
        if (text.IndexOf('\r') >= 0)
            text = text.Replace("\r\n", "\n").Replace('\r', '\n');

        int formatVersion = 14;
        int mode = 0;
        float stackLeniency = 0.7f;
        float drainRate = 5f;
        float circleSize = 5f;
        float overallDifficulty = 5f;
        float approachRate = 5f;
        bool hasApproachRate = false;
        double sliderMultiplier = 1.4;
        double sliderTickRate = 1.0;
        bool isRushCrafted = false;

        var breaks = new List<(double Start, double End)>();
        var timingPoints = new List<CanonicalTimingPoint>();
        // Stream HitObjects directly into a second incremental hash? No, header fields like
        // IsRushCrafted or FormatVersion can appear anywhere before [HitObjects], and
        // technically sections can be out of order. So we parse header/breaks/tps and collect
        // hitobject lines (as slices of `text`), then hash everything deterministically in
        // fixed section order with zero extra object allocations.
        var hitObjectLines = new List<(int Start, int Length)>();

        bool sawHeader = false;
        string section = "";
        int pos = 0;
        int textLen = text.Length;

        while (pos <= textLen)
        {
            int nl = text.IndexOf('\n', pos);
            int lineStart = pos;
            int lineEnd = nl >= 0 ? nl : textLen;
            pos = nl >= 0 ? nl + 1 : textLen + 1;

            ReadOnlySpan<char> line = text.AsSpan(lineStart, lineEnd - lineStart).Trim();
            if (line.Length == 0)
                continue;

            if (!sawHeader)
            {
                sawHeader = true;
                if (line.StartsWith("osu file format v", StringComparison.Ordinal))
                {
                    int vi = line.LastIndexOf('v');
                    if (vi >= 0 && int.TryParse(line[(vi + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int ver))
                        formatVersion = ver;
                    continue;
                }
            }

            if (line.StartsWith("//", StringComparison.Ordinal) && section != "Metadata")
                continue;

            if (line.Length >= 2 && line[0] == '[' && line[^1] == ']')
            {
                section = line[1..^1].ToString();
                continue;
            }

            switch (section)
            {
                case "General":
                    ParseGeneral(line, ref mode, ref stackLeniency);
                    break;
                case "Metadata":
                    ParseMetadata(line, ref isRushCrafted);
                    break;
                case "Difficulty":
                    ParseDifficulty(line, ref drainRate, ref circleSize, ref overallDifficulty,
                        ref approachRate, ref hasApproachRate, ref sliderMultiplier, ref sliderTickRate);
                    break;
                case "Events":
                    ParseEvent(line, breaks);
                    break;
                case "TimingPoints":
                    ParseTimingPoint(line, timingPoints);
                    break;
                case "HitObjects":
                    // Trim bounds into `text` so we preserve exact line order without copying strings.
                    int s = lineStart;
                    int e = lineEnd;
                    while (s < e && char.IsWhiteSpace(text[s])) s++;
                    while (e > s && char.IsWhiteSpace(text[e - 1])) e--;
                    if (e > s) hitObjectLines.Add((s, e - s));
                    break;
            }
        }

        if (!hasApproachRate)
            approachRate = overallDifficulty;

        bool isLazerV128 = formatVersion >= 128;

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var writer = new HashWriter(hasher);

        // Domain separation & format version
        hasher.AppendData(Magic);

        // Header
        writer.WriteInt32(formatVersion);
        byte headerFlags = 0;
        if (isRushCrafted) headerFlags |= 1;
        if (isLazerV128) headerFlags |= 2;
        writer.WriteByte(headerFlags);
        writer.WriteInt32(mode);
        writer.WriteFloatCanonical(stackLeniency);
        writer.WriteFloatCanonical(drainRate);
        writer.WriteFloatCanonical(circleSize);
        writer.WriteFloatCanonical(overallDifficulty);
        writer.WriteFloatCanonical(approachRate);
        writer.WriteDoubleCanonical(sliderMultiplier);
        writer.WriteDoubleCanonical(sliderTickRate);

        // Breaks (exact file order)
        writer.WriteInt32(breaks.Count);
        foreach (var br in breaks)
        {
            writer.WriteDoubleCanonical(br.Start);
            writer.WriteDoubleCanonical(br.End);
        }

        // TimingPoints (exact file order, no dedup)
        writer.WriteInt32(timingPoints.Count);
        foreach (var tp in timingPoints)
        {
            writer.WriteDoubleCanonical(tp.Offset);
            writer.WriteDoubleCanonical(tp.BeatLength);
            writer.WriteInt32(tp.Meter);
            writer.WriteByte(tp.Flags);
        }

        // HitObjects (exact file order; count is written after filtering valid >=5-field lines)
        // Use a small counting/streaming pass? Since invalid lines (<5 fields) are skipped,
        // write each valid object with tag=1 and terminate with tag=0 so we stay single-pass.
        foreach (var (start, length) in hitObjectLines)
        {
            ReadOnlySpan<char> line = text.AsSpan(start, length);
            WriteHitObject(line, isLazerV128, ref writer);
        }
        writer.WriteByte(0); // end-of-HitObjects sentinel

        writer.Flush();
        return hasher.GetHashAndReset();
    }

    private readonly record struct CanonicalTimingPoint(double Offset, double BeatLength, int Meter, byte Flags);

    private static bool TrySplitKeyVal(ReadOnlySpan<char> line, out ReadOnlySpan<char> key, out ReadOnlySpan<char> val)
    {
        int idx = line.IndexOf(':');
        if (idx < 0)
        {
            key = default;
            val = default;
            return false;
        }
        key = line[..idx].Trim();
        val = line[(idx + 1)..].Trim();
        return true;
    }

    private static void ParseGeneral(ReadOnlySpan<char> line, ref int mode, ref float stackLeniency)
    {
        if (!TrySplitKeyVal(line, out var k, out var v)) return;
        if (k.SequenceEqual("Mode"))
        {
            if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int m))
                mode = m;
        }
        else if (k.SequenceEqual("StackLeniency"))
        {
            if (float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out float sl))
                stackLeniency = sl;
        }
    }

    private static void ParseMetadata(ReadOnlySpan<char> line, ref bool isRushCrafted)
    {
        if (isRushCrafted) return;
        if (!TrySplitKeyVal(line, out var k, out var v)) return;
        if (!k.SequenceEqual("Tags")) return;

        if (OsuParser.IsRushCraftedTagValue(v))
            isRushCrafted = true;
    }

    private static void ParseDifficulty(
        ReadOnlySpan<char> line,
        ref float drainRate,
        ref float circleSize,
        ref float overallDifficulty,
        ref float approachRate,
        ref bool hasApproachRate,
        ref double sliderMultiplier,
        ref double sliderTickRate)
    {
        if (!TrySplitKeyVal(line, out var k, out var v)) return;
        if (k.SequenceEqual("HPDrainRate"))
        {
            if (float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out float f)) drainRate = f;
        }
        else if (k.SequenceEqual("CircleSize"))
        {
            if (float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out float f)) circleSize = f;
        }
        else if (k.SequenceEqual("OverallDifficulty"))
        {
            if (float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out float f)) overallDifficulty = f;
        }
        else if (k.SequenceEqual("ApproachRate"))
        {
            if (float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out float f))
            {
                approachRate = f;
                hasApproachRate = true;
            }
        }
        else if (k.SequenceEqual("SliderMultiplier"))
        {
            if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)) sliderMultiplier = d;
        }
        else if (k.SequenceEqual("SliderTickRate"))
        {
            if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)) sliderTickRate = d;
        }
    }

    private static void ParseEvent(ReadOnlySpan<char> line, List<(double Start, double End)> breaks)
    {
        if (!line.StartsWith("2,", StringComparison.Ordinal) && !line.StartsWith("Break,", StringComparison.Ordinal))
            return;

        if (!TryReadCsvField(line, 0, out _, out int next)) return;
        if (!TryReadCsvField(line, next, out var sField, out next)) return;
        if (!TryReadCsvField(line, next, out var eField, out _)) return;

        if (double.TryParse(sField.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double start) &&
            double.TryParse(eField.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double end))
        {
            breaks.Add((start, Math.Max(start, end)));
        }
    }

    private static void ParseTimingPoint(ReadOnlySpan<char> line, List<CanonicalTimingPoint> list)
    {
        if (!TryReadCsvField(line, 0, out var f0, out int next)) return;
        if (!TryReadCsvField(line, next, out var f1, out next)) return;

        if (!double.TryParse(f0.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double off) || !double.IsFinite(off))
            return;

        ReadOnlySpan<char> blText = f1.Trim();
        // Matches LegacyBeatmapDecoder.cs:525
        if (blText.SequenceEqual("∞") || blText.SequenceEqual("+∞") || blText.SequenceEqual("-∞"))
            return;

        if (!double.TryParse(blText, NumberStyles.Float, CultureInfo.InvariantCulture, out double bl))
            return;

        int meter = 4;
        bool uninherited = true;
        int effFlags = 0;

        for (int idx = 2; idx <= 7 && next <= line.Length; idx++)
        {
            if (!TryReadCsvField(line, next, out var f, out next)) break;
            var ft = f.Trim();
            if (idx == 2 && int.TryParse(ft, NumberStyles.Integer, CultureInfo.InvariantCulture, out int m))
                meter = m == 0 ? 4 : m;
            else if (idx == 6 && ft.Length > 0)
                uninherited = ft[0] == '1';
            else if (idx == 7 && int.TryParse(ft, NumberStyles.Integer, CultureInfo.InvariantCulture, out int ef))
                effFlags = ef;
        }

        byte flags = 0;
        if (uninherited) flags |= 1;
        if ((effFlags & 1) != 0) flags |= 2; // Kiai
        if ((effFlags & 8) != 0) flags |= 4; // OmitFirstBarLine
        list.Add(new CanonicalTimingPoint(off, bl, meter, flags));
    }

    private static void WriteHitObject(ReadOnlySpan<char> line, bool isLazerV128, ref HashWriter writer)
    {
        if (!TryReadCsvField(line, 0, out var fX, out int p)) return;
        if (!TryReadCsvField(line, p, out var fY, out p)) return;
        if (!TryReadCsvField(line, p, out var fTime, out p)) return;
        if (!TryReadCsvField(line, p, out var fType, out p)) return;
        if (!TryReadCsvField(line, p, out var fHs, out p)) return;

        if (!int.TryParse(fType.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int type)) return;
        if (!int.TryParse(fHs.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int hs)) return;
        if (!double.TryParse(fTime.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double time)) return;

        // Matches ConvertHitObjectParser.cs priority: Circle, Slider, Spinner, Hold.
        byte kind;
        if ((type & 1) != 0) kind = 0;
        else if ((type & 2) != 0) kind = 1;
        else if ((type & 8) != 0) kind = 2;
        else if ((type & 128) != 0) kind = 3;
        else return;

        bool newCombo = (type & 4) != 0;
        byte hsWfc = (byte)(hs & 14);
        byte objFlags = (byte)(kind | (newCombo ? 4 : 0) | (hsWfc << 3));

        writer.WriteByte(1); // valid hitobject tag
        writer.WriteByte(objFlags);
        WriteCoord(fX, isLazerV128, ref writer);
        WriteCoord(fY, isLazerV128, ref writer);
        writer.WriteDoubleCanonical(time);

        if (kind == 1) // Slider
        {
            ReadOnlySpan<char> fCurve = default;
            ReadOnlySpan<char> fSlides = default;
            ReadOnlySpan<char> fLen = default;
            ReadOnlySpan<char> fEdge = default;
            bool hasCurve = TryReadCsvField(line, p, out fCurve, out p);
            bool hasSlides = hasCurve && TryReadCsvField(line, p, out fSlides, out p);
            bool hasLen = hasSlides && TryReadCsvField(line, p, out fLen, out p);
            bool hasEdge = hasLen && TryReadCsvField(line, p, out fEdge, out _);

            // Exact curve token stream (preserves multi-segment tokens such as D|I|C|K|S|B)
            if (hasCurve && fCurve.Length > 0)
            {
                int cp = 0;
                while (cp <= fCurve.Length)
                {
                    int bar = fCurve[cp..].IndexOf('|');
                    ReadOnlySpan<char> tok = bar >= 0 ? fCurve.Slice(cp, bar) : fCurve[cp..];
                    tok = tok.Trim();
                    if (tok.Length > 0)
                    {
                        if (char.IsLetter(tok[0]))
                        {
                            writer.WriteByte(2); // curve type letter token
                            writer.WriteUtf8String(tok);
                        }
                        else
                        {
                            int colon = tok.IndexOf(':');
                            if (colon >= 0)
                            {
                                ReadOnlySpan<char> ax = tok[..colon];
                                ReadOnlySpan<char> ay = tok[(colon + 1)..];
                                int extraColon = ay.IndexOf(':');
                                if (extraColon >= 0) ay = ay[..extraColon];
                                writer.WriteByte(1); // anchor coordinate token
                                WriteCoord(ax, isLazerV128, ref writer);
                                WriteCoord(ay, isLazerV128, ref writer);
                            }
                        }
                    }
                    if (bar < 0) break;
                    cp += bar + 1;
                }
            }
            writer.WriteByte(0); // end-of-curve-tokens sentinel

            int slides = (hasSlides && int.TryParse(fSlides.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int sl)) ? sl : 1;
            double len = (hasLen && double.TryParse(fLen.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double lv)) ? lv : 100.0;
            writer.WriteInt32(slides);
            writer.WriteDoubleCanonical(len);

            ReadOnlySpan<char> edgeTrim = hasEdge ? fEdge.Trim() : default;
            if (edgeTrim.Length > 0)
            {
                writer.WriteByte(1);
                int ep = 0;
                while (ep <= edgeTrim.Length)
                {
                    int bar = edgeTrim[ep..].IndexOf('|');
                    ReadOnlySpan<char> et = bar >= 0 ? edgeTrim.Slice(ep, bar) : edgeTrim[ep..];
                    int ev = int.TryParse(et.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int tmp) ? tmp : 0;
                    writer.WriteByte((byte)(1 | ((ev & 14) << 1)));
                    if (bar < 0) break;
                    ep += bar + 1;
                }
                writer.WriteByte(0); // end-of-edgeSounds sentinel
            }
            else
            {
                writer.WriteByte(0);
            }
        }
        else if (kind == 2) // Spinner
        {
            double endTime = time;
            if (TryReadCsvField(line, p, out var fEnd, out _) &&
                double.TryParse(fEnd.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double et))
                endTime = et;
            writer.WriteDoubleCanonical(endTime);
        }
        else if (kind == 3) // Mania Hold
        {
            double endTime = time;
            if (TryReadCsvField(line, p, out var fEnd, out _))
            {
                int colon = fEnd.IndexOf(':');
                ReadOnlySpan<char> endPart = (colon >= 0 ? fEnd[..colon] : fEnd).Trim();
                if (endPart.Length > 0 && double.TryParse(endPart, NumberStyles.Float, CultureInfo.InvariantCulture, out double et))
                    endTime = et;
            }
            writer.WriteDoubleCanonical(endTime);
        }
    }

    private static void WriteCoord(ReadOnlySpan<char> raw, bool isLazerV128, ref HashWriter writer)
    {
        var t = raw.Trim();
        if (isLazerV128)
        {
            float fv = float.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsedF) ? parsedF : 0f;
            writer.WriteFloatCanonical(fv);
        }
        else
        {
            int iv;
            if (!int.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out iv))
            {
                if (double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out double dv) && double.IsFinite(dv))
                {
                    if (dv <= int.MinValue) iv = int.MinValue;
                    else if (dv >= int.MaxValue) iv = int.MaxValue;
                    else iv = (int)dv;
                }
                else
                    iv = 0;
            }
            writer.WriteInt32(iv);
        }
    }

    private static bool TryReadCsvField(ReadOnlySpan<char> line, int start, out ReadOnlySpan<char> field, out int nextStart)
    {
        if (start > line.Length)
        {
            field = default;
            nextStart = line.Length + 1;
            return false;
        }
        if (start == line.Length)
        {
            field = default;
            nextStart = line.Length + 1;
            return false;
        }
        int comma = line[start..].IndexOf(',');
        if (comma < 0)
        {
            field = line[start..];
            nextStart = line.Length + 1;
            return true;
        }
        field = line.Slice(start, comma);
        nextStart = start + comma + 1;
        return true;
    }

    private struct HashWriter(IncrementalHash hasher)
    {
        private readonly byte[] _buf = new byte[4096];
        private int _pos;

        private void Ensure(int needed)
        {
            if (_pos + needed > _buf.Length)
                Flush();
        }

        public void WriteByte(byte v)
        {
            Ensure(1);
            _buf[_pos++] = v;
        }

        public void WriteInt32(int v)
        {
            Ensure(4);
            BinaryPrimitives.WriteInt32LittleEndian(_buf.AsSpan(_pos, 4), v);
            _pos += 4;
        }

        public void WriteFloatCanonical(float v)
        {
            int bits;
            if (float.IsNaN(v)) bits = CanonicalFloatNaNBits;
            else if (v == 0f) bits = 0; // normalize -0.0f to +0.0f
            else bits = BitConverter.SingleToInt32Bits(v);
            WriteInt32(bits);
        }

        public void WriteDoubleCanonical(double v)
        {
            long bits;
            if (double.IsNaN(v)) bits = CanonicalDoubleNaNBits;
            else if (v == 0.0) bits = 0L; // normalize -0.0 to +0.0
            else bits = BitConverter.DoubleToInt64Bits(v);
            Ensure(8);
            BinaryPrimitives.WriteInt64LittleEndian(_buf.AsSpan(_pos, 8), bits);
            _pos += 8;
        }

        public void WriteUtf8String(ReadOnlySpan<char> s)
        {
            int byteCount = Encoding.UTF8.GetByteCount(s);
            WriteInt32(byteCount);
            if (_pos + byteCount <= _buf.Length)
            {
                Encoding.UTF8.GetBytes(s, _buf.AsSpan(_pos, byteCount));
                _pos += byteCount;
            }
            else
            {
                Flush();
                byte[] tmp = new byte[byteCount];
                Encoding.UTF8.GetBytes(s, tmp);
                hasher.AppendData(tmp);
            }
        }

        public void Flush()
        {
            if (_pos > 0)
            {
                hasher.AppendData(_buf.AsSpan(0, _pos));
                _pos = 0;
            }
        }
    }
}
