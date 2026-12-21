using System.Security.Cryptography;
using System.Text;
using NUnit.Framework;

namespace BeatmapEnc.Tests;

public sealed class GameplayHashTests
{
    private const string BaseMap = """
        osu file format v14

        [General]
        AudioFilename: audio.mp3
        AudioLeadIn: 0
        PreviewTime: 1000
        SampleSet: Soft
        StackLeniency: 0.7
        Mode: 0

        [Editor]
        DistanceSpacing: 1.2
        BeatDivisor: 4

        [Metadata]
        Title: Test Song
        TitleUnicode: テスト
        Artist: Artist
        Creator: Mapper
        Version: Normal
        Source: Game
        Tags: anime pop
        BeatmapID: 123
        BeatmapSetID: 45

        [Difficulty]
        HPDrainRate: 5
        CircleSize: 4
        OverallDifficulty: 8
        ApproachRate: 9
        SliderMultiplier: 1.6
        SliderTickRate: 1

        [Events]
        0,0,"bg.jpg",0,0
        2,5000,7000
        Sprite,Background,Centre,"fx.png",320,240
        Sample,711,0,"fx.mp3",85

        [TimingPoints]
        0,500,4,2,0,100,1,0
        2000,-100,4,2,0,80,0,1

        [HitObjects]
        100,192,1000,1,0,0:0:0:0:
        200,192,1500,6,2,B|250:192|250:192|300:192,2,120.5,2|4,0:0|0:0,0:0:0:0:
        256,192,3000,8,0,4000,0:0:0:0:
        """;

    private static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);
    private static string Hash(string s) => GameplayHash.ComputeHex(Utf8(s));

    [Test]
    public void InvariantAcrossBomEolWhitespaceCommentsAndNonGameplaySections()
    {
        string baseline = Hash(BaseMap.ReplaceLineEndings("\n"));

        byte[] withBomCrlf = [.. Encoding.UTF8.Preamble, .. Utf8(BaseMap.ReplaceLineEndings("\r\n") + "\r\n\r\n")];
        Assert.That(GameplayHash.ComputeHex(withBomCrlf), Is.EqualTo(baseline));

        byte[] withLoneCr = Utf8("\r\r  " + BaseMap.ReplaceLineEndings("\r"));
        Assert.That(GameplayHash.ComputeHex(withLoneCr), Is.EqualTo(baseline));

        string tweakedMeta = BaseMap
            .Replace("Title: Test Song", "Title: гғ”гӮі (mojibake)")
            .Replace("Tags: anime pop", "Tags: handcrafted completely different tags")
            .Replace("BeatmapID: 123", "BeatmapID: 999999")
            .Replace("BeatmapSetID: 45", "BeatmapSetID: 888888")
            .Replace("AudioFilename: audio.mp3", "AudioFilename: other.ogg")
            .Replace("DistanceSpacing: 1.2", "DistanceSpacing: 9.9")
            .Replace("0,0,\"bg.jpg\",0,0", "0,0,\"other.png\",10,20")
            .Replace("Sprite,Background,Centre,\"fx.png\",320,240", "// storyboard comment")
            .Replace("Sample,711,0,\"fx.mp3\",85", "")
            .Replace("0,500,4,2,0,100,1,0", "0.0,500.0,4,3,9,10,1,0")
            .Replace("SliderTickRate: 1", "SliderTickRate: 1.00")
            .Replace("0:0:0:0:", "2:3:4:50:custom.wav")
            .Replace("2,5000,7000", "Break,5000,7000");
        Assert.That(Hash(tweakedMeta), Is.EqualTo(baseline));

        Assert.That(Hash(BaseMap.Replace("PreviewTime: 1000", "PreviewTime: 9999")), Is.EqualTo(baseline));
    }

    [Test]
    public void NormalizesNegativeZeroAndNaNBitPatterns()
    {
        string a = BaseMap.Replace("2000,-100,4,2,0,80,0,1", "2000,NaN,4,2,0,80,0,1")
            .Replace("0,500,4,2,0,100,1,0", "0,500,4,2,0,100,1,0");
        string b = BaseMap.Replace("2000,-100,4,2,0,80,0,1", "2000,-NaN,4,2,0,80,0,1")
            .Replace("0,500,4,2,0,100,1,0", "-0.0,500,4,2,0,100,1,0");
        Assert.That(Hash(a), Is.EqualTo(Hash(b)));
    }

    [Test]
    public void SensitiveToEveryGameplayAndCustomRulesetField()
    {
        string baseline = Hash(BaseMap);

        var mutations = new[]
        {
            ("osu file format v14", "osu file format v13"),
            ("Mode: 0", "Mode: 1"),
            ("StackLeniency: 0.7", "StackLeniency: 0.8"),
            ("HPDrainRate: 5", "HPDrainRate: 5.1"),
            ("CircleSize: 4", "CircleSize: 4.1"),
            ("OverallDifficulty: 8", "OverallDifficulty: 8.1"),
            ("ApproachRate: 9", "ApproachRate: 9.1"),
            ("SliderMultiplier: 1.6", "SliderMultiplier: 1.600001"),
            ("SliderTickRate: 1", "SliderTickRate: 2"),
            ("2,5000,7000", "2,5000,7001"),
            ("0,500,4,2,0,100,1,0", "1,500,4,2,0,100,1,0"),
            ("0,500,4,2,0,100,1,0", "0,500.0001,4,2,0,100,1,0"),
            ("0,500,4,2,0,100,1,0", "0,500,3,2,0,100,1,0"),
            ("2000,-100,4,2,0,80,0,1", "2000,-100,4,2,0,80,1,1"),
            ("2000,-100,4,2,0,80,0,1", "2000,-100,4,2,0,80,0,0"), // Kiai
            ("2000,-100,4,2,0,80,0,1", "2000,-100,4,2,0,80,0,9"), // OmitFirstBarLine
            ("100,192,1000,1,0,", "101,192,1000,1,0,"),
            ("100,192,1000,1,0,", "100,193,1000,1,0,"),
            ("100,192,1000,1,0,", "100,192,1001,1,0,"),
            ("100,192,1000,1,0,", "100,192,1000,5,0,"), // NewCombo (Sentakki / Rush)
            ("100,192,1000,1,0,", "100,192,1000,1,2,"), // Whistle
            ("100,192,1000,1,0,", "100,192,1000,1,4,"), // Finish
            ("100,192,1000,1,0,", "100,192,1000,1,8,"), // Clap
            ("B|250:192|250:192|300:192,2,120.5,2|4", "B|250:192|300:192,2,120.5,2|4"), // red anchor
            ("B|250:192|250:192|300:192,2,120.5,2|4", "L|250:192|250:192|300:192,2,120.5,2|4"), // curve type
            ("2,120.5,2|4", "3,120.5,2|4"), // slides
            ("2,120.5,2|4", "2,120.5000000001,2|4"), // exact f64 length
            ("2,120.5,2|4", "2,120.5,2|8"), // edgeSounds
            ("256,192,3000,8,0,4000", "256,192,3000,8,0,4001"), // spinner endTime
            ("Tags: anime pop", "Tags: anime Crafted pop"), // Rush crafted tag (case-insensitive)
        };

        foreach (var (from, to) in mutations)
        {
            string mutated = BaseMap.Replace(from, to);
            Assert.That(mutated, Is.Not.EqualTo(BaseMap), $"Mutation had no effect: {from} -> {to}");
            Assert.That(Hash(mutated), Is.Not.EqualTo(baseline), $"Hash failed to detect mutation: {from} -> {to}");
        }
    }

    [Test]
    public void HandlesLeadingBlankLinesAndAspireEdgeCases()
    {
        string v12LeadingSpace = " \n" + BaseMap.Replace("osu file format v14", "osu file format v12");
        string v12Clean = BaseMap.Replace("osu file format v14", "osu file format v12");
        Assert.That(Hash(v12LeadingSpace), Is.EqualTo(Hash(v12Clean)));
        Assert.That(Hash(v12Clean), Is.Not.EqualTo(Hash(BaseMap)));

        // Aspire features: NaN StackLeniency, skipped ±∞ TP, int32.MinValue meter/anchor,
        // D|I|C|K|S|B multi-segment curve, negative spinner duration, fractional time, mania slider
        string aspire = """
            osu file format v14
            [General]
            Mode: 0
            StackLeniency: NaN
            [Difficulty]
            CircleSize: 4
            SliderMultiplier: 1.4
            SliderTickRate: 0.5
            [TimingPoints]
            -5162220307,9.88131291682493E-324,-2147483648,2,0,100,1,0
            100,NaN,4,2,0,100,0,0
            200,∞,4,2,0,100,1,0
            200,-∞,4,2,0,100,1,0
            [HitObjects]
            81,223,106050.56521739127,2,0,D|I|C|K|S|B|82:-2147483648|82:226,2048,-58.25
            100,100,5000,8,0,4600,0:0:0:0:
            """;
        string aspireNoInf = aspire.Replace("200,∞,4,2,0,100,1,0\n", "").Replace("200,-∞,4,2,0,100,1,0\n", "");
        Assert.That(Hash(aspire), Is.EqualTo(Hash(aspireNoInf)));
        Assert.That(Hash(aspire), Is.Not.EqualTo(Hash(aspire.Replace("D|I|C|K|S|B|", "B|"))));
        Assert.That(Hash(aspire), Is.Not.EqualTo(Hash(aspire.Replace("106050.56521739127", "106050"))));

        // v128 preserves fractional coordinates
        string v128a = BaseMap.Replace("osu file format v14", "osu file format v128").Replace("100,192,1000", "100.25,192.5,1000");
        string v128b = BaseMap.Replace("osu file format v14", "osu file format v128").Replace("100,192,1000", "100.75,192.5,1000");
        Assert.That(Hash(v128a), Is.Not.EqualTo(Hash(v128b)));

        // Mania slider and duplicate (time, col)
        string mania = """
            osu file format v12
            [General]
            Mode: 3
            [Difficulty]
            CircleSize: 7
            [HitObjects]
            64,192,1000,1,0,0:0:0:0:
            64,192,1000,1,0,0:0:0:0:
            475,352,2000,2,0,L|475:288,24,63
            """;
        Assert.That(Hash(mania), Has.Length.EqualTo(64));
        Assert.That(Hash(mania), Is.Not.EqualTo(Hash(mania.Replace("64,192,1000,1,0,0:0:0:0:\n", ""))));
    }

    [Test]
    public void TimingPointOrderAtSameTimestampIsPreserved()
    {
        string a = BaseMap.Replace("0,500,4,2,0,100,1,0", "0,500,4,2,0,100,1,0\n0,-200,4,2,0,100,0,0");
        string b = BaseMap.Replace("0,500,4,2,0,100,1,0", "0,-200,4,2,0,100,0,0\n0,500,4,2,0,100,1,0");
        Assert.That(Hash(a), Is.Not.EqualTo(Hash(b)));
    }

    [Test]
    public void ProducesRawSha256IndependentCanonicalIdentity()
    {
        byte[] lf = Utf8(BaseMap.ReplaceLineEndings("\n"));
        byte[] crlf = [.. Encoding.UTF8.Preamble, .. Utf8(BaseMap.ReplaceLineEndings("\r\n"))];
        Assert.That(SHA256.HashData(lf), Is.Not.EqualTo(SHA256.HashData(crlf)));
        Assert.That(GameplayHash.ComputeHex(lf), Is.EqualTo(GameplayHash.ComputeHex(crlf)));
    }
}
