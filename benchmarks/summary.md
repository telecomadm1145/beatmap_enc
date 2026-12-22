# 实测数据明细

数据集：`server-074-fixed.zip`（19,977 张唯一 `.osu` 谱面，原始 `873.806 MiB`，ZIP `218.185 MiB`）。
硬件环境：Windows 11, Python 3.11.9, RTX 5060 Laptop GPU, PyTorch 2.11.0+cu128, `zstandard`.

## 1. 各 Section 熵分布（全部 19,977 张，LF 归一化后 solid `zstd-9`）

总 LF 归一化体积：`850.956 MiB`（CRLF `\r` 开销 `22.850 MiB`）。

| Section | Raw (MiB) | `zstd-9` (MiB) | 占比 (压缩后) |
|---|---:|---:|---:|
| `[HitObjects]` | 688.582 | 147.130 | 87.2% |
| `[TimingPoints]` | 73.401 | 10.052 | 6.0% |
| `[Events]` | 70.962 | 9.223 | 5.5% |
| `[Metadata]` | 8.054 | 1.375 | 0.8% |
| `[Editor]` | 2.517 | 0.455 | 0.3% |
| `[Colours]` | 1.425 | 0.186 | 0.1% |
| `[General]` | 3.375 | 0.142 | 0.08% |
| `[Difficulty]` | 2.240 | 0.121 | 0.07% |
| `[Preamble]` | 0.400 | 0.003 | <0.01% |
| **合计** | **850.956** | **168.687** | **100%** |

## 2. 字节级无损基线（19,977 张）

| 方案 | 体积 (MiB) | 压缩比 | 压缩耗时 | `p50` | `p95` | `p99` |
|---|---:|---:|---:|---:|---:|---:|
| `raw lz4-frame` | 347.356 | 2.52× | 3.68 s | 17.4 µs | 49.3 µs | 125.3 µs |
| `zip (deflate-4)` | 218.185 | 4.00× | — | 104.0 µs | 306.6 µs | — |
| `raw zstd-3` | 208.188 | 4.20× | 1.33 s | 33.4 µs | 102.0 µs | 274.6 µs |
| `raw zstd-9` | 193.895 | 4.51× | 2.03 s | 30.8 µs | 88.3 µs | 190.4 µs |
| `brotli-5` (2k 抽样估算) | 190.737 | 4.58× | — | — | — | — |
| `setgrp 64K zstd-9` | 187.886 | 4.65× | 1.93 s | 48.4 µs | 96.6 µs | 202.8 µs |
| `raw zstd-9+dict` | 183.219 | 4.77× | 2.68 s | 35.5 µs | 101.3 µs | 183.9 µs |
| `raw zstd-15` | 180.102 | 4.85× | 13.51 s | 33.7 µs | 110.5 µs | 217.5 µs |
| `setgrp 256K zstd-9` | 177.357 | 4.93× | 2.14 s | 202.5 µs | 343.7 µs | 508.0 µs |
| `setgrp 1024K zstd-9` | 171.886 | 5.08× | 2.60 s | 824.9 µs | 1205.4 µs | 1466.2 µs |
| `lf+1B zstd-15+dict` | 168.081 | 5.20× | 15.03 s | 38.2 µs | 107.4 µs | 199.4 µs |
| `raw zstd-15+dict` | 167.090 | 5.23× | 15.94 s | 38.7 µs | 114.7 µs | 209.5 µs |
| `raw zstd-15+modedict` | 166.890 | 5.24× | 17.79 s | 40.0 µs | 123.7 µs | 263.1 µs |
| `setgrp 256K zstd-15` | 161.311 | 5.42× | 16.19 s | 208.4 µs | 294.7 µs | 532.7 µs |
| `solid lf zstd-19` | 147.867 | 5.91× | 95.90 s | — | — | — |

## 3. SOAv2 消融实验（19,892 张干净集，不含 MD5 索引，`zstd-9`）

| 变体 | 二进制 (MiB) | 单图 `z9` | 单图 `z9+d` | `cat256` | `soa256` |
|---|---:|---:|---:|---:|---:|
| `exact_f64 no_tgrid` | 164.94 | 62.30 | 61.16 | 59.57 | 57.84 |
| `exact_f64 base (D=4)` | 147.71 | 58.50 | 57.24 | 55.99 | 54.28 |
| `exact_f64 adapt_D` | 147.21 | 58.34 | 57.12 | 55.85 | 54.17 |
| `exact_f64 cf_shift=1` | 137.56 | 58.20 | 57.06 | 55.67 | 53.91 |
| `exact_f64 cf_shift=2` | 127.06 | 58.39 | 57.24 | 55.95 | 53.80 |
| `exact_f64 dy_cond` | 146.47 | 58.63 | 57.41 | 56.11 | 54.41 |
| `exact_f64 sl_d2` | 147.53 | 58.25 | 57.06 | 55.78 | 54.11 |
| `exact_f64 no_dt_split` | 150.91 | 58.29 | 57.20 | 55.94 | 54.81 |
| `exact_f64 no_ln_grid` | 147.44 | 58.59 | 57.35 | 56.10 | 54.41 |
| `exact_f64 tp_dedup` | 147.08 | 58.26 | 57.06 | 55.83 | 54.14 |
| `exact_f64 D4_dict32k` | 145.80 | 58.46 | 57.21 | 55.94 | 54.19 |
| `exact_f64 combo(cf2+sd2)` | 127.46 | 58.26 | 57.20 | 55.90 | 53.76 |
| `exact_f64 combo+D4+tp` | 126.68 | 58.24 | 57.11 | 55.85 | 53.73 |
| `exact_f64 +nc` | 127.46 | 59.19 | 58.11 | 56.78 | 54.56 |
| `exact_f64 +std_hs` | 138.45 | 60.77 | 59.73 | 58.33 | 56.07 |
| `exact_f64 +breaks` | 127.54 | 58.34 | 57.28 | 55.95 | 53.83 |
| `exact_f64 +kiai` | 127.46 | 58.31 | 57.24 | 55.95 | 53.80 |
| `exact_f64 +ALL_opt` | 138.53 | 61.84 | 60.79 | 59.33 | 56.98 |
| `len=snap_1e4(f64)` | 118.80 | 56.36 | 55.77 | 54.19 | 52.08 |
| `len=f32` | 124.53 | 57.47 | 56.72 | 55.20 | 53.05 |
| `len=snap_001(f32)` | 118.74 | 56.34 | 55.74 | 54.17 | 52.06 |
| `len=quant_01px` | 120.64 | 57.21 | 56.50 | 54.97 | 52.89 |

后端下界（不含 MD5 索引）：
- `exact_f64`：逐列 `zstd-15` **48.620 MiB**，`solid zstd-19` **50.340 MiB**，`solid lzma-6` **48.172 MiB**。
- `snap_1e4`：逐列 `zstd-15` **47.578 MiB**，`solid zstd-19` **49.205 MiB**，`solid lzma-6` **47.105 MiB**。

## 4. 固定张数固实分组（19,892/19,892 校验通过，含 `0.417 MiB` MD5 索引）

### `exact_f64` (`max_slider_len_err = 0.000e+00 px`)

| 分组大小 | 块数 | 平均原始块 | `1-frame` (MiB) | `6-fam` (MiB) | `pcol` (MiB) | `1-frame` zdec `p50 / p95` |
|---:|---:|---:|---:|---:|---:|---|
| 16 | 1,245 | 105.9 KiB | 53.168 | 52.801 | 51.323 | 127.1 / 218.0 µs |
| 32 | 624 | 211.3 KiB | 53.266 | 51.747 | 50.469 | 229.9 / 329.7 µs |
| 64 | 313 | 421.3 KiB | 53.343 | **50.357** | **49.879** | 360.8 / 597.2 µs |
| 128 | 157 | 840.0 KiB | 52.372 | 50.446 | 49.499 | 703.9 / 1564.9 µs |
| 256 | 80 | 1648.6 KiB | 51.619 | 50.456 | **49.329** | 1655.4 / 2521.6 µs |

### `snap_1e4` (`max_slider_len_err = 9.977e-05 px`)

| 分组大小 | 块数 | 平均原始块 | `1-frame` (MiB) | `6-fam` (MiB) | `pcol` (MiB) | `1-frame` zdec `p50 / p95` |
|---:|---:|---:|---:|---:|---:|---|
| 16 | 1,245 | 98.8 KiB | 51.504 | 50.979 | 49.779 | 125.3 / 236.0 µs |
| 32 | 624 | 197.1 KiB | 51.371 | 50.291 | 49.025 | 233.1 / 365.8 µs |
| 64 | 313 | 393.0 KiB | 51.880 | **48.910** | **48.531** | 333.1 / 568.9 µs |
| 128 | 157 | 783.5 KiB | 50.933 | 48.895 | 48.238 | 622.9 / 1158.1 µs |
| 256 | 80 | 1537.6 KiB | 50.281 | 49.138 | **48.143** | 1568.9 / 2495.8 µs |

## 5. 分模式体积（`exact_f64` 逐列 `zstd-15`，不含索引）

| 模式 | 谱面数 | 物件数 | 压缩体积 (MiB) | KiB/张 | B/物件 |
|---|---:|---:|---:|---:|---:|
| Mode 0 (std) | 15,406 | 11,294,055 | 44.491 | 2.96 | 4.131 |
| Mode 1 (taiko) | 985 | 865,365 | 0.780 | 0.81 | 0.945 |
| Mode 2 (catch) | 611 | 227,616 | 0.608 | 1.02 | 2.799 |
| Mode 3 (mania) | 2,890 | 5,705,234 | 3.105 | 1.10 | 0.571 |

## 6. 神经网络混合压缩（RTX 5060，按 `BeatmapSetID` 90/10 切分）

基线：`std (x, y)` = `21.054 MiB` (`15.638 b/obj`)；`std` 非红滑条锚点 (`7,756,293`) = `13.905 MiB` (`15.039 b/anchor`)。

| 模型 | 目标 | 参数量 | int8 权重 | 验证交叉熵 | 毛收益 | **净收益** |
|---|---|---:|---:|---:|---:|---:|
| `TinyMLP(w6,h128)` | `std (x, y)` | 174,882 | 0.17 MiB | 15.421 b/obj | -0.29 MiB | **-0.12 MiB** |
| `GRU(d256,L2)` | `std (x, y)` | 998,178 | 0.95 MiB | 14.537 b/obj | -1.48 MiB | **-0.53 MiB** |
| `CausalTF(d256,L4)` | `std (x, y)` | 3,708,850 | 3.54 MiB | 13.971 b/obj | -2.25 MiB | +1.29 MiB |
| `HybridGRU(d192,L2)+aug+ctx` | `std (x, y)` | 618,682 | 0.59 MiB | 14.235 b/obj | -1.89 MiB | **-1.30 MiB** |
| `CompactCFGRU(d128,L2)` (粗细因子分解+真滑条尾) | `std (x, y)` | 250,626 | **0.24 MiB** | **14.000 b/obj** | **-2.20 MiB** | **-1.96 MiB** |
| `CompactCFGRU(d256,L2)` (粗细因子分解+真滑条尾) | `std (x, y)` | 815,618 | 0.78 MiB | **13.709 b/obj** | **-2.60 MiB** | **-1.82 MiB** |
| `AnchorMLP(h256)+flip` | `std` 锚点 | 490,562 | 0.47 MiB | 12.551 b/anchor | -2.30 MiB | **-1.83 MiB** |

32-bit 整数算术编码（量化 CDF=4096）端到端校验通过：128 物件 → `1,993 bits (250 B)`，比特级完全一致。
PyTorch CPU 单线程串行推理 1,000 物件耗时：`TinyMLP` `128.56 ms/map`，`GRU(256,L2)` `306.11 ms/map`。

*注：纯经典零权重 `SOAv3` CABAC 在 `std` 滑条锚点上通过同图 `D4-256 LRU` + `L(1)` 八分圆壳 + `P(2)` 圆弧矢高与 Paeth 旋转取得 `11.01 MiB`，已超越 `AnchorMLP(h256)` 净体积（`12.07 MiB`）；在 `std (x, y)` 上取得 `19.46 MiB`（`14.504 b/obj`），已逼近 `CompactCFGRU(d128, L2)`（净 `19.09 MiB`）。*

## 7. C# / .NET 10 Reference Implementation 端到端落盘实测

### 7.1 SOAv3 / BME2（CABAC + D4-LZ77 + 滑条几何预测 + 原生 Brotli-11 / Zstd）

全部配置均含 `0.417 MiB` MD5 排序索引 + `~11.5 KiB` 静态先验表，均通过 **19,892/19,892** 往返校验（`exact_f64` 与 `keep_converts` `max_slider_len_err = 0.000E+000 px`，`snap_1e4` `max_slider_len_err = 9.925E-005 px`）。

| 配置 | 落盘字节 | 体积 (MiB) | 压缩比 (vs clean raw) | Parse / Pack | 打开 | `MD5 → full C# decode` `p50 / p95 / p99` |
|---|---:|---:|---:|---:|---:|---|
| `PerMap`, `brotli-11`, `exact_f64`, reject | 48,799,378 | **46.539** | **17.77×** | 17.08 / 6.41 s | 0.029 s | **336.8 / 1256.0 / 2179.0 µs** |
| `GroupPcol`, `zstd-15`, `grp=64`, `exact_f64`, reject | 46,071,627 | **43.937** | **18.83×** | 18.38 / **4.05 s** | 0.028 s | **441.2 / 1358.0 / 2395.1 µs** |
| `GroupPcol`, `brotli-11`, `grp=64`, `exact_f64`, reject | 45,857,521 | **43.733** | **18.91×** | 19.11 / 6.84 s | 0.026 s | 595.9 / 1339.7 / 2131.1 µs |
| `GroupPcol`, `brotli-11`, `grp=256`, `exact_f64`, reject | 45,283,811 | **43.186** | **19.15×** | 15.80 / 6.76 s | 0.025 s | 1028.4 / 3040.1 / 4484.4 µs |
| `GroupPcol`, `brotli-11`, `grp=256`, `snap_1e4`, reject | 44,701,167 | **42.630** | **19.40×** | 15.57 / 6.49 s | 0.025 s | 1192.8 / 3756.5 / 5616.1 µs |
| `GroupPcol`, `brotli-11`, `grp=64`, `keep_converts`, reject | 49,269,378 | **46.987** | **17.60×** | 18.18 / 5.41 s | 0.037 s | 731.7 / 1868.7 / 2799.4 µs |
| `GroupPcol`, `brotli-11`, `grp=256`, `keep_converts`, reject | 48,560,553 | **46.311** | **17.86×** | 18.21 / 6.78 s | 0.027 s | 1229.8 / 3655.5 / 5354.2 µs |
| `GroupPcol`, `brotli-11`, `grp=64`, `keep_converts`, fallback (85) | 51,621,395 | **49.230** | **16.80×** *(含回退)* | 18.73 / 12.93 s | 0.030 s | 711.8 / 1619.5 / 2708.7 µs |

真实 `g0v0` 转换器对齐验证（3,000 张随机 `mode 0` 谱面直接从 `BME2` `keep_converts` 归档解码并经 `OsuParser.ToOsuText()` 回喂 `osu.Game` `LegacyBeatmapDecoder`）：
- `TaikoBeatmapConverter`: **0/3000** 差异
- `CatchBeatmapConverter + CatchBeatmapProcessor (NM)`: **0/3000** 差异
- `CatchBeatmapConverter + CatchBeatmapProcessor (HR)`: **0/3000** 差异
- `ManiaBeatmapConverter`: **0/3000** 差异

### 7.2 SOAv2 / BME1（历史基线，`ZstdSharp.Port 0.8.6`）

全部 7 组配置均通过 **19,892/19,892** 往返校验（`keep_converts` 额外校验 `SM/ST/tp.BeatLength/slider.Length` 位级 `DoubleToInt64Bits`、`kiai`、`Breaks`、`hs` 与 `edgeSounds`）。

| 配置 | 落盘字节 | 体积 (MiB) | 压缩比 (vs clean raw) | Parse / Pack | 打开 | `MD5 → cols` `p50 / p95 / p99` | `MD5 → full C# decode` `p50 / p95 / p99` |
|---|---:|---:|---:|---:|---:|---|---|
| `PerMap`, `exact_f64`, reject | 59,912,491 | 57.137 | 14.48× | 19.38 / 4.02 s | 0.031 s | **9.6 / 24.4 / 43.2 µs** | **27.3 / 88.3 / 190.1 µs** |
| `PerMap`, `keep_converts`, reject | 65,134,190 | 62.117 | 13.32× | 19.54 / 5.26 s | 0.037 s | **11.6 / 27.8 / 58.7 µs** | **33.2 / 98.2 / 269.5 µs** |
| `Group6Fam`, `grp=64`, `exact_f64`, reject | 53,311,959 | 50.842 | 16.27× | 20.19 / 3.05 s | 0.032 s | 477.5 / 880.3 / 1438.7 µs | 506.4 / 930.1 / 1569.0 µs |
| `GroupPcol`, `grp=64`, `exact_f64`, reject | 52,840,903 | 50.393 | 16.41× | 20.31 / 2.59 s | 0.034 s | 425.3 / 884.9 / 1259.9 µs | 453.3 / 957.4 / 1360.8 µs |
| `GroupPcol`, `grp=64`, `snap_1e4`, reject | 51,408,676 | **49.027** | **16.87×** | 17.07 / **2.43 s** | 0.028 s | 365.9 / 727.9 / 1031.1 µs | 391.1 / 774.6 / 1072.1 µs |
| `Group6Fam`, `grp=64`, `keep_converts`, fallback (85) | 60,584,228 | 57.778 | 14.32× *(含回退)* | 15.86 / 3.44 s | 0.035 s | 503.7 / 954.0 / 1537.5 µs | 532.0 / 1017.5 / 1570.8 µs |
| `GroupPcol`, `grp=64`, `keep_converts`, reject | 57,026,243 | **54.384** | **15.21×** | 14.82 / 2.64 s | 0.028 s | 434.6 / 752.9 / 1095.8 µs | 462.4 / 801.5 / 1152.8 µs |

真实 `g0v0` 转换器对齐验证（3,000 张随机 `mode 0` 谱面经 `OsuParser.ToOsuText()` 回喂 `osu.Game` `LegacyBeatmapDecoder`）：
- `TaikoBeatmapConverter`: **0/3000** 差异
- `CatchBeatmapConverter + CatchBeatmapProcessor (NM)`: **0/3000** 差异
- `CatchBeatmapConverter + CatchBeatmapProcessor (HR)`: **0/3000** 差异
- `ManiaBeatmapConverter`: **0/3000** 差异

拒绝的 85 张 Aspire/异常谱面分布（修复前基线）：`tp_extreme_bpm: 32`, `tp_bad_sv: 20`, `tp_bad_meter: 14`, `sl_bomb_pts: 11`, `mania_non_note: 4`, `sp_bad_dur: 3`, `sl_oob_anchor: 1`。

---

## 8. 24 年前 Ranked 全集（`ranked.zip`：202,153 张，5,295.52 MiB / 5.171 GiB raw，1,443.29 MiB ZIP）

流式编码（`BeatmapArchive.WriteFromZip`）+ 正确性修复（默认保留 `Breaks`、Taiko 大连打鼓 `Finish=4`、`(int)` 截断、防呆回退、放宽合理 Ranked 边界）后的全量落盘实测。全部配置均使用 `--aspire fallback` 存储全部 **202,153 张**谱面（`202,072` 洁净 + 仅 `81` 张回退 = `0.040%`；`119,003,984` 个 HitObjects），含 `4.240 MiB` MD5 排序索引 + `~11 KiB` 静态先验表。

| 配置（`ranked.zip`, 全量 202,153 张） | 落盘体积 (MiB) | 压缩比 (vs 5.17 GiB raw) | 相对 ZIP | 平均 B/图 | Pass1 + Pass2 | 峰值内存 | `MD5 → full decode` (10k) `p50 / p95 / p99` | 全量校验 |
|---|---:|---:|---:|---:|---:|---:|---|---|
| 原始 `.osu` | 5,295.52 | 1.00× | — | 27,468 B | — | — | — | — |
| `ranked.zip` (DEFLATE) | 1,443.29 | 3.67× | 1.00× | 7,486 B | — | — | — | — |
| `PerMap`, `brotli-11`, `exact_f64` | **309.835** | **17.09×** | 4.66× | 1,607 B | 42.3 + 119.2 s | **456.5 MiB** | **220.2 / 808.7 / 1,332.1 µs** | — |
| `GroupPcol`, `zstd-15`, `grp=64`, `exact_f64` | **284.325** | **18.63×** | 5.08× | 1,475 B | **35.6 + 107.2 s** | 688.0 MiB | **299.3 / 989.0 / 1,839.6 µs** | **202,072+81 (0 px)** |
| `GroupPcol`, `brotli-11`, `grp=64`, `exact_f64` | **281.923** | **18.78×** | 5.12× | 1,462 B | 55.9 + 134.6 s | 766.7 MiB | 476.0 / 1,215.4 / 1,914.2 µs | **202,072+81 (0 px)** |
| `GroupPcol`, `brotli-11`, `grp=256`, `exact_f64` | **276.924** | **19.12×** | **5.21×** | **1,436 B** | 36.0 + 122.4 s | 705.4 MiB | 901.1 / 3,618.5 / 5,074.1 µs | — |
| `GroupPcol`, `brotli-11`, `grp=64`, `keep_converts` | **302.202** | **17.52×** | 4.78× | 1,568 B | 46.4 + 128.5 s | 760.6 MiB | 572.5 / 1,523.7 / 2,437.5 µs | **202,072+81 (0 px)** |

81 张回退谱面原因分布：`tp_bad_meter: 26`、`sl_bomb_pts: 22`、`tp_bad_sv: 18`、`v128_frac_xy: 8`、`sl_oob_anchor: 5`、`mania_non_note: 1`、`ho_frac_time: 1`。

同期修复后 `server-074-fixed.zip`（19,977 张，873.81 MiB，流式打包 + `--aspire fallback`）对照：
- 默认模式（`grp=64, brotli-11`, `19,913` clean + `64` fallback）：**`45.897 MiB`**（`19.04×` vs 总原始），峰值内存 `432.8 MiB`，`19,913+64` 全量零误差校验，`p50 = 710.3 µs`。
- `--keep-converts`（`grp=64, brotli-11`, `19,913` clean + `64` fallback）：**`49.069 MiB`**（`17.81×` vs 总原始），峰值内存 `477.9 MiB`，`19,913+64` 全量零误差校验，`p50 = 726.9 µs`。

## 9. BME3 / SHA-256 回归

在 .NET 10 Release 下使用内置先验、64 张一组、`--keep-converts --aspire fallback`。验证按原始文件的 SHA-256 查询，结构化谱面走玩法比对，回退谱面逐字节比对。两个样本的最大滑条长度误差均为 0 px。非同配置的旧表仅供历史参考。

| 来源 | 配置 | 结构化 | 原文回退 | 文件字节 | 相同载荷下索引增加字节 |
|---|---|---:|---:|---:|---:|
| ranked.zip | Zstd-15 | 202,072 | 81 | 322,682,576 | 3,234,448 |
| server-074-fixed.zip | Brotli-11 | 19,913 | 64 | 51,819,720 | 319,632 |

以 Ranked 为基础分片，追加 server-074 时有 8 个原文件完全重复。其余 19,969 个写入 WAL，用时 16.508 秒。小合并耗时 8.325 秒，合并后两个分片共 357.929 MiB，逐项核对得到 222,122 个不同的原文件键。关闭热缓存重开后对 1,000 次随机玩法查询计时，预热一轮后 p50 / p95 / p99 为 342.0 / 925.2 / 1,307.3 μs。查询时间不包含 PP 计算。

```powershell
dotnet build -c Release
$cli = "src/BeatmapEnc.Cli/bin/Release/net10.0/BeatmapEnc.Cli.dll"
dotnet $cli pack ranked.zip ranked-sha256.bme --backend zstd --quality 15 --keep-converts --aspire fallback
dotnet $cli pack server-074-fixed.zip server-074-sha256.bme --keep-converts --aspire fallback
dotnet $cli verify ranked-sha256.bme --zip ranked.zip --queries 1000
dotnet $cli verify server-074-sha256.bme --zip server-074-fixed.zip --queries 1000
dotnet $cli store init store-sha256 --base ranked-sha256.bme --keep-converts
dotnet $cli store put store-sha256 server-074-fixed.zip
dotnet $cli store compact store-sha256
dotnet $cli store bench store-sha256 --queries 1000
```
