using System.Buffers.Binary;
using System.Diagnostics;
using BeatmapEnc;
using BeatmapEnc.Replay;

internal static class ReplayBenchmark
{
    public static int Run(string[] argv)
    {
        string dir = argv[0];
        string? modelPath = null;
        int iters = 3;
        bool tryGlf = true;
        bool dumpTags = false;
        for (int i = 1; i < argv.Length; i++)
        {
            switch (argv[i])
            {
                case "--model" when i + 1 < argv.Length: modelPath = argv[++i]; break;
                case "--iters" when i + 1 < argv.Length && int.TryParse(argv[i + 1], out int count) && count > 0:
                    iters = count;
                    i++;
                    break;
                case "--no-glf": tryGlf = false; break;
                case "--dump-tags": dumpTags = true; break;
                default:
                    Console.Error.WriteLine($"Invalid replay option or value for {argv[i]}");
                    return 1;
            }
        }

        var swLoad = Stopwatch.StartNew();
        var model = modelPath != null ? ReplayModel.LoadFromFile(modelPath) : ReplayModel.Default;
        swLoad.Stop();
        Console.WriteLine($"Model: H={model.Hidden} L={model.Layers} K={model.Components} packed={model.PackedByteSize:N0} B (cold load {swLoad.Elapsed.TotalMilliseconds:F2} ms)");

        var files = Directory.GetFiles(dir, "*.rrec", SearchOption.AllDirectories);
        Array.Sort(files, StringComparer.OrdinalIgnoreCase);
        if (files.Length == 0)
        {
            Console.Error.WriteLine($"No .rrec files found under {dir}");
            return 1;
        }

        var groups = new SortedDictionary<string, List<(ReplayData Data, int OsrLen, bool IsTd)>>(StringComparer.Ordinal);
        foreach (var f in files)
        {
            byte[] raw = File.ReadAllBytes(f);
            if (raw.Length <= 10 || (raw.Length - 10) % ReplayData.FrameByteSize != 0)
            {
                Console.Error.WriteLine($"Expected a 10-byte header and complete, nonempty replay frames in {f}");
                return 1;
            }
            byte mode = raw[0];
            uint seed = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(1, 4));
            int osrLen = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(5, 4));
            bool isTd = raw[9] != 0;
            var data = ReplayData.FromRawRecords(raw.AsSpan(10), mode, seed);
            string grp = Path.GetRelativePath(dir, Path.GetDirectoryName(f) ?? dir);
            if (!groups.TryGetValue(grp, out var list))
                groups[grp] = list = [];
            list.Add((data, osrLen, isTd));
        }

        var opts = new ReplayOptions { TryGlf32 = tryGlf };
        // Warm up JIT once
        {
            var first = groups.Values.First()[0];
            byte[] wb = ReplayCodec.Encode(first.Data, model, opts);
            var wd = ReplayCodec.Decode(wb, model);
            if (!wd.BitEquals(first.Data)) throw new InvalidOperationException("Warmup round-trip mismatch!");
        }

        long grandFrames = 0, grandOsr = 0, grandTotal = 0;
        long grandClk = 0, grandMot = 0, grandTail = 0, grandHdr = 0;
        double grandEncMs = 0, grandDecMs = 0;
        int grandCount = 0;

        foreach (var (grp, items) in groups)
        {
            long tf = 0, osr = 0, tot = 0, clk = 0, mot = 0, tail = 0, hdr = 0;
            int glfs = 0, r6s = 0, raws = 0;
            var blobs = new byte[items.Count][];

            var swEnc = Stopwatch.StartNew();
            for (int i = 0; i < items.Count; i++)
            {
                var itemOpts = items[i].IsTd ? new ReplayOptions { TryGlf32 = tryGlf, IsTouchDeviceHint = true } : opts;
                blobs[i] = ReplayCodec.EncodeWithStats(items[i].Data, out var st, model, itemOpts);
                tf += st.FrameCount;
                osr += items[i].OsrLen;
                tot += st.TotalBytes;
                clk += st.ClockBytes;
                mot += st.MotionBytes;
                tail += st.TailBytes;
                hdr += st.HeaderBytes;
                if (st.UsedGlf32) glfs++;
                if (st.UsedEventClock) r6s++;
                if (st.UsedRawFallback) raws++;
            }
            swEnc.Stop();

            // Verify the first pass and report the fastest decode pass.
            double bestDecMs = double.MaxValue;
            for (int it = 0; it < iters; it++)
            {
                var swDec = Stopwatch.StartNew();
                for (int i = 0; i < items.Count; i++)
                {
                    try
                    {
                        var dec = ReplayCodec.Decode(blobs[i], model);
                        if (it == 0 && !dec.BitEquals(items[i].Data))
                        {
                            Console.Error.WriteLine($"ROUND-TRIP MISMATCH in {grp}[{i}] (n={items[i].Data.Frames.Length})!");
                            return 1;
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"DECODE ERR in {grp}[{i}] n={items[i].Data.Frames.Length} td={items[i].IsTd} mot={blobs[i].Length}: {ex.Message}");
                        return 1;
                    }
                }
                swDec.Stop();
                if (swDec.Elapsed.TotalMilliseconds < bestDecMs)
                    bestDecMs = swDec.Elapsed.TotalMilliseconds;
            }

            if (dumpTags)
                DumpTags(grp, blobs, items);

            double bf = tot * 8.0 / tf;
            double osrBf = osr > 0 ? osr * 8.0 / tf : 0.0;
            double encMs10k = swEnc.Elapsed.TotalMilliseconds * 10000.0 / tf;
            double decMs10k = bestDecMs * 10000.0 / tf;
            Console.WriteLine(
                $"{grp,-14} n={items.Count,3} f={tf,7} osr={osrBf,5:F2} | rpf9={bf:F4} (clk={clk * 8.0 / tf:F4} mot={mot * 8.0 / tf:F4} tail={tail * 8.0 / tf:F4} hdr={hdr * 8.0 / tf:F4}) " +
                $"glf={glfs} r6={r6s} raw={raws} | enc={encMs10k,6:F1}ms/10k dec={decMs10k,5:F1}ms/10k ({tf / (bestDecMs / 1000.0) / 1e3:F0}k f/s)");

            grandFrames += tf; grandOsr += osr; grandTotal += tot;
            grandClk += clk; grandMot += mot; grandTail += tail; grandHdr += hdr;
            grandEncMs += swEnc.Elapsed.TotalMilliseconds; grandDecMs += bestDecMs;
            grandCount += items.Count;
        }

        if (groups.Count > 1)
        {
            Console.WriteLine(
                $"{"TOTAL",-14} n={grandCount,3} f={grandFrames,7} osr={(grandOsr > 0 ? grandOsr * 8.0 / grandFrames : 0),5:F2} | " +
                $"rpf9={grandTotal * 8.0 / grandFrames:F4} (clk={grandClk * 8.0 / grandFrames:F4} mot={grandMot * 8.0 / grandFrames:F4} tail={grandTail * 8.0 / grandFrames:F4} hdr={grandHdr * 8.0 / grandFrames:F4}) " +
                $"| enc={grandEncMs * 10000.0 / grandFrames,6:F1}ms/10k dec={grandDecMs * 10000.0 / grandFrames,5:F1}ms/10k ({grandFrames / (grandDecMs / 1000.0) / 1e3:F0}k f/s)");
        }
        return 0;
    }

    private static void DumpTags(string grp, byte[][] blobs, List<(ReplayData Data, int OsrLen, bool IsTd)> items)
    {
        var tagCnt = new SortedDictionary<int, int>();
        var worst = new List<(double Bf, string Line)>();
        for (int i = 0; i < blobs.Length; i++)
        {
            var b = blobs[i];
            byte fl = b[14];
            // Raw fallback stores a single Brotli stream without axis tags.
            if ((fl & 0x01) != 0) continue;
            int nF = items[i].Data.Frames.Length;
            int p = 21 + 4 * b[16];
            string tx = "glf", ty = "glf";
            double scx = 0, scy = 0;
            int mTail = 0;
            if ((fl & 0x02) != 0)
            {
                tagCnt[99] = tagCnt.GetValueOrDefault(99) + 2;
            }
            else
            {
                for (int ax = 0; ax < 2; ax++)
                {
                    byte tg = b[p++];
                    tagCnt[tg] = tagCnt.GetValueOrDefault(tg) + 1;
                    double sc = tg == 5 ? 3.333 : tg == 10 ? 1.0 : BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(p, 8)));
                    if (tg == 1) sc = 1.0 / sc;
                    if (tg is 1 or 3 or 4 or 6 or 7) p += 16;
                    else if (tg == 9) { p += 8; uint ml = BitPrimitives.ReadUvar(b, ref p); mTail += (int)ml; p += (int)ml; }
                    if (ax == 0) { tx = tg.ToString(); scx = sc; } else { ty = tg.ToString(); scy = sc; }
                }
            }
            uint cLen = BitPrimitives.ReadUvar(b, ref p); p += (int)cLen;
            uint mLen = BitPrimitives.ReadUvar(b, ref p); p += (int)mLen;
            int sLen = b.Length - p;
            int tailAll = sLen + mTail;
            double tBf = tailAll * 8.0 / nF;
            double allBf = b.Length * 8.0 / nF;
            if (tBf > 1.0 || allBf > 18.0)
                worst.Add((allBf, $"    [{i:D2}] n={nF,5} all={allBf:F2} clk={cLen*8.0/nF:F2} mot={mLen*8.0/nF:F2} tail={tBf:F2} (s={sLen},m={mTail}) x=t{tx}@{scx:F3} y=t{ty}@{scy:F3}"));
        }
        Console.WriteLine($"  tags {grp}: " + string.Join(" ", tagCnt.Select(kv => $"{kv.Key}:{kv.Value}")));
        worst.Sort(static (a, b) => b.Bf.CompareTo(a.Bf));
        foreach (var w in worst.Take(12))
            Console.WriteLine(w.Line);
    }
}
