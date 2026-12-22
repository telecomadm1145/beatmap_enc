using System.Globalization;
using System.Text;

namespace BeatmapEnc;

public static class OsuParser
{
    private static readonly byte[] Bom = [0xEF, 0xBB, 0xBF];

    public static ParsedBeatmap Parse(ReadOnlySpan<byte> rawBytes, int beatmapId = 0, bool keepConverts = false)
    {
        if (rawBytes.StartsWith(Bom))
            rawBytes = rawBytes[3..];

        string text = Encoding.UTF8.GetString(rawBytes);
        var bm = new ParsedBeatmap { BeatmapId = beatmapId };
        string section = "";
        bool firstLine = true;
        bool hasAr = false;
        var rawTps = new List<TimingPoint>();

        // CRLF yields an empty segment, which is skipped along with blank lines.
        var source = text.AsSpan();
        foreach (var range in source.SplitAny("\r\n"))
        {
            var trimmed = source[range].Trim();
            if (trimmed.IsEmpty) continue;
            if (firstLine)
            {
                firstLine = false;
                if (trimmed.StartsWith("osu file format v", StringComparison.Ordinal))
                {
                    int vi = trimmed.LastIndexOf('v');
                    if (int.TryParse(trimmed[(vi + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int ver))
                        bm.FormatVersion = ver;
                    continue;
                }
            }
            if (trimmed.StartsWith("//", StringComparison.Ordinal) && section != "Metadata")
                continue;
            if (trimmed[0] == '[' && trimmed[^1] == ']')
            {
                section = trimmed[1..^1].ToString();
                continue;
            }

            switch (section)
            {
                case "General":
                    ParseGeneral(trimmed.ToString(), bm);
                    break;
                case "Metadata":
                    ParseMetadata(trimmed.ToString(), bm);
                    break;
                case "Difficulty":
                    ParseDifficulty(trimmed.ToString(), bm, ref hasAr);
                    break;
                case "Events":
                    ParseEvent(trimmed.ToString(), bm);
                    break;
                case "TimingPoints":
                    ParseTimingPoint(trimmed, rawTps);
                    break;
                case "HitObjects":
                    ParseHitObject(trimmed, bm, keepConverts);
                    break;
            }
        }

        if (!hasAr)
            bm.ApproachRate = bm.OverallDifficulty;
        if (bm.Mode == 3 && bm.CircleSize > 0)
            bm.KeyCount = Math.Max(1, (int)Math.Round(bm.CircleSize));

        // Filter TimingPoints:
        // - Core mode: drop green points that don't change effective SV (clamped per ruleset:
        //   osu/catch [10,1000], taiko/mania [10,10000] matching LegacyRulesetExtensions.cs).
        // - KeepConverts mode: ALWAYS use wide clamp [10,10000] AND retain kiai changes!
        double minGreenBl = (keepConverts || bm.Mode == 1 || bm.Mode == 3) ? -10000.0 : -1000.0;
        double? lastRedBl = null;
        int? lastRedMeter = null;
        double lastSv = 1.0;
        bool lastKiai = false;

        foreach (var tp in rawTps)
        {
            if (tp.Uninherited)
            {
                if (!double.IsFinite(tp.BeatLength))
                {
                    bm.TimingPoints.Add(tp);
                    lastRedBl = tp.BeatLength;
                    lastRedMeter = tp.Meter;
                    lastSv = 1.0;
                    lastKiai = tp.Kiai;
                    continue;
                }
                bool kiaiChanged = keepConverts && tp.Kiai != lastKiai;
                if (lastRedBl == tp.BeatLength && lastRedMeter == tp.Meter && lastSv == 1.0 && !kiaiChanged)
                    continue;
                bm.TimingPoints.Add(tp);
                lastRedBl = tp.BeatLength;
                lastRedMeter = tp.Meter;
                lastSv = 1.0;
                lastKiai = tp.Kiai;
            }
            else
            {
                double sv = (!double.IsFinite(tp.BeatLength) || tp.BeatLength >= 0)
                    ? 1.0
                    : -100.0 / Math.Clamp(tp.BeatLength, minGreenBl, -10.0);
                bool kiaiChanged = keepConverts && tp.Kiai != lastKiai;
                if (sv == lastSv && !kiaiChanged)
                    continue;
                bm.TimingPoints.Add(tp);
                lastSv = sv;
                lastKiai = tp.Kiai;
            }
        }

        // Pad any missing edgeSounds when keepConverts is active (matching ConvertHitObjectParser)
        if (keepConverts && bm.Mode == 0)
        {
            foreach (var obj in bm.HitObjects)
            {
                if (obj.Kind == ObjectKind.Slider && obj.HasEdgeSounds && obj.EdgeSounds != null)
                {
                    int need = obj.Slides + 1;
                    if (obj.EdgeSounds.Length != need)
                    {
                        byte[] padded = new byte[need];
                        byte def = (byte)(obj.HitSound & 14);
                        Array.Fill(padded, def);
                        Array.Copy(obj.EdgeSounds, padded, Math.Min(obj.EdgeSounds.Length, need));
                        obj.EdgeSounds = padded;
                    }
                }
            }
        }

        return bm;
    }

    private static bool TrySplitKeyVal(string line, out string key, out string val)
    {
        int idx = line.IndexOf(':');
        if (idx < 0)
        {
            key = "";
            val = "";
            return false;
        }
        key = line[..idx].Trim();
        val = line[(idx + 1)..].Trim();
        return true;
    }

    private static void ParseGeneral(string line, ParsedBeatmap bm)
    {
        if (!TrySplitKeyVal(line, out string k, out string v)) return;
        if (k == "Mode" && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int mode))
            bm.Mode = mode;
        else if (k == "StackLeniency" && float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out float sl))
            bm.StackLeniency = sl;
    }

    internal static bool IsRushCraftedTagValue(ReadOnlySpan<char> tagsValue)
    {
        // Matches Beamographic/rush RushBeatmapConverter:
        // beatmap.Metadata.Tags.Split(" ").Any(tag => tag.Equals("crafted", StringComparison.OrdinalIgnoreCase))
        int p = 0;
        while (p <= tagsValue.Length)
        {
            int sp = tagsValue[p..].IndexOf(' ');
            ReadOnlySpan<char> tok = sp >= 0 ? tagsValue.Slice(p, sp) : tagsValue[p..];
            if (tok.Equals("crafted", StringComparison.OrdinalIgnoreCase))
                return true;
            if (sp < 0) break;
            p += sp + 1;
        }
        return false;
    }

    private static void ParseMetadata(string line, ParsedBeatmap bm)
    {
        if (!TrySplitKeyVal(line, out string k, out string v)) return;
        if (k == "BeatmapSetID" && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out int sid))
            bm.BeatmapSetId = sid;
        else if (k == "Tags" && !bm.IsRushCrafted && IsRushCraftedTagValue(v))
            bm.IsRushCrafted = true;
    }

    private static void ParseDifficulty(string line, ParsedBeatmap bm, ref bool hasAr)
    {
        if (!TrySplitKeyVal(line, out string k, out string v)) return;
        switch (k)
        {
            case "HPDrainRate":
                if (float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out float hp)) bm.DrainRate = hp;
                break;
            case "CircleSize":
                if (float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out float cs)) bm.CircleSize = cs;
                break;
            case "OverallDifficulty":
                if (float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out float od)) bm.OverallDifficulty = od;
                break;
            case "ApproachRate":
                if (float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out float ar))
                {
                    bm.ApproachRate = ar;
                    hasAr = true;
                }
                break;
            case "SliderMultiplier":
                if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double sm)) bm.SliderMultiplier = sm;
                break;
            case "SliderTickRate":
                if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double st)) bm.SliderTickRate = st;
                break;
        }
    }

    private static void ParseEvent(string line, ParsedBeatmap bm)
    {
        if (!line.StartsWith("2,", StringComparison.Ordinal) && !line.StartsWith("Break,", StringComparison.Ordinal))
            return;
        string[] p = line.Split(',');
        if (p.Length >= 3 &&
            int.TryParse(p[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int s) &&
            int.TryParse(p[2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int e))
        {
            bm.Breaks.Add(new BreakPeriod(s, Math.Max(s, e)));
        }
    }

    private static void ParseTimingPoint(ReadOnlySpan<char> row, List<TimingPoint> list)
    {
        Span<Range> fields = stackalloc Range[9];
        int count = row.Split(fields, ',');
        if (count < 2) return;
        if (!double.TryParse(row[fields[0]].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double off) || !double.IsFinite(off))
            return;
        if (!double.TryParse(row[fields[1]].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double bl))
            return;
        int meter = 4;
        if (count >= 3 && int.TryParse(row[fields[2]].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int m))
            meter = m == 0 ? 4 : m;
        bool uninh = (count >= 7 && row[fields[6]].Trim().Length > 0)
            ? row[fields[6]].Trim()[0] == '1'
            : true;
        bool kiai = false;
        if (count >= 8 && int.TryParse(row[fields[7]].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int eff))
            kiai = (eff & 1) != 0;
        list.Add(new TimingPoint(off, bl, meter, uninh, kiai));
    }

    private static void ParseHitObject(ReadOnlySpan<char> row, ParsedBeatmap bm, bool keepConverts)
    {
        // Only the first nine fields are consumed. Reserve one for the unsplit suffix.
        Span<Range> fields = stackalloc Range[10];
        int count = row.Split(fields, ',');
        if (count < 5) return;
        int x = ParseCoordTrunc(row[fields[0]], bm);
        int y = ParseCoordTrunc(row[fields[1]], bm);
        int t = ParseTimeChecked(row[fields[2]], bm);
        if (!int.TryParse(row[fields[3]].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int ty)) return;
        if (!int.TryParse(row[fields[4]].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int hs)) return;

        int kindBits = ty & (1 | 2 | 8 | 128);
        if (kindBits == 1)
        {
            if (bm.Mode == 3)
            {
                int k = Math.Max(1, (int)Math.Round(bm.CircleSize));
                int col = Math.Clamp((x * k) / 512, 0, k - 1);
                bm.HitObjects.Add(new ParsedHitObject { Kind = ObjectKind.Circle, Time = t, X = col, TypeFlags = ty, HitSound = hs });
            }
            else if (bm.Mode == 1)
            {
                bm.HitObjects.Add(new ParsedHitObject { Kind = ObjectKind.Circle, Time = t, TypeFlags = ty, HitSound = hs });
            }
            else
            {
                bm.HitObjects.Add(new ParsedHitObject { Kind = ObjectKind.Circle, Time = t, X = x, Y = y, TypeFlags = ty, HitSound = hs });
            }
        }
        else if (kindBits == 2 && count >= 6)
        {
            var curve = row[fields[5]];
            int first = curve.IndexOf('|');
            byte ct = !curve.IsEmpty && first != 0 ? (byte)curve[0] : (byte)'L';
            var pts = new List<PointI>(curve.Count('|'));
            if (first >= 0)
            {
                var controls = curve[(first + 1)..];
                foreach (var range in controls.Split('|'))
                {
                    var pair = controls[range];
                    int sep = pair.IndexOf(':');
                    if (sep >= 0 && !pair[(sep + 1)..].Contains(':'))
                        pts.Add(new PointI(ParseCoordTrunc(pair[..sep], bm), ParseCoordTrunc(pair[(sep + 1)..], bm)));
                }
            }
            // Exact collinear interior removal for L sliders in core mode only.
            // In keepConverts mode we keep all control points untouched to guarantee identical SliderPath floats.
            if (!keepConverts && ct == (byte)'L' && pts.Count >= 2)
            {
                var keep = new List<PointI>(pts.Count + 1) { new(x, y) };
                for (int q = 0; q < pts.Count - 1; q++)
                {
                    var p0 = keep[^1];
                    var p1 = pts[q];
                    var p2 = pts[q + 1];
                    long cross = (long)(p1.X - p0.X) * (p2.Y - p1.Y) - (long)(p1.Y - p0.Y) * (p2.X - p1.X);
                    long dot = (long)(p1.X - p0.X) * (p2.X - p1.X) + (long)(p1.Y - p0.Y) * (p2.Y - p1.Y);
                    if (cross == 0 && dot >= 0) continue;
                    keep.Add(p1);
                }
                keep.Add(pts[^1]);
                keep.RemoveAt(0);
                pts = keep;
            }
            int slides = (count >= 7 && int.TryParse(row[fields[6]].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int sl)) ? sl : 1;
            double len = (count >= 8 && double.TryParse(row[fields[7]].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double lv)) ? lv : 100.0;
            bool hasEs = false;
            byte[]? edgeSounds = null;
            if (count >= 9 && row[fields[8]].Trim().Length > 0)
            {
                var sounds = row[fields[8]];
                edgeSounds = new byte[sounds.Count('|') + 1];
                int i = 0;
                foreach (var range in sounds.Split('|'))
                {
                    int ev = int.TryParse(sounds[range].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int tmp) ? tmp : 0;
                    edgeSounds[i++] = (byte)(ev & 14);
                }
                hasEs = true;
            }
            bm.HitObjects.Add(new ParsedHitObject
            {
                Kind = ObjectKind.Slider,
                Time = t,
                X = x,
                Y = y,
                TypeFlags = ty,
                HitSound = hs,
                CurveType = ct,
                Points = pts.ToArray(),
                Slides = slides,
                Length = len,
                HasEdgeSounds = hasEs,
                EdgeSounds = edgeSounds,
            });
        }
        else if (kindBits == 8)
        {
            int endT = (count >= 6 && int.TryParse(row[fields[5]].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int et)) ? et : t;
            bm.HitObjects.Add(new ParsedHitObject { Kind = ObjectKind.Spinner, Time = t, X = x, Y = y, TypeFlags = ty, HitSound = hs, EndTime = endT });
        }
        else if (kindBits == 128)
        {
            int k = Math.Max(1, (int)Math.Round(bm.CircleSize));
            int col = Math.Clamp((x * k) / 512, 0, k - 1);
            int endT = t;
            if (count >= 6)
            {
                int ci = row[fields[5]].IndexOf(':');
                var endS = (ci >= 0 ? row[fields[5]][..ci] : row[fields[5]]).Trim();
                if (int.TryParse(endS, NumberStyles.Integer, CultureInfo.InvariantCulture, out int et))
                    endT = et;
            }
            bm.HitObjects.Add(new ParsedHitObject { Kind = ObjectKind.Hold, Time = t, X = col, TypeFlags = ty, HitSound = hs, EndTime = endT });
        }
    }

    private static int ParseCoordTrunc(ReadOnlySpan<char> s, ParsedBeatmap bm)
    {
        var t = s.Trim();
        if (int.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out int iv))
            return iv;
        double d = double.Parse(t, NumberStyles.Float, CultureInfo.InvariantCulture);
        if (bm.FormatVersion >= 128 && d != Math.Truncate(d))
            bm.HasUnsupportedFractionalCoordinates = true;
        return (int)d;
    }

    private static int ParseTimeChecked(ReadOnlySpan<char> s, ParsedBeatmap bm)
    {
        var t = s.Trim();
        if (int.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out int iv))
            return iv;
        double d = double.Parse(t, NumberStyles.Float, CultureInfo.InvariantCulture);
        if (d != Math.Truncate(d))
            bm.HasFracTime = true;
        return (int)d;
    }

    public static string? AspireReason(ParsedBeatmap bm)
    {
        if (bm.HasFracTime) return "ho_frac_time";
        if (bm.HasUnsupportedFractionalCoordinates) return "v128_frac_xy";
        foreach (var tp in bm.TimingPoints)
        {
            if (!double.IsFinite(tp.Offset) || !double.IsFinite(tp.BeatLength)) return "tp_nonfinite";
            if (tp.Meter <= 0 || tp.Meter > 1024) return "tp_bad_meter";
            if (tp.Uninherited && (tp.BeatLength < 0.01 || tp.BeatLength > 1_000_000.0)) return "tp_extreme_bpm";
            if (!tp.Uninherited && (tp.BeatLength >= 0.0 || tp.BeatLength < -100000.0)) return "tp_bad_sv";
        }
        if (!float.IsFinite(bm.DrainRate) || !float.IsFinite(bm.CircleSize) || !float.IsFinite(bm.OverallDifficulty) ||
            !float.IsFinite(bm.ApproachRate) || !float.IsFinite(bm.StackLeniency) ||
            !double.IsFinite(bm.SliderMultiplier) || !double.IsFinite(bm.SliderTickRate))
            return "diff_nonfinite";
        if (bm.SliderMultiplier <= 0 || bm.SliderMultiplier > 20) return "diff_bad_sm";

        HashSet<(int Time, int Col)>? maniaSeen = bm.Mode == 3 ? new HashSet<(int, int)>(bm.HitObjects.Count) : null;
        foreach (var o in bm.HitObjects)
        {
            if (o.Time < -10000 || o.Time > 86400000) return "ho_bad_time";
            if (bm.Mode == 3)
            {
                if (o.Kind is not (ObjectKind.Circle or ObjectKind.Hold)) return "mania_non_note";
                if (!maniaSeen!.Add((o.Time, o.X))) return "mania_dup_note";
            }
            if ((bm.Mode == 0 || bm.Mode == 2) && o.Kind is ObjectKind.Circle or ObjectKind.Slider)
            {
                if (o.X < -512 || o.X > 1024 || o.Y < -512 || o.Y > 896) return "ho_oob_xy";
            }
            if (o.Kind == ObjectKind.Slider)
            {
                int npts = o.Points?.Length ?? 0;
                if (npts > 2000) return "sl_bomb_pts";
                if (o.Slides <= 0 || o.Slides > 2000) return "sl_bad_slides";
                if (!double.IsFinite(o.Length) || o.Length < 0 || o.Length > 1e6) return "sl_bad_len";
                if (o.CurveType is not ((byte)'L' or (byte)'P' or (byte)'B' or (byte)'C')) return "sl_bad_curve";
                foreach (var pt in o.Points!)
                    if (pt.X < -2048 || pt.X > 2560 || pt.Y < -2048 || pt.Y > 2432) return "sl_oob_anchor";
            }
            else if (o.Kind == ObjectKind.Spinner && (o.EndTime < o.Time || o.EndTime - o.Time > 600000))
                return "sp_bad_dur";
            else if (o.Kind == ObjectKind.Hold && (o.EndTime < o.Time || o.EndTime - o.Time > 600000))
                return "ln_bad_dur";
        }
        return null;
    }

    public static bool IsAspire(ParsedBeatmap bm) => AspireReason(bm) != null;

    /// <summary>
    /// Serialize a DecodedBeatmap back into standard .osu text (e.g. for feeding into osu.Game LegacyBeatmapDecoder).
    /// </summary>
    public static string ToOsuText(DecodedBeatmap bm)
    {
        var sb = new StringBuilder(bm.HitObjects.Count * 40 + 512);
        sb.Append("osu file format v").Append(bm.FormatVersion).Append("\r\n\r\n");
        sb.Append("[General]\r\n");
        sb.Append("Mode: ").Append(bm.Mode).Append("\r\n");
        sb.Append("StackLeniency: ").Append(bm.StackLeniency.ToString("R", CultureInfo.InvariantCulture)).Append("\r\n\r\n");

        if (bm.IsRushCrafted)
            sb.Append("[Metadata]\r\nTags: crafted\r\n\r\n");

        sb.Append("[Difficulty]\r\n");
        sb.Append("HPDrainRate:").Append(bm.DrainRate.ToString("R", CultureInfo.InvariantCulture)).Append("\r\n");
        sb.Append("CircleSize:").Append(bm.CircleSize.ToString("R", CultureInfo.InvariantCulture)).Append("\r\n");
        sb.Append("OverallDifficulty:").Append(bm.OverallDifficulty.ToString("R", CultureInfo.InvariantCulture)).Append("\r\n");
        sb.Append("ApproachRate:").Append(bm.ApproachRate.ToString("R", CultureInfo.InvariantCulture)).Append("\r\n");
        sb.Append("SliderMultiplier:").Append(bm.SliderMultiplier.ToString("R", CultureInfo.InvariantCulture)).Append("\r\n");
        sb.Append("SliderTickRate:").Append(bm.SliderTickRate.ToString("R", CultureInfo.InvariantCulture)).Append("\r\n\r\n");

        sb.Append("[Events]\r\n");
        foreach (var br in bm.Breaks)
            sb.Append("2,").Append(br.StartTime).Append(',').Append(br.EndTime).Append("\r\n");
        sb.Append("\r\n");

        sb.Append("[TimingPoints]\r\n");
        foreach (var tp in bm.TimingPoints)
        {
            sb.Append(tp.Offset.ToString("R", CultureInfo.InvariantCulture)).Append(',')
              .Append(tp.BeatLength.ToString("R", CultureInfo.InvariantCulture)).Append(',')
              .Append(tp.Meter).Append(",1,0,100,")
              .Append(tp.Uninherited ? '1' : '0').Append(',')
              .Append(tp.Kiai ? '1' : '0').Append("\r\n");
        }
        sb.Append("\r\n");

        sb.Append("[HitObjects]\r\n");
        int kKeys = bm.Mode == 3 ? Math.Max(1, (int)Math.Round(bm.CircleSize)) : 4;
        foreach (var o in bm.HitObjects)
        {
            if (bm.Mode == 3)
            {
                int x = (int)((o.X + 0.5) * 512.0 / kKeys);
                if (o.Kind == ObjectKind.Hold)
                    sb.Append(x).Append(",192,").Append(o.Time).Append(",128,0,").Append(o.EndTime).Append(":0:0:0:0:\r\n");
                else
                    sb.Append(x).Append(",192,").Append(o.Time).Append(",1,0,0:0:0:0:\r\n");
            }
            else if (bm.Mode == 1)
            {
                int nc = o.NewCombo ? 4 : 0;
                if (o.Kind == ObjectKind.Circle)
                {
                    int hs = ((o.TaikoFlags & 1) != 0 ? 8 : 0) | ((o.TaikoFlags & 2) != 0 ? 4 : 0);
                    sb.Append("256,192,").Append(o.Time).Append(',').Append(1 | nc).Append(',').Append(hs).Append(",0:0:0:0:\r\n");
                }
                else if (o.Kind == ObjectKind.Slider)
                {
                    int hs = (o.TaikoFlags & 2) != 0 ? 4 : 0;
                    sb.Append("256,192,").Append(o.Time).Append(',').Append(2 | nc).Append(',').Append(hs).Append(",L|356:192,")
                      .Append(o.Slides).Append(',').Append(o.Length.ToString("R", CultureInfo.InvariantCulture)).Append("\r\n");
                }
                else
                {
                    sb.Append("256,192,").Append(o.Time).Append(',').Append(8 | nc).Append(",0,").Append(o.EndTime).Append(",0:0:0:0:\r\n");
                }
            }
            else
            {
                int x = o.X;
                int y = bm.Mode == 2 ? 192 : o.Y;
                int hs = bm.Mode == 0 ? o.HitSoundWfc : 0;
                int nc = o.NewCombo ? 4 : 0;
                if (o.Kind == ObjectKind.Circle)
                {
                    sb.Append(x).Append(',').Append(y).Append(',').Append(o.Time).Append(',').Append(1 | nc).Append(',').Append(hs).Append(",0:0:0:0:\r\n");
                }
                else if (o.Kind == ObjectKind.Slider)
                {
                    sb.Append(x).Append(',').Append(y).Append(',').Append(o.Time).Append(',').Append(2 | nc).Append(',').Append(hs).Append(',')
                      .Append((char)o.CurveType);
                    foreach (var pt in o.Points!)
                        sb.Append('|').Append(pt.X).Append(':').Append(bm.Mode == 2 ? pt.Y + 192 : pt.Y);
                    sb.Append(',').Append(o.Slides).Append(',').Append(o.Length.ToString("R", CultureInfo.InvariantCulture));
                    if (bm.Mode == 0 && o.EdgeSoundsWfc != null)
                    {
                        sb.Append(',');
                        for (int i = 0; i < o.EdgeSoundsWfc.Length; i++)
                        {
                            if (i > 0) sb.Append('|');
                            sb.Append(o.EdgeSoundsWfc[i]);
                        }
                    }
                    sb.Append("\r\n");
                }
                else
                {
                    sb.Append("256,192,").Append(o.Time).Append(',').Append(8 | nc).Append(',').Append(hs).Append(',').Append(o.EndTime).Append(",0:0:0:0:\r\n");
                }
            }
        }
        return sb.ToString();
    }
}
