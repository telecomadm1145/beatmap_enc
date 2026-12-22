<h1 align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="assets/wordmark-dark.svg" />
    <source media="(prefers-color-scheme: light)" srcset="assets/wordmark-light.svg" />
    <img src="assets/wordmark-light.svg" width="100%" alt="beatmap_enc — an osu! beatmap and replay codec for .NET 10" />
  </picture>
</h1>

<div align="center">

**English** · [简体中文](README.zh-CN.md)　 | 　[Benchmarks](#benchmarks) · [Capabilities](#core-capabilities) · [Quick Start](#quick-start) · [Profiles](#choosing-a-profile) · [Offline QR](#offline-qr-code-beatmaps) · [Development](#development)

</div>

**beatmap_enc** is a pure-managed .NET 10 codec and storage library for osu! beatmaps and replays (`ZstdSharp.Port` is its only package dependency). It preserves gameplay across all four osu! modes, compresses replay frames bit for bit, indexes content by raw SHA-256, and produces [byte-identical output on x64 and ARM64](benchmarks/e2e.md).

## Benchmarks

<picture>
  <source media="(max-width: 640px) and (prefers-color-scheme: dark)" srcset="assets/overview-compact-dark.svg" />
  <source media="(max-width: 640px)" srcset="assets/overview-compact-light.svg" />
  <source media="(prefers-color-scheme: dark)" srcset="assets/overview-dark.svg" />
  <source media="(prefers-color-scheme: light)" srcset="assets/overview-light.svg" />
  <img src="assets/overview-light.svg" width="100%" alt="The Ranked archive used 80.6% less space than ZIP. RPF9 frame streams used 68.1% less space than the original .osr streams. RPF9 encoded 320,833 and decoded 690,075 frames per second." />
</picture>

- **Beatmap archive (`BME3`)** — Packed 202,153 Ranked `.osu` files (`5,295.52 MiB` raw, `1,443.29 MiB` ZIP) into **`279.98 MiB`** including the 32-byte SHA-256 index (**`18.91×`** vs raw, **80.6% smaller** than ZIP).
- **Replay frames (`RPF9`)** — Compressed 40 standard `.osr` frame streams (`332,143` frames) to **`12.33 bits/frame`** (**68.1% smaller** than `.osr` LZMA), encoding at **`2.09×`** the `.osr` rate (`320.8k` vs `153.2k` frames/s) while `.osr` decoded at **`2.58×`** the RPF9 rate (`1.78M` vs `690.1k` frames/s). Both restored every frame and seed bit for bit.

<picture>
  <source media="(max-width: 640px) and (prefers-color-scheme: dark)" srcset="assets/scoreboard-compact-dark.svg" />
  <source media="(max-width: 640px)" srcset="assets/scoreboard-compact-light.svg" />
  <source media="(prefers-color-scheme: dark)" srcset="assets/scoreboard-dark.svg" />
  <source media="(prefers-color-scheme: light)" srcset="assets/scoreboard-light.svg" />
  <img src="assets/scoreboard-light.svg" width="100%" alt="beatmap_enc Master Benchmark Scoreboard across Ranked BME3 archives, LSM BeatmapStore, 500 single-map codecs, and RPF9 lossless replays." />
</picture>

<details>
<summary>Master benchmark table · copyable numbers, baselines &amp; verification scope</summary>

Measured on Windows x64 (Intel Core Ultra 7 255HX, `.NET 10.0.12` Release, tiered compilation off for micro/codec harnesses; byte-identical output verified across `x64` AVX-VNNI/AVX2/scalar and `ARM64` NEON/scalar):

| Category | Profile / Codec | Dataset & Baseline | Output / Unit | Ratio / Relative Gain | Encode / Ingest | Decode / Random Lookup | Fidelity & Verification |
|---|---|---|---:|---:|---:|---:|---|
| **Archive** | **`BME3` Max Density**<br /><sub>`GroupPcol` · `brotli-11` · `grp=256`</sub> | `202,153` Ranked maps<br /><sub>`5,295.52 MiB` raw · `1,443.29 MiB` ZIP</sub> | **`279.98 MiB`**<br /><sub>`1,452 B/map`</sub> | **`18.91×`**<br /><sub>**−80.6%** vs ZIP</sub> | `79.1 s`<br /><sub>`2,557 maps/s`</sub> | Full verify `43.3 s`<br /><sub>`4,669 maps/s`</sub> | 4-mode gameplay (`0 px` err) + `81` raw fallbacks |
| **Archive** | **`BME3` Prod + Converts**<br /><sub>`GroupPcol` · `zstd-15` · `grp=64` · `--keep-converts`</sub> | `202,153` Ranked maps<br /><sub>`5,295.52 MiB` raw · `610.3 MiB` peak RAM</sub> | **`307.73 MiB`**<br /><sub>`1,596 B/map`</sub> | **`17.21×`**<br /><sub>**−78.7%** vs ZIP</sub> | `151.6 s`<br /><sub>`1,334 maps/s`</sub> | **`p50 = 325 µs`**<br /><sub>`p95 = 957 µs`</sub> | **0 / 3,000** converter diffs + `81` raw fallbacks |
| **Archive** | **`BME3` Dense Converts**<br /><sub>`GroupPcol` · `brotli-11` · `grp=64` · `--keep-converts`</sub> | `19,977` `server-074` maps<br /><sub>`873.81 MiB` raw · `218.19 MiB` ZIP</sub> | **`49.42 MiB`**<br /><sub>`2,594 B/map`</sub> | **`17.68×`**<br /><sub>**−77.4%** vs ZIP</sub> | `32.5 s`<br /><sub>`615 maps/s`</sub> | `p50 = 728 µs`<br /><sub>`p95 = 2,009 µs`</sub> | Full converts (`0 px` err) + `64` raw fallbacks |
| **LSM Store** | **`BeatmapStore` Live**<br /><sub>`L1 BME3 ×2` + `L0 BMW2` · `zstd-15` · `KeepConverts`</sub> | `222,122` distinct SHA-256<br /><sub>`~6.02 GiB` raw (`Ranked + 074`)</sub> | **`357.93 MiB`**<br /><sub>`0.180 s` cold open</sub> | **`17.23×`**<br /><sub>Minor `2,399 maps/s`</sub> | WAL `1,210 maps/s`<br /><sub>L1 mount `0.99 s`</sub> | **`p50 = 342 µs`**<br /><sub>`p95 = 925 µs`</sub> | CRC-32 torn-tail recovery + tombstones |
| **Single Map** | **`EncodeSingleMap` (`SOAv3`)**<br /><sub>`0 B` prior hdr · `zstd-15` · `keepConverts`</sub> | `500` std maps (`372,672` objs)<br /><sub>`19,914,688 B` (`18.99 MiB`) raw</sub> | **`1.50 MiB`**<br /><sub>`3.06 KiB/map`</sub> | **`12.70×`**<br /><sub>**−65.5%** vs XZ</sub> | **`1,032 maps/s`** | `2,131 maps/s` | Gameplay + cross-mode converts (`0 px` err) |
| **Single Map** | `XZ / LZMA2` (`preset 6`) | Same `500` std maps | `4.34 MiB`<br /><sub>`8.88 KiB/map`</sub> | `4.38×`<br /><sub>`1.00×` XZ baseline</sub> | `114 maps/s` | `1,331 maps/s`<br /><sub>incl. `OsuParser`</sub> | Full `.osu` byte-exact |
| **Single Map** | `Zstd 15` / `Brotli 6` / `DEFLATE` | Same `500` std maps | `4.72 / 4.95 / 5.35 MiB` | `4.02× / 3.84× / 3.55×` | `252 / 765 / 2,570 /s` | `2,383 / 2,072 / 2,289 /s` | Full `.osu` byte-exact |
| **Replay** | **`ReplayCodec` (`RPF9 h64`)**<br /><sub>Embedded `27.1 KiB` GRU + `PAQ-v3` + FFT</sub> | `40` std replays (`332,143` frames)<br /><sub>`1,566.3 KiB` `.osr` · `6.34 MiB` binary</sub> | **`499.8 KiB`**<br /><sub>**`12.33 bits/frame`**</sub> | **`12.98×`** vs binary<br /><sub>**−68.1%** vs `.osr`</sub> | **`320,833 frames/s`**<br /><sub>`2.09×` vs `.osr`</sub> | `690,075 frames/s`<br /><sub>(`770k` in 3-pass)</sub> | **100% `BitEquals`** (frames + seeds, x64=ARM64) |
| **Replay** | Original / Re-encoded `.osr`<br /><sub>Delta-time ASCII + LZMA (`2 MiB` dict)</sub> | Same `40` std replays (`6`-pass paired) | `1,566.3 KiB`<br /><sub>`38.63 bits/frame`</sub> | `4.14×` vs binary<br /><sub>`1.00×` `.osr` baseline</sub> | `153,226 frames/s` | **`1.78M`** orig<br /><sub>**`1.84M`** re-enc</sub> | **100% `BitEquals`** (incl. original RNG seeds) |
| **Replay** | `XZ 6` / `Zstd 15` / `Brotli 6` / `DEFLATE` | Same `40` std replays (`6,643,060 B` binary) | `1,829–2,627 KiB`<br /><sub>`45.1–64.8 bits/frame`</sub> | `3.55× / 2.65× / 2.77× / 2.47×` | `0.23M / 0.53M / 1.90M / 3.52M /s` | `5.79M / 33.76M / 15.90M / 24.64M /s` | **100% `BitEquals`** |
| **Replay** | **`RPF9` Extended & Touch Device**<br /><sub>External `h256` (`617 KiB`) · TD `GLF32-v2`</sub> | `160` std (`1.51M` f) + `29` TD (`427k` f)<br /><sub>`.osr` `39.46` / `50.87 bits/frame`</sub> | **`12.49` / `28.27 b/f`**<br /><sub>(`h64`: `12.95 b/f`)</sub> | **`3.16×` / `1.80×`** vs `.osr`<br /><sub>**−68.3%** / **−44.4%**</sub> | `h256` `30k f/s`<br /><sub>TD `82k f/s`</sub> | `h256` `46k f/s`<br /><sub>TD **`1.12M f/s`**</sub> | **100% `BitEquals`** |

</details>

<details>
<summary>Ranked archive · file sizes and verification</summary>

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/archive-dark.svg" />
  <source media="(prefers-color-scheme: light)" srcset="assets/archive-light.svg" />
  <img src="assets/archive-light.svg" width="100%" alt="202,153 Ranked beatmaps archive size comparison: Raw .osu 5,295.52 MiB, ZIP 1,443.29 MiB, BME3 279.98 MiB (18.91×, 80.6% smaller than ZIP)." />
</picture>

The pre-2024 sample contains `5,295.52 MiB` of `.osu` data, excluding audio and backgrounds. `BME3` (`GroupPcol`, `brotli-11`, `grp=256`, built-in prior) preserved gameplay for `202,072` maps with a maximum slider-length error of `0 px`, and stored the remaining `81` Aspire/edge maps (`0.040%`) as exact raw bytes (`--aspire fallback`). Cross-mode conversion data was disabled in this density run (`307.73 MiB` / `17.21×` with `zstd-15`, `grp=64`, `--keep-converts`).

[Packing settings and verification](benchmarks/e2e.md#bme3-ranked)

</details>

<details>
<summary>Replay frame data · original .osr, re-encoded .osr and RPF9</summary>

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/osr-dark.svg" />
  <source media="(prefers-color-scheme: light)" srcset="assets/osr-light.svg" />
  <img src="assets/osr-light.svg" width="100%" alt="40 standard replays (332,143 frames): RPF9 12.33 bits/frame vs .osr 38.63 bits/frame, RPF9 320.8k frames/s encode and 690.1k frames/s decode." />
</picture>

| Stream | Size (bytes) | Bits/frame ↓ | Encode (frames/s) ↑ | Decode (frames/s) ↑ |
|---|---:|---:|---:|---:|
| RPF9 · `h64` | **511,824** | **12.33** | **320,833** | 690,075 |
| Original `.osr` | 1,603,934 | 38.63 | — | 1,779,254 |
| Re-encoded `.osr` | 1,603,932 | 38.63 | 153,226 | **1,840,846** |

Single-threaded Windows x64 test on `332,143` frames across 40 standard replays, taking the median of six alternating runs. The `.osr` path includes invariant delta-time text conversion and LZMA (`SharpCompress 0.50.4`) and preserves original RNG seeds. Timings exclude disk I/O; sizes exclude `.osr` score headers/trailers and the shared `27.1 KiB` embedded RPF9 model.

[Six-pass results and reproduction](benchmarks/Osr/README.md)

</details>

<details>
<summary>Five-codec comparison · beatmap_enc, DEFLATE, Brotli, Zstd and XZ</summary>

This separate three-pass test measures single-item encoding and decoding without solid archive grouping. Compared with `XZ / LZMA2`, `beatmap_enc` produced **65.5% smaller beatmaps** and **72.7% smaller replay frame streams**.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/benchmarks-dark.svg" />
  <source media="(prefers-color-scheme: light)" srcset="assets/benchmarks-light.svg" />
  <img src="assets/benchmarks-light.svg" alt="Compression ratio and decode throughput for five codecs. beatmap_enc achieved 12.70× on beatmaps and 12.98× on replay frames." width="100%" />
</picture>

- **500 standard beatmaps** (`19.91 MiB` raw): `EncodeSingleMap` (`zstd-15`, `keepConverts: true`) averaged `3.06 KiB/map` (**`12.70×`**), encoding `1,032 maps/s` and decoding `2,131 maps/s` with gameplay and cross-mode conversion semantics preserved. General-purpose codecs retain the full `.osu` text and include `OsuParser.Parse` in their decode timings.
- **Same 40 replays** (`6,643,060 B` prepacked binary frames + mode/seed baseline): `RPF9` achieved **`12.98×`** compression and decoded `770k frames/s` in this three-pass run (`Zstd 15` led decode speed at `33.76M frames/s`). All five codecs restored every frame bit for bit.

[Three-pass results and reproduction](benchmarks/Compare/README.md)

</details>

---

## Core Capabilities

| Component | Format / Magic | Fidelity & Scope | Key Properties |
|---|---|---|---|
| **Beatmap Codec & Archive** | `SOAv3` / `BME3` | 4-mode gameplay (`0 px` slider error) + optional `--keep-converts` + raw Aspire fallback | Zero ML weights; `12.84 KiB` embedded Ranked CABAC prior; `O(1)` per-map CABAC slicing; `38 B/map` sorted SHA-256 index |
| **Canonical Gameplay Digest** | `GP1` | Codec-independent gameplay semantics across all parseable `.osu` files | Ignores BOM, CRLF/LF, comments, storyboards, skin/sample names, and non-gameplay metadata (retains Rush `crafted`) |
| **LSM Beatmap Store** | `BME3` + `BMW2` | Same as `BME3`, with live `Put` / `Delete` and crash recovery | L0 CRC-32 append-only WAL + L1 immutable `BME3` shards, zero-reencode base mount, Minor & Major compaction |
| **Replay Frame & `.osr` Codec** | `RPF9` / `OSE1` | Bit-exact `(t_f64, x_f32, y_f32, keys_u32, mode, seed)` (`BitEquals`) + lossless `.osr` metadata | `27.1 KiB` embedded quantized GRU (`h64_L1_K4`), FFT/affine/GLF32 coordinate coders, byte-identical x64 & ARM64 SIMD |

### Beatmap Codec (`SOAv3` / `BME3`) & Gameplay Hash (`GP1`)

- **4-mode gameplay modeling**: strips non-gameplay text (storyboards, editor settings, combo colours, metadata, no-op green timing points, redundant native hit-sample strings) while keeping gameplay semantics across `std`, `taiko`, `catch`, and `mania` — including Std `[Events]` breaks, Taiko strong drumrolls (`Finish = 4`), `v3..v128` format versions, Rush's `crafted` tag, and exact IEEE-754 `f64` slider lengths.
- **Classical predictive coding (zero ML weights)**: Mode 0 unified 32-bit binary range coder (`CABAC`) with lazy per-map PAQ logistic mixing, multi-object D4-symmetry LZ77 continuation, slider geometry predictors, split red/green timing points, `32-LRU` exact slider lengths, and Mania lane clustering (`m_hbits` active-lane bits).
- **Random access & stateless single-map API**: `std_cabac` streams are stored uncompressed inside solid `GroupPcol` column frames so a single map's CABAC slice can be read in `O(1)` without decompressing neighboring maps' CABAC data. The embedded `12.84 KiB` (`13,153 B`) prior calibrated on **135,919 Ranked Std maps (3.45B binary decisions)** powers `0 B`-prior-header `EncodeSingleMap` / `DecodeSingleMap` blobs (`5 B` framing header) and two-pass streaming archive packing (`~456–767 MiB` peak working set on `5.17 GiB` raw).
- **Cross-mode conversions, Aspire fallback & `GP1`**: `--keep-converts` preserves `NewCombo` and every implicit field read by `osu.Game`'s `TaikoBeatmapConverter`, `CatchBeatmapConverter` (NM + HR), `ManiaBeatmapConverter`, and `LegacyScoreSimulator` (**0 / 3,000** converter diffs; [line-by-line audit](docs/CONVERSION_DEPENDENCIES.md)). `--aspire reject|fallback` either rejects or losslessly wraps extreme maps (`>2000`-anchor bomb sliders, fractional timestamps, Mania duplicate `(time, col)` notes, `v128` fractional coordinates). `GameplayHash` computes a canonical `GP1` SHA-256 directly from `.osu` bytes.

<details>
<summary><strong>Deep Dive: SOAv3 Spatial, Timing & Geometry Coding</strong></summary>

- **Mode 0 CABAC**: embedded static prior (`12.84 KiB` compressed) + lazy per-map PAQ logistic mixing; exact `P(2)`/`L(1)` slider tail and exit-tangent tracking; 11-shell radial `Y | X, R_est` prediction with `[0, 512] × [0, 384]` playfield wall clipping; per-map `D4-256` canonical slider shape LRU; `L(1)` octant circle-shell; `P(2)` chord-octant + Paeth 3-shear exact integer rotated arc-sagitta; `B` red-anchor velocity reset; adaptive beat-time stream and unified slider repeat/length tags.
- **TimingPoints**: split into red/green streams with original ordering preserved, redline `D=4` beat-grid snapping, and a `16-LRU` exact green `BeatLength` cache.
- **Slider lengths**: `32-LRU` cache (`91.8%` bit-exact hit rate) with exact `f64`/`f32` beat snapping (optional `--snap-1e4` permits `<1e-4 px` error when `--keep-converts` is off).
- **Mania**: sorted by `(Mode, KeyCount, BeatmapSetId, BeatmapId)` with `m_hbits` emitting `1 bit` per active lane.
- **Column backends**: built-in .NET 10 `Brotli` (default quality `11`) or pure-C# `Zstd` (`--backend zstd`, default level `15`, via `ZstdSharp.Port`).

</details>

### Replay Codec (`RPF9` & `OsrEnvelope`)

- **Bit-exact frame compression**: losslessly encodes `(t_f64, x_f32, y_f32, keys_u32, mode, seed)` verified by `ReplayData.BitEquals`, protected by CRC-32 and automatic raw-Brotli fallback for non-standard IEEE-754 inputs (`NaN`/`Inf`, fractional timestamps, `|x|, |y| >= 1e5`, `<2` frames).
- **Embedded motion prior & specialized coordinate coders**: ships a `27.1 KiB` (`27,769 B`) quantized GRU model (`h64_L1_K4`) and supports external `M9I8`/`M9I9` models (`h128_L2_K4`, `h256_L2_K4`), combining key-folded `PAQ-v3` / event-clock coding, `mouse_tail_v2` + `262144`-pt FFT / affine grid fitting, and `GLF32-v2` gridless `float32` coding for Touch Device replays.
- **Deterministic cross-platform SIMD**: shared `DetMath` tables, 32-row interleaved `int16` GEMV, and 1024-pt blocked FFT produce identical compressed bytes across x64 (`AVX-VNNI`, `AVX2`, scalar) and ARM64 (`AdvSimd` NEON, scalar).
- **Lossless `.osr` metadata envelope**: `OsrEnvelope` splits `.osr` binaries without an LZMA dependency and packs headers, `LegacyOnlineID`, and osu!lazer `LegacyReplaySoloScoreInfo` JSON trailers (`version >= 30000001`) into compact `OSE1` Brotli blobs.

### LSM Tiered Storage Engine (`BeatmapStore`)

- **L0 crash-safe WAL (`delta.wal` / `BMW2`)**: CRC-32 framed append-only log storing stateless single-map `SOAv3` blobs, Aspire raw fallbacks, and tombstones with torn-tail recovery on open, live deduplication, and encoding outside the write lock for concurrent readers.
- **L1 immutable `BME3` shards (`shards/shard_NNNNNN.bme`)**: zero-reencode base archive import (`ImportBaseShard` / `store init --base`) tracked by atomic `manifest.json` (v2) swaps.
- **Compaction**: Minor compaction (`FlushWalToShard`, flushing L0 into a new L1 shard while retaining tombstones that shadow older L1 entries) and Major compaction (`CompactAll`, merging all shards and physically reclaiming tombstones and duplicates).

---

## Quick Start

> [!IMPORTANT]
> **Identity & format boundaries**:
> - **Raw SHA-256 vs `GP1`**: `BeatmapArchive` and `BeatmapStore` index the **32-byte SHA-256 of the exact original `.osu` bytes** (including UTF-8 BOM and CRLF/LF line endings). Pass 64 hex digits to `store get` / `delete`. To compare gameplay equivalence across files that differ only in BOM, line endings, or metadata, use `GameplayHash` (`GP1`).
> - **Gameplay vs full-file storage**: Decoded clean maps omit non-gameplay sections (storyboards, editor bookmarks, metadata strings); keep original `.osu` files or a residual layer if byte-for-byte text restoration is required. `--aspire fallback` entries are stored as exact raw `.osu` bytes and retrieved via `TryGetAspireRaw` (`BeatmapStore.TryGetGameplay` transparently parses fallback entries on read).
> - **Current container versions**: Only `BME3` archives, `BMW2` WAL files, and `manifest.json` v2 are accepted (legacy MD5-indexed `BME1` / `BME2` / `SOAv2` formats were removed).

### CLI Usage

Requires the **.NET 10 SDK**. Build once in `Release` before running commands or benchmarks:

```bash
dotnet build -c Release BeatmapEnc.slnx

# 1. Pack a beatmap ZIP into a SHA-256-indexed BME3 archive (two-pass streaming, low RAM)
# Balanced fast lookup (Zstd-15, grp=64)
dotnet run --project src/BeatmapEnc.Cli -c Release -- pack ranked.zip ranked_z15.bme \
  --backend zstd --quality 15 --group-size 64 --aspire fallback

# Maximum compression (Brotli-11, grp=256)
dotnet run --project src/BeatmapEnc.Cli -c Release -- pack ranked.zip ranked_b11_g256.bme \
  --backend brotli --quality 11 --group-size 256 --aspire fallback

# Full cross-mode conversion fidelity (std -> taiko / catch NM+HR / mania; preserves NewCombo + crafted)
dotnet run --project src/BeatmapEnc.Cli -c Release -- pack ranked.zip ranked_converts.bme \
  --backend zstd --quality 15 --group-size 64 --keep-converts --aspire fallback

# 2. Full round-trip gameplay verification + random SHA-256 lookup benchmark
dotnet run --project src/BeatmapEnc.Cli -c Release -- verify ranked_z15.bme \
  --zip ranked.zip --queries 10000

# Canonical gameplay SHA-256 (GP1, independent of BOM / EOL / metadata / codec)
dotnet run --project src/BeatmapEnc.Cli -c Release -- gameplay-hash ranked.zip --compare other.zip

# 3. LSM tiered storage engine (L1 immutable BME3 shards + L0 writable CRC-32 WAL)
dotnet run --project src/BeatmapEnc.Cli -c Release -- store init ./my_store \
  --base ranked_converts.bme --backend zstd --quality 15 --group-size 64 --keep-converts
dotnet run --project src/BeatmapEnc.Cli -c Release -- store put ./my_store incoming_maps.zip   # .osu / folder / .zip
dotnet run --project src/BeatmapEnc.Cli -c Release -- store get ./my_store <sha256_hex> --out restored.osu
dotnet run --project src/BeatmapEnc.Cli -c Release -- store delete ./my_store <sha256_hex>
dotnet run --project src/BeatmapEnc.Cli -c Release -- store compact ./my_store                # Minor: WAL -> L1 shard
dotnet run --project src/BeatmapEnc.Cli -c Release -- store compact ./my_store --major        # Major: merge + reclaim
dotnet run --project src/BeatmapEnc.Cli -c Release -- store status ./my_store
dotnet run --project src/BeatmapEnc.Cli -c Release -- store bench ./my_store --queries 5000

# 4. Replay codec benchmark (.rrec directory; see docs/RPF9.md for binary input layout)
dotnet run --project src/BeatmapEnc.Cli -c Release -- replay bench-bin ./samples --iters 3
```

### C# Library API

```csharp
using System.IO;
using System.Security.Cryptography;
using BeatmapEnc;
using BeatmapEnc.Replay;

byte[] rawOsuBytes = File.ReadAllBytes("map.osu");
byte[] rawSha256 = SHA256.HashData(rawOsuBytes);

// Canonical gameplay digest (GP1, invariant to BOM / CRLF / non-gameplay metadata)
string gp1Hex = GameplayHash.ComputeHex(rawOsuBytes);

// 1) Read-only SHA-256-indexed BME3 archive
using var archive = new BeatmapArchive("ranked_converts.bme");
if (archive.TryGetGameplay(rawSha256, out DecodedBeatmap? beatmap))
{
    // Serialize minimal gameplay .osu text for osu.Game LegacyBeatmapDecoder, or read DecodedBeatmap directly
    string osuText = OsuParser.ToOsuText(beatmap!);
}
else if (archive.TryGetAspireRaw(rawSha256, out byte[]? fallbackRawOsu))
{
    // Exact original .osu bytes for --aspire fallback entries
}

// 2) Stateless single-map codec (built-in Ranked prior, 0 B prior header; ideal for DB / Redis / QR)
ParsedBeatmap parsed = OsuParser.Parse(rawOsuBytes);
byte[] singleBlob = BeatmapArchive.EncodeSingleMap(parsed, BmeBackend.Zstd, quality: 15, keepConverts: true);
DecodedBeatmap singleDecoded = BeatmapArchive.DecodeSingleMap(singleBlob);

// 3) Read/write LSM tiered storage engine (concurrent readers, crash-safe WAL, compaction)
using var store = BeatmapStore.OpenOrCreate("./my_store", new BeatmapStoreOptions
{
    Backend = BmeBackend.Zstd,
    Quality = 15,
    GroupSize = 64,
    KeepConverts = true,
});
store.Put(rawOsuBytes);
if (store.TryGetGameplay(rawSha256, out DecodedBeatmap? storedMap))
{
    // Sub-millisecond random read across L0 WAL and L1 BME3 shards (including Aspire fallback parsing)
}
store.FlushWalToShard(); // Minor compaction

// 4) Bit-exact replay frame round trip + zero-LZMA .osr metadata envelope
var replay = new ReplayData(mode: 0, seed: 42, frames: [new(0, 256, 192, 0), new(16, 257, 192, 1)]);
byte[] rpf9Blob = ReplayCodec.Encode(replay);
bool exact = ReplayCodec.Decode(rpf9Blob).BitEquals(replay);

// Optional: split an .osr file and Brotli-pack its header + osu!lazer ScoreInfo JSON trailer
// OsrParts parts = OsrEnvelope.Split(File.ReadAllBytes("score.osr"));
// byte[] metaEnvelope = OsrEnvelope.CompressMetadata(in parts);
```

<details>
<summary><strong>C# API Migration Reference (Renamed Symbols)</strong></summary>

Replace the previous names below and rebuild callers. Namespaces and binary formats are unchanged; existing `BME3` archives and `RPF9` payloads require no conversion.

| Module | Previous Name | Current Name |
|---|---|---|
| **Beatmap** | `SoaV3Codec` | `BeatmapCodec` |
| **Beatmap** | `BmeV2Archive` | `BeatmapArchive` |
| **Beatmap** | `BmeV2Stats` | `BeatmapArchiveStats` |
| **Beatmap** | `BmeV2ZipPackResult` | `BeatmapZipPackResult` |
| **Parser** | `HasV128FracCoord` | `HasUnsupportedFractionalCoordinates` |
| **Replay** | `Rpf9Codec` | `ReplayCodec` |
| **Replay** | `Rpf9Model` | `ReplayModel` |
| **Replay** | `Rpf9Options` | `ReplayOptions` |
| **Replay** | `Rpf9EncodeStats` | `ReplayEncodeStats` |
| **Replay** | `TryMouseTailV2` | `TryMouseTail` |
| **Replay** | `TryRpf6ClockFallback` | `TryEventClockFallback` |
| **Replay** | `UsedRpf6Clock` | `UsedEventClock` |

</details>

---

## Choosing a Profile

All rows below reflect current **BME3 (32-byte SHA-256 index)** and **RPF9** measurements unless noted:

| Scenario | Recommended Setup | Measured Size / Ratio | Speed & Notes |
|---|---|---|---|
| **Maximum archive density** | `GroupPcol` · `brotli-11` · `grp=256` | **`279.98 MiB` · `18.91×`**<br /><sub>202,153 Ranked maps · `1,452 B/map`</sub> | Native-mode gameplay (`0 px` error) · `81` raw fallbacks |
| **Production archive + converts** | `GroupPcol` · `zstd-15` · `grp=64` · `--keep-converts` | **`307.73 MiB` · `17.21×`**<br /><sub>202,153 Ranked maps · `1,596 B/map`</sub> | **`p50 = 325 µs`** (`p95 = 957 µs`) · **0 / 3,000** converter diffs |
| **Dense converts archive** | `GroupPcol` · `brotli-11` · `grp=64` · `--keep-converts` | `49.42 MiB` · `17.68×`<br /><sub>19,977 `server-074` maps (`302.2 MiB` on 202k BME2)</sub> | `p50 = 728 µs` · higher compression than `zstd-15` |
| **Live read/write store** | `BeatmapStore` (`zstd-15` · `grp=64` · `KeepConverts`) | **`357.93 MiB`** (2 L1 shards)<br /><sub>222,122 distinct SHA-256 maps (`202k + 074`)</sub> | `1,210 maps/s` WAL ingest · **`p50 = 342 µs`** (`0.18 s` open) |
| **Stateless DB / KV / QR** | `EncodeSingleMap` / `DecodeSingleMap` | **`3.06 KiB/map` · `12.70×`**<br /><sub>500 std maps · `zstd-15` · `keepConverts`</sub> | `0 B` prior header · `1,032 maps/s` enc · `2,131 maps/s` dec |
| **Bit-exact replay frames** | `ReplayCodec` (embedded `h64_L1_K4`) | **`12.33 bits/frame`**<br /><sub>40 std replays · 68.1% smaller than `.osr`</sub> | [`321k` frames/s enc · `690k` frames/s dec](benchmarks/Osr/README.md) (external `h128`/`h256` for `-2%..-4%` size) |

---

## Offline QR Code Beatmaps

Because `BeatmapArchive.EncodeSingleMap` uses the embedded 135k-Ranked prior (`0 B` prior header), most osu! beatmaps compress well below a single **Version 40 QR Code's `2,953 B` capacity** — fitting an **entire playable beatmap into one offline QR code with no URL, no server, and no internet connection**.

Both cards below use RFC 9285 Base45 in native QR Alphanumeric mode (`BME3:<BID>:<Base45>`) and pass full round-trip verification (`PNG → OpenCV QR scan → Base45 decode → DecodeSingleMap → BeatmapCodec.Verify = 0 px error`):

| Beatmap | Raw `.osu` | `gzip -9` | **SOAv3** | Ratio | QR Spec |
|---|---:|---:|---:|---:|---|
| **Mou Ii kai? [Rain]**<br /><sub>THE ORAL CIGARETTES · Std · 555 objs · `BID 1695382`</sub> | 19,728 B | 5,991 B<br /><sub>3 QRs</sub> | **1,505 B** | **13.1×** | **QR v29**<br /><sub>`133×133`</sub> |
| **Triumph & Regret [Regret]**<br /><sub>typeMARS · Mania 4K · 3,853 notes · `BID 767046`</sub> | 128,170 B | 16,645 B<br /><sub>6 QRs</sub> | **1,334 B** | **96.1×** | **QR v27**<br /><sub>`125×125`</sub> |

<table>
  <tr>
    <td align="center" width="50%">
      <img src="assets/qr_mou_ii_kai_1695382.png" width="360" alt="Mou Ii kai? [Rain] Offline QR Beatmap" /><br />
      <sub><strong>Mou Ii kai? [Rain]</strong> · osu!std · <code>19,728 B → 1,505 B</code> (13.1×)</sub>
    </td>
    <td align="center" width="50%">
      <img src="assets/qr_triumph_regret_767046.png" width="360" alt="Triumph & Regret [Regret] Offline QR Beatmap" /><br />
      <sub><strong>Triumph & Regret [Regret]</strong> · osu!mania 4K · <code>128,170 B → 1,334 B</code> (96.1×)</sub>
    </td>
  </tr>
</table>

---

## Extended & Historical Benchmarks

The top-level charts and profile table report current **BME3 (32-byte SHA-256 index)** and **RPF9** results. Expanding from 16-byte MD5 keys (`BME2`) to 32-byte SHA-256 keys (`BME3`) adds exactly `+16 B/map` (`+3.08 MiB` across `202,153` maps). The collapsible sections below retain the `BME3` LSM lifecycle numbers and earlier multi-profile `BME2 / BME1` sweeps for ablation reference.

<details>
<summary><strong>BME3 LSM Tiered Store End-to-End — 222,122 distinct SHA-256 beatmaps (Zstd-15, grp=64, KeepConverts)</strong></summary>

Mounting the 202k Ranked `BME3` archive (`ranked_converts.bme`, `zstd-15`, `grp=64`, `--keep-converts`) as L1 `shard_000001.bme` and streaming `server-074-fixed.zip` (`19,977` maps) into the `BMW2` WAL:

| Stage | Time / Throughput | Disk Size | Latency & Notes |
|---|---:|---:|---|
| **Init L1 base**<br /><sub>`store init --base ranked-sha256.bme`</sub> | **`0.99 s`** | `307.73 MiB`<br /><sub>`202,072` clean + `81` fallback</sub> | Zero re-encoding mount |
| **Live L0 WAL ingest**<br /><sub>`store put server-074-fixed.zip`</sub> | **`16.51 s`**<br /><sub>`1,210 maps/s`</sub> | **`53.50 MiB`**<br /><sub>`delta.wal` (`BMW2`)</sub> | Deduped `8` byte-identical overlaps · `19,969` new SHA-256 entries |
| **Mixed L0 + L1 lookup**<br /><sub>`222,122` maps · `1,000` queries</sub> | `0.388 s` open<br /><sub>incl. CRC-32 WAL replay</sub> | — | **`p50 = 334.3 µs`** · `p95 = 988.6 µs` · `p99 = 1,753.2 µs` |
| **Minor compaction**<br /><sub>`store compact` → `shard_000002.bme`</sub> | **`8.33 s`**<br /><sub>`2,399 maps/s`</sub> | `53.50 → 50.20 MiB` | Flushes WAL into immutable L1 `BME3` shard |
| **Post-compaction total**<br /><sub>`222,122` maps · `2` L1 shards</sub> | **`0.180 s`** open | **`357.93 MiB`**<br /><sub>`221,977` clean + `145` fallback</sub> | **`p50 = 342.0 µs`** · `p95 = 925.2 µs` · `p99 = 1,307.3 µs` |

*(An earlier `brotli-11` `grp=64` run without `KeepConverts` on `BME2` totaled `328.56 MiB` / `18.77×` across `222,122` maps with `p50 = 424.3 µs`.)* Stress-tested for torn-tail WAL crash recovery, L1 tombstone preservation across Minor Compaction, 6-reader + live-writer concurrency, and Major Compaction tombstone reclamation with 100% round-trip verification.

</details>

<details>
<summary><strong>Pre-2024 Ranked Corpus Multi-Profile Sweep — 202,153 beatmaps (Historical BME2 / 16-byte MD5 index)</strong></summary>

All runs below used `--aspire fallback` covering all **202,153 beatmaps** (`202,072` clean + `81` Aspire fallback = `0.040%`; `119,003,984` HitObjects), including a `4.24 MiB` sorted 16-byte index (`BME3` adds `+3.08 MiB` for 32-byte SHA-256 keys, yielding `279.98 MiB` for `brotli-11` `grp=256`). Mode breakdown: Std `135,957` (`60.42M` objs), Taiko `32,385` (`22.23M` objs), Catch `10,725` (`5.07M` objs), Mania `23,086` (`31.28M` objs).

| Profile (`SOAv3 / BME2`) | Disk Size | vs Raw | vs ZIP | Pack / Peak RAM | Lookup (10k) `p50 / p95 / p99` | Verify |
|---|---:|---:|---:|---:|---:|---|
| Raw `.osu` | 5,295.52 MiB<br /><sub>27,468 B/map</sub> | 1.00× | — | — | — | — |
| `ranked.zip` (DEFLATE) | 1,443.29 MiB<br /><sub>7,486 B/map</sub> | 3.67× | 1.00× | — | — | — |
| `PerMap` · `brotli-11` · `exact_f64` | **309.835 MiB**<br /><sub>1,607 B/map</sub> | **17.09×** | 4.66× | 161.5 s<br /><sub>**456.5 MiB**</sub> | **220.2** / 808.7 / 1,332.1 µs | — |
| `GroupPcol` · `zstd-15` · `grp=64` | **284.325 MiB**<br /><sub>1,475 B/map</sub> | **18.63×** | 5.08× | **142.9 s**<br /><sub>688.0 MiB</sub> | **299.3** / 989.0 / 1,839.6 µs | **202,072+81**<br /><sub>0 px error</sub> |
| `GroupPcol` · `brotli-11` · `grp=64` | **281.923 MiB**<br /><sub>1,462 B/map</sub> | **18.78×** | 5.12× | 190.4 s<br /><sub>766.7 MiB</sub> | 476.0 / 1,215.4 / 1,914.2 µs | **202,072+81**<br /><sub>0 px error</sub> |
| **`GroupPcol` · `brotli-11` · `grp=256`** | **276.924 MiB**<br /><sub>**1,436 B/map**</sub> | **19.12×** | **5.21×** | 158.4 s<br /><sub>705.4 MiB</sub> | 901.1 / 3,618.5 / 5,074.1 µs | — |
| **`GroupPcol` · `brotli-11` · `grp=64` · `keep_converts`** | **302.202 MiB**<br /><sub>1,568 B/map</sub> | **17.52×** | 4.78× | 174.9 s<br /><sub>760.6 MiB</sub> | 572.5 / 1,523.7 / 2,437.5 µs | **202,072+81**<br /><sub>0 px error</sub> |

</details>

<details>
<summary><strong>server-074-fixed.zip Corpus & Legacy SOAv2 / BME1 Baselines — 19,977 beatmaps (Historical MD5)</strong></summary>

Dataset: `server-074-fixed.zip` (**19,977 maps**, `873.81 MiB` raw, `218.19 MiB` ZIP; in current `BME3` with `brotli-11`, `grp=64`, `--keep-converts`, total disk size is `49.419 MiB` / `17.68×` with `p50 = 727.8 µs`). Byte-level lossless baselines: `zip (deflate-4)` **`218.19 MiB`** (`4.00×`), `raw zstd-15+dict` **`167.09 MiB`** (`5.23×`), `solid lf zstd-19` **`147.87 MiB`** (`5.91×`).

| Profile | Scope | Disk Size | Ratio | Decode `p50 / p95` | Notes |
|---|---|---:|---:|---:|---|
| `SOAv3 GroupPcol` · `brotli-11` · `grp=64` | All 19,977<br /><sub>`+64 fallback`</sub> | **45.897 MiB** | **19.04×** | 710.3 / 1,880.0 µs | Native + Breaks + Strong Drumrolls |
| `SOAv3 GroupPcol` · `zstd-15` · `grp=64` | All 19,977<br /><sub>`+64 fallback`</sub> | **46.713 MiB** | **18.71×** | **423.5** / 1,164.1 µs | `--prior pretrained` (`PriorBytes = 0`) |
| `SOAv3 GroupPcol` · `brotli-11` · `grp=64` · `keep_converts` | All 19,977<br /><sub>`+64 fallback`</sub> | **49.069 MiB** | **17.81×** | 726.9 / 1,946.4 µs | **100% converts** (`0 / 3,000` diffs) |
| `SOAv3 GroupPcol` · `brotli-11` · `grp=256` · `exact_f64` | Clean 19,892 | **43.186 MiB** | **19.15×** | 1,028.4 / 3,040.1 µs | Exact IEEE-754 slider length |
| `SOAv3 GroupPcol` · `brotli-11` · `grp=256` · `snap_1e4` | Clean 19,892 | **42.630 MiB** | **19.40×** | 1,192.8 / 3,756.5 µs | `<1e-4 px` slider length tolerance |
| `SOAv2 PerMap` · `z15+dict` · `exact_f64` | Legacy BME1 | 57.137 MiB | 14.48× | **27.3** / 88.3 µs | Removed legacy baseline |

Real `osu.Game` converter verification on 3,000 random `mode 0` beatmaps decoded directly from archive: `TaikoBeatmapConverter` **0/3,000**, `CatchBeatmapConverter + CatchBeatmapProcessor` (NM & HR) **0/3,000**, `ManiaBeatmapConverter` **0/3,000** (`--keep-converts` net overhead: `+3.25 MiB` / `+7.4%` at `grp=64`). Neural hybrid probes (`CompactCFGRU` + integer arithmetic coding on RTX 5060) show only `~0.4–1.0 MiB` estimated net headroom beyond pure classical `SOAv3`.

</details>

Full ablations, per-column entropy breakdowns, solid grouping curves (16–256 maps), and neural hybrid probes are documented in [benchmarks/summary.md](benchmarks/summary.md) and [benchmarks/results.json](benchmarks/results.json).

---

## Development

### Verification & Entry Points

- **Beatmap pipeline**: [OsuParser](src/BeatmapEnc/OsuParser.cs) → [BeatmapCodec](src/BeatmapEnc/BeatmapCodec.cs) (`SOAv3`) → [BeatmapArchive](src/BeatmapEnc/BeatmapArchive.cs) (`BME3`) / [BeatmapStore](src/BeatmapEnc/BeatmapStore.cs) (LSM) + [GameplayHash](src/BeatmapEnc/GameplayHash.cs) (`GP1`).
- **Replay pipeline**: [ReplayCodec](src/BeatmapEnc/Replay/ReplayCodec.cs) (`RPF9`) + [OsrEnvelope](src/BeatmapEnc/Replay/OsrEnvelope.cs) (`OSE1`).
- **Cross-platform parity**: `50/50` tests pass across Windows x64 (`AVX-VNNI`, `AVX2`, scalar) and QEMU ARM64 (`NEON`, scalar), including byte-for-byte cross-decoding on 40 real replays.

```powershell
# Run full test suite
dotnet test BeatmapEnc.slnx -c Release -m:1

# Verify scalar fallback parity (disables x64/ARM64 hardware intrinsics)
$env:DOTNET_EnableHWIntrinsic = '0'
dotnet test BeatmapEnc.slnx -c Release -m:1
Remove-Item Env:DOTNET_EnableHWIntrinsic
```

### Repository Layout

```text
beatmap_enc/
├── BeatmapEnc.slnx
├── src/
│   ├── BeatmapEnc/                         # Pure-managed .NET 10 library (only ZstdSharp.Port)
│   │   ├── Data/
│   │   │   ├── ranked_prior_v3.br          # Embedded 135k-Ranked CABAC prior (12.84 KiB)
│   │   │   └── rpf9_jxy_h64_L1_K4.br       # Embedded RPF9 quantized GRU motion model (27.1 KiB)
│   │   ├── Replay/                         # RPF9 codec, clock/motion/tail/GLF32 coders, OsrEnvelope
│   │   ├── Beatmap.cs                      # ParsedBeatmap / DecodedBeatmap models & ToParsed()
│   │   ├── OsuParser.cs                    # .osu parser, Aspire detector, TP pruning, ToOsuText()
│   │   ├── DetMath.cs                      # Cross-platform deterministic math shared by SOAv3 & RPF9
│   │   ├── BitPrimitives.cs                # Span<byte> uvarint/svarint/zz1/zz2/bitpack/nibble/cf2
│   │   ├── RangeCoder.cs                   # 32-bit carry-propagating binary range coder & PAQ LUTs
│   │   ├── BeatmapCodec.cs                 # SOAv3 4-mode codec (CABAC + D4-LZ77 + slider geometry) & Verify()
│   │   ├── BeatmapArchive.cs               # BME3 container, streaming packer, stateless single-map API
│   │   ├── BeatmapStore.cs                 # LSM tiered storage engine (L0 BMW2 WAL + L1 BME3 + compaction)
│   │   └── GameplayHash.cs                 # Canonical GP1 gameplay SHA-256 directly from .osu bytes
│   └── BeatmapEnc.Cli/
│       ├── Program.cs                      # pack / verify / store / gameplay-hash / replay CLI
│       └── ReplayBenchmark.cs              # .rrec replay benchmark runner
├── tests/BeatmapEnc.Tests/                 # Unit, GP1 hash, BME3/store, and RPF9 SIMD/scalar parity tests
├── assets/                                 # Wordmarks, responsive SVG/PNG benchmark charts, offline QR cards
├── docs/
│   ├── RPF9.md                             # RPF9 architecture, SIMD GEMV/FFT internals & .rrec CLI spec
│   └── CONVERSION_DEPENDENCIES.md          # Line-by-line osu.Game converter dependency audit
├── benchmarks/
│   ├── Compare/                            # Standalone comparison harness vs DEFLATE / Brotli / Zstd / XZ
│   ├── Osr/                                # Paired original .osr, re-encoded .osr and RPF9 benchmark
│   ├── e2e.md                              # Three-round x64 timings, QEMU ARM64 parity & Ranked BME3
│   ├── summary.md                          # Full SOAv3 experimental & ablation write-up
│   └── results.json                        # Structured benchmark measurements
├── research/                               # Python research probes (baselines, modes 1-3, neural AC)
├── README.md                               # English README
└── README.zh-CN.md                         # Simplified Chinese README
```

### Documentation

| Document | Area | Highlights |
|---|---|---|
| [docs/RPF9.md](docs/RPF9.md) | `Replay` | RPF9 modules, interleaved SIMD GEMV & blocked FFT internals, 160-replay sweep, `.rrec` CLI spec |
| [docs/CONVERSION_DEPENDENCIES.md](docs/CONVERSION_DEPENDENCIES.md) | `Converts` | Line-by-line `osu.Game` Taiko / Catch / Mania converter dependency audit |
| [benchmarks/Osr/README.md](benchmarks/Osr/README.md) | `.osr` | Paired frame size and single-threaded throughput on 40 standard `.osr` replays |
| [benchmarks/Compare/README.md](benchmarks/Compare/README.md) | `Compare` | Single-item comparison vs DEFLATE, Brotli 6, Zstd 15, and XZ/LZMA2 6 |
| [benchmarks/e2e.md](benchmarks/e2e.md) | `E2E & ARM64` | Three-round x64 optimization timings, QEMU ARM64 parity checks, and Ranked BME3 run |
| [benchmarks/summary.md](benchmarks/summary.md) | `Research` | Full SOAv3 ablations, per-column entropy breakdown, and neural hybrid probes |
