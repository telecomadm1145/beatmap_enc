# beatmap_enc

**English** | [简体中文](README.zh-CN.md)

A domain-specific **columnar + CABAC predictive beatmap codec (`SOAv3`)**, **SHA-256-indexed archive container (`BME3`)**, and **LSM tiered storage engine (`BeatmapStore`)** for osu! (`.osu`) beatmaps, written in pure managed **C# / .NET 10**.

> **Historical BME2 result on all 202,153 pre-2024 Ranked osu! beatmaps (`5.171 GiB` raw / `1.409 GiB` ZIP / `119.0M` HitObjects):**
> - Compressed to **`276.9 MiB`** (`19.12×` vs raw, **`5.21×` smaller than ZIP**, **`1,436 B/map`**) with `0 px` slider-length error.
> - **`284.3 MiB`** (`18.63×`) with `Zstd-15` at **`p50 = 299.3 µs`** random MD5 full-beatmap decode (`0.15 s` archive open).
> - **`302.2 MiB`** (`17.52×`) with `--keep-converts` (verified **0/3,000 diffs** on real `osu.Game` Taiko, Catch NM/HR, and Mania converters).
> - Low-memory two-pass streaming packer uses only **`456–767 MiB` peak RAM** across the entire 5.17 GiB corpus.
> - Embeds a **`12.84 KiB` pretrained CABAC prior** calibrated on all **135,919 Ranked Std beatmaps (3.45 billion binary decisions)** — enabling zero-header stateless single-map compression (`~1.5 KiB/map`) and live append-only LSM ingestion (`1,337 maps/s`).

---

## Key Features

- **Gameplay-equivalent domain modeling (`SOAv3`)**: Strips non-gameplay bloat (storyboards, editor settings, colours, metadata, no-op green timing points, redundant native sample strings) while faithfully preserving exact gameplay semantics across **all 4 modes** (`std`, `taiko`, `catch`, `mania`), including Std `[Events]` breaks, Taiko strong drumrolls (`Finish = 4`), `v3..v128` format versions, and exact IEEE-754 `f64` slider lengths.
- **Physics & geometry predictive coding (zero ML weights)**:
  - **Mode 0 unified 32-bit Binary Range Coder (CABAC)** with lazy per-map PAQ logistic mixing, multi-object D4-symmetry LZ77 continuation, true `P(2)`/`L(1)` slider tail & exit tangent tracking, 11-shell radial `Y | X, R_est` prediction with `[0, 512] × [0, 384]` wall clipping, per-map `D4-256` canonical slider shape LRU, `L(1)` octant circle-shell, `P(2)` chord-octant + Paeth 3-shear rotated arc-sagitta, and `B` red-anchor velocity reset.
  - **Per-map `O(1)` CABAC slicing**: `std_cabac` is stored raw inside solid column groups, so random single-map lookup slices only the requested map's range-coded bitstream without decompressing the other 63 maps' spatial data.
  - **Split Red/Green TimingPoints** (exact order preserved) with redline `D=4` grid snapping and `16-LRU` exact green `BeatLength`.
  - **Exact `f64` slider lengths** via `32-LRU` (91.8% bit-exact hit rate) + exact `f64`/`f32` beat snapping.
  - **Mania specialization**: `(Mode, KeyCount, BeatmapSetId, BeatmapId)` clustering + subset hold bits (`m_hbits`, 1 bit per active lane).
- **Full cross-mode conversion fidelity (`--keep-converts`)**: Preserves all implicit dependencies required by `osu.Game`'s `TaikoBeatmapConverter`, `CatchBeatmapConverter` (NM + HR), `ManiaBeatmapConverter`, and `LegacyScoreSimulator` — verified with **0/3,000 diffs**. See [docs/CONVERSION_DEPENDENCIES.md](docs/CONVERSION_DEPENDENCIES.md).
- **Aspire / edge-case safety (`--aspire reject|fallback`)**: Automatically detects non-standard/Aspire edge cases (e.g. `>2000`-anchor bomb sliders, fractional timestamps, Mania duplicate `(time, col)` notes, `v128` fractional coords) and either rejects them or stores raw compressed `.osu` fallback payloads (`0.040%` = 81 out of 202,153 Ranked maps).
- **Pretrained 135k-Ranked CABAC prior**: Embedded as a `13,153 B` Brotli-11 resource (`CabacPrior.RankedPretrained`). Supports `--prior pretrained|train`, skips corpus prior training by default, and powers stateless single-map compression (`BmeV2Archive.EncodeSingleMap` / `DecodeSingleMap`).
- **LSM Tiered Storage Engine (`BeatmapStore`)**:
  - **L0 (`delta.wal`)**: CRC32-framed append-only WAL with torn-tail crash recovery, live deduplication, tombstones, and encode-outside-write-lock concurrency.
  - **L1 (`shards/shard_NNNNNN.bme`)**: Immutable solid-grouped `BME3` shards with zero-reencode import of BME3 archives (`ImportBaseShard`).
  - **Compaction**: Atomic `manifest.json` swaps, Minor Compaction (`FlushWalToShard` preserving L1 tombstones), and Major Compaction (`CompactAll` physically reclaiming tombstones and duplicates).
- **Minimal dependencies**: Pure managed .NET 10 (`System.IO.Compression.BrotliEncoder` built-in + `ZstdSharp.Port` pure-C# Zstd — zero native DLLs, cross-platform across Windows, Linux, macOS, Android, and iOS).

---

## Offline QR Code Beatmaps (Bonus Demo)

Because `EncodeSingleMap` uses the built-in 135k-Ranked prior (`0 B` prior header), most osu! beatmaps compress well below a single **Version 40 QR Code's `2,953 B` capacity** — allowing an **entire playable beatmap to be stored inside one offline QR code with no URL, no server, and no internet connection**.

Both QR cards below use RFC 9285 Base45 in native QR Alphanumeric mode (`BME3:<BID>:<Base45>`) and pass full round-trip verification (**PNG → OpenCV QR scan → Base45 decode → `DecodeSingleMap` → `SoaV2Codec.Verify` = `0 px` error**):

| Beatmap | Mode / Objects | Raw `.osu` | `gzip -9` | **SOAv3 Single-Map** | Ratio | QR Spec |
|---|---|---:|---:|---:|---:|---|
| **THE ORAL CIGARETTES - Mou Ii kai? [Rain]** (`BID 1695382`) | Std / 555 objs | 19,728 B | 5,991 B *(3 QRs)* | **1,505 B** | **13.1×** | **QR v29 (`133×133`)** |
| **typeMARS - Triumph & Regret [Regret]** (`BID 767046`) | Mania 4K / 3,853 notes | 128,170 B | 16,645 B *(6 QRs)* | **1,334 B** | **96.1×** | **QR v27 (`125×125`)** |

<table>
  <tr>
    <td align="center"><img src="assets/qr_mou_ii_kai_1695382.png" width="380" alt="Mou Ii kai? [Rain] Offline QR Beatmap"/></td>
    <td align="center"><img src="assets/qr_triumph_regret_767046.png" width="380" alt="Triumph & Regret [Regret] Offline QR Beatmap"/></td>
  </tr>
</table>

---

## Quick Start (.NET 10)

## BME3 migration

The default packer indexes SHA-256 over the original .osu bytes including BOM and line endings. Pass 64 hex digits to store get/delete. The gameplay and raw fallback rows are 38 and 44 bytes respectively (+16 bytes each over BME2). The benchmark tables below describe earlier formats.

BmeV2Archive reads old BME2 archives by MD5 and new BME3 archives by SHA-256. Check IsLegacy before selecting a key. BeatmapStore requires BME3 shards, manifest version 2 and a BMW2 WAL. Keep the old directory intact. Repack and verify the original ZIP, then initialise a fresh store and replay live additions and deletions from authoritative records. Structured maps preserve gameplay only. Re-serialising a decoded map cannot recover the original file digest. Keep originals, version IDs and any legacy MD5 aliases separately.

### CLI Usage

```bash
dotnet build -c Release BeatmapEnc.slnx

# 1. Pack a beatmap corpus into a single SHA-256-indexed BME3 archive (streaming, low RAM)
dotnet run --project src/BeatmapEnc.Cli -c Release -- pack ranked.zip ranked_z15.bme \
  --backend zstd --quality 15 --group-size 64 --aspire fallback

# Maximum compression (Brotli-11, grp=256)
dotnet run --project src/BeatmapEnc.Cli -c Release -- pack ranked.zip ranked_b11_g256.bme \
  --backend brotli --quality 11 --group-size 256 --aspire fallback

# Full cross-mode conversion fidelity (std -> taiko / catch NM+HR / mania)
dotnet run --project src/BeatmapEnc.Cli -c Release -- pack ranked.zip ranked_converts.bme \
  --backend brotli --quality 11 --group-size 64 --keep-converts --aspire fallback

# 2. Full round-trip verification + lookup benchmark (auto-detects BME1/BME2/BME3)
dotnet run --project src/BeatmapEnc.Cli -c Release -- verify ranked_z15.bme \
  --zip ranked.zip --queries 10000

# 3. LSM Tiered Storage Engine (L1 immutable BME3 shards + L0 writable CRC32 WAL)
dotnet run --project src/BeatmapEnc.Cli -c Release -- store init ./my_store --base ranked_z15.bme --backend zstd --quality 15
dotnet run --project src/BeatmapEnc.Cli -c Release -- store put ./my_store incoming_maps.zip   # or a single .osu / directory
dotnet run --project src/BeatmapEnc.Cli -c Release -- store get ./my_store <sha256_hex> --out restored.osu
dotnet run --project src/BeatmapEnc.Cli -c Release -- store delete ./my_store <sha256_hex>
dotnet run --project src/BeatmapEnc.Cli -c Release -- store compact ./my_store                # Minor: WAL -> new L1 shard
dotnet run --project src/BeatmapEnc.Cli -c Release -- store compact ./my_store --major        # Major: merge all + reclaim tombstones
dotnet run --project src/BeatmapEnc.Cli -c Release -- store status ./my_store
dotnet run --project src/BeatmapEnc.Cli -c Release -- store bench ./my_store --queries 5000
```

### C# Library API

```csharp
using BeatmapEnc;

// 1) Read-only SHA-256-indexed BME3 archive
using var archive = new BmeV2Archive("ranked_z15.bme");
byte[] sha256 = System.Security.Cryptography.SHA256.HashData(rawOsuBytes);

if (archive.TryGetGameplay(sha256, out var beatmap))
{
    // Serialize back to .osu text for osu.Game LegacyBeatmapDecoder, or consume DecodedBeatmap directly
    string osuText = OsuParser.ToOsuText(beatmap!);
}
else if (archive.TryGetAspireRaw(sha256, out var rawOsu))
{
    // Exact original bytes for --aspire fallback entries
}

// 2) Stateless single-map codec (built-in Ranked prior, 0 B header; ideal for DB BYTEA / Redis / QR)
byte[] blob = BmeV2Archive.EncodeSingleMap(parsedBeatmap, BmeBackend.Zstd, quality: 15);
DecodedBeatmap decoded = BmeV2Archive.DecodeSingleMap(blob);

// 3) Read/write LSM tiered storage engine (concurrent readers, crash-safe WAL, compaction)
using var store = BeatmapStore.OpenOrCreate("./my_store", new BeatmapStoreOptions
{
    Backend = BmeBackend.Zstd,
    Quality = 15,
    GroupSize = 64,
    KeepConverts = true,
});
store.Put(rawOsuBytes, beatmapId);
if (store.TryGetGameplay(sha256, out var bm)) { /* sub-millisecond decode */ }
store.FlushWalToShard(); // Minor compaction
```

---

## Benchmarks (C# .NET 10 Release)

### 1. Full Pre-2024 Ranked Corpus (`ranked.zip`: 202,153 beatmaps, `5,295.52 MiB` raw, `1,443.29 MiB` ZIP)

All runs below use `--aspire fallback` to cover **100% of all 202,153 beatmaps** (`202,072` clean + `81` edge/Aspire fallback = `0.040%`; `119,003,984` total HitObjects), including the `4.24 MiB` sorted MD5 index.

| Configuration (`SOAv3 / BME2` streaming) | Disk Size | Ratio (vs 5.17 GiB raw) | vs ZIP | Avg B/map | Pack (P1+P2) | Peak RAM | Random MD5 Lookup (10k) `p50 / p95 / p99` | Full Verify |
|---|---:|---:|---:|---:|---:|---:|---|---|
| Raw `.osu` | 5,295.52 MiB | 1.00× | — | 27,468 B | — | — | — | — |
| `ranked.zip` (DEFLATE) | 1,443.29 MiB | 3.67× | 1.00× | 7,486 B | — | — | — | — |
| `PerMap`, `brotli-11`, `exact_f64` | **309.835 MiB** | **17.09×** | 4.66× | 1,607 B | 161.5 s | **456.5 MiB** | **220.2 / 808.7 / 1,332.1 µs** | — |
| `GroupPcol`, `zstd-15`, `grp=64`, `exact_f64` | **284.325 MiB** | **18.63×** | 5.08× | 1,475 B | **142.9 s** | 688.0 MiB | **299.3 / 989.0 / 1,839.6 µs** | **202,072+81 (0 px)** |
| `GroupPcol`, `brotli-11`, `grp=64`, `exact_f64` | **281.923 MiB** | **18.78×** | 5.12× | 1,462 B | 190.4 s | 766.7 MiB | 476.0 / 1,215.4 / 1,914.2 µs | **202,072+81 (0 px)** |
| **`GroupPcol`, `brotli-11`, `grp=256`, `exact_f64`** | **276.924 MiB** | **19.12×** | **5.21×** | **1,436 B** | 158.4 s | 705.4 MiB | 901.1 / 3,618.5 / 5,074.1 µs | — |
| **`GroupPcol`, `brotli-11`, `grp=64`, `keep_converts`** | **302.202 MiB** | **17.52×** | 4.78× | 1,568 B | 174.9 s | 760.6 MiB | 572.5 / 1,523.7 / 2,437.5 µs | **202,072+81 (0 px)** |

Mode breakdown in `ranked.zip`: Std `135,957` (`60.42M` objs), Taiko `32,385` (`22.23M` objs), Catch `10,725` (`5.07M` objs), Mania `23,086` (`31.28M` objs).

### 2. LSM Tiered Store End-to-End (`222,122` beatmaps ≈ `6.02 GiB` raw)

Mounting the 202k Ranked archive as L1 base (`shard_000001.bme`) and streaming `server-074-fixed.zip` (19,977 maps) as live incremental traffic:

| Operation | Measured Result |
|---|---|
| `store init --base ranked_v3_grp64_b11.bme` | **`0.90 s`** (zero re-encoding, `202,153` maps / `281.92 MiB`) |
| `store put server-074-fixed.zip` (live L0 WAL ingest) | **`14.94 s`** (`1,337 maps/s`), deduped `8` overlaps, wrote `19,969` novel maps into **`49.45 MiB`** `delta.wal` (`17.67×`) |
| Mixed L0 + L1 random lookup (`222,122` maps, 5k queries) | Open + CRC32 WAL replay `0.276 s`, **`p50 = 434.9 µs`**, `p95 = 1,092.3 µs`, `p99 = 1,595.0 µs` |
| `store compact` (Minor: WAL → `shard_000002.bme`) | **`6.38 s`** (`3,128 maps/s`), delta shrinks `49.45 → 46.63 MiB` |
| Post-compaction total (`222,122` maps, 2 L1 shards) | **`328.56 MiB`** (`18.77×`), open **`0.160 s`**, **`p50 = 424.3 µs`**, `p99 = 1,630.2 µs` |

Torture-tested for torn-tail WAL crash recovery, L1 tombstone preservation across Minor Compaction, 6-reader + live-writer concurrency, and full Major Compaction tombstone reclamation with 100% round-trip verification.

### 3. `server-074-fixed.zip` Corpus (`19,977` beatmaps, `873.81 MiB` raw, `218.19 MiB` ZIP)

Lossless byte-level baselines for reference: `zip (deflate-4)` **`218.19 MiB`** (`4.00×`), `raw zstd-15+dict` **`167.09 MiB`** (`5.23×`), `solid lf zstd-19` **`147.87 MiB`** (`5.91×`).

| Configuration | Disk Size | Ratio | `MD5 → full decode` `p50 / p95` | Cross-Mode Converts |
|---|---:|---:|---|---|
| `SOAv3 GroupPcol` `brotli-11` `grp=64`, `+64 fallback` *(all 19,977)* | **45.897 MiB** | **19.04×** | 710.3 / 1,880.0 µs | Native + Breaks + Strong Drumrolls |
| `SOAv3 GroupPcol` `zstd-15` `grp=64`, `--prior pretrained`, `+64 fallback` | **46.713 MiB** | **18.71×** | **423.5 / 1,164.1 µs** | `PriorBytes = 0` (built-in) |
| `SOAv3 GroupPcol` `brotli-11` `grp=64`, `keep_converts`, `+64 fallback` | **49.069 MiB** | **17.81×** | 726.9 / 1,946.4 µs | **100% (0/3,000 diffs)** |
| `SOAv3 GroupPcol` `brotli-11` `grp=256`, `exact_f64` *(clean-only 19,892)* | **43.186 MiB** | **19.15×** | 1,028.4 / 3,040.1 µs | — |
| `SOAv3 GroupPcol` `brotli-11` `grp=256`, `snap_1e4` *(clean-only 19,892)* | **42.630 MiB** | **19.40×** | 1,192.8 / 3,756.5 µs | `<1e-4 px` slider len |
| `SOAv2 PerMap` `z15+dict`, `exact_f64` *(legacy BME1, ultra-low latency)* | 57.137 MiB | 14.48× | **27.3 / 88.3 µs** | — |

Full ablations, per-column entropy breakdown, solid grouping curves (16–256 maps), and neural hybrid probes (`CompactCFGRU` + integer arithmetic coding on RTX 5060) are recorded in [benchmarks/summary.md](benchmarks/summary.md) and [benchmarks/results.json](benchmarks/results.json).

---

## Repository Layout

```text
beatmap_enc/
├── BeatmapEnc.slnx
├── src/
│   ├── BeatmapEnc/
│   │   ├── Data/ranked_prior_v3.br      # Pretrained 135k-Ranked CABAC prior (12.84 KiB embedded)
│   │   ├── Beatmap.cs                   # ParsedBeatmap / DecodedBeatmap models & ToParsed()
│   │   ├── OsuParser.cs                 # .osu parser, Aspire detector, TP pruning, ToOsuText()
│   │   ├── BitPrimitives.cs             # Span<byte> uvarint/svarint/zz1/zz2/bitpack/nibble/cf2
│   │   ├── RangeCoder.cs                # 32-bit carry-propagating binary range coder & PAQ LUTs
│   │   ├── SoaV3Codec.cs                # SOAv3 4-mode codec (CABAC + D4-LZ77 + slider geometry)
│   │   ├── BmeV2Container.cs            # BME3/BME2 container, streaming packer, stateless single-map API
│   │   ├── BeatmapStore.cs              # LSM tiered storage engine (L0 WAL + L1 BME3 + compaction)
│   │   ├── SoaV2Codec.cs                # Legacy SOAv2 codec & Verify() round-trip validator
│   │   └── BmeContainer.cs              # Legacy BME1 container
│   └── BeatmapEnc.Cli/
│       └── Program.cs                   # pack / verify / store CLI
├── assets/                              # Offline scannable QR beatmap demos
├── docs/
│   └── CONVERSION_DEPENDENCIES.md       # Line-by-line osu.Game converter dependency audit
├── benchmarks/
│   ├── summary.md                       # Full experimental write-up
│   └── results.json                     # Structured benchmark measurements
├── research/                            # Python research probes (baselines, modes 1-3, neural AC)
├── README.md                            # English README
└── README.zh-CN.md                      # Chinese README
```

---

## Choosing a Profile

- **Balanced production server (recommended)**: `SOAv3 GroupPcol zstd-15 grp=64` (`284.3 MiB` for 202k Ranked, **`18.63×`**, **`p50 = 299 µs`**, fast pack). Add `--keep-converts` (`~305 MiB`) if converting `std` maps to Taiko/Catch/Mania.
- **Maximum archive density**: `SOAv3 GroupPcol brotli-11 grp=256` (`276.9 MiB` for 202k Ranked, **`19.12×`**, `1,436 B/map`).
- **Live read/write server cache**: `BeatmapStore` with a read-only 202k Ranked L1 shard + append-only L0 `delta.wal` (`1,337 maps/s` live ingest, `~424 µs` lookup, periodic background compaction).
- **Stateless single-map / KV / QR / edge**: `BmeV2Archive.EncodeSingleMap` / `DecodeSingleMap` (`0 B` prior header via embedded Ranked prior).
- **Sub-30 µs legacy ultra-low latency**: `SOAv2/BME1 PerMap z15+dict` (`p50 = 27.3 µs`).
