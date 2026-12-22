namespace BeatmapEnc;

public readonly record struct BreakPeriod(int StartTime, int EndTime);

public readonly record struct TimingPoint(
    double Offset,
    double BeatLength,
    int Meter,
    bool Uninherited,
    bool Kiai);

public readonly record struct PointI(int X, int Y);

public enum ObjectKind : byte
{
    Circle = 0,
    Slider = 1,
    Spinner = 2,
    Hold = 3,
}

public sealed class ParsedHitObject
{
    public ObjectKind Kind;
    public int Time;
    public int X;           // For mania: column index (0..K-1)
    public int Y;           // Unused for taiko/mania; original Y for std/catch
    public int TypeFlags;   // Raw .osu type flags
    public int HitSound;    // Raw .osu hitSound mask
    public byte CurveType;  // 'P', 'L', 'B', 'C'
    public PointI[]? Points;
    public int Slides;
    public double Length;
    public bool HasEdgeSounds;
    public byte[]? EdgeSounds; // Raw edgeSounds & 14 (length == Slides + 1 when HasEdgeSounds)
    public int EndTime;     // Spinner or Mania Hold endTime
}

public sealed class ParsedBeatmap
{
    public int BeatmapId;
    public int BeatmapSetId = -1;
    public int FormatVersion = 14;
    public int Mode;
    public float StackLeniency = 0.7f;
    public float DrainRate = 5f;
    public float CircleSize = 5f;
    public float OverallDifficulty = 5f;
    public float ApproachRate = 5f;
    public double SliderMultiplier = 1.4;
    public double SliderTickRate = 1.0;
    public int KeyCount = 4;
    public bool HasFracTime;
    /// <summary>Fractional coordinates in .osu format 128 or later require fallback.</summary>
    public bool HasUnsupportedFractionalCoordinates;
    public bool IsRushCrafted;
    public List<BreakPeriod> Breaks = new();
    public List<TimingPoint> TimingPoints = new();
    public List<ParsedHitObject> HitObjects = new();
}

public readonly record struct DecodedTimingPoint(
    double Offset,
    double BeatLength,
    int Meter,
    bool Uninherited,
    bool Kiai);

public sealed class DecodedHitObject
{
    public ObjectKind Kind;
    public int Time;
    public int X;               // std/catch: x; mania: column index; taiko: 0
    public int Y;               // std: y; catch/taiko/mania: 0
    public byte TaikoFlags;     // bit0=kat, bit1=big (mode 1 circles)
    public byte HitSoundWfc;    // mode 0 keep_converts: hitSound & 14 (Whistle|Finish|Clap)
    public bool NewCombo;       // keep_converts (mode 0/1/2): raw (type & 4) != 0
    public byte CurveType;      // 'P','L','B','C'
    public PointI[]? Points;
    public int Slides;
    public double Length;
    public byte[]? EdgeSoundsWfc; // mode 0 keep_converts: edgeSounds & 14 (len == Slides + 1)
    public int EndTime;         // spinner / mania hold
}

public sealed class DecodedBeatmap
{
    public int FormatVersion;
    public int Mode;
    public bool KeepConverts;
    public bool IsRushCrafted;
    public float StackLeniency = 0.7f;
    public float DrainRate;
    public float CircleSize;
    public float OverallDifficulty;
    public float ApproachRate;
    public double SliderMultiplier;
    public double SliderTickRate;
    public List<BreakPeriod> Breaks = new();
    public List<DecodedTimingPoint> TimingPoints = new();
    public List<DecodedHitObject> HitObjects = new();

    /// <summary>
    /// Losslessly convert a DecodedBeatmap back into a ParsedBeatmap (struct-to-struct, zero text parsing)
    /// for LSM compaction and re-encoding.
    /// </summary>
    public ParsedBeatmap ToParsed(int beatmapId = 0, int beatmapSetId = -1)
    {
        var pm = new ParsedBeatmap
        {
            BeatmapId = beatmapId,
            BeatmapSetId = beatmapSetId,
            FormatVersion = FormatVersion,
            Mode = Mode,
            StackLeniency = StackLeniency,
            DrainRate = DrainRate,
            CircleSize = CircleSize,
            OverallDifficulty = OverallDifficulty,
            ApproachRate = ApproachRate,
            SliderMultiplier = SliderMultiplier,
            SliderTickRate = SliderTickRate,
            KeyCount = Mode == 3 ? Math.Max(1, (int)Math.Round(CircleSize)) : 4,
            IsRushCrafted = IsRushCrafted,
            Breaks = new List<BreakPeriod>(Breaks),
            TimingPoints = new List<TimingPoint>(TimingPoints.Count),
            HitObjects = new List<ParsedHitObject>(HitObjects.Count),
        };
        foreach (var tp in TimingPoints)
            pm.TimingPoints.Add(new TimingPoint(tp.Offset, tp.BeatLength, tp.Meter, tp.Uninherited, tp.Kiai));
        foreach (var o in HitObjects)
        {
            int hs = Mode == 1
                ? (((o.TaikoFlags & 1) != 0 ? 8 : 0) | ((o.TaikoFlags & 2) != 0 ? 4 : 0))
                : (Mode == 0 ? o.HitSoundWfc : 0);
            pm.HitObjects.Add(new ParsedHitObject
            {
                Kind = o.Kind,
                Time = o.Time,
                X = o.X,
                Y = Mode == 0 ? o.Y : 0,
                TypeFlags = o.NewCombo ? 4 : 0,
                HitSound = hs,
                CurveType = o.CurveType,
                Points = o.Points,
                Slides = o.Slides,
                Length = o.Length,
                HasEdgeSounds = o.EdgeSoundsWfc != null,
                EdgeSounds = o.EdgeSoundsWfc,
                EndTime = o.EndTime,
            });
        }
        return pm;
    }
}
